# -*- coding: utf-8 -*-
"""Nova 小考线 · 批改图云端存档（老师主动选择 + 家长只读）。

- `POST /nova/exam/archive/upload`：老师上传**已压缩**的批改图（JPEG，单张上限 900KB）
- `GET  /nova/exam/archive/image`：老师（本人场次）或家长（已绑定孩子）取图
- `GET  /nova/exam/archive/list`：老师看某场次已存了哪些学生的哪些页

设计约束（与需求一致）：
1. **只存压缩后的 JPEG**：客户端上传前已缩到长边 ≤1400、质量 72，通常 150–350KB；
   服务端再校验一次大小，避免把原图（几 MB）塞进硬盘。
2. 文件按 `根目录/单位/场次/学生_页.jpg` 落盘，元信息记 `nova_exam_images`；
   查看走接口（不暴露静态目录），家长只能看自己绑定的孩子。
3. 上传与否由老师逐次选择，不上传不影响成绩上云。
"""

from __future__ import annotations

import base64
import os
import re
import sqlite3
import traceback

from core.auth import _campus_guard
from core.common import now_iso
from core.routes import route
from core.runtime import host
from features.scores import (
    _NOVA_ACCESS_FULL,
    _nova_access_of,
    _nova_class_key,
    _nova_key_set,
    _nova_org_of,
    _nova_org_student_key,
    _nova_parent_guard,
    _nova_scope,
    _nova_student_key,
)

NOVA_ARCHIVE_MAX_BYTES = 900 * 1024        # 单张上限（客户端压缩后通常 150–350KB）
NOVA_ARCHIVE_MAX_SIDE = 2000               # 服务端只做记录校验：超过这个边长视为原图，拒收
_SAFE_RE = re.compile(r"^[A-Za-z0-9_.-]{1,80}$")


def _ensure_tables(conn) -> None:
    host("ensure_tables")(conn)


def archive_root() -> str:
    """存档根目录；可用环境变量 NOVA_ARCHIVE_DIR 覆盖（默认在 /opt/yunxiang 下）。"""
    return os.path.realpath(os.environ.get("NOVA_ARCHIVE_DIR") or "/opt/yunxiang/nova_archive")


def _safe(part: object, fallback: str = "x") -> str:
    s = str(part or "").strip()
    return s if _SAFE_RE.match(s) else fallback


def _file_path(org_code: str, user_no: int, exam_id: str, student_key: str, page_no: int) -> str:
    root = archive_root()
    path = os.path.join(root, _safe(org_code or "global"), str(int(user_no)),
                        _safe(exam_id), f"{_safe(student_key)}_p{int(page_no)}.jpg")
    real = os.path.realpath(path)
    if not real.startswith(root + os.sep):
        raise ValueError("bad archive path")
    return real


def nova_archive_upload(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """老师上传一张批改图。payload: exam_id / student_key 或 (class_id,no,name) / page_no / width / height / data(base64)。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), "score_cloud")
        if err:
            return err
        p = payload if isinstance(payload, dict) else {}
        exam_id = str(p.get("exam_id") or "").strip()[:64]
        if not exam_id:
            return {"ok": False, "error": "missing_exam"}
        cur = conn.execute("SELECT COALESCE(grade,''), COALESCE(class_names,'') FROM nova_exams WHERE user_no=? AND exam_id=?",
                           (int(user_no), exam_id))
        erow = cur.fetchone()
        if not erow:
            return {"ok": False, "error": "exam_not_found"}
        raw = p.get("data")
        if not isinstance(raw, str) or not raw:
            return {"ok": False, "error": "missing_image"}
        try:
            data = base64.b64decode(raw, validate=False)
        except Exception:
            return {"ok": False, "error": "bad_image"}
        if len(data) < 200 or len(data) > NOVA_ARCHIVE_MAX_BYTES:
            return {"ok": False, "error": "image_too_large" if len(data) > 200 else "bad_image"}
        if not (data[:3] == b"\xff\xd8\xff"):
            return {"ok": False, "error": "not_jpeg"}
        try:
            width = max(0, min(NOVA_ARCHIVE_MAX_SIDE, int(p.get("width") or 0)))
            height = max(0, min(NOVA_ARCHIVE_MAX_SIDE, int(p.get("height") or 0)))
        except Exception:
            width = height = 0
        key = str(p.get("student_key") or "").strip()
        if not key:
            # 与成绩上传同一口径：先按 学号+姓名 在本场成绩里认人（最可靠），
            # 认不到再按班级信息算校级学生身份。
            cname = str(p.get("class_name") or "").strip()
            no = str(p.get("no") or "").strip()
            name = str(p.get("name") or "").strip()
            row = conn.execute(
                "SELECT COALESCE(org_student_key,''), COALESCE(class_name,'') FROM nova_scores "
                "WHERE user_no=? AND exam_id=? AND COALESCE(no,'')=? AND COALESCE(name,'')=? LIMIT 1",
                (int(user_no), exam_id, no, name),
            ).fetchone()
            if row and str(row[0] or ""):
                key = str(row[0])
                cname = cname or str(row[1] or "")
            else:
                org_code0 = _nova_org_of(conn, user_no)
                grade = str(erow[0] or "").strip()
                cid = _nova_class_key(org_code0, grade, cname, p.get("class_id"))
                key = _nova_org_student_key(org_code0, grade, cid, cname, no, name)
                if not key:
                    key = _nova_student_key(user_no, p.get("class_id"), no, name)
        key = _safe(key)
        try:
            page_no = max(1, min(99, int(p.get("page_no") or 1)))
        except Exception:
            page_no = 1

        # 单位代码用于分目录（管理员/无单位时落 global）
        cur = conn.execute(
            "SELECT COALESCE(uo.org_code,'') FROM user_orgs uo WHERE uo.user_no=? LIMIT 1",
            (int(user_no),),
        )
        org_row = cur.fetchone()
        org_code = str((org_row or [""])[0] or "").strip()

        # 老师重新上传整场（第一张带 reset=true）：先清空本场次旧图，避免页数变少时留下过期页
        # 分班上传时只清这个班的图，不能把另一个班已经传好的图删掉
        scoped = "scope_class" in p
        scope_class = str(p.get("scope_class") or "").strip()[:60]
        if bool(p.get("reset")):
            old = conn.execute(
                "SELECT student_key, page_no FROM nova_exam_images WHERE user_no=? AND exam_id=?",
                (int(user_no), exam_id),
            ).fetchall()
            keep_keys: set[str] = set()
            if scoped:
                for sk, ok in conn.execute(
                    "SELECT COALESCE(student_key,''), COALESCE(org_student_key,'') FROM nova_scores "
                    "WHERE user_no=? AND exam_id=? AND COALESCE(class_name,'')=?",
                    (int(user_no), exam_id, scope_class),
                ).fetchall() or []:
                    for k in ((sk or ""), (ok or "")):
                        if k:
                            keep_keys.add(str(k))
                            keep_keys.update(_nova_key_set(conn, str(k)))
            for r in old:
                key = str(r[0] or "")
                if scoped and key not in keep_keys:
                    continue
                try:
                    os.remove(_file_path(org_code, int(user_no), exam_id, key, int(r[1] or 1)))
                except Exception:
                    pass
                conn.execute(
                    "DELETE FROM nova_exam_images WHERE user_no=? AND exam_id=? AND student_key=? AND page_no=?",
                    (int(user_no), exam_id, key, int(r[1] or 1)),
                )

        path = _file_path(org_code, int(user_no), exam_id, key, page_no)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "wb") as f:
            f.write(data)
        t = now_iso()
        conn.execute(
            "INSERT OR REPLACE INTO nova_exam_images(user_no, exam_id, student_key, page_no, bytes, width, height, created_at) "
            "VALUES(?,?,?,?,?,?,?,?)",
            (int(user_no), exam_id, key, page_no, len(data), width, height, t),
        )
        conn.commit()
        return {"ok": True, "exam_id": exam_id, "student_key": key, "page_no": page_no,
                "bytes": len(data), "updated_at": t}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def nova_archive_list(db_path: str, token: object, exam_id: object) -> dict:
    """老师侧：某场次已存档的图片（按学生分组，供界面显示"已上传 N 张"）。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), "score_cloud")
        if err:
            return err
        eid = str(exam_id or "").strip()
        cur = conn.execute(
            "SELECT student_key, page_no, bytes, width, height, created_at FROM nova_exam_images "
            "WHERE user_no=? AND exam_id=? ORDER BY student_key, page_no",
            (int(user_no), eid),
        )
        items = [{"student_key": str(r[0] or ""), "page_no": int(r[1] or 1), "bytes": int(r[2] or 0),
                  "width": int(r[3] or 0), "height": int(r[4] or 0), "created_at": str(r[5] or "")}
                 for r in (cur.fetchall() or [])]
        total_bytes = sum(i["bytes"] for i in items)
        return {"ok": True, "exam_id": eid, "count": len(items), "bytes": total_bytes, "items": items}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def _send_jpeg(h, path: str) -> None:
    """发一张 JPEG：允许浏览器私有缓存 1 小时（家长反复翻页不必每次都走公网，老师重传也能较快看到）。"""
    try:
        size = os.path.getsize(path)
    except Exception:
        h._send_json(404, {"ok": False, "error": "image_not_found"})
        return
    h.send_response(200)
    h.send_header("Content-Type", "image/jpeg")
    h.send_header("Cache-Control", "private, max-age=3600")
    h.send_header("Content-Length", str(size))
    h.send_header("Connection", "close")
    h.end_headers()
    try:
        with open(path, "rb") as f:
            while True:
                buf = f.read(64 * 1024)
                if not buf:
                    break
                h.wfile.write(buf)
    except Exception:
        pass


def _archive_target(h, q) -> dict | None:
    """解析 /nova/exam/archive/image 的查询参数。"""
    exam_id = str((q.get("exam_id") or [""])[0] or "").strip()
    key = str((q.get("student_key") or [""])[0] or "").strip()
    try:
        page_no = max(1, min(99, int((q.get("page") or ["1"])[0] or 1)))
    except Exception:
        page_no = 1
    if not exam_id or not key:
        return None
    return {"exam_id": exam_id[:64], "student_key": _safe(key), "page_no": page_no}


def handle_archive_image(h, q, payload=None):
    """取一张批改图。

    - 老师：本人场次；同校按职务/任教范围（备课组长、年级干事、教务干事可看整场；
      普通任课老师只看自己班的学生的图）；
    - 家长：只能看已绑定的孩子（校级 key 和迁移前的本机 key 都认）。
    """
    target = _archive_target(h, q)
    if target is None:
        h._send_json(400, {"ok": False, "error": "bad_request"})
        return True
    token = h._bearer_token(q) or str((q.get("token") or [""])[0] or "").strip()
    conn = sqlite3.connect(h.server.db_path)
    try:
        _ensure_tables(conn)
        keys = _nova_key_set(conn, target["student_key"])
        candidates = keys or [target["student_key"]]
        marks = ",".join(["?"] * len(candidates))

        image_owner = 0
        image_key = ""

        # ① 老师（本人 / 同校按职务与任教范围）
        tno, terr = _campus_guard(conn, token, "score_cloud")
        if not terr:
            scope = _nova_scope(conn, int(tno))
            cur = conn.execute(
                "SELECT e.user_no, COALESCE(e.org_code,''), COALESCE(e.grade,''), COALESCE(e.subject,''), "
                "COALESCE(e.owner_user_no, e.user_no), COALESCE(e.visibility,'org') "
                "FROM nova_exams e WHERE e.exam_id=?",
                (target["exam_id"],),
            )
            access = ""
            exam_owner = 0
            for r in (cur.fetchall() or []):
                meta = {"org": str(r[1] or ""), "grade": str(r[2] or ""), "subject": str(r[3] or ""),
                        "owner": int(r[4] or 0), "visibility": str(r[5] or "org")}
                a = _nova_access_of(scope, meta)
                if a and (not access or a == "owner"):
                    access, exam_owner = a, int(r[0] or 0)
                if a == "owner":
                    break
            if access:
                # 只是同年级同科目的任课老师：只能看自己班学生的批改图
                if access not in _NOVA_ACCESS_FULL:
                    mine = scope.get("classes") or {}
                    allowed = False
                    for k in candidates:
                        row = conn.execute(
                            "SELECT COALESCE(class_id,'') FROM nova_scores "
                            "WHERE user_no=? AND exam_id=? AND student_key=?",
                            (exam_owner, target["exam_id"], k),
                        ).fetchone()
                        if row and str(row[0] or "") in mine:
                            allowed = True
                            break
                    if not allowed:
                        h._send_json(403, {"ok": False, "error": "forbidden"})
                        return True
                for k in candidates:
                    row = conn.execute(
                        "SELECT user_no, student_key FROM nova_exam_images "
                        "WHERE exam_id=? AND student_key=? AND page_no=?",
                        (target["exam_id"], k, target["page_no"]),
                    ).fetchone()
                    if row:
                        image_owner, image_key = int(row[0] or 0), str(row[1] or "")
                        break
                if not image_owner:
                    h._send_json(404, {"ok": False, "error": "image_not_found"})
                    return True

        # ② 家长：必须是已绑定该孩子的账号
        if not image_owner:
            pno, perr = _nova_parent_guard(conn, token)
            if perr:
                h._send_json(403, {"ok": False, "error": "forbidden"})
                return True
            row = conn.execute(
                f"SELECT teacher_user_no FROM nova_parent_students "
                f"WHERE parent_user_no=? AND student_key IN ({marks}) LIMIT 1",
                (int(pno), *candidates),
            ).fetchone()
            if not row:
                h._send_json(403, {"ok": False, "error": "forbidden"})
                return True
            for k in candidates:
                row = conn.execute(
                    "SELECT user_no, student_key FROM nova_exam_images "
                    "WHERE exam_id=? AND student_key=? AND page_no=?",
                    (target["exam_id"], k, target["page_no"]),
                ).fetchone()
                if row:
                    image_owner, image_key = int(row[0] or 0), str(row[1] or "")
                    break
            if not image_owner:
                h._send_json(404, {"ok": False, "error": "image_not_found"})
                return True

        org_code = _nova_org_of(conn, image_owner)
        path = _file_path(org_code, image_owner, target["exam_id"], image_key, target["page_no"])
        if not os.path.isfile(path):
            h._send_json(404, {"ok": False, "error": "image_not_found"})
            return True
        _send_jpeg(h, path)
        return True
    except Exception as e:
        traceback.print_exc()
        h._send_json(500, {"ok": False, "error": "server_error", "detail": str(e)[:200]})
        return True
    finally:
        conn.close()


@route("GET", "/nova/exam/archive/image")
def handle_archive_image_route(h, q, payload=None):
    handle_archive_image(h, q)


@route("POST", "/nova/exam/archive/upload")
def handle_archive_upload(h, q, payload=None):
    h._send_result(nova_archive_upload(
        h.server.db_path,
        h._bearer_token(q) or str((payload or {}).get("token") or "").strip(),
        payload,
        str(h.client_address[0] or ""),
    ))


@route("GET", "/nova/exam/archive/list")
def handle_archive_list(h, q, payload=None):
    h._send_result(nova_archive_list(
        h.server.db_path,
        h._bearer_token(q) or str((q.get("token") or [""])[0] or "").strip(),
        (q.get("exam_id") or [""])[0],
    ))
