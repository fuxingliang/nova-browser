# -*- coding: utf-8 -*-
"""阅卷中转：用服务端持有的云端大模型 Key 转发 OpenAI 兼容请求。

Phase 5 从 install_server.py 迁出。门禁走 `marking` 功能位；
管理员配置接口（/admin/marking/config）在本模块，由 features/admin.py 分发。
"""

from __future__ import annotations

import json
import sqlite3
import traceback
import urllib.error
import urllib.request

from core.auth import _campus_guard
from core.common import _audit_append, _get_meta_str, _set_meta_str
from core.routes import route
from core.runtime import host

_MARKING_UPSTREAM_TIMEOUT = 600               # 阅卷大模型慢推理超时（秒）


def _ensure_tables(conn) -> None:
    host("ensure_tables")(conn)


def _marking_upstream_cfg(conn: sqlite3.Connection) -> dict:
    return {
        "url": str(_get_meta_str(conn, "marking_upstream_url", "") or "").strip(),
        "key": str(_get_meta_str(conn, "marking_upstream_key", "") or "").strip(),
        "model": str(_get_meta_str(conn, "marking_upstream_model", "") or "").strip(),
    }


def marking_relay(db_path: str, token: object, payload: object, ip: object = "") -> dict:
    """阅卷中转：校验门禁后，用服务端持有的云端大模型 Key 转发 /chat/completions。
    成功时原样返回上游 OpenAI 兼容 JSON（choices 在顶层）；失败返回带 _http 的错误对象。"""
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        user_no, err = _campus_guard(conn, str(token or ""), "marking")
        if err:
            return err
        cfg = _marking_upstream_cfg(conn)
        url = str(cfg.get("url") or "").strip()
        if not url:
            return {"ok": False, "error": "marking_not_configured", "_http": 503}
        key = str(cfg.get("key") or "").strip()
        model_override = str(cfg.get("model") or "").strip()
        body = dict(payload) if isinstance(payload, dict) else {}
        if not body.get("messages"):
            return {"ok": False, "error": "bad_request", "_http": 400}
        body["stream"] = False
        if model_override:
            body["model"] = model_override
        data = json.dumps(body, ensure_ascii=False).encode("utf-8")
        req = urllib.request.Request(url, data=data, method="POST")
        req.add_header("Content-Type", "application/json")
        if key:
            req.add_header("Authorization", "Bearer " + key)
        try:
            with urllib.request.urlopen(req, timeout=_MARKING_UPSTREAM_TIMEOUT) as resp:
                raw = resp.read()
        except urllib.error.HTTPError as he:
            try:
                detail = he.read().decode("utf-8", "ignore")[:500]
            except Exception:
                detail = ""
            return {"ok": False, "error": "upstream_http_error", "status": int(getattr(he, "code", 0) or 0), "detail": detail, "_http": 502}
        except Exception as ex:
            return {"ok": False, "error": "upstream_unreachable", "detail": str(ex)[:300], "_http": 502}
        try:
            out = json.loads(raw.decode("utf-8"))
        except Exception:
            return {"ok": False, "error": "upstream_bad_response", "detail": raw[:300].decode("utf-8", "ignore"), "_http": 502}
        try:
            conn.execute("BEGIN IMMEDIATE;")
            _audit_append(conn, f"user:{user_no}", str(ip or ""), "marking_call", {"model": str(body.get("model") or "")})
            conn.commit()
        except Exception:
            try:
                conn.rollback()
            except Exception:
                pass
        return {"_http": 200, "_upstream": out}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200], "_http": 500}
    finally:
        conn.close()


@route("POST", "/marking/v1/chat/completions", "/marking/chat/completions")
def handle_marking_relay(h, q, payload=None):
    res = marking_relay(
        h.server.db_path,
        h._bearer_token(q) or str((payload or {}).get("token") or "").strip(),
        payload,
        str(h.client_address[0] or ""),
    )
    code = int(res.get("_http") or 200)
    upstream = res.get("_upstream")
    if upstream is None:
        res.pop("_http", None)
        h._send_json(code, res)
    else:
        h._send_json(code, upstream)


def admin_marking_config_get(db_path: str, auth: dict | None) -> dict:
    if not auth:
        return {"ok": False, "error": "forbidden"}
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        cfg = _marking_upstream_cfg(conn)
        k = cfg.get("key") or ""
        masked = (k[:4] + "****" + k[-4:]) if len(k) > 8 else ("****" if k else "")
        return {"ok": True, "url": cfg.get("url") or "", "model": cfg.get("model") or "", "key_masked": masked, "key_set": bool(k)}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def admin_marking_config_set(db_path: str, auth: dict | None, url: object, key: object, model: object, ip: object = "") -> dict:
    if not auth or str(auth.get("role")) != "superadmin":
        return {"ok": False, "error": "forbidden"}
    u = str(url or "").strip()
    m = str(model or "").strip()
    if u and not (u.startswith("http://") or u.startswith("https://")):
        return {"ok": False, "error": "invalid_url"}
    conn = sqlite3.connect(db_path)
    try:
        _ensure_tables(conn)
        conn.execute("BEGIN IMMEDIATE;")
        _set_meta_str(conn, "marking_upstream_url", u)
        _set_meta_str(conn, "marking_upstream_model", m)
        if key is not None:
            _set_meta_str(conn, "marking_upstream_key", str(key).strip())
        _audit_append(conn, str(auth.get("actor") or "admin"), str(ip or ""), "marking_config_set", {"url": u, "model": m, "key_changed": key is not None})
        conn.commit()
        return {"ok": True, "url": u, "model": m}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()
