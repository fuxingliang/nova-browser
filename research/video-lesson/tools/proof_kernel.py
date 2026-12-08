#!/usr/bin/env python3
"""对应关系校验：全等 / 相似的顶点顺序对不对。

`verify_math` 的 congruent / similar 只比较三边长度（按集合排序）：
写成 △ABC≌△DFE 也能通过，但板书里下一步的「由全等得 ∠B=∠E、AB=DF」
依赖顶点顺序。这里按 checks 里 left / right 的书写顺序当顶点对应，
逐个比较对应顶点处的角；顺序写反会在这里被拦下。

用法：
    from proof_kernel import correspondence_issues, derive_from_congruence
    issues = correspondence_issues(storyboard)   # 给 lint / 审计用
"""
from __future__ import annotations

import math
import re

from verify_math import _dist, _pt, storyboard_points

# 角度容差（度）：板书里的角度通常保留到 0.1°，这里放宽到 0.5°
TOL_DEG = 0.5


def _angle_at(vertex, a, b) -> float:
    """∠a-vertex-b 的角度（度）。"""
    v1 = (_dist(vertex, a), _dist(vertex, b), _dist(a, b))
    x, y, z = v1
    if x <= 1e-12 or y <= 1e-12:
        return 0.0
    cos = (x * x + y * y - z * z) / (2 * x * y)
    return math.degrees(math.acos(max(-1.0, min(1.0, cos))))


def _tri_angles(points: dict, tri: list) -> list[float] | None:
    try:
        a, b, c = (_pt(points, name, "triangle") for name in tri)
    except KeyError:
        return None
    return [_angle_at(a, b, c), _angle_at(b, a, c), _angle_at(c, a, b)]


def _tri_name(tri: list) -> str:
    return "△" + "".join(str(v) for v in tri)


def correspondence_issues(sb: dict) -> list[str]:
    """全等 / 相似校验里，顶点顺序与实际对应不上时逐条点名。"""
    points = storyboard_points(sb)
    out: list[str] = []
    for check in sb.get("checks") or []:
        if not isinstance(check, dict) or check.get("type") != "geom":
            continue
        op = str(check.get("op") or "")
        if op not in ("congruent", "similar"):
            continue
        left = [str(v) for v in (check.get("left") or [])]
        right = [str(v) for v in (check.get("right") or [])]
        if len(left) != 3 or len(right) != 3:
            continue
        la = _tri_angles(points, left)
        ra = _tri_angles(points, right)
        if not la or not ra:
            continue
        wrong = [
            (i, left[i], right[i], la[i], ra[i])
            for i in range(3)
            if abs(la[i] - ra[i]) > TOL_DEG
        ]
        if not wrong:
            continue
        pairs = "，".join(
            f"{l}↔{r}（{a:.1f}° / {b:.1f}°）" for _, l, r, a, b in wrong
        )
        kind = "相似" if op == "similar" else "全等"
        out.append(
            f"{kind}校验 {check.get('id')} 的顶点顺序不对：{_tri_name(left)} 与 {_tri_name(right)} 按书写顺序对应时，"
            f"{pairs}；把 right 的顺序调整成真正的对应顶点"
        )
    return out


def derive_from_congruence(sb: dict, claim: str) -> list[str]:
    """给一句板书结论找「由全等 / 相似推出」的依据（按顶点对应）。

    返回形如 ["△ABC≌△DEF（SSS）→ AB=DE"] 的说明；找不到返回空列表。
    只处理最直接的两种结论：两条线段相等、两个角相等。
    """
    points = storyboard_points(sb)
    text = str(claim or "")
    pairs = _equality_pairs(text)
    if not pairs:
        return []
    out: list[str] = []
    for check in sb.get("checks") or []:
        if not isinstance(check, dict) or check.get("type") != "geom":
            continue
        op = str(check.get("op") or "")
        if op not in ("congruent", "similar"):
            continue
        left = [str(v) for v in (check.get("left") or [])]
        right = [str(v) for v in (check.get("right") or [])]
        if len(left) != 3 or len(right) != 3:
            continue
        mapping = {left[i]: right[i] for i in range(3)}
        la = _tri_angles(points, left)
        ra = _tri_angles(points, right)
        if not la or not ra:
            continue
        if any(abs(la[i] - ra[i]) > TOL_DEG for i in range(3)):
            continue  # 对应关系本身不对，不拿它当依据
        label = f"{_tri_name(left)}{'∽' if op == 'similar' else '≌'}{_tri_name(right)}（{check.get('id')}）"
        for a, b in pairs:
            if _same_angle(a, b, mapping):
                out.append(f"{label} → {a}={b}（对应角）")
            elif _same_segment(a, b, mapping):
                out.append(f"{label} → {a}={b}（对应边）")
    return out


def _equality_pairs(text: str) -> list[tuple[str, str]]:
    """从 "PE=PF"、"\\angle BAD=\\angle EDC" 里取出等号两边的对象。"""
    pairs: list[tuple[str, str]] = []
    for part in re.split(r"[，,；;]", str(text or "")):
        if "=" not in part:
            continue
        chunks = [chunk for chunk in (_plain(x) for x in part.split("=")) if chunk]
        for a, b in zip(chunks, chunks[1:]):
            if re.fullmatch(r"[A-Z][A-Z0-9′']{0,2}", a) and re.fullmatch(r"[A-Z][A-Z0-9′']{0,2}", b):
                pairs.append((a, b))
    return pairs


def _same_segment(a: str, b: str, mapping: dict[str, str]) -> bool:
    if len(a) != 2 or len(b) != 2:
        return False
    mapped = "".join(sorted(mapping.get(ch, ch) for ch in a))
    return mapped == "".join(sorted(b))


def _same_angle(a: str, b: str, mapping: dict[str, str]) -> bool:
    if len(a) != 3 or len(b) != 3:
        return False
    # 角的三点：顶点在中间；顶点必须对应，另外两点可交换
    if mapping.get(a[1], a[1]) != b[1]:
        return False
    ends = sorted(mapping.get(ch, ch) for ch in (a[0], a[2]))
    return ends == sorted((b[0], b[2]))


def _plain(part: str) -> str:
    """去掉 LaTeX 命令、括号里的依据标注、空白，只留对象名。"""
    part = re.sub(r"\\[a-zA-Z]+", "", part)      # \angle \triangle \circ 等命令
    part = part.replace("\\(", "").replace("\\)", "").replace("$", "")
    part = part.replace("∠", "").replace("△", "")
    part = re.sub(r"[（(].*?[）)]", "", part)      # 去掉（SSS）（已知）这类标注
    return re.sub(r"\s", "", part)


def _norm_obj(name: str) -> str:
    """线段 AB / BA、角 ABC / CBA 归一到同一个写法（角保持顶点居中）。"""
    if len(name) == 2:
        return "".join(sorted(name))
    if len(name) == 3:
        left, right = sorted((name[0], name[2]))
        return left + name[1] + right
    return name


def _given_clauses(sb: dict) -> list[str]:
    """题干里给出的条件，按逗号拆成一节一节（"AB=AC"、"AD⊥BC"）。"""
    from proof_links import tokens

    texts: list[str] = []
    problem = sb.get("problem") or {}
    if isinstance(problem, dict):
        for key in ("condition", "given"):
            value = problem.get(key)
            if isinstance(value, str):
                texts.append(value)
    for check in sb.get("checks") or []:
        if isinstance(check, dict) and check.get("given") is True:
            texts.append(str(check.get("label") or ""))
    clauses: list[str] = []
    for text in texts:
        for chunk in re.split(r"[，,；;。\n]", _plain(text)):
            if chunk.strip():
                clauses.append(chunk.strip())
    return clauses


# 引用公式 / 定理 / 性质，本身就是一种依据
THEOREM_WORDS = (
    "公式", "定理", "性质", "判定", "定义", "推论", "法则", "口诀",
    "判别式", "对称", "单调", "互补", "互余", "非负",
)
# 设元 / 作图 / 列式这类操作步骤：是"做什么"，不是"断言什么"
SETUP_PREFIX = ("设", "令", "先", "目标", "联立", "配方", "检验", "作", "连", "取", "看", "画")
# 等号两边的运算符：有运算符才说明这是算式，而不是两个点的名字
OPERATOR = re.compile(r"[+\-*/^()√]")
SUPERSCRIPT = str.maketrans({"²": "**2", "³": "**3", "¹": "**1"})


def _math_plain(text: str) -> str:
    """把一行 LaTeX 算式转成 sympy 能读的 python 表达式；含中文就返回空串。"""
    s = str(text or "")
    s = s.translate(SUPERSCRIPT)
    s = s.replace("\\left", "").replace("\\right", "")
    s = re.sub(r"\\[dt]?frac\s*\{([^{}]*)\}\s*\{([^{}]*)\}", r"((\1)/(\2))", s)
    s = re.sub(r"\\sqrt\s*\{([^{}]*)\}", r"sqrt(\1)", s)
    s = s.replace("\\cdot", "*").replace("\\times", "*").replace("·", "*").replace("×", "*")
    s = s.replace("\\circ", "").replace("°", "")
    s = s.replace("\\pi", "pi").replace("π", "pi")
    s = re.sub(r"\^\s*\{([^{}]*)\}", r"**(\1)", s)
    s = s.replace("^", "**")
    s = s.replace("（", "(").replace("）", ")")
    s = re.sub(r"\\[a-zA-Z]+", "", s)
    s = s.replace("\\(", "").replace("\\)", "").replace("$", "")
    s = re.sub(r"\s", "", s)
    s = re.sub(r"\*{2}(?![A-Za-z0-9(])", "", s)      # 30^\\circ 去掉度数后剩下的空指数
    # 4x、2(x-1)、(x-2)x 这类省略乘号，sympy 读不懂，补成显式乘法
    s = re.sub(r"(\d)([a-zA-Z(])", r"\1*\2", s)
    s = re.sub(r"\)([a-zA-Z])", r")*\1", s)
    if not s or re.search(r"[^\x00-\x7f]", s):
        return ""
    return s


def _sympy_of(text: str):
    body = _math_plain(text)
    if not body or len(body) > 80:
        return None
    try:
        import sympy as sp

        return sp.sympify(body)
    except Exception:
        return None


def _algebra_license(text: str) -> tuple[str, str] | None:
    """代数课的依据：恒等变形 / 数值计算 / 列方程 / 定义 / 公式定理。

    只看等号，不猜题意：两边都能算且差为 0 才算恒等；等号右边是纯数才算数值计算；
    两边都带运算符才算列方程；左边是单个变量（y、x、l1、k1）就当定义。
    对不上就返回 None，交给上层标成"无依据"。
    """
    import sympy as sp

    body = str(text or "")
    for word in THEOREM_WORDS:
        if word in body:
            return ("theorem", f"引用「{word}」")

    head = body.lstrip("①②③④⑤⑥⑦⑧⑨ ")
    for word in SETUP_PREFIX:
        if head.startswith(word):
            return ("setup", f"「{word}」类操作步骤")

    for clause in re.split(r"[，；;。：:]", body):
        if "=" not in clause:
            continue
        chunks = [chunk for chunk in clause.split("=") if chunk.strip()]
        if len(chunks) < 2:
            continue
        exprs = [_sympy_of(chunk) for chunk in chunks]
        if len(chunks) == 2 and all(e is not None for e in exprs):
            try:
                if sp.simplify(exprs[0] - exprs[1]) == 0:
                    return ("identity", "两边恒等变形")
            except Exception:
                pass
        tail, rhs = exprs[-1], chunks[-1]
        if len(chunks) == 2 and _math_plain(rhs) in ("0", "0.0"):
            return ("equation", "列出待解方程")
        if tail is not None and getattr(tail, "is_number", False):
            # 3-m²=-1 右边是数、左边还有未知数：是待解方程，不是算出了结果
            prev = _math_plain(chunks[-2]) if len(chunks) == 2 else ""
            if len(chunks) == 2 and re.search(r"[a-z]", prev) and OPERATOR.search(prev):
                return ("equation", "列出待解方程")
            return ("compute", "算出了具体数值")
        if len(chunks) == 2 and all(e is not None for e in exprs):
            plains = [_math_plain(chunk) for chunk in chunks]
            # 只认含小写字母（x、m、k）的式子；PA+PB=AB 这种是几何结论，不是方程
            if any(OPERATOR.search(p) for p in plains) and any(re.search(r"[a-z]", p) for p in plains):
                return ("equation", "联立 / 变形得到方程")

    for clause in re.split(r"[，；;。：:]", body):
        plain = clause.replace("\\(", "").replace("\\)", "").replace("$", "").strip()
        if re.fullmatch(r"[A-Z]\s*\([^)]*\)", plain):
            return ("definition", "给出点的坐标")
        # 顶点 (m, 3-m²)、交点 (2, -1) 这类：由前面的式子算出来的坐标
        if re.fullmatch(r"[^()（）]*[（(][^（）()]*[，,][^（）()]*[）)]", plain):
            return ("compute", "算出坐标")
        if "=" not in clause:
            continue
        left = _math_plain(clause.split("=")[0])
        if re.fullmatch(r"[a-zA-Z]\d?", left):
            return ("definition", f"定义 {left}")
    return None


def license_chain(sb: dict) -> list[dict]:
    """给板书里的每一步结论找依据：直验 / 全等相似 / 传递 / 题设 / 代数变形。

    数学里一步结论能站住，无非这几条路：题设给了、有校验直接验了、
    由某条全等 / 相似按对应关系推出、由已证的等式传递过来、
    或者它本身是公式定理引用 / 恒等变形 / 定义 / 数值计算 / 列方程。
    一条都接不上，这一步就是"看着对"，需要补校验或补依据。

    代数课同样适用：恒等变形由 sympy 化简判定，数值计算看等号右边是不是数，
    列方程看两边是不是带运算符的表达式。

    返回按板书顺序排列的列表，每项 {step, section, role, text, pairs, kind, via, detail}。
    """
    from proof_links import link_claims, tokens

    rows = [
        row
        for row in link_claims(sb, ("claim", "step"))["rows"]
        if row["tokens"] or row["numbers"]
    ]
    clauses = _given_clauses(sb)
    conditions_plain = _plain("，".join(clauses))
    given_tokens = [
        {_norm_obj(t) for t in tokens(clause)} for clause in clauses
    ]

    # 已知等式图：归一化对象 → {相邻对象: 证据}
    graph: dict[str, dict[str, str]] = {}

    def remember(a: str, b: str, evidence: str) -> None:
        na, nb = _norm_obj(a), _norm_obj(b)
        if not na or not nb or na == nb:
            return
        graph.setdefault(na, {})[nb] = evidence
        graph.setdefault(nb, {})[na] = evidence

    def find_path(a: str, b: str) -> list[str] | None:
        na, nb = _norm_obj(a), _norm_obj(b)
        if na == nb:
            return [f"{a}={b}"]
        if na not in graph:
            return None
        prev: dict[str, tuple[str, str] | None] = {na: None}
        queue = [na]
        while queue:
            cur = queue.pop(0)
            for nxt, evidence in graph[cur].items():
                if nxt in prev:
                    continue
                prev[nxt] = (cur, evidence)
                if nxt == nb:
                    chain: list[str] = []
                    node = nb
                    while prev[node]:
                        parent, note = prev[node]
                        chain.append(note)
                        node = parent
                    chain.reverse()
                    return chain
                queue.append(nxt)
        return None

    # 题设里的等式先入图
    for clause in clauses:
        for a, b in _equality_pairs(clause):
            remember(a, b, f"题设 {a}={b}")

    results: list[dict] = []
    for index, item in enumerate(rows, 1):
        text = item["text"]
        pairs = _equality_pairs(text)
        entry = {
            "step": index,
            "section": item["section"],
            "role": str(item["row"].get("role") or item["row"].get("kind") or ""),
            "text": text,
            "pairs": pairs,
            "kind": "none",
            "via": [],
            "detail": "",
        }
        if item["acknowledged"]:
            entry["kind"] = "acknowledged"
            entry["detail"] = "作者标注机器验不了"
        elif item["verified"]:
            entry["kind"] = "direct"
            entry["via"] = list(item["check_ids"])
            entry["detail"] = f"校验 {'、'.join(item['check_ids'])} 直接验"
        else:
            derived = derive_from_congruence(sb, text)
            if derived:
                entry["kind"] = "congruence"
                entry["via"] = derived
                entry["detail"] = derived[0]
            else:
                for a, b in pairs:
                    na, nb = _norm_obj(a), _norm_obj(b)
                    if any(na in toks and nb in toks for toks in given_tokens):
                        entry["kind"] = "given"
                        entry["detail"] = f"题设 {a}={b}"
                        break
                if entry["kind"] == "none" and "=" in text:
                    # 数值式子（AB=5、∠A=30°）在题设里原样出现过，也算题设给的
                    row_plain = _plain(text)
                    if len(row_plain) >= 3 and row_plain in conditions_plain:
                        entry["kind"] = "given"
                        entry["detail"] = "题设原句"
                if entry["kind"] == "none":
                    for a, b in pairs:
                        chain = find_path(a, b)
                        if chain:
                            entry["kind"] = "transitive"
                            entry["via"] = chain
                            entry["detail"] = "；".join(chain) + f" ⇒ {a}={b}"
                            break
                if entry["kind"] == "none":
                    # 代数课：恒等变形 / 数值计算 / 列方程 / 定义 / 公式定理
                    algebra = _algebra_license(text)
                    if algebra:
                        entry["kind"], entry["detail"] = algebra
        # 只有站得住的结论才并入"已知"图
        if entry["kind"] in ("direct", "congruence", "transitive", "given"):
            for a, b in pairs:
                remember(a, b, f"{a}={b}（第{index}步）")
        results.append(entry)
    return results


# ------------------------------------------------------------ 全等 / 相似的判定条件
# 判定条件 → 需要凑齐的前提（s=对应边相等，a=对应角相等，r=顶点处是直角）。
# 下标指 left / right 的第几个顶点：(i,j) 是两点连线，a(i,j,k) 是以 i 为顶点的角。
CRITERIA: dict[str, list[list[tuple]]] = {
    "SSS": [[("s", 0, 1), ("s", 1, 2), ("s", 0, 2)]],
    "SAS": [
        [("s", 0, 1), ("s", 0, 2), ("a", 0, 1, 2)],
        [("s", 0, 1), ("s", 1, 2), ("a", 1, 0, 2)],
        [("s", 0, 2), ("s", 1, 2), ("a", 2, 0, 1)],
    ],
    "ASA": [
        [("a", 0, 1, 2), ("a", 1, 0, 2), ("s", 0, 1)],
        [("a", 1, 0, 2), ("a", 2, 0, 1), ("s", 1, 2)],
        [("a", 0, 1, 2), ("a", 2, 0, 1), ("s", 0, 2)],
    ],
    "AAS": [
        [a1, a2, side]
        for a1, a2 in (
            (("a", 0, 1, 2), ("a", 1, 0, 2)),
            (("a", 0, 1, 2), ("a", 2, 0, 1)),
            (("a", 1, 0, 2), ("a", 2, 0, 1)),
        )
        for side in (("s", 0, 1), ("s", 1, 2), ("s", 0, 2))
    ],
    "HL": [
        [("r", i, j, k), ("s", j, k), ("s", i, j)]
        for i, j, k in ((0, 1, 2), (0, 2, 1), (1, 0, 2), (1, 2, 0), (2, 0, 1), (2, 1, 0))
    ],
    "AA": [
        [("a", 0, 1, 2), ("a", 1, 0, 2)],
        [("a", 0, 1, 2), ("a", 2, 0, 1)],
        [("a", 1, 0, 2), ("a", 2, 0, 1)],
    ],
}
PT_EPS = 1e-6


def _same_pt(p, q) -> bool:
    return abs(p[0] - q[0]) <= PT_EPS and abs(p[1] - q[1]) <= PT_EPS


def _same_seg(p1, p2, q1, q2) -> bool:
    return (_same_pt(p1, q1) and _same_pt(p2, q2)) or (_same_pt(p1, q2) and _same_pt(p2, q1))


def _same_ray(v, p, v2, q) -> bool:
    """同一起点、同一方向的射线（因为 E 在 AB 上，∠BAE 和 ∠PAE 其实是同一个角）。"""
    if not _same_pt(v, v2):
        return False
    ux, uy = p[0] - v[0], p[1] - v[1]
    wx, wy = q[0] - v[0], q[1] - v[1]
    nu, nw = math.hypot(ux, uy), math.hypot(wx, wy)
    if nu < 1e-9 or nw < 1e-9:
        return False
    return abs(ux * wy - uy * wx) / (nu * nw) < 0.02 and (ux * wx + uy * wy) / (nu * nw) > 0


def _same_angle_pts(a1, a2) -> bool:
    """两个角（起点-顶点-终点）是不是同一个角。"""
    return _same_pt(a1[1], a2[1]) and (
        (_same_ray(a1[1], a1[0], a2[1], a2[0]) and _same_ray(a1[1], a1[2], a2[1], a2[2]))
        or (_same_ray(a1[1], a1[0], a2[1], a2[2]) and _same_ray(a1[1], a1[2], a2[1], a2[0]))
    )


def _line_cross(p1, p2, q1, q2):
    d = (p2[0] - p1[0]) * (q2[1] - q1[1]) - (p2[1] - p1[1]) * (q2[0] - q1[0])
    if abs(d) < 1e-12:
        return None
    u = ((q1[0] - p1[0]) * (q2[1] - q1[1]) - (q1[1] - p1[1]) * (q2[0] - q1[0])) / d
    return (p1[0] + u * (p2[0] - p1[0]), p1[1] + u * (p2[1] - p1[1]))


def _seg_key(p, q) -> tuple:
    a = (round(p[0], 6), round(p[1], 6))
    b = (round(q[0], 6), round(q[1], 6))
    return (a, b) if a <= b else (b, a)


def _seg_graph(assertions: list) -> dict:
    """线段相等关系图：节点是线段，边上的数字是"两段长度之比"。"""
    graph: dict = {}
    for (p1, p2), (q1, q2) in assertions:
        l1 = math.hypot(p2[0] - p1[0], p2[1] - p1[1])
        l2 = math.hypot(q2[0] - q1[0], q2[1] - q1[1])
        if l1 <= 1e-9 or l2 <= 1e-9:
            continue
        k1, k2 = _seg_key(p1, p2), _seg_key(q1, q2)
        ratio = l1 / l2
        graph.setdefault(k1, []).append((k2, ratio))
        graph.setdefault(k2, []).append((k1, 1.0 / ratio))
    return graph


def _seg_ratio(start, end, graph: dict) -> float | None:
    """顺着相等关系（含中点给出的 1:1）推两段长度之比；推不出来返回 None。"""
    if start == end:
        return 1.0
    if start not in graph:
        return None
    seen = {start: 1.0}
    queue = [start]
    while queue:
        cur = queue.pop(0)
        for nxt, ratio in graph[cur]:
            if nxt in seen:
                continue
            value = seen[cur] * ratio
            if nxt == end:
                return value
            seen[nxt] = value
            queue.append(nxt)
    return None


def _board_rows(sb: dict) -> list[str]:
    out: list[str] = []
    for sec in sb.get("sections") or []:
        for row in sec.get("board") or []:
            out.append(str(row.get("text") or ""))
    return out


def _asserted(sb: dict, points: dict, texts: list[str]) -> tuple[list, list, list]:
    """哪两段线段 / 哪两个角已经被明确断言相等（校验、题设、前面的板书）。"""
    segs: list = []
    angs: list = []
    verts: list = []

    def resolve(name: str):
        if len(name) not in (1, 2, 3):
            return None
        if any(ch not in points for ch in name):
            return None
        return tuple(points[ch] for ch in name)

    def add_pair(a: str, b: str) -> None:
        pa, pb = resolve(a), resolve(b)
        if not pa or not pb:
            return
        if len(a) == 2 and len(b) == 2:
            segs.append(((pa[0], pa[1]), (pb[0], pb[1])))
        elif len(a) == 3 and len(b) == 3:
            angs.append((pa, pb))
        elif len(a) == 1 and len(b) == 1:
            verts.append((pa[0], pb[0]))  # 「∠B=∠C」只说了顶点，不带两条边
        elif len(a) == 1 and len(b) == 3:
            verts.append((pa[0], pb[1]))  # 「∠A=∠BCD」
        elif len(a) == 3 and len(b) == 1:
            verts.append((pa[1], pb[0]))

    def pt(name):
        return _pt(points, name, "check")

    for check in sb.get("checks") or []:
        if not isinstance(check, dict) or check.get("type") != "geom":
            continue
        op = str(check.get("op") or "")
        try:
            if op == "equal_length":
                segs.append(((pt(check["a"]), pt(check["b"])), (pt(check["c"]), pt(check["d"]))))
            elif op == "midpoint" and check.get("point"):
                p, a, b = pt(check["point"]), pt(check["a"]), pt(check["b"])
                segs.append(((p, a), (p, b)))
                segs.append(((p, a), (a, b)))  # 中点：AO = AC/2
                segs.append(((p, b), (a, b)))
            elif op == "angle_equal":
                angs.append((
                    (pt(check["from1"]), pt(check["at1"]), pt(check["to1"])),
                    (pt(check["from2"]), pt(check["at2"]), pt(check["to2"])),
                ))
        except KeyError:
            continue
    for clause in _given_clauses(sb) + list(texts):
        for a, b in _equality_pairs(clause):
            add_pair(a, b)
    return segs, angs, verts


def _right_points(sb: dict, points: dict) -> list:
    """哪些点上已经能确定有直角：垂直关系（交点是顶点）、切线（切点是顶点）、直角符号。"""
    out: list = []

    def pt(name):
        return _pt(points, name, "check")

    for check in sb.get("checks") or []:
        if not isinstance(check, dict) or check.get("type") != "geom":
            continue
        op = str(check.get("op") or "")
        try:
            if op == "perpendicular":
                a, b, c, d = pt(check["a"]), pt(check["b"]), pt(check["c"]), pt(check["d"])
                cross = _line_cross(a, b, c, d)
                if cross:
                    out.append(cross)  # 交点就是直角顶点（O 这种交点不一定写在 a/b/c/d 里）
            elif op == "tangent":
                out.append(pt(check["point"]))
        except KeyError:
            continue
    for figure in sb.get("figures") or []:
        for obj in figure.get("objects") or []:
            if isinstance(obj, dict) and obj.get("type") == "rightAngle" and obj.get("atPoint"):
                try:
                    out.append(pt(obj["atPoint"]))
                except KeyError:
                    pass
    return out


def _angle_value(triple) -> float:
    return _angle_at(triple[1], triple[0], triple[2])


def _premise_name(premise, left, right) -> str:
    kind = premise[0]
    if kind == "s":
        _, i, j = premise
        return f"{left[i]}{left[j]}={right[i]}{right[j]}"
    if kind == "a":
        _, i, j, k = premise
        return f"∠{left[j]}{left[i]}{left[k]}=∠{right[j]}{right[i]}{right[k]}"
    _, i, j, k = premise
    return f"∠{left[j]}{left[i]}{left[k]}=90°"


def _premise_ok(premise, left, right, points, seg_graph, ang_pairs, verts, rights) -> bool:
    kind = premise[0]
    try:
        if kind == "s":
            _, i, j = premise
            L = (points[left[i]], points[left[j]])
            R = (points[right[i]], points[right[j]])
            if _same_seg(L[0], L[1], R[0], R[1]):
                return True  # 公共边
            ratio = _seg_ratio(_seg_key(*L), _seg_key(*R), seg_graph)
            return ratio is not None and abs(ratio - 1.0) < 1e-3
        if kind == "a":
            _, i, j, k = premise
            L = (points[left[j]], points[left[i]], points[left[k]])
            R = (points[right[j]], points[right[i]], points[right[k]])
            if _same_angle_pts(L, R):
                return True  # 同一个角（公共角）
            for A, B in ang_pairs:
                if (_same_angle_pts(L, A) and _same_angle_pts(R, B)) or (_same_angle_pts(L, B) and _same_angle_pts(R, A)):
                    return True
            # 板书只写了「∠B=∠C」（不带两条边）：按顶点对得上就算
            for v1, v2 in verts:
                if (_same_pt(L[1], v1) and _same_pt(R[1], v2)) or (
                    _same_pt(L[1], v2) and _same_pt(R[1], v1)
                ):
                    return True
            # 两个都是直角，且各自的顶点上有垂直 / 切线 / 直角符号作证
            if abs(_angle_value(L) - 90) <= TOL_DEG and abs(_angle_value(R) - 90) <= TOL_DEG:
                return any(_same_pt(L[1], p) for p in rights) and any(_same_pt(R[1], p) for p in rights)
            return False
        _, i, j, k = premise
        for tri in (
            (points[left[j]], points[left[i]], points[left[k]]),
            (points[right[j]], points[right[i]], points[right[k]]),
        ):
            if abs(_angle_value(tri) - 90) > TOL_DEG:
                return False
            if not any(_same_pt(tri[1], p) for p in rights):
                return False
        return True
    except KeyError:
        return False


def _criterion_of(sb: dict, check: dict) -> tuple[str | None, int | None]:
    """判定条件写在哪一行（用于只取它之前的前提），返回 (条件, 行号)。"""
    crit = str(check.get("criterion") or "").strip().upper()
    if crit in CRITERIA:
        return crit, None
    left = "".join(str(v) for v in (check.get("left") or []))
    right = "".join(str(v) for v in (check.get("right") or []))
    if not left or not right:
        return None, None
    fallback: int | None = None
    for index, text in enumerate(_board_rows(sb)):
        if not re.search(r"cong|sim|≌|∽", text):
            continue
        if left not in text or right not in text:
            continue
        if fallback is None:
            fallback = index
        found = re.search(r"[（(]\s*([A-Z]{2,3})\s*[）)]", text)
        if found:
            name = found.group(1).upper()
            if name in CRITERIA:
                return name, index
    return None, fallback


def criterion_issues(sb: dict) -> list[str]:
    """全等 / 相似写了判定条件时，前提够不够。

    「△ABC≌△DCB（SSS）」要真的能用 SSS，就必须有三对对应边相等，而且这三条
    要在校验、题设或前面的结论里交代过。少一条就点名——这是"看着对"最容易
    漏的地方：结论本身数值上是对的，但板书里根本没交代全。
    """
    points = storyboard_points(sb)
    rights = _right_points(sb, points)
    rows = _board_rows(sb)
    out: list[str] = []
    for check in sb.get("checks") or []:
        if not isinstance(check, dict) or check.get("type") != "geom":
            continue
        op = str(check.get("op") or "")
        if op not in ("congruent", "similar"):
            continue
        left = [str(v) for v in (check.get("left") or [])]
        right = [str(v) for v in (check.get("right") or [])]
        if len(left) != 3 or len(right) != 3:
            continue
        crit, anchor = _criterion_of(sb, check)
        symbol = "∽" if op == "similar" else "≌"
        title = f"△{''.join(left)}{symbol}△{''.join(right)}（{check.get('id') or '未命名'}）"
        if crit is None:
            hint = "AA" if op == "similar" else "SSS / SAS / ASA / AAS / HL"
            out.append(f"{title} 没写判定依据：在括号里注明 {hint}，或在 checks 里写 criterion")
            continue
        if crit not in CRITERIA:
            continue
        if op == "similar" and crit != "AA":
            continue  # 相似的 SAS / SSS 还按比例，暂不在这里判
        # 只认这条结论之前交代过的条件，避免拿结论本身当依据
        seg_asserts, ang_asserts, vert_asserts = _asserted(
            sb, points, rows[:anchor] if anchor is not None else rows
        )
        seg_graph = _seg_graph(seg_asserts)
        best: list | None = None
        for variant in CRITERIA[crit]:
            missing = [
                premise
                for premise in variant
                if not _premise_ok(
                    premise, left, right, points, seg_graph, ang_asserts, vert_asserts, rights
                )
            ]
            if not missing:
                best = []
                break
            if best is None or len(missing) < len(best):
                best = missing
        if best:
            names = "、".join(_premise_name(premise, left, right) for premise in best)
            out.append(
                f"{title} 说用 {crit}，但前提没凑齐：缺 {names}；"
                "补一条 checks 把这些条件写上，或换成能凑齐的判定"
            )
    return out


