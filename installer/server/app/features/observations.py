# -*- coding: utf-8 -*-
"""课堂观察（P1）：点名后的表扬 / 待改进 / 违纪记录。

- POST /nova/observations          任课老师批量上传（客户端 UUID 幂等，≤200 条/次）
- GET  /nova/observations/summary  按班级 + 时间窗聚合到学生（同单位老师可读）

设计见 docs/classroom-observation.zh-CN.md：
一条记录只说一件事，不做状态机；家长端（family）与周月报在 P2 接入。
"""

from __future__ import annotations

import sqlite3
import traceback

from core.auth import _campus_guard, _campus_license_info
from core.common import now_iso
from core.routes import route
from core.runtime import host

OBS_KINDS = {"praise", "improve", "violation"}
OBS_MAX_ITEMS = 200
OBS_MAX_NOTE = 100

OBS_SELECT = (
    "obs_id, org_code, class_id, class_name, student_no, student_name, kind, tag, note, "
    "subject, teacher_user_no, teacher_name, lesson_id, at, created_at"
)


def _ensure_tables(conn) -> None:
    host("ensure_tables")(conn)


def _get_token(h, q, payload=None) -> str:
    return h._bearer_token(q) or str((payload or {}).get("token") or "").strip()


def _obs_text(value: object, limit: int) -> str:
    return str(value or "").strip()[:limit]


def nova_observations_upload(db_path: str, token: object, items: object) -> dict:
    """批量写入课堂观察；同一个 id 重传不会重复计数。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        lic = _campus_license_info(conn, int(user_no))
        org_code = str(lic.get("org_code") or "").strip()
        teacher_name = ""
        try:
            row = conn.execute(
                "SELECT COALESCE(NULLIF(real_name,''), username, '') FROM users WHERE user_no=?",
                (int(user_no),),
            ).fetchone()
            teacher_name = str((row or [""])[0] or "").strip()[:20]
        except Exception:
            teacher_name = ""

        if not isinstance(items, list):
            return {"ok": False, "error": "invalid_items"}
        if len(items) > OBS_MAX_ITEMS:
            return {"ok": False, "error": "too_many", "max": OBS_MAX_ITEMS}

        saved = 0
        skipped = 0
        conn.execute("BEGIN IMMEDIATE;")
        for raw in items:
            if not isinstance(raw, dict):
                skipped += 1
                continue
            obs_id = _obs_text(raw.get("id"), 40)
            kind = _obs_text(raw.get("kind"), 20).lower()
            if not obs_id or kind not in OBS_KINDS:
                skipped += 1
                continue
            cur = conn.execute("SELECT 1 FROM nova_classroom_observations WHERE obs_id=?", (obs_id,))
            if cur.fetchone():
                skipped += 1
                continue
            conn.execute(
                "INSERT INTO nova_classroom_observations (" + OBS_SELECT + ") "
                "VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                (
                    obs_id,
                    org_code,
                    _obs_text(raw.get("class_id"), 40),
                    _obs_text(raw.get("class_name"), 40),
                    _obs_text(raw.get("student_no"), 40),
                    _obs_text(raw.get("student_name"), 40),
                    kind,
                    _obs_text(raw.get("tag"), 20),
                    _obs_text(raw.get("note"), OBS_MAX_NOTE),
                    _obs_text(raw.get("subject"), 20),
                    int(user_no),
                    teacher_name,
                    _obs_text(raw.get("lesson_id"), 40),
                    _obs_text(raw.get("at"), 40) or now_iso(),
                    now_iso(),
                ),
            )
            saved += 1
        conn.commit()
        return {"ok": True, "saved": saved, "skipped": skipped}
    except Exception as exc:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(exc)[:200]}
    finally:
        conn.close()


def nova_observations_summary(db_path: str, token: object, class_id: object = "",
                              date_from: object = "", date_to: object = "") -> dict:
    """按学生聚合某班一段时间内的表扬 / 待改进 / 违纪次数。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        lic = _campus_license_info(conn, int(user_no))
        org_code = str(lic.get("org_code") or "").strip()

        cid = _obs_text(class_id, 40)
        dfrom = _obs_text(date_from, 40) or "0000"
        dto = _obs_text(date_to, 40) or "9999"

        sql = (
            "SELECT student_no, student_name, kind, COUNT(*) FROM nova_classroom_observations "
            "WHERE org_code=? AND at>=? AND at<=?"
        )
        args: list[object] = [org_code, dfrom, dto]
        if cid:
            sql += " AND class_id=?"
            args.append(cid)
        sql += " GROUP BY student_no, student_name, kind"

        students: dict[str, dict] = {}
        for no, name, kind, count in conn.execute(sql, tuple(args)):
            key = str(no or name or "")
            if not key:
                continue
            row = students.setdefault(key, {
                "student_no": str(no or ""),
                "student_name": str(name or ""),
                "praise": 0, "improve": 0, "violation": 0,
            })
            col = "praise" if kind == "praise" else ("improve" if kind == "improve" else "violation")
            row[col] += int(count)

        return {
            "ok": True,
            "class_id": cid,
            "date_from": dfrom,
            "date_to": dto,
            "students": sorted(students.values(),
                               key=lambda r: (-r["violation"], -r["praise"], r["student_name"])),
        }
    except Exception as exc:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(exc)[:200]}
    finally:
        conn.close()


@route("POST", "/nova/observations")
def handle_nova_observations_upload(h, q, payload=None):
    h._send_result(nova_observations_upload(
        h.server.db_path, _get_token(h, q, payload), (payload or {}).get("items"),
    ))


@route("GET", "/nova/observations/summary")
def handle_nova_observations_summary(h, q, payload=None):
    h._send_result(nova_observations_summary(
        h.server.db_path, _get_token(h, q),
        (q.get("class_id") or [""])[0],
        (q.get("from") or [""])[0],
        (q.get("to") or [""])[0],
    ))
