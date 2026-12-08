# -*- coding: utf-8 -*-
"""账号基础能力（Phase 8：从 install_server.py 抽出的纯函数）。

- 口令哈希/校验、密码强度、实名校验
- 登录失败限流（进程内内存计数）
- 授权码原子消费、会话 token 签发
- 忘记密码一次性重置码的生成/哈希

这里不碰 HTTP，也不依赖主入口；数据库连接由调用方传入。
"""

from __future__ import annotations

import hashlib
import hmac
import re
import secrets
import sqlite3
import threading
import time
import uuid
from datetime import datetime, timedelta, timezone

from core.auth import _CAMPUS_TOKEN_DAYS
from core.common import _parse_iso, now_iso

_CAMPUS_PBKDF2_ITER = 200_000
_CAMPUS_DEFAULT_DAYS = 365
_CAMPUS_NAME_MAX = 30
_CAMPUS_RESET_CODE_LEN = 6
_CAMPUS_RESET_CODE_TTL_SEC = 86400
_CAMPUS_RESET_MAX_ATTEMPTS = 5
_CAMPUS_CODE_ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
_CAMPUS_PHONE_RE = re.compile(r"^1\d{10}$")

# 登录失败限流（进程内内存计数；服务重启即清零，不影响正常使用）
_LOGIN_MAX_FAILS = 5          # 按账号：连续失败达该次数即锁定
_LOGIN_LOCK_SEC = 60          # 按账号：锁定时长（秒）
_LOGIN_IP_MAX_PER_MIN = 60    # 按 IP：每分钟登录请求上限（学校多为 NAT 共用出口，需放宽）
_login_lock = threading.Lock()
_login_fails: dict = {}       # account -> [fails, first_fail_ts, locked_until_ts]
_login_ip_hits: dict = {}     # ip -> [ts, ...]


def _hash_password(password: str, salt: str | None = None) -> tuple[str, str]:
    if not salt:
        salt = uuid.uuid4().hex
    h = hashlib.sha256((str(password) + str(salt)).encode("utf-8")).hexdigest()
    return h, salt


def _hash_password_v2(password: str, salt: str | None = None, algo: str = "pbkdf2_sha256") -> tuple[str, str]:
    """口令哈希：默认 PBKDF2-HMAC-SHA256（带随机盐）。"""
    if not salt:
        salt = uuid.uuid4().hex
    if str(algo or "").strip().lower() == "pbkdf2_sha256":
        h = hashlib.pbkdf2_hmac(
            "sha256", str(password).encode("utf-8"), str(salt).encode("utf-8"), _CAMPUS_PBKDF2_ITER
        ).hex()
        return h, salt
    return _hash_password(password, salt)


def _verify_password_v2(password: str, hash_hex: str, salt: str, algo: str) -> bool:
    a = str(algo or "").strip().lower() or "sha256"
    try:
        if a == "pbkdf2_sha256":
            got = hashlib.pbkdf2_hmac(
                "sha256", str(password).encode("utf-8"), str(salt or "").encode("utf-8"), _CAMPUS_PBKDF2_ITER
            ).hex()
        else:
            got, _ = _hash_password(password, salt)
        return hmac.compare_digest(str(got or ""), str(hash_hex or ""))
    except Exception:
        return False


def _valid_real_name(name: object) -> bool:
    """实名姓名：1-30 个可打印字符，不含换行/制表（中英文、空格、·、- 等均可）。"""
    s = str(name or "").strip()
    if not s or len(s) > _CAMPUS_NAME_MAX:
        return False
    return all(ch.isprintable() and ch not in "\r\n\t" for ch in s)


def _valid_password(password: str) -> bool:
    p = str(password or "")
    if len(p) < 8 or len(p) > 64:
        return False
    has_alpha = any(c.isalpha() for c in p)
    has_digit = any(c.isdigit() for c in p)
    return bool(has_alpha and has_digit)


def _valid_password_admin(password: str) -> bool:
    """管理员下发/重置密码：放宽为 6-64 位任意字符，便于学校统一发初始密码（用户随后可自助改密）。"""
    p = str(password or "")
    return 6 <= len(p) <= 64


def _login_guard(account: str, ip: str) -> dict | None:
    """登录前置检查：返回非 None 表示拦截（含 error/retry_after_sec），None 表示放行。
    账号维度：连续失败达阈值后短暂锁定；IP 维度：每分钟请求数上限（防脚本扫库）。"""
    now = time.time()
    with _login_lock:
        if ip:
            hits = [t for t in (_login_ip_hits.get(ip) or []) if now - t < 60.0]
            if len(hits) >= _LOGIN_IP_MAX_PER_MIN:
                _login_ip_hits[ip] = hits
                return {"ok": False, "error": "too_many_requests",
                        "retry_after_sec": max(1, int(60 - (now - hits[0])))}
            hits.append(now)
            _login_ip_hits[ip] = hits
        rec = _login_fails.get(account)
        if rec and float(rec[2] or 0.0) > now:
            return {"ok": False, "error": "login_locked",
                    "retry_after_sec": max(1, int(float(rec[2]) - now))}
        # 轻量清理，避免字典无限增长
        if len(_login_fails) > 2000:
            for k, v in list(_login_fails.items()):
                if float(v[2] or 0.0) <= now and now - float(v[1] or now) > 600:
                    _login_fails.pop(k, None)
        if len(_login_ip_hits) > 2000:
            for k, v in list(_login_ip_hits.items()):
                if not [t for t in v if now - t < 60.0]:
                    _login_ip_hits.pop(k, None)
    return None


def _login_record_fail(account: str) -> None:
    """记一次登录失败；达到阈值则锁定该账号一段时间。"""
    now = time.time()
    with _login_lock:
        fails, first, _lu = (_login_fails.get(account) or [0, now, 0.0])
        fails = int(fails) + 1
        locked_until = 0.0
        if fails >= _LOGIN_MAX_FAILS:
            locked_until = now + _LOGIN_LOCK_SEC
            fails = 0  # 锁定后计数归零，解锁后重新累计
            first = now
        _login_fails[account] = [fails, first if first else now, locked_until]


def _login_record_ok(account: str) -> None:
    """登录成功：清除该账号的失败计数。"""
    with _login_lock:
        _login_fails.pop(account, None)


def _campus_issue_token(
    conn: sqlite3.Connection,
    user_no: int,
    device_id: str = "",
    scope: str = "user",
    days: int = _CAMPUS_TOKEN_DAYS,
) -> dict:
    t = now_iso()
    exp = (datetime.now(timezone.utc) + timedelta(days=int(days or _CAMPUS_TOKEN_DAYS))).isoformat()
    token = secrets.token_urlsafe(32)
    # 同一账号允许多台设备同时在线（手机 + 电脑）：只顶掉"本设备"的旧会话。
    # 以前这里按 user_no 全删，桌面端一登录就把扫码登录的手机踢下线，手机端每次都要重新输密码。
    conn.execute(
        "DELETE FROM auth_tokens WHERE user_no=? AND scope=? AND device_id=?",
        (int(user_no), str(scope), str(device_id or "")),
    )
    conn.execute(
        "INSERT INTO auth_tokens(token, user_no, device_id, scope, created_at, expires_at) VALUES(?,?,?,?,?,?)",
        (token, int(user_no), str(device_id or ""), str(scope), t, exp),
    )
    return {"token": token, "expires_at": exp}


def _campus_consume_code(conn: sqlite3.Connection, code: str, user_no: int, need_type: str | None = None) -> dict:
    """原子占用一张授权码（一码一户，用完即焚）。成功：{ok, org_code, duration_days, code_type}。"""
    cd = str(code or "").strip().upper()
    if not cd:
        return {"ok": False, "error": "invalid_code"}
    cur = conn.execute(
        "SELECT org_code, code_type, duration_days, status, expire_at FROM registration_codes WHERE code=?", (cd,)
    )
    row = cur.fetchone()
    if not row:
        return {"ok": False, "error": "invalid_code"}
    org_code, code_type, dur, status, code_exp = row
    ct = str(code_type or "").strip().upper()
    if str(status or "").strip().upper() != "UNUSED":
        return {"ok": False, "error": "invalid_code"}
    code_exp_s = str(code_exp or "").strip()
    if code_exp_s:
        dt = _parse_iso(code_exp_s)
        if dt is not None:
            if dt.tzinfo is None:
                dt = dt.replace(tzinfo=timezone.utc)
            if dt <= datetime.now(timezone.utc):
                return {"ok": False, "error": "invalid_code"}
    if need_type and ct != str(need_type).strip().upper():
        return {"ok": False, "error": "invalid_code"}
    cur = conn.execute("SELECT status FROM organizations WHERE org_code=?", (str(org_code),))
    orow = cur.fetchone()
    if not orow or str(orow[0] or "").strip().lower() != "active":
        return {"ok": False, "error": "invalid_code"}
    # 条件更新保证并发下不超卖（SQLite/PG 通用；PG 下该行被锁）
    t = now_iso()
    cur = conn.execute(
        "UPDATE registration_codes SET status='USED', used_by_user_no=?, used_at=? WHERE code=? AND status='UNUSED'",
        (int(user_no), t, cd),
    )
    if cur.rowcount != 1:
        return {"ok": False, "error": "invalid_code"}
    return {"ok": True, "org_code": str(org_code), "duration_days": int(dur or _CAMPUS_DEFAULT_DAYS), "code_type": ct}


def _gen_reset_code() -> str:
    return "".join(secrets.choice(_CAMPUS_CODE_ALPHABET) for _ in range(int(_CAMPUS_RESET_CODE_LEN)))


def _reset_code_hash(code: str) -> str:
    return hashlib.sha256(str(code or "").strip().upper().encode("utf-8")).hexdigest()
