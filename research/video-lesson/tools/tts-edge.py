#!/usr/bin/env python3
"""Research-only Edge TTS helper (uses edge-tts >= 7.2.7, which handles the 403 token fix).

Usage:
    python research/video-lesson/tools/tts-edge.py --text "..." --out out.mp3
"""
from __future__ import annotations

import argparse
import asyncio
import json
from pathlib import Path

import edge_tts


async def synth(text: str, voice: str, rate: str, out: Path, meta: Path | None) -> None:
    communicate = edge_tts.Communicate(text, voice, rate=rate)
    audio = bytearray()
    boundaries: list[dict] = []
    async for chunk in communicate.stream():
        if chunk["type"] == "audio":
            audio.extend(chunk["data"])
        elif chunk["type"] in ("WordBoundary", "SentenceBoundary"):
            boundaries.append(
                {
                    "type": chunk["type"],
                    "offset": chunk["offset"],
                    "duration": chunk["duration"],
                    "text": chunk.get("text", ""),
                }
            )
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_bytes(audio)
    if meta:
        meta.write_text(json.dumps(boundaries, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"saved: {out} ({len(audio):,} bytes)")
    if meta:
        print(f"meta: {meta} ({len(boundaries)} boundaries)")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--text", required=True)
    parser.add_argument("--out", required=True)
    parser.add_argument("--voice", default="zh-CN-XiaoxiaoNeural")
    parser.add_argument("--rate", default="-5%")
    parser.add_argument("--meta", default="")
    args = parser.parse_args()
    asyncio.run(
        synth(
            args.text,
            args.voice,
            args.rate,
            Path(args.out),
            Path(args.meta) if args.meta else None,
        )
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
