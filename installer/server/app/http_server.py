# -*- coding: utf-8 -*-
"""HTTP 服务层：请求处理器、静态/更新文件服务、健康检查。

Phase 10 从 install_server.py 迁出；主入口只负责启动参数、数据库初始化与装配。
这一层允许依赖 features/*，因为它就是业务路由的入口。
"""

from __future__ import annotations

import gzip
import json
import os
import traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

import features.admin
import features.assist
import features.auth
import features.diag
import features.im
import features.parent
import features.recordings
import features.relay
import features.static_assets
import features.update
from core.common import now_iso
from core.db import _DbOpenError, db_connect
from core.migrations import schema_version
from core.routes import find as route_find, route
from features.update import update_latest


_SERVER_BUILD: str = os.environ.get("YUN_SERVER_BUILD") or "pg-citext-2026-02-08"


def _server_release_id() -> str:
    """当前 release 目录名（部署脚本写入同目录 RELEASE 文件）；未使用 release 部署时为空。"""
    try:
        p = os.path.join(os.path.dirname(os.path.abspath(__file__)), "RELEASE")
        with open(p, "r", encoding="utf-8") as f:
            return f.read().strip()
    except Exception:
        return ""

@route("GET", "/health")
def _handle_health(h, q, payload=None):
    """健康检查：数据库可用 + 当前 release。"""
    db_path = h.server.db_path
    db_ok = True
    db_err = ""
    schema = 0
    try:
        with db_connect(db_path) as conn:
            conn.execute("SELECT 1")
            schema = schema_version(conn)
    except Exception as e:
        db_ok = False
        db_err = str(e)[:200]
    h._send_json(200 if db_ok else 503, {
        "ok": db_ok,
        "db": db_ok,
        "schema": int(schema),
        "build": _SERVER_BUILD,
        "release": _server_release_id(),
        "error": db_err,
        "time": now_iso(),
    })


@route("GET", "/version")
def _handle_version(h, q, payload=None):
    h._send_json(200, {"ok": True, "build": _SERVER_BUILD})


class Handler(BaseHTTPRequestHandler):
    server_version = "YunXiangInstallServer/1.0"

    def _client_ip(self) -> str:
        """真实客户端 IP：优先取 nginx 传入的 X-Real-IP / X-Forwarded-For（否则用直连地址）。
        限流与登录日志按真实 IP 计，避免反代后所有请求都算到 127.0.0.1 而误伤全校。"""
        try:
            real = str(self.headers.get("X-Real-IP") or "").strip()
            if real:
                return real
            xff = str(self.headers.get("X-Forwarded-For") or "").strip()
            if xff:
                return xff.split(",")[0].strip()
        except Exception:
            pass
        try:
            return str(self.client_address[0] or "")
        except Exception:
            return ""

    def _admin_token_from_request(self, q: dict) -> str:
        try:
            tok = str(((q.get("token") or [""])[0] or "")).strip()
        except Exception:
            tok = ""
        if tok:
            return tok
        try:
            tok = str(self.headers.get("X-Admin-Token") or "").strip()
        except Exception:
            tok = ""
        if tok:
            return tok
        try:
            auth = str(self.headers.get("Authorization") or "").strip()
        except Exception:
            auth = ""
        if auth.lower().startswith("bearer "):
            return str(auth[7:]).strip()
        return ""

    def _bearer_token(self, q: dict) -> str:
        """取用户会话 token：优先 Authorization: Bearer，其次 ?token=。"""
        try:
            auth = str(self.headers.get("Authorization") or "").strip()
            if auth.lower().startswith("bearer "):
                return auth[7:].strip()
        except Exception:
            pass
        try:
            return str((q.get("token") or [""])[0] or "").strip()
        except Exception:
            return ""

    def _accept_gzip(self) -> bool:
        """客户端是否接受 gzip（浏览器 / WebView2 / 新版桌面端都会带）。"""
        try:
            return "gzip" in str(self.headers.get("Accept-Encoding") or "").lower()
        except Exception:
            return False

    def _gzip_bytes(self, body: bytes) -> bytes | None:
        """按 gzip 压缩响应体；太小的不压（省不了多少还多一层头）。"""
        if len(body) < 1024:
            return None
        try:
            return gzip.compress(body, compresslevel=6, mtime=0)
        except Exception:
            return None

    def _send_json(self, status_code: int, obj: dict):
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        # 课件同步的 /nova/files/get 会把整份 HTML 塞进 base64，gzip 后约省 2/3 流量
        packed = self._gzip_bytes(body) if self._accept_gzip() else None
        self.send_response(int(status_code))
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Headers", "Content-Type, Accept, Content-Encoding")
        self.send_header("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
        if packed is not None:
            body = packed
            self.send_header("Content-Encoding", "gzip")
            self.send_header("Vary", "Accept-Encoding")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(body)

    def _send_result(self, res: dict):
        """发送业务结果：若含 _http 则按其作为 HTTP 状态码（并从响应体剔除）。"""
        obj = dict(res) if isinstance(res, dict) else {}
        code = int(obj.pop("_http", 200) or 200)
        self._send_json(code, obj)

    def _send_text(self, status_code: int, text: str, content_type: str = "text/plain; charset=utf-8", download_name: str | None = None):
        """发送文本响应；download_name 非空时带 Content-Disposition，作为文件下载
        （浏览器外壳（Nova）只会下载真实 HTTP 文件，blob: URL 无法交给自研下载引擎）。"""
        body = str(text or "").encode("utf-8")
        self.send_response(int(status_code))
        self.send_header("Content-Type", content_type)
        self.send_header("Access-Control-Allow-Origin", "*")
        if download_name:
            dn = str(download_name).replace('"', "").replace("\r", "").replace("\n", "").strip()
            if dn:
                self.send_header("Content-Disposition", f'attachment; filename="{dn}"')
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(body)

    def _send_file_path(self, file_path: str, *, content_type: str, download_name: str | None = None):
        p = str(file_path or "").strip()
        if not p:
            self.send_response(404)
            self.send_header("Content-Length", "0")
            self.send_header("Connection", "close")
            self.end_headers()
            return
        try:
            st = os.stat(p)
            size = int(st.st_size)
        except Exception:
            self.send_response(404)
            self.send_header("Content-Length", "0")
            self.send_header("Connection", "close")
            self.end_headers()
            return
        self.send_response(200)
        self.send_header("Content-Type", str(content_type or "application/octet-stream"))
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Cache-Control", "no-store")
        if download_name:
            dn = str(download_name or "").replace('"', "").replace("\r", "").replace("\n", "").strip()
            if dn:
                self.send_header("Content-Disposition", f'attachment; filename="{dn}"')
        self.send_header("Content-Length", str(size))
        self.send_header("Connection", "close")
        self.end_headers()
        try:
            with open(p, "rb") as f:
                while True:
                    buf = f.read(64 * 1024)
                    if not buf:
                        break
                    self.wfile.write(buf)
        except Exception:
            try:
                self.wfile.write(b"")
            except Exception:
                pass

    def _send_update_blob(self, file_path: str, *, download_name: str | None = None):
        """发送增量更新 blob；能压动就 gzip 后回（客户端 HttpClient 已开自动解压）。

        blob 按内容寻址、永不变化，所以不需要缓存文件：在内存里压一次直接发，
        省掉远端目录的写权限与额外磁盘。8KB 以下不值得压，24MB 以上多是已压缩内容
        （讲题引擎 exe），也直接发明文，避免白耗 CPU。
        """
        p = str(file_path or "").strip()
        try:
            size = os.stat(p).st_size if p else 0
        except Exception:
            size = 0
        if size < 8 * 1024 or size > 24 * 1024 * 1024 or not self._accept_gzip():
            self._send_file_path(p, content_type="application/octet-stream", download_name=download_name)
            return
        try:
            with open(p, "rb") as f:
                raw = f.read()
            packed = gzip.compress(raw, compresslevel=6, mtime=0)
        except Exception:
            self._send_file_path(p, content_type="application/octet-stream", download_name=download_name)
            return
        # 压不动（本身已是压缩格式）就发明文，避免多一层无意义的解压开销
        if len(packed) >= len(raw) * 0.95:
            self._send_file_path(p, content_type="application/octet-stream", download_name=download_name)
            return
        self.send_response(200)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Content-Encoding", "gzip")
        self.send_header("Vary", "Accept-Encoding")
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Cache-Control", "no-store")
        if download_name:
            dn = str(download_name or "").replace('"', "").replace("\r", "").replace("\n", "").strip()
            if dn:
                self.send_header("Content-Disposition", f'attachment; filename="{dn}"')
        self.send_header("Content-Length", str(len(packed)))
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(packed)

    def _send_file_head(self, file_path: str, *, content_type: str, download_name: str | None = None):
        p = str(file_path or "").strip()
        if not p:
            self.send_response(404)
            self.send_header("Content-Length", "0")
            self.send_header("Connection", "close")
            self.end_headers()
            return
        try:
            st = os.stat(p)
            size = int(st.st_size)
        except Exception:
            self.send_response(404)
            self.send_header("Content-Length", "0")
            self.send_header("Connection", "close")
            self.end_headers()
            return
        self.send_response(200)
        self.send_header("Content-Type", str(content_type or "application/octet-stream"))
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Cache-Control", "no-store")
        if download_name:
            dn = str(download_name or "").replace('"', "").replace("\r", "").replace("\n", "").strip()
            if dn:
                self.send_header("Content-Disposition", f'attachment; filename="{dn}"')
        self.send_header("Content-Length", str(size))
        self.send_header("Connection", "close")
        self.end_headers()

    def _resolve_update_file_path(self, segs: list[str]) -> tuple[str, str] | tuple[None, None]:
        if not segs:
            return (None, None)
        bases = []
        try:
            bases.append(str(getattr(self.server, "update_dir", "") or "").strip())
        except Exception:
            pass
        bases.extend(["/var/www/html/yx_update", "/opt/yunxiang/yx_update"])
        for base_dir in bases:
            b = str(base_dir or "").strip()
            if not b:
                continue
            try:
                base_abs = os.path.abspath(b)
                fp = os.path.abspath(os.path.join(base_abs, *segs))
                if not fp.startswith(base_abs.rstrip("\\/") + os.sep) and fp != base_abs:
                    continue
                if os.path.isfile(fp):
                    return (fp, base_abs)
            except Exception:
                continue
        return (None, None)

    def _read_json(self) -> dict:
        length = self.headers.get("Content-Length")
        try:
            n = int(length) if length else 0
        except Exception:
            n = 0
        # 上传接口最大 512MB，其余接口限制 256KB
        ct = str(self.headers.get("Content-Type") or "")
        u_path = str(getattr(self, "path", "") or "")
        is_upload = "/recordings/upload" in u_path  # covers /upload and /upload_chunk
        is_archive = "/nova/exam/archive/upload" in u_path
        is_relay_ingest = "/relay/" in u_path and u_path.endswith("/ingest")
        is_files = "/nova/files/put" in u_path
        is_bridge_photo = u_path.endswith("/bridge/photo")
        is_assist_frame = u_path.endswith("/assist/frame")
        if is_files:
            max_n = 24 * 1024 * 1024   # 单文件 16MB，base64 后约 22MB
        elif is_assist_frame:
            max_n = 6 * 1024 * 1024    # 远程协助单帧低清 JPEG，base64 后 ≤4MB
        elif is_bridge_photo:
            max_n = 12 * 1024 * 1024   # 手机拍照跨网上传：单张 ≤8MB base64
        elif is_relay_ingest:
            max_n = 32 * 1024 * 1024   # 单张 ≤15MB，留足 multipart 余量
        elif is_archive:
            max_n = 4 * 1024 * 1024    # 批改图存档：base64 后约 1.3 倍，单张原图上限 900KB
        elif is_upload:
            max_n = 512 * 1024 * 1024
        else:
            max_n = 256 * 1024
        n = max(0, min(max_n, n))
        raw = self.rfile.read(n) if n else b""
        try:
            self._last_body_len = int(len(raw) if raw else 0)
            self._last_body_preview = (raw[:240] if raw else b"")
        except Exception:
            pass
        if not raw:
            te = str(self.headers.get("Transfer-Encoding") or "").lower()
            if "chunked" in te:
                chunks = []
                while True:
                    line = self.rfile.readline()
                    if not line:
                        break
                    line = line.strip()
                    try:
                        size = int(line.split(b";", 1)[0], 16)
                    except Exception:
                        break
                    if size == 0:
                        break
                    chunk = self.rfile.read(size)
                    chunks.append(chunk)
                    self.rfile.read(2)
                raw = b"".join(chunks)
        # 请求体 gzip：桌面端同步大课件时把 base64 JSON 先压一遍（约省 2/3 上行流量）
        if raw:
            enc = str(self.headers.get("Content-Encoding") or "").lower()
            if "gzip" in enc:
                try:
                    raw = gzip.decompress(raw)
                except Exception:
                    raw = b""
                if len(raw) > 64 * 1024 * 1024:   # 解压炸弹保护
                    raw = b""
        # 保存原始 body，供上传接口使用
        try:
            self._raw_body = raw
        except Exception:
            pass
        if not raw:
            return {}
        if ct.lower().startswith("multipart/"):
            return {}   # 上传接口不解析 JSON，省掉大 body 的解码开销
        try:
            obj = json.loads(raw.decode("utf-8"))
            return obj if isinstance(obj, dict) else {}
        except Exception:
            try:
                txt = raw.decode("utf-8", errors="ignore").strip()
                if len(txt) >= 2 and txt[0] == "'" and txt[-1] == "'":
                    txt = txt[1:-1]
                if "\\\"" in txt:
                    txt = txt.replace("\\\"", '"')
                try:
                    obj2 = json.loads(txt)
                    return obj2 if isinstance(obj2, dict) else {}
                except Exception:
                    if txt.startswith("{") and txt.endswith("}") and ":" in txt and '"' not in txt:
                        inner = txt[1:-1].strip()
                        if not inner:
                            return {}
                        out = {}
                        for part in inner.split(","):
                            p = str(part or "").strip()
                            if not p or ":" not in p:
                                continue
                            k, v = p.split(":", 1)
                            kk = str(k or "").strip().strip('"').strip("'")
                            vv = str(v or "").strip().strip('"').strip("'")
                            if kk:
                                if vv.startswith("{") and vv.endswith("}") and ":" in vv:
                                    inner2 = vv[1:-1].strip()
                                    out2 = {}
                                    for part2 in inner2.split(","):
                                        p2 = str(part2 or "").strip()
                                        if not p2 or ":" not in p2:
                                            continue
                                        k2, v2 = p2.split(":", 1)
                                        kk2 = str(k2 or "").strip().strip('"').strip("'")
                                        vv2 = str(v2 or "").strip().strip('"').strip("'")
                                        if kk2:
                                            out2[kk2] = vv2
                                    out[kk] = out2
                                else:
                                    out[kk] = vv
                        return out
                    return {}
            except Exception:
                return {}

    def do_OPTIONS(self):
        self.send_response(204)
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Headers", "Content-Type, Accept")
        self.send_header("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
        self.send_header("Content-Length", "0")
        self.send_header("Connection", "close")
        self.end_headers()

    def do_HEAD(self):
        try:
            u = urlparse(self.path)
            path = u.path or "/"
            if path.startswith("/api/"):
                path = path[4:]
            elif path == "/api":
                path = "/"
            if path == "/health":
                self.send_response(200)
                self.send_header("Content-Length", "0")
                self.send_header("Connection", "close")
                self.end_headers()
                return
            if path.startswith("/update/file/"):
                rel = path[len("/update/file/") :].lstrip("/")
                segs = [x for x in str(rel or "").split("/") if x and x not in (".", "..")]
                fp, _base = self._resolve_update_file_path(segs)
                if not fp:
                    self.send_response(404)
                    self.send_header("Content-Length", "0")
                    self.send_header("Connection", "close")
                    self.end_headers()
                    return
                ctype = "application/octet-stream"
                if str(fp).lower().endswith(".zip"):
                    ctype = "application/zip"
                self._send_file_head(fp, content_type=ctype, download_name=segs[-1] if segs else None)
                return
            self.send_response(404)
            self.send_header("Content-Length", "0")
            self.send_header("Connection", "close")
            self.end_headers()
        except Exception:
            self.send_response(500)
            self.send_header("Content-Length", "0")
            self.send_header("Connection", "close")
            self.end_headers()

    def do_GET(self):
        try:
            u = urlparse(self.path)
            path = u.path or "/"
            if path.startswith("/api/"):
                path = path[4:]
            elif path == "/api":
                path = "/"
            q = parse_qs(u.query or "")
            db_path = self.server.db_path
            admin_token = self.server.admin_token

            # Phase 1：先查路由注册表；未注册的继续走下面的旧 if/elif 兜底
            # ── 静态资源（课件用的公式库等）：/api/static/... → 这里 /static/... 直出 ──
            if path.startswith("/static/"):
                features.static_assets.serve(self, path[len("/static/"):])
                return
            registered = route_find("GET", path)
            if registered is not None:
                registered(self, q, None)
                return

            if features.relay.handle_relay_get(self, q, path):
                return

            if features.bridge.handle_bridge_get(self, q, path):
                return

            if features.assist.handle_assist_get(self, q, path):
                return

            if features.auth.handle_auth_get(self, q, path):
                return


            # ── 云端录制文件下载（支持 Range 断点续传）──
            if path.startswith("/recordings/"):
                features.recordings.serve_file(self, path[len("/recordings/"):])
                return
            if features.im.handle_im_get(self, q, path):
                return


            if path == "/update/latest":
                self._send_json(200, update_latest(db_path))
                return

            if path.startswith("/update/file/"):
                rel = path[len("/update/file/") :]
                rel = rel.lstrip("/")
                segs = [x for x in str(rel or "").split("/") if x and x not in (".", "..")]
                if not segs:
                    self.send_response(404)
                    self.send_header("Content-Length", "0")
                    self.send_header("Connection", "close")
                    self.end_headers()
                    return
                fp, _base = self._resolve_update_file_path(segs)
                if not fp:
                    self.send_response(404)
                    self.send_header("Content-Length", "0")
                    self.send_header("Connection", "close")
                    self.end_headers()
                    return
                ctype = "application/octet-stream"
                if str(fp).lower().endswith(".zip"):
                    ctype = "application/zip"
                # 增量更新的 blob 是托管程序集 / PDB / json，gzip 通常还能再省 60%；
                # 安装包是 Inno 的 LZMA、讲题引擎是 PyInstaller 的 zlib 包，压了没收益，
                # 所以只对 blobs/ 下的文件按需压缩，见 _send_update_blob。
                if len(segs) >= 2 and segs[0] == "blobs":
                    self._send_update_blob(fp, download_name=segs[-1])
                else:
                    self._send_file_path(fp, content_type=ctype, download_name=segs[-1])
                return


            if path.startswith("/admin/"):
                features.admin.handle_admin_get(self, q, path)
                return

            self._send_json(404, {"ok": False, "error": "not_found"})
        except _DbOpenError as e:
            self._send_json(503, {"ok": False, "error": "db_unavailable", "detail": str(e)[:200]})
        except Exception as e:
            traceback.print_exc()
            self._send_json(500, {"ok": False, "error": str(e)})

    def do_POST(self):
        try:
            u = urlparse(self.path)
            path = u.path or "/"
            if path.startswith("/api/"):
                path = path[4:]
            elif path == "/api":
                path = "/"
            q = parse_qs(u.query or "")
            payload = self._read_json()
            db_path = self.server.db_path
            admin_token = self.server.admin_token

            # Phase 1：先查路由注册表；未注册的继续走下面的旧 if/elif 兜底
            registered = route_find("POST", path)
            if registered is not None:
                registered(self, q, payload)
                return

            if features.relay.handle_relay_post(self, q, payload, path):
                return

            if features.bridge.handle_bridge_post(self, q, payload, path):
                return

            if features.assist.handle_assist_post(self, q, payload, path):
                return

            if features.im.handle_im_post(self, q, payload, path):
                return

            if features.auth.handle_auth_post(self, q, payload, path):
                return

            if features.parent.handle_parent_post(self, q, payload, path):
                return

            if path.startswith("/admin/") or path.startswith("/install/") or path.startswith("/account/"):
                features.admin.handle_admin_post(self, q, payload, path)
                return

            self._send_json(404, {"ok": False, "error": "not_found"})
        except _DbOpenError as e:
            self._send_json(503, {"ok": False, "error": "db_unavailable", "detail": str(e)[:200]})
        except Exception as e:
            traceback.print_exc()
            self._send_json(500, {"ok": False, "error": str(e)})

    def log_message(self, format, *args):
        return


class InstallServer(ThreadingHTTPServer):
    def __init__(self, server_address: tuple[str, int], RequestHandlerClass, db_path: str, admin_token: str):
        super().__init__(server_address, RequestHandlerClass)
        self.db_path = str(db_path or "").strip()
        self.admin_token = str(admin_token or "")
        env_dir = str(os.environ.get("YX_UPDATE_DIR") or "").strip()
        candidates = [env_dir, "/var/www/html/yx_update", "/opt/yunxiang/yx_update"]
        picked = ""
        for c in candidates:
            cc = str(c or "").strip()
            if not cc:
                continue
            try:
                if os.path.isdir(cc):
                    picked = cc
                    break
            except Exception:
                continue
        if not picked:
            picked = env_dir or "/var/www/html/yx_update"
        self.update_dir = picked
