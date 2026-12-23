# -*- coding: utf-8 -*-
"""Nova 远程协助：设计者远程看并操作另一位老师的 Nova 电脑。

流程（全部走 HTTPS JSON 轮询，不落盘、不保存截图）：

1. 被协助方（老师）打开「远程协助 → 请求协助」，`POST /assist/host` 创建一个房间，
   拿到 6 位协助码（如 482913）与一次性 host_key；
2. 协助方（设计者）输入协助码，`POST /assist/join` 申请加入；
3. 老师端轮询看到申请，点「允许」`POST /assist/decide` 后建立会话（点拒绝则回到等待）；
4. 老师端每隔约 0.8 秒截一张低清 JPEG 上传 `POST /assist/frame`，
   设计者端轮询 `GET /assist/poll` 取到最新帧显示；设计者在画面上的鼠标/键盘操作
   通过 `POST /assist/cmd` 进入命令队列，老师端轮询取走并由系统输入接口执行；
5. 任意一方随时 `POST /assist/close` 断开。会话最长 4 小时（环境变量 YUN_ASSIST_TTL 可调），
   到期自动失效；老师端界面常驻「断开」按钮，断开后所有旧 key 立刻失效。

说明：只允许老师端主动创建房间并逐次点「允许」，协助码在允许后不再接受新加入；
房间状态只保存在本进程内存，重启即清空。
"""

from __future__ import annotations

import os
import re
import secrets
import threading
import time

import features.auth

_TTL_SEC = int(os.environ.get("YUN_ASSIST_TTL") or (4 * 3600))   # 默认控制上限 4 小时
_ONLINE_SEC = 15          # 老师端超过这么久没轮询视为离线
_MAX_FRAME_B64 = 4 * 1024 * 1024   # 单帧 base64 上限（低清 JPEG 通常几十 KB）
_MAX_CMDS = 300           # 待老师端取走的指令上限
_MAX_POLL_CMDS = 120      # 一次轮询最多回传多少条指令
_PRUNE_GRACE = 600        # 过期 / 关闭后保留多久（让对端还能读到 closed 状态）
_KEY_RE = re.compile(r"^[A-Za-z0-9_-]{16,64}$")
_CODE_RE = re.compile(r"^[0-9]{6}$")
_CMD_TYPES = ("m", "md", "mu", "dbl", "wheel", "key", "text")

_LOCK = threading.Lock()
_ROOMS: dict = {}          # rid -> room
_CODES: dict = {}          # code -> rid


def _now() -> float:
    return time.time()


def _uid(h, q) -> int:
    """取登录老师 user_no；未登录返回 0。"""
    try:
        info = features.auth.campus_auth_info(h.server.db_path, h._bearer_token(q))
        return int(info.get("user_no") or 0) if info.get("ok") else 0
    except Exception:
        return 0


def _clean(s, limit: int) -> str:
    v = str(s or "").strip()
    v = "".join(ch for ch in v if ch.isprintable())
    return v[:limit]


def _num(v, lo: float, hi: float, default: float = 0.0) -> float:
    try:
        x = float(v)
    except Exception:
        return default
    if x != x:   # NaN
        return default
    return max(lo, min(hi, x))


def _valid_key(v) -> str:
    s = str(v or "").strip()
    return s if _KEY_RE.match(s) else ""


def _prune_locked() -> None:
    now = _now()
    for rid, st in list(_ROOMS.items()):
        exp = float(st.get("expires") or 0)
        if exp + _PRUNE_GRACE <= now:
            _ROOMS.pop(rid, None)
            if _CODES.get(str(st.get("code") or "")) == rid:
                _CODES.pop(str(st.get("code") or ""), None)


def _room_alive_locked(st: dict | None) -> bool:
    return bool(st) and float(st.get("expires") or 0) > _now()


def _new_code_locked() -> str:
    for _ in range(50):
        code = f"{secrets.randbelow(1000000):06d}"
        rid = _CODES.get(code)
        if not rid or rid not in _ROOMS:
            return code
    return f"{secrets.randbelow(1000000):06d}"


# ── 被协助方（老师端）──────────────────────────────────────────────

def open_host(h, q, payload) -> None:
    uid = _uid(h, q)
    if uid <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    name = _clean(body.get("name"), 40) or "老师"
    now = _now()
    rid = secrets.token_hex(8)
    host_key = secrets.token_urlsafe(24)
    with _LOCK:
        _prune_locked()
        code = _new_code_locked()
        _ROOMS[rid] = {
            "rid": rid, "code": code, "created": now, "expires": now + _TTL_SEC,
            "status": "waiting",
            "host_uid": uid, "host_name": name, "host_key": host_key, "host_seen": now,
            "guest_uid": 0, "guest_name": "", "guest_key": "", "guest_seen": 0.0,
            "commands": [], "cmd_seq": 0,
            "frame": None, "frame_seq": 0,
            "close_reason": "", "closed_by": "",
        }
        _CODES[code] = rid
    h._send_json(200, {
        "ok": True, "rid": rid, "code": code, "host_key": host_key, "ttl_sec": _TTL_SEC,
        "name": name,
    })


def decide_host(h, q, payload) -> None:
    """老师端对加入申请点「允许 / 拒绝」。"""
    body = payload if isinstance(payload, dict) else {}
    rid = _clean(body.get("rid"), 40)
    key = _valid_key(body.get("host_key"))
    allow = bool(body.get("allow"))
    with _LOCK:
        st = _ROOMS.get(rid)
        if not st or not _room_alive_locked(st):
            h._send_json(404, {"ok": False, "error": "room_not_found"})
            return
        if not key or key != st.get("host_key"):
            h._send_json(403, {"ok": False, "error": "forbidden"})
            return
        st["host_seen"] = _now()
        if st.get("status") != "pending":
            h._send_json(409, {"ok": False, "error": "no_pending_join"})
            return
        if allow:
            st["status"] = "connected"
            st["commands"] = []
            st["cmd_seq"] = 0
            st["frame"] = None
            st["frame_seq"] = 0
        else:
            st["status"] = "rejected"
            st["guest_name"] = ""
            st["commands"] = []
    h._send_json(200, {"ok": True, "status": "connected" if allow else "rejected"})


def push_frame(h, q, payload) -> None:
    """老师端上传一帧屏幕截图（base64 JPEG，低帧率）。"""
    body = payload if isinstance(payload, dict) else {}
    rid = _clean(body.get("rid"), 40)
    key = _valid_key(body.get("host_key"))
    data = str(body.get("b64") or "").strip()
    if data.startswith("data:"):
        data = data.split(",", 1)[-1]
    data = "".join(ch for ch in data if ch.isalnum() or ch in "+/=")
    if not data:
        h._send_json(400, {"ok": False, "error": "empty_frame"})
        return
    if len(data) > _MAX_FRAME_B64:
        h._send_json(413, {"ok": False, "error": "frame_too_large"})
        return
    try:
        seq = int(body.get("seq") or 0)
    except Exception:
        seq = 0
    w = int(_num(body.get("w"), 1, 20000, 1280))
    hh = int(_num(body.get("h"), 1, 20000, 720))
    cx = _num(body.get("cx"), -1, 1, -1)
    cy = _num(body.get("cy"), -1, 1, -1)
    with _LOCK:
        st = _ROOMS.get(rid)
        if not st or not _room_alive_locked(st):
            h._send_json(404, {"ok": False, "error": "room_not_found"})
            return
        if not key or key != st.get("host_key"):
            h._send_json(403, {"ok": False, "error": "forbidden"})
            return
        st["host_seen"] = _now()
        if st.get("status") != "connected":
            h._send_json(409, {"ok": False, "error": "not_connected"})
            return
        if seq <= int(st.get("frame_seq") or 0):
            seq = int(st.get("frame_seq") or 0) + 1
        st["frame_seq"] = seq
        st["frame"] = {"seq": seq, "w": w, "h": hh, "cx": cx, "cy": cy, "b64": data}
    h._send_json(200, {"ok": True, "seq": seq})


# ── 协助方（设计者端）──────────────────────────────────────────────

def join(h, q, payload) -> None:
    uid = _uid(h, q)
    if uid <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    code = str(body.get("code") or "").strip()
    if not _CODE_RE.match(code):
        h._send_json(400, {"ok": False, "error": "invalid_code"})
        return
    name = _clean(body.get("name"), 40) or "老师"
    now = _now()
    with _LOCK:
        _prune_locked()
        rid = _CODES.get(code)
        st = _ROOMS.get(rid) if rid else None
        if not st or not _room_alive_locked(st):
            h._send_json(404, {"ok": False, "error": "code_invalid"})
            return
        status = str(st.get("status") or "")
        if status == "connected":
            h._send_json(409, {"ok": False, "error": "room_busy"})
            return
        if status == "closed":
            h._send_json(410, {"ok": False, "error": "room_closed"})
            return
        guest_key = secrets.token_urlsafe(24)
        st.update({
            "guest_uid": uid, "guest_name": name, "guest_key": guest_key,
            "guest_seen": now, "status": "pending",
            "commands": [], "cmd_seq": 0, "frame": None, "frame_seq": 0,
            "close_reason": "", "closed_by": "",
        })
    h._send_json(200, {
        "ok": True, "rid": rid, "guest_key": guest_key,
        "host_name": str(st.get("host_name") or "老师"),
        "ttl_sec": _TTL_SEC,
        "expires_in": max(0, int(float(st.get("expires") or 0) - now)),
    })


def push_cmd(h, q, payload) -> None:
    """协助方下发一条输入指令（鼠标移动 / 按键 / 滚轮 / 文本）。"""
    body = payload if isinstance(payload, dict) else {}
    rid = _clean(body.get("rid"), 40)
    key = _valid_key(body.get("guest_key"))
    cmd = body.get("cmd")
    if not isinstance(cmd, dict):
        h._send_json(400, {"ok": False, "error": "missing_cmd"})
        return
    t = str(cmd.get("t") or "")
    if t not in _CMD_TYPES:
        h._send_json(400, {"ok": False, "error": "invalid_cmd"})
        return
    out: dict = {"t": t}
    if t == "text":
        s = str(cmd.get("s") or "")
        s = "".join(ch for ch in s if ch.isprintable() or ch == "\n")[:2000]
        if not s:
            h._send_json(400, {"ok": False, "error": "empty_text"})
            return
        out["s"] = s
    elif t == "key":
        out["vk"] = int(_num(cmd.get("vk"), 0, 255, 0))
        out["down"] = 1 if cmd.get("down") else 0
        if out["vk"] <= 0:
            h._send_json(400, {"ok": False, "error": "invalid_key"})
            return
    elif t == "wheel":
        out["x"] = _num(cmd.get("x"), 0, 1)
        out["y"] = _num(cmd.get("y"), 0, 1)
        out["d"] = int(_num(cmd.get("d"), -1200, 1200, 0))
    else:
        out["x"] = _num(cmd.get("x"), 0, 1)
        out["y"] = _num(cmd.get("y"), 0, 1)
        if t in ("md", "mu", "dbl"):
            out["b"] = 1 if int(_num(cmd.get("b"), 0, 1, 0)) == 1 else 0
    now = _now()
    with _LOCK:
        st = _ROOMS.get(rid)
        if not st or not _room_alive_locked(st):
            h._send_json(404, {"ok": False, "error": "room_not_found"})
            return
        if not key or key != st.get("guest_key"):
            h._send_json(403, {"ok": False, "error": "forbidden"})
            return
        if st.get("status") != "connected":
            h._send_json(409, {"ok": False, "error": "not_connected"})
            return
        st["guest_seen"] = now
        cmds = st.setdefault("commands", [])
        if len(cmds) >= _MAX_CMDS:
            # 丢弃最老的一条（鼠标移动占多数，丢最旧不影响感知）
            cmds.pop(0)
        st["cmd_seq"] = int(st.get("cmd_seq") or 0) + 1
        out["seq"] = st["cmd_seq"]
        out["at"] = now
        cmds.append(out)
    h._send_json(200, {"ok": True, "seq": out["seq"]})


def close_room(h, q, payload) -> None:
    body = payload if isinstance(payload, dict) else {}
    rid = _clean(body.get("rid"), 40)
    key = _valid_key(body.get("key"))
    reason = _clean(body.get("reason"), 120) or "closed"
    with _LOCK:
        st = _ROOMS.get(rid)
        if not st:
            h._send_json(200, {"ok": True})
            return
        is_host = bool(key) and key == st.get("host_key")
        is_guest = bool(key) and bool(st.get("guest_key")) and key == st.get("guest_key")
        if not is_host and not is_guest:
            h._send_json(403, {"ok": False, "error": "forbidden"})
            return
        if st.get("status") != "closed":
            st["status"] = "closed"
            st["close_reason"] = reason
            st["closed_by"] = "host" if is_host else "guest"
        st["commands"] = []
        st["frame"] = None
    h._send_json(200, {"ok": True})


# ── 轮询 ────────────────────────────────────────────────────────────

def poll(h, q) -> None:
    rid = str((q.get("rid") or [""])[0]).strip()[:40]
    role = str((q.get("role") or [""])[0]).strip().lower()
    key = _valid_key((q.get("key") or [""])[0])
    try:
        cmd_seq = int((q.get("cmd_seq") or ["0"])[0] or 0)
    except Exception:
        cmd_seq = 0
    try:
        frame_seq = int((q.get("frame_seq") or ["0"])[0] or 0)
    except Exception:
        frame_seq = 0
    if role not in ("host", "guest"):
        h._send_json(400, {"ok": False, "error": "bad_role"})
        return
    now = _now()
    with _LOCK:
        st = _ROOMS.get(rid)
        if not st:
            h._send_json(404, {"ok": False, "error": "room_not_found"})
            return
        if not _room_alive_locked(st):
            if st.get("status") != "closed":
                st["status"] = "closed"
                st["close_reason"] = "expired"
                st["commands"] = []
                st["frame"] = None
            alive_closed = True
        else:
            alive_closed = False
        expires_in = max(0, int(float(st.get("expires") or 0) - now))
        if role == "host":
            if not key or key != st.get("host_key"):
                h._send_json(403, {"ok": False, "error": "forbidden"})
                return
            if not alive_closed:
                st["host_seen"] = now
            status = str(st.get("status") or "")
            cmds: list = []
            if status == "connected":
                for c in st.get("commands") or []:
                    if int(c.get("seq") or 0) > cmd_seq:
                        cmds.append(c)
                        if len(cmds) >= _MAX_POLL_CMDS:
                            break
            out = {
                "ok": True, "status": status, "role": "host",
                "guest_name": str(st.get("guest_name") or ""),
                "cmd_seq": int(st.get("cmd_seq") or 0),
                "commands": cmds,
                "expires_in": expires_in,
                "close_reason": str(st.get("close_reason") or ""),
                "closed_by": str(st.get("closed_by") or ""),
            }
            h._send_json(200, out)
            return
        # guest
        if not key or not st.get("guest_key") or key != st.get("guest_key"):
            h._send_json(403, {"ok": False, "error": "forbidden"})
            return
        if not alive_closed:
            st["guest_seen"] = now
        status = str(st.get("status") or "")
        frame = None
        if status == "connected":
            fr = st.get("frame")
            if isinstance(fr, dict) and int(fr.get("seq") or 0) > frame_seq:
                frame = fr
        host_online = (not alive_closed) and (now - float(st.get("host_seen") or 0)) <= _ONLINE_SEC
        out = {
            "ok": True, "status": status, "role": "guest",
            "host_name": str(st.get("host_name") or "老师"),
            "host_online": bool(host_online),
            "frame": frame,
            "expires_in": expires_in,
            "close_reason": str(st.get("close_reason") or ""),
            "closed_by": str(st.get("closed_by") or ""),
        }
        h._send_json(200, out)


# ── 路由 ────────────────────────────────────────────────────────────

def handle_assist_get(h, q, path: str) -> bool:
    if path == "/assist/poll":
        poll(h, q)
        return True
    return False


def handle_assist_post(h, q, payload, path: str) -> bool:
    if path == "/assist/host":
        open_host(h, q, payload)
        return True
    if path == "/assist/join":
        join(h, q, payload)
        return True
    if path == "/assist/decide":
        decide_host(h, q, payload)
        return True
    if path == "/assist/frame":
        push_frame(h, q, payload)
        return True
    if path == "/assist/cmd":
        push_cmd(h, q, payload)
        return True
    if path == "/assist/close":
        close_room(h, q, payload)
        return True
    return False
