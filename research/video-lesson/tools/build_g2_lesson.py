#!/usr/bin/env python3
"""Build the G2 lesson.json from the narration manifest and a compact storyboard."""
from __future__ import annotations

import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
G2 = ROOT / "lessons" / "zh25" / "g2"
MANIFEST = G2 / "audio-manifest.json"
OUT = G2 / "lesson.json"
GAP = 10.0

manifest = json.loads(MANIFEST.read_text(encoding="utf-8"))
seg = {item["id"]: item for item in manifest}

# Timeline: each segment is followed by a 10s thinking gap (except the last).
starts: dict[str, float] = {}
t = 0.0
for i, item in enumerate(manifest):
    starts[item["id"]] = round(t, 3)
    t += item["duration"]
    if i < len(manifest) - 1:
        t += GAP
total = round(t, 3)


def at(seg_id: str, offset: float) -> float:
    return round(starts[seg_id] + offset, 3)


def end(seg_id: str) -> float:
    return round(starts[seg_id] + seg[seg_id]["duration"], 3)


def gap_end(seg_id: str) -> float:
    return round(end(seg_id) + GAP, 3)


phase_end = {
    "intro": starts["seg2"],
    "decode": starts["seg3"],
    "q1_setup": starts["seg4"],
    "q1_reveal": starts["seg5"],
    "q2_translate": at("seg5", 37.6),
    "q2_proof": starts["seg6"],
    "q3_struct": starts["seg7"],
    "q3_vieta": at("seg7", 29.4),
    "q3_cubic": starts["seg8"],
    "q3_verify": total,
}

phases = [
    {"id": "intro", "start": starts["seg1"], "end": phase_end["intro"], "label": "读题"},
    {"id": "decode", "start": starts["seg2"], "end": phase_end["decode"], "label": "定义解码"},
    {"id": "q1_setup", "start": starts["seg3"], "end": phase_end["q1_setup"], "label": "第 (1) 问 · 判断"},
    {"id": "q1_reveal", "start": starts["seg4"], "end": phase_end["q1_reveal"], "label": "第 (1) 问 · 证明"},
    {"id": "q2_translate", "start": starts["seg5"], "end": phase_end["q2_translate"], "label": "第 (2) 问 · 翻译"},
    {"id": "q2_proof", "start": phase_end["q2_translate"], "end": phase_end["q2_proof"], "label": "第 (2) 问 · 判别式"},
    {"id": "q3_struct", "start": starts["seg6"], "end": phase_end["q3_struct"], "label": "第 (3) 问 · 结构"},
    {"id": "q3_vieta", "start": starts["seg7"], "end": phase_end["q3_vieta"], "label": "第 (3) 问 · 韦达"},
    {"id": "q3_cubic", "start": phase_end["q3_vieta"], "end": phase_end["q3_cubic"], "label": "第 (3) 问 · 三次方程"},
    {"id": "q3_verify", "start": starts["seg8"], "end": phase_end["q3_verify"], "label": "第 (3) 问 · 检验"},
]

BOARD = [
    # decode
    ("seg2", 0.1, "decode", "phase", "定义解码"),
    ("seg2", 4.447, "decode", "step", r"移项：\(xy - x - y = 0\)"),
    ("seg2", 8.0, "decode", "step", r"两边加 1：\(xy - x - y + 1 = 1\)"),
    ("seg2", 11.5, "decode", "key", r"因式分解：\((x-1)(y-1)=1\)"),
    ("seg2", 17.329, "decode", "step", r"双曲线，中心 \((1,1)\)"),
    ("seg2", 24.513, "decode", "step", r"靓点：\((2,2)\)、\((0.5,-1)\)"),
    # Q1 setup
    ("seg3", 0.1, "q1_setup", "phase", "第 (1) 问 · 判断"),
    ("seg3", 0.1, "q1_setup", "step", r"已知：\(P(x,y)\) 是靓点，\(x+y=xy\)"),
    ("seg3", 4.0, "q1_setup", "question", r"\(Q(2-x,\,2-y)\) 还是靓点吗？"),
    ("seg3", 8.289, "q1_setup", "step", r"验证：\(Q\) 的横坐标 + 纵坐标"),
    ("seg3", 12.487, "q1_setup", "step", r"和：\(4-(x+y)\)"),
    ("seg3", 16.0, "q1_setup", "step", r"积：\(4-2(x+y)+xy\)"),
    # Q1 reveal
    ("seg4", 0.1, "q1_reveal", "phase", "第 (1) 问 · 证明"),
    ("seg4", 0.1, "q1_reveal", "key", r"积 − 和：\(xy-(x+y)=0\)"),
    ("seg4", 8.816, "q1_reveal", "key", r"所以 \(Q\) 也是靓点 ✓"),
    ("seg4", 12.803, "q1_reveal", "step", r"另解：\(Q\) 是 \(P\) 关于 \((1,1)\) 的中心对称点"),
    ("seg4", 18.0, "q1_reveal", "step", r"双曲线关于 \((1,1)\) 中心对称"),
    ("seg4", 22.0, "q1_reveal", "step", r"对称点仍在曲线上 → \(Q\) 是靓点"),
    # Q2 translate
    ("seg5", 0.1, "q2_translate", "phase", "第 (2) 问 · 翻译"),
    ("seg5", 0.1, "q2_translate", "question", r"\(k>0\)，证明 \(y=kx+m\) 上有两个不同靓点"),
    ("seg5", 6.816, "q2_translate", "step", r"存在两个靓点 ⇔ 方程有两个不等实根"),
    ("seg5", 12.0, "q2_translate", "key", r"关键：证明 \(\Delta>0\)"),
    ("seg5", 18.289, "q2_translate", "step", r"代入：\(kx^2+(m-k-1)x-m=0\)"),
    # Q2 proof
    ("seg5", 26.724, "q2_proof", "phase", "第 (2) 问 · 判别式"),
    ("seg5", 26.724, "q2_proof", "step", r"\(\Delta=(m-k-1)^2+4km\)"),
    ("seg5", 31.0, "q2_proof", "key", r"配方：\(\Delta=(m+k-1)^2+4k\)"),
    ("seg5", 36.803, "q2_proof", "step", r"\(k>0\Rightarrow \Delta>0\)，两个不等实根"),
    ("seg5", 46.421, "q2_proof", "step", r"验证 \(x=1\)：左边 \(=-1\ne0\)，根不等于 1"),
    ("seg5", 52.0, "q2_proof", "step", r"\(k\ne0\Rightarrow\) 不同 \(x\) 对应不同 \(y\)"),
    ("seg5", 61.408, "q2_proof", "key", r"所以总存在两个不同靓点 ✓"),
    # Q3 structure
    ("seg6", 0.1, "q3_struct", "phase", "第 (3) 问 · 结构"),
    ("seg6", 1.895, "q3_struct", "question", r"\(y=ax^2-4ax+4a+2\) 上有三个靓点"),
    ("seg6", 6.0, "q3_struct", "step", r"且 \(y_1^2+y_2^2+y_3^2=x_1^2+x_2^2+x_3^2\)"),
    ("seg6", 14.526, "q3_struct", "key", r"整理：\((x-2)(ax^2-3ax+2a+1)=0\)"),
    ("seg6", 24.316, "q3_struct", "step", r"所以 \(x_1=2,\ y_1=2\)，即 \(P_1(2,2)\)"),
    ("seg6", 32.0, "q3_struct", "step", r"\(x_2,x_3\) 来自 \(ax^2-3ax+2a+1=0\)"),
    ("seg6", 36.289, "q3_struct", "key", r"\(\Delta'=a^2-4a>0\Rightarrow a<0\) 或 \(a>4\)"),
    # Q3 Vieta
    ("seg7", 0.1, "q3_vieta", "phase", "第 (3) 问 · 韦达"),
    ("seg7", 0.1, "q3_vieta", "step", r"条件化为 \(y_2^2+y_3^2=x_2^2+x_3^2\)"),
    ("seg7", 11.763, "q3_vieta", "step", r"右边：\(x_2^2+x_3^2=\dfrac{5a-2}{a}\)"),
    ("seg7", 19.434, "q3_vieta", "key", r"降次：\(y_i=-a x_i+2a+1\)"),
    ("seg7", 26.0, "q3_vieta", "step", r"\(y_2+y_3=a+2,\quad y_2y_3=2a+1\)"),
    # Q3 cubic
    ("seg7", 31.0, "q3_cubic", "phase", "第 (3) 问 · 三次方程"),
    ("seg7", 31.0, "q3_cubic", "step", r"左边：\(y_2^2+y_3^2=a^2+2\)"),
    ("seg7", 38.053, "q3_cubic", "key", r"\(\dfrac{5a-2}{a}=a^2+2\)"),
    ("seg7", 42.0, "q3_cubic", "key", r"\(a^3-3a+2=0\Rightarrow (a-1)^2(a+2)=0\)"),
    ("seg7", 46.0, "q3_cubic", "step", r"所以 \(a=1\) 或 \(a=-2\)"),
    # Q3 verify
    ("seg8", 0.1, "q3_verify", "phase", "第 (3) 问 · 检验"),
    ("seg8", 0.1, "q3_verify", "step", r"\(a=1\) 时 \(\Delta'<0\)，舍去"),
    ("seg8", 5.0, "q3_verify", "key", r"\(a=-2\) 满足 \(a<0\) ✓"),
    ("seg8", 10.197, "q3_verify", "step", r"口诀：新定义先解码 → 双曲线"),
    ("seg8", 14.0, "q3_verify", "step", r"存在性 → 判别式"),
    ("seg8", 18.0, "q3_verify", "step", r"韦达定理 + 对称"),
    ("seg8", 23.026, "q3_verify", "answer", r"答案：\(a=-2\)"),
]

board = [
    {"at": at(s, o), "until": phase_end[p], "kind": k, "text": text}
    for s, o, p, k, text in BOARD
]

figures = [
    {
        "id": "hyperbola",
        "type": "hyperbola",
        "at": at("seg2", 17.329),
        "until": phase_end["decode"],
        "points": [
            {"at": at("seg2", 17.329), "x": 1, "y": 1, "label": "(1,1)", "kind": "center"},
            {"at": at("seg2", 24.513), "x": 2, "y": 2, "label": "P(2,2)", "kind": "point"},
            {"at": at("seg2", 24.513), "x": 0.5, "y": -1, "label": "(0.5,-1)", "kind": "point2", "dx": 16, "dy": 28},
        ],
    },
    {
        "id": "q1",
        "type": "symmetry",
        "at": at("seg3", 0.1),
        "until": phase_end["q1_reveal"],
        "center": [1, 1],
        "lineAt": at("seg3", 4.0),
        "points": [
            {"at": at("seg3", 0.1), "x": 1, "y": 1, "label": "(1,1)", "kind": "center"},
            {"at": at("seg3", 0.1), "x": 2, "y": 2, "label": "P", "kind": "point"},
            {"at": at("seg3", 4.0), "x": 0, "y": 0, "label": "Q", "kind": "point2", "dx": -34, "dy": 30},
        ],
    },
    {
        "id": "q2",
        "type": "line",
        "at": at("seg5", 18.289),
        "until": phase_end["q2_proof"],
        "k": 2,
        "m": 1,
        "lineAt": at("seg5", 18.289),
        "points": [
            {"at": at("seg5", 26.724), "x": -0.366, "y": 0.268, "label": "交点", "kind": "point2", "dx": -64, "dy": 34},
            {"at": at("seg5", 26.724), "x": 1.366, "y": 3.732, "label": "交点", "kind": "point", "dx": 14, "dy": -18},
        ],
    },
    {
        "id": "q3",
        "type": "parabola",
        "at": at("seg6", 1.895),
        "until": total,
        "a": -2,
        "b": 8,
        "c": -6,
        "points": [
            {"at": at("seg6", 24.316), "x": 2, "y": 2, "label": "P₁", "kind": "point", "dx": 14, "dy": -18},
            {"at": at("seg7", 19.434), "x": 0.634, "y": -1.732, "label": "P₂", "kind": "point2", "dx": -42, "dy": 32},
            {"at": at("seg7", 19.434), "x": 2.366, "y": 1.732, "label": "P₃", "kind": "point2", "dx": 14, "dy": 30},
        ],
    },
]

callouts = [
    {
        "at": starts["seg1"],
        "until": end("seg1"),
        "title": "新定义 · 靓点",
        "body": r"\(x+y=xy\)",
        "hint": "先别急着算：把它翻译成几何。",
    }
]

gap_hints = {
    "seg1": ("先想一想", "把条件圈出来：它到底在说什么？"),
    "seg2": ("停一下", "双曲线和中心，记住这两个词。"),
    "seg3": ("先别急着算", "和与积，差在哪里？"),
    "seg4": ("想一想", "为什么中心对称能一眼看出答案？"),
    "seg5": ("缓一缓", "存在两个解，为什么等价于 Δ>0？"),
    "seg6": ("最难的一步", "三个点里，为什么必有一个横坐标是 2？"),
    "seg7": ("先别收工", "解出 a，还要回头检查什么？"),
}

gaps = []
for i, item in enumerate(manifest[:-1]):
    sid = item["id"]
    label, hint = gap_hints[sid]
    gaps.append(
        {
            "start": end(sid),
            "end": gap_end(sid),
            "label": label,
            "hint": hint,
        }
    )

cues = []
for item in manifest:
    base = starts[item["id"]]
    for b in item["boundaries"]:
        if b["type"] != "SentenceBoundary":
            continue
        text = b["text"]
        # Captions use display text, not raw TTS pronunciation.
        text = (
            text.replace("1逗号1", "(1, 1)")
            .replace("2逗号2", "(2, 2)")
            .replace("0.5逗号负1", "(0.5, −1)")
            .replace("x加上y等于xy", "x + y = xy")
            .replace("P一", "P₁")
            .replace("P二", "P₂")
            .replace("P三", "P₃")
            .replace("x一", "x₁")
            .replace("x二", "x₂")
            .replace("x三", "x₃")
            .replace("y一", "y₁")
            .replace("y二", "y₂")
            .replace("y三", "y₃")
            .replace("a乘x平方", "ax²")
            .replace("x平方", "x²")
            .replace("a平方", "a²")
            .replace("a的三次方", "a³")
            .replace("y₂的平方", "y₂²")
            .replace("y₃的平方", "y₃²")
            .replace("x₂的平方", "x₂²")
            .replace("x₃的平方", "x₃²")
        )
        cues.append({"at": round(base + b["offset"], 3), "text": text})

steps = sorted(
    {
        0.0,
        *[p["start"] for p in phases],
        *[g["start"] for g in gaps],
        *[r["at"] for r in board],
        *[c["at"] for c in cues if c["at"] > 0.5],
    }
)

lesson = {
    "schema": "nova.lesson/0",
    "output": "zh25-g2.html",
    "overlayKicker": "NOVA RESEARCH · G2",
    "title": "2026 长沙中考数学 · 第 25 题",
    "subtitle": "「靓点」新定义 · 完整三问",
    "duration": total,
    "problem": {
        "text": "在平面直角坐标系中，当点 (x, y) 的坐标满足 x + y = xy 时，称点 (x, y) 为「靓点」。",
        "condition": "x + y = xy",
        "note": "本题共 3 小问",
    },
    "figure": {"xMin": -3, "xMax": 6, "yMin": -3, "yMax": 6},
    "phases": phases,
    "gaps": gaps,
    "figures": figures,
    "callouts": callouts,
    "audioTracks": [
        {
            "id": item["id"],
            "file": item["file"],
            "start": starts[item["id"]],
            "duration": item["duration"],
        }
        for item in manifest
    ],
    "cues": cues,
    "board": board,
    "steps": steps,
}

OUT.write_text(json.dumps(lesson, ensure_ascii=False, indent=1), encoding="utf-8")
print(f"built: {OUT}")
print(f"duration: {total:.3f}s ({total/60:.2f} min)")
print(f"board rows: {len(board)}, cues: {len(cues)}, figures: {len(figures)}")
