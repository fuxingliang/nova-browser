#!/usr/bin/env python3
"""Build a single-file Nova lesson HTML (research prototype).

Usage:
    python research/video-lesson/tools/build_lesson.py zh25
"""
from __future__ import annotations

import base64
import json
import sys
from pathlib import Path

import engine_runtime

ROOT = engine_runtime.app_root()
TEMPLATE = engine_runtime.bundle_root() / "player" / "player.template.html"
MATHJAX = engine_runtime.bundle_root() / "player" / "vendor" / "tex-svg.js"
OUT_DIR = ROOT / "out"


def data_uri(path: Path) -> str:
    raw = path.read_bytes()
    mime = "audio/wav" if path.suffix.lower() == ".wav" else "audio/mpeg"
    return f"data:{mime};base64," + base64.b64encode(raw).decode("ascii")


def build(lesson_arg: str) -> Path:
    if lesson_arg.endswith(".json"):
        lesson_file = Path(lesson_arg)
    else:
        lesson_file = ROOT / "lessons" / lesson_arg / "lesson.json"
    lesson_dir = lesson_file.parent
    lesson = json.loads(lesson_file.read_text(encoding="utf-8"))

    template = TEMPLATE.read_text(encoding="utf-8")
    mathjax = MATHJAX.read_text(encoding="utf-8")

    audio_files = {
        track["id"]: lesson_dir / "assets" / track["file"]
        for track in lesson.get("audioTracks", [])
    }
    for track_id, path in audio_files.items():
        if not path.exists():
            raise FileNotFoundError(path)

    replacements = {
        "/*__MATHJAX_JS__*/": mathjax,
        "__LESSON_JSON__": json.dumps(lesson, ensure_ascii=False),
        "__AUDIO_DATA_JSON__": json.dumps(
            {track_id: data_uri(path) for track_id, path in audio_files.items()},
            ensure_ascii=False,
        ),
    }
    for key, value in replacements.items():
        if key not in template:
            raise KeyError(f"template placeholder missing: {key}")
        template = template.replace(key, value)

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    out = OUT_DIR / lesson.get("output", f"{lesson_dir.name}-g1.html")
    out.write_text(template, encoding="utf-8")
    return out


def main() -> int:
    lesson_arg = sys.argv[1] if len(sys.argv) > 1 else "zh25"
    out = build(lesson_arg)
    print(f"built: {out}")
    print(f"size: {out.stat().st_size / 1024 / 1024:.2f} MB")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
