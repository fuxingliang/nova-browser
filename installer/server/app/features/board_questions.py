# -*- coding: utf-8 -*-
"""板书「云端习题」：老师在板书「＋题目」里粘贴 / 识别出来的题目，云端只留最近 N 道。

为什么要单开一张表：
- 板书题目原本只存在浏览器的 localStorage 里，换电脑、换教室就带不走；
- 和云端题图（nova_board_images）一样，是一次性的课堂材料，混进备课资料会把目录搞乱，
  所以单独存、单独限量、超出自动淘汰。

规则：
- 每位老师最多留 `_KEEP` 道（按保存时间，超出自动删最旧的）；
- 题目是带 LaTeX 的纯文本，单条上限 `_MAX_BODY` 字；
- 按账号隔离：A 老师拿不到 B 老师的题。
"""

from __future__ import annotations

import sqlite3
import traceback
import uuid

import features.auth
from core.common import now_iso
from core.routes import route

_KEEP = 30
_MAX_BODY = 6000
_MAX_DELETE = 100


def _user(h, q) -> int:
    try:
        info = features.auth.campus_auth_info(h.server.db_path, h._bearer_token(q))
        return int(info.get("user_no") or 0) if info.get("ok") else 0
    except Exception:
        return 0


@route("POST", "/nova/board/questions/put")
def handle_board_question_put(h, q, payload=None):
    """保存一道题（带 LaTeX 的纯文本）。存完顺手把超出保留数量的最旧几道删掉。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    text = str(body.get("body") or "").strip()
    if not text:
        h._send_json(400, {"ok": False, "error": "empty_question"})
        return
    if len(text) > _MAX_BODY:
        h._send_json(413, {"ok": False, "error": "too_long", "limit": _MAX_BODY})
        return
    qid = str(body.get("id") or "").strip()
    if not qid or len(qid) > 64:
        qid = now_iso().replace("-", "").replace(":", "").replace("+", "").replace(".", "")[:18] \
            + "_" + uuid.uuid4().hex[:6]
    conn = sqlite3.connect(h.server.db_path)
    try:
        conn.execute(
            "INSERT OR REPLACE INTO nova_board_questions(user_no, qid, body, created_at) "
            "VALUES(?,?,?,?)",
            (int(user_no), qid, text, now_iso()),
        )
        old = conn.execute(
            "SELECT qid FROM nova_board_questions WHERE user_no=? "
            "ORDER BY created_at DESC, qid DESC LIMIT 1000 OFFSET ?",
            (int(user_no), _KEEP),
        ).fetchall() or []
        for r in old:
            conn.execute("DELETE FROM nova_board_questions WHERE user_no=? AND qid=?",
                         (int(user_no), str(r[0])))
        conn.commit()
        count = conn.execute("SELECT COUNT(*) FROM nova_board_questions WHERE user_no=?",
                             (int(user_no),)).fetchone()
        h._send_json(200, {"ok": True, "id": qid, "count": int((count or [0])[0] or 0),
                           "keep": _KEEP})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("GET", "/nova/board/questions")
def handle_board_question_list(h, q, payload=None):
    """最近保存的题目（新的在前）。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    conn = sqlite3.connect(h.server.db_path)
    try:
        rows = conn.execute(
            "SELECT qid, body, created_at FROM nova_board_questions "
            "WHERE user_no=? ORDER BY created_at DESC, qid DESC LIMIT ?",
            (int(user_no), _KEEP),
        ).fetchall() or []
        items = [{"id": str(r[0] or ""), "body": str(r[1] or ""), "created_at": str(r[2] or "")}
                 for r in rows]
        h._send_json(200, {"ok": True, "items": items, "keep": _KEEP})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()


@route("POST", "/nova/board/questions/delete")
def handle_board_question_delete(h, q, payload=None):
    """删除若干道题（支持批量）。"""
    user_no = _user(h, q)
    if user_no <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    raw = body.get("ids")
    if not isinstance(raw, list):
        h._send_json(400, {"ok": False, "error": "bad_ids"})
        return
    ids = [str(x) for x in raw if str(x).strip()][:_MAX_DELETE]
    if not ids:
        h._send_json(400, {"ok": False, "error": "bad_ids"})
        return
    conn = sqlite3.connect(h.server.db_path)
    try:
        removed = 0
        for qid in ids:
            cur = conn.execute("DELETE FROM nova_board_questions WHERE user_no=? AND qid=?",
                               (int(user_no), qid))
            removed += int(cur.rowcount or 0)
        conn.commit()
        h._send_json(200, {"ok": True, "removed": removed})
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
    finally:
        conn.close()
