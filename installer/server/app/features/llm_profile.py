# -*- coding: utf-8 -*-
"""小考线 · 老师个人大模型配置加密云同步。

- GET  /nova/llm/profile   取回本人加密存储的小考线模型配置（含接口地址/模型名/API Key）
- POST /nova/llm/profile   整体覆盖上传

存储口径：
- 每个老师一行，按 user_no 隔离；
- 服务端用 AES-256-GCM 加密后再落库，数据库里只有密文；
- 密钥放在数据目录（默认 /opt/yunxiang/data/llm_vault.key，权限 0600），不随代码发布覆盖；
- 前端登录后自动拉取，配置变更后自动上传；换电脑登录同一账号即可恢复。
"""

from __future__ import annotations

import base64
import hashlib
import json
import os
import sqlite3
import traceback

from cryptography.hazmat.primitives.ciphers.aead import AESGCM

from core.auth import _campus_guard
from core.common import now_iso
from core.routes import route

_MAX_BYTES = 128 * 1024          # 单份配置上限 128KB（正常只有几 KB）
_KEY_BYTES = 32
_NONCE_BYTES = 12

_vault_key_cache: bytes | None = None


def _vault_key() -> bytes:
    """读取（或首次生成）服务端加密密钥。优先文件，失败时回退到环境变量派生的固定密钥。"""
    global _vault_key_cache
    if _vault_key_cache is not None:
        return _vault_key_cache

    path = str(os.environ.get("NOVA_LLM_KEY_FILE") or "/opt/yunxiang/data/llm_vault.key")
    try:
        parent = os.path.dirname(path)
        if parent:
            os.makedirs(parent, exist_ok=True)
        if not os.path.exists(path) or os.path.getsize(path) < _KEY_BYTES:
            with open(path, "wb") as f:
                f.write(os.urandom(_KEY_BYTES))
            try:
                os.chmod(path, 0o600)
            except Exception:
                pass
        data = open(path, "rb").read()
        if len(data) >= _KEY_BYTES:
            _vault_key_cache = data[:_KEY_BYTES]
            return _vault_key_cache
    except Exception:
        pass

    seed = str(os.environ.get("NOVA_LLM_VAULT_SECRET") or "nova-llm-vault-fallback-v1")
    _vault_key_cache = hashlib.sha256(seed.encode("utf-8")).digest()
    return _vault_key_cache


def _encrypt(profile: object) -> str:
    raw = json.dumps(profile, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    nonce = os.urandom(_NONCE_BYTES)
    cipher = AESGCM(_vault_key()).encrypt(nonce, raw, None)
    return base64.b64encode(nonce + cipher).decode("ascii")


def _decrypt(payload: str) -> object:
    raw = base64.b64decode(str(payload or ""))
    if len(raw) <= _NONCE_BYTES:
        raise ValueError("payload_too_short")
    return json.loads(AESGCM(_vault_key()).decrypt(raw[:_NONCE_BYTES], raw[_NONCE_BYTES:], None))


def llm_profile_get(db_path: str, token: object) -> dict:
    conn = sqlite3.connect(db_path)
    try:
        user_no, err = _campus_guard(conn, str(token or ""), "marking")
        if err:
            return err
        cur = conn.execute(
            "SELECT payload, updated_at FROM nova_llm_profiles WHERE user_no=?",
            (int(user_no),),
        )
        row = cur.fetchone()
        if not row:
            return {"ok": True, "empty": True, "profile": None, "updated_at": ""}
        try:
            profile = _decrypt(str(row[0] or ""))
        except Exception:
            traceback.print_exc()
            # 密钥轮换/文件丢失时不要把密文发给客户端；返回空，让客户端重新上传本机配置。
            return {"ok": True, "empty": True, "profile": None, "updated_at": str(row[1] or "")}
        return {"ok": True, "empty": False, "profile": profile, "updated_at": str(row[1] or "")}
    except Exception as e:
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


def llm_profile_put(db_path: str, token: object, profile: object, ip: object = "") -> dict:
    if not isinstance(profile, dict):
        return {"ok": False, "error": "bad_request"}
    try:
        raw = json.dumps(profile, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    except Exception:
        return {"ok": False, "error": "bad_request"}
    if len(raw) > _MAX_BYTES:
        return {"ok": False, "error": "payload_too_large"}

    conn = sqlite3.connect(db_path)
    try:
        user_no, err = _campus_guard(conn, str(token or ""), "marking")
        if err:
            return err
        t = now_iso()
        conn.execute("BEGIN IMMEDIATE;")
        conn.execute(
            "INSERT OR REPLACE INTO nova_llm_profiles(user_no, payload, updated_at) VALUES(?,?,?)",
            (int(user_no), _encrypt(profile), t),
        )
        conn.commit()
        return {"ok": True, "updated_at": t, "bytes": len(raw)}
    except Exception as e:
        try:
            conn.rollback()
        except Exception:
            pass
        traceback.print_exc()
        return {"ok": False, "error": "server_error", "detail": str(e)[:200]}
    finally:
        conn.close()


@route("GET", "/nova/llm/profile")
def handle_llm_profile_get(h, q, payload=None):
    h._send_result(llm_profile_get(h.server.db_path, h._bearer_token(q) or (q.get("token") or [""])[0]))


@route("POST", "/nova/llm/profile")
def handle_llm_profile_put(h, q, payload=None):
    body = payload or {}
    h._send_result(llm_profile_put(
        h.server.db_path,
        h._bearer_token(q) or str(body.get("token") or "").strip(),
        body.get("profile"),
        str(h.client_address[0] or ""),
    ))
