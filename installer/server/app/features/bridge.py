# -*- coding: utf-8 -*-
"""手机「云端兜底」：不在同一 WiFi 时，输入 / 遥控 / 小考拍照仍能用。

以前手机只能打开电脑上的 `/hub`（局域网 8787），用流量扫码虽然能登录，
但确认后跳回局域网地址打不开。这里给电脑开一条「云端信箱」：

1. 电脑端（登录态）`POST /bridge/open` 拿一个一次性 key（12 小时有效），
   此后每 2 秒 `GET /bridge/poll` 取命令，并顺手带上自己的局域网入口、
   当前小考中继地址、遥控是否在进行；
2. 手机扫码进入 `/api/bridge/go?k=<key>`：同一个公网出口 IP → 直接 302 到
   局域网 `/hub`（功能最全）；不是同一网络 → 302 到云端 `/m/hub/?k=<key>`；
3. 手机在云端页提交的文字 / 按键进内存队列，电脑取走后回执
   `POST /bridge/report`，手机页据此显示「已填入 / 没找到输入框」。

安全：key 只出现在电脑屏幕的二维码里（32 字符随机），12 小时过期；
电脑每 2 秒轮询，超过 12 秒视为离线，离线时不再接受新命令。
"""

from __future__ import annotations

import re
import secrets
import threading
import time

import features.auth

_TTL_SEC = 12 * 3600
_ONLINE_SEC = 12           # 电脑超过这么久没轮询即视为离线
_MAX_QUEUE = 20            # 待电脑取走的命令上限
_MAX_PHOTO_QUEUE = 6       # 待电脑取走的照片上限（照片大，单独限量，满了丢最旧的）
_MAX_PHOTO_B64 = 8 * 1024 * 1024   # 单张照片 base64 上限（约 6MB 原图）
_MAX_RESULTS = 10          # 回执保留条数
_MAX_POLL = 5              # 一次最多取几条
_MAX_RATE_PER_MIN = 120    # 每个 key 每分钟手机请求上限
_KEY_RE = re.compile(r"^[A-Za-z0-9_-]{16,64}$")
_URL_RE = re.compile(r"^https?://[^\s\"'<>]{4,300}$")
_KEYS = ("next", "prev", "fileprev", "filenext", "playpause", "board", "exit")

_LOCK = threading.Lock()
_BRIDGES: dict = {}        # key -> entry


def _now() -> float:
    return time.time()


def _prune() -> None:
    now = _now()
    for k, st in list(_BRIDGES.items()):
        if float(st.get("expires") or 0) <= now:
            _BRIDGES.pop(k, None)


def _get(key: str) -> dict | None:
    k = str(key or "").strip()
    if not _KEY_RE.match(k):
        return None
    st = _BRIDGES.get(k)
    if not st or float(st.get("expires") or 0) <= _now():
        return None
    return st


def _client_ip(h) -> str:
    """真实客户端 IP：nginx 会追加 X-Forwarded-For，取最后一段（前面可被伪造）。"""
    xff = str(h.headers.get("X-Forwarded-For") or "").strip()
    ip = xff.split(",")[-1].strip() if xff else ""
    if not ip:
        try:
            ip = str(h.client_address[0] or "")
        except Exception:
            ip = ""
    return ip.replace("::ffff:", "")


def _uid(h, q) -> int:
    """电脑端调用：必须带老师登录 token（与 /relay/* 一致）。"""
    try:
        info = features.auth.campus_auth_info(h.server.db_path, h._bearer_token(q))
        return int(info.get("user_no") or 0) if info.get("ok") else 0
    except Exception:
        return 0


def _clean(s, limit: int) -> str:
    v = str(s or "").strip()
    v = "".join(ch for ch in v if ch.isprintable())
    return v[:limit]


def _valid_url(v) -> str:
    s = str(v or "").strip()
    return s if _URL_RE.match(s) else ""


def _valid_lan(v) -> str:
    """局域网入口只接受私网 IPv4 + 端口，避免被当成任意跳转。"""
    s = str(v or "").strip()[:300]
    if not re.match(
        r"^http://(10\.\d{1,3}\.\d{1,3}\.\d{1,3}"
        r"|192\.168\.\d{1,3}\.\d{1,3}"
        r"|172\.(?:1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}):\d{1,5}(?:/[^\s\"'<>]*)?$",
        s,
    ):
        return ""
    return s


def _online(st: dict) -> bool:
    return bool(st) and (_now() - float(st.get("last_seen") or 0)) <= _ONLINE_SEC


def _hit(st: dict) -> bool:
    """每 key 每分钟请求上限；返回 False 表示超限。"""
    now = _now()
    hits = [t for t in (st.get("hits") or []) if now - float(t) < 60]
    if len(hits) >= _MAX_RATE_PER_MIN:
        st["hits"] = hits
        return False
    hits.append(now)
    st["hits"] = hits
    return True


# ── 电脑端 ──────────────────────────────────────────────────────────

def open_bridge(h, q, payload) -> None:
    uid = _uid(h, q)
    if uid <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    did = _clean(body.get("device_id"), 80)
    if not did:
        h._send_json(400, {"ok": False, "error": "missing_device_id"})
        return
    name = _clean(body.get("name"), 40) or did
    account = _clean(body.get("account"), 40)
    lan = _valid_lan(body.get("lan"))
    now = _now()
    with _LOCK:
        _prune()
        # 同一账号同一台电脑复用 key：电脑重启、手机收藏的链接都还能用
        for st in _BRIDGES.values():
            if int(st.get("user_no") or 0) == uid and str(st.get("device_id") or "") == did:
                st.update({"name": name, "account": account, "lan": lan, "expires": now + _TTL_SEC})
                h._send_json(200, {"ok": True, "key": st["key"], "expires_sec": _TTL_SEC,
                                   "path": "/api/bridge/go?k=" + st["key"]})
                return
        key = secrets.token_urlsafe(24)
        _BRIDGES[key] = {
            "key": key, "user_no": uid, "device_id": did, "name": name, "account": account,
            "lan": lan, "created": now, "expires": now + _TTL_SEC,
            "pc_ip": "", "last_seen": 0.0,
            "queue": [], "results": [], "hits": [],
            "relay_url": "", "remote_active": False, "photo_lan": "",
        }
    h._send_json(200, {"ok": True, "key": key, "expires_sec": _TTL_SEC,
                       "path": "/api/bridge/go?k=" + key})


def poll_bridge(h, q) -> None:
    uid = _uid(h, q)
    if uid <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    key = str((q.get("k") or [""])[0]).strip()
    with _LOCK:
        st = _get(key)
        if not st or int(st.get("user_no") or 0) != uid:
            h._send_json(404, {"ok": False, "error": "bridge_not_found"})
            return
        st["last_seen"] = _now()
        st["pc_ip"] = _client_ip(h)
        st["relay_url"] = _valid_url((q.get("relay") or [""])[0])
        st["remote_active"] = str((q.get("remote") or [""])[0]) == "1"
        st["photo_lan"] = _valid_lan((q.get("photo_lan") or [""])[0])
        items = []
        while st["queue"] and len(items) < _MAX_POLL:
            it = st["queue"].pop(0)
            items.append(it)
            if it.get("kind") == "photo":
                break   # 照片体积大：一次只发一张，避免响应过大
    h._send_json(200, {"ok": True, "items": items, "server_time": _now()})


def report_bridge(h, q, payload) -> None:
    uid = _uid(h, q)
    if uid <= 0:
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    body = payload if isinstance(payload, dict) else {}
    key = str(body.get("key") or "").strip()
    with _LOCK:
        st = _get(key)
        if not st or int(st.get("user_no") or 0) != uid:
            h._send_json(404, {"ok": False, "error": "bridge_not_found"})
            return
        st.setdefault("results", []).append({
            "id": _clean(body.get("id"), 40),
            "ok": bool(body.get("ok")),
            "msg": _clean(body.get("msg"), 120),
            "at": _now(),
        })
        st["results"] = st["results"][-_MAX_RESULTS:]
    h._send_json(200, {"ok": True})


# ── 手机端 ──────────────────────────────────────────────────────────

def _public_state(h, st: dict) -> dict:
    same = bool(st.get("pc_ip")) and _client_ip(h) == str(st.get("pc_ip") or "")
    return {
        "ok": True,
        "name": str(st.get("name") or ""),
        "account": str(st.get("account") or ""),
        "online": _online(st),
        "same_net": same,
        "lan": str(st.get("lan") or "") if same else "",
        "remote_active": bool(st.get("remote_active")) and _online(st),
        "relay_url": str(st.get("relay_url") or "") if _online(st) else "",
        "expires_in": max(0, int(float(st.get("expires") or 0) - _now())),
        "results": (st.get("results") or [])[-3:],
    }


def state_bridge(h, q, key: str) -> None:
    with _LOCK:
        st = _get(key)
        if not st:
            h._send_json(404, {"ok": False, "error": "bridge_not_found"})
            return
        data = _public_state(h, st)
    h._send_json(200, data)


def send_text(h, q, payload) -> None:
    body = payload if isinstance(payload, dict) else {}
    key = str(body.get("k") or "").strip()
    text = str(body.get("text") or "").replace("\r\n", "\n").strip()
    if not text:
        h._send_json(400, {"ok": False, "error": "empty_text"})
        return
    text = text[:4000]
    with _LOCK:
        st = _get(key)
        if not st:
            h._send_json(404, {"ok": False, "error": "bridge_not_found"})
            return
        if not _online(st):
            h._send_json(409, {"ok": False, "error": "pc_offline"})
            return
        if len(st["queue"]) >= _MAX_QUEUE:
            h._send_json(429, {"ok": False, "error": "queue_full"})
            return
        if not _hit(st):
            h._send_json(429, {"ok": False, "error": "too_fast"})
            return
        iid = secrets.token_hex(8)
        st["queue"].append({"id": iid, "kind": "text", "text": text, "at": _now()})
    h._send_json(200, {"ok": True, "id": iid})


def send_key(h, q, payload) -> None:
    body = payload if isinstance(payload, dict) else {}
    key = str(body.get("k") or "").strip()
    cmd = str(body.get("c") or "").strip()
    if cmd not in _KEYS:
        h._send_json(400, {"ok": False, "error": "invalid_command"})
        return
    with _LOCK:
        st = _get(key)
        if not st:
            h._send_json(404, {"ok": False, "error": "bridge_not_found"})
            return
        if not _online(st):
            h._send_json(409, {"ok": False, "error": "pc_offline"})
            return
        if not st.get("remote_active"):
            h._send_json(409, {"ok": False, "error": "remote_inactive"})
            return
        if len(st["queue"]) >= _MAX_QUEUE:
            h._send_json(429, {"ok": False, "error": "queue_full"})
            return
        if not _hit(st):
            h._send_json(429, {"ok": False, "error": "too_fast"})
            return
        iid = secrets.token_hex(8)
        st["queue"].append({"id": iid, "kind": "key", "c": cmd, "at": _now()})
    h._send_json(200, {"ok": True, "id": iid})


def send_photo(h, q, payload) -> None:
    """手机跨网上传一张照片（板书拍照 / 课堂讲评）：暂存在本 key 的队列里，电脑轮询取走。"""
    body = payload if isinstance(payload, dict) else {}
    key = str(body.get("k") or "").strip()
    ch = str(body.get("ch") or "").strip()
    if ch not in ("board", "review"):
        ch = "board"
    data = str(body.get("data_b64") or "").strip()
    if data.startswith("data:"):
        data = data.split(",", 1)[-1]
    data = "".join(ch for ch in data if ch.isalnum() or ch in "+/=")
    if not data:
        h._send_json(400, {"ok": False, "error": "empty_photo"})
        return
    if len(data) > _MAX_PHOTO_B64:
        h._send_json(413, {"ok": False, "error": "photo_too_large"})
        return
    with _LOCK:
        st = _get(key)
        if not st:
            h._send_json(404, {"ok": False, "error": "bridge_not_found"})
            return
        if not _online(st):
            h._send_json(409, {"ok": False, "error": "pc_offline"})
            return
        if not _hit(st):
            h._send_json(429, {"ok": False, "error": "too_fast"})
            return
        # 照片单独限量：满了先丢最旧的那张，保证刚拍的这张能进去
        photos = [x for x in st["queue"] if x.get("kind") == "photo"]
        if len(photos) >= _MAX_PHOTO_QUEUE:
            for i, x in enumerate(st["queue"]):
                if x.get("kind") == "photo":
                    st["queue"].pop(i)
                    break
        iid = secrets.token_hex(8)
        st["queue"].append({"id": iid, "kind": "photo", "ch": ch, "data_b64": data, "at": _now()})
    h._send_json(200, {"ok": True, "id": iid})


def _redirect(h, location: str) -> None:
    h.send_response(302)
    h.send_header("Location", location)
    h.send_header("Cache-Control", "no-store")
    h.send_header("Content-Length", "0")
    h.end_headers()


def go(h, q) -> None:
    """扫码后的统一入口：指定 ch（拍照到板书 / 讲评）→ 云端拍照页；同网 → 局域网完整版；跨网 → 云端兜底页。"""
    key = str((q.get("k") or [""])[0]).strip()
    stay = str((q.get("stay") or [""])[0]) == "1"
    ch = str((q.get("ch") or [""])[0]).strip()
    with _LOCK:
        st = _get(key)
        if not st:
            h._send_text(
                404,
                "这个手机连接码已失效（12 小时有效），请在电脑上重新打开「手机连接」再扫码。",
                "text/plain; charset=utf-8",
            )
            return
        same = bool(st.get("pc_ip")) and _client_ip(h) == str(st.get("pc_ip") or "")
        lan = str(st.get("lan") or "")
        photo_lan = str(st.get("photo_lan") or "")
    if ch in ("board", "review"):
        # 拍照页：同一个 Wi-Fi 且电脑已备好局域网拍照页 → 直连（最快、不过公网）；
        # 否则走云端中转（手机用流量也能传）
        if same and photo_lan:
            _redirect(h, photo_lan)
        else:
            _redirect(h, "/m/shot/?k=" + key + "&ch=" + ch)
        return
    if same and lan and not stay:
        _redirect(h, lan)
    else:
        _redirect(h, "/m/hub/?k=" + key)


# ── 路由 ────────────────────────────────────────────────────────────

_RE_STATE = re.compile(r"^/bridge/([A-Za-z0-9_-]{16,64})/state$")


def handle_bridge_get(h, q, path: str) -> bool:
    if path == "/bridge/go":
        go(h, q)
        return True
    if path == "/bridge/poll":
        poll_bridge(h, q)
        return True
    m = _RE_STATE.match(path)
    if m:
        state_bridge(h, q, m.group(1))
        return True
    return False


def handle_bridge_post(h, q, payload, path: str) -> bool:
    if path == "/bridge/open":
        open_bridge(h, q, payload)
        return True
    if path == "/bridge/send":
        send_text(h, q, payload)
        return True
    if path == "/bridge/key":
        send_key(h, q, payload)
        return True
    if path == "/bridge/photo":
        send_photo(h, q, payload)
        return True
    if path == "/bridge/report":
        report_bridge(h, q, payload)
        return True
    return False
