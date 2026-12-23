# -*- coding: utf-8 -*-
"""Nova 小考线 · 成绩上云 + 家长只读查询。

Phase 5 从 install_server.py 迁出：
- GET  /nova/scores/list        老师：已上传场次
- GET  /nova/scores/bindings    老师：某场次学生绑定情况
- POST /nova/scores/upload      老师：整体覆盖上传一场成绩
- POST /nova/scores/bindcode    老师：给学生生成家长绑定码
- GET  /parent/me               家长：本人信息 + 孩子列表
- GET  /parent/children         家长：孩子列表
- GET  /parent/report           家长：某个孩子的历次成绩

家长注册 /parent/register 与再绑定 /parent/bind 在 features/parent.py，
复用本模块的 `_nova_redeem_code`、`_nova_children_of`、`_nova_parent_guard`。
"""

from __future__ import annotations

import hashlib
import json
import re
import secrets
import sqlite3
import traceback
from datetime import datetime, timedelta, timezone

from core.auth import _campus_guard, _campus_token_row
from core.common import _audit_append, _parse_iso, now_iso
from core.routes import route
from core.runtime import host

_NOVA_SCORE_FEATURE = "score_cloud"       # 成绩上云功能位（默认不给，需管理员按单位开通）
_NOVA_MAX_STUDENTS = 3000                 # 一场考试人数上限
_NOVA_MAX_DETAIL = 300                    # 每人逐题条数上限
_NOVA_MAX_QUESTIONS = 300                 # 家长端参考答案条数上限
_NOVA_MAX_ANSWER_LEN = 2000               # 单题答案（含演算过程）长度上限
_NOVA_MAX_PAYLOAD = 4 * 1024 * 1024       # 单次上传上限
_NOVA_MAX_CHILDREN = 8                    # 一个家长最多绑几个孩子
_NOVA_MAX_PARENTS_PER_STUDENT = 3         # 一个学生最多几个可查看账号（老师发码 + 家长邀请合计）
_NOVA_INVITE_DAYS = 7                     # 家长邀请家人的码有效期（天）
_NOVA_BIND_CODE_DAYS = 14                 # 绑定码默认有效期（天）
_NOVA_CODE_ALPHABET = "ABCDEFGHJKMNPQRSTUVWXYZ23456789"   # 去掉 I/L/O/0/1 等易混字符
_NOVA_CODE_LEN = 8


def _ensure_tables(conn) -> None:
    host("ensure_tables")(conn)


def _nova_student_key(user_no: object, class_id: object, no: object, name: object) -> str:
    """学生的稳定标识：由 老师 + 班 + 学号（没学号退化为姓名）派生。
    学号可能跨班重复，所以必须带上班；升班前后是同一个人也会变成两个 key —— 这是刻意的，
    宁可"看起来是两个学生"也不要把两个孩子的成绩串在一起。"""
    raw = f"{int(user_no)}|{str(class_id or '').strip()}|{str(no or '').strip() or str(name or '').strip()}"
    return hashlib.sha1(raw.encode("utf-8")).hexdigest()[:24]


# ── 校级成绩职务（nova_org_roles.role）────────────────────────────────
# 备课组长：本年级 + 本科目 的全部班级；
# 年级教学干事：本年级 的全部科目；
# 教务干事：全校 全部年级、全部科目。
_NOVA_ROLE_SUBJECT_LEAD = "subject_lead"
_NOVA_ROLE_GRADE_ADMIN = "grade_admin"
_NOVA_ROLE_SCHOOL_ADMIN = "school_admin"
_NOVA_ROLE_LABELS = {
    _NOVA_ROLE_SUBJECT_LEAD: "备课组长",
    _NOVA_ROLE_GRADE_ADMIN: "年级教学干事",
    _NOVA_ROLE_SCHOOL_ADMIN: "教务干事",
}
# 可读范围（exam_detail 里返回，前端据此决定"只看汇总"还是"看每生明细"）
_NOVA_ACCESS_FULL = ("owner", "school", "grade", "lead")


def _nova_org_of(conn: sqlite3.Connection, user_no: object) -> str:
    """账号当前所属学校（多单位取授权到期最晚的一条，与授权逻辑一致）。
    学校管理员没有 user_orgs 时退回 admin_org_code（否则校级管理看不到自己学校）。"""
    try:
        cur = conn.execute(
            "SELECT COALESCE(uo.org_code,'') FROM user_orgs uo WHERE uo.user_no=? "
            "ORDER BY uo.license_expire_at DESC, uo.org_code ASC LIMIT 1",
            (int(user_no),),
        )
        org = str((cur.fetchone() or [""])[0] or "").strip()
        if org:
            return org
        cur = conn.execute(
            "SELECT COALESCE(role,''), COALESCE(admin_org_code,'') FROM users WHERE user_no=?",
            (int(user_no),),
        )
        row = cur.fetchone()
        if row and str(row[0] or "").strip().lower() in ("admin", "superadmin"):
            org = str(row[1] or "").strip()
            if org:
                return org
            # 单校部署兜底：系统里只有一个启用中的组织时，管理员默认归属它。
            # 否则管理员账号（没有 admin_org_code）共享资料会直接报 no_org。
            try:
                rows = conn.execute(
                    "SELECT org_code FROM organizations WHERE COALESCE(status,'active')='active' LIMIT 2"
                ).fetchall() or []
                if len(rows) == 1:
                    return str(rows[0][0] or "").strip()
            except Exception:
                pass
        return ""
    except Exception:
        return ""


def _nova_org_name(conn: sqlite3.Connection, org_code: str) -> str:
    if not org_code:
        return ""
    try:
        cur = conn.execute("SELECT COALESCE(org_name,'') FROM organizations WHERE org_code=?", (str(org_code),))
        return str((cur.fetchone() or [""])[0] or "").strip()
    except Exception:
        return ""


def _nova_class_key(org_code: object, grade: object, name: object, fallback: object = "") -> str:
    """校级班级 id：同校 + 同年级 + 同名 → 同一个班（跨电脑一致，不依赖本机 GUID）。"""
    oc = str(org_code or "").strip()
    gd = str(grade or "").strip()
    nm = str(name or "").strip()
    raw = f"{oc}|{gd}|{nm}" if nm else f"{oc}||{str(fallback or '').strip()}"
    return hashlib.sha1(raw.encode("utf-8")).hexdigest()[:16]


def _nova_org_student_key(org_code: object, grade: object, class_id: object,
                          class_name: object, no: object, name: object) -> str:
    """校级学生身份：同校 + 同年级 + 同班 + 学号（没学号用姓名）。
    两位老师各传一次同一个孩子时，key 相同 → 家长的历次成绩能接上。"""
    oc = str(org_code or "").strip()
    gd = str(grade or "").strip()
    cn = str(class_name or "").strip()
    who = str(no or "").strip() or str(name or "").strip()
    room = cn if cn else str(class_id or "").strip()
    raw = f"{oc}|{gd}|{room}|{who}"
    return hashlib.sha1(raw.encode("utf-8")).hexdigest()[:24]


def _nova_grade_of_class(conn: sqlite3.Connection, org_code: str, class_id: object,
                         class_name: object) -> str:
    """班级所属年级：先按校级班级目录查（老数据没有年级时靠它补齐）。"""
    if not org_code:
        return ""
    try:
        cur = conn.execute(
            "SELECT COALESCE(grade,'') FROM nova_classes WHERE org_code=? AND (class_id=? OR name=?) "
            "AND COALESCE(grade,'')<>'' ORDER BY updated_at DESC LIMIT 1",
            (str(org_code), str(class_id or ""), str(class_name or "")),
        )
        return str((cur.fetchone() or [""])[0] or "").strip()
    except Exception:
        return ""


def _nova_my_classes(conn: sqlite3.Connection, user_no: int, org_code: str) -> dict:
    """本人任教（上传过成绩）的班级：{class_id: class_name}。"""
    out: dict[str, str] = {}
    if not org_code:
        return out
    try:
        cur = conn.execute(
            "SELECT class_id, COALESCE(class_name,'') FROM nova_exam_classes WHERE user_no=? AND org_code=?",
            (int(user_no), str(org_code)),
        )
        for r in (cur.fetchall() or []):
            cid = str(r[0] or "")
            if cid:
                out[cid] = str(r[1] or "")
        cur = conn.execute(
            "SELECT class_id, COALESCE(name,'') FROM nova_classes WHERE owner_user_no=? AND org_code=?",
            (int(user_no), str(org_code)),
        )
        for r in (cur.fetchall() or []):
            cid = str(r[0] or "")
            if cid:
                out.setdefault(cid, str(r[1] or ""))
    except Exception:
        pass
    return out


def _nova_scope(conn: sqlite3.Connection, user_no: int) -> dict:
    """当前账号能看什么：学校、任教科目的同年级、以及三种成绩职务。"""
    org = _nova_org_of(conn, user_no)
    teaching: set[tuple[str, str]] = set()
    try:
        for r in conn.execute("SELECT grade, subject FROM user_teaching WHERE user_no=?", (int(user_no),)):
            g, s = str(r[0] or "").strip(), str(r[1] or "").strip()
            if g and s:
                teaching.add((g, s))
    except Exception:
        pass

    roles: list[dict] = []
    lead_pairs: set[tuple[str, str]] = set()
    grades: set[str] = set()
    school_all = False
    if org:
        try:
            cur = conn.execute(
                "SELECT role, COALESCE(grade,''), COALESCE(subject,'') FROM nova_org_roles "
                "WHERE user_no=? AND org_code=?",
                (int(user_no), org),
            )
            for r in (cur.fetchall() or []):
                role = str(r[0] or "").strip()
                grade = str(r[1] or "").strip()
                subject = str(r[2] or "").strip()
                roles.append({"role": role, "label": _NOVA_ROLE_LABELS.get(role, role),
                              "grade": grade, "subject": subject})
                if role == _NOVA_ROLE_SCHOOL_ADMIN:
                    school_all = True
                elif role == _NOVA_ROLE_GRADE_ADMIN and grade:
                    grades.add(grade)
                elif role == _NOVA_ROLE_SUBJECT_LEAD and grade and subject:
                    lead_pairs.add((grade, subject))
        except Exception:
            pass

    # 学校管理员账号（不是任课老师）也按「教务干事」对待：能看本校全部成绩
    if org and not school_all:
        try:
            row = conn.execute(
                "SELECT COALESCE(role,'') FROM users WHERE user_no=?", (int(user_no),)
            ).fetchone()
            if str((row or [""])[0] or "").strip().lower() in ("admin", "superadmin"):
                school_all = True
        except Exception:
            pass

    classes = _nova_my_classes(conn, int(user_no), org)
    # 班级任课 / 班主任：subject 为空表示班主任（本班全科），非空表示某科任课
    head_classes: set[tuple[str, str, str]] = set()      # (grade, class_name, class_id)
    class_subjects: set[tuple[str, str, str, str]] = set()  # (grade, subject, class_name, class_id)
    if org:
        try:
            cur = conn.execute(
                "SELECT COALESCE(grade,''), COALESCE(subject,''), COALESCE(class_name,''), COALESCE(class_id,'') "
                "FROM nova_class_teachers WHERE org_code=? AND user_no=?",
                (org, int(user_no)),
            )
            for r in (cur.fetchall() or []):
                g = str(r[0] or "").strip()
                s = str(r[1] or "").strip()
                cn = str(r[2] or "").strip()
                cid = str(r[3] or "").strip()
                if not cn:
                    continue
                if s:
                    class_subjects.add((g, s, cn, cid))
                else:
                    head_classes.add((g, cn, cid))
        except Exception:
            pass
    return {
        "user_no": int(user_no),
        "org": org,
        "org_name": _nova_org_name(conn, org),
        "teaching": teaching,
        "roles": roles,
        "lead_pairs": lead_pairs,
        "grades": grades,
        "school_all": school_all,
        "classes": classes,
        "head_classes": head_classes,
        "class_subjects": class_subjects,
    }


def _nova_access_of(scope: dict, exam: dict) -> str:
    """我能怎么看这场考试：owner / school / grade / lead / subject（只能看汇总） / ""。"""
    if exam.get("owner") == scope.get("user_no"):
        return "owner"
    org = scope.get("org") or ""
    if not org or exam.get("org") != org:
        return ""
    if str(exam.get("visibility") or "org") != "org":
        return ""
    if scope.get("school_all"):
        return "school"
    grade = str(exam.get("grade") or "")
    subject = str(exam.get("subject") or "")
    if grade and grade in (scope.get("grades") or set()):
        return "grade"
    if grade and subject and (grade, subject) in (scope.get("lead_pairs") or set()):
        return "lead"
    # 班级任课 / 班主任：只看本班（班主任看本班全科，任课看本班本科目）
    cnames = {x.strip() for x in str(exam.get("class_names") or "").split("、") if x.strip()}
    if grade and cnames:
        for g, cn, _cid in (scope.get("head_classes") or set()):
            if g == grade and cn in cnames:
                return "head"
        for g, s, cn, _cid in (scope.get("class_subjects") or set()):
            if g == grade and s == subject and cn in cnames:
                return "class"
    if grade and subject and (grade, subject) in (scope.get("teaching") or set()):
        return "subject"
    return ""


def _nova_exam_scope_sql(scope: dict) -> tuple[str, list]:
    """把可读范围翻译成 SQL 条件（别名固定为 e = nova_exams）。"""
    user_no = int(scope.get("user_no") or 0)
    org = str(scope.get("org") or "")
    if not org:
        return "e.user_no=?", [user_no]

    clauses = ["e.owner_user_no=?"]
    args: list = [user_no]
    if scope.get("school_all"):
        clauses.append("1=1")
    for g in sorted(scope.get("grades") or set()):
        clauses.append("e.grade=?")
        args.append(g)
    for g, s in sorted((scope.get("lead_pairs") or set()) | (scope.get("teaching") or set())):
        clauses.append("(e.grade=? AND e.subject=?)")
        args += [g, s]
    # 班主任 / 班级任课：本班出现在这场考试的班级名单里
    for g, cn, _cid in sorted(scope.get("head_classes") or set()):
        clauses.append("(e.grade=? AND e.class_names LIKE ?)")
        args += [g, "%" + cn + "%"]
    for g, s, cn, _cid in sorted(scope.get("class_subjects") or set()):
        clauses.append("(e.grade=? AND e.subject=? AND e.class_names LIKE ?)")
        args += [g, s, "%" + cn + "%"]
    # 别人的场次必须是他主动公开给本校的（visibility=org）
    inner = " OR ".join(clauses[1:])
    sql = ("e.org_code=? AND (e.owner_user_no=? OR "
           "(COALESCE(e.visibility,'org')='org' AND (" + inner + ")))")
    return sql, [org] + args


def _nova_exam_dict(r) -> dict:
    """nova_exams 查询行 → dict（列顺序固定，见 SELECT 常量）。"""
    return {
        "exam_id": str(r[0] or ""), "name": str(r[1] or ""), "grade": str(r[2] or ""),
        "subject": str(r[3] or ""), "term": str(r[4] or ""), "date": str(r[5] or ""),
        "class_names": str(r[6] or ""), "student_count": int(r[7] or 0),
        "ver": int(r[8] or 0), "updated_at": str(r[9] or ""),
        "org": str(r[10] or ""), "owner": int(r[11] or 0), "owner_name": str(r[12] or ""),
        "full": float(r[13] or 0), "visibility": str(r[14] or "org"),
    }


_NOVA_EXAM_COLS = (
    "e.exam_id, e.name, COALESCE(e.grade,''), COALESCE(e.subject,''), COALESCE(e.term,''), "
    "COALESCE(e.exam_date,''), COALESCE(e.class_names,''), e.student_count, e.ver, e.updated_at, "
    "COALESCE(e.org_code,''), COALESCE(e.owner_user_no, e.user_no), "
    "COALESCE(u.real_name,''), COALESCE(e.full_score,0), COALESCE(e.visibility,'org')"
)
_NOVA_EXAM_FROM = "nova_exams e LEFT JOIN users u ON u.user_no = COALESCE(e.owner_user_no, e.user_no)"


def _nova_backfill_org(conn: sqlite3.Connection) -> None:
    """老数据补全校级字段（幂等）：只处理 org_code 为空的行，正常库里一次之后就是空操作。"""
    try:
        cur = conn.execute("SELECT COUNT(*) FROM nova_exams WHERE COALESCE(org_code,'')=''")
        if int((cur.fetchone() or [0])[0] or 0) == 0:
            cur = conn.execute("SELECT COUNT(*) FROM nova_students WHERE COALESCE(org_code,'')=''")
            if int((cur.fetchone() or [0])[0] or 0) == 0:
                return
        conn.execute("UPDATE nova_exams SET owner_user_no=user_no WHERE COALESCE(owner_user_no,0)=0")
        conn.execute(
            "UPDATE nova_exams SET org_code=COALESCE((SELECT uo.org_code FROM user_orgs uo "
            "WHERE uo.user_no=nova_exams.user_no ORDER BY uo.license_expire_at DESC LIMIT 1),'') "
            "WHERE COALESCE(org_code,'')=''"
        )
        rows = conn.execute(
            "SELECT student_key, user_no, COALESCE(class_id,''), COALESCE(class_name,''), "
            "COALESCE(no,''), COALESCE(name,'') FROM nova_students WHERE COALESCE(org_code,'')=''"
        ).fetchall()
        t = now_iso()
        for local_key, user_no, class_id, class_name, no, name in rows:
            org = _nova_org_of(conn, user_no)
            grade = _nova_grade_of_class(conn, org, class_id, class_name)
            canon = _nova_org_student_key(org, grade, class_id, class_name, no, name)
            conn.execute(
                "UPDATE nova_students SET org_code=?, grade=? WHERE student_key=?",
                (org, grade, local_key),
            )
            conn.execute(
                "INSERT OR REPLACE INTO nova_student_links(user_no, local_key, org_code, student_key, updated_at) "
                "VALUES(?,?,?,?,?)", (int(user_no), str(local_key), org, canon, t),
            )
            conn.execute(
                "UPDATE nova_scores SET org_student_key=? WHERE user_no=? AND student_key=?",
                (canon, int(user_no), str(local_key)),
            )
            conn.execute(
                "INSERT OR IGNORE INTO nova_org_students(org_code, student_key, class_id, grade, class_name, no, name, created_at, updated_at) "
                "VALUES(?,?,?,?,?,?,?,?,?)",
                (org, canon, str(class_id), grade, str(class_name), str(no), str(name), t, t),
            )
        _nova_migrate_parent_keys(conn)
        conn.commit()
    except Exception:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()


def _nova_migrate_parent_keys(conn: sqlite3.Connection) -> None:
    """家长绑定 / 未用的绑定码从「老师本机学生 key」迁到「校级学生 key」。"""
    for parent_no, key, teacher_no, created in conn.execute(
        "SELECT parent_user_no, student_key, teacher_user_no, created_at FROM nova_parent_students"
    ).fetchall():
        row = conn.execute(
            "SELECT student_key FROM nova_student_links WHERE user_no=? AND local_key=?",
            (int(teacher_no), str(key)),
        ).fetchone()
        if not row or not row[0] or str(row[0]) == str(key):
            continue
        canon = str(row[0])
        conn.execute(
            "INSERT OR IGNORE INTO nova_parent_students(parent_user_no, student_key, teacher_user_no, created_at) "
            "VALUES(?,?,?,?)", (int(parent_no), canon, int(teacher_no), str(created or "")),
        )
        conn.execute(
            "DELETE FROM nova_parent_students WHERE parent_user_no=? AND student_key=?",
            (int(parent_no), str(key)),
        )
    for code_hash, key, teacher_no in conn.execute(
        "SELECT code_hash, student_key, user_no FROM nova_bind_codes WHERE used_at='' AND revoked=0"
    ).fetchall():
        row = conn.execute(
            "SELECT student_key FROM nova_student_links WHERE user_no=? AND local_key=?",
            (int(teacher_no), str(key)),
        ).fetchone()
        if not row or not row[0] or str(row[0]) == str(key):
            continue
        conn.execute("UPDATE nova_bind_codes SET student_key=? WHERE code_hash=?", (str(row[0]), str(code_hash)))


def _nova_key_set(conn: sqlite3.Connection, student_key: str, org: str = "") -> list[str]:
    """一个学生的全部成绩 key：校级身份 + 迁移前的本机 key（传入任一种都能展开）。"""
    key = str(student_key or "").strip()
    if not key:
        return []
    keys = {key}
    canons = {key}
    try:
        if org:
            cur = conn.execute(
                "SELECT student_key FROM nova_student_links WHERE org_code=? AND local_key=?", (org, key)
            )
        else:
            cur = conn.execute("SELECT student_key FROM nova_student_links WHERE local_key=?", (key,))
        for r in (cur.fetchall() or []):
            if r[0]:
                canons.add(str(r[0]))
    except Exception:
        pass
    for canon in canons:
        keys.add(canon)
        try:
            if org:
                cur = conn.execute(
                    "SELECT local_key FROM nova_student_links WHERE org_code=? AND student_key=?", (org, canon)
                )
            else:
                cur = conn.execute("SELECT local_key FROM nova_student_links WHERE student_key=?", (canon,))
            for r in (cur.fetchall() or []):
                if r[0]:
                    keys.add(str(r[0]))
        except Exception:
            pass
    return sorted(keys)


def _nova_grade_rank(value: str) -> int:
    from core.auth import CAMPUS_GRADES
    try:
        return CAMPUS_GRADES.index(value)
    except ValueError:
        return 99


# ── 排序（成绩明细 / 统考总分表共用）──────────────────────────────
# 支持的排序键：total 总分、rate 得分率、no 学号、name 姓名、class 班级，
# 总分表另外支持 subject:<科目>（如 subject:语文）。
_NOVA_SORT_BASE = ("total", "rate", "no", "name", "class")
_NOVA_SORT_LABELS = {"total": "总分", "rate": "得分率", "no": "学号", "name": "姓名", "class": "班级"}


def _nova_natural_key(v: object):
    """学号自然序：1,2,10 而不是 1,10,2。"""
    out = []
    for part in re.split(r"(\d+)", str(v or "")):
        if part.isdigit():
            out.append((0, int(part), ""))
        elif part:
            out.append((1, 0, part))
    return tuple(out)


def _nova_name_key(v: object):
    """姓名音序：装了 pypinyin 就按拼音，没装退回 Unicode 序（不会报错）。"""
    s = str(v or "").strip()
    try:
        from pypinyin import lazy_pinyin
        return (0, "".join(lazy_pinyin(s)), s)
    except Exception:
        return (1, s, s)


def _nova_sort_value(row: dict, key: str):
    if key.startswith("subject:"):
        sub = key.split(":", 1)[1]
        val = (row.get("subjects") or {}).get(sub)
        return -1.0 if val is None else float(val)
    if key == "total":
        return float(row.get("total") or 0)
    if key == "rate":
        f = float(row.get("full") or 0)
        return round(float(row.get("total") or 0) / f * 100, 2) if f > 0 else 0.0
    if key == "class":
        return (_nova_grade_rank(str(row.get("grade") or "")),
                _nova_natural_key(row.get("class_name")),
                _nova_natural_key(row.get("no")))
    if key == "no":
        return _nova_natural_key(row.get("no"))
    if key == "name":
        return _nova_name_key(row.get("name"))
    return 0


def _nova_clean_sort_keys(raw: object, allowed: tuple | list) -> list[str]:
    keys = []
    for piece in str(raw or "").split(","):
        k = piece.strip()
        if not k:
            continue
        if k.startswith("subject:"):
            k = "subject:" + k.split(":", 1)[1].strip()
            if len(k) <= 8:
                continue
        if k in allowed and k not in keys:
            keys.append(k)
        if len(keys) >= 8:
            break
    return keys


def _nova_sort_rows(rows: list, sort: object, order: object, tie: object,
                    allowed: tuple | list) -> tuple[list, list[str]]:
    """多键排序：主键按 order，同位分键（tie）依次参与。
    分数类默认从高到低，文字类默认从低到高；从次要键到主要键依次做稳定排序。
    返回 (排好序的行, 实际生效的键)。"""
    allowed = tuple(allowed)
    keys = _nova_clean_sort_keys(sort, allowed) or ["total"]
    primary = keys[0]
    keys += [k for k in _nova_clean_sort_keys(tie, allowed) if k not in keys]
    out = list(rows)
    for i in range(len(keys) - 1, -1, -1):
        k = keys[i]
        if i == 0:
            desc = str(order or "desc").strip().lower() != "asc"
        else:
            desc = k in ("total", "rate") or k.startswith("subject:")
        out.sort(key=lambda r, k=k: _nova_sort_value(r, k), reverse=desc)
    return out, keys


def _nova_rank_by(rows: list, key, complete_first: bool = False) -> None:
    """并列名次（1,1,3）：值相同名次相同。complete_first=True 时资料不全的排最后。"""
    def sort_key(r):
        head = 0 if (not complete_first or r.get("complete", True)) else 1
        return (head, -float(key(r)))

    ordered = sorted(rows, key=sort_key)
    prev = None
    rank = 0
    for i, r in enumerate(ordered):
        v = sort_key(r)
        if prev is None or v != prev:
            rank = i + 1
            prev = v
        r["_rank"] = rank



def _nova_code_hash(code: object) -> str:
    return hashlib.sha256(str(code or "").strip().upper().encode("utf-8")).hexdigest()


def _nova_new_code() -> str:
    return "".join(secrets.choice(_NOVA_CODE_ALPHABET) for _ in range(_NOVA_CODE_LEN))


def _nova_num(v: object) -> float:
    try:
        if v is None or v == "":
            return 0.0
        f = float(v)
        if f != f or f in (float("inf"), float("-inf")):    # NaN / inf
            return 0.0
        return round(f, 3)
    except Exception:
        return 0.0


def _nova_clamp_int(v: object, lo: int, hi: int, dflt: int) -> int:
    try:
        n = int(v)
    except Exception:
        return dflt
    return max(lo, min(hi, n))


def _nova_parent_guard(conn: sqlite3.Connection, token: str) -> tuple[int | None, dict | None]:
    """家长侧统一门禁：token 有效 → 账号是 parent → 账号正常。
    **不看授权、不看功能位**：家长不是付费用户，用 _campus_guard 会被 license_expired 直接挡掉。"""
    row = _campus_token_row(conn, str(token or "").strip(), "user")
    if not row:
        return None, {"ok": False, "error": "invalid_token", "_http": 401}
    user_no = int(row["user_no"])
    cur = conn.execute("SELECT COALESCE(role,'user'), COALESCE(status,'active') FROM users WHERE user_no=?", (user_no,))
    urow = cur.fetchone()
    if not urow:
        return None, {"ok": False, "error": "invalid_token", "_http": 401}
    if str(urow[0] or "").strip().lower() != "parent":
        return None, {"ok": False, "error": "not_parent", "_http": 403}
    if str(urow[1] or "").strip().lower() not in ("", "active"):
        return None, {"ok": False, "error": "account_disabled", "_http": 403}
    return user_no, None


def _nova_scores_clean(payload: object) -> dict | None:
    """把客户端提交的成绩**归一化**成白名单结构；超限/格式不对返回 None。
    只保留：场次(id/名称/科目/学期/日期/班级) 与 学生(班级/学号/姓名/总分/满分/逐题明细)。
    **其它字段（答卷图片、切割方案、评分标准…）一律丢弃** —— 云端只该拿到它需要的。"""
    if not isinstance(payload, dict):
        return None
    exam = payload.get("exam")
    if not isinstance(exam, dict):
        return None
    eid = str(exam.get("id") or "").strip()[:64]
    if not eid:
        return None
    cls_raw = exam.get("classes")
    if isinstance(cls_raw, list):
        class_names = "、".join([str(x).strip()[:40] for x in cls_raw[:60] if str(x).strip()])
    else:
        class_names = str(cls_raw or "").strip()[:120]
    e = {
        "exam_id": eid,
        "name": str(exam.get("name") or "").strip()[:80],
        "grade": str(exam.get("grade") or "").strip()[:20],
        "subject": str(exam.get("subject") or "").strip()[:60],
        "term": str(exam.get("term") or "").strip()[:40],
        "date": str(exam.get("date") or "").strip()[:20],
        "class_names": class_names[:200],
        # self = 只给自己看；org = 本校老师按职务/任教范围可见（默认）
        "visibility": "self" if str(exam.get("visibility") or "").strip().lower() == "self" else "org",
        # 可选：上传时就挂到某个考试批次（月考/统考）；留空则尝试按 同校+同年级+同日期 自动认领
        "group_id": str(exam.get("group_id") or "").strip()[:40],
    }
    # 家长端「参考答案」：整份答案随成绩一起传（含解答题演算过程），
    # 只存题号/题型/满分/答案；show_answers=false 时清空云端那份。
    questions = []
    raw_q = exam.get("questions")
    if isinstance(raw_q, list):
        for it in raw_q[:_NOVA_MAX_QUESTIONS]:
            if not isinstance(it, dict):
                continue
            questions.append({
                "no": str(it.get("no") or "").strip()[:20],
                "kind": str(it.get("kind") or "").strip()[:20],
                "max": _nova_num(it.get("max")),
                "answer": str(it.get("answer") or "").strip()[:_NOVA_MAX_ANSWER_LEN],
            })
    e["show_answers"] = str(exam.get("show_answers", True)).strip().lower() not in ("", "0", "false", "no")
    e["questions"] = questions
    # 分班上传：带 scope_class 时只替换这个班的成绩（"" = 未分班），不带则整场覆盖
    if "scope_class" in exam:
        e["scope_class"] = str(exam.get("scope_class") or "").strip()[:60]
    raw = payload.get("students")
    if not isinstance(raw, list) or not raw:
        return None
    if len(raw) > _NOVA_MAX_STUDENTS:
        return None
    rows = []
    for s in raw:
        if not isinstance(s, dict):
            continue
        no = str(s.get("no") or "").strip()[:32]
        name = str(s.get("name") or "").strip()[:40]
        if not name and not no:
            continue
        detail = []
        d = s.get("detail")
        if isinstance(d, list):
            if len(d) > _NOVA_MAX_DETAIL:
                return None
            for it in d:
                if not isinstance(it, dict):
                    continue
                detail.append({
                    "q": str(it.get("q") or "").strip()[:20],
                    "label": str(it.get("label") or "").strip()[:80],
                    "score": _nova_num(it.get("score")),
                    "max": _nova_num(it.get("max")),
                    "note": str(it.get("note") or "").strip()[:200],
                })
        rows.append({
            "class_id": str(s.get("class_id") or "").strip()[:40],
            "class_name": str(s.get("class_name") or "").strip()[:60],
            "no": no,
            "name": name,
            "total": _nova_num(s.get("total")),
            "full": _nova_num(s.get("full")),
            "detail": detail,
        })
    if not rows:
        return None
    return {"exam": e, "students": rows}


def nova_scores_upload(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """上传一场考试的成绩（整体覆盖：重复上传=改成绩，版本号自增）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        clean = _nova_scores_clean(payload)
        if clean is None:
            return {"ok": False, "error": "invalid_scores"}
        e = clean["exam"]
        rows = clean["students"]
        answers = ""
        if e["show_answers"] and e["questions"]:
            answers = json.dumps(e["questions"], ensure_ascii=False, separators=(",", ":"))
        if len(json.dumps(rows, ensure_ascii=False).encode("utf-8")) + len(answers.encode("utf-8")) > _NOVA_MAX_PAYLOAD:
            return {"ok": False, "error": "scores_too_large"}
        eid = str(e["exam_id"])
        # 同一次考试被建成了两个本机场次（最典型：两个班分两次上传）时，云端只保留一场：
        # 同名 + 同日期 + 同科目 + 同年级 + 同一老师 → 沿用已有场次，避免家长端出现两个链接。
        dup = conn.execute(
            "SELECT exam_id FROM nova_exams "
            "WHERE user_no=? AND exam_id<>? AND name=? AND COALESCE(exam_date,'')=? "
            "AND COALESCE(subject,'')=? AND COALESCE(grade,'')=? "
            "ORDER BY updated_at DESC LIMIT 1",
            (int(user_no), eid, e["name"], e["date"], e["subject"], e["grade"]),
        ).fetchone()
        if dup and e.get("scope_class") is None:
            eid = str(dup[0])
        org = _nova_org_of(conn, user_no)
        vis = e.get("visibility") or "org"
        full = max((float(s["full"] or 0) for s in rows), default=0.0)
        t = now_iso()

        # 先把班级登记进校级目录：同校 + 同年级 + 同名 = 同一个班（跨电脑一致，不依赖本机 GUID）
        class_info: dict[str, dict] = {}
        for s in rows:
            cname = str(s["class_name"] or "").strip()
            grade = str(e["grade"] or "").strip() or _nova_grade_of_class(conn, org, s["class_id"], cname)
            cid = _nova_class_key(org, grade, cname, s["class_id"])
            info = class_info.setdefault(cid, {"class_id": cid, "class_name": cname, "grade": grade})
            if not info["grade"] and grade:
                info["grade"] = grade

        conn.execute("BEGIN IMMEDIATE;")
        # scope_class: None = 整场覆盖；"" = 只替换未分班；"2605" = 只替换这个班
        scope = e.get("scope_class")
        cur = conn.execute("SELECT ver, COALESCE(class_names,''), COALESCE(answers,'') FROM nova_exams WHERE user_no=? AND exam_id=?",
                           (int(user_no), eid))
        r = cur.fetchone()
        ver = (int(r[0] or 0) if r else 0) + 1
        # 这次没带答案（旧客户端 / 共享方案里没有答案）就保留云端已有的那份，不清空；
        # 老师明确关掉「家长端显示答案」时才会真正清空。
        if not answers and e["show_answers"] and r:
            answers = str(r[2] or "")
        # class_names 取并集：整场重传、分班上传、同一次考试归并到同一场都适用
        parts = [x.strip() for x in str((r[1] if r else "") or "").split("、") if x.strip()]
        for x in str(e["class_names"] or "").split("、"):
            x = x.strip()
            if x and x not in parts:
                parts.append(x)
        class_names = "、".join(parts)
        conn.execute(
            "INSERT OR REPLACE INTO nova_exams(user_no, exam_id, name, grade, subject, term, exam_date, class_names, student_count, ver, updated_at, org_code, owner_user_no, full_score, visibility, answers) "
            "VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
            (int(user_no), eid, e["name"], e["grade"], e["subject"], e["term"], e["date"], class_names,
             len(rows), ver, t, org, int(user_no), full, vis, answers),
        )
        # 先删后插（改分/删人不会留旧行）：按「本次带来的班级」逐班替换，
        # 两个班分两次传、或同一次考试归并成一场时，不会把另一个班已传好的成绩删掉。
        incoming = [scope] if scope is not None else sorted({str(s["class_name"] or "").strip() for s in rows})
        if incoming:
            marks_cls = ",".join(["?"] * len(incoming))
            conn.execute(
                f"DELETE FROM nova_scores WHERE user_no=? AND exam_id=? AND COALESCE(class_name,'') IN ({marks_cls})",
                (int(user_no), eid, *incoming),
            )
            conn.execute(
                f"DELETE FROM nova_exam_classes WHERE user_no=? AND exam_id=? AND COALESCE(class_name,'') IN ({marks_cls})",
                (int(user_no), eid, *incoming),
            )
        else:
            conn.execute("DELETE FROM nova_scores WHERE user_no=? AND exam_id=?", (int(user_no), eid))
            conn.execute("DELETE FROM nova_exam_classes WHERE user_no=? AND exam_id=?", (int(user_no), eid))

        for info in class_info.values():
            conn.execute(
                "INSERT OR IGNORE INTO nova_classes(org_code, class_id, grade, name, owner_user_no, created_at, updated_at) "
                "VALUES(?,?,?,?,?,?,?)",
                (org, info["class_id"], info["grade"], info["class_name"], int(user_no), t, t),
            )
            # 老目录里年级/班名可能是空的：这次带上了就补全（不覆盖已有值）
            conn.execute(
                "UPDATE nova_classes SET "
                "grade=CASE WHEN COALESCE(grade,'')='' THEN ? ELSE grade END, "
                "name=CASE WHEN COALESCE(name,'')='' THEN ? ELSE name END, updated_at=? "
                "WHERE org_code=? AND class_id=?",
                (info["grade"], info["class_name"], t, org, info["class_id"]),
            )
            conn.execute(
                "INSERT OR REPLACE INTO nova_exam_classes(user_no, exam_id, org_code, class_id, class_name, grade, created_at) "
                "VALUES(?,?,?,?,?,?,?)",
                (int(user_no), eid, org, info["class_id"], info["class_name"], info["grade"], t),
            )

        # R4：有校级名册的班，学生必须先在名册里；认不到的只存成绩，不再生成新的校级身份，
        # 避免"同一个孩子因为学号/姓名不一致变成两个人"。
        roster_by_name: dict[str, set[str]] = {}
        if org:
            try:
                from features.rosters import nova_roster_keys_by_class_name
                roster_by_name = nova_roster_keys_by_class_name(conn, org)
            except Exception:
                roster_by_name = {}
        not_in_roster: list[dict] = []

        for s in rows:
            cname = str(s["class_name"] or "").strip()
            grade = str(e["grade"] or "").strip() or _nova_grade_of_class(conn, org, s["class_id"], cname)
            cid = _nova_class_key(org, grade, cname, s["class_id"])
            local_key = _nova_student_key(user_no, cid, s["no"], s["name"])
            canon = _nova_org_student_key(org, grade, cid, cname, s["no"], s["name"])
            rset = roster_by_name.get(cname)
            in_roster = True
            if rset:
                in_roster = (("no:" + str(s["no"] or "").strip()) in rset) or \
                            (("name:" + str(s["name"] or "").strip()) in rset)
            if not in_roster:
                not_in_roster.append({"class_name": cname, "no": str(s["no"] or "").strip(),
                                      "name": str(s["name"] or "").strip()})
                canon = ""      # 不生成校级身份，家长端自然看不到；先补名册再重传即可
            conn.execute(
                "INSERT OR REPLACE INTO nova_scores(user_no, exam_id, student_key, class_id, org_student_key, "
                "class_name, no, name, total, full_score, detail, created_at) "
                "VALUES(?,?,?,?,?,?,?,?,?,?,?,?)",
                (int(user_no), eid, local_key, cid, canon, s["class_name"], s["no"], s["name"],
                 s["total"], s["full"], json.dumps(s["detail"], ensure_ascii=False, separators=(",", ":")), t),
            )
            conn.execute(
                "INSERT OR IGNORE INTO nova_students(student_key, user_no, class_id, class_name, no, name, "
                "created_at, updated_at, org_code, grade) VALUES(?,?,?,?,?,?,?,?,?,?)",
                (local_key, int(user_no), cid, s["class_name"], s["no"], s["name"], t, t, org, grade),
            )
            conn.execute(
                "UPDATE nova_students SET class_id=?, class_name=?, no=?, name=?, updated_at=?, org_code=?, grade=? "
                "WHERE student_key=? AND user_no=?",
                (cid, s["class_name"], s["no"], s["name"], t, org, grade, local_key, int(user_no)),
            )
            if not in_roster:
                continue
            conn.execute(
                "INSERT OR REPLACE INTO nova_student_links(user_no, local_key, org_code, student_key, updated_at) "
                "VALUES(?,?,?,?,?)", (int(user_no), local_key, org, canon, t),
            )
            conn.execute(
                "INSERT OR IGNORE INTO nova_org_students(org_code, student_key, class_id, grade, class_name, no, name, "
                "created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
                (org, canon, cid, grade, s["class_name"], s["no"], s["name"], t, t),
            )
            conn.execute(
                "UPDATE nova_org_students SET class_id=?, grade=?, class_name=?, no=?, name=?, updated_at=? "
                "WHERE org_code=? AND student_key=?",
                (cid, grade, s["class_name"], s["no"], s["name"], t, org, canon),
            )
        # 挂到考试批次（月考/统考）：显式指定优先；没指定时按 同校+同年级+同日期+本科目未被占用 自动认领
        attached = ""
        if org:
            want_gid = str(e.get("group_id") or "").strip()
            grp = None
            if want_gid:
                grp = conn.execute(
                    "SELECT group_id, COALESCE(grade,'') FROM nova_exam_groups WHERE group_id=? AND org_code=?",
                    (want_gid, org),
                ).fetchone()
            if grp is None and not want_gid and e["grade"] and e["date"] and e["subject"]:
                cand = conn.execute(
                    "SELECT g.group_id, COALESCE(g.grade,'') FROM nova_exam_groups g "
                    "WHERE g.org_code=? AND g.grade=? AND g.exam_date=? "
                    "AND NOT EXISTS (SELECT 1 FROM nova_exam_group_items i "
                    "                WHERE i.group_id=g.group_id AND i.subject=? AND i.exam_id<>?)",
                    (org, e["grade"], e["date"], e["subject"], eid),
                ).fetchall() or []
                if len(cand) == 1:
                    grp = cand[0]
            if grp is not None and (not str(grp[1] or "") or str(grp[1]) == str(e["grade"] or "")):
                conn.execute(
                    "INSERT OR REPLACE INTO nova_exam_group_items(group_id, exam_id, owner_user_no, subject, full_score, created_at) "
                    "VALUES(?,?,?,?,?,?)",
                    (str(grp[0]), eid, int(user_no), e["subject"], full, t),
                )
                conn.execute("UPDATE nova_exam_groups SET updated_at=? WHERE group_id=?", (t, str(grp[0])))
                attached = str(grp[0])

        # 分班上传只替换一个班：考试总人数按库里的合并结果算，避免显示成"只剩这个班"
        total_n = int((conn.execute(
            "SELECT COUNT(*) FROM nova_scores WHERE user_no=? AND exam_id=?", (int(user_no), eid)
        ).fetchone() or [0])[0] or 0)
        conn.execute("UPDATE nova_exams SET student_count=? WHERE user_no=? AND exam_id=?",
                     (total_n, int(user_no), eid))

        _audit_append(conn, f"user:{user_no}", str(ip or ""), "nova_scores_upload",
                      {"exam_id": eid, "students": len(rows), "ver": ver, "org": org,
                       "scope_class": scope, "not_in_roster": len(not_in_roster)})
        conn.commit()
        return {"ok": True, "exam_id": eid, "ver": ver, "student_count": total_n, "updated_at": t,
                "org_code": org, "classes": len(class_info), "full": full, "group_id": attached,
                "scope_class": scope,
                "not_in_roster": not_in_roster[:20],
                "not_in_roster_count": len(not_in_roster)}
    except Exception as ex:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(ex)[:200]}
    finally:
        conn.close()


def nova_scores_list(db_path: str, token: object, grade: object = "", subject: object = "",
                     class_id: object = "", teacher_no: object = 0) -> dict:
    """老师侧：我能看到的场次（本人 + 本校按职务/任教范围可以看的）。

    - 本人上传的：全部班级、可改；
    - 同校其他人的：按 备课组长 / 年级教学干事 / 教务干事 / 本人任教组合 过滤，只读。
    """
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        _nova_backfill_org(conn)
        scope = _nova_scope(conn, int(user_no))
        where, args = _nova_exam_scope_sql(scope)
        cur = conn.execute(
            f"SELECT {_NOVA_EXAM_COLS} FROM {_NOVA_EXAM_FROM} WHERE {where} "
            "ORDER BY COALESCE(e.exam_date,'') DESC, e.updated_at DESC LIMIT 2000",
            args,
        )
        rows = cur.fetchall() or []

        # 班级归属（按班筛选、以及前端显示"这场考了哪些班"）
        class_map: dict[str, list] = {}
        if scope["org"]:
            for r in conn.execute(
                "SELECT exam_id, class_id, COALESCE(class_name,'') FROM nova_exam_classes WHERE org_code=?",
                (scope["org"],),
            ):
                class_map.setdefault(str(r[0]), []).append((str(r[1]), str(r[2])))

        want_grade = str(grade or "").strip()
        want_subject = str(subject or "").strip()
        want_class = str(class_id or "").strip()
        want_teacher = int(teacher_no or 0)

        exams = []
        for r in rows:
            ex = _nova_exam_dict(r)
            access = _nova_access_of(scope, ex)
            if not access:
                continue
            if want_grade and ex["grade"] != want_grade:
                continue
            if want_subject and ex["subject"] != want_subject:
                continue
            if want_teacher and ex["owner"] != want_teacher:
                continue
            classes = class_map.get(ex["exam_id"], [])
            ex["mine"] = ex["owner"] == int(user_no)
            ex["access"] = access
            ex["can_edit"] = ex["mine"]
            ex["class_ids"] = [c[0] for c in classes]
            ex["class_list"] = [c[1] for c in classes if c[1]]
            exams.append(ex)

        # 同一次考试在两台电脑分别上传 → 合成一条（同名 + 同年级 + 同科目 + 同日期）
        groups: dict[tuple, list] = {}
        for ex in exams:
            key = (str(ex.get("org") or ""), str(ex.get("grade") or ""), str(ex.get("subject") or ""),
                   " ".join(str(ex.get("name") or "").split()), str(ex.get("date") or ""))
            groups.setdefault(key, []).append(ex)
        _ACCESS_RANK = {"owner": 6, "school": 5, "grade": 4, "lead": 3, "subject": 2, "head": 2, "class": 1, "": 0}
        merged_exams = []
        for group in groups.values():
            group.sort(key=lambda x: (1 if x["mine"] else 0, str(x["updated_at"] or "")), reverse=True)
            primary = dict(group[0])
            primary["exam_ids"] = [x["exam_id"] for x in group]
            primary["merged"] = len(group)
            primary["student_count"] = sum(int(x.get("student_count") or 0) for x in group)
            primary["class_ids"] = sorted({c for x in group for c in (x.get("class_ids") or [])})
            class_list = sorted({c for x in group for c in (x.get("class_list") or [])})
            if class_list:
                primary["class_list"] = class_list
                primary["class_names"] = "、".join(class_list)
            primary["mine"] = any(x["mine"] for x in group)
            primary["can_edit"] = primary["mine"]
            primary["access"] = max((x["access"] for x in group), key=lambda a: _ACCESS_RANK.get(a, 0))
            primary["updated_at"] = max(str(x.get("updated_at") or "") for x in group)
            primary["ver"] = max(int(x.get("ver") or 0) for x in group)
            if want_class and want_class not in set(primary["class_ids"]):
                continue
            merged_exams.append(primary)
        merged_exams.sort(key=lambda x: (str(x.get("date") or ""), str(x.get("updated_at") or "")), reverse=True)
        return {"ok": True, "exams": merged_exams, "org_code": scope["org"], "org_name": scope["org_name"]}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def _nova_pending_bind_code(conn: sqlite3.Connection, key: object, user_no: int) -> tuple[str, str, datetime] | None:
    """取这个学生手上仍有效、未被使用、未被作废的绑定码明文。

    0013 之前生成的码只有摘要、没有明文，无法再展示，视为不可复用（到期自然淘汰）。
    """
    cur = conn.execute(
        "SELECT COALESCE(code,''), COALESCE(expires_at,'') FROM nova_bind_codes "
        "WHERE student_key=? AND user_no=? AND used_at='' AND revoked=0 AND COALESCE(code,'')<>'' "
        "ORDER BY created_at DESC LIMIT 5",
        (str(key), int(user_no)),
    )
    now = datetime.now(timezone.utc)
    for code, exp in (cur.fetchall() or []):
        if not str(code or "").strip():
            continue
        dt = _parse_iso(str(exp or ""))
        if dt is None:
            continue
        if dt.tzinfo is None:
            dt = dt.replace(tzinfo=timezone.utc)
        if dt > now:
            return str(code), str(exp), dt
    return None


def _nova_roster_student_lookup(conn: sqlite3.Connection, user_no: int, org: str,
                                student_key: str) -> dict | None:
    """在自己上传的班级名册里找 student_key 对应的学生。

    用于「缺考 / 还没上传过成绩」的学生：名册里有这个人，老师就该能给他发家长码。
    返回 {student_key, no, name, class_name, class_id, grade}；找不到返回 None。
    """
    try:
        row = conn.execute("SELECT payload FROM class_rosters WHERE user_no=?", (int(user_no),)).fetchone()
        if not row:
            return None
        data = json.loads(str(row[0] or "") or "{}")
        classes = data.get("classes") if isinstance(data, dict) else None
        if not isinstance(classes, list):
            return None
        for c in classes:
            if not isinstance(c, dict):
                continue
            cid = str(c.get("id") or "").strip()
            cname = str(c.get("name") or "").strip()
            if not cid and not cname:
                continue
            grade = _nova_grade_of_class(conn, org, cid, cname)
            for s in (c.get("students") or []):
                if not isinstance(s, dict):
                    continue
                no = str(s.get("no") or "").strip()[:32]
                name = str(s.get("name") or "").strip()[:40]
                if not no and not name:
                    continue
                canon = _nova_org_student_key(org, grade, cid, cname, no, name)
                if canon == str(student_key or ""):
                    return {
                        "student_key": canon, "no": no, "name": name,
                        "class_name": cname, "class_id": cid, "grade": grade,
                    }
        return None
    except Exception:
        return None


def _nova_can_issue_code(conn: sqlite3.Connection, user_no: int, org: str, student_key: str) -> bool:
    """能否给这个学生发码：本班任课/班主任、年级或校级教务、学校管理员。

    用于「不是自己上传过成绩的学生」——班主任统一发码时，班里大部分学生都不是他上传的。
    """
    try:
        role_row = conn.execute(
            "SELECT COALESCE(role,'user') FROM users WHERE user_no=?", (int(user_no),)
        ).fetchone()
        if str((role_row or ["user"])[0]).strip().lower() in ("admin", "superadmin"):
            return True
        row = conn.execute(
            "SELECT COALESCE(class_id,''), COALESCE(class_name,''), COALESCE(grade,'') "
            "FROM nova_org_students WHERE org_code=? AND student_key=?",
            (org, student_key),
        ).fetchone()
        if not row:
            row = conn.execute(
                "SELECT COALESCE(class_id,''), COALESCE(class_name,''), COALESCE(grade,'') "
                "FROM nova_org_students WHERE student_key=? LIMIT 1",
                (student_key,),
            ).fetchone()
        if not row:
            return False
        cid, cname, grade = str(row[0] or ""), str(row[1] or ""), str(row[2] or "")
        for r in conn.execute(
            "SELECT COALESCE(role,''), COALESCE(grade,'') FROM nova_org_roles WHERE user_no=? AND org_code=?",
            (int(user_no), org),
        ).fetchall() or []:
            rl, rg = str(r[0] or ""), str(r[1] or "")
            if rl == "school_admin":
                return True
            if rl == "grade_admin" and rg and (not grade or rg == grade):
                return True
        return bool(conn.execute(
            "SELECT 1 FROM nova_class_teachers WHERE org_code=? AND user_no=? "
            "AND (class_id=? OR (?<>'' AND class_name=?)) LIMIT 1",
            (org, int(user_no), cid, cname, cname),
        ).fetchone())
    except Exception:
        return False


def nova_scores_bindcode(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """老师侧：给某个学生生成家长绑定码（明文存库，便于窗口重开/补打条子时复用）。

    同一个学生同时只保留一个有效码：
    - 默认**复用**手上还没被使用的码（不会因为重新打开窗口就把旧条子作废）；
    - 只有显式 force_new=true（家长丢了条子、怀疑泄露）才作废旧码并生成新的。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        p = payload if isinstance(payload, dict) else {}
        org = _nova_org_of(conn, user_no)
        stu = p.get("student")
        if isinstance(stu, dict):
            # 老客户端只给班 id/班名 + 学号：按校级学生身份算 key（和上传时同一口径）
            cname = str(stu.get("class_name") or "").strip()
            grade = _nova_grade_of_class(conn, org, stu.get("class_id"), cname)
            cid = _nova_class_key(org, grade, cname, stu.get("class_id"))
            key = _nova_org_student_key(org, grade, cid, cname, stu.get("no"), stu.get("name"))
        elif str(p.get("student_key") or "").strip():
            key = str(p.get("student_key")).strip()[:64]
        else:
            return {"ok": False, "error": "missing_student"}
        # 只能给"自己名下、确实上传过成绩"的学生发码（不能凭空编一个学生）。
        # 先按校级 key 找，再按迁移前的本机 key 兜底（老数据）。
        row = conn.execute(
            "SELECT no, name, class_name FROM nova_org_students WHERE org_code=? AND student_key=?",
            (org, key),
        ).fetchone()
        if not row and isinstance(stu, dict):
            # 老客户端只给了本机班 id：按 学号+姓名 找到这个学生，再把 key 换成校级身份
            row2 = conn.execute(
                "SELECT student_key, no, name, class_name FROM nova_students "
                "WHERE user_no=? AND COALESCE(no,'')=? AND COALESCE(name,'')=? LIMIT 1",
                (int(user_no), str(stu.get("no") or "").strip(), str(stu.get("name") or "").strip()),
            ).fetchone()
            if row2:
                link = conn.execute(
                    "SELECT student_key FROM nova_student_links WHERE user_no=? AND local_key=?",
                    (int(user_no), str(row2[0] or "")),
                ).fetchone()
                key = str((link or [""])[0] or row2[0] or "")
                row = (row2[1], row2[2], row2[3])
        if not row:
            row = conn.execute(
                "SELECT no, name, class_name FROM nova_students WHERE student_key=? AND user_no=?",
                (key, int(user_no)),
            ).fetchone()
        if not row:
            for local_key in _nova_key_set(conn, key, org):
                row = conn.execute(
                    "SELECT no, name, class_name FROM nova_students WHERE student_key=? AND user_no=?",
                    (local_key, int(user_no)),
                ).fetchone()
                if row:
                    break
        if not row:
            # 不是自己上传过的学生：本班任课/班主任、教务、管理员仍可发（班主任统一发全班码靠这条）
            org_row = conn.execute(
                "SELECT no, name, class_name FROM nova_org_students WHERE org_code=? AND student_key=?",
                (org, key),
            ).fetchone()
            if not org_row:
                org_row = conn.execute(
                    "SELECT no, name, class_name FROM nova_org_students WHERE student_key=? LIMIT 1",
                    (key,),
                ).fetchone()
            if org_row and (_nova_can_issue_code(conn, int(user_no), org, key)
                            or _nova_roster_student_lookup(conn, int(user_no), org, key)):
                row = org_row
        if not row:
            # 缺考 / 没上传过成绩的学生：自己上传的名册里有这个人，就按名册补一条校级身份再发码
            own = _nova_roster_student_lookup(conn, int(user_no), org, key)
            if own:
                t = now_iso()
                conn.execute(
                    "INSERT OR IGNORE INTO nova_org_students(org_code, student_key, class_id, grade, "
                    "class_name, no, name, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?)",
                    (org, own["student_key"], own["class_id"], own["grade"],
                     own["class_name"], own["no"], own["name"], t, t),
                )
                conn.execute(
                    "UPDATE nova_org_students SET class_id=?, grade=?, class_name=?, no=?, name=?, updated_at=? "
                    "WHERE org_code=? AND student_key=?",
                    (own["class_id"], own["grade"], own["class_name"], own["no"], own["name"], t,
                     org, own["student_key"]),
                )
                conn.commit()
                row = (own["no"], own["name"], own["class_name"])
        if not row:
            return {"ok": False, "error": "unknown_student"}
        # 每个学生最多 3 个可查看账号（老师发的码 + 家长邀请合计）：满了就不再发新码
        if _nova_student_parent_count(conn, key) >= _NOVA_MAX_PARENTS_PER_STUDENT:
            return {"ok": False, "error": "student_full", "limit": _NOVA_MAX_PARENTS_PER_STUDENT}
        # 手上已有可用码：直接还给他（重开窗口、补打条子都不用换码）
        if not bool(p.get("force_new")):
            pending = _nova_pending_bind_code(conn, key, int(user_no))
            if pending:
                code0, exp0, dt0 = pending
                return {
                    "ok": True, "code": code0, "student_key": key, "expires_at": exp0,
                    "expires_days": max(0, int((dt0 - datetime.now(timezone.utc)).total_seconds() // 86400)),
                    "reused": True,
                    "student": {"no": str(row[0] or ""), "name": str(row[1] or ""), "class_name": str(row[2] or "")},
                }
        days = _nova_clamp_int(p.get("expires_days"), 1, 90, _NOVA_BIND_CODE_DAYS)
        code = _nova_new_code()
        t = now_iso()
        exp = (datetime.now(timezone.utc) + timedelta(days=days)).isoformat()
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute("UPDATE nova_bind_codes SET revoked=1 WHERE student_key=? AND used_at='' AND revoked=0", (key,))
        conn.execute(
            "INSERT OR REPLACE INTO nova_bind_codes(code_hash, student_key, user_no, created_at, expires_at, used_at, used_by, revoked, note, code) "
            "VALUES(?,?,?,?,?,?,?,?,?,?)",
            (_nova_code_hash(code), key, int(user_no), t, exp, "", 0, 0, str(p.get("note") or "").strip()[:60], code),
        )
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "nova_bindcode_new",
                      {"student_key": key, "days": days, "reused": 0})
        conn.commit()
        return {
            "ok": True, "code": code, "student_key": key, "expires_at": exp, "expires_days": days,
            "reused": False,
            "student": {"no": str(row[0] or ""), "name": str(row[1] or ""), "class_name": str(row[2] or "")},
        }
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def _nova_can_batch_codes(conn: sqlite3.Connection, user_no: int, org: str, student_key: str) -> bool:
    """批量发码（打印全班条子）的权限：班主任、校级/年级教务、学校管理员。

    过渡期：这个班还没设班主任时，任课老师仍可批量发（现在测试阶段就是这样）；
    一旦设了班主任，就只由班主任统一发，任课老师只能给单个学生补一张。
    """
    try:
        role_row = conn.execute(
            "SELECT COALESCE(role,'user') FROM users WHERE user_no=?", (int(user_no),)
        ).fetchone()
        if str((role_row or ["user"])[0]).strip().lower() in ("admin", "superadmin"):
            return True
        row = conn.execute(
            "SELECT COALESCE(class_id,''), COALESCE(class_name,''), COALESCE(grade,'') "
            "FROM nova_org_students WHERE org_code=? AND student_key=?",
            (org, student_key),
        ).fetchone()
        if not row:
            # 老数据（上传时学校尚未建组织，org_code 为空）兜底：按学生 key 直接找
            row = conn.execute(
                "SELECT COALESCE(class_id,''), COALESCE(class_name,''), COALESCE(grade,'') "
                "FROM nova_org_students WHERE student_key=? LIMIT 1",
                (student_key,),
            ).fetchone()
        if not row:
            return True                      # 认不出班级（老数据）时不拦，避免发不出码
        cid, cname, grade = str(row[0] or ""), str(row[1] or ""), str(row[2] or "")
        for r in conn.execute(
            "SELECT COALESCE(role,''), COALESCE(grade,'') FROM nova_org_roles WHERE user_no=? AND org_code=?",
            (int(user_no), org),
        ).fetchall() or []:
            rl, rg = str(r[0] or ""), str(r[1] or "")
            if rl == "school_admin":
                return True
            if rl == "grade_admin" and rg and (not grade or rg == grade):
                return True
        if conn.execute(
            "SELECT 1 FROM nova_class_teachers WHERE org_code=? AND user_no=? AND COALESCE(subject,'')='' "
            "AND (class_id=? OR (?<>'' AND class_name=?)) LIMIT 1",
            (org, int(user_no), cid, cname, cname),
        ).fetchone():
            return True
        any_head = conn.execute(
            "SELECT 1 FROM nova_class_teachers WHERE org_code=? AND COALESCE(subject,'')='' "
            "AND (class_id=? OR (?<>'' AND class_name=?)) LIMIT 1",
            (org, cid, cname, cname),
        ).fetchone()
        return not any_head
    except Exception:
        return True


def nova_scores_bindcodes(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """批量取码：一次给多个学生拿绑定码（默认复用已有的，不换码），供批量查看/打印。

    payload: { student_keys: [...], expires_days?, force_new? }
    权限：班主任 / 校级或年级教务 / 学校管理员；任课老师只能单个补发（走 /nova/scores/bindcode）。
    """
    p = payload if isinstance(payload, dict) else {}
    raw = p.get("student_keys") or p.get("students") or []
    if not isinstance(raw, list):
        return {"ok": False, "error": "missing_student"}
    keys = []
    for k in raw:
        s = str(k or "").strip()[:64]
        if s and s not in keys:
            keys.append(s)
    keys = keys[:200]
    if not keys:
        return {"ok": False, "error": "missing_student"}

    denied: list[str] = []
    check_conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(check_conn)
        user_no, err = _campus_guard(check_conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        org = _nova_org_of(check_conn, user_no)
        for k in keys:
            if not _nova_can_batch_codes(check_conn, int(user_no), org, k):
                denied.append(k)
    finally:
        check_conn.close()

    items = []
    for k in keys:
        if k in denied:
            items.append({"student_key": k, "ok": False, "error": "need_head_teacher"})
            continue
        one: dict = {"student_key": k}
        if p.get("expires_days"):
            one["expires_days"] = p.get("expires_days")
        if bool(p.get("force_new")):
            one["force_new"] = True
        res = nova_scores_bindcode(db_path, token, one, ip)
        res = dict(res or {})
        res.setdefault("student_key", k)
        items.append(res)
    ok_n = len([x for x in items if x.get("ok")])
    return {
        "ok": True, "count": ok_n, "failed": len(items) - ok_n, "denied": len(denied),
        "message": ("这个班已设班主任，家长码由班主任统一发放（任课老师可单个补发）" if denied else ""),
        "items": items,
    }


def nova_scores_bindings(db_path: str, token: object, exam_id: object) -> dict:
    """老师侧：某场次里每个学生的绑定情况（几个家长已绑 / 有没有待用的绑定码）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        eid = str(exam_id or "").strip()
        if not eid:
            return {"ok": False, "error": "missing_exam"}
        cur = conn.execute(
            "SELECT student_key, COALESCE(org_student_key,''), no, name, class_name FROM nova_scores "
            "WHERE user_no=? AND exam_id=? ORDER BY class_name ASC, no ASC",
            (int(user_no), eid),
        )
        base = []
        for r in (cur.fetchall() or []):
            local_key = str(r[0] or "")
            canon = str(r[1] or "") or local_key
            base.append({
                "student_key": canon, "score_key": local_key,
                "no": str(r[2] or ""), "name": str(r[3] or ""), "class_name": str(r[4] or ""),
                "parents": 0, "pending_codes": 0,
            })
        now = datetime.now(timezone.utc)
        for it in base:
            keys = _nova_key_set(conn, it["student_key"]) or [it["student_key"]]
            marks = ",".join(["?"] * len(keys))
            cur = conn.execute(
                f"SELECT COUNT(DISTINCT parent_user_no) FROM nova_parent_students WHERE student_key IN ({marks})",
                tuple(keys),
            )
            it["parents"] = int((cur.fetchone() or [0])[0] or 0)
            cur = conn.execute(
                f"SELECT COALESCE(code,''), COALESCE(expires_at,'') FROM nova_bind_codes "
                f"WHERE used_at='' AND revoked=0 AND student_key IN ({marks}) ORDER BY created_at DESC",
                tuple(keys),
            )
            for code0, exp0 in (cur.fetchall() or []):
                dt = _parse_iso(str(exp0 or ""))
                if dt is not None:
                    if dt.tzinfo is None:
                        dt = dt.replace(tzinfo=timezone.utc)
                    if dt > now:
                        it["pending_codes"] = 1
                        # 码已明文存库（0013 起）：列表可以直接展示/补打，不用重新生成
                        it["pending_code"] = str(code0 or "")
                        it["pending_expires_at"] = str(exp0 or "")
                        break
        return {"ok": True, "exam_id": eid, "items": base,
                "parent_limit": _NOVA_MAX_PARENTS_PER_STUDENT}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


# ──────────────────────────── 老师侧：看板 / 明细 / 历次 ────────────────────────────

def _nova_rate(score: float, full: float) -> float:
    return round(score / full * 100.0, 1) if full > 0 else 0.0


def _nova_suggest(rate: float, worst: list, trend: float | None, is_class: bool) -> list[str]:
    """按得分率/最弱题/趋势给几句可执行建议（规则明确，不做玄学）。"""
    out: list[str] = []
    if is_class:
        if rate >= 85:
            out.append("整体掌握很好，可把讲评时间放在个别失分题与拓展题上。")
        elif rate >= 70:
            out.append("整体处于中等偏上，建议按题号集中讲评得分率最低的几道题。")
        elif rate >= 50:
            out.append("整体基础尚可但中档题失分明显，建议按题型做专项训练。")
        else:
            out.append("整体得分率偏低，建议先回归课本与基础题型，减少难题训练比重。")
        if worst:
            names = "、".join(w["no"] for w in worst[:3])
            out.append(f"得分率最低的是第 {names} 题，建议课堂重点讲评并布置同类练习。")
    else:
        if rate >= 90:
            out.append("这次发挥很稳，保持当前节奏即可，可适当挑战拓展题。")
        elif rate >= 75:
            out.append("基础扎实，建议把错题按知识点归类，重点补中档题。")
        elif rate >= 60:
            out.append("基础题能拿分，中档题失分较多，建议每周固定复盘错题。")
        else:
            out.append("本次失分较多，建议先回归课本例题，把基础题做到不丢分。")
        if worst:
            names = "、".join(w["no"] for w in worst[:3])
            out.append(f"失分集中在第 {names} 题，建议对照参考答案重新做一遍并请老师面批。")
    if trend is not None:
        if trend >= 5:
            out.append(f"对比上次考试提升了 {trend:.1f} 分，继续保持。")
        elif trend <= -5:
            out.append(f"对比上次考试下降了 {abs(trend):.1f} 分，建议复盘这次的时间分配与审题。")
        else:
            out.append(f"与上次考试基本持平（{trend:+.1f} 分），可从小题正确率上找突破。")
    return out


def _nova_scores_questions(students: list) -> list:
    """按题号汇总全班的得分率（用于宏观分析）。"""
    agg: dict[str, dict] = {}
    for s in students:
        for d in s["detail"]:
            q = str(d.get("q") or "")
            if not q:
                continue
            it = agg.setdefault(q, {"no": q, "label": str(d.get("label") or ""), "max": 0.0, "sum": 0.0, "n": 0})
            it["max"] = max(it["max"], float(d.get("max") or 0))
            it["sum"] += float(d.get("score") or 0)
            it["n"] += 1
    out = []
    for it in agg.values():
        full = it["max"] * it["n"]
        out.append({
            "no": it["no"], "label": it["label"], "max": round(it["max"], 2),
            "avg": round(it["sum"] / it["n"], 2) if it["n"] else 0.0,
            "rate": _nova_rate(it["sum"], full),
        })
    out.sort(key=lambda x: x["rate"])
    return out


def nova_scores_exam_detail(db_path: str, token: object, exam_id: object,
                            sort: object = "", order: object = "", tie: object = "") -> dict:
    """老师侧：一场考试的明细 + 班级宏观统计 + 题目得分率 + 建议。

    可见范围由职务决定（见 `_nova_access_of`）：
    - owner / school / grade / lead：看全部班级的每生明细；
    - subject（同年级同科目但只是任课老师）：全班汇总照看，每生明细只给自己的班。

    排序：sort 主键（total/rate/no/name/class），order=asc|desc，
    tie 为同位分键（逗号分隔，如 `no,name`），名次始终按分数算，不受排序影响。
    """
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        eid = str(exam_id or "").strip()
        if not eid:
            return {"ok": False, "error": "missing_exam"}
        _nova_backfill_org(conn)
        scope = _nova_scope(conn, int(user_no))

        cur = conn.execute(
            f"SELECT {_NOVA_EXAM_COLS} FROM {_NOVA_EXAM_FROM} WHERE e.exam_id=?", (eid,)
        )
        exam: dict | None = None
        access = ""
        for r in (cur.fetchall() or []):
            ex = _nova_exam_dict(r)
            a = _nova_access_of(scope, ex)
            if not a:
                continue
            if exam is None or a == "owner":
                exam, access = ex, a
            if a == "owner":
                break
        if exam is None:
            return {"ok": False, "error": "exam_not_found"}

        # ── 同一次考试在两台电脑分别阅卷上传时自动合并 ─────────────────
        # 判据：同校 + 同年级 + 同科目 + 同日期 + 名称（忽略多余空格）。
        # 这样 A 机传 2605、B 机传 2602 时，老师看到的是一场考试里的两个班。
        def _norm_name(v: object) -> str:
            return " ".join(str(v or "").split())

        school_key = (str(exam.get("org") or ""), str(exam.get("grade") or ""),
                      str(exam.get("subject") or ""), _norm_name(exam.get("name")),
                      str(exam.get("date") or ""))
        members = [(exam, access)]
        try:
            cur = conn.execute(
                f"SELECT {_NOVA_EXAM_COLS} FROM {_NOVA_EXAM_FROM} "
                "WHERE COALESCE(e.org_code,'')=? AND COALESCE(e.grade,'')=? AND COALESCE(e.subject,'')=? "
                "AND COALESCE(e.exam_date,'')=? AND e.exam_id<>?",
                (school_key[0], school_key[1], school_key[2], school_key[4], eid),
            )
            for r in (cur.fetchall() or []):
                ex = _nova_exam_dict(r)
                if _norm_name(ex.get("name")) != school_key[3]:
                    continue
                a = _nova_access_of(scope, ex)
                if a:
                    members.append((ex, a))
        except Exception:
            pass

        _ACCESS_RANK = {"owner": 6, "school": 5, "grade": 4, "lead": 3, "subject": 2, "head": 2, "class": 1, "": 0}
        members.sort(key=lambda m: (1 if m[0]["owner"] == int(user_no) else 0,
                                    str(m[0]["updated_at"] or "")), reverse=True)
        exam, access = members[0]
        member_ids = [str(m[0]["exam_id"]) for m in members]
        access = max((a for _, a in members), key=lambda a: _ACCESS_RANK.get(a, 0))
        can_edit = any(int(m[0]["owner"] or 0) == int(user_no) for m in members)

        # 合并各场成绩：同一学生（校级身份）只保留最近一次上传
        merged_rows: dict[str, dict] = {}
        for ex, _a in sorted(members, key=lambda m: str(m[0]["updated_at"] or "")):
            ex_owner = int(ex["owner"] or user_no)
            cur = conn.execute(
                "SELECT student_key, COALESCE(org_student_key,''), COALESCE(class_id,''), COALESCE(class_name,''), "
                "COALESCE(no,''), COALESCE(name,''), total, full_score, COALESCE(detail,'') FROM nova_scores "
                "WHERE user_no=? AND exam_id=? ORDER BY class_name ASC, no ASC",
                (ex_owner, str(ex["exam_id"])),
            )
            for s in (cur.fetchall() or []):
                try:
                    detail = json.loads(str(s[8] or "") or "[]")
                except Exception:
                    detail = []
                local_key = str(s[0] or "")
                canon = str(s[1] or "") or local_key
                total = float(s[6] or 0)
                full = float(s[7] or 0)
                merged_rows[canon] = {
                    "student_key": canon,        # 校级身份：历次成绩/家长绑定用它
                    "score_key": local_key,      # 本机 key：批改图按它存
                    "exam_id": str(ex["exam_id"]),  # 这条成绩来自哪一场（批改图要用它）
                    "class_id": str(s[2] or ""), "class_name": str(s[3] or ""),
                    "no": str(s[4] or ""), "name": str(s[5] or ""),
                    "grade": str(exam.get("grade") or ""),
                    "total": total, "full": full, "rate": _nova_rate(total, full),
                    "detail": detail if isinstance(detail, list) else [],
                }
        students = sorted(merged_rows.values(), key=lambda x: (x["class_name"], _nova_natural_key(x["no"])))

        # 本场云端批改图：张数 + 每名学生有哪几页（手机/电脑据此显示「图」并翻页）
        archive_total = 0
        pages_map: dict[str, list] = {}
        try:
            marks = ",".join(["?"] * len(member_ids))
            img_rows = conn.execute(
                f"SELECT exam_id, student_key, page_no FROM nova_exam_images WHERE exam_id IN ({marks})",
                member_ids,
            ).fetchall() or []
            archive_total = len(img_rows)
            cache: dict[str, list] = {}
            for r in img_rows:
                k = str(r[1] or "")
                if k not in cache:
                    cache[k] = [x for x in _nova_key_set(conn, k) if x] or [k]
                for kk in cache[k]:
                    lst = pages_map.setdefault(kk, [])
                    p = int(r[2] or 1)
                    if p not in lst:
                        lst.append(p)
        except Exception:
            archive_total, pages_map = 0, {}
        for s in students:
            pages = pages_map.get(s["student_key"]) or pages_map.get(s["score_key"]) or []
            s["archive_pages"] = sorted(pages)

        # 班级统计 + 班内排名
        by_class: dict[str, list] = {}
        for s in students:
            by_class.setdefault(s["class_name"], []).append(s)
        classes = []
        for cname, rows in by_class.items():
            ordered = sorted(rows, key=lambda x: x["total"], reverse=True)
            for i, s in enumerate(ordered):
                s["rank"] = i + 1
                s["class_count"] = len(ordered)
            totals = [x["total"] for x in rows]
            full = rows[0]["full"] if rows else 0
            avg = sum(totals) / len(totals) if totals else 0
            classes.append({
                "class_name": cname,
                "class_id": rows[0].get("class_id", "") if rows else "",
                "count": len(rows),
                "avg": round(avg, 2),
                "rate": _nova_rate(avg, full),
                "max": round(max(totals), 2) if totals else 0,
                "min": round(min(totals), 2) if totals else 0,
                "pass_rate": round(len([t for t in totals if full > 0 and t >= full * 0.6]) / len(totals) * 100, 1) if totals else 0,
                "excellent_rate": round(len([t for t in totals if full > 0 and t >= full * 0.85]) / len(totals) * 100, 1) if totals else 0,
            })
        classes.sort(key=lambda x: x["class_name"])
        questions = _nova_scores_questions(students)
        worst = [q for q in questions if q["rate"] < 90][:5]
        overall_avg = round(sum(s["total"] for s in students) / len(students), 2) if students else 0
        overall_full = students[0]["full"] if students else 0
        suggestions = _nova_suggest(_nova_rate(overall_avg, overall_full), worst, None, True)

        # 本场同年级名次：按本场全部参考学生算（并列同名次），不受下面的明细裁剪与排序影响
        grade_count = len(students)
        _nova_rank_by(students, lambda x: x["total"])
        for s in students:
            s["grade_rank"] = s.pop("_rank", 0)
            s["grade_count"] = grade_count

        full_detail = access in _NOVA_ACCESS_FULL
        if not full_detail:
            mine = scope.get("classes") or {}
            allowed_ids = set(mine.keys())
            allowed_names: set[str] = set()
            eg = str(exam.get("grade") or "")
            es = str(exam.get("subject") or "")
            # 班主任：本班全部科目；班级任课：本班 + 本科目
            for g, cn, cid in (scope.get("head_classes") or set()):
                if g == eg:
                    allowed_names.add(cn)
                    if cid:
                        allowed_ids.add(cid)
            for g, s, cn, cid in (scope.get("class_subjects") or set()):
                if g == eg and s == es:
                    allowed_names.add(cn)
                    if cid:
                        allowed_ids.add(cid)
            students = [s for s in students if s["class_id"] in allowed_ids or s["class_name"] in allowed_names]

        students, used_keys = _nova_sort_rows(students, sort, order, tie, _NOVA_SORT_BASE)

        exam_out = {k: v for k, v in exam.items() if k not in ("org",)}
        exam_out["mine"] = any(int(m[0]["owner"] or 0) == int(user_no) for m in members)
        exam_out["owner_name"] = exam["owner_name"] or ("我" if exam["owner"] == int(user_no) else "同事")
        exam_out["exam_ids"] = member_ids
        exam_out["merged"] = len(member_ids)
        exam_out["student_count"] = len(students)
        class_names = sorted({s["class_name"] for s in students if s["class_name"]})
        if class_names:
            exam_out["class_names"] = "、".join(class_names)
        return {
            "ok": True, "exam": exam_out, "students": students,
            "sort": used_keys[0] if used_keys else "total", "sort_keys": used_keys,
            "rank_scope": "exam", "archive_count": archive_total,
            "classes": classes, "questions": questions,
            "access": access, "can_edit": can_edit,
            "detail_limited": not full_detail,
            "my_classes": list((scope.get("classes") or {}).values()),
            "overall": {"avg": overall_avg, "full": overall_full, "rate": _nova_rate(overall_avg, overall_full)},
            "suggestions": suggestions,
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_scores_student_history(db_path: str, token: object, student_key: object) -> dict:
    """老师侧：某个学生的历次考试（按日期正序），并给出趋势建议。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        key = str(student_key or "").strip()
        if not key:
            return {"ok": False, "error": "missing_student"}
        _nova_backfill_org(conn)
        scope = _nova_scope(conn, int(user_no))

        srow = conn.execute(
            "SELECT COALESCE(no,''), COALESCE(name,''), COALESCE(class_name,'') FROM nova_org_students "
            "WHERE org_code=? AND student_key=?",
            (scope["org"], key),
        ).fetchone()
        keys = _nova_key_set(conn, key, scope["org"]) or [key]
        if not srow:
            srow = conn.execute(
                "SELECT COALESCE(no,''), COALESCE(name,''), COALESCE(class_name,'') FROM nova_students "
                "WHERE student_key=? AND user_no=?",
                (key, int(user_no)),
            ).fetchone()
        if not srow:
            for local_key in keys:
                srow = conn.execute(
                    "SELECT COALESCE(no,''), COALESCE(name,''), COALESCE(class_name,'') FROM nova_students "
                    "WHERE student_key=?",
                    (local_key,),
                ).fetchone()
                if srow:
                    break
        if not srow:
            return {"ok": False, "error": "unknown_student"}

        marks = ",".join(["?"] * len(keys))
        cur = conn.execute(
            "SELECT sc.exam_id, COALESCE(e.name,''), COALESCE(e.subject,''), COALESCE(e.grade,''), "
            "COALESCE(e.exam_date,''), COALESCE(sc.class_name,''), sc.total, sc.full_score, COALESCE(sc.detail,''), "
            "COALESCE(e.org_code,''), COALESCE(e.owner_user_no, e.user_no), COALESCE(e.visibility,'org') "
            "FROM nova_scores sc LEFT JOIN nova_exams e ON e.user_no = sc.user_no AND e.exam_id = sc.exam_id "
            f"WHERE sc.student_key IN ({marks}) "
            "ORDER BY COALESCE(e.exam_date,'') ASC, COALESCE(sc.created_at,'') ASC",
            tuple(keys),
        )
        exams = []
        for r in (cur.fetchall() or []):
            meta = {"org": str(r[9] or ""), "owner": int(r[10] or 0),
                    "grade": str(r[3] or ""), "subject": str(r[2] or ""),
                    "visibility": str(r[11] or "org")}
            if not _nova_access_of(scope, meta):
                continue
            try:
                detail = json.loads(str(r[8] or "") or "[]")
            except Exception:
                detail = []
            exams.append({
                "exam_id": str(r[0] or ""), "name": str(r[1] or ""), "subject": str(r[2] or ""),
                "grade": str(r[3] or ""), "date": str(r[4] or ""), "class_name": str(r[5] or ""),
                "total": float(r[6] or 0), "full": float(r[7] or 0),
                "detail": detail if isinstance(detail, list) else [],
            })
        for e in exams:
            e["rate"] = _nova_rate(e["total"], e["full"])
        trend = None
        if len(exams) >= 2:
            trend = round(exams[-1]["rate"] - exams[-2]["rate"], 1)
        latest = exams[-1] if exams else None
        worst = []
        if latest:
            worst = [{"no": str(d.get("q") or ""), "rate": _nova_rate(float(d.get("score") or 0), float(d.get("max") or 0))}
                     for d in latest["detail"]]
            worst = sorted([w for w in worst if w["no"]], key=lambda x: x["rate"])[:3]
        return {
            "ok": True,
            "student": {"student_key": key, "no": str(srow[0] or ""), "name": str(srow[1] or ""),
                        "class_name": str(srow[2] or "")},
            "exams": exams, "trend": trend,
            "suggestions": _nova_suggest(latest["rate"] if latest else 0, worst, trend, False),
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


# ──────────────────────────── 家长侧 ────────────────────────────

def _nova_masked_phone(phone: object) -> str:
    """家长手机号只露前 3 后 4，家人列表里够认出是谁即可。"""
    p = str(phone or "").strip()
    if len(p) < 7:
        return p
    return p[:3] + "****" + p[-4:]


def _nova_student_parent_count(conn: sqlite3.Connection, student_key: object) -> int:
    """某个学生已经绑了几个可查看账号（老师发的码 + 家长邀请合计）。
    校级身份和迁移前的本机 key 一起算，避免同一孩子被算成两个名额。"""
    keys = _nova_key_set(conn, str(student_key or ""))
    if not keys:
        return 0
    marks = ",".join(["?"] * len(keys))
    cur = conn.execute(
        f"SELECT COUNT(DISTINCT parent_user_no) FROM nova_parent_students WHERE student_key IN ({marks})",
        tuple(keys),
    )
    return int((cur.fetchone() or [0])[0] or 0)


def _nova_parent_members(conn: sqlite3.Connection, student_key: str, me_user_no: int,
                         mask: bool = True) -> list:
    """某个学生的家人列表（默认手机号脱敏；老师端传 mask=False 显示完整号码）。"""
    keys = _nova_key_set(conn, str(student_key or "")) or [str(student_key or "")]
    marks = ",".join(["?"] * len(keys))
    cur = conn.execute(
        "SELECT ps.parent_user_no, COALESCE(u.real_name,''), COALESCE(u.phone,''), "
        "COALESCE(ps.created_at,''), COALESCE(ps.invited_by,0) "
        "FROM nova_parent_students ps LEFT JOIN users u ON u.user_no = ps.parent_user_no "
        f"WHERE ps.student_key IN ({marks}) "
        "ORDER BY COALESCE(ps.created_at,'') ASC, ps.parent_user_no ASC",
        tuple(keys),
    )
    me = int(me_user_no)
    out = []
    for r in (cur.fetchall() or []):
        uid = int(r[0] or 0)
        inv = int(r[4] or 0)
        out.append({
            "user_no": uid,
            "name": str(r[1] or ""),
            "phone_masked": (_nova_masked_phone(r[2]) if mask else str(r[2] or "").strip()),
            "created_at": str(r[3] or ""),
            "is_me": uid == me,
            "invited_by_me": inv != 0 and inv == me,
            "invited_by_teacher": inv == 0,
        })
    return out


def _nova_family_payload(conn: sqlite3.Connection, student_key: str, me_user_no: int,
                         mask: bool = True) -> dict:
    members = _nova_parent_members(conn, student_key, me_user_no, mask)
    used = len(members)
    limit = _NOVA_MAX_PARENTS_PER_STUDENT
    return {
        "ok": True,
        "student_key": str(student_key),
        "members": members,
        "used": used,
        "limit": limit,
        "remaining": max(0, limit - used),
        "can_invite": used < limit,
        "invite_days": _NOVA_INVITE_DAYS,
    }


def _nova_children_of(conn: sqlite3.Connection, parent_user_no: int) -> list:
    """某个家长绑定的孩子（只按绑定关系取，绝不按学号猜）。"""
    cur = conn.execute(
        "SELECT ps.student_key, "
        "MAX(COALESCE(NULLIF(s.name,''), os.name, '')), "
        "MAX(COALESCE(NULLIF(s.no,''), os.no, '')), "
        "MAX(COALESCE(NULLIF(s.class_name,''), os.class_name, '')), "
        "MAX(COALESCE(NULLIF(s.updated_at,''), os.updated_at, '')) "
        "FROM nova_parent_students ps "
        "LEFT JOIN nova_students s ON s.student_key = ps.student_key "
        "LEFT JOIN nova_org_students os ON os.student_key = ps.student_key "
        "WHERE ps.parent_user_no=? GROUP BY ps.student_key "
        "ORDER BY 4 ASC, 3 ASC",
        (int(parent_user_no),),
    )
    out = []
    for r in (cur.fetchall() or []):
        out.append({"student_key": str(r[0] or ""), "name": str(r[1] or ""), "no": str(r[2] or ""),
                    "class_name": str(r[3] or ""), "updated_at": str(r[4] or "")})
    return out


def _nova_code_preview(conn: sqlite3.Connection, code: object) -> dict:
    """绑定码预览（不消费）：这个码会绑定到哪个学生。

    家长注册前用它确认「将绑定：2605班 42号 杨心语」，拿错码时当场能发现。
    只查未使用、未作废、未过期的码；不返回任何联系方式。
    """
    cd = str(code or "").strip().upper()
    if not cd:
        return {"ok": False, "error": "invalid_code"}
    row = conn.execute(
        "SELECT student_key, expires_at, used_at, revoked FROM nova_bind_codes WHERE code_hash=?",
        (_nova_code_hash(cd),),
    ).fetchone()
    if not row:
        return {"ok": False, "error": "invalid_code"}
    student_key, exp_s, used_at, revoked = row
    if int(revoked or 0) != 0:
        return {"ok": False, "error": "code_revoked"}
    if str(used_at or "").strip():
        return {"ok": False, "error": "code_used"}
    dt = _parse_iso(str(exp_s or ""))
    if dt is None:
        return {"ok": False, "error": "invalid_code"}
    if dt.tzinfo is None:
        dt = dt.replace(tzinfo=timezone.utc)
    if dt <= datetime.now(timezone.utc):
        return {"ok": False, "error": "code_expired"}
    key = str(student_key or "").strip()
    srow = conn.execute(
        "SELECT COALESCE(name,''), COALESCE(no,''), COALESCE(class_name,'') "
        "FROM nova_org_students WHERE student_key=? LIMIT 1",
        (key,),
    ).fetchone()
    if not srow:
        srow = conn.execute(
            "SELECT COALESCE(name,''), COALESCE(no,''), COALESCE(class_name,'') "
            "FROM nova_students WHERE student_key=? LIMIT 1",
            (key,),
        ).fetchone()
    if not srow or not str(srow[0] or "").strip():
        return {"ok": False, "error": "unknown_student"}
    return {
        "ok": True,
        "student_key": key,
        "name": str(srow[0] or "").strip(),
        "no": str(srow[1] or "").strip(),
        "class_name": str(srow[2] or "").strip(),
        "expires_at": str(exp_s or ""),
    }


def _nova_redeem_code(conn: sqlite3.Connection, code: object, parent_user_no: int) -> dict:
    """核销一张绑定码并建立绑定关系（条件更新保证并发/重复使用安全）。

    门禁：
    - 一个码一人一次（核销后作废）；
    - 已经绑过这个孩子的家长不再重复占用名额，也不消耗码；
    - 每个学生最多 3 个可查看账号（老师发的码 + 家长邀请合计）。
    """
    ch = _nova_code_hash(code)
    cur = conn.execute(
        "SELECT student_key, user_no, expires_at, used_at, revoked, COALESCE(invited_by,0) "
        "FROM nova_bind_codes WHERE code_hash=?", (ch,)
    )
    row = cur.fetchone()
    if not row:
        return {"ok": False, "error": "invalid_code"}
    student_key, teacher_no, exp_s, used_at, revoked, invited_by = row
    if int(revoked or 0) != 0:
        return {"ok": False, "error": "code_revoked"}      # 老师换过新码了 / 家长重发了邀请
    if str(used_at or "").strip():
        return {"ok": False, "error": "code_used"}         # 已经绑过一次了
    dt = _parse_iso(str(exp_s or ""))
    if dt is None:
        return {"ok": False, "error": "invalid_code"}
    if dt.tzinfo is None:
        dt = dt.replace(tzinfo=timezone.utc)
    if dt <= datetime.now(timezone.utc):
        return {"ok": False, "error": "code_expired"}
    # 同一个人重复绑同一个孩子：不占新名额，也不把码浪费掉（码还能给别人用）
    cur = conn.execute(
        "SELECT 1 FROM nova_parent_students WHERE parent_user_no=? AND student_key=?",
        (int(parent_user_no), str(student_key)),
    )
    if cur.fetchone():
        return {"ok": False, "error": "already_bound"}
    # 每生最多 3 个账号：满员时码不能再用（老师/家长需先移除一个）
    if _nova_student_parent_count(conn, str(student_key)) >= _NOVA_MAX_PARENTS_PER_STUDENT:
        return {"ok": False, "error": "student_full"}
    t = now_iso()
    cur = conn.execute(
        "UPDATE nova_bind_codes SET used_at=?, used_by=? WHERE code_hash=? AND used_at='' AND revoked=0",
        (t, int(parent_user_no), ch),
    )
    if cur.rowcount != 1:
        return {"ok": False, "error": "code_used"}
    # 家长跟随孩子所属学校（老师没有单位时留空，后台按「全部学校」仍能看到）
    org_row = conn.execute(
        "SELECT COALESCE(org_code,'') FROM nova_org_students WHERE student_key=?",
        (str(student_key),),
    ).fetchone()
    org_code = str((org_row or [""])[0] or "") or _nova_org_of(conn, int(teacher_no))
    conn.execute(
        "INSERT OR REPLACE INTO nova_parent_students"
        "(parent_user_no, student_key, teacher_user_no, created_at, invited_by, org_code) VALUES(?,?,?,?,?,?)",
        (int(parent_user_no), str(student_key), int(teacher_no), t, int(invited_by or 0), org_code),
    )
    return {"ok": True, "student_key": str(student_key), "teacher_user_no": int(teacher_no), "org_code": org_code}



def nova_parent_me(db_path: str, token: object) -> dict:
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _nova_parent_guard(conn, str(token or ""))
        if err:
            return err
        cur = conn.execute("SELECT COALESCE(phone,''), COALESCE(real_name,'') FROM users WHERE user_no=?", (int(user_no),))
        row = cur.fetchone()
        return {"ok": True, "user_no": int(user_no), "role": "parent",
                "phone": str((row or [""])[0] or ""), "real_name": str((row or ["", ""])[1] or ""),
                "children": _nova_children_of(conn, int(user_no))}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_parent_children_api(db_path: str, token: object) -> dict:
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _nova_parent_guard(conn, str(token or ""))
        if err:
            return err
        return {"ok": True, "children": _nova_children_of(conn, int(user_no))}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


# ──────────────────────────── 家人共享（每生最多 3 个账号） ────────────────────────────

def _nova_bound_teacher_no(conn: sqlite3.Connection, student_key: str, parent_user_no: int) -> int:
    """这个家长绑这个孩子时记下的老师；未绑定返回 0。"""
    cur = conn.execute(
        "SELECT teacher_user_no FROM nova_parent_students WHERE parent_user_no=? AND student_key=?",
        (int(parent_user_no), str(student_key)),
    )
    row = cur.fetchone()
    return int((row or [0])[0] or 0)


def nova_parent_family(db_path: str, token: object, student_key: object) -> dict:
    """家长查看某个孩子的家人（谁在看这份成绩、还剩几个名额）。必须已绑定。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _nova_parent_guard(conn, str(token or ""))
        if err:
            return err
        key = str(student_key or "").strip()
        if not key:
            return {"ok": False, "error": "missing_child"}
        if not _nova_bound_teacher_no(conn, key, int(user_no)):
            return {"ok": False, "error": "not_bound"}
        return _nova_family_payload(conn, key, int(user_no))
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_parent_invite(db_path: str, token: object, student_key: object, ip: object = "") -> dict:
    """已绑定的家长邀请一位家人：生成一个一次性码（同样一码一人、7 天有效）。

    名额是所有账号合计的上限（3 个），满员就不再生成；
    同一家长再次邀请会让上一次「还没被用」的邀请码作废（只留最新一张）。
    """
    ip_s = str(ip or "").strip()
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _nova_parent_guard(conn, str(token or ""))
        if err:
            return err
        key = str(student_key or "").strip()
        if not key:
            return {"ok": False, "error": "missing_child"}
        teacher_no = _nova_bound_teacher_no(conn, key, int(user_no))
        if not teacher_no:
            return {"ok": False, "error": "not_bound"}
        if _nova_student_parent_count(conn, key) >= _NOVA_MAX_PARENTS_PER_STUDENT:
            return {"ok": False, "error": "student_full", "limit": _NOVA_MAX_PARENTS_PER_STUDENT}

        code = _nova_new_code()
        t = now_iso()
        exp = (datetime.now(timezone.utc) + timedelta(days=_NOVA_INVITE_DAYS)).isoformat()
        conn.execute("BEGIN IMMEDIATE;")
        # 同一家长只保留最新一张未使用的邀请码
        conn.execute(
            "UPDATE nova_bind_codes SET revoked=1 WHERE student_key=? AND invited_by=? AND used_at='' AND revoked=0",
            (key, int(user_no)),
        )
        conn.execute(
            "INSERT INTO nova_bind_codes(code_hash, student_key, user_no, created_at, expires_at, "
            "used_at, used_by, revoked, note, invited_by) VALUES(?,?,?,?,?,'',0,0,?,?)",
            (_nova_code_hash(code), key, int(teacher_no), t, exp, "家长邀请", int(user_no)),
        )
        _audit_append(conn, f"user:{user_no}", ip_s, "parent_invite", {"student_key": key})
        conn.commit()
        out = _nova_family_payload(conn, key, int(user_no))
        out.update({"code": code, "expires_at": exp, "invite_days": _NOVA_INVITE_DAYS})
        return out
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_parent_remove(db_path: str, token: object, student_key: object, parent_user_no: object = 0,
                       ip: object = "") -> dict:
    """家长移除家人：只能移除「自己邀请的人」，或移除自己（退出共享）。"""
    ip_s = str(ip or "").strip()
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _nova_parent_guard(conn, str(token or ""))
        if err:
            return err
        key = str(student_key or "").strip()
        if not key:
            return {"ok": False, "error": "missing_child"}
        me = int(user_no)
        target = _nova_clamp_int(parent_user_no, 0, 2_000_000_000, 0) or me
        if not _nova_bound_teacher_no(conn, key, me):
            return {"ok": False, "error": "not_bound"}
        if target != me:
            cur = conn.execute(
                "SELECT COALESCE(invited_by,0) FROM nova_parent_students WHERE parent_user_no=? AND student_key=?",
                (int(target), key),
            )
            row = cur.fetchone()
            if not row:
                return {"ok": False, "error": "not_bound"}
            if int(row[0] or 0) != me:
                return {"ok": False, "error": "not_allowed"}   # 只能移除自己邀请的人
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute(
            "DELETE FROM nova_parent_students WHERE parent_user_no=? AND student_key=?",
            (int(target), key),
        )
        if target == me:
            # 家长自己退出共享：和目标被移除区分开，审计里一眼能看出来
            _audit_append(conn, f"user:{me}", ip_s, "parent_leave", {"student_key": key})
        else:
            _audit_append(conn, f"user:{me}", ip_s, "parent_remove",
                          {"student_key": key, "target": int(target)})
        conn.commit()
        if target == me:
            return {"ok": True, "left": True, "children": _nova_children_of(conn, me)}
        return _nova_family_payload(conn, key, me)
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def _nova_teacher_student_ok(conn: sqlite3.Connection, user_no: int, student_key: str) -> bool:
    """老师只能操作自己名下、确实上传过成绩的学生（校级 key 和迁移前的本机 key 都认）。"""
    for key in _nova_key_set(conn, str(student_key or "")) or [str(student_key or "")]:
        cur = conn.execute(
            "SELECT 1 FROM nova_students WHERE student_key=? AND user_no=?",
            (key, int(user_no)),
        )
        if cur.fetchone() is not None:
            return True
    return False


def nova_scores_family(db_path: str, token: object, student_key: object) -> dict:
    """老师查看某个学生已绑定的家长（管理端显示完整手机号，可逐个移除）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        key = str(student_key or "").strip()
        if not key:
            return {"ok": False, "error": "missing_student"}
        if not _nova_teacher_student_ok(conn, int(user_no), key):
            return {"ok": False, "error": "unknown_student"}
        out = _nova_family_payload(conn, key, 0, mask=False)
        out["teacher_view"] = True
        return out
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_scores_unbind(db_path: str, token: object, student_key: object, parent_user_no: object = 0,
                       ip: object = "") -> dict:
    """老师移除某个家长与学生的绑定（家长换号、误绑、已毕业等）。"""
    ip_s = str(ip or "").strip()
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        key = str(student_key or "").strip()
        target = _nova_clamp_int(parent_user_no, 1, 2_000_000_000, 0)
        if not key or not target:
            return {"ok": False, "error": "missing_student"}
        if not _nova_teacher_student_ok(conn, int(user_no), key):
            return {"ok": False, "error": "unknown_student"}
        cur = conn.execute(
            "DELETE FROM nova_parent_students WHERE parent_user_no=? AND student_key=? AND teacher_user_no=?",
            (int(target), key, int(user_no)),
        )
        if cur.rowcount != 1:
            return {"ok": False, "error": "not_bound"}
        _audit_append(conn, f"user:{user_no}", ip_s, "teacher_unbind",
                      {"student_key": key, "target": int(target)})
        conn.commit()
        out = _nova_family_payload(conn, key, 0, mask=False)
        out["teacher_view"] = True
        return out
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_parent_report(db_path: str, token: object, child_key: object, ip: object = "") -> dict:
    """家长查某个孩子的历次成绩。**必须已绑定**，否则 403（隐私硬边界）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _nova_parent_guard(conn, str(token or ""))
        if err:
            return err
        child = str(child_key or "").strip()
        kids = _nova_children_of(conn, int(user_no))
        if not child:
            if len(kids) == 1:
                child = kids[0]["student_key"]
            else:
                return {"ok": False, "error": "missing_child"}
        cur = conn.execute(
            "SELECT 1 FROM nova_parent_students WHERE parent_user_no=? AND student_key=?",
            (int(user_no), child),
        )
        if not cur.fetchone():
            return {"ok": False, "error": "not_bound", "_http": 403}
        cur = conn.execute(
            "SELECT teacher_user_no FROM nova_parent_students WHERE parent_user_no=? AND student_key=?",
            (int(user_no), child),
        )
        teacher_no = int((cur.fetchone() or [0])[0] or 0)
        keys = _nova_key_set(conn, child) or [child]
        marks = ",".join(["?"] * len(keys))
        cur = conn.execute(
            "SELECT COALESCE(name,''), COALESCE(no,''), COALESCE(class_name,'') FROM nova_org_students "
            "WHERE student_key=? LIMIT 1", (child,)
        )
        srow = cur.fetchone()
        if not srow:
            cur = conn.execute(
                "SELECT COALESCE(name,''), COALESCE(no,''), COALESCE(class_name,'') FROM nova_students "
                f"WHERE student_key IN ({marks}) LIMIT 1", tuple(keys)
            )
            srow = cur.fetchone()
        cur = conn.execute(
            "SELECT sc.exam_id, COALESCE(e.name,''), COALESCE(e.subject,''), COALESCE(e.term,''), "
            "COALESCE(e.exam_date,''), COALESCE(sc.class_name,''), sc.total, sc.full_score, COALESCE(sc.detail,''), "
            "COALESCE(sc.student_key,''), sc.user_no, COALESCE(sc.org_student_key,''), COALESCE(e.answers,'') "
            "FROM nova_scores sc LEFT JOIN nova_exams e ON e.user_no = sc.user_no AND e.exam_id = sc.exam_id "
            f"WHERE sc.student_key IN ({marks}) "
            "ORDER BY COALESCE(e.exam_date,'') DESC, COALESCE(e.updated_at,'') DESC",
            tuple(keys),
        )
        exams = []
        for r in (cur.fetchall() or []):
            try:
                detail = json.loads(str(r[8] or "") or "[]")
            except Exception:
                detail = []
            exam = {
                "exam_id": str(r[0] or ""), "name": str(r[1] or ""), "subject": str(r[2] or ""),
                "term": str(r[3] or ""), "date": str(r[4] or ""), "class_name": str(r[5] or ""),
                "total": float(r[6] or 0), "full": float(r[7] or 0),
                "score_key": str(r[9] or ""),   # 批改图按这个 key 取
                "teacher_user_no": int(r[10] or 0),
                "org_student_key": str(r[11] or ""),
                "detail": detail if isinstance(detail, list) else [],
            }
            # 老师上传时勾了「家长端显示完整答案」才带出去；没有答案就不给这个字段
            try:
                ans = json.loads(str(r[12] or "") or "[]")
            except Exception:
                ans = []
            if isinstance(ans, list) and ans:
                exam["answers"] = ans
            exam["rate"] = _nova_rate(exam["total"], exam["full"])
            # 班内排名 / 班级平均（家长最关心的两个参照）
            owner_no = exam["teacher_user_no"] or teacher_no
            try:
                cur2 = conn.execute(
                    "SELECT total FROM nova_scores WHERE user_no=? AND exam_id=? AND COALESCE(class_name,'')=?",
                    (owner_no, exam["exam_id"], exam["class_name"]),
                )
                totals = [float(x[0] or 0) for x in (cur2.fetchall() or [])]
                if totals:
                    exam["class_avg"] = round(sum(totals) / len(totals), 2)
                    exam["class_count"] = len(totals)
                    exam["rank"] = 1 + len([t for t in totals if t > exam["total"]])
                # 批改图可能按校级 key 存（R4 之后都是这样），而成绩行里记的是本机 key；
                # 只按本机 key 数会得到 0，家长端就看不到批改图。这几种 key 都认，按页去重。
                img_keys = [k for k in (set(keys) | {exam["score_key"], exam["org_student_key"]}) if k]
                marks3 = ",".join(["?"] * len(img_keys))
                cur3 = conn.execute(
                    f"SELECT COUNT(DISTINCT page_no) FROM nova_exam_images "
                    f"WHERE user_no=? AND exam_id=? AND student_key IN ({marks3})",
                    (owner_no, exam["exam_id"], *img_keys),
                )
                exam["image_count"] = int((cur3.fetchone() or [0])[0] or 0)
            except Exception:
                pass
            exams.append(exam)
        # 同一场考试被重复上传成两场（同名 / 同日期 / 同科目 / 同班）时，家长端只留最新的一条：
        # 否则手机上会出现两个一模一样的链接，旧的那条往往还没有批改图。
        deduped: list[dict] = []
        seen_sig: set[tuple] = set()
        for ex in exams:
            sig = (ex["name"], ex["date"], ex["subject"], ex["class_name"])
            if sig in seen_sig:
                continue
            seen_sig.add(sig)
            deduped.append(ex)
        exams = deduped
        # 家长看的是「按日期」的历次对比：接口沿用倒序（最新在前），趋势按时间正序计算
        asc = list(reversed(exams))
        trend = None
        if len(asc) >= 2:
            trend = round(asc[-1]["rate"] - asc[-2]["rate"], 1)
        worst = []
        if asc:
            for d in asc[-1]["detail"]:
                worst.append({"no": str(d.get("q") or ""),
                              "rate": _nova_rate(float(d.get("score") or 0), float(d.get("max") or 0))})
            worst = sorted([w for w in worst if w["no"]], key=lambda x: x["rate"])[:3]
        suggestions = _nova_suggest(asc[-1]["rate"] if asc else 0, worst, trend, False)
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "parent_report",
                      {"student_key": child, "exams": len(exams)})
        # 记一笔家长查看：老师端据此统计「哪些学生成绩已看 / 未看」
        t_view = now_iso()
        rowv = conn.execute(
            "SELECT COALESCE(views,0) FROM nova_parent_views WHERE parent_user_no=? AND student_key=?",
            (int(user_no), child),
        ).fetchone()
        if rowv:
            conn.execute(
                "UPDATE nova_parent_views SET last_at=?, views=? WHERE parent_user_no=? AND student_key=?",
                (t_view, int(rowv[0] or 0) + 1, int(user_no), child),
            )
        else:
            conn.execute(
                "INSERT INTO nova_parent_views(parent_user_no, student_key, last_at, views) VALUES(?,?,?,1)",
                (int(user_no), child, t_view),
            )
        conn.commit()
        return {
            "ok": True,
            "student": {
                "student_key": child,
                "name": str((srow or ["", "", ""])[0] or ""),
                "no": str((srow or ["", "", ""])[1] or ""),
                "class_name": str((srow or ["", "", ""])[2] or ""),
            },
            "exams": exams,
            "trend": trend,
            "suggestions": suggestions,
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def _token(h, q, payload=None) -> str:
    return h._bearer_token(q) or str((payload or {}).get("token") or "").strip()


# ──────────────────────── 组织视角：范围 / 总览 / 职务 ────────────────────────

def _nova_org_teachers(conn: sqlite3.Connection, org_code: str) -> list:
    """同校老师名单（含任教组合），给筛选下拉和职务授予用。"""
    if not org_code:
        return []
    cur = conn.execute(
        "SELECT u.user_no, COALESCE(u.real_name,''), COALESCE(u.phone,'') "
        "FROM users u JOIN user_orgs uo ON uo.user_no = u.user_no "
        "WHERE uo.org_code=? AND COALESCE(u.role,'user') NOT IN ('parent','admin','superadmin') "
        "ORDER BY COALESCE(u.real_name,'') ASC, u.user_no ASC",
        (org_code,),
    )
    out = []
    for r in (cur.fetchall() or []):
        out.append({"user_no": int(r[0] or 0), "name": str(r[1] or ""), "phone": str(r[2] or ""),
                    "teaching": []})
    by_no = {t["user_no"]: t for t in out}
    if by_no:
        marks = ",".join(["?"] * len(by_no))
        cur = conn.execute(
            f"SELECT user_no, grade, subject FROM user_teaching WHERE user_no IN ({marks})",
            tuple(by_no.keys()),
        )
        for r in (cur.fetchall() or []):
            it = by_no.get(int(r[0] or 0))
            if it is not None:
                it["teaching"].append({"grade": str(r[1] or ""), "subject": str(r[2] or "")})
    return out


def _nova_is_org_admin(conn: sqlite3.Connection, user_no: int, org_code: str) -> bool:
    """能否管理本校成绩职务：学校管理员账号，或已被授予「教务干事」。"""
    if not org_code:
        return False
    row = conn.execute(
        "SELECT COALESCE(role,''), COALESCE(admin_org_code,'') FROM users WHERE user_no=?", (int(user_no),)
    ).fetchone()
    role = str((row or ["", ""])[0] or "").strip().lower()
    aoc = str((row or ["", ""])[1] or "").strip()
    if role in ("admin", "superadmin") and (not aoc or aoc == org_code):
        return True
    cur = conn.execute(
        "SELECT 1 FROM nova_org_roles WHERE user_no=? AND org_code=? AND role=?",
        (int(user_no), org_code, _NOVA_ROLE_SCHOOL_ADMIN),
    )
    return cur.fetchone() is not None


def nova_scores_scope(db_path: str, token: object) -> dict:
    """当前账号的成绩视角：学校、职务、任教组合、可筛选的班级与老师。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        scope = _nova_scope(conn, int(user_no))
        org = scope["org"]
        all_classes = []
        if org:
            cur = conn.execute(
                "SELECT class_id, COALESCE(name,''), COALESCE(grade,'') FROM nova_classes WHERE org_code=?",
                (org,),
            )
            all_classes = [{"class_id": str(r[0] or ""), "class_name": str(r[1] or ""), "grade": str(r[2] or "")}
                           for r in (cur.fetchall() or [])]
            all_classes.sort(key=lambda x: (_nova_grade_rank(x["grade"]), x["class_name"]))
        my_classes = [{"class_id": k, "class_name": v} for k, v in (scope["classes"] or {}).items()]

        roles = scope["roles"]
        summary = []
        for r in roles:
            if r["role"] == _NOVA_ROLE_SCHOOL_ADMIN:
                summary.append("教务干事：可查看全校所有年级、所有科目的成绩")
            elif r["role"] == _NOVA_ROLE_GRADE_ADMIN:
                summary.append(f"年级教学干事：可查看{r['grade']}全部科目的成绩")
            elif r["role"] == _NOVA_ROLE_SUBJECT_LEAD:
                summary.append(f"备课组长：可查看{r['grade']}{r['subject']}全部班级的成绩")
        if not summary:
            summary.append("任课老师：可查看本人任教班级的成绩，以及所教年级/科目的同年级整体情况")
        return {
            "ok": True, "user_no": int(user_no), "org_code": org, "org_name": scope["org_name"],
            "roles": roles,
            "teaching": [{"grade": g, "subject": s}
                         for g, s in sorted(scope["teaching"], key=lambda x: (_nova_grade_rank(x[0]), x[1]))],
            "classes": my_classes,
            "all_classes": all_classes,
            "teachers": _nova_org_teachers(conn, org),
            "can_manage_roles": _nova_is_org_admin(conn, int(user_no), org),
            "access_summary": " · ".join(summary),
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_scores_overview(db_path: str, token: object, grade: object = "", subject: object = "") -> dict:
    """组织视角的成绩总览：按 年级 / 科目 / 班级 / 老师 汇总（只统计我能看到的场次）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        _nova_backfill_org(conn)
        scope = _nova_scope(conn, int(user_no))
        where, args = _nova_exam_scope_sql(scope)
        want_grade = str(grade or "").strip()
        want_subject = str(subject or "").strip()
        sql = (
            "SELECT e.exam_id, COALESCE(e.grade,''), COALESCE(e.subject,''), "
            "COALESCE(e.owner_user_no, e.user_no), COALESCE(u.real_name,''), "
            "COUNT(sc.student_key), AVG(sc.total), MAX(sc.full_score), "
            "COALESCE(e.exam_date,''), COALESCE(e.name,''), COALESCE(e.class_names,'') "
            "FROM nova_exams e "
            "JOIN nova_scores sc ON sc.user_no = e.user_no AND sc.exam_id = e.exam_id "
            "LEFT JOIN users u ON u.user_no = COALESCE(e.owner_user_no, e.user_no) "
            f"WHERE {where} GROUP BY e.user_no, e.exam_id LIMIT 3000"
        )
        rows = conn.execute(sql, args).fetchall() or []

        def empty_bucket(**extra):
            d = {"exams": 0, "students": 0, "_sum": 0.0, "_full": 0.0, "avg": 0.0, "rate": 0.0}
            d.update(extra)
            return d

        grades: dict[str, dict] = {}
        subjects: dict[str, dict] = {}
        teachers: dict[int, dict] = {}
        exams_out = []
        total_students = 0
        for r in rows:
            g = str(r[1] or "").strip() or "未填年级"
            s = str(r[2] or "").strip() or "未填科目"
            if want_grade and g != want_grade:
                continue
            if want_subject and s != want_subject:
                continue
            owner = int(r[3] or 0)
            owner_name = str(r[4] or "").strip() or "同事"
            count = int(r[5] or 0)
            avg = float(r[6] or 0)
            full = float(r[7] or 0)
            exams_out.append({
                "exam_id": str(r[0] or ""), "grade": g, "subject": s,
                "owner": owner, "owner_name": owner_name,
                "students": count, "avg": round(avg, 2), "full": full,
                "rate": _nova_rate(avg, full),
                "date": str(r[8] or ""), "name": str(r[9] or ""),
                "class_names": str(r[10] or ""),
            })
            total_students += count
            for bucket, key in ((grades, g), (subjects, s),
                                (teachers, owner)):
                it = bucket.get(key)
                if it is None:
                    it = empty_bucket()
                    if bucket is teachers:
                        it["name"] = owner_name
                        it["user_no"] = owner
                    elif bucket is grades:
                        it["grade"] = key
                    else:
                        it["subject"] = key
                    bucket[key] = it
                it["exams"] += 1
                it["students"] += count
                it["_sum"] += avg * count
                it["_full"] += full * count

        for bucket in (grades, subjects, teachers):
            for it in bucket.values():
                it["avg"] = round(it["_sum"] / it["students"], 2) if it["students"] else 0
                it["rate"] = _nova_rate(it["avg"], it["_full"] / it["students"]) if it["students"] else 0
                it.pop("_sum", None)
                it.pop("_full", None)

        # 班级维度：一场考试可能跨多班，按「班级 + 年级 + 科目」汇总
        class_rows = conn.execute(
            "SELECT COALESCE(sc.class_id,''), COALESCE(sc.class_name,''), COALESCE(e.grade,''), "
            "COALESCE(e.subject,''), COUNT(*), AVG(sc.total), MAX(sc.full_score) "
            "FROM nova_exams e JOIN nova_scores sc ON sc.user_no = e.user_no AND sc.exam_id = e.exam_id "
            f"WHERE {where} GROUP BY sc.class_id, sc.class_name, e.grade, e.subject",
            args,
        ).fetchall() or []
        classes: dict[tuple, dict] = {}
        for r in class_rows:
            cid, cname, g, s = str(r[0] or ""), str(r[1] or ""), str(r[2] or ""), str(r[3] or "")
            if want_grade and g != want_grade:
                continue
            if want_subject and s != want_subject:
                continue
            key = (g, s, cid or cname)
            it = classes.get(key)
            if it is None:
                it = empty_bucket(class_id=cid, class_name=cname, grade=g, subject=s)
                classes[key] = it
            it["exams"] += 1
            it["students"] += int(r[4] or 0)
            it["_sum"] += float(r[5] or 0) * int(r[4] or 0)
            it["_full"] += float(r[6] or 0) * int(r[4] or 0)
        for it in classes.values():
            it["avg"] = round(it["_sum"] / it["students"], 2) if it["students"] else 0
            it["rate"] = _nova_rate(it["avg"], it["_full"] / it["students"]) if it["students"] else 0
            it.pop("_sum", None)
            it.pop("_full", None)

        exams_out.sort(key=lambda x: (x["date"], x["name"]), reverse=True)
        grade_list = sorted(grades.values(), key=lambda x: _nova_grade_rank(x["grade"]))
        subject_list = sorted(subjects.values(), key=lambda x: x["subject"])
        teacher_list = sorted(teachers.values(), key=lambda x: x["name"])
        class_list = sorted(classes.values(),
                            key=lambda x: (_nova_grade_rank(x["grade"]), x["subject"], x["class_name"]))
        return {
            "ok": True, "org_code": scope["org"], "org_name": scope["org_name"],
            "total": {"exams": len(exams_out), "students": total_students},
            "grades": grade_list, "subjects": subject_list,
            "teachers": teacher_list, "classes": class_list,
            "exams": exams_out[:200],
            "access_summary": " · ".join(
                [f"{r['label']}" + (" " + r["grade"] if r.get("grade") else "")
                 + (" " + r["subject"] if r.get("subject") else "") for r in scope["roles"]]
            ),
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


# ── 考试批次（月考 / 统考）：把同一次考试的各科场次合成一张总分表 ──────
# 规则：
# - 批次由教务干事 / 年级教学干事 / 学校管理员创建（一个年级一个批次）；
# - 各科老师上传成绩时挂到批次（显式选择，或同校+同年级+同日期且本科目未被占用时自动认领）；
# - 总分表只统计"我能看到的场次"：普通老师只能看到自己任教科目的列与本人班级的行；
# - 名次按可见范围算（年级教学干事 / 教务干事看到的是真正的年级总分名次）。

_NOVA_SUBJECT_ORDER = ("语文", "数学", "英语", "物理", "化学", "生物",
                       "道德与法治", "政治", "历史", "地理", "科学", "信息技术")


def _nova_subject_rank(value: str) -> int:
    try:
        return _NOVA_SUBJECT_ORDER.index(value)
    except ValueError:
        return 99


def _nova_group_grade_ok(scope: dict, grade: str) -> bool:
    """我能不能看这个年级的批次。"""
    if scope.get("school_all"):
        return True
    if not grade:
        return bool(scope.get("teaching") or scope.get("grades") or scope.get("lead_pairs"))
    if grade in (scope.get("grades") or set()):
        return True
    pairs = (scope.get("teaching") or set()) | (scope.get("lead_pairs") or set())
    return any(g == grade for g, _ in pairs)


def _nova_group_full_rows(scope: dict, grade: str) -> bool:
    """能不能看批次里全部学生的明细（否则只看本人班级）。"""
    if scope.get("school_all"):
        return True
    return bool(grade) and grade in (scope.get("grades") or set())


def _nova_group_can_manage(conn: sqlite3.Connection, user_no: int, org: str, grade: str = "") -> bool:
    if not org:
        return False
    if _nova_is_org_admin(conn, int(user_no), org):
        return True
    scope = _nova_scope(conn, int(user_no))
    if scope.get("school_all"):
        return True
    if grade:
        return any(r["role"] == _NOVA_ROLE_GRADE_ADMIN and r["grade"] == grade
                   for r in (scope.get("roles") or []))
    return any(r["role"] == _NOVA_ROLE_GRADE_ADMIN for r in (scope.get("roles") or []))


def _nova_group_dict(r) -> dict:
    return {
        "group_id": str(r[0] or ""), "name": str(r[1] or ""), "grade": str(r[2] or ""),
        "term": str(r[3] or ""), "date": str(r[4] or ""), "note": str(r[5] or ""),
        "created_by": int(r[6] or 0), "created_at": str(r[7] or ""), "updated_at": str(r[8] or ""),
        "exams": 0, "subjects": [], "classes": 0,
    }


_GROUP_COLS = ("group_id, name, COALESCE(grade,''), COALESCE(term,''), COALESCE(exam_date,''), "
               "COALESCE(note,''), created_by, created_at, updated_at")


def nova_scores_groups(db_path: str, token: object) -> dict:
    """我可见的考试批次（本校内，按年级范围过滤）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        org = _nova_org_of(conn, user_no)
        scope = _nova_scope(conn, int(user_no))
        if not org:
            return {"ok": True, "groups": [], "can_create": False, "grades": []}
        rows = conn.execute(
            f"SELECT {_GROUP_COLS} FROM nova_exam_groups WHERE org_code=? "
            "ORDER BY COALESCE(exam_date,'') DESC, created_at DESC LIMIT 200",
            (org,),
        ).fetchall() or []
        items = conn.execute(
            "SELECT i.group_id, COALESCE(i.subject,''), COALESCE(sc.class_id,'') "
            "FROM nova_exam_group_items i LEFT JOIN nova_scores sc "
            "  ON sc.user_no=i.owner_user_no AND sc.exam_id=i.exam_id "
            "WHERE i.group_id IN (SELECT group_id FROM nova_exam_groups WHERE org_code=?)",
            (org,),
        ).fetchall() or []
        info: dict[str, dict] = {}
        for r in items:
            it = info.setdefault(str(r[0] or ""), {"subjects": set(), "classes": set(), "exams": 0})
            if str(r[1] or ""):
                it["subjects"].add(str(r[1] or ""))
            if str(r[2] or ""):
                it["classes"].add(str(r[2] or ""))
        seen_exams = conn.execute(
            "SELECT i.group_id, COUNT(DISTINCT i.exam_id) FROM nova_exam_group_items i "
            "WHERE i.group_id IN (SELECT group_id FROM nova_exam_groups WHERE org_code=?) "
            "GROUP BY i.group_id", (org,)
        ).fetchall() or []
        for r in seen_exams:
            info.setdefault(str(r[0] or ""), {"subjects": set(), "classes": set(), "exams": 0})["exams"] = int(r[1] or 0)

        groups = []
        for r in rows:
            g = _nova_group_dict(r)
            if g["created_by"] != int(user_no) and not _nova_group_grade_ok(scope, g["grade"]):
                continue
            it = info.get(g["group_id"]) or {"subjects": set(), "classes": set(), "exams": 0}
            g["subjects"] = sorted(it["subjects"], key=lambda s: (_nova_subject_rank(s), s))
            g["exams"] = int(it["exams"])
            g["classes"] = len(it["classes"])
            g["can_manage"] = g["created_by"] == int(user_no) or _nova_group_can_manage(conn, int(user_no), org, g["grade"])
            groups.append(g)

        grades = []
        for r in conn.execute(
            "SELECT DISTINCT COALESCE(grade,'') FROM nova_classes WHERE org_code=? AND COALESCE(grade,'')<>''",
            (org,),
        ).fetchall() or []:
            grades.append(str(r[0] or ""))
        for g in (scope.get("grades") or set()):
            if g and g not in grades:
                grades.append(g)
        grades.sort(key=_nova_grade_rank)
        can_create = _nova_group_can_manage(conn, int(user_no), org)
        return {"ok": True, "org_code": org, "groups": groups, "grades": grades,
                "can_create": can_create,
                "default_grade": (scope.get("grades") or set()) and sorted(scope.get("grades") or set())[0] or ""}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_scores_group_create(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """建一个考试批次（同名同年级同日期重复提交 → 返回已有的那个，不重复建）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        body = payload if isinstance(payload, dict) else {}
        name = str(body.get("name") or "").strip()[:60]
        grade = str(body.get("grade") or "").strip()[:20]
        term = str(body.get("term") or "").strip()[:40]
        date = str(body.get("date") or "").strip()[:20]
        note = str(body.get("note") or "").strip()[:200]
        if not name or not grade:
            return {"ok": False, "error": "missing_name_or_grade"}
        org = _nova_org_of(conn, user_no)
        if not org:
            return {"ok": False, "error": "no_org"}
        if not _nova_group_can_manage(conn, int(user_no), org, grade):
            return {"ok": False, "error": "not_allowed"}
        row = conn.execute(
            f"SELECT {_GROUP_COLS} FROM nova_exam_groups "
            "WHERE org_code=? AND grade=? AND name=? AND COALESCE(exam_date,'')=?",
            (org, grade, name, date),
        ).fetchone()
        if row is not None:
            g = _nova_group_dict(row)
            g["existed"] = True
            return {"ok": True, "group": g}
        gid = "g" + secrets.token_hex(8)
        t = now_iso()
        conn.execute(
            "INSERT INTO nova_exam_groups(group_id, org_code, name, grade, term, exam_date, note, "
            "created_by, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?)",
            (gid, org, name, grade, term, date, note, int(user_no), t, t),
        )
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "nova_exam_group_create",
                      {"group_id": gid, "grade": grade, "name": name})
        conn.commit()
        return {"ok": True, "group": {
            "group_id": gid, "name": name, "grade": grade, "term": term, "date": date, "note": note,
            "created_by": int(user_no), "created_at": t, "updated_at": t,
            "exams": 0, "subjects": [], "classes": 0, "existed": False,
        }}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_scores_group_join(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """把自己的某场成绩挂进批次（老师上传时"认领"科目）；也允许管理者代挂。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        body = payload if isinstance(payload, dict) else {}
        gid = str(body.get("group_id") or "").strip()[:40]
        eid = str(body.get("exam_id") or "").strip()[:64]
        if not gid or not eid:
            return {"ok": False, "error": "missing_group_or_exam"}
        org = _nova_org_of(conn, user_no)
        grp = conn.execute(
            f"SELECT {_GROUP_COLS} FROM nova_exam_groups WHERE group_id=? AND org_code=?",
            (gid, org),
        ).fetchone()
        if grp is None:
            return {"ok": False, "error": "group_not_found"}
        g = _nova_group_dict(grp)
        ex = conn.execute(
            "SELECT COALESCE(e.subject,''), COALESCE(e.grade,''), COALESCE(e.owner_user_no,e.user_no), "
            "COALESCE(e.org_code,''), COALESCE(e.full_score,0) FROM nova_exams e "
            "WHERE e.exam_id=? AND e.org_code=? AND COALESCE(e.owner_user_no,e.user_no)=?",
            (eid, org, int(user_no)),
        ).fetchone()
        if ex is None:
            return {"ok": False, "error": "exam_not_found"}
        subject = str(ex[0] or "")
        if not subject:
            return {"ok": False, "error": "exam_no_subject"}
        if g["grade"] and str(ex[1] or "") and g["grade"] != str(ex[1] or ""):
            return {"ok": False, "error": "grade_mismatch"}
        t = now_iso()
        conn.execute(
            "INSERT OR REPLACE INTO nova_exam_group_items(group_id, exam_id, owner_user_no, subject, full_score, created_at) "
            "VALUES(?,?,?,?,?,?)", (gid, eid, int(user_no), subject, _nova_num(ex[4]), t),
        )
        conn.execute("UPDATE nova_exam_groups SET updated_at=? WHERE group_id=?", (t, gid))
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "nova_exam_group_join",
                      {"group_id": gid, "exam_id": eid, "subject": subject})
        conn.commit()
        return {"ok": True, "group_id": gid, "exam_id": eid, "subject": subject}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_scores_group_leave(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """把某场成绩从批次里摘掉（本人或批次管理者）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        body = payload if isinstance(payload, dict) else {}
        gid = str(body.get("group_id") or "").strip()[:40]
        eid = str(body.get("exam_id") or "").strip()[:64]
        org = _nova_org_of(conn, user_no)
        grp = conn.execute(
            f"SELECT {_GROUP_COLS} FROM nova_exam_groups WHERE group_id=? AND org_code=?", (gid, org)
        ).fetchone()
        if grp is None:
            return {"ok": False, "error": "group_not_found"}
        g = _nova_group_dict(grp)
        item = conn.execute(
            "SELECT owner_user_no FROM nova_exam_group_items WHERE group_id=? AND exam_id=?", (gid, eid)
        ).fetchone()
        if item is None:
            return {"ok": True, "removed": 0}
        if int(item[0] or 0) != int(user_no) and not _nova_group_can_manage(conn, int(user_no), org, g["grade"]):
            return {"ok": False, "error": "not_allowed"}
        conn.execute("DELETE FROM nova_exam_group_items WHERE group_id=? AND exam_id=?", (gid, eid))
        conn.execute("UPDATE nova_exam_groups SET updated_at=? WHERE group_id=?", (now_iso(), gid))
        conn.commit()
        return {"ok": True, "removed": 1}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_scores_group_delete(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """删除批次（创建者或管理者）。只删批次关系，不动成绩本身。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        body = payload if isinstance(payload, dict) else {}
        gid = str(body.get("group_id") or "").strip()[:40]
        org = _nova_org_of(conn, user_no)
        grp = conn.execute(
            f"SELECT {_GROUP_COLS} FROM nova_exam_groups WHERE group_id=? AND org_code=?", (gid, org)
        ).fetchone()
        if grp is None:
            return {"ok": True, "removed": 0}
        g = _nova_group_dict(grp)
        if g["created_by"] != int(user_no) and not _nova_group_can_manage(conn, int(user_no), org, g["grade"]):
            return {"ok": False, "error": "not_allowed"}
        conn.execute("DELETE FROM nova_exam_group_items WHERE group_id=?", (gid,))
        conn.execute("DELETE FROM nova_exam_groups WHERE group_id=?", (gid,))
        conn.commit()
        return {"ok": True, "removed": 1}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_scores_group_table(db_path: str, token: object, group_id: object,
                            sort: object = "", order: object = "", tie: object = "") -> dict:
    """批次总分表：每生各科 + 总分 + 班内/年级名次；只统计我能看到的科目与班级。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        gid = str(group_id or "").strip()
        if not gid:
            return {"ok": False, "error": "missing_group"}
        org = _nova_org_of(conn, user_no)
        grp = conn.execute(
            f"SELECT {_GROUP_COLS} FROM nova_exam_groups WHERE group_id=? AND org_code=?", (gid, org)
        ).fetchone()
        if grp is None:
            return {"ok": False, "error": "group_not_found"}
        g = _nova_group_dict(grp)
        scope = _nova_scope(conn, int(user_no))
        if g["created_by"] != int(user_no) and not _nova_group_grade_ok(scope, g["grade"]):
            return {"ok": False, "error": "not_allowed"}

        rows = conn.execute(
            "SELECT i.exam_id, i.owner_user_no, COALESCE(i.subject,''), COALESCE(i.full_score,0), "
            "COALESCE(e.name,''), COALESCE(e.grade,''), COALESCE(e.exam_date,''), COALESCE(e.updated_at,''), "
            "COALESCE(e.org_code,''), COALESCE(e.owner_user_no,e.user_no), COALESCE(e.visibility,'org') "
            "FROM nova_exam_group_items i JOIN nova_exams e "
            "  ON e.exam_id=i.exam_id AND e.user_no=i.owner_user_no "
            "WHERE i.group_id=?", (gid,),
        ).fetchall() or []

        visible: list[dict] = []
        all_subjects: set[str] = set()
        for r in rows:
            sub = str(r[2] or "")
            if not sub:
                continue
            ex = {"exam_id": str(r[0] or ""), "name": str(r[4] or ""), "grade": str(r[5] or ""),
                  "subject": sub, "date": str(r[6] or ""), "updated_at": str(r[7] or ""),
                  "org": str(r[8] or ""), "owner": int(r[9] or 0), "visibility": str(r[10] or "org")}
            access = _nova_access_of(scope, ex)
            all_subjects.add(sub)
            if not access:
                continue
            visible.append({
                "exam_id": ex["exam_id"], "owner": ex["owner"], "subject": sub,
                "full": float(r[3] or 0), "name": ex["name"], "updated_at": ex["updated_at"],
                "access": access,
            })
        subjects = sorted({v["subject"] for v in visible}, key=lambda s: (_nova_subject_rank(s), s))
        hidden = sorted(all_subjects - set(subjects), key=lambda s: (_nova_subject_rank(s), s))

        # 合并：同一学生同一科目多场时以后上传的为准
        merged: dict[str, dict] = {}
        for v in sorted(visible, key=lambda x: str(x["updated_at"] or "")):
            cur = conn.execute(
                "SELECT COALESCE(org_student_key,''), student_key, COALESCE(class_id,''), "
                "COALESCE(class_name,''), COALESCE(no,''), COALESCE(name,''), total, full_score "
                "FROM nova_scores WHERE user_no=? AND exam_id=?", (int(v["owner"]), str(v["exam_id"])),
            )
            for s in (cur.fetchall() or []):
                key = str(s[0] or "") or str(s[1] or "")
                if not key:
                    continue
                row = merged.get(key)
                if row is None:
                    row = {"student_key": key, "class_id": str(s[2] or ""), "class_name": str(s[3] or ""),
                           "grade": str(g["grade"] or ""), "no": str(s[4] or ""), "name": str(s[5] or ""),
                           "subjects": {}, "fulls": {}}
                    merged[key] = row
                if str(s[3] or ""):
                    row["class_name"] = str(s[3] or "")
                if str(s[2] or ""):
                    row["class_id"] = str(s[2] or "")
                if str(s[4] or ""):
                    row["no"] = str(s[4] or "")
                if str(s[5] or ""):
                    row["name"] = str(s[5] or "")
                row["subjects"][v["subject"]] = round(float(s[6] or 0), 2)
                row["fulls"][v["subject"]] = float(s[7] or 0)

        for row in merged.values():
            total = 0.0
            full = 0.0
            missing = []
            for sub in subjects:
                if sub in row["subjects"]:
                    total += row["subjects"][sub]
                    full += row["fulls"].get(sub, 0)
                else:
                    missing.append(sub)
                    row["subjects"][sub] = None
            row["total"] = round(total, 2)
            row["full"] = round(full, 2)
            row["rate"] = _nova_rate(total, full)
            row["missing"] = missing
            row["complete"] = len(missing) == 0

        all_rows = list(merged.values())
        by_class: dict[str, list] = {}
        for row in all_rows:
            by_class.setdefault(row["class_name"], []).append(row)
        class_stats = []
        for cname, rs in by_class.items():
            _nova_rank_by(rs, lambda x: x["total"], complete_first=True)
            for r in rs:
                r["class_rank"] = r.pop("_rank", 0)
                r["class_count"] = len(rs)
            done = [r for r in rs if r.get("complete")]
            totals = [r["total"] for r in done]
            full = max((r["full"] for r in done), default=0.0)
            avg = sum(totals) / len(totals) if totals else 0.0
            class_stats.append({
                "class_name": cname, "class_id": rs[0].get("class_id", "") if rs else "",
                "count": len(rs), "complete": len(done), "incomplete": len(rs) - len(done),
                "avg": round(avg, 2), "full": round(full, 2), "rate": _nova_rate(avg, full),
                "max": round(max(totals), 2) if totals else 0,
                "min": round(min(totals), 2) if totals else 0,
            })
        class_stats.sort(key=lambda x: (_nova_grade_rank(g["grade"]), _nova_natural_key(x["class_name"])))

        _nova_rank_by(all_rows, lambda x: x["total"], complete_first=True)
        for r in all_rows:
            r["grade_rank"] = r.pop("_rank", 0)
            r["grade_count"] = len(all_rows)

        full_rows = _nova_group_full_rows(scope, g["grade"])
        shown = all_rows
        if not full_rows:
            mine = scope.get("classes") or {}
            shown = [r for r in all_rows if r["class_id"] in mine]

        allowed = tuple(list(_NOVA_SORT_BASE) + ["subject:" + s for s in subjects])
        shown, used_keys = _nova_sort_rows(shown, sort, order, tie, allowed)

        done_all = [r for r in all_rows if r.get("complete")]
        overall_full = max((r["full"] for r in done_all), default=0.0)
        overall_avg = round(sum(r["total"] for r in done_all) / len(done_all), 2) if done_all else 0.0

        exams = []
        for v in visible:
            owners = conn.execute(
                "SELECT COALESCE(u.real_name,'') FROM nova_exams e LEFT JOIN users u ON u.user_no=e.user_no "
                "WHERE e.exam_id=? AND e.user_no=?", (str(v["exam_id"]), int(v["owner"])),
            ).fetchone()
            exams.append({
                "exam_id": v["exam_id"], "subject": v["subject"], "name": v["name"],
                "full": v["full"], "owner": v["owner"],
                "owner_name": str((owners or [""])[0] or ""),
                "mine": int(v["owner"]) == int(user_no), "access": v["access"],
            })
        exams.sort(key=lambda x: (_nova_subject_rank(x["subject"]), x["exam_id"]))

        subject_info = []
        for sub in subjects:
            fulls = [v["full"] for v in visible if v["subject"] == sub and v["full"] > 0]
            subject_info.append({
                "subject": sub, "exams": len([v for v in visible if v["subject"] == sub]),
                "full": max(fulls) if fulls else 0,
                "owners": sorted({v["owner"] for v in visible if v["subject"] == sub}),
            })

        return {
            "ok": True,
            "group": {**g, "subjects": subjects, "exams": len(visible)},
            "subjects": subject_info,
            "students": shown,
            "classes": class_stats,
            "overall": {"count": len(all_rows), "complete": len(done_all),
                        "avg": overall_avg, "full": round(overall_full, 2),
                        "rate": _nova_rate(overall_avg, overall_full)},
            "sort": used_keys[0] if used_keys else "total", "sort_keys": used_keys,
            "rank_scope": "grade",
            "full_rows": full_rows,
            "can_manage": g["created_by"] == int(user_no) or _nova_group_can_manage(conn, int(user_no), org, g["grade"]),
            "hidden_subjects": hidden,
            "exams": exams,
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_org_roles_list(db_path: str, token: object) -> dict:
    """本校成绩职务一览（教务干事 / 年级教学干事 / 备课组长）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        org = _nova_org_of(conn, user_no)
        if not org:
            return {"ok": True, "items": [], "teachers": [], "can_manage": False}
        cur = conn.execute(
            "SELECT r.user_no, COALESCE(u.real_name,''), r.role, COALESCE(r.grade,''), COALESCE(r.subject,''), "
            "COALESCE(r.created_at,'') FROM nova_org_roles r LEFT JOIN users u ON u.user_no = r.user_no "
            "WHERE r.org_code=? ORDER BY r.role ASC, r.grade ASC, r.subject ASC",
            (org,),
        )
        items = [{
            "user_no": int(r[0] or 0), "name": str(r[1] or ""), "role": str(r[2] or ""),
            "role_label": _NOVA_ROLE_LABELS.get(str(r[2] or ""), str(r[2] or "")),
            "grade": str(r[3] or ""), "subject": str(r[4] or ""), "created_at": str(r[5] or ""),
        } for r in (cur.fetchall() or [])]
        return {"ok": True, "org_code": org, "items": items,
                "teachers": _nova_org_teachers(conn, org),
                "can_manage": _nova_is_org_admin(conn, int(user_no), org)}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def _nova_class_catalog(conn: sqlite3.Connection, org: str) -> list:
    """本校班级目录：校级班级表 + 名册里出现过的班级（按 class_id 或班名去重）。"""
    out: list[dict] = []
    seen: set[str] = set()
    try:
        for r in conn.execute(
            "SELECT COALESCE(class_id,''), COALESCE(grade,''), COALESCE(name,'') FROM nova_classes WHERE org_code=?",
            (org,),
        ):
            cid, g, n = str(r[0] or ""), str(r[1] or ""), str(r[2] or "").strip()
            k = cid or n
            if n and k and k not in seen:
                seen.add(k)
                out.append({"class_id": cid, "grade": g, "class_name": n})
    except Exception:
        pass
    try:
        for r in conn.execute(
            "SELECT COALESCE(class_id,''), COALESCE(grade,''), COALESCE(class_name,'') FROM nova_org_students WHERE org_code=?",
            (org,),
        ):
            cid, g, n = str(r[0] or ""), str(r[1] or ""), str(r[2] or "").strip()
            k = cid or n
            if n and k and k not in seen:
                seen.add(k)
                out.append({"class_id": cid, "grade": g, "class_name": n})
    except Exception:
        pass
    out.sort(key=lambda x: (x["grade"], x["class_name"]))
    return out


def nova_class_teachers_list(db_path: str, token: object) -> dict:
    """本校班级任课 / 班主任一览：谁在哪个班教哪一科（subject 为空 = 班主任，本班全科）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        org = _nova_org_of(conn, int(user_no))
        if not org:
            return {"ok": True, "items": [], "classes": [], "teachers": [], "can_manage": False}
        cur = conn.execute(
            "SELECT c.class_id, COALESCE(c.grade,''), COALESCE(c.class_name,''), c.user_no, "
            "COALESCE(c.subject,''), COALESCE(u.real_name,''), COALESCE(c.created_at,'') "
            "FROM nova_class_teachers c LEFT JOIN users u ON u.user_no = c.user_no "
            "WHERE c.org_code=? ORDER BY c.grade ASC, c.class_name ASC, c.user_no ASC, c.subject ASC",
            (org,),
        )
        items = [{
            "class_id": str(r[0] or ""), "grade": str(r[1] or ""), "class_name": str(r[2] or ""),
            "user_no": int(r[3] or 0), "subject": str(r[4] or ""), "name": str(r[5] or ""),
            "is_head": not str(r[4] or "").strip(), "created_at": str(r[6] or ""),
        } for r in (cur.fetchall() or [])]
        return {"ok": True, "org_code": org, "items": items,
                "classes": _nova_class_catalog(conn, org),
                "teachers": _nova_org_teachers(conn, org),
                "can_manage": _nova_is_org_admin(conn, int(user_no), org)}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_class_teacher_set(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """设置/取消班级任课或班主任（subject 传空 = 班主任）。仅教务干事/学校管理员可操作。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        org = _nova_org_of(conn, int(user_no))
        if not org:
            return {"ok": False, "error": "no_org"}
        if not _nova_is_org_admin(conn, int(user_no), org):
            return {"ok": False, "error": "not_allowed"}
        p = payload if isinstance(payload, dict) else {}
        target = _nova_clamp_int(p.get("user_no"), 1, 2_000_000_000, 0)
        if not target:
            return {"ok": False, "error": "missing_user"}
        cid = str(p.get("class_id") or "").strip()[:64]
        cname = str(p.get("class_name") or "").strip()[:60]
        grade = str(p.get("grade") or "").strip()[:40]
        subject = str(p.get("subject") or "").strip()[:40]
        if not cname and cid:
            row = conn.execute(
                "SELECT COALESCE(grade,''), COALESCE(name,'') FROM nova_classes WHERE org_code=? AND class_id=?",
                (org, cid),
            ).fetchone()
            if row:
                grade = grade or str(row[0] or "")
                cname = str(row[1] or "").strip()
        if not cname:
            return {"ok": False, "error": "missing_class"}
        if not cid:
            cid = _nova_class_key(org, grade, cname, "")
        if bool(p.get("remove")):
            conn.execute(
                "DELETE FROM nova_class_teachers WHERE org_code=? AND class_id=? AND user_no=? AND subject=?",
                (org, cid, target, subject),
            )
        else:
            conn.execute(
                "INSERT OR REPLACE INTO nova_class_teachers"
                "(org_code, class_id, grade, class_name, user_no, subject, granted_by, created_at) "
                "VALUES(?,?,?,?,?,?,?,?)",
                (org, cid, grade, cname, target, subject, int(user_no), now_iso()),
            )
        conn.commit()
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "class_teacher_set",
                      {"class": cname, "user_no": target, "subject": subject,
                       "remove": bool(p.get("remove"))})
        conn.commit()
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()
    return nova_class_teachers_list(db_path, token)


def nova_org_role_grant(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """授予/收回成绩职务。只有学校管理员或教务干事能操作。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        org = _nova_org_of(conn, user_no)
        if not org:
            return {"ok": False, "error": "no_org"}
        if not _nova_is_org_admin(conn, int(user_no), org):
            return {"ok": False, "error": "not_allowed"}
        p = payload if isinstance(payload, dict) else {}
        target = _nova_clamp_int(p.get("user_no"), 1, 2_000_000_000, 0)
        role = str(p.get("role") or "").strip()
        grade = str(p.get("grade") or "").strip()[:20]
        subject = str(p.get("subject") or "").strip()[:40]
        action = str(p.get("action") or "grant").strip().lower()
        if not target or role not in _NOVA_ROLE_LABELS:
            return {"ok": False, "error": "bad_request"}
        if role == _NOVA_ROLE_SCHOOL_ADMIN:
            grade = subject = ""
        elif role == _NOVA_ROLE_GRADE_ADMIN:
            subject = ""
            if not grade:
                return {"ok": False, "error": "missing_grade"}
        elif role == _NOVA_ROLE_SUBJECT_LEAD:
            if not grade or not subject:
                return {"ok": False, "error": "missing_grade_subject"}
        cur = conn.execute("SELECT 1 FROM user_orgs WHERE user_no=? AND org_code=?", (target, org))
        if not cur.fetchone():
            return {"ok": False, "error": "unknown_teacher"}
        t = now_iso()
        if action == "revoke":
            conn.execute(
                "DELETE FROM nova_org_roles WHERE user_no=? AND org_code=? AND role=? AND grade=? AND subject=?",
                (target, org, role, grade, subject),
            )
        else:
            conn.execute(
                "INSERT OR REPLACE INTO nova_org_roles(user_no, org_code, role, grade, subject, granted_by, created_at) "
                "VALUES(?,?,?,?,?,?,?)", (target, org, role, grade, subject, int(user_no), t),
            )
        _audit_append(conn, f"user:{user_no}", str(ip or ""), "nova_role_" + ("revoke" if action == "revoke" else "grant"),
                      {"target": target, "role": role, "grade": grade, "subject": subject})
        conn.commit()
        return nova_org_roles_list(db_path, token)
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_score_roles(db_path: str, auth: dict | None, org_code: object = "") -> dict:
    """管理端：本校成绩职务一览 + 可授予的老师名单。"""
    if not auth:
        return {"ok": False, "error": "unauthorized"}
    org = str((auth or {}).get("admin_org_code") or "").strip() or str(org_code or "").strip().upper()
    if not org:
        return {"ok": False, "error": "missing_org"}
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        cur = conn.execute(
            "SELECT r.user_no, COALESCE(u.real_name,''), r.role, COALESCE(r.grade,''), COALESCE(r.subject,''), "
            "COALESCE(r.created_at,'') FROM nova_org_roles r LEFT JOIN users u ON u.user_no = r.user_no "
            "WHERE r.org_code=? ORDER BY r.role ASC, r.grade ASC, r.subject ASC",
            (org,),
        )
        items = [{
            "user_no": int(r[0] or 0), "name": str(r[1] or ""), "role": str(r[2] or ""),
            "role_label": _NOVA_ROLE_LABELS.get(str(r[2] or ""), str(r[2] or "")),
            "grade": str(r[3] or ""), "subject": str(r[4] or ""), "created_at": str(r[5] or ""),
        } for r in (cur.fetchall() or [])]
        return {"ok": True, "org_code": org, "items": items,
                "teachers": _nova_org_teachers(conn, org), "can_manage": True}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_parent_list(db_path: str, auth: dict | None, org_code: object = "", q: object = "",
                      limit: object = 500) -> dict:
    """管理端：家长账号一览（带学校归属与孩子）。家长按绑定的孩子归属学校。"""
    if not auth:
        return {"ok": False, "error": "unauthorized"}
    org = str((auth or {}).get("admin_org_code") or "").strip() or str(org_code or "").strip().upper()
    kw = str(q or "").strip()
    try:
        lim = max(1, min(1000, int(limit)))
    except Exception:
        lim = 500
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        where = ["COALESCE(u.role,'')='parent'"]
        args: list = []
        if org:
            where.append("EXISTS (SELECT 1 FROM nova_parent_students ps WHERE ps.parent_user_no=u.user_no AND ps.org_code=?)")
            args.append(org)
        if kw:
            like = f"%{kw}%"
            # 除了家长本人，也能按孩子的姓名 / 学号 / 班级搜到账号
            where.append(
                "(u.phone LIKE ? OR COALESCE(u.real_name,'') LIKE ? OR EXISTS ("
                "SELECT 1 FROM nova_parent_students ps "
                "LEFT JOIN nova_org_students os ON os.student_key=ps.student_key "
                "LEFT JOIN nova_students ns ON ns.student_key=ps.student_key "
                "WHERE ps.parent_user_no=u.user_no AND ("
                "COALESCE(os.name,'') LIKE ? OR COALESCE(ns.name,'') LIKE ? OR "
                "COALESCE(os.no,'') LIKE ? OR COALESCE(os.class_name,'') LIKE ?)))"
            )
            args += [like, like, like, like, like, like]
        rows = conn.execute(
            "SELECT u.user_no, COALESCE(u.phone,''), COALESCE(u.real_name,''), COALESCE(u.status,'active'), "
            "COALESCE(u.created_at,'') FROM users u WHERE " + " AND ".join(where) +
            " ORDER BY u.user_no DESC LIMIT ?",
            tuple(args) + (lim,),
        ).fetchall() or []
        org_names: dict[str, str] = {}
        items = []
        for r in rows:
            uno = int(r[0] or 0)
            kids = _nova_children_of(conn, uno)
            orgs = [str(x[0] or "") for x in (conn.execute(
                "SELECT DISTINCT COALESCE(org_code,'') FROM nova_parent_students WHERE parent_user_no=?",
                (uno,),
            ).fetchall() or []) if str(x[0] or "").strip()]
            oc = orgs[0] if orgs else ""
            if oc and oc not in org_names:
                on = conn.execute("SELECT COALESCE(org_name,'') FROM organizations WHERE org_code=?", (oc,)).fetchone()
                org_names[oc] = str((on or [""])[0] or "")
            lg = conn.execute(
                "SELECT COALESCE(created_at,''), COALESCE(ip,'') FROM user_login_logs WHERE user_no=? ORDER BY id DESC LIMIT 1",
                (uno,),
            ).fetchone()
            items.append({
                "user_no": uno, "phone": str(r[1] or ""), "real_name": str(r[2] or ""),
                "status": str(r[3] or "active"), "created_at": str(r[4] or ""),
                "org_code": oc, "org_name": org_names.get(oc, ""), "orgs": orgs,
                "children": kids, "child_count": len(kids),
                "last_login": {"at": str((lg or ["", ""])[0] or ""), "ip": str((lg or ["", ""])[1] or "")},
            })
        return {"ok": True, "org_code": org, "total": len(items), "items": items}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_class_teachers(db_path: str, auth: dict | None, org_code: object = "") -> dict:
    """管理端：本校班级任课 / 班主任一览。"""
    if not auth:
        return {"ok": False, "error": "unauthorized"}
    org = str((auth or {}).get("admin_org_code") or "").strip() or str(org_code or "").strip().upper()
    if not org:
        return {"ok": False, "error": "missing_org"}
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        cur = conn.execute(
            "SELECT c.class_id, COALESCE(c.grade,''), COALESCE(c.class_name,''), c.user_no, "
            "COALESCE(c.subject,''), COALESCE(u.real_name,''), COALESCE(c.created_at,'') "
            "FROM nova_class_teachers c LEFT JOIN users u ON u.user_no = c.user_no "
            "WHERE c.org_code=? ORDER BY c.grade ASC, c.class_name ASC, c.user_no ASC, c.subject ASC",
            (org,),
        )
        items = [{
            "class_id": str(r[0] or ""), "grade": str(r[1] or ""), "class_name": str(r[2] or ""),
            "user_no": int(r[3] or 0), "subject": str(r[4] or ""), "name": str(r[5] or ""),
            "is_head": not str(r[4] or "").strip(), "created_at": str(r[6] or ""),
        } for r in (cur.fetchall() or [])]
        return {"ok": True, "org_code": org, "items": items,
                "classes": _nova_class_catalog(conn, org),
                "teachers": _nova_org_teachers(conn, org), "can_manage": True}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_class_teacher_set(db_path: str, auth: dict | None, payload: object, ip: object = "") -> dict:
    """管理端：设置/取消班级任课或班主任（subject 传空 = 班主任）。"""
    if not auth:
        return {"ok": False, "error": "unauthorized"}
    p = payload if isinstance(payload, dict) else {}
    org = str((auth or {}).get("admin_org_code") or "").strip() or str(p.get("org_code") or "").strip().upper()
    if not org:
        return {"ok": False, "error": "missing_org"}
    target = _nova_clamp_int(p.get("user_no"), 1, 2_000_000_000, 0)
    if not target:
        return {"ok": False, "error": "missing_user"}
    cid = str(p.get("class_id") or "").strip()[:64]
    cname = str(p.get("class_name") or "").strip()[:60]
    grade = str(p.get("grade") or "").strip()[:40]
    subject = str(p.get("subject") or "").strip()[:40]
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        if not cname and cid:
            row = conn.execute(
                "SELECT COALESCE(grade,''), COALESCE(name,'') FROM nova_classes WHERE org_code=? AND class_id=?",
                (org, cid),
            ).fetchone()
            if row:
                grade = grade or str(row[0] or "")
                cname = str(row[1] or "").strip()
        if not cname:
            return {"ok": False, "error": "missing_class"}
        if not cid:
            cid = _nova_class_key(org, grade, cname, "")
        if bool(p.get("remove")):
            conn.execute(
                "DELETE FROM nova_class_teachers WHERE org_code=? AND class_id=? AND user_no=? AND subject=?",
                (org, cid, target, subject),
            )
        else:
            cur = conn.execute("SELECT 1 FROM user_orgs WHERE user_no=? AND org_code=?", (target, org))
            if not cur.fetchone():
                return {"ok": False, "error": "unknown_teacher"}
            conn.execute(
                "INSERT OR REPLACE INTO nova_class_teachers"
                "(org_code, class_id, grade, class_name, user_no, subject, granted_by, created_at) "
                "VALUES(?,?,?,?,?,?,?,?)",
                (org, cid, grade, cname, target, subject, int((auth or {}).get("user_no") or 0), now_iso()),
            )
        _audit_append(conn, str((auth or {}).get("actor") or "admin"), str(ip or ""),
                      "class_teacher_" + ("revoke" if bool(p.get("remove")) else "grant"),
                      {"org": org, "class": cname, "target": target, "subject": subject})
        conn.commit()
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()
    return admin_class_teachers(db_path, auth, org)


def admin_score_role_grant(db_path: str, auth: dict | None, payload: object, ip: object = "") -> dict:
    """管理端授予/收回成绩职务（学校管理员只能管自己学校，超管按 payload.org_code）。"""
    if not auth:
        return {"ok": False, "error": "unauthorized"}
    p = payload if isinstance(payload, dict) else {}
    org = str((auth or {}).get("admin_org_code") or "").strip() or str(p.get("org_code") or "").strip().upper()
    if not org:
        return {"ok": False, "error": "missing_org"}
    target = _nova_clamp_int(p.get("user_no"), 1, 2_000_000_000, 0)
    role = str(p.get("role") or "").strip()
    grade = str(p.get("grade") or "").strip()[:20]
    subject = str(p.get("subject") or "").strip()[:40]
    action = str(p.get("action") or "grant").strip().lower()
    if not target or role not in _NOVA_ROLE_LABELS:
        return {"ok": False, "error": "bad_request"}
    if role == _NOVA_ROLE_SCHOOL_ADMIN:
        grade = subject = ""
    elif role == _NOVA_ROLE_GRADE_ADMIN:
        subject = ""
        if not grade:
            return {"ok": False, "error": "missing_grade"}
    elif role == _NOVA_ROLE_SUBJECT_LEAD and (not grade or not subject):
        return {"ok": False, "error": "missing_grade_subject"}

    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        cur = conn.execute("SELECT 1 FROM user_orgs WHERE user_no=? AND org_code=?", (target, org))
        if not cur.fetchone():
            return {"ok": False, "error": "unknown_teacher"}
        if action == "revoke":
            conn.execute(
                "DELETE FROM nova_org_roles WHERE user_no=? AND org_code=? AND role=? AND grade=? AND subject=?",
                (target, org, role, grade, subject))
        else:
            conn.execute(
                "INSERT OR REPLACE INTO nova_org_roles(user_no, org_code, role, grade, subject, granted_by, created_at) "
                "VALUES(?,?,?,?,?,?,?)", (target, org, role, grade, subject, int((auth or {}).get("user_no") or 0), now_iso()))
        _audit_append(conn, str((auth or {}).get("actor") or "admin"), str(ip or ""),
                      "score_role_" + ("revoke" if action == "revoke" else "grant"),
                      {"org": org, "target": target, "role": role, "grade": grade, "subject": subject})
        conn.commit()
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()
    return admin_score_roles(db_path, auth, org)


@route("GET", "/nova/scores/list")
def handle_nova_scores_list(h, q, payload=None):
    h._send_result(nova_scores_list(
        h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0],
        (q.get("grade") or [""])[0], (q.get("subject") or [""])[0],
        (q.get("class_id") or [""])[0], (q.get("teacher_no") or ["0"])[0],
    ))


@route("GET", "/nova/scores/scope")
def handle_nova_scores_scope(h, q, payload=None):
    h._send_result(nova_scores_scope(h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0]))


@route("GET", "/nova/scores/overview")
def handle_nova_scores_overview(h, q, payload=None):
    h._send_result(nova_scores_overview(
        h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0],
        (q.get("grade") or [""])[0], (q.get("subject") or [""])[0],
    ))


@route("GET", "/nova/org/roles")
def handle_nova_org_roles(h, q, payload=None):
    h._send_result(nova_org_roles_list(h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0]))


@route("POST", "/nova/org/roles/grant")
def handle_nova_org_role_grant(h, q, payload=None):
    h._send_result(nova_org_role_grant(
        h.server.db_path, _token(h, q, payload), payload, str(h.client_address[0] or ""),
    ))


@route("GET", "/nova/org/class_teachers")
def handle_nova_class_teachers(h, q, payload=None):
    h._send_result(nova_class_teachers_list(
        h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0],
    ))


@route("POST", "/nova/org/class_teachers/set")
def handle_nova_class_teacher_set(h, q, payload=None):
    h._send_result(nova_class_teacher_set(
        h.server.db_path, _token(h, q, payload), payload, str(h.client_address[0] or ""),
    ))


def nova_parent_overview(db_path: str, token: object) -> dict:
    """老师侧「家长管理」总览：不依赖某一场考试，直接按班级名册统计家长注册情况。

    - 数据源优先用 class_rosters（老师上传的名册），没有名册时退回最近一场考试的学生；
    - 每个学生给出：已绑定几个家长、有没有还没用的绑定码；
    - 顶层给出：学生总数 / 已注册 / 未注册 / 待用码合计，手机端一眼能看完。
    """
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        _nova_backfill_org(conn)
        org = _nova_org_of(conn, int(user_no))
        uid = int(user_no)

        raw: list = []
        row = conn.execute("SELECT payload FROM class_rosters WHERE user_no=?", (uid,)).fetchone()
        if row:
            try:
                data = json.loads(str(row[0] or "") or "{}")
                if isinstance(data, dict) and isinstance(data.get("classes"), list):
                    raw = data["classes"]
            except Exception:
                raw = []

        fallback_grade = ""
        if not raw:
            # 名册还没同步：用最近一场考试的学生兜底（至少能看到家长绑定情况）
            ex = conn.execute(
                "SELECT exam_id, COALESCE(grade,'') FROM nova_exams WHERE user_no=? "
                "ORDER BY COALESCE(exam_date,'') DESC, updated_at DESC LIMIT 1", (uid,),
            ).fetchone()
            if ex:
                fallback_grade = str(ex[1] or "")
                groups: dict[str, list] = {}
                for sk, ok, cname, no, name in conn.execute(
                    "SELECT COALESCE(student_key,''), COALESCE(org_student_key,''), COALESCE(class_name,''), "
                    "COALESCE(no,''), COALESCE(name,'') FROM nova_scores WHERE user_no=? AND exam_id=? "
                    "ORDER BY class_name, no", (uid, str(ex[0])),
                ).fetchall() or []:
                    groups.setdefault(str(cname or ""), []).append({
                        "student_key": str(ok or sk or ""), "local_key": str(sk or ""),
                        "no": str(no or ""), "name": str(name or ""), "class_name": str(cname or ""),
                    })
                raw = [{"id": "", "name": n, "students": v} for n, v in groups.items()]

        now = datetime.now(timezone.utc)
        classes = []
        flat: list[tuple[dict, set[str]]] = []
        for c in raw:
            if not isinstance(c, dict):
                continue
            cid = str(c.get("id") or "").strip()
            cname = str(c.get("name") or "").strip()
            if not cid and not cname:
                continue
            grade = _nova_grade_of_class(conn, org, cid, cname) or fallback_grade
            students = []
            for s in (c.get("students") or []):
                if not isinstance(s, dict):
                    continue
                no = str(s.get("no") or "").strip()[:32]
                name = str(s.get("name") or "").strip()[:40]
                if not no and not name:
                    continue
                canon = _nova_org_student_key(org, grade, cid, cname, no, name)
                local = _nova_student_key(uid, cid, no, name)
                keys = {k for k in (set(_nova_key_set(conn, canon)) | {canon, local}) if k}
                stu = {
                    "student_key": canon, "local_key": local,
                    "no": no, "name": name, "class_name": cname,
                    "parents": 0, "pending_codes": 0,
                    "pending_code": "", "pending_expires_at": "",
                    "last_view_at": "", "views": 0,
                }
                students.append(stu)
                flat.append((stu, keys))
            if not students:
                continue
            classes.append({
                "class_id": cid, "class_name": cname, "grade": grade,
                "total": 0, "bound": 0, "unbound": 0, "pending": 0,
                "students": students,
            })

        # 绑定 / 待用码 / 查看：按校级 key 归并后各查一次（10 个班也是常数级查询）
        key_map: dict[str, str] = {}
        for stu, keys in flat:
            for k in keys:
                key_map.setdefault(k, stu["student_key"])
        parents_by: dict[str, set[int]] = {}
        codes_by: dict[str, tuple[str, str]] = {}
        views_by: dict[str, tuple[str, int]] = {}
        if key_map:
            all_keys = list(key_map.keys())
            # 分批查：10 个班 ≈ 上千个 key，避免 SQLite 的变量个数上限
            for start in range(0, len(all_keys), 400):
                part = all_keys[start:start + 400]
                marks = ",".join(["?"] * len(part))
                keys_arg = tuple(part)
                for sk, pn in conn.execute(
                    f"SELECT student_key, parent_user_no FROM nova_parent_students "
                    f"WHERE student_key IN ({marks})", keys_arg,
                ).fetchall() or []:
                    canon = key_map.get(str(sk or ""))
                    if canon:
                        parents_by.setdefault(canon, set()).add(int(pn or 0))
                for sk, code0, exp0 in conn.execute(
                    f"SELECT student_key, COALESCE(code,''), COALESCE(expires_at,'') FROM nova_bind_codes "
                    f"WHERE used_at='' AND revoked=0 AND student_key IN ({marks}) ORDER BY created_at DESC",
                    keys_arg,
                ).fetchall() or []:
                    canon = key_map.get(str(sk or ""))
                    if not canon or canon in codes_by:
                        continue
                    dt = _parse_iso(str(exp0 or ""))
                    if dt is not None and (dt if dt.tzinfo else dt.replace(tzinfo=timezone.utc)) > now:
                        codes_by[canon] = (str(code0 or ""), str(exp0 or ""))
                for sk, last0, cnt0 in conn.execute(
                    f"SELECT student_key, COALESCE(MAX(last_at),''), COALESCE(SUM(views),0) "
                    f"FROM nova_parent_views WHERE student_key IN ({marks}) GROUP BY student_key",
                    keys_arg,
                ).fetchall() or []:
                    canon = key_map.get(str(sk or ""))
                    if not canon:
                        continue
                    prev = views_by.get(canon)
                    if prev is None or str(last0 or "") > prev[0]:
                        views_by[canon] = (str(last0 or ""), int(cnt0 or 0))

        t_students = t_bound = t_pending = 0
        for c in classes:
            bound = pending_total = 0
            for stu in c["students"]:
                canon = stu["student_key"]
                parents = len(parents_by.get(canon) or ())
                stu["parents"] = parents
                code0, exp0 = codes_by.get(canon, ("", ""))
                stu["pending_codes"] = 1 if code0 else 0
                stu["pending_code"] = code0
                stu["pending_expires_at"] = exp0
                last0, cnt0 = views_by.get(canon, ("", 0))
                stu["last_view_at"] = last0
                stu["views"] = cnt0
                if parents > 0:
                    bound += 1
                if code0:
                    pending_total += 1
            n = len(c["students"])
            c["total"] = n
            c["bound"] = bound
            c["unbound"] = n - bound
            c["pending"] = pending_total
            t_students += n
            t_bound += bound
            t_pending += pending_total

        classes.sort(key=lambda x: (x["grade"], x["class_name"]))
        return {
            "ok": True,
            "classes": classes,
            "totals": {
                "students": t_students,
                "bound": t_bound,
                "unbound": t_students - t_bound,
                "pending": t_pending,
                "rate": round(t_bound * 100.0 / t_students, 1) if t_students else 0,
            },
            "parent_limit": _NOVA_MAX_PARENTS_PER_STUDENT,
            "org_code": org,
            "from_roster": bool(row),
        }
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


@route("GET", "/nova/scores/bindings")
def handle_nova_scores_bindings(h, q, payload=None):
    h._send_result(nova_scores_bindings(
        h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0], (q.get("exam_id") or [""])[0],
    ))


def nova_scores_parent_views(db_path: str, token: object, exam_id: object) -> dict:
    """老师侧：某场次每个学生的「家长已看 / 未看」统计。

    判定口径：本次成绩上传（nova_exams.updated_at）之后，是否有任意一位绑定家长
    打开过这个孩子的成绩页（/parent/report）。重新上传成绩后自动重置为未看。
    """
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), _NOVA_SCORE_FEATURE)
        if err:
            return err
        eid = str(exam_id or "").strip()
        if not eid:
            return {"ok": False, "error": "missing_exam"}
        row = conn.execute(
            "SELECT COALESCE(updated_at,'') FROM nova_exams WHERE user_no=? AND exam_id=?",
            (int(user_no), eid),
        ).fetchone()
        updated = str((row or [""])[0] or "")
        cur = conn.execute(
            "SELECT COALESCE(org_student_key,''), student_key, COALESCE(no,''), COALESCE(name,''), COALESCE(class_name,'') "
            "FROM nova_scores WHERE user_no=? AND exam_id=? ORDER BY class_name ASC, no ASC",
            (int(user_no), eid),
        )
        items = []
        key_to_canon: dict[str, str] = {}
        for r in (cur.fetchall() or []):
            canon = str(r[0] or "").strip() or str(r[1] or "").strip()
            if not canon:
                continue
            items.append({
                "student_key": canon,
                "no": str(r[2] or ""),
                "name": str(r[3] or ""),
                "class_name": str(r[4] or ""),
            })
            for k in (_nova_key_set(conn, canon) or [canon]):
                key_to_canon[k] = canon
        stats: dict[str, tuple[str, int]] = {}
        if key_to_canon:
            keys = list(key_to_canon.keys())
            marks = ",".join(["?"] * len(keys))
            cur = conn.execute(
                f"SELECT student_key, MAX(last_at), SUM(views) FROM nova_parent_views "
                f"WHERE student_key IN ({marks}) GROUP BY student_key",
                tuple(keys),
            )
            for r in (cur.fetchall() or []):
                canon = key_to_canon.get(str(r[0] or ""))
                if not canon:
                    continue
                last = str(r[1] or "")
                prev = stats.get(canon)
                if prev is None or last > prev[0]:
                    stats[canon] = (last, int(r[2] or 0))
        out = []
        for it in items:
            last, cnt = stats.get(it["student_key"], ("", 0))
            viewed = bool(last) and (not updated or last >= updated)
            out.append({**it, "last_view_at": last, "views": cnt, "viewed": viewed})
        return {"ok": True, "exam_id": eid, "updated_at": updated, "items": out}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


@route("GET", "/nova/scores/parent_views")
def handle_nova_scores_parent_views(h, q, payload=None):
    h._send_result(nova_scores_parent_views(
        h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0], (q.get("exam_id") or [""])[0],
    ))


@route("GET", "/nova/scores/parent_overview")
def handle_nova_parent_overview(h, q, payload=None):
    h._send_result(nova_parent_overview(
        h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0],
    ))


@route("GET", "/nova/scores/exam_detail")
def handle_nova_scores_exam_detail(h, q, payload=None):
    h._send_result(nova_scores_exam_detail(
        h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0], (q.get("exam_id") or [""])[0],
        (q.get("sort") or [""])[0], (q.get("order") or [""])[0], (q.get("tie") or [""])[0],
    ))


@route("GET", "/nova/scores/groups")
def handle_nova_scores_groups(h, q, payload=None):
    h._send_result(nova_scores_groups(h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0]))


@route("GET", "/nova/scores/groups/table")
def handle_nova_scores_group_table(h, q, payload=None):
    h._send_result(nova_scores_group_table(
        h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0], (q.get("group_id") or [""])[0],
        (q.get("sort") or [""])[0], (q.get("order") or [""])[0], (q.get("tie") or [""])[0],
    ))


@route("POST", "/nova/scores/groups/create")
def handle_nova_scores_group_create(h, q, payload=None):
    h._send_result(nova_scores_group_create(
        h.server.db_path, _token(h, q, payload), payload, str(h.client_address[0] or ""),
    ))


@route("POST", "/nova/scores/groups/join")
def handle_nova_scores_group_join(h, q, payload=None):
    h._send_result(nova_scores_group_join(
        h.server.db_path, _token(h, q, payload), payload, str(h.client_address[0] or ""),
    ))


@route("POST", "/nova/scores/groups/leave")
def handle_nova_scores_group_leave(h, q, payload=None):
    h._send_result(nova_scores_group_leave(
        h.server.db_path, _token(h, q, payload), payload, str(h.client_address[0] or ""),
    ))


@route("POST", "/nova/scores/groups/delete")
def handle_nova_scores_group_delete(h, q, payload=None):
    h._send_result(nova_scores_group_delete(
        h.server.db_path, _token(h, q, payload), payload, str(h.client_address[0] or ""),
    ))


@route("GET", "/nova/scores/history")
def handle_nova_scores_history(h, q, payload=None):
    h._send_result(nova_scores_student_history(
        h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0], (q.get("student_key") or [""])[0],
    ))


@route("GET", "/parent/me")
def handle_nova_parent_me(h, q, payload=None):
    h._send_result(nova_parent_me(h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0]))


@route("GET", "/parent/children")
def handle_nova_parent_children(h, q, payload=None):
    h._send_result(nova_parent_children_api(h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0]))


@route("GET", "/parent/code_info")
def handle_nova_parent_code_info(h, q, payload=None):
    h._send_result(nova_parent_code_info(
        h.server.db_path,
        (q.get("c") or [""])[0],
    ))


def nova_parent_code_info(db_path: str, code: object) -> dict:
    """家长注册前预览绑定码对应的学生（只读、不消费码）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        return _nova_code_preview(conn, code)
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


@route("GET", "/parent/report")
def handle_nova_parent_report(h, q, payload=None):
    h._send_result(nova_parent_report(
        h.server.db_path,
        h._bearer_token(q) or (q.get("token") or [""])[0],
        (q.get("child") or [""])[0],
        str(h.client_address[0] or ""),
    ))


@route("GET", "/parent/family")
def handle_nova_parent_family(h, q, payload=None):
    h._send_result(nova_parent_family(
        h.server.db_path,
        h._bearer_token(q) or (q.get("token") or [""])[0],
        (q.get("child") or [""])[0],
    ))


@route("GET", "/nova/scores/family")
def handle_nova_scores_family(h, q, payload=None):
    h._send_result(nova_scores_family(
        h.server.db_path,
        h._bearer_token(q) or (q.get("token") or [""])[0],
        (q.get("student_key") or [""])[0],
    ))


@route("POST", "/nova/scores/unbind")
def handle_nova_scores_unbind(h, q, payload=None):
    p = payload if isinstance(payload, dict) else {}
    h._send_result(nova_scores_unbind(
        h.server.db_path,
        _token(h, q, p),
        p.get("student_key"),
        p.get("parent_user_no"),
        str(h.client_address[0] or ""),
    ))


@route("POST", "/nova/scores/upload")
def handle_nova_scores_upload(h, q, payload=None):
    h._send_result(nova_scores_upload(h.server.db_path, _token(h, q, payload), payload, str(h.client_address[0] or "")))


@route("POST", "/nova/scores/bindcode")
def handle_nova_scores_bindcode(h, q, payload=None):
    h._send_result(nova_scores_bindcode(h.server.db_path, _token(h, q, payload), payload, str(h.client_address[0] or "")))


@route("POST", "/nova/scores/bindcodes")
def handle_nova_scores_bindcodes(h, q, payload=None):
    h._send_result(nova_scores_bindcodes(h.server.db_path, _token(h, q, payload), payload, str(h.client_address[0] or "")))
