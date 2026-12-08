# -*- coding: utf-8 -*-
"""试卷页眉信息识别实验：班级 / 学号 / 姓名（手写）。

用途：用同一批试卷照片，比较不同视觉模型、整页 vs 页眉裁剪、是否给花名册候选，
输出逐张识别结果与准确率，供决定“直接大模型识别”还是“气泡格 + 姓名手写”。

用法示例：
  python tools/info_ocr_experiment.py --images "G:\\试卷样本" ^
      --truth truth.csv --base-url https://api.example.com/v1 --model qwen-vl-max ^
      --api-key sk-xxx --roster roster.csv --crop header --out results.csv

truth.csv（可选）：
  file,class,student_no,name
  01.jpg,2602,73,何豪杰
  未提供时，尝试从文件名解析「班级_学号_姓名_...」。

roster.csv（可选，强烈建议）：
  student_no,name
  73,何豪杰

环境变量也可提供密钥：NOVA_VISION_BASE_URL / NOVA_VISION_MODEL / NOVA_VISION_API_KEY
"""

from __future__ import annotations

import argparse
import base64
import csv
import io
import json
import os
import re
import sys
import time
import urllib.error
import urllib.request
from dataclasses import dataclass

from PIL import Image, ImageOps

PROMPT_PLAIN = """你是试卷页眉信息识别器。请识别图片中的班级、学号和姓名（通常是手写）。
只输出一个 JSON 对象，不要输出 Markdown、解释或多余文字：
{"class":"...","student_no":"...","name":"..."}
要求：
- 只写图片中真实存在的内容；看不清的字段填空字符串，绝对不要猜测。
- 学号只保留数字。
- 姓名保留汉字，不要加空格。"""

PROMPT_ROSTER = """你是试卷页眉信息识别器。请识别图片中的班级、学号和姓名（通常是手写）。
只输出一个 JSON 对象，不要输出 Markdown、解释或多余文字：
{"class":"...","student_no":"...","name":"..."}
要求：
- 只写图片中真实存在的内容；看不清的字段填空字符串，绝对不要猜测。
- 学号只保留数字。
- 姓名必须优先从下面的候选名单中选择最接近的一个；确实无法判断时填空字符串。
候选名单（学号|姓名）：
{roster}"""


@dataclass
class Truth:
    file: str = ""
    klass: str = ""
    student_no: str = ""
    name: str = ""


def read_csv_rows(path: str) -> list[dict]:
    with open(path, "r", encoding="utf-8-sig", newline="") as f:
        return list(csv.DictReader(f))


def load_truth(path: str) -> dict[str, Truth]:
    out: dict[str, Truth] = {}
    if not path:
        return out
    for row in read_csv_rows(path):
        f = str(row.get("file") or row.get("filename") or "").strip()
        if not f:
            continue
        out[f] = Truth(
            file=f,
            klass=str(row.get("class") or row.get("班级") or "").strip(),
            student_no=str(row.get("student_no") or row.get("学号") or "").strip(),
            name=str(row.get("name") or row.get("姓名") or "").strip(),
        )
    return out


def load_roster(path: str) -> list[tuple[str, str]]:
    if not path:
        return []
    rows = read_csv_rows(path)
    out = []
    for row in rows:
        no = str(row.get("student_no") or row.get("学号") or "").strip()
        name = str(row.get("name") or row.get("姓名") or "").strip()
        if no or name:
            out.append((no, name))
    return out


def parse_from_filename(name: str) -> Truth:
    stem = os.path.splitext(name)[0]
    parts = re.split(r"[_\-—\s]+", stem)
    if len(parts) >= 3 and parts[0].isdigit() and parts[1].isdigit():
        return Truth(file=name, klass=parts[0], student_no=parts[1], name=parts[2])
    return Truth(file=name)


def crop_image(path: str, crop: str, scale: float) -> Image.Image:
    img = Image.open(path)
    img = ImageOps.exif_transpose(img).convert("RGB")
    w, h = img.size
    if crop == "full":
        box = (0, 0, w, h)
    else:
        # header[:top_ratio] 或 header:left,top,right,bottom（相对比例）
        spec = crop.split(":", 1)[1] if ":" in crop else "0.35"
        if "," in spec:
            vals = [float(x) for x in spec.split(",")]
            if len(vals) != 4:
                raise ValueError("header 裁剪参数应为 top 比例或 left,top,right,bottom")
            l, t, r, b = vals
        else:
            l, t, r, b = 0.0, 0.0, 1.0, float(spec)
        box = (int(w * l), int(h * t), int(w * r), int(h * b))
    img = img.crop(box)
    if scale and scale != 1.0:
        img = img.resize((max(1, int(img.width * scale)), max(1, int(img.height * scale))), Image.LANCZOS)
    return img


def image_to_b64(img: Image.Image, quality: int = 90) -> tuple[str, str]:
    # 限制长边，避免把整页原图发得过大；页眉裁剪通常不需要
    if max(img.size) > 2400:
        k = 2400 / max(img.size)
        img = img.resize((max(1, int(img.width * k)), max(1, int(img.height * k))), Image.LANCZOS)
    buf = io.BytesIO()
    img.save(buf, format="JPEG", quality=quality, optimize=True)
    return "image/jpeg", base64.b64encode(buf.getvalue()).decode("ascii")


def extract_json(text: str) -> dict:
    s = (text or "").strip()
    s = re.sub(r"^```(?:json)?\s*", "", s, flags=re.I)
    s = re.sub(r"\s*```$", "", s)
    try:
        v = json.loads(s)
        return v if isinstance(v, dict) else {}
    except Exception:
        pass
    m = re.search(r"\{.*\}", s, flags=re.S)
    if not m:
        return {}
    try:
        v = json.loads(m.group(0))
        return v if isinstance(v, dict) else {}
    except Exception:
        return {}


def call_vision(base_url: str, model: str, api_key: str, prompt: str,
                mime: str, b64: str, timeout: float = 90.0) -> tuple[dict, str, float]:
    url = base_url.rstrip("/") + "/chat/completions"
    body = {
        "model": model,
        "stream": False,
        "temperature": 0,
        "max_tokens": 800,
        "messages": [{
            "role": "user",
            "content": [
                {"type": "text", "text": prompt},
                {"type": "image_url", "image_url": {"url": f"data:{mime};base64,{b64}"}},
            ],
        }],
    }
    data = json.dumps(body, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(url, data=data, method="POST")
    req.add_header("Content-Type", "application/json")
    if api_key:
        req.add_header("Authorization", "Bearer " + api_key)
    t0 = time.time()
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            raw = resp.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        detail = e.read().decode("utf-8", "replace")[:400]
        return {}, f"HTTP {e.code}: {detail}", time.time() - t0
    except Exception as e:
        return {}, f"{type(e).__name__}: {e}", time.time() - t0
    try:
        doc = json.loads(raw)
        content = doc["choices"][0]["message"]["content"]
        if isinstance(content, list):  # 少数网关返回分块数组
            content = "".join(str(c.get("text") or "") for c in content if isinstance(c, dict))
    except Exception as e:
        return {}, f"响应解析失败：{e}；{raw[:300]}", time.time() - t0
    return extract_json(str(content or "")), str(content or "")[:500], time.time() - t0


def norm_no(v: str) -> str:
    return re.sub(r"\D+", "", str(v or ""))


def norm_text(v: str) -> str:
    return re.sub(r"[\s·,，。.、]+", "", str(v or ""))


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--images", required=True, help="试卷照片目录")
    ap.add_argument("--truth", default="", help="真值 CSV：file,class,student_no,name")
    ap.add_argument("--roster", default="", help="花名册 CSV：student_no,name")
    ap.add_argument("--base-url", default=os.environ.get("NOVA_VISION_BASE_URL", ""))
    ap.add_argument("--model", default=os.environ.get("NOVA_VISION_MODEL", ""))
    ap.add_argument("--api-key", default=os.environ.get("NOVA_VISION_API_KEY", ""))
    ap.add_argument("--crop", default="header:0.35", help="full 或 header[:top] 或 header:l,t,r,b")
    ap.add_argument("--scale", type=float, default=1.5, help="页眉裁剪放大倍数")
    ap.add_argument("--limit", type=int, default=0)
    ap.add_argument("--out", default="info_ocr_results.csv")
    ap.add_argument("--save-crops", default="", help="把实际发送的裁剪图另存到该目录，便于核对")
    args = ap.parse_args()

    if not args.base_url or not args.model:
        print("缺少 --base-url / --model（或 NOVA_VISION_BASE_URL / NOVA_VISION_MODEL）", file=sys.stderr)
        return 2
    if not os.path.isdir(args.images):
        print(f"图片目录不存在：{args.images}", file=sys.stderr)
        return 2

    files = [f for f in sorted(os.listdir(args.images))
             if f.lower().endswith((".jpg", ".jpeg", ".png", ".webp", ".bmp"))]
    if args.limit > 0:
        files = files[:args.limit]
    if not files:
        print("目录里没有图片", file=sys.stderr)
        return 2

    truth_map = load_truth(args.truth)
    roster = load_roster(args.roster)
    roster_text = "\n".join(f"{no}|{name}" for no, name in roster) if roster else ""
    prompt = PROMPT_ROSTER.format(roster=roster_text) if roster_text else PROMPT_PLAIN
    os.makedirs(args.save_crops, exist_ok=True) if args.save_crops else None

    rows = []
    ok_all = ok_no = ok_name = ok_class = 0
    for i, name in enumerate(files, 1):
        path = os.path.join(args.images, name)
        t = truth_map.get(name) or parse_from_filename(name)
        try:
            img = crop_image(path, args.crop, args.scale)
        except Exception as e:
            rows.append({"file": name, "error": f"crop: {e}"})
            print(f"[{i}/{len(files)}] {name} 裁剪失败：{e}")
            continue
        if args.save_crops:
            img.save(os.path.join(args.save_crops, os.path.splitext(name)[0] + "_crop.jpg"),
                     format="JPEG", quality=90)
        mime, b64 = image_to_b64(img)
        got, raw, secs = call_vision(args.base_url, args.model, args.api_key, prompt, mime, b64)
        got_class = norm_text(got.get("class") or got.get("班级") or "")
        got_no = norm_no(got.get("student_no") or got.get("学号") or "")
        got_name = norm_text(got.get("name") or got.get("姓名") or "")

        m_class = (t.klass != "" and got_class == norm_text(t.klass))
        m_no = (t.student_no != "" and got_no == norm_no(t.student_no))
        m_name = (t.name != "" and got_name == norm_text(t.name))
        m_all = m_class and m_no and m_name
        ok_class += int(m_class); ok_no += int(m_no); ok_name += int(m_name); ok_all += int(m_all)

        rows.append({
            "file": name,
            "truth_class": t.klass, "got_class": got_class, "class_ok": int(m_class),
            "truth_no": t.student_no, "got_no": got_no, "no_ok": int(m_no),
            "truth_name": t.name, "got_name": got_name, "name_ok": int(m_name),
            "all_ok": int(m_all), "seconds": round(secs, 2), "raw": raw, "error": "",
        })
        print(f"[{i}/{len(files)}] {name}  真值={t.klass}/{t.student_no}/{t.name}  "
              f"识别={got_class}/{got_no}/{got_name}  {'全部正确' if m_all else ''}  {secs:.1f}s")

    with open(args.out, "w", encoding="utf-8-sig", newline="") as f:
        w = csv.DictWriter(f, fieldnames=[
            "file", "truth_class", "got_class", "class_ok",
            "truth_no", "got_no", "no_ok",
            "truth_name", "got_name", "name_ok",
            "all_ok", "seconds", "raw", "error",
        ])
        w.writeheader()
        w.writerows(rows)

    n = max(1, len(files))
    print("\n========== 汇总 ==========")
    print(f"图片数：{len(files)}")
    print(f"班级准确率：{ok_class}/{n} = {ok_class / n * 100:.1f}%")
    print(f"学号准确率：{ok_no}/{n} = {ok_no / n * 100:.1f}%")
    print(f"姓名准确率：{ok_name}/{n} = {ok_name / n * 100:.1f}%")
    print(f"三项全对：{ok_all}/{n} = {ok_all / n * 100:.1f}%")
    print(f"逐张结果：{args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
