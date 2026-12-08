# -*- coding: utf-8 -*-
"""表结构版本化：按 `migrations/NNNN_*.sql` 顺序应用，并在 `schema_migrations` 里记账。

- 生产首次启动时，`ensure_tables()` 已建好现有表；`0001_baseline.sql` 只做基线登记。
- 后续改表结构：新增一个编号递增的 SQL 文件，禁止修改已应用过的文件。
"""

from __future__ import annotations

import os
import re

from core.common import now_iso

_FILE_RE = re.compile(r"^(\d{4})_.+\.sql$")


def migrations_dir() -> str:
    app_dir = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    return os.path.join(app_dir, "migrations")


def _ensure_table(conn) -> None:
    conn.execute(
        "CREATE TABLE IF NOT EXISTS schema_migrations("
        "version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at TEXT NOT NULL)"
    )


def schema_version(conn) -> int:
    """当前已应用的最高版本；表不存在时返回 0。"""
    try:
        cur = conn.execute("SELECT COALESCE(MAX(version), 0) FROM schema_migrations")
        row = cur.fetchone()
        return int((row or [0])[0] or 0)
    except Exception:
        return 0


def _list_files(base: str) -> list[tuple[int, str, str]]:
    out: list[tuple[int, str, str]] = []
    try:
        names = sorted(os.listdir(base))
    except Exception:
        return out
    for name in names:
        m = _FILE_RE.match(name)
        if not m:
            continue
        out.append((int(m.group(1)), name, os.path.join(base, name)))
    return sorted(out)


def apply_migrations(conn) -> dict:
    """应用未执行的迁移；返回本次执行列表与当前版本。"""
    _ensure_table(conn)
    cur = conn.execute("SELECT version FROM schema_migrations")
    applied = {int(r[0]) for r in (cur.fetchall() or [])}

    ran: list[int] = []
    for version, name, path in _list_files(migrations_dir()):
        if version in applied:
            continue
        try:
            with open(path, "r", encoding="utf-8") as f:
                sql = f.read()
        except Exception:
            continue
        if sql.strip():
            conn.execute(sql)
        conn.execute(
            "INSERT INTO schema_migrations(version, name, applied_at) VALUES(?,?,?)",
            (int(version), str(name), now_iso()),
        )
        applied.add(version)
        ran.append(int(version))

    return {"applied": ran, "version": max(applied) if applied else 0}
