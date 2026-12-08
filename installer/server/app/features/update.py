# -*- coding: utf-8 -*-
"""Nova 浏览器 · 更新检查与版本登记。

Phase 2 从 install_server.py 迁出：
- GET  /nova/update                     公开元数据（不校验会话 token）
- POST /admin/nova/update/set_latest    管理员令牌校验后写入 Nova 专用槽位
"""

from __future__ import annotations

import json
import os
import re
import sqlite3

from core.common import (
    _get_meta_str,
    _normalize_release_version_str,
    _normalize_url_str,
    _set_meta_str,
    now_iso,
)
from core.routes import route
from core.runtime import host

NOVA_META_PREFIX = "nova_update_latest_"
NOVA_META_MIN_SUPPORTED = "nova_update_min_supported"


def _ensure_tables(conn) -> None:
    host("ensure_tables")(conn)


def _nova_ver_tuple(v: str) -> tuple:
    parts = re.findall(r"\d+", str(v or ""))
    return tuple(int(x) for x in parts[:4]) if parts else (0,)


def _nova_ver_lt(a: str, b: str) -> bool:
    ta, tb = _nova_ver_tuple(a), _nova_ver_tuple(b)
    n = max(len(ta), len(tb))
    ta = ta + (0,) * (n - len(ta))
    tb = tb + (0,) * (n - len(tb))
    return ta < tb


def nova_update_info(db_path: str, token: str, current: str = "") -> dict:
    """Nova 浏览器 · 更新检查（公开元数据，**不需要登录**）。

    读取 Nova 专用槽位 nova_update_*（与共享的 update_latest 隔离），
    附加 min_supported（最低支持版本）与 mandatory（是否强制升级）。

    ⚠️ 这里刻意**不校验会话 token**：升级是"修 bug 的通道"。若要求登录，
       未登录 / 会话过期的用户就永远升不了级（鸡生蛋）。返回内容只有版本号、
       文件大小、sha256 与更新说明，均属公开信息；写接口 set_latest 仍要管理员令牌。
    """
    with sqlite3.connect(db_path) as conn:
        _ensure_tables(conn)

        def _g(k: str, d: str = "") -> str:
            return _get_meta_str(conn, NOVA_META_PREFIX + k, d)

        version = _g("version")
        url = _g("url")
        sha256 = _g("sha256")
        base_version = _g("base_version")
        patch_url = _g("patch_url")
        patch_sha256 = _g("patch_sha256")
        notes = _g("notes")
        published_at = _g("published_at")
        size = None
        try:
            raw = _g("size")
            size = int(raw) if raw else None
        except Exception:
            size = None
        patch_size = None
        try:
            raw = _g("patch_size")
            patch_size = int(raw) if raw else None
        except Exception:
            patch_size = None
        min_supported = _get_meta_str(conn, NOVA_META_MIN_SUPPORTED, "")

    if not version or (not url and not patch_url):
        return {"ok": False, "error": "no_release"}

    version_norm = _normalize_release_version_str(version)
    if version_norm:
        version = version_norm
    base_norm = _normalize_release_version_str(base_version)
    if base_norm:
        base_version = base_norm
    url = _normalize_url_str(url)
    patch_url = _normalize_url_str(patch_url)
    if not url and patch_url:
        url = patch_url

    cur = _normalize_release_version_str(current)
    min_sup = _normalize_release_version_str(min_supported)
    mandatory = False
    if min_sup and cur:
        try:
            mandatory = _nova_ver_lt(cur, min_sup)
        except Exception:
            mandatory = False

    return {
        "ok": True,
        "version": version,
        "latest_version": version,
        "url": url,
        "download_url": url or patch_url,
        "sha256": sha256,
        "size": size,
        "base_version": base_version,
        "patch_url": patch_url,
        "patch_sha256": patch_sha256,
        "patch_size": patch_size,
        "notes": notes,
        "published_at": published_at,
        "min_supported": min_sup,
        "current": cur,
        "mandatory": bool(mandatory),
    }


def nova_admin_set_update_latest(db_path: str, payload: dict) -> dict:
    """登记 Nova 最新版本（只写 Nova 专用槽位 nova_update_*，不影响共享 update_latest）。"""
    if not isinstance(payload, dict):
        payload = {}
    version = _normalize_release_version_str(payload.get("version"))
    url = _normalize_url_str(payload.get("url"))
    sha256 = str(payload.get("sha256") or "").strip()
    base_version = _normalize_release_version_str(payload.get("base_version"))
    patch_url = _normalize_url_str(payload.get("patch_url"))
    patch_sha256 = str(payload.get("patch_sha256") or "").strip()
    notes = str(payload.get("notes") or "").strip()
    published_at = str(payload.get("published_at") or "").strip()
    min_supported = _normalize_release_version_str(payload.get("min_supported"))
    size_raw = payload.get("size")
    size = ""
    if size_raw is not None and str(size_raw).strip():
        try:
            size = str(int(size_raw))
        except Exception:
            return {"ok": False, "error": "invalid_size"}
    patch_size_raw = payload.get("patch_size")
    patch_size = ""
    if patch_size_raw is not None and str(patch_size_raw).strip():
        try:
            patch_size = str(int(patch_size_raw))
        except Exception:
            return {"ok": False, "error": "invalid_patch_size"}

    if not version or (not url and not patch_url):
        return {"ok": False, "error": "missing_version_or_urls"}
    if patch_url and not base_version:
        return {"ok": False, "error": "missing_base_version"}

    if not published_at:
        published_at = now_iso()

    with sqlite3.connect(db_path) as conn:
        _ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        _set_meta_str(conn, NOVA_META_PREFIX + "version", version)
        _set_meta_str(conn, NOVA_META_PREFIX + "url", url)
        _set_meta_str(conn, NOVA_META_PREFIX + "sha256", sha256)
        _set_meta_str(conn, NOVA_META_PREFIX + "size", size)
        _set_meta_str(conn, NOVA_META_PREFIX + "base_version", base_version)
        _set_meta_str(conn, NOVA_META_PREFIX + "patch_url", patch_url)
        _set_meta_str(conn, NOVA_META_PREFIX + "patch_sha256", patch_sha256)
        _set_meta_str(conn, NOVA_META_PREFIX + "patch_size", patch_size)
        _set_meta_str(conn, NOVA_META_PREFIX + "notes", notes)
        _set_meta_str(conn, NOVA_META_PREFIX + "published_at", published_at)
        _set_meta_str(conn, NOVA_META_MIN_SUPPORTED, min_supported)
        conn.commit()

    return {
        "ok": True,
        "version": version,
        "url": url,
        "patch_url": patch_url,
        "base_version": base_version,
        "min_supported": min_supported,
    }


@route("GET", "/nova/update")
def handle_nova_update(h, q, payload=None):
    current = (q.get("current") or [""])[0]
    h._send_json(200, nova_update_info(h.server.db_path, h._bearer_token(q), current))


@route("GET", "/nova/changelog")
def handle_nova_changelog(h, q, payload=None):
    """完整更新日志（公开、不校验登录）：官网 /#updates 与客户端内嵌的是同一份 changelog.json。

    文件由 deploy-server.ps1 从 src/Nova.Browser/Changelog.json 上传；缺失时返回空列表，
    页面自行提示"暂时没有更新日志"，不影响官网其它内容。
    """
    path = os.environ.get("NOVA_CHANGELOG_FILE", "/opt/yunxiang/changelog.json")
    items = []
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
        raw = data.get("items") if isinstance(data, dict) else data
        if isinstance(raw, list):
            items = [x for x in raw if isinstance(x, dict)][:500]
    except Exception:
        items = []
    h._send_json(200, {"ok": True, "items": items})


@route("POST", "/admin/nova/update/set_latest")
def handle_nova_admin_set_latest(h, q, payload=None):
    require_token = host("_require_token")
    if not require_token(str(getattr(h.server, "admin_token", "") or ""), h._admin_token_from_request(q)):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    h._send_json(200, nova_admin_set_update_latest(h.server.db_path, payload or {}))


def update_latest(db_path: str) -> dict:
    with sqlite3.connect(db_path) as conn:
        _ensure_tables(conn)
        version = _get_meta_str(conn, "update_latest_version", "")
        url = _get_meta_str(conn, "update_latest_url", "")
        sha256 = _get_meta_str(conn, "update_latest_sha256", "")
        base_version = _get_meta_str(conn, "update_latest_base_version", "")
        patch_url = _get_meta_str(conn, "update_latest_patch_url", "")
        patch_sha256 = _get_meta_str(conn, "update_latest_patch_sha256", "")
        notes = _get_meta_str(conn, "update_latest_notes", "")
        published_at = _get_meta_str(conn, "update_latest_published_at", "")
        size = None
        try:
            size_raw = _get_meta_str(conn, "update_latest_size", "")
            if size_raw:
                size = int(size_raw)
        except Exception:
            size = None
        patch_size = None
        try:
            patch_size_raw = _get_meta_str(conn, "update_latest_patch_size", "")
            if patch_size_raw:
                patch_size = int(patch_size_raw)
        except Exception:
            patch_size = None

    if not version or (not url and not patch_url):
        return {"ok": False, "error": "no_release"}

    version_raw = version
    base_version_raw = base_version

    version_norm = _normalize_release_version_str(version)
    if version_norm:
        version = version_norm
    base_norm = _normalize_release_version_str(base_version)
    if base_norm:
        base_version = base_norm
    url = _normalize_url_str(url)
    patch_url = _normalize_url_str(patch_url)
    if not url and patch_url:
        url = patch_url

    return {
        "ok": True,
        "version": version,
        "version_raw": version_raw,
        "latest_version": version,
        "patch_version": version,
        "url": url,
        "download_url": url or patch_url,
        "sha256": sha256,
        "size": size,
        "base_version": base_version,
        "base_version_raw": base_version_raw,
        "base_ver": base_version,
        "patch_url": patch_url,
        "patch": patch_url,
        "patch_sha256": patch_sha256,
        "patch_size": patch_size,
        "notes": notes,
        "published_at": published_at,
    }


def admin_set_update_latest(db_path: str, payload: dict) -> dict:
    if not isinstance(payload, dict):
        payload = {}
    version = _normalize_release_version_str(payload.get("version"))
    url = _normalize_url_str(payload.get("url"))
    sha256 = str(payload.get("sha256") or "").strip()
    base_version = _normalize_release_version_str(payload.get("base_version"))
    patch_url = _normalize_url_str(payload.get("patch_url"))
    patch_sha256 = str(payload.get("patch_sha256") or "").strip()
    notes = str(payload.get("notes") or "").strip()
    published_at = str(payload.get("published_at") or "").strip()
    size_raw = payload.get("size")
    size = ""
    if size_raw is not None and str(size_raw).strip():
        try:
            size = str(int(size_raw))
        except Exception:
            return {"ok": False, "error": "invalid_size"}
    patch_size_raw = payload.get("patch_size")
    patch_size = ""
    if patch_size_raw is not None and str(patch_size_raw).strip():
        try:
            patch_size = str(int(patch_size_raw))
        except Exception:
            return {"ok": False, "error": "invalid_patch_size"}

    if not version or (not url and not patch_url):
        return {"ok": False, "error": "missing_version_or_urls"}
    if patch_url and not base_version:
        return {"ok": False, "error": "missing_base_version"}

    if not published_at:
        published_at = now_iso()

    with sqlite3.connect(db_path) as conn:
        _ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        _set_meta_str(conn, "update_latest_version", version)
        _set_meta_str(conn, "update_latest_url", url)
        _set_meta_str(conn, "update_latest_sha256", sha256)
        _set_meta_str(conn, "update_latest_size", size)
        _set_meta_str(conn, "update_latest_base_version", base_version)
        _set_meta_str(conn, "update_latest_patch_url", patch_url)
        _set_meta_str(conn, "update_latest_patch_sha256", patch_sha256)
        _set_meta_str(conn, "update_latest_patch_size", patch_size)
        _set_meta_str(conn, "update_latest_notes", notes)
        _set_meta_str(conn, "update_latest_published_at", published_at)
        conn.commit()

    return {"ok": True, "version": version, "url": url, "patch_url": patch_url, "base_version": base_version}
