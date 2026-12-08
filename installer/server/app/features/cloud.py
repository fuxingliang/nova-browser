# -*- coding: utf-8 -*-
"""校园版 · 云端收藏同步（cloud_sync 功能位）。

Phase 5 从 install_server.py 迁出：
- GET  /cloud/backup   取回本账号云端收藏
- POST /cloud/backup   整体覆盖上传
"""

from __future__ import annotations

import sqlite3
import traceback

from core.auth import _campus_guard
from core.common import _audit_append, now_iso
from core.routes import route
from core.runtime import host

_CLOUD_BACKUP_MAX = 20 * 1024 * 1024          # 单份云备份上限 20MB


def _ensure_tables(conn) -> None:
    host("ensure_tables")(conn)


def cloud_backup_get(db_path: str, token: object) -> dict:
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), "cloud_sync")
        if err:
            return err
        cur = conn.execute("SELECT payload, updated_at FROM cloud_backups WHERE user_no=?", (int(user_no),))
        row = cur.fetchone()
        if not row:
            return {"ok": True, "payload": "", "updated_at": "", "empty": True}
        return {"ok": True, "payload": str(row[0] or ""), "updated_at": str(row[1] or ""), "empty": False}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def cloud_backup_put(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    p = str(payload if payload is not None else "")
    if len(p.encode("utf-8")) > _CLOUD_BACKUP_MAX:
        return {"ok": False, "error": "payload_too_large"}
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), "cloud_sync")
        if err:
            return err
        t = now_iso()
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute(
            "INSERT OR REPLACE INTO cloud_backups(user_no, payload, updated_at) VALUES(?,?,?)",
            (int(user_no), p, t),
        )
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "cloud_backup_put", {"bytes": len(p.encode("utf-8"))})
        conn.commit()
        return {"ok": True, "updated_at": t, "bytes": len(p.encode("utf-8"))}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


@route("GET", "/cloud/backup")
def handle_cloud_backup_get(h, q, payload=None):
    h._send_result(cloud_backup_get(h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0]))


@route("POST", "/cloud/backup")
def handle_cloud_backup_put(h, q, payload=None):
    h._send_result(cloud_backup_put(
        h.server.db_path,
        h._bearer_token(q) or str((payload or {}).get("token") or "").strip(),
        (payload or {}).get("payload"),
        str(h.client_address[0] or ""),
    ))
