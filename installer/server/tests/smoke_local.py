#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Nova 校园服务器 · 本地只读冒烟测试。

用临时 SQLite 启动 install_server，不连接生产数据库、不写生产数据。
覆盖：/health、/version、/nova/update（读 + 写接口鉴权）、/auth/info（无 token）、
共享考试方案 list/get/create/update/join/revoke、共享考试列表（无 token）。

用法：
    python installer/server/tests/smoke_local.py
"""

from __future__ import annotations

import importlib.util
import base64
import gzip
import json
import os
import sys
import tempfile
import threading
import urllib.error
import urllib.parse
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
SERVER_PATH = os.path.abspath(os.path.join(HERE, "..", "app", "install_server.py"))


def load_server():
    app_dir = os.path.dirname(SERVER_PATH)
    if app_dir not in sys.path:
        sys.path.insert(0, app_dir)
    spec = importlib.util.spec_from_file_location("nova_install_server", SERVER_PATH)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"无法加载 {SERVER_PATH}")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def http_json(port: int, path: str, method: str = "GET", body: bytes | None = None, headers: dict | None = None):
    hdrs = dict(headers or {})
    if body and "Content-Type" not in hdrs:
        hdrs["Content-Type"] = "application/json"
    req = urllib.request.Request(
        f"http://127.0.0.1:{port}{path}",
        data=body,
        method=method,
        headers=hdrs,
    )
    try:
        with urllib.request.urlopen(req, timeout=5) as resp:
            return resp.status, json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as exc:
        raw = exc.read().decode("utf-8")
        try:
            return exc.code, json.loads(raw)
        except Exception:
            return exc.code, {"raw": raw}


def http_raw(port: int, path: str, headers: dict | None = None):
    req = urllib.request.Request(f"http://127.0.0.1:{port}{path}", headers=dict(headers or {}))
    try:
        with urllib.request.urlopen(req, timeout=5) as resp:
            return resp.status, resp.read()
    except urllib.error.HTTPError as exc:
        return exc.code, exc.read()


def http_json_gzip(port: int, path: str, obj: dict, method: str = "POST"):
    """请求体按 gzip 发送（模拟桌面端同步大课件），返回 (status, json)。"""
    raw = json.dumps(obj, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(
        f"http://127.0.0.1:{port}{path}",
        data=gzip.compress(raw, 6),
        method=method,
        headers={"Content-Type": "application/json", "Content-Encoding": "gzip"},
    )
    try:
        with urllib.request.urlopen(req, timeout=5) as resp:
            return resp.status, json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as exc:
        raw_text = exc.read().decode("utf-8")
        try:
            return exc.code, json.loads(raw_text)
        except Exception:
            return exc.code, {"raw": raw_text}


def http_gzip_get(port: int, path: str):
    """带 Accept-Encoding: gzip 的 GET，返回 (status, Content-Encoding, 解压后的 bytes)。"""
    req = urllib.request.Request(f"http://127.0.0.1:{port}{path}", headers={"Accept-Encoding": "gzip"})
    try:
        with urllib.request.urlopen(req, timeout=5) as resp:
            enc = (resp.headers.get("Content-Encoding") or "").lower()
            data = resp.read()
            if "gzip" in enc:
                data = gzip.decompress(data)
            return resp.status, enc, data
    except urllib.error.HTTPError as exc:
        return exc.code, "", exc.read()


def main() -> int:
    if not os.path.exists(SERVER_PATH):
        print(f"缺少服务器源码：{SERVER_PATH}")
        return 2

    mod = load_server()
    tmpdir = tempfile.mkdtemp(prefix="nova-smoke-")
    db_path = os.path.join(tmpdir, "smoke.db")
    os.environ["YUN_RECORDINGS_DIR"] = os.path.join(tmpdir, "recordings")
    os.environ["NOVA_ARCHIVE_DIR"] = os.path.join(tmpdir, "archive")
    os.environ["YUN_RELAY_DIR"] = os.path.join(tmpdir, "relay")
    os.environ["NOVA_FILES_DIR"] = os.path.join(tmpdir, "files")
    os.environ["NOVA_BOARD_DIR"] = os.path.join(tmpdir, "board")
    os.environ["NOVA_LLM_KEY_FILE"] = os.path.join(tmpdir, "llm_vault.key")
    # 更新日志：官网 #updates 与客户端内嵌的是同一份 JSON，冒烟用临时副本
    changelog_path = os.path.join(tmpdir, "changelog.json")
    with open(changelog_path, "w", encoding="utf-8") as f:
        json.dump({"items": [
            {"title": "1.9.28 · 更新日志搬到官网", "detail": "关于页只留最新 3 条。", "date": "2026-10-24"},
            {"title": "1.9.27 · 家人共享", "detail": "每生最多 3 个账号。", "date": "2026-10-24"},
        ]}, f, ensure_ascii=False)
    os.environ["NOVA_CHANGELOG_FILE"] = changelog_path

    # 增量更新：blobs/ 下的文件应 gzip 传输（客户端 HttpClient 自动解压），
    # 安装包是 Inno 的 LZMA、压了没收益，必须保持明文。
    update_dir = os.path.join(tmpdir, "update")
    blob_sha = "a" * 64
    blob_payload = b"Nova.dll smoke payload " * 8192
    os.makedirs(os.path.join(update_dir, "blobs"))
    with open(os.path.join(update_dir, "blobs", blob_sha), "wb") as f:
        f.write(blob_payload)
    setup_payload = b"MZ" + b"\0" * 4096
    with open(os.path.join(update_dir, "NovaSetup-9.9.9.exe"), "wb") as f:
        f.write(setup_payload)
    os.environ["YX_UPDATE_DIR"] = update_dir

    with mod.db_connect(db_path) as conn:
        mod.ensure_tables(conn)
        first = mod.apply_migrations(conn)
        second = mod.apply_migrations(conn)
        if first.get("applied") != list(range(1, 27)) or second.get("applied") != [] or first.get("version") != 26:
            raise RuntimeError(f"迁移基线异常: first={first} second={second}")
        from core.common import now_iso

        t = now_iso()
        # 两个 admin 账号：_campus_guard 对管理员放开单位授权/功能位，便于测共享归属。
        for uno, name in ((1, "甲老师"), (2, "乙老师")):
            conn.execute(
                "INSERT INTO users(user_no, username, phone, real_name, password_hash, salt, algo, "
                "role, status, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
                (uno, f"u{uno}", f"1380000000{uno}", name, "x", "x", "sha256", "admin", "active", t, t),
            )
            conn.execute(
                "INSERT INTO auth_tokens(token, user_no, device_id, scope, created_at, expires_at) "
                "VALUES(?,?,?,?,?,?)",
                (f"tok-{uno}", uno, "dev", "user", t, "2099-01-01T00:00:00+00:00"),
            )
        # 管理端会话账号：用于 admin.py 直接调用 campus_logout / auth_change_password 的回归
        from core.accounts import _hash_password_v2

        h3, s3 = _hash_password_v2("AdminPass123")
        conn.execute(
            "INSERT INTO users(user_no, username, phone, real_name, password_hash, salt, algo, "
            "role, status, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
            (3, "admin3", "13800000003", "丙管理员", h3, s3, "pbkdf2_sha256", "admin", "active", t, t),
        )
        conn.execute(
            "INSERT INTO auth_tokens(token, user_no, device_id, scope, created_at, expires_at) "
            "VALUES(?,?,?,?,?,?)",
            ("tok-3", 3, "dev", "admin", t, "2099-01-01T00:00:00+00:00"),
        )
        # 有学校归属的老师：班级名册按学校归口（_nova_org_of 读 user_orgs），
        # 用管理员角色避免冒烟里还要另造授权记录。
        conn.execute(
            "INSERT INTO users(user_no, username, phone, real_name, password_hash, salt, algo, "
            "role, status, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
            (5, "u5", "13800000005", "丁老师", "x", "x", "sha256", "admin", "active", t, t),
        )
        conn.execute(
            "INSERT INTO auth_tokens(token, user_no, device_id, scope, created_at, expires_at) "
            "VALUES(?,?,?,?,?,?)",
            ("tok-5", 5, "dev", "user", t, "2099-01-01T00:00:00+00:00"),
        )
        conn.execute(
            "INSERT INTO user_orgs(user_no, org_code, license_expire_at, created_at) VALUES(?,?,?,?)",
            (5, "ORG1", "2099-01-01T00:00:00+00:00", t),
        )
        # 普通老师（非班主任）：用于验证「家长码由班主任批量发、任课老师只补单个」
        conn.execute(
            "INSERT INTO users(user_no, username, phone, real_name, password_hash, salt, algo, "
            "role, status, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?)",
            (6, "u6", "13800000006", "戊老师", "x", "x", "sha256", "user", "active", t, t),
        )
        conn.execute(
            "INSERT INTO auth_tokens(token, user_no, device_id, scope, created_at, expires_at) "
            "VALUES(?,?,?,?,?,?)",
            ("tok-6", 6, "dev", "user", t, "2099-01-01T00:00:00+00:00"),
        )
        conn.execute(
            "INSERT INTO user_orgs(user_no, org_code, license_expire_at, created_at) VALUES(?,?,?,?)",
            (6, "ORG1", "2099-01-01T00:00:00+00:00", t),
        )
        # 成绩上云功能位：普通老师要过 _campus_guard 的 feature 检查
        conn.execute("INSERT OR IGNORE INTO features(code, name) VALUES('score_cloud','成绩上云')")
        conn.execute(
            "INSERT OR REPLACE INTO org_features(org_code, feature_code, enabled) VALUES('ORG1','score_cloud',1)"
        )
        conn.commit()

    srv = mod.InstallServer(("127.0.0.1", 0), mod.Handler, db_path=db_path, admin_token="smoke-token")
    port = int(srv.server_address[1])
    thread = threading.Thread(target=srv.serve_forever, daemon=True)
    thread.start()

    failures: list[str] = []

    def check(name: str, fn):
        try:
            fn()
            print(f"PASS  {name}")
        except Exception as exc:
            failures.append(f"{name}: {exc}")
            print(f"FAIL  {name}: {exc}")

    def expect(cond: bool, msg: str):
        if not cond:
            raise AssertionError(msg)

    try:
        def t_health():
            status, data = http_json(port, "/health")
            expect(status == 200, f"status={status}")
            expect(data.get("ok") is True, f"ok={data.get('ok')}")
            expect(data.get("db") is True, f"db={data.get('db')}")
            expect(data.get("schema") == 26, f"schema={data.get('schema')}")

        def t_version():
            status, data = http_json(port, "/version")
            expect(status == 200, f"status={status}")
            expect(bool(data.get("build")), "build 为空")

        def t_update_no_release():
            status, data = http_json(port, "/nova/update?current=1.0.0")
            expect(status == 200, f"status={status}")
            expect(data.get("ok") is False, "空库不应返回 ok=true")
            expect(data.get("error") == "no_release", f"error={data.get('error')}")

        def t_update_set_no_token():
            body = json.dumps({"version": "9.9.9", "url": "/api/update/file/NovaSetup-9.9.9.exe"}).encode("utf-8")
            status, data = http_json(port, "/admin/nova/update/set_latest", "POST", body)
            expect(status == 403, f"status={status}")
            expect(data.get("ok") is False, "无令牌不应写入成功")

        def t_update_set_with_token():
            body = json.dumps({
                "version": "9.9.9",
                "url": "/api/update/file/NovaSetup-9.9.9.exe",
                "sha256": "0" * 64,
                "size": 12345,
                "min_supported": "1.0.0",
                "notes": "smoke",
            }).encode("utf-8")
            status, data = http_json(port, "/admin/nova/update/set_latest?token=smoke-token", "POST", body)
            expect(status == 200, f"status={status}")
            expect(data.get("ok") is True, f"ok={data.get('ok')} error={data.get('error')}")
            expect(data.get("version") == "9.9.9", f"version={data.get('version')}")

        def t_update_after_set():
            status, data = http_json(port, "/nova/update?current=0.5.0")
            expect(status == 200, f"status={status}")
            expect(data.get("ok") is True, f"ok={data.get('ok')}")
            expect(data.get("version") == "9.9.9", f"version={data.get('version')}")
            expect(data.get("size") == 12345, f"size={data.get('size')}")
            expect(data.get("mandatory") is True, f"mandatory={data.get('mandatory')}")

        def t_update_blob_gzip():
            status, enc, data = http_gzip_get(port, f"/api/update/file/blobs/{blob_sha}")
            expect(status == 200, f"status={status}")
            expect("gzip" in enc, f"Content-Encoding={enc}")
            expect(data == blob_payload, f"解压后大小={len(data)}")
            # 不声明 Accept-Encoding 时发明文，避免不支持解压的客户端拿到乱码
            status, raw = http_raw(port, f"/api/update/file/blobs/{blob_sha}")
            expect(status == 200 and raw == blob_payload, f"status={status} size={len(raw)}")

        def t_update_setup_not_gzip():
            status, enc, data = http_gzip_get(port, "/api/update/file/NovaSetup-9.9.9.exe")
            expect(status == 200, f"status={status}")
            expect(enc == "", f"安装包不应 gzip：Content-Encoding={enc}")
            expect(data == setup_payload, f"size={len(data)}")

        def t_changelog():
            """公开接口：官网 /#updates 与客户端内嵌的是同一份 changelog.json。"""
            status, data = http_json(port, "/nova/changelog")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            items = data.get("items") or []
            expect(len(items) == 2, f"items={len(items)}")
            expect(items[0].get("title", "").startswith("1.9.28"), f"first={items[0]}")
            expect(items[0].get("date") == "2026-10-24", f"date={items[0].get('date')}")

        share: dict = {}

        def _plan(name: str = "单元测", subject: str = "数学") -> dict:
            return {
                "name": name, "subject": subject, "term": "2026春", "exam_date": "2026-10-01",
                "plan": {"pages": [{"name": "第1页", "questions": [
                    {"qid": "q1", "no": "1", "kind": "fill", "answer": "42",
                     "maxScore": 10, "bbox": [0.1, 0.1, 0.5, 0.2]},
                ]}]},
            }

        def t_share_no_token():
            status, data = http_json(port, "/nova/exam/share/list")
            expect(status == 401, f"status={status}")
            expect(data.get("error") == "invalid_token", f"error={data.get('error')}")

        def t_share_create():
            body = json.dumps(_plan()).encode("utf-8")
            status, data = http_json(port, "/nova/exam/share/create?token=tok-1", "POST", body)
            expect(status == 200, f"status={status}")
            expect(data.get("ok") is True, f"ok={data.get('ok')} error={data.get('error')}")
            expect(data.get("updated") is False, f"updated={data.get('updated')}")
            share["id"] = str((data.get("item") or {}).get("id") or "")
            share["code"] = str(data.get("share_code") or "")
            expect(bool(share["id"]), "创建应返回 id")
            expect(len(share["code"]) == 8, f"share_code={share['code']}")

        def t_share_create_same_again():
            body = json.dumps(_plan()).encode("utf-8")
            status, data = http_json(port, "/nova/exam/share/create?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data.get("updated") is True, f"updated={data.get('updated')}")
            expect(data.get("share_code") == share["code"], "同名再建应保留共享码")
            expect(str((data.get("item") or {}).get("id") or "") == share["id"], "同名再建应保留 id")

        def t_share_update_not_owner():
            body = json.dumps({**_plan(), "id": share["id"]}).encode("utf-8")
            status, data = http_json(port, "/nova/exam/share/update?token=tok-2", "POST", body)
            expect(status == 200, f"status={status}")
            expect(data.get("error") == "not_owner", f"error={data.get('error')}")

        def t_share_get_and_join():
            status, data = http_json(port, f"/nova/exam/share/get?token=tok-2&id={share['id']}")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(len((data.get("plan") or {}).get("pages") or []) == 1, "plan.pages 应为 1")
            body = json.dumps({"code": share["code"]}).encode("utf-8")
            status, data = http_json(port, "/nova/exam/share/join?token=tok-2", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")

        def t_share_list_contains():
            status, data = http_json(port, "/nova/exam/share/list?token=tok-2")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            ids = [str(x.get("id") or "") for x in (data.get("items") or [])]
            expect(share["id"] in ids, f"items={ids}")

        def t_share_revoke_not_owner():
            body = json.dumps({"id": share["id"]}).encode("utf-8")
            status, data = http_json(port, "/nova/exam/share/revoke?token=tok-2", "POST", body)
            expect(status == 200, f"status={status}")
            expect(data.get("error") == "not_owner", f"error={data.get('error')}")

        def t_share_revoke_owner():
            body = json.dumps({"id": share["id"]}).encode("utf-8")
            status, data = http_json(port, "/nova/exam/share/revoke?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            status, data = http_json(port, f"/nova/exam/share/get?token=tok-1&id={share['id']}")
            expect(status == 200, f"status={status}")
            expect(data.get("error") == "share_not_found", f"error={data.get('error')}")

        def t_observations_upload():
            body = json.dumps({"items": [
                {"id": "obs-1", "kind": "praise", "class_id": "cls-1", "class_name": "七(3)班",
                 "student_no": "01", "student_name": "张三", "tag": "answer",
                 "at": "2026-03-02T09:00:00+08:00"},
                {"id": "obs-2", "kind": "violation", "class_id": "cls-1", "class_name": "七(3)班",
                 "student_no": "01", "student_name": "张三", "tag": "talk",
                 "at": "2026-03-02T09:05:00+08:00"},
            ]}).encode("utf-8")
            status, data = http_json(port, "/nova/observations?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data.get("saved") == 2, f"saved={data.get('saved')}")
            # 同一个 id 重传不会重复计数
            status, data = http_json(port, "/nova/observations?token=tok-1", "POST", body)
            expect(status == 200 and data.get("saved") == 0, f"data={data}")
            expect(data.get("skipped") == 2, f"skipped={data.get('skipped')}")

        def t_observations_summary():
            status, data = http_json(
                port, "/nova/observations/summary?token=tok-1&class_id=cls-1"
                      "&from=2026-03-01&to=2026-03-31")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            rows = data.get("students") or []
            expect(len(rows) == 1, f"students={rows}")
            expect(rows[0].get("praise") == 1 and rows[0].get("violation") == 1, f"row={rows[0]}")
            status, data = http_json(port, "/nova/observations/summary?class_id=cls-1")
            expect(status == 401, f"status={status}")

        def t_roster_no_token():
            status, data = http_json(port, "/nova/roster/classes")
            expect(status == 401, f"status={status}")
            expect(data.get("error") == "invalid_token", f"error={data.get('error')}")

        def t_roster_empty():
            status, data = http_json(port, "/nova/roster/classes?token=tok-5")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data.get("empty") is True, f"empty={data.get('empty')}")
            expect(data.get("version") == 0, f"version={data.get('version')}")

        roster = {
            "classes": [{
                "id": "c1", "name": "高一(1)班", "term": "2026春",
                "students": [{"no": "01", "name": "张三"}, {"no": "02", "name": "李四"}],
                "scores": [{"no": "01", "total": 99}],
            }],
        }

        def t_roster_put():
            body = json.dumps(roster).encode("utf-8")
            status, data = http_json(port, "/nova/roster/classes?token=tok-5", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data.get("version") == 1, f"version={data.get('version')}")
            expect(data.get("class_count") == 1, f"class_count={data.get('class_count')}")
            expect(data.get("student_count") == 2, f"student_count={data.get('student_count')}")

        def t_roster_put_again():
            body = json.dumps(roster).encode("utf-8")
            status, data = http_json(port, "/nova/roster/classes?token=tok-5", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data.get("version") == 2, f"version={data.get('version')}")

        def t_roster_get_after_put():
            status, data = http_json(port, "/nova/roster/classes?token=tok-5")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            classes = data.get("classes") or []
            expect(len(classes) == 1, f"classes={len(classes)}")
            expect(len(classes[0].get("students") or []) == 2, "学生数应为 2")
            expect("scores" not in classes[0], "成绩字段不应上云")

        def t_roster_class_get():
            status, data = http_json(port, "/nova/roster/class?token=tok-5&class_id=c1")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data.get("student_count") == 2, f"student_count={data.get('student_count')}")
            expect(data.get("version") == 1, f"version={data.get('version')}")
            expect(data.get("can_edit") is False, "还没设班主任时应为只读")
            status, data = http_json(port, "/nova/roster/class?token=tok-5")
            expect(data.get("error") == "missing_class", f"error={data.get('error')}")

        def t_admin_roster_list():
            status, data = http_json(port, "/admin/roster/list?token=smoke-token&org_code=ORG1")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            items = {x.get("class_id"): x for x in (data.get("items") or [])}
            one = items.get("c1")
            expect(one is not None, f"items={list(items)}")
            expect(one.get("has_roster") is True, f"has_roster={one.get('has_roster')}")
            expect(one.get("student_count") == 2, f"student_count={one.get('student_count')}")
            expect(int(data.get("summary", {}).get("with_roster") or 0) >= 1, f"summary={data.get('summary')}")

        def t_roster_head_save():
            # 先把 tok-5 设成高一(1)班班主任
            body = json.dumps({"user_no": 5, "class_name": "高一(1)班", "grade": "高一",
                               "subject": "", "org_code": "ORG1"}).encode("utf-8")
            status, data = http_json(port, "/admin/score/class_teachers/set?token=smoke-token", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"set head status={status} data={data}")

            status, data = http_json(port, "/nova/roster/class?token=tok-5&class_id=c1")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data.get("can_edit") is True, f"can_edit={data.get('can_edit')}")
            ver = int(data.get("version") or 0)

            students = [{"no": "01", "name": "张三"}, {"no": "02", "name": "李四"}, {"no": "03", "name": "王五"}]
            body = json.dumps({"class_id": "c1", "class_name": "高一(1)班", "base_version": ver,
                               "students": students}).encode("utf-8")
            status, data = http_json(port, "/nova/roster/class/save?token=tok-5", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"save status={status} data={data}")
            expect(int(data.get("version") or 0) == ver + 1, f"version={data.get('version')}")
            expect(int(data.get("student_count") or 0) == 3, f"student_count={data.get('student_count')}")

            # 用旧版本再提交：应冲突而不是覆盖
            body = json.dumps({"class_id": "c1", "class_name": "高一(1)班", "base_version": ver,
                               "students": students}).encode("utf-8")
            status, data = http_json(port, "/nova/roster/class/save?token=tok-5", "POST", body)
            expect(data.get("error") == "roster_conflict", f"conflict data={data}")
            expect(int(data.get("version") or 0) == ver + 1, f"conflict version={data.get('version')}")

            # 班内学号唯一
            body = json.dumps({"class_id": "c1", "class_name": "高一(1)班", "base_version": ver + 1,
                               "students": [{"no": "01", "name": "张三"}, {"no": "01", "name": "李四"}]}
                              ).encode("utf-8")
            status, data = http_json(port, "/nova/roster/class/save?token=tok-5", "POST", body)
            expect(data.get("error") == "roster_dup_no", f"dup data={data}")

            status, data = http_json(port, "/nova/roster/class?token=tok-5&class_id=c1")
            expect(int(data.get("student_count") or 0) == 3, f"should stay 3: {data.get('student_count')}")
            expect(data.get("can_edit") is True, "班主任应可写")

        def t_admin_roster_save():
            # 管理台「班级名册 → 编辑名单」：教务/管理员直接写，带版本冲突
            status, data = http_json(port, "/admin/roster/list?token=smoke-token&org_code=ORG1")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            one = next((x for x in (data.get("items") or []) if x.get("class_id") == "c1"), None)
            expect(one is not None, f"items={data.get('items')}")
            ver = int(one.get("version") or 0)
            students = [{"no": "01", "name": "张三"}, {"no": "02", "name": "李四"},
                        {"no": "03", "name": "王五"}, {"no": "04", "name": "陈七"}]
            body = json.dumps({"org_code": "ORG1", "class_id": "c1", "class_name": "高一(1)班",
                               "base_version": ver, "students": students}).encode("utf-8")
            status, data = http_json(port, "/admin/roster/class/save?token=smoke-token", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(int(data.get("version") or 0) == ver + 1, f"version={data.get('version')}")
            expect(int(data.get("student_count") or 0) == 4, f"student_count={data.get('student_count')}")
            # 旧版本再提交 → 冲突，不覆盖同事刚改的
            body = json.dumps({"org_code": "ORG1", "class_id": "c1", "class_name": "高一(1)班",
                               "base_version": ver, "students": students}).encode("utf-8")
            status, data = http_json(port, "/admin/roster/class/save?token=smoke-token", "POST", body)
            expect(data.get("error") == "roster_conflict", f"conflict data={data}")

        def t_roster_mine():
            status, data = http_json(port, "/nova/roster/mine?token=tok-5")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            classes = data.get("classes") or []
            one = next((x for x in classes if x.get("class_name") == "高一(1)班"), None)
            expect(one is not None, f"classes={[x.get('class_name') for x in classes]}")
            expect(one.get("can_edit") is True, f"can_edit={one.get('can_edit')}")
            expect(int(one.get("student_count") or 0) == 4, f"student_count={one.get('student_count')}")
            expect(data.get("is_head") is True, f"is_head={data.get('is_head')}")

        def t_roster_mine_codes():
            # 班主任一键发全班家长码（名册里的人即使还没成绩，也按名册建档）
            body = json.dumps({"class_id": "c1", "class_name": "高一(1)班"}).encode("utf-8")
            status, data = http_json(port, "/nova/roster/mine/codes?token=tok-5", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(int(data.get("count") or 0) == 4, f"count={data.get('count')}")
            names = sorted([str(x.get("name") or "") for x in (data.get("items") or [])])
            expect("陈七" in names, f"items={data.get('items')}")
            # 恢复：张三的码换回上传老师（tok-1）名下，后面家长注册/解绑按原流程走
            body2 = json.dumps({"student": {"class_id": "c1", "no": "01", "name": "张三"},
                                "force_new": True}).encode("utf-8")
            status, data = http_json(port, "/nova/scores/bindcode?token=tok-1", "POST", body2)
            expect(status == 200 and data.get("ok") is True, f"restore status={status} data={data}")
            sc["code"] = str(data.get("code") or "")

        sc: dict = {}

        def t_scores_upload():
            body = json.dumps({
                "exam": {"id": "ex1", "name": "单元测", "subject": "数学", "grade": "高一", "term": "2026春",
                         "date": "2026-10-01", "classes": ["高一(1)班"], "show_answers": True,
                         "questions": [{"no": "1", "kind": "选择", "max": 10, "answer": "【答案】B"}]},
                "students": [{
                    "class_id": "c1", "class_name": "高一(1)班", "no": "01", "name": "张三",
                    "total": 95, "full": 100,
                    "detail": [{"q": "1", "label": "第1题", "score": 10, "max": 10}],
                }],
            }).encode("utf-8")
            status, data = http_json(port, "/nova/scores/upload?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data.get("ver") == 1, f"ver={data.get('ver')}")
            expect(data.get("student_count") == 1, f"student_count={data.get('student_count')}")

        def t_scores_list():
            status, data = http_json(port, "/nova/scores/list?token=tok-1")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(len(data.get("exams") or []) == 1, f"exams={data.get('exams')}")

        def t_scores_bindcode():
            body = json.dumps({"student": {"class_id": "c1", "no": "01", "name": "张三"}}).encode("utf-8")
            status, data = http_json(port, "/nova/scores/bindcode?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            sc["code"] = str(data.get("code") or "")
            sc["key"] = str(data.get("student_key") or "")
            expect(len(sc["code"]) == 8, f"code={sc['code']}")
            expect(bool(sc["key"]), "缺少 student_key")
            # 再打开一次窗口不应该换码（否则老师已经发出去的条子会作废）
            status2, data2 = http_json(port, "/nova/scores/bindcode?token=tok-1", "POST", body)
            expect(status2 == 200 and data2.get("ok") is True, f"status2={status2} data2={data2}")
            expect(data2.get("code") == sc["code"], f"应复用旧码 old={sc['code']} new={data2.get('code')}")
            expect(data2.get("reused") is True, f"reused={data2.get('reused')}")
            # 显式换码才作废旧码
            body3 = json.dumps({"student": {"class_id": "c1", "no": "01", "name": "张三"}, "force_new": True}).encode("utf-8")
            status3, data3 = http_json(port, "/nova/scores/bindcode?token=tok-1", "POST", body3)
            expect(status3 == 200 and data3.get("ok") is True and data3.get("code") != sc["code"], f"换码失败 {data3}")
            sc["code"] = str(data3.get("code") or "")

        def t_scores_bindcodes():
            body = json.dumps({"student_keys": [sc["key"]]}).encode("utf-8")
            status, data = http_json(port, "/nova/scores/bindcodes?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            items = data.get("items") or []
            expect(len(items) == 1, f"items={items}")
            expect(items[0].get("code") == sc["code"], f"batch code={items[0].get('code')} want={sc['code']}")
            expect(items[0].get("reused") is True, f"batch reused={items[0].get('reused')}")

        def t_bindcodes_head_only():
            body = json.dumps({"student_keys": [sc["key"]]}).encode("utf-8")
            # 普通老师（不是班主任、也不是本班任课）：批量取码应被拦下
            status, data = http_json(port, "/nova/scores/bindcodes?token=tok-6", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(int(data.get("denied") or 0) == 1, f"denied={data.get('denied')}")
            items = data.get("items") or []
            expect(items and items[0].get("error") == "need_head_teacher", f"items={items}")
            # 普通老师单独补发也不行（不是本班的学生）
            body1 = json.dumps({"student_key": sc["key"]}).encode("utf-8")
            status, data = http_json(port, "/nova/scores/bindcode?token=tok-6", "POST", body1)
            expect(data.get("error") == "unknown_student", f"single data={data}")
            # 班主任（tok-5）可以批量取到全班的码
            status, data = http_json(port, "/nova/scores/bindcodes?token=tok-5", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"head status={status} data={data}")
            expect(int(data.get("count") or 0) == 1, f"head count={data.get('count')}")
            # 后面按原流程由上传老师发码/家长注册/老师解绑，把码换回 tok-1 的（会作废上面那张）
            body2 = json.dumps({"student": {"class_id": "c1", "no": "01", "name": "张三"},
                                "force_new": True}).encode("utf-8")
            status, data = http_json(port, "/nova/scores/bindcode?token=tok-1", "POST", body2)
            expect(status == 200 and data.get("ok") is True, f"restore status={status} data={data}")
            sc["code"] = str(data.get("code") or "")

        def t_scores_bindings():
            status, data = http_json(port, f"/nova/scores/bindings?token=tok-1&exam_id=ex1")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            items = data.get("items") or []
            expect(len(items) == 1, f"items={len(items)}")
            expect(items[0].get("pending_codes") == 1, f"pending_codes={items[0].get('pending_codes')}")

        def t_scores_upload_not_in_roster():
            # 有校级名册的班：名册里的学生正常入册，认不到的只存成绩、不生成校级身份（R4）
            body = json.dumps({
                "exam": {"id": "ex2", "name": "名册核对测", "subject": "数学", "grade": "高一", "term": "2026春",
                         "date": "2026-10-02", "classes": ["高一(1)班"]},
                "students": [
                    {"class_id": "c1", "class_name": "高一(1)班", "no": "01", "name": "张三",
                     "total": 90, "full": 100, "detail": []},
                    {"class_id": "c1", "class_name": "高一(1)班", "no": "09", "name": "赵六",
                     "total": 70, "full": 100, "detail": []},
                ],
            }).encode("utf-8")
            status, data = http_json(port, "/nova/scores/upload?token=tok-6", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(int(data.get("not_in_roster_count") or 0) == 1, f"not_in_roster={data}")
            bad = (data.get("not_in_roster") or [{}])[0]
            expect(bad.get("name") == "赵六" and bad.get("no") == "09", f"bad={bad}")

        def t_scores_merge_same_exam():
            """同一次考试两个班、用两个本机场次分别上传：云端归并成一场，两个班都保留。"""
            def up(eid, cid, cname, no, name, total):
                body = json.dumps({
                    "exam": {"id": eid, "name": "期中合并测", "subject": "物理", "grade": "高一",
                             "term": "2026秋", "date": "2026-11-01", "classes": [cname]},
                    "students": [{"class_id": cid, "class_name": cname, "no": no, "name": name,
                                  "total": total, "full": 100, "detail": []}],
                }).encode("utf-8")
                st, d = http_json(port, "/nova/scores/upload?token=tok-1", "POST", body)
                expect(st == 200 and d.get("ok") is True, f"{eid} status={st} data={d}")
                return d

            a = up("mrg_1", "c2", "高一(2)班", "01", "王五", 88)
            b = up("mrg_2", "c3", "高一(3)班", "01", "赵七", 77)
            expect(b.get("exam_id") == a.get("exam_id") == "mrg_1", f"未归并 a={a} b={b}")
            st, d = http_json(port, "/nova/scores/exam_detail?token=tok-1&exam_id=mrg_1")
            expect(st == 200 and len(d.get("students") or []) == 2,
                   f"归并后应保留两个班 2 人：{d.get('students')}")
            st, d = http_json(port, "/nova/scores/list?token=tok-1")
            ids = [x.get("exam_id") for x in (d.get("exams") or [])]
            expect("mrg_1" in ids and "mrg_2" not in ids, f"云端仍有两场：{ids}")

        def t_parent_register():
            body = json.dumps({
                "phone": "13800000009", "password": "abc12345",
                "real_name": "张家长", "code": sc["code"],
            }).encode("utf-8")
            status, data = http_json(port, "/parent/register", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            sc["ptok"] = str(data.get("token") or "")
            expect(bool(sc["ptok"]), "注册应签发 token")
            expect(len(data.get("children") or []) == 1, f"children={data.get('children')}")

        def t_admin_parent_list():
            status, data = http_json(port, "/admin/parent/list?token=smoke-token")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            items = data.get("items") or []
            one = [x for x in items if str(x.get("phone")) == "13800000009"]
            expect(len(one) == 1, f"parents={items}")
            expect(int(one[0].get("child_count") or 0) >= 1, f"child_count={one[0].get('child_count')}")
            # 按孩子所在班级也能搜到家长账号（家长姓名不一定等于学生姓名）
            from urllib.parse import quote
            status, data = http_json(
                port, f"/admin/parent/list?token=smoke-token&q={quote('高一(1)班')}")
            expect(status == 200 and data.get("ok") is True, f"search status={status} data={data}")
            hit = [x for x in (data.get("items") or []) if str(x.get("phone")) == "13800000009"]
            expect(len(hit) == 1, f"按班级搜索家长失败：{data.get('items')}")

        def t_parent_me():
            status, data = http_json(port, f"/parent/me?token={sc['ptok']}")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data.get("role") == "parent", f"role={data.get('role')}")
            expect(len(data.get("children") or []) == 1, f"children={data.get('children')}")

        def t_parent_report():
            status, data = http_json(port, f"/parent/report?token={sc['ptok']}&child={sc['key']}")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(len(data.get("exams") or []) == 1, f"exams={data.get('exams')}")
            expect(bool(data.get("suggestions")), "家长报告应带学习建议")
            expect(data["exams"][0].get("rank") == 1, f"rank={data['exams'][0].get('rank')}")
            # 老师勾了「家长端显示完整答案」时，参考答案要一起带给家长
            ans = data["exams"][0].get("answers") or []
            expect(len(ans) == 1 and "B" in str(ans[0].get("answer")), f"answers={ans}")

        def t_parent_answers_off():
            """老师取消「家长端显示答案」后重新上传：云端那份答案清空，家长只看得到分数。"""
            body = json.dumps({
                "exam": {"id": "ex1", "name": "单元测", "subject": "数学", "grade": "高一", "term": "2026春",
                         "date": "2026-10-01", "classes": ["高一(1)班"], "show_answers": False},
                "students": [{
                    "class_id": "c1", "class_name": "高一(1)班", "no": "01", "name": "张三",
                    "total": 95, "full": 100,
                    "detail": [{"q": "1", "label": "第1题", "score": 10, "max": 10}],
                }],
            }).encode("utf-8")
            status, data = http_json(port, "/nova/scores/upload?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            import sqlite3
            conn = sqlite3.connect(db_path)
            try:
                row = conn.execute("SELECT COALESCE(answers,'') FROM nova_exams WHERE exam_id='ex1'").fetchone()
            finally:
                conn.close()
            expect(row is not None and row[0] == "", f"关掉后云端仍留有答案：{row}")

        def t_scores_exam_detail():
            status, data = http_json(port, "/nova/scores/exam_detail?token=tok-1&exam_id=ex1")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data["exam"].get("grade") == "高一", f"grade={data['exam'].get('grade')}")
            expect(len(data.get("students") or []) == 1, "应有 1 名学生")
            expect(len(data.get("classes") or []) == 1, "应有 1 个班")
            expect(len(data.get("questions") or []) == 1, "应有 1 道题的统计")
            expect(bool(data.get("suggestions")), "应给教学建议")

        def t_scores_history():
            status, data = http_json(port, f"/nova/scores/history?token=tok-1&student_key={sc['key']}")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(len(data.get("exams") or []) == 1, f"exams={data.get('exams')}")
            expect(bool(data.get("suggestions")), "应给学习建议")

        def t_scores_scope():
            status, data = http_json(port, "/nova/scores/scope?token=tok-1")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect("access_summary" in data, "缺少权限说明")
            expect(isinstance(data.get("roles"), list), "roles 应为列表")
            expect(isinstance(data.get("all_classes"), list), "all_classes 应为列表")

        def t_scores_overview():
            status, data = http_json(port, "/nova/scores/overview?token=tok-1")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(int(data.get("total", {}).get("exams") or 0) >= 1, f"total={data.get('total')}")
            expect(any(g.get("grade") == "高一" for g in data.get("grades") or []),
                   f"grades={data.get('grades')}")
            expect(any(c.get("class_name") == "高一(1)班" for c in data.get("classes") or []),
                   f"classes={data.get('classes')}")
            # 按科目筛选：数学有，语文没有
            from urllib.parse import quote as _q
            status, data = http_json(port, "/nova/scores/overview?token=tok-1&subject=" + _q("语文"))
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(int(data.get("total", {}).get("exams") or 0) == 0, f"total={data.get('total')}")

        def t_org_roles():
            status, data = http_json(port, "/nova/org/roles?token=tok-1")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(isinstance(data.get("items"), list), "items 应为列表")
            body = json.dumps({"user_no": 2, "role": "school_admin"}).encode("utf-8")
            status, data = http_json(port, "/nova/org/roles/grant?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is False, f"无单位应拒绝，data={data}")

        def t_class_teachers():
            status, data = http_json(port, "/nova/org/class_teachers?token=tok-1")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(isinstance(data.get("items"), list), "items 应为列表")
            expect(isinstance(data.get("classes"), list), "classes 应为列表")
            body = json.dumps({"user_no": 2, "class_name": "高一(1)班", "grade": "高一",
                               "subject": ""}).encode("utf-8")
            status, data = http_json(port, "/nova/org/class_teachers/set?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is False, f"无单位应拒绝，data={data}")
            # 管理端入口也应可用
            status, data = http_json(port, "/admin/score/class_teachers")
            expect(status in (200, 401), f"status={status}")

        def t_files():
            import base64 as _b64
            from urllib.parse import quote
            path = "练习单/练习-测试.html"
            payload = _b64.b64encode("<h1>hi</h1>".encode("utf-8")).decode("ascii")
            meta = {"grade": "七年级", "term": "2026-2027 上学期", "subject": "数学",
                    "chapter": "rj-math-7a-1", "chapter_name": "第一章 有理数"}
            body = json.dumps({"path": path, "content": payload, "mime": "text/html",
                               "meta": meta}, ensure_ascii=False).encode("utf-8")
            status, data = http_json(port, "/nova/files/put", "POST", body)
            expect(status == 403, f"未登录应 403，status={status}")
            status, data = http_json(port, "/nova/files/put?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data.get("size") == 11, f"size={data.get('size')}")
            status, data = http_json(port, "/nova/files/put?token=tok-1", "POST", body)
            expect(data.get("skipped") is True, f"重复上传应跳过，data={data}")
            status, data = http_json(port, "/nova/files/list?token=tok-1")
            expect(status == 200 and data.get("count") == 1, f"status={status} data={data}")
            expect(data["items"][0]["path"] == path, f"items={data['items']}")
            expect((data["items"][0].get("meta") or {}).get("chapter") == "rj-math-7a-1",
                   f"meta={data['items'][0].get('meta')}")
            # 按年级 / 学期 / 学科 / 章节筛选
            qs = "&".join(f"{k}={quote(v)}" for k, v in (
                ("grade", "七年级"), ("term", "2026-2027 上学期"), ("subject", "数学"),
                ("chapter", "rj-math-7a-1")))
            status, data = http_json(port, f"/nova/files/list?token=tok-1&{qs}")
            expect(status == 200 and len(data.get("items") or []) == 1, f"筛选未命中：{data}")
            status, data = http_json(port, f"/nova/files/list?token=tok-1&chapter=rj-math-7a-2")
            expect(len(data.get("items") or []) == 0, f"错章节不应命中：{data}")
            status, data = http_json(port, f"/nova/files/list?token=tok-1&grade={quote('八年级')}")
            expect(len(data.get("items") or []) == 0, f"错年级不应命中：{data}")
            # 只改元数据（手机端归类）
            status, data = http_json(port, "/nova/files/meta?token=tok-1", "POST", json.dumps({
                "path": path,
                "meta": json.dumps({"grade": "七年级", "term": "2026-2027 上学期", "subject": "数学",
                                    "chapter": "rj-math-7a-2", "chapter_name": "第二章 整式"},
                                   ensure_ascii=False),
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"meta status={status} data={data}")
            expect(data["meta"].get("chapter") == "rj-math-7a-2", f"meta={data.get('meta')}")
            status, data = http_json(port, "/nova/files/list?token=tok-1&chapter=rj-math-7a-1")
            expect(len(data.get("items") or []) == 0, f"旧章节不应命中：{data}")
            status, data = http_json(port, "/nova/files/list?token=tok-1&chapter=rj-math-7a-2")
            expect(len(data.get("items") or []) == 1, f"新章节未命中：{data}")
            status, data = http_json(port, "/nova/files/meta?token=tok-1", "POST", json.dumps({
                "path": "没有这个文件.html", "meta": "{}",
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 404 and data.get("error") == "not_found", f"不存在应 404：{data}")
            status, data = http_json(port, f"/nova/files/get?token=tok-1&path={quote(path)}")
            expect(status == 200 and _b64.b64decode(data["content"]).decode("utf-8") == "<h1>hi</h1>",
                   f"get status={status} data={data}")
            status, raw = http_raw(port, f"/nova/files/raw?token=tok-1&path={quote(path)}")
            expect(status == 200 and raw == b"<h1>hi</h1>", f"raw={status} {raw[:40]}")
            status, data = http_json(port, "/nova/files/put?token=tok-1", "POST",
                                     json.dumps({"path": "../x.html", "content": "aGk="}).encode("utf-8"))
            expect(status == 400 and data.get("error") == "bad_path", f"status={status} data={data}")
            status, data = http_json(port, "/nova/files/list?token=tok-2")
            expect(status == 200 and data.get("count") == 0, f"乙老师不应看到甲老师文件：{data}")
            # 同内容不同文件名：两条记录，磁盘上只存一个内容块（服务器也按内容去重）
            path2 = "整课课件/第4章 代数/第2课时/副本-测试.html"
            status, data = http_json(port, "/nova/files/put?token=tok-1", "POST",
                                     json.dumps({"path": path2, "content": payload, "mime": "text/html"},
                                                ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"4 段深目录应可写入：{status} {data}")
            status, data = http_json(port, "/nova/files/list?token=tok-1")
            expect(data.get("count") == 2, f"两份不同名应各有一条记录：{data}")
            user_dir = os.path.join(os.environ["NOVA_FILES_DIR"], "1")
            blobs = [n for n in os.listdir(user_dir) if not n.endswith(".tmp")]
            expect(len(blobs) == 1, f"同内容只应存一个内容块：{blobs}")
            status, data = http_json(port, f"/nova/files/get?token=tok-1&path={quote(path2)}")
            expect(status == 200 and _b64.b64decode(data["content"]).decode("utf-8") == "<h1>hi</h1>",
                   f"同内容应共用内容块：{data}")
            status, data = http_json(port, "/nova/files/put?token=tok-1", "POST",
                                     json.dumps({"path": "a/b/c/d/e/f.html", "content": "aGk="}).encode("utf-8"))
            expect(status == 400 and data.get("error") == "bad_path", f"超过同步上限的路径应拒绝：{data}")
            # 删掉一个路径，另一个仍可读：内容块不能被误删
            status, data = http_json(port, "/nova/files/delete?token=tok-1", "POST",
                                     json.dumps({"path": path2}).encode("utf-8"))
            expect(status == 200, f"delete={status} data={data}")
            status, data = http_json(port, f"/nova/files/get?token=tok-1&path={quote(path)}")
            expect(status == 200 and _b64.b64decode(data["content"]).decode("utf-8") == "<h1>hi</h1>",
                   f"删掉副本后原文件应仍可读：{data}")
            # 删除墓碑：多台电脑靠它「一起删干净」；重新上传（从回收站恢复）后墓碑自动撤销
            status, data = http_json(port, "/nova/files/list?token=tok-1")
            tombed = [d.get("path") for d in (data.get("deleted") or [])]
            expect(path2 in tombed, f"删除后应记墓碑：{tombed}")
            status, data = http_json(port, "/nova/files/put?token=tok-1", "POST",
                                     json.dumps({"path": path2, "content": "aGk="}).encode("utf-8"))
            expect(status == 200, f"重新上传：{status} {data}")
            status, data = http_json(port, "/nova/files/list?token=tok-1")
            tombed = [d.get("path") for d in (data.get("deleted") or [])]
            expect(path2 not in tombed, f"重新上传后墓碑应撤销：{tombed}")
            status, data = http_json(port, "/nova/files/delete?token=tok-1", "POST",
                                     json.dumps({"path": path2}).encode("utf-8"))
            expect(status == 200, f"清理副本：{status} {data}")
            # gzip：请求体压缩上传 + 响应压缩回传（大课件省约 2/3 流量）
            big_path = "练习单/大文件.html"
            big = ("<p>" + "内容" * 6000 + "</p>")
            status, data = http_json_gzip(port, "/nova/files/put?token=tok-1", {
                "path": big_path,
                "content": _b64.b64encode(big.encode("utf-8")).decode("ascii"),
                "mime": "text/html",
            })
            expect(status == 200 and data.get("ok") is True, f"gzip 请求体应可上传：{status} {data}")
            status, enc, raw = http_gzip_get(port, f"/nova/files/raw?token=tok-1&path={quote(big_path)}")
            expect(status == 200 and enc == "gzip", f"raw 应 gzip 回传：status={status} enc={enc}")
            expect(raw.decode("utf-8") == big, f"gzip 解压后内容应一致：{len(raw)} 字节")
            status, enc, raw = http_gzip_get(port, f"/nova/files/get?token=tok-1&path={quote(big_path)}")
            expect(status == 200 and enc == "gzip", f"get 应 gzip 回传：status={status} enc={enc}")
            got = json.loads(raw.decode("utf-8"))
            expect(_b64.b64decode(got["content"]).decode("utf-8") == big, "get 解压后内容应一致")
            status, data = http_json(port, "/nova/files/delete?token=tok-1", "POST",
                                     json.dumps({"path": big_path}).encode("utf-8"))
            expect(status == 200, f"delete={status} data={data}")
            status, data = http_json(port, "/nova/files/delete?token=tok-1", "POST",
                                     json.dumps({"path": path}).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"delete={status} data={data}")
            blobs = [n for n in os.listdir(user_dir) if not n.endswith(".tmp")]
            expect(len(blobs) == 0, f"没人引用后内容块应删除：{blobs}")
            # cloud-first：稳定 file_id + rev（乐观并发）+ move（改名不重传内容，所有端同名）
            fid_path = "第5章 一元一次方程/总第1课时 测试.html"
            status, data = http_json(port, "/nova/files/put?token=tok-1", "POST",
                                     json.dumps({"path": fid_path, "content": payload, "mime": "text/html"},
                                                ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"首次写入：{status} {data}")
            fid = str(data.get("file_id") or "")
            expect(len(fid) >= 8 and data.get("rev") == 1, f"应分配 file_id 且 rev=1：{data}")
            status, data = http_json(port, "/nova/files/put?token=tok-1", "POST",
                                     json.dumps({"path": fid_path, "content": payload, "file_id": fid,
                                                 "base_rev": 1, "mime": "text/html"},
                                                ensure_ascii=False).encode("utf-8"))
            expect(data.get("skipped") is True and data.get("rev") == 1,
                   f"同内容同位置不应涨 rev：{data}")
            payload2 = _b64.b64encode("<h1>hi2</h1>".encode("utf-8")).decode("ascii")
            status, data = http_json(port, "/nova/files/put?token=tok-1", "POST",
                                     json.dumps({"path": fid_path, "content": payload2, "file_id": fid,
                                                 "base_rev": 1, "mime": "text/html"},
                                                ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("rev") == 2, f"改内容应 rev=2：{status} {data}")
            status, data = http_json(port, "/nova/files/put?token=tok-1", "POST",
                                     json.dumps({"path": fid_path, "content": payload2, "file_id": fid,
                                                 "base_rev": 1, "mime": "text/html"},
                                                ensure_ascii=False).encode("utf-8"))
            expect(status == 409 and data.get("error") == "conflict",
                   f"过期 base_rev 应 409 conflict：{status} {data}")
            moved = "第5章 一元一次方程/改名后的课件.html"
            status, data = http_json(port, "/nova/files/move?token=tok-1", "POST",
                                     json.dumps({"file_id": fid, "to_path": moved},
                                                ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("path") == moved and data.get("rev") == 3,
                   f"move 应改 path 且 rev=3：{status} {data}")
            status, data = http_json(port, "/nova/files/list?token=tok-1")
            hit = [x for x in (data.get("items") or []) if x.get("file_id") == fid]
            expect(len(hit) == 1 and hit[0]["path"] == moved,
                   f"改名后应只剩新 path 一条：{data.get('items')}")
            tombed = [d.get("path") for d in (data.get("deleted") or [])]
            expect(fid_path in tombed, f"旧名字应留墓碑（别的端据此本地改名）：{tombed}")
            status, data = http_json(port, "/nova/files/delete?token=tok-1", "POST",
                                     json.dumps({"file_id": fid}).encode("utf-8"))
            expect(status == 200 and data.get("deleted") is True, f"按 file_id 删除：{status} {data}")
            blobs = [n for n in os.listdir(user_dir) if not n.endswith(".tmp")]
            expect(len(blobs) == 0, f"按 id 删除后内容块也应清空：{blobs}")
            # 批量取消共享：整文件夹用；不存在的 id 计为 skipped，而不是报错
            body = json.dumps({"shared_ids": ["nope"]}).encode("utf-8")
            status, data = http_json(port, "/nova/files/share/revoke_batch", "POST", body)
            expect(status == 403, f"无令牌应 403：status={status}")
            status, data = http_json(port, "/nova/files/share/revoke_batch?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True and data.get("removed") == 0
                   and data.get("skipped") == 1, f"批量取消：{status} {data}")
            body = json.dumps({"shared_ids": "not-a-list"}).encode("utf-8")
            status, data = http_json(port, "/nova/files/share/revoke_batch?token=tok-1", "POST", body)
            expect(status == 400, f"参数错误应 400：status={status} data={data}")

        def t_board_images():
            """板书云端题图：只留最近 100 张，超出自动淘汰；支持批量删除；别人的 id 取不到。"""
            def put(i, token="tok-1", kind="shot"):
                body = json.dumps({
                    "kind": kind, "width": 800, "height": 600,
                    "data": base64.b64encode(b"\xff\xd8\xff" + bytes([i]) * 40).decode("ascii"),
                }).encode("utf-8")
                return http_json(port, f"/nova/board/images/put?token={token}", "POST", body)

            status, data = put(0)
            expect(status == 403 or (status == 200 and data.get("ok")), f"首次上传：{status} {data}")
            ids = []
            for i in range(1, 102):
                status, data = put(i)
                expect(status == 200 and data.get("ok") is True, f"put#{i} {status} {data}")
                ids.append(str(data.get("id") or ""))
            status, data = http_json(port, "/nova/board/images?token=tok-1")
            items = data.get("items") or []
            expect(status == 200 and len(items) == 100, f"应只留 100 张：{len(items)}")
            expect(data.get("keep") == 100, f"keep 应为 100：{data.get('keep')}")
            expect(items[0].get("id") == ids[-1], f"最新一张应在最前：{items[0]}")
            expect(all(ids[-100:][::-1][i] == items[i].get("id") for i in range(100)),
                   f"顺序应为新→旧：{[x.get('id') for x in items]}")
            # 取原图：最新一张能拿到，被淘汰的那张已经没了
            status, raw = http_raw(port, f"/nova/board/images/raw?token=tok-1&id={ids[-1]}")
            expect(status == 200 and raw.startswith(b"\xff\xd8"), f"raw 应为 JPEG：{status}")
            status, _ = http_raw(port, f"/nova/board/images/raw?token=tok-1&id={ids[0]}")
            expect(status == 404, f"被淘汰的旧图应 404：{status}")
            # 批量删除：删两张，列表相应减少，文件也取不到了
            body = json.dumps({"ids": [ids[-1], ids[-2]]}).encode("utf-8")
            status, data = http_json(port, "/nova/board/images/delete?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") and data.get("removed") == 2, f"删除：{status} {data}")
            status, data = http_json(port, "/nova/board/images?token=tok-1")
            expect(len(data.get("items") or []) == 98, f"删后应为 98 张：{len(data.get('items') or [])}")
            status, _ = http_raw(port, f"/nova/board/images/raw?token=tok-1&id={ids[-1]}")
            expect(status == 404, f"删掉的图应 404：{status}")
            # 换一位老师：看不到别人的图
            status, data = http_json(port, "/nova/board/images?token=tok-6")
            expect(status == 200 and len(data.get("items") or []) == 0, f"不应串号：{data}")
            status, _ = http_raw(port, f"/nova/board/images/raw?token=tok-6&id={ids[-3]}")
            expect(status == 404, f"别人的图应 404：{status}")

        def t_board_questions():
            """板书云端习题：只留最近 30 道；支持批量删除；按账号隔离。"""
            def put(text, token="tok-1"):
                body = json.dumps({"body": text}).encode("utf-8")
                return http_json(port, f"/nova/board/questions/put?token={token}", "POST", body)

            qids = []
            for i in range(1, 33):
                status, data = put(f"第 {i} 题：已知 a+b=1，求 ab 的最大值。")
                expect(status == 200 and data.get("ok") is True, f"put#{i} {status} {data}")
                qids.append(str(data.get("id") or ""))
            status, data = http_json(port, "/nova/board/questions?token=tok-1")
            items = data.get("items") or []
            expect(len(items) == 30 and data.get("keep") == 30, f"应只留 30 道：{len(items)}")
            expect(items[0].get("id") == qids[-1], f"最新一题应在最前：{items[0]}")
            expect(items[0].get("body", "").startswith("第 32 题"), f"内容不对：{items[0]}")
            # 批量删除
            body = json.dumps({"ids": [qids[-1], qids[-2], qids[-3]]}).encode("utf-8")
            status, data = http_json(port, "/nova/board/questions/delete?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") and data.get("removed") == 3, f"删除：{status} {data}")
            status, data = http_json(port, "/nova/board/questions?token=tok-1")
            expect(len(data.get("items") or []) == 27, f"删后应为 27 道：{len(data.get('items') or [])}")
            # 参数 / 空题
            status, data = http_json(port, "/nova/board/questions/put?token=tok-1", "POST",
                                     json.dumps({"body": "   "}).encode("utf-8"))
            expect(status == 400 and data.get("error") == "empty_question", f"空题应 400：{data}")
            status, data = http_json(port, "/nova/board/questions/delete?token=tok-1", "POST",
                                     json.dumps({"ids": "x"}).encode("utf-8"))
            expect(status == 400 and data.get("error") == "bad_ids", f"参数错应 400：{data}")
            # 换一位老师：看不到别人的题
            status, data = http_json(port, "/nova/board/questions?token=tok-6")
            expect(status == 200 and len(data.get("items") or []) == 0, f"不应串号：{data}")

        def t_exam_archive():
            import base64 as _b64
            img = _b64.b64encode(b"\xff\xd8\xff" + b"\x00" * 600).decode("ascii")
            body = json.dumps({
                "exam_id": "ex1", "class_id": "c1", "no": "01", "name": "张三",
                "page_no": 1, "width": 1400, "height": 1980, "data": img,
            }).encode("utf-8")
            status, data = http_json(port, "/nova/exam/archive/upload?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            key = str(data.get("student_key") or "")
            expect(key == sc["key"], f"student_key={key} 与成绩口径不一致")
            status, data = http_json(port, "/nova/exam/archive/list?token=tok-1&exam_id=ex1")
            expect(status == 200 and data.get("ok") is True and data.get("count") == 1,
                   f"status={status} data={data}")
            # 第 2 页也存一张，再用 reset 重新上传第 1 页：旧的两页应被清空，只留新的一张
            body2 = json.dumps({
                "exam_id": "ex1", "class_id": "c1", "no": "01", "name": "张三",
                "page_no": 2, "width": 1400, "height": 1980, "data": img,
            }).encode("utf-8")
            status, data = http_json(port, "/nova/exam/archive/upload?token=tok-1", "POST", body2)
            expect(status == 200 and data.get("ok") is True, f"第2页 status={status} data={data}")
            status, data = http_json(port, "/nova/exam/archive/list?token=tok-1&exam_id=ex1")
            expect(data.get("count") == 2, f"应为 2 张，data={data}")
            body3 = json.dumps({
                "exam_id": "ex1", "class_id": "c1", "no": "01", "name": "张三",
                "page_no": 1, "width": 1400, "height": 1980, "reset": True, "data": img,
            }).encode("utf-8")
            status, data = http_json(port, "/nova/exam/archive/upload?token=tok-1", "POST", body3)
            expect(status == 200 and data.get("ok") is True, f"reset status={status} data={data}")
            status, data = http_json(port, "/nova/exam/archive/list?token=tok-1&exam_id=ex1")
            expect(data.get("count") == 1, f"reset 后应只剩 1 张，data={data}")
            # 家长按绑定关系能取图；未绑定的家长被拒
            status, raw = http_raw(
                port,
                f"/nova/exam/archive/image?exam_id=ex1&student_key={key}&page=1&token={sc['ptok']}",
            )
            expect(status == 200 and raw[:3] == b"\xff\xd8\xff", f"status={status} len={len(raw)}")
            status, _ = http_raw(port, f"/nova/exam/archive/image?exam_id=ex1&student_key={key}&page=1")
            expect(status in (401, 403), f"无 token 应拒绝，status={status}")

        def t_parent_bind():
            # 老师上传第二名学生并生成绑定码
            body = json.dumps({
                "exam": {"id": "ex2", "name": "单元测2", "subject": "数学", "term": "2026春",
                         "date": "2026-10-02", "classes": ["高一(1)班"]},
                "students": [{
                    "class_id": "c1", "class_name": "高一(1)班", "no": "02", "name": "李四",
                    "total": 88, "full": 100, "detail": [],
                }],
            }).encode("utf-8")
            status, data = http_json(port, "/nova/scores/upload?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"upload status={status} data={data}")
            body = json.dumps({"student": {"class_id": "c1", "no": "02", "name": "李四"}}).encode("utf-8")
            status, data = http_json(port, "/nova/scores/bindcode?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"bindcode status={status} data={data}")
            code2 = str(data.get("code") or "")
            status, data = http_json(
                port, f"/parent/bind?token={sc['ptok']}", "POST",
                json.dumps({"code": code2}).encode("utf-8"),
            )
            expect(status == 200 and data.get("ok") is True, f"bind status={status} data={data}")
            expect(len(data.get("children") or []) == 2, f"children={data.get('children')}")
            status, data = http_json(
                port, f"/parent/bind?token={sc['ptok']}", "POST",
                json.dumps({"code": "BADCODE1"}).encode("utf-8"),
            )
            expect(data.get("ok") is False and data.get("error") == "invalid_code", f"bad code={data}")

        def t_parent_courseware():
            """老师把课件分享给班级 → 家长能看/下载；老师更新课件后家长自动看到新版、不重复；取消分享立刻不可见。"""
            import base64 as _b64
            from urllib.parse import quote
            path = "整课课件/第1课时-有理数.html"
            payload = _b64.b64encode("<h1>家长可见的课件</h1>".encode("utf-8")).decode("ascii")
            status, data = http_json(port, "/nova/files/put?token=tok-5", "POST", json.dumps({
                "path": path, "content": payload, "mime": "text/html",
                "meta": {"grade": "高一", "subject": "数学", "title": "第1课时 有理数"},
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"put status={status} data={data}")
            fid = str(data.get("file_id") or "")
            expect(bool(fid), f"put 应返回 file_id：{data}")

            status, data = http_json(port, "/nova/files/parent_share/set?token=tok-5", "POST", json.dumps({
                "path": path, "title": "第1课时 有理数",
                "classes": [{"id": "c1", "name": "高一(1)班"}],
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True and data.get("count") == 1, f"share={data}")
            status, data = http_json(port, f"/nova/files/parent_share?token=tok-5&path={quote(path)}")
            expect(status == 200 and "高一(1)班" in (data.get("classes") or []), f"status={data}")

            status, data = http_json(port, f"/parent/courseware?token={sc['ptok']}")
            expect(status == 200 and data.get("ok") is True, f"parent list status={status} data={data}")
            items = data.get("items") or []
            expect(len(items) == 1 and items[0].get("title") == "第1课时 有理数", f"items={items}")
            expect(items[0].get("viewable") is True, f"viewable={items[0]}")
            sid = items[0].get("share_id")
            status, raw = http_raw(port, f"/parent/courseware/raw?id={sid}&token={sc['ptok']}")
            expect(status == 200 and "家长可见的课件" in raw.decode("utf-8", "ignore"), f"raw status={status}")
            status, _ = http_raw(port, f"/parent/courseware/raw?id={sid}")
            expect(status == 401, f"无 token 应 401，status={status}")

            # 老师更新了同一份课件（同一个 file_id）→ 家长那边应自动变新版，且仍然只有一条
            v2 = "<h1>家长可见的课件 v2 已更新</h1>"
            payload2 = _b64.b64encode(v2.encode("utf-8")).decode("ascii")
            status, data = http_json(port, "/nova/files/put?token=tok-5", "POST", json.dumps({
                "path": path, "file_id": fid, "content": payload2, "mime": "text/html",
                "meta": {"grade": "高一", "subject": "数学", "title": "第1课时 有理数"},
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"put v2 status={status} data={data}")
            status, data = http_json(port, f"/nova/files/parent_share?token=tok-5&path={quote(path)}")
            expect(status == 200 and "高一(1)班" in (data.get("classes") or []), f"更新后仍应显示已分享：{data}")
            status, data = http_json(port, f"/parent/courseware?token={sc['ptok']}")
            items = data.get("items") or []
            expect(len(items) == 1, f"更新后家长端不应出现新旧两条：{items}")
            expect(items[0].get("share_id") == sid, f"更新后 share_id 应保持不变：{items}")
            expect(int(items[0].get("size") or 0) == len(v2.encode("utf-8")), f"size 应是新版：{items}")
            status, raw = http_raw(port, f"/parent/courseware/raw?id={sid}&token={sc['ptok']}")
            expect(status == 200 and "v2 已更新" in raw.decode("utf-8", "ignore"), f"raw 应是新版：{status}")

            # 再分享一次同一班级：仍然只有一条（不会因为内容变了多出一条）
            status, data = http_json(port, "/nova/files/parent_share/set?token=tok-5", "POST", json.dumps({
                "path": path, "title": "第1课时 有理数", "classes": [{"id": "c1", "name": "高一(1)班"}],
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"re-share={data}")
            status, data = http_json(port, f"/parent/courseware?token={sc['ptok']}")
            expect(len(data.get("items") or []) == 1, f"重复分享仍应只有一条：{data.get('items')}")

            status, data = http_json(port, "/nova/files/parent_share/set?token=tok-5", "POST", json.dumps({
                "path": path, "classes": [],
            }).encode("utf-8"))
            expect(status == 200 and data.get("count") == 0, f"cancel={data}")
            status, data = http_json(port, f"/parent/courseware?token={sc['ptok']}")
            expect(len(data.get("items") or []) == 0, f"撤销后仍可见：{data}")

        def t_shared_sync():
            """共享到备课组的课件：老师更新内容后共享库跟着变新版；别人共享的旧版不受影响；改名同步。"""
            import base64 as _b64
            import hashlib as _hl
            path = "第6章 几何图形/第1课时 测试.html"
            v1 = "<h1>共享版 v1</h1>"
            meta = {"grade": "七年级", "subject": "数学", "title": "第1课时 测试"}
            status, data = http_json(port, "/nova/files/put?token=tok-5", "POST", json.dumps({
                "path": path, "content": _b64.b64encode(v1.encode("utf-8")).decode("ascii"),
                "mime": "text/html", "meta": meta,
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"put v1={status} {data}")
            fid = str(data.get("file_id") or "")
            sha1 = _hl.sha256(v1.encode("utf-8")).hexdigest()
            expect(data.get("sha256") == sha1, f"sha1={data.get('sha256')}")

            status, data = http_json(port, "/nova/files/share?token=tok-5", "POST", json.dumps({
                "path": path, "scope": "group", "folder": "第6章 几何图形",
                "grade": "七年级", "subject": "数学",
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"share v1={status} {data}")
            sid1 = str(data.get("shared_id") or "")
            expect(bool(sid1) and data.get("deduped") is False, f"share v1={data}")

            def shared_items(token="tok-5"):
                st, d = http_json(port, f"/nova/files/shared?token={token}")
                expect(st == 200 and d.get("ok") is True, f"shared list={st} {d}")
                return d.get("items") or []

            items = [x for x in shared_items() if x.get("shared_id") == sid1]
            expect(len(items) == 1 and items[0].get("sha256") == sha1 and items[0].get("mine") is True,
                   f"shared list v1={items}")

            # 老师改了课件（同一 file_id）→ 共享库只剩新版，旧版没人共享自动下掉
            v2 = "<h1>共享版 v2 已更新</h1>"
            status, data = http_json(port, "/nova/files/put?token=tok-5", "POST", json.dumps({
                "path": path, "file_id": fid,
                "content": _b64.b64encode(v2.encode("utf-8")).decode("ascii"),
                "mime": "text/html", "meta": meta,
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"put v2={status} {data}")
            sha2 = _hl.sha256(v2.encode("utf-8")).hexdigest()
            items = shared_items()
            mine_new = [x for x in items if x.get("mine") is True and x.get("name") == "第1课时 测试.html"]
            expect(len(mine_new) == 1 and mine_new[0].get("sha256") == sha2,
                   f"更新后我的共享应指向 v2：{items}")
            expect(all(x.get("shared_id") != sid1 for x in items), f"旧的共享记录应下掉：{items}")
            sid2 = str(mine_new[0].get("shared_id") or "")
            status, raw = http_raw(port, f"/nova/files/shared/raw?token=tok-5&shared_id={sid2}")
            expect(status == 200 and "v2 已更新" in raw.decode("utf-8", "ignore"), f"raw status={status}")

            # 另一位老师也共享了同内容（去重合并）：我更新只迁我自己那份，别人的旧版保留
            other_path = "外校资料/第1课时 测试.html"
            status, data = http_json(port, "/nova/files/put?token=tok-6", "POST", json.dumps({
                "path": other_path, "content": _b64.b64encode(v2.encode("utf-8")).decode("ascii"),
                "mime": "text/html", "meta": meta,
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"tok-6 put={status} {data}")
            other_fid = str(data.get("file_id") or "")
            status, data = http_json(port, "/nova/files/share?token=tok-6", "POST", json.dumps({
                "path": other_path, "scope": "group", "grade": "七年级", "subject": "数学",
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("deduped") is True and data.get("shared_id") == sid2,
                   f"同内容应合并到同一条共享：{data}")

            v3 = "<h1>共享版 v3 最新</h1>"
            status, data = http_json(port, "/nova/files/put?token=tok-5", "POST", json.dumps({
                "path": path, "file_id": fid,
                "content": _b64.b64encode(v3.encode("utf-8")).decode("ascii"),
                "mime": "text/html", "meta": meta,
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"put v3={status} {data}")
            sha3 = _hl.sha256(v3.encode("utf-8")).hexdigest()
            items = shared_items()
            old_row = [x for x in items if x.get("shared_id") == sid2]
            new_row = [x for x in items if x.get("mine") is True and x.get("sha256") == sha3]
            expect(len(old_row) == 1 and old_row[0].get("mine") is False
                   and old_row[0].get("sharers") == 1, f"别人共享的旧版应保留：{items}")
            expect(len(new_row) == 1 and new_row[0].get("sharers") == 1, f"我应指向新版：{items}")
            sid3 = str(new_row[0].get("shared_id") or "")

            # 改名 / 移动：共享库里的文件名与所在文件夹跟着变
            moved = "第6章 几何图形/改名后的课件.html"
            status, data = http_json(port, "/nova/files/move?token=tok-5", "POST", json.dumps({
                "file_id": fid, "to_path": moved,
            }, ensure_ascii=False).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"move={status} {data}")
            items = shared_items()
            hit = [x for x in items if x.get("shared_id") == sid3]
            expect(len(hit) == 1 and hit[0].get("name") == "改名后的课件.html",
                   f"改名后共享库文件名应同步：{hit}")
            expect((hit[0].get("meta") or {}).get("folder") == "第6章 几何图形",
                   f"改名后共享库文件夹应同步：{hit[0].get('meta')}")

            # 清理
            http_json(port, "/nova/files/share/revoke?token=tok-5", "POST",
                      json.dumps({"shared_id": sid3}).encode("utf-8"))
            http_json(port, "/nova/files/share/revoke?token=tok-6", "POST",
                      json.dumps({"shared_id": sid2}).encode("utf-8"))
            http_json(port, "/nova/files/delete?token=tok-5", "POST",
                      json.dumps({"file_id": fid}).encode("utf-8"))
            if other_fid:
                http_json(port, "/nova/files/delete?token=tok-6", "POST",
                          json.dumps({"file_id": other_fid}).encode("utf-8"))

        def t_parent_family_invite():
            """家人共享：老师发码 1 人 + 家长最多邀请 2 人，每生上限 3 个账号。"""
            key = sc["key"]
            status, data = http_json(port, f"/parent/family?child={key}&token={sc['ptok']}")
            expect(status == 200 and data.get("ok") is True, f"family status={status} data={data}")
            expect(data.get("limit") == 3 and data.get("used") == 1, f"family={data}")
            expect(data.get("can_invite") is True and data.get("members"), f"family={data}")

            status, data = http_json(port, f"/parent/invite?token={sc['ptok']}", "POST",
                                     json.dumps({"student_key": key}).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"invite1 status={status} data={data}")
            code1 = str(data.get("code") or "")
            expect(len(code1) == 8, f"invite code={code1}")

            status, data = http_json(port, "/parent/register", "POST", json.dumps({
                "phone": "13800000010", "password": "abc12345", "real_name": "张妈妈", "code": code1,
            }).encode("utf-8"))
            expect(data.get("ok") is True, f"register2={data}")
            tok2 = str(data.get("token") or "")

            status, data = http_json(port, f"/parent/invite?token={sc['ptok']}", "POST",
                                     json.dumps({"student_key": key}).encode("utf-8"))
            code2 = str(data.get("code") or "")
            expect(bool(code2) and code2 != code1, f"invite2={data}")
            status, data = http_json(port, "/parent/register", "POST", json.dumps({
                "phone": "13800000011", "password": "abc12345", "real_name": "张爷爷", "code": code2,
            }).encode("utf-8"))
            expect(data.get("ok") is True, f"register3={data}")

            status, data = http_json(port, f"/parent/family?child={key}&token={sc['ptok']}")
            expect(data.get("used") == 3 and data.get("remaining") == 0, f"family full={data}")
            expect(data.get("can_invite") is False, "满 3 个后不应再能邀请")

            status, data = http_json(port, f"/parent/invite?token={sc['ptok']}", "POST",
                                     json.dumps({"student_key": key}).encode("utf-8"))
            expect(data.get("ok") is False and data.get("error") == "student_full", f"invite full={data}")
            status, data = http_json(port, "/nova/scores/bindcode?token=tok-1", "POST",
                                     json.dumps({"student": {"class_id": "c1", "no": "01", "name": "张三"}}).encode("utf-8"))
            expect(data.get("ok") is False and data.get("error") == "student_full", f"bindcode full={data}")

            # 被邀请的家人不能移除老师发码的家长
            status, data = http_json(port, f"/parent/family?child={key}&token={tok2}")
            expect(status == 200 and data.get("ok") is True, f"family(tok2)={data}")
            dad = next(m for m in data.get("members") or [] if m.get("invited_by_teacher"))
            status, data = http_json(port, f"/parent/remove?token={tok2}", "POST",
                                     json.dumps({"student_key": key, "parent_user_no": dad["user_no"]}).encode("utf-8"))
            expect(data.get("ok") is False and data.get("error") == "not_allowed", f"remove not allowed={data}")

            # 老师可以移除任意家长
            status, data = http_json(port, f"/nova/scores/family?token=tok-1&student_key={key}")
            expect(status == 200 and len(data.get("members") or []) == 3, f"teacher family={data}")
            last = (data.get("members") or [])[-1]
            status, data = http_json(port, "/nova/scores/unbind?token=tok-1", "POST",
                                     json.dumps({"student_key": key, "parent_user_no": last["user_no"]}).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True and data.get("used") == 2, f"unbind={data}")

            # 邀请人移除自己邀请的人
            status, data = http_json(port, f"/parent/family?child={key}&token={sc['ptok']}")
            invited = [m for m in data.get("members") or [] if m.get("invited_by_me")]
            expect(len(invited) == 1, f"invited={data}")
            status, data = http_json(port, f"/parent/remove?token={sc['ptok']}", "POST",
                                     json.dumps({"student_key": key, "parent_user_no": invited[0]["user_no"]}).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True and data.get("used") == 1, f"remove member={data}")

            # 已绑定的家长再兑一个新码：不占名额、码也不被消耗
            status, data = http_json(port, f"/parent/invite?token={sc['ptok']}", "POST",
                                     json.dumps({"student_key": key}).encode("utf-8"))
            again = str(data.get("code") or "")
            status, data = http_json(port, f"/parent/bind?token={sc['ptok']}", "POST",
                                     json.dumps({"code": again}).encode("utf-8"))
            expect(data.get("ok") is False and data.get("error") == "already_bound", f"already bound={data}")

        def t_cloud_backup():
            status, data = http_json(port, "/cloud/backup?token=tok-1")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data.get("empty") is True, f"empty={data.get('empty')}")
            body = json.dumps({"payload": "{\"v\":1}"}).encode("utf-8")
            status, data = http_json(port, "/cloud/backup?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            status, data = http_json(port, "/cloud/backup?token=tok-1")
            expect(data.get("payload") == "{\"v\":1}", f"payload={data.get('payload')}")

        def t_llm_profile():
            status, data = http_json(port, "/nova/llm/profile?token=tok-1")
            expect(status == 200 and data.get("ok") is True and data.get("empty") is True,
                   f"status={status} data={data}")
            profile = {
                "v": 1,
                "marking_endpoint_id": "ep1",
                "marking_model": "vision-model",
                "endpoints": [{
                    "id": "ep1", "name": "测试模型", "base_url": "https://api.example.com/v1",
                    "model": "vision-model", "api_key": "sk-smoke-secret",
                }],
            }
            body = json.dumps({"profile": profile}, ensure_ascii=False).encode("utf-8")
            status, data = http_json(port, "/nova/llm/profile?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            status, data = http_json(port, "/nova/llm/profile?token=tok-1")
            got = (data.get("profile") or {}).get("endpoints") or []
            expect(got and got[0].get("api_key") == "sk-smoke-secret", f"profile={data}")
            with mod.db_connect(db_path) as conn:
                row = conn.execute(
                    "SELECT payload FROM nova_llm_profiles WHERE user_no=?", (1,)
                ).fetchone()
            expect(row is not None and "sk-smoke-secret" not in str(row[0]),
                   "数据库里不应出现明文 API Key")

        qr: dict = {}

        def t_qr_create_poll():
            body = json.dumps({"device_id": "smoke-pc"}).encode("utf-8")
            status, data = http_json(port, "/auth/qr/create", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            qr["key"] = str(data.get("key") or "")
            qr["poll"] = str(data.get("poll") or "")
            expect(bool(qr["key"]) and bool(qr["poll"]), "create 应返回 key/poll")
            status, data = http_json(port, f"/auth/qr/poll?k={qr['key']}&p={qr['poll']}")
            expect(status == 200 and data.get("status") == "pending", f"status={status} data={data}")

        def t_qr_confirm_and_poll():
            body = json.dumps({"key": qr["key"]}).encode("utf-8")
            status, data = http_json(port, "/auth/qr/confirm?token=tok-1", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            status, data = http_json(port, f"/auth/qr/poll?k={qr['key']}&p={qr['poll']}")
            expect(status == 200 and data.get("status") == "confirmed", f"status={status} data={data}")
            qr["token"] = str(data.get("token") or "")
            expect(bool(qr["token"]), "确认后应返回电脑侧 token")
            status, info = http_json(port, f"/auth/info?token={qr['token']}")
            expect(status == 200 and info.get("ok") is True, f"status={status} info={info}")
            # 扫码应新增一条电脑侧会话，不能把手机已有会话踢掉
            status, phone_info = http_json(port, "/auth/info?token=tok-1")
            expect(status == 200 and phone_info.get("ok") is True, f"手机会话被踢: {phone_info}")

        def t_rec_no_token():
            status, data = http_json(port, "/recordings/list")
            expect(status == 403, f"status={status}")

        def t_rec_mkdir_upload():
            status, data = http_json(port, "/recordings/mkdir?token=smoke-token&path=smoke", "POST")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            status, data = http_json(
                port,
                "/recordings/upload_chunk?token=smoke-token&filename=t.zip&offset=0&total=4&dir=smoke",
                "POST",
                b"abcd",
                headers={"Content-Type": "application/octet-stream"},
            )
            expect(status == 200 and data.get("done") is True, f"status={status} data={data}")

        def t_rec_list_range_delete():
            status, data = http_json(port, "/recordings/list?token=smoke-token&path=smoke")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(len(data.get("items") or []) == 1, f"items={data.get('items')}")
            status, raw = http_raw(port, "/recordings/smoke/t.zip", headers={"Range": "bytes=1-2"})
            expect(status == 206, f"status={status}")
            expect(raw == b"bc", f"raw={raw!r}")
            status, data = http_json(port, "/recordings/delete?token=smoke-token&path=smoke/t.zip", "POST")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            status, data = http_json(port, "/recordings/list?token=smoke-token&path=smoke")
            expect(len(data.get("items") or []) == 0, f"items={data.get('items')}")

        def t_marking_relay_unconfigured():
            body = json.dumps({"messages": [{"role": "user", "content": "hi"}]}).encode("utf-8")
            status, data = http_json(port, "/marking/chat/completions", "POST", body)
            expect(status == 401, f"no-token status={status}")
            status, data = http_json(port, "/marking/chat/completions?token=tok-1", "POST", body)
            expect(status == 503, f"status={status} data={data}")
            expect(data.get("error") == "marking_not_configured", f"error={data.get('error')}")

        def t_admin_no_token():
            status, data = http_json(port, "/admin/stats")
            expect(status in (200, 403), f"status={status}")
            expect(data.get("ok") is False, "无令牌不应返回 ok=true")

        def t_admin_readonly():
            status, data = http_json(port, "/admin/auth/info?token=smoke-token")
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            expect(data.get("role") == "superadmin", f"role={data.get('role')}")
            for p in ("/admin/stats", "/admin/org/list", "/admin/code/list", "/admin/user/list", "/admin/audit/list"):
                status, data = http_json(port, f"{p}?token=smoke-token")
                expect(status == 200 and data.get("ok") is True, f"{p} status={status} data={data}")
            status, data = http_json(port, "/admin/auth/login", "POST", json.dumps({
                "account": "superadmin", "password": "smoke-token",
            }).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"auth/login status={status} data={data}")
            expect(data.get("role") == "superadmin", f"role={data.get('role')}")

        acct: dict = {}

        def t_admin_write():
            body = json.dumps({"org_code": "ORG1", "org_name": "测试学校"}).encode("utf-8")
            status, data = http_json(port, "/admin/org/create?token=smoke-token", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"org/create status={status} data={data}")
            body = json.dumps({
                "org_code": "ORG1", "code_type": "REGISTER", "duration_days": 30, "count": 2,
            }).encode("utf-8")
            status, data = http_json(port, "/admin/code/generate?token=smoke-token", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"code/generate status={status} data={data}")
            acct["reg_codes"] = list(data.get("codes") or [])
            expect(len(acct["reg_codes"]) >= 2, f"codes={acct['reg_codes']}")
            body = json.dumps({"user_no": 2, "real_name": "乙老师改名"}).encode("utf-8")
            status, data = http_json(port, "/admin/user/set_name?token=smoke-token", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"user/set_name status={status} data={data}")

        def _admin_post(path: str, payload: dict):
            return http_json(
                port, f"{path}?token=smoke-token", "POST", json.dumps(payload).encode("utf-8")
            )

        def t_admin_org_feature_user():
            status, data = _admin_post("/admin/org/update", {
                "org_code": "ORG1", "org_name": "测试学校改", "status": "active",
            })
            expect(status == 200 and data.get("ok") is True, f"org/update status={status} data={data}")

            status, data = _admin_post("/admin/feature/grant", {
                "org_code": "ORG1", "feature_code": "marking", "enabled": True,
            })
            expect(status == 200 and data.get("ok") is True, f"feature/grant status={status} data={data}")
            status, data = http_json(port, "/admin/feature/list?token=smoke-token&org_code=ORG1")
            expect(status == 200 and data.get("ok") is True, f"feature/list status={status} data={data}")
            enabled = {str(f.get("code")): int(f.get("enabled") or 0) for f in data.get("features") or []}
            expect(enabled.get("marking") == 1, f"features={enabled}")

            status, data = http_json(port, "/account/register", "POST", json.dumps({
                "username": "legacyuser1", "password": "Legacy1234",
            }).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"account/register status={status} data={data}")
            status, data = http_json(port, "/account/login", "POST", json.dumps({
                "username": "legacyuser1", "password": "Legacy1234",
            }).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"account/login status={status} data={data}")

            # 家长注册用户（有手机号，且非 admin 角色）适合测管理端用户操作
            status, data = http_json(port, "/admin/user/list?token=smoke-token&q=13800000009")
            expect(status == 200 and data.get("ok") is True, f"user/list(q) status={status} data={data}")
            expect(len(data.get("items") or []) == 1, f"items={data.get('items')}")
            acct["uid"] = int((data.get("items") or [{}])[0].get("user_no") or 0)
            expect(acct["uid"] > 0, f"uid={acct['uid']}")

            status, data = _admin_post("/admin/user/set_license", {
                "user_no": acct["uid"], "org_code": "ORG1", "add_days": 30,
            })
            expect(status == 200 and data.get("ok") is True, f"set_license status={status} data={data}")
            expect(str(data.get("license_status") or "").upper() == "ACTIVE", f"license={data}")
            status, data = http_json(port, "/admin/user/list?token=smoke-token&org_code=ORG1")
            expect(status == 200 and data.get("ok") is True, f"user/list status={status} data={data}")
            expect(any(int(u.get("user_no") or 0) == acct["uid"] for u in data.get("items") or []), f"items={data.get('items')}")

            status, data = _admin_post("/admin/user/disable", {"user_no": acct["uid"], "disabled": True})
            expect(status == 200 and data.get("ok") is True, f"disable status={status} data={data}")
            status, data = _admin_post("/admin/user/disable", {"user_no": acct["uid"], "disabled": False})
            expect(status == 200 and data.get("ok") is True, f"enable status={status} data={data}")

            status, data = _admin_post("/admin/user/reset_password", {"user_no": acct["uid"], "password": "ResetPass123"})
            expect(status == 200 and data.get("ok") is True, f"reset_password status={status} data={data}")
            status, data = _admin_post("/admin/user/batch_reset_password", {"org_code": "ORG1", "password": "BatchPass123"})
            expect(status == 200 and data.get("ok") is True, f"batch_reset status={status} data={data}")
            expect(int(data.get("count") or 0) >= 1, f"count={data.get('count')}")

            status, data = _admin_post("/admin/auth/create", {
                "phone": "13700000001", "password": "AdminX1234", "role": "admin", "admin_org_code": "ORG1",
            })
            expect(status == 200 and data.get("ok") is True, f"auth/create status={status} data={data}")

            status, data = _admin_post("/admin/user/update", {"user_no": acct["uid"], "username": "legacyuser2"})
            expect(status == 200 and data.get("ok") is True, f"user/update status={status} data={data}")

        installs: dict = {}

        def t_admin_installs():
            status, data = http_json(port, "/install/register", "POST", json.dumps({
                "device_id": "smoke-dev-1", "app_version": "9.9.9", "os": "windows",
            }).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"register status={status} data={data}")
            installs["user_no"] = int(data.get("user_no") or 0)
            expect(installs["user_no"] > 0, f"user_no={installs['user_no']}")

            status, data = http_json(port, "/install/ping", "POST", json.dumps({
                "device_id": "smoke-dev-1", "user_no": installs["user_no"], "app_version": "9.9.10",
            }).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"ping status={status} data={data}")

            status, data = http_json(port, "/admin/install/list?token=smoke-token")
            expect(status == 200 and data.get("ok") is True, f"list status={status} data={data}")
            expect(any(str(r.get("device_id")) == "smoke-dev-1" for r in data.get("rows") or []), f"rows={data.get('rows')}")

            status, data = http_json(port, "/admin/install/get?token=smoke-token&device_id=smoke-dev-1")
            expect(status == 200 and data.get("ok") is True, f"get status={status} data={data}")

            status, data = _admin_post("/admin/install/bind", {
                "device_id": "smoke-dev-1", "user_no": 1, "force": True,
            })
            expect(status == 200 and data.get("ok") is True, f"bind status={status} data={data}")

            status, data = _admin_post("/admin/meta/set_next_user_no", {"next_user_no": 500})
            expect(status == 200 and data.get("ok") is True, f"set_next status={status} data={data}")

            status, data = _admin_post("/admin/install/delete", {"device_id": "smoke-dev-1", "user_no": 1})
            expect(status == 200 and data.get("ok") is True, f"delete status={status} data={data}")

        im: dict = {}

        def im_post(path: str, payload: dict, token: str | None = None):
            qs = f"?token={token}" if token else ""
            return http_json(port, f"{path}{qs}", "POST", json.dumps(payload).encode("utf-8"))

        def t_im_handshake():
            status, data = im_post("/im/auth/handshake", {
                "device_id": "smoke-d1", "user_no": 1, "app_version": "smoke", "os": "windows",
            })
            expect(status == 200 and data.get("ok") is True, f"u1 status={status} data={data}")
            im["tok1"] = data.get("access_token")
            expect(bool(im["tok1"]), "u1 token 为空")
            im["pub"] = str((data.get("default_room") or {}).get("room_id") or "")
            expect(bool(im["pub"]), "默认房间为空")
            status, data = im_post("/im/auth/handshake", {
                "device_id": "smoke-d2", "user_no": 2, "app_version": "smoke", "os": "windows",
            })
            expect(status == 200 and data.get("ok") is True, f"u2 status={status} data={data}")
            im["tok2"] = data.get("access_token")
            # 建群需要内门弟子及以上角色；新用户默认 5 分钟禁言，一并解除（与管理员设置等价）
            with mod.db_connect(db_path) as conn:
                conn.execute(
                    "UPDATE im_profiles SET teach_role=?, muted_until='' WHERE user_no=1",
                    ("内门弟子",),
                )
                conn.commit()

        def t_im_rooms_profile():
            status, data = http_json(port, f"/im/rooms?token={im['tok1']}")
            expect(status == 200 and data.get("ok") is True, f"rooms status={status} data={data}")
            expect(any(r.get("room_id") == im["pub"] for r in data.get("rooms") or []), "默认房间不在列表")
            status, data = http_json(port, f"/im/profile?token={im['tok1']}")
            expect(status == 200 and data.get("ok") is True, f"profile status={status} data={data}")
            status, data = im_post("/im/profile", {"nickname": "冒烟甲"}, im["tok1"])
            expect(status == 200 and data.get("ok") is True, f"set_profile status={status} data={data}")
            status, data = im_post("/im/presence/beat", {}, im["tok1"])
            expect(status == 200 and data.get("ok") is True, f"presence status={status} data={data}")

        def t_im_room_message():
            status, data = im_post("/im/room/create", {"title": "冒烟群"}, im["tok1"])
            expect(status == 200 and data.get("ok") is True, f"create status={status} data={data}")
            rid = str((data.get("room") or {}).get("room_id") or "")
            expect(bool(rid), "room_id 为空")
            im["room"] = rid
            status, data = im_post("/im/room/members", {"room_id": rid}, im["tok1"])
            expect(status == 200 and data.get("ok") is True, f"members status={status} data={data}")
            status, data = im_post("/im/send", {
                "room_id": rid, "type": "text", "payload": {"text": "hello"},
            }, im["tok1"])
            expect(status == 200 and data.get("ok") is True, f"send status={status} data={data}")
            mid = int(data.get("id") or 0)
            expect(mid > 0, f"msg id={mid}")
            status, data = http_json(
                port,
                f"/im/messages?token={im['tok1']}&room_id={rid}&after_id=0&limit=50",
                "POST",
                b"{}",
            )
            expect(status == 200 and data.get("ok") is True, f"messages status={status} data={data}")
            expect(any(int(m.get("id") or 0) == mid for m in data.get("messages") or []), "消息未查到")
            status, data = im_post("/im/retract", {"room_id": rid, "msg_id": mid, "reason": "smoke"}, im["tok1"])
            expect(status == 200 and data.get("ok") is True, f"retract status={status} data={data}")

        def t_im_friend():
            status, data = im_post("/friend/request", {"friend_user_no": 2}, im["tok1"])
            expect(status == 200 and data.get("ok") is True, f"request status={status} data={data}")
            status, data = im_post("/friend/accept", {"friend_user_no": 1}, im["tok2"])
            expect(status == 200 and data.get("ok") is True, f"accept status={status} data={data}")
            status, data = im_post("/friend/list", {}, im["tok1"])
            expect(status == 200 and data.get("ok") is True, f"list status={status} data={data}")
            expect(any(int(f.get("user_no") or f.get("friend_user_no") or 0) == 2 for f in data.get("friends") or []), "好友列表缺少用户 2")
            status, data = im_post("/friend/remove", {"friend_user_no": 2}, im["tok1"])
            expect(status == 200 and data.get("ok") is True, f"remove status={status} data={data}")

        def t_admin_im_ops():
            for p in (
                "/admin/im/stats", "/admin/im/online", "/admin/im/rooms", "/admin/member/list",
                f"/admin/im/members?room_id={im['pub']}",
                f"/admin/im/room/stats?room_id={im['room']}",
                f"/admin/im/room/messages?room_id={im['room']}",
                "/admin/live/list",
            ):
                sep = "&" if "?" in p else "?"
                status, data = http_json(port, f"{p}{sep}token=smoke-token")
                expect(status == 200 and data.get("ok") is True, f"{p} status={status} data={data}")
            status, data = http_json(port, "/admin/im/isa_live/find?token=smoke-token&live_id=no-such-live")
            expect(status == 200 and data.get("ok") is True, f"isa_live/find status={status} data={data}")

            status, data = _admin_post("/admin/im/rooms/create", {
                "rooms": [{"room_id": "admin-smoke-room", "title": "管理端冒烟群", "kind": "group"}],
            })
            expect(status == 200 and data.get("ok") is True, f"rooms/create status={status} data={data}")
            status, data = _admin_post("/admin/im/rooms/update", {
                "room_id": "admin-smoke-room", "patch": {"title": "管理端冒烟群2", "status": "active"},
            })
            expect(status == 200 and data.get("ok") is True, f"rooms/update status={status} data={data}")

            status, data = _admin_post("/admin/im/room/add_member", {
                "room_id": "admin-smoke-room", "user_no": 1, "role": "owner",
            })
            expect(status == 200 and data.get("ok") is True, f"add_member status={status} data={data}")
            status, data = im_post("/im/send", {
                "room_id": "admin-smoke-room", "type": "text", "payload": {"text": "admin-smoke"},
            }, im["tok1"])
            expect(status == 200 and data.get("ok") is True, f"send status={status} data={data}")
            mid = int(data.get("id") or 0)
            status, data = _admin_post("/admin/im/room/delete_message", {
                "room_id": "admin-smoke-room", "msg_id": mid, "reason": "smoke",
            })
            expect(status == 200 and data.get("ok") is True, f"delete_message status={status} data={data}")

            status, data = im_post("/im/send", {
                "room_id": "admin-smoke-room", "type": "text", "payload": {"text": "admin-retract"},
            }, im["tok1"])
            mid2 = int(data.get("id") or 0)
            status, data = _admin_post("/admin/im/room/retract_message", {
                "room_id": "admin-smoke-room", "msg_id": mid2, "reason": "smoke",
            })
            expect(status == 200 and data.get("ok") is True, f"retract_message status={status} data={data}")

            status, data = _admin_post("/admin/im/room/delete_range", {
                "room_id": "admin-smoke-room", "start_at": "2000-01-01T00:00:00+00:00",
                "end_at": "2099-01-01T00:00:00+00:00", "types": ["text"], "reason": "smoke",
            })
            expect(status == 200 and data.get("ok") is True, f"delete_range status={status} data={data}")
            status, data = _admin_post("/admin/im/room/purge_text", {
                "room_id": "admin-smoke-room", "keywords": "admin", "dry_run": True,
            })
            expect(status == 200 and data.get("ok") is True, f"purge_text status={status} data={data}")
            status, data = _admin_post("/admin/im/room/clear_messages", {
                "room_id": "admin-smoke-room", "types": ["text"], "keep_last": 0, "reason": "smoke",
            })
            expect(status == 200 and data.get("ok") is True, f"clear_messages status={status} data={data}")
            status, data = _admin_post("/admin/im/room/prune", {
                "room_id": "admin-smoke-room", "inactive_days": 1, "keep_msg_days": 1, "dry_run": True,
            })
            expect(status == 200 and data.get("ok") is True, f"prune status={status} data={data}")
            status, data = _admin_post("/admin/im/isa_live/clear", {
                "room_id": "admin-smoke-room", "reason": "smoke",
            })
            expect(status == 200 and data.get("ok") is True, f"isa_live/clear status={status} data={data}")

            status, data = _admin_post("/admin/im/set_level", {"user_no": 2, "mode": "auto"})
            expect(status == 200 and data.get("ok") is True, f"set_level status={status} data={data}")
            status, data = _admin_post("/admin/member/update", {
                "user_no": 2, "patch": {"im": {"nickname": "管理端改名"}},
            })
            expect(status == 200 and data.get("ok") is True, f"member/update status={status} data={data}")
            status, data = _admin_post("/admin/im/revoke_tokens", {"user_no": 2})
            expect(status == 200 and data.get("ok") is True, f"revoke_tokens status={status} data={data}")
            status, data = _admin_post("/admin/live/stop", {"live_id": "no-such-live", "reason": "smoke"})
            expect(status == 200, f"live/stop status={status} data={data}")

            status, data = _admin_post("/admin/im/room/remove_member", {
                "room_id": "admin-smoke-room", "user_no": 1,
            })
            expect(status == 200 and data.get("ok") is True, f"remove_member status={status} data={data}")
            status, data = _admin_post("/admin/im/rooms/delete", {"room_id": "admin-smoke-room"})
            expect(status == 200 and data.get("ok") is True, f"rooms/delete status={status} data={data}")

        def _auth_headers(tok: str) -> dict:
            return {"Authorization": "Bearer " + tok}

        def t_auth_activate():
            acct["phone"] = "13900000001"
            acct["pwd"] = "Smoke1234"
            body = json.dumps({
                "phone": acct["phone"], "password": acct["pwd"],
                "code": acct["reg_codes"][0], "real_name": "测试老师",
                "device_id": "acct-d1",
            }).encode("utf-8")
            status, data = http_json(port, "/auth/activate", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"activate status={status} data={data}")
            acct["user_no"] = data.get("user_no")
            acct["tok0"] = data.get("token")
            expect(bool(acct["tok0"]), "激活未返回 token")
            # 欢迎弹窗用的序号 / 总人数：只统计教师账号（种子里的 admin 不计入）
            expect(int(data.get("user_ordinal") or 0) >= 1, f"user_ordinal={data.get('user_ordinal')}")
            expect(data.get("total_users") == data.get("user_ordinal"), f"total_users={data.get('total_users')}")
            # 一码一户：换手机号复用同一码必须失败
            body2 = json.dumps({
                "phone": "13900000002", "password": "Smoke1234",
                "code": acct["reg_codes"][0], "real_name": "复用码", "device_id": "acct-x",
            }).encode("utf-8")
            status, data = http_json(port, "/auth/activate", "POST", body2)
            expect(data.get("ok") is False and data.get("error") == "invalid_code", f"reuse status={status} data={data}")

        def t_auth_login_info():
            body = json.dumps({
                "account": acct["phone"], "password": acct["pwd"], "device_id": "acct-d2",
            }).encode("utf-8")
            status, data = http_json(port, "/auth/login", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"login status={status} data={data}")
            acct["tok1"] = data.get("token")
            expect(bool(acct["tok1"]), "登录未返回 token")
            status, data = http_json(port, "/auth/info", headers=_auth_headers(acct["tok1"]))
            expect(status == 200 and data.get("ok") is True, f"info status={status} data={data}")
            expect(data.get("phone") == acct["phone"], f"phone={data.get('phone')}")
            status, data = http_json(port, "/user/permissions", headers=_auth_headers(acct["tok1"]))
            expect(status == 200 and data.get("ok") is True, f"perms status={status} data={data}")
            expect("license" in data and "features" in data, f"perms={data}")
            # 多设备共存：换设备登录后，先前设备（手机）不应被踢下线
            body2 = json.dumps({
                "account": acct["phone"], "password": acct["pwd"], "device_id": "acct-d3",
            }).encode("utf-8")
            status, data2 = http_json(port, "/auth/login", "POST", body2)
            expect(data2.get("ok") is True, f"second login status={status} data={data2}")
            status, data = http_json(port, "/auth/info", headers=_auth_headers(acct["tok1"]))
            expect(status == 200 and data.get("ok") is True, f"first device was kicked out: {status} {data}")

        def t_auth_profile():
            status, data = http_json(port, "/auth/info", headers=_auth_headers(acct["tok1"]))
            expect(data.get("teaching") == [], f"initial teaching={data.get('teaching')}")
            body = json.dumps({"teaching": [
                {"grade": "九年级", "subject": "物理"},
                {"grade": "七年级", "subject": "数学"},
                {"grade": "八年级", "subject": "数学"},
            ]}).encode("utf-8")
            status, data = http_json(port, "/auth/profile", "POST", body, _auth_headers(acct["tok1"]))
            expect(status == 200 and data.get("ok") is True, f"profile status={status} data={data}")
            got = data.get("teaching") or []
            expect(len(got) == 3 and got[0].get("grade") == "七年级", f"teaching={got}")
            # 非法写法（初一）必须被拒绝，且不覆盖已有数据
            status, data = http_json(
                port, "/auth/profile", "POST",
                json.dumps({"teaching": [{"grade": "初一", "subject": "数学"}]}).encode("utf-8"),
                _auth_headers(acct["tok1"]),
            )
            expect(data.get("ok") is False and data.get("error") == "invalid_teaching", f"bad teaching={data}")
            status, data = http_json(port, "/auth/info", headers=_auth_headers(acct["tok1"]))
            expect(len(data.get("teaching") or []) == 3, f"persist={data.get('teaching')}")

        def t_admin_teaching_login_logs():
            uno = int(acct["user_no"])
            status, data = _admin_post("/admin/user/set_teaching", {
                "user_no": uno, "teaching": [{"grade": "高一", "subject": "物理"}],
            })
            expect(status == 200 and data.get("ok") is True, f"set_teaching status={status} data={data}")
            expect(data.get("teaching") == [{"grade": "高一", "subject": "物理"}], f"teaching={data.get('teaching')}")

            status, data = http_json(port, f"/admin/user/list?token=smoke-token&q={acct['phone']}")
            expect(status == 200 and data.get("ok") is True, f"user/list status={status}")
            row = next((u for u in data.get("items") or [] if int(u.get("user_no") or 0) == uno), None)
            expect(row is not None, f"找不到用户 {uno}")
            expect(row.get("teaching") == [{"grade": "高一", "subject": "物理"}], f"teaching={row.get('teaching')}")
            expect(str((row.get("last_login") or {}).get("event") or "") in ("activate", "login", "app_open"),
                   f"last_login={row.get('last_login')}")

            status, data = http_json(port, f"/admin/user/login_logs?token=smoke-token&user_no={uno}")
            expect(status == 200 and data.get("ok") is True, f"login_logs status={status} data={data}")
            events = {str(i.get("event") or "") for i in data.get("items") or []}
            expect("activate" in events and "login" in events, f"events={events}")

            status, data = _admin_post("/admin/user/set_teaching", {
                "user_no": uno, "teaching": [{"grade": "初一", "subject": "数学"}],
            })
            expect(data.get("ok") is False and data.get("error") == "invalid_teaching", f"bad teaching={data}")

            status, data = http_json(port, "/admin/login/list?token=smoke-token&q=13900000001")
            expect(status == 200 and data.get("ok") is True, f"login/list status={status} data={data}")
            expect(any(str(i.get("event") or "") == "login" for i in data.get("items") or []),
                   f"items={data.get('items')}")

        def t_auth_change_password():
            status, data = http_json(
                port, "/auth/change_password", "POST",
                json.dumps({"old_password": acct["pwd"], "new_password": "Smoke5678"}).encode("utf-8"),
                _auth_headers(acct["tok1"]),
            )
            expect(status == 200 and data.get("ok") is True, f"change status={status} data={data}")
            # 其它会话应被注销（激活时拿到的 token0）
            status, data = http_json(port, "/auth/info", headers=_auth_headers(acct["tok0"]))
            expect(data.get("ok") is False and data.get("error") == "invalid_token", f"old session={data}")
            # 旧密码失败
            status, data = http_json(port, "/auth/login", "POST", json.dumps({
                "account": acct["phone"], "password": acct["pwd"],
            }).encode("utf-8"))
            expect(data.get("error") == "invalid_credentials", f"old pwd login={data}")
            # 新密码成功
            status, data = http_json(port, "/auth/login", "POST", json.dumps({
                "account": acct["phone"], "password": "Smoke5678",
            }).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"new pwd login status={status} data={data}")
            acct["pwd"] = "Smoke5678"
            acct["tok2"] = data.get("token")

        def t_auth_login_lock():
            target = "13800000002"  # 种子用户 2 的手机号
            body = json.dumps({"account": target, "password": "WrongPass99"}).encode("utf-8")
            for _ in range(5):
                status, data = http_json(port, "/auth/login", "POST", body)
                expect(data.get("error") == "invalid_credentials", f"attempt data={data}")
            status, data = http_json(port, "/auth/login", "POST", body)
            expect(data.get("error") == "login_locked", f"lock data={data}")

        def t_auth_reset_by_code():
            status, data = http_json(
                port, "/admin/user/reset_code?token=smoke-token", "POST",
                json.dumps({"user_no": acct["user_no"]}).encode("utf-8"),
            )
            expect(status == 200 and data.get("ok") is True, f"reset_code status={status} data={data}")
            code = str(data.get("code") or "")
            expect(bool(code), "重置码为空")
            status, data = http_json(port, "/auth/reset_by_code", "POST", json.dumps({
                "phone": acct["phone"], "code": code, "new_password": "Smoke9012",
            }).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"reset status={status} data={data}")
            # 重置后全部会话失效
            status, data = http_json(port, "/auth/info", headers=_auth_headers(acct["tok2"]))
            expect(data.get("ok") is False and data.get("error") == "invalid_token", f"session={data}")
            # 新密码可登录
            status, data = http_json(port, "/auth/login", "POST", json.dumps({
                "account": acct["phone"], "password": "Smoke9012",
            }).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"login status={status} data={data}")
            acct["pwd"] = "Smoke9012"
            acct["tok3"] = data.get("token")

        def t_auth_license_renew():
            status, data = http_json(
                port, "/admin/code/generate?token=smoke-token", "POST",
                json.dumps({"org_code": "ORG1", "code_type": "RENEWAL", "duration_days": 10, "count": 1}).encode("utf-8"),
            )
            expect(status == 200 and data.get("ok") is True, f"generate status={status} data={data}")
            code = str((data.get("codes") or [""])[0])
            status, data = http_json(
                port, "/license/renew", "POST",
                json.dumps({"code": code}).encode("utf-8"),
                _auth_headers(acct["tok3"]),
            )
            expect(status == 200 and data.get("ok") is True, f"renew status={status} data={data}")
            expect(isinstance(data.get("license"), dict), f"license={data.get('license')}")
            # 同码复用必须失败
            status, data = http_json(
                port, "/license/renew", "POST",
                json.dumps({"code": code}).encode("utf-8"),
                _auth_headers(acct["tok3"]),
            )
            expect(data.get("ok") is False and data.get("error") == "invalid_code", f"reuse={data}")

        def t_auth_devices():
            # 手机端（novaapp-*）能看到电脑端（nova-*）并让其下线，自己的会话不受影响
            status, data = http_json(port, "/auth/login", "POST", json.dumps({
                "account": acct["phone"], "password": acct["pwd"], "device_id": "novaapp-smoke",
            }).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"phone login={data}")
            phone_tok = str(data.get("token") or "")
            status, data = http_json(port, "/auth/login", "POST", json.dumps({
                "account": acct["phone"], "password": acct["pwd"], "device_id": "nova-SMOKEPC",
            }).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"pc login={data}")
            pc_tok = str(data.get("token") or "")
            status, data = http_json(port, "/auth/devices", headers=_auth_headers(phone_tok))
            expect(status == 200 and data.get("ok") is True, f"devices status={status} data={data}")
            ids = [str(d.get("device_id")) for d in data.get("devices") or []]
            expect("nova-SMOKEPC" in ids and "novaapp-smoke" in ids, f"ids={ids}")
            pc = [d for d in data.get("devices") or [] if d.get("device_id") == "nova-SMOKEPC"][0]
            expect(pc.get("kind") == "pc" and pc.get("name") == "SMOKEPC", f"pc={pc}")
            # 标记：个人电脑 / 公共电脑，重新拉取后仍在
            status, data = http_json(
                port, "/auth/devices/label", "POST",
                json.dumps({"device_id": "nova-SMOKEPC", "label": "public"}).encode("utf-8"),
                _auth_headers(phone_tok),
            )
            expect(status == 200 and data.get("ok") is True, f"label={data}")
            status, data = http_json(port, "/auth/devices", headers=_auth_headers(phone_tok))
            pc = [d for d in data.get("devices") or [] if d.get("device_id") == "nova-SMOKEPC"][0]
            expect(pc.get("label") == "public", f"pc label={pc}")
            status, data = http_json(
                port, "/auth/devices/label", "POST",
                json.dumps({"device_id": "nova-SMOKEPC", "label": "bogus"}).encode("utf-8"),
                _auth_headers(phone_tok),
            )
            expect(data.get("ok") is False and data.get("error") == "invalid_label", f"bad label={data}")
            status, data = http_json(
                port, "/auth/devices/revoke", "POST",
                json.dumps({"device_id": "nova-SMOKEPC"}).encode("utf-8"),
                _auth_headers(phone_tok),
            )
            expect(status == 200 and data.get("ok") is True, f"revoke={data}")
            status, data = http_json(port, "/auth/info", headers=_auth_headers(pc_tok))
            expect(data.get("ok") is False and data.get("error") == "invalid_token", f"pc={data}")
            status, data = http_json(port, "/auth/info", headers=_auth_headers(phone_tok))
            expect(data.get("ok") is True, f"phone={data}")

        def t_bridge():
            # 手机跨网兜底：电脑登记 → 手机发文字/按键 → 电脑取走并回执；同网时 /bridge/go 直跳局域网
            class _NoRedirect(urllib.request.HTTPRedirectHandler):
                def redirect_request(self, req, fp, code, msg, headers, newurl):
                    return None

            opener = urllib.request.build_opener(_NoRedirect)
            body = json.dumps({
                "device_id": "nova-SMOKEPC", "name": "SMOKEPC", "account": "甲老师",
                "lan": "http://192.168.1.9:8787/hub?t=abc",
            }).encode("utf-8")
            status, data = http_json(port, "/bridge/open", "POST", body, _auth_headers(acct["tok3"]))
            expect(status == 200 and data.get("ok") is True, f"open={data}")
            key = str(data.get("key") or "")
            expect(len(key) >= 16, f"key={key}")
            status, data = http_json(port, "/bridge/open", "POST", body, _auth_headers(acct["tok3"]))
            expect(data.get("key") == key, f"reuse={data}")

            status, data = http_json(
                port, f"/bridge/poll?k={key}&relay=&remote=0", headers=_auth_headers(acct["tok3"]))
            expect(status == 200 and data.get("items") == [], f"poll={data}")

            status, data = http_json(port, f"/bridge/{key}/state")
            expect(data.get("ok") is True and data.get("online") is True, f"state={data}")
            expect(data.get("same_net") is True and data.get("lan") == "http://192.168.1.9:8787/hub?t=abc",
                   f"state={data}")

            # 文字：手机入队 → 电脑取走 → 回执进 state
            status, data = http_json(
                port, "/bridge/send", "POST", json.dumps({"k": key, "text": "你好"}).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"send={data}")
            mid = str(data.get("id") or "")
            status, data = http_json(
                port, f"/bridge/poll?k={key}&relay=&remote=0", headers=_auth_headers(acct["tok3"]))
            items = data.get("items") or []
            expect(len(items) == 1 and items[0].get("kind") == "text" and items[0].get("text") == "你好",
                   f"items={items}")
            status, data = http_json(
                port, "/bridge/report", "POST",
                json.dumps({"key": key, "id": mid, "ok": True, "msg": "网页输入框"}).encode("utf-8"),
                _auth_headers(acct["tok3"]),
            )
            expect(data.get("ok") is True, f"report={data}")
            status, data = http_json(port, f"/bridge/{key}/state")
            expect(any(r.get("id") == mid and r.get("ok") is True for r in (data.get("results") or [])),
                   f"results={data.get('results')}")

            # 遥控：没有播放器时拒绝；电脑上报 remote=1 后可投递
            status, data = http_json(
                port, "/bridge/key", "POST", json.dumps({"k": key, "c": "next"}).encode("utf-8"))
            expect(data.get("error") == "remote_inactive", f"inactive={data}")
            status, data = http_json(
                port, f"/bridge/poll?k={key}&relay=&remote=1", headers=_auth_headers(acct["tok3"]))
            expect(status == 200, f"poll remote={data}")
            status, data = http_json(
                port, "/bridge/key", "POST", json.dumps({"k": key, "c": "next"}).encode("utf-8"))
            expect(data.get("ok") is True, f"key={data}")
            status, data = http_json(
                port, f"/bridge/poll?k={key}&relay=&remote=1", headers=_auth_headers(acct["tok3"]))
            items = data.get("items") or []
            expect(len(items) == 1 and items[0].get("kind") == "key" and items[0].get("c") == "next",
                   f"key items={items}")

            # 新增的播放/暂停命令也要被接受
            status, data = http_json(
                port, "/bridge/key", "POST", json.dumps({"k": key, "c": "playpause"}).encode("utf-8"))
            expect(data.get("ok") is True, f"playpause={data}")
            status, data = http_json(
                port, f"/bridge/poll?k={key}&relay=&remote=1", headers=_auth_headers(acct["tok3"]))
            items = data.get("items") or []
            expect(len(items) == 1 and items[0].get("c") == "playpause", f"playpause items={items}")

            # 同一出口 IP：/bridge/go 直接 302 到局域网入口
            loc = ""
            try:
                resp = opener.open(f"http://127.0.0.1:{port}/bridge/go?k={key}", timeout=5)
                loc = str(resp.headers.get("Location") or "")
                resp.close()
            except urllib.error.HTTPError as exc:
                loc = str(exc.headers.get("Location") or "")
            expect(loc == "http://192.168.1.9:8787/hub?t=abc", f"go={loc}")

            # 拍照通道：带 ch 时一律进云端拍照页（同网也不跳局域网）
            loc = ""
            try:
                resp = opener.open(f"http://127.0.0.1:{port}/bridge/go?k={key}&ch=board", timeout=5)
                loc = str(resp.headers.get("Location") or "")
                resp.close()
            except urllib.error.HTTPError as exc:
                loc = str(exc.headers.get("Location") or "")
            expect(loc == f"/m/shot/?k={key}&ch=board", f"go ch={loc}")

            # 电脑报上局域网拍照页后：同一个 Wi-Fi 直接跳局域网（不过公网）
            lan_photo = "http://192.168.1.9:8787/classroom?t=abc"
            http_json(port, f"/bridge/poll?k={key}&relay=&remote=1&photo_lan="
                      + urllib.parse.quote(lan_photo, safe=""), headers=_auth_headers(acct["tok3"]))
            loc = ""
            try:
                resp = opener.open(f"http://127.0.0.1:{port}/bridge/go?k={key}&ch=board", timeout=5)
                loc = str(resp.headers.get("Location") or "")
                resp.close()
            except urllib.error.HTTPError as exc:
                loc = str(exc.headers.get("Location") or "")
            expect(loc == lan_photo, f"go ch lan={loc}")
            # 清掉局域网拍照页，后面仍按云端路径断言
            http_json(port, f"/bridge/poll?k={key}&relay=&remote=1", headers=_auth_headers(acct["tok3"]))

            # 手机跨网上传一张照片 → 电脑轮询取走（带 ch 与 base64）
            photo = base64.b64encode(b"\xff\xd8\xff\xe0fakejpeg").decode()
            status, data = http_json(
                port, "/bridge/photo", "POST",
                json.dumps({"k": key, "ch": "board",
                            "data_b64": "data:image/jpeg;base64," + photo}).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"photo={data}")
            status, data = http_json(
                port, f"/bridge/poll?k={key}&relay=&remote=1", headers=_auth_headers(acct["tok3"]))
            items = data.get("items") or []
            expect(len(items) == 1 and items[0].get("kind") == "photo"
                   and items[0].get("ch") == "board" and items[0].get("data_b64") == photo,
                   f"photo items={items}")

            # 照片单独限量 6 张：连传 7 张，两次轮询共取到 6 张（最旧的一张被挤掉）
            for i in range(7):
                http_json(port, "/bridge/photo", "POST",
                          json.dumps({"k": key, "ch": "board",
                                      "data_b64": base64.b64encode(bytes([i]) * 8).decode()}).encode("utf-8"))
            got = []
            for _ in range(6):
                status, data = http_json(
                    port, f"/bridge/poll?k={key}&relay=&remote=1", headers=_auth_headers(acct["tok3"]))
                got.extend(x for x in (data.get("items") or []) if x.get("kind") == "photo")
            expect(len(got) == 6, f"photo cap={len(got)}")

            status, data = http_json(
                port, "/bridge/photo", "POST",
                json.dumps({"k": "x" * 24, "data_b64": photo}).encode("utf-8"))
            expect(status == 404 and data.get("error") == "bridge_not_found", f"bad photo key={data}")

            status, data = http_json(
                port, "/bridge/send", "POST", json.dumps({"k": "x" * 24, "text": "hi"}).encode("utf-8"))
            expect(status == 404 and data.get("error") == "bridge_not_found", f"bad key={data}")

        def t_auth_logout():
            status, data = http_json(
                port, "/auth/logout", "POST", b"{}", _auth_headers(acct["tok3"]),
            )
            expect(status == 200 and data.get("ok") is True, f"logout status={status} data={data}")
            status, data = http_json(port, "/auth/info", headers=_auth_headers(acct["tok3"]))
            expect(data.get("ok") is False and data.get("error") == "invalid_token", f"after logout={data}")

        def t_admin_auth_password():
            # admin.py 直接调用 features.auth 的函数（不走账号 handler）
            status, data = http_json(
                port, "/admin/auth/change_password", "POST",
                json.dumps({"old_password": "AdminPass123", "new_password": "AdminPass456"}).encode("utf-8"),
                _auth_headers("tok-3"),
            )
            expect(status == 200 and data.get("ok") is True, f"change status={status} data={data}")
            status, data = http_json(port, "/admin/auth/info", headers=_auth_headers("tok-3"))
            expect(status == 200 and data.get("ok") is True, f"info status={status} data={data}")
            status, data = http_json(port, "/admin/auth/logout", "POST", b"{}", _auth_headers("tok-3"))
            expect(status == 200 and data.get("ok") is True, f"logout status={status} data={data}")
            status, data = http_json(port, "/admin/auth/info", headers=_auth_headers("tok-3"))
            expect(data.get("ok") is False, f"after logout={data}")

        def t_auth_info_no_token():
            status, data = http_json(port, "/auth/info")
            expect(status == 200, f"status={status}")
            expect(data.get("ok") is False, "无 token 不应返回 ok=true")

        relay: dict = {}

        def _relay_multipart(fields: dict, data: bytes, filename: str = "p.jpg"):
            b = "----novasmoke"
            parts = []
            for k, v in fields.items():
                parts.append(
                    f"--{b}\r\nContent-Disposition: form-data; name=\"{k}\"\r\n\r\n{v}\r\n".encode("utf-8")
                )
            parts.append(
                f"--{b}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{filename}\"\r\n"
                "Content-Type: image/jpeg\r\n\r\n".encode("utf-8") + data + b"\r\n"
            )
            parts.append(f"--{b}--\r\n".encode("utf-8"))
            return b"".join(parts), f"multipart/form-data; boundary={b}"

        def _relay_text_multipart(text: str):
            b = "----novasmoke"
            body = (
                f"--{b}\r\nContent-Disposition: form-data; name=\"text\"\r\n\r\n{text}\r\n"
                f"--{b}--\r\n"
            ).encode("utf-8")
            return body, f"multipart/form-data; boundary={b}"

        def t_exam_relay_open_requires_token():
            status, data = http_json(port, "/relay/open", "POST",
                                     json.dumps({"snapshot": {}}).encode("utf-8"))
            expect(status == 403, f"status={status} data={data}")

        def t_exam_relay_roundtrip():
            snap = {
                "name": "单元测", "pages": 2, "labels": ["第1页", "第2页"],
                "classes": [{"id": "c1", "name": "2605", "students": [{"no": "1", "name": "张三"}]}],
            }
            lan = "http://192.168.1.9:8787/t/abc"
            status, data = http_json(port, "/relay/open?token=tok-1", "POST",
                                     json.dumps({"snapshot": snap, "lan": lan}).encode("utf-8"),
                                     headers={"Content-Type": "application/json"})
            expect(status == 200 and data.get("ok") is True, f"open status={status} data={data}")
            key = str(data.get("key") or "")
            expect(len(key) >= 16, f"key={key}")
            relay["key"] = key
            link = str(data.get("link") or "")
            expect(link.startswith("/s/") and len(link) > 4, f"缺少一张码：{data}")

            # 同一出口 IP → 返回跳转页（含局域网地址），不落云端中继页
            status, page0 = http_raw(port, link)
            expect(status == 200 and lan.encode() in page0 and b"\xe5\xa4\x96\xe7\xbd\x91\xe4\xbc\xa0\xe8\xbe\x93" in page0,
                   f"同网分流异常：{status}")

            # 不同 IP → 302 到中继页
            status, page1 = http_raw(port, link, headers={"X-Forwarded-For": "8.8.8.8"})
            expect(status == 200 and "外网中继".encode("utf-8") in page1, f"跨网未跳到中继页：{status}")

            status, _ = http_raw(port, "/s/nosuchcode")
            expect(status == 404, f"无效码应 404，实际 {status}")

            # 非私网地址不允许作为跳转目标
            status, data2 = http_json(port, "/relay/open?token=tok-1", "POST",
                                      json.dumps({"snapshot": snap, "lan": "https://evil.example/"}).encode("utf-8"),
                                      headers={"Content-Type": "application/json"})
            expect(status == 200 and not data2.get("link"), f"非法 lan 不应生成一张码：{data2}")

            status, st = http_json(port, f"/relay/{key}/state")
            expect(status == 200 and st.get("ok") is True, f"state status={status} data={st}")
            expect((st.get("snapshot") or {}).get("name") == "单元测", "快照未保存")

            status, page = http_raw(port, f"/api/r/{key}")
            expect(status == 200 and b"__KEY__" not in page and key.encode() in page, "中继页未正确渲染")
            os.environ["YUN_ICP"] = "京ICP备00000000号-1"
            status, page2 = http_raw(port, f"/api/r/{key}")
            expect(status == 200 and "京ICP备00000000号-1".encode("utf-8") in page2, "备案号未注入页脚")
            os.environ.pop("YUN_ICP", None)
            status, _ = http_raw(port, "/api/r/not-a-valid-key")
            expect(status == 404, f"无效 key 应 404，实际 {status}")

            body, ct = _relay_multipart({
                "student_no": "1", "student_name": "张三", "class_id": "c1",
                "class_name": "2605", "page_no": "1", "client_id": "c-1",
            }, b"\xff\xd8smoke-jpeg")
            status, data = http_json(port, f"/relay/{key}/ingest", "POST", body,
                                     headers={"Content-Type": ct})
            expect(status == 200 and bool(data.get("id")), f"ingest status={status} data={data}")

            # 限流：每 key 每分钟上限可配（默认 60），冒烟里临时压到 1 验证 429
            os.environ["YUN_RELAY_RATE"] = "1"
            status, data = http_json(port, f"/relay/{key}/ingest", "POST", body,
                                     headers={"Content-Type": ct})
            expect(status == 429 and data.get("error") == "too_fast", f"限流 status={status} data={data}")
            os.environ.pop("YUN_RELAY_RATE", None)

            status, got = http_json(port, f"/relay/{key}/pull?token=tok-1")
            expect(status == 200 and len(got.get("items") or []) == 1, f"pull={got}")
            item = got["items"][0]
            expect(item.get("student_no") == "1" and item.get("page_no") == 1, f"item={item}")
            expect(base64.b64decode(item.get("data_b64") or "") == b"\xff\xd8smoke-jpeg", "图片字节不一致")

            status, data = http_json(port, f"/relay/{key}/ack?token=tok-1", "POST",
                                     json.dumps({"results": [{"id": item["id"], "seq": 7}]}).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"ack={data}")
            status, st2 = http_json(port, f"/relay/{key}/state")
            rec = (st2.get("items") or {}).get(item["id"]) or {}
            expect(rec.get("accepted") is True and rec.get("seq") == 7, f"state={st2}")
            status, got2 = http_json(port, f"/relay/{key}/pull?token=tok-1")
            expect(len(got2.get("items") or []) == 0, "确认后不应再被拉取")

            status, data = http_json(port, f"/relay/{key}/close?token=tok-1", "POST", b"{}")
            expect(status == 200 and data.get("ok") is True, f"close={data}")
            status, data = http_json(port, f"/relay/{key}/state")
            expect(status == 404, f"关闭后 status={status}")

        def t_lesson_relay_roundtrip():
            lan = "http://192.168.1.9:8787/lesson?t=abc123"
            status, data = http_json(port, "/relay/open?token=tok-1", "POST",
                                     json.dumps({"snapshot": {"kind": "lesson"}, "lan": lan}).encode("utf-8"),
                                     headers={"Content-Type": "application/json"})
            expect(status == 200 and data.get("ok") is True, f"open status={status} data={data}")
            key = str(data.get("key") or "")
            link = str(data.get("link") or "")
            expect(len(key) >= 16 and link.startswith("/s/"), f"open={data}")

            # 同网：跳转页仍指向局域网拍题页
            status, page0 = http_raw(port, link)
            expect(status == 200 and lan.encode() in page0, f"同网分流异常：{status}")

            # 跨网：落到拍题专用页，而不是小考页
            status, page1 = http_raw(port, link, headers={"X-Forwarded-For": "8.8.8.8"})
            expect(status == 200 and "Nova 拍题".encode("utf-8") in page1
                   and "正在上传到云端".encode("utf-8") in page1, f"跨网未到拍题页：{status}")
            status, page2 = http_raw(port, f"/api/r/{key}")
            expect(status == 200 and key.encode() in page2 and b"__KEY__" not in page2, "拍题页未注入 key")

            body, ct = _relay_multipart({}, b"\xff\xd8smoke-lesson", "question.jpg")
            status, data = http_json(port, f"/relay/{key}/ingest", "POST", body,
                                     headers={"Content-Type": ct})
            expect(status == 200 and bool(data.get("id")), f"ingest status={status} data={data}")
            iid = str(data.get("id"))

            status, got = http_json(port, f"/relay/{key}/pull?token=tok-1")
            expect(status == 200 and len(got.get("items") or []) == 1, f"pull={got}")
            item = got["items"][0]
            expect(base64.b64decode(item.get("data_b64") or "") == b"\xff\xd8smoke-lesson", "拍题图片字节不一致")

            status, data = http_json(port, f"/relay/{key}/ack?token=tok-1", "POST",
                                     json.dumps({"results": [{"id": iid, "seq": 3}]}).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"ack={data}")
            status, st = http_json(port, f"/relay/{key}/state")
            rec = (st.get("items") or {}).get(iid) or {}
            expect(rec.get("accepted") is True and rec.get("seq") == 3, f"state={st}")

            status, data = http_json(port, f"/relay/{key}/close?token=tok-1", "POST", b"{}")
            expect(status == 200 and data.get("ok") is True, f"close={data}")

        def t_agent_photo_relay_roundtrip():
            lan = "http://192.168.1.9:8787/agentphoto?t=abc123"
            status, data = http_json(port, "/relay/open?token=tok-1", "POST",
                                     json.dumps({"snapshot": {"kind": "agentphoto"}, "lan": lan}).encode("utf-8"),
                                     headers={"Content-Type": "application/json"})
            expect(status == 200 and data.get("ok") is True, f"open status={status} data={data}")
            key = str(data.get("key") or "")
            status, page = http_raw(port, f"/api/r/{key}")
            expect(status == 200 and "Nova 助手拍照".encode("utf-8") in page
                   and "手机打字 → 电脑输入框".encode("utf-8") in page,
                   f"助手拍照外网页缺少手机打字卡片：{status}")
            body, ct = _relay_text_multipart("老师好，请把这道题改成变式题")
            status, data = http_json(port, f"/relay/{key}/ingest", "POST", body,
                                     headers={"Content-Type": ct})
            expect(status == 200 and bool(data.get("id")), f"text ingest status={status} data={data}")
            iid = str(data.get("id"))
            status, got = http_json(port, f"/relay/{key}/pull?token=tok-1")
            items = got.get("items") or []
            expect(status == 200 and len(items) == 1 and items[0].get("kind") == "text", f"pull={got}")
            expect(base64.b64decode(items[0].get("data_b64") or "").decode("utf-8") == "老师好，请把这道题改成变式题",
                   "手机文字内容不一致")
            status, data = http_json(port, f"/relay/{key}/ack?token=tok-1", "POST",
                                     json.dumps({"results": [{"id": iid, "seq": 1}]}).encode("utf-8"))
            expect(status == 200 and data.get("ok") is True, f"ack={data}")
            status, st = http_json(port, f"/relay/{key}/state")
            rec = (st.get("items") or {}).get(iid) or {}
            expect(rec.get("accepted") is True and rec.get("kind") == "text", f"state={st}")
            http_json(port, f"/relay/{key}/close?token=tok-1", "POST", b"{}")

        def t_client_log():
            body = json.dumps({"event": "tap_login", "key": 1, "p": 11, "w": 8}).encode("utf-8")
            status, data = http_json(port, "/client/log", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")
            body = json.dumps({"event": "not_a_real_event"}).encode("utf-8")
            status, data = http_json(port, "/client/log", "POST", body)
            expect(status == 200 and data.get("ok") is True, f"status={status} data={data}")

        check("GET /health", t_health)
        check("POST /client/log", t_client_log)
        check("GET /version", t_version)
        check("GET /nova/update (no release)", t_update_no_release)
        check("POST /admin/nova/update/set_latest (no token)", t_update_set_no_token)
        check("POST /admin/nova/update/set_latest (token)", t_update_set_with_token)
        check("GET /nova/update (after set)", t_update_after_set)
        check("GET /update/file/blobs（gzip 增量）", t_update_blob_gzip)
        check("GET /update/file/NovaSetup（不压安装包）", t_update_setup_not_gzip)
        check("GET /nova/changelog", t_changelog)
        check("GET /auth/info (no token)", t_auth_info_no_token)
        check("GET /nova/exam/share/list (no token)", t_share_no_token)
        check("POST /nova/exam/share/create", t_share_create)
        check("POST /nova/exam/share/create (same again)", t_share_create_same_again)
        check("POST /nova/exam/share/update (not owner)", t_share_update_not_owner)
        check("GET /nova/exam/share/get + join", t_share_get_and_join)
        check("GET /nova/exam/share/list (contains)", t_share_list_contains)
        check("POST /nova/exam/share/revoke (not owner)", t_share_revoke_not_owner)
        check("POST /nova/exam/share/revoke (owner)", t_share_revoke_owner)
        check("POST /nova/observations（上传 + 幂等）", t_observations_upload)
        check("GET /nova/observations/summary（周月汇总）", t_observations_summary)
        check("GET /nova/roster/classes (no token)", t_roster_no_token)
        check("GET /nova/roster/classes (empty)", t_roster_empty)
        check("POST /nova/roster/classes", t_roster_put)
        check("POST /nova/roster/classes (again)", t_roster_put_again)
        check("GET /nova/roster/classes (after put)", t_roster_get_after_put)
        check("GET /nova/roster/class（校级名册读）", t_roster_class_get)
        check("GET /admin/roster/list（名册差异只读视图）", t_admin_roster_list)
        check("POST /nova/roster/class/save（班主任写 + 版本冲突 + 学号唯一）", t_roster_head_save)
        check("POST /admin/roster/class/save（管理台编辑名单 + 冲突）", t_admin_roster_save)
        check("POST /nova/scores/upload", t_scores_upload)
        check("GET /nova/scores/list", t_scores_list)
        check("POST /nova/scores/bindcode", t_scores_bindcode)
        check("POST /nova/scores/bindcodes（批量复用）", t_scores_bindcodes)
        check("POST /nova/scores/bindcodes（只有班主任能批量发）", t_bindcodes_head_only)
        check("GET /nova/roster/mine（班主任我的班级）", t_roster_mine)
        check("POST /nova/roster/mine/codes（一键发全班家长码）", t_roster_mine_codes)
        check("GET /nova/scores/bindings", t_scores_bindings)
        check("POST /nova/scores/upload（名册外的学生只存成绩）", t_scores_upload_not_in_roster)
        check("POST /nova/scores/upload（同一次考试两个班归并成一场）", t_scores_merge_same_exam)
        check("POST /parent/register", t_parent_register)
        check("GET /admin/parent/list（家长学校归属）", t_admin_parent_list)
        check("GET /parent/me", t_parent_me)
        check("GET /parent/report", t_parent_report)
        check("POST /parent/bind", t_parent_bind)
        check("POST/GET /nova/files/parent_share + /parent/courseware（课件分享给家长）", t_parent_courseware)
        check("POST/GET /nova/files/share + /nova/files/shared（共享到备课组随修改同步）", t_shared_sync)
        check("GET /parent/family + POST /parent/invite|remove（每生 3 个账号）", t_parent_family_invite)
        check("GET /nova/scores/exam_detail（班级/逐题/建议）", t_scores_exam_detail)
        check("GET /nova/scores/history（历次对比）", t_scores_history)
        check("GET /nova/scores/scope（学校/职务/任教/班级）", t_scores_scope)
        check("GET /nova/scores/overview（年级/科目/班级/老师汇总）", t_scores_overview)
        check("GET/POST /nova/org/roles（成绩职务）", t_org_roles)
        check("GET/POST /nova/org/class_teachers（班级任课/班主任）", t_class_teachers)
        check("POST/GET /nova/files/*（云端资料：上下载/列表/越权）", t_files)
        check("POST/GET /nova/board/images/*（板书云端题图只留 100 张，可批量删除）", t_board_images)
        check("POST/GET /nova/board/questions/*（板书云端习题只留 30 道，可批量删除）", t_board_questions)
        check("POST/GET /nova/exam/archive/*（批改图存档 + 家长取图）", t_exam_archive)
        check("GET/POST /cloud/backup", t_cloud_backup)
        check("GET/POST /nova/llm/profile（加密存储 + 明文不落库）", t_llm_profile)
        check("POST /relay/open (no token)", t_exam_relay_open_requires_token)
        check("POST /relay/*（注册→上传→拉取→确认→关闭）", t_exam_relay_roundtrip)
        check("POST /relay/*（拍题：跨网专用页 + 上传/拉取/确认）", t_lesson_relay_roundtrip)
        check("POST /relay/*（助手拍照：外网页含手机打字 + 文本条目）", t_agent_photo_relay_roundtrip)
        check("POST /auth/qr/create + poll pending", t_qr_create_poll)
        check("POST /auth/qr/confirm + poll confirmed", t_qr_confirm_and_poll)
        check("GET /recordings/list (no token)", t_rec_no_token)
        check("POST /recordings/mkdir + upload_chunk", t_rec_mkdir_upload)
        check("GET /recordings/list + Range + delete", t_rec_list_range_delete)
        check("POST /marking/chat/completions (unconfigured)", t_marking_relay_unconfigured)
        check("GET /admin/* (no token)", t_admin_no_token)
        check("GET /admin/* (read-only)", t_admin_readonly)
        check("POST /admin/* (write)", t_admin_write)
        check("POST /admin/org|feature|user (write)", t_admin_org_feature_user)
        check("POST /install/* + /admin/install/*", t_admin_installs)
        check("POST /auth/activate + 一码一户", t_auth_activate)
        check("POST /auth/login + GET /auth/info + /user/permissions", t_auth_login_info)
        check("POST /auth/profile + GET /auth/info 任教信息", t_auth_profile)
        check("管理端任教维护 + 登录记录", t_admin_teaching_login_logs)
        check("POST /auth/change_password + 注销其它会话", t_auth_change_password)
        check("POST /auth/login 失败锁定", t_auth_login_lock)
        check("POST /auth/reset_by_code", t_auth_reset_by_code)
        check("POST /license/renew + 同码复用失败", t_auth_license_renew)
        check("GET /auth/devices + POST /auth/devices/revoke", t_auth_devices)
        check("POST /bridge/* 跨网兜底（登记/取命令/回执/同网分流）", t_bridge)
        check("POST /auth/logout", t_auth_logout)
        check("POST /admin/auth/change_password + logout（跨模块调用）", t_admin_auth_password)
        check("POST /im/* handshake", t_im_handshake)
        check("GET/POST /im/* rooms + profile", t_im_rooms_profile)
        check("POST /im/* room create + send + messages + retract", t_im_room_message)
        check("POST /friend/* request + accept + list + remove", t_im_friend)
        check("GET/POST /admin/im/* + /admin/member/*", t_admin_im_ops)
        # 放在最后：这场重传会改动学生身份映射，别影响前面按「张三」跑的绑定/名额用例
        check("POST /nova/scores/upload（关掉答案开关后云端清空参考答案）", t_parent_answers_off)
    finally:
        srv.shutdown()
        srv.server_close()

    print()
    if failures:
        print(f"冒烟失败 {len(failures)} 项：")
        for item in failures:
            print(f"  - {item}")
        return 1
    print("冒烟全部通过。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
