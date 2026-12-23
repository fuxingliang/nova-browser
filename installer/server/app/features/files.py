# -*- coding: utf-8 -*-
"""教学资料云盘：每个老师一份私有目录，电脑与手机看到同一批文件。

用途（对应教学工作台）：
- 课件（讲题 / 整课 / 课堂讲评）、教案、练习单：HTML / PDF / DOCX
- 题库、错题本、作业台账：JSON

设计：
- 内容存磁盘（NOVA_FILES_DIR，默认 /opt/yunxiang/data/files/<user_no>/<sha256(内容)>.<ext>），
  同内容不同文件名只存一份；数据库只存 path / 大小 / 摘要 / 修改时间，列表很快。
- 路径最多 5 段（与客户端同步上限一致）、不含 ..、不含反斜杠，磁盘文件名用摘要，避免中文与穿越问题。
- **云端是唯一权威副本（cloud-first）**：每份文件有稳定的 `file_id`（改名不变）与递增的 `rev`。
  写入带 `base_rev`（可选）做乐观并发：rev 不符返回 409 conflict，由客户端决定重取或保留冲突副本。
  改名走 `POST /nova/files/move`（只改 path，不动内容块），所有端看到的文件名因此永远一致。
- 每个老师上限 1000 个文件、600MB；单文件 16MB（base64 后约 22MB，http_server 放行 24MB）。
- 手机直接打开 HTML/PDF 用 /nova/files/raw：HTML 带 sandbox CSP，脚本能跑但拿不到本站 localStorage。
"""

from __future__ import annotations

import base64
import binascii
import datetime as _dt
import gzip
import hashlib
import io
import json
import os
import sqlite3
import traceback
import uuid

import features.auth
from core.common import now_iso
from core.routes import route

_MAX_FILES = 1000
_MAX_BYTES = 600 * 1024 * 1024
_MAX_ONE = 16 * 1024 * 1024
_MAX_META = 4000


def _new_file_id() -> str:
    """稳定身份：首次写入分配，之后改名 / 移动都不变。"""
    return uuid.uuid4().hex

_MIME = {
    ".html": "text/html; charset=utf-8",
    ".htm": "text/html; charset=utf-8",
    ".json": "application/json; charset=utf-8",
    ".pdf": "application/pdf",
    ".png": "image/png",
    ".jpg": "image/jpeg",
    ".jpeg": "image/jpeg",
    ".gif": "image/gif",
    ".svg": "image/svg+xml",
    ".txt": "text/plain; charset=utf-8",
    ".csv": "text/csv; charset=utf-8",
    ".docx": "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
    ".pptx": "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    ".mp3": "audio/mpeg",
    ".mp4": "video/mp4",
}

_DOWNLOAD_ONLY = {".docx", ".pptx"}

# 这些是文本类，HTTP 传输时值得 gzip（整课课件 2.2MB → 约 0.7MB，省 2/3）
_GZIP_EXTS = {".html", ".htm", ".svg", ".txt", ".csv", ".json"}


def _root() -> str:
    base = str(os.environ.get("NOVA_FILES_DIR") or "/opt/yunxiang/data/files")
    try:
        os.makedirs(base, exist_ok=True)
    except Exception:
        pass
    return base


def _clean_path(v) -> str:
    p = str(v or "").strip().replace("\\", "/")
    if not p or len(p) > 200:
        return ""
    segs = [s for s in p.split("/") if s]
    if not segs or len(segs) > 5:
        return ""
    for s in segs:
        if s in (".", "..") or any(ord(c) < 32 for c in s):
            return ""
    return "/".join(segs)


def _mime_for(path: str, given: object = "") -> str:
    ext = os.path.splitext(path)[1].lower()
    return _MIME.get(ext) or str(given or "").strip()[:120] or "application/octet-stream"


def _blob_path(user_no: int, path: str, digest: str = "") -> str:
    """内容块路径：按内容摘要命名，同内容只存一份。

    digest 为空时退回旧版命名（sha256(user_no:path)），只为兼容升级前已上传的文件；
    新写入一律带 digest，读取时两种都试。
    """
    ext = os.path.splitext(path)[1].lower()
    if not ext or len(ext) > 12:
        ext = ".bin"
    key = str(digest or "").strip() or hashlib.sha256(f"{int(user_no)}:{path}".encode("utf-8")).hexdigest()
    folder = os.path.join(_root(), str(int(user_no)))
    try:
        os.makedirs(folder, exist_ok=True)
    except Exception:
        pass
    return os.path.join(folder, key + ext)


def _blob_candidates(user_no: int, path: str, digest: str = ""):
    seen = set()
    for key in (digest, ""):
        p = _blob_path(user_no, path, key)
        if p not in seen:
            seen.add(p)
            yield p


def _open_blob(user_no: int, path: str, digest: str = ""):
    for p in _blob_candidates(user_no, path, digest):
        try:
            return open(p, "rb")
        except Exception:
            continue
    return None


def _read_blob(user_no: int, path: str, digest: str = "") -> bytes | None:
    f = _open_blob(user_no, path, digest)
    if f is None:
        return None
    try:
        with f:
            return f.read()
    except Exception:
        return None


def _drop_blob_if_unused(conn, user_no: int, path: str, digest: str) -> None:
    """没人再引用这个摘要时，才删内容块（同内容可能被多个路径共用）。"""
    if not digest:
        return
    try:
        ref = conn.execute(
            "SELECT 1 FROM nova_files WHERE user_no=? AND sha256=? LIMIT 1", (int(user_no), str(digest))
        ).fetchone()
        if ref:
            return
        for p in _blob_candidates(user_no, path, digest):
            try:
                os.remove(p)
            except Exception:
                pass
    except Exception:
        pass


def _user(h, q) -> int:
    try:
        info = features.auth.campus_auth_info(h.server.db_path, h._bearer_token(q))
        return int(info.get("user_no") or 0) if info.get("ok") else 0
    except Exception:
        return 0


def _usage(conn, user_no: int) -> tuple[int, int]:
    cur = conn.execute("SELECT COUNT(*), COALESCE(SUM(size),0) FROM nova_files WHERE user_no=?", (int(user_no),))
    row = cur.fetchone() or [0, 0]
    return int(row[0] or 0), int(row[1] or 0)


def _clean_file_id(v) -> str:
    """稳定身份：只接受 8–64 位十六进制，避免客户端塞任意字符串。"""
    s = str(v or "").strip().lower()
    if not s or len(s) < 8 or len(s) > 64:
        return ""
    if not all(c in "0123456789abcdef" for c in s):
        return ""
    return s


def _int_or_none(v):
    """base_rev：没传就返回 None（不做并发检查）；传了非法值当作 0（必然冲突，让客户端重取）。"""
    if v is None or (isinstance(v, str) and not v.strip()):
        return None
    try:
        return int(v)
    except (TypeError, ValueError):
        return 0


def _tomb_insert(conn, user_no: int, path: str, digest: str = "") -> None:
    """记一条删除墓碑（同一路径重复删除就刷新时间）。"""
    try:
        conn.execute(
            "INSERT OR REPLACE INTO nova_file_tombs(user_no, path, sha256, deleted_at) VALUES(?,?,?,?)",
            (int(user_no), path, str(digest or ""), now_iso()),
        )
    except Exception:
        traceback.print_exc()   # 表还没建好时不阻断删除本身


def _tomb_clear(conn, user_no: int, path: str) -> None:
    """路径又被写回来了（恢复 / 重新生成）：墓碑作废，别的电脑才会重新拿到它。"""
    try:
        conn.execute("DELETE FROM nova_file_tombs WHERE user_no=? AND path=?", (int(user_no), path))
    except Exception:
        traceback.print_exc()


def _parse_meta(raw) -> dict:
    try:
        obj = json.loads(str(raw or "{}"))
        return obj if isinstance(obj, dict) else {}
    except Exception:
        return {}


def _meta_json(v) -> str | None:
    """把 meta（JSON 对象或字符串）规范成 JSON 字符串；超长返回 None。"""
    if isinstance(v, dict):
        s = json.dumps(v, ensure_ascii=False) if v else ""
    else:
        s = str(v or "").strip()
        if not s:
            return ""
        obj = _parse_meta(s)
        s = json.dumps(obj, ensure_ascii=False) if obj else ""
    return s if len(s) <= _MAX_META else None


def _q1(q, name: str) -> str:
    try:
        return str((q.get(name) or [""])[0]).strip()
    except Exception:
        return ""


def _meta_match(meta: dict, q) -> bool:
    """按年级 / 学期 / 学科 / 章节筛选（没传或传 all 表示不限）。

    章节支持前缀：文件记下自己所在节的 id 与整条祖先链（chapter_path），
    于是选「第 3 章」时，3.1 / 3.2 各节的课件也会一起出现。
    """
    for key in ("grade", "term", "subject", "chapter"):
        want = _q1(q, key)
        if not want or want == "all":
            continue
        if key == "chapter":
            cid = str(meta.get("chapter") or "")
            chain = meta.get("chapter_path") or []
            chain = [str(x) for x in chain] if isinstance(chain, list) else []
            if cid != want and want not in chain:
                return False
            continue
        if str(meta.get(key) or "") != want:
            return False
    return True


@route("GET", "/nova/files/list")
def handle_files_list(h, q, payload=None):
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    conn = sqlite3.connect(h.server.db_path)
    try:
        cur = conn.execute(
            "SELECT path, size, sha256, mime, updated_at, meta, file_id, rev FROM nova_files WHERE user_no=? ORDER BY path",
            (user_no,),
        )
        items = []
        for r in (cur.fetchall() or []):
            meta = _parse_meta(r[5])
            if not _meta_match(meta, q):
                continue
            items.append({"path": str(r[0] or ""), "size": int(r[1] or 0), "sha256": str(r[2] or ""),
                          "mime": str(r[3] or ""), "updated_at": str(r[4] or ""), "meta": meta,
                          # cloud-first：客户端按 file_id 认人、按 rev 判断「云端是否变过」
                          "file_id": str(r[6] or ""), "rev": int(r[7] or 1)})
        # 删除墓碑：别的电脑删掉的路径，这台电脑据此把本地那份也删掉，否则会被重新传上来
        deleted = []
        try:
            cut = (_dt.datetime.now().astimezone() - _dt.timedelta(days=180)).isoformat(timespec="seconds")
            rows = conn.execute(
                "SELECT path, sha256, deleted_at FROM nova_file_tombs WHERE user_no=? AND deleted_at>=?",
                (user_no, cut),
            ).fetchall() or []
            for r in rows:
                deleted.append({"path": str(r[0] or ""), "sha256": str(r[1] or ""),
                                "deleted_at": str(r[2] or "")})
        except Exception:
            traceback.print_exc()   # 表还没建好时不影响列表
        count, used = _usage(conn, user_no)
        h._send_json(200, {"ok": True, "items": items, "count": count, "used": used,
                           "deleted": deleted,
                           "limit_files": _MAX_FILES, "limit_bytes": _MAX_BYTES})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("POST", "/nova/files/put")
def handle_files_put(h, q, payload=None):
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    path = _clean_path(body.get("path"))
    if not path:
        h._send_json(400, {"ok": False, "error": "bad_path"})
        return
    raw = str(body.get("content") or "").strip()
    if not raw:
        h._send_json(400, {"ok": False, "error": "empty_content"})
        return
    try:
        data = base64.b64decode(raw, validate=False)
    except (binascii.Error, ValueError):
        h._send_json(400, {"ok": False, "error": "bad_content"})
        return
    size = len(data)
    if size <= 0:
        h._send_json(400, {"ok": False, "error": "empty_content"})
        return
    if size > _MAX_ONE:
        h._send_json(413, {"ok": False, "error": "too_large", "limit": _MAX_ONE})
        return

    digest = hashlib.sha256(data).hexdigest()
    mime = _mime_for(path, body.get("mime"))
    meta_s = _meta_json(body.get("meta"))
    if meta_s is None:
        h._send_json(400, {"ok": False, "error": "meta_too_large"})
        return
    conn = sqlite3.connect(h.server.db_path)
    try:
        want_id = _clean_file_id(body.get("file_id"))
        base_rev = _int_or_none(body.get("base_rev"))

        # 1) 定位现有行：优先按 file_id（稳定身份，改名也不变），否则按 path（旧客户端）
        row = None   # (path, size, sha256, rev, file_id)
        if want_id:
            row = conn.execute(
                "SELECT path, size, sha256, rev, file_id FROM nova_files WHERE user_no=? AND file_id=?",
                (user_no, want_id),
            ).fetchone()
        if row is None:
            by_path = conn.execute(
                "SELECT path, size, sha256, rev, file_id FROM nova_files WHERE user_no=? AND path=?",
                (user_no, path),
            ).fetchone()
            if by_path is not None:
                rid = str(by_path[4] or "")
                # 目标路径已被另一份文件占着：不静默覆盖，让客户端换名
                if want_id and rid and rid != want_id:
                    h._send_json(409, {"ok": False, "error": "path_exists", "path": path, "file_id": rid})
                    return
                row = by_path
        if row is not None and not want_id:
            want_id = str(row[4] or "")
        if not want_id:
            want_id = _new_file_id()

        old_path = str(row[0] or "") if row else path
        old_size = int(row[1] or 0) if row else 0
        old_digest = str(row[2] or "") if row else ""
        old_rev = int(row[3] or 1) if row else 0

        # 2) 乐观并发：带 base_rev 且云端已经变了 → 409，客户端刷新后重试或保留冲突副本
        if row is not None and base_rev is not None and base_rev != old_rev:
            h._send_json(409, {"ok": False, "error": "conflict", "path": old_path,
                               "file_id": want_id, "rev": old_rev,
                               "sha256": old_digest, "size": old_size})
            return

        # 3) 改名：同一个 file_id 换了 path → 云端原子移动，所有端看到同一个文件名
        if row is not None and old_path != path:
            other = conn.execute(
                "SELECT file_id FROM nova_files WHERE user_no=? AND path=?", (user_no, path)
            ).fetchone()
            if other is not None and str(other[0] or "") not in ("", want_id):
                h._send_json(409, {"ok": False, "error": "path_exists", "path": path})
                return

        count, used = _usage(conn, user_no)
        if row is None and count >= _MAX_FILES:
            h._send_json(413, {"ok": False, "error": "too_many_files", "limit": _MAX_FILES})
            return
        if used - old_size + size > _MAX_BYTES:
            h._send_json(413, {"ok": False, "error": "quota_exceeded", "limit": _MAX_BYTES})
            return
        if row is not None and old_path == path and old_digest == digest and old_size == size:
            # 内容与位置都没变：只刷新时间与元数据，rev 不涨（否则别的端会误以为有了新版本）
            conn.execute("UPDATE nova_files SET updated_at=?, meta=? WHERE user_no=? AND file_id=?",
                         (now_iso(), meta_s, user_no, want_id))
            _tomb_clear(conn, user_no, path)   # 文件回来了，撤销删除墓碑
            conn.commit()
            h._send_json(200, {"ok": True, "path": path, "file_id": want_id, "rev": old_rev,
                               "size": size, "sha256": digest, "skipped": True})
            return

        # 内容寻址：同内容不同文件名共用一个内容块，磁盘上只存一份
        target = _blob_path(user_no, path, digest)
        need_write = True
        try:
            need_write = os.path.getsize(target) != size
        except Exception:
            need_write = True
        if need_write:
            tmp = target + ".tmp"
            with open(tmp, "wb") as f:
                f.write(data)
            os.replace(tmp, target)

        new_rev = old_rev + 1 if row is not None else 1
        if row is not None:
            conn.execute(
                "UPDATE nova_files SET path=?, size=?, sha256=?, mime=?, updated_at=?, meta=?, rev=? "
                "WHERE user_no=? AND file_id=?",
                (path, size, digest, mime, now_iso(), meta_s, new_rev, user_no, want_id),
            )
            # 改名后旧路径留墓碑：别的电脑据此把本地旧名字那份移进回收站，再从云端取新名字
            if old_path != path:
                _tomb_insert(conn, user_no, old_path, old_digest)
        else:
            conn.execute(
                "INSERT INTO nova_files(user_no, path, file_id, size, sha256, mime, updated_at, meta, rev) "
                "VALUES(?,?,?,?,?,?,?,?,?)",
                (user_no, path, want_id, size, digest, mime, now_iso(), meta_s, 1),
            )
        _tomb_clear(conn, user_no, path)   # 文件回来了，撤销删除墓碑
        # 老师更新了课件：已经分享给家长的，原地指向新版本（家长不用重新扫码，也不会多出一条）
        _refresh_parent_shares(conn, user_no, want_id, path, digest, size, mime, data)
        # 共享到备课组 / 本年级 / 全校的：我的那条共享记录也跟着换到新版本（改名也同步文件名）
        drop_shared = _sync_shared_on_put(conn, user_no, old_digest, digest, path,
                                          size, mime, data, _parse_meta(meta_s))
        conn.commit()
        for shared_blob in drop_shared:
            try:
                os.remove(shared_blob)
            except Exception:
                pass
        # 旧内容块 / 旧版路径哈希块：没人再引用就删掉，避免重复占空间
        if old_digest and old_digest != digest:
            _drop_blob_if_unused(conn, user_no, old_path, old_digest)
        if old_path == path:
            legacy = _blob_path(user_no, path)
            if legacy != target:
                try:
                    os.remove(legacy)
                except Exception:
                    pass
        h._send_json(200, {"ok": True, "path": path, "file_id": want_id, "rev": new_rev,
                           "size": size, "sha256": digest})
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("POST", "/nova/files/move")
def handle_files_move(h, q, payload=None):
    """改名 / 移动：按 file_id 只改 path，不动内容块，所有端的文件名因此保持一致。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    file_id = _clean_file_id(body.get("file_id"))
    to_path = _clean_path(body.get("to_path") or body.get("path"))
    if not file_id:
        h._send_json(400, {"ok": False, "error": "bad_file_id"})
        return
    if not to_path:
        h._send_json(400, {"ok": False, "error": "bad_path"})
        return
    conn = sqlite3.connect(h.server.db_path)
    try:
        row = conn.execute(
            "SELECT path, sha256, rev, size, mime FROM nova_files WHERE user_no=? AND file_id=?", (user_no, file_id)
        ).fetchone()
        if not row:
            h._send_json(404, {"ok": False, "error": "not_found"})
            return
        old_path = str(row[0] or "")
        digest = str(row[1] or "")
        rev = int(row[2] or 1)
        if old_path == to_path:
            h._send_json(200, {"ok": True, "path": to_path, "file_id": file_id, "rev": rev})
            return
        other = conn.execute(
            "SELECT file_id FROM nova_files WHERE user_no=? AND path=?", (user_no, to_path)
        ).fetchone()
        if other is not None and str(other[0] or "") != file_id:
            h._send_json(409, {"ok": False, "error": "path_exists", "path": to_path})
            return
        new_rev = rev + 1
        conn.execute(
            "UPDATE nova_files SET path=?, rev=?, updated_at=? WHERE user_no=? AND file_id=?",
            (to_path, new_rev, now_iso(), user_no, file_id),
        )
        # 改名 / 改扩展名：家长分享里的文件名跟着改（内容与 share_id 都不变）
        try:
            data = _read_blob(user_no, to_path, digest)
        except Exception:
            data = None
        _refresh_parent_shares(conn, user_no, file_id, to_path, digest,
                               int(row[3] or 0), str(row[4] or ""), data)
        # 共享库里的文件名 / 所在文件夹跟着改（内容没变，不动 shared_id）
        _sync_shared_on_put(conn, user_no, digest, digest, to_path,
                            int(row[3] or 0), str(row[4] or ""), None, {})
        _tomb_insert(conn, user_no, old_path, digest)   # 旧名字作废，别的电脑据此本地改名
        _tomb_clear(conn, user_no, to_path)
        conn.commit()
        h._send_json(200, {"ok": True, "path": to_path, "file_id": file_id, "rev": new_rev})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("POST", "/nova/files/delete")
def handle_files_delete(h, q, payload=None):
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    file_id = _clean_file_id(body.get("file_id"))
    path = _clean_path(body.get("path"))
    if not path and not file_id:
        h._send_json(400, {"ok": False, "error": "bad_path"})
        return
    conn = sqlite3.connect(h.server.db_path)
    try:
        if file_id:
            row = conn.execute(
                "SELECT path, sha256, file_id FROM nova_files WHERE user_no=? AND file_id=?", (user_no, file_id)
            ).fetchone()
        else:
            row = conn.execute(
                "SELECT path, sha256, file_id FROM nova_files WHERE user_no=? AND path=?", (user_no, path)
            ).fetchone()
        if row:
            path = str(row[0] or path)
        digest = str((row or ["", "", ""])[1] or "")
        fid = str((row or ["", "", ""])[2] or file_id or "")
        # 老师的课件删了：家长那边同步隐藏（恢复后重新上传会自动再显示）
        if fid:
            conn.execute(
                "UPDATE nova_parent_files SET active=0, updated_at=? "
                "WHERE owner_user_no=? AND file_id=?",
                (now_iso(), user_no, fid),
            )
        elif digest:
            conn.execute(
                "UPDATE nova_parent_files SET active=0, updated_at=? "
                "WHERE owner_user_no=? AND COALESCE(file_id,'')='' AND sha256=?",
                (now_iso(), user_no, digest),
            )
        if row:
            if file_id:
                conn.execute("DELETE FROM nova_files WHERE user_no=? AND file_id=?", (user_no, file_id))
            else:
                conn.execute("DELETE FROM nova_files WHERE user_no=? AND path=?", (user_no, path))
            # 同内容可能还被别的文件名引用，只有没人用了才删内容块
            _drop_blob_if_unused(conn, user_no, path, digest)
            legacy = _blob_path(user_no, path)
            try:
                os.remove(legacy)
            except Exception:
                pass
        elif file_id:
            # 按 id 删但云端已经没有了：不必写墓碑（没有路径可记）
            conn.commit()
            h._send_json(200, {"ok": True, "deleted": False, "file_id": file_id})
            return
        # 云端这条记录在不在都记墓碑：别的电脑上可能还留着这份文件，
        # 不记的话它下次同步又会把文件传回来，删了等于没删
        _tomb_insert(conn, user_no, path, digest)
        conn.commit()
        h._send_json(200, {"ok": True, "deleted": bool(row), "path": path, "file_id": file_id})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


def _lookup(h, user_no: int, path: str) -> dict | None:
    conn = sqlite3.connect(h.server.db_path)
    try:
        cur = conn.execute(
            "SELECT path, size, sha256, mime, updated_at, meta, file_id, rev FROM nova_files WHERE user_no=? AND path=?",
            (user_no, path),
        )
        row = cur.fetchone()
        if not row:
            return None
        return {"path": str(row[0] or ""), "size": int(row[1] or 0), "sha256": str(row[2] or ""),
                "mime": str(row[3] or ""), "updated_at": str(row[4] or ""), "meta": _parse_meta(row[5]),
                "file_id": str(row[6] or ""), "rev": int(row[7] or 1)}
    finally:
        conn.close()


@route("GET", "/nova/files/get")
def handle_files_get(h, q, payload=None):
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    path = _clean_path((q.get("path") or [""])[0])
    if not path:
        h._send_json(400, {"ok": False, "error": "bad_path"})
        return
    item = _lookup(h, user_no, path)
    if not item:
        h._send_json(404, {"ok": False, "error": "not_found"})
        return
    data = _read_blob(user_no, path, item["sha256"])
    if data is None:
        h._send_json(404, {"ok": False, "error": "not_found"})
        return
    h._send_json(200, {"ok": True, "path": path, "mime": item["mime"],
                       "sha256": item["sha256"], "updated_at": item["updated_at"],
                       "meta": item["meta"], "file_id": item["file_id"], "rev": item["rev"],
                       "content": base64.b64encode(data).decode("ascii")})


@route("POST", "/nova/files/meta")
def handle_files_meta(h, q, payload=None):
    """只改元数据（年级 / 学期 / 学科 / 章节 / 知识点），手机端归类用。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    path = _clean_path(body.get("path"))
    if not path:
        h._send_json(400, {"ok": False, "error": "bad_path"})
        return
    meta_s = _meta_json(body.get("meta"))
    if meta_s is None:
        h._send_json(400, {"ok": False, "error": "meta_too_large"})
        return
    conn = sqlite3.connect(h.server.db_path)
    try:
        cur = conn.execute(
            "UPDATE nova_files SET meta=?, updated_at=? WHERE user_no=? AND path=?",
            (meta_s, now_iso(), user_no, path),
        )
        if int(cur.rowcount or 0) < 1:
            h._send_json(404, {"ok": False, "error": "not_found"})
            return
        conn.commit()
        h._send_json(200, {"ok": True, "path": path, "meta": _parse_meta(meta_s)})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("GET", "/nova/files/raw")
def handle_files_raw(h, q, payload=None):
    """直接给浏览器看/下载（手机端点开课件、PDF、图片）。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_text(403, "登录已失效，请重新打开 Nova 手机端。", "text/plain; charset=utf-8")
        return
    path = _clean_path((q.get("path") or [""])[0])
    item = _lookup(h, user_no, path) if path else None
    if not item:
        h._send_text(404, "文件不存在或已被删除。", "text/plain; charset=utf-8")
        return
    f = _open_blob(user_no, path, item["sha256"])
    if f is None:
        h._send_text(404, "文件不存在或已被删除。", "text/plain; charset=utf-8")
        return
    ext = os.path.splitext(path)[1].lower()
    dl = str((q.get("dl") or [""])[0]) == "1" or ext in _DOWNLOAD_ONLY
    name = path.split("/")[-1]
    # 文本类按 gzip 边读边压（不占 Content-Length）：手机 / 浏览器打开课件的流量省约 2/3
    compress = ext in _GZIP_EXTS and h._accept_gzip()
    try:
        h.send_response(200)
        h.send_header("Content-Type", item["mime"] or "application/octet-stream")
        h.send_header("Cache-Control", "no-store")
        if ext in (".html", ".htm", ".svg"):
            # 脚本照常运行，但运行在沙箱里，拿不到本站的 localStorage / Cookie
            h.send_header("Content-Security-Policy", "sandbox allow-scripts allow-popups allow-forms allow-modals")
        disp = "attachment" if dl else "inline"
        try:
            from urllib.parse import quote
            h.send_header("Content-Disposition", f"{disp}; filename*=UTF-8''{quote(name)}")
        except Exception:
            h.send_header("Content-Disposition", disp)
        if compress:
            h.send_header("Content-Encoding", "gzip")
            h.send_header("Vary", "Accept-Encoding")
        else:
            h.send_header("Content-Length", str(int(item["size"] or 0)))
        h.send_header("Connection", "close")
        h.end_headers()
        if compress:
            with gzip.GzipFile(fileobj=h.wfile, mode="wb", compresslevel=6, mtime=0) as gz:
                while True:
                    buf = f.read(64 * 1024)
                    if not buf:
                        break
                    gz.write(buf)
        else:
            while True:
                buf = f.read(64 * 1024)
                if not buf:
                    break
                h.wfile.write(buf)
    except Exception:
        pass
    finally:
        try:
            f.close()
        except Exception:
            pass


# ═══════════════════════ 共享资源（备课组 / 本年级 / 全校）═══════════════════════
# 设计：
# - 内容按 sha256 去重：同一份课件被多位老师共享，磁盘只存一份（<root>/_shared/<sha>.<ext>）；
# - 可见范围按资源算，不按文件夹：group = 同校同年级同科目；grade = 同校同年级；school = 同校；
# - 私有目录完全不动：共享只是把内容另存一份到共享区，取消共享不影响老师自己的文件；
# - 取消共享只删"我共享过"的记录，谁都不共享了才删内容块；跨校永远不可见。

_MAX_SHARED_FILES = 20000
_MAX_SHARED_BYTES = 20 * 1024 * 1024 * 1024      # 每校 20GB（按去重后的内容计）
_SHARED_SCOPES = ("group", "grade", "school")
_SHARED_VIEWABLE = {".html", ".htm", ".pdf", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".txt", ".csv"}


def _shared_root() -> str:
    base = os.path.join(_root(), "_shared")
    try:
        os.makedirs(base, exist_ok=True)
    except Exception:
        pass
    return base


def _shared_blob_path(digest: str, name: str) -> str:
    ext = os.path.splitext(str(name or ""))[1].lower()
    if not ext or len(ext) > 12:
        ext = ".bin"
    return os.path.join(_shared_root(), str(digest) + ext)


def _shared_ctx(conn, user_no: int) -> tuple[str, dict]:
    """共享视角：学校 + 任教/职务范围（复用成绩那套组织模型）。"""
    try:
        from features.scores import _nova_org_of, _nova_scope
        return str(_nova_org_of(conn, user_no) or ""), _nova_scope(conn, int(user_no))
    except Exception:
        return "", {"user_no": int(user_no), "teaching": set(), "lead_pairs": set(),
                    "grades": set(), "school_all": False}


def _shared_can_manage(scope: dict, grade: str, subject: str) -> bool:
    """能否整理/下架：教务干事、年级教学干事、本科目备课组长。"""
    if scope.get("school_all"):
        return True
    if grade and grade in (scope.get("grades") or set()):
        return True
    if grade and subject and (grade, subject) in (scope.get("lead_pairs") or set()):
        return True
    return False


def _shared_visible(item: dict, user_no: int, org: str, scope: dict, mine: bool = False) -> bool:
    """mine = 我当前是否仍是这份资源的共享者（取消共享后就不再是）。
    owner 只代表"第一个共享的人"，不代表现在还共享着。"""
    if not org or item["org"] != org:
        return False
    if mine:
        return True
    if item["status"] != "active":
        return _shared_can_manage(scope, item["grade"] or item["g_grade"], item["subject"] or item["g_subject"])
    if scope.get("school_all"):
        return True
    sc = item["scope"]
    if sc == "school":
        return True
    grades = scope.get("grades") or set()
    pairs = (scope.get("teaching") or set()) | (scope.get("lead_pairs") or set())
    if sc == "grade":
        g = item["grade"] or item["g_grade"]
        return (not g) or g in grades or any(x == g for x, _ in pairs)
    return item["g_grade"] in grades or (item["g_grade"], item["g_subject"]) in pairs


def _shared_is_sharer(conn, shared_id: str, user_no: int) -> bool:
    return conn.execute(
        "SELECT 1 FROM nova_shared_sharers WHERE shared_id=? AND user_no=?", (str(shared_id or ""), int(user_no))
    ).fetchone() is not None


_SHARED_COLS = (
    "s.shared_id, s.sha256, s.size, s.mime, COALESCE(s.name,''), COALESCE(s.title,''), "
    "COALESCE(s.kind,''), COALESCE(s.grade,''), COALESCE(s.subject,''), COALESCE(s.chapter,''), "
    "COALESCE(s.scope,'group'), COALESCE(s.group_grade,''), COALESCE(s.group_subject,''), "
    "s.owner_user_no, s.downloads, COALESCE(s.status,'active'), COALESCE(s.meta,''), "
    "COALESCE(s.created_at,''), COALESCE(s.updated_at,''), COALESCE(u.real_name,''), "
    "COALESCE(s.org_code,'')"
)


def _shared_item(r, sharers: int = 0) -> dict:
    name = str(r[4] or "")
    ext = os.path.splitext(name)[1].lower()
    scope = str(r[10] or "group")
    return {
        "shared_id": str(r[0] or ""), "sha256": str(r[1] or ""), "size": int(r[2] or 0),
        "mime": str(r[3] or ""), "name": name, "title": str(r[5] or "") or name,
        "kind": str(r[6] or ""), "grade": str(r[7] or ""), "subject": str(r[8] or ""),
        "chapter": str(r[9] or ""), "scope": scope,
        "scope_label": {"group": "备课组", "grade": "本年级", "school": "全校"}.get(scope, scope),
        "g_grade": str(r[11] or ""), "g_subject": str(r[12] or ""),
        "owner": int(r[13] or 0), "downloads": int(r[14] or 0), "status": str(r[15] or "active"),
        "meta": _parse_meta(r[16]), "created_at": str(r[17] or ""), "updated_at": str(r[18] or ""),
        "owner_name": str(r[19] or ""), "org": str(r[20] or ""),
        "sharers": int(sharers or 0), "ext": ext,
        "viewable": ext in _SHARED_VIEWABLE,
    }


def _shared_row(conn, shared_id: str) -> dict | None:
    r = conn.execute(
        f"SELECT {_SHARED_COLS} FROM nova_shared_files s LEFT JOIN users u ON u.user_no=s.owner_user_no "
        "WHERE s.shared_id=?", (str(shared_id or ""),),
    ).fetchone()
    return _shared_item(r) if r else None


def _sync_shared_on_put(conn, user_no: int, old_digest: str, digest: str, path: str,
                        size: int, mime: str, data: bytes | None, meta: dict) -> list[str]:
    """老师更新了已共享到备课组的课件：把「我」的共享记录跟着迁到新内容。

    共享资源按「内容指纹 + 范围」去重，所以内容一变就按新内容建一条（别人共享过同内容会自动合并），
    再把我的共享身份迁过去；旧的一条没人共享了就删掉。别人共享的旧版本不受影响，去重语义不变。
    返回提交后可删除的旧内容块路径。
    """
    drop: list[str] = []
    old_sha = str(old_digest or "")
    new_sha = str(digest or "")
    if not new_sha:
        return drop
    rows = conn.execute(
        "SELECT s.shared_id, s.org_code, s.sha256, s.size, s.name, s.title, s.kind, s.grade, "
        "s.subject, s.chapter, s.scope, s.group_grade, s.group_subject, s.meta "
        "FROM nova_shared_files s JOIN nova_shared_sharers sh ON sh.shared_id=s.shared_id "
        "WHERE sh.user_no=? AND s.sha256 IN (?, ?)",
        (int(user_no), old_sha, new_sha),
    ).fetchall() or []
    if not rows:
        return drop
    name = str(path or "").split("/")[-1]
    folder = (str(path or "").rsplit("/", 1)[0] if "/" in str(path or "") else "")[:160]
    new_meta_extra = {}
    for key in ("grade", "subject", "textbook", "chapter", "chapter_name", "kind", "title"):
        val = str(meta.get(key) or "").strip()
        if val:
            new_meta_extra[key] = val[:160]
    t = now_iso()
    for r in rows:
        sid = str(r[0] or "")
        org = str(r[1] or "")
        sha = str(r[2] or "")
        old_size = int(r[3] or 0)
        old_name = str(r[4] or "")
        old_title = str(r[5] or "")
        kind = str(r[6] or "")
        grade = str(r[7] or "")
        subject = str(r[8] or "")
        chapter = str(r[9] or "")
        scope = str(r[10] or "group")
        g_grade = str(r[11] or "")
        g_subject = str(r[12] or "")
        meta_s = str(r[13] or "")
        if sha == new_sha:
            # 内容没变（改名 / 移动）：只把共享库里我的那条文件名与所在文件夹同步过去
            m = _parse_meta(meta_s)
            if folder:
                m["folder"] = folder
            conn.execute(
                "UPDATE nova_shared_files SET name=?, meta=?, updated_at=? WHERE shared_id=?",
                (name or old_name, json.dumps(m, ensure_ascii=False), t, sid),
            )
            continue
        new_sid = hashlib.sha1(
            f"{org}|{new_sha}|{scope}|{g_grade}|{g_subject}".encode("utf-8")
        ).hexdigest()[:20]
        new_exists = conn.execute(
            "SELECT 1 FROM nova_shared_files WHERE shared_id=? AND org_code=?", (new_sid, org)
        ).fetchone() is not None
        if not new_exists:
            # 共享库配额不够就保持旧版本，等老师腾出空间或重新共享时再更新
            count, used = conn.execute(
                "SELECT COUNT(*), COALESCE(SUM(size),0) FROM nova_shared_files WHERE org_code=?", (org,)
            ).fetchone() or (0, 0)
            sharers_left = int((conn.execute(
                "SELECT COUNT(*) FROM nova_shared_sharers WHERE shared_id=?", (sid,)
            ).fetchone() or [0])[0] or 0)
            will_drop = sharers_left <= 1
            if int(count or 0) - (1 if will_drop else 0) >= _MAX_SHARED_FILES:
                continue
            if int(used or 0) - (old_size if will_drop else 0) + int(size or 0) > _MAX_SHARED_BYTES:
                continue
        new_meta = dict(_parse_meta(meta_s))
        new_meta.update(new_meta_extra)
        if folder:
            new_meta["folder"] = folder
        new_title = str(new_meta.get("title") or old_title or name).strip()[:120] or name
        if data:
            dst = _shared_blob_path(new_sha, name)
            if not os.path.exists(dst):
                try:
                    tmp = dst + ".tmp"
                    with open(tmp, "wb") as f:
                        f.write(data)
                    os.replace(tmp, dst)
                except Exception:
                    pass
        conn.execute(
            "INSERT INTO nova_shared_files(shared_id, org_code, sha256, size, mime, name, title, kind, "
            "grade, subject, chapter, scope, group_grade, group_subject, owner_user_no, downloads, status, "
            "meta, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,0,'active',?,?,?) "
            "ON CONFLICT(shared_id) DO UPDATE SET updated_at=excluded.updated_at, status='active', "
            "  title=CASE WHEN COALESCE(nova_shared_files.title,'')='' THEN excluded.title ELSE nova_shared_files.title END, "
            "  kind=CASE WHEN COALESCE(nova_shared_files.kind,'')='' THEN excluded.kind ELSE nova_shared_files.kind END",
            (new_sid, org, new_sha, int(size or 0), str(mime or ""), name, new_title,
             str(new_meta.get("kind") or kind or ""), str(new_meta.get("grade") or grade or ""),
             str(new_meta.get("subject") or subject or ""), str(new_meta.get("chapter") or chapter or ""),
             scope, g_grade, g_subject, int(user_no),
             json.dumps(new_meta, ensure_ascii=False), t, t),
        )
        conn.execute(
            "INSERT OR IGNORE INTO nova_shared_sharers(shared_id, user_no, created_at) VALUES(?,?,?)",
            (new_sid, int(user_no), t),
        )
        conn.execute(
            "DELETE FROM nova_shared_sharers WHERE shared_id=? AND user_no=?", (sid, int(user_no))
        )
        left = int((conn.execute(
            "SELECT COUNT(*) FROM nova_shared_sharers WHERE shared_id=?", (sid,)
        ).fetchone() or [0])[0] or 0)
        if left == 0:
            conn.execute("DELETE FROM nova_shared_files WHERE shared_id=?", (sid,))
            still = conn.execute(
                "SELECT COUNT(*) FROM nova_shared_files WHERE sha256=?", (sha,)
            ).fetchone() or [0]
            if int(still[0] or 0) == 0 and sha:
                drop.append(_shared_blob_path(sha, old_name))
    return drop


def _shared_safe_name(name: object) -> str:
    s = str(name or "").strip().replace("\\", "/").split("/")[-1]
    s = "".join(ch for ch in s if ord(ch) >= 32).strip()
    return s[:80] or "共享文件"


def _shared_meta_from(body: dict, item: dict | None = None) -> dict:
    meta = dict(item["meta"]) if item else {}
    for key in ("grade", "term", "subject", "chapter", "chapter_name", "kind", "title", "textbook",
                "folder", "folder_name"):
        val = str(body.get(key) or "").strip()
        if val:
            meta[key] = val[:160]
    if item:
        for key in ("grade", "subject", "chapter", "kind"):
            if not str(meta.get(key) or "") and item.get(key):
                meta[key] = item[key]
    return meta


@route("POST", "/nova/files/share")
def handle_files_share(h, q, payload=None):
    """把私有资料共享到 备课组 / 本年级 / 全校（同内容自动去重）。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    path = _clean_path(body.get("path"))
    scope = str(body.get("scope") or "group").strip().lower()
    if not path:
        h._send_json(400, {"ok": False, "error": "bad_path"})
        return
    if scope not in _SHARED_SCOPES:
        h._send_json(400, {"ok": False, "error": "bad_scope"})
        return
    conn = sqlite3.connect(h.server.db_path)
    try:
        cur = conn.execute(
            "SELECT path, size, sha256, mime, updated_at, meta FROM nova_files WHERE user_no=? AND path=?",
            (user_no, path),
        )
        row = cur.fetchone()
        if not row:
            h._send_json(404, {"ok": False, "error": "not_found"})
            return
        org, scope_ctx = _shared_ctx(conn, user_no)
        if not org:
            h._send_json(400, {"ok": False, "error": "no_org"})
            return
        meta = _parse_meta(row[5])
        grade = str(body.get("grade") or meta.get("grade") or "").strip()[:20]
        subject = str(body.get("subject") or meta.get("subject") or "").strip()[:60]
        chapter = str(body.get("chapter") or meta.get("chapter") or "").strip()[:80]
        kind = str(body.get("kind") or meta.get("kind") or "").strip()[:40]
        title = str(body.get("title") or meta.get("title") or "").strip()[:120] or path.split("/")[-1]
        g_grade = grade if scope == "group" else ""
        g_subject = subject if scope == "group" else ""
        if scope == "group" and (not g_grade or not g_subject):
            h._send_json(400, {"ok": False, "error": "need_grade_subject"})
            return
        if scope == "grade" and not grade:
            h._send_json(400, {"ok": False, "error": "need_grade"})
            return
        digest = str(row[2] or "")
        if not digest:
            h._send_json(400, {"ok": False, "error": "file_not_synced"})
            return
        src_data = _read_blob(user_no, path, digest)
        if src_data is None:
            h._send_json(404, {"ok": False, "error": "file_missing"})
            return

        count, used = conn.execute(
            "SELECT COUNT(*), COALESCE(SUM(size),0) FROM nova_shared_files WHERE org_code=?", (org,)
        ).fetchone() or (0, 0)
        sid = hashlib.sha1(f"{org}|{digest}|{scope}|{g_grade}|{g_subject}".encode("utf-8")).hexdigest()[:20]
        existed = conn.execute(
            "SELECT 1 FROM nova_shared_files WHERE shared_id=?", (sid,)
        ).fetchone() is not None
        if not existed:
            if int(count or 0) >= _MAX_SHARED_FILES:
                h._send_json(413, {"ok": False, "error": "too_many_files", "limit": _MAX_SHARED_FILES})
                return
            if int(used or 0) + int(row[1] or 0) > _MAX_SHARED_BYTES:
                h._send_json(413, {"ok": False, "error": "quota_exceeded", "limit": _MAX_SHARED_BYTES})
                return

        dst = _shared_blob_path(digest, path)
        if not os.path.exists(dst):
            tmp = dst + ".tmp"
            with open(tmp, "wb") as f:
                f.write(src_data)
            os.replace(tmp, dst)

        t = now_iso()
        shared_meta = _shared_meta_from(body, {"meta": meta, "grade": grade, "subject": subject,
                                               "chapter": chapter, "kind": kind})
        # 记下发布者所在的文件夹：别人「存到我的库」时按原目录还原，目录结构才不会丢
        if not str(shared_meta.get("folder") or "").strip() and "/" in path:
            shared_meta["folder"] = path.rsplit("/", 1)[0][:160]
        meta_s = json.dumps(shared_meta, ensure_ascii=False)
        conn.execute(
            "INSERT INTO nova_shared_files(shared_id, org_code, sha256, size, mime, name, title, kind, grade, "
            "subject, chapter, scope, group_grade, group_subject, owner_user_no, downloads, status, meta, "
            "created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,0,'active',?,?,?) "
            "ON CONFLICT(shared_id) DO UPDATE SET updated_at=excluded.updated_at, "
            "  title=CASE WHEN COALESCE(nova_shared_files.title,'')='' THEN excluded.title ELSE nova_shared_files.title END, "
            "  kind=CASE WHEN COALESCE(nova_shared_files.kind,'')='' THEN excluded.kind ELSE nova_shared_files.kind END, "
            "  status='active'",
            (sid, org, digest, int(row[1] or 0), str(row[3] or ""), path.split("/")[-1], title, kind,
             grade, subject, chapter, scope, g_grade, g_subject, user_no, meta_s, t, t),
        )
        conn.execute(
            "INSERT OR IGNORE INTO nova_shared_sharers(shared_id, user_no, created_at) VALUES(?,?,?)",
            (sid, user_no, t),
        )
        conn.commit()
        h._send_json(200, {"ok": True, "shared_id": sid, "scope": scope, "deduped": existed,
                           "scope_label": {"group": "备课组", "grade": "本年级", "school": "全校"}.get(scope, scope)})
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("POST", "/nova/files/share/revoke")
def handle_files_share_revoke(h, q, payload=None):
    """取消共享：只删"我共享过"；谁都不共享了才删除内容块。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    sid = str(body.get("shared_id") or "").strip()
    conn = sqlite3.connect(h.server.db_path)
    try:
        item = _shared_row(conn, sid)
        if not item:
            h._send_json(404, {"ok": False, "error": "not_found"})
            return
        org, scope_ctx = _shared_ctx(conn, user_no)
        if item["org"] != org:
            h._send_json(404, {"ok": False, "error": "not_found"})
            return
        mine = conn.execute(
            "SELECT 1 FROM nova_shared_sharers WHERE shared_id=? AND user_no=?", (sid, user_no)
        ).fetchone() is not None
        if not mine and not _shared_can_manage(scope_ctx, item["grade"] or item["g_grade"],
                                               item["subject"] or item["g_subject"]):
            h._send_json(403, {"ok": False, "error": "not_allowed"})
            return
        if mine:
            conn.execute("DELETE FROM nova_shared_sharers WHERE shared_id=? AND user_no=?", (sid, user_no))
        left = int((conn.execute(
            "SELECT COUNT(*) FROM nova_shared_sharers WHERE shared_id=?", (sid,)
        ).fetchone() or [0])[0] or 0)
        if left == 0 or not mine:
            conn.execute("DELETE FROM nova_shared_files WHERE shared_id=?", (sid,))
            conn.commit()
            still = conn.execute(
                "SELECT COUNT(*) FROM nova_shared_files WHERE sha256=?", (item["sha256"],)
            ).fetchone() or [0]
            if int(still[0] or 0) == 0:
                try:
                    os.remove(_shared_blob_path(item["sha256"], item["name"]))
                except Exception:
                    pass
        else:
            conn.commit()
        h._send_json(200, {"ok": True, "removed": 1, "remaining": left})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("POST", "/nova/files/share/revoke_batch")
def handle_files_share_revoke_batch(h, q, payload=None):
    """批量取消共享（整文件夹用）：只撤「我」的共享记录，别人的同内容共享不动。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    ids = body.get("shared_ids")
    if not isinstance(ids, list):
        h._send_json(400, {"ok": False, "error": "bad_request"})
        return
    sids: list[str] = []
    for x in ids[:200]:
        s = str(x or "").strip()
        if s and s not in sids:
            sids.append(s)
    conn = sqlite3.connect(h.server.db_path)
    removed = 0
    skipped = 0
    try:
        org, _scope = _shared_ctx(conn, user_no)
        for sid in sids:
            item = _shared_row(conn, sid)
            if not item or item["org"] != org:
                skipped += 1
                continue
            mine = conn.execute(
                "SELECT 1 FROM nova_shared_sharers WHERE shared_id=? AND user_no=?", (sid, user_no)
            ).fetchone() is not None
            if not mine:
                skipped += 1
                continue
            conn.execute("DELETE FROM nova_shared_sharers WHERE shared_id=? AND user_no=?", (sid, user_no))
            left = int((conn.execute(
                "SELECT COUNT(*) FROM nova_shared_sharers WHERE shared_id=?", (sid,)
            ).fetchone() or [0])[0] or 0)
            if left == 0:
                conn.execute("DELETE FROM nova_shared_files WHERE shared_id=?", (sid,))
                still = conn.execute(
                    "SELECT COUNT(*) FROM nova_shared_files WHERE sha256=?", (item["sha256"],)
                ).fetchone() or [0]
                if int(still[0] or 0) == 0:
                    try:
                        os.remove(_shared_blob_path(item["sha256"], item["name"]))
                    except Exception:
                        pass
            removed += 1
        conn.commit()
        h._send_json(200, {"ok": True, "removed": removed, "skipped": skipped})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("POST", "/nova/files/share/manage")
def handle_files_share_manage(h, q, payload=None):
    """整理共享资源：改标签、下架/恢复（创建者或备课组长/年级干事/教务干事）。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    sid = str(body.get("shared_id") or "").strip()
    action = str(body.get("action") or "update").strip().lower()
    conn = sqlite3.connect(h.server.db_path)
    try:
        item = _shared_row(conn, sid)
        if not item:
            h._send_json(404, {"ok": False, "error": "not_found"})
            return
        org, scope_ctx = _shared_ctx(conn, user_no)
        if item["org"] != org:
            h._send_json(404, {"ok": False, "error": "not_found"})
            return
        allowed = _shared_is_sharer(conn, sid, user_no) or _shared_can_manage(
            scope_ctx, item["grade"] or item["g_grade"], item["subject"] or item["g_subject"])
        if not allowed:
            h._send_json(403, {"ok": False, "error": "not_allowed"})
            return
        t = now_iso()
        if action in ("hide", "show"):
            conn.execute("UPDATE nova_shared_files SET status=?, updated_at=? WHERE shared_id=?",
                         ("hidden" if action == "hide" else "active", t, sid))
        else:
            fields = {}
            for key in ("title", "kind", "grade", "subject", "chapter"):
                if key in body:
                    fields[key] = str(body.get(key) or "").strip()[:120]
            if not fields:
                h._send_json(400, {"ok": False, "error": "nothing_to_update"})
                return
            sets = ", ".join(f"{k}=?" for k in fields)
            conn.execute(f"UPDATE nova_shared_files SET {sets}, updated_at=? WHERE shared_id=?",
                         list(fields.values()) + [t, sid])
        conn.commit()
        h._send_json(200, {"ok": True, "status": "hidden" if action == "hide"
                           else ("active" if action == "show" else item["status"])})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("GET", "/nova/files/shared")
def handle_files_shared(h, q, payload=None):
    """我可见的共享资源（按 年级 / 科目 / 类型 / 关键词 过滤）。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    conn = sqlite3.connect(h.server.db_path)
    try:
        org, scope_ctx = _shared_ctx(conn, user_no)
        if not org:
            h._send_json(200, {"ok": True, "items": [], "org_code": "", "org_name": ""})
            return
        rows = conn.execute(
            f"SELECT {_SHARED_COLS} FROM nova_shared_files s LEFT JOIN users u ON u.user_no=s.owner_user_no "
            "WHERE s.org_code=? ORDER BY s.updated_at DESC LIMIT 2000", (org,),
        ).fetchall() or []
        counts = {str(r[0] or ""): int(r[1] or 0) for r in (conn.execute(
            "SELECT shared_id, COUNT(*) FROM nova_shared_sharers GROUP BY shared_id"
        ).fetchall() or [])}
        mine_ids = {str(r[0] or "") for r in (conn.execute(
            "SELECT shared_id FROM nova_shared_sharers WHERE user_no=?", (user_no,)
        ).fetchall() or [])}
        want_grade = _q1(q, "grade")
        want_subject = _q1(q, "subject")
        want_kind = _q1(q, "kind")
        want_scope = _q1(q, "scope")
        keyword = _q1(q, "keyword").lower()
        items = []
        for r in rows:
            it = _shared_item(r, counts.get(str(r[0] or ""), 0))
            mine = str(r[0] or "") in mine_ids
            if not _shared_visible(it, user_no, org, scope_ctx, mine):
                continue
            if want_grade and want_grade != "all" and it["grade"] != want_grade:
                continue
            if want_subject and want_subject != "all" and it["subject"] != want_subject:
                continue
            if want_kind and want_kind != "all" and it["kind"] != want_kind:
                continue
            if want_scope and want_scope != "all" and it["scope"] != want_scope:
                continue
            if keyword:
                blob = " ".join([it["title"], it["name"], it["chapter"], it["owner_name"],
                                 it["subject"], it["grade"]]).lower()
                if keyword not in blob:
                    continue
            it["mine"] = mine
            it["can_manage"] = mine or _shared_can_manage(
                scope_ctx, it["grade"] or it["g_grade"], it["subject"] or it["g_subject"])
            items.append(it)
        grades, subjects, kinds = [], [], []
        for it in items:
            if it["grade"] and it["grade"] not in grades:
                grades.append(it["grade"])
            if it["subject"] and it["subject"] not in subjects:
                subjects.append(it["subject"])
            if it["kind"] and it["kind"] not in kinds:
                kinds.append(it["kind"])
        h._send_json(200, {"ok": True, "items": items, "org_code": org,
                           "grades": grades, "subjects": subjects, "kinds": kinds,
                           "used": sum(int(x["size"] or 0) for x in items),
                           "limit_files": _MAX_SHARED_FILES,
                           "limit_bytes": _MAX_SHARED_BYTES})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("GET", "/nova/files/shared/raw")
def handle_files_shared_raw(h, q, payload=None):
    """手机/浏览器直接打开共享资源（HTML 同样跑在沙箱里）。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_text(403, "登录已失效，请重新打开 Nova 手机端。", "text/plain; charset=utf-8")
        return
    sid = str((q.get("shared_id") or [""])[0]).strip()
    conn = sqlite3.connect(h.server.db_path)
    item = None
    try:
        item = _shared_row(conn, sid)
        if item:
            org, scope_ctx = _shared_ctx(conn, user_no)
            if not _shared_visible(item, user_no, org, scope_ctx, _shared_is_sharer(conn, sid, user_no)):
                item = None
    finally:
        conn.close()
    if not item:
        h._send_text(404, "资源不存在或没有查看权限。", "text/plain; charset=utf-8")
        return
    try:
        f = open(_shared_blob_path(item["sha256"], item["name"]), "rb")
    except Exception:
        h._send_text(404, "资源内容不存在。", "text/plain; charset=utf-8")
        return
    ext = item["ext"]
    dl = str((q.get("dl") or [""])[0]) == "1" or ext in _DOWNLOAD_ONLY
    name = item["name"]
    compress = ext in _GZIP_EXTS and h._accept_gzip()
    try:
        h.send_response(200)
        h.send_header("Content-Type", item["mime"] or "application/octet-stream")
        h.send_header("Cache-Control", "no-store")
        if ext in (".html", ".htm", ".svg"):
            h.send_header("Content-Security-Policy", "sandbox allow-scripts allow-popups allow-forms allow-modals")
        disp = "attachment" if dl else "inline"
        try:
            from urllib.parse import quote
            h.send_header("Content-Disposition", f"{disp}; filename*=UTF-8''{quote(name)}")
        except Exception:
            h.send_header("Content-Disposition", disp)
        if compress:
            h.send_header("Content-Encoding", "gzip")
            h.send_header("Vary", "Accept-Encoding")
        else:
            h.send_header("Content-Length", str(int(item["size"] or 0)))
        h.send_header("Connection", "close")
        h.end_headers()
        if compress:
            with gzip.GzipFile(fileobj=h.wfile, mode="wb", compresslevel=6, mtime=0) as gz:
                while True:
                    buf = f.read(64 * 1024)
                    if not buf:
                        break
                    gz.write(buf)
        else:
            while True:
                buf = f.read(64 * 1024)
                if not buf:
                    break
                h.wfile.write(buf)
    except Exception:
        pass
    finally:
        try:
            f.close()
        except Exception:
            pass
    try:
        c2 = sqlite3.connect(h.server.db_path)
        c2.execute("UPDATE nova_shared_files SET downloads=downloads+1 WHERE shared_id=?", (sid,))
        c2.commit()
        c2.close()
    except Exception:
        pass


@route("POST", "/nova/files/shared/save")
def handle_files_shared_save(h, q, payload=None):
    """把共享资源存到我的库（拷贝一份，之后可独立修改）。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    sid = str(body.get("shared_id") or "").strip()
    conn = sqlite3.connect(h.server.db_path)
    try:
        item = _shared_row(conn, sid)
        if not item:
            h._send_json(404, {"ok": False, "error": "not_found"})
            return
        org, scope_ctx = _shared_ctx(conn, user_no)
        if not _shared_visible(item, user_no, org, scope_ctx, _shared_is_sharer(conn, sid, user_no)):
            h._send_json(403, {"ok": False, "error": "not_allowed"})
            return
        size = int(item["size"] or 0)
        if size <= 0 or size > _MAX_ONE:
            h._send_json(413, {"ok": False, "error": "too_large", "limit": _MAX_ONE})
            return
        digest = str(item["sha256"] or "")
        # 库里已经有同样内容：直接指回那一份，不再产生「同名不同名的一堆副本」
        if not body.get("path") and digest:
            same = conn.execute(
                "SELECT path FROM nova_files WHERE user_no=? AND sha256=? ORDER BY updated_at DESC LIMIT 1",
                (user_no, digest),
            ).fetchone()
            if same:
                h._send_json(200, {"ok": True, "path": str(same[0] or ""), "size": size, "reused": True})
                return
        data = None
        try:
            with open(_shared_blob_path(digest, item["name"]), "rb") as f:
                data = f.read()
        except Exception:
            h._send_json(404, {"ok": False, "error": "file_missing"})
            return
        target = _clean_path(body.get("path")) if body.get("path") else ""
        if not target:
            # 按发布者原来的文件夹还原目录，而不是全塞进「共享资源」
            folder = str((item.get("meta") or {}).get("folder") or "").strip().strip("/")
            name = _shared_safe_name(item["name"])
            target = _clean_path(f"{folder}/{name}" if folder else f"共享资源/{name}")
            if not target:
                target = _clean_path(f"共享资源/{name}")
        if not target:
            h._send_json(400, {"ok": False, "error": "bad_path"})
            return
        # 同名已存在时自动加序号，避免覆盖老师自己的文件
        base, ext = os.path.splitext(target)
        n = 2
        while conn.execute("SELECT 1 FROM nova_files WHERE user_no=? AND path=?", (user_no, target)).fetchone():
            target = f"{base} ({n}){ext}"
            n += 1
            if n > 99:
                break
        count, used = _usage(conn, user_no)
        if count >= _MAX_FILES:
            h._send_json(413, {"ok": False, "error": "too_many_files", "limit": _MAX_FILES})
            return
        if used + size > _MAX_BYTES:
            h._send_json(413, {"ok": False, "error": "quota_exceeded", "limit": _MAX_BYTES})
            return
        dst = _blob_path(user_no, target, digest)
        need_write = True
        try:
            need_write = os.path.getsize(dst) != size
        except Exception:
            need_write = True
        if need_write:
            tmp = dst + ".tmp"
            with open(tmp, "wb") as f:
                f.write(data)
            os.replace(tmp, dst)
        meta = dict(item["meta"])
        for key in ("grade", "subject", "chapter", "kind"):
            if not str(meta.get(key) or "") and item.get(key):
                meta[key] = item[key]
        meta["title"] = item["title"]
        meta_s = _meta_json(meta) or ""
        conn.execute(
            "INSERT INTO nova_files(user_no, path, file_id, size, sha256, mime, updated_at, meta, rev) "
            "VALUES(?,?,?,?,?,?,?,?,?)",
            (user_no, target, _new_file_id(), size, item["sha256"], item["mime"], now_iso(), meta_s, 1),
        )
        conn.commit()
        h._send_json(200, {"ok": True, "path": target, "size": size})
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


# ──────────────────────────── 家长可见的课件（按班级分享）────────────────────────────

_MAX_PARENT_CLASSES = 60
_PARENT_VIEWABLE = {".html", ".htm", ".pdf", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".mp4"}


def _parent_share_id(org: str, owner_user_no: int, identity: str, class_name: str) -> str:
    """分享记录的主键：学校 + 老师 + 文件身份 + 班级。

    文件身份优先用稳定的 file_id（改名、更新内容都不变），老数据退回内容摘要。
    把 owner 也算进去，避免两位老师分享同样内容给同一个班时互相覆盖。
    """
    return hashlib.sha1(
        f"{org}|{int(owner_user_no)}|{identity}|{class_name}".encode("utf-8")
    ).hexdigest()[:20]


_PARENT_IDENTITY_READY = False


def _ensure_parent_share_identity(conn) -> None:
    """老数据兼容：给历史分享回填 file_id，并把同一份课件/班级的重复记录收敛成一条。

    幂等；进程内只成功执行一次，失败下个请求再试。
    """
    global _PARENT_IDENTITY_READY
    if _PARENT_IDENTITY_READY:
        return
    try:
        legacy = conn.execute(
            "SELECT share_id, owner_user_no, sha256, name FROM nova_parent_files "
            "WHERE COALESCE(file_id,'')=''"
        ).fetchall() or []
        for sid, owner, digest, name in legacy:
            owner = int(owner or 0)
            if owner <= 0:
                continue
            fid = ""
            # 1) 同摘要最可靠：内容从分享后没变过
            r = conn.execute(
                "SELECT file_id FROM nova_files WHERE user_no=? AND sha256=? "
                "ORDER BY (CASE WHEN path=? THEN 0 ELSE 1 END), path LIMIT 1",
                (owner, str(digest or ""), str(name or "")),
            ).fetchone()
            fid = str((r or [""])[0] or "")
            # 2) 内容已更新过：按同名文件认领（同一份课件的旧版本）
            if not fid and name:
                for p, f in conn.execute(
                    "SELECT path, file_id FROM nova_files WHERE user_no=?", (owner,)
                ).fetchall() or []:
                    if os.path.basename(str(p or "")) == str(name) and str(f or ""):
                        fid = str(f)
                        break
            if fid:
                conn.execute("UPDATE nova_parent_files SET file_id=? WHERE share_id=?", (fid, str(sid)))
        # 同一老师、同一份文件、同一个班级只留最新一条
        dups = conn.execute(
            "SELECT org_code, owner_user_no, file_id, class_name FROM nova_parent_files "
            "WHERE COALESCE(file_id,'')<>'' "
            "GROUP BY org_code, owner_user_no, file_id, class_name HAVING COUNT(*)>1"
        ).fetchall() or []
        for org, owner, fid, cname in dups:
            keep = conn.execute(
                "SELECT share_id FROM nova_parent_files WHERE org_code=? AND owner_user_no=? "
                "AND file_id=? AND class_name=? ORDER BY updated_at DESC, created_at DESC LIMIT 1",
                (org, owner, fid, cname),
            ).fetchone()
            if keep:
                conn.execute(
                    "DELETE FROM nova_parent_files WHERE org_code=? AND owner_user_no=? AND file_id=? "
                    "AND class_name=? AND share_id<>?",
                    (org, owner, fid, cname, str(keep[0])),
                )
        conn.commit()
        _PARENT_IDENTITY_READY = True
    except Exception:
        try:
            conn.rollback()
        except Exception:
            pass


def _refresh_parent_shares(conn, user_no: int, file_id: str, path: str, digest: str,
                           size: int, mime: str, data: bytes | None) -> None:
    """课件内容更新 / 改名后，把已分享给家长的记录原地指向新版本（share_id 不变）。

    这样家长始终只看到一条、且永远是最新版；老师不需要重新分享一次。
    """
    fid = str(file_id or "")
    if not fid:
        return
    try:
        rows = conn.execute(
            "SELECT share_id, COALESCE(name,''), COALESCE(sha256,'') FROM nova_parent_files "
            "WHERE owner_user_no=? AND file_id=?", (int(user_no), fid),
        ).fetchall() or []
    except Exception:
        return
    if not rows:
        return
    name = str(path or "").split("/")[-1]
    if all(str(r[2] or "") == digest and str(r[1] or "") == name for r in rows):
        return
    if data:
        dst = _shared_blob_path(digest, name)
        if not os.path.exists(dst):
            try:
                tmp = dst + ".tmp"
                with open(tmp, "wb") as f:
                    f.write(data)
                os.replace(tmp, dst)
            except Exception:
                pass
    conn.execute(
        "UPDATE nova_parent_files SET sha256=?, size=?, mime=?, name=?, active=1, updated_at=? "
        "WHERE owner_user_no=? AND file_id=?",
        (digest, int(size or 0), str(mime or ""), name, now_iso(), int(user_no), fid),
    )



def _parent_classes_from(body: dict) -> list[dict]:
    """把请求里的 classes 归一化成 [{id,name}]（去重、限长）。"""
    raw = body.get("classes")
    out: list[dict] = []
    if isinstance(raw, list):
        for c in raw[:_MAX_PARENT_CLASSES]:
            if isinstance(c, dict):
                cid = str(c.get("id") or "").strip()[:64]
                cname = str(c.get("name") or "").strip()[:60]
            else:
                cid = ""
                cname = str(c or "").strip()[:60]
            if not cname or any(x["name"] == cname for x in out):
                continue
            out.append({"id": cid, "name": cname})
    return out


@route("POST", "/nova/files/parent_share/set")
def handle_files_parent_share_set(h, q, payload=None):
    """把一份课件分享给指定班级的家长（整体设置：勾选=分享，取消勾选=取消分享）。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    path = _clean_path(body.get("path"))
    if not path:
        h._send_json(400, {"ok": False, "error": "bad_path"})
        return
    classes = _parent_classes_from(body)
    conn = sqlite3.connect(h.server.db_path)
    try:
        row = conn.execute(
            "SELECT size, sha256, mime, meta, file_id FROM nova_files WHERE user_no=? AND path=?",
            (int(user_no), path),
        ).fetchone()
        if not row:
            h._send_json(404, {"ok": False, "error": "not_found"})
            return
        org, _scope = _shared_ctx(conn, user_no)
        if not org:
            h._send_json(400, {"ok": False, "error": "no_org"})
            return
        digest = str(row[1] or "")
        size = int(row[0] or 0)
        file_id = str(row[4] or "")
        if not digest:
            h._send_json(400, {"ok": False, "error": "file_not_synced"})
            return
        data = _read_blob(user_no, path, digest)
        if data is None:
            h._send_json(404, {"ok": False, "error": "file_missing"})
            return
        name = path.split("/")[-1]
        dst = _shared_blob_path(digest, name)
        if not os.path.exists(dst):
            tmp = dst + ".tmp"
            with open(tmp, "wb") as f:
                f.write(data)
            os.replace(tmp, dst)

        meta = _parse_meta(row[3])
        title = str(body.get("title") or meta.get("title") or "").strip()[:120] or name
        kind = str(body.get("kind") or meta.get("kind") or "").strip()[:40]
        grade = str(body.get("grade") or meta.get("grade") or "").strip()[:20]
        subject = str(body.get("subject") or meta.get("subject") or "").strip()[:60]
        t = now_iso()
        keep = {c["name"] for c in classes}
        _ensure_parent_share_identity(conn)
        identity = file_id or digest
        if file_id:
            existing = conn.execute(
                "SELECT share_id, class_name FROM nova_parent_files "
                "WHERE org_code=? AND owner_user_no=? AND file_id=? ORDER BY updated_at DESC",
                (org, int(user_no), file_id),
            ).fetchall() or []
        else:
            existing = conn.execute(
                "SELECT share_id, class_name FROM nova_parent_files "
                "WHERE org_code=? AND owner_user_no=? AND sha256=? ORDER BY updated_at DESC",
                (org, int(user_no), digest),
            ).fetchall() or []
        # 取消勾选：删掉这个文件上、这次没勾的班级；别人的分享不动
        for sid, cname in existing:
            if str(cname or "") not in keep:
                conn.execute("DELETE FROM nova_parent_files WHERE share_id=?", (str(sid),))
        # 勾选：已有就原地更新（share_id 不变，家长手里的链接不失效），没有就新建
        for c in classes:
            sid = next((str(s) for s, cn in existing if str(cn or "") == c["name"]), "")
            if sid:
                conn.execute(
                    "UPDATE nova_parent_files SET class_id=?, sha256=?, size=?, mime=?, name=?, title=?, "
                    "kind=?, grade=?, subject=?, file_id=?, active=1, updated_at=? WHERE share_id=?",
                    (c["id"], digest, size, str(row[2] or ""), name, title, kind, grade, subject,
                     file_id, t, sid),
                )
                if file_id:
                    conn.execute(
                        "DELETE FROM nova_parent_files WHERE org_code=? AND owner_user_no=? AND file_id=? "
                        "AND class_name=? AND share_id<>?",
                        (org, int(user_no), file_id, c["name"], sid),
                    )
            else:
                new_sid = _parent_share_id(org, int(user_no), identity, c["name"])
                conn.execute(
                    "INSERT INTO nova_parent_files(share_id, org_code, class_id, class_name, sha256, size, mime, "
                    "name, title, kind, grade, subject, owner_user_no, file_id, active, created_at, updated_at) "
                    "VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,1,?,?) "
                    "ON CONFLICT(share_id) DO UPDATE SET size=excluded.size, mime=excluded.mime, "
                    "  name=excluded.name, title=excluded.title, kind=excluded.kind, grade=excluded.grade, "
                    "  subject=excluded.subject, class_id=excluded.class_id, file_id=excluded.file_id, "
                    "  active=1, updated_at=excluded.updated_at",
                    (new_sid, org, c["id"], c["name"], digest, size, str(row[2] or ""), name, title, kind,
                     grade, subject, int(user_no), file_id, t, t),
                )
        conn.commit()
        h._send_json(200, {"ok": True, "count": len(classes), "classes": [c["name"] for c in classes]})
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("GET", "/nova/files/parent_share")
def handle_files_parent_share_status(h, q, payload=None):
    """某份课件目前分享给了哪些班级（给桌面端回显勾选状态）。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    path = _clean_path(_q1(q, "path"))
    conn = sqlite3.connect(h.server.db_path)
    try:
        row = conn.execute(
            "SELECT sha256, file_id FROM nova_files WHERE user_no=? AND path=?",
            (int(user_no), path),
        ).fetchone() if path else None
        digest = str((row or ["", ""])[0] or "")
        file_id = str((row or ["", ""])[1] or "")
        org, _scope = _shared_ctx(conn, user_no)
        items = []
        if org and (digest or file_id):
            _ensure_parent_share_identity(conn)
            if file_id:
                items = [str(r[0] or "") for r in conn.execute(
                    "SELECT DISTINCT class_name FROM nova_parent_files "
                    "WHERE org_code=? AND owner_user_no=? AND active=1 "
                    "AND (file_id=? OR (COALESCE(file_id,'')='' AND sha256=?)) "
                    "ORDER BY class_name",
                    (org, int(user_no), file_id, digest),
                ).fetchall() or [] if str(r[0] or "")]
            else:
                items = [str(r[0] or "") for r in conn.execute(
                    "SELECT DISTINCT class_name FROM nova_parent_files "
                    "WHERE org_code=? AND owner_user_no=? AND sha256=? AND active=1 "
                    "ORDER BY class_name",
                    (org, int(user_no), digest),
                ).fetchall() or [] if str(r[0] or "")]
        h._send_json(200, {"ok": True, "classes": items})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


def _parent_scope(conn, parent_user_no: int) -> tuple[list[str], list[str]]:
    """家长能看的范围：孩子所在班名 + 学校代码（用于过滤课件分享）。"""
    from features.scores import _nova_children_of
    kids = _nova_children_of(conn, int(parent_user_no))
    classes = sorted({str(k.get("class_name") or "").strip() for k in kids
                      if str(k.get("class_name") or "").strip()})
    keys = [str(k.get("student_key") or "") for k in kids if str(k.get("student_key") or "")]
    orgs: set[str] = set()
    if keys:
        marks = ",".join(["?"] * len(keys))
        for r in conn.execute(
            f"SELECT DISTINCT COALESCE(org_code,'') FROM nova_org_students WHERE student_key IN ({marks})",
            tuple(keys),
        ).fetchall() or []:
            if str(r[0] or ""):
                orgs.add(str(r[0]))
    return classes, sorted(orgs)


@route("GET", "/parent/courseware")
def handle_parent_courseware(h, q, payload=None):
    """家长侧：老师分享给我孩子所在班级的课件（不依赖某场考试）。"""
    from features.scores import _nova_parent_guard
    conn = sqlite3.connect(h.server.db_path)
    try:
        user_no, err = _nova_parent_guard(conn, h._bearer_token(q))
        if err:
            h._send_result(err)
            return
        classes, orgs = _parent_scope(conn, int(user_no))
        if not classes:
            h._send_json(200, {"ok": True, "items": []})
            return
        _ensure_parent_share_identity(conn)
        marks = ",".join(["?"] * len(classes))
        sql = (
            "SELECT p.share_id, COALESCE(p.title,''), COALESCE(p.name,''), COALESCE(p.subject,''), "
            "COALESCE(p.grade,''), COALESCE(p.kind,''), COALESCE(p.class_name,''), p.size, "
            "COALESCE(p.mime,''), COALESCE(p.updated_at,''), COALESCE(u.real_name,''), COALESCE(p.sha256,''), "
            "p.owner_user_no, COALESCE(p.file_id,'') "
            "FROM nova_parent_files p LEFT JOIN users u ON u.user_no=p.owner_user_no "
            f"WHERE p.active=1 AND p.class_name IN ({marks})"
        )
        args: list = list(classes)
        if orgs:
            sql += " AND p.org_code IN (" + ",".join(["?"] * len(orgs)) + ")"
            args += orgs
        sql += " ORDER BY p.updated_at DESC LIMIT 300"
        out = []
        seen = set()
        for r in conn.execute(sql, tuple(args)).fetchall() or []:
            sid = str(r[0] or "")
            if not sid:
                continue
            owner = int(r[12] or 0)
            fid = str(r[13] or "")
            # 同一份文件（file_id）在同一个班只出一条；老数据没有 file_id 时按 share_id 去重
            key = ("f", owner, fid, str(r[6] or "")) if fid else ("s", sid)
            if key in seen:
                continue
            seen.add(key)
            name = str(r[2] or "")
            ext = os.path.splitext(name)[1].lower()
            out.append({
                "share_id": sid, "title": str(r[1] or "") or name, "name": name,
                "subject": str(r[3] or ""), "grade": str(r[4] or ""), "kind": str(r[5] or ""),
                "class_name": str(r[6] or ""), "size": int(r[7] or 0),
                "mime": str(r[8] or ""), "updated_at": str(r[9] or ""),
                "owner_name": str(r[10] or ""), "ext": ext,
                "viewable": ext in _PARENT_VIEWABLE,
            })
        h._send_json(200, {"ok": True, "items": out})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("GET", "/parent/courseware/raw")
def handle_parent_courseware_raw(h, q, payload=None):
    """家长直接打开/下载课件（HTML 跑在沙箱里，拿不到本站 localStorage）。"""
    from features.scores import _nova_parent_guard
    sid = str((q.get("id") or [""])[0]).strip()
    conn = sqlite3.connect(h.server.db_path)
    item = None
    try:
        user_no, err = _nova_parent_guard(conn, h._bearer_token(q))
        if err or not sid:
            h._send_text(401 if err else 404, "没有查看权限，请重新登录家长页。",
                         "text/plain; charset=utf-8")
            return
        classes, orgs = _parent_scope(conn, int(user_no))
        row = conn.execute(
            "SELECT COALESCE(class_name,''), COALESCE(name,''), COALESCE(mime,''), COALESCE(sha256,''), "
            "COALESCE(org_code,''), owner_user_no, COALESCE(file_id,'') "
            "FROM nova_parent_files WHERE share_id=? AND active=1", (sid,),
        ).fetchone()
        if row and str(row[0] or "") in classes and (not orgs or str(row[4] or "") in orgs):
            item = {"name": str(row[1] or ""), "mime": str(row[2] or ""),
                    "sha256": str(row[3] or ""), "owner": int(row[5] or 0),
                    "file_id": str(row[6] or "")}
    finally:
        conn.close()
    if not item:
        h._send_text(404, "课件不存在或老师已取消分享。", "text/plain; charset=utf-8")
        return
    name = item["name"]
    ext = os.path.splitext(name)[1].lower()
    f = None
    try:
        f = open(_shared_blob_path(item["sha256"], name), "rb")
    except Exception:
        # 共享副本缺失（刚更新、副本还没写好）：回退到老师云盘里的原文，并顺手补一份副本
        try:
            c2 = sqlite3.connect(h.server.db_path)
            try:
                if item["file_id"]:
                    pr = c2.execute(
                        "SELECT path FROM nova_files WHERE user_no=? AND file_id=?",
                        (int(item["owner"]), item["file_id"]),
                    ).fetchone()
                else:
                    pr = c2.execute(
                        "SELECT path FROM nova_files WHERE user_no=? AND sha256=? LIMIT 1",
                        (int(item["owner"]), item["sha256"]),
                    ).fetchone()
            finally:
                c2.close()
            src_path = str((pr or [""])[0] or "")
            data = _read_blob(int(item["owner"]), src_path, item["sha256"]) if src_path else None
            if data:
                dst = _shared_blob_path(item["sha256"], name)
                try:
                    tmp = dst + ".tmp"
                    with open(tmp, "wb") as wf:
                        wf.write(data)
                    os.replace(tmp, dst)
                except Exception:
                    pass
                f = io.BytesIO(data)
        except Exception:
            f = None
    if f is None:
        h._send_text(404, "课件内容不存在。", "text/plain; charset=utf-8")
        return
    dl = str((q.get("dl") or [""])[0]) == "1" or ext in _DOWNLOAD_ONLY
    try:
        h.send_response(200)
        h.send_header("Content-Type", item["mime"] or _mime_for(name))
        h.send_header("Cache-Control", "no-store")
        if ext in (".html", ".htm", ".svg"):
            h.send_header("Content-Security-Policy", "sandbox allow-scripts allow-popups allow-forms allow-modals")
        disp = "attachment" if dl else "inline"
        try:
            from urllib.parse import quote
            h.send_header("Content-Disposition", f"{disp}; filename*=UTF-8''{quote(name)}")
        except Exception:
            h.send_header("Content-Disposition", disp)
        h.end_headers()
        while True:
            buf = f.read(64 * 1024)
            if not buf:
                break
            h.wfile.write(buf)
    except Exception:
        pass
    finally:
        try:
            f.close()
        except Exception:
            pass
