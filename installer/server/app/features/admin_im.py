# -*- coding: utf-8 -*-
"""管理端 IM 业务：房间、成员、消息治理、直播、在线统计。

Phase 9 从 install_server.py 迁出；HTTP 分发仍在 features/admin.py。
"""

from __future__ import annotations

import re
import sqlite3
import time
from datetime import datetime, timedelta, timezone

import features.im
from core.common import _audit_append, _parse_iso, now_iso
from core.tables import ensure_tables
from features.im import (
    _IM_TEACH_ROLE_DEFAULT,
    _IM_TEACH_ROLE_GUARDIAN,
    _IM_TEACH_ROLE_INNER,
    _IM_TEACH_ROLE_LECTURER,
    _im_ensure_profile,
    _im_fetch_messages,
    _im_insert_message,
    _im_norm_time_boundary,
    _im_profile_display_name,
    _im_strip_level_prefix,
    admin_im_set_level,
)


def admin_im_stats(db_path: str) -> dict:
    try:
        now = datetime.now(timezone.utc)
        cut_5m = (now - timedelta(minutes=5)).isoformat()
        cut_1h = (now - timedelta(hours=1)).isoformat()
        cut_24h = (now - timedelta(hours=24)).isoformat()
        cut_7d = (now - timedelta(days=7)).isoformat()

        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)

            cur = conn.execute("SELECT COUNT(*) FROM im_profiles")
            total_profiles = int(cur.fetchone()[0] or 0)
            cur = conn.execute("SELECT MAX(last_seen_at) FROM im_profiles WHERE last_seen_at <> ''")
            last_seen_at = str(cur.fetchone()[0] or "").strip()

            cur = conn.execute("SELECT COUNT(*) FROM im_profiles WHERE last_seen_at >= ?", (cut_5m,))
            online_5m = int(cur.fetchone()[0] or 0)
            cur = conn.execute("SELECT COUNT(*) FROM im_profiles WHERE last_seen_at >= ?", (cut_1h,))
            online_1h = int(cur.fetchone()[0] or 0)
            cur = conn.execute("SELECT COUNT(*) FROM im_profiles WHERE last_seen_at >= ?", (cut_24h,))
            online_24h = int(cur.fetchone()[0] or 0)
            cur = conn.execute("SELECT COUNT(*) FROM im_profiles WHERE last_seen_at >= ?", (cut_7d,))
            online_7d = int(cur.fetchone()[0] or 0)

            cur = conn.execute("SELECT COUNT(*) FROM im_rooms")
            rooms = int(cur.fetchone()[0] or 0)
            cur = conn.execute("SELECT COUNT(*) FROM im_room_members")
            members = int(cur.fetchone()[0] or 0)

            cur = conn.execute("SELECT COUNT(*) FROM im_messages WHERE created_at >= ?", (cut_24h,))
            msg_24h = int(cur.fetchone()[0] or 0)
            cur = conn.execute("SELECT COUNT(*) FROM im_messages WHERE created_at >= ?", (cut_7d,))
            msg_7d = int(cur.fetchone()[0] or 0)
            cur = conn.execute("SELECT COUNT(DISTINCT from_user_no) FROM im_messages WHERE created_at >= ?", (cut_24h,))
            senders_24h = int(cur.fetchone()[0] or 0)

            top_senders: list[dict] = []
            cur = conn.execute(
                """
                SELECT
                    m.from_user_no AS user_no,
                COALESCE(p.nickname,'') AS nickname,
                COUNT(*) AS cnt,
                MAX(m.created_at) AS last_msg_at
            FROM im_messages m
            LEFT JOIN im_profiles p ON p.user_no = m.from_user_no
            WHERE m.created_at >= ?
            GROUP BY m.from_user_no, p.nickname
            ORDER BY cnt DESC, last_msg_at DESC
                LIMIT 10
                """,
                (cut_24h,),
            )
            for r in cur.fetchall() or []:
                top_senders.append(
                    {
                        "user_no": int(r[0] or 0),
                        "nickname": str(r[1] or "").strip(),
                        "count": int(r[2] or 0),
                        "last_msg_at": str(r[3] or "").strip(),
                    }
                )

        return {
            "ok": True,
            "total_profiles": total_profiles,
            "online_5m": online_5m,
            "online_1h": online_1h,
            "online_24h": online_24h,
            "online_7d": online_7d,
            "last_seen_at": last_seen_at,
            "rooms": rooms,
            "members": members,
            "msg_24h": msg_24h,
            "msg_7d": msg_7d,
            "senders_24h": senders_24h,
            "top_senders_24h": top_senders,
        }
    except Exception as e:
        return {"ok": False, "error": str(e)}


def admin_im_online(db_path: str, within_sec: object, limit: object) -> dict:
    try:
        within = int(within_sec) if within_sec is not None else 300
        within = max(10, min(24 * 3600, within))
        lim = int(limit) if limit is not None else 200
        lim = max(1, min(1000, lim))

        now = datetime.now(timezone.utc)
        cut = (now - timedelta(seconds=within)).isoformat()

        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            cur = conn.execute(
                """
                SELECT user_no, nickname, level, level_major, level_layer, last_seen_at
                FROM im_profiles
                WHERE last_seen_at >= ?
                ORDER BY last_seen_at DESC
                LIMIT ?
                """,
                (cut, lim),
            )
            rows = []
            for r in cur.fetchall() or []:
                rows.append(
                    {
                        "user_no": int(r[0] or 0),
                        "nickname": str(r[1] or "").strip(),
                        "level": str(r[2] or "").strip(),
                        "level_major": str(r[3] or "").strip(),
                        "level_layer": int(r[4] or 0),
                        "last_seen_at": str(r[5] or "").strip(),
                    }
                )

        return {"ok": True, "within_sec": within, "rows": rows}
    except Exception as e:
        return {"ok": False, "error": str(e)}


def admin_live_list(db_path: str) -> dict:
    hub = features.im.ws_hub()
    lives: list[dict] = []
    try:
        if hub:
            lives = hub.admin_list_lives()
    except Exception:
        lives = []
    return {"ok": True, "ws_running": bool(hub is not None), "lives": lives}


def admin_live_stop(db_path: str, live_id: str | None, reason: str | None) -> dict:
    lid = str(live_id or "").strip()
    if not lid:
        return {"ok": False, "error": "live_id_required"}
    rs = str(reason or "").strip() or "admin_stop"
    hub = features.im.ws_hub()
    if not hub:
        return {"ok": False, "error": "ws_hub_unavailable"}

    info = None
    try:
        for it in hub.admin_list_lives() or []:
            if str(it.get("live_id") or "").strip() == lid:
                info = it
                break
    except Exception:
        info = None

    rid = str((info or {}).get("room_id") or "").strip()
    tno = (info or {}).get("teacher_user_no")
    ended_at_ms = int(time.time() * 1000)

    im_sent = False
    msg_id = None
    if rid and tno is not None:
        try:
            payload = {"op": "stop", "live_id": lid, "reason": rs, "ended_at_ms": int(ended_at_ms)}
            msg = _im_insert_message(db_path, rid, int(tno), "isa_live", payload)
            if isinstance(msg, dict) and msg.get("id"):
                msg_id = msg.get("id")
                im_sent = True
                try:
                    hub.publish(rid, msg)
                except Exception:
                    pass
        except Exception:
            im_sent = False

    close_res = {}
    try:
        close_res = hub.admin_force_close_live(lid, rs)
    except Exception as e:
        close_res = {"ok": False, "error": str(e)}

    out = {"ok": bool(close_res.get("ok")), "live_id": lid, "reason": rs, "im_stop_sent": bool(im_sent)}
    if msg_id is not None:
        out["im_message_id"] = msg_id
    if rid:
        out["room_id"] = rid
    if tno is not None:
        out["teacher_user_no"] = tno
    if not close_res.get("ok"):
        out["error"] = close_res.get("error") or "close_failed"
    return out


def admin_im_clear_isa_live(db_path: str, room_id: str | None, live_id: str | None, reason: str | None) -> dict:
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "room_id_required"}
    lid = str(live_id or "").strip()
    rs = str(reason or "").strip() or "admin_clear"
    deleted = 0
    bumped = False
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            conn.execute("BEGIN IMMEDIATE;")
            if lid:
                pat1 = '%"live_id": "' + lid.replace("%", "").replace("_", "") + '"%'
                pat2 = '%"id": "' + lid.replace("%", "").replace("_", "") + '"%'
                cur = conn.execute(
                    """
                    DELETE FROM im_messages
                    WHERE room_id=? AND type='isa_live'
                      AND (payload_json LIKE ? OR payload_json LIKE ?)
                    """,
                    (rid, pat1, pat2),
                )
            else:
                cur = conn.execute("DELETE FROM im_messages WHERE room_id=? AND type='isa_live'", (rid,))
            try:
                deleted = int(getattr(cur, "rowcount", 0) or 0)
                if deleted < 0:
                    deleted = 0
            except Exception:
                deleted = 0
            if deleted > 0:
                try:
                    cur2 = conn.execute(
                        "UPDATE im_rooms SET history_ver=COALESCE(history_ver,1)+1, updated_at=? WHERE room_id=?",
                        (now_iso(), rid),
                    )
                    bumped = bool(int(getattr(cur2, "rowcount", 0) or 0) > 0)
                except Exception:
                    bumped = False
            conn.commit()
    except Exception as e:
        return {"ok": False, "error": str(e)}

    now_ms = int(time.time() * 1000)
    hub = features.im.ws_hub()
    try:
        payload = {
            "session_id": "",
            "event": {
                "type": "admin.im.clear_isa_live",
                "payload": {
                    "room_id": rid,
                    "live_id": lid,
                    "clear_at_ms": int(now_ms),
                    "reason": rs,
                },
            },
        }
        msg = _im_insert_message(db_path, rid, 1, "session_event", payload)
        if hub and isinstance(msg, dict) and msg.get("id"):
            try:
                hub.publish(rid, msg, priority=True)
            except Exception:
                pass
    except Exception:
        pass

    return {"ok": True, "room_id": rid, "live_id": lid, "deleted": int(deleted), "history_bumped": bool(bumped)}


def admin_im_find_isa_live_rooms(db_path: str, live_id: str | None, limit: int | None = None) -> dict:
    lid = str(live_id or "").strip()
    if not lid:
        return {"ok": False, "error": "live_id_required"}
    try:
        lim = int(limit or 50)
    except Exception:
        lim = 50
    lim = max(1, min(200, lim))
    pat1 = '%"live_id": "' + lid.replace("%", "").replace("_", "") + '"%'
    pat2 = '%"id": "' + lid.replace("%", "").replace("_", "") + '"%'
    rows: list[dict] = []
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            cur = conn.execute(
                """
                SELECT room_id, COUNT(*) AS cnt, MAX(id) AS last_id, MAX(created_at) AS last_at
                FROM im_messages
                WHERE type='isa_live' AND (payload_json LIKE ? OR payload_json LIKE ?)
                GROUP BY room_id
                ORDER BY last_id DESC
                LIMIT ?
                """,
                (pat1, pat2, int(lim)),
            )
            for r in cur.fetchall() or []:
                rows.append(
                    {
                        "room_id": str(r[0] or "").strip(),
                        "count": int(r[1] or 0),
                        "last_id": int(r[2] or 0) if r[2] is not None else 0,
                        "last_at": str(r[3] or "").strip(),
                    }
                )
    except Exception as e:
        return {"ok": False, "error": str(e)}
    return {"ok": True, "live_id": lid, "rooms": rows}


def admin_im_room_clear_messages(
    db_path: str,
    room_id: str | None,
    types: object = None,
    keep_last: object = None,
    reason: str | None = None,
) -> dict:
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "room_id_required"}
    rs = str(reason or "").strip() or "admin_clear_room"
    try:
        keep_n = int(keep_last) if keep_last is not None and str(keep_last).strip() != "" else 0
    except Exception:
        keep_n = 0
    keep_n = max(0, min(5000, int(keep_n)))
    tps: list[str] = []
    try:
        if isinstance(types, list):
            tps = [str(x or "").strip() for x in types]
        else:
            s = str(types or "").strip()
            if s:
                tps = [x.strip() for x in s.split(",")]
    except Exception:
        tps = []
    tps = [x for x in tps if x]

    deleted = 0
    bumped = False
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            conn.execute("BEGIN IMMEDIATE;")
            if keep_n > 0:
                if tps:
                    ph = ",".join(["?"] * len(tps))
                    cur = conn.execute(
                        f"""
                        DELETE FROM im_messages
                        WHERE room_id=?
                          AND type IN ({ph})
                          AND id NOT IN (
                            SELECT id FROM im_messages
                            WHERE room_id=? AND type IN ({ph})
                            ORDER BY id DESC
                            LIMIT ?
                          )
                        """,
                        tuple([rid] + tps + [rid] + tps + [int(keep_n)]),
                    )
                else:
                    cur = conn.execute(
                        """
                        DELETE FROM im_messages
                        WHERE room_id=?
                          AND id NOT IN (
                            SELECT id FROM im_messages
                            WHERE room_id=?
                            ORDER BY id DESC
                            LIMIT ?
                          )
                        """,
                        (rid, rid, int(keep_n)),
                    )
            else:
                if tps:
                    ph = ",".join(["?"] * len(tps))
                    cur = conn.execute(f"DELETE FROM im_messages WHERE room_id=? AND type IN ({ph})", tuple([rid] + tps))
                else:
                    cur = conn.execute("DELETE FROM im_messages WHERE room_id=?", (rid,))
            try:
                deleted = int(getattr(cur, "rowcount", 0) or 0)
                if deleted < 0:
                    deleted = 0
            except Exception:
                deleted = 0
            if deleted > 0:
                try:
                    cur2 = conn.execute(
                        "UPDATE im_rooms SET history_ver=COALESCE(history_ver,1)+1, updated_at=? WHERE room_id=?",
                        (now_iso(), rid),
                    )
                    bumped = bool(int(getattr(cur2, "rowcount", 0) or 0) > 0)
                except Exception:
                    bumped = False
            conn.commit()
    except Exception as e:
        return {"ok": False, "error": str(e)}

    now_ms = int(time.time() * 1000)
    hub = features.im.ws_hub()
    try:
        payload = {
            "session_id": "",
            "event": {
                "type": "admin.im.clear_room_messages",
                "payload": {
                    "room_id": rid,
                    "types": tps,
                    "keep_last": int(keep_n),
                    "clear_at_ms": int(now_ms),
                    "reason": rs,
                },
            },
        }
        msg = _im_insert_message(db_path, rid, 1, "session_event", payload)
        if hub and isinstance(msg, dict) and msg.get("id"):
            try:
                hub.publish(rid, msg, priority=True)
            except Exception:
                pass
    except Exception:
        pass

    return {"ok": True, "room_id": rid, "types": tps, "keep_last": int(keep_n), "deleted": int(deleted), "history_bumped": bool(bumped)}


def admin_im_room_delete_message(db_path: str, room_id: str | None, msg_id: object, reason: str | None = None) -> dict:
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "room_id_required"}
    try:
        mid = int(msg_id)
    except Exception:
        return {"ok": False, "error": "invalid_msg_id"}
    if mid <= 0:
        return {"ok": False, "error": "invalid_msg_id"}
    rs = str(reason or "").strip() or "admin_delete_message"
    deleted = 0
    bumped = False
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            conn.execute("BEGIN IMMEDIATE;")
            cur = conn.execute("DELETE FROM im_messages WHERE room_id=? AND id=?", (rid, int(mid)))
            try:
                deleted = int(getattr(cur, "rowcount", 0) or 0)
                if deleted < 0:
                    deleted = 0
            except Exception:
                deleted = 0
            if deleted > 0:
                try:
                    cur2 = conn.execute(
                        "UPDATE im_rooms SET history_ver=COALESCE(history_ver,1)+1, updated_at=?, remark=remark WHERE room_id=?",
                        (now_iso(), rid),
                    )
                    bumped = bool(int(getattr(cur2, "rowcount", 0) or 0) > 0)
                except Exception:
                    bumped = False
            conn.commit()
    except Exception as e:
        return {"ok": False, "error": str(e)}
    return {"ok": True, "room_id": rid, "msg_id": int(mid), "deleted": int(deleted), "history_bumped": bool(bumped), "reason": rs}


def admin_im_room_retract_message(db_path: str, room_id: str | None, msg_id: object, reason: str | None = None) -> dict:
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "room_id_required"}
    try:
        mid = int(msg_id)
    except Exception:
        return {"ok": False, "error": "invalid_msg_id"}
    if mid <= 0:
        return {"ok": False, "error": "invalid_msg_id"}
    rs = str(reason or "").strip() or "admin_retract_message"
    t = now_iso()
    saved = False
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            conn.execute("BEGIN IMMEDIATE;")
            conn.execute(
                "INSERT OR REPLACE INTO im_redactions(room_id,msg_id,redacted_at,actor,reason) VALUES(?,?,?,?,?)",
                (rid, int(mid), t, "admin", rs),
            )
            conn.commit()
            saved = True
    except Exception as e:
        return {"ok": False, "error": str(e)}

    now_ms = int(time.time() * 1000)
    hub = features.im.ws_hub()
    msg = None
    try:
        payload = {
            "session_id": "",
            "event": {
                "type": "admin.im.redact_message",
                "payload": {"room_id": rid, "msg_id": int(mid), "redacted_at_ms": int(now_ms), "reason": rs},
            },
        }
        msg = _im_insert_message(db_path, rid, 1, "session_event", payload)
        if hub and isinstance(msg, dict) and msg.get("id"):
            try:
                hub.publish(rid, msg, priority=True)
            except Exception:
                pass
    except Exception:
        msg = None

    out = {"ok": True, "room_id": rid, "msg_id": int(mid), "saved": bool(saved), "reason": rs}
    if isinstance(msg, dict) and msg.get("id") is not None:
        try:
            out["event_id"] = int(msg.get("id") or 0)
        except Exception:
            pass
    return out


def admin_im_room_delete_range(
    db_path: str,
    room_id: str | None,
    start_at: object = None,
    end_at: object = None,
    types: object = None,
    reason: str | None = None,
) -> dict:
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "room_id_required"}
    st = _im_norm_time_boundary(start_at)
    et = _im_norm_time_boundary(end_at)
    if not st and not et:
        return {"ok": False, "error": "missing_time_range"}
    rs = str(reason or "").strip() or "admin_delete_range"
    tps: list[str] = []
    try:
        if isinstance(types, list):
            tps = [str(x or "").strip() for x in types]
        else:
            s = str(types or "").strip()
            if s:
                tps = [x.strip() for x in s.split(",")]
    except Exception:
        tps = []
    tps = [x for x in tps if x]
    where = ["room_id=?"]
    args: list[object] = [rid]
    if st:
        where.append("created_at>=?")
        args.append(st)
    if et:
        where.append("created_at<=?")
        args.append(et)
    if tps:
        ph = ",".join(["?"] * len(tps))
        where.append(f"type IN ({ph})")
        args.extend(tps)
    where_sql = " AND ".join(where)
    deleted = 0
    bumped = False
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            conn.execute("BEGIN IMMEDIATE;")
            cur = conn.execute(f"DELETE FROM im_messages WHERE {where_sql}", tuple(args))
            try:
                deleted = int(getattr(cur, "rowcount", 0) or 0)
                if deleted < 0:
                    deleted = 0
            except Exception:
                deleted = 0
            if deleted > 0:
                try:
                    cur2 = conn.execute(
                        "UPDATE im_rooms SET history_ver=COALESCE(history_ver,1)+1, updated_at=? WHERE room_id=?",
                        (now_iso(), rid),
                    )
                    bumped = bool(int(getattr(cur2, "rowcount", 0) or 0) > 0)
                except Exception:
                    bumped = False
            conn.commit()
    except Exception as e:
        return {"ok": False, "error": str(e)}
    return {
        "ok": True,
        "room_id": rid,
        "start_at": st,
        "end_at": et,
        "types": tps,
        "deleted": int(deleted),
        "history_bumped": bool(bumped),
        "reason": rs,
    }


def admin_im_room_purge_text(
    db_path: str,
    room_id: str | None,
    keywords: object = None,
    dry_run: object = None,
    reason: str | None = None,
) -> dict:
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "room_id_required"}
    ks: list[str] = []
    try:
        if isinstance(keywords, list):
            ks = [str(x or "").strip() for x in keywords]
        else:
            s = str(keywords or "").strip()
            if s:
                ks = [x.strip() for x in re.split(r"[,\n\r\t]+", s) if x.strip()]
    except Exception:
        ks = []
    ks = [k for k in ks if k and len(k) <= 64]
    if not ks:
        return {"ok": False, "error": "missing_keywords"}
    rs = str(reason or "").strip() or "admin_purge_text"
    do_dry = bool(dry_run) if dry_run is not None else False
    pats = []
    for k in ks:
        kk = k.replace("%", "").replace("_", "")
        if kk:
            pats.append("%" + kk + "%")
    if not pats:
        return {"ok": False, "error": "missing_keywords"}
    conds = []
    args: list[object] = [rid]
    for _ in pats:
        conds.append("payload_json LIKE ?")
    where_kw = "(" + " OR ".join(conds) + ")"
    args.extend(pats)
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            cur = conn.execute(
                f"SELECT COUNT(*) FROM im_messages WHERE room_id=? AND type='text' AND {where_kw}",
                tuple(args),
            )
            row = cur.fetchone()
            cnt = int(row[0] or 0) if row and row[0] is not None else 0
            if do_dry or cnt <= 0:
                return {"ok": True, "room_id": rid, "keywords": ks, "matched": int(cnt), "dry_run": True}
            conn.execute("BEGIN IMMEDIATE;")
            cur2 = conn.execute(
                f"DELETE FROM im_messages WHERE room_id=? AND type='text' AND {where_kw}",
                tuple(args),
            )
            try:
                deleted = int(getattr(cur2, "rowcount", 0) or 0)
                if deleted < 0:
                    deleted = 0
            except Exception:
                deleted = 0
            bumped = False
            if deleted > 0:
                try:
                    cur3 = conn.execute(
                        "UPDATE im_rooms SET history_ver=COALESCE(history_ver,1)+1, updated_at=? WHERE room_id=?",
                        (now_iso(), rid),
                    )
                    bumped = bool(int(getattr(cur3, "rowcount", 0) or 0) > 0)
                except Exception:
                    bumped = False
            conn.commit()
            return {
                "ok": True,
                "room_id": rid,
                "keywords": ks,
                "matched": int(cnt),
                "deleted": int(deleted),
                "history_bumped": bool(bumped),
                "dry_run": False,
                "reason": rs,
            }
    except Exception as e:
        return {"ok": False, "error": str(e)}


def admin_im_room_stats(db_path: str, room_id: str | None) -> dict:
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "room_id_required"}
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            cur = conn.execute("SELECT COUNT(*), MAX(id), MAX(created_at) FROM im_messages WHERE room_id=?", (rid,))
            row = cur.fetchone() or (0, None, None)
            total = int(row[0] or 0)
            last_id = int(row[1] or 0) if row[1] is not None else 0
            last_at = str(row[2] or "").strip()
            try:
                curh = conn.execute("SELECT COALESCE(history_ver, 1) FROM im_rooms WHERE room_id=? LIMIT 1", (rid,))
                rowh = curh.fetchone()
                history_ver = int(rowh[0] or 1) if rowh else 1
            except Exception:
                history_ver = 1
            by_type: list[dict] = []
            cur2 = conn.execute(
                "SELECT type, COUNT(*) AS cnt, MAX(id) AS last_id, MAX(created_at) AS last_at FROM im_messages WHERE room_id=? GROUP BY type ORDER BY cnt DESC",
                (rid,),
            )
            for r in cur2.fetchall() or []:
                by_type.append(
                    {
                        "type": str(r[0] or "").strip(),
                        "count": int(r[1] or 0),
                        "last_id": int(r[2] or 0) if r[2] is not None else 0,
                        "last_at": str(r[3] or "").strip(),
                    }
                )
        return {"ok": True, "room_id": rid, "total": total, "last_id": last_id, "last_at": last_at, "history_ver": int(history_ver), "by_type": by_type}
    except Exception as e:
        return {"ok": False, "error": str(e)}


def admin_im_room_messages(db_path: str, room_id: str | None, before_id: object = None, limit: object = None) -> dict:
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "room_id_required"}
    try:
        lim = int(limit or 50)
    except Exception:
        lim = 50
    lim = max(1, min(200, lim))
    try:
        bid = int(before_id or 0)
    except Exception:
        bid = 0
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            if bid <= 0:
                bid = 9007199254740991
            msgs = _im_fetch_messages(conn, rid, after_id=0, before_id=bid, limit=int(lim))
        return {"ok": True, "room_id": rid, "before_id": int(bid), "limit": int(lim), "messages": msgs}
    except Exception as e:
        return {"ok": False, "error": str(e)}

def admin_im_revoke_tokens(db_path: str, token: str | None, user_no: int | None, device_id: str | None) -> dict:
    tok = str(token or "").strip()
    did = str(device_id or "").strip()
    try:
        uno = int(user_no) if user_no is not None else 0
    except Exception:
        uno = 0
    if not tok and not did and uno <= 0:
        return {"ok": False, "error": "missing_revoke_target"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        try:
            conn.execute("BEGIN IMMEDIATE;")
            n = 0
            if tok:
                cur = conn.execute("DELETE FROM im_tokens WHERE token=?", (tok,))
                try:
                    n += int(cur.rowcount or 0)
                except Exception:
                    pass
            if did:
                cur = conn.execute("DELETE FROM im_tokens WHERE device_id=?", (did,))
                try:
                    n += int(cur.rowcount or 0)
                except Exception:
                    pass
            if uno > 0:
                cur = conn.execute("DELETE FROM im_tokens WHERE user_no=?", (int(uno),))
                try:
                    n += int(cur.rowcount or 0)
                except Exception:
                    pass
            conn.commit()
        except Exception as e:
            try:
                conn.commit()
            except Exception:
                pass
            return {"ok": False, "error": str(e)}
    return {"ok": True, "revoked": int(n)}


def admin_member_list(
    db_path: str,
    q: str | None,
    limit: object = 200,
    offset: object = 0,
    room_id: str | None = None,
) -> dict:
    kw = str(q or "").strip()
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
    rid = str(room_id or "group-public").strip() or "group-public"
    like = f"%{kw}%"
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        cur = conn.execute(
            """
            SELECT
                m.user_no,
                COALESCE(i.device_id,'') AS device_id,
                COALESCE(i.first_seen_at,'') AS first_seen_at,
                COALESCE(i.last_seen_at,'') AS last_seen_at,
                COALESCE(i.app_version,'') AS app_version,
                COALESCE(i.os,'') AS os,
                COALESCE(i.remark,'') AS install_remark,
                COALESCE(i.disabled,0) AS install_disabled,
                COALESCE(i.deleted_at,'') AS install_deleted_at,
                COALESCE(u.username,'') AS username,
                COALESCE(p.nickname,'') AS nickname,
                COALESCE(p.level,'') AS level,
                COALESCE(p.level_mode,'') AS level_mode,
                COALESCE(p.level_major,'') AS level_major,
                COALESCE(p.level_layer,1) AS level_layer,
                COALESCE(p.last_seen_at,'') AS im_last_seen_at,
                COALESCE(p.remark,'') AS im_remark,
                COALESCE(p.tags,'') AS im_tags,
                COALESCE(p.muted_until,'') AS muted_until,
                COALESCE(p.banned_until,'') AS banned_until,
                COALESCE(p.teach_role,'') AS teach_role,
                m.role AS room_role,
                COALESCE(m.joined_at,'') AS room_joined_at,
                (SELECT COUNT(*) FROM im_messages mm WHERE mm.from_user_no=m.user_no) AS msg_total,
                COALESCE((SELECT MAX(created_at) FROM im_messages mm WHERE mm.from_user_no=m.user_no),'') AS last_msg_at
            FROM im_room_members m
            LEFT JOIN installs i
              ON i.user_no = m.user_no
             AND i.device_id = (
                SELECT i2.device_id
                FROM installs i2
                WHERE i2.user_no = m.user_no
                ORDER BY i2.last_seen_at DESC, i2.device_id DESC
                LIMIT 1
             )
            LEFT JOIN users u ON u.user_no=m.user_no
            LEFT JOIN im_profiles p ON p.user_no=m.user_no
            WHERE m.room_id=? AND (
                ?='' OR
                COALESCE(i.device_id,'') LIKE ? OR
                CAST(m.user_no AS TEXT) LIKE ? OR
                COALESCE(u.username,'') LIKE ? OR
                COALESCE(p.nickname,'') LIKE ?
            )
            ORDER BY COALESCE(p.last_seen_at, i.last_seen_at) DESC, m.user_no DESC
            LIMIT ? OFFSET ?
            """,
            (rid, kw, like, like, like, like, lim, off),
        )
        rows = cur.fetchall() or []
    out = []
    for r in rows:
        out.append(
            {
                "user_no": int(r[0] or 0),
                "device_id": str(r[1] or "").strip(),
                "first_seen_at": str(r[2] or "").strip(),
                "install_last_seen_at": str(r[3] or "").strip(),
                "app_version": str(r[4] or "").strip(),
                "os": str(r[5] or "").strip(),
                "install_remark": str(r[6] or "").strip(),
                "install_disabled": int(r[7] or 0),
                "install_deleted_at": str(r[8] or "").strip(),
                "username": str(r[9] or "").strip(),
                "nickname": str(r[10] or "").strip(),
                "level": str(r[11] or "").strip(),
                "level_mode": str(r[12] or "").strip(),
                "level_major": str(r[13] or "").strip(),
                "level_layer": int(r[14] or 1),
                "im_last_seen_at": str(r[15] or "").strip(),
                "im_remark": str(r[16] or "").strip(),
                "im_tags": str(r[17] or "").strip(),
                "muted_until": str(r[18] or "").strip(),
                "banned_until": str(r[19] or "").strip(),
                "teach_role": (str(r[20] or "").strip() or _IM_TEACH_ROLE_DEFAULT),
                "room_role": str(r[21] or "").strip(),
                "room_joined_at": str(r[22] or "").strip(),
                "msg_total": int(r[23] or 0),
                "last_msg_at": str(r[24] or "").strip(),
                "room_id": rid,
            }
        )
    return {"ok": True, "rows": out, "limit": lim, "offset": off, "room_id": rid}


def admin_member_update(db_path: str, user_no: object, patch: dict, actor: str | None = None, ip: str | None = None) -> dict:
    try:
        uno = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    if uno <= 0:
        return {"ok": False, "error": "invalid_user_no"}
    if not isinstance(patch, dict):
        patch = {}
    install_patch = patch.get("install") if isinstance(patch.get("install"), dict) else {}
    im_patch = patch.get("im") if isinstance(patch.get("im"), dict) else {}
    t = now_iso()
    actor_s = str(actor or "").strip() or "admin"
    ip_s = str(ip or "").strip() or "-"
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        detail = {"user_no": int(uno), "changes": {}}

        old_install = None
        try:
            cur0 = conn.execute("SELECT remark, disabled, deleted_at FROM installs WHERE user_no=? LIMIT 1", (int(uno),))
            old_install = cur0.fetchone()
        except Exception:
            old_install = None
        old_prof = None
        try:
            cur1 = conn.execute(
                "SELECT nickname, level_mode, level_major, level_layer, remark, tags, muted_until, banned_until, teach_role FROM im_profiles WHERE user_no=? LIMIT 1",
                (int(uno),),
            )
            old_prof = cur1.fetchone()
        except Exception:
            old_prof = None

        if "remark" in install_patch or "disabled" in install_patch or "deleted_at" in install_patch:
            cur = conn.execute("SELECT 1 FROM installs WHERE user_no=? LIMIT 1", (int(uno),))
            if cur.fetchone():
                remark = str(install_patch.get("remark") or "").strip()
                disabled = 1 if int(install_patch.get("disabled") or 0) else 0
                deleted_at = str(install_patch.get("deleted_at") or "").strip()
                conn.execute(
                    "UPDATE installs SET remark=?, disabled=?, deleted_at=? WHERE user_no=?",
                    (remark, int(disabled), deleted_at, int(uno)),
                )
                if old_install:
                    if "remark" in install_patch and str(old_install[0] or "") != remark:
                        detail["changes"]["install.remark"] = {"old": str(old_install[0] or ""), "new": remark}
                    if "disabled" in install_patch and int(old_install[1] or 0) != int(disabled):
                        detail["changes"]["install.disabled"] = {"old": int(old_install[1] or 0), "new": int(disabled)}
                    if "deleted_at" in install_patch and str(old_install[2] or "") != deleted_at:
                        detail["changes"]["install.deleted_at"] = {"old": str(old_install[2] or ""), "new": deleted_at}

        if im_patch:
            prof = _im_ensure_profile(conn, int(uno))
            if isinstance(im_patch.get("nickname"), str):
                nn = _im_strip_level_prefix(str(im_patch.get("nickname") or "").strip())
                nn = (nn or "").replace("\r", " ").replace("\n", " ").strip()
                nn = re.sub(r"\s+", " ", nn).strip()
                if not nn:
                    nn = str(prof.get("nickname") or "").strip()
                if len(nn) > 20:
                    nn = nn[:20].strip()
                cur = conn.execute("SELECT user_no FROM im_profiles WHERE nickname=? LIMIT 1", (nn,))
                row = cur.fetchone()
                if row and int(row[0] or 0) != int(uno):
                    conn.commit()
                    return {"ok": False, "error": "nickname_taken"}
                conn.execute("UPDATE im_profiles SET nickname=?, updated_at=? WHERE user_no=?", (nn, t, int(uno)))
                prof["nickname"] = nn
                if old_prof and str(old_prof[0] or "") != nn:
                    detail["changes"]["im.nickname"] = {"old": str(old_prof[0] or ""), "new": nn}
            if "remark" in im_patch:
                v = str(im_patch.get("remark") or "").strip()
                conn.execute("UPDATE im_profiles SET remark=?, updated_at=? WHERE user_no=?", (v, t, int(uno)))
                if old_prof and str(old_prof[4] or "") != v:
                    detail["changes"]["im.remark"] = {"old": str(old_prof[4] or ""), "new": v}
            if "tags" in im_patch:
                v = str(im_patch.get("tags") or "").strip()
                conn.execute("UPDATE im_profiles SET tags=?, updated_at=? WHERE user_no=?", (v, t, int(uno)))
                if old_prof and str(old_prof[5] or "") != v:
                    detail["changes"]["im.tags"] = {"old": str(old_prof[5] or ""), "new": v}
            if "muted_until" in im_patch:
                v = str(im_patch.get("muted_until") or "").strip()
                conn.execute(
                    "UPDATE im_profiles SET muted_until=?, updated_at=? WHERE user_no=?",
                    (v, t, int(uno)),
                )
                if old_prof and str(old_prof[6] or "") != v:
                    detail["changes"]["im.muted_until"] = {"old": str(old_prof[6] or ""), "new": v}
            if "banned_until" in im_patch:
                v = str(im_patch.get("banned_until") or "").strip()
                conn.execute(
                    "UPDATE im_profiles SET banned_until=?, updated_at=? WHERE user_no=?",
                    (v, t, int(uno)),
                )
                if old_prof and str(old_prof[7] or "") != v:
                    detail["changes"]["im.banned_until"] = {"old": str(old_prof[7] or ""), "new": v}
            if "teach_role" in im_patch:
                v0 = str(im_patch.get("teach_role") or "").strip()
                v = v0 or _IM_TEACH_ROLE_DEFAULT
                if v not in (_IM_TEACH_ROLE_DEFAULT, _IM_TEACH_ROLE_INNER, _IM_TEACH_ROLE_GUARDIAN, _IM_TEACH_ROLE_LECTURER):
                    conn.commit()
                    return {"ok": False, "error": "invalid_teach_role"}
                conn.execute(
                    "UPDATE im_profiles SET teach_role=?, teach_role_set_by=?, teach_role_set_at=?, updated_at=? WHERE user_no=?",
                    (v, actor_s, t, t, int(uno)),
                )
                if old_prof and str(old_prof[8] or "") != v:
                    detail["changes"]["im.teach_role"] = {"old": str(old_prof[8] or ""), "new": v}

            if "level_mode" in im_patch or "level_major" in im_patch or "level_layer" in im_patch:
                mode = str(im_patch.get("level_mode") or "").strip() or None
                major = str(im_patch.get("level_major") or "").strip() or None
                layer = im_patch.get("level_layer")
                if old_prof:
                    if mode is not None and str(old_prof[1] or "") != str(mode or ""):
                        detail["changes"]["im.level_mode"] = {"old": str(old_prof[1] or ""), "new": str(mode or "")}
                    if major is not None and str(old_prof[2] or "") != str(major or ""):
                        detail["changes"]["im.level_major"] = {"old": str(old_prof[2] or ""), "new": str(major or "")}
                    if layer is not None:
                        try:
                            ly = int(layer)
                        except Exception:
                            ly = None
                        if ly is not None and int(old_prof[3] or 0) != int(ly):
                            detail["changes"]["im.level_layer"] = {"old": int(old_prof[3] or 0), "new": int(ly)}
                conn.commit()
                res = admin_im_set_level(db_path, int(uno), major, layer, mode)
                if isinstance(res, dict) and res.get("ok") and isinstance(detail.get("changes"), dict) and detail["changes"]:
                    try:
                        with sqlite3.connect(db_path) as conn2:
                            ensure_tables(conn2)
                            conn2.execute("BEGIN IMMEDIATE;")
                            _audit_append(conn2, actor_s, ip_s, "member.update", detail)
                            conn2.commit()
                    except Exception:
                        pass
                return res

        conn.commit()
        try:
            if isinstance(detail.get("changes"), dict) and detail["changes"]:
                _audit_append(conn, actor_s, ip_s, "member.update", detail)
                conn.commit()
        except Exception:
            try:
                conn.commit()
            except Exception:
                pass
    return {"ok": True}


def admin_im_room_members(db_path: str, room_id: str | None) -> dict:
    rid = str(room_id or "").strip() or "group-public"
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        cur = conn.execute(
            """
            SELECT m.user_no, m.role, m.joined_at,
                   COALESCE(p.nickname,''), COALESCE(p.level,''), COALESCE(p.level_major,''), COALESCE(p.level_layer,1), COALESCE(p.last_seen_at,''),
                   COALESCE(i.device_id,''), COALESCE(i.last_seen_at,'')
            FROM im_room_members m
            LEFT JOIN im_profiles p ON p.user_no = m.user_no
            LEFT JOIN installs i ON i.user_no = m.user_no
            WHERE m.room_id=?
            ORDER BY m.joined_at ASC
            """,
            (rid,),
        )
        rows = cur.fetchall() or []
    members = []
    for r in rows:
        uno = int(r[0] or 0)
        prof = {
            "user_no": uno,
            "nickname": str(r[3] or "").strip(),
            "level": str(r[4] or "").strip(),
            "level_major": str(r[5] or "").strip(),
            "level_layer": int(r[6] or 1),
            "last_seen_at": str(r[7] or "").strip(),
        }
        prof["display_name"] = _im_profile_display_name(prof)
        members.append(
            {
                "user_no": uno,
                "role": str(r[1] or "").strip(),
                "joined_at": str(r[2] or "").strip(),
                "profile": prof,
                "device_id": str(r[8] or "").strip(),
                "install_last_seen_at": str(r[9] or "").strip(),
            }
        )
    return {"ok": True, "room_id": rid, "members": members}


def admin_im_rooms(db_path: str) -> dict:
    return admin_im_rooms_query(db_path, q="", status="", limit="1000", offset="0")


def admin_im_rooms_query(db_path: str, q: str | None, status: str | None, limit: object, offset: object) -> dict:
    kw = str(q or "").strip()
    st = str(status or "").strip()
    try:
        lim = int(limit) if limit is not None else 1000
    except Exception:
        lim = 1000
    try:
        off = int(offset) if offset is not None else 0
    except Exception:
        off = 0
    lim = max(1, min(2000, lim))
    off = max(0, off)

    where = []
    args: list[object] = []
    if kw:
        where.append("(r.room_id LIKE ? OR r.title LIKE ?)")
        args.extend([f"%{kw}%", f"%{kw}%"])
    if st:
        where.append("r.status=?")
        args.append(st)
    where_sql = ("WHERE " + " AND ".join(where)) if where else ""

    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        cur = conn.execute(
            f"""
            SELECT r.room_id, r.kind, r.status, r.title, r.customer_ref, r.owner_user_no, r.remark, r.created_at, r.updated_at, COALESCE(r.history_ver, 1),
                   (SELECT COUNT(*) FROM im_room_members m WHERE m.room_id=r.room_id) AS member_count
            FROM im_rooms r
            {where_sql}
            ORDER BY member_count DESC, r.created_at DESC
            LIMIT ? OFFSET ?
            """,
            (*args, lim, off),
        )
        rows = cur.fetchall() or []
    rooms = []
    for r in rows:
        rooms.append(
            {
                "room_id": str(r[0] or "").strip(),
                "kind": str(r[1] or "").strip(),
                "status": str(r[2] or "").strip(),
                "title": str(r[3] or "").strip(),
                "customer_ref": str(r[4] or "").strip(),
                "owner_user_no": int(r[5] or 0),
                "remark": str(r[6] or "").strip(),
                "created_at": str(r[7] or "").strip(),
                "updated_at": str(r[8] or "").strip(),
                "history_ver": int(r[9] or 1),
                "member_count": int(r[10] or 0),
            }
        )
    return {"ok": True, "rooms": rooms, "limit": lim, "offset": off}

def _valid_room_id(room_id: str) -> bool:
    rid = str(room_id or "").strip()
    if not rid or len(rid) > 64:
        return False
    return re.fullmatch(r"[A-Za-z0-9._:-]+", rid) is not None

def admin_im_rooms_create(db_path: str, rooms: list, actor: str, ip: str) -> dict:
    if not isinstance(rooms, list) or not rooms:
        return {"ok": False, "error": "empty_rooms"}
    if len(rooms) > 2000:
        return {"ok": False, "error": "too_many"}
    t = now_iso()
    added = 0
    skipped = 0
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        for r in rooms:
            if not isinstance(r, dict):
                skipped += 1
                continue
            rid = str(r.get("room_id") or "").strip()
            if not _valid_room_id(rid):
                conn.rollback()
                return {"ok": False, "error": "invalid_room_id", "room_id": rid}
            kind = str(r.get("kind") or "group").strip() or "group"
            status = str(r.get("status") or "active").strip() or "active"
            title = str(r.get("title") or "").strip()
            if len(title) > 200:
                conn.rollback()
                return {"ok": False, "error": "title_too_long", "room_id": rid}
            cur = conn.execute("SELECT 1 FROM im_rooms WHERE room_id=? LIMIT 1", (rid,))
            if cur.fetchone():
                skipped += 1
                continue
            conn.execute(
                """
                INSERT INTO im_rooms(room_id, kind, status, title, customer_ref, owner_user_no, remark, created_at, updated_at)
                VALUES(?,?,?,?,?,?,?,?,?)
                """,
                (
                    rid,
                    kind,
                    status,
                    title or rid,
                    str(r.get("customer_ref") or "").strip(),
                    int(r.get("owner_user_no") or 0),
                    str(r.get("remark") or "").strip(),
                    t,
                    t,
                ),
            )
            added += 1
        _audit_append(conn, actor, ip, "im.rooms.create", {"added": added, "skipped": skipped, "count": len(rooms)})
        conn.commit()
    return {"ok": True, "added": added, "skipped": skipped}


def admin_im_rooms_update(db_path: str, room_id: str, patch: dict, actor: str, ip: str) -> dict:
    rid = str(room_id or "").strip()
    if not _valid_room_id(rid):
        return {"ok": False, "error": "invalid_room_id"}
    if not isinstance(patch, dict) or not patch:
        return {"ok": False, "error": "empty_patch"}
    allowed = {"kind", "status", "title", "customer_ref", "owner_user_no", "remark"}
    p = {k: patch.get(k) for k in patch.keys() if k in allowed}
    if not p:
        return {"ok": False, "error": "no_allowed_fields"}
    if "title" in p and len(str(p.get("title") or "").strip()) > 200:
        return {"ok": False, "error": "title_too_long"}
    if "customer_ref" in p and len(str(p.get("customer_ref") or "").strip()) > 200:
        return {"ok": False, "error": "customer_ref_too_long"}
    if "remark" in p and len(str(p.get("remark") or "")) > 1000:
        return {"ok": False, "error": "remark_too_long"}

    t = now_iso()
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT 1 FROM im_rooms WHERE room_id=? LIMIT 1", (rid,))
        if not cur.fetchone():
            conn.rollback()
            return {"ok": False, "error": "not_found"}
        sets = []
        args: list[object] = []
        for k, v in p.items():
            sets.append(f"{k}=?")
            if k == "owner_user_no":
                try:
                    args.append(int(v or 0))
                except Exception:
                    args.append(0)
            else:
                args.append(str(v or "").strip())
        sets.append("updated_at=?")
        args.append(t)
        args.append(rid)
        conn.execute(f"UPDATE im_rooms SET {', '.join(sets)} WHERE room_id=?", tuple(args))
        _audit_append(conn, actor, ip, "im.rooms.update", {"room_id": rid, "patch": p})
        conn.commit()
    return {"ok": True}


def admin_im_rooms_delete(db_path: str, room_id: str, actor: str, ip: str) -> dict:
    rid = str(room_id or "").strip()
    if not _valid_room_id(rid):
        return {"ok": False, "error": "invalid_room_id"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT 1 FROM im_rooms WHERE room_id=? LIMIT 1", (rid,))
        if not cur.fetchone():
            conn.rollback()
            return {"ok": False, "error": "not_found"}
        conn.execute("DELETE FROM im_room_members WHERE room_id=?", (rid,))
        conn.execute("DELETE FROM im_rooms WHERE room_id=?", (rid,))
        _audit_append(conn, actor, ip, "im.rooms.delete", {"room_id": rid})
        conn.commit()
    return {"ok": True}


def admin_im_room_remove_member(db_path: str, room_id: str | None, user_no: object) -> dict:
    rid = str(room_id or "").strip() or "group-public"
    try:
        uno = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    if uno <= 0:
        return {"ok": False, "error": "invalid_user_no"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute("DELETE FROM im_room_members WHERE room_id=? AND user_no=?", (rid, int(uno)))
        conn.commit()
    return {"ok": True}


def admin_im_room_add_member(db_path: str, room_id: str | None, user_no: object, role: str | None = None) -> dict:
    rid = str(room_id or "").strip() or "group-public"
    try:
        uno = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    if uno <= 0:
        return {"ok": False, "error": "invalid_user_no"}
    rr = str(role or "").strip() or "member"
    if rr not in ("member", "owner", "admin"):
        rr = "member"
    t = now_iso()
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute("INSERT OR IGNORE INTO im_rooms(room_id, kind, title, created_at) VALUES(?,?,?,?)", (rid, "group", rid, t))
        conn.execute(
            "INSERT OR IGNORE INTO im_room_members(room_id, user_no, role, joined_at) VALUES(?,?,?,?)",
            (rid, int(uno), rr, t),
        )
        _im_ensure_profile(conn, int(uno))
        conn.commit()
    return {"ok": True}


def admin_im_room_prune(
    db_path: str,
    room_id: str | None,
    inactive_days: object,
    keep_msg_days: object,
    dry_run: object,
    actor: str | None = None,
    ip: str | None = None,
) -> dict:
    rid = str(room_id or "").strip() or "group-public"
    try:
        cut_days = int(inactive_days) if inactive_days is not None else 14
    except Exception:
        cut_days = 14
    try:
        keep_days = int(keep_msg_days) if keep_msg_days is not None else 7
    except Exception:
        keep_days = 7
    do_dry = bool(dry_run) if dry_run is not None else True
    cut = datetime.now(timezone.utc) - timedelta(days=max(1, min(3650, cut_days)))
    keep_cut = datetime.now(timezone.utc) - timedelta(days=max(1, min(3650, keep_days)))

    def _parse_dt(s: str):
        dt = _parse_iso(str(s or "").strip())
        if not dt:
            return None
        try:
            if dt.tzinfo is None:
                dt = dt.replace(tzinfo=timezone.utc)
        except Exception:
            return None
        try:
            return dt.astimezone(timezone.utc)
        except Exception:
            return None

    removed = []
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.row_factory = sqlite3.Row
        rows = conn.execute(
            """
            SELECT m.user_no, COALESCE(p.nickname,'') AS nickname, COALESCE(p.last_seen_at,'') AS p_last,
                   COALESCE(i.device_id,'') AS device_id, COALESCE(i.last_seen_at,'') AS i_last
            FROM im_room_members m
            LEFT JOIN im_profiles p ON p.user_no=m.user_no
            LEFT JOIN installs i ON i.user_no=m.user_no
            WHERE m.room_id=?
            ORDER BY m.joined_at ASC
            """,
            (rid,),
        ).fetchall()
        user_nos = []
        for r in rows:
            try:
                uno = int(r["user_no"] or 0)
            except Exception:
                uno = 0
            if uno > 0:
                user_nos.append(uno)

        last_msg_map: dict[int, datetime] = {}
        if user_nos:
            chunk = 900
            for i0 in range(0, len(user_nos), chunk):
                batch = user_nos[i0 : i0 + chunk]
                qs = ",".join(["?"] * len(batch))
                for from_user_no, last_at in conn.execute(
                    f"SELECT from_user_no, MAX(created_at) FROM im_messages WHERE from_user_no IN ({qs}) GROUP BY from_user_no",
                    batch,
                ).fetchall():
                    try:
                        uu = int(from_user_no or 0)
                    except Exception:
                        uu = 0
                    dt = _parse_dt(str(last_at or ""))
                    if uu > 0 and dt:
                        last_msg_map[uu] = dt

        cand = []
        for r in rows:
            uno = int(r["user_no"] or 0)
            p_last = _parse_dt(r["p_last"])
            i_last = _parse_dt(r["i_last"])
            last = max([x for x in (p_last, i_last) if x is not None], default=None)
            msg_last = last_msg_map.get(uno)
            if msg_last and msg_last >= keep_cut:
                continue
            if last is None or last < cut:
                cand.append(
                    {
                        "user_no": uno,
                        "nickname": str(r["nickname"] or "").strip(),
                        "device_id": str(r["device_id"] or "").strip(),
                        "last_seen_at": last.isoformat() if last else "",
                        "last_msg_at": msg_last.isoformat() if msg_last else "",
                    }
                )

        if not do_dry and cand:
            conn.execute("BEGIN IMMEDIATE;")
            for it in cand:
                conn.execute("DELETE FROM im_room_members WHERE room_id=? AND user_no=?", (rid, int(it["user_no"])))
            conn.execute(
                "DELETE FROM im_tokens WHERE user_no IN (%s)" % ",".join(["?"] * len(cand)),
                [int(it["user_no"]) for it in cand],
            )
            conn.commit()
            removed = cand
        else:
            removed = cand

        after = int(conn.execute("SELECT COUNT(*) FROM im_room_members WHERE room_id=?", (rid,)).fetchone()[0] or 0)
        try:
            _audit_append(
                conn,
                str(actor or "").strip() or "admin",
                str(ip or "").strip() or "-",
                "im.room.prune",
                {
                    "room_id": rid,
                    "inactive_days": int(cut_days),
                    "keep_msg_days": int(keep_days),
                    "dry_run": bool(do_dry),
                    "candidate_count": int(len(removed)),
                    "members_after": int(after),
                },
            )
            conn.commit()
        except Exception:
            try:
                conn.commit()
            except Exception:
                pass

    return {
        "ok": True,
        "room_id": rid,
        "inactive_days": int(cut_days),
        "keep_msg_days": int(keep_days),
        "dry_run": bool(do_dry),
        "candidates": removed[:200],
        "candidate_count": int(len(removed)),
        "members_after": int(after),
    }
