#!/usr/bin/env python3
"""结论与校验的配对：让"板书里的每一句结论"都能找到支持它的 check。

这是审计工具、lint 和引擎共用的一层确定性逻辑，不调用模型：

  - 数值结论：答案里的数字 / 分数，能在 check 的 expect 或 label 里找到；
  - 证明结论：答案里的两个以上对象名（DE、BC、∠B 的 B），能在同一条 check 的
    a / b / c / d / point(s) / label 里找到；
  - 作者已经显式写了 `verify: [check-id]` 的，直接采信，但仍会检查 id 是否存在。

用法：
    from proof_links import apply_links, link_claims
    apply_links(storyboard)        # 给 checks 补 id，并给能配上的 answer 行补 verify
    report = link_claims(storyboard)
"""
from __future__ import annotations

import math
import re

NUMBER = re.compile(r"-?\d+(?:\.\d+)?")
# 分数写成 \frac{5}{2} / \frac52 / 5/2 时补一个商，避免"答案 2.5、校验 2.5"对不上
FRACTION = re.compile(
    r"\\[dt]?frac\s*\{?\s*(-?\d+(?:\.\d+)?)\s*\}?\s*\{?\s*(-?\d+(?:\.\d+)?)\s*\}?"
    r"|(-?\d+(?:\.\d+)?)\s*/\s*(\d+(?:\.\d+)?)"
)
SQRT = re.compile(
    r"(-?\d+(?:\.\d+)?)\s*(?:\\sqrt|√)\s*\{?\s*(\d+(?:\.\d+)?)\s*\}?"
    r"|(?:\\sqrt|√)\s*\{?\s*(\d+(?:\.\d+)?)\s*\}?"
)
# 下标 r_1、O_2 和指数 x^2 里的数字不是答案，先去掉再找数
SUBSCRIPT = re.compile(r"_\s*\{?\s*\d+\s*\}?")
EXPONENT = re.compile(r"\^\s*\{?\s*(?:[-+]?\d+|\\circ)\s*\}?")
# 题号（1）（2）不是答案数字，也要去掉
QUESTION_TAG = re.compile(r"[（(]\s*(?:\d+|[ivx]+)\s*[）)]")
# 几何结论靠对象名匹配：DE=DF、AD⊥BC、∠B=∠C
IDENT = re.compile(r"[A-Z][A-Z0-9′']*")


def _expr_value(text) -> float | None:
    """把一个纯数值表达式（可含 √、\\frac、×、°）算成一个数；算不出返回 None。"""
    body = str(text or "").strip()
    body = re.sub(r"\$|\\\(|\\\)", "", body)
    body = body.replace("\\left", "").replace("\\right", "")
    body = re.sub(
        r"\\[dt]?frac\s*\{?\s*(-?\d+(?:\.\d+)?)\s*\}?\s*\{?\s*(-?\d+(?:\.\d+)?)\s*\}?",
        r"((\1)/(\2))",
        body,
    )
    body = re.sub(r"\\sqrt\s*\{([^{}]*)\}", r"sqrt(\1)", body)
    body = re.sub(r"\\sqrt\s*\{?\s*(\d+(?:\.\d+)?)\s*\}?", r"sqrt(\1)", body)
    body = re.sub(r"√\s*\{?\s*(\d+(?:\.\d+)?)\s*\}?", r"sqrt(\1)", body)
    body = (
        body.replace("\\pi", "pi").replace("π", "pi")
        .replace("\\times", "*").replace("×", "*")
        .replace("\\cdot", "*").replace("·", "*")
        .replace("^", "**").replace("\\circ", "").replace("°", "")
    )
    if not body or re.search(r"[^\d\s\.\+\-\*/\(\)a-zA-Z_,]", body):
        return None
    try:
        import sympy as sp

        value = float(sp.sympify(body).evalf())
        if abs(value) > 1e9:
            return None
        return round(value, 6)
    except Exception:
        return None


def numeric_targets(text) -> set[float]:
    """一行结论真正要验的数：等号右边能算出结果的取结果，算不出的保留原数字。

    这样 "S=1/2×6×8=24" 只要求验 24；而 "a=1，y=x^2-2x-3" 仍会要求验 -2、-3、1，
    不会因为其中一个等号能算就漏掉整条抛物线。
    """
    body = str(text or "")
    if "=" in body or "＝" in body:
        body = QUESTION_TAG.sub("", body)
        values: set[float] = set()
        leftovers: set[float] = set()
        for part in re.split(r"[=＝]", body)[1:]:
            value = _expr_value(part)
            if value is not None:
                values.add(value)
            else:
                leftovers |= numbers(part)
        if values:
            return values | leftovers
    return numbers(QUESTION_TAG.sub("", body))


def numbers(text) -> set[float]:
    """文本里的数字（含分数、根式），按 1e-6 归一。"""
    out: set[float] = set()
    body = str(text or "")
    body = SUBSCRIPT.sub("", body)
    body = EXPONENT.sub("", body)
    complex_spans: list[tuple[int, int]] = []
    for match in FRACTION.finditer(body):
        complex_spans.append(match.span())
        try:
            if match.group(1) is not None:
                value = float(match.group(1)) / float(match.group(2))
            else:
                value = float(match.group(3)) / float(match.group(4))
            out.add(round(value, 6))
        except (TypeError, ValueError, ZeroDivisionError):
            continue
    for match in SQRT.finditer(body):
        complex_spans.append(match.span())
        try:
            if match.group(1) is not None:
                value = float(match.group(1)) * math.sqrt(float(match.group(2)))
            else:
                value = math.sqrt(float(match.group(3)))
            out.add(round(value, 6))
        except (TypeError, ValueError):
            continue
    for match in NUMBER.finditer(body):
        if any(start <= match.start() and match.end() <= end for start, end in complex_spans):
            continue
        try:
            out.add(round(float(match.group(0)), 6))
        except ValueError:
            continue
    return out


def tokens(text) -> set[str]:
    """对象名：DE、AB、∠B 里的 B、A′ 等。"""
    return set(IDENT.findall(str(text or "")))


def check_numbers(check: dict) -> set[float]:
    """一条校验能证明哪些数字：expect（能算的先算成数值）与 label。

    故意不把 expr 算进来：算式里全是中间数，会把"答案 8"这种真正要验的数字淹没。
    """
    out = numbers(check.get("label"))
    expect = check.get("expect")
    out |= numbers(expect)
    value = _expr_value(expect)
    if value is not None:
        out.add(value)
    return out


def check_tokens(check: dict) -> set[str]:
    """一条校验涉及哪些几何对象：a / b / c / d / point(s) / label。

    板书里写的是 "AB"、"PA" 这种整段名，而校验参数是 a="A"、b="B"；
    这里把端点拼成 AB 一起登记，结论才能和校验配上（不用模型再写一遍 label）。
    """
    parts: list[str] = [str(check.get("label") or "")]
    for key in ("a", "b", "c", "d", "point", "points", "from", "to", "at",
                "figure", "objects", "center", "through", "left", "right"):
        value = check.get(key)
        if isinstance(value, (list, tuple)):
            parts.extend(str(item) for item in value)
        elif value:
            parts.append(str(value))
    for keys in (("a", "b"), ("c", "d"), ("point", "center"), ("center", "through")):
        values = [check.get(k) for k in keys]
        if all(isinstance(v, str) and v for v in values):
            parts.append("".join(values))
    for side in ("left", "right"):
        value = check.get(side)
        if isinstance(value, (list, tuple)) and value:
            parts.append("".join(str(v) for v in value))
    return tokens(" ".join(parts))


def answer_rows(sb: dict, roles: tuple[str, ...] = ("answer",)) -> list[dict]:
    """板书里 role=answer 的行（kind=answer 也算），这些是必须能验的结论。

    传 roles=("claim",) 可以取中间结论行，用来做"每一步都要有依据"的检查。
    """
    rows: list[dict] = []
    for sec in sb.get("sections") or []:
        for row in sec.get("board") or []:
            role = str(row.get("role") or "")
            kind = str(row.get("kind") or "")
            if role not in roles and kind not in roles:
                continue
            text = str(row.get("text") or "").strip()
            if not text:
                continue
            rows.append({"section": str(sec.get("id") or ""), "row": row, "text": text})
    return rows


def ensure_ids(sb: dict) -> None:
    """给每条 check 一个稳定 id；重复的 id 自动加后缀。"""
    used: set[str] = set()
    for index, check in enumerate(sb.get("checks") or [], 1):
        if not isinstance(check, dict):
            continue
        base = str(check.get("id") or f"chk{index}")
        candidate = base
        suffix = 2
        while candidate in used:
            candidate = f"{base}-{suffix}"
            suffix += 1
        check["id"] = candidate
        used.add(candidate)


def link_claims(sb: dict, roles: tuple[str, ...] = ("answer",)) -> dict:
    """把每条结论和 checks 配对，返回可直接给 lint / 审计 / 引擎用的结果。"""
    ensure_ids(sb)
    checks = [c for c in (sb.get("checks") or []) if isinstance(c, dict)]
    by_id = {str(c.get("id")): c for c in checks}
    check_numbers_all = [check_numbers(c) for c in checks]
    check_tokens_all = [check_tokens(c) for c in checks]

    rows: list[dict] = []
    for item in answer_rows(sb, roles):
        row = item["row"]
        nums = numeric_targets(item["text"])
        toks = tokens(item["text"])
        acknowledged = row.get("unverified") is True

        explicit = row.get("verify")
        if isinstance(explicit, str):
            explicit = [explicit]
        if isinstance(explicit, list) and explicit:
            ids = [str(v) for v in explicit]
            missing = [v for v in ids if v not in by_id]
            rows.append(
                {
                    **item,
                    "kind": "numeric" if nums else "proof",
                    "numbers": sorted(nums),
                    "tokens": sorted(toks),
                    "check_ids": [v for v in ids if v in by_id],
                    "missing_check_ids": missing,
                    "verified": not missing,
                    "fully_verified": not missing,
                    "explicit": True,
                    "acknowledged": acknowledged,
                    "unmatched_numbers": [],
                }
            )
            continue

        covered_numbers: set[float] = set()
        covered_tokens: set[str] = set()
        matched: list[str] = []
        for index, values in enumerate(check_numbers_all):
            num_hit = nums & values
            token_hit = toks & check_tokens_all[index]
            if not num_hit and not token_hit:
                continue
            matched.append(str(checks[index].get("id")))
            covered_numbers |= num_hit
            covered_tokens |= token_hit
        verified = bool(covered_numbers) or (len(toks) >= 2 and len(covered_tokens) >= 2)
        fully_verified = (
            # 严格模式：答案里的每个数字都要被 check 覆盖（坐标点两个分量都要有）
            (bool(nums) and not (nums - covered_numbers))
            # 证明结论：至少两个对象名，而且要全部能在 checks 里找到
            or (not nums and len(toks) >= 2 and toks <= covered_tokens)
        )
        rows.append(
            {
                **item,
                "kind": "numeric" if nums else "proof",
                "numbers": sorted(nums),
                "tokens": sorted(toks),
                "check_ids": matched if verified else [],
                "missing_check_ids": [],
                "verified": verified,
                "fully_verified": fully_verified,
                "explicit": False,
                "acknowledged": acknowledged,
                "unmatched_numbers": sorted(nums - covered_numbers),
            }
        )

    return {
        "rows": rows,
        "numeric_answers": sum(1 for r in rows if r["kind"] == "numeric"),
        "numeric_verified": sum(1 for r in rows if r["kind"] == "numeric" and r["verified"]),
        "proof_answers": sum(1 for r in rows if r["kind"] == "proof"),
        "proof_verified": sum(1 for r in rows if r["kind"] == "proof" and r["verified"]),
        "unverified": [r for r in rows if not r["verified"]],
    }


def apply_links(sb: dict) -> dict:
    """给能配上的结论行补 `verify`（只写 id，不改文案），返回配对统计。

    最终答案（answer）之外，证明题的中间结论（claim）也一并挂上，这样
    "每一步都有依据"能在板书里直接看出来。
    """
    report = link_claims(sb)
    for item in report["rows"]:
        if item["verified"] and item["check_ids"] and not item["acknowledged"] and "verify" not in item["row"]:
            item["row"]["verify"] = list(item["check_ids"])
    for item in link_claims(sb, ("claim",))["rows"]:
        if item["verified"] and item["check_ids"] and not item["acknowledged"] and "verify" not in item["row"]:
            item["row"]["verify"] = list(item["check_ids"])
    return report
