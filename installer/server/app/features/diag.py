# -*- coding: utf-8 -*-
"""手机 H5 诊断事件（只收事件名，不收账号密码）。

背景：老师扫码登录页在微信里跑，没有开发者工具。出现“点登录没反应”时，
服务端看不到任何请求，只能靠页面自己上报。页面 `POST /api/client/log`
上报 tap_login / login_result / js_error 等事件，这里按 IP 限流后写 journald：

    journalctl -u yunxiang-install --since today | grep NOVA_CLIENT

约束：单条事件所有字段截断，未知事件名归为 other；每 IP 每分钟 40 条。
"""

from __future__ import annotations

import json
import time

from core.routes import route

_EVENTS = {
    "page_load", "tap_login", "login_result", "qr_confirm_result",
    "js_error", "js_reject",
    "fs_arm", "fs_tap", "fs_ok", "fs_fail", "fs_state",
}
_MAX_PER_MIN = 40
_MAX_IPS = 5000
_rate: dict[str, list[float]] = {}


def _allowed(ip: str) -> bool:
    now = time.time()
    arr = [t for t in _rate.get(ip, []) if now - t < 60]
    if len(arr) >= _MAX_PER_MIN:
        _rate[ip] = arr
        return False
    arr.append(now)
    _rate[ip] = arr
    if len(_rate) > _MAX_IPS:
        _rate.clear()
    return True


def _s(v, n: int = 180) -> str:
    return str(v if v is not None else "")[:n].replace("\n", " ").replace("\r", " ")


@route("POST", "/client/log")
def handle_client_log(h, q, payload=None):
    try:
        ip = str(h._client_ip() or "")
    except Exception:
        ip = str((getattr(h, "client_address", ("",)) or ("",))[0] or "")
    if not _allowed(ip):
        h._send_result({"ok": True})
        return
    p = payload if isinstance(payload, dict) else {}
    ev = _s(p.get("event"), 24)
    rec = {
        "ev": ev if ev in _EVENTS else "other",
        "ip": ip,
        "v": _s(p.get("v"), 8),
        "key": 1 if p.get("key") else 0,
        "tk": p.get("tk"),
        "busy": p.get("busy"),
        "p": p.get("p"),
        "w": p.get("w"),
        "ok": p.get("ok"),
        "e": _s(p.get("e"), 40),
        "m": _s(p.get("m"), 160),
        "ln": p.get("ln"),
        "ua": _s(p.get("ua"), 120),
    }
    print("NOVA_CLIENT " + json.dumps(rec, ensure_ascii=False), flush=True)
    h._send_result({"ok": True})
