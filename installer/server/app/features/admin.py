# -*- coding: utf-8 -*-
"""校园版管理端 HTTP 分发。

Phase 5 从 install_server.py 迁出，Phase 9 改为直接依赖各业务模块：
- 账号/组织/授权码/用户/功能位/统计/审计 → features.admin_accounts
- IM 房间/成员/消息/直播 → features.admin_im
- 安装登记 → features.installs
- 账号会话 → features.auth，阅卷配置 → features.marking，更新登记 → features.update
"""

from __future__ import annotations

import hmac
import os

import features.im
from core.auth import _require_token
from features.admin_accounts import (
    _admin_auth,
    account_login,
    account_register,
    admin_audit_list,
    admin_auth_info,
    admin_auth_login,
    admin_code_disable,
    admin_code_export,
    admin_code_generate,
    admin_code_query,
    admin_create_admin,
    admin_feature_grant,
    admin_feature_list,
    admin_login_log_query,
    admin_org_create,
    admin_org_list,
    admin_org_update,
    admin_stats,
    admin_user_batch_reset_password,
    admin_user_disable,
    admin_user_login_logs,
    admin_user_query,
    admin_user_renumber,
    admin_user_reset_code,
    admin_user_reset_password,
    admin_user_set_license,
    admin_user_set_name,
    admin_user_set_teaching,
    admin_user_update,
)
from features.scores import (
    admin_class_teacher_set,
    admin_class_teachers,
    admin_parent_list,
    admin_score_role_grant,
    admin_score_roles,
)
from features.rosters import admin_roster_list, admin_roster_save
from features.admin_im import (
    admin_im_clear_isa_live,
    admin_im_find_isa_live_rooms,
    admin_im_online,
    admin_im_revoke_tokens,
    admin_im_room_add_member,
    admin_im_room_clear_messages,
    admin_im_room_delete_message,
    admin_im_room_delete_range,
    admin_im_room_members,
    admin_im_room_messages,
    admin_im_room_prune,
    admin_im_room_purge_text,
    admin_im_room_remove_member,
    admin_im_room_retract_message,
    admin_im_room_stats,
    admin_im_rooms_create,
    admin_im_rooms_delete,
    admin_im_rooms_query,
    admin_im_rooms_update,
    admin_im_set_level,
    admin_im_stats,
    admin_live_list,
    admin_live_stop,
    admin_member_list,
    admin_member_update,
)
from features.auth import auth_change_password, campus_logout
from features.installs import (
    admin_bind_install,
    admin_delete_install,
    admin_get_install,
    admin_list_installs,
    admin_set_next_user_no,
    ping_install,
    register_install,
)
from features.marking import admin_marking_config_get, admin_marking_config_set
from features.update import admin_set_update_latest


def _auth_admin_or_user(db_path: str, admin_token: str, token: str | None) -> tuple[bool, int | None]:
    """管理端静态令牌，或 IM 用户令牌（只读房间列表用）。"""
    got = str(token or "").strip()
    if _require_token(admin_token, got):
        return True, None
    if not got:
        return False, None
    try:
        uno = features.im._im_token_user_no(db_path, got)
        return False, int(uno) if uno is not None else None
    except Exception:
        return False, None


def handle_admin_get(h, q, path: str) -> None:
    self = h
    db_path = h.server.db_path
    admin_token = h.server.admin_token
    if path == "/admin/marking/config":
        _mauth = _admin_auth(db_path, admin_token, self._admin_token_from_request(q))
        self._send_json(200, admin_marking_config_get(db_path, _mauth))
        return

    # ── 校园版·管理端 GET ────────────────────────────────────
    if path.startswith("/admin/auth/") or path.startswith("/admin/org/") or path.startswith("/admin/code/") or path.startswith("/admin/user/") or path.startswith("/admin/parent/") or path.startswith("/admin/feature/") or path.startswith("/admin/score/") or path.startswith("/admin/roster/") or path in ("/admin/stats", "/admin/login/list"):
        _atok = self._admin_token_from_request(q)
        _auth = _admin_auth(db_path, admin_token, _atok)

        if path == "/admin/auth/info":
            self._send_json(200, admin_auth_info(db_path, admin_token, _atok))
            return

        if path == "/admin/score/roles":
            self._send_json(200, admin_score_roles(db_path, _auth, (q.get("org_code") or [""])[0]))
            return

        if path == "/admin/score/class_teachers":
            self._send_json(200, admin_class_teachers(db_path, _auth, (q.get("org_code") or [""])[0]))
            return

        if path == "/admin/roster/list":
            self._send_json(200, admin_roster_list(db_path, _auth, (q.get("org_code") or [""])[0]))
            return

        if path == "/admin/parent/list":
            self._send_json(200, admin_parent_list(
                db_path, _auth,
                (q.get("org_code") or [""])[0],
                (q.get("q") or [""])[0],
                (q.get("limit") or ["500"])[0],
            ))
            return

        if path == "/admin/org/list":
            self._send_json(200, admin_org_list(db_path, _auth))
            return

        if path == "/admin/code/list":
            self._send_json(
                200,
                admin_code_query(
                    db_path, _auth,
                    (q.get("org_code") or [""])[0],
                    (q.get("batch_no") or [""])[0],
                    (q.get("status") or [""])[0],
                    (q.get("code") or [""])[0],
                    (q.get("limit") or ["200"])[0],
                    (q.get("offset") or ["0"])[0],
                ),
            )
            return

        if path == "/admin/code/export":
            self._send_json(
                200,
                admin_code_export(
                    db_path, _auth,
                    (q.get("org_code") or [""])[0],
                    (q.get("batch_no") or [""])[0],
                    (q.get("status") or [""])[0],
                ),
            )
            return

        if path == "/admin/code/export.csv":
            _exp = admin_code_export(
                db_path, _auth,
                (q.get("org_code") or [""])[0],
                (q.get("batch_no") or [""])[0],
                (q.get("status") or [""])[0],
            )
            if not _exp.get("ok"):
                # 失败也带 attachment：避免浏览器把当前管理页整页导航成 JSON
                self._send_text(
                    200,
                    "\ufeff错误,\n" + str(_exp.get("error") or "unknown") + ",\n",
                    "text/csv; charset=utf-8",
                    "export_error.csv",
                )
                return
            self._send_text(
                200,
                "\ufeff" + str(_exp.get("csv") or ""),
                "text/csv; charset=utf-8",
                str(_exp.get("filename") or "codes.csv"),
            )
            return

        if path == "/admin/user/list":
            self._send_json(
                200,
                admin_user_query(
                    db_path, _auth,
                    (q.get("org_code") or [""])[0],
                    (q.get("q") or q.get("kw") or [""])[0],
                    (q.get("status") or [""])[0],
                    (q.get("grade") or [""])[0],
                    (q.get("subject") or [""])[0],
                    (q.get("limit") or ["200"])[0],
                    (q.get("offset") or ["0"])[0],
                ),
            )
            return

        if path == "/admin/user/login_logs":
            self._send_json(
                200,
                admin_user_login_logs(db_path, _auth, (q.get("user_no") or [""])[0], (q.get("limit") or ["100"])[0]),
            )
            return

        if path == "/admin/login/list":
            self._send_json(
                200,
                admin_login_log_query(
                    db_path, _auth,
                    (q.get("org_code") or [""])[0],
                    (q.get("q") or [""])[0],
                    (q.get("event") or [""])[0],
                    (q.get("limit") or ["200"])[0],
                    (q.get("offset") or ["0"])[0],
                ),
            )
            return

        if path == "/admin/feature/list":
            self._send_json(200, admin_feature_list(db_path, _auth, (q.get("org_code") or [""])[0]))
            return

        if path == "/admin/stats":
            self._send_json(200, admin_stats(db_path, _auth))
            return
    # ── 管理端：运维 / IM / 成员 / 审计 ─────────────────────────
    if path == "/admin/live/list":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(200, admin_live_list(db_path))
        return

    if path == "/admin/im/isa_live/find":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        live_id = (q.get("live_id") or q.get("id") or [None])[0]
        limit = (q.get("limit") or ["50"])[0]
        self._send_json(200, admin_im_find_isa_live_rooms(db_path, live_id, limit))
        return

    if path == "/admin/im/room/stats":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        room_id = (q.get("room_id") or q.get("id") or [None])[0]
        self._send_json(200, admin_im_room_stats(db_path, room_id))
        return

    if path == "/admin/im/room/messages":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        room_id = (q.get("room_id") or q.get("id") or [None])[0]
        before_id = (q.get("before_id") or q.get("before") or ["0"])[0]
        limit = (q.get("limit") or ["50"])[0]
        self._send_json(200, admin_im_room_messages(db_path, room_id, before_id, limit))
        return

    if path == "/admin/install/get":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        device_id = (q.get("device_id") or [None])[0]
        user_no = (q.get("user_no") or [None])[0]
        self._send_json(200, admin_get_install(db_path, device_id, user_no))
        return

    if path == "/admin/install/list":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        limit = (q.get("limit") or ["100"])[0]
        offset = (q.get("offset") or ["0"])[0]
        self._send_json(200, admin_list_installs(db_path, limit=limit, offset=offset))
        return

    if path == "/admin/im/stats":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(200, admin_im_stats(db_path))
        return

    if path == "/admin/im/online":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        within = (q.get("within") or q.get("within_sec") or ["300"])[0]
        limit = (q.get("limit") or ["200"])[0]
        self._send_json(200, admin_im_online(db_path, within, limit))
        return

    if path == "/admin/im/rooms":
        token = self._admin_token_from_request(q)
        is_admin, user_no = _auth_admin_or_user(db_path, admin_token, token)
        if not is_admin and not user_no:
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        kw = (q.get("q") or q.get("kw") or [""])[0]
        status = (q.get("status") or [""])[0]
        limit = (q.get("limit") or ["1000"])[0]
        offset = (q.get("offset") or ["0"])[0]
        res = admin_im_rooms_query(db_path, kw, status, limit, offset)
        res["is_admin"] = bool(is_admin)
        res["user_no"] = int(user_no) if user_no is not None else None
        self._send_json(200, res)
        return

    if path == "/admin/im/members":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        room_id = (q.get("room_id") or ["group-public"])[0]
        self._send_json(200, admin_im_room_members(db_path, room_id))
        return

    if path == "/admin/member/list":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        kw = (q.get("q") or q.get("kw") or [""])[0]
        limit = (q.get("limit") or ["200"])[0]
        offset = (q.get("offset") or ["0"])[0]
        room_id = (q.get("room_id") or ["group-public"])[0]
        self._send_json(200, admin_member_list(db_path, kw, limit=limit, offset=offset, room_id=room_id))
        return

    if path == "/admin/audit/list":
        if not _admin_auth(db_path, admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        kw = (q.get("q") or [""])[0]
        action = (q.get("action") or [""])[0]
        limit = (q.get("limit") or ["200"])[0]
        offset = (q.get("offset") or ["0"])[0]
        self._send_json(200, admin_audit_list(db_path, kw, action, limit, offset))
        return
    self._send_json(404, {"ok": False, "error": "not_found"})


def handle_admin_post(h, q, payload, path: str) -> None:
    self = h
    db_path = h.server.db_path
    admin_token = h.server.admin_token
    # ── 校园版·管理端 POST ───────────────────────────────────
    if path.startswith("/admin/auth/") or path.startswith("/admin/org/") or path.startswith("/admin/code/") or path.startswith("/admin/user/") or path.startswith("/admin/feature/") or path.startswith("/admin/score/") or path.startswith("/admin/roster/") or path.startswith("/admin/marking/"):
        _atok = self._admin_token_from_request(q)
        _auth = _admin_auth(db_path, admin_token, _atok)
        _ip = self._client_ip()

        if path == "/admin/roster/class/save":
            self._send_json(200, admin_roster_save(db_path, _auth, payload, _ip))
            return

        if path == "/admin/score/roles/grant":
            self._send_json(200, admin_score_role_grant(db_path, _auth, payload, _ip))
            return

        if path == "/admin/score/class_teachers/set":
            self._send_json(200, admin_class_teacher_set(db_path, _auth, payload, _ip))
            return

        if path == "/admin/marking/config":
            self._send_json(200, admin_marking_config_set(db_path, _auth, payload.get("url"), payload.get("key"), payload.get("model"), _ip))
            return

        if path == "/admin/auth/login":
            _acc = str(payload.get("account") or payload.get("phone") or payload.get("username") or "").strip()
            _pwd = str(payload.get("password") or "")
            _st = str(admin_token or "").strip()
            if _st and _pwd and hmac.compare_digest(_pwd, _st) and _acc.lower() in ("", "root", "superadmin", "超管"):
                self._send_json(200, {"ok": True, "role": "superadmin", "is_root": True, "user_no": 0, "phone": "", "admin_org_code": "", "token": _st, "expires_at": ""})
                return
            self._send_json(200, admin_auth_login(db_path, _acc, _pwd, payload.get("device_id"), _ip))
            return

        if path == "/admin/auth/logout":
            self._send_json(200, campus_logout(db_path, _atok))
            return

        if path == "/admin/auth/change_password":
            if not _auth:
                self._send_json(200, {"ok": False, "error": "unauthorized"})
                return
            self._send_json(
                200,
                auth_change_password(
                    db_path,
                    _atok,
                    payload.get("old_password") or payload.get("password"),
                    payload.get("new_password"),
                    _ip,
                    bool(_auth.get("is_root")),
                ),
            )
            return

        if path in ("/admin/auth/create", "/admin/auth/bootstrap"):
            self._send_json(200, admin_create_admin(db_path, _auth, payload.get("phone"), payload.get("password"), payload.get("role"), payload.get("admin_org_code"), _ip))
            return

        if path == "/admin/org/create":
            self._send_json(200, admin_org_create(db_path, _auth, payload.get("org_code"), payload.get("org_name"), _ip))
            return

        if path == "/admin/org/update":
            self._send_json(200, admin_org_update(db_path, _auth, payload.get("org_code"), payload.get("org_name"), payload.get("status"), _ip))
            return

        if path == "/admin/code/generate":
            self._send_json(
                200,
                admin_code_generate(
                    db_path, _auth,
                    payload.get("org_code"),
                    payload.get("code_type"),
                    payload.get("duration_days"),
                    payload.get("count"),
                    payload.get("batch_no"),
                    payload.get("expire_at"),
                    _ip,
                ),
            )
            return

        if path == "/admin/code/disable":
            self._send_json(200, admin_code_disable(db_path, _auth, payload.get("code"), payload.get("org_code"), payload.get("batch_no"), _ip))
            return

        if path == "/admin/user/reset_password":
            self._send_json(200, admin_user_reset_password(db_path, _auth, payload.get("user_no"), payload.get("password"), _ip))
            return

        if path == "/admin/user/reset_code":
            self._send_json(200, admin_user_reset_code(db_path, _auth, payload.get("user_no"), _ip))
            return

        if path == "/admin/user/batch_reset_password":
            self._send_json(
                200,
                admin_user_batch_reset_password(
                    db_path, _auth,
                    payload.get("org_code"),
                    payload.get("q"),
                    payload.get("status"),
                    payload.get("password"),
                    _ip,
                    payload.get("grade"),
                    payload.get("subject"),
                ),
            )
            return

        if path == "/admin/user/disable":
            self._send_json(200, admin_user_disable(db_path, _auth, payload.get("user_no"), payload.get("disabled"), _ip))
            return

        if path == "/admin/user/set_name":
            self._send_json(200, admin_user_set_name(db_path, _auth, payload.get("user_no"), payload.get("real_name"), _ip))
            return

        if path == "/admin/user/set_teaching":
            self._send_json(
                200,
                admin_user_set_teaching(db_path, _auth, payload.get("user_no"), payload.get("teaching"), _ip),
            )
            return

        if path == "/admin/user/set_license":
            self._send_json(
                200,
                admin_user_set_license(
                    db_path, _auth,
                    payload.get("user_no"),
                    payload.get("org_code"),
                    payload.get("expire_at"),
                    payload.get("add_days"),
                    _ip,
                ),
            )
            return

        if path == "/admin/feature/grant":
            self._send_json(200, admin_feature_grant(db_path, _auth, payload.get("org_code"), payload.get("feature_code"), payload.get("enabled"), _ip))
            return

    if path == "/account/register":
        self._send_json(200, account_register(db_path, payload.get("username"), payload.get("password")))
        return

    if path == "/account/login":
        self._send_json(
            200,
            account_login(
                db_path,
                payload.get("username"),
                payload.get("password"),
                payload.get("device_id"),
                payload.get("app_version"),
                payload.get("os"),
            ),
        )
        return

    if path == "/install/register":
        device_id = payload.get("device_id")
        app_version = payload.get("app_version")
        os_name = payload.get("os")
        if not str(device_id or "").strip() and str(os.environ.get("YUN_DEBUG_JSON") or "").strip() == "1":
            try:
                prev_b = getattr(self, "_last_body_preview", b"")
                prev_s = prev_b.decode("utf-8", errors="ignore") if isinstance(prev_b, (bytes, bytearray)) else str(prev_b)
            except Exception:
                prev_s = ""
            self._send_json(
                200,
                {
                    "ok": False,
                    "error": "missing_device_id",
                    "debug": {
                        "content_length": str(self.headers.get("Content-Length") or ""),
                        "last_body_len": int(getattr(self, "_last_body_len", 0) or 0),
                        "last_body_preview": prev_s,
                    },
                },
            )
            return
        self._send_json(200, register_install(db_path, device_id, app_version, os_name))
        return

    if path == "/install/ping":
        device_id = payload.get("device_id")
        user_no = payload.get("user_no")
        app_version = payload.get("app_version")
        os_name = payload.get("os")
        self._send_json(200, ping_install(db_path, device_id, user_no, app_version, os_name))
        return

    if path == "/admin/install/bind":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        device_id = payload.get("device_id")
        user_no = payload.get("user_no")
        force = bool(payload.get("force"))
        self._send_json(200, admin_bind_install(db_path, device_id, user_no, force))
        return

    if path == "/admin/live/stop":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(200, admin_live_stop(db_path, payload.get("live_id"), payload.get("reason")))
        return

    if path == "/admin/im/isa_live/clear":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(
            200,
            admin_im_clear_isa_live(
                db_path,
                payload.get("room_id"),
                payload.get("live_id"),
                payload.get("reason"),
            ),
        )
        return

    if path == "/admin/im/room/clear_messages":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(
            200,
            admin_im_room_clear_messages(
                db_path,
                payload.get("room_id"),
                payload.get("types"),
                payload.get("keep_last"),
                payload.get("reason"),
            ),
        )
        return

    if path == "/admin/im/room/delete_message":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(
            200,
            admin_im_room_delete_message(
                db_path,
                payload.get("room_id"),
                payload.get("msg_id") or payload.get("id"),
                payload.get("reason"),
            ),
        )
        return

    if path == "/admin/im/room/retract_message":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(
            200,
            admin_im_room_retract_message(
                db_path,
                payload.get("room_id"),
                payload.get("msg_id") or payload.get("id"),
                payload.get("reason"),
            ),
        )
        return

    if path == "/admin/im/room/delete_range":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(
            200,
            admin_im_room_delete_range(
                db_path,
                payload.get("room_id"),
                payload.get("start_at") or payload.get("start") or payload.get("from"),
                payload.get("end_at") or payload.get("end") or payload.get("to"),
                payload.get("types"),
                payload.get("reason"),
            ),
        )
        return

    if path == "/admin/im/room/purge_text":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(
            200,
            admin_im_room_purge_text(
                db_path,
                payload.get("room_id"),
                payload.get("keywords") or payload.get("kw") or payload.get("q"),
                payload.get("dry_run"),
                payload.get("reason"),
            ),
        )
        return

    if path == "/admin/install/delete":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        device_id = payload.get("device_id")
        user_no = payload.get("user_no")
        self._send_json(200, admin_delete_install(db_path, device_id, user_no))
        return

    if path == "/admin/meta/set_next_user_no":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(200, admin_set_next_user_no(db_path, payload.get("next_user_no")))
        return

    if path == "/admin/update/set_latest":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(200, admin_set_update_latest(db_path, payload))
        return

    if path == "/admin/im/set_level":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(
            200,
            admin_im_set_level(
                db_path,
                payload.get("user_no"),
                payload.get("major"),
                payload.get("layer"),
                payload.get("mode"),
            ),
        )
        return

    if path == "/admin/im/revoke_tokens":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(
            200,
            admin_im_revoke_tokens(
                db_path,
                payload.get("token"),
                payload.get("user_no"),
                payload.get("device_id"),
            ),
        )
        return

    if path == "/admin/member/update":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        ip = self._client_ip()
        self._send_json(200, admin_member_update(db_path, payload.get("user_no"), payload.get("patch") or payload, "admin", ip))
        return

    if path == "/admin/im/room/remove_member":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(200, admin_im_room_remove_member(db_path, payload.get("room_id"), payload.get("user_no")))
        return

    if path == "/admin/im/room/add_member":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        self._send_json(
            200,
            admin_im_room_add_member(db_path, payload.get("room_id"), payload.get("user_no"), payload.get("role")),
        )
        return

    if path == "/admin/im/room/prune":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        ip = self._client_ip()
        self._send_json(
            200,
            admin_im_room_prune(
                db_path,
                payload.get("room_id"),
                payload.get("inactive_days"),
                payload.get("keep_msg_days"),
                payload.get("dry_run"),
                "admin",
                ip,
            ),
        )
        return

    if path == "/admin/im/rooms/create":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        ip = self._client_ip()
        self._send_json(200, admin_im_rooms_create(db_path, payload.get("rooms") or [], "admin", ip))
        return

    if path == "/admin/im/rooms/update":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        ip = self._client_ip()
        self._send_json(200, admin_im_rooms_update(db_path, payload.get("room_id"), payload.get("patch") or {}, "admin", ip))
        return

    if path == "/admin/im/rooms/delete":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        ip = self._client_ip()
        self._send_json(200, admin_im_rooms_delete(db_path, payload.get("room_id"), "admin", ip))
        return

    if path == "/admin/user/update":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        ip = self._client_ip()
        self._send_json(
            200,
            admin_user_update(
                db_path,
                payload.get("user_no"),
                payload.get("username"),
                payload.get("password"),
                payload.get("auto_password"),
                "admin",
                ip,
            ),
        )
        return

    if path == "/admin/user/renumber":
        if not _require_token(admin_token, self._admin_token_from_request(q)):
            self._send_json(403, {"ok": False, "error": "forbidden"})
            return
        ip = self._client_ip()
        self._send_json(
            200,
            admin_user_renumber(db_path, payload.get("old_user_no"), payload.get("new_user_no"), "admin", ip),
        )
        return
    self._send_json(404, {"ok": False, "error": "not_found"})
