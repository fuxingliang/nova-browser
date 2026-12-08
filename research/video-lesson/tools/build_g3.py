#!/usr/bin/env python3
"""G3: compile a compact storyboard.json into a Nova lesson.json.

The storyboard is the contract an LLM (or a human) fills in; this compiler owns
everything mechanical: narration -> TTS -> timeline, sentence-anchored board rows,
figures, captions, thinking gaps and step marks. No lesson-specific Python.

Usage:
    python research/video-lesson/tools/build_g3.py --lesson harmony --audio --pack
    python research/video-lesson/tools/build_g3.py --lesson harmony            # reuse audio
"""
from __future__ import annotations

import argparse
import asyncio
import hashlib
import json
import shutil
import subprocess
import sys
import wave
from pathlib import Path

import edge_tts

import engine_runtime
from lint_lesson import RECOVERABLE_RULES, lint as lint_lesson
from verify_math import auto_geom_checks, run_checks, storyboard_points

ROOT = engine_runtime.app_root()
LESSONS = ROOT / "lessons"
DEFAULT_VOICE = "zh-CN-XiaoxiaoNeural"
DEFAULT_RATE = "-12%"
DEFAULT_GAP = 10.0

# Edge TTS 是微软的在线接口，教室网络可能拦截 wss://speech.platform.bing.com。
# 每段最多试 2 次（单次 15 秒），失败后整节课改用 Windows 本地 SAPI 语音，
# 避免每段都卡在同一个网络超时上。
EDGE_TIMEOUT_SECONDS = 15.0
EDGE_RETRIES = 2


class BuildError(RuntimeError):
    pass


# --------------------------------------------------------------------------- TTS
def tts_key(text: str, voice: str, rate: str) -> str:
    return hashlib.sha1(f"{voice}|{rate}|{text}".encode("utf-8")).hexdigest()


def audio_duration(path: Path) -> float:
    ffprobe = engine_runtime.ffprobe_path()
    if not ffprobe:
        return 0.0
    out = subprocess.check_output(
        [
            ffprobe, "-v", "error",
            "-show_entries", "format=duration",
            "-of", "default=noprint_wrappers=1:nokey=1",
            str(path),
        ],
        text=True,
    )
    return round(float(out.strip()), 3)


async def synth_one(text: str, voice: str, rate: str, out: Path) -> dict:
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
                    "offset": round(chunk["offset"] / 10_000_000, 3),
                    "duration": round(chunk["duration"] / 10_000_000, 3),
                    "text": chunk.get("text", ""),
                }
            )
    if not audio:
        raise BuildError(f"Edge TTS returned empty audio for: {text[:30]}...")
    out.write_bytes(audio)
    return {"duration": audio_duration(out), "boundaries": boundaries}


async def synth_one_with_retry(text: str, voice: str, rate: str, out: Path) -> dict:
    """Edge TTS 单段合成：短超时 + 重试，避免教室网络偶尔抖动就整份课件失败。"""
    last: Exception | None = None
    for attempt in range(1, EDGE_RETRIES + 1):
        try:
            return await asyncio.wait_for(
                synth_one(text, voice, rate, out), timeout=EDGE_TIMEOUT_SECONDS
            )
        except Exception as e:
            last = e
            try:
                out.unlink(missing_ok=True)
            except Exception:
                pass
            if attempt < EDGE_RETRIES:
                await asyncio.sleep(1.2 * attempt)
    raise last or BuildError("Edge TTS failed")


def estimate_duration(text: str) -> float:
    """没有 ffprobe / 没有逐句边界时，按中文语速估算时长（约 4.2 字/秒）。"""
    n = len("".join(str(text or "").split()))
    return round(max(1.5, n / 4.2), 3)


def wav_duration(path: Path) -> float:
    """SAPI 生成的是 PCM WAV，用标准库直接读时长，不依赖 ffprobe。"""
    try:
        with wave.open(str(path), "rb") as w:
            rate = w.getframerate()
            return round(w.getnframes() / rate, 3) if rate else 0.0
    except Exception:
        return 0.0


def sapi_rate(rate: str) -> int:
    """Edge 的 "-5%" 映射到 SAPI 的 -10..10 语速档位。"""
    try:
        pct = int(str(rate or "0").strip().rstrip("%"))
    except ValueError:
        return 0
    if pct == 0:
        return 0
    return max(-10, min(10, int(pct / 10) or (1 if pct > 0 else -1)))


def synth_sapi(text: str, out: Path, rate: str) -> dict:
    """Windows 本地 SAPI 兜底：不依赖微软在线服务，断网也能出声。

    SAPI 返回 WAV，且没有逐句时间边界；时间轴会按句子长度比例拆分（已有逻辑）。
    """
    ps = shutil.which("powershell.exe") or shutil.which("pwsh")
    if not ps:
        raise BuildError("Edge TTS 不可用，且找不到 Windows PowerShell，无法使用本地语音兜底。")

    out.parent.mkdir(parents=True, exist_ok=True)
    out_ps = str(out).replace("'", "''")
    script = f"""
[Console]::InputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Speech
$text = [Console]::In.ReadToEnd()
if ([string]::IsNullOrWhiteSpace($text)) {{ throw 'empty text' }}
$s = New-Object System.Speech.Synthesis.SpeechSynthesizer
try {{
  $zh = $s.GetInstalledVoices() | Where-Object {{ $_.VoiceInfo.Culture.Name -like 'zh*' }} | Select-Object -First 1
  if ($zh) {{ $s.SelectVoice($zh.VoiceInfo.Name) }}
  $s.Rate = {sapi_rate(rate)}
  $s.SetOutputToWaveFile('{out_ps}')
  $s.Speak($text)
}} finally {{
  $s.Dispose()
}}
"""
    proc = subprocess.run(
        [ps, "-NoProfile", "-NonInteractive", "-Command", script],
        input=text,
        text=True,
        encoding="utf-8",
        capture_output=True,
    )
    if proc.returncode != 0 or not out.exists() or out.stat().st_size <= 0:
        detail = ((proc.stderr or "") + "\n" + (proc.stdout or "")).strip()[:300]
        raise BuildError("Edge TTS 不可用，Windows 本地语音也失败：" + (detail or "没有生成音频"))
    duration = audio_duration(out)
    if duration <= 0:
        duration = wav_duration(out)
    if duration <= 0:
        duration = estimate_duration(text)
    return {"duration": duration, "boundaries": [], "engine": "sapi"}


def ensure_audio(lesson_dir: Path, sb: dict) -> list[dict]:
    voice = (sb.get("voice") or {}).get("name", DEFAULT_VOICE)
    rate = (sb.get("voice") or {}).get("rate", DEFAULT_RATE)
    assets = lesson_dir / "assets"
    assets.mkdir(parents=True, exist_ok=True)
    manifest_path = lesson_dir / "audio-manifest.json"

    old = {}
    if manifest_path.exists():
        try:
            old = {item["id"]: item for item in json.loads(manifest_path.read_text(encoding="utf-8"))}
        except (ValueError, KeyError):
            old = {}

    manifest: list[dict] = []
    use_sapi = False
    for section in sb["sections"]:
        sid = section["id"]
        text = "".join(s["say"] for s in section["sentences"])
        if not text.endswith(("。", "！", "？", "；", ".", "!", "?")):
            text += "。"
        key = tts_key(text, voice, rate)
        out = assets / f"{sid}.mp3"
        cached = old.get(sid)
        cached_file = assets / str(cached.get("file") or "") if cached and cached.get("file") else None
        if (cached and cached.get("key") == key and cached_file is not None
                and cached_file.exists() and cached_file.stat().st_size > 0):
            manifest.append(cached)
            print(f"  {sid}: cached ({cached['duration']}s)")
            continue
        print(f"  {sid}: synthesizing...", end="", flush=True)
        result: dict | None = None
        if not use_sapi:
            try:
                result = asyncio.run(synth_one_with_retry(text, voice, rate, out))
            except Exception as e:
                # 一旦在线接口被网络拦截，后面所有段直接走本地，不再逐段等超时
                use_sapi = True
                print(f"\n  Edge TTS 不可用（{type(e).__name__}: {e}），改用 Windows 本地语音…", flush=True)
        if use_sapi:
            out = assets / f"{sid}.wav"
            result = synth_sapi(text, out, rate)
        if result is None:
            raise BuildError(f"TTS failed for section {sid}")
        item = {
            "id": sid,
            "file": out.name,
            "duration": result["duration"],
            "text": text,
            "key": key,
            "voice": voice,
            "rate": rate,
            "engine": result.get("engine", "edge"),
            "boundaries": result["boundaries"],
        }
        if item["duration"] <= 0:
            # ffprobe missing: fall back to the last boundary.
            last = [b for b in item["boundaries"] if b["type"] == "SentenceBoundary"]
            item["duration"] = round(last[-1]["offset"] + last[-1]["duration"], 3) if last else estimate_duration(text)
        if item["duration"] <= 0:
            raise BuildError(f"cannot determine audio duration for section {sid}")
        manifest.append(item)
        print(f" {item['duration']}s")

    manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=1), encoding="utf-8")
    return manifest


# ------------------------------------------------------------------------- timing
def _norm(text: str) -> str:
    return "".join(ch for ch in text if ch.isalnum())


# 上标 / 数学符号统一成同一套写法，字幕里的 a² 和板书里的 a^2 才能比对
_MATH_NORM = (
    ("²", "2"), ("³", "3"), ("−", "-"), ("×", "x"), ("÷", "/"),
    ("\\times", "x"), ("\\div", "/"), ("\\cdot", "x"), ("\\frac", ""),
    ("\\left", ""), ("\\right", ""), ("\\Rightarrow", ""), ("\\to", ""),
    ("\\le", ""), ("\\ge", ""), ("\\ne", ""), ("\\pm", ""), ("\\sqrt", ""),
)


def _plain(text: str) -> str:
    t = str(text or "")
    for a, b in _MATH_NORM:
        t = t.replace(a, b)
    t = t.replace("\\", "").replace("{", "").replace("}", "")
    return "".join(ch for ch in t if ch.isalnum())


def _bigrams(text: str) -> set[str]:
    t = _plain(text)
    return {t[i:i + 2] for i in range(len(t) - 1)}


def _cover(text: str, corpus: str) -> float:
    """text 的二元组有多大比例出现在 corpus 里（0～1），用来判断两段文字讲的是不是同一件事。"""
    a = _bigrams(text)
    b = _bigrams(corpus)
    if not a or not b:
        return 0.0
    return sum(1 for g in a if g in b) / len(a)


def _gap_spoiled(section: dict, gap: dict) -> bool:
    """设问的答案是否已经在本段口播 / 板书里出现。

    出现了就说明这条设问挂晚了：学生先听到答案，再被问"想一想"，
    播放器会把设问挪到本段开头，变成"先想 → 再听讲"。
    """
    answer = str(gap.get("answer") or "")
    if len(_plain(answer)) < 4:
        return False
    texts = [f"{s.get('say', '')} {s.get('show', '')}" for s in section.get("sentences") or []]
    texts += [str(r.get("text") or "") for r in section.get("board") or []]
    return any(_cover(answer, t) >= 0.6 for t in texts)


def align_sentences(sentences: list[dict], item: dict) -> list[dict]:
    """Map each storyboard sentence to an offset inside its audio track.

    Edge splits long narration into `SentenceBoundary` items at every 。！？, so one
    storyboard sentence may span several boundaries. We accumulate boundary text
    until it covers the sentence, and anchor the sentence at the first boundary.
    """
    says = [s["say"] for s in sentences]
    bounds = [b for b in item.get("boundaries", []) if b["type"] == "SentenceBoundary"]
    offsets: list[float] | None = None

    if len(bounds) == len(says):
        offsets = [b["offset"] for b in bounds]
    elif bounds:
        candidate: list[float] = []
        cursor = 0
        for say in says:
            target = _norm(say)
            start: float | None = None
            acc = ""
            while cursor < len(bounds) and len(acc) < len(target) - 1:
                if start is None:
                    start = bounds[cursor]["offset"]
                acc += _norm(bounds[cursor]["text"])
                cursor += 1
            if start is None:
                candidate = []
                break
            candidate.append(start)
        if candidate and len(candidate) == len(says):
            offsets = candidate

    if not offsets:
        weights = [max(1, len(s)) for s in says]
        total_weight = sum(weights)
        acc = 0
        offsets = []
        for w in weights:
            offsets.append(round(item["duration"] * acc / total_weight, 3))
            acc += w

    ends = offsets[1:] + [item["duration"]]
    return [
        {"offset": round(o, 3), "duration": round(max(0.1, e - o), 3)}
        for o, e in zip(offsets, ends)
    ]


def _speech_to_display(text: str) -> str:
    """Fallback caption conversion when a storyboard omits `show`."""
    pairs = [
        ("逗号", "，"), ("负", "−"), ("x的平方", "x²"), ("x平方", "x²"),
        ("y的平方", "y²"), ("a的平方", "a²"), ("b的平方", "b²"),
        ("a的三次方", "a³"), ("二分之一", "½"),
    ]
    for a, b in pairs:
        text = text.replace(a, b)
    return text


def compile_lesson(sb: dict, manifest: list[dict]) -> dict:
    by_id = {item["id"]: item for item in manifest}
    default_gap = float(sb.get("gapSeconds", DEFAULT_GAP))

    starts: dict[str, float] = {}
    ends: dict[str, float] = {}
    gaps: list[dict] = []
    sentence_info: dict[str, list[dict]] = {}
    t = 0.0

    def emit_gap(gap: dict, at: float) -> float:
        """把一次设问排进时间轴，返回设问结束时刻。"""
        seconds = float(gap.get("seconds", default_gap))
        end = round(at + seconds, 3)
        hint_after = float(gap.get("hintAfter", 2.5))
        item_gap = {
            "start": round(at, 3),
            "end": end,
            "label": gap.get("label", "先想一想"),
            "hint": gap.get("hint", ""),
            "hintAt": round(at + min(hint_after, max(0.0, seconds - 1.0)), 3),
        }
        if gap.get("answer"):
            reveal_after = float(gap.get("answerAfter", max(0.0, seconds - 1.5)))
            item_gap["answer"] = gap["answer"]
            item_gap["answerAt"] = round(at + min(reveal_after, seconds), 3)
        gaps.append(item_gap)
        return end

    for section in sb["sections"]:
        sid = section["id"]
        item = by_id.get(sid)
        if not item:
            raise BuildError(f"audio manifest missing section {sid}; run with --audio")
        gap = section.get("gap")
        # 设问要挂在"要讲的那一步之前"：答案都写进本段板书 / 口播了，说明挂到了讲完之后，
        # 挪到本段开头，学生先想，再听老师讲这一步
        early = bool(gap) and _gap_spoiled(section, gap)
        if early:
            t = emit_gap(gap, t)
        starts[sid] = round(t, 3)
        t += item["duration"]
        ends[sid] = round(t, 3)
        sentence_info[sid] = align_sentences(section["sentences"], item)
        if gap and not early:
            t = emit_gap(gap, t)
    narration_end = round(t, 3)

    # 当堂小测：讲完立刻递上"同构 / 变式 / 拓展"三道，先做再看答案
    quiz_items: list[dict] = []
    q_at = narration_end
    for q in sb.get("quiz") or []:
        seconds = float(q.get("seconds", 24))
        reveal_after = float(q.get("revealAfter", max(4.0, seconds * 0.55)))
        hint_after = float(q.get("hintAfter", max(2.0, seconds * 0.3)))
        item = {
            "kind": q.get("kind", "same"),
            "stem": q["stem"],
            "answer": q.get("answer", ""),
            "at": round(q_at, 3),
            "until": round(q_at + seconds, 3),
            "hintAt": round(q_at + min(hint_after, seconds), 3),
            "revealAt": round(q_at + min(reveal_after, seconds), 3),
        }
        if q.get("hint"):
            item["hint"] = q["hint"]
        if q.get("operator"):
            item["operator"] = q["operator"]
        if q.get("replay"):
            sid = q["replay"]
            if sid not in starts:
                raise BuildError(f"quiz replay section not found: {sid}")
            item["replay"] = {"label": q.get("replayLabel") or sid, "at": starts[sid]}
        quiz_items.append(item)
        q_at += seconds
    total = round(q_at, 3)

    phase_end: dict[str, float] = {}
    sections = sb["sections"]
    for i, section in enumerate(sections):
        phase_end[section["id"]] = starts[sections[i + 1]["id"]] if i + 1 < len(sections) else narration_end

    def anchor(value, default: float | None = None) -> float:
        if value is None:
            return round(default if default is not None else 0.0, 3)
        if value == "end":
            return total
        if isinstance(value, (int, float)):
            return round(float(value), 3)
        sid = str(value.get("section"))
        if sid not in starts:
            raise BuildError(f"anchor section not found: {sid}")
        infos = sentence_info[sid]
        idx = int(value.get("sentence", 0))
        if idx <= 0:
            return starts[sid]
        if not infos:
            return starts[sid]
        # 模型偶尔把句子号写超（本节只有 3 句却写了第 5 句）：落到本节最后一句，
        # 不能让整节课因为一个锚点崩掉（lint 会另外提示它改）
        idx = min(idx, len(infos))
        info = infos[idx - 1]
        frac = min(1.0, max(0.0, float(value.get("frac", 0.0) or 0.0)))
        base = starts[sid] + info["offset"]
        return round(base + frac * info["duration"], 3)

    # board rows: multiple rows on one sentence are spread across that sentence
    persist = bool(sb.get("boardPersist"))
    board: list[dict] = []
    for section in sections:
        sid = section["id"]
        rows = section.get("board") or []
        infos = sentence_info[sid]
        caps = [s.get("show") or s["say"] for s in section["sentences"]]
        # 先把每行落到"内容最像的那一句"上：模型常把推导结果挂到上一句，
        # 结果是板书比解说快一步，学生还没听到就先看见答案。
        # 只在"本句根本没讲这一行、下一句几乎就是这一行"时才挪，避免误伤正常节奏。
        targets: list[int] = []
        for row in rows:
            idx = int(row.get("sentence", 1))
            if infos:
                idx = min(max(1, idx), len(infos))
                if "at" not in row and "frac" not in row and caps and idx < len(caps):
                    if (_cover(row["text"], caps[idx - 1]) < 0.6
                            and _cover(row["text"], caps[idx]) >= 0.85):
                        idx += 1
            targets.append(idx)
        counts: dict[int, int] = {}
        for idx in targets:
            counts[idx] = counts.get(idx, 0) + 1
        seen: dict[int, int] = {}
        for row, s in zip(rows, targets):
            if "at" in row:
                at = anchor(row["at"])
            else:
                info = infos[s - 1]
                index = seen.get(s, 0)
                seen[s] = index + 1
                frac = float(row.get("frac", index / max(1, counts.get(s, 1))))
                # 结论行（answer）等这句话快说完再落板，别抢在老师开口前把答案写上去；
                # 句子很短说明答案就在这句开头，保持原样
                if (row.get("kind") == "answer" and "frac" not in row
                        and info["duration"] >= 4 and frac < 0.5):
                    frac = 0.6
                at = round(starts[sid] + info["offset"] + frac * info["duration"], 3)
            row_out = {
                "at": at,
                "until": anchor(row.get("until"), total if persist else phase_end[sid]),
                "kind": row.get("kind", "step"),
                "text": row["text"],
            }
            # board v2：分区 / 层级 / 语义 / 图元联动（省略时不写，保持旧 lesson.json 形状）
            if row.get("region"):
                row_out["region"] = row["region"]
            if row.get("level"):
                row_out["level"] = int(row["level"])
            if row.get("role"):
                row_out["role"] = row["role"]
            if row.get("figure"):
                row_out["figure"] = list(row["figure"])
            board.append(row_out)

    # figures
    figures: list[dict] = []
    figure_times: list[float] = []
    for section in sections:
        sid = section["id"]
        for fig in section.get("figures") or []:
            out = {k: v for k, v in fig.items() if k not in ("at", "until", "points", "objects", "slide")}
            fig_at = anchor(fig.get("at"), starts[sid])
            out["at"] = fig_at
            out["until"] = anchor(fig.get("until"), total)
            figure_times.append(fig_at)

            # 参数滑动：line 的截距 m 或 parabola 的 a 在一段时间里连续变化
            if fig.get("slide"):
                spec = fig["slide"]
                # 模型常把单段动画写成一个对象；统一成 keyframe 数组
                steps = [spec] if isinstance(spec, dict) else list(spec)
                slides = []
                for index, step in enumerate(steps):
                    if not isinstance(step, dict):
                        raise BuildError(f"{sid}: slide step must be an object")
                    if "from" not in step or "to" not in step:
                        raise BuildError(f"{sid}: slide step missing from/to")
                    next_at = steps[index + 1].get("at") if index + 1 < len(steps) else None
                    slides.append({
                        "at": anchor(step.get("at"), fig_at),
                        "until": anchor(step.get("until") or next_at, out["until"]),
                        "from": float(step["from"]),
                        "to": float(step["to"]),
                        "param": str(step.get("param") or ("a" if fig.get("type") == "parabola" else "m")),
                    })
                out["slide"] = slides

            points = []
            for point in fig.get("points") or []:
                p = dict(point)
                p["at"] = anchor(point.get("at"), fig_at)
                points.append(p)
                figure_times.append(p["at"])
            out["points"] = points

            # construction：每个构造对象都带自己的出现时间（可写 sentence / at，默认跟整图）
            if fig.get("objects") is not None:
                objects = []
                for obj in fig.get("objects") or []:
                    o = dict(obj)
                    if "at" in obj:
                        o["at"] = anchor(obj["at"], fig_at)
                    elif obj.get("sentence") is not None:
                        o["at"] = anchor(
                            {"section": sid, "sentence": int(obj["sentence"]), "frac": float(obj.get("frac", 0.0))},
                            fig_at,
                        )
                    else:
                        o["at"] = fig_at
                    o.pop("sentence", None)
                    o.pop("frac", None)
                    objects.append(o)
                    figure_times.append(o["at"])
                out["objects"] = objects

            figures.append(out)

    # captions
    cues: list[dict] = []
    for section in sections:
        sid = section["id"]
        for sentence, info in zip(section["sentences"], sentence_info[sid]):
            cues.append(
                {
                    "at": round(starts[sid] + info["offset"], 3),
                    "text": sentence.get("show") or _speech_to_display(sentence["say"]),
                }
            )

    if quiz_items:
        cues.append({"at": narration_end, "text": "当堂小测：先独立完成，再看答案"})

    phases = [
        {
            "id": section["id"],
            "start": starts[section["id"]],
            "end": phase_end[section["id"]],
            "label": section.get("label", section["id"]),
        }
        for section in sections
    ]
    if quiz_items:
        phases.append({"id": "quiz", "start": narration_end, "end": total, "label": "当堂小测"})

    callouts = []
    for c in sb.get("callouts") or []:
        callouts.append(
            {
                "at": anchor(c.get("at"), 0.0),
                "until": anchor(c.get("until"), total),
                "title": c.get("title", ""),
                "body": c.get("body", ""),
                "hint": c.get("hint", ""),
            }
        )

    # old problems may anchor the header chips
    problem = dict(sb.get("problem") or {})
    for key in ("conditionAt", "noteAt"):
        if key in problem:
            problem[key] = anchor(problem[key])
    mark_times: list[float] = []
    marks = []
    for mark in problem.get("marks") or []:
        at = anchor(mark.get("at"), 0.0)
        item = {"text": mark["text"], "style": mark.get("style", "wave"), "at": at}
        if mark.get("figure"):
            item["figure"] = list(mark["figure"])
        marks.append(item)
        mark_times.append(at)
    if marks:
        problem["marks"] = marks

    # 指图：老师一句“请看图形”，图上圈出对应元素
    focus_cues: list[dict] = []
    for section in sections:
        sid = section["id"]
        for cue in section.get("focus") or []:
            at = anchor(cue.get("at"), starts[sid])
            until = anchor(cue.get("until"), min(phase_end[sid], at + float(cue.get("seconds", 5.0))))
            focus_cues.append(
                {
                    "at": at,
                    "until": until,
                    "figure": list(cue.get("figure") or []),
                    "label": cue.get("label", ""),
                }
            )

    # 语义染色：一组图元同时点亮，颜色 + 同步呼吸把关系绑在一起
    tones: list[dict] = []
    for section in sections:
        sid = section["id"]
        for tone in section.get("tones") or []:
            at = anchor(tone.get("at"), starts[sid])
            default_until = phase_end[sid]
            if tone.get("seconds") is not None:
                default_until = min(default_until, at + float(tone["seconds"]))
            item = {
                "at": at,
                "until": anchor(tone.get("until"), default_until),
                "tone": tone.get("tone", "equal"),
                "figure": list(tone.get("figure") or []),
            }
            if tone.get("fill"):
                item["fill"] = list(tone["fill"])
            if tone.get("label"):
                item["label"] = tone["label"]
            tones.append(item)

    # 图形旁批：短关键词，出现在图形下方
    figure_notes: list[dict] = []
    for section in sections:
        sid = section["id"]
        for note in section.get("figureNotes") or []:
            figure_notes.append(
                {
                    "text": note["text"],
                    "tone": note.get("tone", "tip"),
                    "at": anchor(note.get("at"), starts[sid]),
                }
            )

    steps = sorted(
        {
            0.0,
            *[p["start"] for p in phases],
            *[g["start"] for g in gaps],
            *[r["at"] for r in board],
            *figure_times,
            *mark_times,
            *[c["at"] for c in focus_cues],
            *[n["at"] for n in figure_notes],
            *[t["at"] for t in tones],
            *[q["at"] for q in quiz_items],
            *[q["revealAt"] for q in quiz_items],
            *[c["at"] for c in cues if c["at"] > 0.5],
        }
    )

    lesson = {
        "schema": "nova.lesson/0",
        "output": sb.get("output") or f"g3-{sb['id']}.html",
        "overlayKicker": sb.get("kicker", "NOVA RESEARCH · G3"),
        "title": sb.get("title", ""),
        "subtitle": sb.get("subtitle", ""),
        "duration": total,
        "problem": problem,
        "figure": sb["figure"],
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
    if sb.get("boardLayout"):
        lesson["boardLayout"] = sb["boardLayout"]
    if sb.get("boardPersist"):
        lesson["boardPersist"] = True
    if figure_notes:
        lesson["figureNotes"] = figure_notes
    if focus_cues:
        lesson["focus"] = focus_cues
    if tones:
        lesson["tones"] = tones
    if quiz_items:
        lesson["quiz"] = quiz_items
    return lesson


# -------------------------------------------------------------------------- build
def lesson_dir(lesson_id: str) -> Path:
    return LESSONS / lesson_id / "g3"


def build(lesson_id: str, with_audio: bool = False, pack: bool = False, verify: bool = True) -> dict:
    folder = lesson_dir(lesson_id)
    sb_path = folder / "storyboard.json"
    if not sb_path.exists():
        raise BuildError(f"storyboard not found: {sb_path}")
    sb = json.loads(sb_path.read_text(encoding="utf-8"))
    sb.setdefault("id", lesson_id)

    points = storyboard_points(sb)
    checks = run_checks((sb.get("checks") or []) + auto_geom_checks(sb), points)
    failed = [c for c in checks if not c["ok"]]
    for c in checks:
        print(f"  [{'ok' if c['ok'] else 'FAIL'}] {c['label']}" + ("" if c["ok"] else f" — {c['detail']}"))
    if verify and failed:
        raise BuildError(f"math verification failed: {len(failed)} check(s)")

    lint = lint_lesson(sb)
    for issue in lint["errors"]:
        print(f"  [lint FAIL] {issue['rule']}: {issue['detail']}")
    for issue in lint["warnings"]:
        print(f"  [lint warn] {issue['rule']}: {issue['detail']}")
    # 声明了骨架的分镜必须达标；没声明的老课件只提示
    # （句子号写超这类排版能兜住的规则不算）
    blocking = [i for i in lint["errors"] if i["rule"] not in RECOVERABLE_RULES]
    if verify and sb.get("skeleton") and blocking:
        raise BuildError(f"skeleton lint failed: {len(blocking)} error(s)")

    if with_audio:
        print("audio:")
        manifest = ensure_audio(folder, sb)
    else:
        manifest_path = folder / "audio-manifest.json"
        if not manifest_path.exists():
            raise BuildError(f"audio manifest missing: {manifest_path} (run with --audio)")
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))

    lesson = compile_lesson(sb, manifest)
    out = folder / "lesson.json"
    out.write_text(json.dumps(lesson, ensure_ascii=False, indent=1), encoding="utf-8")

    stats = {
        "id": lesson_id,
        "ok": True,
        "lesson": str(out),
        "duration": lesson["duration"],
        "sections": len(lesson["phases"]),
        "board": len(lesson["board"]),
        "cues": len(lesson["cues"]),
        "figures": len(lesson["figures"]),
        "gaps": len(lesson["gaps"]),
        "checks": len(checks),
    }

    print(f"built: {out}")
    print(f"duration: {lesson['duration']:.1f}s, board {len(lesson['board'])}, cues {len(lesson['cues'])}, figures {len(lesson['figures'])}")

    if pack:
        if engine_runtime.is_frozen():
            # 打包成 exe 后没有独立解释器，直接调用同进程内的打包器
            import build_lesson

            stats["html"] = str(build_lesson.build(str(out)))
        else:
            cmd = [sys.executable, str(ROOT / "tools" / "build_lesson.py"), str(out)]
            subprocess.run(cmd, check=True)
            stats["html"] = str(ROOT / "out" / lesson["output"])
    return stats


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--lesson", required=True, help="lesson id, e.g. harmony")
    parser.add_argument("--audio", action="store_true", help="generate/refresh Edge TTS audio")
    parser.add_argument("--pack", action="store_true", help="also build the single-file HTML")
    parser.add_argument("--no-verify", action="store_true", help="skip math checks (debug only)")
    parser.add_argument("--check-only", action="store_true", help="run math checks only")
    args = parser.parse_args()
    if args.check_only:
        path = lesson_dir(args.lesson) / "storyboard.json"
        sb = json.loads(path.read_text(encoding="utf-8"))
        results = run_checks(
            (sb.get("checks") or []) + auto_geom_checks(sb), storyboard_points(sb)
        )
        for item in results:
            print(f"  [{'ok' if item['ok'] else 'FAIL'}] {item['label']}" + ("" if item["ok"] else f" — {item['detail']}"))
        lint = lint_lesson(sb)
        for issue in lint["errors"]:
            print(f"  [lint FAIL] {issue['rule']}: {issue['detail']}")
        for issue in lint["warnings"]:
            print(f"  [lint warn] {issue['rule']}: {issue['detail']}")
        return 0 if all(item["ok"] for item in results) and lint["ok"] else 2
    try:
        build(args.lesson, args.audio, args.pack, verify=not args.no_verify)
    except BuildError as exc:
        print(f"BUILD FAILED: {exc}", file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
