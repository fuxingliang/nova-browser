# -*- coding: utf-8 -*-
"""家长端注册与再绑定（Phase 8 从 install_server.py 迁出）。

- `/parent/register`：手机号 + 密码 + 绑定码 → 建家长账号并绑定第一个孩子
- `/parent/bind`：已登录家长再绑一个孩子

家长不是付费用户，不走授权/功能位门禁；纯函数在 core/accounts.py，
绑定码消费与孩子列表复用 features/scores.py。
"""

from __future__ import annotations

import sqlite3
import traceback

from core.accounts import (
    _CAMPUS_PHONE_RE,
    _campus_issue_token,
    _hash_password_v2,
    _login_guard,
    _login_record_fail,
    _login_record_ok,
    _valid_password,
)
from core.common import _audit_append, now_iso
from core.runtime import host_namespace
from features.scores import (
    _NOVA_MAX_CHILDREN,
    _nova_children_of,
    _nova_code_preview,
    _nova_parent_guard,
    _nova_redeem_code,
    nova_parent_invite,
    nova_parent_remove,
)

__all__ = ["nova_parent_register", "nova_parent_bind"]

_SYNCED = False


def _sync() -> None:
    """把主入口的全局名字注入本模块（只做一次，跳过已有名字）。"""
    global _SYNCED
    if _SYNCED:
        return
    for k, v in host_namespace().items():
        if not k.startswith("__") and k not in globals():
            globals()[k] = v
    _SYNCED = True


def attach() -> None:
    """由主入口在 serve() 启动时调用，确保共享函数已注入。"""
    _sync()


def nova_parent_register(db_path: str, phone: object, password: object, real_name: object,
                         code: object, device_id: object = "", ip: object = "") -> dict:
    """家长注册：手机号 + 密码 + 绑定码 → 建家长账号并绑定第一个孩子，同时签发 token。"""
    _sync()
    ph = str(phone or "").strip()
    p = str(password or "")
    nm = str(real_name or "").strip()[:20]
    cd = str(code or "").strip().upper()
    ip_s = str(ip or "").strip()
    if not _CAMPUS_PHONE_RE.fullmatch(ph):
        return {"ok": False, "error": "invalid_phone"}
    if not _valid_password(p):
        return {"ok": False, "error": "weak_password"}
    if not cd:
        return {"ok": False, "error": "invalid_code"}
    guard = _login_guard("parent:" + ph, ip_s)
    if guard:
        return guard
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        # 姓名统一用「学生的姓名」：家长不用填、也改不了，避免出现“刘嘉惠拿了拿了”这类乱填，
        # 让管理台审计、家人共享里看到的名字始终对得上孩子。
        preview = _nova_code_preview(conn, cd)
        if not preview.get("ok"):
            _login_record_fail("parent:" + ph)
            return {"ok": False, "error": str(preview.get("error") or "invalid_code")}
        nm = str(preview.get("name") or "").strip()[:20]

        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT user_no, COALESCE(role,'') FROM users WHERE phone=? OR username=?", (ph, ph))
        row = cur.fetchone()
        t = now_iso()
        h, s = _hash_password_v2(p)
        if row:
            old_no = int(row[0] or 0)
            role = str(row[1] or "")
            kids = int((conn.execute(
                "SELECT COUNT(*) FROM nova_parent_students WHERE parent_user_no=?", (old_no,)
            ).fetchone() or [0])[0] or 0)
            # 老师移除家长后，账号还留在库里但已经没有孩子：同一个手机号应能凭新绑定码重新注册，
            # 否则这个手机就永久注册不了了。仍有孩子的账号要求直接登录，避免误建第二个账号。
            if role != "parent" or kids > 0:
                conn.rollback()
                return {"ok": False, "error": "phone_taken"}
            user_no = old_no
            conn.execute(
                "UPDATE users SET password_hash=?, salt=?, algo='pbkdf2_sha256', "
                "real_name=CASE WHEN ?<>'' THEN ? ELSE real_name END, status='active', updated_at=? "
                "WHERE user_no=?",
                (h, s, nm, nm, t, int(user_no)),
            )
        else:
            user_no = _campus_next_user_no(conn)
            conn.execute(
                "INSERT INTO users(user_no, username, phone, real_name, password_hash, salt, algo, role, status, created_at, updated_at) "
                "VALUES(?,?,?,?,?,?,?,?,?,?,?)",
                (int(user_no), ph, ph, nm, h, s, "pbkdf2_sha256", "parent", "active", t, t),
            )
        got = _nova_redeem_code(conn, cd, int(user_no))
        if not got.get("ok"):
            conn.rollback()
            _login_record_fail("parent:" + ph)
            return {"ok": False, "error": str(got.get("error") or "invalid_code")}
        tok = _campus_issue_token(conn, int(user_no), str(device_id or "").strip(), "user")
        _audit_append(conn, f"user:{user_no}", ip_s, "parent_register",
                      {"phone": ph, "student_key": got.get("student_key")})
        _login_record_ok("parent:" + ph)
        conn.commit()
        return {
            "ok": True, "user_no": int(user_no), "phone": ph, "real_name": nm, "role": "parent",
            "token": tok["token"], "token_expires_at": tok["expires_at"],
            "children": _nova_children_of(conn, int(user_no)),
        }
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_parent_bind(db_path: str, token: object, code: object, ip: object = "") -> dict:
    """已登录家长再绑一个孩子（二孩/双胞胎）。"""
    _sync()
    ip_s = str(ip or "").strip()
    cd = str(code or "").strip().upper()
    guard = _login_guard("bind:" + ip_s, ip_s)
    if guard:
        return guard
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        user_no, err = _nova_parent_guard(conn, str(token or ""))
        if err:
            return err
        if not cd:
            return {"ok": False, "error": "invalid_code"}
        cur = conn.execute("SELECT COUNT(*) FROM nova_parent_students WHERE parent_user_no=?", (int(user_no),))
        cnt = int((cur.fetchone() or [0])[0] or 0)
        if cnt >= _NOVA_MAX_CHILDREN:
            return {"ok": False, "error": "too_many_children"}
        conn.execute("BEGIN IMMEDIATE;")
        got = _nova_redeem_code(conn, cd, int(user_no))
        if not got.get("ok"):
            conn.rollback()
            _login_record_fail("bind:" + ip_s)
            return {"ok": False, "error": str(got.get("error") or "invalid_code")}
        _audit_append(conn, f"user:{user_no}", ip_s, "parent_bind", {"student_key": got.get("student_key")})
        _login_record_ok("bind:" + ip_s)
        conn.commit()
        return {"ok": True, "children": _nova_children_of(conn, int(user_no))}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def handle_parent_post(h, q, payload, path: str) -> bool:
    _sync()
    db_path = h.server.db_path

    if path == "/parent/register":
        h._send_result(nova_parent_register(
            db_path,
            payload.get("phone"),
            payload.get("password"),
            payload.get("real_name"),
            payload.get("code"),
            payload.get("device_id"),
            str(h.client_address[0] or ""),
        ))
        return True

    if path == "/parent/bind":
        h._send_result(nova_parent_bind(
            db_path,
            h._bearer_token(q) or str(payload.get("token") or "").strip(),
            payload.get("code"),
            str(h.client_address[0] or ""),
        ))
        return True

    # 家人共享：已绑定的家长邀请家人（一码一人，最多 3 个账号/学生）
    if path == "/parent/invite":
        h._send_result(nova_parent_invite(
            db_path,
            h._bearer_token(q) or str(payload.get("token") or "").strip(),
            payload.get("student_key") or payload.get("child"),
            str(h.client_address[0] or ""),
        ))
        return True

    # 移除家人（只能移除自己邀请的人）或自己退出共享
    if path == "/parent/remove":
        h._send_result(nova_parent_remove(
            db_path,
            h._bearer_token(q) or str(payload.get("token") or "").strip(),
            payload.get("student_key") or payload.get("child"),
            payload.get("parent_user_no"),
            str(h.client_address[0] or ""),
        ))
        return True

    return False
