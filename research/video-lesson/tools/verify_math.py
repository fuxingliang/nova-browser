#!/usr/bin/env python3
"""Declarative math checks for generated storyboards (SymPy).

Storyboards carry a `checks` list. Each check is intentionally small so an LLM can
emit it and a human can audit it:

  {"type": "zero_at",  "label": "...", "expr": "(-2-x)-(2-y)-(-2-x)*(2-y)",
   "points": [{"x": 0, "y": 0}, {"x": 1, "y": 0.5}]}

  {"type": "equal",    "lhs": "...", "rhs": "...", "at": {...}}       # symbolic identity
  {"type": "value_at", "expr": "...", "at": {...}, "expect": "-4"}
  {"type": "roots",    "expr": "...", "var": "x", "expect": ["-3", "2"]}
  {"type": "sign",     "expr": "...", "at": {...}, "expect": ">0"}    # >0 / <0 / =0

Geometry checks run against the points resolved from the storyboard's own
construction objects (midpoint / foot / intersection), so a figure that is drawn
wrong is rejected before any audio or HTML is produced:

  {"type": "geom", "op": "equal_length", "label": "AB = AC", "a": "A", "b": "B", "c": "A", "d": "C"}
  {"type": "geom", "op": "length", "label": "AB = 1+√2", "a": "A", "b": "B", "expect": "1+sqrt(2)"}
  {"type": "geom", "op": "area", "label": "菱形 ABCD 面积 = 24", "points": ["A", "B", "C", "D"], "expect": "24"}
  {"type": "geom", "op": "point", "label": "顶点 V(1,-4)", "point": "V", "expect": "1,-4"}
  {"type": "geom", "op": "angle_sum", "label": "圆内接四边形对角互补", "at1": "A", "from1": "D", "to1": "B", "at2": "C", "from2": "B", "to2": "D", "expect": 180}
  {"type": "geom", "op": "perpendicular", "label": "AD ⊥ BC", "a": "A", "b": "D", "c": "B", "d": "C"}
  {"type": "geom", "op": "midpoint", "label": "D 是 BC 中点", "point": "D", "a": "B", "b": "C"}
  {"type": "geom", "op": "collinear", "label": "B、D、C 共线", "points": ["B", "D", "C"]}
  {"type": "geom", "op": "on_circle",  "label": "C 在 ⊙O 上", "point": "C", "center": "O", "through": "A"}
  {"type": "geom", "op": "arc_length", "label": "弧 AB 长 2π", "center": "O", "from": "A", "to": "B", "expect": "2*pi"}
  {"type": "geom", "op": "nondegenerate", "label": "三点不共线", "points": ["A", "B", "C"]}
  {"type": "geom", "op": "angle", "label": "∠ADB = 90°", "at": "D", "from": "A", "to": "B", "expect": 90}
  {"type": "geom", "op": "parallel", "label": "AB ∥ CD", "a": "A", "b": "B", "c": "C", "d": "D"}

A failed check blocks the build: the lesson is not written and no HTML is packaged.
"""
from __future__ import annotations

import math
import re

import sympy as sp

# 几何容差：按相对误差比较。模型给的点坐标常保留一到两位小数，
# 取整后会出现 1e-5 量级的偏差；1e-3 只放过这种取整噪声，真的画错通常差 0.1 以上。
GEOM_TOL = 1e-3


def _expr(text: str) -> sp.Expr:
    # Storyboards use Python syntax: ** for powers, * for multiplication.
    return sp.sympify(text, rational=True)


def _subs(expr: sp.Expr, at: dict) -> sp.Expr:
    mapping = {sp.Symbol(str(k)): sp.sympify(v, rational=True) for k, v in (at or {}).items()}
    return expr.subs(mapping)


def _zero(expr: sp.Expr) -> bool:
    return sp.simplify(expr) == 0


def _truth_like(value) -> bool:
    """判断一个求值结果是不是布尔量（Python bool / sympy 的 true、false、关系式）。"""
    return isinstance(value, bool) or getattr(value, "is_Boolean", False)


# --- geometry: construction solver (mirror of the player) ---------------------

def _xy(v) -> tuple[float, float]:
    if isinstance(v, dict):
        return float(v["x"]), float(v["y"])
    return float(v[0]), float(v[1])


def _solve_construction(f: dict, named: dict) -> dict:
    """Same 6-pass relation solver as `solveConstruction` in the player."""
    pts = dict(named)
    objs = f.get("objects") or []
    for _ in range(6):
        for o in objs:
            kind = o.get("type")
            if kind == "point" and o.get("x") is not None:
                pts[o["id"]] = (float(o["x"]), float(o["y"]))
            elif kind == "midpoint" and o.get("a") in pts and o.get("b") in pts:
                ax, ay = pts[o["a"]]
                bx, by = pts[o["b"]]
                pts[o["id"]] = ((ax + bx) / 2, (ay + by) / 2)
            elif kind == "foot" and o.get("p") in pts:
                line = o.get("line") or []
                if len(line) == 2 and line[0] in pts and line[1] in pts:
                    ax, ay = pts[line[0]]
                    bx, by = pts[line[1]]
                    cx, cy = pts[o["p"]]
                    dx, dy = bx - ax, by - ay
                    k = ((cx - ax) * dx + (cy - ay) * dy) / ((dx * dx + dy * dy) or 1.0)
                    pts[o["id"]] = (ax + k * dx, ay + k * dy)
            elif kind == "intersection":
                l1, l2 = o.get("l1") or [], o.get("l2") or []
                if len(l1) == 2 and len(l2) == 2 and all(p in pts for p in (*l1, *l2)):
                    a1, a2, b1, b2 = pts[l1[0]], pts[l1[1]], pts[l2[0]], pts[l2[1]]
                    d = (a2[0] - a1[0]) * (b2[1] - b1[1]) - (a2[1] - a1[1]) * (b2[0] - b1[0])
                    if abs(d) > 1e-12:
                        u = ((b1[0] - a1[0]) * (b2[1] - b1[1]) - (b1[1] - a1[1]) * (b2[0] - b1[0])) / d
                        pts[o["id"]] = (a1[0] + u * (a2[0] - a1[0]), a1[1] + u * (a2[1] - a1[1]))
    return pts


def _register(named: dict, label, x, y) -> None:
    """登记点名；"A(−1,0)" 这种把坐标写进标签的写法，同时登记别名 A。

    模型在 points 数组里常把坐标拼进 label，图元 / 标注却按 A、B 引用；
    只认全名会让线段和直角符号静默消失，这里补一个基名别名。
    """
    label = str(label).strip()
    if not label:
        return
    try:
        point = (float(x), float(y))
    except (TypeError, ValueError):
        return
    named[label] = point
    base = re.split(r"[(_^]", label)[0].strip()
    if base and base != label and base not in named:
        named[base] = point


def _transform_point(x: float, y: float, f: dict) -> tuple[float, float]:
    """与播放器 transformPoint 同口径：平移 / 旋转 / 轴对称后的像点坐标。"""
    op = str(f.get("op") or "translate")
    if op == "rotate":
        c = f.get("center") or [0, 0]
        cx, cy = float(c[0]), float(c[1])
        a = math.radians(float(f.get("angleDeg") or 0))
        dx, dy = x - cx, y - cy
        return (cx + dx * math.cos(a) - dy * math.sin(a), cy + dx * math.sin(a) + dy * math.cos(a))
    if op == "reflect":
        seg = f.get("axis") or []
        if len(seg) < 2:
            return (x, y)
        ax, ay = float(seg[0][0]), float(seg[0][1])
        bx, by = float(seg[1][0]), float(seg[1][1])
        dx, dy = bx - ax, by - ay
        t = ((x - ax) * dx + (y - ay) * dy) / ((dx * dx + dy * dy) or 1.0)
        fx, fy = ax + t * dx, ay + t * dy
        return (2 * fx - x, 2 * fy - y)
    d = f.get("by") or [1, 0]
    return (x + float(d[0] or 0), y + float(d[1] or 0))


def resolve_points(figures: list[dict]) -> dict[str, tuple[float, float]]:
    """Resolve every named point of a storyboard into final coordinates."""
    named: dict[str, tuple[float, float]] = {}
    for f in figures or []:
        # 独立点图元：{"type":"point","label":"A","x":0,"y":0}
        if f.get("type") == "point" and f.get("label") is not None:
            _register(named, f["label"], f.get("x"), f.get("y"))
        for v in f.get("vertices") or []:
            if v.get("label"):
                _register(named, v["label"], v.get("x"), v.get("y"))
        if f.get("type") == "transform":
            labels = f.get("imageLabels") or []
            for i, v in enumerate(f.get("vertices") or []):
                try:
                    img = _transform_point(float(v.get("x") or 0), float(v.get("y") or 0), f)
                except (TypeError, ValueError):
                    continue
                label = labels[i] if i < len(labels) else (str(v.get("label") or "") + "′")
                if label:
                    _register(named, label, *img)
        for p in f.get("points") or []:
            if p.get("label"):
                _register(named, p["label"], p.get("x"), p.get("y"))
        if f.get("type") == "construction":
            named.update(_solve_construction(f, named))
    return named


def storyboard_points(sb: dict) -> dict[str, tuple[float, float]]:
    figs: list[dict] = list(sb.get("figures") or [])
    for sec in sb.get("sections") or []:
        figs.extend(sec.get("figures") or [])
    return resolve_points(figs)


def auto_geom_checks(sb: dict) -> list[dict]:
    """Invariants that the drawing itself declares.

    A tick mark means "these two segments are equal"; a right-angle mark means
    "these two rays are perpendicular". If the coordinates do not satisfy them the
    figure is lying to the student, so the build must fail even when the author
    forgot to write explicit checks.
    """
    groups: list[tuple[str, list[dict]]] = []
    if sb.get("figures"):
        groups.append(("top", list(sb["figures"])))
    for sec in sb.get("sections") or []:
        if sec.get("figures"):
            groups.append((str(sec.get("id")), list(sec["figures"])))

    # 标注引用的点没定义（模型漏画 / 名字写错）时不生成校验：
    # 这类"装饰性标注"不该让整节课生成失败，交给 lint 的 mark-refs 提示模型改一次。
    try:
        known = storyboard_points(sb)
    except Exception:
        known = {}

    def resolvable(*refs) -> bool:
        return all(isinstance(r, str) and r in known for r in refs)

    ticks: dict[tuple[str, str], list[tuple[str, str]]] = {}
    checks: list[dict] = []
    for container, figs in groups:
        for f in figs:
            marks = list(f.get("objects") or []) + ([f] if f.get("type") in ("ticks", "rightAngle") else [])
            for o in marks:
                if o.get("type") == "ticks" and o.get("from") and o.get("to"):
                    if not resolvable(str(o["from"]), str(o["to"])):
                        continue
                    # 同一段里相同道数才视为一组；跨段不合并，
                    # 否则 AB=CD 和 AO=OC 这种不同组会被误当成传递等式。
                    ticks.setdefault((container, str(o.get("count", 1))), []).append(
                        (str(o["from"]), str(o["to"]))
                    )
                elif o.get("type") == "rightAngle" and o.get("atPoint") and o.get("from") and o.get("to"):
                    if not resolvable(str(o["atPoint"]), str(o["from"]), str(o["to"])):
                        continue
                    checks.append(
                        {
                            "type": "geom",
                            "op": "angle",
                            "at": o["atPoint"],
                            "from": o["from"],
                            "to": o["to"],
                            "expect": 90,
                            "label": f"直角符号（∠{o['from']}{o['atPoint']}{o['to']}＝90°）",
                        }
                    )
    for (_, count), segs in ticks.items():
        # 一组刚好两条才无歧义；三条以上无法判断模型想怎么分组，交给显式 checks
        if len(segs) != 2:
            continue
        a, b = segs[0]
        c, d = segs[1]
        if not resolvable(a, b, c, d):
            continue
        checks.append(
            {
                "type": "geom",
                "op": "equal_length",
                "a": a,
                "b": b,
                "c": c,
                "d": d,
                "label": f"同标记（{count} 道）线段等长：{a}{b} = {c}{d}",
            }
        )
    return checks


def _pt(points: dict, ref, what: str) -> tuple[float, float]:
    if isinstance(ref, str):
        if ref not in points:
            raise KeyError(f"{what}: point '{ref}' is not defined by any figure")
        return points[ref]
    return _xy(ref)


def _vec(p, q):
    return (q[0] - p[0], q[1] - p[1])


def _dist(p, q) -> float:
    return math.hypot(q[0] - p[0], q[1] - p[1])


def _geom_check(c: dict, points: dict) -> dict:
    op = c.get("op")
    tol = float(c.get("tol", GEOM_TOL))
    detail = ""

    def seg(key_a="a", key_b="b"):
        p = _pt(points, c[key_a], "a")
        q = _pt(points, c[key_b], "b")
        return p, q

    if op == "equal_length":
        p, q = seg()
        r, s = _pt(points, c["c"], "c"), _pt(points, c["d"], "d")
        d1, d2 = _dist(p, q), _dist(r, s)
        ok = abs(d1 - d2) <= tol * max(1.0, d1, d2)
        detail = f"{c['a']}{c['b']} = {d1:.6g}, {c['c']}{c['d']} = {d2:.6g}"

    elif op in ("congruent", "similar"):
        left = [str(n) for n in (c.get("left") or [])]
        right = [str(n) for n in (c.get("right") or [])]
        if len(left) != 3 or len(right) != 3:
            raise ValueError(f"{op} needs exactly 3 points on each side (left / right)")
        t1 = [_pt(points, n, "left") for n in left]
        t2 = [_pt(points, n, "right") for n in right]
        s1 = sorted([_dist(t1[0], t1[1]), _dist(t1[1], t1[2]), _dist(t1[2], t1[0])])
        s2 = sorted([_dist(t2[0], t2[1]), _dist(t2[1], t2[2]), _dist(t2[2], t2[0])])
        if s1[0] <= 1e-12 or s2[0] <= 1e-12:
            raise ValueError("degenerate triangle (zero side)")
        sides1 = [round(v, 6) for v in s1]
        sides2 = [round(v, 6) for v in s2]
        if op == "congruent":
            ok = all(abs(x - y) <= tol * max(1.0, x, y) for x, y in zip(s1, s2))
            detail = f"{''.join(left)} sides={sides1}, {''.join(right)} sides={sides2}"
        else:
            ratio = s1[0] / s2[0]
            ok = all(abs(s1[i] - s2[i] * ratio) <= tol * max(1.0, s1[i]) for i in range(3))
            if ok and c.get("ratio") is not None:
                want = float(sp.sympify(c["ratio"]).evalf())
                ok = abs(ratio - want) <= tol * max(1.0, want)
                detail = f"ratio = {ratio:.6g}, expect {want:.6g}"
            else:
                detail = f"{''.join(left)} sides={sides1}, {''.join(right)} sides={sides2}, ratio={ratio:.6g}"

    elif op in ("perpendicular", "parallel"):
        p, q = seg()
        r, s = _pt(points, c["c"], "c"), _pt(points, c["d"], "d")
        u, v = _vec(p, q), _vec(r, s)
        nu, nv = math.hypot(*u), math.hypot(*v)
        if nu <= 1e-12 or nv <= 1e-12:
            raise ValueError("degenerate segment (zero length)")
        cos = (u[0] * v[0] + u[1] * v[1]) / (nu * nv)
        ok = abs(cos) <= tol if op == "perpendicular" else abs(abs(cos) - 1) <= tol
        detail = f"cos = {cos:.6g}"

    elif op == "midpoint":
        d = _pt(points, c["point"], "point")
        p, q = _pt(points, c["a"], "a"), _pt(points, c["b"], "b")
        mid = ((p[0] + q[0]) / 2, (p[1] + q[1]) / 2)
        ok = _dist(d, mid) <= tol * max(1.0, _dist(p, q))
        detail = f"{c['point']} = ({d[0]:.6g}, {d[1]:.6g}), mid = ({mid[0]:.6g}, {mid[1]:.6g})"

    elif op == "collinear":
        names = c.get("points") or []
        if len(names) < 3:
            raise ValueError("collinear needs at least 3 points")
        pts = [_pt(points, n, "points") for n in names]
        base = _vec(pts[0], pts[1])
        nb = math.hypot(*base)
        if nb <= 1e-12:
            raise ValueError("first two points coincide")
        worst = 0.0
        for p in pts[2:]:
            v = _vec(pts[0], p)
            worst = max(worst, abs(base[0] * v[1] - base[1] * v[0]) / nb)
        ok = worst <= tol * max(1.0, nb)
        detail = f"max off-line distance = {worst:.6g}"

    elif op == "on_circle":
        d = _pt(points, c["point"], "point")
        o = _pt(points, c["center"], "center")
        t = _pt(points, c["through"], "through")
        d1, d2 = _dist(d, o), _dist(t, o)
        ok = abs(d1 - d2) <= tol * max(1.0, d2)
        detail = f"{c['point']}{c['center']} = {d1:.6g}, r = {d2:.6g}"

    elif op == "arc_length":
        o = _pt(points, c["center"], "center")
        a = _pt(points, c["from"], "from")
        b = _pt(points, c["to"], "to")
        r = _dist(a, o)
        u, v = _vec(o, a), _vec(o, b)
        nu, nv = math.hypot(*u), math.hypot(*v)
        if nu <= 1e-12 or nv <= 1e-12:
            raise ValueError("degenerate arc radius")
        cos = max(-1.0, min(1.0, (u[0] * v[0] + u[1] * v[1]) / (nu * nv)))
        ang = math.acos(cos)
        if c.get("major"):
            ang = math.pi * 2 - ang
        length = r * ang
        expect = float(sp.sympify(c["expect"]).evalf())
        ok = abs(length - expect) <= tol * max(1.0, expect)
        detail = f"arc = {length:.6g}, expect {expect:.6g}"

    elif op == "angle_equal":
        def ray_angle(at, frm, to):
            v = _pt(points, at, "at")
            p = _pt(points, frm, "from")
            q = _pt(points, to, "to")
            u, w = _vec(v, p), _vec(v, q)
            nu, nw = math.hypot(*u), math.hypot(*w)
            if nu <= 1e-12 or nw <= 1e-12:
                raise ValueError("degenerate angle_equal (zero-length ray)")
            return math.degrees(
                math.acos(max(-1.0, min(1.0, (u[0] * w[0] + u[1] * w[1]) / (nu * nw))))
            )

        d1 = ray_angle(c["at1"], c["from1"], c["to1"])
        d2 = ray_angle(c["at2"], c["from2"], c["to2"])
        ok = abs(d1 - d2) <= float(c.get("deg_tol", 0.05))
        detail = (
            f"∠{c['from1']}{c['at1']}{c['to1']} = {d1:.6g}°, "
            f"∠{c['from2']}{c['at2']}{c['to2']} = {d2:.6g}°"
        )

    elif op == "concyclic":
        names = [str(n) for n in (c.get("points") or [])]
        if len(names) < 4:
            raise ValueError("concyclic needs at least 4 points")
        pts = [_pt(points, n, "points") for n in names]
        (x1, y1), (x2, y2), (x3, y3) = pts[0], pts[1], pts[2]
        det = 2 * (x1 * (y2 - y3) + x2 * (y3 - y1) + x3 * (y1 - y2))
        if abs(det) <= 1e-12:
            raise ValueError("first three points are collinear (no circle)")
        s1, s2, s3 = x1 * x1 + y1 * y1, x2 * x2 + y2 * y2, x3 * x3 + y3 * y3
        ux = (s1 * (y2 - y3) + s2 * (y3 - y1) + s3 * (y1 - y2)) / det
        uy = (s1 * (x3 - x2) + s2 * (x1 - x3) + s3 * (x2 - x1)) / det
        radius = math.hypot(x1 - ux, y1 - uy)
        worst = max(abs(math.hypot(p[0] - ux, p[1] - uy) - radius) for p in pts[3:])
        ok = worst <= tol * max(1.0, radius)
        detail = f"center=({ux:.6g}, {uy:.6g}), r={radius:.6g}, max |d-r|={worst:.6g}"

    elif op == "tangent":
        # 直线 AB 与圆（圆心 O，过圆上一点 through）相切于 point
        p, q = seg()
        t = _pt(points, c["point"], "point")
        o = _pt(points, c["center"], "center")
        ref = _pt(points, c["through"], "through")
        u = _vec(p, q)
        nu = math.hypot(*u)
        if nu <= 1e-12:
            raise ValueError("degenerate tangent line")
        radius = _dist(o, ref)
        dist_line = abs(u[0] * (t[1] - p[1]) - u[1] * (t[0] - p[0])) / nu
        rad = _vec(o, t)
        dot = rad[0] * u[0] + rad[1] * u[1]
        ok_line = dist_line <= tol * max(1.0, radius)
        ok_radius = abs(_dist(o, t) - radius) <= tol * max(1.0, radius)
        ok_perp = abs(dot) <= tol * max(1.0, nu * max(1.0, radius))
        ok = ok_line and ok_radius and ok_perp
        detail = (
            f"dist(T,line)={dist_line:.6g}, |OT|={_dist(o, t):.6g}, r={radius:.6g}, "
            f"OT·AB={dot:.6g}"
        )

    elif op == "nondegenerate":
        names = c.get("points") or []
        if len(names) < 3:
            raise ValueError("nondegenerate needs 3 points")
        p, q, r = (_pt(points, n, "points") for n in names[:3])
        area2 = abs((q[0] - p[0]) * (r[1] - p[1]) - (q[1] - p[1]) * (r[0] - p[0]))
        ok = area2 > tol
        detail = f"2*area = {area2:.6g}"

    elif op == "point":
        p = _pt(points, c["point"], "point")
        raw = str(c["expect"]).replace("，", ",").split(",")
        if len(raw) != 2:
            raise ValueError("point expect must be 'x,y'")
        ex = float(sp.sympify(raw[0]).evalf())
        ey = float(sp.sympify(raw[1]).evalf())
        ok = (
            abs(p[0] - ex) <= tol * max(1.0, abs(ex))
            and abs(p[1] - ey) <= tol * max(1.0, abs(ey))
        )
        detail = f"{c['point']} = ({p[0]:.6g}, {p[1]:.6g}), expect ({ex:.6g}, {ey:.6g})"

    elif op == "angle_sum":
        v1 = _pt(points, c["at1"], "at1")
        p1 = _pt(points, c["from1"], "from1")
        q1 = _pt(points, c["to1"], "to1")
        v2 = _pt(points, c["at2"], "at2")
        p2 = _pt(points, c["from2"], "from2")
        q2 = _pt(points, c["to2"], "to2")

        def _angle(v, p, q):
            u, w = _vec(v, p), _vec(v, q)
            nu, nw = math.hypot(*u), math.hypot(*w)
            if nu <= 1e-12 or nw <= 1e-12:
                raise ValueError("degenerate angle_sum (zero-length ray)")
            return math.degrees(math.acos(max(-1.0, min(1.0, (u[0] * w[0] + u[1] * w[1]) / (nu * nw)))))

        deg = _angle(v1, p1, q1) + _angle(v2, p2, q2)
        expect = float(c["expect"])
        ok = abs(deg - expect) <= float(c.get("deg_tol", 0.05))
        detail = f"angle sum = {deg:.6g}°, expect {expect:g}°"

    elif op == "area":
        names = c.get("points") or []
        if len(names) < 3:
            raise ValueError("area needs at least 3 points")
        poly = [_pt(points, n, "points") for n in names]
        total = 0.0
        for index, p in enumerate(poly):
            q = poly[(index + 1) % len(poly)]
            total += p[0] * q[1] - q[0] * p[1]
        value = abs(total) / 2
        expect = float(sp.sympify(c["expect"]).evalf())
        ok = abs(value - expect) <= tol * max(1.0, expect)
        detail = f"area = {value:.6g}, expect {expect:.6g}"

    elif op == "length":
        # 最终答案经常是"AB = 1+√2"这种带根号的长度：直接和 expect 比数值，
        # 这样目标答案本身也有一条 check，而不只是验构图关系。
        p, q = seg()
        value = _dist(p, q)
        expect = float(sp.sympify(c["expect"]).evalf())
        ok = abs(value - expect) <= tol * max(1.0, expect)
        detail = f"{c['a']}{c['b']} = {value:.6g}, expect {expect:.6g}"

    elif op == "angle":
        v = _pt(points, c["at"], "at")
        p = _pt(points, c["from"], "from")
        q = _pt(points, c["to"], "to")
        u, w = _vec(v, p), _vec(v, q)
        nu, nw = math.hypot(*u), math.hypot(*w)
        if nu <= 1e-12 or nw <= 1e-12:
            raise ValueError("degenerate angle (zero-length ray)")
        deg = math.degrees(math.acos(max(-1.0, min(1.0, (u[0] * w[0] + u[1] * w[1]) / (nu * nw)))))
        expect = float(c["expect"])
        # 角度用绝对容差：模型给的点坐标常保留一到两位小数，取整后角度会差万分之几度，
        # 默认 0.05° 只放过这种坐标取整噪声；真的算错角通常差好几度。
        ok = abs(deg - expect) <= float(c.get("deg_tol", 0.05))
        detail = f"angle = {deg:.6g}°, expect {expect:g}°"

    else:
        raise ValueError(f"unknown geometry op: {op}")

    return {"label": c.get("label") or f"geom:{op}", "type": "geom", "ok": ok, "detail": detail}


def _one_check(c: dict, points: dict | None = None) -> dict:
    kind = c.get("type")
    label = c.get("label") or kind
    detail = ""

    if kind == "geom":
        return _geom_check(c, points or {})

    if kind == "zero_at":
        expr = _expr(c["expr"])
        points = c.get("points") or [c.get("at") or {}]
        bad = []
        for point in points:
            value = sp.simplify(_subs(expr, point))
            if value != 0:
                bad.append({"at": point, "value": str(value)})
        ok = not bad
        if bad:
            detail = f"non-zero at {bad}"

    elif kind == "equal":
        diff = sp.simplify(_expr(c["lhs"]) - _expr(c["rhs"]))
        if c.get("at"):
            diff = sp.simplify(_subs(diff, c["at"]))
        ok = diff == 0
        if not ok:
            detail = f"lhs - rhs = {diff}"

    elif kind == "value_at":
        value = sp.simplify(_subs(_expr(c["expr"]), c.get("at") or {}))
        expect = sp.sympify(c["expect"], rational=True)
        if _truth_like(value) or _truth_like(expect):
            # 模型有时把校验写成 "3-1>0" / expect "True"，sympy 会得到布尔值，不能直接相减
            ok = bool(value) == bool(expect)
        else:
            ok = sp.simplify(value - expect) == 0
        if not ok:
            detail = f"value = {value}, expect {expect}"

    elif kind == "roots":
        var = sp.Symbol(c.get("var", "x"))
        found = sp.solve(sp.Eq(_expr(c["expr"]), 0), var)
        expect = [sp.sympify(v, rational=True) for v in c["expect"]]
        ok = len(found) == len(expect) and all(
            any(sp.simplify(f - e) == 0 for f in found) for e in expect
        )
        if not ok:
            detail = f"solutions {found}, expect {expect}"

    elif kind == "sign":
        value = sp.simplify(_subs(_expr(c["expr"]), c.get("at") or {}))
        expect = str(c["expect"]).replace(" ", "")
        if expect in (">0", "> 0"):
            ok = bool(value > 0)
        elif expect in ("<0", "< 0"):
            ok = bool(value < 0)
        elif expect in ("=0", "==0"):
            ok = bool(value == 0)
        else:
            raise ValueError(f"unknown sign expectation: {c['expect']}")
        if not ok:
            detail = f"value = {value}, expect {expect}"

    elif kind == "stat":
        values = [float(v) for v in (c.get("data") or [])]
        if not values:
            raise ValueError("stat check needs a non-empty data list")
        op = str(c.get("op") or "mean")
        if op == "mean":
            got = sum(values) / len(values)
        elif op == "median":
            ordered = sorted(values)
            n = len(ordered)
            got = ordered[n // 2] if n % 2 else (ordered[n // 2 - 1] + ordered[n // 2]) / 2
        elif op == "mode":
            counts: dict[float, int] = {}
            for v in values:
                counts[v] = counts.get(v, 0) + 1
            top = max(counts.values())
            modes = sorted(v for v, k in counts.items() if k == top)
            # 每个数都只出现一次、或出现次数最多的不止一个，都视为没有唯一众数
            got = modes[0] if len(modes) == 1 and top > 1 else None
        elif op == "variance":
            mean = sum(values) / len(values)
            # 初中教材的方差除以 n（总体方差），不是除以 n-1
            got = sum((v - mean) ** 2 for v in values) / len(values)
        else:
            raise ValueError(f"unknown stat op: {op}")
        expect = float(sp.sympify(c["expect"]).evalf())
        ok = got is not None and abs(got - expect) <= 1e-9 * max(1.0, abs(expect))
        detail = f"{op} = {'无唯一众数' if got is None else f'{got:.6g}'}, expect {expect:g}"

    else:
        raise ValueError(f"unknown check type: {kind}")

    return {"label": label, "type": kind, "ok": ok, "detail": detail}


def run_checks(checks: list[dict], points: dict | None = None) -> list[dict]:
    results = []
    for c in checks or []:
        try:
            results.append(_one_check(c, points))
        except Exception as exc:  # a malformed check must fail closed
            results.append(
                {
                    "label": c.get("label") or c.get("type", "?"),
                    "type": c.get("type", "?"),
                    "ok": False,
                    "detail": f"{type(exc).__name__}: {exc}",
                }
            )
    return results


# --- self-test: known-wrong statements that MUST be rejected -------------------
SELFTEST_BAD = [
    {
        "label": "hyperframe 旧讲稿把 (0.5, 3) 当成靓点",
        "type": "zero_at",
        "expr": "x+y-x*y",
        "points": [{"x": 0.5, "y": 3}],
    },
    {
        "label": "k=2 时判别式并非大于 0",
        "type": "sign",
        "expr": "k**2-4*k",
        "at": {"k": 2},
        "expect": ">0",
    },
    {
        "label": "x^2+x-6 的根不是 -2 与 3",
        "type": "roots",
        "expr": "x**2+x-6",
        "var": "x",
        "expect": ["-2", "3"],
    },
    # 几何：坐标写歪了，等长 / 垂直 / 中点都应报错
    {
        "label": "把 A 挪到 (3, 5) 后 AB ≠ AC",
        "type": "geom",
        "op": "equal_length",
        "a": "A",
        "b": "B",
        "c": "A",
        "d": "C",
    },
    {
        "label": "底边上的点不在中点时垂直不成立",
        "type": "geom",
        "op": "perpendicular",
        "a": "A",
        "b": "D",
        "c": "B",
        "d": "C",
    },
    {
        "label": "AB 的长度不是 1",
        "type": "geom",
        "op": "length",
        "a": "A",
        "b": "B",
        "expect": "1",
    },
    {
        "label": "三角形 ABC 的面积不是 1",
        "type": "geom",
        "op": "area",
        "points": ["A", "B", "C"],
        "expect": "1",
    },
    {
        "label": "A 不在 (0,0)",
        "type": "geom",
        "op": "point",
        "point": "A",
        "expect": "0,0",
    },
    {
        "label": "△ABC 与 △ABD 并不全等",
        "type": "geom",
        "op": "congruent",
        "left": ["A", "B", "C"],
        "right": ["A", "B", "D"],
    },
    {
        "label": "△ABC 与 △ABD 并不相似",
        "type": "geom",
        "op": "similar",
        "left": ["A", "B", "C"],
        "right": ["A", "B", "D"],
    },
    {
        "label": "∠ABC 与 ∠ACB 并不相等",
        "type": "geom",
        "op": "angle_equal",
        "at1": "B",
        "from1": "A",
        "to1": "C",
        "at2": "C",
        "from2": "A",
        "to2": "B",
    },
    {
        "label": "A、B、C、D 不共圆",
        "type": "geom",
        "op": "concyclic",
        "points": ["A", "B", "C", "D"],
    },
    {
        "label": "AB 不是圆 C 在 D 处的切线",
        "type": "geom",
        "op": "tangent",
        "a": "A",
        "b": "B",
        "point": "D",
        "center": "C",
        "through": "A",
    },
]

SELFTEST_GEOM_BAD_POINTS = {"A": (3.5, 5.0), "B": (0.0, 0.0), "C": (6.0, 0.0), "D": (1.0, 0.0)}


def selftest() -> dict:
    flat = [c for c in SELFTEST_BAD if c["type"] != "geom"]
    geom = [c for c in SELFTEST_BAD if c["type"] == "geom"]
    results = run_checks(flat) + run_checks(geom, SELFTEST_GEOM_BAD_POINTS)
    caught = sum(1 for r in results if not r["ok"])
    return {
        "cases": len(results),
        "caught": caught,
        "passed": caught == len(results),
        "results": results,
    }


if __name__ == "__main__":
    import json

    print(json.dumps(selftest(), ensure_ascii=False, indent=2))
