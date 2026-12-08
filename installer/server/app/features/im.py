# -*- coding: utf-8 -*-
"""IM HTTP 与 WebSocket 分发（Phase 6 从 install_server.py 迁出）。

- HTTP 路由：/im/*、/friend/*、/group/*（handle_im_get / handle_im_post）
- WebSocket 网关：_ImWsHub、start_im_ws
- 业务函数：im_* / friend_* / group_*

少量仍留在主入口的共享函数（如 ensure_tables）通过 core.runtime.host_namespace()
在 attach() 时一次性注入，避免反向 import 产生两份模块实例。
"""

from __future__ import annotations

import asyncio
import concurrent.futures
import json
import os
import re
import sqlite3
import threading
import time
import uuid
from datetime import datetime, timedelta, timezone
from typing import Any
from urllib.parse import parse_qs, urlparse

from core.common import _iso_to_ts, _parse_iso, now_iso
from core.db import _DbOpenError
from core.runtime import host_namespace

try:
    import websockets
except Exception:
    websockets = None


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


__all__ = ['_im_strip_level_prefix', '_IM_CULTIVATION_MAJORS', '_im_parse_level_text', '_im_level_text', '_im_compute_auto_level', '_im_materialize_profile_level', '_im_sanitize_nickname_base', '_im_default_profile', '_im_ensure_profile', '_im_touch_last_seen', '_im_profile_display_name', '_IM_TEACH_ROLE_DEFAULT', '_IM_TEACH_ROLE_INNER', '_IM_TEACH_ROLE_GUARDIAN', '_IM_TEACH_ROLE_LECTURER', '_IM_SESSION_EVENT_TEACH_ROLES', '_IM_CREATE_ROOM_TEACH_ROLES', '_IM_PUBLIC_ROOM_PREFIX', '_IM_PUBLIC_ROOM_MEMBER_LIMIT', '_IM_INNER_ROOM_MEMBER_LIMIT', '_IM_INNER_ROOM_QUOTA', '_im_can_send_session_event', '_ImWsHub', '_IM_WS_HUB', '_IM_WS_PORT', 'start_im_ws', '_im_normalize_session_event', '_im_insert_message', '_im_norm_time_boundary', '_IM_ROOM_WAITS', '_IM_ROOM_WAITS_G', '_im_room_cond', '_im_token_user_no', 'im_logout', '_im_public_room_title', '_im_pick_or_create_public_room', 'im_handshake', 'im_list_rooms', 'im_rooms_heads', '_REDIS_CLIENT', 'get_redis', '_im_pick_unique_group_title', 'im_create_room', 'im_room_dissolve', '_ES_CLIENT', 'get_es', '_im_ensure_es_indices', 'im_set_remark', 'im_global_search', '_im_es_index_room', '_im_es_index_member', 'im_join_room', 'im_room_invite', 'im_room_create', 'im_room_members', 'im_open_dm', 'im_get_profile', 'im_presence_beat', 'im_set_profile', 'im_pledge_accept', '_im_fetch_messages', 'admin_im_set_level', 'im_get_messages', 'im_longpoll', 'friend_request', 'friend_accept', 'friend_deny', 'friend_list', 'friend_remove', 'group_kick', 'group_mute', 'im_send', 'im_retract_message']


def _im_strip_level_prefix(nickname: str) -> str:
    t = str(nickname or "").strip()
    if not t:
        return ""
    t = re.sub(r"^(?:v\d+|vip\d+|svip\d+)\s+", "", t, flags=re.IGNORECASE).strip()
    for major in _IM_CULTIVATION_MAJORS:
        if t.startswith(major):
            rest = t[len(major) :]
            rest = re.sub(r"^\s*\d{1,2}\s*层?\s*", "", rest).strip()
            return rest
    return t


_IM_CULTIVATION_MAJORS = (
    "炼气期",
    "筑基期",
    "结丹期",
    "金丹期",
    "元婴期",
    "化神期",
    "大乘期",
    "天仙",
    "金仙",
    "大罗金仙",
    "准圣",
    "圣人",
)


def _im_parse_level_text(level_text: str) -> tuple[str, int] | None:
    t = str(level_text or "").strip()
    if not t:
        return None
    for major in _IM_CULTIVATION_MAJORS:
        if t.startswith(major):
            rest = t[len(major) :].strip()
            m = re.match(r"^(\d{1,2})\s*层?$", rest)
            if not m:
                return (major, 1)
            try:
                layer = int(m.group(1))
            except Exception:
                layer = 1
            layer = max(1, min(12, layer))
            return (major, layer)
    return None


def _im_level_text(major: str, layer: int) -> str:
    mj = str(major or "").strip() or "炼气期"
    ly = max(1, min(12, int(layer)))
    return f"{mj}{ly}层"


def _im_compute_auto_level(conn: sqlite3.Connection, user_no: int) -> tuple[str, int, str]:
    no = int(user_no)
    major = "炼气期"
    layer = 1
    try:
        cur = conn.execute("SELECT first_seen_at FROM installs WHERE user_no=? LIMIT 1", (no,))
        row = cur.fetchone()
        first_seen_at = str(row[0] or "").strip() if row else ""
        dt = _parse_iso(first_seen_at) if first_seen_at else None
        if dt:
            now = datetime.now(timezone.utc)
            if dt.tzinfo is None:
                dt = dt.replace(tzinfo=timezone.utc)
            days = max(0.0, (now - dt).total_seconds() / 86400.0)
            weeks = int(days // 7.0)
            layer = max(1, min(12, 1 + weeks))
    except Exception:
        layer = 1
    return major, layer, _im_level_text(major, layer)


def _im_materialize_profile_level(conn: sqlite3.Connection, user_no: int, p: dict) -> dict:
    no = int(user_no)
    mode = str(p.get("level_mode") or "").strip() or "auto"
    major = str(p.get("level_major") or "").strip()
    try:
        layer = int(p.get("level_layer") or 1)
    except Exception:
        layer = 1
    layer = max(1, min(12, layer))
    level_text = str(p.get("level") or "").strip()
    if mode != "admin":
        major2, layer2, level2 = _im_compute_auto_level(conn, no)
        need = (major != major2) or (int(layer) != int(layer2)) or (level_text != level2) or (mode != "auto")
        if need:
            t = now_iso()
            try:
                conn.execute(
                    "UPDATE im_profiles SET level=?, level_mode=?, level_major=?, level_layer=?, updated_at=? WHERE user_no=?",
                    (level2, "auto", major2, int(layer2), t, no),
                )
            except Exception:
                pass
        major, layer, level_text = major2, int(layer2), level2
        mode = "auto"
    else:
        parsed = _im_parse_level_text(level_text)
        if parsed:
            major, layer = parsed[0], parsed[1]
            level_text = _im_level_text(major, layer)
        else:
            if not major:
                major = "炼气期"
            level_text = _im_level_text(major, layer)
    p2 = dict(p)
    p2["level_mode"] = mode
    p2["level_major"] = major
    p2["level_layer"] = int(layer)
    p2["level"] = level_text
    return p2


def _im_sanitize_nickname_base(nickname: str, user_no: int) -> str:
    t = _im_strip_level_prefix(nickname)
    t = re.sub(r"\s+", " ", t).strip()
    if not t:
        t = "专家" + str(int(user_no))
    if len(t) > 20:
        t = t[:20].strip()
    return t or ("专家" + str(int(user_no)))


def _im_default_profile(user_no: int) -> dict:
    no = int(user_no)
    major = "炼气期"
    layer = 1
    return {
        "user_no": no,
        "nickname": "专家" + str(no),
        "level": _im_level_text(major, layer),
        "level_mode": "auto",
        "level_major": major,
        "level_layer": int(layer),
        "teach_role": _IM_TEACH_ROLE_DEFAULT,
        "pledge_ver": "",
        "pledge_accepted_at": "",
        "chat_last_at": "",
    }


def _im_ensure_profile(conn: sqlite3.Connection, user_no: int) -> dict:
    no = int(user_no)
    cur = conn.execute(
        "SELECT nickname, level, level_mode, level_major, level_layer, last_seen_at, teach_role FROM im_profiles WHERE user_no=? LIMIT 1",
        (no,),
    )
    row = cur.fetchone()
    if row:
        nickname = str(row[0] or "").strip()
        level = str(row[1] or "").strip()
        level_mode = str(row[2] or "").strip() or "auto"
        level_major = str(row[3] or "").strip()
        try:
            level_layer = int(row[4] or 1)
        except Exception:
            level_layer = 1
        last_seen_at = str(row[5] or "").strip()
        teach_role = str(row[6] or "").strip() or "外门弟子"
        if nickname:
            p0 = {
                "user_no": no,
                "nickname": nickname,
                "level": level,
                "level_mode": level_mode,
                "level_major": level_major,
                "level_layer": int(level_layer),
                "last_seen_at": last_seen_at,
                "teach_role": teach_role,
            }
            return _im_materialize_profile_level(conn, no, p0)
    p = _im_default_profile(no)
    t = now_iso()
    muted_until = ""
    try:
        if str(p.get("teach_role") or "").strip() == _IM_TEACH_ROLE_DEFAULT:
            muted_until = (datetime.now(timezone.utc) + timedelta(minutes=5)).isoformat()
    except Exception:
        muted_until = ""
    try:
        conn.execute(
            "INSERT OR IGNORE INTO im_profiles(user_no, nickname, level, level_mode, level_major, level_layer, level_set_by, level_set_at, last_seen_at, muted_until, banned_until, teach_role, pledge_ver, pledge_accepted_at, chat_last_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
            (
                no,
                p["nickname"],
                p["level"],
                str(p.get("level_mode") or "auto"),
                str(p.get("level_major") or ""),
                int(p.get("level_layer") or 1),
                "",
                "",
                t,
                muted_until,
                "",
                str(p.get("teach_role") or _IM_TEACH_ROLE_DEFAULT),
                "",
                "",
                "",
                t,
            ),
        )
    except Exception:
        try:
            conn.execute(
                "INSERT OR IGNORE INTO im_profiles(user_no, nickname, level, updated_at) VALUES(?,?,?,?)",
                (no, p["nickname"], p["level"], t),
            )
        except Exception:
            pass
    cur2 = conn.execute(
        "SELECT nickname, level, level_mode, level_major, level_layer, last_seen_at, teach_role FROM im_profiles WHERE user_no=? LIMIT 1",
        (no,),
    )
    row2 = cur2.fetchone()
    if row2:
        p2 = {
            "user_no": no,
            "nickname": str(row2[0] or "").strip(),
            "level": str(row2[1] or "").strip(),
            "level_mode": str(row2[2] or "").strip() or "auto",
            "level_major": str(row2[3] or "").strip(),
            "level_layer": int(row2[4] or 1),
            "last_seen_at": str(row2[5] or "").strip(),
            "teach_role": str(row2[6] or "").strip() or "外门弟子",
        }
        return _im_materialize_profile_level(conn, no, p2)
    return _im_materialize_profile_level(conn, no, p)


def _im_touch_last_seen(conn: sqlite3.Connection, user_no: int) -> str:
    t = now_iso()
    try:
        conn.execute("UPDATE im_profiles SET last_seen_at=? WHERE user_no=?", (t, int(user_no)))
    except Exception:
        pass
    return t


def _im_profile_display_name(p: dict) -> str:
    if not isinstance(p, dict):
        return ""
    level = str(p.get("level") or "").strip()
    nickname = str(p.get("nickname") or "").strip()
    if not nickname:
        return level
    if not level:
        return nickname
    return nickname + " " + level


_IM_TEACH_ROLE_DEFAULT = "外门弟子"
_IM_TEACH_ROLE_INNER = "内门弟子"
_IM_TEACH_ROLE_GUARDIAN = "护法"
_IM_TEACH_ROLE_LECTURER = "传功长老"
_IM_SESSION_EVENT_TEACH_ROLES = {_IM_TEACH_ROLE_GUARDIAN, _IM_TEACH_ROLE_LECTURER}
_IM_CREATE_ROOM_TEACH_ROLES = {_IM_TEACH_ROLE_INNER, _IM_TEACH_ROLE_GUARDIAN, _IM_TEACH_ROLE_LECTURER}
_IM_PUBLIC_ROOM_PREFIX = "group-public"
_IM_PUBLIC_ROOM_MEMBER_LIMIT = 500
_IM_INNER_ROOM_MEMBER_LIMIT = 10
_IM_INNER_ROOM_QUOTA = 5


def _im_can_send_session_event(conn: sqlite3.Connection, room_id: str, user_no: int) -> bool:
    try:
        cur = conn.execute("SELECT COALESCE(teach_role,'') FROM im_profiles WHERE user_no=? LIMIT 1", (int(user_no),))
        row = cur.fetchone()
        teach_role = str(row[0] or "").strip() if row else ""
    except Exception:
        teach_role = ""
    if (teach_role or _IM_TEACH_ROLE_DEFAULT) in _IM_SESSION_EVENT_TEACH_ROLES:
        return True
    try:
        cur = conn.execute("SELECT role FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1", (str(room_id), int(user_no)))
        row = cur.fetchone()
        room_role = str(row[0] or "").strip() if row else ""
    except Exception:
        room_role = ""
    return room_role in ("owner", "admin")


class _ImWsHub:
    def __init__(self, db_path: str, host: str, port: int):
        self.db_path = str(db_path)
        self.host = str(host or "").strip() or "0.0.0.0"
        self.port = int(port)
        self._loop: asyncio.AbstractEventLoop | None = None
        self._thread: threading.Thread | None = None
        self._ready = threading.Event()
        self._rooms: dict[str, set] = {}
        self._lives: dict[str, dict] = {}
        self._server = None
        self._live_gc_started = False

    def start(self) -> bool:
        if not websockets or self.port <= 0:
            return False
        if self._thread and self._thread.is_alive():
            return True
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()
        self._ready.wait(timeout=3.0)
        return bool(self._ready.is_set())

    def publish(self, room_id: str, message: dict, priority: bool = False):
        loop = self._loop
        if not loop:
            return
        rid = str(room_id or "").strip()
        if not rid or not isinstance(message, dict):
            return
        
        # Task 2: High priority for @ mentions or session events
        if not priority:
            if message.get("type") in ("session_event"):
                priority = True
            elif message.get("type") == "text":
                p = message.get("payload") or {}
                if p.get("mentions"): priority = True

        try:
            loop.call_soon_threadsafe(self._publish_in_loop, rid, message, priority)
        except Exception:
            return

    def publish_presence(self, room_id: str, user_no: int, last_seen_at: str):
        loop = self._loop
        if not loop:
            return
        rid = str(room_id or "").strip()
        if not rid:
            return
        try:
            uno = int(user_no)
        except Exception:
            return

    def admin_list_lives(self) -> list[dict]:
        loop = self._loop
        if not loop or not loop.is_running():
            return []
        fut: concurrent.futures.Future = concurrent.futures.Future()

        def _do():
            out: list[dict] = []
            try:
                now_ms = int(time.time() * 1000)
            except Exception:
                now_ms = 0
            try:
                for lid, sess in list(self._lives.items()):
                    if not isinstance(sess, dict):
                        continue
                    rid = str(sess.get("room_id") or "").strip()
                    try:
                        tno = int(sess.get("teacher_user_no")) if sess.get("teacher_user_no") is not None else None
                    except Exception:
                        tno = None
                    try:
                        upd_ms = int(sess.get("updated_at_ms") or 0)
                    except Exception:
                        upd_ms = 0
                    try:
                        started_ms = int(sess.get("started_at_ms") or 0)
                    except Exception:
                        started_ms = 0
                    try:
                        conns = sess.get("conns")
                        conn_n = int(len(conns)) if isinstance(conns, set) else 0
                    except Exception:
                        conn_n = 0
                    try:
                        off_notice = int(sess.get("offline_notice_sent_ms") or 0)
                    except Exception:
                        off_notice = 0
                    out.append(
                        {
                            "live_id": str(lid),
                            "room_id": rid,
                            "teacher_user_no": tno,
                            "updated_at_ms": upd_ms,
                            "started_at_ms": started_ms,
                            "conn_count": conn_n,
                            "offline_notice_sent_ms": off_notice,
                            "age_sec": int(max(0, (now_ms - upd_ms) // 1000)) if (now_ms and upd_ms) else None,
                        }
                    )
            except Exception:
                out = []
            try:
                fut.set_result(out)
            except Exception:
                pass

        try:
            loop.call_soon_threadsafe(_do)
            return list(fut.result(timeout=1.5) or [])
        except Exception:
            return []

    def admin_force_close_live(self, live_id: str, reason: str = "admin") -> dict:
        loop = self._loop
        if not loop or not loop.is_running():
            return {"ok": False, "error": "ws_hub_unavailable"}
        fut: concurrent.futures.Future = concurrent.futures.Future()
        lid = str(live_id or "").strip()
        if not lid:
            return {"ok": False, "error": "live_id_required"}
        rs = str(reason or "").strip() or "admin"

        def _do():
            try:
                sess = self._lives.get(lid)
                if not isinstance(sess, dict):
                    fut.set_result({"ok": False, "error": "not_found"})
                    return
                rid = str(sess.get("room_id") or "").strip()
                try:
                    tno = int(sess.get("teacher_user_no")) if sess.get("teacher_user_no") is not None else None
                except Exception:
                    tno = None
                conns = sess.get("conns")
                conn_n = int(len(conns)) if isinstance(conns, set) else 0
                if isinstance(conns, set) and conns:
                    payload_left = json.dumps(
                        {"op": "live_left", "room_id": rid, "live_id": lid, "reason": rs},
                        ensure_ascii=False,
                    )
                    for ws in list(conns):
                        self._safe_ws_send(ws, "__live__:" + lid, payload_left)
                        try:
                            conns.discard(ws)
                        except Exception:
                            pass
                try:
                    self._lives.pop(lid, None)
                except Exception:
                    pass
                fut.set_result(
                    {
                        "ok": True,
                        "live_id": lid,
                        "room_id": rid,
                        "teacher_user_no": tno,
                        "conn_count": conn_n,
                    }
                )
            except Exception as e:
                try:
                    fut.set_result({"ok": False, "error": str(e)})
                except Exception:
                    pass

        try:
            loop.call_soon_threadsafe(_do)
            return dict(fut.result(timeout=2.0) or {"ok": False, "error": "unknown"})
        except Exception:
            return {"ok": False, "error": "timeout"}
        t = str(last_seen_at or "").strip()
        if not t:
            return
        try:
            loop.call_soon_threadsafe(self._publish_presence_in_loop, rid, uno, t)
        except Exception:
            return

    def _publish_in_loop(self, rid: str, message: dict, priority: bool = False):
        conns = self._rooms.get(rid)
        if not conns:
            return
        
        payload = json.dumps({"op": "message", "room_id": rid, "priority": bool(priority), "message": message}, ensure_ascii=False)
        for ws in list(conns):
            self._safe_ws_send(ws, rid, payload)

    def _publish_presence_in_loop(self, rid: str, user_no: int, last_seen_at: str):
        conns = self._rooms.get(rid)
        if not conns:
            return
        payload = json.dumps(
            {"op": "presence", "room_id": rid, "user_no": int(user_no), "last_seen_at": str(last_seen_at)},
            ensure_ascii=False,
        )
        for ws in list(conns):
            self._safe_ws_send(ws, rid, payload)

    def _publish_live_in_loop(self, live_id: str, payload: dict):
        try:
            lid = str(live_id or "").strip()
            if not lid:
                return
            sess = self._lives.get(lid)
            if not isinstance(sess, dict):
                return
            conns = sess.get("conns")
            if not isinstance(conns, set) or not conns:
                return
            msg = json.dumps(payload, ensure_ascii=False)
            for ws in list(conns):
                self._safe_ws_send(ws, "__live__:" + lid, msg)
        except Exception:
            return

    def _safe_ws_send(self, ws: Any, rid: str, payload: str):
        async def _sender():
            try:
                await ws.send(payload)
            except (Exception, asyncio.CancelledError):
                try:
                    self._rooms.get(rid, set()).discard(ws)
                except Exception:
                    pass
            except BaseException:
                pass
        
        loop = self._loop
        if loop and loop.is_running():
            loop.create_task(_sender())

    async def _live_gc_loop(self):
        while True:
            await asyncio.sleep(20)
            try:
                now_ms = int(time.time() * 1000)
            except Exception:
                now_ms = 0
            ttl_ms = 120000
            warn_ms = 15000
            stale = []
            for lid, sess in list(self._lives.items()):
                try:
                    if not isinstance(sess, dict):
                        stale.append(lid)
                        continue
                    try:
                        updated_ms = int(sess.get("updated_at_ms") or 0)
                    except Exception:
                        updated_ms = 0
                    if not updated_ms:
                        try:
                            s = str(sess.get("updated_at") or "").strip()
                            if s:
                                updated_ms = int(datetime.fromisoformat(s.replace("Z", "+00:00")).timestamp() * 1000)
                        except Exception:
                            updated_ms = 0
                    delta_ms = int(max(0, int(now_ms) - int(updated_ms))) if (updated_ms and now_ms) else 0
                    if updated_ms and now_ms and delta_ms <= ttl_ms:
                        try:
                            if delta_ms >= warn_ms:
                                prev = 0
                                try:
                                    prev = int(sess.get("offline_notice_sent_ms") or 0)
                                except Exception:
                                    prev = 0
                                if not prev:
                                    tno = sess.get("teacher_user_no")
                                    rid = str(sess.get("room_id") or "").strip()
                                    if rid and tno is not None:
                                        remain_s = int(max(0, int(ttl_ms - delta_ms + 999) // 1000))
                                        payload2 = {
                                            "op": "notice",
                                            "live_id": str(lid),
                                            "level": "warn",
                                            "text": "主播断线，系统等待主播上线",
                                            "reason": "offline_wait",
                                            "remain_s": int(remain_s),
                                            "offline_at_ms": int(updated_ms),
                                            "expire_at_ms": int(updated_ms + ttl_ms),
                                            "notice_at_ms": int(now_ms),
                                        }
                                        msg = _im_insert_message(self.db_path, rid, int(tno), "isa_live", payload2)
                                        if isinstance(msg, dict) and msg.get("id"):
                                            self.publish(rid, msg)
                                        sess["offline_notice_sent_ms"] = int(now_ms)
                        except Exception:
                            pass
                        continue
                    rid = str(sess.get("room_id") or "").strip()
                    try:
                        tno = sess.get("teacher_user_no")
                        upd_ms = 0
                        try:
                            upd_ms = int(sess.get("updated_at_ms") or 0)
                        except Exception:
                            upd_ms = 0
                        if rid and tno is not None and upd_ms and now_ms:
                            payload2 = {"op": "stop", "live_id": str(lid), "ended_at_ms": int(now_ms), "reason": "expired"}
                            msg = _im_insert_message(self.db_path, rid, int(tno), "isa_live", payload2)
                            if isinstance(msg, dict) and msg.get("id"):
                                self.publish(rid, msg)
                    except Exception:
                        pass
                    conns = sess.get("conns")
                    if isinstance(conns, set) and conns:
                        payload = json.dumps(
                            {"op": "live_left", "room_id": rid, "live_id": str(lid), "reason": "expired"},
                            ensure_ascii=False,
                        )
                        for ws in list(conns):
                            self._safe_ws_send(ws, "__live__:" + str(lid), payload)
                            try:
                                conns.discard(ws)
                            except Exception:
                                pass
                    stale.append(lid)
                except Exception:
                    stale.append(lid)
            for lid in stale:
                try:
                    self._lives.pop(lid, None)
                except Exception:
                    pass

    def _run(self):
        try:
            if os.name == 'nt':
                asyncio.set_event_loop_policy(asyncio.WindowsProactorEventLoopPolicy())
                
            self._loop = asyncio.new_event_loop()
            asyncio.set_event_loop(self._loop)
            self._ready.set()
            
            try:
                import resource
                resource.setrlimit(resource.RLIMIT_NOFILE, (4096, 4096))
            except Exception:
                pass
                
            self._loop.run_until_complete(self._serve())
            self._loop.run_forever()
        except Exception:
            return

    async def _serve(self):
        async def handler(ws, *args):
            path = ""
            try:
                if hasattr(ws, "path"):
                    path = str(getattr(ws, "path") or "")
                elif hasattr(ws, "request"):
                    req = getattr(ws, "request")
                    path = str(getattr(req, "path") or "")
                elif args:
                    path = str(args[0] or "")
            except Exception:
                path = ""

            token = ""
            room_id = "group-public"
            try:
                u = urlparse(path)
                q = parse_qs(u.query or "")
                token = str((q.get("token") or [""])[0] or "").strip()
                room_id = str((q.get("room_id") or ["group-public"])[0] or "").strip() or "group-public"
            except Exception:
                token = ""
                room_id = "group-public"

            try:
                user_no = _im_token_user_no(self.db_path, token)
            except _DbOpenError:
                try:
                    await ws.send(json.dumps({"op": "error", "error": "db_unavailable"}, ensure_ascii=False))
                except (Exception, asyncio.CancelledError):
                    pass
                try:
                    await ws.close(code=1013)
                except Exception:
                    pass
                return
            if user_no is None:
                try:
                    await ws.send(
                        json.dumps(
                            {
                                "op": "error",
                                "error": "unauthorized",
                                "path": str(path or "")[:200],
                                "token_len": int(len(str(token or ""))),
                            },
                            ensure_ascii=False,
                        )
                    )
                except (Exception, asyncio.CancelledError):
                    pass
                try:
                    await ws.close(code=4001)
                except Exception:
                    pass
                return

            last_seen_at = ""
            try:
                with sqlite3.connect(self.db_path) as conn:
                    ensure_tables(conn)
                    try:
                        conn.execute("BEGIN IMMEDIATE;")
                    except Exception:
                        pass
                    try:
                        _im_ensure_profile(conn, int(user_no))
                        last_seen_at = _im_touch_last_seen(conn, int(user_no))
                    except Exception:
                        pass
                    try:
                        cur = conn.execute(
                            "SELECT 1 FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1",
                            (room_id, int(user_no)),
                        )
                        if not cur.fetchone():
                            try:
                                await ws.send(json.dumps({"op": "error", "error": "forbidden"}, ensure_ascii=False))
                            except (Exception, asyncio.CancelledError):
                                pass
                            try:
                                await ws.close(code=4003)
                            except Exception:
                                pass
                            return
                    except Exception:
                        pass
                    try:
                        conn.commit()
                    except Exception:
                        pass
            except Exception:
                last_seen_at = ""

            joined_rooms: set[str] = set()
            joined_rooms.add(room_id)
            self._rooms.setdefault(room_id, set()).add(ws)
            joined_lives: set[str] = set()

            try:
                await ws.send(json.dumps({"op": "hello", "room_id": room_id, "user_no": int(user_no), "ts": now_iso()}, ensure_ascii=False))
            except (Exception, asyncio.CancelledError):
                pass
            try:
                if last_seen_at:
                    self.publish_presence(room_id, int(user_no), str(last_seen_at))
            except Exception:
                pass
            last_touch_mono = 0.0
            last_presence_mono = 0.0
            try:
                last_touch_mono = time.monotonic()
                last_presence_mono = last_touch_mono
            except Exception:
                last_touch_mono = 0.0
                last_presence_mono = 0.0

            try:
                async for raw in ws:
                    try:
                        obj = json.loads(str(raw or "").strip() or "{}")
                    except Exception:
                        obj = {}
                    if not isinstance(obj, dict):
                        continue
                    op = str(obj.get("op") or "").strip()
                    if op in ("presence", "ping", "beat"):
                        try:
                            ts = obj.get("ts")
                            if ts is not None:
                                try:
                                    ts = int(ts)
                                except Exception:
                                    ts = None
                            await ws.send(
                                json.dumps(
                                    {"op": "pong", "ts": ts, "server_ts": now_iso()},
                                    ensure_ascii=False,
                                )
                            )
                        except (Exception, asyncio.CancelledError):
                            pass
                        try:
                            now_mono = time.monotonic()
                        except Exception:
                            now_mono = 0.0
                        if (now_mono and last_touch_mono and (now_mono - last_touch_mono) >= 18.0) or (not last_touch_mono):
                            try:
                                with sqlite3.connect(self.db_path) as conn:
                                    ensure_tables(conn)
                                    conn.execute("BEGIN IMMEDIATE;")
                                    _im_ensure_profile(conn, int(user_no))
                                    last_seen_at = _im_touch_last_seen(conn, int(user_no))
                                    conn.commit()
                                if now_mono:
                                    last_touch_mono = float(now_mono)
                            except Exception:
                                pass
                        try:
                            if last_seen_at:
                                now_mono2 = now_mono
                                if not now_mono2:
                                    try:
                                        now_mono2 = time.monotonic()
                                    except Exception:
                                        now_mono2 = 0.0
                                if (now_mono2 and last_presence_mono and (now_mono2 - last_presence_mono) >= 20.0) or (not last_presence_mono):
                                    for rid2 in list(joined_rooms):
                                        try:
                                            self.publish_presence(rid2, int(user_no), str(last_seen_at))
                                        except Exception:
                                            pass
                                    if now_mono2:
                                        last_presence_mono = float(now_mono2)
                        except Exception:
                            pass
                        continue
                    if op == "join":
                        rids: list[str] = []
                        try:
                            if isinstance(obj.get("rooms"), list):
                                rids = [str(x or "").strip() for x in obj.get("rooms") if str(x or "").strip()]
                            else:
                                rr = str(obj.get("room_id") or "").strip()
                                if rr:
                                    rids = [rr]
                        except Exception:
                            rids = []
                        if not rids:
                            continue
                        rids = rids[:64]
                        for rid2 in rids:
                            try:
                                if not rid2:
                                    continue
                                if rid2 in joined_rooms:
                                    continue
                                ok = False
                                try:
                                    with sqlite3.connect(self.db_path) as conn:
                                        ensure_tables(conn)
                                        cur = conn.execute(
                                            "SELECT 1 FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1",
                                            (rid2, int(user_no)),
                                        )
                                        ok = bool(cur.fetchone())
                                except Exception:
                                    ok = False
                                if not ok:
                                    try:
                                        await ws.send(
                                            json.dumps({"op": "error", "error": "forbidden", "room_id": rid2}, ensure_ascii=False)
                                        )
                                    except (Exception, asyncio.CancelledError):
                                        pass
                                    continue
                                self._rooms.setdefault(rid2, set()).add(ws)
                                joined_rooms.add(rid2)
                                try:
                                    await ws.send(json.dumps({"op": "joined", "room_id": rid2}, ensure_ascii=False))
                                except (Exception, asyncio.CancelledError):
                                    pass
                            except Exception:
                                pass
                        continue
                    if op in ("leave", "unjoin"):
                        rids: list[str] = []
                        try:
                            if isinstance(obj.get("rooms"), list):
                                rids = [str(x or "").strip() for x in obj.get("rooms") if str(x or "").strip()]
                            else:
                                rr = str(obj.get("room_id") or "").strip()
                                if rr:
                                    rids = [rr]
                        except Exception:
                            rids = []
                        if not rids:
                            continue
                        for rid2 in rids:
                            try:
                                if not rid2:
                                    continue
                                if rid2 == room_id:
                                    continue
                                if rid2 not in joined_rooms:
                                    continue
                                try:
                                    self._rooms.get(rid2, set()).discard(ws)
                                except Exception:
                                    pass
                                try:
                                    joined_rooms.discard(rid2)
                                except Exception:
                                    pass
                                try:
                                    await ws.send(json.dumps({"op": "left", "room_id": rid2}, ensure_ascii=False))
                                except (Exception, asyncio.CancelledError):
                                    pass
                            except Exception:
                                pass
                        continue
                    if op in ("live_sub", "live_unsub"):
                        live_id = str(obj.get("live_id") or obj.get("id") or "").strip()
                        rid_live = str(obj.get("room_id") or "").strip() or room_id
                        if not live_id:
                            continue
                        if rid_live not in joined_rooms:
                            try:
                                await ws.send(json.dumps({"op": "error", "error": "forbidden", "room_id": rid_live}, ensure_ascii=False))
                            except (Exception, asyncio.CancelledError):
                                pass
                            continue
                        sess = self._lives.get(live_id)
                        if op == "live_sub":
                            try:
                                now_ms = int(time.time() * 1000)
                            except Exception:
                                now_ms = 0
                            stale_removed = False
                            try:
                                if isinstance(sess, dict):
                                    try:
                                        updated_ms = int(sess.get("updated_at_ms") or 0)
                                    except Exception:
                                        updated_ms = 0
                                    if updated_ms and now_ms and (now_ms - updated_ms) > 120000:
                                        self._lives.pop(live_id, None)
                                        sess = None
                                        stale_removed = True
                            except Exception:
                                pass
                            if stale_removed:
                                try:
                                    await ws.send(json.dumps({"op": "error", "error": "live_expired", "room_id": rid_live, "live_id": live_id}, ensure_ascii=False))
                                except (Exception, asyncio.CancelledError):
                                    pass
                                continue
                            if not isinstance(sess, dict):
                                sess = {"room_id": rid_live, "teacher_user_no": None, "conns": set(), "last_state": None, "updated_at": now_iso(), "updated_at_ms": 0}
                                self._lives[live_id] = sess
                            if str(sess.get("room_id") or "").strip() and str(sess.get("room_id") or "").strip() != rid_live:
                                try:
                                    await ws.send(json.dumps({"op": "error", "error": "live_room_mismatch"}, ensure_ascii=False))
                                except (Exception, asyncio.CancelledError):
                                    pass
                                continue
                            try:
                                sess.setdefault("conns", set()).add(ws)
                            except Exception:
                                pass
                            try:
                                joined_lives.add(live_id)
                            except Exception:
                                pass
                            try:
                                await ws.send(json.dumps({"op": "live_joined", "room_id": rid_live, "live_id": live_id}, ensure_ascii=False))
                            except (Exception, asyncio.CancelledError):
                                pass
                            try:
                                st = sess.get("last_state")
                                if isinstance(st, dict):
                                    await ws.send(json.dumps(st, ensure_ascii=False))
                            except (Exception, asyncio.CancelledError):
                                pass
                        else:
                            if isinstance(sess, dict):
                                try:
                                    conns = sess.get("conns")
                                    if isinstance(conns, set):
                                        conns.discard(ws)
                                except Exception:
                                    pass
                                try:
                                    if isinstance(sess.get("conns"), set) and not sess.get("conns"):
                                        keep = False
                                        try:
                                            keep = bool(sess.get("last_state"))
                                        except Exception:
                                            keep = False
                                        if not keep:
                                            self._lives.pop(live_id, None)
                                except Exception:
                                    pass
                            try:
                                joined_lives.discard(live_id)
                            except Exception:
                                pass
                            try:
                                await ws.send(json.dumps({"op": "live_left", "room_id": rid_live, "live_id": live_id}, ensure_ascii=False))
                            except (Exception, asyncio.CancelledError):
                                pass
                        continue
                    if op == "live_push":
                        live_id = str(obj.get("live_id") or obj.get("id") or "").strip()
                        rid_live = str(obj.get("room_id") or "").strip() or room_id
                        kind = str(obj.get("kind") or "").strip() or "frame"
                        if not live_id:
                            continue
                        if rid_live not in joined_rooms:
                            try:
                                await ws.send(json.dumps({"op": "error", "error": "forbidden", "room_id": rid_live}, ensure_ascii=False))
                            except (Exception, asyncio.CancelledError):
                                pass
                            continue
                        if kind == "meta":
                            sess = self._lives.get(live_id)
                            if not isinstance(sess, dict):
                                continue
                            if str(sess.get("room_id") or "").strip() and str(sess.get("room_id") or "").strip() != rid_live:
                                continue
                            try:
                                msg = {
                                    "op": "live",
                                    "room_id": rid_live,
                                    "live_id": live_id,
                                    "kind": "meta",
                                    "from_user_no": int(user_no),
                                }
                                for k in ("seq", "t_ms", "payload"):
                                    if k in obj:
                                        msg[k] = obj.get(k)
                                self._publish_live_in_loop(live_id, msg)
                            except Exception:
                                pass
                            continue
                        ok = False
                        try:
                            with sqlite3.connect(self.db_path) as conn:
                                ensure_tables(conn)
                                ok = bool(_im_can_send_session_event(conn, rid_live, int(user_no)))
                        except Exception:
                            ok = False
                        if not ok:
                            try:
                                await ws.send(json.dumps({"op": "error", "error": "forbidden_session_event"}, ensure_ascii=False))
                            except (Exception, asyncio.CancelledError):
                                pass
                            continue
                        sess = self._lives.get(live_id)
                        if not isinstance(sess, dict):
                            sess = {"room_id": rid_live, "teacher_user_no": int(user_no), "conns": set(), "last_state": None, "updated_at": now_iso(), "updated_at_ms": 0}
                            self._lives[live_id] = sess
                        if str(sess.get("room_id") or "").strip() and str(sess.get("room_id") or "").strip() != rid_live:
                            continue
                        tno = sess.get("teacher_user_no")
                        if tno is None:
                            sess["teacher_user_no"] = int(user_no)
                        else:
                            try:
                                if int(tno) != int(user_no):
                                    continue
                            except Exception:
                                continue
                        prev_offline_notice_ms = 0
                        try:
                            prev_offline_notice_ms = int(sess.get("offline_notice_sent_ms") or 0)
                        except Exception:
                            prev_offline_notice_ms = 0
                        try:
                            sess["updated_at"] = now_iso()
                            try:
                                sess["updated_at_ms"] = int(time.time() * 1000)
                            except Exception:
                                sess["updated_at_ms"] = 0
                        except Exception:
                            pass
                        if prev_offline_notice_ms:
                            try:
                                payload2 = {
                                    "op": "resume",
                                    "live_id": str(live_id),
                                    "resumed_at_ms": int(sess.get("updated_at_ms") or 0),
                                    "reason": "offline_recovered",
                                    "offline_notice_at_ms": int(prev_offline_notice_ms),
                                }
                                msg2 = _im_insert_message(self.db_path, rid_live, int(user_no), "isa_live", payload2)
                                if isinstance(msg2, dict) and msg2.get("id"):
                                    self.publish(rid_live, msg2)
                            except Exception:
                                pass
                            try:
                                sess["offline_notice_sent_ms"] = 0
                            except Exception:
                                pass
                        try:
                            msg = {
                                "op": "live",
                                "room_id": rid_live,
                                "live_id": live_id,
                                "kind": kind,
                                "from_user_no": int(user_no),
                            }
                            for k in ("seq", "t_ms", "event_type", "payload", "state"):
                                if k in obj:
                                    msg[k] = obj.get(k)
                            if kind == "state":
                                sess["last_state"] = dict(msg)
                            self._publish_live_in_loop(live_id, msg)
                        except Exception:
                            pass
                        continue
                    if op != "send":
                        continue
                    tp = str(obj.get("type") or "").strip()
                    payload = obj.get("payload")
                    rid = str(obj.get("room_id") or "").strip() or room_id
                    if tp not in ("text", "bazi_snapshot", "session_event", "isa_live", "isa_recording"):
                        continue
                    if not isinstance(payload, dict):
                        payload = {}
                    if tp == "session_event":
                        payload2 = _im_normalize_session_event(payload)
                        if not payload2:
                            try:
                                await ws.send(json.dumps({"op": "error", "error": "invalid_session_event"}, ensure_ascii=False))
                            except (Exception, asyncio.CancelledError):
                                pass
                            continue
                        payload = payload2
                    if tp in ("isa_live", "isa_recording"):
                        ok = False
                        try:
                            with sqlite3.connect(self.db_path) as conn:
                                ensure_tables(conn)
                                ok = bool(_im_can_send_session_event(conn, rid, int(user_no)))
                        except Exception:
                            ok = False
                        if not ok:
                            try:
                                await ws.send(json.dumps({"op": "error", "error": "forbidden_session_event"}, ensure_ascii=False))
                            except (Exception, asyncio.CancelledError):
                                pass
                            continue
                    msg = _im_insert_message(self.db_path, rid, int(user_no), tp, payload)
                    if isinstance(msg, dict) and msg.get("id"):
                        self.publish(rid, msg)
                        try:
                            if tp == "isa_live":
                                op2 = ""
                                lid2 = ""
                                try:
                                    op2 = str(payload.get("op") or payload.get("action") or "").strip().lower()
                                except Exception:
                                    op2 = ""
                                try:
                                    lid2 = str(payload.get("live_id") or payload.get("id") or "").strip()
                                except Exception:
                                    lid2 = ""
                                if op2 == "stop" and lid2:
                                    sess2 = self._lives.get(lid2)
                                    if isinstance(sess2, dict):
                                        try:
                                            if str(sess2.get("room_id") or "").strip() and str(sess2.get("room_id") or "").strip() != str(rid or "").strip():
                                                sess2 = None
                                        except Exception:
                                            pass
                                    if isinstance(sess2, dict):
                                        try:
                                            tno2 = sess2.get("teacher_user_no")
                                            if tno2 is None or int(tno2) != int(user_no):
                                                sess2 = None
                                        except Exception:
                                            sess2 = None
                                    if isinstance(sess2, dict):
                                        try:
                                            conns2 = sess2.get("conns")
                                            if isinstance(conns2, set) and conns2:
                                                payload_left = json.dumps(
                                                    {"op": "live_left", "room_id": str(rid or "").strip(), "live_id": str(lid2), "reason": "stopped"},
                                                    ensure_ascii=False,
                                                )
                                                for ws2 in list(conns2):
                                                    self._safe_ws_send(ws2, "__live__:" + str(lid2), payload_left)
                                                    try:
                                                        conns2.discard(ws2)
                                                    except Exception:
                                                        pass
                                        except Exception:
                                            pass
                                        try:
                                            self._lives.pop(lid2, None)
                                        except Exception:
                                            pass
                        except Exception:
                            pass
                        try:
                            with sqlite3.connect(self.db_path) as conn:
                                ensure_tables(conn)
                                conn.execute("BEGIN IMMEDIATE;")
                                _im_ensure_profile(conn, int(user_no))
                                last_seen_at = _im_touch_last_seen(conn, int(user_no))
                                conn.commit()
                        except Exception:
                            pass
                        try:
                            if last_seen_at:
                                self.publish_presence(rid, int(user_no), str(last_seen_at))
                        except Exception:
                            pass
            except (Exception, asyncio.CancelledError):
                pass
            finally:
                for rid2 in list(joined_rooms):
                    try:
                        self._rooms.get(rid2, set()).discard(ws)
                    except Exception:
                        pass
                for lid in list(joined_lives):
                    try:
                        sess = self._lives.get(lid)
                        if isinstance(sess, dict):
                            conns = sess.get("conns")
                            if isinstance(conns, set):
                                conns.discard(ws)
                            if isinstance(sess.get("conns"), set) and not sess.get("conns") and not sess.get("last_state"):
                                self._lives.pop(lid, None)
                    except Exception:
                        pass

        if not websockets:
            return
        self._server = await websockets.serve(handler, self.host, int(self.port), ping_interval=20, ping_timeout=20, max_size=2 * 1024 * 1024)
        if not self._live_gc_started:
            self._live_gc_started = True
            try:
                asyncio.create_task(self._live_gc_loop())
            except Exception:
                pass


_IM_WS_HUB: _ImWsHub | None = None
_IM_WS_PORT: int = 0


def ws_hub() -> "_ImWsHub | None":
    """供主入口的管理端函数读取当前 WS hub（跨模块重新绑定可见）。"""
    return _IM_WS_HUB


def start_im_ws(db_path: str, host: str, port: int) -> bool:
    _sync()
    global _IM_WS_HUB, _IM_WS_PORT
    try:
        if not websockets or int(port) <= 0:
            return False
        hub = _ImWsHub(db_path=db_path, host=host, port=int(port))
        if not hub.start():
            return False
        _IM_WS_HUB = hub
        _IM_WS_PORT = int(port)
        return True
    except Exception:
        return False


def _im_normalize_session_event(payload: dict) -> dict | None:
    if not isinstance(payload, dict):
        return None
    proto = payload.get("proto")
    try:
        proto_i = int(proto) if proto is not None else 1
    except Exception:
        proto_i = 1
    if proto_i <= 0:
        proto_i = 1

    session_id = str(payload.get("session_id") or "").strip()
    if not session_id:
        session_id = str(payload.get("sid") or "").strip()
    if not session_id:
        return None
    if len(session_id) > 128:
        session_id = session_id[:128]

    seq = payload.get("seq")
    try:
        seq_i = int(seq) if seq is not None else 0
    except Exception:
        seq_i = 0
    if seq_i < 0:
        seq_i = 0

    t_ms = payload.get("t_ms")
    if t_ms is None:
        t_ms = payload.get("t")
    try:
        t_ms_i = int(t_ms) if t_ms is not None else 0
    except Exception:
        t_ms_i = 0
    if t_ms_i < 0:
        t_ms_i = 0

    ev = payload.get("event")
    ev_type = ""
    ev_payload = {}
    if isinstance(ev, dict):
        ev_type = str(ev.get("type") or "").strip()
        ev_payload = ev.get("payload")
        if not isinstance(ev_payload, dict):
            ev_payload = {}
    else:
        ev_type = str(payload.get("event_type") or payload.get("event") or "").strip()
        ev_payload = payload.get("payload")
        if not isinstance(ev_payload, dict):
            ev_payload = {}

    if not ev_type:
        return None
    if len(ev_type) > 64:
        ev_type = ev_type[:64]

    meta = payload.get("meta")
    if not isinstance(meta, dict):
        meta = {}
    if "proto" in meta:
        try:
            meta = dict(meta)
            meta.pop("proto", None)
        except Exception:
            meta = {}

    return {
        "proto": int(proto_i),
        "session_id": session_id,
        "seq": int(seq_i),
        "t_ms": int(t_ms_i),
        "event": {"type": ev_type, "payload": ev_payload},
        "meta": meta,
    }


def _im_insert_message(db_path: str, room_id: str, from_user_no: int, msg_type: str, payload: dict) -> dict:
    rid = str(room_id or "").strip()
    if not rid:
        return {}
    tp = str(msg_type or "").strip()
    if tp not in ("text", "bazi_snapshot", "session_event", "isa_live", "isa_recording"):
        return {}
    if not isinstance(payload, dict):
        payload = {}
    client_msg_id = ""
    try:
        client_msg_id = str(payload.get("client_msg_id") or payload.get("_cid") or "").strip()
        if len(client_msg_id) > 80:
            client_msg_id = client_msg_id[:80]
    except Exception:
        client_msg_id = ""
    if tp == "session_event":
        payload2 = _im_normalize_session_event(payload)
        if not payload2:
            return {}
        payload = payload2
    
    # Auto-mapping for @nickname to level
    if tp == "text":
        text = str(payload.get("text") or payload.get("content") or "").strip()
        if "@" in text:
            try:
                with sqlite3.connect(db_path) as conn:
                    # Find all @nickname patterns
                    matches = re.findall(r"@([^\s@]+)", text)
                    if matches:
                        mentions_info = []
                        for nick in set(matches):
                            cur_nick = conn.execute(
                                "SELECT level, last_seen_at FROM im_profiles WHERE nickname=? LIMIT 1", 
                                (nick,)
                            )
                            row_nick = cur_nick.fetchone()
                            if row_nick:
                                mentions_info.append({"nickname": nick, "level": row_nick[0]})
                        if mentions_info:
                            payload["mentions"] = mentions_info
            except Exception:
                pass

    t = now_iso()
    payload_json = json.dumps(payload, ensure_ascii=False)
    profile = {}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        profile = _im_ensure_profile(conn, int(from_user_no))
        try:
            _im_touch_last_seen(conn, int(from_user_no))
        except Exception:
            pass
        cur = conn.execute(
            "SELECT 1 FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1",
            (rid, int(from_user_no)),
        )
        if not cur.fetchone():
            conn.commit()
            return {}
        def _build_msg(rowx: tuple, cid: str) -> dict:
            try:
                try:
                    pld = json.loads(str(rowx[4] or "{}"))
                    if not isinstance(pld, dict):
                        pld = {}
                except Exception:
                    pld = {}
                prof0 = {
                    "user_no": int(rowx[2] or 0),
                    "nickname": str(rowx[6] or "").strip() or ("专家" + str(int(rowx[2] or 0))),
                    "level": str(rowx[7] or "").strip(),
                    "level_major": str(rowx[8] or "").strip(),
                    "level_layer": int(rowx[9] or 1),
                }
                return {
                    "id": int(rowx[0] or 0),
                    "room_id": str(rowx[1] or "").strip(),
                    "from": {
                        "user_no": int(rowx[2] or 0),
                        "nickname": str(prof0.get("nickname") or "").strip(),
                        "level": str(prof0.get("level") or "").strip(),
                        "level_major": str(prof0.get("level_major") or "").strip(),
                        "level_layer": int(prof0.get("level_layer") or 1),
                        "display_name": _im_profile_display_name(prof0),
                    },
                    "type": str(rowx[3] or "").strip(),
                    "created_at": str(rowx[5] or "").strip(),
                    "payload": pld,
                    "client_msg_id": str(cid or "").strip(),
                }
            except Exception:
                return {}
        if client_msg_id:
            try:
                cur0 = conn.execute(
                    """
                    SELECT m.id, m.room_id, m.from_user_no, m.type, m.payload_json, m.created_at,
                           p.nickname, p.level, p.level_major, p.level_layer
                    FROM im_messages m
                    LEFT JOIN im_profiles p ON p.user_no = m.from_user_no
                    WHERE m.room_id=? AND m.from_user_no=? AND m.client_msg_id=?
                    LIMIT 1
                    """,
                    (rid, int(from_user_no), client_msg_id),
                )
                row0 = cur0.fetchone()
                if row0:
                    conn.commit()
                    return _build_msg(row0, client_msg_id)
            except Exception:
                pass
        if tp == "session_event":
            sid = ""
            seq_i = 0
            try:
                sid = str(payload.get("session_id") or "").strip()
            except Exception:
                sid = ""
            try:
                seq_i = int(payload.get("seq") or 0)
            except Exception:
                seq_i = 0
            if sid:
                try:
                    curx = conn.execute(
                        "SELECT last_seq, last_msg_id FROM im_session_seq WHERE room_id=? AND from_user_no=? AND session_id=? LIMIT 1",
                        (rid, int(from_user_no), sid),
                    )
                    rowx = curx.fetchone()
                    if rowx:
                        last_seq = int(rowx[0] or 0)
                        last_msg_id = int(rowx[1] or 0)
                        if seq_i <= last_seq and last_msg_id > 0:
                            curm = conn.execute(
                                """
                                SELECT m.id, m.room_id, m.from_user_no, m.type, m.payload_json, m.created_at,
                                       p.nickname, p.level, p.level_major, p.level_layer
                                FROM im_messages m
                                LEFT JOIN im_profiles p ON p.user_no = m.from_user_no
                                WHERE m.id=? AND m.room_id=? AND m.from_user_no=?
                                LIMIT 1
                                """,
                                (int(last_msg_id), rid, int(from_user_no)),
                            )
                            rowm = curm.fetchone()
                            if rowm:
                                conn.commit()
                                return _build_msg(rowm, "")
                except Exception:
                    pass
        cur2 = conn.execute(
            "INSERT INTO im_messages(room_id, from_user_no, client_msg_id, type, payload_json, created_at) VALUES(?,?,?,?,?,?) RETURNING id",
            (rid, int(from_user_no), client_msg_id, tp, payload_json, t),
        )
        row2 = cur2.fetchone()
        msg_id = int(row2[0] or 0) if row2 else 0
        if tp == "session_event":
            sid = ""
            seq_i = 0
            try:
                sid = str(payload.get("session_id") or "").strip()
            except Exception:
                sid = ""
            try:
                seq_i = int(payload.get("seq") or 0)
            except Exception:
                seq_i = 0
            if sid:
                try:
                    conn.execute(
                        "INSERT OR REPLACE INTO im_session_seq(room_id, from_user_no, session_id, last_seq, last_msg_id, updated_at) VALUES(?,?,?,?,?,?)",
                        (rid, int(from_user_no), sid, int(seq_i), int(msg_id), t),
                    )
                except Exception:
                    pass
        conn.commit()
    if msg_id <= 0:
        return {}
    return {
        "id": msg_id,
        "room_id": rid,
        "from": {
            "user_no": int(from_user_no),
            "nickname": str(profile.get("nickname") or "").strip(),
            "level": str(profile.get("level") or "").strip(),
            "level_major": str(profile.get("level_major") or "").strip(),
            "level_layer": int(profile.get("level_layer") or 1),
            "display_name": _im_profile_display_name(profile),
        },
        "type": tp,
        "created_at": t,
        "payload": payload,
        "client_msg_id": client_msg_id,
    }



def _im_norm_time_boundary(x: object) -> str:
    t = str(x or "").strip()
    if not t:
        return ""
    try:
        if re.fullmatch(r"\d{10,17}", t):
            n = int(t)
            if n >= 10_000_000_000_000:
                dt = datetime.fromtimestamp(n / 1000.0, tz=timezone.utc)
            elif n >= 10_000_000_000:
                dt = datetime.fromtimestamp(n / 1000.0, tz=timezone.utc)
            else:
                dt = datetime.fromtimestamp(n, tz=timezone.utc)
            return dt.isoformat()
    except Exception:
        pass
    try:
        dt2 = _parse_iso(t)
        if dt2 is None:
            return ""
        if dt2.tzinfo is None:
            dt2 = dt2.replace(tzinfo=timezone.utc)
        return dt2.astimezone(timezone.utc).isoformat()
    except Exception:
        return ""



_IM_ROOM_WAITS: dict[str, threading.Condition] = {}
_IM_ROOM_WAITS_G = threading.Lock()


def _im_room_cond(room_id: str) -> threading.Condition:
    rid = str(room_id or "").strip() or "_"
    try:
        with _IM_ROOM_WAITS_G:
            c = _IM_ROOM_WAITS.get(rid)
            if c is None:
                c = threading.Condition()
                _IM_ROOM_WAITS[rid] = c
            return c
    except Exception:
        return threading.Condition()



def _im_token_user_no(db_path: str, token: str) -> int | None:
    tok = str(token or "").strip()
    if not tok:
        return None
    def _is_transient_db_error(e: Exception) -> bool:
        try:
            if not isinstance(e, sqlite3.OperationalError):
                return False
            msg = str(e).lower()
            return ("database is locked" in msg) or ("database is busy" in msg) or ("locked" in msg)
        except Exception:
            return False

    for attempt in range(4):
        try:
            with sqlite3.connect(db_path) as conn:
                try:
                    conn.execute("PRAGMA busy_timeout=5000;")
                except Exception:
                    pass
                ensure_tables(conn)
                cur = conn.execute(
                    "SELECT user_no, expires_at, device_id FROM im_tokens WHERE token=?",
                    (tok,),
                )
                row = cur.fetchone()
                if not row:
                    return None
                try:
                    user_no = int(row[0])
                except Exception:
                    return None
                exp = _parse_iso(str(row[1] or "").strip() or "")
                if not exp:
                    return None
                if exp <= datetime.now(timezone.utc):
                    try:
                        conn.execute("DELETE FROM im_tokens WHERE token=?", (tok,))
                        conn.commit()
                    except Exception:
                        pass
                    return None
                return user_no
        except Exception as e:
            if _is_transient_db_error(e) and attempt < 3:
                try:
                    time.sleep(0.05 * (attempt + 1))
                except Exception:
                    pass
                continue
            return None
    return None


def im_logout(db_path: str, token: str) -> dict:
    tok = str(token or "").strip()
    if not tok:
        return {"ok": False, "error": "missing_token"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        try:
            conn.execute("BEGIN IMMEDIATE;")
            conn.execute("DELETE FROM im_tokens WHERE token=?", (tok,))
            conn.commit()
        except Exception:
            try:
                conn.commit()
            except Exception:
                pass
    return {"ok": True}



def _im_public_room_title(seq: int) -> str:
    if int(seq) <= 1:
        return "云襄命理·公开交流"
    return f"云襄命理·公开交流（{int(seq)}）"

def _im_pick_or_create_public_room(conn: sqlite3.Connection) -> dict:
    cur = conn.execute(
        """
        SELECT r.room_id, r.title, COALESCE(r.member_limit,0) AS member_limit, COALESCE(COUNT(m.user_no),0) AS member_count, r.created_at
        FROM im_rooms r
        LEFT JOIN im_room_members m ON m.room_id = r.room_id
        WHERE r.kind='group' AND r.status='active' AND r.room_id LIKE ? AND COALESCE(r.customer_ref,'')='public'
        GROUP BY r.room_id, r.title, r.member_limit, r.created_at
        ORDER BY r.created_at ASC
        """,
        (f"{_IM_PUBLIC_ROOM_PREFIX}%",),
    )
    rows = cur.fetchall() or []
    if not rows:
        t = now_iso()
        rid = str(_IM_PUBLIC_ROOM_PREFIX)
        title = _im_public_room_title(1)
        conn.execute(
            "INSERT INTO im_rooms(room_id, kind, title, created_at, status, customer_ref, owner_user_no, member_limit, updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
            (rid, "group", title, t, "active", "public", 0, int(_IM_PUBLIC_ROOM_MEMBER_LIMIT), t),
        )
        return {"room_id": rid, "title": title, "kind": "group", "member_limit": int(_IM_PUBLIC_ROOM_MEMBER_LIMIT), "member_count": 0}
    for r in rows:
        rid = str(r[0] or "").strip()
        title = str(r[1] or "").strip()
        try:
            lim = int(r[2] or 0)
        except Exception:
            lim = 0
        try:
            cnt = int(r[3] or 0)
        except Exception:
            cnt = 0
        if lim <= 0:
            lim = int(_IM_PUBLIC_ROOM_MEMBER_LIMIT)
            try:
                conn.execute("UPDATE im_rooms SET member_limit=?, updated_at=? WHERE room_id=?", (int(lim), now_iso(), rid))
            except Exception:
                pass
        if cnt < lim:
            return {"room_id": rid, "title": title or rid, "kind": "group", "member_limit": int(lim), "member_count": int(cnt)}
    max_seq = 1
    for r in rows:
        rid = str(r[0] or "").strip()
        if rid == _IM_PUBLIC_ROOM_PREFIX:
            max_seq = max(max_seq, 1)
            continue
        if rid.startswith(_IM_PUBLIC_ROOM_PREFIX + "-"):
            tail = rid[len(_IM_PUBLIC_ROOM_PREFIX) + 1 :]
            if tail.isdigit():
                try:
                    max_seq = max(max_seq, int(tail))
                except Exception:
                    pass
    new_seq = int(max_seq) + 1
    new_rid = f"{_IM_PUBLIC_ROOM_PREFIX}-{new_seq}"
    t = now_iso()
    title = _im_public_room_title(new_seq)
    conn.execute(
        "INSERT INTO im_rooms(room_id, kind, title, created_at, status, customer_ref, owner_user_no, member_limit, updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
        (new_rid, "group", title, t, "active", "public", 0, int(_IM_PUBLIC_ROOM_MEMBER_LIMIT), t),
    )
    return {"room_id": new_rid, "title": title, "kind": "group", "member_limit": int(_IM_PUBLIC_ROOM_MEMBER_LIMIT), "member_count": 0}


def im_handshake(db_path: str, device_id: str, user_no: int | None, app_version: str | None, os_name: str | None) -> dict:
    device_id = str(device_id or "").strip()
    if user_no is None:
        return {"ok": False, "error": "missing_user_no"}
    try:
        user_no = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    if user_no <= 0:
        return {"ok": False, "error": "invalid_user_no"}

    app_version = str(app_version or "").strip() or None
    os_name = str(os_name or "").strip() or None
    t = now_iso()
    exp = (datetime.now(timezone.utc) + timedelta(days=7)).isoformat()
    token = uuid.uuid4().hex

    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute("DELETE FROM im_tokens WHERE user_no=?", (int(user_no),))
        conn.execute(
            "INSERT INTO im_tokens(token, device_id, user_no, created_at, expires_at) VALUES(?,?,?,?,?)",
            (token, device_id, int(user_no), t, exp),
        )
        cur = conn.execute(
            """
            SELECT r.room_id, r.title
            FROM im_room_members m
            JOIN im_rooms r ON r.room_id = m.room_id
            WHERE m.user_no=? AND r.kind='group' AND r.status='active'
              AND r.room_id LIKE ? AND COALESCE(r.customer_ref,'')='public'
            ORDER BY r.created_at ASC
            LIMIT 1
            """,
            (int(user_no), f"{_IM_PUBLIC_ROOM_PREFIX}%"),
        )
        row_pub = cur.fetchone()
        if row_pub:
            pub_rid = str(row_pub[0] or "").strip() or _IM_PUBLIC_ROOM_PREFIX
            pub_title = str(row_pub[1] or "").strip() or _im_public_room_title(1)
        else:
            pub_room = _im_pick_or_create_public_room(conn)
            pub_rid = str(pub_room.get("room_id") or "").strip() or _IM_PUBLIC_ROOM_PREFIX
            pub_title = str(pub_room.get("title") or "").strip() or _im_public_room_title(1)
            conn.execute(
                "INSERT OR IGNORE INTO im_room_members(room_id, user_no, role, joined_at) VALUES(?,?,?,?)",
                (pub_rid, int(user_no), "member", t),
            )
        profile = _im_ensure_profile(conn, int(user_no))
        _im_touch_last_seen(conn, int(user_no))
        conn.commit()

    return {
        "ok": True,
        "access_token": token,
        "expires_at": exp,
        "ws_port": int(_IM_WS_PORT or 0),
        "profile": {
            "user_no": int(user_no),
            "nickname": str(profile.get("nickname") or "").strip(),
            "level": str(profile.get("level") or "").strip() or "v1",
            "last_seen_at": str(profile.get("last_seen_at") or "").strip(),
            "display_name": _im_profile_display_name(profile),
        },
        "default_room": {"room_id": pub_rid, "title": pub_title},
        "app_version": app_version,
        "os": os_name,
    }


def im_list_rooms(db_path: str, token: str) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        try:
            conn.execute("BEGIN IMMEDIATE;")
            _im_ensure_profile(conn, int(user_no))
            _im_touch_last_seen(conn, int(user_no))
            conn.commit()
        except Exception:
            try:
                conn.commit()
            except Exception:
                pass
        cur = conn.execute(
            """
            SELECT r.room_id, r.kind, r.title
            FROM im_room_members m
            JOIN im_rooms r ON r.room_id = m.room_id
            WHERE m.user_no=?
            ORDER BY r.created_at ASC
            """,
            (int(user_no),),
        )
        rows = cur.fetchall() or []
    rooms = [{"room_id": str(r[0]), "kind": str(r[1]), "title": str(r[2])} for r in rows]
    return {"ok": True, "rooms": rooms, "user_no": int(user_no)}

def im_rooms_heads(db_path: str, token: str) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        try:
            conn.execute("BEGIN IMMEDIATE;")
            _im_ensure_profile(conn, int(user_no))
            _im_touch_last_seen(conn, int(user_no))
            conn.commit()
        except Exception:
            try:
                conn.commit()
            except Exception:
                pass
        cur = conn.execute(
            """
            SELECT m.room_id, COALESCE(MAX(msg.id), 0) AS last_id, COALESCE(MAX(r.history_ver), 1) AS history_ver
            FROM im_room_members m
            JOIN im_rooms r ON r.room_id = m.room_id
            LEFT JOIN im_messages msg ON msg.room_id = m.room_id
            WHERE m.user_no=?
            GROUP BY m.room_id
            """,
            (int(user_no),),
        )
        rows = cur.fetchall() or []
    items = [{"room_id": str(r[0]), "last_id": int(r[1] or 0), "history_ver": int(r[2] or 1)} for r in rows]
    return {"ok": True, "items": items, "user_no": int(user_no)}


try:
    import redis
except Exception:
    redis = None

_REDIS_CLIENT = None
def get_redis():
    global _REDIS_CLIENT
    if redis is None:
        return None
    if _REDIS_CLIENT is None:
        try:
            _REDIS_CLIENT = redis.Redis(host='localhost', port=6379, db=0, decode_responses=True, socket_timeout=2)
        except Exception:
            _REDIS_CLIENT = None
    return _REDIS_CLIENT

def _im_pick_unique_group_title(conn: sqlite3.Connection, title: str) -> str:
    base = str(title or "").strip()
    if not base:
        base = "新建群聊"

    def _norm(s: str) -> str:
        try:
            s2 = str(s or "").replace("\u3000", " ").strip()
            while "  " in s2:
                s2 = s2.replace("  ", " ")
            return s2
        except Exception:
            return str(s or "").strip()

    base = _norm(base)
    if len(base) > 40:
        base = base[:40]
    base_norm = base.casefold()

    try:
        cur = conn.execute(
            "SELECT title FROM im_rooms WHERE kind='group' AND status='active' AND title LIKE ?",
            (base + "%",),
        )
        rows = cur.fetchall() or []
    except Exception:
        rows = []

    used = set()
    for r in rows:
        t = _norm(str((r or [""])[0] or ""))
        if not t:
            continue
        if t.casefold() == base_norm:
            used.add(1)
            continue
        if t.startswith(base):
            tail = t[len(base) :].strip()
            if tail.startswith("（") and tail.endswith("）"):
                n = tail[1:-1].strip()
                if n.isdigit():
                    try:
                        used.add(int(n))
                        continue
                    except Exception:
                        pass
            if tail.startswith("(") and tail.endswith(")"):
                n = tail[1:-1].strip()
                if n.isdigit():
                    try:
                        used.add(int(n))
                        continue
                    except Exception:
                        pass

    if 1 not in used:
        return base
    n = 2
    while n in used and n < 10000:
        n += 1
    suffix = f"（{n}）"
    if len(base) + len(suffix) > 40:
        base2 = base[: max(1, 40 - len(suffix))]
    else:
        base2 = base
    return base2 + suffix

def im_create_room(db_path: str, token: str, title: str | None) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            prof = _im_ensure_profile(conn, int(user_no))
            teach_role = str((prof or {}).get("teach_role") or "").strip() or _IM_TEACH_ROLE_DEFAULT
    except Exception:
        teach_role = _IM_TEACH_ROLE_DEFAULT
    if teach_role not in _IM_CREATE_ROOM_TEACH_ROLES:
        return {"ok": False, "error": "forbidden_create_room"}
    t = now_iso()
    tt = str(title or "").strip()
    if not tt:
        tt = "新建群聊"
    if len(tt) > 40:
        tt = tt[:40]

    room_id = "group-" + uuid.uuid4().hex[:10]
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        tt = _im_pick_unique_group_title(conn, tt)
        if teach_role == _IM_TEACH_ROLE_INNER:
            cur = conn.execute(
                "SELECT COUNT(*) FROM im_rooms WHERE kind='group' AND status='active' AND owner_user_no=? AND COALESCE(customer_ref,'') <> 'public'",
                (int(user_no),),
            )
            rowc = cur.fetchone()
            try:
                n = int((rowc or [0])[0] or 0)
            except Exception:
                n = 0
            if n >= int(_IM_INNER_ROOM_QUOTA):
                conn.commit()
                return {"ok": False, "error": "room_quota_exceeded", "room_quota": int(_IM_INNER_ROOM_QUOTA)}
        try:
            conn.execute(
                "INSERT INTO im_rooms(room_id, kind, title, created_at, status, customer_ref, owner_user_no, member_limit, updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
                (
                    room_id,
                    "group",
                    tt,
                    t,
                    "active",
                    ("inner" if teach_role == _IM_TEACH_ROLE_INNER else ""),
                    int(user_no),
                    (int(_IM_INNER_ROOM_MEMBER_LIMIT) if teach_role == _IM_TEACH_ROLE_INNER else int(_IM_PUBLIC_ROOM_MEMBER_LIMIT)),
                    t,
                ),
            )
        except sqlite3.IntegrityError:
            conn.rollback()
            return {"ok": False, "error": "GROUP_NAME_DUPLICATE"}

        conn.execute(
            "INSERT OR IGNORE INTO im_room_members(room_id, user_no, role, joined_at) VALUES(?,?,?,?)",
            (room_id, int(user_no), "owner", t),
        )
        conn.commit()
    
    # Task 5: ES Indexing
    try:
        _im_es_index_room(room_id, tt, "group")
    except Exception:
        pass

    return {"ok": True, "room": {"room_id": room_id, "kind": "group", "title": tt}}

def im_room_dissolve(db_path: str, token: str, room_id: str) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "missing_room_id"}

    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        # Owners: 云俟圣, 云俟神. Admin: 云端管理员
        cur = conn.execute("SELECT nickname FROM im_profiles WHERE user_no=? LIMIT 1", (user_no,))
        row_u = cur.fetchone()
        nick = str(row_u[0] or "") if row_u else ""
        
        is_special_owner = nick in ["云俟圣", "云俟神"]
        is_special_admin = nick == "云端管理员"
        
        cur = conn.execute("SELECT role FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1", (rid, user_no))
        row_m = cur.fetchone()
        role = str(row_m[0] or "") if row_m else ""
        
        if not (is_special_owner or is_special_admin or role == "owner"):
            return {"ok": False, "error": "forbidden"}
            
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute("DELETE FROM im_rooms WHERE room_id=?", (rid,))
        conn.execute("DELETE FROM im_room_members WHERE room_id=?", (rid,))
        conn.execute("DELETE FROM im_messages WHERE room_id=?", (rid,))
        conn.commit()
    
    # Task 5: ES Remove
    try:
        es = get_es()
        if es: es.delete(index="im_rooms", id=rid, ignore=[404])
    except Exception:
        pass
        
    return {"ok": True}

try:
    from elasticsearch import Elasticsearch
except Exception:
    Elasticsearch = None

_ES_CLIENT = None
def get_es():
    global _ES_CLIENT
    if Elasticsearch is None:
        return None
    es_url = (
        os.environ.get("YUN_ES_URL")
        or os.environ.get("ES_URL")
        or os.environ.get("ELASTICSEARCH_URL")
        or ""
    ).strip()
    if not es_url:
        return None
    if _ES_CLIENT is None:
        try:
            _ES_CLIENT = Elasticsearch(
                [es_url],
                request_timeout=1,
                max_retries=0,
                retry_on_timeout=False,
            )
        except Exception:
            _ES_CLIENT = None
    return _ES_CLIENT

def _im_ensure_es_indices():
    es = get_es()
    if not es: return
    try:
        if not es.indices.exists(index="im_rooms"):
            es.indices.create(index="im_rooms", body={
                "mappings": {
                    "properties": {
                        "room_id": {"type": "keyword"},
                        "title": {"type": "text", "analyzer": "ik_max_word"},
                        "title_pinyin": {"type": "keyword"},
                        "kind": {"type": "keyword"}
                    }
                }
            })
        if not es.indices.exists(index="im_members"):
            es.indices.create(index="im_members", body={
                "mappings": {
                    "properties": {
                        "user_no": {"type": "integer"},
                        "nickname": {"type": "text", "analyzer": "ik_max_word"},
                        "nickname_pinyin": {"type": "keyword"},
                        "dept": {"type": "keyword"},
                        "emp_no": {"type": "keyword"}
                    }
                }
            })
    except Exception:
        pass

def im_set_remark(db_path: str, token: str, target_user_no: int, remark: str) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    t = now_iso()
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute(
            "INSERT OR REPLACE INTO im_remarks(user_no, target_user_no, remark, updated_at) VALUES(?,?,?,?)",
            (int(user_no), int(target_user_no), str(remark).strip(), t),
        )
        conn.commit()
    return {"ok": True}


def im_global_search(db_path: str, token: str, query: str) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    
    q = str(query or "").strip()
    if not q:
        return {"ok": True, "results": []}

    es = get_es()
    if not es:
        # Fallback to sqlite search
        with sqlite3.connect(db_path) as conn:
            cur = conn.execute("SELECT room_id, title, kind FROM im_rooms WHERE title LIKE ? LIMIT 20", (f"%{q}%",))
            rooms = [{"type": "room", "id": r[0], "title": r[1], "kind": r[2]} for r in cur.fetchall()]
            cur = conn.execute("SELECT user_no, nickname FROM im_profiles WHERE nickname LIKE ? LIMIT 20", (f"%{q}%",))
            members = [{"type": "member", "id": r[0], "nickname": r[1]} for r in cur.fetchall()]
            return {"ok": True, "results": rooms + members}

    try:
        # ES search with pinyin initials and fuzzy matching
        body = {
            "query": {
                "bool": {
                    "should": [
                        {"match": {"title": {"query": q, "fuzziness": "AUTO"}}},
                        {"match": {"nickname": {"query": q, "fuzziness": "AUTO"}}},
                        {"term": {"title_pinyin": q.lower()}},
                        {"term": {"nickname_pinyin": q.lower()}},
                        {"wildcard": {"title_pinyin": f"*{q.lower()}*"}},
                        {"wildcard": {"nickname_pinyin": f"*{q.lower()}*"}}
                    ]
                }
            },
            "highlight": {
                "fields": {
                    "title": {},
                    "nickname": {}
                },
                "pre_tags": ["<em>"],
                "post_tags": ["</em>"]
            }
        }
        
        res_rooms = es.search(index="im_rooms", body=body, size=20)
        res_members = es.search(index="im_members", body=body, size=20)
        
        results = []
        for hit in res_rooms["hits"]["hits"]:
            src = hit["_source"]
            title = hit.get("highlight", {}).get("title", [src["title"]])[0]
            results.append({"type": "room", "id": src["room_id"], "title": title, "kind": src["kind"]})
            
        for hit in res_members["hits"]["hits"]:
            src = hit["_source"]
            nick = hit.get("highlight", {}).get("nickname", [src["nickname"]])[0]
            results.append({"type": "member", "id": src["user_no"], "nickname": nick})
            
        return {"ok": True, "results": results}
    except Exception as e:
        return {"ok": False, "error": str(e)}

def _im_es_index_room(room_id: str, title: str, kind: str):
    es = get_es()
    if not es:
        return
    try:
        # Simple pinyin initials generation (needs pypinyin if available, else skip)
        pinyin = "".join([c[0] for c in title if "\u4e00" <= c <= "\u9fa5"]).lower()
        es.index(
            index="im_rooms",
            id=room_id,
            body={
                "room_id": room_id,
                "title": title,
                "title_pinyin": pinyin,
                "kind": kind,
            },
        )
    except Exception:
        pass


def _im_es_index_member(user_no: int, nickname: str, dept: str = "", emp_no: str = ""):
    es = get_es()
    if not es:
        return
    try:
        pinyin = "".join([c[0] for c in nickname if "\u4e00" <= c <= "\u9fa5"]).lower()
        es.index(
            index="im_members",
            id=str(user_no),
            body={
                "user_no": user_no,
                "nickname": nickname,
                "nickname_pinyin": pinyin,
                "dept": dept,
                "emp_no": emp_no,
            },
        )
    except Exception:
        pass


def im_room_dissolve(db_path: str, token: str, room_id: str) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}

    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "missing_room_id"}

    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        # Check permissions
        # Owners: 云俟圣, 云俟神. Admin: 云端管理员
        cur = conn.execute(
            "SELECT nickname FROM im_profiles WHERE user_no=? LIMIT 1", (user_no,)
        )
        row_u = cur.fetchone()
        nick = str(row_u[0] or "") if row_u else ""

        is_special_owner = nick in ["云俟圣", "云俟神"]
        is_special_admin = nick == "云端管理员"

        cur = conn.execute(
            "SELECT role FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1",
            (rid, user_no),
        )
        row_m = cur.fetchone()
        role = str(row_m[0] or "") if row_m else ""

        if not (is_special_owner or is_special_admin or role == "owner"):
            return {"ok": False, "error": "forbidden"}

        conn.execute("BEGIN IMMEDIATE;")
        conn.execute("DELETE FROM im_rooms WHERE room_id=?", (rid,))
        conn.execute("DELETE FROM im_room_members WHERE room_id=?", (rid,))
        conn.execute("DELETE FROM im_messages WHERE room_id=?", (rid,))
        conn.commit()

    # Task 5: ES Remove
    try:
        es = get_es()
        if es:
            es.delete(index="im_rooms", id=rid, ignore=[404])
    except Exception:
        pass

    return {"ok": True}


def im_join_room(db_path: str, token: str, room_id: str | None) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "missing_room_id"}
    t = now_iso()
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        cur = conn.execute("SELECT kind, title, COALESCE(member_limit,0) FROM im_rooms WHERE room_id=? LIMIT 1", (rid,))
        row = cur.fetchone()
        if not row:
            conn.commit()
            return {"ok": False, "error": "room_not_found"}
        kind = str(row[0] or "")
        title = str(row[1] or "")
        try:
            member_limit = int(row[2] or 0)
        except Exception:
            member_limit = 0
        if kind != "group":
            conn.commit()
            return {"ok": False, "error": "not_group_room"}
        cur = conn.execute("SELECT 1 FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1", (rid, int(user_no)))
        if cur.fetchone():
            conn.commit()
            return {"ok": True, "room": {"room_id": rid, "kind": kind, "title": title}}
        if member_limit > 0:
            cur = conn.execute("SELECT COUNT(*) FROM im_room_members WHERE room_id=?", (rid,))
            rowc = cur.fetchone()
            try:
                cnt = int((rowc or [0])[0] or 0)
            except Exception:
                cnt = 0
            if cnt >= member_limit:
                if rid.startswith(_IM_PUBLIC_ROOM_PREFIX):
                    try:
                        pub_room = _im_pick_or_create_public_room(conn)
                        new_rid = str(pub_room.get("room_id") or "").strip()
                        new_title = str(pub_room.get("title") or "").strip()
                        if new_rid:
                            conn.execute(
                                "INSERT OR IGNORE INTO im_room_members(room_id, user_no, role, joined_at) VALUES(?,?,?,?)",
                                (new_rid, int(user_no), "member", t),
                            )
                            conn.commit()
                            return {
                                "ok": True,
                                "room": {"room_id": new_rid, "kind": "group", "title": new_title or new_rid},
                                "redirected_from": rid,
                            }
                    except Exception:
                        pass
                conn.commit()
                return {"ok": False, "error": "room_full", "room_id": rid, "member_limit": int(member_limit)}
        conn.execute(
            "INSERT OR IGNORE INTO im_room_members(room_id, user_no, role, joined_at) VALUES(?,?,?,?)",
            (rid, int(user_no), "member", t),
        )
        conn.commit()
    return {"ok": True, "room": {"room_id": rid, "kind": kind, "title": title}}


def im_room_invite(db_path: str, token: str, room_id: str | None, peer_user_no: int | None) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "missing_room_id"}
    try:
        p_no = int(peer_user_no or 0)
    except Exception:
        return {"ok": False, "error": "invalid_peer_user_no"}
    if not p_no:
        return {"ok": False, "error": "missing_peer_user_no"}
    t = now_iso()
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        # Verify room exists and is a group
        cur = conn.execute("SELECT kind, COALESCE(member_limit,0) FROM im_rooms WHERE room_id=? LIMIT 1", (rid,))
        row = cur.fetchone()
        if not row or str(row[0]) != "group":
            conn.commit()
            return {"ok": False, "error": "not_group_room"}
        try:
            member_limit = int(row[1] or 0)
        except Exception:
            member_limit = 0
        # Verify requester is a member
        cur = conn.execute("SELECT role FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1", (rid, int(user_no)))
        rowm = cur.fetchone()
        room_role = str(rowm[0] or "").strip() if rowm else ""
        if not rowm:
            conn.commit()
            return {"ok": False, "error": "forbidden"}
        allow = False
        if room_role in ("owner", "admin"):
            allow = True
        else:
            try:
                cur = conn.execute("SELECT COALESCE(teach_role,'') FROM im_profiles WHERE user_no=? LIMIT 1", (int(user_no),))
                rowp = cur.fetchone()
                teach_role = str((rowp or [""])[0] or "").strip() or _IM_TEACH_ROLE_DEFAULT
            except Exception:
                teach_role = _IM_TEACH_ROLE_DEFAULT
            if teach_role in _IM_CREATE_ROOM_TEACH_ROLES:
                allow = True
        if not allow:
            conn.commit()
            return {"ok": False, "error": "forbidden"}
        cur = conn.execute("SELECT 1 FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1", (rid, p_no))
        if cur.fetchone():
            conn.commit()
            return {"ok": True}
        if member_limit > 0:
            cur = conn.execute("SELECT COUNT(*) FROM im_room_members WHERE room_id=?", (rid,))
            rowc = cur.fetchone()
            try:
                cnt = int((rowc or [0])[0] or 0)
            except Exception:
                cnt = 0
            if cnt >= member_limit:
                conn.commit()
                return {"ok": False, "error": "room_full", "room_id": rid, "member_limit": int(member_limit)}
        # Add the peer
        conn.execute(
            "INSERT OR IGNORE INTO im_room_members(room_id, user_no, role, joined_at) VALUES(?,?,?,?)",
            (rid, p_no, "member", t),
        )
        conn.commit()
    return {"ok": True}


def im_room_create(db_path: str, token: str, title: str | None) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    t = title or "新群聊"
    rid = "group-" + uuid.uuid4().hex[:12]
    now = now_iso()
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        prof = _im_ensure_profile(conn, int(user_no))
        teach_role = str((prof or {}).get("teach_role") or "").strip() or _IM_TEACH_ROLE_DEFAULT
        if teach_role not in _IM_CREATE_ROOM_TEACH_ROLES:
            conn.commit()
            return {"ok": False, "error": "forbidden_create_room"}
        if teach_role == _IM_TEACH_ROLE_INNER:
            cur = conn.execute(
                "SELECT COUNT(*) FROM im_rooms WHERE kind='group' AND status='active' AND owner_user_no=? AND COALESCE(customer_ref,'') <> 'public'",
                (int(user_no),),
            )
            rowc = cur.fetchone()
            try:
                n = int((rowc or [0])[0] or 0)
            except Exception:
                n = 0
            if n >= int(_IM_INNER_ROOM_QUOTA):
                conn.commit()
                return {"ok": False, "error": "room_quota_exceeded", "room_quota": int(_IM_INNER_ROOM_QUOTA)}
        conn.execute(
            "INSERT INTO im_rooms(room_id, kind, title, created_at, status, customer_ref, owner_user_no, member_limit, updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
            (
                rid,
                "group",
                t,
                now,
                "active",
                ("inner" if teach_role == _IM_TEACH_ROLE_INNER else ""),
                int(user_no),
                (int(_IM_INNER_ROOM_MEMBER_LIMIT) if teach_role == _IM_TEACH_ROLE_INNER else int(_IM_PUBLIC_ROOM_MEMBER_LIMIT)),
                now,
            ),
        )
        conn.execute(
            "INSERT INTO im_room_members(room_id, user_no, role, joined_at) VALUES(?,?,?,?)",
            (rid, int(user_no), "owner", now),
        )
        conn.commit()
    return {"ok": True, "room": {"room_id": rid, "kind": "group", "title": t}}


def im_room_members(db_path: str, token: str, room_id: str | None) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "missing_room_id"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        try:
            conn.execute("BEGIN IMMEDIATE;")
            _im_ensure_profile(conn, int(user_no))
            _im_touch_last_seen(conn, int(user_no))
            conn.commit()
        except Exception:
            try:
                conn.commit()
            except Exception:
                pass
        cur0 = conn.execute(
            "SELECT 1 FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1",
            (rid, int(user_no)),
        )
        if not cur0.fetchone():
            return {"ok": False, "error": "forbidden"}
        cur = conn.execute(
            """
            SELECT m.user_no, m.role, m.joined_at,
                   p.nickname, p.level, p.level_major, p.level_layer, p.last_seen_at,
                   gm.mute_end_time
            FROM im_room_members m
            LEFT JOIN im_profiles p ON p.user_no = m.user_no
            LEFT JOIN group_mute gm ON gm.room_id = m.room_id AND gm.user_no = m.user_no
            WHERE m.room_id=?
            ORDER BY m.joined_at ASC
            """,
            (rid,),
        )
        rows = cur.fetchall() or []
    members = []
    now_ts = datetime.now(timezone.utc).timestamp()
    for r in rows:
        uno = int(r[0] or 0)
        mute_end = str(r[8] or "").strip()
        mute_ts = _iso_to_ts(mute_end) if mute_end else None
        is_muted = bool(mute_ts and mute_ts > now_ts)
        prof = {
            "user_no": uno,
            "nickname": str(r[3] or "").strip(),
            "level": str(r[4] or "").strip(),
            "level_major": str(r[5] or "").strip(),
            "level_layer": int(r[6] or 1),
            "last_seen_at": str(r[7] or "").strip(),
            "is_muted": is_muted,
            "mute_until": mute_end,
        }
        prof["display_name"] = _im_profile_display_name(prof)
        members.append(
            {
                "user_no": uno,
                "role": str(r[1] or "").strip(),
                "joined_at": str(r[2] or "").strip(),
                "profile": prof,
            }
        )
    return {"ok": True, "room_id": rid, "members": members}


def im_open_dm(db_path: str, token: str, peer_user_no: int | None, peer_nickname: str | None) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}

    try:
        peer_no = int(peer_user_no or 0)
    except Exception:
        peer_no = 0
    peer_nick = str(peer_nickname or "").strip()

    def _is_transient_db_error(e: Exception) -> bool:
        try:
            if not isinstance(e, sqlite3.OperationalError):
                return False
            msg = str(e).lower()
            return ("database is locked" in msg) or ("database is busy" in msg) or ("locked" in msg)
        except Exception:
            return False

    last_err: Exception | None = None
    for attempt in range(4):
        try:
            with sqlite3.connect(db_path) as conn:
                try:
                    conn.execute("PRAGMA busy_timeout=5000;")
                except Exception:
                    pass
                ensure_tables(conn)
                if not peer_no and peer_nick:
                    cur0 = conn.execute("SELECT user_no FROM im_profiles WHERE nickname=? LIMIT 1", (peer_nick,))
                    row0 = cur0.fetchone()
                    if row0:
                        try:
                            peer_no = int(row0[0] or 0)
                        except Exception:
                            peer_no = 0
            if not peer_no:
                return {"ok": False, "error": "peer_not_found"}
            if int(peer_no) == int(user_no):
                return {"ok": False, "error": "invalid_peer"}

            with sqlite3.connect(db_path) as conn:
                try:
                    conn.execute("PRAGMA busy_timeout=5000;")
                except Exception:
                    pass
                ensure_tables(conn)
                cur_f = conn.execute(
                    "SELECT status FROM friends WHERE user_no=? AND friend_user_no=? LIMIT 1",
                    (int(user_no), int(peer_no)),
                )
                row_f = cur_f.fetchone()
                if not row_f or str(row_f[0] or "") != "accepted":
                    return {"ok": False, "error": "not_friends"}

            a = int(min(int(user_no), int(peer_no)))
            b = int(max(int(user_no), int(peer_no)))
            rid = f"dm-{a}-{b}"
            t = now_iso()
            with sqlite3.connect(db_path) as conn:
                try:
                    conn.execute("PRAGMA busy_timeout=5000;")
                except Exception:
                    pass
                ensure_tables(conn)
                conn.execute("BEGIN IMMEDIATE;")
                _im_ensure_profile(conn, int(user_no))
                _im_touch_last_seen(conn, int(user_no))
                cur = conn.execute("SELECT kind, title FROM im_rooms WHERE room_id=? LIMIT 1", (rid,))
                row = cur.fetchone()
                if not row:
                    conn.execute(
                        "INSERT INTO im_rooms(room_id, kind, title, created_at) VALUES(?,?,?,?)",
                        (rid, "dm", "私聊", t),
                    )
                conn.execute(
                    "INSERT OR IGNORE INTO im_room_members(room_id, user_no, role, joined_at) VALUES(?,?,?,?)",
                    (rid, int(user_no), "member", t),
                )
                conn.execute(
                    "INSERT OR IGNORE INTO im_room_members(room_id, user_no, role, joined_at) VALUES(?,?,?,?)",
                    (rid, int(peer_no), "member", t),
                )
                peer_profile = _im_ensure_profile(conn, int(peer_no))
                conn.commit()

            return {
                "ok": True,
                "room": {"room_id": rid, "kind": "dm", "title": "私聊"},
                "peer": {
                    "user_no": int(peer_no),
                    "nickname": str(peer_profile.get("nickname") or "").strip(),
                    "level": str(peer_profile.get("level") or "").strip(),
                    "level_major": str(peer_profile.get("level_major") or "").strip(),
                    "level_layer": int(peer_profile.get("level_layer") or 1),
                    "last_seen_at": str(peer_profile.get("last_seen_at") or "").strip(),
                    "display_name": _im_profile_display_name(peer_profile),
                },
            }
        except Exception as e:
            last_err = e
            if _is_transient_db_error(e) and attempt < 3:
                try:
                    time.sleep(0.08 * (attempt + 1))
                except Exception:
                    pass
                continue
            return {"ok": False, "error": str(e)}
    return {"ok": False, "error": str(last_err or "unknown_error")}


def im_get_profile(db_path: str, token: str) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        profile = _im_ensure_profile(conn, int(user_no))
        _im_touch_last_seen(conn, int(user_no))
        conn.commit()
    return {
        "ok": True,
        "profile": {
            "user_no": int(user_no),
            "nickname": str(profile.get("nickname") or "").strip(),
            "level": str(profile.get("level") or "").strip(),
            "level_major": str(profile.get("level_major") or "").strip(),
            "level_layer": int(profile.get("level_layer") or 1),
            "teach_role": str(profile.get("teach_role") or "").strip() or _IM_TEACH_ROLE_DEFAULT,
            "last_seen_at": str(profile.get("last_seen_at") or "").strip(),
            "display_name": _im_profile_display_name(profile),
        },
    }


def im_presence_beat(db_path: str, token: str) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    t = now_iso()
    rooms: list[str] = []
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        try:
            conn.execute("BEGIN IMMEDIATE;")
            _im_ensure_profile(conn, int(user_no))
            t = _im_touch_last_seen(conn, int(user_no))
            try:
                cur = conn.execute("SELECT room_id FROM im_room_members WHERE user_no=?", (int(user_no),))
                rooms = [str(r[0] or "").strip() for r in (cur.fetchall() or []) if str(r[0] or "").strip()]
            except Exception:
                rooms = []
            conn.commit()
        except Exception:
            try:
                conn.commit()
            except Exception:
                pass
    try:
        if _IM_WS_HUB and rooms and t:
            for rid in rooms:
                try:
                    _IM_WS_HUB.publish_presence(rid, int(user_no), str(t))
                except Exception:
                    pass
    except Exception:
        pass
    return {"ok": True, "user_no": int(user_no), "last_seen_at": str(t)}


def im_set_profile(db_path: str, token: str, nickname: str | None) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    no = int(user_no)
    nick_base = _im_sanitize_nickname_base(str(nickname or ""), no)
    t = now_iso()
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        try:
            conn.execute("BEGIN IMMEDIATE;")
            cur_profile = _im_ensure_profile(conn, no)
            cur = conn.execute("SELECT user_no FROM im_profiles WHERE nickname=? LIMIT 1", (nick_base,))
            row = cur.fetchone()
            if row and int(row[0]) != no:
                conn.commit()
                return {"ok": False, "error": "nickname_taken"}
            conn.execute(
                "UPDATE im_profiles SET nickname=?, updated_at=? WHERE user_no=?",
                (nick_base, t, no),
            )
            cur_profile = dict(cur_profile)
            cur_profile["nickname"] = nick_base
            conn.commit()
        except sqlite3.IntegrityError:
            try:
                conn.commit()
            except Exception:
                pass
            return {"ok": False, "error": "nickname_taken"}
        except Exception as e:
            try:
                conn.commit()
            except Exception:
                pass
            return {"ok": False, "error": "profile_update_failed", "detail": str(e)[:200]}
    profile = {"user_no": no, "nickname": nick_base, "level": str(cur_profile.get("level") or "").strip()}
    if isinstance(cur_profile, dict):
        profile["level_major"] = cur_profile.get("level_major")
        profile["level_layer"] = cur_profile.get("level_layer")
    return {
        "ok": True,
        "profile": {
            "user_no": no,
            "nickname": nick_base,
            "level": str(profile.get("level") or "").strip(),
            "level_major": str(profile.get("level_major") or "").strip(),
            "level_layer": int(profile.get("level_layer") or 1),
            "teach_role": str((cur_profile or {}).get("teach_role") or "").strip() or _IM_TEACH_ROLE_DEFAULT,
            "display_name": _im_profile_display_name(profile),
        },
    }

def im_pledge_accept(db_path: str, token: str, pledge_ver: str | None) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    ver = str(pledge_ver or "").strip() or "v1"
    if len(ver) > 40:
        ver = ver[:40]
    t = now_iso()
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        prof = _im_ensure_profile(conn, int(user_no))
        cur = conn.execute(
            "SELECT COALESCE(teach_role,''), COALESCE(pledge_ver,''), COALESCE(pledge_accepted_at,'') FROM im_profiles WHERE user_no=? LIMIT 1",
            (int(user_no),),
        )
        row = cur.fetchone() or ("", "", "")
        cur_role = str(row[0] or "").strip() or _IM_TEACH_ROLE_DEFAULT
        cur_ver = str(row[1] or "").strip()
        cur_at = str(row[2] or "").strip()
        if cur_role not in (_IM_TEACH_ROLE_DEFAULT, _IM_TEACH_ROLE_INNER):
            conn.commit()
            return {"ok": True, "teach_role": cur_role, "pledge_ver": cur_ver, "pledge_accepted_at": cur_at}
        if cur_role == _IM_TEACH_ROLE_DEFAULT:
            conn.execute(
                "UPDATE im_profiles SET teach_role=?, teach_role_set_by=?, teach_role_set_at=?, pledge_ver=?, pledge_accepted_at=?, muted_until='', chat_last_at='', updated_at=? WHERE user_no=?",
                (_IM_TEACH_ROLE_INNER, "pledge", t, ver, t, t, int(user_no)),
            )
        else:
            conn.execute(
                "UPDATE im_profiles SET teach_role=?, teach_role_set_by=?, teach_role_set_at=?, pledge_ver=?, pledge_accepted_at=?, updated_at=? WHERE user_no=?",
                (_IM_TEACH_ROLE_INNER, "pledge", t, ver, t, t, int(user_no)),
            )
        conn.commit()
    return {"ok": True, "teach_role": _IM_TEACH_ROLE_INNER, "pledge_ver": ver, "pledge_accepted_at": t, "user_no": int(user_no)}


def _im_fetch_messages(conn: sqlite3.Connection, room_id: str, after_id: int, before_id: int, limit: int) -> list[dict]:
    rid = str(room_id or "").strip()
    if not rid:
        return []
    limit = max(1, min(200, int(limit)))
    after_id = int(after_id) if after_id is not None else 0
    before_id = int(before_id) if before_id is not None else 0
    if before_id > 0:
        cur = conn.execute(
            """
            SELECT m.id, m.room_id, m.from_user_no, m.client_msg_id, m.type, m.payload_json, m.created_at,
                   p.nickname, p.level, p.level_major, p.level_layer
            FROM im_messages m
            LEFT JOIN im_profiles p ON p.user_no = m.from_user_no
            WHERE m.room_id=? AND m.id < ?
            ORDER BY id DESC
            LIMIT ?
            """,
            (rid, int(before_id), int(limit)),
        )
    else:
        cur = conn.execute(
            """
            SELECT m.id, m.room_id, m.from_user_no, m.client_msg_id, m.type, m.payload_json, m.created_at,
                   p.nickname, p.level, p.level_major, p.level_layer
            FROM im_messages m
            LEFT JOIN im_profiles p ON p.user_no = m.from_user_no
            WHERE m.room_id=? AND m.id > ?
            ORDER BY id ASC
            LIMIT ?
            """,
            (rid, int(after_id), int(limit)),
        )
    out = []
    cached_profiles: dict[int, dict] = {}
    rows = cur.fetchall() or []
    if before_id > 0:
        rows = list(reversed(rows))
    redacted: set[int] = set()
    try:
        ids = [int(r[0]) for r in rows if r and r[0] is not None]
        ids = [i for i in ids if i > 0]
        if ids:
            ph = ",".join(["?"] * len(ids))
            cur2 = conn.execute(f"SELECT msg_id FROM im_redactions WHERE room_id=? AND msg_id IN ({ph})", tuple([rid] + ids))
            redacted = {int(r2[0]) for r2 in (cur2.fetchall() or []) if r2 and r2[0] is not None}
    except Exception:
        redacted = set()

    for row in rows:
        msg_id = int(row[0])
        if msg_id in redacted:
            continue
        frm = int(row[2])
        client_msg_id = str(row[3] or "").strip()
        tp = str(row[4] or "").strip()
        nick = str(row[7] or "").strip()
        level = str(row[8] or "").strip()
        level_major = str(row[9] or "").strip()
        try:
            level_layer = int(row[10] or 1)
        except Exception:
            level_layer = 1
        if not nick:
            nick = "专家" + str(frm)
        prof = cached_profiles.get(frm)
        if not prof:
            try:
                prof = _im_ensure_profile(conn, frm)
            except Exception:
                prof = {
                    "user_no": frm,
                    "nickname": nick,
                    "level": level,
                    "level_major": level_major,
                    "level_layer": level_layer,
                }
            cached_profiles[frm] = prof
        nick = str(prof.get("nickname") or nick).strip() or nick
        level = str(prof.get("level") or level).strip()
        level_major = str(prof.get("level_major") or level_major).strip()
        try:
            level_layer = int(prof.get("level_layer") or level_layer or 1)
        except Exception:
            level_layer = int(level_layer or 1)
        try:
            payload = json.loads(str(row[5] or "").strip() or "{}")
        except Exception:
            payload = {}
        out.append(
            {
                "id": msg_id,
                "room_id": str(row[1] or "").strip(),
                "from": {
                    "user_no": frm,
                    "nickname": nick,
                    "level": level,
                    "level_major": level_major,
                    "level_layer": int(level_layer or 1),
                    "display_name": _im_profile_display_name(
                        {"user_no": frm, "nickname": nick, "level": level, "level_major": level_major, "level_layer": level_layer}
                    ),
                },
                "type": tp,
                "created_at": str(row[6] or "").strip(),
                "payload": payload if isinstance(payload, dict) else {},
                "client_msg_id": client_msg_id,
            }
        )
    return out


def admin_im_set_level(db_path: str, user_no: int | None, major: str | None, layer: int | None, mode: str | None) -> dict:
    if user_no is None:
        return {"ok": False, "error": "missing_user_no"}
    try:
        no = int(user_no)
    except Exception:
        return {"ok": False, "error": "invalid_user_no"}
    if no <= 0:
        return {"ok": False, "error": "invalid_user_no"}
    md = str(mode or "").strip().lower()
    if md not in ("", "admin", "auto"):
        return {"ok": False, "error": "invalid_mode"}
    if md == "auto":
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            conn.execute("BEGIN IMMEDIATE;")
            p = _im_ensure_profile(conn, no)
            major2, layer2, level2 = _im_compute_auto_level(conn, no)
            t = now_iso()
            try:
                conn.execute(
                    "UPDATE im_profiles SET level=?, level_mode='auto', level_major=?, level_layer=?, level_set_by='', level_set_at='', updated_at=? WHERE user_no=?",
                    (level2, major2, int(layer2), t, no),
                )
            except Exception:
                pass
            conn.commit()
            p2 = dict(p)
            p2["level"] = level2
            p2["level_mode"] = "auto"
            p2["level_major"] = major2
            p2["level_layer"] = int(layer2)
        return {"ok": True, "profile": {"user_no": no, "nickname": str(p2.get("nickname") or "").strip(), "level": level2, "level_major": major2, "level_layer": int(layer2)}}

    mj = str(major or "").strip()
    if mj not in _IM_CULTIVATION_MAJORS:
        return {"ok": False, "error": "invalid_major"}
    try:
        ly = int(layer or 1)
    except Exception:
        ly = 1
    ly = max(1, min(12, ly))
    level_text = _im_level_text(mj, ly)
    t = now_iso()
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        try:
            conn.execute("BEGIN IMMEDIATE;")
            p = _im_ensure_profile(conn, no)
            conn.execute(
                "UPDATE im_profiles SET level=?, level_mode='admin', level_major=?, level_layer=?, level_set_by='admin', level_set_at=?, updated_at=? WHERE user_no=?",
                (level_text, mj, int(ly), t, t, no),
            )
            conn.commit()
        except Exception as e:
            try:
                conn.commit()
            except Exception:
                pass
            return {"ok": False, "error": "level_update_failed", "detail": str(e)[:200]}
    return {
        "ok": True,
        "profile": {
            "user_no": no,
            "nickname": str(p.get("nickname") or "").strip(),
            "level": level_text,
            "level_major": mj,
            "level_layer": int(ly),
        },
    }


def im_get_messages(
    db_path: str, token: str, room_id: str, after_id: int | None, before_id: int | None, limit: int | None
) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "missing_room_id"}
    after_id = int(after_id or 0)
    before_id = int(before_id or 0)
    limit = int(limit or 100)
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        cur = conn.execute(
            "SELECT 1 FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1",
            (rid, int(user_no)),
        )
        if not cur.fetchone():
            return {"ok": False, "error": "forbidden"}
        try:
            curh = conn.execute("SELECT COALESCE(history_ver, 1) FROM im_rooms WHERE room_id=? LIMIT 1", (rid,))
            rowh = curh.fetchone()
            history_ver = int(rowh[0] or 1) if rowh else 1
        except Exception:
            history_ver = 1
        msgs = _im_fetch_messages(conn, rid, after_id, before_id, limit)
        
        # Fetch pending friend requests for this user
        cur_fr = conn.execute(
            """
            SELECT f.user_no, p.nickname 
            FROM friends f
            LEFT JOIN im_profiles p ON p.user_no = f.user_no
            WHERE f.friend_user_no = ? AND f.status = 'pending'
            """,
            (int(user_no),)
        )
        friend_reqs = [{"user_no": r[0], "nickname": r[1] or f"User {r[0]}"} for r in cur_fr.fetchall()]

    last_id = msgs[-1]["id"] if msgs else int(after_id)
    first_id = msgs[0]["id"] if msgs else int(before_id) if before_id > 0 else int(after_id)
    return {
        "ok": True,
        "room_id": rid,
        "messages": msgs,
        "friend_requests": friend_reqs,
        "history_ver": int(history_ver),
        "after_id": int(after_id),
        "before_id": int(before_id),
        "first_id": int(first_id),
        "last_id": int(last_id),
        "self_user_no": int(user_no)
    }


def im_longpoll(db_path: str, token: str, room_id: str, after_id: int | None, timeout_sec: float | None) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "missing_room_id"}
    after_id = int(after_id or 0)
    try:
        timeout = float(timeout_sec) if timeout_sec is not None else 25.0
    except Exception:
        timeout = 25.0
    timeout = max(1.0, min(30.0, timeout))

    deadline = time.time() + timeout
    while True:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            cur = conn.execute(
                "SELECT 1 FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1",
                (rid, int(user_no)),
            )
            if not cur.fetchone():
                return {"ok": False, "error": "forbidden"}
            try:
                curh = conn.execute("SELECT COALESCE(history_ver, 1) FROM im_rooms WHERE room_id=? LIMIT 1", (rid,))
                rowh = curh.fetchone()
                history_ver = int(rowh[0] or 1) if rowh else 1
            except Exception:
                history_ver = 1
            msgs = _im_fetch_messages(conn, rid, after_id, 0, 200)
            
            # Fetch pending friend requests for this user
            cur_fr = conn.execute(
                """
                SELECT f.user_no, p.nickname 
                FROM friends f
                LEFT JOIN im_profiles p ON p.user_no = f.user_no
                WHERE f.friend_user_no = ? AND f.status = 'pending'
                """,
                (int(user_no),)
            )
            friend_reqs = [{"user_no": r[0], "nickname": r[1] or f"User {r[0]}"} for r in cur_fr.fetchall()]
            
            if msgs or friend_reqs:
                last_id = msgs[-1]["id"] if msgs else after_id
                return {
                    "ok": True, 
                    "room_id": rid, 
                    "messages": msgs, 
                    "friend_requests": friend_reqs,
                    "history_ver": int(history_ver),
                    "after_id": int(after_id), 
                    "last_id": int(last_id)
                }

        remaining = deadline - time.time()
        if remaining <= 0:
            return {"ok": True, "room_id": rid, "messages": [], "after_id": int(after_id), "last_id": int(after_id), "history_ver": int(history_ver)}

        cond = _im_room_cond(rid)
        try:
            with cond:
                cond.wait(timeout=min(remaining, 2.5))
        except Exception:
            time.sleep(min(remaining, 0.4))


def friend_request(db_path: str, token: str, friend_user_no: int) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None: return {"ok": False, "error": "unauthorized"}
    if int(user_no) == int(friend_user_no): return {"ok": False, "error": "cannot_add_self"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        t = now_iso()
        conn.execute(
            "INSERT OR REPLACE INTO friends (user_no, friend_user_no, status, created_at, updated_at) VALUES (?, ?, 'pending', ?, ?)",
            (int(user_no), int(friend_user_no), t, t)
        )
    return {"ok": True}

def friend_accept(db_path: str, token: str, friend_user_no: int) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None: return {"ok": False, "error": "unauthorized"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        t = now_iso()
        cur = conn.execute("SELECT status FROM friends WHERE user_no=? AND friend_user_no=?", (int(friend_user_no), int(user_no)))
        row = cur.fetchone()
        if not row: return {"ok": False, "error": "no_request"}
        conn.execute("INSERT OR REPLACE INTO friends (user_no, friend_user_no, status, created_at, updated_at) VALUES (?, ?, 'accepted', ?, ?)", (int(user_no), int(friend_user_no), t, t))
        conn.execute("UPDATE friends SET status='accepted', updated_at=? WHERE user_no=? AND friend_user_no=?", (t, int(friend_user_no), int(user_no)))
    return {"ok": True}

def friend_deny(db_path: str, token: str, friend_user_no: int) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None: return {"ok": False, "error": "unauthorized"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("DELETE FROM friends WHERE user_no=? AND friend_user_no=? AND status='pending'", (int(friend_user_no), int(user_no)))
    return {"ok": True}

def friend_list(db_path: str, token: str) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None: return {"ok": False, "error": "unauthorized"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        cur = conn.execute(
            """
            SELECT f.friend_user_no, p.nickname, p.level, f.status 
            FROM friends f
            LEFT JOIN im_profiles p ON f.friend_user_no = p.user_no
            WHERE f.user_no = ? AND f.status = 'accepted'
            ORDER BY p.nickname ASC
            """,
            (int(user_no),)
        )
        friends = []
        for r in cur.fetchall():
            friends.append({"user_no": r[0], "nickname": r[1] or f"User {r[0]}", "level": r[2] or "", "status": r[3]})
    return {"ok": True, "friends": friends}

def friend_remove(db_path: str, token: str, friend_user_no: int) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None: return {"ok": False, "error": "unauthorized"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        conn.execute("DELETE FROM friends WHERE (user_no=? AND friend_user_no=?) OR (user_no=? AND friend_user_no=?)", 
                     (int(user_no), int(friend_user_no), int(friend_user_no), int(user_no)))
    return {"ok": True}

def group_kick(db_path: str, token: str, room_id: str, target_user_no: int) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None: return {"ok": False, "error": "unauthorized"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        cur = conn.execute("SELECT role FROM im_room_members WHERE room_id=? AND user_no=?", (room_id, int(user_no)))
        row = cur.fetchone()
        if not row or row[0] not in ('owner', 'admin'): return {"ok": False, "error": "forbidden"}
        conn.execute("DELETE FROM im_room_members WHERE room_id=? AND user_no=?", (room_id, int(target_user_no)))
    _im_insert_message(db_path, room_id, int(target_user_no), "session_event", {"event": "leave", "user_no": int(target_user_no)})
    cond = _im_room_cond(room_id)
    with cond: cond.notify_all()
    try:
        if _IM_WS_HUB: _IM_WS_HUB.publish(room_id, {"id": 0, "room_id": room_id, "from_user_no": int(target_user_no), "type": "session_event", "payload_json": json.dumps({"event": "leave", "user_no": int(target_user_no)}), "created_at": now_iso()})
    except Exception: pass
    return {"ok": True}

def group_mute(db_path: str, token: str, room_id: str, target_user_no: int, duration_sec: int) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None: return {"ok": False, "error": "unauthorized"}
    with sqlite3.connect(db_path) as conn:
        ensure_tables(conn)
        cur = conn.execute("SELECT role FROM im_room_members WHERE room_id=? AND user_no=?", (room_id, int(user_no)))
        row = cur.fetchone()
        if not row or row[0] not in ('owner', 'admin'): return {"ok": False, "error": "forbidden"}
        try:
            dur = int(duration_sec)
        except Exception:
            dur = 0
        if dur <= 0:
            conn.execute("DELETE FROM group_mute WHERE room_id=? AND user_no=?", (room_id, int(target_user_no)))
            return {"ok": True, "muted_until": ""}
        mute_until_dt = (datetime.now(timezone.utc) + timedelta(seconds=dur)).astimezone(timezone(timedelta(hours=8)))
        mute_until = mute_until_dt.isoformat()
        conn.execute(
            "INSERT OR REPLACE INTO group_mute (room_id, user_no, mute_end_time, operator_user_no) VALUES (?, ?, ?, ?)",
            (room_id, int(target_user_no), mute_until, int(user_no))
        )
    return {"ok": True, "muted_until": mute_until}

def im_send(db_path: str, token: str, room_id: str, msg_type: str, payload: dict) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "missing_room_id"}

    tp = str(msg_type or "").strip()
    if tp not in ("text", "bazi_snapshot", "session_event", "isa_live", "isa_recording"):
        return {"ok": False, "error": "invalid_type"}
    if not isinstance(payload, dict):
        payload = {}

    now_ts = datetime.now(timezone.utc).timestamp()
    now_iso_s = now_iso()
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            conn.execute("BEGIN IMMEDIATE;")
            _im_ensure_profile(conn, int(user_no))
            cur = conn.execute(
                "SELECT COALESCE(muted_until,''), COALESCE(banned_until,''), COALESCE(chat_last_at,''), COALESCE(teach_role,'') FROM im_profiles WHERE user_no=? LIMIT 1",
                (int(user_no),),
            )
            rowp = cur.fetchone() or ("", "", "", "")
            muted_until = str(rowp[0] or "").strip()
            banned_until = str(rowp[1] or "").strip()
            chat_last_at = str(rowp[2] or "").strip()
            teach_role = str(rowp[3] or "").strip() or _IM_TEACH_ROLE_DEFAULT

            if banned_until:
                ban_ts = _iso_to_ts(banned_until)
                if ban_ts and ban_ts > now_ts:
                    conn.commit()
                    return {"ok": False, "error": "forbidden", "reason": "banned", "banned_until": banned_until}
                try:
                    conn.execute("UPDATE im_profiles SET banned_until='', updated_at=? WHERE user_no=?", (now_iso_s, int(user_no)))
                except Exception:
                    pass
            if muted_until:
                mute_ts = _iso_to_ts(muted_until)
                if mute_ts and mute_ts > now_ts:
                    conn.commit()
                    return {"ok": False, "error": "forbidden", "reason": "muted", "muted_until": muted_until}
                try:
                    conn.execute("UPDATE im_profiles SET muted_until='', updated_at=? WHERE user_no=?", (now_iso_s, int(user_no)))
                except Exception:
                    pass

            cur = conn.execute(
                "SELECT mute_end_time FROM group_mute WHERE room_id=? AND user_no=? LIMIT 1",
                (rid, int(user_no)),
            )
            row = cur.fetchone()
            if row:
                mute_end = str(row[0] or "").strip()
                mute_ts = _iso_to_ts(mute_end)
                if mute_ts and mute_ts > now_ts:
                    conn.commit()
                    return {"ok": False, "error": "forbidden", "muted_until": mute_end}
                if mute_end:
                    try:
                        conn.execute("DELETE FROM group_mute WHERE room_id=? AND user_no=?", (rid, int(user_no)))
                    except Exception:
                        pass

            if teach_role == _IM_TEACH_ROLE_DEFAULT and tp in ("text", "bazi_snapshot"):
                last_ts = _iso_to_ts(chat_last_at) if chat_last_at else None
                if last_ts and (now_ts - float(last_ts)) < 60.0:
                    retry_after = max(1, int(60.0 - (now_ts - float(last_ts))))
                    conn.commit()
                    return {"ok": False, "error": "rate_limited", "retry_after_sec": int(retry_after)}
                try:
                    conn.execute("UPDATE im_profiles SET chat_last_at=?, updated_at=? WHERE user_no=?", (now_iso_s, now_iso_s, int(user_no)))
                except Exception:
                    pass
            conn.commit()
    except Exception:
        pass
    if tp == "session_event":
        try:
            with sqlite3.connect(db_path) as conn:
                ensure_tables(conn)
                if not _im_can_send_session_event(conn, rid, int(user_no)):
                    return {"ok": False, "error": "forbidden_session_event"}
        except Exception:
            return {"ok": False, "error": "forbidden_session_event"}
        payload2 = _im_normalize_session_event(payload)
        if not payload2:
            return {"ok": False, "error": "invalid_payload"}
        payload = payload2
    if tp in ("isa_live", "isa_recording"):
        try:
            with sqlite3.connect(db_path) as conn:
                ensure_tables(conn)
                if not _im_can_send_session_event(conn, rid, int(user_no)):
                    return {"ok": False, "error": "forbidden_session_event"}
        except Exception:
            return {"ok": False, "error": "forbidden_session_event"}
    msg = _im_insert_message(db_path, rid, int(user_no), tp, payload)
    msg_id = int(msg.get("id") or 0) if isinstance(msg, dict) else 0
    if msg_id <= 0:
        return {"ok": False, "error": "forbidden"}
    t = str(msg.get("created_at") or "").strip() if isinstance(msg, dict) else now_iso()
    last_seen_at = ""
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            conn.execute("BEGIN IMMEDIATE;")
            prof2 = _im_ensure_profile(conn, int(user_no))
            last_seen_at = _im_touch_last_seen(conn, int(user_no))
            try:
                if str((prof2 or {}).get("teach_role") or "").strip() == _IM_TEACH_ROLE_DEFAULT and tp in ("text", "bazi_snapshot"):
                    conn.execute("UPDATE im_profiles SET chat_last_at=?, updated_at=? WHERE user_no=?", (t, t, int(user_no)))
            except Exception:
                pass
            conn.commit()
    except Exception:
        last_seen_at = ""

    cond = _im_room_cond(rid)
    try:
        with cond:
            cond.notify_all()
    except Exception:
        pass

    try:
        if _IM_WS_HUB and isinstance(msg, dict) and msg.get("id"):
            _IM_WS_HUB.publish(rid, msg)
    except Exception:
        pass
    try:
        if _IM_WS_HUB and last_seen_at:
            _IM_WS_HUB.publish_presence(rid, int(user_no), str(last_seen_at))
    except Exception:
        pass

    out = {"ok": True, "id": int(msg_id), "room_id": rid, "created_at": t, "message": msg}
    if last_seen_at:
        out["last_seen_at"] = str(last_seen_at)
    return out


def im_retract_message(db_path: str, token: str, room_id: str, msg_id: object, reason: str | None = None) -> dict:
    user_no = _im_token_user_no(db_path, token)
    if user_no is None:
        return {"ok": False, "error": "unauthorized"}
    rid = str(room_id or "").strip()
    if not rid:
        return {"ok": False, "error": "missing_room_id"}
    try:
        mid = int(msg_id)
    except Exception:
        return {"ok": False, "error": "invalid_msg_id"}
    if mid <= 0:
        return {"ok": False, "error": "invalid_msg_id"}
    rs = str(reason or "").strip() or "user_retract"
    now_dt = datetime.now(timezone.utc)
    now_iso_s = now_dt.isoformat()
    msg_created_at = ""
    msg_type = ""
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            cur = conn.execute(
                "SELECT 1 FROM im_room_members WHERE room_id=? AND user_no=? LIMIT 1",
                (rid, int(user_no)),
            )
            if not cur.fetchone():
                return {"ok": False, "error": "forbidden"}
            cur2 = conn.execute(
                "SELECT from_user_no, type, created_at FROM im_messages WHERE room_id=? AND id=? LIMIT 1",
                (rid, int(mid)),
            )
            row = cur2.fetchone()
            if not row:
                return {"ok": False, "error": "not_found"}
            if int(row[0] or 0) != int(user_no):
                return {"ok": False, "error": "forbidden"}
            msg_type = str(row[1] or "").strip()
            msg_created_at = str(row[2] or "").strip()
    except Exception as e:
        return {"ok": False, "error": str(e)}

    if msg_type in ("session_event",):
        return {"ok": False, "error": "not_retractable"}
    if msg_type not in ("text", "bazi_snapshot"):
        return {"ok": False, "error": "not_retractable"}
    dt = _parse_iso(msg_created_at)
    if dt is None:
        return {"ok": False, "error": "not_retractable"}
    if dt.tzinfo is None:
        dt = dt.replace(tzinfo=timezone.utc)
    age_sec = (now_dt - dt.astimezone(timezone.utc)).total_seconds()
    if age_sec < 0:
        age_sec = 0
    if age_sec > 180.0:
        return {"ok": False, "error": "expired", "expire_sec": 180}

    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            conn.execute("BEGIN IMMEDIATE;")
            conn.execute(
                "INSERT OR REPLACE INTO im_redactions(room_id,msg_id,redacted_at,actor,reason) VALUES(?,?,?,?,?)",
                (rid, int(mid), now_iso_s, "user:" + str(int(user_no)), rs),
            )
            conn.commit()
    except Exception as e:
        return {"ok": False, "error": str(e)}

    now_ms = int(time.time() * 1000)
    hub = _IM_WS_HUB
    msg = None
    try:
        # 构建撤回事件的 payload，需要包含 session_id 才能正确插入数据库
        payload = {
            "session_id": f"redact-{mid}",  # 使用消息 ID 作为 session_id
            "seq": 1,
            "t_ms": now_ms,
            "event": {
                "type": "im.redact_message",
                "payload": {
                    "room_id": rid,
                    "msg_id": int(mid),
                    "actor_user_no": int(user_no),
                    "redacted_at_ms": int(now_ms),
                    "reason": rs,
                },
            },
        }
        msg = _im_insert_message(db_path, rid, int(user_no), "session_event", payload)
        if hub and isinstance(msg, dict) and msg.get("id"):
            try:
                hub.publish(rid, msg, priority=True)
                print(f"[im_retract_message] WebSocket broadcast sent: room={rid}, msg_id={mid}, event_id={msg.get('id')}")
            except Exception as e:
                print(f"[im_retract_message] WebSocket broadcast failed: {e}")
        else:
            if not hub:
                print(f"[im_retract_message] WebSocket hub not available, event saved to DB only: room={rid}, msg_id={mid}")
            elif not isinstance(msg, dict) or not msg.get("id"):
                print(f"[im_retract_message] Failed to create redact event: msg={msg}")
    except Exception as e:
        print(f"[im_retract_message] Exception creating redact event: {e}")
        msg = None
    try:
        cond = _im_room_cond(rid)
        with cond:
            cond.notify_all()
    except Exception:
        pass

    out = {"ok": True, "room_id": rid, "msg_id": int(mid), "reason": rs, "expired_sec": 180}
    if isinstance(msg, dict) and msg.get("id") is not None:
        try:
            out["event_id"] = int(msg.get("id") or 0)
        except Exception:
            pass
    return out

# ── HTTP 分发（原 do_GET/do_POST 中的 IM 分支）────────────────


def handle_im_get(h, q, path: str) -> bool:
    _sync()
    if path == "/im/rooms":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_list_rooms(h.server.db_path, token))
        return True

    if path == "/im/rooms_heads":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_rooms_heads(h.server.db_path, token))
        return True

    if path == "/im/profile":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_get_profile(h.server.db_path, token))
        return True

    if path in ("/im/messages", "/im_poll_messages"):
        token = (q.get("token") or [""])[0]
        room_id = (q.get("room_id") or [""])[0]
        after_id = (q.get("after_id") or ["0"])[0]
        before_id = (q.get("before_id") or q.get("before") or ["0"])[0]
        limit = (q.get("limit") or ["100"])[0]
        h._send_json(200, im_get_messages(h.server.db_path, token, room_id, after_id, before_id, limit))
        return True

    if path == "/im/longpoll":
        token = (q.get("token") or [""])[0]
        room_id = (q.get("room_id") or [""])[0]
        after_id = (q.get("after_id") or ["0"])[0]
        timeout = (q.get("timeout") or ["25"])[0]
        h._send_json(200, im_longpoll(h.server.db_path, token, room_id, after_id, timeout))
        return True

    return False


def handle_im_post(h, q, payload, path: str) -> bool:
    _sync()
    db_path = h.server.db_path

    if path in ("/im/messages", "/im_poll_messages"):
        token = (q.get("token") or [""])[0]
        room_id = (q.get("room_id") or payload.get("room_id") or [""])[0]
        after_id = (q.get("after_id") or payload.get("after_id") or ["0"])[0]
        before_id = (q.get("before_id") or q.get("before") or payload.get("before_id") or ["0"])[0]
        limit = (q.get("limit") or payload.get("limit") or ["100"])[0]
        h._send_json(200, im_get_messages(db_path, token, room_id, after_id, before_id, limit))
        return True

    if path == "/im/auth/handshake":
        device_id = payload.get("device_id")
        user_no = payload.get("user_no")
        app_version = payload.get("app_version")
        os_name = payload.get("os")
        h._send_json(200, im_handshake(db_path, device_id, user_no, app_version, os_name))
        return True

    if path == "/im/auth/logout":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_logout(db_path, token))
        return True

    if path == "/im/send":
        token = (q.get("token") or [""])[0]
        room_id = payload.get("room_id")
        msg_type = payload.get("type")
        msg_payload = payload.get("payload")
        h._send_json(200, im_send(db_path, token, room_id, msg_type, msg_payload))
        return True

    if path in ("/im/retract_message", "/im/retract"):
        token = (q.get("token") or [""])[0]
        room_id = payload.get("room_id") or (q.get("room_id") or [""])[0]
        msg_id = payload.get("msg_id") or payload.get("id") or (q.get("msg_id") or q.get("id") or ["0"])[0]
        reason = payload.get("reason")
        h._send_json(200, im_retract_message(db_path, token, room_id, msg_id, reason))
        return True

    if path == "/im/room/create":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_create_room(db_path, token, payload.get("title")))
        return True

    if path == "/im/room/join":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_join_room(db_path, token, payload.get("room_id")))
        return True

    if path == "/im/room/dissolve":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_room_dissolve(db_path, token, payload.get("room_id") or (q.get("room_id") or [""])[0]))
        return True

    if path == "/im/room/members":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_room_members(db_path, token, payload.get("room_id")))
        return True

    if path == "/im/room/invite":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_room_invite(db_path, token, payload.get("room_id"), payload.get("peer_user_no") or payload.get("user_no")))
        return True

    if path == "/im/search":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_global_search(db_path, token, (q.get("query") or [payload.get("query") or ""])[0]))
        return True

    if path == "/im/set_remark":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_set_remark(db_path, token, payload.get("target_user_no"), payload.get("remark")))
        return True

    if path in ("/im/dm/open", "/im_open_dm"):
        token = (q.get("token") or [""])[0]
        h._send_json(
            200,
            im_open_dm(
                db_path,
                token,
                payload.get("peer_user_no") or payload.get("user_no") or payload.get("to_user_no"),
                payload.get("peer_nickname") or payload.get("nickname") or payload.get("to_nickname"),
            ),
        )
        return True

    if path == "/im/profile":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_set_profile(db_path, token, payload.get("nickname")))
        return True

    if path == "/im/pledge/accept":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_pledge_accept(db_path, token, payload.get("pledge_ver") or payload.get("ver")))
        return True

    if path == "/im/presence/beat":
        token = (q.get("token") or [""])[0]
        h._send_json(200, im_presence_beat(db_path, token))
        return True

    if path in ("/friend/request", "/friend_request"):
        token = (q.get("token") or [""])[0]
        h._send_json(200, friend_request(db_path, token, payload.get("friend_user_no") or payload.get("user_no")))
        return True

    if path in ("/friend/accept", "/friend_accept"):
        token = (q.get("token") or [""])[0]
        h._send_json(200, friend_accept(db_path, token, payload.get("friend_user_no") or payload.get("user_no")))
        return True

    if path in ("/friend/deny", "/friend_deny"):
        token = (q.get("token") or [""])[0]
        h._send_json(200, friend_deny(db_path, token, payload.get("friend_user_no") or payload.get("user_no")))
        return True

    if path in ("/friend/list", "/friend_list"):
        token = (q.get("token") or [""])[0]
        h._send_json(200, friend_list(db_path, token))
        return True

    if path in ("/friend/remove", "/friend_remove"):
        token = (q.get("token") or [""])[0]
        h._send_json(200, friend_remove(db_path, token, payload.get("friend_user_no") or payload.get("user_no")))
        return True

    if path == "/group/kick":
        token = (q.get("token") or [""])[0]
        h._send_json(200, group_kick(db_path, token, payload.get("group_id") or payload.get("room_id"), payload.get("target_user_id") or payload.get("user_no")))
        return True

    if path == "/group/mute":
        token = (q.get("token") or [""])[0]
        dur_raw = payload.get("duration_seconds")
        if dur_raw is None:
            dur_raw = payload.get("duration")
        if dur_raw is None or str(dur_raw).strip() == "":
            dur_raw = 3600
        h._send_json(200, group_mute(db_path, token, payload.get("group_id") or payload.get("room_id"), payload.get("target_user_id") or payload.get("user_no"), dur_raw))
        return True

    return False
