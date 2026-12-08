# -*- coding: utf-8 -*-
"""云端录制文件管理（上传 / 断点续传 / 列表 / 目录管理 / Range 下载）。

Phase 5 从 install_server.py 迁出。认证规则保持原样：
- 管理令牌，或 IM token 且 teach_role 符合要求；
- GET 版目录管理沿用更宽松的 `_auth_teacher_core`（有任意 teach_role 即可）。

注意：原代码里的 `_db_connect` 从未定义（NameError 被 except 吞掉），
等于教师 IM token 永远授权失败；这里改用 core.db.db_connect 修正。
"""

from __future__ import annotations

import email
import os
import re
import shutil
import sqlite3
import traceback

from core.db import db_connect
from core.routes import route
from core.runtime import host


def _rec_root_path() -> str:
    """返回录制文件根目录绝对路径"""
    return os.path.realpath(
        os.environ.get("YUN_RECORDINGS_DIR") or "/opt/yunxiang/recordings"
    )


def _rec_root() -> str:
    return _rec_root_path()


def _safe_rec_path(rel: str) -> str | None:
    """把相对路径解析为绝对路径，确保在 rec_root 内，返回 None 表示不合法"""
    root = _rec_root_path()
    rel = str(rel or "").strip().strip("/")
    if not rel:
        return root
    parts = [p for p in rel.replace("\\", "/").split("/") if p]
    for p in parts:
        if p in ("..", ".") or p.startswith(".."):
            return None
    candidate = os.path.realpath(os.path.join(root, *parts))
    if not (candidate == root or candidate.startswith(root + os.sep)):
        return None
    return candidate


def _admin_token(h) -> str:
    return str(getattr(h.server, "admin_token", "") or "")


def _raw_teacher_role(h, token: str) -> str:
    uno = host("_im_token_user_no")(h.server.db_path, token) if token else None
    if not uno:
        return ""
    try:
        with db_connect(h.server.db_path) as conn:
            conn.row_factory = sqlite3.Row
            row = conn.execute(
                "SELECT COALESCE(teach_role,'') FROM im_profiles WHERE user_no=? LIMIT 1",
                (int(uno),),
            ).fetchone()
            return str((row[0] if row else "") or "").strip()
    except Exception:
        return ""


def _session_teacher_role(h, token: str) -> str:
    return _raw_teacher_role(h, token) or host("_IM_TEACH_ROLE_DEFAULT")


def _admin_or_session_teacher(h, token: str) -> bool:
    if host("_require_token")(_admin_token(h), token):
        return True
    return _session_teacher_role(h, token) in host("_IM_SESSION_EVENT_TEACH_ROLES")


def _any_teacher_ok(h, token: str) -> bool:
    if host("_require_token")(_admin_token(h), token):
        return True
    return bool(_raw_teacher_role(h, token))


def _q(q: dict, name: str) -> str:
    try:
        return str((q.get(name) or [""])[0] or "").strip()
    except Exception:
        return ""


def _pub_url(h, rel: str) -> str:
    host_hdr = str(h.headers.get("Host") or "110.42.242.125")
    scheme = "https" if ":443" in host_hdr else "http"
    return f"{scheme}://{host_hdr}/recordings/{str(rel or '').replace(os.sep, '/')}"


# ── 目录管理（GET 版：仅 token 查询参数，宽松教师认证）──────────────

def _mkdir(h, token: str, rel: str) -> None:
    if not _any_teacher_ok(h, token):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    if not rel:
        h._send_json(400, {"ok": False, "error": "path required"})
        return
    target = _safe_rec_path(rel)
    if target is None:
        h._send_json(400, {"ok": False, "error": "invalid path"})
        return
    try:
        os.makedirs(target, exist_ok=True)
        h._send_json(200, {"ok": True, "path": rel})
    except Exception as e:
        h._send_json(500, {"ok": False, "error": str(e)})


def _move(h, token: str, src_rel: str, dst_rel: str) -> None:
    if not _any_teacher_ok(h, token):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    if not src_rel or not dst_rel:
        h._send_json(400, {"ok": False, "error": "src and dst required"})
        return
    src_abs = _safe_rec_path(src_rel)
    dst_abs = _safe_rec_path(dst_rel)
    if src_abs is None or dst_abs is None:
        h._send_json(400, {"ok": False, "error": "invalid path"})
        return
    if not os.path.exists(src_abs):
        h._send_json(404, {"ok": False, "error": "src not found"})
        return
    try:
        os.makedirs(os.path.dirname(dst_abs), exist_ok=True)
        os.rename(src_abs, dst_abs)
        h._send_json(200, {"ok": True, "src": src_rel, "dst": dst_rel})
    except Exception as e:
        h._send_json(500, {"ok": False, "error": str(e)})


def _delete(h, token: str, rel: str) -> None:
    if not _any_teacher_ok(h, token):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    if not rel:
        h._send_json(400, {"ok": False, "error": "path required"})
        return
    target = _safe_rec_path(rel)
    root = _rec_root()
    if target is None or target == root:
        h._send_json(400, {"ok": False, "error": "invalid path"})
        return
    if not os.path.exists(target):
        h._send_json(404, {"ok": False, "error": "not found"})
        return
    try:
        if os.path.isdir(target):
            shutil.rmtree(target)
        else:
            os.remove(target)
        h._send_json(200, {"ok": True, "path": rel})
    except Exception as e:
        h._send_json(500, {"ok": False, "error": str(e)})


@route("GET", "/recordings/mkdir")
def handle_mkdir_get(h, q, payload=None):
    _mkdir(h, _q(q, "token"), _q(q, "path"))


@route("GET", "/recordings/move")
def handle_move_get(h, q, payload=None):
    _move(h, _q(q, "token"), _q(q, "src"), _q(q, "dst"))


@route("GET", "/recordings/delete")
def handle_delete_get(h, q, payload=None):
    _delete(h, _q(q, "token"), _q(q, "path"))


# ── 目录管理（POST 版：query 优先、body 兜底；管理员/会话教师）────────

def _post_token(q: dict, payload) -> str:
    p = payload if isinstance(payload, dict) else {}
    return _q(q, "token") or str(p.get("token") or "").strip()


def _post_field(q: dict, payload, name: str) -> str:
    p = payload if isinstance(payload, dict) else {}
    return _q(q, name) or str(p.get(name) or "").strip()


@route("POST", "/recordings/mkdir")
def handle_mkdir_post(h, q, payload=None):
    token = _post_token(q, payload)
    if not _admin_or_session_teacher(h, token):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    rel = _post_field(q, payload, "path")
    if not rel:
        h._send_json(400, {"ok": False, "error": "path required"})
        return
    target = _safe_rec_path(rel)
    if target is None:
        h._send_json(400, {"ok": False, "error": "invalid path"})
        return
    try:
        os.makedirs(target, exist_ok=True)
        h._send_json(200, {"ok": True, "path": rel})
    except Exception as e:
        h._send_json(500, {"ok": False, "error": str(e)})


@route("POST", "/recordings/move")
def handle_move_post(h, q, payload=None):
    token = _post_token(q, payload)
    if not _admin_or_session_teacher(h, token):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    _move(h, token, _post_field(q, payload, "src"), _post_field(q, payload, "dst"))


@route("POST", "/recordings/delete")
def handle_delete_post(h, q, payload=None):
    token = _post_token(q, payload)
    if not _admin_or_session_teacher(h, token):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    rel = _post_field(q, payload, "path")
    if not rel:
        h._send_json(400, {"ok": False, "error": "path required"})
        return
    target = _safe_rec_path(rel)
    root = _rec_root()
    if target is None or target == root:
        h._send_json(400, {"ok": False, "error": "invalid path"})
        return
    if not os.path.exists(target):
        h._send_json(404, {"ok": False, "error": "not found"})
        return
    try:
        if os.path.isdir(target):
            shutil.rmtree(target)
        else:
            os.remove(target)
        h._send_json(200, {"ok": True, "path": rel})
    except Exception as e:
        h._send_json(500, {"ok": False, "error": str(e)})


# ── 列表 / 上传进度 / Range 下载 ────────────────────────────────────

@route("GET", "/recordings/list")
def handle_list(h, q, payload=None):
    token = _q(q, "token")
    if not _any_teacher_ok(h, token):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    try:
        search_q = _q(q, "q").lower()
        dir_rel = _q(q, "path").strip("/")
        root = _rec_root()
        os.makedirs(root, exist_ok=True)

        def _file_entry(abs_path, rel_path):
            try:
                st = os.stat(abs_path)
                size = st.st_size
                mtime = int(st.st_mtime)
            except Exception:
                size = 0
                mtime = 0
            return {
                "name": os.path.basename(abs_path),
                "path": rel_path.replace(os.sep, "/"),
                "size": size,
                "mtime": mtime,
                "url": _pub_url(h, rel_path),
            }

        if search_q:
            results = []
            for dirpath, dirs, files in os.walk(root):
                dirs[:] = [d for d in sorted(dirs) if not d.startswith(".")]
                for fn in sorted(files):
                    if not fn.endswith(".zip"):
                        continue
                    if search_q not in fn.lower():
                        continue
                    abs_p = os.path.join(dirpath, fn)
                    results.append(_file_entry(abs_p, os.path.relpath(abs_p, root)))
            h._send_json(200, {
                "ok": True, "path": "", "search": search_q,
                "dirs": [], "items": results, "count": len(results),
            })
            return

        cur_abs = _safe_rec_path(dir_rel) if dir_rel else root
        if cur_abs is None or not os.path.isdir(cur_abs):
            h._send_json(404, {"ok": False, "error": "dir not found"})
            return
        dirs_out = []
        files_out = []
        for nm in sorted(os.listdir(cur_abs)):
            if nm.startswith("."):
                continue
            abs_p = os.path.join(cur_abs, nm)
            rel = os.path.join(dir_rel, nm) if dir_rel else nm
            if os.path.isdir(abs_p):
                try:
                    cnt = sum(1 for f in os.listdir(abs_p) if f.endswith(".zip"))
                except Exception:
                    cnt = 0
                dirs_out.append({"name": nm, "path": rel.replace(os.sep, "/"), "count": cnt})
            elif nm.endswith(".zip"):
                files_out.append(_file_entry(abs_p, rel))
        h._send_json(200, {
            "ok": True,
            "path": dir_rel.replace(os.sep, "/"),
            "dirs": dirs_out,
            "items": files_out,
            "count": len(dirs_out) + len(files_out),
        })
    except Exception as e:
        h._send_json(500, {"ok": False, "error": str(e)})


@route("GET", "/recordings/upload_progress")
def handle_upload_progress(h, q, payload=None):
    token = _q(q, "token")
    if not _admin_or_session_teacher(h, token):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    safe_name = re.sub(r"[^\w.\-]", "_", _q(q, "filename") or "")
    if not safe_name.endswith(".zip"):
        safe_name = (safe_name or "recording") + ".zip"
    rec_dir = _rec_root()
    part_path = os.path.join(rec_dir, safe_name + ".part")
    dest_path = os.path.join(rec_dir, safe_name)
    if os.path.exists(dest_path):
        h._send_json(200, {"ok": True, "received": os.path.getsize(dest_path), "done": True, "filename": safe_name})
    elif os.path.exists(part_path):
        h._send_json(200, {"ok": True, "received": os.path.getsize(part_path), "done": False, "filename": safe_name})
    else:
        h._send_json(200, {"ok": True, "received": 0, "done": False, "filename": safe_name})


def serve_file(h, rel: str) -> None:
    """GET /recordings/{rel}：支持 Range 断点续传。"""
    rel = str(rel or "").lstrip("/")
    target = _safe_rec_path(rel) if rel else None
    if not rel or target is None or not os.path.isfile(target):
        h.send_response(404)
        h.send_header("Content-Length", "0")
        h.send_header("Connection", "close")
        h.end_headers()
        return
    try:
        file_size = os.stat(target).st_size
    except Exception:
        h.send_response(404)
        h.send_header("Content-Length", "0")
        h.send_header("Connection", "close")
        h.end_headers()
        return

    range_header = h.headers.get("Range")
    if range_header and range_header.lower().startswith("bytes="):
        spec = range_header[6:].strip()
        try:
            if "-" in spec:
                start_str, end_str = spec.split("-", 1)
                start = int(start_str) if start_str else 0
                end = int(end_str) if end_str else (file_size - 1)
            else:
                start = int(spec)
                end = file_size - 1
            start = max(0, min(start, file_size - 1))
            end = max(start, min(end, file_size - 1))
            content_length = end - start + 1
        except Exception:
            start, end, content_length = 0, file_size - 1, file_size
    else:
        start, end, content_length = 0, file_size - 1, file_size

    h.send_response(206 if range_header else 200)
    h.send_header("Content-Type", "application/zip")
    h.send_header("Access-Control-Allow-Origin", "*")
    h.send_header("Cache-Control", "no-store")
    h.send_header("Content-Disposition", f'attachment; filename="{os.path.basename(target)}"')
    h.send_header("Content-Length", str(content_length))
    h.send_header("Accept-Ranges", "bytes")
    if range_header:
        h.send_header("Content-Range", f"bytes {start}-{end}/{file_size}")
    h.send_header("Connection", "close")
    h.end_headers()
    try:
        with open(target, "rb") as f:
            f.seek(start)
            remaining = content_length
            while remaining > 0:
                chunk = f.read(min(64 * 1024, remaining))
                if not chunk:
                    break
                h.wfile.write(chunk)
                remaining -= len(chunk)
    except Exception:
        pass


# ── 上传 / 分片上传 ────────────────────────────────────────────────

@route("POST", "/recordings/upload")
def handle_upload(h, q, payload=None):
    token = _q(q, "token")
    try:
        if not _admin_or_session_teacher(h, token):
            h._send_json(403, {"ok": False, "error": "forbidden"})
            return
        raw = getattr(h, "_raw_body", b"") or b""
        ct = str(h.headers.get("Content-Type") or "")
        filename_q = _q(q, "filename")
        file_bytes = b""
        final_filename = ""

        if "multipart/form-data" in ct:
            boundary = ""
            for part in ct.split(";"):
                part = part.strip()
                if part.startswith("boundary="):
                    boundary = part[len("boundary="):].strip().strip('"')
            if boundary:
                msg = email.message_from_bytes(f"Content-Type: {ct}\r\n\r\n".encode() + raw)
                for mp in msg.walk():
                    cd = mp.get("Content-Disposition", "")
                    if 'name="file"' in cd or "name=file" in cd:
                        file_bytes = mp.get_payload(decode=True) or b""
                        for seg in cd.split(";"):
                            seg = seg.strip()
                            if seg.startswith("filename="):
                                fn = seg[len("filename="):].strip().strip('"').strip("'")
                                if fn:
                                    final_filename = fn
                        break
                if not file_bytes:
                    file_bytes = raw
        else:
            file_bytes = raw

        if not final_filename:
            final_filename = filename_q
        safe_name = re.sub(r"[^\w.\-]", "_", final_filename or "")
        if not safe_name.endswith(".zip"):
            safe_name = (safe_name or "recording") + ".zip"

        rec_dir = _rec_root()
        os.makedirs(rec_dir, exist_ok=True)
        with open(os.path.join(rec_dir, safe_name), "wb") as f:
            f.write(file_bytes)
        h._send_json(200, {
            "ok": True,
            "filename": safe_name,
            "size": len(file_bytes),
            "url": _pub_url(h, safe_name),
        })
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": str(e)})


@route("POST", "/recordings/upload_chunk")
def handle_upload_chunk(h, q, payload=None):
    token = _q(q, "token")
    try:
        if not _any_teacher_ok(h, token):
            h._send_json(403, {"ok": False, "error": "forbidden"})
            return
        filename_q = _q(q, "filename")
        dir_q = _q(q, "dir").strip("/")
        try:
            offset = int(_q(q, "offset") or "0")
        except Exception:
            offset = 0
        try:
            total = int(_q(q, "total") or "0")
        except Exception:
            total = 0

        chunk_data = getattr(h, "_raw_body", b"") or b""
        if not chunk_data:
            h._send_json(400, {"ok": False, "error": "empty_chunk"})
            return

        safe_name = re.sub(r"[^\w.\-]", "_", filename_q or "")
        if not safe_name.endswith(".zip"):
            safe_name = (safe_name or "recording") + ".zip"

        if dir_q:
            rec_dir_abs = _safe_rec_path(dir_q)
            if rec_dir_abs is None:
                h._send_json(400, {"ok": False, "error": "invalid dir"})
                return
        else:
            rec_dir_abs = _rec_root()
        os.makedirs(rec_dir_abs, exist_ok=True)

        dest_path = os.path.join(rec_dir_abs, safe_name)
        part_path = dest_path + ".part"
        with open(part_path, "r+b" if os.path.exists(part_path) else "wb") as f:
            f.seek(offset)
            f.write(chunk_data)

        current_size = os.path.getsize(part_path)
        if total > 0 and current_size >= total:
            if os.path.exists(dest_path):
                os.remove(dest_path)
            os.rename(part_path, dest_path)
            rel_url = f"{dir_q}/{safe_name}" if dir_q else safe_name
            h._send_json(200, {
                "ok": True, "done": True,
                "filename": safe_name,
                "path": rel_url,
                "size": total, "url": _pub_url(h, rel_url),
            })
        else:
            h._send_json(200, {
                "ok": True, "done": False,
                "received": current_size, "total": total,
            })
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": str(e)})
