# -*- coding: utf-8 -*-
"""校园版认证：会话 token、单位授权、功能位与统一门禁。

Phase 4 从 install_server.py 抽出。这里只依赖 core.common 与数据库连接对象，
不依赖主入口。
"""

from __future__ import annotations

import sqlite3
from datetime import datetime, timedelta, timezone

from core.common import _parse_iso

_CAMPUS_TOKEN_DAYS = 30  # 会话有效期（天）；活跃使用会自动滑动续期。手机扫码登录后长期驻留，闲置 30 天才需重登


def _require_token(admin_token: str, got: str | None) -> bool:
    """静态管理员令牌校验。"""
    expected = str(admin_token or "").strip()
    if not expected:
        return False
    return str(got or "").strip() == expected


def _campus_token_row(conn: sqlite3.Connection, token: str, scope: str | None = None) -> dict | None:
    tok = str(token or "").strip()
    if not tok:
        return None
    cur = conn.execute("SELECT user_no, scope, device_id, expires_at FROM auth_tokens WHERE token=?", (tok,))
    row = cur.fetchone()
    if not row:
        return None
    exp = _parse_iso(str(row[3] or "").strip())
    if exp is not None and exp.tzinfo is None:
        exp = exp.replace(tzinfo=timezone.utc)
    if not exp or exp <= datetime.now(timezone.utc):
        try:
            conn.execute("DELETE FROM auth_tokens WHERE token=?", (tok,))
            conn.commit()
        except Exception:
            pass
        return None
    sc = str(row[1] or "").strip()
    if scope and sc != str(scope).strip():
        return None
    # 滑动续期：剩余不足有效期一半时自动续满（活跃用户无需重新登录；长期不用才会失效）
    exp_s = str(row[3] or "")
    try:
        if exp - datetime.now(timezone.utc) < timedelta(days=max(1, _CAMPUS_TOKEN_DAYS // 2)):
            exp_s = (datetime.now(timezone.utc) + timedelta(days=_CAMPUS_TOKEN_DAYS)).isoformat()
            conn.execute("UPDATE auth_tokens SET expires_at=? WHERE token=?", (exp_s, tok))
            conn.commit()
    except Exception:
        pass
    return {"user_no": int(row[0]), "scope": sc, "device_id": str(row[2] or ""), "expires_at": exp_s}


def _campus_license_info(conn: sqlite3.Connection, user_no: int) -> dict:
    """取用户当前授权（多单位取到期时间最晚的一条）。"""
    cur = conn.execute(
        """
        SELECT uo.org_code, COALESCE(o.org_name,''), uo.license_expire_at, COALESCE(uo.last_renew_at,'')
        FROM user_orgs uo
        LEFT JOIN organizations o ON o.org_code = uo.org_code
        WHERE uo.user_no=?
        ORDER BY uo.license_expire_at DESC
        """,
        (int(user_no),),
    )
    rows = cur.fetchall() or []
    if not rows:
        return {"status": "NONE", "org_code": "", "org_name": "", "expire_at": "", "days_left": 0, "last_renew_at": ""}
    best = rows[0]
    exp = _parse_iso(str(best[2] or "").strip())
    now_dt = datetime.now(timezone.utc)
    days_left = 0
    status = "EXPIRED"
    if exp is not None:
        if exp.tzinfo is None:
            exp = exp.replace(tzinfo=timezone.utc)
        secs = (exp - now_dt).total_seconds()
        days_left = int(secs // 86400)
        status = "ACTIVE" if secs > 0 else "EXPIRED"
    return {
        "status": status,
        "org_code": str(best[0] or "").strip(),
        "org_name": str(best[1] or "").strip(),
        "expire_at": str(best[2] or "").strip(),
        "days_left": max(0, days_left),
        "last_renew_at": str(best[3] or "").strip(),
    }


def _campus_features(conn: sqlite3.Connection, org_code: str) -> list:
    oc = str(org_code or "").strip()
    if not oc:
        return []
    cur = conn.execute(
        """
        SELECT f.code, f.name
        FROM org_features of
        JOIN features f ON f.code = of.feature_code
        WHERE of.org_code=? AND of.enabled=1
        ORDER BY f.code ASC
        """,
        (oc,),
    )
    return [{"code": str(r[0] or "").strip(), "name": str(r[1] or "").strip()} for r in (cur.fetchall() or [])]


# ── 教师任教信息（年级 / 科目）────────────────────────────────────
# 用固定字典而不是自由文本：避免「七年级 / 7年级 / 初一」混用，后续按年级或科目统计、筛选共享考试才可靠。
CAMPUS_GRADES = (
    "一年级", "二年级", "三年级", "四年级", "五年级", "六年级",
    "七年级", "八年级", "九年级",
    "高一", "高二", "高三",
)
CAMPUS_SUBJECTS = (
    "语文", "数学", "英语", "物理", "化学", "生物",
    "道德与法治", "历史", "地理", "科学",
    "信息技术", "体育", "音乐", "美术", "劳动", "心理",
)
_GRADE_ORDER = {g: i for i, g in enumerate(CAMPUS_GRADES)}
_SUBJECT_ORDER = {s: i for i, s in enumerate(CAMPUS_SUBJECTS)}


def _campus_teaching(conn: sqlite3.Connection, user_no: int) -> list[dict]:
    """某位老师的任教组合，按年级、科目字典顺序返回。"""
    rows = conn.execute("SELECT grade, subject FROM user_teaching WHERE user_no=?", (int(user_no),)).fetchall()
    pairs = [(str(r[0] or ""), str(r[1] or "")) for r in rows]
    pairs.sort(key=lambda x: (_GRADE_ORDER.get(x[0], 99), _SUBJECT_ORDER.get(x[1], 99)))
    return [{"grade": g, "subject": s} for g, s in pairs]


def _campus_teaching_map(conn: sqlite3.Connection, user_nos: list[int]) -> dict[int, list[dict]]:
    """批量取多位老师的任教组合（管理端用户列表用）。"""
    ids = sorted({int(x) for x in user_nos if int(x or 0) > 0})
    if not ids:
        return {}
    marks = ",".join(["?"] * len(ids))
    cur = conn.execute(
        f"SELECT user_no, grade, subject FROM user_teaching WHERE user_no IN ({marks})",
        tuple(ids),
    )
    raw: dict[int, list[tuple[str, str]]] = {}
    for r in cur.fetchall() or []:
        raw.setdefault(int(r[0]), []).append((str(r[1] or ""), str(r[2] or "")))
    out: dict[int, list[dict]] = {}
    for uno, pairs in raw.items():
        pairs.sort(key=lambda x: (_GRADE_ORDER.get(x[0], 99), _SUBJECT_ORDER.get(x[1], 99)))
        out[uno] = [{"grade": g, "subject": s} for g, s in pairs]
    return out


def _normalize_teaching(items: object) -> list[tuple[str, str]] | None:
    """校验并去重任教组合；返回 None 表示格式或取值非法（最多 20 条）。"""
    if not isinstance(items, list):
        return None
    out: list[tuple[str, str]] = []
    for it in items[:20]:
        if not isinstance(it, dict):
            return None
        g = str(it.get("grade") or "").strip()
        s = str(it.get("subject") or "").strip()
        if g not in _GRADE_ORDER or s not in _SUBJECT_ORDER:
            return None
        if (g, s) not in out:
            out.append((g, s))
    return out


def _campus_profile(conn: sqlite3.Connection, user_no: int) -> dict:
    """license + features。管理员/超级管理员账号不依赖单位授权：status='ADMIN'，并放开全部功能。"""
    cur = conn.execute("SELECT COALESCE(role,'user') FROM users WHERE user_no=?", (int(user_no),))
    rrow = cur.fetchone()
    role = str((rrow[0] if rrow else "user") or "user").strip().lower()
    if role in ("admin", "superadmin"):
        cur = conn.execute("SELECT code, name FROM features ORDER BY code ASC")
        feats = [{"code": str(r[0] or "").strip(), "name": str(r[1] or "").strip()} for r in (cur.fetchall() or [])]
        lic = {"status": "ADMIN", "org_code": "", "org_name": "", "expire_at": "", "days_left": 0, "last_renew_at": "", "is_admin": True}
        return {"license": lic, "features": feats}
    lic = _campus_license_info(conn, user_no)
    feats = _campus_features(conn, lic.get("org_code") or "") if lic.get("status") == "ACTIVE" else []
    return {"license": lic, "features": feats}


def _campus_guard(conn: sqlite3.Connection, token: str, feature_code: str | None) -> tuple[int | None, dict | None]:
    """受保护接口的统一门禁：token → 账号状态 → 授权未过期 → 单位已授权该功能。
    返回 (user_no, None) 表示放行；(None, err) 表示拒绝（err 含 _http 状态码）。"""
    row = _campus_token_row(conn, str(token or "").strip(), "user")
    if not row:
        return None, {"ok": False, "error": "invalid_token", "_http": 401}
    user_no = int(row["user_no"])
    cur = conn.execute("SELECT COALESCE(status,'active'), COALESCE(role,'user') FROM users WHERE user_no=?", (user_no,))
    urow = cur.fetchone()
    if not urow or str(urow[0] or "").strip().lower() not in ("", "active"):
        return None, {"ok": False, "error": "account_disabled", "_http": 403}
    # 管理员/超级管理员账号不依赖单位授权、也不看功能位 —— 与 _campus_profile 的口径一致
    # （那里写着「管理员/超级管理员账号不依赖单位授权：status='ADMIN'，并放开全部功能」）。
    # 否则管理号自己反而处处 40301：云端收藏、班级名册、成绩上云全打不开。
    if str(urow[1] or "").strip().lower() in ("admin", "superadmin"):
        return user_no, None
    lic = _campus_license_info(conn, user_no)
    if lic.get("status") != "ACTIVE":
        return None, {"ok": False, "error": "license_expired", "code": 40301, "license": lic, "_http": 403}
    if feature_code:
        codes = [str(f.get("code") or "") for f in _campus_features(conn, lic.get("org_code") or "")]
        if feature_code not in codes:
            return None, {"ok": False, "error": "feature_denied", "code": 40302, "feature": feature_code, "_http": 403}
    return user_no, None
