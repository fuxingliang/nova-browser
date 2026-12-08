# 灵犀使用速查 · Nova 几何渲染三件套（radius / reflect / net）

> 面向：灵犀（产出 `lesson.yaml` 的一侧）。配套完整契约见《灵犀产出规范（Nova装配契约）.md》。
> 日期：2026-12-06 · 对应 Nova 1.9.199（模板 125）。
> **分工一句话**：灵犀写「教学意图 + 关系」，Nova 算「坐标 + 渲染 + 校验」。导入 lesson.yaml 后按规格装配，**0 次模型调用**。

---

## 0. 三十秒上手

```yaml
meta: {title: 角的比较与运算, grade: 七年级, subject: 数学, minutes: 45}
slides:
  - title: 折纸作角平分线
    type: demo
    cycle: 探究新知
    do: 看折叠过程
    minutes: 4
    stem: 把 ∠AOB 沿折痕 OC 折叠，使 OA 与 OB 重合
    geo:
      anim: reflect
      axis: [O, C]          # 折痕 = 两个点名
      step: 2               # 动画在第 2 拍播
      objects:
        - {id: O, type: point, x: 20, y: 75}
        - {id: A, type: point, x: 87, y: 63.2}
        - {id: B, type: point, x: 54, y: 16.1}
        - {id: C, type: point, x: 61, y: 46.3}
      shapes:
        - {type: ray, names: [O, A], step: 1}
        - {type: ray, names: [O, C], step: 1, dash: true}
        - {type: ray, names: [O, B], step: 2}
    reveals:
      - "折叠后 OA 与 OB 重合，所以 ∠AOC = ∠BOC，OC 是平分线"
```

把这份 yaml 交给 Nova「整堂课件 → 导入规格」即可。**不要**自己算折叠落点、不要手抄展开图。

---

## 1. 想演示什么 → 写什么

| 课堂意图 | 写法 | 关键参数 |
|---|---|---|
| 同一顶点两个相邻角，弧不粘连 | `marks` 里给两个 `angle` 不同 `radius` | `radius: 18` / `radius: 32`（不填=默认） |
| 一体机远看线条加粗 / 点加大 | 图元 `width: 7`（clamp 2–12）、point `dot: 9`（clamp 4–16） | 端点自动点跟随 width，不用单独字段 |
| 标注与边同色 | marks 不填 color 自动继承所属图元 color；也可显式 `color` | tick 继承 from–to 段；角继承两边 |
| 变中求不变（拖滑块看读数） | `widget: {kind: slider, min, max, step, initial, readouts:[{label, expr}], foot}` | expr 只允许 k±v/v±k/k×v；foot 走揭示；滑块常驻 |
| 折纸作角平分线 / 轴对称 | `anim: reflect` + `axis: [O,C]` | 射线场景自动带三角形阴影 |
| 矩形折一个角、求重叠面积 | `anim: reflect` + `axis:[E,F]` + `side: A` + `overlap: true` | `side` 写**点名**="折含 A 的那侧" |
| 把 A 折到 C | `crease: {perpBisector: [A, C]}` | 折痕自动=垂直平分线 |
| 把 D 折到 AB 边上、折痕过 A | `crease: {vertex: D, onto: [A,B], through: A, near: B}` | 落点 Nova 解（线圆交点） |
| 两边合拢立起（二面角/帐篷） | `side: both` + `foldAngle: 90` | 180=平贴（默认） |
| 等腰三角形沿高对折重合 | `axis: [顶点, 底边中点]`，中点用 `midpoint` | 只折一侧，翻过去与另一侧重合 |
| 正方体展开图 ↔ 正方体 | `anim: net` + `net: cube` + `which: 0..10` + `mode: fold/unfold` | 11 种自动枚举，**不要手抄** |
| 长方体展开图 ↔ 长方体 | `anim: net` + `net: cuboid` + `dims: [a,b,c]` + `which: 0..53` | 54 种自动枚举 |
| 「找对面」抢答 | net 展开态（`mode: unfold` 播到底） | 面已标 1/2/3 同色=对面；族名 141-1…33-1 自动给出 |

---

## 2. 坐标一律 Nova 算：构造点速查

只写关系，不写算出来的数：

| 想要 | 写法 |
|---|---|
| 中点 | `{id: M, type: midpoint, a: P2, b: P3}` |
| 定比分点 AE:EB=1:2 | `{id: E, type: divide, a: A, b: B, ratio: "1:2"}` |
| 垂足 | `{id: H, type: foot, p: P, line: [A, B]}` |
| 两线交点 | `{id: X, type: intersection, l1: [A,B], l2: [C,D]}` |
| 线上距 A 为 2 的点 | `{id: E, type: lineCircleIntersect, center: A, line: [A,B], r: 2}` |
| 半径=两点距离 | `through: [D, A]` 代替 `r` |
| 两圆交点（尺规） | `{type: circleIntersect, c1, c2, through1, through2, side}` |

折痕端点**可以**是这些构造点（1.9.199 起动画层能拿到解算表）。所有被引用的 id 必须在 `objects` 里声明过。

---

## 3. 不要做的事

1. **不要手抄 11/54 种展开图**——`which` 选序号即可，净图由 Nova 枚举。
2. **不要手算折叠落点 / 折痕坐标**——用 `crease` 推导或构造点。
3. **不要用 `angle` 表示折多少度**——那是 rotate 的 sweep 别名；reflect 用 `foldAngle`。
4. **多边形用凸的**——凹多边形半平面裁剪会画多余连接边，Check 会提示。
5. **`side` 尽量写点名**，别猜 ±1 法向符号。
6. 揭示是规范解答（解：开头、一行一步），条数多就拆页；`items` 用全角｜徽章。
7. 想让终帧「正好重合」：折痕须真是角平分线且两边等长（折叠保长）。

---

## 4. 自检循环（交付前必跑）

1. Nova「整堂课件 → 导入规格」装配，看步骤日志的 **Check 报错**：
   - `折痕点名解不到` → objects 里补声明 / 改 id
   - `reflect 要给 axis 或 crease` → 补折痕
   - `net: cuboid 要给 dims` → 补三边
   - `凹多边形折叠会…` → 拆成凸多边形
   - `几何构造点引用不到` → 同 1
2. 播放核对：reflect 终帧与目标重合；net 折到 90° 六面闭合、隐藏棱虚线；展开态同色同数字=对面。
3. 有回归工程时跑 `dotnet run --project tests/Nova.DeckRegression`；几何探针
   `node dist/deck-preview/check-net.js` / `check-reflect-math.js` / `check-fold-play.js`。

---

## 5. 课堂落点（与灵犀研究对齐）

- **第 6 课时 6.3.2**：P03/P04 相邻角用不同 `radius`；P09 折纸用 `reflect`（axis=[O,C]）。
- **第 9 课时复习课**：先画田字/凹字/直条多边形用 reflect 折给学生看「闭不合」→ 归纳 11 种 →
  net 展开态玩「找对面」→ 拖 `which` 看四族（141×6/231×3/222×1/33×1）。
- **培优**：给含字母展开图问「A 与谁相对」——用 net 展开态的同数字格直接验证。
- **长方体**：`dims` 换尺寸自动重算 54 种净图，可出「相对面完全相同」的观察题。

---

## 6. 滑块（1.9.200 纯数字 / 1.9.201 几何联动）

**选型一句话**：要学生「看见不变」就挂 `geo:`（拖滑块图跟着动）；只比数字大小就纯滑块。
完整字段表见契约 §2.4b（含「几何联动」小节）。

```yaml
- title: 验证：C 动起来，MN 变吗？
  type: practice
  stem: AB＝10，M、N 是 AC、CB 中点。拖 AC，MN 变吗？
  widget:
    kind: slider
    label: AC            # ≤12 字
    min: 2
    max: 8
    step: 0.5            # 用 0.5 / 0.25 这类二进制精确步长，别用 0.1
    initial: 4
    readouts:            # 1–4 条
      - {label: CB＝10－AC＝, expr: 10 - v}
      - {label: MN＝, expr: 5}        # 纯常数 = 不变量常驻读出
    foot: C 怎么动，MN＝½AB＝5 不变   # ≤40 字，走揭示闸门
  geo:                   # 挂上就是联动页：画布在上、滑块在下
    caption: 拖动看 C、M、N 一起动
    objects:
      - {id: A, type: point, x: 10, y: 50}
      - {id: B, type: point, x: 90, y: 50}
      - {id: C, type: point, x: 10 + v * 8, y: 50}   # 坐标算式：唯一变量 v
      - {id: M, type: midpoint, a: A, b: C}          # 构造点自动跟随，不用自己算
      - {id: N, type: midpoint, a: C, b: B}
    shapes:
      - {type: segment, names: [A, B], labels: [A, B], step: 1}
      - {type: segment, names: [M, C], labels: ['', ''], color: '#d9480f', width: 7, step: 2}
      - {type: point, names: [M], label: M, color: '#d9480f', dot: 9, step: 2}
    marks:
      - {type: tick, from: M, to: C, label: '1', step: 2}
      - {type: len, from: M, to: N, label: MN＝5, step: 3}
  reveals:
    - "MN＝½AC＋½CB＝½AB＝5，与 C 的位置无关"
```

**五条硬规则**

1. **坐标映射自己算**：AB=10 铺到 x∈[10,90] → 每单位 8 格 → `C.x = 10 + v*8`；v 的范围要保证点落在线段内。
2. **算式文法**：坐标与读数都只认数字、`v`、`+ - * /`、括号（读数另限 `k±v / v±k / k×v / 纯常数`）。
   `Math.sin(v)`、`w`、`v = 3` 一律被 Check 拒绝。
3. **构造点交给 Nova**：中点/垂足/交点/定比分点写 `type` + 引用 id，拖滑块时每帧重算；别手算坐标。
4. **拍序**：联动页的 geo 进页全画（`step` 被忽略），`reveals` 仍点「下一步」才出；`foot` 自动并入揭示。
5. **不要做**：多滑块联动、拖点交互、角图元随滑块变（第 6/7 课场景暂缓，等第 4 课验收后再议）。

**角随滑块变（1.9.204 orbit）**：第 6/7 课不用线性算式硬移端点（角不是 v 的线性函数、还会伸缩），
给动边端点写 `orbit: {center: O, r: 40, deg: v}`——B 绕 O 纯旋转，angle 弧自动跟随，画出的角==读数。
deg 文法同坐标算式（四则+v，`90 - v` 合法）；orbit 与 x/y 互斥；center 不能是另一个 orbit 点。
样例 `golden/widget-slider-orbit.yaml`（第 6 课和定角）；探针 `check-slider-orbit.js`（画读一致 18 条）。

**自检**：Check 报 `滑块探究件参数不对`（min/step/initial/字数）、`坐标算式不对`（文法）、
`引用 v 但本页没有滑块`。探针：`node dist/deck-preview/check-slider-geo.js <plan.html>`（播放 14 条）、
`check-slider-geo-editor.js <editor.html>`（预览 8 条）。
现成可导入的样例：`tests/Nova.DeckRegression/golden/widget-slider-geo.yaml`（第4课）、
`widget-slider.yaml`（第7课纯数字）。

---

## 7. 图形变换三件（1.9.202：translate / spin / dilate）

**只写原图 + 参数，像由 Nova 生成**（A′B′C′ 自动加撇、圆半径自动 ×|k|），别手算像的坐标。

| 想演示 | 写法 |
|---|---|
| 平移 | `anim: translate` + `dx/dy`（或 `from/to` 点名定向量） |
| 旋转 | `anim: spin` + `center: O` + `angle: 90`（逆时针为正） |
| 位似 | `anim: dilate` + `center: O` + `k: 2`（k 负 = 反向；k=−1 即中心对称） |
| 轴对称 | 仍用 `anim: reflect`（真折纸，见 §1） |

三条硬规则：① 被变换图元**用 names 引用点名**（circle 可 center+r），手写 pts 被 Check 拒；
② 原图 step 1、动画 step 2，像不另占拍、进页不泄底；③ axes/numberline/func 不变换。
**动一个、静一个**（1.9.203）：不动的参照图元写 `fixed: true`（不生成像、不参与移动，可手写 pts）；
样例第五页「三角形平移、DE 不动」即混合场景。
样例 `golden/geo-transform.yaml` 四页可直接导入；探针 `check-transform.js` / `check-transform-editor.js`。

**一体机交互约定**见契约 §2.4d：Pointer Events 统一、touch-action:none、命中 ≥44px、
操作/书写分层、widgetState+重置、无 hover、投影可用、白名单校验。新交互件照 slider 模板落地；
拖点优先做「约束拖点」（沿线段/圆），自由作图留给板书工具。