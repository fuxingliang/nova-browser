# -*- coding: utf-8 -*-
"""账号安全日志：登录 / 激活 / 打开浏览器 的 IP、地点、设备与时间。

- 只追加，不修改历史记录。
- 地点按 IP 解析：内网地址直接标记「内网」，公网地址查一次后缓存 24 小时。
- 解析失败不影响登录，地点留空，管理端显示「—」。
"""

from __future__ import annotations

import ipaddress
import json
import threading
import time
import urllib.request
from datetime import datetime, timedelta, timezone

from core.common import _parse_iso, now_iso

# 事件类型（前端展示文案在 admin/index.html 里映射）
EVENT_ACTIVATE = "activate"
EVENT_LOGIN = "login"
EVENT_QR_LOGIN = "qr_login"
EVENT_APP_OPEN = "app_open"

_LOC_TTL_SEC = 24 * 3600
_LOC_FAIL_TTL_SEC = 300
_LOC_TIMEOUT_SEC = 2.5
_LOC_CACHE: dict[str, tuple[float, str]] = {}
_LOC_LOCK = threading.Lock()


def _is_private_ip(ip: str) -> bool:
    try:
        addr = ipaddress.ip_address(ip)
    except ValueError:
        return True
    return bool(
        addr.is_private or addr.is_loopback or addr.is_link_local
        or addr.is_reserved or addr.is_multicast or addr.is_unspecified
    )


def resolve_location(ip: str) -> str:
    """把 IP 解析成「中国 · 湖南 · 长沙」；内网/非法地址返回「内网」或空串。"""
    ip_s = str(ip or "").strip()
    if not ip_s:
        return ""
    if _is_private_ip(ip_s):
        return "内网"
    now = time.time()
    with _LOC_LOCK:
        hit = _LOC_CACHE.get(ip_s)
        if hit and hit[0] > now:
            return hit[1]
    loc = ""
    try:
        url = f"http://ip-api.com/json/{ip_s}?lang=zh-CN&fields=status,country,regionName,city"
        req = urllib.request.Request(url, headers={"User-Agent": "Nova/1.0"})
        with urllib.request.urlopen(req, timeout=_LOC_TIMEOUT_SEC) as resp:
            data = json.loads(resp.read().decode("utf-8", "replace"))
        if str(data.get("status") or "") == "success":
            parts = [
                str(data.get("country") or "").strip(),
                str(data.get("regionName") or "").strip(),
                str(data.get("city") or "").strip(),
            ]
            loc = " · ".join([p for p in parts if p])
    except Exception:
        loc = ""
    with _LOC_LOCK:
        if len(_LOC_CACHE) > 2000:
            _LOC_CACHE.clear()
        # 成功缓存 24 小时；失败只缓存 5 分钟，避免上游临时抖动导致一整天都没有地点。
        _LOC_CACHE[ip_s] = (now + (_LOC_TTL_SEC if loc else _LOC_FAIL_TTL_SEC), loc)
    return loc


def record_login_event(
    conn,
    user_no: object,
    event: str,
    ip: object = "",
    device_id: object = "",
    user_agent: object = "",
) -> None:
    """写一条安全日志；任何异常都不能影响登录主流程。"""
    try:
        ip_s = str(ip or "").strip()[:64]
        loc = resolve_location(ip_s)[:120]
        conn.execute(
            "INSERT INTO user_login_logs(user_no, event, ip, location, device_id, user_agent, created_at) "
            "VALUES(?,?,?,?,?,?,?)",
            (
                int(user_no),
                str(event or "").strip()[:32],
                ip_s,
                loc,
                str(device_id or "").strip()[:128],
                str(user_agent or "").strip()[:300],
                now_iso(),
            ),
        )
    except Exception:
        pass


def maybe_record_app_open(
    conn,
    user_no: object,
    device_id: object = "",
    ip: object = "",
    user_agent: object = "",
    interval_hours: int = 6,
) -> None:
    """客户端启动会调 /auth/info；同一设备 interval_hours 内只记一条，避免刷屏。"""
    try:
        uno = int(user_no)
        did = str(device_id or "").strip()
        cur = conn.execute(
            "SELECT created_at FROM user_login_logs WHERE user_no=? AND event=? AND device_id=? "
            "ORDER BY id DESC LIMIT 1",
            (uno, EVENT_APP_OPEN, did),
        )
        row = cur.fetchone()
        if row:
            last = _parse_iso(str(row[0] or ""))
            if last is not None:
                if last.tzinfo is None:
                    last = last.replace(tzinfo=timezone.utc)
                if datetime.now(timezone.utc) - last < timedelta(hours=max(1, int(interval_hours))):
                    return
        record_login_event(conn, uno, EVENT_APP_OPEN, ip, did, user_agent)
    except Exception:
        pass


def recent_login_map(conn, user_nos: list[int]) -> dict[int, dict]:
    """批量取每个用户最近一条安全日志（用户列表展示用）。"""
    ids = sorted({int(x) for x in user_nos if int(x or 0) > 0})
    if not ids:
        return {}
    marks = ",".join(["?"] * len(ids))
    cur = conn.execute(
        f"""
        SELECT l.user_no, l.event, l.ip, l.location, l.device_id, l.user_agent, l.created_at
        FROM user_login_logs l
        JOIN (
            SELECT user_no, MAX(id) AS mid FROM user_login_logs
            WHERE user_no IN ({marks}) GROUP BY user_no
        ) t ON t.mid = l.id
        """,
        tuple(ids),
    )
    out: dict[int, dict] = {}
    for r in cur.fetchall() or []:
        out[int(r[0])] = {
            "event": str(r[1] or ""),
            "ip": str(r[2] or ""),
            "location": str(r[3] or ""),
            "device_id": str(r[4] or ""),
            "user_agent": str(r[5] or ""),
            "at": str(r[6] or ""),
        }
    return out
