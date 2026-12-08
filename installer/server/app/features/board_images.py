# -*- coding: utf-8 -*-
"""板书「云端题图」：课堂上拍照 / 截图得到的题目图，云端只留最近 N 张。

为什么要单开一张表：
- 本地板书把图片存成 localStorage 里的 data URL，换电脑、换教室就带不走；
- 云端资料（nova_files）是老师的备课资料夹，混进这些一次性截图会把目录搞乱，
  所以单独存、单独限量、到点自动淘汰，和备课资料互不影响。

规则：
- 每位老师最多留 `_KEEP` 张（按上传时间，超出自动删最旧的，图片文件一起删）；
- 图片由客户端压到 1800px 宽 JPEG 再传，单张上限 4MB；
- 按账号隔离：A 老师拿不到 B 老师的图。
"""

from __future__ import annotations

import base64
import binascii
import os
import sqlite3
import traceback
import uuid

import features.auth
from core.common import now_iso
from core.routes import route

_KEEP = 30                                  # 每人保留张数（老师反馈 10 张不够用，扩到 30 张）
_MAX_ONE = 4 * 1024 * 1024                  # 单张上限
_KINDS = ("photo", "shot")                  # photo = 手机拍照，shot = 电脑截图 / 粘贴


def _root() -> str:
    base = str(os.environ.get("NOVA_BOARD_DIR") or "/opt/yunxiang/data/board")
    try:
        os.makedirs(base, exist_ok=True)
    except Exception:
        pass
    return base


def _blob_path(user_no: int, image_id: str) -> str:
    d = os.path.join(_root(), str(int(user_no)))
    try:
        os.makedirs(d, exist_ok=True)
    except Exception:
        pass
    return os.path.join(d, str(image_id) + ".jpg")


def _user(h, q) -> int:
    try:
        info = features.auth.campus_auth_info(h.server.db_path, h._bearer_token(q))
        return int(info.get("user_no") or 0) if info.get("ok") else 0
    except Exception:
        return 0


@route("POST", "/nova/board/images/put")
def handle_board_image_put(h, q, payload=None):
    """上传一张题图（base64 JPEG）。存完顺手把超出保留张数的最旧几张删掉。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    raw = str(body.get("data") or "").strip()
    if raw.startswith("data:"):
        raw = raw.split(",", 1)[-1]
    if not raw:
        h._send_json(400, {"ok": False, "error": "empty_image"})
        return
    try:
        data = base64.b64decode(raw, validate=False)
    except (binascii.Error, ValueError):
        h._send_json(400, {"ok": False, "error": "bad_image"})
        return
    if not data:
        h._send_json(400, {"ok": False, "error": "empty_image"})
        return
    if len(data) > _MAX_ONE:
        h._send_json(413, {"ok": False, "error": "too_large", "limit": _MAX_ONE})
        return
    kind = str(body.get("kind") or "").strip().lower()
    if kind not in _KINDS:
        kind = "shot"
    try:
        width = int(body.get("width") or 0)
        height = int(body.get("height") or 0)
    except (TypeError, ValueError):
        width = height = 0

    image_id = now_iso().replace("-", "").replace(":", "").replace("+", "").replace(".", "")[:18] \
        + "_" + uuid.uuid4().hex[:6]
    path = _blob_path(user_no, image_id)
    conn = sqlite3.connect(h.server.db_path)
    try:
        tmp = path + ".tmp"
        with open(tmp, "wb") as f:
            f.write(data)
        os.replace(tmp, path)
        conn.execute(
            "INSERT OR REPLACE INTO nova_board_images"
            "(user_no, image_id, kind, width, height, bytes, created_at) VALUES(?,?,?,?,?,?,?)",
            (int(user_no), image_id, kind, width, height, len(data), now_iso()),
        )
        # 只留最近 _KEEP 张：多出来的连记录带文件一起删
        old = conn.execute(
            "SELECT image_id FROM nova_board_images WHERE user_no=? "
            "ORDER BY created_at DESC, image_id DESC LIMIT 1000 OFFSET ?",
            (int(user_no), _KEEP),
        ).fetchall() or []
        for r in old:
            conn.execute("DELETE FROM nova_board_images WHERE user_no=? AND image_id=?",
                         (int(user_no), str(r[0])))
            try:
                os.remove(_blob_path(user_no, str(r[0])))
            except Exception:
                pass
        conn.commit()
        count = conn.execute("SELECT COUNT(*) FROM nova_board_images WHERE user_no=?",
                             (int(user_no),)).fetchone()
        h._send_json(200, {"ok": True, "id": image_id, "count": int((count or [0])[0] or 0),
                           "keep": _KEEP})
    except Exception as e:
        traceback.print_exc()
        try:
            os.remove(path)
        except Exception:
            pass
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("POST", "/nova/board/images/delete")
def handle_board_image_delete(h, q, payload=None):
    """删除若干张题图（支持批量）：记录和文件一起删。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    raw = body.get("ids")
    if not isinstance(raw, list):
        h._send_json(400, {"ok": False, "error": "bad_ids"})
        return
    ids = [str(x) for x in raw if str(x).strip()][:100]
    if not ids:
        h._send_json(400, {"ok": False, "error": "bad_ids"})
        return
    conn = sqlite3.connect(h.server.db_path)
    try:
        removed = 0
        for image_id in ids:
            if "/" in image_id or "\\" in image_id:
                continue
            cur = conn.execute("DELETE FROM nova_board_images WHERE user_no=? AND image_id=?",
                               (int(user_no), image_id))
            removed += int(cur.rowcount or 0)
            try:
                os.remove(_blob_path(user_no, image_id))
            except Exception:
                pass
        conn.commit()
        h._send_json(200, {"ok": True, "removed": removed})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("GET", "/nova/board/images")
def handle_board_image_list(h, q, payload=None):
    """最近用过的题图（新的在前），只给元数据；图片本身走 /nova/board/images/raw。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    conn = sqlite3.connect(h.server.db_path)
    try:
        rows = conn.execute(
            "SELECT image_id, kind, width, height, bytes, created_at FROM nova_board_images "
            "WHERE user_no=? ORDER BY created_at DESC, image_id DESC LIMIT ?",
            (int(user_no), _KEEP),
        ).fetchall() or []
        items = [{"id": str(r[0] or ""), "kind": str(r[1] or ""), "width": int(r[2] or 0),
                  "height": int(r[3] or 0), "size": int(r[4] or 0), "created_at": str(r[5] or "")}
                 for r in rows]
        h._send_json(200, {"ok": True, "items": items, "keep": _KEEP})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("GET", "/nova/board/images/raw")
def handle_board_image_raw(h, q, payload=None):
    """取一张题图的原始 JPEG。按 id 校验归属，别人的 id 一律 404。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_text(403, "登录已失效，请重新打开 Nova。", "text/plain; charset=utf-8")
        return
    image_id = str((q.get("id") or [""])[0]).strip()
    if not image_id or "/" in image_id or "\\" in image_id:
        h._send_text(404, "图片不存在或已被清理。", "text/plain; charset=utf-8")
        return
    conn = sqlite3.connect(h.server.db_path)
    try:
        row = conn.execute(
            "SELECT bytes FROM nova_board_images WHERE user_no=? AND image_id=?",
            (int(user_no), image_id),
        ).fetchone()
    except Exception:
        row = None
    finally:
        conn.close()
    if not row:
        h._send_text(404, "图片不存在或已被清理。", "text/plain; charset=utf-8")
        return
    path = _blob_path(user_no, image_id)
    try:
        with open(path, "rb") as f:
            data = f.read()
    except Exception:
        h._send_text(404, "图片不存在或已被清理。", "text/plain; charset=utf-8")
        return
    try:
        h.send_response(200)
        h.send_header("Content-Type", "image/jpeg")
        h.send_header("Content-Length", str(len(data)))
        h.send_header("Cache-Control", "private, max-age=600")
        h.send_header("Connection", "close")
        h.end_headers()
        h.wfile.write(data)
    except Exception:
        pass
