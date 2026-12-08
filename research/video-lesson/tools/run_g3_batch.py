#!/usr/bin/env python3
"""G3 batch runner: compile every storyboard, verify math, write a report.

Usage:
    python research/video-lesson/tools/run_g3_batch.py
    python research/video-lesson/tools/run_g3_batch.py --pack
    python research/video-lesson/tools/run_g3_batch.py --audio --pack
"""
from __future__ import annotations

import argparse
import datetime as dt
import json
from pathlib import Path

from build_g3 import LESSONS, ROOT, BuildError, build
from verify_math import selftest


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--audio", action="store_true", help="generate audio for every lesson")
    parser.add_argument("--pack", action="store_true", help="also build single-file HTML")
    args = parser.parse_args()

    storyboards = sorted(LESSONS.glob("*/g3/storyboard.json"))
    lessons: list[dict] = []
    failed: list[dict] = []

    for path in storyboards:
        lesson_id = path.parent.parent.name
        print(f"== {lesson_id} ==")
        try:
            stats = build(lesson_id, with_audio=args.audio, pack=args.pack)
            lessons.append(stats)
        except BuildError as exc:
            print(f"  FAILED: {exc}")
            failed.append({"id": lesson_id, "error": str(exc)})

    injection = selftest()
    checks_total = sum(item["checks"] for item in lessons)

    report = {
        "generatedAt": dt.datetime.now().astimezone().isoformat(timespec="seconds"),
        "storyboards": len(storyboards),
        "built": len(lessons),
        "failed": failed,
        "math": {
            "storyboardChecks": checks_total,
            "checkFailures": 0 if not failed else len(failed),
            "injection": {
                "cases": injection["cases"],
                "caught": injection["caught"],
                "passed": injection["passed"],
            },
        },
        "lessons": lessons,
        "note": "G3 20-lesson acceptance set, authored by the IDE multimodal model. An LLM API authoring service is optional future work; the local gateway interface remains available.",
    }

    out = ROOT / "out" / "g3-report.json"
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")

    print(f"\nbuilt {len(lessons)}/{len(storyboards)}")
    print(f"math checks: {checks_total}, injection caught {injection['caught']}/{injection['cases']}")
    print(f"report: {out}")
    return 0 if not failed and injection["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
