# -*- coding: utf-8 -*-
"""老师扫码登录（nova_qr_login）。

Phase 5 从 install_server.py 迁出：
- POST /auth/qr/create   电脑生成一次性二维码（key 进二维码，poll 只给电脑）
- POST /auth/qr/confirm  手机（老师 H5）带会话 token 确认
- GET  /auth/qr/poll     电脑轮询；确认后换取独立的会话 token
"""

from __future__ import annotations

import hmac
import secrets
import sqlite3
import traceback
from datetime import datetime, timedelta, timezone

from core.auth import _CAMPUS_TOKEN_DAYS, _campus_profile, _campus_token_row
from core.common import _audit_append, _parse_iso, now_iso
from core.login_logs import EVENT_QR_LOGIN, record_login_event
from core.routes import route
from core.runtime import host

_NOVA_QR_TTL_SEC = 300          # 二维码有效期（秒）；留足在手机上输账号密码的时间


def _ensure_tables(conn) -> None:
    host("ensure_tables")(conn)


def _nova_qr_secret() -> str:
    return secrets.token_urlsafe(24)


def nova_qr_create(db_path: str, device_id: object, ip: object = "") -> dict:
    """生成一次扫码登录。key 进二维码，poll 只在响应里给电脑（绝不进二维码）。"""
    ip_s = str(ip or "").strip()
    guard = host("_login_guard")("qrcreate:" + ip_s, ip_s)
    if guard:
        return guard
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        now = datetime.now(timezone.utc)
        t = now.isoformat()
        exp = (now + timedelta(seconds=_NOVA_QR_TTL_SEC)).isoformat()
        key = _nova_qr_secret()
        poll = _nova_qr_secret()
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute("DELETE FROM auth_qr_logins WHERE expires_at<?", (t,))
        conn.execute(
            "INSERT INTO auth_qr_logins(qr_key, poll_secret, status, user_no, device_id, created_at, expires_at, confirmed_at, used_at) "
            "VALUES(?,?,?,?,?,?,?,?,?)",
            (key, poll, "pending", 0, str(device_id or "").strip()[:80], t, exp, "", ""),
        )
        conn.commit()
        return {"ok": True, "key": key, "poll": poll,
                "expires_at": exp, "expires_sec": _NOVA_QR_TTL_SEC}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_qr_confirm(db_path: str, token: object, key: object, ip: object = "") -> dict:
    """手机端确认：把这个二维码登录授权给当前登录的老师账号。"""
    ip_s = str(ip or "").strip()
    k = str(key or "").strip()
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        row = _campus_token_row(conn, str(token or "").strip(), "user")
        if not row:
            return {"ok": False, "error": "invalid_token", "_http": 401}
        user_no = int(row["user_no"])
        cur = conn.execute("SELECT COALESCE(role,'user'), COALESCE(status,'active'), "
                           "COALESCE(phone,''), COALESCE(real_name,'') FROM users WHERE user_no=?", (user_no,))
        u = cur.fetchone()
        if not u:
            return {"ok": False, "error": "invalid_token", "_http": 401}
        if str(u[0] or "user").strip().lower() == "parent":
            return {"ok": False, "error": "not_teacher", "_http": 403}
        if str(u[1] or "").strip().lower() not in ("", "active"):
            return {"ok": False, "error": "account_disabled", "_http": 403}
        if not k:
            return {"ok": False, "error": "qr_expired"}
        cur = conn.execute("SELECT status, expires_at FROM auth_qr_logins WHERE qr_key=?", (k,))
        q = cur.fetchone()
        if not q:
            return {"ok": False, "error": "qr_expired"}
        st = str(q[0] or "").strip()
        exp = _parse_iso(str(q[1] or "").strip())
        if exp is not None and exp.tzinfo is None:
            exp = exp.replace(tzinfo=timezone.utc)
        if not exp or exp <= datetime.now(timezone.utc):
            conn.execute("DELETE FROM auth_qr_logins WHERE qr_key=?", (k,))
            conn.commit()
            return {"ok": False, "error": "qr_expired"}
        if st != "pending":
            return {"ok": False, "error": "qr_used"}
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute(
            "UPDATE auth_qr_logins SET status='confirmed', user_no=?, confirmed_at=? "
            "WHERE qr_key=? AND status='pending'",
            (int(user_no), now_iso(), k),
        )
        if int(getattr(cur, "rowcount", 0) or 0) != 1:
            conn.rollback()
            return {"ok": False, "error": "qr_used"}
        _audit_append(conn, f"user:{user_no}", ip_s, "qr_login_confirm", {})
        conn.commit()
        return {"ok": True, "status": "confirmed", "user_no": int(user_no),
                "phone": str(u[2] or ""), "real_name": str(u[3] or "")}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_qr_poll(db_path: str, key: object, poll_secret: object, ip: object = "") -> dict:
    """电脑轮询。只有同时拿到 key 与 poll 才能取；查到后立即作废该二维码。"""
    ip_s = str(ip or "").strip()
    k = str(key or "").strip()
    ps = str(poll_secret or "").strip()
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        # 注意：以下所有失败都回 qr_expired —— 不向只看到二维码的人泄露内部状态
        cur = conn.execute(
            "SELECT poll_secret, status, user_no, device_id, expires_at FROM auth_qr_logins WHERE qr_key=?", (k,))
        row = cur.fetchone()
        if not row:
            return {"ok": False, "error": "qr_expired"}
        if not hmac.compare_digest(str(row[0] or ""), ps):
            return {"ok": False, "error": "qr_expired"}
        st = str(row[1] or "").strip()
        exp = _parse_iso(str(row[4] or "").strip())
        if exp is not None and exp.tzinfo is None:
            exp = exp.replace(tzinfo=timezone.utc)
        if st == "pending":
            if not exp or exp <= datetime.now(timezone.utc):
                conn.execute("DELETE FROM auth_qr_logins WHERE qr_key=?", (k,))
                conn.commit()
                return {"ok": False, "error": "qr_expired"}
            return {"ok": True, "status": "pending"}
        if st == "used":
            return {"ok": False, "error": "qr_used"}
        if st != "confirmed":
            return {"ok": False, "error": "qr_expired"}
        user_no = int(row[2] or 0)
        if user_no <= 0:
            return {"ok": False, "error": "qr_expired"}
        conn.execute("BEGIN IMMEDIATE;")
        # 抢占式作废：并发轮询时只有一条能把 confirmed 改成 used
        cur = conn.execute(
            "UPDATE auth_qr_logins SET status='used', used_at=? WHERE qr_key=? AND status='confirmed'",
            (now_iso(), k),
        )
        if int(getattr(cur, "rowcount", 0) or 0) != 1:
            conn.rollback()
            return {"ok": False, "error": "qr_used"}
        # ⚠️ 这里**不能**用 _campus_issue_token —— 它会
        #    `DELETE FROM auth_tokens WHERE user_no=? AND scope=?`（单会话策略），
        #    结果是：老师在手机上刚点完「确认登录」，手机自己的登录立刻被踢掉。
        #    扫码登录的语义是"再开一台设备"，所以直接插一条独立会话（与手机并存）。
        qr_token = secrets.token_urlsafe(32)
        qr_exp = (datetime.now(timezone.utc) + timedelta(days=_CAMPUS_TOKEN_DAYS)).isoformat()
        conn.execute(
            "INSERT INTO auth_tokens(token, user_no, device_id, scope, created_at, expires_at) VALUES(?,?,?,?,?,?)",
            (qr_token, int(user_no), str(row[3] or "") or "qr-login", "user", now_iso(), qr_exp),
        )
        _audit_append(conn, f"user:{user_no}", ip_s, "qr_login_ok", {})
        record_login_event(conn, int(user_no), EVENT_QR_LOGIN, ip_s, str(row[3] or "") or "qr-login", "")
        prof = _campus_profile(conn, user_no)
        cur = conn.execute("SELECT COALESCE(phone,''), COALESCE(real_name,''), COALESCE(role,'user') "
                           "FROM users WHERE user_no=?", (user_no,))
        u = cur.fetchone() or ("", "", "user")
        conn.commit()
        return {
            "ok": True, "status": "confirmed",
            "token": qr_token, "token_expires_at": qr_exp,
            "user_no": user_no,
            "phone": str(u[0] or ""), "real_name": str(u[1] or ""), "role": str(u[2] or "user"),
            **prof,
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


@route("GET", "/auth/qr/poll")
def handle_nova_qr_poll(h, q, payload=None):
    h._send_result(nova_qr_poll(
        h.server.db_path,
        (q.get("k") or [""])[0],
        (q.get("p") or [""])[0],
        str(h.client_address[0] or ""),
    ))


@route("POST", "/auth/qr/create")
def handle_nova_qr_create(h, q, payload=None):
    h._send_result(nova_qr_create(
        h.server.db_path,
        (payload or {}).get("device_id"),
        str(h.client_address[0] or ""),
    ))


@route("POST", "/auth/qr/confirm")
def handle_nova_qr_confirm(h, q, payload=None):
    h._send_result(nova_qr_confirm(
        h.server.db_path,
        h._bearer_token(q) or str((payload or {}).get("token") or "").strip(),
        (payload or {}).get("key"),
        str(h.client_address[0] or ""),
    ))
