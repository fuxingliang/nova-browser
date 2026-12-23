# -*- coding: utf-8 -*-
"""管理端账号业务：管理员登录、组织、授权码、用户、功能位、统计、审计。

Phase 9 从 install_server.py 迁出；HTTP 分发仍在 features/admin.py。
"""

from __future__ import annotations

import hmac
import json
import re
import secrets
import sqlite3
import traceback
from datetime import datetime, timedelta, timezone

from core.accounts import (
    _CAMPUS_CODE_ALPHABET,
    _CAMPUS_DEFAULT_DAYS,
    _CAMPUS_PHONE_RE,
    _CAMPUS_RESET_CODE_TTL_SEC,
    _campus_issue_token,
    _gen_reset_code,
    _hash_password,
    _hash_password_v2,
    _reset_code_hash,
    _valid_password,
    _valid_password_admin,
    _valid_real_name,
    _verify_password_v2,
)
from core.auth import _campus_teaching, _campus_teaching_map, _campus_token_row, _normalize_teaching
from core.common import _audit_append, _parse_iso, now_iso
from core.login_logs import recent_login_map
from core.tables import _SCHEMA_LOCK, ensure_tables


def account_register(db_path: str, username: str, password: str) -> dict:
    u = str(username or "").strip()
    p = str(password or "").strip()
    if not u or not p:
        return {"ok": False, "error": "missing_username_or_password"}
    if len(p) < 6:
        return {"ok": False, "error": "password_too_short"}

    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        # Check if username exists
        cur = conn.execute("SELECT user_no FROM users WHERE username=?", (u,))
        if cur.fetchone():
            return {"ok": False, "error": "username_taken"}

        # Get next user_no
        with _SCHEMA_LOCK:
            cur = conn.execute("SELECT v FROM meta WHERE k='next_user_no'")
            row = cur.fetchone()
            if row:
                user_no = int(row[0])
            else:
                user_no = 101
            conn.execute("INSERT OR REPLACE INTO meta(k,v) VALUES('next_user_no', ?)", (str(user_no + 1),))

        h, s = _hash_password(p)
        t = now_iso()
        conn.execute(
            "INSERT INTO users(user_no, username, password_hash, salt, created_at, updated_at) VALUES(?,?,?,?,?,?)",
            (user_no, u, h, s, t, t),
        )
        conn.commit()
        return {"ok": True, "user_no": user_no, "username": u}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": str(e)}
    finally:
        conn.close()


def account_login(db_path: str, username: str, password: str, device_id: str, app_version: str, os_name: str) -> dict:
    u = str(username or "").strip()
    p = str(password or "").strip()
    did = str(device_id or "").strip()
    if not u or not p:
        return {"ok": False, "error": "missing_credentials"}

    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        cur = conn.execute("SELECT user_no, password_hash, salt FROM users WHERE username=?", (u,))
        row = cur.fetchone()
        if not row:
            return {"ok": False, "error": "invalid_credentials"}

        user_no, db_hash, salt = row
        h, _ = _hash_password(p, salt)
        if h != db_hash:
            return {"ok": False, "error": "invalid_credentials"}

        # Login successful. Bind device to this user_no
        if did:
            t = now_iso()
            # We use INSERT OR REPLACE to support multiple accounts on the same device.
            # Since the PK is now (device_id, user_no), this will just update the timestamp/version
            # for this specific user on this device, or create a new mapping if it's a new account for this device.
            conn.execute(
                """
                INSERT INTO installs(device_id, user_no, first_seen_at, last_seen_at, app_version, os)
                VALUES(?,?,?,?,?,?)
                ON CONFLICT(device_id, user_no) DO UPDATE SET
                    last_seen_at=excluded.last_seen_at,
                    app_version=COALESCE(excluded.app_version, installs.app_version),
                    os=COALESCE(excluded.os, installs.os)
                """,
                (did, user_no, t, t, app_version or "", os_name or ""),
            )
            conn.commit()

        return {"ok": True, "user_no": user_no, "username": u}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": str(e)}
    finally:
        conn.close()


# ════════════════════════════════════════════════════════════════
# 校园版（Nova 浏览器授权）：账号 / 授权码 / 会话 / 权限
# ════════════════════════════════════════════════════════════════


def _campus_next_user_no(conn: sqlite3.Connection) -> int:
    with _SCHEMA_LOCK:
        cur = conn.execute("SELECT v FROM meta WHERE k='next_user_no'")
        row = cur.fetchone()
        user_no = int(row[0]) if row else 101
        conn.execute("INSERT OR REPLACE INTO meta(k,v) VALUES('next_user_no', ?)", (str(user_no + 1),))
    return int(user_no)














# ════════════════════════════════════════════════════════════════
# 校园版：管理端 API（管理员登录 / 单位 / 授权码 / 用户 / 功能 / 统计）
# ════════════════════════════════════════════════════════════════
_ADMIN_TOKEN_DAYS = 1


def _gen_reg_code(org_code: str, year: object = None) -> str:
    y = str(year or datetime.now(timezone.utc).year)
    body = "".join(secrets.choice(_CAMPUS_CODE_ALPHABET) for _ in range(8))
    oc = re.sub(r"[^A-Za-z0-9]", "", str(org_code or "")).upper()[:8] or "ORG"
    return f"{oc}-{y}-{body}"


def _license_status_of(expire_at: str) -> tuple[str, int]:
    exp = _parse_iso(str(expire_at or "").strip())
    now_dt = datetime.now(timezone.utc)
    if exp is None:
        return "EXPIRED", 0
    if exp.tzinfo is None:
        exp = exp.replace(tzinfo=timezone.utc)
    secs = (exp - now_dt).total_seconds()
    return ("ACTIVE" if secs > 0 else "EXPIRED"), max(0, int(secs // 86400))


def _admin_auth(db_path: str, static_admin_token: str, token: str) -> dict | None:
    """管理端鉴权：静态超管令牌（兼容）→ 否则校验 scope='admin' 会话 token。"""
    got = str(token or "").strip()
    st = str(static_admin_token or "").strip()
    if st and got and hmac.compare_digest(got, st):
        return {"role": "superadmin", "admin_org_code": "", "actor": "root", "is_root": True, "user_no": 0, "phone": ""}
    if not got:
        return None
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        row = _campus_token_row(conn, got, "admin")
        if not row:
            return None
        user_no = int(row["user_no"])
        cur = conn.execute(
            "SELECT COALESCE(role,'user'), COALESCE(admin_org_code,''), COALESCE(phone,''), COALESCE(status,'active') FROM users WHERE user_no=?",
            (user_no,),
        )
        urow = cur.fetchone()
        if not urow:
            return None
        role, aoc, phone, status = urow
        if str(role or "").strip() not in ("admin", "superadmin"):
            return None
        if str(status or "").strip().lower() not in ("", "active"):
            return None
        return {"role": str(role).strip(), "admin_org_code": str(aoc or "").strip(), "actor": f"admin:{user_no}", "is_root": False, "user_no": user_no, "phone": str(phone or "").strip()}
    except Exception:
        return None
    finally:
        conn.close()


def _admin_scope_ok(auth: dict | None, org_code: str) -> bool:
    if not auth:
        return False
    if str(auth.get("role")) == "superadmin":
        return True
    return str(auth.get("admin_org_code") or "").strip() == str(org_code or "").strip()


def admin_auth_login(db_path: str, account: object, password: object, device_id: object = "", ip: object = "") -> dict:
    acc = str(account or "").strip()
    p = str(password or "")
    if not acc or not p:
        return {"ok": False, "error": "missing_credentials"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        cur = conn.execute(
            "SELECT user_no, password_hash, salt, COALESCE(algo,'sha256'), COALESCE(role,'user'), COALESCE(status,'active'), COALESCE(admin_org_code,'') FROM users WHERE phone=? OR username=?",
            (acc, acc),
        )
        row = cur.fetchone()
        if not row:
            return {"ok": False, "error": "invalid_credentials"}
        user_no, db_hash, salt, algo, role, status, aoc = row
        if str(role or "").strip() not in ("admin", "superadmin"):
            return {"ok": False, "error": "invalid_credentials"}
        if str(status or "").strip().lower() not in ("", "active"):
            return {"ok": False, "error": "account_disabled"}
        if not _verify_password_v2(p, db_hash, salt, algo):
            return {"ok": False, "error": "invalid_credentials"}
        conn.execute("BEGIN IMMEDIATE;")
        tok = _campus_issue_token(conn, int(user_no), str(device_id or ""), "admin", _ADMIN_TOKEN_DAYS)
        _audit_append(conn, f"admin:{user_no}", str(ip or ""), "admin_login", {"account": acc})
        conn.commit()
        return {
            "ok": True,
            "user_no": int(user_no),
            "role": str(role).strip(),
            "admin_org_code": str(aoc or "").strip(),
            "token": tok["token"],
            "expires_at": tok["expires_at"],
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


def admin_auth_info(db_path: str, static_admin_token: str, token: str) -> dict:
    auth = _admin_auth(db_path, static_admin_token, token)
    if not auth:
        return {"ok": False, "error": "unauthorized"}
    org_name = ""
    if auth.get("admin_org_code"):
        conn = sqlite3.connect(db_path)
        try:
            ensure_tables(conn)
            cur = conn.execute("SELECT COALESCE(org_name,'') FROM organizations WHERE org_code=?", (str(auth.get("admin_org_code")),))
            r = cur.fetchone()
            org_name = str(r[0] or "") if r else ""
        except Exception:
            org_name = ""
        finally:
            conn.close()
    return {
        "ok": True,
        "role": auth.get("role"),
        "is_root": bool(auth.get("is_root")),
        "user_no": auth.get("user_no"),
        "phone": auth.get("phone"),
        "admin_org_code": auth.get("admin_org_code"),
        "admin_org_name": org_name,
    }


def admin_create_admin(db_path: str, auth: dict | None, phone: object, password: object, role: object, admin_org_code: object, ip: object = "") -> dict:
    """由超管创建/升级管理员账号（学校管理员 / 超管）。"""
    if not auth or str(auth.get("role")) != "superadmin":
        return {"ok": False, "error": "forbidden"}
    ph = str(phone or "").strip()
    r = str(role or "admin").strip().lower()
    aoc = str(admin_org_code or "").strip().upper()
    if r not in ("admin", "superadmin"):
        return {"ok": False, "error": "invalid_role"}
    if not _CAMPUS_PHONE_RE.fullmatch(ph):
        return {"ok": False, "error": "invalid_phone"}
    if not _valid_password(str(password or "")):
        return {"ok": False, "error": "weak_password"}
    if r == "admin" and not aoc:
        return {"ok": False, "error": "missing_org"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        if r == "admin":
            cur = conn.execute("SELECT status FROM organizations WHERE org_code=?", (aoc,))
            orow = cur.fetchone()
            if not orow:
                conn.rollback()
                return {"ok": False, "error": "org_not_found"}
        cur = conn.execute("SELECT user_no FROM users WHERE phone=? OR username=?", (ph, ph))
        row = cur.fetchone()
        t = now_iso()
        h, s = _hash_password_v2(str(password))
        if row:
            user_no = int(row[0])
            conn.execute(
                "UPDATE users SET role=?, admin_org_code=?, password_hash=?, salt=?, algo='pbkdf2_sha256', status='active', updated_at=? WHERE user_no=?",
                (r, aoc if r == "admin" else "", h, s, t, user_no),
            )
        else:
            user_no = _campus_next_user_no(conn)
            conn.execute(
                "INSERT INTO users(user_no, username, phone, password_hash, salt, algo, role, status, admin_org_code, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
                (int(user_no), ph, ph, h, s, "pbkdf2_sha256", r, "active", aoc if r == "admin" else "", t, t),
            )
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "admin_create", {"phone": ph, "role": r, "admin_org_code": aoc})
        conn.commit()
        return {"ok": True, "user_no": int(user_no), "phone": ph, "role": r, "admin_org_code": aoc if r == "admin" else ""}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_org_list(db_path: str, auth: dict | None) -> dict:
    if not auth:
        return {"ok": False, "error": "forbidden"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        if str(auth.get("role")) != "superadmin":
            cur = conn.execute(
                "SELECT org_code, org_name, status, created_at FROM organizations WHERE org_code=? ORDER BY org_code",
                (str(auth.get("admin_org_code") or ""),),
            )
        else:
            cur = conn.execute("SELECT org_code, org_name, status, created_at FROM organizations ORDER BY org_code")
        orgs = [
            {"org_code": str(r[0] or ""), "org_name": str(r[1] or ""), "status": str(r[2] or ""), "created_at": str(r[3] or "")}
            for r in (cur.fetchall() or [])
        ]
        for o in orgs:
            cur = conn.execute("SELECT COUNT(*) FROM user_orgs WHERE org_code=?", (o["org_code"],))
            o["user_count"] = int((cur.fetchone() or [0])[0] or 0)
            cur = conn.execute("SELECT COUNT(*) FROM registration_codes WHERE org_code=? AND status='UNUSED'", (o["org_code"],))
            o["unused_code_count"] = int((cur.fetchone() or [0])[0] or 0)
        return {"ok": True, "orgs": orgs}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_org_create(db_path: str, auth: dict | None, org_code: object, org_name: object, ip: object = "") -> dict:
    if not auth or str(auth.get("role")) != "superadmin":
        return {"ok": False, "error": "forbidden"}
    oc = re.sub(r"[^A-Za-z0-9]", "", str(org_code or "")).upper()[:16]
    nm = str(org_name or "").strip()[:64]
    if not oc or not nm:
        return {"ok": False, "error": "missing_fields"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT org_code FROM organizations WHERE org_code=?", (oc,))
        if cur.fetchone():
            conn.rollback()
            return {"ok": False, "error": "org_exists"}
        t = now_iso()
        conn.execute(
            "INSERT INTO organizations(org_code, org_name, status, created_at, updated_at) VALUES(?,?,?,?,?)",
            (oc, nm, "active", t, t),
        )
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "org_create", {"org_code": oc, "org_name": nm})
        conn.commit()
        return {"ok": True, "org_code": oc, "org_name": nm, "status": "active"}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_org_update(db_path: str, auth: dict | None, org_code: object, org_name: object, status: object, ip: object = "") -> dict:
    if not auth or str(auth.get("role")) != "superadmin":
        return {"ok": False, "error": "forbidden"}
    oc = str(org_code or "").strip().upper()
    if not oc:
        return {"ok": False, "error": "missing_org"}
    nm = str(org_name or "").strip()[:64]
    stt = str(status or "").strip().lower()
    if stt and stt not in ("active", "disabled"):
        return {"ok": False, "error": "invalid_status"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT org_code FROM organizations WHERE org_code=?", (oc,))
        if not cur.fetchone():
            conn.rollback()
            return {"ok": False, "error": "org_not_found"}
        t = now_iso()
        if nm:
            conn.execute("UPDATE organizations SET org_name=?, updated_at=? WHERE org_code=?", (nm, t, oc))
        if stt:
            conn.execute("UPDATE organizations SET status=?, updated_at=? WHERE org_code=?", (stt, t, oc))
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "org_update", {"org_code": oc, "org_name": nm, "status": stt})
        conn.commit()
        return {"ok": True, "org_code": oc}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_code_generate(db_path: str, auth: dict | None, org_code: object, code_type: object, duration_days: object, count: object, batch_no: object, expire_at: object, ip: object = "") -> dict:
    oc = str(org_code or "").strip().upper()
    ct = str(code_type or "REGISTER").strip().upper()
    if ct not in ("REGISTER", "RENEWAL"):
        return {"ok": False, "error": "invalid_type"}
    if not _admin_scope_ok(auth, oc):
        return {"ok": False, "error": "forbidden"}
    try:
        n = int(count)
    except Exception:
        n = 1
    n = max(1, min(500, n))
    try:
        dur = int(duration_days)
    except Exception:
        dur = _CAMPUS_DEFAULT_DAYS
    dur = max(1, min(3650, dur))
    bn = str(batch_no or "").strip()[:64]
    exp = str(expire_at or "").strip()
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT status FROM organizations WHERE org_code=?", (oc,))
        if not cur.fetchone():
            conn.rollback()
            return {"ok": False, "error": "org_not_found"}
        t = now_iso()
        codes: list = []
        seen: set = set()
        guard = 0
        while len(codes) < n and guard < n * 20 + 100:
            guard += 1
            cd = _gen_reg_code(oc)
            if cd in seen:
                continue
            cur = conn.execute("SELECT 1 FROM registration_codes WHERE code=?", (cd,))
            if cur.fetchone():
                continue
            conn.execute(
                "INSERT INTO registration_codes(code, org_code, code_type, duration_days, status, used_by_user_no, used_at, expire_at, batch_no, created_at) VALUES(?,?,?,?,?,?,?,?,?,?)",
                (cd, oc, ct, dur, "UNUSED", 0, "", exp, bn, t),
            )
            seen.add(cd)
            codes.append(cd)
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "code_generate", {"org_code": oc, "type": ct, "count": len(codes), "batch_no": bn, "duration_days": dur})
        conn.commit()
        return {"ok": True, "org_code": oc, "code_type": ct, "duration_days": dur, "batch_no": bn, "codes": codes}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_code_query(db_path: str, auth: dict | None, org_code: object, batch_no: object, status: object, code: object, limit: object, offset: object) -> dict:
    if not auth:
        return {"ok": False, "error": "forbidden"}
    where = []
    args: list = []
    if str(auth.get("role")) != "superadmin":
        where.append("org_code=?")
        args.append(str(auth.get("admin_org_code") or ""))
    elif str(org_code or "").strip():
        where.append("org_code=?")
        args.append(str(org_code).strip().upper())
    if str(batch_no or "").strip():
        where.append("batch_no=?")
        args.append(str(batch_no).strip())
    if str(status or "").strip():
        where.append("status=?")
        args.append(str(status).strip().upper())
    if str(code or "").strip():
        where.append("code LIKE ?")
        args.append(f"%{str(code).strip().upper()}%")
    try:
        lim = max(1, min(2000, int(limit)))
    except Exception:
        lim = 200
    try:
        off = max(0, int(offset))
    except Exception:
        off = 0
    where_sql = ("WHERE " + " AND ".join(where)) if where else ""
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        cur = conn.execute(f"SELECT COUNT(*) FROM registration_codes {where_sql}", tuple(args))
        total = int((cur.fetchone() or [0])[0] or 0)
        cur = conn.execute(
            f"SELECT code, org_code, code_type, duration_days, status, used_by_user_no, used_at, expire_at, batch_no, created_at FROM registration_codes {where_sql} ORDER BY created_at DESC LIMIT ? OFFSET ?",
            (*args, lim, off),
        )
        items = [
            {
                "code": str(r[0] or ""),
                "org_code": str(r[1] or ""),
                "code_type": str(r[2] or ""),
                "duration_days": int(r[3] or 0),
                "status": str(r[4] or ""),
                "used_by_user_no": int(r[5] or 0),
                "used_at": str(r[6] or ""),
                "expire_at": str(r[7] or ""),
                "batch_no": str(r[8] or ""),
                "created_at": str(r[9] or ""),
            }
            for r in (cur.fetchall() or [])
        ]
        return {"ok": True, "total": total, "limit": lim, "offset": off, "items": items}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_user_set_teaching(db_path: str, auth: dict | None, user_no: object, teaching: object, ip: object = "") -> dict:
    """管理员代老师维护任教年级 / 科目（老师本人也可在客户端自助修改）。"""
    if not auth:
        return {"ok": False, "error": "forbidden"}
    try:
        uno = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    pairs = _normalize_teaching(teaching)
    if pairs is None:
        return {"ok": False, "error": "invalid_teaching"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT COALESCE(role,'user') FROM users WHERE user_no=?", (uno,))
        row = cur.fetchone()
        if not row:
            conn.rollback()
            return {"ok": False, "error": "user_not_found"}
        if str(row[0] or "").strip() in ("admin", "superadmin"):
            conn.rollback()
            return {"ok": False, "error": "forbidden"}
        cur = conn.execute("SELECT org_code FROM user_orgs WHERE user_no=?", (uno,))
        orgs = [str(r[0] or "") for r in (cur.fetchall() or [])]
        if str(auth.get("role")) != "superadmin" and not any(_admin_scope_ok(auth, oc) for oc in orgs):
            conn.rollback()
            return {"ok": False, "error": "forbidden"}
        t = now_iso()
        conn.execute("DELETE FROM user_teaching WHERE user_no=?", (uno,))
        if pairs:
            conn.executemany(
                "INSERT OR IGNORE INTO user_teaching(user_no, grade, subject, created_at) VALUES(?,?,?,?)",
                [(uno, g, s, t) for g, s in pairs],
            )
        _audit_append(
            conn, str(auth.get("actor") or "admin"), str(ip or ""), "user_set_teaching",
            {"user_no": uno, "teaching": [{"grade": g, "subject": s} for g, s in pairs]},
        )
        conn.commit()
        return {"ok": True, "user_no": uno, "teaching": _campus_teaching(conn, uno)}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_user_login_logs(db_path: str, auth: dict | None, user_no: object, limit: object = 100) -> dict:
    """某位老师的登录 / 激活 / 打开浏览器记录（管理端账号安全）。"""
    if not auth:
        return {"ok": False, "error": "forbidden"}
    try:
        uno = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    try:
        lim = max(1, min(300, int(limit)))
    except Exception:
        lim = 100
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        cur = conn.execute(
            "SELECT COALESCE(phone,''), COALESCE(real_name,''), COALESCE(role,'user') FROM users WHERE user_no=?",
            (uno,),
        )
        urow = cur.fetchone()
        if not urow:
            return {"ok": False, "error": "user_not_found"}
        cur = conn.execute("SELECT org_code FROM user_orgs WHERE user_no=?", (uno,))
        orgs = [str(r[0] or "") for r in (cur.fetchall() or [])]
        if str(auth.get("role")) != "superadmin" and not any(_admin_scope_ok(auth, oc) for oc in orgs):
            return {"ok": False, "error": "forbidden"}
        cur = conn.execute(
            "SELECT event, ip, location, device_id, user_agent, created_at FROM user_login_logs "
            "WHERE user_no=? ORDER BY id DESC LIMIT ?",
            (uno, lim),
        )
        items = [
            {
                "event": str(r[0] or ""),
                "ip": str(r[1] or ""),
                "location": str(r[2] or ""),
                "device_id": str(r[3] or ""),
                "user_agent": str(r[4] or ""),
                "at": str(r[5] or ""),
            }
            for r in (cur.fetchall() or [])
        ]
        return {
            "ok": True,
            "user_no": uno,
            "phone": str(urow[0] or ""),
            "real_name": str(urow[1] or ""),
            "role": str(urow[2] or "user"),
            "items": items,
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_login_log_query(
    db_path: str,
    auth: dict | None,
    org_code: object,
    q: object,
    event: object,
    limit: object,
    offset: object,
) -> dict:
    """全局登录记录（可按单位 / 手机号姓名 / 事件筛选；学校管理员只看本单位）。"""
    if not auth:
        return {"ok": False, "error": "forbidden"}
    where = ["1=1"]
    args: list = []
    if str(auth.get("role")) != "superadmin":
        where.append("uo.org_code=?")
        args.append(str(auth.get("admin_org_code") or ""))
    elif str(org_code or "").strip():
        where.append("uo.org_code=?")
        args.append(str(org_code).strip().upper())
    if str(q or "").strip():
        kw = f"%{str(q).strip()}%"
        where.append("(COALESCE(u.phone,'') LIKE ? OR COALESCE(u.real_name,'') LIKE ?)")
        args.extend([kw, kw])
    if str(event or "").strip():
        where.append("l.event=?")
        args.append(str(event).strip())
    try:
        lim = max(1, min(500, int(limit)))
    except Exception:
        lim = 200
    try:
        off = max(0, int(offset))
    except Exception:
        off = 0
    where_sql = "WHERE " + " AND ".join(where)
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        base = (
            "FROM user_login_logs l "
            "LEFT JOIN users u ON u.user_no=l.user_no "
            "LEFT JOIN (SELECT user_no, MIN(org_code) AS org_code FROM user_orgs GROUP BY user_no) uo "
            "ON uo.user_no=l.user_no "
            "LEFT JOIN organizations o ON o.org_code=uo.org_code "
            f"{where_sql}"
        )
        cur = conn.execute("SELECT COUNT(*) " + base, tuple(args))
        total = int((cur.fetchone() or [0])[0] or 0)
        cur = conn.execute(
            "SELECT l.user_no, COALESCE(u.phone,''), COALESCE(u.real_name,''), COALESCE(uo.org_code,''), "
            "COALESCE(o.org_name,''), l.event, l.ip, l.location, l.device_id, l.user_agent, l.created_at "
            + base
            + " ORDER BY l.id DESC LIMIT ? OFFSET ?",
            (*args, lim, off),
        )
        items = [
            {
                "user_no": int(r[0] or 0),
                "phone": str(r[1] or ""),
                "real_name": str(r[2] or ""),
                "org_code": str(r[3] or ""),
                "org_name": str(r[4] or ""),
                "event": str(r[5] or ""),
                "ip": str(r[6] or ""),
                "location": str(r[7] or ""),
                "device_id": str(r[8] or ""),
                "user_agent": str(r[9] or ""),
                "at": str(r[10] or ""),
            }
            for r in (cur.fetchall() or [])
        ]
        return {"ok": True, "total": total, "limit": lim, "offset": off, "items": items}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_code_export(db_path: str, auth: dict | None, org_code: object, batch_no: object, status: object) -> dict:
    res = admin_code_query(db_path, auth, org_code, batch_no, status or "UNUSED", "", 2000, 0)
    if not res.get("ok"):
        return res
    lines = ["授权码,单位,类型,有效天数,状态,批次,码有效期"]
    for it in res.get("items") or []:
        lines.append(
            ",".join(
                [
                    str(it.get("code") or ""),
                    str(it.get("org_code") or ""),
                    str(it.get("code_type") or ""),
                    str(it.get("duration_days") or ""),
                    str(it.get("status") or ""),
                    str(it.get("batch_no") or ""),
                    str(it.get("expire_at") or ""),
                ]
            )
        )
    return {"ok": True, "count": len(res.get("items") or []), "filename": f"codes_{str(org_code or 'all')}.csv", "csv": "\n".join(lines)}


def admin_code_disable(db_path: str, auth: dict | None, code: object, org_code: object, batch_no: object, ip: object = "") -> dict:
    if not auth:
        return {"ok": False, "error": "forbidden"}
    cd = str(code or "").strip().upper()
    oc = str(org_code or "").strip().upper()
    bn = str(batch_no or "").strip()
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        if cd:
            cur = conn.execute("SELECT org_code FROM registration_codes WHERE code=?", (cd,))
            row = cur.fetchone()
            if not row:
                conn.rollback()
                return {"ok": False, "error": "code_not_found"}
            if not _admin_scope_ok(auth, str(row[0])):
                conn.rollback()
                return {"ok": False, "error": "forbidden"}
            cur = conn.execute("UPDATE registration_codes SET status='DISABLED' WHERE code=? AND status='UNUSED'", (cd,))
            n = int(cur.rowcount or 0)
        elif oc and bn:
            if not _admin_scope_ok(auth, oc):
                conn.rollback()
                return {"ok": False, "error": "forbidden"}
            cur = conn.execute("UPDATE registration_codes SET status='DISABLED' WHERE org_code=? AND batch_no=? AND status='UNUSED'", (oc, bn))
            n = int(cur.rowcount or 0)
        else:
            conn.rollback()
            return {"ok": False, "error": "missing_params"}
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "code_disable", {"code": cd, "org_code": oc, "batch_no": bn, "affected": n})
        conn.commit()
        return {"ok": True, "affected": n}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_user_query(db_path: str, auth: dict | None, org_code: object, q: object, status: object, grade: object, subject: object, limit: object, offset: object) -> dict:
    if not auth:
        return {"ok": False, "error": "forbidden"}
    where = ["COALESCE(u.phone,'') <> ''"]
    args: list = []
    if str(auth.get("role")) != "superadmin":
        where.append("uo.org_code=?")
        args.append(str(auth.get("admin_org_code") or ""))
    elif str(org_code or "").strip():
        where.append("uo.org_code=?")
        args.append(str(org_code).strip().upper())
    if str(q or "").strip():
        where.append("(u.phone LIKE ? OR u.username LIKE ? OR COALESCE(u.real_name,'') LIKE ?)")
        kw = f"%{str(q).strip()}%"
        args.extend([kw, kw, kw])
    if str(status or "").strip():
        where.append("COALESCE(u.status,'active')=?")
        args.append(str(status).strip().lower())
    if str(grade or "").strip():
        where.append("EXISTS (SELECT 1 FROM user_teaching ut WHERE ut.user_no=u.user_no AND ut.grade=?)")
        args.append(str(grade).strip())
    if str(subject or "").strip():
        where.append("EXISTS (SELECT 1 FROM user_teaching ut WHERE ut.user_no=u.user_no AND ut.subject=?)")
        args.append(str(subject).strip())
    try:
        lim = max(1, min(1000, int(limit)))
    except Exception:
        lim = 200
    try:
        off = max(0, int(offset))
    except Exception:
        off = 0
    where_sql = "WHERE " + " AND ".join(where)
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        cur = conn.execute(
            f"SELECT COUNT(*) FROM users u LEFT JOIN user_orgs uo ON uo.user_no=u.user_no {where_sql}",
            tuple(args),
        )
        total = int((cur.fetchone() or [0])[0] or 0)
        cur = conn.execute(
            f"""
            SELECT u.user_no, COALESCE(u.phone,''), COALESCE(u.username,''), COALESCE(u.role,'user'), COALESCE(u.status,'active'),
                   COALESCE(uo.org_code,''), COALESCE(o.org_name,''), COALESCE(uo.license_expire_at,''), COALESCE(uo.last_renew_at,''),
                   COALESCE(u.real_name,''), COALESCE(u.admin_org_code,''), COALESCE(oa.org_name,''), COALESCE(u.created_at,'')
            FROM users u
            LEFT JOIN user_orgs uo ON uo.user_no=u.user_no
            LEFT JOIN organizations o ON o.org_code=uo.org_code
            LEFT JOIN organizations oa ON oa.org_code=u.admin_org_code
            {where_sql}
            ORDER BY uo.license_expire_at DESC NULLS LAST, u.user_no DESC
            LIMIT ? OFFSET ?
            """,
            (*args, lim, off),
        )
        rows = cur.fetchall() or []
        user_nos = [int(r[0] or 0) for r in rows]
        teach_map = _campus_teaching_map(conn, user_nos)
        login_map = recent_login_map(conn, user_nos)
        items = []
        for r in rows:
            lst, days = _license_status_of(str(r[7] or ""))
            uno = int(r[0] or 0)
            last = login_map.get(uno) or {}
            items.append(
                {
                    "user_no": uno,
                    "phone": str(r[1] or ""),
                    "username": str(r[2] or ""),
                    "role": str(r[3] or "user"),
                    "status": str(r[4] or "active"),
                    "org_code": str(r[5] or ""),
                    "org_name": str(r[6] or ""),
                    "license_expire_at": str(r[7] or ""),
                    "license_status": lst,
                    "days_left": days,
                    "last_renew_at": str(r[8] or ""),
                    "real_name": str(r[9] or ""),
                    "admin_org_code": str(r[10] or ""),
                    "admin_org_name": str(r[11] or ""),
                    "created_at": str(r[12] or ""),
                    "teaching": teach_map.get(uno, []),
                    "last_login": last,
                }
            )
        return {"ok": True, "total": total, "limit": lim, "offset": off, "items": items}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()




def admin_user_reset_password(db_path: str, auth: dict | None, user_no: object, password: object, ip: object = "") -> dict:
    if not auth:
        return {"ok": False, "error": "forbidden"}
    try:
        uno = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    p = str(password or "").strip()
    auto = False
    if not p:
        p = "Yx" + "".join(secrets.choice(_CAMPUS_CODE_ALPHABET) for _ in range(6)) + "9"
        auto = True
    if not _valid_password_admin(p):
        return {"ok": False, "error": "weak_password_admin"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT COALESCE(admin_org_code,''), COALESCE(role,'user') FROM users WHERE user_no=?", (uno,))
        row = cur.fetchone()
        if not row:
            conn.rollback()
            return {"ok": False, "error": "user_not_found"}
        if str(row[1] or "").strip() in ("admin", "superadmin") and str(auth.get("role")) != "superadmin":
            conn.rollback()
            return {"ok": False, "error": "forbidden"}
        if str(row[1] or "").strip() not in ("admin", "superadmin"):
            cur = conn.execute("SELECT org_code FROM user_orgs WHERE user_no=?", (uno,))
            urow = cur.fetchone()
            if not _admin_scope_ok(auth, str(urow[0]) if urow else ""):
                conn.rollback()
                return {"ok": False, "error": "forbidden"}
        h, s = _hash_password_v2(p)
        t = now_iso()
        conn.execute("UPDATE users SET password_hash=?, salt=?, algo='pbkdf2_sha256', updated_at=? WHERE user_no=?", (h, s, t, uno))
        conn.execute("DELETE FROM auth_tokens WHERE user_no=?", (uno,))
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "user_reset_password", {"user_no": uno, "auto": auto})
        conn.commit()
        return {"ok": True, "user_no": uno, "password": p if auto else "", "auto": auto}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_user_batch_reset_password(db_path: str, auth: dict | None, org_code: object, q: object, status: object, password: object, ip: object = "", grade: object = "", subject: object = "") -> dict:
    """批量重置密码（按当前筛选范围：单位 / 状态 / 关键字）。
    仅改管理员可见范围内的普通用户；统一设为同一初始密码并注销其全部会话，用户随后可自助改密。
    允许简单密码（6-64 位），方便学校统一发号。"""
    if not auth:
        return {"ok": False, "error": "forbidden"}
    p = str(password or "").strip()
    if not _valid_password_admin(p):
        return {"ok": False, "error": "weak_password_admin"}
    where = ["COALESCE(u.phone,'') <> ''", "COALESCE(u.role,'user') NOT IN ('admin','superadmin')"]
    args: list = []
    if str(auth.get("role")) != "superadmin":
        where.append("uo.org_code=?")
        args.append(str(auth.get("admin_org_code") or ""))
    elif str(org_code or "").strip():
        where.append("uo.org_code=?")
        args.append(str(org_code).strip().upper())
    if str(q or "").strip():
        where.append("(u.phone LIKE ? OR u.username LIKE ? OR COALESCE(u.real_name,'') LIKE ?)")
        kw = f"%{str(q).strip()}%"
        args.extend([kw, kw, kw])
    if str(status or "").strip():
        where.append("COALESCE(u.status,'active')=?")
        args.append(str(status).strip().lower())
    if str(grade or "").strip():
        where.append("EXISTS (SELECT 1 FROM user_teaching ut WHERE ut.user_no=u.user_no AND ut.grade=?)")
        args.append(str(grade).strip())
    if str(subject or "").strip():
        where.append("EXISTS (SELECT 1 FROM user_teaching ut WHERE ut.user_no=u.user_no AND ut.subject=?)")
        args.append(str(subject).strip())
    where_sql = "WHERE " + " AND ".join(where)
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute(
            f"SELECT u.user_no FROM users u LEFT JOIN user_orgs uo ON uo.user_no=u.user_no {where_sql}",
            tuple(args),
        )
        nos = [int(r[0]) for r in (cur.fetchall() or [])]
        if not nos:
            conn.rollback()
            return {"ok": True, "count": 0}
        # 统一初始密码：整批复用同一 (hash, salt)，只做一次 PBKDF2，避免上百用户时耗时过长。
        h, s = _hash_password_v2(p)
        t = now_iso()
        for uno in nos:
            conn.execute("UPDATE users SET password_hash=?, salt=?, algo='pbkdf2_sha256', updated_at=? WHERE user_no=?", (h, s, t, uno))
        conn.execute(
            f"DELETE FROM auth_tokens WHERE user_no IN ({','.join(['?'] * len(nos))})",
            tuple(nos),
        )
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "user_batch_reset_password",
                      {"count": len(nos), "org_code": str(org_code or ""), "q": str(q or ""), "status": str(status or "")})
        conn.commit()
        return {"ok": True, "count": len(nos), "password": p}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_user_reset_code(db_path: str, auth: dict | None, user_no: object, ip: object = "") -> dict:
    """管理员为指定用户生成一次性重置码（10 分钟有效、用一次即废）。
    码只存哈希；管理员把明文码转告本人，老师用 手机号 + 重置码 + 新密码 自助重置。"""
    if not auth:
        return {"ok": False, "error": "forbidden"}
    try:
        uno = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT COALESCE(role,'user') FROM users WHERE user_no=?", (uno,))
        row = cur.fetchone()
        if not row:
            conn.rollback()
            return {"ok": False, "error": "user_not_found"}
        if str(row[0] or "").strip() in ("admin", "superadmin") and str(auth.get("role")) != "superadmin":
            conn.rollback()
            return {"ok": False, "error": "forbidden"}
        if str(row[0] or "").strip() not in ("admin", "superadmin"):
            cur = conn.execute("SELECT org_code FROM user_orgs WHERE user_no=?", (uno,))
            urow = cur.fetchone()
            if not _admin_scope_ok(auth, str(urow[0]) if urow else ""):
                conn.rollback()
                return {"ok": False, "error": "forbidden"}
        code = _gen_reset_code()
        t = now_iso()
        exp = (datetime.now(timezone.utc) + timedelta(seconds=int(_CAMPUS_RESET_CODE_TTL_SEC))).isoformat()
        conn.execute("DELETE FROM password_reset_codes WHERE user_no=? AND used_at=''", (uno,))
        conn.execute(
            "INSERT INTO password_reset_codes(code_hash, user_no, created_at, expires_at, used_at, attempts, created_by) VALUES(?,?,?,?,?,?,?)",
            (_reset_code_hash(code), uno, t, exp, "", 0, str(auth.get("actor") or "admin")),
        )
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "user_reset_code", {"user_no": uno})
        conn.commit()
        return {"ok": True, "user_no": uno, "code": code, "expires_at": exp, "ttl_sec": int(_CAMPUS_RESET_CODE_TTL_SEC)}
    except Exception as e:
        try: conn.rollback()
        except Exception: pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()




def admin_user_set_name(db_path: str, auth: dict | None, user_no: object, real_name: object, ip: object = "") -> dict:
    """管理员修正用户实名（激活时由老师自填；此处用于纠错）。"""
    if not auth:
        return {"ok": False, "error": "forbidden"}
    try:
        uno = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    if uno <= 0:
        return {"ok": False, "error": "invalid_user_no"}
    nm = str(real_name or "").strip()
    if not _valid_real_name(nm):
        return {"ok": False, "error": "missing_name" if not nm else "invalid_name"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT 1 FROM users WHERE user_no=?", (uno,))
        if not cur.fetchone():
            conn.rollback()
            return {"ok": False, "error": "user_not_found"}
        cur = conn.execute("SELECT org_code FROM user_orgs WHERE user_no=?", (uno,))
        urow = cur.fetchone()
        if not _admin_scope_ok(auth, str(urow[0]) if urow else ""):
            conn.rollback()
            return {"ok": False, "error": "forbidden"}
        t = now_iso()
        conn.execute("UPDATE users SET real_name=?, updated_at=? WHERE user_no=?", (nm, t, uno))
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "user_set_name", {"user_no": uno, "real_name": nm})
        conn.commit()
        return {"ok": True, "user_no": uno, "real_name": nm}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_user_disable(db_path: str, auth: dict | None, user_no: object, disabled: object, ip: object = "") -> dict:
    if not auth:
        return {"ok": False, "error": "forbidden"}
    try:
        uno = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    st_new = "disabled" if str(disabled).strip().lower() in ("1", "true", "yes") else "active"
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT COALESCE(role,'user') FROM users WHERE user_no=?", (uno,))
        row = cur.fetchone()
        if not row:
            conn.rollback()
            return {"ok": False, "error": "user_not_found"}
        if str(row[0] or "").strip() in ("admin", "superadmin"):
            conn.rollback()
            return {"ok": False, "error": "forbidden"}
        cur = conn.execute("SELECT org_code FROM user_orgs WHERE user_no=?", (uno,))
        urow = cur.fetchone()
        if not _admin_scope_ok(auth, str(urow[0]) if urow else ""):
            conn.rollback()
            return {"ok": False, "error": "forbidden"}
        t = now_iso()
        conn.execute("UPDATE users SET status=?, updated_at=? WHERE user_no=?", (st_new, t, uno))
        if st_new == "disabled":
            conn.execute("DELETE FROM auth_tokens WHERE user_no=?", (uno,))
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "user_disable", {"user_no": uno, "status": st_new})
        conn.commit()
        return {"ok": True, "user_no": uno, "status": st_new}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_user_set_license(db_path: str, auth: dict | None, user_no: object, org_code: object, expire_at: object, add_days: object, ip: object = "") -> dict:
    if not auth:
        return {"ok": False, "error": "forbidden"}
    try:
        uno = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    exp_in = str(expire_at or "").strip()
    try:
        add = int(add_days) if str(add_days or "").strip() else 0
    except Exception:
        add = 0
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT org_code, license_expire_at FROM user_orgs WHERE user_no=? ORDER BY license_expire_at DESC", (uno,))
        urow = cur.fetchone()
        oc = str(org_code or "").strip().upper() or (str(urow[0]) if urow else "")
        if not oc:
            conn.rollback()
            return {"ok": False, "error": "missing_org"}
        if not _admin_scope_ok(auth, oc):
            conn.rollback()
            return {"ok": False, "error": "forbidden"}
        now_dt = datetime.now(timezone.utc)
        if exp_in:
            dt = _parse_iso(exp_in)
            if dt is None:
                conn.rollback()
                return {"ok": False, "error": "invalid_expire_at"}
            if dt.tzinfo is None:
                dt = dt.replace(tzinfo=timezone.utc)
            new_exp = dt.isoformat()
        elif add:
            base = now_dt
            if urow:
                old = _parse_iso(str(urow[1] or "").strip())
                if old is not None:
                    if old.tzinfo is None:
                        old = old.replace(tzinfo=timezone.utc)
                    if old > now_dt:
                        base = old
            new_exp = (base + timedelta(days=add)).isoformat()
        else:
            conn.rollback()
            return {"ok": False, "error": "missing_params"}
        t = now_iso()
        cur = conn.execute("SELECT 1 FROM user_orgs WHERE user_no=? AND org_code=?", (uno, oc))
        if cur.fetchone():
            conn.execute("UPDATE user_orgs SET license_expire_at=?, last_renew_at=? WHERE user_no=? AND org_code=?", (new_exp, t, uno, oc))
        else:
            conn.execute(
                "INSERT INTO user_orgs(user_no, org_code, license_expire_at, last_renew_at, created_at) VALUES(?,?,?,?,?)",
                (uno, oc, new_exp, t, t),
            )
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "user_set_license", {"user_no": uno, "org_code": oc, "expire_at": new_exp})
        conn.commit()
        lst, days = _license_status_of(new_exp)
        return {"ok": True, "user_no": uno, "org_code": oc, "license_expire_at": new_exp, "license_status": lst, "days_left": days}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_feature_list(db_path: str, auth: dict | None, org_code: object) -> dict:
    if not auth:
        return {"ok": False, "error": "forbidden"}
    oc = str(org_code or "").strip().upper() or str(auth.get("admin_org_code") or "")
    if not oc:
        return {"ok": False, "error": "missing_org"}
    if not _admin_scope_ok(auth, oc):
        return {"ok": False, "error": "forbidden"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        cur = conn.execute("SELECT code, name, COALESCE(description,'') FROM features ORDER BY code")
        feats = [{"code": str(r[0]), "name": str(r[1]), "description": str(r[2])} for r in (cur.fetchall() or [])]
        cur = conn.execute("SELECT feature_code, enabled FROM org_features WHERE org_code=?", (oc,))
        on = {str(r[0]): int(r[1] or 0) for r in (cur.fetchall() or [])}
        for f in feats:
            f["enabled"] = int(on.get(f["code"], 0) or 0)
        return {"ok": True, "org_code": oc, "features": feats}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_feature_grant(db_path: str, auth: dict | None, org_code: object, feature_code: object, enabled: object, ip: object = "") -> dict:
    if not auth or str(auth.get("role")) != "superadmin":
        return {"ok": False, "error": "forbidden"}
    oc = str(org_code or "").strip().upper()
    fc = str(feature_code or "").strip()
    if not oc or not fc:
        return {"ok": False, "error": "missing_params"}
    en = 1 if str(enabled).strip().lower() in ("1", "true", "yes", "on") else 0
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT 1 FROM organizations WHERE org_code=?", (oc,))
        if not cur.fetchone():
            conn.rollback()
            return {"ok": False, "error": "org_not_found"}
        cur = conn.execute("SELECT 1 FROM features WHERE code=?", (fc,))
        if not cur.fetchone():
            conn.rollback()
            return {"ok": False, "error": "feature_not_found"}
        conn.execute("INSERT OR REPLACE INTO org_features(org_code, feature_code, enabled) VALUES(?,?,?)", (oc, fc, en))
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "feature_grant", {"org_code": oc, "feature": fc, "enabled": en})
        conn.commit()
        return {"ok": True, "org_code": oc, "feature_code": fc, "enabled": en}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_stats(db_path: str, auth: dict | None) -> dict:
    if not auth:
        return {"ok": False, "error": "forbidden"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        if str(auth.get("role")) != "superadmin":
            oc = str(auth.get("admin_org_code") or "")
            cur = conn.execute("SELECT COUNT(*) FROM user_orgs WHERE org_code=?", (oc,))
            users_total = int((cur.fetchone() or [0])[0] or 0)
            cur = conn.execute("SELECT org_code, COALESCE(o.org_name,'') FROM organizations o WHERE org_code=?", (oc,))
            orow = cur.fetchone()
            orgs = [{"org_code": str(orow[0]), "org_name": str(orow[1])}] if orow else []
            scope_where = "WHERE org_code=?"
            scope_args = (oc,)
        else:
            cur = conn.execute("SELECT COUNT(*) FROM user_orgs")
            users_total = int((cur.fetchone() or [0])[0] or 0)
            cur = conn.execute("SELECT org_code, org_name FROM organizations ORDER BY org_code")
            orgs = [{"org_code": str(r[0]), "org_name": str(r[1])} for r in (cur.fetchall() or [])]
            scope_where = ""
            scope_args = ()
        code_counts = {}
        for stt in ("UNUSED", "USED", "DISABLED"):
            if scope_args:
                cur = conn.execute("SELECT COUNT(*) FROM registration_codes WHERE status=? AND org_code=?", (stt, scope_args[0]))
            else:
                cur = conn.execute("SELECT COUNT(*) FROM registration_codes WHERE status=?", (stt,))
            code_counts[stt] = int((cur.fetchone() or [0])[0] or 0)
        code_counts["total"] = sum(code_counts.values())
        active = 0
        expired = 0
        now_s = now_iso()
        if scope_args:
            cur = conn.execute("SELECT license_expire_at FROM user_orgs WHERE org_code=?", (scope_args[0],))
        else:
            cur = conn.execute("SELECT license_expire_at FROM user_orgs")
        for r in cur.fetchall() or []:
            lst, _ = _license_status_of(str(r[0] or ""))
            if lst == "ACTIVE":
                active += 1
            else:
                expired += 1
        by_org = []
        for o in orgs:
            oc = o["org_code"]
            cur = conn.execute("SELECT license_expire_at FROM user_orgs WHERE org_code=?", (oc,))
            u = a = 0
            for r in cur.fetchall() or []:
                u += 1
                if _license_status_of(str(r[0] or ""))[0] == "ACTIVE":
                    a += 1
            cur = conn.execute("SELECT COUNT(*) FROM registration_codes WHERE org_code=? AND status='UNUSED'", (oc,))
            by_org.append({"org_code": oc, "org_name": o["org_name"], "users": u, "active": a, "expired": u - a, "unused_codes": int((cur.fetchone() or [0])[0] or 0)})
        return {
            "ok": True,
            "orgs": len(orgs),
            "users": users_total,
            "active": active,
            "expired": expired,
            "codes": code_counts,
            "by_org": by_org,
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()

def _valid_username(username: str) -> bool:
    u = str(username or "").strip()
    if not u:
        return False
    if len(u) < 3 or len(u) > 32:
        return False
    return re.fullmatch(r"[A-Za-z0-9@._-]+", u) is not None


def admin_user_update(
    db_path: str,
    user_no: object,
    username: object,
    password: object,
    auto_password: object,
    actor: str,
    ip: str,
) -> dict:
    try:
        uno = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    if uno <= 0:
        return {"ok": False, "error": "invalid_user_no"}
    u = str(username or "").strip()
    p = str(password or "")
    auto_pw = bool(auto_password) if auto_password is not None else False
    if u and not _valid_username(u):
        return {"ok": False, "error": "invalid_username"}
    if p and not _valid_password(p):
        return {"ok": False, "error": "weak_password"}
    if not u and not p:
        return {"ok": False, "error": "empty_patch"}

    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT username FROM users WHERE user_no=? LIMIT 1", (int(uno),))
        row = cur.fetchone()
        existed = bool(row)
        old_username = str(row[0] or "").strip() if row else ""
        if u:
            cur2 = conn.execute("SELECT user_no FROM users WHERE username=? LIMIT 1", (u,))
            r2 = cur2.fetchone()
            if r2 and int(r2[0] or 0) != int(uno):
                conn.rollback()
                return {"ok": False, "error": "username_taken"}

        if not existed:
            created_pw = ""
            if not u:
                conn.rollback()
                return {"ok": False, "error": "user_not_exists"}
            if not p and auto_pw:
                alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789"
                created_pw = "".join(secrets.choice(alphabet) for _ in range(12))
                p = created_pw
            if not p:
                conn.rollback()
                return {"ok": False, "error": "user_not_exists"}
            h, salt = _hash_password(p, None)
            t = now_iso()
            conn.execute(
                "INSERT INTO users(user_no, username, password_hash, salt, created_at, updated_at) VALUES(?,?,?,?,?,?)",
                (int(uno), u, h, salt, t, t),
            )
            _audit_append(conn, actor, ip, "user.create", {"user_no": int(uno), "username": u, "password": "***"})
            conn.commit()
            out = {"ok": True, "created": True, "user_no": int(uno), "username": u}
            if created_pw:
                out["generated_password"] = created_pw
            return out

        sets = []
        args: list[object] = []
        detail = {"user_no": int(uno), "changes": {}}
        if u and u != old_username:
            sets.append("username=?")
            args.append(u)
            detail["changes"]["username"] = {"old": old_username, "new": u}
        if p:
            h, salt = _hash_password(p, None)
            sets.append("password_hash=?")
            sets.append("salt=?")
            args.extend([h, salt])
            detail["changes"]["password"] = {"old": "***", "new": "***"}
        if not sets:
            conn.rollback()
            return {"ok": True, "noop": True, "user_no": int(uno), "username": old_username}
        sets.append("updated_at=?")
        args.append(now_iso())
        args.append(int(uno))
        conn.execute(f"UPDATE users SET {', '.join(sets)} WHERE user_no=?", tuple(args))
        _audit_append(conn, actor, ip, "user.update", detail)
        conn.commit()
    return {"ok": True, "user_no": int(uno), "username": (u or old_username)}


def admin_user_renumber(db_path: str, old_user_no: object, new_user_no: object, actor: str, ip: str) -> dict:
    try:
        old = int(old_user_no)
        new = int(new_user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    if old <= 0 or new <= 0 or old == new:
        return {"ok": False, "error": "invalid_user_no"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        exists_old = False
        for tbl, col in (("im_room_members", "user_no"), ("installs", "user_no"), ("im_profiles", "user_no"), ("users", "user_no")):
            cur = conn.execute(f"SELECT 1 FROM {tbl} WHERE {col}=? LIMIT 1", (old,))
            if cur.fetchone():
                exists_old = True
                break
        if not exists_old:
            conn.rollback()
            return {"ok": False, "error": "not_found"}
        for tbl, col in (("im_room_members", "user_no"), ("installs", "user_no"), ("im_profiles", "user_no"), ("users", "user_no"), ("im_tokens", "user_no")):
            cur = conn.execute(f"SELECT 1 FROM {tbl} WHERE {col}=? LIMIT 1", (new,))
            if cur.fetchone():
                conn.rollback()
                return {"ok": False, "error": "user_no_taken"}

        conn.execute("UPDATE installs SET user_no=? WHERE user_no=?", (new, old))
        conn.execute("UPDATE users SET user_no=? WHERE user_no=?", (new, old))
        conn.execute("UPDATE im_profiles SET user_no=? WHERE user_no=?", (new, old))
        conn.execute("UPDATE im_tokens SET user_no=? WHERE user_no=?", (new, old))
        conn.execute("UPDATE im_room_members SET user_no=? WHERE user_no=?", (new, old))
        conn.execute("UPDATE im_messages SET from_user_no=? WHERE from_user_no=?", (new, old))
        conn.execute("UPDATE im_session_seq SET from_user_no=? WHERE from_user_no=?", (new, old))
        _audit_append(conn, actor, ip, "user.renumber", {"old_user_no": old, "new_user_no": new})
        conn.commit()
    return {"ok": True, "old_user_no": old, "new_user_no": new}


def _audit_user_label(row) -> str:
    """用户编号 → 「姓名 13812345678（家长/老师）」，查不到时由调用方回退。

    管理端不脱敏：管理员排障、联系家长时需要完整手机号。
    """
    if not row:
        return ""
    name = str(row[1] or "").strip()
    phone = str(row[2] or "").strip()
    role = str(row[3] or "").strip().lower()
    bits = [b for b in (name, phone) if b]
    label = " ".join(bits) or f"用户 {row[0]}"
    if role == "parent":
        label += "（家长）"
    elif role in ("admin", "superadmin"):
        label += "（管理员）"
    return label


def admin_audit_list(db_path: str, q: str | None, action: str | None, limit: object, offset: object) -> dict:
    kw = str(q or "").strip()
    act = str(action or "").strip()
    try:
        lim = int(limit) if limit is not None else 200
    except Exception:
        lim = 200
    try:
        off = int(offset) if offset is not None else 0
    except Exception:
        off = 0
    lim = max(1, min(500, lim))
    off = max(0, off)
    where = []
    args: list[object] = []
    if act:
        where.append("action=?")
        args.append(act)
    if kw:
        where.append("(action LIKE ? OR actor LIKE ? OR ip LIKE ? OR detail_json LIKE ?)")
        like = f"%{kw}%"
        args.extend([like, like, like, like])
    where_sql = ("WHERE " + " AND ".join(where)) if where else ""
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        cur = conn.execute(
            f"SELECT id, at, actor, ip, action, detail_json FROM admin_audit_log {where_sql} ORDER BY id DESC LIMIT ? OFFSET ?",
            (*args, lim, off),
        )
        rows = cur.fetchall() or []

        # 把「用户 276」「学生：30eb2397…」这类内部编号换成姓名/班级，
        # 审计页直接读得懂；原始字段保持不变，仅额外提供可读文本。
        details: list[dict] = []
        actor_nos: set[int] = set()
        target_nos: set[int] = set()
        student_keys: set[str] = set()
        for r in rows:
            actor = str(r[2] or "").strip()
            m = re.fullmatch(r"user:(\d+)", actor)
            if m:
                actor_nos.add(int(m.group(1)))
            d: dict = {}
            raw = str(r[5] or "").strip()
            if raw:
                try:
                    parsed = json.loads(raw)
                    if isinstance(parsed, dict):
                        d = parsed
                except Exception:
                    d = {}
            if d:
                t = d.get("target")
                try:
                    tn = int(t) if t is not None else 0
                    if tn > 0:
                        target_nos.add(tn)
                except Exception:
                    pass
                sk = str(d.get("student_key") or "").strip()
                if sk:
                    student_keys.add(sk)
            details.append(d)

        users_map: dict[int, tuple] = {}
        all_nos = sorted(actor_nos | target_nos)
        if all_nos:
            marks = ",".join(["?"] * len(all_nos))
            cur = conn.execute(
                "SELECT user_no, COALESCE(real_name,''), COALESCE(phone,''), COALESCE(role,'') "
                f"FROM users WHERE user_no IN ({marks})",
                tuple(all_nos),
            )
            for u in (cur.fetchall() or []):
                users_map[int(u[0])] = u

        students_map: dict[str, tuple] = {}
        if student_keys:
            keys = sorted(student_keys)
            marks = ",".join(["?"] * len(keys))
            for table in ("nova_org_students", "nova_students"):
                try:
                    cur = conn.execute(
                        "SELECT student_key, COALESCE(class_name,''), COALESCE(no,''), COALESCE(name,'') "
                        f"FROM {table} WHERE student_key IN ({marks})",
                        tuple(keys),
                    )
                    for s in (cur.fetchall() or []):
                        k = str(s[0] or "").strip()
                        if k and k not in students_map and (str(s[3] or "").strip() or str(s[1] or "").strip()):
                            students_map[k] = s
                except Exception:
                    pass

    out = []
    for r, d in zip(rows, details):
        actor = str(r[2] or "").strip()
        action = str(r[4] or "").strip()
        actor_no = 0
        actor_label = ""
        m = re.fullmatch(r"user:(\d+)", actor)
        if m:
            actor_no = int(m.group(1))
            actor_label = _audit_user_label(users_map.get(actor_no))

        detail_text = str(r[5] or "").strip()
        if d:
            sk = str(d.get("student_key") or "").strip()
            srow = students_map.get(sk)
            if srow:
                cls = str(srow[1] or "").strip()
                no = str(srow[2] or "").strip()
                nm = str(srow[3] or "").strip()
                who = " ".join(x for x in ((cls + "班") if cls else "", (no + "号") if no else "", nm) if x)
                if who:
                    d["student_key"] = who
            t = d.get("target")
            try:
                tn = int(t) if t is not None else 0
            except Exception:
                tn = 0
            # 老记录里「移除家人」也可能是家长退出自己：操作人 == 对象时按「家长退出共享」展示
            if action == "parent_remove" and tn > 0 and tn == actor_no:
                action = "parent_leave"
                d.pop("target", None)
            if tn > 0 and "target" in d:
                label = _audit_user_label(users_map.get(tn))
                if label:
                    d["target"] = label
            detail_text = json.dumps(d, ensure_ascii=False)

        out.append(
            {
                "id": int(r[0] or 0),
                "at": str(r[1] or "").strip(),
                "actor": actor,
                "actor_label": actor_label,
                "ip": str(r[3] or "").strip(),
                "action": action,
                "detail_json": detail_text,
            }
        )
    return {"ok": True, "rows": out, "limit": lim, "offset": off}
