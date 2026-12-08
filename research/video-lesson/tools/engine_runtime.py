#!/usr/bin/env python3
"""引擎运行时路径：开发时用仓库目录，PyInstaller 打包后用 exe 所在的数据目录。

打包成单文件后 `__file__` 指向解包出来的临时目录（_MEIPASS），
不能再用 `parents[1]` 推仓库根；资源与可写数据也必须分开。
"""
from __future__ import annotations

import os
import shutil
import sys
from pathlib import Path


def is_frozen() -> bool:
    return bool(getattr(sys, "frozen", False))


def bundle_root() -> Path:
    """只读资源根：播放器模板、MathJax 等（打包后在 _MEIPASS 里）。"""
    if is_frozen() and hasattr(sys, "_MEIPASS"):
        return Path(sys._MEIPASS)
    return Path(__file__).resolve().parents[1]


def app_root() -> Path:
    """可写数据根：开发时是 research/video-lesson，打包后是 %LOCALAPPDATA%\\NovaLessonEngine。

    可用环境变量 NOVA_ENGINE_DATA 覆盖（绿色版放到 U 盘、多用户共用一台机器时用）。
    """
    override = os.environ.get("NOVA_ENGINE_DATA", "").strip()
    if override:
        return Path(override)
    if not is_frozen():
        return Path(__file__).resolve().parents[1]
    base = os.environ.get("LOCALAPPDATA") or os.environ.get("APPDATA") or str(Path.home())
    return Path(base) / "NovaLessonEngine"


def ensure_app_dirs() -> Path:
    """确保 lessons / out 存在（首次运行时数据目录还不存在）。"""
    root = app_root()
    (root / "lessons").mkdir(parents=True, exist_ok=True)
    (root / "out").mkdir(parents=True, exist_ok=True)
    return root


def ffprobe_path() -> str | None:
    """优先用随包分发的 ffprobe，其次用系统 PATH 里的。没有也能跑（用 TTS 边界兜底）。"""
    local = bundle_root() / "ffprobe.exe"
    if local.exists():
        return str(local)
    return shutil.which("ffprobe")
