# -*- coding: utf-8 -*-
"""数据库建表与轻量结构升级（从 install_server.py 迁出）。

`ensure_tables()` 负责建表、补列、种子数据；可重复调用，进程内只执行一次。
`public_room_member_limit` / `es_bootstrap` 由入口注入，避免 core 反向依赖 features。
"""

from __future__ import annotations

import threading
from typing import Any

from core.common import now_iso



_SCHEMA_LOCK = threading.Lock()
_SCHEMA_INIT_DONE = False


def ensure_tables(conn: Any, *, public_room_member_limit: int = 500, es_bootstrap=None):
    global _SCHEMA_INIT_DONE
    if _SCHEMA_INIT_DONE:
        try:
            cur = conn.execute("SELECT to_regclass('public.meta')")
            row = cur.fetchone()
            if row and row[0]:
                return
        except Exception:
            try:
                conn.rollback()
            except Exception:
                pass
        try:
            cur = conn.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='meta' LIMIT 1")
            row = cur.fetchone()
            if row:
                return
        except Exception:
            try:
                conn.rollback()
            except Exception:
                pass

    with _SCHEMA_LOCK:
        if _SCHEMA_INIT_DONE:
            try:
                cur = conn.execute("SELECT to_regclass('public.meta')")
                row = cur.fetchone()
                if row and row[0]:
                    return
            except Exception:
                try:
                    conn.rollback()
                except Exception:
                    pass
            try:
                cur = conn.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='meta' LIMIT 1")
                row = cur.fetchone()
                if row:
                    return
            except Exception:
                try:
                    conn.rollback()
                except Exception:
                    pass

        is_pg = False
        try:
            cur = conn.execute("SELECT 1 FROM pg_class LIMIT 1")
            cur.fetchone()
            is_pg = True
        except Exception:
            is_pg = False

        def _add_column(table: str, col_name: str, col_def: str):
            try:
                if is_pg:
                    conn.execute(f"ALTER TABLE {table} ADD COLUMN IF NOT EXISTS {col_name} {col_def}")
                    return
            except Exception:
                pass
            try:
                cur = conn.execute(f"PRAGMA table_info({table})")
                rows = cur.fetchall() or []
                cols = {str(r[1]) for r in rows if len(r) > 1}
                if str(col_name) in cols:
                    return
                conn.execute(f"ALTER TABLE {table} ADD COLUMN {col_name} {col_def}")
            except Exception:
                pass

        def _table_columns(table: str) -> list[str]:
            if is_pg:
                try:
                    cur = conn.execute(
                        "SELECT column_name FROM information_schema.columns WHERE table_name=?",
                        (table,),
                    )
                    return [str(r[0]) for r in (cur.fetchall() or [])]
                except Exception:
                    return []
            try:
                cur = conn.execute(f"PRAGMA table_info({table})")
                rows = cur.fetchall() or []
                return [str(r[1]) for r in rows]
            except Exception:
                return []

        def _installs_pk_cols() -> list[str]:
            if is_pg:
                try:
                    cur = conn.execute(
                        """
                        SELECT a.attname
                        FROM pg_index i
                        JOIN pg_attribute a ON a.attrelid=i.indrelid AND a.attnum = ANY(i.indkey)
                        WHERE i.indrelid = 'installs'::regclass AND i.indisprimary
                        ORDER BY array_position(i.indkey, a.attnum)
                        """
                    )
                    return [str(r[0]) for r in (cur.fetchall() or [])]
                except Exception:
                    return []
            try:
                cur = conn.execute("PRAGMA table_info(installs)")
                rows = cur.fetchall() or []
                pk_cols = []
                for r in rows:
                    try:
                        pk = int(r[5] or 0)
                    except Exception:
                        pk = 0
                    if pk > 0:
                        pk_cols.append((pk, str(r[1])))
                pk_cols.sort()
                return [name for _, name in pk_cols]
            except Exception:
                return []

        def _migrate_installs_if_needed():
            pk_cols = _installs_pk_cols()
            if not pk_cols or pk_cols == ["device_id", "user_no"]:
                return
            cols = set(_table_columns("installs"))
            if not cols:
                return

            def _col(name: str, default_expr: str) -> str:
                return name if name in cols else default_expr

            try:
                conn.execute("DROP TABLE IF EXISTS installs_new")
            except Exception:
                pass
            try:
                conn.execute(
                    """
                    CREATE TABLE installs_new (
                        device_id TEXT NOT NULL,
                        user_no INTEGER NOT NULL,
                        first_seen_at TEXT NOT NULL,
                        last_seen_at TEXT NOT NULL,
                        app_version TEXT,
                        os TEXT,
                        remark TEXT NOT NULL DEFAULT '',
                        disabled INTEGER NOT NULL DEFAULT 0,
                        deleted_at TEXT NOT NULL DEFAULT '',
                        PRIMARY KEY(device_id, user_no)
                    )
                    """
                )
                conn.execute(
                    f"""
                    INSERT INTO installs_new(device_id,user_no,first_seen_at,last_seen_at,app_version,os,remark,disabled,deleted_at)
                    SELECT
                        {_col('device_id', "''")},
                        {_col('user_no', '0')},
                        {_col('first_seen_at', "''")},
                        {_col('last_seen_at', "''")},
                        {_col('app_version', 'NULL')},
                        {_col('os', 'NULL')},
                        {_col('remark', "''")},
                        {_col('disabled', '0')},
                        {_col('deleted_at', "''")}
                    FROM installs
                    """
                )
                conn.execute("DROP TABLE installs")
                conn.execute("ALTER TABLE installs_new RENAME TO installs")
            except Exception:
                try:
                    conn.execute("DROP TABLE IF EXISTS installs_new")
                except Exception:
                    pass

        citext_ok = False
        try:
            conn.execute("CREATE EXTENSION IF NOT EXISTS citext")
        except Exception:
            pass
        try:
            cur = conn.execute("SELECT to_regtype('citext')")
            row = cur.fetchone()
            citext_ok = bool(row and row[0])
        except Exception:
            citext_ok = False

        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS meta (
                k TEXT PRIMARY KEY,
                v TEXT NOT NULL
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS users (
                user_no INTEGER PRIMARY KEY,
                username TEXT UNIQUE NOT NULL,
                password_hash TEXT NOT NULL,
                salt TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS installs (
                device_id TEXT NOT NULL,
                user_no INTEGER NOT NULL,
                first_seen_at TEXT NOT NULL,
                last_seen_at TEXT NOT NULL,
                app_version TEXT,
                os TEXT,
                remark TEXT NOT NULL DEFAULT '',
                disabled INTEGER NOT NULL DEFAULT 0,
                deleted_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(device_id, user_no)
            )
            """
        )

        _add_column("installs", "remark", "TEXT NOT NULL DEFAULT ''")
        _add_column("installs", "disabled", "INTEGER NOT NULL DEFAULT 0")
        _add_column("installs", "deleted_at", "TEXT NOT NULL DEFAULT ''")
        _migrate_installs_if_needed()
        cur = conn.execute("SELECT v FROM meta WHERE k='next_user_no'")
        row = cur.fetchone()
        if not row:
            conn.execute("INSERT OR REPLACE INTO meta(k,v) VALUES('next_user_no', ?)", ("101",))

        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS im_tokens (
                token TEXT PRIMARY KEY,
                device_id TEXT NOT NULL DEFAULT '',
                user_no INTEGER NOT NULL,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL
            )
            """
        )
        _add_column("im_tokens", "device_id", "TEXT NOT NULL DEFAULT ''")
        conn.execute("CREATE INDEX IF NOT EXISTS idx_im_tokens_user_no ON im_tokens(user_no)")
        conn.execute("CREATE INDEX IF NOT EXISTS idx_im_tokens_device_id ON im_tokens(device_id)")

        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS im_rooms (
                room_id TEXT PRIMARY KEY,
                kind TEXT NOT NULL,
                title TEXT NOT NULL,
                created_at TEXT NOT NULL
            )
            """
        )
        try:
            conn.execute("DROP INDEX IF EXISTS idx_im_rooms_title_unique")
        except Exception:
            try:
                conn.rollback()
            except Exception:
                pass
        try:
            conn.execute("CREATE INDEX IF NOT EXISTS idx_im_rooms_title ON im_rooms(title)")
        except Exception:
            try:
                conn.rollback()
            except Exception:
                pass
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS im_remarks (
                user_no INTEGER NOT NULL,
                target_user_no INTEGER NOT NULL,
                remark TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY(user_no, target_user_no)
            )
            """
        )
        _add_column("im_rooms", "status", "TEXT NOT NULL DEFAULT 'active'")
        _add_column("im_rooms", "customer_ref", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_rooms", "owner_user_no", "INTEGER NOT NULL DEFAULT 0")
        _add_column("im_rooms", "member_limit", "INTEGER NOT NULL DEFAULT 0")
        _add_column("im_rooms", "remark", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_rooms", "updated_at", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_rooms", "history_ver", "INTEGER NOT NULL DEFAULT 1")
        conn.execute("CREATE INDEX IF NOT EXISTS idx_im_rooms_status ON im_rooms(status)")
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS im_room_members (
                room_id TEXT NOT NULL,
                user_no INTEGER NOT NULL,
                role TEXT NOT NULL,
                joined_at TEXT NOT NULL,
                PRIMARY KEY(room_id, user_no)
            )
            """
        )
        conn.execute("CREATE INDEX IF NOT EXISTS idx_im_room_members_user_no ON im_room_members(user_no)")

        if is_pg:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS admin_audit_log (
                    id BIGSERIAL PRIMARY KEY,
                    at TEXT NOT NULL,
                    actor TEXT NOT NULL,
                    ip TEXT NOT NULL,
                    action TEXT NOT NULL,
                    detail_json TEXT NOT NULL
                )
                """
            )
        else:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS admin_audit_log (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    at TEXT NOT NULL,
                    actor TEXT NOT NULL,
                    ip TEXT NOT NULL,
                    action TEXT NOT NULL,
                    detail_json TEXT NOT NULL
                )
                """
            )
        conn.execute("CREATE INDEX IF NOT EXISTS idx_admin_audit_log_at ON admin_audit_log(at)")

        # 账号安全：登录 / 激活 / 打开浏览器 的 IP、地点、设备与时间。
        # 只追加不修改；按 user_no + id 查询最近记录。
        if is_pg:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS user_login_logs (
                    id BIGSERIAL PRIMARY KEY,
                    user_no INTEGER NOT NULL,
                    event TEXT NOT NULL,
                    ip TEXT NOT NULL DEFAULT '',
                    location TEXT NOT NULL DEFAULT '',
                    device_id TEXT NOT NULL DEFAULT '',
                    user_agent TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL
                )
                """
            )
        else:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS user_login_logs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    user_no INTEGER NOT NULL,
                    event TEXT NOT NULL,
                    ip TEXT NOT NULL DEFAULT '',
                    location TEXT NOT NULL DEFAULT '',
                    device_id TEXT NOT NULL DEFAULT '',
                    user_agent TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL
                )
                """
            )
        conn.execute("CREATE INDEX IF NOT EXISTS idx_user_login_logs_user ON user_login_logs(user_no, id)")
        conn.execute("CREATE INDEX IF NOT EXISTS idx_user_login_logs_at ON user_login_logs(created_at)")

        if is_pg:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS im_messages (
                    id BIGSERIAL PRIMARY KEY,
                    room_id TEXT NOT NULL,
                    from_user_no INTEGER NOT NULL,
                    client_msg_id TEXT NOT NULL DEFAULT '',
                    type TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    created_at TEXT NOT NULL
                )
                """
            )
        else:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS im_messages (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    room_id TEXT NOT NULL,
                    from_user_no INTEGER NOT NULL,
                    client_msg_id TEXT NOT NULL DEFAULT '',
                    type TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    created_at TEXT NOT NULL
                )
                """
            )
        _add_column("im_messages", "client_msg_id", "TEXT NOT NULL DEFAULT ''")
        conn.execute("CREATE INDEX IF NOT EXISTS idx_im_messages_room_id_id ON im_messages(room_id, id)")
        conn.execute("CREATE INDEX IF NOT EXISTS idx_im_messages_from_user_no_created_at ON im_messages(from_user_no, created_at)")
        try:
            conn.execute(
                "CREATE UNIQUE INDEX IF NOT EXISTS idx_im_messages_dedupe ON im_messages(room_id, from_user_no, client_msg_id) WHERE client_msg_id <> ''"
            )
        except Exception:
            pass
        if is_pg:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS im_redactions (
                    room_id TEXT NOT NULL,
                    msg_id BIGINT NOT NULL,
                    redacted_at TEXT NOT NULL,
                    actor TEXT NOT NULL DEFAULT '',
                    reason TEXT NOT NULL DEFAULT '',
                    PRIMARY KEY(room_id, msg_id)
                )
                """
            )
        else:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS im_redactions (
                    room_id TEXT NOT NULL,
                    msg_id INTEGER NOT NULL,
                    redacted_at TEXT NOT NULL,
                    actor TEXT NOT NULL DEFAULT '',
                    reason TEXT NOT NULL DEFAULT '',
                    PRIMARY KEY(room_id, msg_id)
                )
                """
            )
        conn.execute("CREATE INDEX IF NOT EXISTS idx_im_redactions_room_id_msg_id ON im_redactions(room_id, msg_id)")
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS im_session_seq (
                room_id TEXT NOT NULL,
                from_user_no INTEGER NOT NULL,
                session_id TEXT NOT NULL,
                last_seq INTEGER NOT NULL DEFAULT 0,
                last_msg_id INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL,
                PRIMARY KEY(room_id, from_user_no, session_id)
            )
            """
        )
        conn.execute("CREATE INDEX IF NOT EXISTS idx_im_session_seq_room_user ON im_session_seq(room_id, from_user_no)")

        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS im_profiles (
                user_no INTEGER PRIMARY KEY,
                nickname {nickname_type} UNIQUE NOT NULL,
                level TEXT NOT NULL,
                level_mode TEXT NOT NULL DEFAULT 'auto',
                level_major TEXT NOT NULL DEFAULT '',
                level_layer INTEGER NOT NULL DEFAULT 1,
                level_set_by TEXT NOT NULL DEFAULT '',
                level_set_at TEXT NOT NULL DEFAULT '',
                last_seen_at TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL
            )
            """.format(nickname_type=("CITEXT" if citext_ok else "TEXT"))
        )

        if citext_ok:
            try:
                conn.execute("ALTER TABLE im_profiles ALTER COLUMN nickname TYPE CITEXT USING nickname::citext")
            except Exception:
                pass

        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS friends (
                user_no INTEGER NOT NULL,
                friend_user_no INTEGER NOT NULL,
                status TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY(user_no, friend_user_no)
            )
            """
        )
        conn.execute("CREATE INDEX IF NOT EXISTS idx_friends_friend_user_no ON friends(friend_user_no)")

        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS group_mute (
                room_id TEXT NOT NULL,
                user_no INTEGER NOT NULL,
                mute_end_time TEXT NOT NULL,
                operator_user_no INTEGER NOT NULL,
                PRIMARY KEY(room_id, user_no)
            )
            """
        )
        _add_column("im_profiles", "level_mode", "TEXT NOT NULL DEFAULT 'auto'")
        _add_column("im_profiles", "level_major", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "level_layer", "INTEGER NOT NULL DEFAULT 1")
        _add_column("im_profiles", "level_set_by", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "level_set_at", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "last_seen_at", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "remark", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "tags", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "muted_until", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "banned_until", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "teach_role", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "teach_role_set_by", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "teach_role_set_at", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "pledge_ver", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "pledge_accepted_at", "TEXT NOT NULL DEFAULT ''")
        _add_column("im_profiles", "chat_last_at", "TEXT NOT NULL DEFAULT ''")
        conn.execute("CREATE UNIQUE INDEX IF NOT EXISTS idx_im_profiles_nickname ON im_profiles(nickname)")

        # ── 校园版（Nova 浏览器授权）新增表 ────────────────────────
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS organizations (
                org_code TEXT PRIMARY KEY,
                org_name TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'active',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS registration_codes (
                code TEXT PRIMARY KEY,
                org_code TEXT NOT NULL,
                code_type TEXT NOT NULL,
                duration_days INTEGER NOT NULL DEFAULT 365,
                status TEXT NOT NULL DEFAULT 'UNUSED',
                used_by_user_no INTEGER NOT NULL DEFAULT 0,
                used_at TEXT NOT NULL DEFAULT '',
                expire_at TEXT NOT NULL DEFAULT '',
                batch_no TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL
            )
            """
        )
        conn.execute("CREATE INDEX IF NOT EXISTS idx_reg_codes_org ON registration_codes(org_code)")
        conn.execute("CREATE INDEX IF NOT EXISTS idx_reg_codes_status ON registration_codes(status)")
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS user_orgs (
                user_no INTEGER NOT NULL,
                org_code TEXT NOT NULL,
                license_expire_at TEXT NOT NULL,
                last_renew_at TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                PRIMARY KEY(user_no, org_code)
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS user_teaching (
                user_no INTEGER NOT NULL,
                grade TEXT NOT NULL,
                subject TEXT NOT NULL,
                created_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(user_no, grade, subject)
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS features (
                code TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                description TEXT NOT NULL DEFAULT ''
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS org_features (
                org_code TEXT NOT NULL,
                feature_code TEXT NOT NULL,
                enabled INTEGER NOT NULL DEFAULT 1,
                PRIMARY KEY(org_code, feature_code)
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS auth_tokens (
                token TEXT PRIMARY KEY,
                user_no INTEGER NOT NULL,
                device_id TEXT NOT NULL DEFAULT '',
                scope TEXT NOT NULL DEFAULT 'user',
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL
            )
            """
        )
        conn.execute("CREATE INDEX IF NOT EXISTS idx_auth_tokens_user ON auth_tokens(user_no)")
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS cloud_backups (
                user_no INTEGER PRIMARY KEY,
                payload TEXT NOT NULL,
                updated_at TEXT NOT NULL
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_exam_shares (
                share_id TEXT PRIMARY KEY,
                share_code TEXT NOT NULL UNIQUE,
                org_code TEXT NOT NULL DEFAULT '',
                owner_user_no INTEGER NOT NULL,
                owner_name TEXT NOT NULL DEFAULT '',
                name TEXT NOT NULL DEFAULT '',
                subject TEXT NOT NULL DEFAULT '',
                term TEXT NOT NULL DEFAULT '',
                exam_date TEXT NOT NULL DEFAULT '',
                page_count INTEGER NOT NULL DEFAULT 0,
                question_count INTEGER NOT NULL DEFAULT 0,
                plan_json TEXT NOT NULL,
                revoked INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_exam_shares_org "
            "ON nova_exam_shares(org_code, created_at)"
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS class_rosters (
                user_no INTEGER PRIMARY KEY,
                payload TEXT NOT NULL,
                classes INTEGER NOT NULL DEFAULT 0,
                students INTEGER NOT NULL DEFAULT 0,
                ver INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_students (
                student_key TEXT PRIMARY KEY,
                user_no INTEGER NOT NULL,
                class_id TEXT NOT NULL DEFAULT '',
                class_name TEXT NOT NULL DEFAULT '',
                no TEXT NOT NULL DEFAULT '',
                name TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL DEFAULT ''
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_exams (
                user_no INTEGER NOT NULL,
                exam_id TEXT NOT NULL,
                name TEXT NOT NULL DEFAULT '',
                subject TEXT NOT NULL DEFAULT '',
                term TEXT NOT NULL DEFAULT '',
                exam_date TEXT NOT NULL DEFAULT '',
                class_names TEXT NOT NULL DEFAULT '',
                student_count INTEGER NOT NULL DEFAULT 0,
                ver INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (user_no, exam_id)
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_scores (
                user_no INTEGER NOT NULL,
                exam_id TEXT NOT NULL,
                student_key TEXT NOT NULL,
                class_name TEXT NOT NULL DEFAULT '',
                no TEXT NOT NULL DEFAULT '',
                name TEXT NOT NULL DEFAULT '',
                total REAL NOT NULL DEFAULT 0,
                full_score REAL NOT NULL DEFAULT 0,
                detail TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (user_no, exam_id, student_key)
            )
            """
        )
        conn.execute("CREATE INDEX IF NOT EXISTS idx_nova_scores_student ON nova_scores(student_key)")
        # 批改图存档（老师主动选择上传）：只存压缩后的 JPEG，元信息单独记一行
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_exam_images (
                user_no INTEGER NOT NULL,
                exam_id TEXT NOT NULL,
                student_key TEXT NOT NULL,
                page_no INTEGER NOT NULL DEFAULT 1,
                bytes INTEGER NOT NULL DEFAULT 0,
                width INTEGER NOT NULL DEFAULT 0,
                height INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (user_no, exam_id, student_key, page_no)
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_exam_images_exam ON nova_exam_images(user_no, exam_id)"
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_bind_codes (
                code_hash TEXT PRIMARY KEY,
                student_key TEXT NOT NULL,
                user_no INTEGER NOT NULL,
                created_at TEXT NOT NULL DEFAULT '',
                expires_at TEXT NOT NULL DEFAULT '',
                used_at TEXT NOT NULL DEFAULT '',
                used_by INTEGER NOT NULL DEFAULT 0,
                revoked INTEGER NOT NULL DEFAULT 0,
                note TEXT NOT NULL DEFAULT ''
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_parent_students (
                parent_user_no INTEGER NOT NULL,
                student_key TEXT NOT NULL,
                teacher_user_no INTEGER NOT NULL,
                created_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (parent_user_no, student_key)
            )
            """
        )
        # 家长查看成绩的统计：谁在什么时候看过哪个孩子（用于「未看成绩」名单）
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_parent_views (
                parent_user_no INTEGER NOT NULL,
                student_key TEXT NOT NULL,
                last_at TEXT NOT NULL DEFAULT '',
                views INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (parent_user_no, student_key)
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_parent_views_student ON nova_parent_views(student_key)"
        )
        # ── 成绩的组织结构：学校 → 年级 / 科目 → 班级 → 学生 ──────────────────
        # 校级班级目录：同一学校、同一年级、同名班级归并成一条（班级 id 由服务端指派，跨电脑一致）
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_classes (
                org_code TEXT NOT NULL,
                class_id TEXT NOT NULL,
                grade TEXT NOT NULL DEFAULT '',
                name TEXT NOT NULL DEFAULT '',
                owner_user_no INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(org_code, class_id)
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_classes_name ON nova_classes(org_code, grade, name)"
        )
        # 校级学生身份：同一学校同一班同一学号（没学号用姓名）视为同一个人，
        # 这样两位老师各传一次也不会变成两个"学生"，家长的历次成绩能接上。
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_org_students (
                org_code TEXT NOT NULL,
                student_key TEXT NOT NULL,
                class_id TEXT NOT NULL DEFAULT '',
                grade TEXT NOT NULL DEFAULT '',
                class_name TEXT NOT NULL DEFAULT '',
                no TEXT NOT NULL DEFAULT '',
                name TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(org_code, student_key)
            )
            """
        )
        # 老师本机的学生 key → 校级学生 key（老数据回填 + 家长绑定迁移都靠它）
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_student_links (
                user_no INTEGER NOT NULL,
                local_key TEXT NOT NULL,
                org_code TEXT NOT NULL DEFAULT '',
                student_key TEXT NOT NULL,
                updated_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(user_no, local_key)
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_student_links_key ON nova_student_links(org_code, student_key)"
        )
        # 一场考试覆盖了哪些班（按班统计、按班授权都看这张表）
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_exam_classes (
                user_no INTEGER NOT NULL,
                exam_id TEXT NOT NULL,
                org_code TEXT NOT NULL DEFAULT '',
                class_id TEXT NOT NULL DEFAULT '',
                class_name TEXT NOT NULL DEFAULT '',
                grade TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(user_no, exam_id, class_id)
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_exam_classes_exam ON nova_exam_classes(org_code, exam_id)"
        )
        # 校级成绩职务：备课组长(grade+subject) / 年级教学干事(grade) / 教务干事(全校)
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_org_roles (
                user_no INTEGER NOT NULL,
                org_code TEXT NOT NULL,
                role TEXT NOT NULL,
                grade TEXT NOT NULL DEFAULT '',
                subject TEXT NOT NULL DEFAULT '',
                granted_by INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(user_no, org_code, role, grade, subject)
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_org_roles_org ON nova_org_roles(org_code, role, grade, subject)"
        )
        # 班级任课 / 班主任：一个老师 × 一个班 × 一个科目（subject 为空表示班主任，看本班全科）
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_class_teachers (
                org_code TEXT NOT NULL,
                class_id TEXT NOT NULL,
                grade TEXT NOT NULL DEFAULT '',
                class_name TEXT NOT NULL DEFAULT '',
                user_no INTEGER NOT NULL,
                subject TEXT NOT NULL DEFAULT '',
                granted_by INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(org_code, class_id, user_no, subject)
            )
            """
        )
        # 校级班级花名册：每校每班一份，同班各科老师共享（班主任是唯一写权限）
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_class_rosters (
                org_code TEXT NOT NULL,
                class_id TEXT NOT NULL,
                version INTEGER NOT NULL DEFAULT 0,
                term TEXT NOT NULL DEFAULT '',
                students TEXT NOT NULL DEFAULT '[]',
                updated_by INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(org_code, class_id)
            )
            """
        )
        # 课堂观察（表扬 / 待改进 / 违纪）：点名后一键记录，班主任与家长按周月查看
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_classroom_observations (
                obs_id TEXT PRIMARY KEY,
                org_code TEXT NOT NULL DEFAULT '',
                class_id TEXT NOT NULL DEFAULT '',
                class_name TEXT NOT NULL DEFAULT '',
                student_no TEXT NOT NULL DEFAULT '',
                student_name TEXT NOT NULL DEFAULT '',
                kind TEXT NOT NULL DEFAULT 'praise',
                tag TEXT NOT NULL DEFAULT '',
                note TEXT NOT NULL DEFAULT '',
                subject TEXT NOT NULL DEFAULT '',
                teacher_user_no INTEGER NOT NULL DEFAULT 0,
                teacher_name TEXT NOT NULL DEFAULT '',
                lesson_id TEXT NOT NULL DEFAULT '',
                at TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL DEFAULT ''
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_obs_org_class_at "
            "ON nova_classroom_observations(org_code, class_id, at)"
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_obs_org_student_at "
            "ON nova_classroom_observations(org_code, student_no, at)"
        )
        # 考试批次（月考 / 统考）：把同一次考试的各科场次合成一张总分表
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_exam_groups (
                group_id TEXT PRIMARY KEY,
                org_code TEXT NOT NULL DEFAULT '',
                name TEXT NOT NULL DEFAULT '',
                grade TEXT NOT NULL DEFAULT '',
                term TEXT NOT NULL DEFAULT '',
                exam_date TEXT NOT NULL DEFAULT '',
                note TEXT NOT NULL DEFAULT '',
                created_by INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL DEFAULT ''
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_exam_groups_org ON nova_exam_groups(org_code, grade, exam_date)"
        )
        # 批次里挂了哪些科目场次（同一科目可以有多场：不同老师各自上传自己的班）
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_exam_group_items (
                group_id TEXT NOT NULL,
                exam_id TEXT NOT NULL,
                owner_user_no INTEGER NOT NULL DEFAULT 0,
                subject TEXT NOT NULL DEFAULT '',
                full_score REAL NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(group_id, exam_id)
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_exam_group_items_group "
            "ON nova_exam_group_items(group_id, subject)"
        )
        # 教学资料云盘（课件 / 教案 / 练习单 / 题库 / 错题本 / 作业）：每个老师一份私有目录
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_files (
                user_no INTEGER NOT NULL,
                path TEXT NOT NULL,
                size INTEGER NOT NULL DEFAULT 0,
                sha256 TEXT NOT NULL DEFAULT '',
                mime TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (user_no, path)
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_files_sha ON nova_files(user_no, sha256)"
        )
        # 删除墓碑：删掉的路径记下来，多台电脑同步时才能「一起删干净」
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_file_tombs (
                user_no INTEGER NOT NULL,
                path TEXT NOT NULL,
                sha256 TEXT NOT NULL DEFAULT '',
                deleted_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (user_no, path)
            )
            """
        )
        # 共享资源：内容按 sha256 去重，同一份课件被多人共享只存一个内容块
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_shared_files (
                shared_id TEXT PRIMARY KEY,
                org_code TEXT NOT NULL DEFAULT '',
                sha256 TEXT NOT NULL DEFAULT '',
                size INTEGER NOT NULL DEFAULT 0,
                mime TEXT NOT NULL DEFAULT '',
                name TEXT NOT NULL DEFAULT '',
                title TEXT NOT NULL DEFAULT '',
                kind TEXT NOT NULL DEFAULT '',
                grade TEXT NOT NULL DEFAULT '',
                subject TEXT NOT NULL DEFAULT '',
                chapter TEXT NOT NULL DEFAULT '',
                scope TEXT NOT NULL DEFAULT 'group',
                group_grade TEXT NOT NULL DEFAULT '',
                group_subject TEXT NOT NULL DEFAULT '',
                owner_user_no INTEGER NOT NULL DEFAULT 0,
                downloads INTEGER NOT NULL DEFAULT 0,
                status TEXT NOT NULL DEFAULT 'active',
                meta TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL DEFAULT ''
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_shared_org ON nova_shared_files(org_code, status, scope)"
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_shared_sha ON nova_shared_files(sha256)"
        )
        # 谁共享过这份资源（第一个共享的人是 owner；多人共享只记多条，不重复存内容）
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_shared_sharers (
                shared_id TEXT NOT NULL,
                user_no INTEGER NOT NULL,
                created_at TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (shared_id, user_no)
            )
            """
        )
        # 家长可见的课件：老师把某份课件分享给指定班级，班里孩子的家长可查看/下载
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS nova_parent_files (
                share_id TEXT PRIMARY KEY,
                org_code TEXT NOT NULL DEFAULT '',
                class_id TEXT NOT NULL DEFAULT '',
                class_name TEXT NOT NULL DEFAULT '',
                sha256 TEXT NOT NULL DEFAULT '',
                size INTEGER NOT NULL DEFAULT 0,
                mime TEXT NOT NULL DEFAULT '',
                name TEXT NOT NULL DEFAULT '',
                title TEXT NOT NULL DEFAULT '',
                kind TEXT NOT NULL DEFAULT '',
                grade TEXT NOT NULL DEFAULT '',
                subject TEXT NOT NULL DEFAULT '',
                owner_user_no INTEGER NOT NULL DEFAULT 0,
                active INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL DEFAULT ''
            )
            """
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_parent_files_class "
            "ON nova_parent_files(org_code, class_name, active)"
        )
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_nova_parent_files_sha "
            "ON nova_parent_files(org_code, sha256, active)"
        )

        # ── 老师扫码登录（一次性 QR；poll_secret 只给发起登录的电脑）──────────
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS auth_qr_logins (
                qr_key TEXT PRIMARY KEY,
                poll_secret TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'pending',
                user_no INTEGER NOT NULL DEFAULT 0,
                device_id TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                confirmed_at TEXT NOT NULL DEFAULT '',
                used_at TEXT NOT NULL DEFAULT ''
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS password_reset_codes (
                code_hash TEXT PRIMARY KEY,
                user_no INTEGER NOT NULL,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                used_at TEXT NOT NULL DEFAULT '',
                attempts INTEGER NOT NULL DEFAULT 0,
                created_by TEXT NOT NULL DEFAULT ''
            )
            """
        )
        conn.execute("CREATE INDEX IF NOT EXISTS idx_pwd_reset_user ON password_reset_codes(user_no)")
        _add_column("users", "phone", "TEXT NOT NULL DEFAULT ''")
        _add_column("users", "role", "TEXT NOT NULL DEFAULT 'user'")
        _add_column("users", "status", "TEXT NOT NULL DEFAULT 'active'")
        _add_column("users", "admin_org_code", "TEXT NOT NULL DEFAULT ''")
        _add_column("users", "algo", "TEXT NOT NULL DEFAULT 'sha256'")
        _add_column("users", "real_name", "TEXT NOT NULL DEFAULT ''")
        # 成绩的组织维度（老库补列；上传时写入，老数据由 _nova_backfill_org 回填）
        _add_column("nova_exams", "org_code", "TEXT NOT NULL DEFAULT ''")
        _add_column("nova_exams", "owner_user_no", "INTEGER NOT NULL DEFAULT 0")
        _add_column("nova_exams", "full_score", "REAL NOT NULL DEFAULT 0")
        _add_column("nova_exams", "visibility", "TEXT NOT NULL DEFAULT 'org'")
        _add_column("nova_scores", "class_id", "TEXT NOT NULL DEFAULT ''")
        _add_column("nova_scores", "org_student_key", "TEXT NOT NULL DEFAULT ''")
        _add_column("nova_students", "org_code", "TEXT NOT NULL DEFAULT ''")
        _add_column("nova_students", "grade", "TEXT NOT NULL DEFAULT ''")
        conn.execute("CREATE UNIQUE INDEX IF NOT EXISTS idx_users_phone ON users(phone) WHERE phone <> ''")
        conn.execute("INSERT OR IGNORE INTO features(code, name, description) VALUES(?,?,?)", ("marking", "AI 阅卷", ""))
        conn.execute("INSERT OR IGNORE INTO features(code, name, description) VALUES(?,?,?)", ("cloud_sync", "云端收藏同步", ""))
        conn.execute("INSERT OR IGNORE INTO features(code, name, description) VALUES(?,?,?)", ("score_cloud", "成绩上云（家长查询）", ""))


        t = now_iso()
        conn.execute(
            "INSERT OR IGNORE INTO im_rooms(room_id, kind, title, created_at) VALUES(?,?,?,?)",
            ("group-public", "group", "云襄命理·公开交流", t),
        )
        try:
            conn.execute(
                "UPDATE im_rooms SET status='active', customer_ref=?, owner_user_no=0, member_limit=?, updated_at=? WHERE room_id=?",
                ("public", int(public_room_member_limit), t, "group-public"),
            )
        except Exception:
            pass
        conn.commit()
        
        # Task 5: Ensure ES indices
        try:
            if es_bootstrap is not None:
                es_bootstrap()
        except Exception:
            pass

        _SCHEMA_INIT_DONE = True
