#!/usr/bin/env python3
"""G5 真实模型批量跑题：题目 -> storyboard -> 数学校验 -> lint，输出可直接引用的报告。

用法：
    # 只跑分镜（推荐先用这个看一次合法率）
    python research/video-lesson/tools/run_g5_batch.py

    # 只跑前 5 道；并把前 2 道通过的分镜做成带配音的成片
    python research/video-lesson/tools/run_g5_batch.py --limit 5 --build 2

环境变量（与 g5_engine 一致）：
    NOVA_LLM_BASE   https://api.deepseek.com
    NOVA_LLM_KEY    DeepSeek API Key
    NOVA_LLM_MODEL  deepseek-flash
"""
from __future__ import annotations

import argparse
import json
import os
import statistics
import sys
import time
import traceback
from collections import Counter
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path

TOOLS = Path(__file__).resolve().parent
PROJECT = TOOLS.parent
sys.path.insert(0, str(TOOLS))

import g5_engine as engine  # noqa: E402

DEFAULT_SET = PROJECT / "batches" / "problems-20.json"
REPAIR_PROMPT = "下面这段内容不是合法 JSON。请只输出修复后的 JSON，不要解释：\n"


def _pct(part: int, total: int) -> str:
    return f"{part}/{total}（{part * 100 // max(1, total)}%）"


def _write_json(path: Path, data: object) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, ensure_ascii=False, indent=1), encoding="utf-8")


def _call_with_retry(base: str, key: str, model: str, prompt: str) -> str:
    """模型偶发 429 / 5xx 时重试两次，避免整批被一次网络抖动打断。"""
    last: Exception | None = None
    for attempt in range(3):
        try:
            return engine._call_llm(base, key, model, prompt)
        except Exception as exc:  # noqa: BLE001
            last = exc
            if attempt < 2:
                time.sleep(8 * (attempt + 1))
    raise last  # type: ignore[misc]


def run_one(
    problem: dict, base: str, key: str, model: str, run_dir: Path, retry: bool = True
) -> dict:
    pid = str(problem.get("id") or "problem")
    text = str(problem.get("problem") or "").strip()
    grade = str(problem.get("grade") or "初中")
    record: dict = {
        "id": pid,
        "type": problem.get("type") or "",
        "grade": grade,
        "problem": text,
        "known_answer": problem.get("known_answer") or "",
        "json_ok_first": False,
        "repair_used": False,
        "normalize_ok": False,
        "checks_total": 0,
        "checks_failed": 0,
        "lint_ok": False,
        "lint_errors": [],
        "lint_warnings": [],
        "warnings": [],
        "first_pass": False,
        "final_pass": False,
        "retry_used": False,
        "retry_ok": False,
        "llm_sec": 0.0,
    }

    started = time.monotonic()
    try:
        raw = _call_with_retry(base, key, model, engine._prompt(text, "", grade, None))
        record["llm_sec"] = round(time.monotonic() - started, 1)
        raw_path = run_dir / "raw" / f"{pid}.txt"
        raw_path.parent.mkdir(parents=True, exist_ok=True)
        raw_path.write_text(raw, encoding="utf-8")
        record["raw"] = str(raw_path)

        try:
            sb = engine._extract_json(raw)
            record["json_ok_first"] = True
        except Exception as exc:  # noqa: BLE001
            record["json_error"] = str(exc)
            repaired = _call_with_retry(base, key, model, REPAIR_PROMPT + raw[:6000])
            sb = engine._extract_json(repaired)
            record["repair_used"] = True
            (run_dir / "raw" / f"{pid}.repair.txt").write_text(repaired, encoding="utf-8")

        lesson_id = engine._new_id(text)
        record["lesson_id"] = lesson_id

        def validate(candidate: dict) -> tuple[dict, list, list, dict, list[str]]:
            normalized = engine._normalize(candidate, lesson_id)
            checks = engine.run_checks(
                (normalized.get("checks") or []) + engine.auto_geom_checks(normalized),
                engine.storyboard_points(normalized),
            )
            failed = [c for c in checks if not c["ok"]]
            lint = engine.lint_lesson(normalized)
            issues = [f"校验 {c.get('label', '')}：{c.get('detail', '')}" for c in failed]
            issues += [
                f"骨架 {i.get('rule', '')}：{i.get('detail', '')}"
                for i in (lint.get("errors") or [])
            ]
            return normalized, checks, failed, lint, issues

        sb, checks, failed, lint, issues = validate(sb)
        record["normalize_ok"] = True
        record["checks_total"] = len(checks)
        record["checks_failed"] = len(failed)
        record["failed_checks"] = [
            {"label": c.get("label", ""), "detail": c.get("detail", "")} for c in failed
        ]
        record["lint_ok"] = bool(lint["ok"])
        record["skeleton"] = lint.get("skeleton") or ""
        record["lint_errors"] = lint.get("errors") or []
        record["lint_warnings"] = lint.get("warnings") or []
        record["metrics"] = lint.get("metrics") or {}
        record["first_issues"] = issues
        record["first_pass"] = bool(record["json_ok_first"] and not issues)
        record["final_pass"] = not issues

        if issues and retry:
            record["retry_used"] = True
            _write_json(run_dir / "storyboards" / f"{pid}.first.json", sb)
            retry_started = time.monotonic()
            fix_prompt = engine._fix_prompt(text, "", grade, None, sb, issues)
            raw2 = _call_with_retry(base, key, model, fix_prompt)
            (run_dir / "raw" / f"{pid}.retry.txt").write_text(raw2, encoding="utf-8")
            try:
                sb2 = engine._extract_json(raw2)
            except Exception as exc:  # noqa: BLE001
                record["retry_json_error"] = str(exc)
                repaired = _call_with_retry(base, key, model, REPAIR_PROMPT + raw2[:6000])
                sb2 = engine._extract_json(repaired)
                (run_dir / "raw" / f"{pid}.retry.repair.txt").write_text(
                    repaired, encoding="utf-8"
                )
            sb, checks, failed, lint, issues = validate(sb2)
            record["retry_sec"] = round(time.monotonic() - retry_started, 1)
            record["retry_ok"] = not issues
            record["retry_checks_failed"] = len(failed)
            record["retry_lint_errors"] = lint.get("errors") or []
            record["retry_issues"] = issues
            record["final_pass"] = not issues

        if not sb.get("checks"):
            record["warnings"].append("本题没有数学校验，请重点核对答案")
        if not sb.get("quiz"):
            record["warnings"].append("没有当堂小测，学生缺了当堂运用这一步")

        sb_path = run_dir / "storyboards" / f"{pid}.json"
        _write_json(sb_path, sb)
        record["storyboard"] = str(sb_path)
    except Exception as exc:  # noqa: BLE001
        record["error"] = f"{type(exc).__name__}: {exc}"
        record["trace"] = traceback.format_exc(limit=3)
    finally:
        record["total_sec"] = round(time.monotonic() - started, 1)
    return record


def build_one(record: dict, run_dir: Path) -> None:
    """把一份已通过的分镜真正做成带配音的单文件 HTML。"""
    lesson_id = record.get("lesson_id") or ""
    sb_path = Path(record.get("storyboard") or "")
    if not lesson_id or not sb_path.exists():
        record["build"] = {"ok": False, "error": "storyboard 不存在"}
        return
    folder = engine.build_g3.lesson_dir(lesson_id)
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "storyboard.json").write_text(sb_path.read_text(encoding="utf-8"), encoding="utf-8")
    started = time.monotonic()
    try:
        with engine.BUILD_LOCK:
            stats = engine.build_g3.build(lesson_id, with_audio=True, pack=True, verify=True)
        record["build"] = {
            "ok": True,
            "sec": round(time.monotonic() - started, 1),
            "html": str(stats.get("html") or ""),
            "duration": stats.get("duration", 0),
        }
    except Exception as exc:  # noqa: BLE001
        record["build"] = {
            "ok": False,
            "sec": round(time.monotonic() - started, 1),
            "error": f"{type(exc).__name__}: {exc}",
        }


def render_markdown(records: list[dict], meta: dict) -> str:
    total = len(records)
    first_pass = sum(1 for r in records if r.get("first_pass"))
    final_pass = sum(1 for r in records if r.get("final_pass"))
    json_first = sum(1 for r in records if r.get("json_ok_first"))
    normalize_ok = sum(1 for r in records if r.get("normalize_ok"))
    checks_ok = sum(
        1 for r in records if r.get("normalize_ok") and r.get("checks_failed", 1) == 0
    )
    lint_ok = sum(1 for r in records if r.get("lint_ok"))
    repaired = sum(1 for r in records if r.get("repair_used"))
    retried = sum(1 for r in records if r.get("retry_used"))
    retried_ok = sum(1 for r in records if r.get("retry_used") and r.get("retry_ok"))
    built = [r for r in records if (r.get("build") or {}).get("ok")]
    rules = Counter(
        issue.get("rule", "")
        for r in records
        for issue in (r.get("lint_errors") or [])
    )
    llm_secs = [r["llm_sec"] for r in records if r.get("llm_sec")]

    lines = [
        "# G5 真实模型批量跑题报告",
        "",
        f"- 模型：`{meta['model']}`（{meta['base']}，温度 0.2）",
        f"- 题库：`{meta['set']}`，{total} 道",
        f"- 运行目录：`{meta['run_dir']}`",
        f"- 生成时间：{meta['started']}",
        "",
        "## 汇总",
        "",
        "| 指标 | 结果 |",
        "| --- | --- |",
        f"| 一次 JSON 合法 | {_pct(json_first, total)} |",
        f"| 自动修复后 JSON 合法 | {_pct(normalize_ok, total)}（修复 {repaired} 道） |",
        f"| 数学校验全过 | {_pct(checks_ok, total)} |",
        f"| lint 全过 | {_pct(lint_ok, total)} |",
        f"| **一次通过（JSON + 校验 + lint）** | **{_pct(first_pass, total)}** |",
        f"| **自动修复后可用** | **{_pct(final_pass, total)}**"
        f"（重写 {retried} 道，成功 {retried_ok} 道） |",
        f"| 真实成片（含 TTS） | {len(built)} 道 |",
    ]
    if llm_secs:
        lines.append(
            f"| 分镜耗时 | 平均 {statistics.mean(llm_secs):.1f}s，"
            f"中位 {statistics.median(llm_secs):.1f}s，最长 {max(llm_secs):.1f}s |"
        )
    if rules:
        lines.append("")
        lines.append("lint 错误分布：" + "，".join(f"`{k}` × {v}" for k, v in rules.most_common()))
    lines += [
        "",
        "## 逐题结果",
        "",
        "| # | 题目 | 类型 | JSON | 首次校验 | 首次 lint | 最终 | 耗时 | 结果 |",
        "| --- | --- | --- | --- | --- | --- | --- | --- | --- |",
    ]
    for index, r in enumerate(records, 1):
        checks = f"{r.get('checks_total', 0) - r.get('checks_failed', 0)}/{r.get('checks_total', 0)}"
        lint = "ok" if r.get("lint_ok") else f"{len(r.get('lint_errors') or [])} 错"
        if r.get("retry_used"):
            final = "重写→可用" if r.get("retry_ok") else "重写→仍不可用"
        else:
            final = "可用" if r.get("final_pass") else "不可用"
        if r.get("error"):
            result = "失败：" + r["error"][:60]
        elif r.get("first_pass"):
            result = "一次通过"
        elif r.get("final_pass") and r.get("retry_used"):
            result = "重写后可用"
        elif r.get("final_pass") and r.get("repair_used"):
            result = "JSON 修复后可用"
        elif r.get("final_pass"):
            result = "自动归一后可用"
        elif r.get("checks_failed"):
            result = "数学校验拦截"
        else:
            result = "lint 拦截"
        lines.append(
            f"| {index} | `{r['id']}` | {r.get('type', '')} | "
            f"{'ok' if r.get('json_ok_first') else ('修复' if r.get('normalize_ok') else '失败')} | "
            f"{checks} | {lint} | {final} | "
            f"{r.get('llm_sec', 0):.1f}s | {result} |"
        )

    bad = [r for r in records if not r.get("final_pass")]
    if bad:
        lines += ["", "## 需要关注的点", ""]
        for r in bad:
            lines.append(f"### `{r['id']}`")
            if r.get("error"):
                lines.append(f"- 失败：{r['error']}")
            for issue in (r.get("lint_errors") or []):
                lines.append(f"- lint `{issue.get('rule')}`：{issue.get('detail')}")
            for check in (r.get("failed_checks") or []):
                lines.append(f"- 校验 `{check.get('label')}`：{check.get('detail')}")
            for issue in (r.get("retry_issues") or []):
                lines.append(f"- 重写后仍未解决：{issue}")
            if r.get("json_error"):
                lines.append(f"- JSON：{r['json_error']}")
            lines.append("")

    fixed = [r for r in records if r.get("retry_used") and r.get("retry_ok")]
    if fixed:
        lines += ["", "## 自动重写记录", ""]
        for r in fixed:
            lines.append(f"- `{r['id']}`：首次问题 {len(r.get('first_issues') or [])} 条，"
                         f"重写 {r.get('retry_sec', 0):.0f}s 后通过")

    if built:
        lines += ["", "## 成片", ""]
        for r in built:
            b = r["build"]
            lines.append(
                f"- `{r['id']}`：{b.get('duration', 0):.0f}s，{b.get('sec', 0):.0f}s 构建，"
                f"`{b.get('html', '')}`"
            )
    return "\n".join(lines) + "\n"


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--set", default=str(DEFAULT_SET), help="题库 JSON")
    parser.add_argument("--limit", type=int, default=0, help="只跑前 N 道")
    parser.add_argument("--offset", type=int, default=0, help="从第 N 道开始（0 起）")
    parser.add_argument("--build", type=int, default=0, help="把前 N 道可用分镜做成成片")
    parser.add_argument("--jobs", type=int, default=1, help="并发路数（默认 1；建议 2–3）")
    parser.add_argument("--only", default="", help="只跑指定 id，逗号分隔")
    parser.add_argument("--no-retry", action="store_true", help="校验失败时不做一次自动重写")
    args = parser.parse_args()

    base = (os.environ.get("NOVA_LLM_BASE") or "").strip().rstrip("/")
    key = (os.environ.get("NOVA_LLM_KEY") or "").strip()
    model = (os.environ.get("NOVA_LLM_MODEL") or "").strip()
    if not base or not model:
        raise SystemExit("请先设置 NOVA_LLM_BASE / NOVA_LLM_MODEL（NOVA_LLM_KEY 可空）")

    set_path = Path(args.set)
    data = json.loads(set_path.read_text(encoding="utf-8"))
    problems = list(data.get("problems") or [])
    if args.only:
        wanted = {x.strip() for x in args.only.split(",") if x.strip()}
        problems = [p for p in problems if str(p.get("id")) in wanted]
    if args.offset:
        problems = problems[args.offset:]
    if args.limit:
        problems = problems[: args.limit]
    if not problems:
        raise SystemExit("题库为空")

    started = time.strftime("%Y-%m-%d %H:%M:%S")
    run_dir = PROJECT / "batches" / time.strftime("run-%Y%m%d-%H%M%S")
    (run_dir / "storyboards").mkdir(parents=True, exist_ok=True)

    def describe(record: dict, index: int) -> str:
        if record.get("final_pass"):
            mark = "重写后可用" if record.get("retry_used") else (
                "修复后可用" if record.get("repair_used") else "ok"
            )
            return (
                f"[{index}/{len(problems)}] {record['id']}  {mark}  "
                f"{record.get('llm_sec', 0):.1f}s  "
                f"checks {record.get('checks_total', 0) - record.get('checks_failed', 0)}"
                f"/{record.get('checks_total', 0)}  lint {'ok' if record.get('lint_ok') else '错'}"
            )
        reasons = []
        if record.get("error"):
            reasons.append(record["error"][:100])
        if record.get("json_error"):
            reasons.append("json: " + record["json_error"][:60])
        if record.get("checks_failed"):
            reasons.append(f"checks failed {record['checks_failed']}")
        for issue in (record.get("lint_errors") or [])[:3]:
            reasons.append(f"{issue.get('rule')}: {issue.get('detail')}")
        return f"[{index}/{len(problems)}] {record['id']}  FAIL  " + " | ".join(reasons)

    records: list[dict] = [{} for _ in problems]
    retry = not args.no_retry
    if args.jobs > 1:
        print(f"并发 {args.jobs} 路跑分镜…", flush=True)
        with ThreadPoolExecutor(max_workers=args.jobs) as pool:
            futures = {
                pool.submit(run_one, problem, base, key, model, run_dir, retry): index
                for index, problem in enumerate(problems)
            }
            for future in as_completed(futures):
                index = futures[future]
                record = future.result()
                records[index] = record
                print(describe(record, index + 1), flush=True)
    else:
        for index, problem in enumerate(problems):
            print(f"[{index + 1}/{len(problems)}] {problem.get('id')} ...", flush=True)
            record = run_one(problem, base, key, model, run_dir, retry)
            records[index] = record
            print("    " + describe(record, index + 1), flush=True)

    built = 0
    for record in records:
        if built >= args.build:
            break
        if not record.get("final_pass"):
            continue
        print(f"building {record['id']} with TTS ...", flush=True)
        build_one(record, run_dir)
        result = record.get("build") or {}
        print(
            f"    build {'ok' if result.get('ok') else 'FAIL'}  "
            f"{result.get('sec', 0):.0f}s  {result.get('html', '') or result.get('error', '')}",
            flush=True,
        )
        built += 1

    meta = {
        "model": model,
        "base": base,
        "set": str(set_path),
        "run_dir": str(run_dir),
        "started": started,
    }
    _write_json(run_dir / "report.json", {"meta": meta, "records": records})
    (run_dir / "report.md").write_text(
        render_markdown(records, meta), encoding="utf-8"
    )
    passed = sum(1 for r in records if r.get("first_pass"))
    print(f"\n完成：一次通过 {passed}/{len(records)}")
    print(f"报告：{run_dir / 'report.md'}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
