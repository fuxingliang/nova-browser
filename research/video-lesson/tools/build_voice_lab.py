#!/usr/bin/env python3
"""Build a single-file voice comparison page for the research spike."""
from __future__ import annotations

import base64
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
VOICE_DIR = ROOT / "out" / "voice-lab"
OUT = ROOT / "out" / "voice-lab.html"

VOICES = [
    ("xiaoxiao", "晓晓 Xiaoxiao", "女声 · 温暖 · 新闻/小说", "推荐"),
    ("yunxi", "云希 Yunxi", "男声 · 阳光 · 小说", ""),
    ("yunjian", "云健 Yunjian", "男声 · 激情 · 体育/小说", ""),
    ("yunyang", "云扬 Yunyang", "男声 · 专业 · 新闻", ""),
    ("xiaoyi", "晓伊 Xiaoyi", "女声 · 活泼 · 动画/小说", ""),
    ("sapi-yaoyao", "SAPI 瑶瑶", "Windows 离线 · 机械感明显", "兜底"),
]

TEXT = (
    "看到陌生的定义先别慌，第一步是把它翻译。移项，得到 xy 减 x 减 y 等于零；"
    "两边同时加 1 再因式分解——(x 减 1) 乘 (y 减 1)，等于 1！"
    "这是一条以点 1 逗号 1 为中心的双曲线。先记住两个靓点：2 逗号 2，和 0.5 逗号负 1。"
)


def data_uri(path: Path) -> str:
    raw = path.read_bytes()
    mime = "audio/wav" if path.suffix.lower() == ".wav" else "audio/mpeg"
    return f"data:{mime};base64," + base64.b64encode(raw).decode("ascii")


def main() -> int:
    cards = []
    for key, name, desc, badge in VOICES:
        files = list(VOICE_DIR.glob(f"{key}.*"))
        if not files:
            continue
        uri = data_uri(files[0])
        badge_html = f'<span class="badge">{badge}</span>' if badge else ""
        cards.append(
            f"""
            <article class="card">
              <div class="card-head">
                <div>
                  <h2>{name} {badge_html}</h2>
                  <p>{desc}</p>
                </div>
                <span class="size">{files[0].stat().st_size / 1024:.0f} KB</span>
              </div>
              <audio controls preload="metadata" src="{uri}"></audio>
            </article>
            """
        )

    html = f"""<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>Nova 语音实验室</title>
<style>
  :root {{ color-scheme: dark; }}
  * {{ box-sizing: border-box; }}
  body {{
    margin: 0; background: #070b14; color: #eaf2ff;
    font-family: "Microsoft YaHei", "PingFang SC", "Segoe UI", sans-serif;
  }}
  main {{ max-width: 1080px; margin: 0 auto; padding: 56px 28px 80px; }}
  .kicker {{ color: #ffd479; letter-spacing: 4px; font-size: 14px; }}
  h1 {{ font-size: 40px; margin: 12px 0 10px; }}
  .lead {{ color: #a9bcdc; font-size: 18px; line-height: 1.7; margin: 0 0 28px; }}
  .text {{
    background: rgba(255,255,255,.04); border: 1px solid rgba(127,180,255,.2);
    border-radius: 16px; padding: 20px 24px; line-height: 1.8; font-size: 18px;
    color: #dbe8ff; margin-bottom: 26px;
  }}
  .grid {{ display: grid; grid-template-columns: repeat(auto-fit, minmax(460px, 1fr)); gap: 16px; }}
  .card {{
    background: linear-gradient(180deg, rgba(20,30,52,.8), rgba(10,16,28,.85));
    border: 1px solid rgba(127,180,255,.18); border-radius: 18px; padding: 20px 22px;
  }}
  .card-head {{ display: flex; justify-content: space-between; gap: 12px; align-items: flex-start; }}
  h2 {{ font-size: 22px; margin: 0 0 6px; }}
  .card p {{ margin: 0; color: #93a8cb; font-size: 15px; }}
  .badge {{
    display: inline-block; margin-left: 8px; padding: 3px 10px; border-radius: 999px;
    font-size: 12px; color: #23180a; background: linear-gradient(90deg, #ffd479, #ffab6b);
    vertical-align: middle;
  }}
  .size {{ color: #6f84a8; font-size: 13px; white-space: nowrap; }}
  audio {{ width: 100%; margin-top: 16px; }}
  .note {{ margin-top: 26px; color: #8fa3c7; font-size: 15px; line-height: 1.8; }}
  code {{ color: #ffd479; }}
</style>
</head>
<body>
<main>
  <div class="kicker">NOVA RESEARCH · VOICE LAB</div>
  <h1>同一段讲稿，不同音色</h1>
  <p class="lead">用来判断“语音到底卡在哪”：是音色、发音，还是稳定性。所有音频均为本地内嵌，离线可播。</p>
  <div class="text">{TEXT}</div>
  <div class="grid">{''.join(cards)}</div>
  <p class="note">
    结论提示：Edge 神经音色明显优于 SAPI；SAPI 只适合作为离线兜底。
    数学口语化仍需预处理，例如 <code>(2, 2)</code> → “2 逗号 2”，
    <code>(0.5, -1)</code> → “0.5 逗号负 1”。
  </p>
</main>
</body>
</html>
"""
    OUT.write_text(html, encoding="utf-8")
    print(f"built: {OUT} ({OUT.stat().st_size / 1024:.0f} KB)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
