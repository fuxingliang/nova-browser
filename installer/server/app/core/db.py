# -*- coding: utf-8 -*-
"""数据库连接层：SQLite / PostgreSQL 双栈。

Phase 4 从 install_server.py 抽出。约定：
- 本模块在 install_server 打 `sqlite3.connect = db_connect` 补丁**之前**导入，
  因此 `_SQLITE_CONNECT` 拿到的是标准库原始函数。
- 连接池状态只存在这里；主入口的 `db_init()` 调用 `init_pool()`。
"""

from __future__ import annotations

import os
import re
import sqlite3
from typing import Any

try:
    import psycopg2
    from psycopg2.pool import ThreadedConnectionPool
    import psycopg2.extras
except Exception:
    psycopg2 = None
    ThreadedConnectionPool = None


class _DbOpenError(RuntimeError):
    pass


_PG_POOL: Any = None
_PG_DSN: str = ""
_SQLITE_CONNECT = sqlite3.connect


def _sql_placeholders_to_pg(sql: str) -> str:
    if "?" not in sql:
        return sql
    return sql.replace("?", "%s")


_UPSERT_PK: dict[str, tuple[str, ...]] = {
    "meta": ("k",),
    "im_session_seq": ("room_id", "from_user_no", "session_id"),
    "im_remarks": ("user_no", "target_user_no"),
    "friends": ("user_no", "friend_user_no"),
    "group_mute": ("room_id", "user_no"),
    # 校园版（Nova 浏览器授权）
    "user_orgs": ("user_no", "org_code"),
    "org_features": ("org_code", "feature_code"),
    "cloud_backups": ("user_no",),
    "nova_exam_shares": ("share_id",),
    "class_rosters": ("user_no",),
    "nova_students": ("student_key",),
    "nova_exams": ("user_no", "exam_id"),
    "nova_scores": ("user_no", "exam_id", "student_key"),
    "nova_bind_codes": ("code_hash",),
    "nova_parent_students": ("parent_user_no", "student_key"),
}


def _sql_translate(sql: str) -> str:
    s = str(sql or "")
    up = s.lstrip().upper()
    if up.startswith("BEGIN IMMEDIATE"):
        return "BEGIN"
    if up.startswith("PRAGMA "):
        return "SELECT 1"

    if "COLLATE" in up and "NOCASE" in up:
        s = re.sub(r"\s+COLLATE\s+NOCASE\b", "", s, flags=re.IGNORECASE)

    if up.startswith("INSERT OR IGNORE INTO"):
        s2 = re.sub(r"^\s*INSERT\s+OR\s+IGNORE\s+INTO\s+", "INSERT INTO ", s, flags=re.IGNORECASE)
        if re.search(r"\bON\s+CONFLICT\b", s2, flags=re.IGNORECASE):
            return s2
        return s2.rstrip().rstrip(";") + " ON CONFLICT DO NOTHING"

    if up.startswith("INSERT OR REPLACE INTO"):
        s2 = re.sub(r"^\s*INSERT\s+OR\s+REPLACE\s+INTO\s+", "INSERT INTO ", s, flags=re.IGNORECASE).rstrip().rstrip(";")
        m = re.match(r"^\s*INSERT\s+INTO\s+([a-zA-Z_][a-zA-Z0-9_]*)\s*\(([^)]+)\)\s*VALUES\s*\(", s2, flags=re.IGNORECASE)
        if not m:
            return s2 + " ON CONFLICT DO NOTHING"
        table = str(m.group(1) or "").strip()
        cols = [c.strip() for c in str(m.group(2) or "").split(",") if c.strip()]
        pk = _UPSERT_PK.get(table)
        if not pk:
            return s2 + " ON CONFLICT DO NOTHING"
        set_cols = [c for c in cols if c not in pk]
        if not set_cols:
            return s2 + f" ON CONFLICT ({', '.join(pk)}) DO NOTHING"
        set_sql = ", ".join([f"{c}=EXCLUDED.{c}" for c in set_cols])
        return s2 + f" ON CONFLICT ({', '.join(pk)}) DO UPDATE SET {set_sql}"

    return s


class _PgConn:
    def __init__(self, raw_conn, pool):
        self._conn = raw_conn
        self._pool = pool
        self.row_factory = None

    def execute(self, sql: str, params: tuple | list | None = None):
        q = _sql_placeholders_to_pg(_sql_translate(sql))
        if self.row_factory == sqlite3.Row:
            cur = self._conn.cursor(cursor_factory=psycopg2.extras.DictCursor)
        else:
            cur = self._conn.cursor()
        try:
            if params is None:
                cur.execute(q)
            else:
                cur.execute(q, params)
        except Exception as e:
            # Log the error and the SQL to help debugging
            print(f"DB Error: {e}")
            print(f"SQL: {q}")
            if params:
                print(f"Params: {params}")
            raise
        return cur

    def executemany(self, sql: str, seq_of_params):
        """批量执行（psycopg2 原生支持；SQLite 侧直接用原生 executemany）。"""
        q = _sql_placeholders_to_pg(_sql_translate(sql))
        cur = self._conn.cursor()
        try:
            cur.executemany(q, seq_of_params)
        except Exception as e:
            print(f"DB Error: {e}")
            print(f"SQL: {q}")
            raise
        return cur

    def commit(self):
        self._conn.commit()

    def rollback(self):
        self._conn.rollback()

    def cursor(self):
        if self.row_factory == sqlite3.Row:
            return self._conn.cursor(cursor_factory=psycopg2.extras.DictCursor)
        return self._conn.cursor()

    def close(self):
        try:
            self._pool.putconn(self._conn)
        except Exception:
            try:
                self._conn.close()
            except Exception:
                pass

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc, tb):
        try:
            if exc_type is None:
                self._conn.commit()
            else:
                self._conn.rollback()
        except Exception:
            pass
        self.close()
        return False


class _AutoCloseSqliteConn(sqlite3.Connection):
    def __exit__(self, exc_type, exc, tb):
        try:
            sqlite3.Connection.__exit__(self, exc_type, exc, tb)
        except Exception:
            try:
                if exc_type is None:
                    self.commit()
                else:
                    self.rollback()
            except Exception:
                pass
        try:
            self.close()
        except Exception:
            pass
        return False


def init_pool(dsn: str) -> None:
    """初始化 PostgreSQL 连接池；未配置 psycopg2/DSN 时抛 _DbOpenError。"""
    global _PG_POOL, _PG_DSN
    if not psycopg2 or not ThreadedConnectionPool:
        raise _DbOpenError("psycopg2_missing")
    dsn2 = str(dsn or "").strip()
    if not dsn2:
        raise _DbOpenError("missing_pg_dsn")
    _PG_DSN = dsn2
    if _PG_POOL is None:
        _PG_POOL = ThreadedConnectionPool(minconn=1, maxconn=int(os.environ.get("YUN_PG_MAXCONN") or "20"), dsn=_PG_DSN)


def db_connect(_dsn_unused: str | None = None, *args, **kwargs):
    if _PG_POOL is None:
        if _dsn_unused is None:
            raise _DbOpenError("pg_not_initialized")
        if kwargs.get("factory") is None:
            kwargs["factory"] = _AutoCloseSqliteConn
        return _SQLITE_CONNECT(_dsn_unused, *args, **kwargs)
    try:
        raw = _PG_POOL.getconn()
        raw.autocommit = False
        return _PgConn(raw, _PG_POOL)
    except Exception as e:
        raise _DbOpenError(str(e))
