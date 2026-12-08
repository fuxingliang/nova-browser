# -*- coding: utf-8 -*-
"""静态资源直出（公式库等）：`/static/<相对路径>`，内存里 gzip 一次。

课件里的 MathJax 已不再内嵌，按「同目录 → 自家服务器 → jsDelivr」加载；
这里就是「自家服务器」那一档，默认目录 `/opt/yunxiang/static`（可用 NOVA_STATIC_DIR 覆盖）。
"""
from __future__ import annotations

import gzip
import mimetypes
import os

_DIR = os.environ.get("NOVA_STATIC_DIR", "/opt/yunxiang/static")
_CACHE: dict[str, bytes] = {}

# 只放行这些扩展名，避免误把目录里的其它文件暴露出去
_ALLOWED = {".js", ".css", ".svg", ".woff2", ".png", ".jpg", ".json"}


def _resolve(rel: str) -> str:
    rel = str(rel or "").replace("\\", "/").lstrip("/")
    segs = [x for x in rel.split("/") if x and x not in (".", "..")]
    if not segs:
        return ""
    if os.path.splitext(segs[-1])[1].lower() not in _ALLOWED:
        return ""
    path = os.path.join(_DIR, *segs)
    return path if os.path.isfile(path) else ""


def _read(path: str) -> bytes | None:
    raw = _CACHE.get(path)
    if raw is not None:
        return raw
    try:
        with open(path, "rb") as f:
            raw = f.read()
    except OSError:
        return None
    _CACHE[path] = raw
    return raw


def _packed(path: str) -> bytes | None:
    key = path + "#gz"
    packed = _CACHE.get(key)
    if packed is not None:
        return packed
    raw = _read(path)
    if raw is None:
        return None
    packed = gzip.compress(raw, compresslevel=6, mtime=0)
    _CACHE[key] = packed
    return packed


def serve(handler, rel: str) -> None:
    path = _resolve(rel)
    raw = _read(path) if path else None
    if raw is None:
        handler.send_response(404)
        handler.send_header("Content-Length", "0")
        handler.send_header("Connection", "close")
        handler.end_headers()
        return
    ctype = mimetypes.guess_type(path)[0] or "application/octet-stream"
    if ctype.startswith("text/") or ctype in ("application/javascript", "application/json"):
        ctype += "; charset=utf-8"
    body, encoded = raw, False
    if len(raw) > 8 * 1024 and handler._accept_gzip():
        packed = _packed(path)
        if packed is not None and len(packed) < len(raw) * 0.95:
            body, encoded = packed, True
    handler.send_response(200)
    handler.send_header("Content-Type", ctype)
    if encoded:
        handler.send_header("Content-Encoding", "gzip")
        handler.send_header("Vary", "Accept-Encoding")
    # 文件名带内容哈希，可以长缓存
    handler.send_header("Cache-Control", "public, max-age=31536000, immutable")
    handler.send_header("Access-Control-Allow-Origin", "*")
    handler.send_header("Content-Length", str(len(body)))
    handler.end_headers()
    handler.wfile.write(body)
