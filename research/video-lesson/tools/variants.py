#!/usr/bin/env python3
"""变式算子：把"同构 / 变式 / 拓展"从手写变成可生成、可检查。

生成侧：给模型明确算子（换数 / 换形 / 换条件 / 换结论 / 加辅助线 / 推广），
而不是笼统地说"来几道变式"。
检查侧：用确定性的字面信号兜住最常见的三种偷懒——
三道题互相重复、同构题没换数、拓展题其实没加东西。
"""
from __future__ import annotations

import re
from difflib import SequenceMatcher

OPERATORS: list[dict] = [
    {
        "id": "number",
        "label": "换数",
        "desc": "结构不动，只把已知数据换成新数值，答案随之改变",
        "kinds": ["same"],
    },
    {
        "id": "shape",
        "label": "换形",
        "desc": "图形的位置或形状变了（如顶点左右移动），关系仍然成立",
        "kinds": ["same", "variant"],
    },
    {
        "id": "inverse",
        "label": "逆问",
        "desc": "条件与结论互换，反着问一遍",
        "kinds": ["variant"],
    },
    {
        "id": "weaken",
        "label": "弱化/强化",
        "desc": "去掉一个条件看结论是否还成立，或增加一条线、一个条件再问",
        "kinds": ["variant", "extend"],
    },
    {
        "id": "generalize",
        "label": "一般化/特殊化",
        "desc": "从特例到一般（等腰 → 一般三角形），或从一般退回特例",
        "kinds": ["extend"],
    },
    {
        "id": "representation",
        "label": "换表征",
        "desc": "文字、图、表、解析式之间换一种说法，条件不变",
        "kinds": ["extend"],
    },
]

GOAL_SPLIT = re.compile(r"(求证|证明|求)(?!证)")
LATEX_CMD = re.compile(r"\\[a-zA-Z]+")
UPPER = re.compile(r"(?<![A-Za-z])[A-Z](?![A-Za-z])")
NUM = re.compile(r"\d+(?:\.\d+)?")
# 函数题的拓展通常换的是"关系"（多一条直线 / 换解析式）或加一个限制条件，而不是新点新线的大写点名
FUNC_HINT = re.compile(r"函数|抛物线|双曲线|图象")
RELATION = re.compile(r"y=[^，。；、\s()（）]+")
COND_MARK = re.compile(r"且|并且|同时|都|均|至少|至多|只有|恰好|恰有|恒|任意|不存在|相切")



def operator_hint(kind: str, seed: int = 0) -> str:
    """生成侧：给这一道题指定一个算子，避免三道题一个套路。"""
    pool = [op for op in OPERATORS if kind in op["kinds"]]
    if not pool:
        return ""
    op = pool[seed % len(pool)]
    return f"{op['label']}：{op['desc']}"


def normalize(text: str) -> str:
    """去掉 LaTeX 命令与空白，只留可比较的字面骨架。"""
    text = LATEX_CMD.sub("", str(text or ""))
    return re.sub(r"[\s${}\\]", "", text)


def similarity(a: str, b: str) -> float:
    return SequenceMatcher(None, normalize(a), normalize(b)).ratio()


def split_goal(text: str) -> tuple[str, str]:
    """拆成（条件段, 目标段）；没有"求证/求"时目标段为空。"""
    matches = list(GOAL_SPLIT.finditer(str(text or "")))
    if not matches:
        return str(text or ""), ""
    last = matches[-1]
    return str(text or "")[: last.start()], str(text or "")[last.start() :]


def clauses(text: str) -> list[str]:
    """按句号/分号切成分句；多问题母题里，同构题常常只对应其中一问。"""
    return [part for part in re.split(r"[。；;]", str(text or "")) if part.strip()]


def _letters(text: str) -> set[str]:
    return set(UPPER.findall(LATEX_CMD.sub("", str(text or ""))))


def _numbers(text: str) -> set[str]:
    return set(NUM.findall(str(text or "")))


def _relations(text: str) -> set[str]:
    return set(RELATION.findall(normalize(text)))


def quiz_issues(base_text: str, quiz: list[dict]) -> list[str]:
    """对当堂小测做确定性的"变式质量"检查，返回提示语。"""
    issues: list[str] = []
    items = [q for q in quiz or [] if str(q.get("stem") or "").strip()]
    if not items:
        return issues

    kinds = [q.get("kind") for q in items]
    for kind in ("same", "variant", "extend"):
        if kinds.count(kind) > 1:
            issues.append(f"小测里 {kind} 出现 {kinds.count(kind)} 次，每种只应一道")

    base_letters = _letters(base_text)
    base_nums = _numbers(base_text)
    base_cond, base_goal = split_goal(base_text)

    for index, item in enumerate(items, 1):
        kind = item.get("kind")
        stem = str(item.get("stem") or "")
        cond, goal = split_goal(stem)

        if kind == "same":
            if not _numbers(stem) - base_nums and not (goal and goal != base_goal):
                issues.append(f"第 {index} 题是同构题，但既没换数也没换所求，看起来就是原题")
            elif not FUNC_HINT.search(base_text) and max(
                similarity(cond, ref) for ref in [base_cond, *clauses(base_text)]
            ) < 0.5:
                # 函数题换数常把一般式写成交点式，字面结构差异大，不能据此判"不像同构"
                issues.append(f"第 {index} 题是同构题，条件结构变化太大，不像同构")

        elif kind == "variant":
            if goal and goal == base_goal:
                issues.append(f"第 {index} 题是变式题，但结论和母题一样，等于没换")

        elif kind == "extend":
            new_letters = _letters(stem) - base_letters
            if FUNC_HINT.search(base_text):
                # 函数题看"有没有多一条关系或多一个限制条件"；长度短不代表没拓展
                new_marks = set(COND_MARK.findall(stem)) - set(COND_MARK.findall(base_text))
                if not new_letters and not (_relations(stem) - _relations(base_text)) and not new_marks:
                    issues.append(f"第 {index} 题是拓展题，但没有引入新的点、线或关系，原文里已经都有")
            elif base_letters:
                # 几何题的拓展看"有没有新点/新线"；代数题没有字母点，交给别的手段
                if not new_letters:
                    issues.append(f"第 {index} 题是拓展题，但没有引入新的点或线，原文里已经都有")
                if len(normalize(stem)) <= len(normalize(base_text)) * 0.9:
                    issues.append(f"第 {index} 题是拓展题，但比母题还短，拓展不出新东西")

    for i in range(len(items)):
        for j in range(i + 1, len(items)):
            if similarity(items[i]["stem"], items[j]["stem"]) > 0.95:
                issues.append(f"第 {i + 1} 题和第 {j + 1} 题几乎一模一样")
    return issues


BASE = "如图，在 \\(\\triangle ABC\\) 中，\\(AB=AC\\)，\\(D\\) 是 \\(BC\\) 的中点。求证：\\(AD\\perp BC\\)。"

FUNC_BASE = "已知二次函数 \\(y=x^2-2x-3\\)。求图象与 \\(x\\) 轴的交点。"

# 已知的偷懒写法，必须被抓住（True）；函数题里加了新关系不该误报（False）
SELFTEST_BAD = [
    ("同构抄原题", BASE, [{"kind": "same", "stem": BASE}], True),
    (
        "拓展没加东西",
        BASE,
        [
            {
                "kind": "extend",
                "stem": "在 \\(\\triangle ABC\\) 中，\\(AB=AC\\)，\\(D\\) 是 \\(BC\\) 的中点，请说明 \\(AD\\) 垂直于 \\(BC\\)，并说明理由。",
            }
        ],
        True,
    ),
    (
        "变式没换结论",
        BASE,
        [
            {
                "kind": "variant",
                "stem": "在 \\(\\triangle ABC\\) 中，\\(AB=AC\\)，\\(D\\) 是 \\(BC\\) 的中点。求证：\\(AD\\perp BC\\)。",
            }
        ],
        True,
    ),
    (
        "函数换数写成交点式（不应误报）",
        FUNC_BASE,
        [{"kind": "same", "stem": "求抛物线 \\(y=(x-2)(x-5)\\) 与 \\(x\\) 轴交点坐标。"}],
        False,
    ),
    (
        "函数拓展只重复原题",
        FUNC_BASE,
        [{"kind": "extend", "stem": "求这条抛物线与 \\(x\\) 轴的交点坐标。"}],
        True,
    ),
    (
        "函数拓展加了斜线（不应误报）",
        FUNC_BASE,
        [
            {
                "kind": "extend",
                "stem": "若直线 \\(y=x+b\\) 与抛物线 \\(y=x^2-2x-3\\) 有两个交点，求 \\(b\\) 的取值范围。",
            }
        ],
        False,
    ),
    (
        "函数拓展加了限制条件（不应误报）",
        FUNC_BASE,
        [
            {
                "kind": "extend",
                "stem": "若直线 \\(y=m\\) 与抛物线 \\(y=x^2-2x-3\\) 有两个交点，且两个交点都在 \\(x\\) 轴下方，求 \\(m\\) 的取值范围。",
            }
        ],
        False,
    ),
    (
        "函数拓展退到特例（不应误报）",
        "已知二次函数 \\(y=x^2-2x-3\\)。若直线 \\(y=m\\) 与图象有两个交点，求 \\(m\\) 的取值范围。",
        [{"kind": "extend", "stem": "若直线 \\(y=m\\) 与抛物线 \\(y=x^2-2x-3\\) 只有一个交点，求 \\(m\\)。"}],
        False,
    ),
]


def selftest() -> dict:
    rows = []
    for name, base, quiz, expect_flag in SELFTEST_BAD:
        issues = quiz_issues(base, quiz)
        rows.append({"case": name, "issues": issues, "expect": expect_flag, "pass": bool(issues) == expect_flag})
    return {
        "cases": len(rows),
        "caught": sum(1 for row in rows if row["issues"]),
        "passed": sum(1 for row in rows if row["pass"]),
        "results": rows,
    }


if __name__ == "__main__":
    import json as _json

    for op in OPERATORS:
        print(f"  {op['id']:<10} {op['label']:<6} {op['desc']}  → {', '.join(op['kinds'])}")
    print(_json.dumps(selftest(), ensure_ascii=False, indent=2))
