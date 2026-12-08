#!/usr/bin/env python3
"""Generate G2 narration with Edge TTS (Xiaoxiao) and a timing manifest."""
from __future__ import annotations

import asyncio
import json
import subprocess
from pathlib import Path

import edge_tts

ROOT = Path(__file__).resolve().parents[1]
OUT_DIR = ROOT / "lessons" / "zh25" / "g2" / "assets"
MANIFEST = ROOT / "lessons" / "zh25" / "g2" / "audio-manifest.json"
VOICE = "zh-CN-XiaoxiaoNeural"
RATE = "-5%"

SEGMENTS = {
    "seg1": (
        "今年长沙中考数学压轴题，第25题。题目引入了一个新定义——「靓点」："
        "在平面直角坐标系中，当 x加上y等于xy 时，称这个点为靓点。题目一共提出了三个问题。"
    ),
    "seg2": (
        "看到陌生的定义先别慌，第一步是把它翻译。移项，得到 xy 减x减y等于零；"
        "两边同时加1再因式分解——「(x减1)(y减1)等于1」！"
        "这是一条以点1逗号1为中心的双曲线。靓点的定义被翻译成几何了。"
        "先记住两个靓点：2逗号2，和0.5逗号负1。"
    ),
    "seg3": (
        "P是靓点，坐标x逗号y；那么Q，坐标2减x逗号2减y，还是不是靓点？"
        "要判断，就得验证它的坐标和等于积。算一算：和，是4减去「x加y」；"
        "积展开后，是4 减2倍「x加y」再加 xy。"
    ),
    "seg4": (
        "仔细看——这两个式子的差，恰好就是 xy 减「x加y」，而它按靓点条件正好等于零！"
        "所以和等于积，Q 也是靓点，证毕。还有一种更快的看法："
        "Q 其实就是 P 关于点1逗号1的中心对称点；双曲线自己就以1逗号1为中心，"
        "对称点当然还在曲线上——这个视角，第三问还会用到。"
    ),
    "seg5": (
        "k大于0时，求证直线 y等于kx加m 上总有两个不同的靓点。"
        "先翻译：「存在两个靓点」，就是「联立方程组有两个解」，也就是「方程有两个不相等的实根」"
        "——所以关键就是证明判别式大于0。代入条件、整理，"
        "得 k乘x平方，加(m减k减1)乘x，减m，等于零。"
        "判别式展开，是 (m减k减1)的平方 加4km；再配方，等于 (m加k减1)的平方 加4k。"
        "第一项恒非负，第二项因为k大于0而恒正——所以判别式恒大于0，方程总有两个不相等的实数根。"
        "还有一小步别漏：把x等于1代入方程左边，得负1，不等于0，说明两个根都不等于1，"
        "对应的点都是真靓点；又因为k不等于0，不同的x给出不同的y。"
        "所以直线上总存在两个不同的靓点。证毕。"
    ),
    "seg6": (
        "最难的第三问。三个靓点在抛物线 y等于a乘x平方 减4ax 加4a加2 上，"
        "且三个y坐标的平方和等于三个x坐标的平方和——求a。"
        "代入整理，得到漂亮的因式分解：(x减2) 乘 (a乘x平方 减3ax 加2a加1) 等于零。"
        "这个分解告诉我们：三个靓点里，必有一个横坐标是2——P一正好是2逗号2；"
        "剩下两个根 x二、x三 来自那个二次方程。先拿范围："
        "它的判别式 a平方减4a 大于0，得 a小于0、或a大于4。记住这个范围，最后取舍要用。"
    ),
    "seg7": (
        "化简条件：因为 y一等于x一等于2，条件就变成 y二的平方加y三的平方 等于 x二的平方加x三的平方。"
        "右边用韦达定理：9减2乘(2a加1)除以a，即 (5a减2)除以a。"
        "左边的钥匙是降次：x二、x三是方程的根，根就满足方程，平方项就能换成一次项"
        "——代进去得 y等于负a乘x加2a加1；算出来 y二的平方加y三的平方 等于 a的平方加2。"
        "两边相等、整理：a的三次方减3a加2等于0，也就是 (a减1)的平方 乘 (a加2) 等于零。"
    ),
    "seg8": (
        "别急着收工——解出来要回头检验：a等于1时二次方程没有两个实根，舍去；"
        "只有 a等于负2 符合要求！三句话带走今天的方法：一，新定义先解码，靓点其实是双曲线；"
        "二，存在性问题翻译成判别式；三，韦达定理加对称。三道小问，其实是一串珍珠。"
    ),
}


def ffprobe_duration(path: Path) -> float:
    out = subprocess.check_output(
        [
            "ffprobe",
            "-v",
            "error",
            "-show_entries",
            "format=duration",
            "-of",
            "default=noprint_wrappers=1:nokey=1",
            str(path),
        ],
        text=True,
    )
    return round(float(out.strip()), 3)


async def synth_one(seg_id: str, text: str) -> dict:
    out = OUT_DIR / f"{seg_id}.mp3"
    communicate = edge_tts.Communicate(text, VOICE, rate=RATE)
    audio = bytearray()
    boundaries: list[dict] = []
    async for chunk in communicate.stream():
        if chunk["type"] == "audio":
            audio.extend(chunk["data"])
        elif chunk["type"] in ("WordBoundary", "SentenceBoundary"):
            boundaries.append(
                {
                    "type": chunk["type"],
                    "offset": round(chunk["offset"] / 10_000_000, 3),
                    "duration": round(chunk["duration"] / 10_000_000, 3),
                    "text": chunk.get("text", ""),
                }
            )
    out.write_bytes(audio)
    return {
        "id": seg_id,
        "file": out.name,
        "duration": ffprobe_duration(out),
        "text": text,
        "boundaries": boundaries,
    }


async def main() -> int:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    manifest = []
    for seg_id, text in SEGMENTS.items():
        item = await synth_one(seg_id, text)
        manifest.append(item)
        print(f"{seg_id}: {item['duration']}s  {item['file']}")
    MANIFEST.write_text(json.dumps(manifest, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"manifest: {MANIFEST}")
    return 0


if __name__ == "__main__":
    raise SystemExit(asyncio.run(main()))
