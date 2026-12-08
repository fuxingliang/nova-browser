# -*- coding: utf-8 -*-
"""跨功能共享的小工具：时间、meta 读写、审计日志、版本号归一化。

Phase 4 从 install_server.py 抽出；这里不依赖主入口，任何模块都可以直接 import。
"""

from __future__ import annotations

import json
import re
from datetime import datetime, timezone
from typing import Any


def now_iso() -> str:
    return datetime.now(timezone.utc).isoformat()


def _parse_iso(s: str) -> datetime | None:
    t = str(s or "").strip()
    if not t:
        return None
    try:
        return datetime.fromisoformat(t)
    except Exception:
        return None


def _iso_to_ts(s: str) -> float | None:
    dt = _parse_iso(s)
    if not dt:
        return None
    if dt.tzinfo is None:
        try:
            dt = dt.replace(tzinfo=datetime.now().astimezone().tzinfo)
        except Exception:
            dt = dt.replace(tzinfo=timezone.utc)
    try:
        return dt.timestamp()
    except Exception:
        return None


def _get_meta_int(conn: Any, k: str, default: int) -> int:
    cur = conn.execute("SELECT v FROM meta WHERE k=?", (str(k),))
    row = cur.fetchone()
    if not row:
        return int(default)
    try:
        return int(str(row[0]))
    except Exception:
        return int(default)


def _set_meta_int(conn: Any, k: str, v: int):
    conn.execute("INSERT OR REPLACE INTO meta(k,v) VALUES(?, ?)", (str(k), str(int(v))))


def _get_meta_str(conn: Any, k: str, default: str = "") -> str:
    cur = conn.execute("SELECT v FROM meta WHERE k=?", (str(k),))
    row = cur.fetchone()
    if not row:
        return str(default or "")
    return str(row[0] or "").strip() or str(default or "")


def _set_meta_str(conn: Any, k: str, v: str):
    conn.execute("INSERT OR REPLACE INTO meta(k,v) VALUES(?, ?)", (str(k), str(v or "").strip()))


def _audit_append(conn: Any, actor: str, ip: str, action: str, detail: dict) -> None:
    t = now_iso()
    conn.execute(
        "INSERT INTO admin_audit_log(at, actor, ip, action, detail_json) VALUES(?,?,?,?,?)",
        (t, str(actor or "").strip() or "-", str(ip or "").strip() or "-", str(action or "").strip(),
         json.dumps(detail or {}, ensure_ascii=False)),
    )


def _normalize_release_version_str(v: str) -> str:
    s = str(v or "").strip()
    if not s:
        return ""
    s = s.replace("\u200b", "").replace("\ufeff", "")
    s = re.sub(r"\s+", " ", s).strip()
    s = s.replace("_", " ")
    s = re.sub(r"\s+", " ", s).strip()
    for _ in range(3):
        if len(s) >= 2 and s[0] == s[-1] and s[0] in ("`", '"', "'"):
            s = s[1:-1]
            s = re.sub(r"\s+", " ", s).strip()
            continue
        break
    if s.lower().endswith(".exe"):
        s = s[:-4].strip()
    m = re.search(r"[vV](\d+\.\d+\.\d+.*)$", s)
    if m:
        s = str(m.group(1) or "").strip()
    s = re.sub(r"\s+", " ", s).strip()
    return s


def _normalize_url_str(v: str) -> str:
    s = str(v or "").strip()
    if not s:
        return ""
    s = s.replace("\u200b", "").replace("\ufeff", "")
    s = re.sub(r"\s+", " ", s).strip()
    for _ in range(3):
        if len(s) >= 2 and s[0] == s[-1] and s[0] in ("`", '"', "'"):
            s = s[1:-1]
            s = re.sub(r"\s+", " ", s).strip()
            continue
        break
    return s.strip()
