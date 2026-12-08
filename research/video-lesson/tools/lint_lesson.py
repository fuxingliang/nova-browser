#!/usr/bin/env python3
"""骨架校验：判断一份分镜有没有达到它声明的那套讲题骨架。

骨架是"经验的可复制形式"——哪几步必须走、每一步要留下什么痕迹、顺序对不对。
通用的硬错误（引用了不存在的图元、题干标注对不上原文、小测缺答案……）任何分镜都不该有；
`requires` 里的数量下限和 `order` 里的顺序要求，只有声明了 `skeleton` 的分镜才强制。

用法：
    python research/video-lesson/tools/lint_lesson.py --list
    python research/video-lesson/tools/lint_lesson.py --lesson p0-geo
"""
from __future__ import annotations

import argparse
import json
import re
from pathlib import Path

from engine_runtime import bundle_root
from problem_model import load_card, verify_answer, verify_inverse
from proof_kernel import correspondence_issues, criterion_issues, license_chain
from proof_links import check_tokens, link_claims, tokens
from variants import OPERATORS, quiz_issues
from verify_math import storyboard_points

# 骨架随引擎打包（engine.spec 的 datas），打包后在 _MEIPASS/skeletons
SKELETON_DIR = bundle_root() / "skeletons"
QUIZ_KINDS = ("same", "variant", "extend")
MARK_KINDS = ("ticks", "rightAngle", "angle")
# 动画锚点必须落在"讲图形"的句子上：移动（往下移 / 增大 / 变宽）或图象状态（顶点 / 交点 / 相切）
# "移项"是代数动作，不算；否则纯粹列式、推导的句子会把图带着乱动
FIGURE_CUE = re.compile(
    r"移(?!项)|变大|变小|变宽|变窄|增大|减小|上升|下降|"
    r"顶点|交点|相切|擦过|穿过|开口|图象|抛物线|直线|水平线|曲线|坐标轴|对称轴|上方|下方"
)
# 行内公式 \( ... \) 之外的 \Delta、\frac 这类命令不会进 MathJax，会原样显示
INLINE_MATH = re.compile(r"\\\(.*?\\\)", re.S)
LATEX_CMD = re.compile(r"\\[A-Za-z]{2,}")
# 点名与坐标：用来判断图里的点是不是题目给的
POINT_LABEL = re.compile(r"[A-Z][0-9₀-₉′']*")
PAIR = re.compile(r"\(\s*(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)\s*\)")
# 70\sim80 这类区间写法，别当成相似符号 \sim
SIM_RANGE = re.compile(r"(?<=\d)\s*\\sim\s*(?=-?\d)")
# 题干里的分问编号：（1）（2）/ （i）（ii）
SUBQ_TAG = re.compile(r"[（(]\s*(\d{1,2}|i{1,3}|iv|v)\s*[）)]", re.I)
CN_NUM = {1: "一", 2: "二", 3: "三", 4: "四", 5: "五", 6: "六", 7: "七", 8: "八", 9: "九", 10: "十"}
# 先让模型改一次、改不掉也不拦构建的规则：句子号写超（排版会兜住）、
# 分问结构、辅助线没画、设问先给了答案（内容问题，只提示并让模型改一次）
RECOVERABLE_RULES = {
    "anchor-range",
    "multi-part",
    "multi-part-loop",
    "aux-missing",
    "gap-answer-first",
    "mark-refs",
    "congruence-check",
    "correspond-check",
    "criterion-check",
    "step-check",
    "chart-data",
    "views-data",
    "transform-data",
    "compass-data",
}
# 这些词说明这一段是在收尾 / 回顾，允许同时点到多问
RECAP_WORDS = ("小结", "总结", "回顾", "复盘", "归纳")
# 板书里的"结论行"：讲评收口要有其中一种
CLOSE_KINDS = {"answer", "claim"}
# 只在真正在推演（有结论 / 演算行）的段落里查"多问混讲"，读题段引用两问不算
WORK_KINDS = {"answer", "claim", "calc"}
# 口播 / 板书里点名要画的线：连接 AD、作 DE 垂直 AB、延长 AB 到 C
SEG_CUE = re.compile(r"(?:连接|连结|连起|连上|连一下)\s*([A-Z])\s*([A-Z])")
PERP_CUE = re.compile(r"作\s*([A-Z])\s*([A-Z])\s*[⊥垂]")
EXTEND_CUE = re.compile(r"延长\s*([A-Z])\s*([A-Z])\s*到\s*([A-Z])")

METRIC_LABELS = {
    "sections": "段落数",
    "sentences": "句子数",
    "marks": "题干画记数",
    "focus": "指图次数",
    "gaps": "设问次数",
    "tones": "染色组数",
    "figures": "图元数",
    "boardMain": "主板书行数",
    "boardSide": "副板书行数",
    "checks": "校验条数",
    "geomChecks": "几何校验条数",
    "quiz": "小测题数",
}


def load_skeleton(skeleton_id: str) -> dict:
    path = SKELETON_DIR / f"{skeleton_id}.json"
    if not path.exists():
        raise KeyError(f"unknown skeleton: {skeleton_id}")
    return json.loads(path.read_text(encoding="utf-8"))


def list_skeletons() -> list[dict]:
    out = []
    for path in sorted(SKELETON_DIR.glob("*.json")):
        data = json.loads(path.read_text(encoding="utf-8"))
        out.append(
            {
                "id": data.get("id", path.stem),
                "label": data.get("label", ""),
                "summary": data.get("summary", ""),
            }
        )
    return out


def _figure_ids(sb: dict) -> set[str]:
    ids: set[str] = set()
    figs = list(sb.get("figures") or [])
    for sec in sb.get("sections") or []:
        figs.extend(sec.get("figures") or [])
    for fig in figs:
        if fig.get("id"):
            ids.add(str(fig["id"]))
        for obj in fig.get("objects") or []:
            if obj.get("id"):
                ids.add(str(obj["id"]))
        for point in fig.get("points") or []:
            if point.get("id"):
                ids.add(str(point["id"]))
            if point.get("label"):
                ids.add(str(point["label"]))
        for vertex in fig.get("vertices") or []:
            if vertex.get("label"):
                ids.add(str(vertex["label"]))
    return ids


def metrics(sb: dict) -> dict:
    sections = sb.get("sections") or []
    rows = [row for sec in sections for row in (sec.get("board") or [])]
    return {
        "sections": len(sections),
        "sentences": sum(len(sec.get("sentences") or []) for sec in sections),
        "marks": len((sb.get("problem") or {}).get("marks") or []),
        "focus": sum(len(sec.get("focus") or []) for sec in sections),
        "gaps": sum(1 for sec in sections if sec.get("gap")),
        "tones": sum(len(sec.get("tones") or []) for sec in sections),
        "figures": len(_figure_ids(sb)),
        "boardMain": sum(1 for row in rows if (row.get("region") or "main") == "main"),
        "boardSide": sum(1 for row in rows if row.get("region") == "side"),
        "checks": len(sb.get("checks") or []),
        "geomChecks": sum(1 for c in sb.get("checks") or [] if c.get("type") == "geom"),
        "quiz": len(sb.get("quiz") or []),
    }


def _latex_sources(sb: dict) -> list[tuple[str, str]]:
    """列出所有会直接显示给学生的文本，供公式定界符检查。"""
    out: list[tuple[str, str]] = [("题干", (sb.get("problem") or {}).get("text"))]
    for sec in sb.get("sections") or []:
        sid = sec.get("id")
        for sent in sec.get("sentences") or []:
            out.append((f"{sid} 字幕", sent.get("show")))
        for row in sec.get("board") or []:
            out.append((f"{sid} 板书", row.get("text")))
        for note in sec.get("figureNotes") or []:
            out.append((f"{sid} 旁批", note.get("text") if isinstance(note, dict) else note))
    for index, q in enumerate(sb.get("quiz") or [], 1):
        out.append((f"小测第 {index} 题", q.get("stem")))
        out.append((f"小测第 {index} 题提示", q.get("hint")))
        out.append((f"小测第 {index} 题答案", q.get("answer")))
    for callout in sb.get("callouts") or []:
        out.append(("卡片", callout.get("body")))
    return out


def _mentioned(body: str, label: str) -> bool:
    """点名是否在文本里出现；\\triangle ABC 这种连写也算提到过。"""
    if re.search(r"(?<![A-Za-z])" + re.escape(label) + r"(?![A-Za-z0-9])", body):
        return True
    return any(
        label in token and len(token) > len(label)
        for token in re.findall(r"[A-Za-z0-9′']+", body)
    )


def _points_out_of_scope(sb: dict) -> list[str]:
    """图里直接画的坐标点，题干既没点名、也没给坐标，板书里也不提。

    构造点（中点 / 垂足 / 交点）是解题自己作出来的，不算跑偏；
    这条只盯"凭空多出来一个点"的情况，例如 d05 把 x 轴另一个交点 C 画上，题干只问 AB。
    """
    problem = sb.get("problem") or {}
    text = " ".join(str(problem.get(k) or "") for k in ("text", "condition"))
    board = " ".join(
        str(row.get("text") or "")
        for sec in sb.get("sections") or []
        for row in sec.get("board") or []
    )
    known = {(round(float(a), 3), round(float(b), 3)) for a, b in PAIR.findall(text)}
    figs = list(sb.get("figures") or [])
    for sec in sb.get("sections") or []:
        figs.extend(sec.get("figures") or [])
    out: list[str] = []
    for fig in figs:
        for point in fig.get("points") or []:
            label = str(point.get("label") or "").strip()
            base = re.split(r"[(_^]", label)[0].strip()
            if not POINT_LABEL.fullmatch(base):
                continue
            if _mentioned(text, base) or _mentioned(board, base):
                continue
            try:
                key = (round(float(point.get("x")), 3), round(float(point.get("y")), 3))
            except (TypeError, ValueError):
                continue
            if key in known or base in out:
                continue
            out.append(base)
    return out


def _anchor_issues(sb: dict) -> list[str]:
    """句子锚点必须落在本节句子范围内。

    模型偶尔按"整节课第几句"来编号（本段只有 3 句却写了 sentence 5），编译时这条时间轴
    只能兜到本节最后一句，位置就错了；这里提前指出来让它改。
    """
    sections = sb.get("sections") or []
    sizes = {str(sec.get("id")): len(sec.get("sentences") or []) for sec in sections}
    out: list[str] = []

    def check(sentence, sid, where: str) -> None:
        try:
            idx = int(sentence)
        except (TypeError, ValueError):
            out.append(f"{where} 的句子号不是整数：{sentence!r}")
            return
        total = sizes.get(str(sid))
        if total is None:
            out.append(f"{where} 指向不存在的段落 {sid}")
        elif not 1 <= idx <= total:
            out.append(f"{where} 写到第 {idx} 句，但 {sid} 只有 {total} 句")

    def check_at(value, sid, where: str) -> None:
        """显式锚点 {section, sentence, frac} 或本段内的隐式 {sentence, frac}。"""
        if isinstance(value, dict) and value.get("sentence") is not None:
            check(value["sentence"], value.get("section") or sid, where)

    for sec in sections:
        sid = str(sec.get("id"))
        for i, row in enumerate(sec.get("board") or [], 1):
            if row.get("sentence") is not None:
                check(row["sentence"], sid, f"{sid} 第 {i} 行板书")
            check_at(row.get("at"), sid, f"{sid} 第 {i} 行板书的 at")
            check_at(row.get("until"), sid, f"{sid} 第 {i} 行板书的 until")
        for cue in sec.get("focus") or []:
            check_at(cue.get("at"), sid, f"{sid} 的指图 {cue.get('label') or ''}".strip())
        for note in sec.get("figureNotes") or []:
            if isinstance(note, dict):
                check_at(note.get("at"), sid, f"{sid} 的旁批")
        for tone in sec.get("tones") or []:
            check_at(tone.get("at"), sid, f"{sid} 的染色")
        for j, fig in enumerate(sec.get("figures") or [], 1):
            name = fig.get("id") or fig.get("type") or j
            for k, point in enumerate(fig.get("points") or [], 1):
                check_at(point.get("at"), sid, f"{sid} 图元 {name} 的第 {k} 个点")
            for obj in fig.get("objects") or []:
                label = obj.get("id") or obj.get("type") or "?"
                if obj.get("at") is not None and isinstance(obj["at"], dict):
                    check_at(obj["at"], sid, f"{sid} 图元 {label}")
                elif obj.get("sentence") is not None:
                    check(obj["sentence"], sid, f"{sid} 图元 {label}")
            for step in fig.get("slide") or []:
                if isinstance(step, dict):
                    check_at(step.get("at"), sid, f"{sid} 图元 {name} 的动画")
                    check_at(step.get("until"), sid, f"{sid} 图元 {name} 的动画 until")
    return out


def _sub_questions(sb: dict) -> list[str]:
    """题干里的分问编号，按出现顺序去重（（1）（2）或（i）（ii））。"""
    text = str((sb.get("problem") or {}).get("text") or "")
    out: list[str] = []
    for match in SUBQ_TAG.finditer(text):
        tag = match.group(1).lower()
        if tag not in out:
            out.append(tag)
    return out


def _mentions_question(text: str, tag: str) -> bool:
    """这段文字有没有点名"第几问"。编号或中文序数都算。"""
    body = str(text or "")
    if re.search(r"[（(]\s*" + re.escape(tag) + r"\s*[）)]", body, re.I):
        return True
    if tag.isdigit():
        cn = CN_NUM.get(int(tag), "")
        if cn and re.search(r"第\s*" + cn + r"\s*问", body):
            return True
    return re.search(r"第\s*" + re.escape(tag) + r"\s*问", body, re.I) is not None


def _multi_part_issues(sb: dict) -> tuple[list[str], bool]:
    """分问题目是否逐问讲：返回（没讲到的问, 顺序是否乱）。

    先看小节标题：标题写了「第（1）问」就以标题为准；标题没写才退回到
    句子 / 板书里找。否则小结里顺口提一句「（3）」会把顺序判乱。
    """
    tags = _sub_questions(sb)
    if len(tags) < 2:
        return [], False
    labels: list[str] = []
    bodies: list[str] = []
    for sec in sb.get("sections") or []:
        labels.append(str(sec.get("label") or ""))
        parts = [str(sec.get("label") or "")]
        parts += [f"{s.get('say') or ''} {s.get('show') or ''}" for s in sec.get("sentences") or []]
        parts += [str(row.get("text") or "") for row in sec.get("board") or []]
        bodies.append("\n".join(parts))
    first: dict[str, int] = {}
    for tag in tags:
        idx = next((i for i, label in enumerate(labels) if _mentions_question(label, tag)), None)
        if idx is None:
            idx = next((i for i, body in enumerate(bodies) if _mentions_question(body, tag)), None)
        if idx is not None:
            first[tag] = idx
    missing = [tag for tag in tags if tag not in first]
    order = [first[tag] for tag in tags if tag in first]
    disorder = any(b < a for a, b in zip(order, order[1:]))
    return missing, disorder


def _section_body(sec: dict) -> str:
    """一段的全部文字：标题 + 口播/字幕 + 板书。"""
    parts = [str(sec.get("label") or "")]
    parts += [f"{s.get('say') or ''} {s.get('show') or ''}" for s in sec.get("sentences") or []]
    parts += [str(row.get("text") or "") for row in sec.get("board") or []]
    return "\n".join(parts)


def _multi_part_loop_issues(sections: list[dict], tags: list[str]) -> list[str]:
    """分问是否"一问分析讲评完，再讲下一问"。

    用户实测的问题是多问放在同一段一起分析、最后统一讲评，学生注意力被分散。
    这里查三件事：同一段是否同时分析了两问、后一问是否抢在前一问收口之前开始、
    每一问是否都有 role=answer 的结论板书（讲评收口）。
    """
    # （2）（i）（ii）这种罗马数字是小题，按大问算会误判；有大问编号时只认数字
    digits = [tag for tag in tags if tag.isdigit()]
    if len(digits) >= 2:
        tags = digits
    if len(tags) < 2:
        return []
    out: list[str] = []

    # 1) 同一段里同时分析两问（读题段、小结 / 回顾段除外）
    for sec in sections:
        body = _section_body(sec)
        if any(word in body for word in RECAP_WORDS):
            continue
        rows = sec.get("board") or []
        if not any((row.get("role") or row.get("kind")) in WORK_KINDS for row in rows):
            continue  # 读题段引用两问、只写"① 读题"，不算混讲
        hits = [tag for tag in tags if _mentions_question(body, tag)]
        if len(hits) > 1:
            names = "）（".join(hits)
            out.append(
                f"{sec.get('id')} 同一段里把第（{names}）问放在一起讲；"
                "一问分析、讲评收口后再进下一问"
            )

    # 2) 归属只看小节标题：标题点名"第（1）问"才算这一问的段落。
    #    正文顺口提一句后面几问（"等下第三问要用的直线"）不算开始讲。
    owner: list[str | None] = []
    current: str | None = None
    for sec in sections:
        label = str(sec.get("label") or "")
        hit = next((tag for tag in tags if _mentions_question(label, tag)), None)
        if hit is not None:
            current = hit
        owner.append(current)

    closed: set[str] = set()
    for sec, tag in zip(sections, owner):
        if tag is None:
            continue
        rows = sec.get("board") or []
        if any((row.get("role") or row.get("kind")) in CLOSE_KINDS for row in rows):
            closed.add(tag)
        earlier = [t for t in tags[: tags.index(tag)] if t not in closed]
        if earlier:
            names = "）（".join(earlier)
            out.append(
                f"{sec.get('id')} 开始讲第（{tag}）问时，第（{names}）问还没有结论板书（role=answer）；"
                "先把上一问讲评收口"
            )
            closed.update(earlier)

    # 3) 每一问都要有自己的结论板书
    for tag in tags:
        group = [sec for sec, own in zip(sections, owner) if own == tag]
        if not group:
            continue  # 整问漏讲由 multi-part 报
        rows = [row for sec in group for row in sec.get("board") or []]
        if not any((row.get("role") or row.get("kind")) in CLOSE_KINDS for row in rows):
            out.append(f"第（{tag}）问没有结论板书（role=answer），讲完要单独收口")
    return out


def _segment_pairs(sb: dict) -> set[frozenset[str]]:
    """全课图形里定义过的线段（含辅助线），用来核对"说要连的线"到底画没画。"""
    pairs: set[frozenset[str]] = set()
    figures = list(sb.get("figures") or [])
    for sec in sb.get("sections") or []:
        figures.extend(sec.get("figures") or [])
    for fig in figures:
        for obj in fig.get("objects") or []:
            if not isinstance(obj, dict) or obj.get("type") not in ("segment", "line", "ray"):
                continue
            a, b = obj.get("a"), obj.get("b")
            if a and b:
                pairs.add(frozenset((str(a), str(b))))
        # 构造式图 / 多边形图把连线写在 segments 里
        for item in fig.get("segments") or []:
            if not isinstance(item, dict):
                continue
            a, b = item.get("from"), item.get("to")
            if a and b:
                pairs.add(frozenset((str(a), str(b))))
    return pairs


def _aux_issues(sb: dict) -> list[tuple[str, str]]:
    """辅助线要"说到就画出来"：返回 [(级别, 说明)]。

    用户实测出现过口播说"我们连一下"，图上却什么都没有。这里按口播 / 板书里点名的
    线（连接 AD、作 DE 垂直 AB、延长 AB 到 C）去核对图形里有没有对应线段；
    辅助线没挂句子会在本段开头就画出来，也一并提示。
    """
    out: list[tuple[str, str]] = []
    segments = _segment_pairs(sb)
    for sec in sb.get("sections") or []:
        sid = sec.get("id")
        objects = [
            obj
            for fig in sec.get("figures") or []
            for obj in fig.get("objects") or []
            if isinstance(obj, dict)
        ]
        for obj in objects:
            if not obj.get("aux"):
                continue
            anchored = obj.get("sentence") is not None or (
                isinstance(obj.get("at"), dict) and obj["at"].get("sentence") is not None
            )
            if not anchored:
                name = obj.get("id") or obj.get("type") or "?"
                out.append(
                    ("warn", f"{sid} 的辅助线 {name} 没挂句子，会在本段开头就出现；给它加 sentence")
                )
        said = " ".join(str(s.get("say") or "") for s in sec.get("sentences") or [])
        board = " ".join(str(row.get("text") or "") for row in sec.get("board") or [])
        body = said + " " + board
        missing: list[str] = []
        for a, b in SEG_CUE.findall(body) + PERP_CUE.findall(body):
            if frozenset((a, b)) not in segments and f"{a}{b}" not in missing:
                missing.append(f"{a}{b}")
        for a, b, c in EXTEND_CUE.findall(body):
            if (
                frozenset((b, c)) not in segments
                and frozenset((a, c)) not in segments
                and f"{b}{c}" not in missing
            ):
                missing.append(f"{b}{c}")
        if missing:
            names = "、".join(missing)
            out.append(
                (
                    "error",
                    f"{sid} 说要画 {names}，但全课图形里没有这条线段，图上不会出现；"
                    "把辅助线补进 figures.objects（aux:true）并挂到这句上",
                )
            )
    return out


def _gap_issues(sec: dict) -> list[tuple[str, str]]:
    """设问要"先问、再想、最后才讲答案"，返回 [(级别, 说明)]。"""
    gap = sec.get("gap")
    if not gap:
        return []
    sid = sec.get("id")
    out: list[tuple[str, str]] = []
    try:
        seconds = float(gap.get("seconds", 10))
    except (TypeError, ValueError):
        seconds = 10.0
    if seconds < 8:
        out.append(("warn", f"{sid} 的设问只留 {seconds:g} 秒，学生来不及想；建议 8–12 秒"))
    answer = re.sub(r"\s+", "", str(gap.get("answer") or ""))
    said = re.sub(
        r"\s+", "", "".join(str(s.get("say") or "") for s in sec.get("sentences") or [])
    )
    if len(answer) >= 2 and answer in said:
        out.append(
            (
                "error",
                f"{sid} 的设问答案「{gap.get('answer')}」在这段口播里已经说过了，"
                "设问就失去意义；把答案留到设问之后，下一段再讲为什么这样做",
            )
        )
    return out


def _chart_issues(sb: dict) -> list[str]:
    """统计图必须带数据：bars / pie 缺 data 时播放器整块画不出来。"""
    figures = list(sb.get("figures") or [])
    for sec in sb.get("sections") or []:
        figures.extend(sec.get("figures") or [])
    out: list[str] = []
    for fig in figures:
        if not isinstance(fig, dict):
            continue
        kind = fig.get("type")
        if kind not in ("bars", "pie"):
            continue
        name = fig.get("id") or ("条形图" if kind == "bars" else "扇形图")
        data = fig.get("data")
        if not isinstance(data, list) or len(data) < 2:
            out.append(f"{name} 没有可用的 data（至少两项「类别 + 数值」），成片里这张图会整块消失")
            continue
        for index, item in enumerate(data, 1):
            if not isinstance(item, dict):
                out.append(f"{name} 的第 {index} 项不是对象，要写 label 和 value")
                continue
            if not str(item.get("label") or "").strip():
                out.append(f"{name} 的第 {index} 项缺少类别名 label")
            try:
                value = float(item.get("value"))
            except (TypeError, ValueError):
                out.append(f"{name} 的第 {index} 项 value 不是数字")
            else:
                if kind == "pie" and value <= 0:
                    out.append(f"{name} 的第 {index} 项 value 必须大于 0（扇形按数值占比切分）")
    return out


def _views_issues(sb: dict) -> list[str]:
    """三视图必须给面板和方格：缺 panels / cells 时成片里整块空白。"""
    figures = list(sb.get("figures") or [])
    for sec in sb.get("sections") or []:
        figures.extend(sec.get("figures") or [])
    out: list[str] = []
    for fig in figures:
        if not isinstance(fig, dict) or fig.get("type") != "views":
            continue
        name = fig.get("id") or "三视图"
        panels = fig.get("panels")
        if not isinstance(panels, list) or not panels:
            out.append(f"{name} 没有 panels（主视图 / 左视图 / 俯视图）")
            continue
        for index, panel in enumerate(panels, 1):
            cells = panel.get("cells") if isinstance(panel, dict) else None
            if not isinstance(cells, list) or not cells:
                out.append(f"{name} 的第 {index} 个视图没有 cells（单位方格坐标）")
                continue
            if not str(panel.get("title") or "").strip():
                out.append(f"{name} 的第 {index} 个视图缺少标题 title")
            for cell in cells:
                if (
                    not isinstance(cell, list)
                    or len(cell) != 2
                    or not all(isinstance(v, (int, float)) for v in cell)
                ):
                    out.append(f"{name} 的第 {index} 个视图有格子坐标不是两个数字")
                    break
    return out


def _transform_issues(sb: dict) -> list[str]:
    """图形变换参数缺失时，像点会算错或整块不画。"""
    figures = list(sb.get("figures") or [])
    for sec in sb.get("sections") or []:
        figures.extend(sec.get("figures") or [])
    out: list[str] = []
    for fig in figures:
        if not isinstance(fig, dict) or fig.get("type") != "transform":
            continue
        name = fig.get("id") or "transform"
        vertices = fig.get("vertices")
        if not isinstance(vertices, list) or len(vertices) < 3:
            out.append(f"{name} 的 vertices 少于 3 个点，变换图形画不出来")
        op = fig.get("op") or "translate"
        if op == "rotate":
            center = fig.get("center")
            if not (isinstance(center, list) and len(center) >= 2):
                out.append(f"{name} 是旋转，但没有写 center（旋转中心）")
            if fig.get("angleDeg") is None:
                out.append(f"{name} 是旋转，但没有写 angleDeg（旋转角）")
        elif op == "translate":
            by = fig.get("by")
            if not (isinstance(by, list) and len(by) >= 2):
                out.append(f"{name} 是平移，但没有写 by（平移向量）")
        elif op == "reflect":
            axis = fig.get("axis")
            if not (isinstance(axis, list) and len(axis) >= 2):
                out.append(f"{name} 是轴对称，但没有写 axis（对称轴上的两个点）")
        else:
            out.append(f"{name} 的 op 只能是 translate / rotate / reflect")
    return out


def _compass_issues(sb: dict) -> list[str]:
    """尺规作图弧缺圆心或半径时，作图痕迹整块不画。"""
    figures = list(sb.get("figures") or [])
    for sec in sb.get("sections") or []:
        figures.extend(sec.get("figures") or [])
    out: list[str] = []
    for fig in figures:
        if not isinstance(fig, dict) or fig.get("type") != "compass":
            continue
        name = fig.get("id") or "compass"
        center = fig.get("center")
        if not (isinstance(center, list) and len(center) >= 2):
            out.append(f"{name} 缺少 center（圆心坐标）")
        try:
            radius = float(fig.get("r") if fig.get("r") is not None else fig.get("radius"))
        except (TypeError, ValueError):
            out.append(f"{name} 缺少 r（半径）或半径不是数字")
        else:
            if radius <= 0:
                out.append(f"{name} 的半径必须大于 0")
    return out


def _mark_issues(sb: dict) -> list[str]:
    """直角 / 等长记号必须引用已定义的点，否则成片里这个记号是空的。"""
    try:
        points = storyboard_points(sb)
    except Exception:
        return []
    figures = list(sb.get("figures") or [])
    for sec in sb.get("sections") or []:
        figures.extend(sec.get("figures") or [])
    out: list[str] = []
    for fig in figures:
        if not isinstance(fig, dict):
            continue
        marks = list(fig.get("objects") or [])
        if fig.get("type") in ("ticks", "rightAngle"):
            marks.append(fig)
        for obj in marks:
            if not isinstance(obj, dict):
                continue
            kind = obj.get("type")
            if kind == "rightAngle":
                refs = [obj.get("atPoint"), obj.get("from"), obj.get("to")]
                name = f"直角符号 ∠{obj.get('from') or '?'}{obj.get('atPoint') or '?'}{obj.get('to') or '?'}"
            elif kind == "ticks":
                refs = [obj.get("from"), obj.get("to")]
                name = f"等长记号 {obj.get('from') or '?'}{obj.get('to') or '?'}"
            else:
                continue
            missing = [str(r) for r in refs if r and str(r) not in points]
            if missing:
                out.append(
                    f"{name} 引用了图里没有的点 {'、'.join(missing)}；"
                    "要么把点先画出来（construction 里加 point），要么改掉这个记号"
                )
    return out


def _congruence_issues(sb: dict) -> list[str]:
    """全等 / 相似结论必须有对应的 congruent / similar 校验，别的 check 顶不上。"""
    checks = [c for c in sb.get("checks") or [] if isinstance(c, dict)]
    out: list[str] = []
    seen: set[str] = set()
    for sec in sb.get("sections") or []:
        for row in sec.get("board") or []:
            text = str(row.get("text") or "").strip()
            if not text or text in seen:
                continue
            # 70\sim80 是区间写法，不是相似符号；先把它换成 ~ 再判断
            probe = SIM_RANGE.sub("~", text)
            has_tri = any(mark in probe for mark in ("△", "\\triangle", "≌", "\\cong", "∽", "\\sim"))
            if not has_tri:
                continue
            ops = []
            if "≌" in text or "\\cong" in text or "全等" in text:
                ops.append("congruent")
            if "∽" in probe or "\\sim" in probe or "相似" in probe:
                ops.append("similar")
            if not ops:
                continue
            toks = tokens(text)
            ok = False
            for check in checks:
                if str(check.get("op") or "") not in ops:
                    continue
                ctoks = set(check_tokens(check))
                for side in ("left", "right"):
                    names = check.get(side)
                    if isinstance(names, (list, tuple)) and names:
                        ctoks.add("".join(str(n) for n in names))
                if toks and toks <= ctoks:
                    ok = True
                    break
            if not ok:
                seen.add(text)
                kind = "全等" if "congruent" in ops else "相似"
                out.append(
                    f"「{text}」是{kind}结论，但没有对应的 {ops[0]} 校验；"
                    f"补一条 checks（op={ops[0]}，left/right 各写三个顶点）"
                )
    return out


def _is_proof_lesson(sb: dict, skeleton_id: str | None) -> bool:
    if skeleton_id == "geo-proof":
        return True
    text = str((sb.get("problem") or {}).get("text") or "")
    return "证明" in text or "求证" in text


def _step_issues(sb: dict, skeleton_id: str | None) -> list[str]:
    """每一步结论都要接上依据（题设 / 校验 / 全等推出 / 传递 / 公式定理 / 恒等 / 定义 / 计算）。

    代数、几何同等对待：证明课和计算课都按这一条查。
    纯文字步骤（没有对象名也没有数字）机器验不了，不在这里要求；
    「在 △ABD 和 △ACD 中」这类铺设句也不算结论。
    """
    out: list[str] = []
    for item in license_chain(sb):
        if item["kind"] != "none" or item["role"] != "claim":
            continue
        text = item["text"]
        if "≌" in text or "∽" in text or "全等" in text or "相似" in text:
            continue  # 全等 / 相似由 congruence-check 专门管
        if "\\cong" in text or "\\sim" in text:
            continue  # LaTeX 写法同理
        if text.lstrip().startswith("在") and "中" in text and len(text) <= 80:
            continue
        out.append(
            f"「{text}」这一步接不上依据（题设 / 校验 / 全等推出 / 等式传递 / "
            "公式定理 / 恒等变形 / 定义 / 数值计算 都不成立）；"
            "补一条 checks，或在这一行标 \"unverified\": true（确定机器验不了再标）"
        )
    if len(out) > 4:
        return out[:4] + [f"……另有 {len(out) - 4} 步同样缺依据"]
    return out


def lint(sb: dict, skeleton_id: str | None = None) -> dict:
    """返回 {ok, skeleton, errors, warnings, metrics}；errors 表示不该构建。"""
    issues: list[dict] = []

    def err(rule: str, detail: str) -> None:
        issues.append({"level": "error", "rule": rule, "detail": detail})

    def warn(rule: str, detail: str) -> None:
        issues.append({"level": "warn", "rule": rule, "detail": detail})

    sections = sb.get("sections") or []
    sec_ids = [str(sec.get("id")) for sec in sections]
    sec_index = {sid: i for i, sid in enumerate(sec_ids)}
    fig_ids = _figure_ids(sb)
    problem = sb.get("problem") or {}
    marks = problem.get("marks") or []

    # --- 通用硬错误 -----------------------------------------------------------
    def check_refs(ids, where: str) -> None:
        for fid in ids or []:
            if str(fid) not in fig_ids:
                err("refs-exist", f"{where} 引用了不存在的图元 {fid}")

    for sec in sections:
        sid = sec.get("id")
        for cue in sec.get("focus") or []:
            check_refs(cue.get("figure"), f"{sid} focus")
        for tone in sec.get("tones") or []:
            check_refs(tone.get("figure"), f"{sid} tones")
            check_refs(tone.get("fill"), f"{sid} tones.fill")
        for row in sec.get("board") or []:
            check_refs(row.get("figure"), f"{sid} board")
    for mark in marks:
        check_refs(mark.get("figure"), "problem.marks")

    # --- 动画锚点：图只能跟着"讲图"的句子动 -------------------------------
    slide_figures = [(sec.get("id"), fig) for sec in sections for fig in sec.get("figures") or []]
    slide_figures += [(None, fig) for fig in sb.get("figures") or []]
    for _, fig in slide_figures:
        if "slide" not in fig:
            continue
        steps = fig.get("slide")
        name = fig.get("id") or fig.get("type") or "图元"
        if not steps:
            continue
        if isinstance(steps, dict):
            # 构建时允许把单段动画写成一个对象
            steps = [steps]
        elif not isinstance(steps, list):
            err("slide-shape", f"{name} 的 slide 必须是数组或单个对象")
            continue
        for index, step in enumerate(steps, 1):
            if not isinstance(step, dict):
                err("slide-shape", f"{name} 第 {index} 段动画不是对象")
                continue
            if step.get("until") is None:
                err("slide-until", f"{name} 第 {index} 段动画没有 until，会一直动到本图结束")
            say, why = _sentence_at(sections, step.get("at"))
            if say is None:
                err("slide-anchor", f"{name} 第 {index} 段动画{why}")
            elif not say.strip():
                err("slide-anchor", f"{name} 第 {index} 段动画的锚点句子为空")
            elif not FIGURE_CUE.search(say):
                err(
                    "slide-anchor",
                    f"{name} 第 {index} 段动画挂在「{say}」这句上，但这句在列式或推导，没讲图怎么动",
                )

    text = str(problem.get("text") or "")
    for mark in marks:
        body = str(mark.get("text") or "")
        if body and body not in text:
            err("marks-match-text", f"题干标注「{body}」在 problem.text 里找不到")

    for sec in sections:
        gap = sec.get("gap")
        if not gap:
            continue
        label = str(gap.get("label") or "").strip()
        if not label.endswith(("？", "?")):
            warn("gap-question", f"{sec.get('id')} 的设问不是问句：{label}")
        if not str(gap.get("hint") or "").strip():
            warn("gap-hint", f"{sec.get('id')} 的设问没有提示，学生卡住就断了")
        for level, detail in _gap_issues(sec):
            (err if level == "error" else warn)(
                "gap-answer-first" if level == "error" else "gap-short", detail
            )

    quiz = sb.get("quiz") or []
    kinds = [q.get("kind") for q in quiz]
    operators = {op["id"]: op for op in OPERATORS}
    for index, q in enumerate(quiz, 1):
        if not str(q.get("stem") or "").strip() or not str(q.get("answer") or "").strip():
            err("quiz-shape", "小测题缺少 stem 或 answer")
        if q.get("kind") not in QUIZ_KINDS:
            err("quiz-kind", f"未知的小测类型：{q.get('kind')}")
        replay = q.get("replay")
        if replay and str(replay) not in sec_index:
            err("quiz-replay", f"小测回看指向不存在的段落 {replay}")
        op = q.get("operator")
        if op:
            if op not in operators:
                err("quiz-operator", f"未知的变式算子：{op}")
            elif q.get("kind") not in operators[op]["kinds"]:
                err("quiz-operator", f"算子「{operators[op]['label']}」不能用于 {q.get('kind')} 题")
        card_id = q.get("card")
        if card_id:
            try:
                card = load_card(str(card_id))
            except KeyError as exc:
                err("quiz-card", str(exc))
            else:
                if q.get("operator") == "inverse":
                    ok, detail = verify_inverse(card)
                    if not ok:
                        err("quiz-inverse", f"第 {index} 题的逆问没有通过几何验证：{detail}")
                elif card.get("answer_expr") or card.get("answer_roots"):
                    ok, detail = verify_answer(card, q.get("params") or {}, str(q.get("answer") or ""))
                    if not ok:
                        warn("quiz-answer", f"第 {index} 题答案与题卡重算不一致：{detail}")
    for detail in quiz_issues(str(problem.get("text") or ""), quiz):
        warn("quiz-variant", detail)

    # --- 公式定界符：裸 LaTeX 在成片里会原样显示（\( 定界符之外的 \Delta 等）----
    for where, body in _latex_sources(sb):
        rest = INLINE_MATH.sub("", str(body or ""))
        hit = LATEX_CMD.search(rest)
        if hit:
            err(
                "latex-delimiters",
                f"{where}里的 {hit.group(0)} 没有用 \\( \\) 包起来，成片会显示原始 LaTeX",
            )

    # --- 图里多出来的点：题干没点名、也没给坐标，板书里也不提 ---------------
    for label in _points_out_of_scope(sb):
        warn("point-scope", f"图里画了 {label}，题干和板书都没提到它，确认这一讲需不需要这个点")

    # --- 统计图必须有数据：bars / pie 缺 data 时成片里整块消失 ----------------
    for detail in _chart_issues(sb):
        err("chart-data", detail)

    # --- 三视图必须给面板与方格，否则成片里整块空白 ---------------------------
    for detail in _views_issues(sb):
        err("views-data", detail)

    # --- 图形变换参数必须齐全：缺 center / angleDeg / by / axis 会算错像点 ----
    for detail in _transform_issues(sb):
        err("transform-data", detail)

    # --- 尺规作图弧必须有圆心和正半径 ---------------------------------------
    for detail in _compass_issues(sb):
        err("compass-data", detail)

    # --- 句子锚点越界：写超了时间轴会落错位置（以前直接让整节课编译失败）------
    for detail in _anchor_issues(sb):
        err("anchor-range", detail)

    # --- 分问题目要逐问讲：跳问 / 倒序都要求模型改一次（改不掉只提示，不拦构建）---
    missing, disorder = _multi_part_issues(sb)
    if missing:
        names = "、".join(f"（{tag}）" for tag in missing)
        err(
            "multi-part",
            f"题干是分问题目，讲解里没点到{names}；要跳过就在第一段说明，并把这一问的结论先写一行板书",
        )
    if disorder:
        err("multi-part", "讲解顺序和题干的分问顺序不一致（后一问先讲了），按（1）（2）（3）的顺序重排")

    # --- 分问闭环：一问分析讲评完，再讲下一问 -------------------------------
    for detail in _multi_part_loop_issues(sections, _sub_questions(sb)):
        err("multi-part-loop", detail)

    # --- 辅助线：口播说要连 / 作垂线 / 延长，图上必须有对应的 aux 图元 ------
    for level, detail in _aux_issues(sb):
        (err if level == "error" else warn)(
            "aux-missing" if level == "error" else "aux-anchor", detail
        )

    # --- 图形记号：直角 / 等长记号不能引用不存在的点 ---------------------------
    for detail in _mark_issues(sb):
        err("mark-refs", detail)

    # --- 全等 / 相似结论必须有对应的几何判定 -----------------------------------
    for detail in _congruence_issues(sb):
        err("congruence-check", detail)

    # --- 全等 / 相似的顶点顺序：△ABC≌△DEF 的对应顶点角必须相等 ----------------
    for detail in correspondence_issues(sb):
        err("correspond-check", detail)

    # --- 全等 / 相似的判定条件：写了 SSS 就要真有三对边，且前提交代过 -------------
    for detail in criterion_issues(sb):
        err("criterion-check", detail)

    # --- 证明题：每一步中间结论都要有依据 ---------------------------------------
    for detail in _step_issues(sb, skeleton_id):
        err("step-check", detail)

    # --- 证明义务：每一行 role=answer 的结论都要有 check 支持 -------------------
    # 这里只做提示，不拦构建：先让训练/生成阶段看见缺口，等题库覆盖率达到 100%
    # 再升级成 error（见 docs 里的 P0 计划）。
    proof_rows = link_claims(sb)["rows"]
    bad_refs = [row for row in proof_rows if row["missing_check_ids"]]
    for row in bad_refs:
        err(
            "proof-verify",
            f"{row['section']} 的结论引用了不存在的校验 {row['missing_check_ids']}",
        )
    unverified = [
        row for row in proof_rows
        if not row["verified"] and not row["row"].get("unverified")
    ]
    for row in unverified[:4]:
        body = row["text"] if len(row["text"]) <= 42 else row["text"][:42] + "…"
        warn(
            "proof-obligation",
            f"{row['section']} 的结论「{body}」没有对应校验；无法机器验证时请在板书行写 unverified: true",
        )
    if len(unverified) > 4:
        warn("proof-obligation", f"还有 {len(unverified) - 4} 条结论没有对应校验")

    if sections:
        all_rows = [row for sec in sections for row in (sec.get("board") or [])]
        if not any((row.get("role") or row.get("kind")) == "answer" for row in all_rows):
            warn("board-answer", "全课没有 role=answer 的板书行，结论没落地")

    stats = metrics(sb)
    skeleton_id = skeleton_id or sb.get("skeleton")
    skeleton: dict | None = None

    # --- 骨架：数量下限 -------------------------------------------------------
    if skeleton_id:
        try:
            skeleton = load_skeleton(skeleton_id)
        except KeyError as exc:
            err("skeleton-exists", str(exc))
        else:
            for key, spec in (skeleton.get("requires") or {}).items():
                if key == "quizKinds":
                    missing = [kind for kind in spec if kind not in kinds]
                    if missing:
                        err("quiz-kinds", "小测缺少类型：" + "、".join(missing))
                    continue
                if not isinstance(spec, dict):
                    continue
                value = stats.get(key, 0)
                label = METRIC_LABELS.get(key, key)
                if "min" in spec and value < spec["min"]:
                    warn(f"min-{key}", f"{label}只有 {value}，骨架要求 ≥ {spec['min']}")
                if "max" in spec and value > spec["max"]:
                    warn(f"max-{key}", f"{label}有 {value}，骨架要求 ≤ {spec['max']}")

            order = skeleton.get("order") or []
            if "marks-before-focus" in order:
                mark_keys = [k for k in (_anchor_key(m.get("at"), sec_index) for m in marks) if k]
                if mark_keys:
                    for sec in sections:
                        for cue in sec.get("focus") or []:
                            key = _anchor_key(cue.get("at"), sec_index)
                            if key and not any(mk <= key for mk in mark_keys):
                                warn(
                                    "marks-before-focus",
                                    f"{sec.get('id')} 指图早于任何题干画记，先划线再看图",
                                )
            if "focus-before-ticks" in order:
                focus_keys = [
                    k
                    for k in (
                        _anchor_key(cue.get("at"), sec_index)
                        for sec in sections
                        for cue in sec.get("focus") or []
                    )
                    if k
                ]
                if focus_keys:
                    for sec in sections:
                        for fig in sec.get("figures") or []:
                            for obj in fig.get("objects") or []:
                                if obj.get("type") not in MARK_KINDS or obj.get("sentence") is None:
                                    continue
                                key = (
                                    sec_index[str(sec.get("id"))],
                                    int(obj["sentence"]),
                                    float(obj.get("frac", 0.0)),
                                )
                                if not any(fk <= key for fk in focus_keys):
                                    warn(
                                        "focus-before-ticks",
                                        f"{sec.get('id')} 的记号 {obj.get('id')} 出现前没有指图",
                                    )

    errors = [i for i in issues if i["level"] == "error"]
    warnings = [i for i in issues if i["level"] == "warn"]
    return {
        "ok": not errors,
        "skeleton": skeleton_id,
        "label": (skeleton or {}).get("label", ""),
        "errors": errors,
        "warnings": warnings,
        "metrics": stats,
    }


def _sentence_at(sections: list[dict], anchor) -> tuple[str | None, str]:
    """按 {section, sentence} 取到那句口语；取不到时返回 (None, 原因)。"""
    if not isinstance(anchor, dict):
        return None, "缺少 at 锚点"
    sec = next((item for item in sections if str(item.get("id")) == str(anchor.get("section"))), None)
    if not sec:
        return None, f"锚点段落 {anchor.get('section')} 不存在"
    sentences = sec.get("sentences") or []
    try:
        index = int(anchor.get("sentence", 0))
    except (TypeError, ValueError):
        return None, "锚点句子编号不是整数"
    if not 1 <= index <= len(sentences):
        return None, f"锚点句子 {index} 超出段落范围（1..{len(sentences)}）"
    return str(sentences[index - 1].get("say") or ""), ""


def _anchor_key(anchor, sec_index: dict[str, int]):
    """把 {section, sentence, frac} 变成可比较的三元组；绝对秒数无法比较，返回 None。"""
    if isinstance(anchor, dict) and str(anchor.get("section")) in sec_index:
        return (
            sec_index[str(anchor["section"])],
            int(anchor.get("sentence", 0)),
            float(anchor.get("frac", 0.0)),
        )
    return None


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--lesson", help="lesson id, e.g. p0-geo")
    parser.add_argument("--list", action="store_true", help="列出所有骨架")
    args = parser.parse_args()

    if args.list:
        for item in list_skeletons():
            print(f"{item['id']:<14} {item['label']} — {item['summary']}")
        return 0

    if not args.lesson:
        parser.print_help()
        return 1

    root = Path(__file__).resolve().parent.parent
    path = root / "lessons" / args.lesson / "g3" / "storyboard.json"
    if not path.exists():
        print(f"storyboard not found: {path}")
        return 1
    sb = json.loads(path.read_text(encoding="utf-8"))
    result = lint(sb)
    head = f"骨架：{result['label'] or '（未声明）'} ({result['skeleton'] or '-'})"
    print(head)
    for issue in result["errors"]:
        print(f"  [FAIL] {issue['rule']}: {issue['detail']}")
    for issue in result["warnings"]:
        print(f"  [warn] {issue['rule']}: {issue['detail']}")
    print("metrics:", json.dumps(result["metrics"], ensure_ascii=False))
    return 0 if result["ok"] else 2


if __name__ == "__main__":
    raise SystemExit(main())
