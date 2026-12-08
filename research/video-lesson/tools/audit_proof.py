#!/usr/bin/env python3
"""证明义务审计：每一条板书结论，有没有对应的机器校验。

顶级难题的门槛不在"讲得顺"，而在"每一句结论都能被检查"。这个脚本不改生成流程，
只对已有分镜做体检，回答三个问题：

  1. 题干有几个小问，分镜有没有逐问讲（复用 lint_lesson 的 multi-part 规则）；
  2. 每一行 role=answer 的板书，能不能在 checks 里找到相关校验；
  3. 答案里的数字，有多少在 checks 的期望值 / 标签里完全没出现。

用法：
    python research/video-lesson/tools/audit_proof.py --all
    python research/video-lesson/tools/audit_proof.py --lesson d01-quad-triangle-area
    python research/video-lesson/tools/audit_proof.py --storyboard path/to/storyboard.json --json
    python research/video-lesson/tools/audit_proof.py --all --strict   # 有未验证结论时退出码 1
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

from lint_lesson import _multi_part_issues, _sub_questions
from proof_kernel import (
    correspondence_issues,
    criterion_issues,
    derive_from_congruence,
    license_chain,
)
from proof_links import link_claims

ROOT = Path(__file__).resolve().parents[1]
LESSON_DIR = ROOT / "lessons"

# 依据的类别：代数、几何用同一套
KINDS = (
    "direct", "congruence", "transitive", "given",
    "theorem", "identity", "definition", "compute", "equation", "setup",
    "acknowledged", "none",
)
KIND_LABELS = {
    "direct": "直验",
    "congruence": "全等推出",
    "transitive": "传递",
    "given": "题设",
    "theorem": "公式定理",
    "identity": "恒等变形",
    "definition": "定义",
    "compute": "数值计算",
    "equation": "列方程",
    "setup": "操作步骤",
    "acknowledged": "显式未验",
    "none": "无依据",
}


def _kind_parts(kinds: dict) -> str:
    return " / ".join(
        f"{KIND_LABELS[kind]} {kinds[kind]}" for kind in KINDS if kinds.get(kind)
    )


def audit_storyboard(sb: dict) -> dict:
    report = link_claims(sb)
    rows = report["rows"]
    # 中间步骤（claim / step）里带对象名或数字的，才是机器能验的
    step_rows = [
        row
        for row in link_claims(sb, ("claim", "step"))["rows"]
        if row["tokens"] or row["numbers"]
    ]
    unchecked = [
        {
            "section": row["section"],
            "text": row["text"],
            "kind": row["kind"],
            "unmatched_numbers": row["unmatched_numbers"],
        }
        for row in rows
        if not row["fully_verified"] and not row["acknowledged"]
    ]
    tags = _sub_questions(sb)
    missing_parts, disorder = _multi_part_issues(sb)
    chain = license_chain(sb)
    kinds = {kind: sum(1 for item in chain if item["kind"] == kind) for kind in KINDS}
    return {
        "id": str(sb.get("id") or ""),
        "answers": len(rows),
        "checked_answers": sum(1 for row in rows if row["verified"]),
        "fully_checked_answers": sum(1 for row in rows if row["fully_verified"]),
        "acknowledged_answers": sum(1 for row in rows if row["acknowledged"]),
        "numeric_answers": report["numeric_answers"],
        "numeric_checked": report["numeric_verified"],
        "numeric_fully": sum(1 for row in rows if row["kind"] == "numeric" and row["fully_verified"]),
        "proof_answers": report["proof_answers"],
        "proof_checked": report["proof_verified"],
        "proof_fully": sum(1 for row in rows if row["kind"] == "proof" and row["fully_verified"]),
        "steps": len(step_rows),
        "steps_checked": sum(1 for row in step_rows if row["verified"]),
        "steps_fully": sum(1 for row in step_rows if row["fully_verified"]),
        "checks": len(sb.get("checks") or []),
        "correspondence": correspondence_issues(sb),
        "criteria": criterion_issues(sb),
        "derived_steps": sum(1 for row in step_rows if derive_from_congruence(sb, row["text"])),
        "chain": chain,
        "chain_kinds": kinds,
        "chain_licensed": len(chain) - kinds["none"],
        "unlicensed": [
            {"section": item["section"], "text": item["text"]}
            for item in chain
            if item["kind"] == "none"
        ],
        "sub_questions": tags,
        "missing_parts": missing_parts,
        "part_disorder": disorder,
        "unchecked_answers": unchecked,
        "unmatched_numbers": sorted({n for row in rows for n in row["unmatched_numbers"]}),
        "details": rows,
    }


def _find_lesson(lesson_id: str) -> Path:
    path = LESSON_DIR / lesson_id / "g3" / "storyboard.json"
    if path.exists():
        return path
    matches = sorted(LESSON_DIR.glob(f"{lesson_id}*/g3/storyboard.json"))
    if len(matches) == 1:
        return matches[0]
    if not matches:
        raise SystemExit(f"找不到课件：{lesson_id}")
    names = ", ".join(p.parent.parent.name for p in matches)
    raise SystemExit(f"课件名不唯一：{names}")


def _all_storyboards() -> list[Path]:
    # .first 是同一道题的旧版，统计时只留正式版
    return sorted(
        p for p in LESSON_DIR.glob("*/g3/storyboard.json")
        if ".first" not in p.parent.parent.name
    )


def _print_one(result: dict, show_unlicensed: bool = False) -> None:
    name = result.get("dir") or result["id"] or "?"
    parts = ""
    if result["sub_questions"]:
        parts = "  分问 " + "/".join(result["sub_questions"])
        if result["missing_parts"]:
            parts += f"（漏讲：{'、'.join(result['missing_parts'])}）"
        if result["part_disorder"]:
            parts += "（顺序乱）"
    kinds = result["chain_kinds"]
    chain_note = (
        f" · 依据链 {result['chain_licensed']}/{len(result['chain'])}"
        f"（{_kind_parts(kinds)}）"
    )
    print(
        f"{name:<34} 数值 {result['numeric_checked']}/{result['numeric_answers']}"
        f"（全验 {result['numeric_fully']}）"
        f" · 证明 {result['proof_checked']}/{result['proof_answers']}"
        f"（全验 {result['proof_fully']}）"
        f" · 显式未验 {result['acknowledged_answers']}"
        f" · 每步 {result['steps_checked']}/{result['steps']}"
        f" · 校验 {result['checks']}{parts}"
        + chain_note
        + (f" · 对应关系 {len(result['correspondence'])} 错" if result["correspondence"] else "")
    )
    for detail in result["correspondence"]:
        print(f"    ! [对应] {detail[:90]}")
    for detail in result["criteria"]:
        print(f"    ! [判定] {detail[:120]}")
    for row in result["unchecked_answers"]:
        print(f"    ! [{row['section']}] {row['text'][:60]}")
    if show_unlicensed:
        for item in result["unlicensed"]:
            print(f"    ? [{item['section']}] 无依据：{item['text'][:60]}")
    if result["unmatched_numbers"]:
        nums = ", ".join(f"{n:g}" for n in result["unmatched_numbers"][:12])
        more = " …" if len(result["unmatched_numbers"]) > 12 else ""
        print(f"    未出现在校验里的数字：{nums}{more}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="讲题课件证明义务审计")
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--all", action="store_true", help="审计 lessons/ 下全部正式课件")
    group.add_argument("--lesson", help="课件目录名，如 d01-quad-triangle-area")
    group.add_argument("--storyboard", help="storyboard.json 的完整路径")
    parser.add_argument("--json", action="store_true", help="输出 JSON（供脚本 / CI 使用）")
    parser.add_argument("--strict", action="store_true", help="有未验证答案或漏讲分问时退出码 1")
    parser.add_argument(
        "--min-steps",
        type=float,
        default=None,
        metavar="RATIO",
        help="中间步骤有依据的比例低于该值时退出码 1（如 0.8），供质量门使用",
    )
    parser.add_argument(
        "--min-chain",
        type=float,
        default=None,
        metavar="RATIO",
        help="依据链（直验 / 全等 / 传递 / 题设）覆盖比例低于该值时退出码 1",
    )
    parser.add_argument(
        "--show-unlicensed",
        action="store_true",
        help="逐条打印「四条路都接不上」的步骤",
    )
    args = parser.parse_args(argv)

    if args.all:
        paths = _all_storyboards()
    elif args.lesson:
        paths = [_find_lesson(args.lesson)]
    else:
        paths = [Path(args.storyboard)]

    results = []
    for path in paths:
        try:
            sb = json.loads(Path(path).read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError) as exc:
            print(f"跳过 {path}：{exc}", file=sys.stderr)
            continue
        result = audit_storyboard(sb)
        result["dir"] = Path(path).parent.parent.name
        results.append(result)

    if args.json:
        print(json.dumps(results, ensure_ascii=False, indent=2))
    else:
        for result in results:
            _print_one(result, args.show_unlicensed)
        if len(results) > 1:
            numeric = sum(r["numeric_answers"] for r in results)
            numeric_ok = sum(r["numeric_checked"] for r in results)
            numeric_full = sum(r["numeric_fully"] for r in results)
            proof = sum(r["proof_answers"] for r in results)
            proof_ok = sum(r["proof_checked"] for r in results)
            proof_full = sum(r["proof_fully"] for r in results)
            acknowledged = sum(r["acknowledged_answers"] for r in results)
            steps = sum(r["steps"] for r in results)
            steps_ok = sum(r["steps_checked"] for r in results)
            steps_full = sum(r["steps_fully"] for r in results)
            derived = sum(r["derived_steps"] for r in results)
            correspond = sum(len(r["correspondence"]) for r in results)
            criteria = sum(len(r["criteria"]) for r in results)
            missing_parts = sum(1 for r in results if r["missing_parts"])
            chain_total = sum(len(r["chain"]) for r in results)
            chain_ok = sum(r["chain_licensed"] for r in results)
            chain_kinds = {
                kind: sum(r["chain_kinds"][kind] for r in results) for kind in KINDS
            }
            print(
                f"\n共 {len(results)} 份课件："
                f"数值结论 {numeric_ok}/{numeric} 有相关校验（全验 {numeric_full}），"
                f"证明结论 {proof_ok}/{proof} 有相关校验（全验 {proof_full}），"
                f"中间步骤 {steps_ok}/{steps} 有依据（全验 {steps_full}，其中 {derived} 步由全等 / 相似按对应关系推出），"
                f"全等对应 {correspond} 错，判定条件 {criteria} 处不全，"
                f"显式未验 {acknowledged} 条，漏讲分问 {missing_parts} 份。"
            )
            print(
                f"依据链 {chain_ok}/{chain_total} 接得上（{_kind_parts(chain_kinds)}）。"
            )
            worst = sorted(
                (r for r in results if r["unchecked_answers"]),
                key=lambda r: r["checked_answers"] / max(1, r["answers"]),
            )[:5]
            if worst:
                print("最需要补校验的课件：")
                for result in worst:
                    print(
                        f"  {result.get('dir') or result['id']}: "
                        f"数值 {result['numeric_checked']}/{result['numeric_answers']}，"
                        f"证明 {result['proof_checked']}/{result['proof_answers']}，"
                        f"未验证数字 {len(result['unmatched_numbers'])} 个"
                    )

    if args.strict:
        bad = any(
            r["fully_checked_answers"] + r["acknowledged_answers"] < r["answers"]
            or r["missing_parts"]
            or r["part_disorder"]
            or r["correspondence"]
            or r["criteria"]
            for r in results
        )
        return 1 if bad else 0
    if args.min_steps is not None:
        bad = any(
            r["steps"] and r["steps_checked"] / r["steps"] < args.min_steps
            for r in results
        )
        return 1 if bad else 0
    if args.min_chain is not None:
        bad = any(
            r["chain"] and r["chain_licensed"] / len(r["chain"]) < args.min_chain
            for r in results
        )
        return 1 if bad else 0
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
