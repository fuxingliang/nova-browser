# -*- mode: python ; coding: utf-8 -*-
"""PyInstaller 打包：讲题引擎单文件 exe。

构建：pwsh -File scripts/build-lesson-engine.ps1
产物：dist\\lesson-engine\\NovaLessonEngine.exe

只读资源（播放器模板 / MathJax）打进包里；可写数据在 %LOCALAPPDATA%\\NovaLessonEngine。
ffprobe 不打包（200MB+），缺失时用 TTS 边界兜底；需要精确时长可把 ffprobe.exe 放到 exe 旁边。
"""
import sys
from pathlib import Path

ROOT = Path(SPECPATH).resolve()

a = Analysis(
    [str(ROOT / "tools" / "g5_engine.py")],
    pathex=[str(ROOT / "tools")],
    binaries=[],
    datas=[
        (str(ROOT / "player" / "player.template.html"), "player"),
        (str(ROOT / "player" / "vendor" / "tex-svg.js"), "player/vendor"),
        (str(ROOT / "skeletons"), "skeletons"),
        (str(ROOT / "problems"), "problems"),
    ],
    hiddenimports=["edge_tts", "sympy"],
    hookspath=[],
    runtime_hooks=[],
    excludes=[
        "tkinter", "matplotlib", "numpy", "pandas", "IPython", "pytest",
        "PyQt5", "PySide6",
        # sympy 的可选依赖：构建机里装了这些，会把几百 MB 的科学计算库拖进来
        "scipy", "torch", "tensorflow", "sklearn",
    ],
    noarchive=False,
)
pyz = PYZ(a.pure)

exe = EXE(
    pyz,
    a.scripts,
    a.binaries,
    a.datas,
    [],
    name="NovaLessonEngine",
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=False,
    console=True,
    disable_windowed_traceback=False,
    argv_emulation=False,
    target_arch=None,
    codesign_identity=None,
    entitlements_file=None,
)
