# -*- coding: utf-8 -*-
"""安装登记与管理端安装记录（从 install_server.py 迁出）。

- POST /install/register、/install/ping
- /admin/install/*、/admin/meta/set_next_user_no
"""

from __future__ import annotations

import sqlite3

from core.common import _get_meta_int, _set_meta_int, now_iso
from core.tables import ensure_tables


def _row_to_dict(row: tuple) -> dict:
    return {
        "device_id": row[0],
        "user_no": row[1],
        "first_seen_at": row[2],
        "last_seen_at": row[3],
        "app_version": row[4],
        "os": row[5],
    }


def register_install(db_path: str, device_id: str, app_version: str | None, os_name: str | None) -> dict:
    device_id = str(device_id or "").strip()
    if not device_id:
        return {"ok": False, "error": "missing_device_id"}

    t = now_iso()
    app_version = str(app_version or "").strip() or None
    os_name = str(os_name or "").strip() or None

    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")

        cur = conn.execute(
            "SELECT device_id,user_no,first_seen_at,last_seen_at,app_version,os FROM installs WHERE device_id=? ORDER BY last_seen_at DESC LIMIT 1",
            (device_id,),
        )
        row = cur.fetchone()
        if row:
            conn.execute(
                "UPDATE installs SET last_seen_at=?, app_version=COALESCE(?, app_version), os=COALESCE(?, os) WHERE device_id=? AND user_no=?",
                (t, app_version, os_name, device_id, int(row[1])),
            )
            conn.commit()
            d = _row_to_dict(row)
            d["last_seen_at"] = t
            if app_version:
                d["app_version"] = app_version
            if os_name:
                d["os"] = os_name
            d["ok"] = True
            return d

        next_no = _get_meta_int(conn, "next_user_no", 101)
        user_no = int(next_no)
        conn.execute(
            "INSERT INTO installs(device_id,user_no,first_seen_at,last_seen_at,app_version,os) VALUES(?,?,?,?,?,?)",
            (device_id, user_no, t, t, app_version, os_name),
        )
        _set_meta_int(conn, "next_user_no", user_no + 1)
        conn.commit()
        return {
            "ok": True,
            "device_id": device_id,
            "user_no": user_no,
            "first_seen_at": t,
            "last_seen_at": t,
            "app_version": app_version,
            "os": os_name,
        }


def ping_install(db_path: str, device_id: str, user_no: int | None, app_version: str | None, os_name: str | None) -> dict:
    device_id = str(device_id or "").strip()
    if not device_id:
        return {"ok": False, "error": "missing_device_id"}

    t = now_iso()
    app_version = str(app_version or "").strip() or None
    os_name = str(os_name or "").strip() or None

    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        if user_no is not None:
            try:
                user_no = int(user_no)
            except Exception:
                user_no = None
        
        # If user_no is provided, try to find that specific mapping.
        # Otherwise find the most recent one for this device.
        if user_no is not None:
            cur = conn.execute("SELECT user_no FROM installs WHERE device_id=? AND user_no=?", (device_id, int(user_no)))
        else:
            cur = conn.execute("SELECT user_no FROM installs WHERE device_id=? ORDER BY last_seen_at DESC LIMIT 1", (device_id,))
            
        row = cur.fetchone()
        if not row:
            conn.commit()
            return {"ok": False, "error": "not_registered"}
        
        existing_no = int(row[0])
        conn.execute(
            "UPDATE installs SET last_seen_at=?, app_version=COALESCE(?, app_version), os=COALESCE(?, os) WHERE device_id=? AND user_no=?",
            (t, app_version, os_name, device_id, existing_no),
        )
        conn.commit()
        return {"ok": True, "device_id": device_id, "user_no": existing_no, "last_seen_at": t}

def admin_get_install(db_path: str, device_id: str | None, user_no: int | None) -> dict:
    device_id = str(device_id or "").strip() or None
    if user_no is not None:
        try:
            user_no = int(user_no)
        except Exception:
            user_no = None

    if not device_id and user_no is None:
        return {"ok": False, "error": "missing_query"}

    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        if device_id:
            cur = conn.execute(
                "SELECT device_id,user_no,first_seen_at,last_seen_at,app_version,os FROM installs WHERE device_id=?",
                (device_id,),
            )
        else:
            cur = conn.execute(
                "SELECT device_id,user_no,first_seen_at,last_seen_at,app_version,os FROM installs WHERE user_no=?",
                (int(user_no),),
            )
        row = cur.fetchone()
        if not row:
            return {"ok": False, "error": "not_found"}
        return {"ok": True, "row": _row_to_dict(row)}


def admin_list_installs(db_path: str, limit: int, offset: int) -> dict:
    try:
        limit = int(limit)
    except Exception:
        limit = 100
    try:
        offset = int(offset)
    except Exception:
        offset = 0
    limit = max(1, min(500, limit))
    offset = max(0, offset)

    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        cur = conn.execute(
            "SELECT device_id,user_no,first_seen_at,last_seen_at,app_version,os FROM installs ORDER BY last_seen_at DESC LIMIT ? OFFSET ?",
            (limit, offset),
        )
        rows = cur.fetchall() or []
        return {"ok": True, "rows": [_row_to_dict(r) for r in rows], "limit": limit, "offset": offset}


def admin_bind_install(db_path: str, device_id: str, user_no: int, force: bool) -> dict:
    device_id = str(device_id or "").strip()
    if not device_id:
        return {"ok": False, "error": "missing_device_id"}
    try:
        user_no = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    if user_no <= 0:
        return {"ok": False, "error": "invalid_user_no"}

    t = now_iso()

    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")

        cur = conn.execute("SELECT device_id,user_no FROM installs WHERE user_no=?", (int(user_no),))
        row = cur.fetchone()
        if row:
            existing_device_id = str(row[0] or "").strip()
            if existing_device_id and existing_device_id != device_id:
                if not force:
                    conn.commit()
                    return {"ok": False, "error": "user_no_already_used", "device_id": existing_device_id}
                conn.execute("DELETE FROM installs WHERE user_no=?", (int(user_no),))

        cur = conn.execute("SELECT user_no FROM installs WHERE device_id=?", (device_id,))
        row = cur.fetchone()
        if row:
            conn.execute("UPDATE installs SET user_no=?, last_seen_at=? WHERE device_id=?", (int(user_no), t, device_id))
        else:
            conn.execute(
                "INSERT INTO installs(device_id,user_no,first_seen_at,last_seen_at,app_version,os) VALUES(?,?,?,?,?,?)",
                (device_id, int(user_no), t, t, None, None),
            )

        cur = conn.execute(
            "SELECT device_id,user_no,first_seen_at,last_seen_at,app_version,os FROM installs WHERE device_id=?",
            (device_id,),
        )
        r = cur.fetchone()
        if not r:
            conn.commit()
            return {"ok": False, "error": "bind_failed"}

        next_no = _get_meta_int(conn, "next_user_no", 101)
        if int(user_no) >= int(next_no):
            _set_meta_int(conn, "next_user_no", int(user_no) + 1)

        conn.commit()
        return {"ok": True, "row": _row_to_dict(r)}


def admin_delete_install(db_path: str, device_id: str | None, user_no: int | None) -> dict:
    device_id = str(device_id or "").strip() or None
    if user_no is not None:
        try:
            user_no = int(user_no)
        except Exception:
            user_no = None

    if not device_id and user_no is None:
        return {"ok": False, "error": "missing_query"}

    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        if device_id:
            cur = conn.execute("DELETE FROM installs WHERE device_id=?", (device_id,))
        else:
            cur = conn.execute("DELETE FROM installs WHERE user_no=?", (int(user_no),))
        deleted = int(cur.rowcount or 0)
        conn.commit()
        return {"ok": True, "deleted": deleted}


def admin_set_next_user_no(db_path: str, next_user_no: int) -> dict:
    try:
        n = int(next_user_no)
    except Exception:
        return {"ok": False, "error": "invalid_next_user_no"}
    if n <= 0:
        return {"ok": False, "error": "invalid_next_user_no"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        _set_meta_int(conn, "next_user_no", n)
        conn.commit()
        return {"ok": True, "next_user_no": n}
