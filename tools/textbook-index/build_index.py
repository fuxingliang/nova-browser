#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""教材 PDF → 章节索引（首批：人教版 2024 数学七上 第 6 章）

用法：
    python tools/textbook-index/build_index.py --pdf <source.pdf> --chapter 6

产物（默认写回 PDF 所在目录）：
    index.json          章节 → 例/练习/习题/图 的结构化索引
    index.preview.html  人工抽查预览页
    figures/*.png       图（图像块 + 矢量图形聚簇后裁剪，3 倍渲染）

依赖：PyMuPDF（pip install pymupdf）
"""
from __future__ import annotations

import argparse
import html
import json
import os
import re
import sys
from dataclasses import dataclass, field
from datetime import datetime

import fitz

CN_DIGITS = "〇一二三四五六七八九"

# 人教 PDF 的数学斜体被映射进汉字段（狓 = 斜体 x，犃 = 斜体 A），
# 这里按字符表还原成 ASCII。码位不连续，只能照表抄。
_ITALIC_LOWER = "犪犫犮犱犲犳犵犺犻犼犽犾犿狀狅狆狇狉狊狋狌狏狑狓狔狕"
_ITALIC_UPPER = "犃犅犆犇犈犉犌犎犐犑犓犔犕犖犗犘犙犚犛犜犝犞犠犡犢犣"

# 全角数字/字母/运算符 → 半角（中文标点保持原样，读起来更顺）
_FW = {}
for _i in range(10):
    _FW[chr(0xFF10 + _i)] = chr(0x30 + _i)
for _i in range(26):
    _FW[chr(0xFF21 + _i)] = chr(0x41 + _i)
    _FW[chr(0xFF41 + _i)] = chr(0x61 + _i)
_FW.update({"％": "%", "＋": "+", "－": "-", "＝": "=", "＜": "<", "＞": ">",
            "（": "(", "）": ")", "．": ".", "／": "/"})

# 允许保留的字符区间：ASCII / 度数符号 / 希腊字母 / 常用标点 / 数学符号 / 中文
_ALLOWED = (
    (0x20, 0x7E), (0xA0, 0xBF), (0x391, 0x3C9), (0x2010, 0x203A),
    (0x2200, 0x22FF), (0x3000, 0x303F), (0x4E00, 0x9FFF), (0xFF00, 0xFFEF),
)


def _allowed(ch: str) -> bool:
    o = ord(ch)
    return any(a <= o <= b for a, b in _ALLOWED)


def build_italic_map() -> dict[str, str]:
    m: dict[str, str] = {}
    for i, ch in enumerate(_ITALIC_LOWER):
        m[ch] = chr(ord("a") + i)
    for i, ch in enumerate(_ITALIC_UPPER):
        m[ch] = chr(ord("A") + i)
    return m


ITALIC_MAP = build_italic_map()


def norm(s: str) -> str:
    """全角 → 半角、去私有区与坏字形、还原斜体字母。

    人教 PDF 里有一部分字体的 cmap 是坏的（抽出来是 ឴ / ᩼ / Ă 这类乱码），
    这些字符直接丢掉，比留在题干里更好。
    """
    out = []
    for ch in s:
        o = ord(ch)
        if 0xE000 <= o <= 0xF8FF:
            out.append("-")
        elif ch in ITALIC_MAP:
            out.append(ITALIC_MAP[ch])
        elif ch in _FW:
            out.append(_FW[ch])
        elif _allowed(ch):
            out.append(ch)
    return re.sub(r"[ \t]+", " ", "".join(out)).strip(" \u3000\t")


@dataclass
class Line:
    text: str
    size: float
    bbox: tuple
    page: int          # PDF 页序，1 起
    printed: int       # 印刷页码
    font: str = ""


@dataclass
class Figure:
    caption: str
    bbox: list[float]
    file: str
    number: str = ""          # 图号，如 "6.3-9"
    question: str = ""        # 「（第N题）」里的 N
    page: int = 0
    y: float = 0.0


@dataclass
class Item:
    kind: str                                    # heading/example/exercise/paragraph
    no: str = ""
    text: str = ""
    page: int = 0
    y: float = 0.0
    figures: list[Figure] = field(default_factory=list)


def page_lines(page: fitz.Page, pno: int, printed: int) -> list[Line]:
    """本页文字行（已去掉页眉页脚）。"""
    lines: list[Line] = []
    h = page.rect.height
    for b in page.get_text("dict")["blocks"]:
        if b["type"] != 0:
            continue
        for l in b["lines"]:
            text = norm("".join(s["text"] for s in l["spans"]))
            font = l["spans"][0]["font"]
            # 「练习/习题」这类标题是坏字体，净化后变空串；靠字体仍能识别，不能丢
            if not text and not font.startswith("FZHTJW"):
                continue
            y0, y1 = l["bbox"][1], l["bbox"][3]
            if y1 > h - 40 or y0 < 25:          # 页脚声明 / 页眉章名
                continue
            if re.fullmatch(r"仅供个人学习使用.*", text):
                continue
            size = max(s["size"] for s in l["spans"])
            lines.append(Line(text, size, tuple(l["bbox"]), pno, printed, font))
    lines.sort(key=lambda x: (round(x.bbox[1] / 4), x.bbox[0]))
    return lines


def page_ink(page: fitz.Page) -> tuple[list[fitz.Rect], list[fitz.Rect]]:
    """页面墨迹：(图元, 装饰块)。装饰块 = 浅色填充的旁注框/底纹，用来给裁剪让路。"""
    ink: list[fitz.Rect] = []
    decor: list[fitz.Rect] = []
    for b in page.get_text("dict")["blocks"]:
        if b["type"] != 0:
            r = fitz.Rect(b["bbox"])
            if r.width > 3 and r.height > 3:
                ink.append(r)
    for d in page.get_drawings():
        r = fitz.Rect(d["rect"])
        # 细长线段（水平线/射线）面积是 0，按"太小"过滤会把整个角丢掉，只能按尺寸过滤
        if r.width + r.height < 3:
            continue
        if r.height > 400:          # 整页边框
            continue
        fill = d.get("fill")
        if fill and not d.get("color") and min(fill) > 0.8 and r.width * r.height > 1500:
            decor.append(r)         # 旁注框 / 底纹
            continue
        ink.append(r)
    return ink, decor


def figure_region(ink: list[fitz.Rect], decor: list[fitz.Rect], page_w: float,
                  lines: list[Line], cap: Line, other_caps: list[Line]) -> fitz.Rect | None:
    """以图注为下边界，向上找到最近的正文行，图就在这段空白里。

    先用墨迹包围盒（最贴合）；有些图线条在 Form 里 get_drawings 拿不到，
    墨迹偏小时退回"整段空白"，并把旁注框让出去，保证不会切掉半张图。
    同一行并排的两张图（各自的图注挨着），按两个图注的中点切成左右两半。
    """
    cap_r = fitz.Rect(cap.bbox)
    prev_bottom = 0.0
    for l in lines:
        if l is cap or l.size < 18:      # 图内的小号标签不算正文
            continue
        if l.bbox[3] > cap_r.y0 - 2:
            continue
        if l.bbox[2] - l.bbox[0] < 140:  # 短行是小图下方的说明文字，不当作正文边界
            continue
        # 两栏排版时只认同一栏的正文，别被另一栏的行切掉
        if l.bbox[2] < cap_r.x0 - 30 or l.bbox[0] > cap_r.x1 + 30:
            continue
        prev_bottom = max(prev_bottom, l.bbox[3])
    top = prev_bottom + 2
    bottom = cap_r.y0 - 3
    if bottom - top < 6:
        return None

    inc = [r for r in ink if top <= (r.y0 + r.y1) / 2 <= bottom]
    region = None
    if inc:
        # 按横向间隙分簇，只保留图注正上方那一簇（排掉页边装饰）
        xs = sorted(inc, key=lambda r: r.x0)
        clusters = [[xs[0]]]
        for r in xs[1:]:
            if r.x0 - max(x.x1 for x in clusters[-1]) > 50:
                clusters.append([r])
            else:
                clusters[-1].append(r)
        near = [c for c in clusters
                if max(x.x1 for x in c) >= cap_r.x0 - 60 and min(x.x0 for x in c) <= cap_r.x1 + 60]
        if not near:
            mid = (cap_r.x0 + cap_r.x1) / 2
            near = [min(clusters, key=lambda c: abs(
                (min(x.x0 for x in c) + max(x.x1 for x in c)) / 2 - mid))]
        inc = [r for c in near for r in c]
        x0 = min(r.x0 for r in inc)
        x1 = max(r.x1 for r in inc)
        y0 = max(min(r.y0 for r in inc), top)
        # 图的字母标注（A、B、O）是文字不是墨迹，下边界要给它们留出位置
        y1 = min(max(r.y1 for r in inc) + 30, bottom + 3)
        if x1 - x0 >= 150 and y1 - y0 >= 40:
            region = fitz.Rect(x0, y0, x1, y1)

    if region is None:
        # 墨迹不足：退回整段空白，左右各让开旁注框
        left, right = 42.0, page_w - 42.0
        for d in decor:
            if d.y1 <= top or d.y0 >= bottom:
                continue
            if d.x0 > (left + right) / 2:
                right = min(right, d.x0 - 4)
            else:
                left = max(left, d.x1 + 4)
        if right - left < 80:
            return None
        region = fitz.Rect(left, top, right, bottom + 3)

    if region is None:
        # 图注标在图的下方偏右（图在左栏），按"就近墨迹"兜底
        near_ink = [r for r in ink
                    if -40 <= cap_r.y0 - r.y1 <= 230
                    and r.x1 >= cap_r.x0 - 240 and r.x0 <= cap_r.x1 + 30]
        if near_ink:
            y0 = min(r.y0 for r in near_ink)
            y1 = max(r.y1 for r in near_ink) + 24
            x0 = min(r.x0 for r in near_ink)
            x1 = max(r.x1 for r in near_ink)
            if x1 - x0 >= 60 and y1 - y0 >= 30:
                region = fitz.Rect(x0, max(y0, 30), x1, min(y1, cap_r.y0 + 2))

    # 并排的图：按相邻图注的中点裁开，别把别人的图带进来
    mid = (cap_r.x0 + cap_r.x1) / 2
    before = fitz.Rect(region)
    for o in other_caps:
        if o is cap or abs(o.bbox[1] - cap_r.y0) > 45:
            continue
        oc = (o.bbox[0] + o.bbox[2]) / 2
        if oc < mid - 5:
            region.x0 = max(region.x0, (o.bbox[2] + cap_r.x0) / 2)
        elif oc > mid + 5:
            region.x1 = min(region.x1, (cap_r.x1 + o.bbox[0]) / 2)
    if region.width < 120 or region.height < 30:
        region = before          # 裁过头就放弃切分，宁可带一点别人的边
    if region.width < 60 or region.height < 20:
        return None
    return region


def footer_number(page: fitz.Page) -> int | None:
    """页脚页码在 CJK 字体下是倒序的（'741' 实为 147）；没有页码返回 None。"""
    h = page.rect.height
    for b in page.get_text("dict")["blocks"]:
        if b["type"] != 0:
            continue
        for l in b["lines"]:
            if l["bbox"][1] < h - 60:      # 页码在 y≈687（页高 737），不是 40pt 以内
                continue
            t = norm("".join(s["text"] for s in l["spans"]))
            if re.fullmatch(r"\d{1,3}", t):
                return int(t[::-1])
    return None


def find_chapter_range(doc: fitz.Document, chapter: int) -> tuple[int, int, str]:
    """章标题（大字号）所在页 → (起始页, 结束页, 章名)，1 起、含两端。"""
    head = re.compile(rf"^第{CN_DIGITS[chapter]}章")
    nxt = re.compile(rf"^第{CN_DIGITS[chapter + 1]}章" if chapter < 9 else r"^$")

    def big_titles(pno: int):
        for b in doc[pno - 1].get_text("dict")["blocks"]:
            if b["type"] != 0:
                continue
            for l in b["lines"]:
                t = norm("".join(s["text"] for s in l["spans"]))
                size = max(s["size"] for s in l["spans"])
                if size > 40 and t:
                    yield t

    start, name = 0, ""
    for i in range(1, doc.page_count + 1):
        for t in big_titles(i):
            if head.match(t):
                start, name = i, t
                break
        if start:
            break
    if start == 0:
        return 0, 0, ""

    end = doc.page_count
    for i in range(start + 1, doc.page_count + 1):
        if any(nxt.match(t) for t in big_titles(i)):
            end = i - 1
            break
    return start, end, name


def crop(doc: fitz.Document, page_no: int, bbox, path: str, scale: float) -> bool:
    page = doc[page_no - 1]
    r = fitz.Rect(*bbox) + (-5, -5, 5, 5)      # 留一点边，别把线条切掉
    r &= page.rect
    if r.width < 10 or r.height < 10:
        return False
    pix = page.get_pixmap(clip=r, matrix=fitz.Matrix(scale, scale))
    pix.save(path)
    return True


def write_preview(index: dict, path: str) -> None:
    """生成一页预览 HTML：按节列出每条内容与裁剪图，方便人工抽查。"""
    esc = html.escape
    kind_label = {"example": "例题", "exercise": "习题", "heading": "小标题",
                  "paragraph": "正文", "section": "节"}
    body: list[str] = []
    for s in index["chapter"]["sections"]:
        body.append(f'<h2>{esc(s["id"])}　{esc(s["name"])}'
                    f'<span class="pg">P{esc(str(s["page"]))} · PDF {s["pdfPage"]}</span></h2>')
        for it in s["items"]:
            figs = "".join(
                f'<figure><img src="{esc(f["file"])}" loading="lazy">'
                f'<figcaption>{esc(f["caption"])}</figcaption></figure>'
                for f in it["figures"])
            no = f'<b>{esc(it["no"])}</b> ' if it["no"] else ""
            body.append(
                f'<div class="item {it["kind"]}">'
                f'<div class="meta"><span class="badge">{kind_label.get(it["kind"], it["kind"])}</span>'
                f'{no}<span class="pg">P{esc(str(it["page"]))}</span></div>'
                f'<div class="text">{esc(it["text"])}</div>'
                f'<div class="figs">{figs}</div></div>')

    doc = f"""<!doctype html>
<meta charset="utf-8">
<title>{esc(index["title"])} · {esc(index["chapter"]["name"])} 索引预览</title>
<style>
  body {{ margin: 0; padding: 28px 36px 60px; background: #f6f7f9; color: #1f2329;
         font: 15px/1.75 "Microsoft YaHei UI", "PingFang SC", sans-serif; }}
  h1 {{ font-size: 22px; margin: 0 0 4px; }}
  .sub {{ color: #6b7280; font-size: 13px; margin-bottom: 24px; }}
  h2 {{ font-size: 17px; margin: 34px 0 10px; padding-bottom: 6px; border-bottom: 2px solid #e5e7eb; }}
  .item {{ background: #fff; border: 1px solid #e8eaee; border-radius: 8px;
           padding: 10px 14px; margin: 8px 0; }}
  .item.example {{ border-left: 4px solid #2563eb; }}
  .item.exercise {{ border-left: 4px solid #16a34a; }}
  .item.heading {{ border-left: 4px solid #f59e0b; }}
  .meta {{ font-size: 12px; color: #6b7280; margin-bottom: 4px; }}
  .badge {{ display: inline-block; padding: 0 6px; border-radius: 4px; background: #eef2ff;
            color: #3b5bdb; margin-right: 6px; }}
  .pg {{ float: right; color: #9ca3af; font-size: 12px; }}
  .text {{ white-space: pre-wrap; word-break: break-word; }}
  .figs {{ display: flex; flex-wrap: wrap; gap: 10px; margin-top: 8px; }}
  figure {{ margin: 0; max-width: 320px; }}
  figure img {{ max-width: 320px; border: 1px solid #e5e7eb; border-radius: 4px; background: #fff; }}
  figcaption {{ font-size: 11.5px; color: #6b7280; text-align: center; }}
</style>
<h1>{esc(index["title"])}</h1>
<div class="sub">{esc(index["chapter"]["name"])} · PDF 第 {index["chapter"]["pdfFrom"]}–{index["chapter"]["pdfTo"]} 页
 · 生成于 {esc(index["generatedAt"])}</div>
{''.join(body)}
"""
    with open(path, "w", encoding="utf-8") as f:
        f.write(doc)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--pdf", required=True)
    ap.add_argument("--chapter", type=int, required=True)
    ap.add_argument("--out-dir", default="")
    ap.add_argument("--scale", type=float, default=3.0)
    args = ap.parse_args()

    pdf = os.path.abspath(args.pdf)
    out_dir = os.path.abspath(args.out_dir or os.path.dirname(pdf))
    fig_dir = os.path.join(out_dir, "figures")
    os.makedirs(fig_dir, exist_ok=True)

    doc = fitz.open(pdf)
    start, end, chapter_name = find_chapter_range(doc, args.chapter)
    if start == 0:
        print(f"没找到第 {args.chapter} 章的章标题", file=sys.stderr)
        return 1
    print(f"第 {args.chapter} 章「{chapter_name}」：PDF 第 {start}-{end} 页")

    items: list[Item] = []
    sections: list[dict] = []
    figures: list[Figure] = []
    cur: Item | None = None
    in_exercise = False
    example_seq = 0
    missing_fig = 0
    printed_offset: int | None = None

    re_sec = re.compile(r"^(\d+\.\d+)\s*(.*)$")
    re_numbered = re.compile(r"^(\d+)[.](?!\d)\s*")   # 「8.如图」是题号；「8.5 cm」不是
    re_example = re.compile(r"^例\s*(\d*)")
    re_caption = re.compile(r"^图\s*(\d+\.\d+)-?(\d*)")
    re_qcaption = re.compile(r"^\(第\s*(\d+)\s*题\)")

    def is_caption(line: Line) -> bool:
        # 图注有时会和图里的字母标签挤在同一行（"(第12题)　　A"），所以用前缀匹配 + 长度限制
        return len(line.text) <= 16 and bool(re_caption.match(line.text) or re_qcaption.match(line.text))

    def flush():
        nonlocal cur
        if cur and (cur.text.strip() or cur.figures):
            items.append(cur)
        cur = None

    for pno in range(start, end + 1):
        page = doc[pno - 1]
        foot = footer_number(page)
        if foot is not None and printed_offset is None:
            printed_offset = pno - foot
        printed = foot if foot is not None else pno - (printed_offset or 0)

        lines = page_lines(page, pno, printed)
        ink, decor = page_ink(page)

        # 先定位本页所有图注，并给每张图找到对应的墨迹区域
        cap_lines = [l for l in lines if is_caption(l)]
        caps: list[tuple[int, Line, fitz.Rect]] = []
        for i, l in enumerate(lines):
            if not is_caption(l):
                continue
            r = figure_region(ink, decor, page.rect.width, lines, l, cap_lines)
            if r is None:
                missing_fig += 1
                print(f"  未定位图注：PDF {pno} 页「{l.text[:16]}」")
                continue
            caps.append((i, l, r))

        # 图里的文字标签（点字母、边长）不要混进题干；正文/表格的字号大，不丢
        def in_figure(l: Line) -> bool:
            if l.size >= 18:
                return False
            cx, cy = (l.bbox[0] + l.bbox[2]) / 2, (l.bbox[1] + l.bbox[3]) / 2
            return any(r.x0 - 2 <= cx <= r.x1 + 2 and r.y0 - 2 <= cy <= r.y1 + 2 for _, _, r in caps)

        for i, line in enumerate(lines):
            t = line.text
            size = line.size

            # 练习 / 习题 / 复习题 标题是字体映射坏掉的图形字，用字号+字体当分块边界
            if 12 <= size <= 16 and line.font.startswith("FZHTJW"):
                flush()
                in_exercise = True
                cur = Item("exercise", no="练习/习题", page=line.printed, y=line.bbox[1])
                continue

            if size > 45 and re.match(r"^\d+\.\d+", t):
                flush()
                in_exercise = False
                example_seq = 0
                m = re_sec.match(t)
                sections.append({"id": m.group(1), "name": m.group(2).strip(),
                                 "page": line.printed, "pdfPage": pno, "items": []})
                continue

            if size > 40 and t.startswith("综合与实践"):
                flush()
                in_exercise = False
                sections.append({"id": f"ch{args.chapter}-practice", "name": "综合与实践",
                                 "page": line.printed, "pdfPage": pno, "items": []})
                continue

            # 节内小节标题（如「6-3-2 角的比较与运算」）：常被并进上一道题，先切干净
            if re.match(r"^\d+-\d+-\d+", t):
                flush()
                in_exercise = False
                cur = Item("heading", text=t, page=line.printed, y=line.bbox[1])
                continue

            if size > 30 and not re.match(r"^\d", t):
                flush()
                cur = Item("heading", text=t, page=line.printed, y=line.bbox[1])
                continue

            m = re_example.match(t)
            # 段落末行折行可能只剩「例子.」这种碎片（编号字形坏了），长度太短的不算例题
            if m and size > 20 and len(t) > 6:
                flush()
                in_exercise = False
                # 部分例题的编号字形是坏的（"例1" 被抽成 "例子"），按节内顺序补号
                if m.group(1):
                    example_no = int(m.group(1))
                    example_seq = max(example_seq, example_no)
                else:
                    example_seq += 1
                    example_no = example_seq
                body = t[m.end():]
                body = re.sub(r"^[^\d.]{0,2}[.]\s*", "", body)
                cur = Item("example", no=f"例{example_no}", text=body,
                           page=line.printed, y=line.bbox[1])
                continue

            m = re_numbered.match(t) if in_exercise else None
            if m:
                flush()
                cur = Item("exercise", no=f"第{int(m.group(1))}题", text=t,
                           page=line.printed, y=line.bbox[1])
                continue

            # 图注行只用来定位图，不进正文
            if is_caption(line):
                continue
            if in_figure(line):
                continue

            # 练习块写完后正文从左边距（x≈45）起排，题目行缩进在 49 以上：出了练习就收口
            if in_exercise and size >= 20 and line.bbox[0] < 47.5:
                flush()
                in_exercise = False

            if cur is None:
                cur = Item("paragraph", text=t, page=line.printed, y=line.bbox[1])
            else:
                cur.text += t

        # 裁图
        for i, l, r in caps:
            mc = re_caption.match(l.text)
            mq = re_qcaption.match(l.text)
            number = f"{mc.group(1)}-{mc.group(2)}" if mc and mc.group(2) else (mc.group(1) if mc else "")
            question = mq.group(1) if mq else ""
            # 图注行可能带了图内字母（"(第12题)　　A"），只留干净标签
            caption = f"图{number}" if number else f"（第{question}题）"
            tag = number.replace(".", "").replace("-", "") or f"q{question}"
            fname = f"ch{args.chapter}-p{pno}-{i}-{tag}.png"
            if not crop(doc, pno, tuple(r), os.path.join(fig_dir, fname), args.scale):
                missing_fig += 1
                continue
            figures.append(Figure(caption, [round(v, 1) for v in r], "figures/" + fname,
                                  number=number, question=question,
                                  page=l.printed, y=l.bbox[1]))

    flush()

    # 归节
    intro = {"id": f"ch{args.chapter}-intro", "name": "章前语", "page": 0,
             "pdfPage": start, "items": []}
    for it in items:
        sec = intro
        for s in sections:
            if s["page"] <= it.page:
                sec = s
        key = {"kind": it.kind, "no": it.no, "text": it.text, "page": it.page,
               "y": round(it.y, 1), "figures": []}
        sec["items"].append(key)
    all_sections = ([intro] if intro["items"] else []) + sections
    flat = [it for s in all_sections for it in s["items"]]

    # 挂图：先按正文里的「图X.Y-Z」引用，再按「（第N题）」题号，最后按位置就近
    def ref_pattern(number: str) -> re.Pattern:
        parts = number.split("-")
        if len(parts) == 2:
            pat = r"图\s*" + re.escape(parts[0]) + r"\s*-?\s*" + re.escape(parts[1]) + r"(?!\d)"
        else:
            pat = r"图\s*" + re.escape(parts[0]) + r"(?![\d-])"
        return re.compile(pat)

    attached = 0
    for fig in figures:
        target = None
        if fig.number:
            ref = ref_pattern(fig.number)
            target = next((it for it in flat if ref.search(it["text"])), None)
        if target is None and fig.question:
            cands = [it for it in flat
                     if it["kind"] == "exercise" and it["no"] == f"第{fig.question}题"]
            exact = [it for it in cands if it["page"] == fig.page]
            if exact:
                target = exact[0]
            elif cands:
                near = min(cands, key=lambda it: abs(it["page"] - fig.page))
                if abs(near["page"] - fig.page) <= 1:
                    target = near
        if target is None:
            before = [it for it in flat if (it["page"], it["y"]) <= (fig.page, fig.y)]
            target = before[-1] if before else None
        if target is not None:
            target["figures"].append(fig.__dict__)
            attached += 1

    index = {
        "bookId": os.path.basename(out_dir),
        "title": os.path.basename(out_dir),
        "generatedAt": datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
        "source": {"kind": "pdf-text", "file": "source.pdf", "pages": doc.page_count},
        "chapter": {
            "id": f"ch{args.chapter}",
            "name": chapter_name,
            "pdfFrom": start,
            "pdfTo": end,
            "sections": all_sections,
        },
    }
    out = os.path.join(out_dir, "index.json")
    with open(out, "w", encoding="utf-8") as f:
        json.dump(index, f, ensure_ascii=False, indent=2)

    preview = os.path.join(out_dir, "index.preview.html")
    write_preview(index, preview)

    print(f"节 {len(sections)} 个，条目 {len(flat)} 条，图 {attached} 张（另有 {missing_fig} 处没定位到）")
    print(f"写入 {out}")
    print(f"预览 {preview}")
    doc.close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
