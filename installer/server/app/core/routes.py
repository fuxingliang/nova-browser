# -*- coding: utf-8 -*-
"""极简路由注册表。

Phase 1 只注册 /health、/version；未注册的路径继续走 install_server.py
里现有的 if/elif 兜底，保证行为不变。
"""

from __future__ import annotations

from typing import Callable

HandlerFn = Callable[..., None]

ROUTES: dict[tuple[str, str], HandlerFn] = {}


def route(method: str, *paths: str):
    """把一个处理函数注册到若干路径上。"""

    def deco(fn: HandlerFn) -> HandlerFn:
        for path in paths:
            ROUTES[(method.upper(), str(path))] = fn
        return fn

    return deco


def find(method: str, path: str) -> HandlerFn | None:
    """查找已注册的处理函数；没有则返回 None（交给旧分支兜底）。"""
    return ROUTES.get((method.upper(), str(path)))
