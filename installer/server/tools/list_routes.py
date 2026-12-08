#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""列出服务器路由，生成 Markdown 清单。

两部分：
1. install_server.py 里 do_GET/do_POST 的 if/elif 条件（尚未迁移的旧分支）；
2. app 目录下 `@route("GET", "/path")` 装饰器注册的路由（已迁移的模块）。

用法：
    python installer/server/tools/list_routes.py
    python installer/server/tools/list_routes.py installer/server/app/install_server.py docs/server-routes.zh-CN.md
"""

from __future__ import annotations

import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_SERVER = os.path.abspath(os.path.join(HERE, "..", "app", "install_server.py"))


def collect_registered(app_dir: str) -> list[tuple[str, str, str, int]]:
    """扫描 app 目录里的 @route 装饰器，返回 (方法, 路径, 相对文件, 行号)。"""
    rows: list[tuple[str, str, str, int]] = []
    deco = re.compile(r'@route\("(GET|POST)"((?:,\s*"[^"]*")+)\)')
    for root, _dirs, files in os.walk(app_dir):
        for name in sorted(files):
            if not name.endswith(".py"):
                continue
            path = os.path.join(root, name)
            rel = os.path.relpath(path, app_dir).replace("\\", "/")
            with open(path, "r", encoding="utf-8") as f:
                for lineno, line in enumerate(f, 1):
                    m = deco.search(line)
                    if not m:
                        continue
                    for lit in re.findall(r'"([^"]*)"', m.group(2)):
                        if lit.startswith("/"):
                            rows.append((m.group(1), lit, rel, lineno))
    return rows


def collect_legacy(path: str, defnames: tuple[str, ...]) -> list[tuple[str, str, str, int]]:
    """扫描指定文件里 defnames 各函数体内的 if path 条件分支。"""
    with open(path, "r", encoding="utf-8") as f:
        lines = f.read().splitlines()

    starts: dict[str, int] = {}
    for i, line in enumerate(lines):
        m = re.match(r"^\s*def (" + "|".join(defnames) + r")\(", line)
        if m:
            starts[m.group(1)] = i
    if not starts:
        raise RuntimeError(f"未找到 {'/'.join(defnames)}: {path}")

    order = sorted(starts.items(), key=lambda kv: kv[1])
    rows: list[tuple[str, str, str, int]] = []
    cond = re.compile(r"^\s+if path\s*(==|in |\.startswith\()(.+?):\s*$")
    for idx, (method_key, start) in enumerate(order):
        method = "do_GET" if method_key.lower().endswith("get") else "do_POST"
        end = order[idx + 1][1] if idx + 1 < len(order) else len(lines)
        for lineno in range(start, end):
            m = cond.match(lines[lineno])
            if not m:
                continue
            kind, expr = m.group(1), m.group(2)
            literals = re.findall(r'"([^"]*)"', expr)
            for lit in literals:
                label = lit if kind in ("==", "in ") else lit + "*"
                rows.append((method, kind.strip(), label, lineno + 1))
    return rows


def build_markdown(path: str) -> str:
    app_dir = os.path.dirname(os.path.abspath(path))
    # do_GET/do_POST 已从主入口迁到 http_server.py；优先扫描它。
    entry_path = os.path.join(app_dir, "http_server.py")
    entry_rel = "http_server.py"
    if not os.path.exists(entry_path):
        entry_path = path
        entry_rel = os.path.basename(path)
    rows = collect_legacy(entry_path, ("do_GET", "do_POST"))
    legacy_modules: list[tuple[str, list[tuple[str, str, str, int]]]] = []
    for rel, defs in (
        ("features/admin.py", ("handle_admin_get", "handle_admin_post")),
        ("features/auth.py", ("handle_auth_get", "handle_auth_post")),
        ("features/im.py", ("handle_im_get", "handle_im_post")),
        ("features/parent.py", ("handle_parent_post",)),
    ):
        mod_path = os.path.join(app_dir, *rel.split("/"))
        if os.path.exists(mod_path):
            legacy_modules.append((rel, collect_legacy(mod_path, defs)))

    registered = collect_registered(app_dir)

    out: list[str] = []
    out.append("# 服务器路由清单（自动生成）")
    out.append("")
    out.append("> 由 `installer/server/tools/list_routes.py` 生成。")
    out.append("> `*` 表示 `startswith` 前缀匹配。行号为生成时源码行号。")
    out.append("")
    out.append(f"## 一、入口分发（{entry_rel} 的 if/elif）")
    out.append("")
    for method in ("do_GET", "do_POST"):
        subset = [r for r in rows if r[0] == method]
        out.append(f"### {method}（{len(subset)} 条）")
        out.append("")
        out.append("| 匹配 | 路径 | 位置 |")
        out.append("| --- | --- | --- |")
        for _, kind, label, lineno in subset:
            out.append(f"| `{kind}` | `{label}` | {entry_rel}:{lineno} |")
        out.append("")
    out.append(f"小计：{len(rows)} 条路由条件。")
    out.append("")
    out.append("## 二、旧分支（features/*.py 的 if/elif）")
    out.append("")
    moved_total = 0
    for rel, mod_rows in legacy_modules:
        out.append(f"### {rel}（{len(mod_rows)} 条）")
        out.append("")
        out.append("| 匹配 | 路径 | 位置 |")
        out.append("| --- | --- | --- |")
        for _, kind, label, lineno in mod_rows:
            out.append(f"| `{kind}` | `{label}` | {rel}:{lineno} |")
        out.append("")
        moved_total += len(mod_rows)
    out.append(f"小计：{moved_total} 条路由条件。")
    out.append("")
    out.append("## 三、注册表（@route 装饰器）")
    out.append("")
    out.append("| 方法 | 路径 | 位置 |")
    out.append("| --- | --- | --- |")
    for method, label, rel, lineno in registered:
        out.append(f"| `{method}` | `{label}` | `{rel}:{lineno}` |")
    out.append("")
    total = len(rows) + moved_total + len(registered)
    out.append(f"合计：入口分发 {len(rows)} 条 + features 旧分支 {moved_total} 条 + 注册表 {len(registered)} 条 = {total} 条。")
    out.append("")
    return "\n".join(out)


def main() -> int:
    src = sys.argv[1] if len(sys.argv) > 1 else DEFAULT_SERVER
    dst = sys.argv[2] if len(sys.argv) > 2 else ""
    text = build_markdown(src)
    if dst:
        with open(dst, "w", encoding="utf-8") as f:
            f.write(text)
        print(f"已写入 {dst}")
    else:
        print(text)
    return 0


if __name__ == "__main__":
    sys.exit(main())
