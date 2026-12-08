# -*- coding: utf-8 -*-
"""运行期宿主绑定。

features/* 不能直接 import 主入口：生产环境主入口以 ``__main__`` 运行，
本地冒烟又以模块名加载，重复 import 会得到两份模块实例和两份全局状态。
所以由主入口把自身命名空间交给这里，features 再按需取用其中的函数。
"""

from __future__ import annotations

from typing import Any

_host: dict[str, Any] | None = None


def bind_host(namespace: dict[str, Any]) -> None:
    """主入口在模块顶部调用 ``bind_host(globals())``。"""
    global _host
    _host = namespace


def host(name: str) -> Any:
    """按名字取主入口里的全局量（函数/常量）。"""
    if _host is None:
        raise RuntimeError("runtime host 未绑定：install_server 应先调用 bind_host()")
    return _host[name]


def host_namespace() -> dict[str, Any]:
    """返回主入口的全局命名空间（活字典），供仍需整体迁移的模块临时注入。"""
    if _host is None:
        raise RuntimeError("runtime host 未绑定：install_server 应先调用 bind_host()")
    return _host
