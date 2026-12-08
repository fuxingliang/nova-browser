# -*- coding: utf-8 -*-
"""Nova 小考线 · 班级名册云端同步。

Phase 5 从 install_server.py 迁出：
- GET  /nova/roster/classes   取回本账号名册（手机端只读 / 换机恢复）
- POST /nova/roster/classes   整体覆盖上传（白名单字段，版本号 +1）

只保留 班级(id/name/term) 与 学生(no/name)，分数/答案/评分标准等一律丢弃。
"""

from __future__ import annotations

import json
import sqlite3
import traceback
from datetime import datetime, timezone

from core.auth import _campus_guard
from core.common import _audit_append, now_iso
from core.routes import route
from core.runtime import host

NOVA_ROSTER_MAX_BYTES = 4 * 1024 * 1024      # 单个账号名册上限 4MB（几百个班也远远够）
NOVA_ROSTER_MAX_CLASSES = 300                # 班级数上限
NOVA_ROSTER_MAX_STUDENTS_PER_CLASS = 3000    # 每班人数上限


def _ensure_tables(conn) -> None:
    host("ensure_tables")(conn)


def _nova_roster_clean(payload: object) -> dict | None:
    """把客户端提交的班级库**归一化**成白名单结构，超限/格式不对返回 None。

    只保留 班级(id/name/term) 与 学生(no/name)。**其它字段一律丢弃**——
    云端因此永远拿不到成绩、答案、评分标准这类隐私数据（详见模块头注释）。
    """
    if not isinstance(payload, dict):
        return None
    raw = payload.get("classes")
    if not isinstance(raw, list):
        return None
    if len(raw) > NOVA_ROSTER_MAX_CLASSES:
        return None
    out = []
    for c in raw:
        if not isinstance(c, dict):
            continue
        cid = str(c.get("id") or "").strip()[:40]
        name = str(c.get("name") or "").strip()[:60]
        term = str(c.get("term") or "").strip()[:40]
        if not cid and not name:
            continue
        raw_students = c.get("students")
        if raw_students is None:
            raw_students = []
        if not isinstance(raw_students, list) or len(raw_students) > NOVA_ROSTER_MAX_STUDENTS_PER_CLASS:
            return None
        students = []
        for s in raw_students:
            if not isinstance(s, dict):
                continue
            no = str(s.get("no") or "").strip()[:32]
            nm = str(s.get("name") or "").strip()[:40]
            if not no and not nm:
                continue
            students.append({"no": no, "name": nm})
        out.append({"id": cid, "name": name, "term": term, "students": students})
    return {"classes": out}


def nova_roster_get(db_path: str, token: object) -> dict:
    """取回本账号的班级名册（手机端只读拉取 / 电脑端换机恢复用）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        cur = conn.execute(
            "SELECT payload, ver, classes, students, updated_at FROM class_rosters WHERE user_no=?",
            (int(user_no),),
        )
        row = cur.fetchone()
        if not row:
            return {"ok": True, "version": 0, "updated_at": "", "classes": [], "empty": True}
        try:
            data = json.loads(str(row[0] or "") or "{}")
        except Exception:
            data = {}
        classes = data.get("classes") if isinstance(data, dict) else None
        return {
            "ok": True,
            "version": int(row[1] or 0),
            "updated_at": str(row[4] or ""),
            "class_count": int(row[2] or 0),
            "student_count": int(row[3] or 0),
            "classes": classes if isinstance(classes, list) else [],
            "empty": False,
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_roster_put(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """整体覆盖上传本账号的班级名册（以电脑端为准）。每次上传版本号 +1。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        # 先验身份/授权，再看内容（未登录的人不该能从错误码里探出提交格式）
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        clean = _nova_roster_clean(payload)
        if clean is None:
            return {"ok": False, "error": "invalid_roster"}
        body = json.dumps(clean, ensure_ascii=False, separators=(",", ":"))
        nbytes = len(body.encode("utf-8"))
        if nbytes > NOVA_ROSTER_MAX_BYTES:
            return {"ok": False, "error": "roster_too_large"}
        ncls = len(clean["classes"])
        nstu = sum(len(c["students"]) for c in clean["classes"])

        cur = conn.execute("SELECT ver FROM class_rosters WHERE user_no=?", (int(user_no),))
        row = cur.fetchone()
        ver = (int(row[0] or 0) if row else 0) + 1
        t = now_iso()
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute(
            "INSERT OR REPLACE INTO class_rosters(user_no, payload, classes, students, ver, updated_at) "
            "VALUES(?,?,?,?,?,?)",
            (int(user_no), body, ncls, nstu, ver, t),
        )
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "roster_put",
                      {"classes": ncls, "students": nstu, "bytes": nbytes})
        conn.commit()
        return {"ok": True, "version": ver, "updated_at": t, "class_count": ncls, "student_count": nstu}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


@route("GET", "/nova/roster/classes")
def handle_nova_roster_get(h, q, payload=None):
    h._send_result(nova_roster_get(h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0]))


@route("POST", "/nova/roster/classes")
def handle_nova_roster_put(h, q, payload=None):
    h._send_result(nova_roster_put(
        h.server.db_path,
        h._bearer_token(q) or str((payload or {}).get("token") or "").strip(),
        payload,
        str(h.client_address[0] or ""),
    ))


# ────────────────────────────────────────────────────────────────
# 校级班级花名册（nova_class_rosters）
#
# 一个学校的一个班只有一份名册，同班各科老师共享；班主任是唯一写权限。
# R1 阶段只做「建表 + 回填候选 + 只读视图」，不改任何现有写入链路：
#   · 回填：班级还没有校级名册时，从本校老师上传的本地名册里挑学生最多的那份。
#   · 差异：其余老师的本地副本与校级不一致时只统计、只展示，不自动合并。
# ────────────────────────────────────────────────────────────────

NOVA_ROSTER_DIFF_SAMPLE = 20   # 差异名单最多列 20 个名字，避免管理台一次拉太多
NOVA_ROSTER_MAX_STUDENTS = 3000  # 每班人数上限（与上传口径一致）


def _nova_roster_norm(students: object) -> list[dict]:
    """把任意来源的学生列表压成 [{no,name,status}]，空行丢弃，学号/姓名按上限截断。"""
    out: list[dict] = []
    if not isinstance(students, list):
        return out
    for s in students:
        if not isinstance(s, dict):
            continue
        no = str(s.get("no") or "").strip()[:32]
        name = str(s.get("name") or "").strip()[:40]
        if not no and not name:
            continue
        status = str(s.get("status") or "active").strip()[:16] or "active"
        out.append({"no": no, "name": name, "status": status})
    return out


def _nova_roster_dup_nos(students: list[dict]) -> list[str]:
    """班内学号唯一：返回出现两次以上的学号（空学号不参与）。"""
    seen: dict[str, int] = {}
    for s in students:
        no = str(s.get("no") or "")
        if no:
            seen[no] = seen.get(no, 0) + 1
    return sorted([no for no, n in seen.items() if n > 1])


def _nova_roster_row_key(s: dict) -> str:
    no = str(s.get("no") or "").strip()
    return "no:" + no if no else "name:" + str(s.get("name") or "").strip()


def _nova_roster_label(s: dict) -> str:
    no = str(s.get("no") or "").strip()
    name = str(s.get("name") or "").strip()
    return (no + " " + name).strip()


def _nova_roster_class_names(conn: sqlite3.Connection, org: str) -> dict[str, str]:
    """班名 → 校级班级 id。先信 nova_classes（校建目录），再补 nova_org_students；
    同一班名对应多个 id 时只保留唯一的那个，避免把不同班并到一起。"""
    name_to_cid: dict[str, str] = {}
    dup: set[str] = set()
    try:
        sources = [
            conn.execute(
                "SELECT COALESCE(class_id,''), COALESCE(name,'') FROM nova_classes WHERE org_code=?",
                (org,),
            ).fetchall() or [],
            conn.execute(
                "SELECT DISTINCT COALESCE(class_id,''), COALESCE(class_name,'') FROM nova_org_students WHERE org_code=?",
                (org,),
            ).fetchall() or [],
        ]
    except Exception:
        return {}
    for rows in sources:
        local: dict[str, str] = {}
        local_dup: set[str] = set()
        for cid, name in rows:
            cid, name = str(cid or "").strip(), str(name or "").strip()
            if not cid or not name:
                continue
            if name in local and local[name] != cid:
                local_dup.add(name)
            else:
                local[name] = cid
        for name in local_dup:
            local.pop(name, None)
        for name, cid in local.items():
            if name in name_to_cid and name_to_cid[name] != cid:
                dup.add(name)
            else:
                name_to_cid[name] = cid
    for name in dup:
        name_to_cid.pop(name, None)
    return name_to_cid


def _nova_roster_local_copies(conn: sqlite3.Connection, org: str) -> dict[str, list[dict]]:
    """扫描本校老师上传的本地名册，按「班」归组。

    返回 {班级键: [{user_no,user_name,class_name,term,students}]}；
    班级键优先用本地名册里的班级 id；本地 id 与校级目录对不上时按班名归到校级 id，
    这样同一位老师换过电脑、或前端自己生成的 id 不同，也不会变成两份名册。
    """
    out: dict[str, list[dict]] = {}
    name_to_cid = _nova_roster_class_names(conn, org)
    try:
        rows = conn.execute(
            "SELECT r.user_no, COALESCE(u.real_name,''), COALESCE(u.phone,''), COALESCE(r.payload,'') "
            "FROM class_rosters r JOIN user_orgs uo ON uo.user_no = r.user_no "
            "LEFT JOIN users u ON u.user_no = r.user_no "
            "WHERE uo.org_code=?",
            (org,),
        ).fetchall() or []
    except Exception:
        return out
    for user_no, real_name, phone, payload in rows:
        try:
            data = json.loads(str(payload or "") or "{}")
        except Exception:
            continue
        classes = data.get("classes") if isinstance(data, dict) else None
        if not isinstance(classes, list):
            continue
        for c in classes:
            if not isinstance(c, dict):
                continue
            cid = str(c.get("id") or "").strip()[:64]
            cname = str(c.get("name") or "").strip()[:60]
            key = cid or cname
            if cname and cname in name_to_cid:
                key = name_to_cid[cname]
            if not key:
                continue
            stu = _nova_roster_norm(c.get("students"))
            out.setdefault(key, []).append({
                "user_no": int(user_no or 0),
                "user_name": str(real_name or phone or ("账号 " + str(user_no))),
                "class_name": cname,
                "term": str(c.get("term") or "").strip()[:40],
                "students": stu,
            })
    return out


def _nova_roster_backfill(conn: sqlite3.Connection, org: str) -> int:
    """把「还没有校级名册」的班，用本校老师副本里学生最多的那份补齐（只增不改）。

    同一个班名只写一份：目标 key 优先用校级目录里的班级 id，其次才用老师本地的 id。
    """
    copies = _nova_roster_local_copies(conn, org)
    if not copies:
        return 0
    try:
        have = {str(r[0] or "") for r in conn.execute(
            "SELECT class_id FROM nova_class_rosters WHERE org_code=?", (org,)
        ).fetchall() or []}
    except Exception:
        return 0
    name_to_cid = _nova_roster_class_names(conn, org)

    # 先按班名归组（没有班名时按 key），同名的多个班级 id 只保留一份
    groups: dict[str, list[dict]] = {}
    for cid, lst in copies.items():
        for c in lst:
            gkey = c["class_name"] or cid
            groups.setdefault(gkey, []).append(c)

    t = now_iso()
    n = 0
    for gkey, lst in groups.items():
        target = name_to_cid.get(gkey) or ""
        if target in have:
            continue
        best = max(lst, key=lambda c: len(c["students"]))
        if not best["students"]:
            continue
        if not target:
            # 校目录里没有这个班：用学生最多的那份副本所属的班级 id
            target = next((cid for cid, cl in copies.items() if best in cl), gkey)
        if target in have:
            continue
        conn.execute(
            "INSERT INTO nova_class_rosters(org_code, class_id, version, term, students, updated_by, updated_at) "
            "VALUES(?,?,?,?,?,?,?)",
            (org, target, 1, best["term"],
             json.dumps(best["students"], ensure_ascii=False, separators=(",", ":")),
             int(best["user_no"] or 0), t),
        )
        have.add(target)
        n += 1
    return n


def _nova_roster_canon(conn: sqlite3.Connection, org: str, class_id: str) -> dict | None:
    try:
        row = conn.execute(
            "SELECT COALESCE(version,0), COALESCE(term,''), COALESCE(students,'[]'), "
            "COALESCE(updated_by,0), COALESCE(updated_at,'') FROM nova_class_rosters "
            "WHERE org_code=? AND class_id=?",
            (org, class_id),
        ).fetchone()
    except Exception:
        return None
    if not row:
        return None
    try:
        students = _nova_roster_norm(json.loads(str(row[2] or "[]") or "[]"))
    except Exception:
        students = []
    return {
        "version": int(row[0] or 0), "term": str(row[1] or ""), "students": students,
        "updated_by": int(row[3] or 0), "updated_at": str(row[4] or ""),
    }


def _nova_roster_diff(canon: list[dict], copy: list[dict]) -> dict:
    """校级名单 vs 某位老师的本地副本：本地多出的 / 本地缺少的 / 学号冲突。"""
    a = {_nova_roster_row_key(s): s for s in canon}
    b = {_nova_roster_row_key(s): s for s in copy}
    added = [_nova_roster_label(b[k]) for k in b.keys() - a.keys()]
    missing = [_nova_roster_label(a[k]) for k in a.keys() - b.keys()]
    changed = []
    for k in a.keys() & b.keys():
        if str(a[k].get("name") or "") != str(b[k].get("name") or ""):
            changed.append(_nova_roster_label(b[k]) + " → " + _nova_roster_label(a[k]))
    return {
        "added": sorted(added)[:NOVA_ROSTER_DIFF_SAMPLE], "added_count": len(added),
        "missing": sorted(missing)[:NOVA_ROSTER_DIFF_SAMPLE], "missing_count": len(missing),
        "changed": sorted(changed)[:NOVA_ROSTER_DIFF_SAMPLE], "changed_count": len(changed),
        "total": len(added) + len(missing) + len(changed),
    }


def _nova_roster_write_allowed(conn: sqlite3.Connection, user_no: int, org: str,
                               class_id: str, class_name: str) -> str:
    """谁能写本班校级名册：返回 "" 表示可写，否则返回不可写的原因码。

    口径与设计稿一致：班主任唯一写；校级/年级教务可代改；学校管理员兜底。
    """
    role_row = conn.execute("SELECT COALESCE(role,'user') FROM users WHERE user_no=?", (int(user_no),)).fetchone()
    if str((role_row or ["user"])[0]).strip().lower() in ("admin", "superadmin"):
        return ""
    head = conn.execute(
        "SELECT 1 FROM nova_class_teachers WHERE org_code=? AND user_no=? AND COALESCE(subject,'')='' "
        "AND (class_id=? OR (?<>'' AND class_name=?)) LIMIT 1",
        (org, int(user_no), class_id, class_name, class_name),
    ).fetchone()
    if head:
        return ""
    grade = ""
    try:
        row = conn.execute(
            "SELECT COALESCE(grade,'') FROM nova_classes WHERE org_code=? AND class_id=?",
            (org, class_id),
        ).fetchone()
        grade = str((row or [""])[0] or "")
    except Exception:
        pass
    for r in conn.execute(
        "SELECT COALESCE(role,''), COALESCE(grade,'') FROM nova_org_roles WHERE user_no=? AND org_code=?",
        (int(user_no), org),
    ).fetchall() or []:
        rl, rg = str(r[0] or ""), str(r[1] or "")
        if rl == "school_admin":
            return ""
        if rl == "grade_admin" and rg and (not grade or rg == grade):
            return ""
    return "not_head_teacher"


def _nova_roster_clean_students(raw: object) -> tuple[list[dict], str, dict]:
    """校验并归一化要写入的名单：返回 (students, error, detail)。"""
    if not isinstance(raw, list):
        return [], "invalid_roster", {}
    students = _nova_roster_norm(raw)
    if not students:
        return [], "empty_roster", {}
    if len(students) > NOVA_ROSTER_MAX_STUDENTS:
        return [], "roster_too_large", {"limit": NOVA_ROSTER_MAX_STUDENTS}
    dup_no = _nova_roster_dup_nos(students)
    if dup_no:
        return [], "roster_dup_no", {"nos": dup_no[:NOVA_ROSTER_DIFF_SAMPLE],
                                      "count": len(dup_no)}
    no_names: dict[str, int] = {}
    for s in students:
        if not s["no"]:
            key = str(s["name"] or "").strip()
            if key:
                no_names[key] = no_names.get(key, 0) + 1
    dup_name = sorted([n for n, c in no_names.items() if c > 1])
    if dup_name:
        return [], "roster_dup_name", {"names": dup_name[:NOVA_ROSTER_DIFF_SAMPLE]}
    return students, "", {}


def _nova_roster_apply(conn: sqlite3.Connection, org: str, user_no: int, payload: object,
                       ip: object = "", allow_any: bool = False) -> dict:
    """保存校级名册的公共实现（老师端 / 管理端共用）。

    - allow_any=False：只有班主任、教务、管理员能写（`_nova_roster_write_allowed`）；
    - allow_any=True：管理端已经验过管理员身份，直接写；
    - 带 base_version 且与云端不一致时返回 roster_conflict，不覆盖。
    """
    p = payload if isinstance(payload, dict) else {}
    cid = str(p.get("class_id") or "").strip()[:64]
    cname = str(p.get("class_name") or "").strip()[:60]
    students, cerr, cdetail = _nova_roster_clean_students(p.get("students"))
    if cerr:
        return {"ok": False, "error": cerr, **cdetail}
    # 班名能对上校级目录时，统一写到校级班级 id 上，避免同一个班两份名册
    if cname:
        target = _nova_roster_class_names(conn, org).get(cname)
        if target:
            cid = target
    if not cid and cname:
        # 管理台按班名新建（校级目录里还没有这个班）：用与成绩上传一致的班 id 口径
        from features.scores import _nova_class_key, _nova_grade_of_class
        grade0 = str(p.get("grade") or "").strip() or _nova_grade_of_class(conn, org, "", cname)
        cid = _nova_class_key(org, grade0, cname, "")
    if not cid:
        return {"ok": False, "error": "missing_class"}
    # 历史数据里同一个班可能有多个班级 id：已经有一份校级名册时，写到那份上，避免越改越多
    if cname:
        existing, _canon0 = _nova_roster_canon_by_name(conn, org, cname, cid)
        if existing:
            cid = existing

    if not allow_any:
        denied = _nova_roster_write_allowed(conn, user_no, org, cid, cname)
        if denied:
            return {"ok": False, "error": "readonly", "reason": denied}

    cur = _nova_roster_canon(conn, org, cid)
    cur_ver = int((cur or {}).get("version") or 0)
    base = p.get("base_version")
    if base is not None and str(base).strip() != "":
        try:
            base_ver = int(base)
        except Exception:
            return {"ok": False, "error": "invalid_base_version"}
        if base_ver != cur_ver:
            up_by = int((cur or {}).get("updated_by") or 0)
            nm = ""
            if up_by:
                row = conn.execute(
                    "SELECT COALESCE(real_name,''), COALESCE(phone,'') FROM users WHERE user_no=?",
                    (up_by,),
                ).fetchone()
                nm = str((row or ["", ""])[0] or (row or ["", ""])[1] or "")
            return {
                "ok": False, "error": "roster_conflict", "version": cur_ver,
                "updated_by": up_by, "updated_by_name": nm,
                "updated_at": str((cur or {}).get("updated_at") or ""),
                "student_count": len((cur or {}).get("students") or []),
            }

    old = (cur or {}).get("students") or []
    diff = _nova_roster_diff(old, students)   # 以旧名单为基准：added = 新名字，missing = 被移除
    t = now_iso()
    version = cur_ver + 1
    conn.execute("BEGIN IMMEDIATE;")
    conn.execute(
        "INSERT OR REPLACE INTO nova_class_rosters"
        "(org_code, class_id, version, term, students, updated_by, updated_at) "
        "VALUES(?,?,?,?,?,?,?)",
        (org, cid, version, str((cur or {}).get("term") or (p.get("term") or ""))[:40],
         json.dumps(students, ensure_ascii=False, separators=(",", ":")), int(user_no), t),
    )
    _audit_append(conn, f"user:{user_no}", str(ip or ""), "roster_update", {
        "class_id": cid, "class_name": cname, "version": version,
        "students": len(students), "added": diff["added_count"],
        "removed": diff["missing_count"], "renamed": diff["changed_count"],
    })
    conn.commit()
    return {
        "ok": True, "class_id": cid, "version": version, "updated_at": t,
        "student_count": len(students),
        "diff": {"added": diff["added_count"], "removed": diff["missing_count"],
                 "renamed": diff["changed_count"]},
        "students": [{"no": s["no"], "name": s["name"], "status": s["status"]} for s in students],
    }


def nova_roster_class_save(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """班主任写校级花名册。

    payload: {class_id, class_name?, grade?, base_version?, students:[{no,name,status}]}
    - 不支持写的角色返回 readonly；
    - 带了 base_version 且与云端不一致时返回 roster_conflict（附当前版本与最后修改人）。
    """
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        from features.scores import _nova_org_of  # 避免与 scores 形成导入环
        org = _nova_org_of(conn, user_no)
        if not org:
            return {"ok": False, "error": "no_org"}
        return _nova_roster_apply(conn, org, int(user_no), payload, ip, allow_any=False)
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_roster_save(db_path: str, auth: dict | None, payload: object, ip: object = "") -> dict:
    """管理端：教务/管理员直接维护某班的全校名册（管理台「班级名册 → 编辑名单」）。

    管理端身份已经在 `_admin_auth` 验过，这里不再要求班主任；学校范围由 auth 的
    admin_org_code 决定（超管由前端把选中学校放进 payload.org_code）。
    """
    if not auth:
        return {"ok": False, "error": "unauthorized"}
    p = payload if isinstance(payload, dict) else {}
    org = str((auth or {}).get("admin_org_code") or "").strip() or str(p.get("org_code") or "").strip().upper()
    if not org:
        return {"ok": False, "error": "missing_org"}
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        return _nova_roster_apply(conn, org, int((auth or {}).get("user_no") or 0), p, ip, allow_any=True)
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def _nova_roster_id_names(conn: sqlite3.Connection, org: str) -> dict[str, str]:
    """本单位「班级 id → 班名」的对照：nova_classes → nova_org_students →
    老师本地名册里的原始 id→name（早期校级名册按老师本机 id 回填，只靠前三者对不上）。"""
    names: dict[str, str] = {}
    try:
        for r in conn.execute(
            "SELECT class_id, COALESCE(name,'') FROM nova_classes WHERE org_code=?", (org,)
        ).fetchall() or []:
            cid, nm = str(r[0] or ""), str(r[1] or "").strip()
            if cid and nm:
                names.setdefault(cid, nm)
        for r in conn.execute(
            "SELECT class_id, COALESCE(class_name,'') FROM nova_org_students WHERE org_code=?", (org,)
        ).fetchall() or []:
            cid, nm = str(r[0] or ""), str(r[1] or "").strip()
            if cid and nm:
                names.setdefault(cid, nm)
        for r in conn.execute(
            "SELECT r.payload FROM class_rosters r JOIN user_orgs uo ON uo.user_no = r.user_no "
            "WHERE uo.org_code=?", (org,),
        ).fetchall() or []:
            try:
                data = json.loads(str(r[0] or "") or "{}")
            except Exception:
                continue
            for c in (data.get("classes") if isinstance(data, dict) else []) or []:
                if not isinstance(c, dict):
                    continue
                cid = str(c.get("id") or "").strip()
                cname = str(c.get("name") or "").strip()
                if cid and cname:
                    names.setdefault(cid, cname)
        for cid, lst in _nova_roster_local_copies(conn, org).items():
            cname = next((c["class_name"] for c in lst if c["class_name"]), "")
            if cid and cname:
                names.setdefault(cid, cname)
    except Exception:
        pass
    return names


def _nova_roster_canon_by_name(conn: sqlite3.Connection, org: str, class_name: str,
                               hint_id: str = "") -> tuple[str, dict | None]:
    """按班名取校级名册（同名有多份时取学生最多、版本最高的那份）。返回 (班级 id, 名册)。"""
    cname = str(class_name or "").strip()
    if not cname:
        return str(hint_id or ""), (_nova_roster_canon(conn, org, hint_id) if hint_id else None)
    names = _nova_roster_class_names(conn, org)
    cands: list[str] = []
    if hint_id:
        cands.append(str(hint_id))
    if names.get(cname):
        cands.append(names[cname])
    id_names = _nova_roster_id_names(conn, org)
    cands += [cid for cid, nm in id_names.items() if nm == cname]
    best_cid, best = str(hint_id or ""), None
    for cid in dict.fromkeys(cands):
        if not cid:
            continue
        canon = _nova_roster_canon(conn, org, cid)
        if canon is None:
            continue
        if best is None or (len(canon["students"]), canon["version"]) > (len(best["students"]), best["version"]):
            best_cid, best = cid, canon
    return best_cid, best


def nova_roster_keys_by_class_name(conn: sqlite3.Connection, org: str) -> dict[str, set[str]]:
    """按「班名」索引全校名册里的学生，供成绩上传时认人（R4）。

    返回 {班名: {"no:01","name:张三", …}}；班名来源依次为：
    nova_classes.name → nova_org_students.class_name → 老师本地副本里的班名。
    同一个班名有多份校级名册时取并集（宁可放过，不要误判成"不在名册"）。
    """
    out: dict[str, set[str]] = {}
    try:
        rows = conn.execute(
            "SELECT class_id, COALESCE(students,'[]') FROM nova_class_rosters WHERE org_code=?",
            (org,),
        ).fetchall() or []
    except Exception:
        return out
    if not rows:
        return out
    names = _nova_roster_id_names(conn, org)
    for cid, raw in rows:
        cid = str(cid or "")
        cname = names.get(cid, "")
        if not cname:
            continue
        try:
            students = _nova_roster_norm(json.loads(str(raw or "[]") or "[]"))
        except Exception:
            students = []
        keys = out.setdefault(cname, set())
        for st in students:
            if st["no"]:
                keys.add("no:" + st["no"])
            if st["name"]:
                keys.add("name:" + st["name"])
    return {k: v for k, v in out.items() if v}


NOVA_ROSTER_MINE_MAX_STUDENTS = 400   # 手机端单班最多算 400 人的绑定情况（再多请在电脑端处理）


def _nova_roster_bind_stats(conn: sqlite3.Connection, org: str, grade: str, class_id: str,
                            class_name: str, no: str, name: str) -> tuple[str, int, int, bool]:
    """一个名册学生在云端的家长情况：返回 (校级 key, 已绑家长数, 待用码数, 是否有身份)。"""
    from features.scores import _parse_iso, _nova_key_set, _nova_org_student_key
    canon = _nova_org_student_key(org, grade, class_id, class_name, no, name)
    keys = {k for k in (set(_nova_key_set(conn, canon, org)) | {canon}) if k}
    if not keys:
        return canon, 0, 0, False
    marks = ",".join(["?"] * len(keys))
    parents = int((conn.execute(
        f"SELECT COUNT(DISTINCT parent_user_no) FROM nova_parent_students WHERE student_key IN ({marks})",
        tuple(keys),
    ).fetchone() or [0])[0] or 0)
    now = datetime.now(timezone.utc)
    pending = 0
    for (exp0,) in conn.execute(
        f"SELECT COALESCE(expires_at,'') FROM nova_bind_codes "
        f"WHERE used_at='' AND revoked=0 AND student_key IN ({marks})", tuple(keys),
    ).fetchall() or []:
        dt = _parse_iso(str(exp0 or ""))
        if dt is not None and (dt if dt.tzinfo else dt.replace(tzinfo=timezone.utc)) > now:
            pending += 1
    identity = bool(conn.execute(
        "SELECT 1 FROM nova_org_students WHERE org_code=? AND student_key=?", (org, canon),
    ).fetchone())
    return canon, parents, pending, identity


def nova_roster_mine(db_path: str, token: object) -> dict:
    """老师侧「我的班级（班主任）」：我是班主任的班 + 我本机名册里的班。

    每个班给出：校级名册学生、家长绑定/未绑人数、待用码、我能不能改（can_edit）。
    手机端据此展示名册、改名单、一键发码；没有校级名册时先展示我本机那份作预览。
    """
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        uid = int(user_no)
        from features.scores import _nova_grade_of_class, _nova_org_of  # 避免与 scores 形成导入环
        org = _nova_org_of(conn, uid)
        if not org:
            return {"ok": False, "error": "no_org"}
        _nova_roster_backfill(conn, org)
        conn.commit()

        names = _nova_roster_class_names(conn, org)
        copies = _nova_roster_local_copies(conn, org)
        heads: list[tuple[str, str]] = []
        for r in conn.execute(
            "SELECT COALESCE(class_id,''), COALESCE(class_name,'') FROM nova_class_teachers "
            "WHERE org_code=? AND user_no=? AND COALESCE(subject,'')=''",
            (org, uid),
        ).fetchall() or []:
            heads.append((str(r[0] or ""), str(r[1] or "")))
        mine_copies: dict[str, list[dict]] = {}
        for cid, lst in copies.items():
            for c in lst:
                if int(c.get("user_no") or 0) != uid:
                    continue
                key = str(c.get("class_name") or cid)
                mine_copies.setdefault(key, c.get("students") or [])

        classes: dict[str, dict] = {}

        def touch(cid: str, cname: str) -> dict:
            key = cname or cid
            it = classes.get(key)
            if it is None:
                it = {"class_id": cid, "class_ids": [], "class_name": cname, "head": False}
                classes[key] = it
            if cid and cid not in it["class_ids"]:
                it["class_ids"].append(cid)
            if cname and not it["class_name"]:
                it["class_name"] = cname
            return it

        for cid, cname in heads:
            if cid or cname:
                touch(cid, cname)["head"] = True
        for key in mine_copies.keys():
            touch("", key)

        items: list[dict] = []
        for key, it in classes.items():
            cname = str(it["class_name"] or "")
            hint = str(it["class_id"] or "") or names.get(cname) or ""
            cid, canon = _nova_roster_canon_by_name(conn, org, cname, hint)
            if not cid:
                cid = hint
            grade = _nova_grade_of_class(conn, org, cid, cname)
            students = list((canon or {}).get("students") or [])
            if not students:
                students = list(mine_copies.get(key) or [])
            # 班主任的班即使还没有名单也列出来（手机上可以直接建名单）；其它班没学生就不占地方
            if not students and not it["head"]:
                continue
            can_edit = not _nova_roster_write_allowed(conn, uid, org, cid, cname)
            now_students: list[dict] = []
            bound = pending_total = 0
            for s in students[:NOVA_ROSTER_MINE_MAX_STUDENTS]:
                no, nm = str(s.get("no") or ""), str(s.get("name") or "")
                canon_key, parents, pending, identity = _nova_roster_bind_stats(
                    conn, org, grade, cid, cname, no, nm)
                if parents > 0:
                    bound += 1
                pending_total += pending
                now_students.append({
                    "no": no, "name": nm, "student_key": canon_key,
                    "parents": parents, "pending_codes": pending, "has_identity": identity,
                })
            total = len(now_students)
            items.append({
                "class_id": cid, "class_ids": it["class_ids"],
                "class_name": cname, "grade": grade,
                "has_roster": canon is not None,
                "version": int((canon or {}).get("version") or 0),
                "updated_by_name": "", "updated_at": str((canon or {}).get("updated_at") or ""),
                "can_edit": can_edit, "is_head": bool(it["head"]),
                "student_count": total, "truncated": len(students) > total,
                "bound": bound, "unbound": total - bound, "pending": pending_total,
                "students": now_students,
            })
        if not items:
            return {"ok": True, "org_code": org, "is_head": False, "classes": [],
                    "totals": {"classes": 0, "students": 0, "bound": 0, "unbound": 0, "pending": 0}}
        items.sort(key=lambda x: (x["grade"], x["class_name"]))
        # 最后修改人：一次查完，避免每个班查一次
        upd = {int(r[0] or 0): str(r[1] or r[2] or "") for r in conn.execute(
            "SELECT user_no, COALESCE(real_name,''), COALESCE(phone,'') FROM users").fetchall() or []}
        for cid in {x["class_id"] for x in items}:
            row = conn.execute(
                "SELECT COALESCE(updated_by,0) FROM nova_class_rosters WHERE org_code=? AND class_id=?",
                (org, cid),
            ).fetchone()
            if row:
                who = upd.get(int(row[0] or 0), "")
                for x in items:
                    if x["class_id"] == cid:
                        x["updated_by_name"] = who
        t_students = sum(x["student_count"] for x in items)
        t_bound = sum(x["bound"] for x in items)
        return {
            "ok": True, "org_code": org,
            "is_head": any(x["can_edit"] for x in items),
            "classes": items,
            "totals": {
                "classes": len(items), "students": t_students, "bound": t_bound,
                "unbound": t_students - t_bound, "pending": sum(x["pending"] for x in items),
            },
            "student_cap": NOVA_ROSTER_MINE_MAX_STUDENTS,
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_roster_codes(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """班主任给整班发家长码：按校级名册逐个建档（名册即名单），再走批量取码。

    payload: {class_id?, class_name?, expires_days?, force_new?}
    权限：与写名册一致（班主任 / 教务 / 管理员）。名册里的学生如果还没有校级身份，
    这里按名册补一条 nova_org_students —— 名册是学校给的权威名单，比成绩更该被信任。
    """
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        uid = int(user_no)
        from features.scores import (  # 避免与 scores 形成导入环
            _nova_class_key, _nova_grade_of_class, _nova_org_of,
            _nova_org_student_key, nova_scores_bindcodes,
        )
        org = _nova_org_of(conn, uid)
        if not org:
            return {"ok": False, "error": "no_org"}
        p = payload if isinstance(payload, dict) else {}
        cid = str(p.get("class_id") or "").strip()[:64]
        cname = str(p.get("class_name") or "").strip()[:60]
        if cname:
            target = _nova_roster_class_names(conn, org).get(cname)
            if target:
                cid = target
        if not cid and cname:
            grade0 = str(p.get("grade") or "").strip() or _nova_grade_of_class(conn, org, "", cname)
            cid = _nova_class_key(org, grade0, cname, "")
        if not cid:
            return {"ok": False, "error": "missing_class"}
        denied = _nova_roster_write_allowed(conn, uid, org, cid, cname)
        if denied:
            return {"ok": False, "error": "readonly", "reason": denied}
        cid, canon = _nova_roster_canon_by_name(conn, org, cname, cid)
        students = list((canon or {}).get("students") or [])
        if not students:
            # 还没有校级名册：用自己本机那份（电脑端上传过）兜底
            for c in _nova_roster_local_copies(conn, org).get(cid) or []:
                if int(c.get("user_no") or 0) == uid:
                    students = list(c.get("students") or [])
                    break
        if not students:
            return {"ok": False, "error": "empty_roster"}
        grade = _nova_grade_of_class(conn, org, cid, cname)
        t = now_iso()
        keys: list[str] = []
        meta: dict[str, dict] = {}
        for s in students[:200]:
            no, nm = str(s.get("no") or ""), str(s.get("name") or "")
            key = _nova_org_student_key(org, grade, cid, cname, no, nm)
            conn.execute(
                "INSERT OR IGNORE INTO nova_org_students(org_code, student_key, class_id, grade, "
                "class_name, no, name, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
                (org, key, cid, grade, cname, no, nm, t, t),
            )
            conn.execute(
                "UPDATE nova_org_students SET class_id=?, grade=?, class_name=?, no=?, name=?, updated_at=? "
                "WHERE org_code=? AND student_key=?",
                (cid, grade, cname, no, nm, t, org, key),
            )
            keys.append(key)
            meta[key] = {"no": no, "name": nm, "class_name": cname}
        conn.commit()
        body: dict = {"student_keys": keys}
        if p.get("expires_days"):
            body["expires_days"] = p.get("expires_days")
        if p.get("force_new"):
            body["force_new"] = True
        res = nova_scores_bindcodes(db_path, token, body, ip)
        if isinstance(res, dict) and isinstance(res.get("items"), list):
            for it in res["items"]:
                m = meta.get(str(it.get("student_key") or "")) or {}
                if m:
                    it["no"] = m["no"]
                    it["name"] = m["name"]
                    it["class_name"] = m["class_name"]
            res["class_name"] = cname
            res["class_id"] = cid
        return res
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_roster_list(db_path: str, auth: dict | None, org_code: object = "") -> dict:
    """管理端：本校班级名册一览（校级名单 + 班主任 + 与各老师本地副本的差异）。只读。"""
    if not auth:
        return {"ok": False, "error": "unauthorized"}
    org = str((auth or {}).get("admin_org_code") or "").strip() or str(org_code or "").strip().upper()
    if not org:
        return {"ok": False, "error": "missing_org"}
    from features.scores import _nova_class_catalog  # 避免与 scores 形成导入环

    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        backfilled = _nova_roster_backfill(conn, org)
        conn.commit()

        names: dict[int, str] = {}
        for r in conn.execute("SELECT user_no, COALESCE(real_name,''), COALESCE(phone,'') FROM users").fetchall() or []:
            names[int(r[0] or 0)] = str(r[1] or r[2] or ("账号 " + str(r[0])))

        heads: dict[str, list[dict]] = {}
        for r in conn.execute(
            "SELECT class_id, user_no FROM nova_class_teachers WHERE org_code=? AND COALESCE(subject,'')=''",
            (org,),
        ).fetchall() or []:
            heads.setdefault(str(r[0] or ""), []).append({
                "user_no": int(r[1] or 0), "name": names.get(int(r[1] or 0), ""),
            })

        catalog = _nova_class_catalog(conn, org)
        meta = {c["class_id"] or c["class_name"]: c for c in catalog}
        copies = _nova_roster_local_copies(conn, org)

        keys = set(copies.keys()) | set(meta.keys())
        for r in conn.execute("SELECT class_id FROM nova_class_rosters WHERE org_code=?", (org,)).fetchall() or []:
            keys.add(str(r[0] or ""))
        keys.discard("")

        # 先把「班 id」收集齐，再按 年级 + 班名 归并：历史数据里同一个班常常有多个 class_id
        # （每位老师本机生成一个），不归并就会在名单里出现好几行同名的班。
        raw: list[dict] = []
        for cid in keys:
            m = meta.get(cid) or {}
            raw.append({
                "class_id": cid,
                "grade": str(m.get("grade") or ""),
                "class_name": str(m.get("class_name") or ""),
                "canon": _nova_roster_canon(conn, org, cid),
                "copies": copies.get(cid, []),
                "heads": heads.get(cid, []),
            })

        groups: dict[str, list[dict]] = {}
        for it in raw:
            name = it["class_name"] or (it["copies"][0]["class_name"] if it["copies"] else "")
            it["_name"] = name
            gkey = name or it["class_id"]   # 班名唯一即视为同一个班（历史数据里年级经常缺失）
            groups.setdefault(gkey, []).append(it)

        items: list[dict] = []
        for gkey, lst in groups.items():
            rosters = [x for x in lst if x["canon"]]
            # 校级名册有多份时以学生最多的为准（回填的候选口径一致）
            prim = max(rosters, key=lambda x: (len((x["canon"] or {}).get("students") or []),
                                               int((x["canon"] or {}).get("version") or 0))) if rosters else None
            canon_students = (prim["canon"] or {}).get("students") or [] if prim else []

            # 老师副本按人合并：同一位老师有多份副本时取学生最多的那份
            by_user: dict[int, dict] = {}
            for x in lst:
                for c in x["copies"]:
                    cur = by_user.get(c["user_no"])
                    if cur is None or len(c["students"]) > len(cur["students"]):
                        by_user[c["user_no"]] = c
            copy_items = []
            for c in by_user.values():
                copy_items.append({
                    "user_no": c["user_no"], "user_name": c["user_name"],
                    "class_name": c["class_name"], "term": c["term"],
                    "student_count": len(c["students"]),
                    "diff": _nova_roster_diff(canon_students, c["students"]),
                })
            copy_items.sort(key=lambda x: (-x["diff"]["total"], x["user_no"]))

            head_map: dict[int, str] = {}
            for x in lst:
                for h in x["heads"]:
                    head_map.setdefault(h["user_no"], h["name"])
            head_list = [{"user_no": k, "name": v} for k, v in head_map.items()]

            grade = next((x["grade"] for x in lst if x["grade"]), "")
            name = next((x["_name"] for x in lst if x["_name"]), "")
            class_ids = sorted({x["class_id"] for x in lst if x["class_id"]})
            if not name and not canon_students and not copy_items:
                continue
            # 空的占位班（没名册、没学生、没班主任）不占地方
            if not canon_students and not any(c["student_count"] for c in copy_items) and not head_list:
                continue
            items.append({
                "class_id": class_ids[0] if class_ids else gkey[1],
                "class_ids": class_ids,
                "key_count": len(class_ids),
                "grade": grade,
                "class_name": name,
                "has_roster": prim is not None,
                "roster_count": len(rosters),
                "version": int((prim["canon"] or {}).get("version") or 0) if prim else 0,
                "term": str((prim["canon"] or {}).get("term") or "") if prim else "",
                "student_count": len(canon_students),
                "updated_by": int((prim["canon"] or {}).get("updated_by") or 0) if prim else 0,
                "updated_by_name": names.get(int((prim["canon"] or {}).get("updated_by") or 0), "") if prim else "",
                "updated_at": str((prim["canon"] or {}).get("updated_at") or "") if prim else "",
                "head_no": head_list[0]["user_no"] if head_list else 0,
                "head_name": head_list[0]["name"] if head_list else "",
                "head_count": len(head_list),
                "duplicate_nos": _nova_roster_dup_nos(canon_students),
                "copies": copy_items,
                "diff_total": sum(x["diff"]["total"] for x in copy_items),
                "students": [{"no": s["no"], "name": s["name"]} for s in canon_students],
            })
        items.sort(key=lambda x: (x["grade"], x["class_name"]))

        return {
            "ok": True, "org_code": org,
            "backfilled": backfilled,
            "items": items,
            "summary": {
                "classes": len(items),
                "with_roster": sum(1 for x in items if x["has_roster"]),
                "students": sum(x["student_count"] for x in items),
                "diff_classes": sum(1 for x in items if x["diff_total"] > 0),
                "dup_classes": sum(1 for x in items if x["duplicate_nos"]),
            },
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_roster_class_get(db_path: str, token: object, class_id: object) -> dict:
    """读本校某个班的校级花名册（同班老师共享）；顺带告诉我能不能改。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), None)
        if err:
            return err
        from features.scores import _nova_org_of  # 避免与 scores 形成导入环
        org = _nova_org_of(conn, user_no)
        if not org:
            return {"ok": False, "error": "no_org"}
        cid = str(class_id or "").strip()[:64]
        if not cid:
            return {"ok": False, "error": "missing_class"}
        # 班名：用于「本机班 id 与校级 id 不一致」时回落到校级名册，也用于读权限判断
        row = conn.execute(
            "SELECT COALESCE(name,'') FROM nova_classes WHERE org_code=? AND class_id=?",
            (org, cid),
        ).fetchone()
        if not row:
            row = conn.execute(
                "SELECT COALESCE(class_name,'') FROM nova_org_students WHERE org_code=? AND class_id=? LIMIT 1",
                (org, cid),
            ).fetchone()
        cname = str((row or [""])[0] or "")
        if not cname:
            # 本机班 id（还没进校目录）：从老师自己上传的本地名册里取班名
            try:
                prow = conn.execute("SELECT payload FROM class_rosters WHERE user_no=?", (int(user_no),)).fetchone()
                data = json.loads(str((prow or [""])[0] or "") or "{}")
                for c in (data.get("classes") if isinstance(data, dict) else []) or []:
                    if isinstance(c, dict) and str(c.get("id") or "").strip() == cid:
                        cname = str(c.get("name") or "").strip()[:60]
                        break
            except Exception:
                pass
        head = conn.execute(
            "SELECT 1 FROM nova_class_teachers WHERE org_code=? AND user_no=? AND COALESCE(subject,'')='' "
            "AND (class_id=? OR (?<>'' AND class_name=?)) LIMIT 1",
            (org, int(user_no), cid, cname, cname),
        ).fetchone()

        # 读权限：班主任 / 本班任课 / 本校管理员 / 自己本地名册里有这个班
        role_row = conn.execute("SELECT COALESCE(role,'user') FROM users WHERE user_no=?", (int(user_no),)).fetchone()
        allowed = str((role_row or ["user"])[0]).strip().lower() in ("admin", "superadmin") or bool(head)
        if not allowed:
            allowed = bool(conn.execute(
                "SELECT 1 FROM nova_class_teachers WHERE org_code=? AND user_no=? "
                "AND (class_id=? OR (?<>'' AND class_name=?))",
                (org, int(user_no), cid, cname, cname),
            ).fetchone())
        if not allowed:
            try:
                prow = conn.execute("SELECT payload FROM class_rosters WHERE user_no=?", (int(user_no),)).fetchone()
                data = json.loads(str((prow or [""])[0] or "") or "{}")
                for c in (data.get("classes") if isinstance(data, dict) else []) or []:
                    if not isinstance(c, dict):
                        continue
                    if str(c.get("id") or "").strip() == cid or (cname and str(c.get("name") or "").strip() == cname):
                        allowed = True
                        break
            except Exception:
                pass
        if not allowed:
            return {"ok": False, "error": "forbidden", "_http": 403}

        canon = _nova_roster_canon(conn, org, cid)
        if canon is None:
            _nova_roster_backfill(conn, org)
            conn.commit()
            canon = _nova_roster_canon(conn, org, cid)
        if canon is None and cname:
            # 传进来的是老师本机的班 id：按班名找到校级名册（同一个班只认一份）
            target = _nova_roster_class_names(conn, org).get(cname) or ""
            if target and target != cid:
                canon = _nova_roster_canon(conn, org, target)
        meta = conn.execute(
            "SELECT COALESCE(grade,''), COALESCE(name,'') FROM nova_classes WHERE org_code=? AND class_id=?",
            (org, cid),
        ).fetchone()
        students = (canon or {}).get("students") or []
        return {
            "ok": True, "org_code": org, "class_id": cid,
            "grade": str((meta or ["", ""])[0] or ""),
            "class_name": str((meta or ["", ""])[1] or ""),
            "version": int((canon or {}).get("version") or 0),
            "term": str((canon or {}).get("term") or ""),
            "students": [{"no": s["no"], "name": s["name"], "status": s["status"]} for s in students],
            "student_count": len(students),
            "duplicate_nos": _nova_roster_dup_nos(students),
            "can_edit": bool(head),
            "empty": not students,
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


@route("GET", "/nova/roster/class")
def handle_nova_roster_class_get(h, q, payload=None):
    h._send_result(nova_roster_class_get(
        h.server.db_path,
        h._bearer_token(q) or (q.get("token") or [""])[0],
        (q.get("class_id") or [""])[0],
    ))


@route("POST", "/nova/roster/class/save")
def handle_nova_roster_class_save(h, q, payload=None):
    h._send_result(nova_roster_class_save(
        h.server.db_path,
        h._bearer_token(q) or str((payload or {}).get("token") or "").strip(),
        payload,
        str(h.client_address[0] or ""),
    ))


@route("GET", "/nova/roster/mine")
def handle_nova_roster_mine(h, q, payload=None):
    h._send_result(nova_roster_mine(
        h.server.db_path,
        h._bearer_token(q) or (q.get("token") or [""])[0],
    ))


@route("POST", "/nova/roster/mine/codes")
def handle_nova_roster_codes(h, q, payload=None):
    h._send_result(nova_roster_codes(
        h.server.db_path,
        h._bearer_token(q) or str((payload or {}).get("token") or "").strip(),
        payload,
        str(h.client_address[0] or ""),
    ))
