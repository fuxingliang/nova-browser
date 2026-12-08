# -*- coding: utf-8 -*-
"""Nova 小考线 · 共享考试方案（题框坐标 + 评分标准）。

Phase 3 从 install_server.py 迁出，共 6 条路由：
- GET  /nova/exam/share/list    同单位/本人有效共享列表（不含方案正文）
- GET  /nova/exam/share/get     按 id 取方案正文
- POST /nova/exam/share/create  创建或同名原地更新
- POST /nova/exam/share/update  发布者原地覆盖
- POST /nova/exam/share/join    按 id/共享码加入
- POST /nova/exam/share/revoke  发布者撤销

依赖主入口的 `_campus_guard`（登录 + 单位授权）、`_campus_license_info`、
`_audit_append`、`ensure_tables`、`now_iso`，通过 core.runtime.host 取用。
"""

from __future__ import annotations

import json
import secrets
import sqlite3
import traceback
import uuid

from core.auth import _campus_guard, _campus_license_info
from core.common import _audit_append, now_iso
from core.routes import route
from core.runtime import host

NOVA_EXAM_SHARE_MAX_BYTES = 1024 * 1024          # 单份方案 JSON 上限 1MB（题框坐标通常只有几十 KB）
NOVA_EXAM_SHARE_MAX_PAGES = 30
NOVA_EXAM_SHARE_MAX_QUESTIONS = 500
NOVA_EXAM_SHARE_MAX_PER_USER = 50                  # 每个账号最多保留 50 份有效共享
NOVA_EXAM_SHARE_ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"   # 去掉 I/O/0/1，便于口述

NOVA_EXAM_SHARE_SELECT = (
    "share_id, share_code, org_code, owner_user_no, owner_name, name, subject, term, "
    "exam_date, page_count, question_count, plan_json, revoked, created_at, updated_at, grade"
)


def _ensure_tables(conn) -> None:
    host("ensure_tables")(conn)


def _nova_exam_share_clean(payload: object) -> dict | None:
    """把客户端提交的方案归一化成白名单结构；任何图片路径都被清空。"""
    if not isinstance(payload, dict):
        return None
    raw_plan = payload.get("plan")
    if isinstance(raw_plan, str):
        try:
            raw_plan = json.loads(raw_plan)
        except Exception:
            return None
    if not isinstance(raw_plan, dict):
        return None
    pages = raw_plan.get("pages")
    if not isinstance(pages, list) or not pages or len(pages) > NOVA_EXAM_SHARE_MAX_PAGES:
        return None

    total_q = 0
    clean_pages = []
    for i, p in enumerate(pages):
        if not isinstance(p, dict):
            return None
        qs = p.get("questions")
        if not isinstance(qs, list) or len(qs) > NOVA_EXAM_SHARE_MAX_QUESTIONS:
            return None
        clean_qs = []
        for q in qs:
            if not isinstance(q, dict):
                return None
            bbox = q.get("bbox")
            if not isinstance(bbox, list) or len(bbox) != 4:
                return None
            try:
                box = [max(0.0, min(1.0, float(v))) for v in bbox]
            except Exception:
                return None
            try:
                max_score = int(q.get("maxScore") or 0)
            except Exception:
                max_score = 0
            clean_qs.append({
                "qid": str(q.get("qid") or "").strip()[:20] or uuid.uuid4().hex[:8],
                "no": str(q.get("no") or "").strip()[:20],
                "kind": str(q.get("kind") or "").strip()[:20],
                "answer": str(q.get("answer") or "")[:2000],
                "maxScore": max(0, min(1000, max_score)),
                "rubricId": str(q.get("rubricId") or "").strip()[:20],
                "bbox": box,
            })
        total_q += len(clean_qs)
        clean_pages.append({
            "index": i + 1,
            "name": str(p.get("name") or "").strip()[:60],
            "templateImage": "",
            "baseWidth": 2480,
            "baseHeight": 3508,
            "questions": clean_qs,
        })

    if total_q == 0 or total_q > NOVA_EXAM_SHARE_MAX_QUESTIONS:
        return None
    rubrics = raw_plan.get("rubrics")
    if not isinstance(rubrics, list):
        rubrics = []
    clean_plan = {
        "pages": clean_pages,
        "rubrics": rubrics,
        "templateImage": "",
        "baseWidth": 2480,
        "baseHeight": 3508,
        "questions": [],
    }
    body = json.dumps(clean_plan, ensure_ascii=False, separators=(",", ":"))
    if len(body.encode("utf-8")) > NOVA_EXAM_SHARE_MAX_BYTES:
        return None
    return {
        "name": str(payload.get("name") or "").strip()[:80],
        "grade": str(payload.get("grade") or "").strip()[:20],
        "subject": str(payload.get("subject") or "").strip()[:40],
        "term": str(payload.get("term") or "").strip()[:40],
        "exam_date": str(payload.get("exam_date") or "").strip()[:20],
        "page_count": len(clean_pages),
        "question_count": total_q,
        "plan_json": body,
    }


def _nova_exam_share_item(row: tuple, user_no: int) -> dict:
    return {
        "id": str(row[0] or ""),
        "name": str(row[5] or ""),
        "subject": str(row[6] or ""),
        "term": str(row[7] or ""),
        "exam_date": str(row[8] or ""),
        "page_count": int(row[9] or 0),
        "question_count": int(row[10] or 0),
        "owner_name": str(row[4] or ""),
        "owner_user_no": int(row[3] or 0),
        "created_at": str(row[13] or ""),
        "updated_at": str(row[14] or row[13] or ""),
        "grade": str(row[15] or "") if len(row) > 15 else "",
        "org_code": str(row[2] or ""),
        "global": not str(row[2] or "").strip(),
        "mine": int(row[3] or 0) == int(user_no),
        "share_code": str(row[1] or ""),
    }


def _nova_exam_share_plan(row: tuple) -> dict | None:
    try:
        plan = json.loads(str(row[11] or "") or "{}")
    except Exception:
        return None
    return plan if isinstance(plan, dict) else None


def _nova_exam_share_find_owned(conn, user_no: int, share_id: str = "", clean: dict | None = None):
    """找一份属于当前老师的有效共享：优先按 id，其次按 name/subject/term/date 精确匹配。"""
    if share_id:
        cur = conn.execute(
            "SELECT share_id, share_code, owner_user_no, created_at FROM nova_exam_shares "
            "WHERE share_id=? AND revoked=0",
            (share_id,),
        )
        row = cur.fetchone()
        if not row or int(row[2] or 0) != int(user_no):
            return None
        return row
    if clean is None:
        return None
    cur = conn.execute(
        "SELECT share_id, share_code, owner_user_no, created_at FROM nova_exam_shares "
        "WHERE owner_user_no=? AND revoked=0 AND name=? "
        "AND COALESCE(subject,'')=? AND COALESCE(term,'')=? "
        "AND COALESCE(grade,'')=? "
        "AND (COALESCE(exam_date,'')=? OR COALESCE(exam_date,'')='') "
        "ORDER BY created_at DESC LIMIT 1",
        (int(user_no), clean["name"], clean["subject"], clean["term"], clean["grade"], clean["exam_date"]),
    )
    return cur.fetchone()


def _nova_exam_share_apply_update(conn, share_id: str, clean: dict, t: str, user_no: int, ip: object):
    conn.execute(
        "UPDATE nova_exam_shares SET name=?, subject=?, term=?, grade=?, exam_date=?, "
        "page_count=?, question_count=?, plan_json=?, updated_at=? WHERE share_id=?",
        (
            clean["name"], clean["subject"], clean["term"], clean["grade"], clean["exam_date"],
            int(clean["page_count"]), int(clean["question_count"]), clean["plan_json"],
            t, share_id,
        ),
    )
    _audit_append(conn, f"user:{user_no}", str(ip or ""), "exam_share_update",
                  {"share_id": share_id, "pages": clean["page_count"], "questions": clean["question_count"]})


def nova_exam_share_create(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """创建共享；若同一老师已有同名同科目同日期共享，则原地更新（共享码不变）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        clean = _nova_exam_share_clean(payload)
        if clean is None:
            return {"ok": False, "error": "invalid_plan"}

        lic = _campus_license_info(conn, int(user_no))
        org_code = str(lic.get("org_code") or "").strip()
        cur = conn.execute(
            "SELECT COALESCE(real_name,''), COALESCE(phone,'') FROM users WHERE user_no=?",
            (int(user_no),),
        )
        urow = cur.fetchone() or ("", "")
        owner_name = str(urow[0] or urow[1] or "").strip()[:40]

        requested_id = str((payload or {}).get("id") or "").strip() if isinstance(payload, dict) else ""
        if requested_id:
            cur = conn.execute(
                "SELECT share_id, share_code, owner_user_no, created_at FROM nova_exam_shares "
                "WHERE share_id=? AND revoked=0",
                (requested_id,),
            )
            owned = cur.fetchone()
            if owned and int(owned[2] or 0) != int(user_no):
                return {"ok": False, "error": "not_owner"}
            if not owned:
                requested_id = ""   # 旧记录已删除：按新共享处理

        existing = None
        if requested_id:
            existing = _nova_exam_share_find_owned(conn, int(user_no), share_id=requested_id)
        if existing is None and not requested_id:
            existing = _nova_exam_share_find_owned(conn, int(user_no), clean=clean)

        t = now_iso()
        if existing is not None:
            share_id = str(existing[0] or "")
            share_code = str(existing[1] or "")
            created_at = str(existing[3] or t)
            conn.execute("BEGIN IMMEDIATE;")
            _nova_exam_share_apply_update(conn, share_id, clean, t, int(user_no), ip)
            conn.commit()
            item = {
                "id": share_id, "share_code": share_code, "name": clean["name"],
                "grade": clean["grade"], "subject": clean["subject"], "term": clean["term"],
                "exam_date": clean["exam_date"], "page_count": clean["page_count"],
                "question_count": clean["question_count"], "owner_name": owner_name,
                "owner_user_no": int(user_no), "created_at": created_at, "updated_at": t,
                "global": not org_code, "mine": True,
            }
            return {"ok": True, "share_code": share_code, "updated": True, "item": item}

        cur = conn.execute(
            "SELECT COUNT(*) FROM nova_exam_shares WHERE owner_user_no=? AND revoked=0",
            (int(user_no),),
        )
        if int((cur.fetchone() or [0])[0] or 0) >= NOVA_EXAM_SHARE_MAX_PER_USER:
            return {"ok": False, "error": "share_too_many"}

        share_id = "ex_" + uuid.uuid4().hex[:12]
        share_code = ""
        for _ in range(8):
            cand = "".join(secrets.choice(NOVA_EXAM_SHARE_ALPHABET) for _ in range(8))
            cur = conn.execute("SELECT 1 FROM nova_exam_shares WHERE share_code=?", (cand,))
            if not cur.fetchone():
                share_code = cand
                break
        if not share_code:
            return {"ok": False, "error": "server_error", "detail": "share_code"}

        conn.execute("BEGIN IMMEDIATE;")
        conn.execute(
            "INSERT INTO nova_exam_shares("
            "share_id, share_code, org_code, owner_user_no, owner_name, name, subject, term, "
            "exam_date, page_count, question_count, plan_json, revoked, created_at, updated_at, grade"
            ") VALUES(?,?,?,?,?,?,?,?,?,?,?,?,0,?,?,?)",
            (
                share_id, share_code, org_code, int(user_no), owner_name,
                clean["name"], clean["subject"], clean["term"], clean["exam_date"],
                int(clean["page_count"]), int(clean["question_count"]), clean["plan_json"],
                t, t, clean["grade"],
            ),
        )
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "exam_share_create",
                      {"share_id": share_id, "pages": clean["page_count"], "questions": clean["question_count"]})
        conn.commit()
        item = {
            "id": share_id, "share_code": share_code, "name": clean["name"],
            "grade": clean["grade"], "subject": clean["subject"], "term": clean["term"],
            "exam_date": clean["exam_date"], "page_count": clean["page_count"],
            "question_count": clean["question_count"], "owner_name": owner_name,
            "owner_user_no": int(user_no), "created_at": t, "updated_at": t,
            "global": not org_code, "mine": True,
        }
        return {"ok": True, "share_code": share_code, "updated": False, "item": item}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_exam_share_update(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """发布者修改已共享的考试：原地覆盖方案，保留共享码与发布时间。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        if not isinstance(payload, dict):
            return {"ok": False, "error": "invalid_plan"}
        share_id = str(payload.get("id") or "").strip()
        if not share_id:
            return {"ok": False, "error": "share_not_found"}
        clean = _nova_exam_share_clean(payload)
        if clean is None:
            return {"ok": False, "error": "invalid_plan"}

        cur = conn.execute(
            "SELECT " + NOVA_EXAM_SHARE_SELECT + " FROM nova_exam_shares WHERE share_id=?",
            (share_id,),
        )
        row = cur.fetchone()
        if not row or int(row[12] or 0) != 0:
            return {"ok": False, "error": "share_not_found"}
        if int(row[3] or 0) != int(user_no):
            return {"ok": False, "error": "not_owner"}

        t = now_iso()
        conn.execute("BEGIN IMMEDIATE;")
        _nova_exam_share_apply_update(conn, share_id, clean, t, int(user_no), ip)
        conn.commit()
        item = _nova_exam_share_item(
            (row[0], row[1], row[2], row[3], row[4], clean["name"], clean["subject"],
             clean["term"], clean["exam_date"], clean["page_count"], clean["question_count"],
             clean["plan_json"], 0, row[13], t, clean["grade"]),
            int(user_no),
        )
        return {"ok": True, "share_code": str(row[1] or ""), "updated": True, "item": item}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_exam_share_list(db_path: str, token: object, grade: object = "", subject: object = "",
                         keyword: object = "") -> dict:
    """列出同单位（或自己）仍有效的共享考试；不返回方案正文。

    支持按 年级 / 科目 / 关键字（考试名或发布人）筛选：学校范围由 token 所属单位决定，
    老师只能看到本校（或全局）共享。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        lic = _campus_license_info(conn, int(user_no))
        org_code = str(lic.get("org_code") or "").strip()
        if org_code:
            cur = conn.execute(
                "SELECT " + NOVA_EXAM_SHARE_SELECT + " FROM nova_exam_shares "
                "WHERE revoked=0 AND (org_code=? OR org_code='' OR owner_user_no=?) "
                "ORDER BY updated_at DESC LIMIT 200",
                (org_code, int(user_no)),
            )
        else:
            cur = conn.execute(
                "SELECT " + NOVA_EXAM_SHARE_SELECT + " FROM nova_exam_shares "
                "WHERE revoked=0 AND (org_code='' OR owner_user_no=?) "
                "ORDER BY updated_at DESC LIMIT 200",
                (int(user_no),),
            )
        g = str(grade or "").strip()
        subj = str(subject or "").strip()
        kw = str(keyword or "").strip().lower()
        items = []
        for row in (cur.fetchall() or []):
            it = _nova_exam_share_item(row, int(user_no))
            if g and it["grade"] != g:
                continue
            if subj and it["subject"] != subj:
                continue
            if kw and kw not in (it["name"] + " " + it["owner_name"]).lower():
                continue
            items.append(it)
        return {"ok": True, "items": items[:50]}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def _nova_exam_share_find(conn, user_no: int, share_id: str = "", share_code: str = ""):
    """按 id 或 code 找到一份有效共享，并校验同单位/本人权限。"""
    if share_id:
        cur = conn.execute(
            "SELECT " + NOVA_EXAM_SHARE_SELECT + " FROM nova_exam_shares WHERE share_id=?",
            (share_id,),
        )
    elif share_code:
        cur = conn.execute(
            "SELECT " + NOVA_EXAM_SHARE_SELECT + " FROM nova_exam_shares WHERE share_code=?",
            (share_code,),
        )
    else:
        return None, {"ok": False, "error": "invalid_share_code"}
    row = cur.fetchone()
    if not row or int(row[12] or 0) != 0:
        return None, {"ok": False, "error": "share_not_found"}

    lic = _campus_license_info(conn, int(user_no))
    my_org = str(lic.get("org_code") or "").strip()
    row_org = str(row[2] or "").strip()
    if int(row[3] or 0) != int(user_no) and row_org:
        # 有单位的共享只给同单位老师；org_code 为空视为管理员/全局共享，允许所有登录老师加入
        if not my_org or my_org != row_org:
            return None, {"ok": False, "error": "not_same_org"}
    return row, None


def nova_exam_share_get(db_path: str, token: object, share_id: object) -> dict:
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        row, err = _nova_exam_share_find(conn, int(user_no), share_id=str(share_id or "").strip())
        if err:
            return err
        plan = _nova_exam_share_plan(row)
        if plan is None:
            return {"ok": False, "error": "share_corrupted"}
        return {"ok": True, "item": _nova_exam_share_item(row, int(user_no)), "plan": plan}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_exam_share_join(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        if not isinstance(payload, dict):
            return {"ok": False, "error": "invalid_share_code"}
        share_id = str(payload.get("id") or "").strip()
        share_code = str(payload.get("code") or "").strip().upper()
        row, err = _nova_exam_share_find(conn, int(user_no), share_id=share_id, share_code=share_code)
        if err:
            return err
        plan = _nova_exam_share_plan(row)
        if plan is None:
            return {"ok": False, "error": "share_corrupted"}
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "exam_share_join",
                      {"share_id": str(row[0] or "")})
        conn.commit()
        return {"ok": True, "item": _nova_exam_share_item(row, int(user_no)), "plan": plan}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_exam_share_revoke(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        share_id = str((payload or {}).get("id") or "").strip() if isinstance(payload, dict) else ""
        if not share_id:
            return {"ok": False, "error": "invalid_share_code"}
        cur = conn.execute(
            "SELECT owner_user_no FROM nova_exam_shares WHERE share_id=?",
            (share_id,),
        )
        row = cur.fetchone()
        if not row or int(row[0] or 0) != int(user_no):
            return {"ok": False, "error": "not_owner"}
        conn.execute("UPDATE nova_exam_shares SET revoked=1, updated_at=? WHERE share_id=?",
                     (now_iso(), share_id))
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "exam_share_revoke",
                      {"share_id": share_id})
        conn.commit()
        return {"ok": True}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def _get_token(h, q, payload=None) -> str:
    return h._bearer_token(q) or str((payload or {}).get("token") or "").strip()


@route("GET", "/nova/exam/share/list")
def handle_nova_exam_share_list(h, q, payload=None):
    h._send_result(nova_exam_share_list(
        h.server.db_path, _get_token(h, q),
        (q.get("grade") or [""])[0],
        (q.get("subject") or [""])[0],
        (q.get("q") or [""])[0],
    ))


@route("GET", "/nova/exam/share/get")
def handle_nova_exam_share_get(h, q, payload=None):
    h._send_result(nova_exam_share_get(
        h.server.db_path, _get_token(h, q), (q.get("id") or [""])[0],
    ))


@route("POST", "/nova/exam/share/create")
def handle_nova_exam_share_create(h, q, payload=None):
    h._send_result(nova_exam_share_create(
        h.server.db_path, _get_token(h, q, payload), payload, str(h.client_address[0] or ""),
    ))


@route("POST", "/nova/exam/share/update")
def handle_nova_exam_share_update(h, q, payload=None):
    h._send_result(nova_exam_share_update(
        h.server.db_path, _get_token(h, q, payload), payload, str(h.client_address[0] or ""),
    ))


@route("POST", "/nova/exam/share/join")
def handle_nova_exam_share_join(h, q, payload=None):
    h._send_result(nova_exam_share_join(
        h.server.db_path, _get_token(h, q, payload), payload, str(h.client_address[0] or ""),
    ))


@route("POST", "/nova/exam/share/revoke")
def handle_nova_exam_share_revoke(h, q, payload=None):
    h._send_result(nova_exam_share_revoke(
        h.server.db_path, _get_token(h, q, payload), payload, str(h.client_address[0] or ""),
    ))
