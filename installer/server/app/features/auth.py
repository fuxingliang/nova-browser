# -*- coding: utf-8 -*-
"""校园账号 HTTP 业务（Phase 8 从 install_server.py 迁出）。

覆盖：激活、登录、登出、会话信息、功能权限、续期、改密、自助重置。
纯函数（哈希/限流/授权码/token）在 core/accounts.py；本模块只做业务流程与落库。
主入口的 `ensure_tables`、`_campus_next_user_no`、`_SCHEMA_LOCK` 等通过 attach() 注入。
"""

from __future__ import annotations

import hmac
import sqlite3
import traceback
from datetime import datetime, timedelta, timezone

from core.accounts import (
    _CAMPUS_DEFAULT_DAYS,
    _CAMPUS_PHONE_RE,
    _CAMPUS_RESET_MAX_ATTEMPTS,
    _campus_consume_code,
    _campus_issue_token,
    _hash_password_v2,
    _login_guard,
    _login_record_fail,
    _login_record_ok,
    _reset_code_hash,
    _valid_password,
    _valid_real_name,
    _verify_password_v2,
)
from core.auth import _campus_guard, _campus_profile, _campus_teaching, _campus_token_row, _normalize_teaching
from core.common import _audit_append, _parse_iso, now_iso
from core.login_logs import (
    EVENT_ACTIVATE,
    EVENT_LOGIN,
    maybe_record_app_open,
    record_login_event,
)
from core.runtime import host_namespace

__all__ = ['campus_activate', 'campus_login', 'campus_auth_info', 'campus_profile_update', 'campus_user_permissions', 'campus_logout', 'campus_devices', 'campus_revoke_device', 'campus_set_device_label', 'license_renew', 'auth_change_password', 'campus_reset_password_by_code']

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


def campus_activate(db_path: str, phone: object, password: object, code: object, real_name: object = "", device_id: object = "", ip: object = "", user_agent: object = "") -> dict:
    """首次激活：手机号 + 姓名(实名) + 注册授权码 + 设置密码 → 建号 + 建授权 + 签发 token。"""
    ph = str(phone or "").strip()
    p = str(password or "")
    nm = str(real_name or "").strip()
    did = str(device_id or "").strip()
    ip_s = str(ip or "").strip()
    if not _CAMPUS_PHONE_RE.fullmatch(ph):
        return {"ok": False, "error": "invalid_phone"}
    if not _valid_real_name(nm):
        return {"ok": False, "error": "missing_name" if not nm else "invalid_name"}
    if not _valid_password(p):
        return {"ok": False, "error": "weak_password"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT user_no FROM users WHERE phone=? OR username=?", (ph, ph))
        if cur.fetchone():
            conn.rollback()
            return {"ok": False, "error": "phone_taken"}
        user_no = _campus_next_user_no(conn)
        got = _campus_consume_code(conn, str(code or ""), user_no, need_type="REGISTER")
        if not got.get("ok"):
            conn.rollback()
            return {"ok": False, "error": "invalid_code"}
        t = now_iso()
        h, s = _hash_password_v2(p)
        conn.execute(
            "INSERT INTO users(user_no, username, phone, real_name, password_hash, salt, algo, role, status, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
            (int(user_no), ph, ph, nm, h, s, "pbkdf2_sha256", "user", "active", t, t),
        )
        expire_at = (datetime.now(timezone.utc) + timedelta(days=int(got.get("duration_days") or _CAMPUS_DEFAULT_DAYS))).isoformat()
        conn.execute(
            "INSERT INTO user_orgs(user_no, org_code, license_expire_at, last_renew_at, created_at) VALUES(?,?,?,?,?)",
            (int(user_no), str(got.get("org_code")), expire_at, t, t),
        )
        tok = _campus_issue_token(conn, int(user_no), did, "user")
        _audit_append(conn, f"user:{user_no}", ip_s, "campus_activate", {"phone": ph, "real_name": nm, "org_code": got.get("org_code")})
        record_login_event(conn, int(user_no), EVENT_ACTIVATE, ip_s, did, user_agent)
        prof = _campus_profile(conn, int(user_no))
        # 欢迎弹窗用：刚插入的这位老师是第几位（只统计教师账号，管理员不计入）
        cur = conn.execute(
            "SELECT COUNT(*) FROM users WHERE COALESCE(role,'user') NOT IN ('admin','superadmin')"
        )
        total_users = int((cur.fetchone() or [0])[0] or 0)
        conn.commit()
        return {
            "ok": True,
            "user_no": int(user_no),
            "phone": ph,
            "real_name": nm,
            "token": tok["token"],
            "token_expires_at": tok["expires_at"],
            "user_ordinal": total_users,
            "total_users": total_users,
            "teaching": [],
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


def campus_login(db_path: str, account: object, password: object, device_id: object = "", ip: object = "", user_agent: object = "") -> dict:
    """日常登录：手机号（或用户名）+ 密码 → 签发 token + 返回授权状态。"""
    acc = str(account or "").strip()
    p = str(password or "")
    did = str(device_id or "").strip()
    ip_s = str(ip or "").strip()
    if not acc or not p:
        return {"ok": False, "error": "missing_credentials"}
    guard = _login_guard(acc, ip_s)   # 防爆破：账号失败锁定 + IP 频率限制
    if guard:
        return guard
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        cur = conn.execute(
            "SELECT user_no, password_hash, salt, COALESCE(algo,'sha256'), COALESCE(role,'user'), COALESCE(status,'active'), COALESCE(real_name,'') FROM users WHERE phone=? OR username=?",
            (acc, acc),
        )
        row = cur.fetchone()
        if not row:
            _login_record_fail(acc)
            return {"ok": False, "error": "invalid_credentials"}
        user_no, db_hash, salt, algo, role, status, real_name = row
        if str(status or "").strip().lower() not in ("", "active"):
            return {"ok": False, "error": "account_disabled"}
        if not _verify_password_v2(p, db_hash, salt, algo):
            _login_record_fail(acc)
            return {"ok": False, "error": "invalid_credentials"}
        _login_record_ok(acc)
        conn.execute("BEGIN IMMEDIATE;")
        tok = _campus_issue_token(conn, int(user_no), did, "user")
        _audit_append(conn, f"user:{user_no}", ip_s, "campus_login", {"account": acc})
        record_login_event(conn, int(user_no), EVENT_LOGIN, ip_s, did, user_agent)
        prof = _campus_profile(conn, int(user_no))
        conn.commit()
        return {
            "ok": True,
            "user_no": int(user_no),
            "role": str(role or "user").strip(),
            "phone": acc,
            "real_name": str(real_name or "").strip(),
            "token": tok["token"],
            "token_expires_at": tok["expires_at"],
            "teaching": _campus_teaching(conn, int(user_no)),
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


def campus_auth_info(db_path: str, token: object, ip: object = "", user_agent: object = "") -> dict:
    """校验会话 token 并返回用户资料 + 授权 + 功能。"""
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        row = _campus_token_row(conn, str(token or ""), "user")
        if not row:
            return {"ok": False, "error": "invalid_token"}
        user_no = int(row["user_no"])
        cur = conn.execute(
            "SELECT COALESCE(phone,''), COALESCE(username,''), COALESCE(role,'user'), COALESCE(real_name,'') FROM users WHERE user_no=?",
            (user_no,),
        )
        urow = cur.fetchone() or ("", "", "user", "")
        role = str(urow[2] or "user").strip()
        # 客户端启动会调本接口：同一设备 6 小时内只记一条「打开浏览器」，避免刷屏。
        if role not in ("admin", "superadmin"):
            maybe_record_app_open(conn, user_no, row.get("device_id"), ip, user_agent)
            conn.commit()
        prof = _campus_profile(conn, user_no)
        return {
            "ok": True,
            "user_no": user_no,
            "phone": str(urow[0] or "").strip(),
            "username": str(urow[1] or "").strip(),
            "role": role,
            "real_name": str(urow[3] or "").strip(),
            "token_expires_at": str(row.get("expires_at") or ""),
            "teaching": _campus_teaching(conn, user_no),
            **prof,
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def campus_profile_update(db_path: str, token: object, teaching: object, ip: object = "") -> dict:
    """老师自助维护任教信息（年级 + 科目，可多行）。

    学校不在此处填写：账号激活时已绑定单位（user_orgs.org_code），学校名从 organizations 读取，
    这样不会出现「账号属于 A 校、资料里却写着 B 校」的两份数据。
    """
    ip_s = str(ip or "").strip()
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        pairs = _normalize_teaching(teaching)
        if pairs is None:
            return {"ok": False, "error": "invalid_teaching", "_http": 400}
        t = now_iso()
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute("DELETE FROM user_teaching WHERE user_no=?", (int(user_no),))
        if pairs:
            conn.executemany(
                "INSERT OR IGNORE INTO user_teaching(user_no, grade, subject, created_at) VALUES(?,?,?,?)",
                [(int(user_no), g, s, t) for g, s in pairs],
            )
        _audit_append(
            conn, f"user:{user_no}", ip_s, "campus_profile_update",
            {"teaching": [{"grade": g, "subject": s} for g, s in pairs]},
        )
        conn.commit()
        return {"ok": True, "teaching": _campus_teaching(conn, int(user_no))}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def campus_user_permissions(db_path: str, token: object) -> dict:
    info = campus_auth_info(db_path, token)
    if not info.get("ok"):
        return info
    return {
        "ok": True,
        "user_no": info.get("user_no"),
        "license": info.get("license"),
        "features": info.get("features"),
    }


def campus_logout(db_path: str, token: object) -> dict:
    _sync()
    tok = str(token or "").strip()
    if not tok:
        return {"ok": False, "error": "missing_token"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        try:
            conn.execute("BEGIN IMMEDIATE;")
            conn.execute("DELETE FROM auth_tokens WHERE token=?", (tok,))
            conn.commit()
        except Exception:
            try:
                conn.rollback()
            except Exception:
                pass
    return {"ok": True}


def _device_kind(device_id: str) -> str:
    """设备类型：电脑（nova-机器名）/ 手机（novaapp-随机串）/ 其它。"""
    did = str(device_id or "").strip().lower()
    if did.startswith("novaapp-"):
        return "phone"
    if did.startswith("nova-"):
        return "pc"
    return "other"


def _device_name(device_id: str) -> str:
    did = str(device_id or "").strip()
    low = did.lower()
    if low.startswith("novaapp-"):
        return "手机浏览器"
    if low.startswith("nova-"):
        return did[5:].strip() or "电脑"
    return did or "未知设备"


def campus_devices(db_path: str, token: object) -> dict:
    """当前账号仍有效的登录设备（手机端据此显示「已登录的电脑」并远程下线）。"""
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        row = _campus_token_row(conn, str(token or ""), "user")
        if not row:
            return {"ok": False, "error": "invalid_token"}
        user_no = int(row["user_no"])
        me = str(row.get("device_id") or "")
        cur = conn.execute(
            "SELECT device_id, MIN(created_at), MAX(expires_at) FROM auth_tokens "
            "WHERE user_no=? AND scope='user' GROUP BY device_id",
            (user_no,),
        )
        tok_rows = cur.fetchall() or []
        now_dt = datetime.now(timezone.utc)
        labels: dict = {}
        try:  # 设备标记（个人 / 公共）独立存，会话换掉也保留
            for ldid, llabel in conn.execute(
                "SELECT device_id, label FROM user_devices WHERE user_no=?", (user_no,)
            ).fetchall() or []:
                labels[str(ldid or "")] = str(llabel or "")
        except Exception:
            labels = {}
        devices = []
        for did, since, exp_s in tok_rows:
            did = str(did or "")
            exp = _parse_iso(str(exp_s or "").strip())
            if exp is not None and exp.tzinfo is None:
                exp = exp.replace(tzinfo=timezone.utc)
            if exp is not None and exp <= now_dt:
                continue  # 已过期：等同未登录，不展示
            last_at, ip, loc = "", "", ""
            lrow = conn.execute(
                "SELECT created_at, ip, location FROM user_login_logs "
                "WHERE user_no=? AND device_id=? ORDER BY id DESC LIMIT 1",
                (user_no, did),
            ).fetchone()
            if lrow:
                last_at = str(lrow[0] or "")
                ip = str(lrow[1] or "")
                loc = str(lrow[2] or "")
            devices.append({
                "device_id": did,
                "name": _device_name(did),
                "kind": _device_kind(did),
                "current": bool(did) and did == me,
                "label": labels.get(did, ""),
                "since": str(since or ""),
                "last_seen_at": last_at or str(since or ""),
                "ip": ip,
                "location": loc,
                "expires_at": str(exp_s or ""),
            })

        def _ts(d: dict) -> float:
            dt = _parse_iso(str(d.get("last_seen_at") or ""))
            if dt is None:
                return 0.0
            if dt.tzinfo is None:
                dt = dt.replace(tzinfo=timezone.utc)
            return dt.timestamp()

        # 电脑在前（手机端主要管理电脑），同类型内最近使用的靠前
        devices.sort(key=lambda d: (0 if d["kind"] == "pc" else 1, -_ts(d)))
        return {"ok": True, "devices": devices}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def campus_revoke_device(db_path: str, token: object, device_id: object, ip: object = "") -> dict:
    """让某个设备下线（教室公用电脑下课后，老师可在手机上把自己登录过的电脑踢掉）。"""
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        row = _campus_token_row(conn, str(token or ""), "user")
        if not row:
            return {"ok": False, "error": "invalid_token"}
        user_no = int(row["user_no"])
        did = str(device_id or "").strip()
        if not did:
            return {"ok": False, "error": "missing_device_id"}
        if did == str(row.get("device_id") or ""):
            return {"ok": False, "error": "cannot_revoke_self"}
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute(
            "DELETE FROM auth_tokens WHERE user_no=? AND scope='user' AND device_id=?",
            (user_no, did),
        )
        n = int(cur.rowcount or 0)
        if n <= 0:
            conn.rollback()
            return {"ok": False, "error": "device_not_found"}
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "device_revoke", {"device_id": did})
        conn.commit()
        try:  # 聊天令牌一并失效，避免被下线的电脑还能发消息（单独事务，失败不影响下线）
            conn.execute("DELETE FROM im_tokens WHERE user_no=? AND device_id=?", (user_no, did))
            conn.commit()
        except Exception:
            try:
                conn.rollback()
            except Exception:
                pass
        return {"ok": True, "device_id": did}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def campus_set_device_label(db_path: str, token: object, device_id: object, label: object) -> dict:
    """给某台电脑打标记（personal = 个人电脑 / public = 公共电脑 / 空串 = 清除）。"""
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        row = _campus_token_row(conn, str(token or ""), "user")
        if not row:
            return {"ok": False, "error": "invalid_token"}
        user_no = int(row["user_no"])
        did = str(device_id or "").strip()
        if not did:
            return {"ok": False, "error": "missing_device_id"}
        lb = str(label or "").strip().lower()
        if lb not in ("", "personal", "public"):
            return {"ok": False, "error": "invalid_label"}
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute("DELETE FROM user_devices WHERE user_no=? AND device_id=?", (user_no, did))
        if lb:
            conn.execute(
                "INSERT INTO user_devices(user_no, device_id, label, updated_at) VALUES(?,?,?,?)",
                (user_no, did, lb, now_iso()),
            )
        conn.commit()
        return {"ok": True, "device_id": did, "label": lb}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def license_renew(db_path: str, token: object, code: object, ip: object = "") -> dict:
    """续期：用新的授权码延长到期时间（未过期则累加，已过期则从当前时间起算）。"""
    ip_s = str(ip or "").strip()
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        row = _campus_token_row(conn, str(token or ""), "user")
        if not row:
            conn.rollback()
            return {"ok": False, "error": "invalid_token"}
        user_no = int(row["user_no"])
        got = _campus_consume_code(conn, str(code or ""), user_no, need_type=None)
        if not got.get("ok"):
            conn.rollback()
            return {"ok": False, "error": "invalid_code"}
        t = now_iso()
        now_dt = datetime.now(timezone.utc)
        org_code = str(got.get("org_code"))
        days = int(got.get("duration_days") or _CAMPUS_DEFAULT_DAYS)
        cur = conn.execute("SELECT license_expire_at FROM user_orgs WHERE user_no=? AND org_code=?", (user_no, org_code))
        urow = cur.fetchone()
        if urow:
            base = now_dt
            old = _parse_iso(str(urow[0] or "").strip())
            if old is not None:
                if old.tzinfo is None:
                    old = old.replace(tzinfo=timezone.utc)
                if old > now_dt:
                    base = old
            new_exp = (base + timedelta(days=days)).isoformat()
            conn.execute(
                "UPDATE user_orgs SET license_expire_at=?, last_renew_at=? WHERE user_no=? AND org_code=?",
                (new_exp, t, user_no, org_code),
            )
        else:
            new_exp = (now_dt + timedelta(days=days)).isoformat()
            conn.execute(
                "INSERT INTO user_orgs(user_no, org_code, license_expire_at, last_renew_at, created_at) VALUES(?,?,?,?,?)",
                (user_no, org_code, new_exp, t, t),
            )
        _audit_append(conn, f"user:{user_no}", ip_s, "license_renew", {"org_code": org_code})
        prof = _campus_profile(conn, user_no)
        conn.commit()
        return {"ok": True, "user_no": user_no, **prof}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def auth_change_password(db_path: str, token: object, old_password: object, new_password: object, ip: object = "", is_root: bool = False) -> dict:
    """本人修改密码：用户会话 token 与管理员会话 token 通用（管理员也是 users 行，同一套口令哈希）。

    - 必须提供当前密码：防止会话被劫持后直接改密把主人踢出去。
    - 改密成功后注销该账号的其它会话，只保留当前这一条（其它设备需要重新登录）。
    - 若当前是服务器静态超管口令（root）登录，则没有可改的密码 → 提示改用个人管理员账号。
    """
    _sync()
    if is_root:
        return {"ok": False, "error": "root_use_admin_account"}
    tok = str(token or "").strip()
    if not tok:
        return {"ok": False, "error": "invalid_token"}
    op = str(old_password or "")
    np = str(new_password or "")
    if not op or not np:
        return {"ok": False, "error": "missing_password"}
    if not _valid_password(np):
        return {"ok": False, "error": "weak_password"}
    if hmac.compare_digest(op, np):
        return {"ok": False, "error": "same_password"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        row = _campus_token_row(conn, tok)
        if not row:
            return {"ok": False, "error": "invalid_token"}
        user_no = int(row["user_no"])
        cur = conn.execute(
            "SELECT password_hash, salt, COALESCE(algo,'sha256'), COALESCE(status,'active') FROM users WHERE user_no=?",
            (user_no,),
        )
        urow = cur.fetchone()
        if not urow:
            return {"ok": False, "error": "user_not_found"}
        if str(urow[3] or "").strip().lower() not in ("", "active"):
            return {"ok": False, "error": "account_disabled"}
        if not _verify_password_v2(op, urow[0], urow[1], urow[2]):
            return {"ok": False, "error": "invalid_old_password"}
        h, s = _hash_password_v2(np)
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute(
            "UPDATE users SET password_hash=?, salt=?, algo='pbkdf2_sha256', updated_at=? WHERE user_no=?",
            (h, s, now_iso(), user_no),
        )
        conn.execute("DELETE FROM auth_tokens WHERE user_no=? AND token<>?", (user_no, tok))
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "change_password", {"user_no": user_no, "scope": str(row.get("scope") or "")})
        conn.commit()
        return {"ok": True, "user_no": user_no}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def campus_reset_password_by_code(db_path: str, phone: object, code: object, new_password: object, ip: object = "") -> dict:
    """忘记密码·自助重置：手机号 + 一次性重置码 + 新密码。成功即注销该账号全部会话。"""
    ph = str(phone or "").strip()
    c = str(code or "").strip().upper()
    np_ = str(new_password or "")
    ip_s = str(ip or "").strip()
    if not _CAMPUS_PHONE_RE.fullmatch(ph):
        return {"ok": False, "error": "invalid_phone"}
    if not c:
        return {"ok": False, "error": "missing_code"}
    if not _valid_password(np_):
        return {"ok": False, "error": "weak_password"}
    conn = sqlite3.connect(db_path)
    try:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT user_no, COALESCE(status,'active') FROM users WHERE phone=? OR username=?", (ph, ph))
        urow = cur.fetchone()
        if not urow:
            conn.rollback()
            return {"ok": False, "error": "invalid_code"}
        uno = int(urow[0])
        if str(urow[1] or "").strip().lower() not in ("", "active"):
            conn.rollback()
            return {"ok": False, "error": "account_disabled"}
        cur = conn.execute("SELECT code_hash, expires_at, attempts FROM password_reset_codes WHERE user_no=? AND used_at=''", (uno,))
        row = cur.fetchone()
        if not row:
            conn.rollback()
            return {"ok": False, "error": "invalid_code"}
        ch, exp_at, attempts = row
        exp = _parse_iso(str(exp_at or "").strip())
        if exp is not None and exp.tzinfo is None:
            exp = exp.replace(tzinfo=timezone.utc)
        if not exp or exp <= datetime.now(timezone.utc):
            conn.rollback()
            return {"ok": False, "error": "code_expired"}
        if int(attempts or 0) >= int(_CAMPUS_RESET_MAX_ATTEMPTS):
            conn.rollback()
            return {"ok": False, "error": "too_many_attempts"}
        if not hmac.compare_digest(_reset_code_hash(c), str(ch or "")):
            conn.execute("UPDATE password_reset_codes SET attempts=attempts+1 WHERE user_no=? AND used_at=''", (uno,))
            _audit_append(conn, f"user:{uno}", ip_s, "reset_code_failed", {"phone": ph})
            conn.commit()
            return {"ok": False, "error": "invalid_code", "remaining": max(0, int(_CAMPUS_RESET_MAX_ATTEMPTS) - int(attempts or 0) - 1)}
        h, s = _hash_password_v2(np_)
        t = now_iso()
        conn.execute("UPDATE users SET password_hash=?, salt=?, algo='pbkdf2_sha256', updated_at=? WHERE user_no=?", (h, s, t, uno))
        conn.execute("DELETE FROM auth_tokens WHERE user_no=?", (uno,))
        conn.execute("UPDATE password_reset_codes SET used_at=? WHERE user_no=? AND used_at=''", (t, uno))
        _audit_append(conn, f"user:{uno}", ip_s, "reset_password_by_code", {"phone": ph})
        conn.commit()
        return {"ok": True, "user_no": uno, "phone": ph}
    except Exception as e:
        try: conn.rollback()
        except Exception: pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()

# ── HTTP 分发（原 do_GET/do_POST 中的账号分支）──────────────────


def handle_auth_get(h, q, path: str) -> bool:
    _sync()
    db_path = h.server.db_path
    if path in ("/auth/info", "/user/info"):
        h._send_json(200, campus_auth_info(
            db_path,
            h._bearer_token(q),
            h._client_ip(),
            str(h.headers.get("User-Agent") or ""),
        ))
        return True

    if path == "/user/permissions":
        h._send_json(200, campus_user_permissions(db_path, h._bearer_token(q)))
        return True

    if path == "/auth/devices":
        h._send_json(200, campus_devices(db_path, h._bearer_token(q)))
        return True

    return False


def handle_auth_post(h, q, payload, path: str) -> bool:
    _sync()
    db_path = h.server.db_path

    if path == "/auth/activate":
        h._send_json(
            200,
            campus_activate(
                db_path,
                payload.get("phone"),
                payload.get("password"),
                payload.get("code"),
                payload.get("real_name"),
                payload.get("device_id"),
                h._client_ip(),
                str(h.headers.get("User-Agent") or ""),
            ),
        )
        return True

    if path == "/auth/login":
        h._send_json(
            200,
            campus_login(
                db_path,
                payload.get("phone") or payload.get("username") or payload.get("account"),
                payload.get("password"),
                payload.get("device_id"),
                h._client_ip(),
                str(h.headers.get("User-Agent") or ""),
            ),
        )
        return True

    if path == "/auth/profile":
        tok = h._bearer_token(q) or str(payload.get("token") or "").strip()
        h._send_json(
            200,
            campus_profile_update(db_path, tok, payload.get("teaching"), h._client_ip()),
        )
        return True

    if path == "/auth/logout":
        tok = h._bearer_token(q) or str(payload.get("token") or "").strip()
        h._send_json(200, campus_logout(db_path, tok))
        return True

    if path == "/auth/devices/revoke":
        tok = h._bearer_token(q) or str(payload.get("token") or "").strip()
        h._send_json(
            200,
            campus_revoke_device(db_path, tok, payload.get("device_id"), h._client_ip()),
        )
        return True

    if path == "/auth/devices/label":
        tok = h._bearer_token(q) or str(payload.get("token") or "").strip()
        h._send_json(
            200,
            campus_set_device_label(db_path, tok, payload.get("device_id"), payload.get("label")),
        )
        return True

    if path == "/auth/change_password":
        tok = h._bearer_token(q) or str(payload.get("token") or "").strip()
        h._send_json(
            200,
            auth_change_password(
                db_path,
                tok,
                payload.get("old_password") or payload.get("password"),
                payload.get("new_password"),
                h._client_ip(),
            ),
        )
        return True

    if path == "/auth/reset_by_code":
        h._send_json(
            200,
            campus_reset_password_by_code(
                db_path,
                payload.get("phone") or payload.get("account"),
                payload.get("code"),
                payload.get("new_password") or payload.get("password"),
                h._client_ip(),
            ),
        )
        return True

    if path == "/license/renew":
        tok = h._bearer_token(q) or str(payload.get("token") or "").strip()
        h._send_json(
            200,
            license_renew(db_path, tok, payload.get("code"), h._client_ip()),
        )
        return True

    return False
