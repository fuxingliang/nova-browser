#!/usr/bin/env python3
"""结构化题目卡：让"换数"这道变式可以精确算，而不是让模型猜。

一张卡长这样（problems/*.json）：

  text_template  带 {B} 这类占位符的题干
  parameters     每个参数的取值范围（choices）与约束
  answer_expr    答案关于参数的表达式，用 SymPy 求值
  answer_text    带 {value} 的答案，含一句话思路

做到两件事：
  1. 生成：给定 seed，换一组数并算出新答案，答案不会错；
  2. 校验：分镜里写死的小测答案，若声明了 card + params，就用卡重算一遍，
     算不出来或对不上就提示。

用法：
    python research/video-lesson/tools/problem_model.py --list
    python research/video-lesson/tools/problem_model.py --problem isosceles-angle --seed 3
    python research/video-lesson/tools/problem_model.py --selftest
"""
from __future__ import annotations

import argparse
import json
import re
from pathlib import Path

import sympy as sp

from engine_runtime import bundle_root
from verify_math import resolve_points, run_checks

# 题卡随引擎打包（engine.spec 的 datas），打包后在 _MEIPASS/problems
PROBLEM_DIR = bundle_root() / "problems"
NUM = re.compile(r"(?<![A-Za-z0-9)])[-−]?\d+(?:\.\d+)?")


def load_card(card_id: str) -> dict:
    path = PROBLEM_DIR / f"{card_id}.json"
    if not path.exists():
        raise KeyError(f"unknown problem card: {card_id}")
    return json.loads(path.read_text(encoding="utf-8"))


def list_cards() -> list[dict]:
    out = []
    for path in sorted(PROBLEM_DIR.glob("*.json")):
        data = json.loads(path.read_text(encoding="utf-8"))
        picks = [name for name, spec in (data.get("parameters") or {}).items() if "choices" in spec]
        out.append(
            {
                "id": data.get("id", path.stem),
                "title": data.get("title", ""),
                "type": data.get("type", ""),
                "params": ", ".join(picks),
                "inverse": bool(data.get("inverse")),
            }
        )
    return out


def _symbols(card: dict) -> dict[str, sp.Symbol]:
    return {name: sp.Symbol(name) for name in (card.get("parameters") or {})}


def _pick(card: dict, name: str, seed: int) -> int | float:
    spec = (card.get("parameters") or {})[name]
    choices = spec.get("choices") or []
    if not choices:
        raise ValueError(f"参数 {name} 没有 choices，换数无从而来")
    return choices[seed % len(choices)]


def _resolve_params(card: dict, seed: int) -> dict[str, int]:
    """先按 choices 取基础参数，再用 expr 算出派生参数（如两根之和 / 两根之积）。"""
    specs = card.get("parameters") or {}
    params: dict[str, int] = {}
    for name, spec in specs.items():
        if "choices" in spec:
            params[name] = int(_pick(card, name, seed))
    symbols = {name: sp.Symbol(name) for name in specs}
    env = {name: sp.Integer(value) for name, value in params.items()}
    for name, spec in specs.items():
        if name in params or "expr" not in spec:
            continue
        value = sp.simplify(sp.sympify(str(spec["expr"]), locals=symbols).subs(env))
        if value.free_symbols:
            raise ValueError(f"派生参数 {name} 依赖了没有取值的参数：{value}")
        params[name] = int(value) if value.is_integer else float(value)
    return params


def _complete_params(card: dict, params: dict[str, int | float]) -> dict[str, int | float]:
    """补齐派生参数（s=m+n、p=m·n）：模型只写基础参数也能重算。"""
    specs = card.get("parameters") or {}
    symbols = {name: sp.Symbol(name) for name in specs}
    out = {name: value for name, value in params.items() if name in symbols}
    env = {name: sp.Integer(int(value)) for name, value in out.items()}
    for name, spec in specs.items():
        if name in out or "expr" not in spec:
            continue
        value = sp.simplify(sp.sympify(str(spec["expr"]), locals=symbols).subs(env))
        if value.free_symbols:
            continue
        out[name] = int(value) if value.is_integer else float(value)
        env[name] = sp.Integer(int(value))
    return out


def _satisfies(card: dict, params: dict[str, int | float]) -> bool:
    """按 constraints 逐条代入检查，例如 '0 < B < 90'（参数自己带的也算）。"""
    env = {name: sp.Integer(int(value)) for name, value in params.items()}
    rules = list(card.get("constraints") or [])
    for spec in (card.get("parameters") or {}).values():
        rules.extend(spec.get("constraints") or [])
    for rule in rules:
        if not bool(sp.sympify(rule, locals=env)):
            return False
    return True


def solve_value(card: dict, params: dict[str, int | float]) -> sp.Expr:
    symbols = _symbols(card)
    expr = sp.sympify(str(card["answer_expr"]), locals=symbols)
    return sp.simplify(expr.subs({symbols[k]: sp.Integer(int(v)) for k, v in params.items()}))


def solve_roots(card: dict, params: dict[str, int | float]) -> list[sp.Expr]:
    """解方程取实根，按从小到大排好。"""
    spec = card["answer_roots"]
    symbols = _symbols(card)
    var = sp.Symbol(spec.get("var", "x"))
    expr = sp.sympify(str(spec["equation"]), locals=symbols)
    expr = expr.subs({symbols[k]: sp.Integer(int(v)) for k, v in params.items() if k in symbols})
    roots = [r for r in sp.solve(sp.Eq(expr, 0), var) if r.is_real]
    if not roots:
        raise ValueError("方程没有实根，这张卡不适合出题")
    return sorted(roots, key=lambda r: float(r))


def solve_values(card: dict, params: dict[str, int | float]) -> dict[str, sp.Expr]:
    """多个答案一起算：如函数题的顶点 (h, k)。"""
    symbols = _symbols(card)
    env = {symbols[k]: sp.Integer(int(v)) for k, v in params.items() if k in symbols}
    return {
        name: sp.simplify(sp.sympify(str(expr), locals=symbols).subs(env))
        for name, expr in (card.get("answer_values") or {}).items()
    }


def expected_values(card: dict, params: dict[str, int | float]) -> list[float]:
    params = _complete_params(card, params)
    if card.get("answer_roots"):
        return [float(r) for r in solve_roots(card, params)]
    if card.get("answer_values"):
        return [float(v) for v in solve_values(card, params).values()]
    return [float(solve_value(card, params))]


def instantiate(card: dict, seed: int = 0) -> dict:
    """换一组数，算准答案。同样的 seed 永远给同一道题。"""
    names = list((card.get("parameters") or {}).keys())
    for bump in range(max(1, len(names)) * 16):
        params = _resolve_params(card, seed + bump)
        if not _satisfies(card, params):
            continue
        fields: dict = dict(params)
        if card.get("answer_roots"):
            values = [int(r) if r.is_integer else float(r) for r in solve_roots(card, params)]
            if len(values) > 2:
                raise ValueError("题卡目前只支持一元一解或一元两解")
            fields["r1"] = values[0]
            fields["r2"] = values[1] if len(values) > 1 else values[0]
            fields["value"] = values[0]
            value: object = values
        elif card.get("answer_values"):
            named = solve_values(card, params)
            for name, item in named.items():
                fields[name] = int(item) if item.is_integer else float(item)
            value = "、".join(str(fields[name]) for name in named)
        else:
            value = solve_value(card, params)
            if value.is_integer:
                value = int(value)
            fields["value"] = value
        return {
            "card": card.get("id", ""),
            "seed": seed + bump,
            "params": params,
            "stem": str(card["text_template"]).format(**fields),
            "answer": str(card["answer_text"]).format(**fields),
            "value": str(value) if not isinstance(value, list) else "、".join(str(v) for v in value),
            "hint": card.get("hint", ""),
            "trace": card.get("trace", ""),
        }
    raise ValueError("在当前 constraints 下找不到可用的参数组合")


def verify_answer(card: dict, params: dict[str, int | float], answer_text: str) -> tuple[bool, str]:
    """用卡重算一遍，检查答案文字里有没有这些数值（多解要逐个都在）。"""
    try:
        expected = expected_values(card, params)
    except Exception as exc:  # 参数缺失、表达式非法都要报出来
        return False, f"无法按卡求值：{type(exc).__name__}: {exc}"
    numbers = [float(token.replace("−", "-")) for token in NUM.findall(str(answer_text or ""))]
    if not numbers:
        need = "、".join(f"{v:g}" for v in expected)
        return False, f"答案里没有数值，按卡应为 {need}"
    missing = [v for v in expected if not any(abs(v - n) < 1e-9 for n in numbers)]
    if missing:
        need = "、".join(f"{v:g}" for v in missing)
        wrote = "、".join(f"{n:g}" for n in numbers)
        return False, f"答案里缺少 {need}（按卡重算），实际写了 {wrote}"
    return True, ""


BASE_ANSWER_OK = "\\({value}^\\circ\\)：由 \\(AB=AC\\) 得 \\(\\angle C=\\angle B\\)，所以 \\(\\angle BAC=180^\\circ-2\\angle B\\)；三线合一，\\(AD\\) 平分顶角"
BASE_ANSWER_BAD = "\\(45^\\circ\\)：三线合一，AD 平分顶角"


def inverse_variant(card: dict) -> dict:
    """逆问：条件与结论互换后的问题。"""
    block = card.get("inverse") or {}
    return {
        "text": block.get("text", ""),
        "hint": block.get("hint", ""),
        "answer": block.get("answer", ""),
    }


def verify_inverse(card: dict) -> tuple[bool, str]:
    """按逆问给出的新条件重新作图，再用几何校验确认新结论真的成立。

    没有 construction 或没有 checks 都算"没验证"，不能当成通过。
    """
    block = card.get("inverse") or {}
    if not block:
        return False, "题卡没有声明逆问"
    construction = block.get("construction")
    if not construction:
        return False, "逆问缺少 construction，画不出新条件的图"
    checks = block.get("checks") or []
    if not checks:
        return False, "逆问没有 checks，等于没验证"
    points = resolve_points([construction])
    results = run_checks(checks, points)
    bad = [r for r in results if not r["ok"]]
    if bad:
        return False, "；".join(f"{r['label']}（{r['detail']}）" for r in bad)
    return True, f"{len(results)} 条几何校验通过"


def selftest() -> dict:
    card = load_card("isosceles-angle")
    good = instantiate(card, seed=2)  # B=50 → 40
    roots_card = load_card("quadratic-roots")
    roots_good = instantiate(roots_card, seed=0)
    roots = expected_values(roots_card, roots_good["params"])
    func_card = load_card("parabola-roots")
    func_good = instantiate(func_card, seed=0)
    func_roots = expected_values(func_card, func_good["params"])
    vertex_card = load_card("parabola-vertex")
    vertex_good = instantiate(vertex_card, seed=0)
    vertex = expected_values(vertex_card, vertex_good["params"])
    cases = [
        ("换数：50° 应得 40°", card, good["params"], good["answer"], True),
        ("算错的答案必须被拒", card, good["params"], BASE_ANSWER_BAD, False),
        ("答案里没写数值必须被拒", card, good["params"], "就是 90 减去底角", False),
        ("方程：两根都写对", roots_card, roots_good["params"], roots_good["answer"], True),
        ("方程：少一个根必须被拒", roots_card, roots_good["params"], f"x₁={roots[0]}, x₂={roots[0] + 1}", False),
        ("函数：两个交点都写对", func_card, func_good["params"], func_good["answer"], True),
        ("函数：少一个交点必须被拒", func_card, func_good["params"], f"交点 \\(({func_roots[0]:g},0)\\)", False),
        ("函数：顶点写对", vertex_card, vertex_good["params"], vertex_good["answer"], True),
        (
            "函数：顶点纵坐标算错必须被拒",
            vertex_card,
            vertex_good["params"],
            f"顶点是 \\(({vertex[0]:g},{vertex[1] + 1:g})\\)",
            False,
        ),
    ]
    rows = []
    for name, case_card, params, answer, expect_ok in cases:
        ok, detail = verify_answer(case_card, params, answer)
        rows.append({"case": name, "expect": expect_ok, "ok": ok, "pass": ok == expect_ok, "detail": detail})

    inv_ok, inv_detail = verify_inverse(card)
    broken = json.loads(json.dumps(card))
    for obj in broken["inverse"]["construction"]["objects"]:
        if obj.get("id") == "A":
            obj["x"] = 4  # 顶点一偏，AB≠AC、BD≠DC 都不再成立
    inv_bad, inv_bad_detail = verify_inverse(broken)
    inverse_rows = [
        {"case": "逆问：等腰+高 → 中线", "expect": True, "ok": inv_ok, "pass": inv_ok, "detail": inv_detail},
        {"case": "图被改坏后必须被拒", "expect": False, "ok": inv_bad, "pass": not inv_bad, "detail": inv_bad_detail},
    ]
    return {
        "cases": len(rows) + len(inverse_rows),
        "passed": sum(1 for r in rows if r["pass"]) + sum(1 for r in inverse_rows if r["pass"]),
        "all": all(r["pass"] for r in rows) and all(r["pass"] for r in inverse_rows),
        "samples": [good, roots_good, func_good, vertex_good],
        "results": rows,
        "inverse": inverse_rows,
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--list", action="store_true")
    parser.add_argument("--problem")
    parser.add_argument("--seed", type=int, default=0)
    parser.add_argument("--inverse", action="store_true", help="打印逆问并做几何验证")
    parser.add_argument("--selftest", action="store_true")
    args = parser.parse_args()

    if args.list:
        for item in list_cards():
            print(f"{item['id']:<20} {item['title']}（{item['type']}）参数：{item['params']}")
        return 0

    if args.selftest:
        print(json.dumps(selftest(), ensure_ascii=False, indent=2))
        return 0

    if not args.problem:
        parser.print_help()
        return 1

    card = load_card(args.problem)
    if args.inverse:
        variant = inverse_variant(card)
        ok, detail = verify_inverse(card)
        print(json.dumps({**variant, "verified": ok, "detail": detail}, ensure_ascii=False, indent=2))
        return 0 if ok else 2

    variant = instantiate(card, args.seed)
    print(json.dumps(variant, ensure_ascii=False, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
