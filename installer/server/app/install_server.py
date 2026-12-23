from __future__ import annotations
import argparse
import hashlib
import os
import secrets
import sqlite3

from core.accounts import _login_guard  # noqa: F401
from core.auth import _require_token  # noqa: F401
from core.common import _set_meta_str
from core.db import db_connect, init_pool
from core.migrations import apply_migrations
from core.runtime import bind_host
from core.tables import _SCHEMA_LOCK, ensure_tables  # noqa: F401

bind_host(globals())

# 导入即注册路由（features/* 通过 @route 装饰器自行登记）。
import features.admin  # noqa: F401
from features.admin_accounts import _campus_next_user_no  # noqa: F401
import features.assist  # noqa: F401
import features.auth  # noqa: F401
import features.board_images  # noqa: F401
import features.board_questions  # noqa: F401
import features.bridge  # noqa: F401
import features.cloud  # noqa: F401
import features.exam_share  # noqa: F401
import features.im  # noqa: F401
from features.im import *  # noqa: F401,F403
import features.marking  # noqa: F401
import features.observations  # noqa: F401
import features.parent  # noqa: F401
import features.qr_login  # noqa: F401
import features.recordings  # noqa: F401
import features.exam_archive  # noqa: F401
import features.files  # noqa: F401
import features.llm_profile  # noqa: F401
import features.rosters  # noqa: F401
import features.scores  # noqa: F401
import features.update  # noqa: F401

from http_server import Handler, InstallServer, _SERVER_BUILD

try:
    import websockets
except Exception:
    websockets = None



def db_init(dsn: str):
    """初始化 PostgreSQL 连接池并建表；无 psycopg2 / DSN 为空时抛 _DbOpenError。"""
    init_pool(dsn)
    with db_connect() as conn:
        ensure_tables(
            conn,
            public_room_member_limit=_IM_PUBLIC_ROOM_MEMBER_LIMIT,
            es_bootstrap=_im_ensure_es_indices,
        )
        apply_migrations(conn)
        conn.commit()


sqlite3.connect = db_connect



def _ensure_admin_token(cfg_token: str | None) -> str:
    t = str(cfg_token or "").strip()
    if t:
        return t
    t = str(
        os.environ.get("YUN_INSTALL_ADMIN_TOKEN")
        or os.environ.get("YUNXIANG_ADMIN_TOKEN")
        or os.environ.get("ADMIN_TOKEN")
        or ""
    ).strip()
    return t


def _resolve_admin_token(db_path: str, cfg_token: str | None) -> tuple[str, bool]:
    expected = _ensure_admin_token(cfg_token)
    try:
        with sqlite3.connect(db_path) as conn:
            ensure_tables(conn)
            if expected:
                try:
                    _set_meta_str(conn, "admin_token", expected)
                    conn.commit()
                except Exception:
                    pass
                return expected, False

            cur = conn.execute("SELECT v FROM meta WHERE k='admin_token'")
            row = cur.fetchone()
            from_db = str(row[0] or "").strip() if row else ""
            if from_db:
                return from_db, False

            generated = secrets.token_urlsafe(32)
            _set_meta_str(conn, "admin_token", generated)
            conn.commit()
            return generated, True
    except Exception:
        return expected, False




def serve(host: str, port: int, db_path: str, admin_token: str, ws_port: int = 0):
    dsn = str(db_path or "").strip()
    db_init(dsn)
    features.im.attach()
    features.auth.attach()
    features.parent.attach()

    resolved_token, generated = _resolve_admin_token(dsn, admin_token)

    srv = InstallServer((str(host), int(port)), Handler, db_path=dsn, admin_token=resolved_token)
    print(f"build={_SERVER_BUILD}")
    # 不打印令牌明文（journalctl 可见）；只留指纹，便于确认轮换后是否生效。
    # 需要取令牌时在服务器本地执行：python3 install_server.py --print-admin-token
    if resolved_token:
        fp = hashlib.sha256(str(resolved_token).encode("utf-8")).hexdigest()[:8]
        print(f"admin_token_fp=sha256:{fp}")
    if generated:
        print("admin_token_was_generated=True")
    print(f"install server on http://{host}:{port}")
    try:
        if int(ws_port) > 0:
            if features.im.start_im_ws(db_path=dsn, host=host, port=int(ws_port)):
                print(f"im ws on ws://{host}:{int(ws_port)}")
            else:
                print("im ws disabled (missing websockets or start failed)")
    except Exception:
        pass
    srv.serve_forever()


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--host", default=os.environ.get("HOST") or "0.0.0.0")
    p.add_argument("--port", type=int, default=int(os.environ.get("PORT") or "9001"))
    p.add_argument("--ws-port", type=int, default=int(os.environ.get("IM_WS_PORT") or "0"))
    p.add_argument(
        "--db",
        default=os.environ.get("YUN_PG_DSN") or os.environ.get("PG_DSN") or os.environ.get("DATABASE_URL") or "dbname=yunxiang user=yunxiang",
    )
    p.add_argument(
        "--admin-token",
        default=os.environ.get("YUN_INSTALL_ADMIN_TOKEN")
        or os.environ.get("YUNXIANG_ADMIN_TOKEN")
        or os.environ.get("ADMIN_TOKEN")
        or "",
    )
    p.add_argument("--print-admin-token", action="store_true")
    args = p.parse_args()

    if bool(args.print_admin_token):
        dsn = str(args.db or "").strip()
        if not dsn:
            print("")
            return
        db_init(dsn)
        tok, _generated = _resolve_admin_token(dsn, args.admin_token)
        print(str(tok or "").strip())
        return

    serve(args.host, int(args.port), args.db, args.admin_token, ws_port=int(args.ws_port))


if __name__ == "__main__":
    main()
