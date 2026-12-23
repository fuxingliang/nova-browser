> **机器真源已进 Nova（1.9.205）**：安装目录 `contract/`（manifest.json / schema.json / guide.md / cards/ / examples/ / bundle.md）
> 由注册表+模型反射编译、随更新原子替换、sha256 自检自愈；安装根 `NOVA-CONTRACT.md` 是入口指针。
> WPS 灵犀等外部智能体读它（够得着安装目录即可，无需任何数据连接）；教学平台「教学 ▾ → 写作规范」可导出工作副本、双闸校验 yaml、复制单文件 bundle。
> 本 md 是长文解说与诊断记录；字段级口径以 contract/schema.json 的 description 为准。

# 灵犀产出规范（教案 + lesson.yaml）→ Nova 装配契约

> 版本 v1.6 · 2026-12-17 · 对应 Nova 1.9.265 / 模板 161 · 面向灵犀团队，可直接照着改。
> **目的**：让灵犀产出的 `教案.md` 与 `lesson.yaml` 一次通过 Nova「按规格装配（0 次模型调用）」主路径，产出可直接上课的课件。
>
> **路径约定**：Nova 源码根 = `G:\Nova`，下文 `DeckPlan.cs:641` 指 `G:\Nova\src\Nova.Browser\DeckPlan.cs` 第 641 行；
> 灵犀工作目录根 = `C:\Users\fuxingliang\Desktop\七年级数学 上册  2026 11 21`，下文简称 `灵犀/`；
> **本文档就放在该目录下**（`灵犀产出规范（Nova装配契约）.md`），所以 `灵犀/规范/写教案SOP.md` 也就是同目录的 `规范/写教案SOP.md`；
> 金标准样例 = `G:\Nova\tests\Nova.DeckRegression\golden\*.yaml`（**最权威的合法写法**，与本文冲突时以金标准 + 源码为准）。
>
> **本文所有字段名都在 `DeckPlan.cs` / `DeckPlan.Warnings.cs` / `WholeLessonModels.cs` 里核实存在。**
> 没出现在本文的键 = Nova 不读，写了也只是注释。

## 0. 管线与责任边界（先读这一节）

```
灵犀: 教材 PDF → 教案.md → lesson.yaml
Nova: BuildLessonFromYaml(text, title, baseDir)      ← DeckPlan.Warnings.cs:813
      → YamlLite 解析（DeckPlan.cs:1215，极简 YAML 子集）→ YamlPage 逐页取字段（:576）
      → 按 cycle 名相邻分组（Warnings.cs:848-860）→ FillCycle(trustPlan: true)（Build.cs:17）
      → Normalize（夹取上限 / 丢空块）→ Check(trustPlan: true)（校验 + 自动修复）
      → CompileSteps（编步号）→ WholeLessonHtml.Build → 单文件 HTML
```

**责任划分（这是本文所有规则的根据）**

| 事项 | 谁负责 | 依据 |
|---|---|---|
| 题干 / 答案 / 卡片 / 表格 / 图形的**内容正确性** | **灵犀 100%** | `trustPlan: true` 时 Nova 原样落地，不改写（`DeckPlan.Build.cs:27-160`） |
| 数学答案算得对不对 | **灵犀 100%** | `Check` 只校验结构（等式守恒、链式衔接），**不做数值求解** |
| 页数 / 页型 / 分钟 / 环节分组 | **灵犀 100%** | `Check` 只报告偏差，`trustPlan` 下**不自动调整分钟**（`DeckPlan.Check.cs:54-58`） |
| 字段截断 / 夹取 / 丢空块 | Nova（静默） | `WholeLessonHtml.Normalize.cs`、`DeckPlan.cs` 各 `Trim` |
| 步号编排 / 揭示闸门 / 渲染 / 配色 | Nova | `DeckPlan.Warnings.cs:328`、`DeckExtras.cs` |
| 版面是否溢出 | Nova 估算 + 播放页角标；**拆页决定权在灵犀** | `BudgetWarnings`（`DeckPlan.Warnings.cs:12`）只提示，不进 `Check` |

> **一句话**：Nova 是忠实渲染器 + 结构校验器，**不是内容校对员**。
> 灵犀写错的答案会原样投到一体机上（见 §5.1 的真实案例）。

### 0.1 Nova 侧已加固（2026-12-06，本文规则按加固后的行为写）

审计发现一批「静默丢内容 / 自动修复改错内容」的缺陷，已在 Nova 侧修掉并加了回归断言（880+ 条全绿）。
**灵犀仍应按本文的推荐写法产出**（更稳、可读性更好），但下面这些写法不再会丢内容：

| 原缺陷 | 现在的行为 |
|---|---|
| 列表项块标量 `- \|` → 该页之后所有页消失 | 正常解析，后续页保留 |
| 列表项含半角 `: `（`- 解: 移项…`）→ 整条答案丢 | 按原文还原成一条 |
| 单标量 `reveals: 解：x=5`（不写 `-`）→ 答案丢 | 当成一条揭示 |
| `reveals` >12 条静默截断、`Normalize` 再截 20 | **不截断**；条数多由版面预算提示拆页 |
| 根键 `cycles:` 的规格装配不出来 → 退回模型重写（花钱） | 正常装配（摊平 + 环节名写进每页） |
| 只写 `items`/`cardGrid`/`table`、无 title/type/stem 的页被整页丢弃 | 保留该页 |
| 每页分钟夹到 40 | 夹到 120（规格写 45 原样保留） |
| `\frac{x}{2}=3` 拖拽卡被自动修复改错筐 | 正确判为一元一次，筐位不动 |
| `3x+5`、`a+b` 这类无等号反例被当残片删掉 | 保留在辨析清单里 |
| 定义页拿第一条揭示当定义 → 例题答案提前泄露 | 只搬含「叫做/称为/定义/记作/读作」的那条 |
| 表格字符串行按半角 `\|` 拆格 → `\|m\|−2=1` 被切碎 | 只认全角｜；半角仅在两侧有空格时才分格 |
| 省略 `head` 的表格：首行跨列被误报、高亮越界漏报 | 整理先于校验；表头 >2 行仍照常报 |
| 结论条 `footer` 只在对比卡 ≥2 张时渲染 | 任何页型写了就渲染 |
| 插件 beat >12 的元素永远不显示 | 上限放到 32；空拍按实际渲染判，不空点 |
| 装配失败静默转付费模型生成 | 停下来报错，**不调用模型** |

**同日新增的两项渲染能力**（回应《第6课时反馈 渲染能力请求》，详见 §2.9）：
`angle` mark 的 **`radius`** 字段（相邻角弧不同半径，根治「衔接成一条大弧」）；
几何动画 **`anim: reflect`**（轴对称 / 折纸，`axis: [O, C]`，折痕是角平分线时终帧与目标射线重合）。

**1.9.199 追加**：折纸轨迹改成真实「绕折痕在空中走半圆」（原为纸面内滑动，教师指出不真实）；
reflect 支持**一般折叠**——折痕切开多边形后只折选中那侧，`side` / `foldAngle`（90° 立起成帐篷）/
`overlap`（重叠高亮）/ `crease` 折痕推导（把 A 折到 C、把顶点折到某边上）；
新增 **`divide` 定比分点**构造（`AE:EB = 1:2` 不用手算坐标）；
动画层现在能拿到 `drawGeo` 解算好的构造点表（此前用 `midpoint` 当折痕端点会静默不播）。

> 本文引用的行号是加固前的快照，可能有几行偏移；**字段名与行为以本表为准**。

### 0.2 2026-12-09 ~ 12-17 新增能力（Nova 1.9.209–1.9.260）

| 能力 | 版本 | 落点 | 详见 |
|---|---|---|---|
| 任意 6 格展开图 + 反例叠回（`net.cells` / `anim: stack`） | 1.9.209 / 1.9.214 | yaml `geo` | §2.9 |
| 卡片网格 / 对比卡卡片小图 `cards[].geo` | 1.9.210 | yaml `cardGrid` / `compare` | §2.5 |
| 几何字母 / 度数可直接拖：`labelDx` / `labelDy` | 1.9.211 | yaml `geo.shapes` / `geo.marks` | §2.9 |
| 几何显隐窗口 `until`：辅助线到点自动擦掉 | 1.9.212 | yaml `geo.shapes` / `geo.marks` | §2.9 |
| 外部教具「包间」`embed`（自包含 HTML 内联进课件） | 1.9.215（1.9.220 操作/批注，1.9.259 修批注切不回操作） | yaml `embed` | §2.12 |
| 插图 / 包间支持显示步号与上下移动（`step` / `after_block`） | 1.9.230–1.9.233 | yaml `figures` / `embed` | §2.8、§2.12 |
| 课件编辑器：任意元素调序、框选多选、分栏容器、自由图形 / 自由图片 / 裁剪 / 组合锁定、教学环节修改、自由画布实验 | 1.9.233–1.9.248 | **编辑器 sidecar**（不在 lesson.yaml） | §8 |
| 播放前更新检测：sidecar 比库内 HTML 新时弹「课件内容有更新」 | 1.9.255 | Nova 行为 | §8.2 |

> **一句话**：1.9.209 起 yaml 侧继续只增可选字段（老课件不受影响）；1.9.233 起课件编辑器开放了大量**老师侧后编辑**（自由图形 / 图片 / 分栏 / 环节调整等），这些保存在课件 sidecar，不写回 `lesson.yaml`，对已生成课件的影响与注意事项集中在 **§8**。

## 1. 教案 → yaml 映射契约

### 1.1 成分对照表

| 教案成分 | yaml 落点 | 页型 | 硬约束 | 出处 |
|---|---|---|---|---|
| 课题 / 教材版本 / 章节 / 课时 | `meta.title` / `textbook` / `chapter` / `lesson_no` / `lesson_name` / `period` | — | 见 §2.1 | `DeckPlan.Warnings.cs:828-842` |
| **教学目标**（三维 / 三条） | 封面页 `reveals`（1–2 条，每条 ≤ 一句） | `cover` | 封面不走揭示闸门，`reveals` 直接当目标卡显示 | `DeckPlan.Warnings.cs:338-345`（封面 StepCount=1） |
| **教学重点 / 难点** | **无独立字段** → 写进对应页 `stem` 的指令句 + `core: true` | 任意 | `core` 只是「不可删」标记，不上屏 | `DeckPlan.cs:645` |
| **教学过程环节**（情境导入 / 探究新知 / …） | 每页 `cycle`（字符串） | — | **必须相邻分段、单调不回跳**，见 §2.2 | `DeckPlan.Warnings.cs:855-859` |
| 环节时长 | **不写**，Nova 按页分钟求和 | — | `WholeCycle.Minutes = round(Σ pages.Minutes)` | `DeckPlan.Warnings.cs:866` |
| **例题**（教材原文） | `stem`（完整题干 + 问句）+ `reveals`（规范解答） | `practice` / `demo` | 题干 ≤ 600 字；解答一行一步 | `DeckPlan.cs:665`、`DeckPlan.Build.cs:205-213` |
| 例题的**读题 / 分析页** | 单独一页，`stem` = 关键条件摘要 + 本页指令 | `predict` | 题干必须是问句 | `灵犀/规范/写教案SOP.md:82-87` |
| **变式 / 题组 / 多问** | `items`（`标签｜正文`，全角 U+FF5C） | `practice` / `layered` | ≤ 6 条，一次性全显示 | `DeckPlan.Check.cs:515-518` |
| **分层作业**（必做 / 选做 / 挑战 / 预习） | `items`（`必做1｜…`）+ `stem` 写页码要求 | `homework` / `layered` | 作业页 `stem` 落成一段文字，不落题目块 | `DeckPlan.Build.cs:191-204` |
| **定义 / 法则 / 性质**（教材原话） | `stem` + `boxCaption`（框题，≤12 字） | `define` | 定义必须在主区可见；只写进 `reveals` 会被 Nova 搬进正文 | `DeckPlan.Build.cs:174-190`、`DeckPlan.Check.cs:24` |
| **易错点** | `errorPair`（正误并排 + `hl` 高亮差异处） | `predict` / `practice` | 两侧除 `hl` 外必须逐字相同 | `DeckPlan.Check.cs:226-236` |
| 易错点（轻量，一句话） | `reveals` 里一条 `错例：…。提醒：…` | 任意 | **有 `errorPair` 时旧「易错：」条会被自动删掉** | `WholeLessonHtml.Normalize.cs:170-172` |
| **板书设计** | **无字段**（Nova 已删除右侧板书，`aside.board{display:none}`） | — | 写进教案即可，不要试图塞进 yaml | `agents.md` 1.9.129 |
| **关键追问**（教师话术） | 教案表格；上屏的追问用 `errorPair.question` 或 `reveals` 末条 | — | `do` 不是追问（见 §1.3） | `DeckPlan.cs:1061` |
| **时间分配** | 每页 `minutes` | — | Σ 必须 = `meta.minutes`（±1） | `DeckPlan.Check.cs:51-58` |
| 教材插图 | `figures`（`src` 相对 lesson.yaml 目录） | 任意 | ≤ 4 张，装配时内嵌成 data URI | `DeckPlan.cs:36-95` |
| 几何图 / 尺规作图 | `geo`（`objects` + `shapes` + `marks`） | `demo` / `practice` | 见 §2.9 | `DeckPlan.cs:101` |
| 行程 / 线段图 | `journey`（渲染器插件） | `predict` / `practice` | 见 §2.11 | `renderers/journey.js` |
| 式子变形链（去分母→去括号→移项→…） | `steps`（纵向流水线） | `demo` / `practice` | 2–8 步，链式衔接 | `DeckPlan.Check.cs:209-222` |
| 移项「搬家 + 变号」 | `moveVisual` | `demo` | 有它时 `stem` 不单独成块、`reveals` 不逐步 | `DeckPlan.Build.cs:144`、`DeckPlan.Warnings.cs:452` |
| 分配律展开 | `distribute` | `demo` | 2–4 项，整课 ≤1 页开动画 | `DeckPlan.Check.cs:545-564` |
| 两种方法 / 两个取值对比 | `compare`（恰好 2 卡）或 `cardGrid`（1–8 卡） | `compare` / `cardgrid` | 等重并列用 cardGrid，对立用 compare | `DeckPlan.Check.cs:151-156, 398-426` |
| 页面底部结论 / 口诀 | `footer`（≤200 字，建议 ≤40） | 任意 | 占 1 拍 | `DeckPlan.cs:656`、`DeckExtras.cs:377` |
| 表格数据（教材表） | `table` | 任意（**不是页型**） | 2–7 列、含表头 ≤10 行 | `DeckPlan.Check.cs:431-493` |

### 1.2 页型白名单（12 种，不是 11 种）

```
cover  demo  compare  cardgrid  predict  drag-sort
define  practice  layered  summary  homework  generic
```
出处：`DeckPlan.cs:18-22`（`PageTypes`）。

**别名归一**（`DeckPlan.Warnings.cs:906-918`，写了也能用，但**推荐直接写标准名**）：

| 你写的 | Nova 归一成 |
|---|---|
| `exercise` | `practice` |
| `intro` | `demo` |
| `objectives` / `objective` / `goals` / `目标` | `generic` |
| `structure` / `mindmap` / `结构` | `generic` |
| `slider` / `flip` / `interactive` | `practice`（**交互件已被删除，不会渲染**） |
| `drag` | `drag-sort` |
| `card-grid` / `cards` / `卡片网格` / `cardGrid` | `cardgrid`（大小写不敏感） |
| 其它任何值 | `""` → 由 `Derive` 推断（`DeckPlan.Build.cs:277-286`） |

### 1.3 灵犀现行 SOP 与 Nova 的 5 个缺口

| # | 灵犀现行说法 | Nova 实际 | 要改什么 |
|---|---|---|---|
| 1 | `灵犀/规范/方法论/灵犀教案生产经验（活文档）.md:45` 页型枚举 **10 种**（漏 `cardgrid`） | 12 种，`cardgrid` 是正式页型（`DeckPlan.cs:20`） | 枚举补 `cardgrid`；`灵犀/规范/写教案SOP.md:105-114` 的「功能→type」表补一行「3–8 个等重要点 → `cardgrid`」 |
| 2 | 同上 `:205`「**`do` 不上屏**，是教师看的」 | `do` 渲染成页顶 `.task`「学生做」横幅，**普通播放态学生看得见**；只有投影态（`body.proj`）隐藏 | `do` 必须写成**学生能直接执行的祈使句**（≤30 字），不能写「教师引导学生…」 |
| 3 | 同上 `:201`「`footer` ≤40 字」 | 硬上限 **200**（`DeckPlan.cs:656`），但版面预算按 60px 一行算 | 40 字是**推荐值**不是硬限；写长了不报错但会挤版面 |
| 4 | 同上 `:200`「`reveals` ≤5 条」 | **不再截断**（原 YAML 侧 12 / Normalize 侧 20 的硬截断已去掉）；条数多只由版面预算提示拆页 | 5 条是**版面推荐**；`drag-sort` 页确实只能 ≤5（widget 吃 279px，`灵犀/规范/排版/Nova排版规范v3.md:107-118`） |
| 5 | 教案里的「板书设计 / 关键追问 / 为什么这样排」 | **yaml 无对应字段**（`WholeSlide` 没有 `Notes`；`BuildLessonFromYaml` 不解析 `blocks:` 键） | 这些**只留在教案.md**，不要试图写进 yaml；上屏内容只能走 `stem` / `items` / `reveals` / `footer` / 各元素 |

**另外 3 个「写了但 Nova 不读」的键**（留着当文档无害，但别指望它生效）：

- `meta.term`、`meta.lesson_type`、`meta.book_range`、`meta.slides`、`meta.canvas`、`meta.source_of_truth`
  → `BuildLessonFromYaml` 只读 §2.1 列出的 14 个键（`DeckPlan.Warnings.cs:828-842`）。
  **`meta.slides` 与实际页数不一致不会报错**，但灵犀自己的 schema 会报（见 §5.3）。
- 根键 `textbook:` / `type_enum:` / `tokens:` / `components:` / `rules:` / `guards:`
  → 全部忽略。**`tokens` 里的颜色不会生效**：Nova 只认语义色（`WholeLessonHtml.Normalize.cs:263-276`），
  课件配色由主题变量决定，亮暗两套自动跟随。
- `WholeLesson.LessonType` / `Homework` 字段存在（`WholeLessonModels.cs:25,28`）但**不从 yaml 填充**。

## 2. yaml 硬性书写规范（逐字段）

### 2.0 语法层：Nova 只认 YAML 的一个子集

Nova 用的是自带的 `YamlLite`（`DeckPlan.cs:1215-1488`），**不是完整 YAML 解析器**。
以下规则是硬性的，违反会静默丢内容。

| # | 规则 | 依据 |
|---|---|---|
| G1 | **首个非注释行必须是 `meta:` / `slides:` / `pages:` / `cycles:` / `lesson:` / `plan:` 之一**，否则整份文件判为「不是规格」→ 退回模型生成（**产生费用、内容被改写**） | `DeckPlan.cs:400-409`（`LooksLikeYaml`） |
| G2 | **只用空格缩进，禁止 Tab**（Tab 被替换成 2 空格，层级会错乱） | `DeckPlan.cs:1220` |
| G3 | **字符串标量推荐一律加引号**（单引号优先）。含半角 `: ` 的裸标量会被拆成映射，Nova 现在能按原文还原单键映射，但多键写法仍可能丢 → 加引号最稳 | `DeckPlan.cs`（`YamlItemText`） |
| G4 | 列表项**可以用块标量** `- \|` / `- >`（正文缩进必须 > `-` 的缩进），也可以用多行普通标量续行；**推荐仍是一行写完 + 双引号 `\n`**，可读性最好 | `DeckPlan.cs`（`YamlSeq`） |
| G5 | **映射值可以用块标量** `stem: \|` / `stem: >`，后续行缩进必须 > 键缩进 | `DeckPlan.cs:1320-1323, 1413-1424` |
| G6 | **映射值可以用跨行引号标量**（多行单引号题干），后续行缩进必须 > 键缩进 | `DeckPlan.cs:1328-1338` |
| G7 | 行内集合 `{k: v}` / `[a, b]` 支持一层嵌套；**里面不要再套引号转义**（`SplitFlow` 不识别 `\"`） | `DeckPlan.cs:1360-1410` |
| G8 | 注释：整行 `#` 安全；**裸标量里的 ` #` 会截断值**（引号内安全） | `DeckPlan.cs:1449` |
| G9 | 公式定界符**只认 `\( … \)` 与 `\[…\]`**，不认 `$…$` | `灵犀/规范/写教案SOP.md:239`（坑 8）；渲染器 `mathify` |
| G10 | 双引号里的 LaTeX 要写 `\\(`、`\\frac`；**单引号里写 `\(`、`\frac` 原样**（推荐单引号） | `DeckPlan.cs:1454-1488`（`UnescapeDouble`） |
| G11 | 双引号里的 `\n` **会**还原成换行（题干分「（1）（2）」用这个）；`\ne` / `\neq` 不受影响 | `DeckPlan.cs:1467-1488` |
| G12 | 列表项可以与父键**同缩进**（`slides:` 下一行直接 `- title:`），Nova 认 | `DeckPlan.cs:1313-1318` |

**正例（金标准写法，`golden/items.yaml:15-21`）**
```yaml
slides:
  - title: "分层提高：B / C / D 组"
    type: layered
    cycle: "当堂练习"
    stem: "分层完成下面 5 题（只列方程、不解方程）："
    items: ["B1｜\((m-3)x^{|m|-2}+5=0\) 是一元一次方程，求 \(m\)", "C3｜…"]
```

**反例（① 仍会退回模型生成；②③④ 是「不推荐但已不再丢内容」的写法）**
```yaml
type_enum: [cover, practice]   # ① 首行不是 meta/slides → 整份退回模型生成（产生费用）
reveals:
  - 解: 两边减 7，得 x = 19      # ② 裸标量含半角冒号 → 已能还原，但仍推荐加引号
items:
  - |                          # ③ 列表项块标量 → 已支持；推荐一行写完
    B1｜解方程 x+6=13
slides:
→   - title: 封面               # ④ Tab 缩进 → 层级错乱（这条仍然是硬伤）
```

> **交付前必做**：`python -c "import yaml; yaml.safe_load(open(f,encoding='utf-8'))"`。
> 注意：**PyYAML 通过 ≠ Nova 通过**（Nova 是子集）。G1/G3/G4 三条要单独自查（§4 脚本）。

### 2.1 `meta`（14 个被消费的键）

| 键 | 必须 | 类型 / 上限 | 说明 | 出处 |
|---|---|---|---|---|
| `title` | **必须** | 字符串 | 整课标题，也是课件文件名与页眉 | `Warnings.cs:828` |
| `grade` | **必须** | 字符串 | 页眉年级，**不要写死在别处** | `:829` |
| `subject` | **必须** | 字符串 | 学科 | `:830` |
| `textbook` | **必须** | 字符串 | 教材版本（封面 `.covermeta`） | `:831` |
| `chapter` | **必须** | 字符串 | 章名 | `:832` |
| `minutes` | **必须** | 数字 | 课时总分钟，默认 45；**Σ页分钟必须与它差 ≤1** | `:833, 846`；`Check.cs:56` |
| `brand` | 推荐 | 字符串 | 封面品牌（如 `Nova 课件`） | `:835` |
| `edition` | 推荐 | 字符串 | 封面版本（如 `人教版 2024`） | `:836` |
| `lesson_no` | 推荐 | 字符串 | 封面节号（如 `5.2.4`） | `:837` |
| `lesson_name` | **条件必须** | 字符串 | 封面课题；写了 brand/lesson_no/lesson_name 任一就必填 | `:838`；`Check.cs:577` |
| `period` | **条件必须** | 字符串 | 封面课时（如 `第 6 课时`）；同上条件必填 | `:839`；`Check.cs:575` |
| `org` | 推荐 | 字符串 | 单位 | `:840` |
| `cover_variant` | 可选 | `A` / `B` | 空 = 课题 >6 字自动选 B | `:841`；`Normalize.cs:40-41` |
| `cover_watermark` | 可选 | 字符串 | 右下角公式水印 | `:842` |

**正例**
```yaml
meta:
  title: "总第 06 课时 · 5.2.4 去分母"
  grade: "七年级"
  subject: "数学"
  textbook: "人教版（2024）七年级数学上册"
  chapter: "第五章 一元一次方程"
  minutes: 45
  brand: "Nova 课件"
  edition: "人教版 2024"
  lesson_no: "5.2.4"
  lesson_name: "去分母"
  period: "第 6 课时"
```
（测试用短规格可写成一行：`meta: {title: 行程图测试, minutes: 6}`，见 `golden/journey.yaml:1`。）

**反例（真实：`灵犀/总第13课时 第五章 竞赛升华 lesson.yaml:1-11`）**
```yaml
meta:
  minutes: 45          # 但 19 页分钟合计 55（§5.3）
  slides: 18           # 实际 19 页；Nova 不读这个键 → 不报错，灵犀 schema 会报
  lesson_type: 拓展课   # Nova 不读；且不在 LessonTypeCatalog 的 7 种课型里
  # 缺 lesson_name / period → 封面走老式版式，Check 报「封面缺少课时」
```

### 2.2 页级公共字段

| 键 | 必须 | 上限 / 取值 | 反例后果 | 出处 |
|---|---|---|---|---|
| `title` | **必须** | ≤40 字，**换行被折成空格**；每页唯一 | 重复标题 → `Check` 报「标题重复」 | `DeckPlan.cs:641, 920-924`；`Check.cs:98-105` |
| `type` | **必须** | 12 种白名单 | 未知值 → 推断，可能变成 `generic`（展示页） | `DeckPlan.cs:642` |
| `cycle` | **必须** | 字符串，推荐 5 值枚举 | **回跳会切出新环节**（见下） | `Warnings.cs:855-859` |
| `do` | **必须** | ≤120 字，推荐 ≤30；学生祈使句 | 空 → `Check` 报「死页」 | `DeckPlan.cs:643`；`Check.cs:44-45` |
| `minutes` | **必须** | 数字，**夹到 0–120**（别名 `min` / `分钟`） | >120 被截；Σ≠meta.minutes → 报偏差 | `DeckPlan.cs:578-580, 644` |
| `stem` | **必须**（cover 除外） | ≤600 字，**保留换行**（别名 `题干`） | 空 → 页被丢弃（无 title/type/stem 时） | `DeckPlan.cs:665, 930-936`；`Warnings.cs:854` |
| `core` | 推荐 | bool | 全课一个都没有 → Nova 自动标 3 页 | `DeckPlan.cs:645`；`Check.cs:69-73` |
| `cut` | 可选 | 0–99，1 最先删 | — | `DeckPlan.cs:646` |
| `boxCaption` | define 页推荐 | ≤12 字（别名 `box_caption` / `框题`） | 空 = 框题写「定义」 | `DeckPlan.cs:636-638`；`Build.cs:176-187` |

#### cycle 分组：**相邻同名 = 一个环节，回跳 = 新环节**

```csharp
// DeckPlan.Warnings.cs:858
if (groups.Count == 0 || groups[^1].Label != cycle) groups.Add((cycle, []));
```
只与**上一个**组比较。所以 `探究新知 → 当堂练习 → 探究新知` 会产生 **3 个环节**，
左侧环节条出现 3 个「探究新知」，老师翻课时不知道自己在哪。

**正例**（5 段单调，`golden/lesson-5.1.1.yaml` 同形）
```yaml
- {title: 封面,     cycle: "情境导入"}   # P01–P02 情境导入
- {title: 五个式子, cycle: "探究新知"}   # P03–P04 探究新知
- {title: 例1（1）, cycle: "例题精讲"}   # P05     例题精讲
- {title: 练习1,    cycle: "当堂练习"}   # P06     当堂练习
- {title: 五句话小结, cycle: "小结作业"} # P07     小结作业
```

**反例（真实：`灵犀/第六章第6课时 6.3.2 角的比较与运算 lesson.yaml`，cycle 行号 61/71/81/106/131/156/182/206/218/231/244/256/272/294/309/338/358/369）**
```
情境导入 → 探究新知 → 当堂练习 → 探究新知 → 例题精讲 → 探究新知
→ 例题精讲 → 当堂练习 → 探究新知 → 当堂练习 → 小结作业      ← 11 个环节组
```
**修法**：把「清障 / 思考 / 做一做」这类页归到它所在的教学段，**不要按页的微观功能反复切环节**。
一个环节 = 一段连续的教学时间（推荐 3–6 页）。环节数推荐 **4–6**，硬上限建议 ≤7。

#### stem 的三条硬规则

1. **完整问句**：必须含任务动词或问号。`Check` 第 4 条统计「只有条件、没有问句」的页（白名单：判断/下列/求/解方程/列方程/计算/化简/证明/说明理由/比较/写出/检验/是不是/回答/完成/指出/填/选择/连线/分类/归纳/观察/思考，`Check.cs:82-84`）。
2. **一题拆多页时每页都要给题面**（`灵犀/规范/写教案SOP.md:78-93`）：短题（≤50 字）抄完整题干 + 本页指令；长题给关键条件摘要 + 本页指令。
3. **多问用 `\n` 分行**（双引号）或 `items`，不要把 5 道题挤成一段。

**正例**
```yaml
stem: "解方程 \\(\\frac{x-1}{3}-\\frac{x+2}{4}=1\\)。按五步走一遍，每步说出依据。"
```
**反例（真实：`灵犀/总第07课时 … lesson.yaml:325`，P17）**：`stem: "按自己的水平选一组完成。"`（12 字，无题目信息，3 道长题全在 items 里）
→ 学生翻到这页先看到「选一组」，要往下读才知道做什么。改法：`stem` 写「下面三组题按水平选一组完成，只列方程并求解：」。

### 2.3 `reveals`（答案 / 规范解答）

| 规则 | 值 | 出处 |
|---|---|---|
| 键名 | `reveals`（也认 `reveal` / `揭示`） | `DeckPlan.cs:596-598` |
| 元素形状 | 字符串，或 `{on: "对象", text: "解答"}`（也认 `content`） | `DeckPlan.cs:676-707` |
| 条数硬截断 | **不截断**（条数多由版面预算提示拆页） | `DeckPlan.cs`（`YamlReveals`）；`Normalize.cs` |
| 条数推荐 | 普通页 ≤5；`drag-sort` ≤5；`homework` ≤7；`summary` 4–6 | `灵犀/规范/排版/Nova排版规范v3.md:120-131` |
| 单条长度 | >34 字按 70px 估，否则 50px | `Warnings.cs:80` |
| `on` 绑定 | 写的对象必须在本页题干 / 卡片 / 条目里，否则报「揭示对不上题干」；`*` = 通用结论不绑定 | `Check.cs:107-122`；`Warnings.cs:190-200` |

**内容规范（教材式规范解答）**：第一条以「解：」开头（或「（1）解：」），**一行一步**，末条是结论 / 答；
每条对应一个对象（一个小问 / 一个取值 / 一个选项）；**至少一条错例** `错例：<错误做法>。提醒：<关键>`
（`灵犀/规范/方法论/…:222-239`），但**有 `errorPair` 的页不要再写「易错：」条**（会被自动删，`Normalize.cs:170-172`）；
大段按「；」拆成多条，不要一条 200 字。

**正例**
```yaml
reveals:
  - "解：两边乘 12，得 \\(4(x-1)-3(x+2)=12\\)"
  - "去括号，得 \\(4x-4-3x-6=12\\)"
  - "合并同类项，得 \\(x-10=12\\)；移项，得 \\(x=22\\)"
  - "错例：只把左边乘 12。提醒：等式两边必须同乘同一个数"
```
**反例（真实：`灵犀/总第07课时 … lesson.yaml:332`）**
```yaml
reveals:
  - 'B 组：设生产螺栓 \(x\) 名，\(18(18-x)=2\times 12x\)，解得 \(x=10.8\)——不是整数，说明数据要重设（这是命题陷阱，课堂上可讨论）'
```
三重问题：① 一条塞了设 / 列 / 解 / 讨论四步；② **算错了**（正确是 `x=54/7≈7.71`）；③ 把「题目数据有问题」当成教学内容投给学生。详见 §5.1。

### 2.4 `items`（并列条目）与 `drag-sort`（拖拽卡）

**同一个键，两种语义，靠页型与箭头区分**（`DeckPlan.cs:582-595`）：

```
asWidget = (type == "drag-sort") || (type 为空 && items 里有 → 或 ->)
```

| 用法 | 写法 | 渲染 |
|---|---|---|
| **并列条目**（题组 / 多问 / 分层 / 作业） | `"标签｜正文"`，**全角竖线 U+FF5C** | `<ol class="ilist">`，悬挂缩进，一次性全显示，**不进揭示** |
| **拖拽卡** | `"式子 → 筐名"` 或 `{text: …, bin: …}`，页型 `drag-sort` | 卡片 + 筐 + 教师 gated「检查」 |

**items 硬规则**

| 规则 | 值 | 出处 |
|---|---|---|
| 条数 | **>6 报「必须拆页」**（不截断，静默丢题比溢出严重） | `Check.cs:515-518`；`DeckPlan.cs:1201` |
| 分隔符 | **只认全角 `｜`（U+FF5C）**；半角 `\|` 不分割 → 整串当正文 + 数字徽章 | 播放页 `raw.indexOf("\uFF5C")` |
| 徽章颜色 | 标签首字母 `B`→蓝、`C`→绿、`D`→红；其它字母→蓝；无标签→序号 | 播放页 `data-layer` |
| 徽章长度 | 推荐 ≤4 字（徽章列宽按本页最宽徽章实测统一） | `agents.md` 1.9.146 |
| 单条长度 | 推荐 ≤37 汉字 / 55 ASCII（28px、1035px 版心一行） | `灵犀/规范/排版/Nova排版规范v3.md:423` |
| 预算 | 每条 `(len/30+1)*42+10` px | `Warnings.cs:28` |

**正例（`golden/items.yaml:33-36`）**
```yaml
items:
  - "（1）｜用买 3 个大水杯的钱，恰好能买 4 个小水杯，大水杯单价比小水杯多 5 元。两种水杯单价各是多少元？"
  - "（2）｜一枚长方形纪念币面积 4000 mm²，长宽比 8∶5。长和宽分别是多少毫米？"
```
**反例（真实：`灵犀/总第07课时 … lesson.yaml:95`，P02）**：`items: ["\\(\\frac{x+1}{2}-\\frac{2x-1}{3}=1\\)"]`
——单条、无徽章 → 渲染成「1. 式子」，多了无意义序号。**单题请写进 `stem`**；`items` 只用于 ≥2 条并列。

**drag-sort 硬规则**

| 规则 | 值 | 出处 |
|---|---|---|
| 筐数 | 2–4（`Normalize` 取前 4） | `Normalize.cs:201-202` |
| 卡片数 | 2–12（取前 12）；<2 张或 <2 筐 → **整个交互件被丢弃** | `Normalize.cs:203-213` |
| 卡片文字 | **≤40 字，超出静默截断** | `DeckPlan.cs:743` |
| 筐名 | 用标准说法「是方程 / 不是方程」「一元一次 / 不是一元一次」 | `Check.cs:680-711`（Nova 会按筐名复核每张卡） |
| 揭示条数 | **≤5**（widget 固定吃 279px） | `灵犀/规范/排版/Nova排版规范v3.md:107-118` |
| 正文重复 | 不要再在正文列一遍卡片里的式子（Nova 会删重复块） | `Check.cs:28`；`Warnings.cs:616-638` |

**正例**
```yaml
- title: "五个式子，两个筐"
  type: drag-sort
  stem: "把下面的式子拖进对应的筐，说清理由。"
  items: ["\\(3x+5\\) → 不是方程", "\\(2x-1=7\\) → 是方程", "\\(\\frac{x}{2}=3\\) → 是方程"]
  reveals: ["错例：把 \\(3x+5\\) 当成方程。提醒：没有等号就不是方程"]
```
**反例**
```yaml
items:
  - "3x+5 → 是方程"        # 判错；Nova 会按筐名纠正，但灵犀必须自己先判对
  - "含有未知数的等式叫做方程，例如 2x-1=7 就是典型的一元一次方程 → 是方程"   # >40 字被截断
```

### 2.4b 滑块探究件（`widget.kind: slider`，1.9.200，回应《Nova滑块探究件需求单》）

「变中求不变」的课：学生拖滑块 → 数字实时联动 → 揭示闸门出结论。
**1.9.201 起可同屏挂几何画布**（见下「几何联动」）；不挂 geo 时仍是纯数字件，行为不变。

```yaml
widget:
  kind: slider
  label: 角 α            # ≤12 字
  min: 10
  max: 80
  step: 5
  initial: 30
  unit: °                # 可选 ≤4 字
  readouts:              # 1–4 条
    - {label: ∠α 的余角, expr: 90 - v}
    - {label: ∠α 的补角, expr: 180 - v}
  foot: α 怎么变，余角与 α 的和都是 90°   # ≤40 字，走揭示闸门
```

| 约定 | 说明 |
|---|---|
| 常驻 | 滑块+读数**进页就在**（widgetStep=0，不占拍）；`foot` 并入揭示、点「下一步」才出 |
| 状态还原 | 翻页回来滑块值保留（widgetState） |
| expr 白名单 | **只允许 `k±v` / `v±k` / `k×v` 与纯常数**（k 常数、v 滑块值；纯常数如 `5` 用于不变量常驻读出）；写 `Math.sin(v)` 等被确定性校验拒绝（防注入） |
| 校验 | `min<max`、`step>0`、`(max-min)%step==0`、`initial∈[min,max]` 且对齐 step、label≤12/unit≤4/foot≤40/readouts 1–4 |
| 读数格式 | 整数或一位小数 |
| 字号/间距 | 最小 24px、间距 8 的倍数 |

三个现成场景：第7课余角补角（90−v / 180−v）、第6课和定（90−v）、第4课中点不变量（MN=(AC+CB)/2 恒 5）。
**只要 slider 一种**；翻牌判断预留位本章无刚需不做。`drag-sort` 与无 widget 老课件零影响。

#### 几何联动（1.9.201，回应《Nova滑块几何联动需求单》）

滑块页**同屏挂 `geo:` 块**：拖滑块 → 被驱动的点动 → 构造点（midpoint/foot/intersection/…）每帧重算 →
图元与标注（tick/len/angle）跟着重画 → 读数实时变。布局固定**画布在上、滑块在下**。

```yaml
widget:
  kind: slider
  label: AC
  min: 2
  max: 8
  step: 0.5          # 二进制精确的步长（0.5/0.25）；(max−min)%step 校验不踩浮点坑
  initial: 4
  readouts:
    - {label: CB＝10－AC＝, expr: 10 - v}
    - {label: MN＝, expr: 5}          # 纯常数 = 不变量常驻读出
  foot: C 怎么动，MN＝½AB＝5 不变
geo:
  caption: 拖动看 C、M、N 一起动
  objects:
    - {id: A, type: point, x: 10, y: 50}
    - {id: B, type: point, x: 90, y: 50}
    - {id: C, type: point, x: 10 + v * 8, y: 50}   # 坐标算式：唯一标识符 v
    - {id: M, type: midpoint, a: A, b: C}          # C 动 → M/N 自动重算
    - {id: N, type: midpoint, a: C, b: B}
  shapes:
    - {type: segment, names: [A, B], labels: [A, B], step: 1}
    - {type: segment, names: [M, C], labels: ['', ''], color: '#d9480f', width: 7, step: 2}
    - {type: point, names: [M], label: M, color: '#d9480f', dot: 9, step: 2}
  marks:
    - {type: tick, from: M, to: C, label: '1', step: 2}
    - {type: len, from: M, to: N, label: MN＝5, step: 3}
```

| 约定 | 说明 |
|---|---|
| 坐标算式文法 | 只允许**数字、`v`、`+ - * /`、括号**；`Math.sin(v)`、其它标识符（`w`）、赋值一律被确定性校验拒绝 |
| 求值域 | 运行时 clamp 到 [0,100]；校验期只查文法（不猜运行时值） |
| 引用 v 的前提 | 算式里出现 `v` 的页**必须有 slider**，否则校验报「引用 v 但本页没有滑块」 |
| 拍序 | 滑块页的 geo **进页全画**：shapes/marks 的 `step` 被忽略、不占拍；`reveals` 仍走揭示闸门 |
| 状态还原 | 翻页回来滑块值与图形状态一起保留 |
| 不做 | 角图元随滑块变、任意 JS eval、多滑块联动、拖点交互（本单明确排除） |

坐标映射自己算：AB=10 铺到 x∈[10,90] → 每单位 8 格 → `C.x = 10 + v*8`。
验收探针：`dist/deck-preview/check-slider-geo.js`（播放端 14 条）与 `check-slider-geo-editor.js`（编辑器预览 8 条）；
金标准 `tests/Nova.DeckRegression/golden/widget-slider-geo.yaml`。

#### orbit 轨道绑定（1.9.204，回应《Nova orbit轨道绑定需求单》）

角随滑块变：给 point 加 `orbit: {center, r, deg}`，点绕中心按半径/角度转，**三角函数在渲染器内部算**，
用户文法仍只有四则+v。第 6/7 课「角滑块」由此从纯数字读数升级成「看见角在变」。

```yaml
widget:
  kind: slider
  label: ∠1
  min: 10
  max: 80
  step: 5
  initial: 30
  unit: °
  readouts:
    - {label: ∠2＝90°－∠1＝, expr: 90 - v}
  foot: ∠1 增大几度，∠2 就减小几度——和不变
geo:
  objects:
    - {id: O, type: point, x: 30, y: 70}                       # 顶点
    - {id: A, type: point, x: 90, y: 70}                       # 定边 0°/正东
    - {id: C, type: point, x: 30, y: 10}                       # 定边 90°/正北
    - {id: B, type: point, orbit: {center: O, r: 40, deg: v}}  # 动边：B = O + r·(cos deg°, −sin deg°)
  shapes:
    - {type: ray, names: [O, A], labels: [O, A], step: 1}
    - {type: ray, names: [O, C], labels: ['', C], step: 1}
    - {type: ray, names: [O, B], labels: ['', B], color: '#d9480f', width: 7, step: 1}
  marks:
    - {type: angle, at: O, from: A, to: B, label: '∠1', step: 1}   # B 动 → 弧自动重画
    - {type: angle, at: O, from: B, to: C, label: '∠2', step: 1}
```

| 约定 | 说明 |
|---|---|
| 方向 | deg 正=逆时针、0°=正东，与 rotate / angle 图元的 atan2 约定完全一致 |
| 不 clamp | 轨道点**不夹 0–100**（夹了会贴边、\|OB\|≠r，纯旋转变旋转+伸缩）；版面按外框自动 fit |
| 互斥 | orbit 与字面 x/y（非零）或 xExpr/yExpr 并存 → 校验报错；`x:0,y:0` 视为没写 |
| 校验 | center 点名可解且不嵌套（center 自己不能是 orbit 点）；r∈(0,100]；deg 同坐标文法；deg 引用 v 的页必须有滑块；orbit 只挂 point |
| 逐帧 | orbit 进构造点解算循环：依赖 B 的 midpoint/foot/交点、引用 B 的图元与 angle/tick/len 标注每帧重算 |
| 版面 | 滑块+画布同屏页画布高度预算收档、滑块卡片留白收紧，900p 投影展开到末步不溢出 |
| 不做 | 多角联动、拖顶点、3D 角、嵌套 orbit、把 sin/cos 暴露给用户文法 |

验收核心＝**画读一致**：探针 `check-slider-orbit.js` / `check-slider-orbit-editor.js` 断言
画出的 ∠1 == 读数 v、\|OB\| 恒 = r、∠1+∠2 恒 90、读数 ∠2 = 90−v（18 条）；
金标准 `golden/widget-slider-orbit.yaml`（第 6 课和定角）。

### 2.4c 图形变换动画（`anim: translate / spin / dilate`，1.9.202）

平移 / 旋转 / 位似：**灵犀只写原图 + 变换参数**，像的点（A′B′C′）与像的图元由 Nova 自动生成
（新构造点类型 translate/spin/dilate，运行时每帧解算——与滑块联动同页时像也跟着动）。
模型与 sidecar 不存像（反复保存不叠份）；像的 step = 动画那一拍，进页不泄底。

```yaml
geo:
  anim: translate        # 或 spin / dilate
  duration: 2000
  step: 2                # 动画那一拍（第 1 拍先看原图）
  dx: 30                 # translate：向量（版面单位）；或写 from/to 点名（优先）
  dy: 0
  # spin:   center: O    + angle: 90     （逆时针为正，-360–360）
  # dilate: center: O    + k: 2          （可负 = 反向位似；|k| 夹 0.2–5；k=-1 即中心对称）
  objects:
    - {id: A, type: point, x: 15, y: 65}
    - {id: B, type: point, x: 35, y: 65}
    - {id: C, type: point, x: 25, y: 35}
  shapes:
    - {type: polygon, names: [A, B, C], labels: [A, B, C], step: 1}
    - {type: segment, names: [D, E], labels: [D, E], fixed: true, step: 1}   # 参照：不动、不生成像
```

| 约定 | 说明 |
|---|---|
| 被变换的图元 | point/segment/line/ray/polygon/polyline/rect/circle/arc；**必须用 names 引用点名**（circle/arc 可用 center+r），手写 pts 会被 Check 拒绝 |
| 固定参照（1.9.203） | 图元写 `fixed: true` = **不动的参照**（「动一个、静一个」）：不生成像、不参与移动；fixed 图元允许手写 pts；一页全 fixed 会被 Check 拒（没有可动图元） |
| 不变换 | axes / numberline / func（与板书缩放同约定）；marks 不跟随（需要就另写） |
| 像的字母 | 自动加撇（A→A′）；圆半径 ×\|k\|；arc 角度随 spin 加 angle、k<0 加 180° |
| 过程画面 | 红色移动像 + 辅助线（spin/dilate 中心连线、translate 向量箭头）；终帧红像让位静态像 |
| 校验 | translate 要 from/to 成对或非零 dx/dy；spin 要 center+angle；dilate 要 center+k≠0；center/from/to 点名解不到会报「变换点名解不到」 |
| 步数 | 原图 1 拍 + 动画 1 拍（像不另占拍）；reveals 仍走闸门 |

金标准 `tests/Nova.DeckRegression/golden/geo-transform.yaml`（平移 / 旋转 90° / k=2 含圆 / k=−1）；
探针 `dist/deck-preview/check-transform.js`（播放 13 条）与 `check-transform-editor.js`（编辑器预览同契约）。
轴对称仍用 `anim: reflect`（真折纸）；板书的交互变换工具另有平移/旋转/轴对称/中心对称（见 §2.4d）。

### 2.4d 交互功能与一体机约定（新增交互件时照此办理）

一体机 = 触屏 + 笔 + 可能无鼠标键盘。新增任何交互（拖点、拖卡、滑块…）按以下约定做，避免课堂翻车：

1. **统一 Pointer Events**：pointerdown/move/up + `setPointerCapture`，不写 mouse/touch 双套；
   可拖表面必须 `touch-action:none`（否则系统手势抢走 pointermove → pointercancel，板书挪图踩过）。
2. **命中区 ≥44×44px**：视觉可以小，命中用透明扩区；拖/点判别阈值 8px（小于算 tap=选中/揭示，大于算 drag）。
3. **书写与操作分层**：交互件页给「操作 / 书写」大按钮切换——操作态手写层 pointer-events:none，
   书写态交互层冻结；杜绝「想拖点却画了一条线」。
4. **状态与重置**：交互值进 widgetState（翻页/重开保留）；给一键「重置」回初始（大按钮）。
5. **无 hover 依赖**：提示用 tap 后 toast 或常驻标签；字号 ≥24px；错误红条+文字，不只靠颜色。
6. **投影可用**：body.proj 隐藏教师控制件，但学生可见的交互保留（学生上台拖）。
7. **确定性**：交互参数走白名单校验（同 slider expr 思路）；交互产生的数据进 sidecar 才落盘。
8. **落地路径**：`widget.kind` 注册 → widgetHtml/bindWidget 分支 → widgetState → Check 白名单 →
   金标准 + headless 探针（rAF 手动驱动）→ 本文档补小节。slider 是现成模板。
9. **拖点建议做「约束拖点」**（`widget.kind: dragpoint`，点只能沿给定线段/圆走）：命中大、轨迹可控、
   与书写冲突小；自由几何作图留给板书工具（已有平移/旋转/轴对称/中心对称，位似待补「点中心+输入比」）。

### 2.5 `compare` / `cardGrid` / `footer`

**卡片字段（两者完全相同，`DeckPlan.cs:777-788`）**

| 键 | 上限 | 说明 |
|---|---|---|
| `head` | 40 | 卡标题（可以是结论，如 `x = 2`） |
| `mark` | **4**（cardGrid 校验 **≤2**） | 圆形徽章：`①` `②` `✓` `✗` |
| `tag` | 16 | 标题下胶囊（如「倒着想」） |
| `tone` | `blue` / `green` / `red` / `amber`（认中文蓝/绿/红/黄） | 未知 → blue |
| `body` | 300 | 正文一段 |
| `rows` | 字符串列表 | **优先于 body**；每行 ≤40 字推荐 |
| `formula` | 200 | 贴底公式条（两卡自动同水平） |
| `result` | 120 | 验证结果（如 `3.4 ≠ 4.6`） |
| `verdict` | 20 | 结论胶囊（如「不是它的解」） |

**选择判据（`灵犀/规范/写教案SOP.md:136-155`）**

| 结构关系 | 用什么 |
|---|---|
| 2 个要点**对立**（正误 / 两种方法） | `compare`（恰好 2 卡 + VS） |
| 3–8 个要点**等重并列** | `cardGrid`（自动布局：1 居中 / 2 两列 / 3 三列 / 4 两行两列 / 5–6 三列 / 7–8 四列） |
| 2 个等重（不对立） | `cardGrid` + `vs: false` |

**硬校验**

**硬校验**：`compare` 恰好 2 项（`Check.cs:151-156`）；`cardGrid` ≤8 张（`:398-401`）；
`vs: true` 只能用于正好 2 张（`:402-405`）；`mark` ≤2 字符（`:406-410`）；`tone` 四色（`:411-417`）；
每张卡 `body`/`rows` 至少一项（`:418-423`）；**同页不能既有 compare 又有 cardGrid**（`:424-426`）。
`each: true`（逐卡揭示）→ N 张 = N 拍（`DeckPlan.cs:813-814`；`DeckExtras.cs:340-343`）。

**卡片小图 `cards[].geo`（1.9.210，卡片配图）**：每张卡可带一张静态几何小图，放在卡标题之下、正文之上（「看图判断 / 看图选择」题）。`compare` 与 `cardGrid` 通用。

```yaml
cardGrid:
  vs: false
  cards:
    - head: "是轴对称图形"
      mark: "✓"
      tone: green
      geo:
        objects:
          - {id: A, type: point, x: 20, y: 20}
          - {id: B, type: point, x: 80, y: 20}
          - {id: C, type: point, x: 80, y: 80}
          - {id: D, type: point, x: 20, y: 80}
        shapes:
          - {type: polygon, names: [A, B, C, D]}
        marks:
          - {type: right, at: A, from: B, to: D}
    - head: "不是轴对称图形"
      mark: "✗"
      tone: red
      geo:
        shapes:
          - {type: polygon, pts: [[20, 20], [80, 20], [88, 80], [10, 80]]}
```

| 约定 | 说明 |
|---|---|
| 子集白名单 | `objects` 只许 `point` + 字面 `x/y`（不解析构造点）；`shapes` 只许 `point/segment/line/ray/polygon/polyline/rect/circle/arc`（曲线用 polyline）；`marks` 只许 `angle/right/tick` |
| 静态 | 恒为全画：**不要写** `anim` / `step` / `until` / `duration`；写 `step` 会被 Check 提示 |
| 上限 | 点 ≤16、图元 ≤24；`caption` ≤16 字（卡片空间小，建议留空） |
| 版面 | 7–8 卡全配图会挤，建议拆页；点名（`names` / `marks` 的 at/from/to）必须先写进 `objects` 或用 `pts` |

`Check` 报 `卡片小图…` 时按上表收敛写法。

**正例（方法对比，`灵犀/规范/方法论/…:119-127`）**
```yaml
compare:
  - {head: "算术法", mark: "①", tag: "倒着想", tone: blue,
     body: "从已知推向未知，先求路程差、速度差", formula: "\\((3-1)\\div(1.2-0.8)=5\\)"}
  - {head: "方程法", mark: "②", tag: "顺着写", tone: green,
     body: "把未知当已知，直接写相等关系", formula: "\\(1.2x+1=0.8x+3\\)"}
footer: "从算式到方程，是数学的一大进步"
```
**反例（`灵犀/规范/写教案SOP.md:149-155` 记录的真实打回）**：5.2.4 P08 初版把**四个等重要点**
（分子单项式 / 分子多项式 / 每项都乘 / 典型易错）写成 `compare` → 只有前 2 张显示，后两个要点消失。
改法：`cardGrid: {vs: false, cards: [4 张]}`。

### 2.6 `steps`（流程条 = 式子变形链）

> **语义边界（最重要）**：`steps` 是「**一个式子变成另一个式子**」的链。
> **解题流程（设、列、解、验、答）不是变形链，用 `reveals`**（`灵犀/规范/写教案SOP.md:39, 143`）。

| 键 | 上限 | 说明 | 出处 |
|---|---|---|---|
| `label` | 8 | 胶囊（空 → 自动「第一步」/①②③） | `DeckPlan.cs:1156` |
| `title`（`动作`） | **24**，**必填** | 动作名（去分母 / 移项…） | `:1157`；`Check.cs:534-537` |
| `formula`（`原式`） | 120 | **只写纯公式**，整串必须是 `\(…\)` | `:1158` |
| `result`（`结果`） | 120 | 变形后的式子 | `:1159` |
| `note`（`备注`/`依据`） | 60（**>40 报警告**） | 一句依据 | `:1160`；`Check.cs:538-541` |
| `steps_layout` | `horizontal` / `vertical` | **不写 = 纵向**；横向最多 2 步 | `DeckPlan.cs:611-613`；`Check.cs:530-533` |

**硬校验**：步数 **2–8**，1 步改用 `define`（`Check.cs:522-529`）；横向最多 2 步（`:530-533`）；
每步必须有 `title`（`:534-537`）；`note` >40 字报警告（`:538-541`）；
**链式衔接 `steps[k].formula == steps[k-1].result`**（都非空才比，`:209-222`）。
占拍：纵向 **2n 拍**（n 行式子 + n 行动作），末步有 result 再 +1；**横向只占 1 拍**（`DeckExtras.cs:447-452`）。

**正例（`golden/steps.yaml` 同形）**
```yaml
steps:
  - {title: "去分母", formula: "\\(\\frac{x-1}{3}-\\frac{x+2}{4}=1\\)",
     result: "\\(4(x-1)-3(x+2)=12\\)", note: "两边乘 12"}
  - {title: "去括号", formula: "\\(4(x-1)-3(x+2)=12\\)",
     result: "\\(4x-4-3x-6=12\\)", note: "分配律，注意变号"}
  - {title: "合并", formula: "\\(4x-4-3x-6=12\\)", result: "\\(x-10=12\\)", note: "同类项相加"}
```
**反例（`灵犀/规范/写教案SOP.md:238` 坑 7）**
```yaml
steps:
  - {title: "设", formula: "设未知数 \\(x\\)", result: "…"}   # 混合串：eqCells 在 = 处切开，两边残缺 LaTeX
  - {title: "列", formula: "\\(2x+1=5\\)", result: "…"}       # 与上一步 result 不衔接 → Check 报错
```
**修法**：设列解答改用 `reveals`；`steps` 的 `formula`/`result` **只写整串 `\(…\)`**。

### 2.7 `table`（表格是题干的一部分，**不是页型**）

| 键 | 上限 | 出处 |
|---|---|---|
| `caption`（`表题`） | 60 | `DeckPlan.cs:933` |
| `note`（`脚注`/`说明`） | 120 | `:934` |
| `head`（`表头`） | **≤2 行** | `NormalizeTable`（`WholeLessonHtml.Blocks.cs:60`）；`Check.cs:448` |
| `rows`（`数据行`/`数据`） | **≤8 行**（渲染只画前 8） | `Blocks.cs:70`；`Check.cs:446-447` |
| 列数 | **2–7**（按 span 累加，不是 `row.Count`） | `Check.cs:445`；`Blocks.cs:49-50` |
| 单元格 | ≤60 字硬截断；**>24 字报警告** | `DeckPlan.cs:960, 968, 978`；`Check.cs:475-476` |
| `span` | **只允许出现在表头**，1–7；数据行强制 1 | `Blocks.cs:64, 74`；`Check.cs:456-461` |
| `align` | 长度 = 列数，`left`/`center`/`right`（认中文） | `DeckPlan.cs:984-990`；`Check.cs:462-463` |
| `highlight` | `{rows:[…], cols:[…], cells:["r-c", …]}`，**1 基，行不含表头** | `DeckPlan.cs:918-929`；`Check.cs:464-474` |

**默认值**：`head` 省略且 `rows` ≥2 行时，**第一行自动提升为表头**（`Blocks.cs:80-84`）。

**正例（双层表头，`golden/table.yaml:31-38`）**
```yaml
table:
  caption: "九年级课外兴趣小组活动次数"
  head:
    - ["年级", { t: "课外小组活动", span: 2 }]
    - ["", "文艺小组", "科技小组"]
  rows: [["七年级", "12.5", "4"], ["八年级", "10.5", "3"], ["九年级", "7", ""]]
  note: "请将九年级的活动次数填入上表"     # 留空待填写空串，渲染成 &nbsp; 不塌
```
**反例（列跨度不齐）**
```yaml
head:
  - ["年级", {t: "课外小组活动", span: 2}]    # 3 列
  - ["", "文艺小组", "科技小组", "合计"]        # 4 列 → Check 报「第 2 行表头列跨度 = 4，应为 3」
rows:
  - ["七年级", {t: "12.5", span: 2}]           # 数据行跨列 → 强制改回 1，格子错位
```

**一致性要求（Nova 不校验）**：同一列**同类内容用同一种写法**。
真实反例 `灵犀/总第07课时 … lesson.yaml:103-110`（P03）：第 3 列第 1 行是纯文本 `螺母 = 2 × 螺栓`、
第 2–4 行是 `\(3A = 2B\)` → 同列两种字体（正体 vs 斜体），学生看不出是同一通式的四个实例。改法：整列统一 `\(…\)`。

### 2.8 `figures`（教材插图）

| 键 | 上限 / 取值 | 出处 |
|---|---|---|
| 张数 | **≤4**（取前 4） | `DeckPlan.cs:59` |
| `src` | **相对 lesson.yaml 所在目录**；png/jpg/jpeg/gif/webp/svg | `DeckPlan.cs:74-86` |
| `id` | 40 | `:50` |
| `caption` | 60 | `:52` |
| `anchor` | 60；**必须是题干里出现的文字**，否则报「anchor 不在题干」 | `:53`；`Check.cs:140` |
| `layout` | `right` / `left` / `top` / `bottom`（默认 right） | `:44-45`；`Check.cs:137` |
| `width` | **左右并排时 0.15–0.45**（越界夹回 0.3）；上下排一律整行，1.0 合法 | `Check.cs:138-139` |
| `alt` | 120 | `:56` |
| `step` | 显示步号（可选，1.9.230）：0 / 1 = 进页即显示，>1 = 到该步才出现（带步号的图仍先占位置，不会把揭示卡挤走） | `DeckPlan.cs`（`YamlFigures`） |
| `after_block` | 可选（1.9.232，通常由编辑器写入）：-2 自动 / -1 最前 / N = 第 N 个内容块之后（0 基） | `DeckPlan.cs`（`YamlFigures`） |

**硬规则**
- 图片文件必须**真的存在**，否则 `Check` 报「缺图」（`Check.cs:136`）。
- 题干写了「图 5.1-2」但既没有 `figures` 也没有对应 `geo.caption` → 报「缺图」（`Check.cs:131-133`）。
- 装配时读成 data URI 内嵌，**课件仍是单文件**（`DeckPlan.cs:89`）。

**正例**
```yaml
figures:
  - {id: fig-5.1-2, src: "assets/教材/figures/fig-5.1-2.png",
     caption: "图 5.1-2　纪念币", anchor: "纪念币", layout: right, width: 0.3}
```
**反例**
```yaml
figures:
  - {src: "C:/Users/…/fig.png", layout: center, width: 0.8}
# 绝对路径 → 找不到文件（缺图）；layout: center 非法 → 夹回 right；width 0.8 越界 → 夹回 0.3
```

### 2.9 `geo`（构造式几何图）

**三层结构**：`objects`（构造点）→ `shapes`（图元，用 `names` 引用点）→ `marks`（标注，用字母引用）。
**有 `objects` 的图自动走等比坐标**（垂足 / 直角 / 等角弧在视觉上才成立）。

#### objects（构造点，`Normalize.cs:289-328`）

| `type` | 必需字段 | 说明 |
|---|---|---|
| `point` | `id`, `x`, `y` | 坐标 0–100 版面百分比，**y 向下** |
| `midpoint` | `id`, `a`, `b` | 两端点 id（= `divide` 的 1:1 特例） |
| `divide` | `id`, `a`, `b`, `ratio` | **定比分点**：`ratio: "m:n"` 即 AE:EB = m:n，E = A + m/(m+n)·(B−A)。缺省 `1:1` |
| `foot` | `id`, `p`, `line: [a,b]` | 点 p 向线 ab 作垂足 |
| `intersection` | `id`, `l1: [a,b]`, `l2: [c,d]` | 两线交点 |
| `circleIntersect` | `id`, `c1`, `c2`, (`r1`\|`through1`), (`r2`\|`through2`), `side` | 两圆交点；`side: 1` 上 / `-1` 下 |
| `lineCircleIntersect` | `id`, `center`, `line: [a,b]`, (`r1`\|`through1`), `side` | 线圆交点；`side: 1` 沿直线正方向 |

- **所有引用的 id 必须在 `objects` 里定义过**，否则 `Check` 报「构造点引用不到」（`Check.cs:301-302`）。
- `through1/through2`：1 个点 = 圆心到该点距离；2 个点 = 两点距离（`WholeLessonModels.cs:913-919`）。
- **坐标一律 Nova 解算，灵犀只写关系**：`AE:EB = 1:2` 写 `divide`，不要手算坐标；
  `|AE| = 2` 写 `lineCircleIntersect(center:A, line:[A,B], r:2)`。
- **构造点也能当折痕端点 / 动画参考点**（1.9.199 起）：`drawGeo` 解算好的点表会传给动画层
  （`cv.__novaGeoCN`）。此前动画层只认 `type: point` 的原始 x/y，用 `midpoint`/`divide` 当折痕端点会**静默不播**。

#### shapes（图元，`Normalize.cs:330-379`）

**`type` 白名单（12 种）**：`point` `segment` `line` `ray` `polygon` `polyline` `rect` `circle` `arc` `axes` `numberline` `func`
（`Check.cs:239-243`；其它类型 → 报「几何图元不支持」）

| 键 | 说明 |
|---|---|
| `pts` | `[[x,y], …]`，夹到 0–100；`circle` 用两点（圆心 + 圆上点），`rect` 用对角两点 |
| `names` | 按 id 引用构造点，**有 names 时 pts 可省**；≤12 个 |
| `label` | 图形中央的字母 |
| `labels` | 每个顶点的字母；**写 `''` 表示这一位不标**；不写这一位 = 用 names 自动补 |
| `step` | **第几档画出，1–9**；1 档 = 静图 |
| **`until`** | **第几档消失（1.9.212）**：0 / 不写 = 永久可见；写 N 则该图元只在 `step ≤ 当前拍 < N` 时可见（「先画辅助线 → 到点擦掉 → 只留结果」，如五角星擦去多余的线）；页面会自动多给一拍显示擦除后的终态 |
| **`labelDx` / `labelDy`** | **顶点字母 / 标注文字微调（1.9.211）**：版面百分比 -40–40，0 = 自动；数组与 `labels` 一一对应（`shapes`），`marks` 上是单个数。老师可在画布上直接拖字母 / 度数，拖完写回这两个字段 |
| `dash` | 虚线（辅助线） |
| `expr` / `range` | `func` 用；`expr` 只放行数字 x 的四则运算括号幂；`range` 默认 5 |
| `color` | hex `#rrggbb`；留空跟随主题 |
| **`width`** | **线宽 CSS px，可选，clamp 2–12**；不填沿用全局线宽。一体机远看：目标段加粗、参照段保持细 |
| **`dot`** | **point 图元点半径 CSS px，可选，clamp 4–16**；不填沿用全局比例。线段端点自动点**不用单独字段**，跟随本图元 `width`（`max(4, width×1.15)`），线粗点也粗 |
| `center` / `r` / `through` / `near` / `span` / `major` | `arc` 用，见下 |
| **`fromDeg` / `toDeg`** | **arc 起止角（度，数学方向 0=右、90=上）** |

> ⚠️ **已核实的契约不一致（灵犀侧 schema 写错了）**：`灵犀/规范/管线/schema.geo.json` 把 arc 角度键声明为
> **`from` / `to`**，但 Nova 的属性名是 **`FromDeg` / `ToDeg`**（`WholeLessonModels.cs:854-855`，反序列化只忽略大小写）。
> 写 `from: 0, to: 90` → 两角都取默认 0 → **画出退化弧（看不见）且不报错**。
> **修法：灵犀 schema 与产出统一改成 `fromDeg` / `toDeg`**。（`marks` 的 `from`/`to` 是点名，那两个是对的。）

**arc 三种写法**
```yaml
# ① 三点式（优弧用 major: true）
- {type: arc, names: [A, B, C], major: false, step: 2}
# ② 圆心 + 半径 + 角度（`fromDeg/toDeg` 与 `from/to` 两种键名都认；投影/编辑器用 from/to）
- {type: arc, center: O, r: 30, fromDeg: 0, toDeg: 90, step: 2}
# ③ 尺规短弧（推荐：只画交点附近那一段，不画整圆）
- {type: arc, center: C, through: [A, B], near: D, span: 50, step: 3}
```
`through`：1 个点 = 圆心到该点；`[A,B]` = |AB|。`span` 夹到 1–360，建议 30–60。

#### marks（标注，`Normalize.cs:381-404`）

| `type` | 必需 | 说明 |
|---|---|---|
| `right` | `at`, `from`, `to` | 直角小方块 |
| `angle` | `at`, `from`, `to`, `label` | 角弧 + 度数文字；可选 **`radius`**（见下） |
| `tick` | `at` **或** `from`+`to` | 等长刻线；`label` 区分第几组（1/2/3） |
| `len` | `from`, `to`, `label` | 长度文字写在段中点上方；`side: -1` 放下方 |

**`marks` 的显隐 / 微调**：`marks` 同样支持 `until`（1.9.212，用法同 `shapes.until`：辅助角的度数先出现、后擦掉）与 `labelDx` / `labelDy`（1.9.211，单个数，排版百分比微调文字）。`Check` 报「几何显隐窗口写错」时检查 `until ≥ step` 且 ≤8。

**marks 颜色（1.9.200 起）**：可选 `color`（hex）显式指定；**不填自动继承所属图元的 `color`**——
`tick`/`len` 继承 `from–to` 那条段；`angle`/`right` 继承 `at–from` 与 `at–to` 两条边
（两边同色取同色，异色取 `from` 边）；都没有才退回主题辅助色。三色语义不再断在标注层。

**已适配、无需再提的两项**（灵犀请求 3/5 销账）：canvas 已按 `devicePixelRatio`（上限 2）放大并
`setTransform(dpr,…)`，4K 不糊；geo 已统一 `lineCap/lineJoin = round`（含虚线）。

**`angle.radius`（2026-12-06 新增，回应第6课时反馈请求 1）**：角弧半径，画布局部像素，
不填 = 默认 `max(16, 线宽×7)`；给了就夹到 **6–200**。
**同一顶点引出的相邻角必须给不同半径**，否则两条弧衔接成一条大弧，学生分不清是两个角。
标签自动跟着半径走（画在 `radius + 10` 处），不用另调。

```yaml
marks:
  - {type: angle, at: O, from: A, to: B, label: '1', radius: 18, step: 2}   # 小弧
  - {type: angle, at: O, from: B, to: C, label: '2', radius: 32, step: 2}   # 大弧
```
> 实测（`check-geo-radius-reflect.js`）：两条弧半径 = 18 / 32，不再衔接。
> 半径差建议 ≥10px；`label` 用「1 / 2」比「∠AOB / ∠BOC」更省地方。

**`at`/`from`/`to` 必须出现在某个图元的 `labels` / `names` / `label` 里**，
否则标注静默消失，`Check` 报「几何标注引用不到」（`Check.cs:317-338`）。

#### 几何动画（`anim`）

| `anim` | 必需 | 出处 |
|---|---|---|
| `point` / `line` | — | 点动成线 / 线动成面 |
| `plane` | `preset` + 参数：`rect-rotate-cylinder`(r,h) / `right-triangle-rotate-cone`(r,h) / `trapezoid-rotate-frustum`(r1,r2,h) / `semicircle-rotate-sphere`(r) | `Check.cs:376-390` |
| `rotate` | **一条 `ray` 图元**（`names[0]`=旋转中心、`names[1]`=起始方向）+ `sweep`（-360–-1 或 1–360，负=顺时针） | `Check.cs:341-350` |
| `reflect` | 折痕（`axis: [两点]` 或 `crease` 推导）+ 一条 `ray` **或**一个 `polygon`；可选 `side` / `foldAngle` / `overlap`（见「一般折叠」） | `Check.cs`（reflect 分支） |
| `net`（带 `cells`） | 任意 6 格展开图：`cells` 给 6 个四点多边形（点可写 `[x,y]` 或 objects 点名 `[A,B,C,D]`），Nova 自动判合法 / 重叠；不写 `which` | `Check.cs`（cells 分支） |
| `stack` | 反例叠回：`cells` 给 2–8 格，按顺序一格一格折 180° 叠回（直条 / 田字 / 凹字「折不拢」） | `Check.cs` |

**动画结果不泄底（1.9.200，修灵犀《动画结果图元提前显示bug》）**：`point` / `line` 的「结果图元」
（点动成线里连接首末两点的那条 segment；线动成面里的扫过 rect/polygon）在 **`up < anim step` 时不画**，
进页只画两端点（point）或已知线段（line），点「下一步」才播动画、播完结果才出现。
`reflect` / `net` 的图元是**已知信息**（纸 / 折痕 / 展开图），**不隐藏**，回归无变化。
`rotate` 的结果射线本就 = anim step、底图提前不画，无需改。**yaml 写法不用动**（结果 segment 写 step 1 也对）。

**`reflect`（轴对称 / 折纸，2026-12-06 新增，回应第6课时反馈请求 2）**

被折的图形绕折痕**翻到空中再落下**，终点精确落在镜像位置。轨迹是真实折纸的运动，不是纸面内滑动：

设垂足 `F`（点 P 到折痕的垂足，即圆心）、半径 `r = |PF|`、`n` 为画布内由 F 指向 P 的单位垂向、
`d` 为画布外方向 z 的投影方向（短缩系数 `K = 0.35`），转角 `θ = π·t`：

```
E(t) = F + r·cosθ·n + K·r·sinθ·d
```

- `t=0` 在 P；**`t=0.5` 抬离纸面 `K·r·sin45°`（在空中，不是贴在折痕上）**；`t=1` 时 `sinπ=0`，**精确落在 P′，零误差**
- **角速度匀速**（θ 线性于 t，不先快后慢）
- `d` 取「与折痕 u、与垂向 n 都成 45°」的单位向量（`±(u+n)`、`±(u−n)` 四候选里朝屏幕上方那个）：
  只沿折痕会让 `side:both + 90°` 的两片**塌缩到折痕线上**（看不出帐篷）；只沿垂向又退化成纸面滑动；
  固定取画布 −y 会在水平折痕时与 n 平行、抬起量退化为 0。45° 三种退化都不发生。
- **ray 与 polygon 都支持**：多边形每个顶点各自按自己的垂足 / 半径同时起折、各自精确落位
  （落在折痕上的顶点 r=0，不动）

> 1.9.199 前的实现是「垂直分量按 cos(π·t) 收放」——点在纸面内沿垂线滑过去，观感是贴纸翻面，
> 一线教师指出不真实，已按上式改为空中半圆。**yaml 契约不变**。

自动画出的辅助元素（不用写进 yaml）：
- 折痕 = **点划线**的对称轴，两头出头（看得出是无限长的轴）
- **空中半圆残影**（淡虚线弧，只在过程中）= 「折」这个动作本身的轨迹
- **对应点连线**（直线虚线）+ 垂足处的**直角记号** → 「对称轴垂直平分对应点连线」；**终帧只留这条直线**，不留弧
- 原位**残影**（淡虚线），折过去之后还看得见原来在哪
- 运动图形红色：ray 带箭头与端点圆点；polygon 画闭合轮廓 + 淡填充（读作一张纸）；`endLabel` 给 ray 终帧标签

```yaml
geo:
  anim: reflect
  axis: [O, C]          # 折痕 = ∠AOB 的平分线
  duration: 2400
  step: 2               # 动画那一拍
  endLabel: B
  objects:
    - {id: O, type: point, x: 20, y: 75}
    - {id: A, type: point, x: 87, y: 63.2}
    - {id: B, type: point, x: 54, y: 16.1}
    - {id: C, type: point, x: 61, y: 46.3}
  shapes:
    - {type: ray, names: [O, A], step: 1}          # 被翻折的边（第一条过 O 且不与轴同向的 ray）
    - {type: ray, names: [O, C], step: 1, dash: true}
    - {type: ray, names: [O, B], step: 2}          # 目标：终帧与它重合
```

**写 reflect 的硬要求**（否则 `Check` 报「几何动画参数不对」/「折痕点名解不到」）：
1. 折痕二选一：`axis: [两点]`，或 `crease` 推导（见下）。点名必须能解算（`objects` 里声明过，
   可以是 `point`/`midpoint`/`divide`/`foot`/`intersection`/圆交点）。
2. 要有可折的图形：一条 `ray` 过折痕（**与折痕同向的那条自动排除**，不会把轴自己当被翻折的边），
   或一个 `polygon`（≥3 顶点）。两者都有时取 `shapes` 里**排在前面**的那个。
3. 想让终帧「正好重合」，**折痕必须真是角平分线，且两条边等长**（`|OA| = |OB|`）——
   折叠保长，边不等长时终帧只落在目标射线的方向上、端点差一截。
   构造图走**等比坐标**，所以直接在 0–100 数据空间里算角平分线即可。
4. `names` 引用的点名必须在 `objects` 里声明过（多边形也一样）。
5. **多边形请用凸的**：半平面裁剪对凹多边形会产生多余连接边，`Check` 会提示拆成凸多边形。

**多边形正例**（等腰三角形沿底边上的高折叠，两半重合 = 轴对称图形）：
```yaml
geo:
  anim: reflect
  axis: [O, C]
  step: 2
  objects:
    - {id: O, type: point, x: 50, y: 12}
    - {id: C, type: point, x: 50, y: 88}
    - {id: P1, type: point, x: 50, y: 20}   # 在折痕上 → r=0，不动
    - {id: P2, type: point, x: 25, y: 75}
    - {id: P3, type: point, x: 75, y: 75}
  shapes:
    - {type: polygon, names: [P1, P2, P3], step: 1}
    - {type: segment, names: [O, C], step: 1, dash: true}
```

#### 一般折叠（1.9.199）：折痕切开的两侧，各自独立折

**统一模型**：折痕把多边形切成两侧（半平面裁剪），**只有选中的那侧绕折痕转**，另一侧留在原位。
每侧转的角度可配，于是「对折重合 / 折一个角 / 两边立起成帐篷」都是同一套参数的不同取值。
折痕不穿过图形时裁剪退化为一侧为空 → 整块翻过去（旧行为）。

| 参数 | 取值 | 说明 |
|---|---|---|
| `axis` | `[E, F]` | 折痕 = 过这两点的直线（点可由构造点解算） |
| `crease.perpBisector` | `[A, C]` | 折痕 = AC 的**垂直平分线**（把 A 折到 C） |
| `crease.vertex` + `onto` + `through` | `D` + `[A,B]` + `A` | 把 vertex 折到 onto 这条边上、**折痕过 through**。落点 = 以 through 为圆心、`|through·vertex|` 为半径的圆与 onto 的交点；折痕 = vertex→落点 的垂直平分线 |
| `crease.near` / `crease.side` | 点名 / `1`\|`-1` | 落点有两个解时的取舍：`near` 取靠近该点的那个；否则 `side: 1` 沿 onto 正方向、`-1` 反方向 |
| `side` | **点名** / `both` / `+1` / `-1` / 空 | 折哪侧。**推荐写点名**（"折含 A 的那边"），不用判断法向符号。空 = 自动：`crease.vertex` 那侧优先，否则第一个离轴顶点那侧 |
| `foldAngle` | 1–180，默认 **180** | 180 = 平贴到另一侧；**90 = 立起**（帐篷 / 二面角）。**不叫 `angle`**——那个键已是 rotate 的 sweep 别名 |
| `overlap` | `true` | 高亮「折过去的部分 ∩ 不动部分」（求重叠面积题）。只在单侧平折（180°）时有意义 |

**教材折法 → 参数对照**

| 折法 | 写法 |
|---|---|
| 等腰三角形沿高对折重合 | `axis: [顶点, 底边中点]`（中点用 `midpoint`），`side` 任一侧 |
| 矩形沿 EF 折一个角 | `axis: [E, F]`，`side: A`，`overlap: true` |
| 沿对角线折 | `axis: [A, C]`，`side: B` |
| 把 A 折到 C | `crease: {perpBisector: [A, C]}` |
| 把 D 折到 AB 上、折痕过 A | `crease: {vertex: D, onto: [A,B], through: A, near: B}` |
| 两边合拢立起（二面角） | `side: both`，`foldAngle: 90` |
| 两边都平折互换 | `side: both`（默认 180） |
| E 是 AB 的三等分点 | `E: {type: divide, a: A, b: B, ratio: "1:2"}` → `axis: [E, F]` |

**正例：矩形折一个角 + 重叠高亮**（`golden/geo-fold.yaml` 第 1 页）
```yaml
geo:
  anim: reflect
  axis: [E, F]
  side: A                 # 折含 A 的那个角
  overlap: true           # 高亮重叠部分
  step: 2
  objects:
    - {id: A, type: point, x: 20, y: 20}
    - {id: B, type: point, x: 80, y: 20}
    - {id: C, type: point, x: 80, y: 80}
    - {id: D, type: point, x: 20, y: 80}
    - {id: E, type: divide, a: A, b: D, ratio: "1:1"}   # AD 中点
    - {id: F, type: divide, a: A, b: B, ratio: "1:2"}   # AF:FB = 1:2
  shapes:
    - {type: polygon, names: [A, B, C, D], step: 1}
    - {type: segment, names: [E, F], step: 1, dash: true}
```

**正例：把 D 折到 AB 边上、折痕过 A**（落点由 Nova 解算，灵犀不算坐标）
```yaml
geo:
  anim: reflect
  crease: {vertex: D, onto: [A, B], through: A, near: B}
  side: D
  step: 2
```

**正例：两侧同时立起 90°（帐篷 / 二面角）**
```yaml
geo:
  anim: reflect
  axis: [O, M]            # M = midpoint(P2, P3)
  side: both
  foldAngle: 90
  step: 2
```

#### 立体展开图（`anim: net`，1.9.199）：正方体 11 种 / 长方体 54 种，展开与折叠

**不手抄净图**：枚举「面邻接图的生成树」（6 面 12 边 → 384 棵）→ 由树滚出盒体放置 →
关于公共边摊平成净图 → 去掉平面重叠 → 二面体去重。正方体得 **11**、三边互异的长方体得 **54**、
两边相等得 29；换 `dims` 自动重算。折叠 = 每个子面绕它与父面的公共边转 90°、变换沿树复合；
`mode: unfold` 是同一过程倒放。

| 参数 | 取值 | 说明 |
|---|---|---|
| `net` | `cube` / `cuboid` | 正方体 / 长方体 |
| `dims` | `[a,b,c]` | 长方体三边（cube 忽略，归一为 1,1,1） |
| `which` | 0 起 | 第几种净图（cube 0–10，cuboid 0–53）；越界安全回落 0 |
| `mode` | `fold` / `unfold` | 展开图→立体 / 立体→展开图 |
| `step` / `duration` | 同其它 geo 动画 | 动画那一拍 / 时长 |

```yaml
geo:
  anim: net
  net: cuboid
  dims: [3, 2, 1]
  which: 5
  mode: unfold
  step: 2
```

> 实测（`check-net.js`）：11 / 54 / 29 枚举正确；**11 种正方体净图折到 90° 全部精确闭合**
> （六面贴六个面平面，最大偏差 0）；长方体抽样闭合；unfold 播到底所有面回 z=0；
> 中途帧既非全平也非全闭合；SAT 重叠判定单测（相邻 / T 接 / 真重叠 / 包含）全对。
>
> **渲染用工程图隐藏线画法**（看起来是实心而不是透明盒）：视向取等距投影的 (1,1,1)，
> 面朝向 = 法向·视向 > 0；只填朝前的面；一条棱可见 = 相邻两面至少一面朝前，
> 两面都朝后的棱画**虚线**（叠在实心面之上）。部分折叠时未闭合的边界棱一律实线。
>
> **与灵犀《正方体展开图研究》对齐**：① 四族分类与编号（141-1…33-1）用其 11 个标准格集做
> 二面体匹配得到，实测 141×6 / 231×3 / 222×1 / 33×1；② 面按对面组 (0,1)/(2,3)/(4,5) 记 1/2/3、
> 同色同数字 = 折后对面（实测折后三组各落平行平面）；③ 视角随进度从正上方俯视（t=0，方格纸，
> 与其图表同观感）渐变到等距（t=1，立体），展开态便于「找对面」抢答。

**角平分线折纸也有三角形阴影了**：ray 模式现在用「顶点-动点-折痕上同半径点」围出三角形 flap 画阴影
（与多边形折叠同一观感），不再只有一条线。

#### 任意 6 格展开图与反例叠回（`cells` / `stack`，1.9.209，1.9.214 修复）

不写 `which`、直接给 6 个四点多边形 `cells`，Nova 自动识别相邻边当铰链、逐面折 90°：
能折成正方体的自动闭合，非法展开图（重叠 / 折不拢）自动标出反例；不用记 11 种编号。
**反例也是合法课件**：1×6 直条 / 田字 / 凹字不是展开图，用 `net`（标重叠）或 `stack`（叠在同一位置）展示「为什么折不拢」，不要改用 `reflect` 一面一面拼。

```yaml
geo:
  anim: stack          # 或 net
  cells:
    - [[10, 10], [20, 10], [20, 20], [10, 20]]
    - [[20, 10], [30, 10], [30, 20], [20, 20]]
    # ... 2–8 格（stack）/ 6 格（net）
  step: 2
```

| 约定 | 说明 |
|---|---|
| `cells` 点坐标 | 量级任意、可为负（Nova 按包围盒自动适配并居中）；点也可写 objects 里的点名，如 `[A, B, C, D]` |
| 与 `which` 关系 | 给了 `cells` 就不再依赖 `which`；`stack` / `net( cells )` 自动判合法 / 反例 |
| 上限 | `net` 需 6 格；`stack` 2–8 格；`step` 同其它 geo 动画（动画那一拍） |
| 1.9.214 修复 | 自定义 cells 两处静默失效（播放数据漏下发 + 负坐标被夹成 0）已修，旧课件按模板重编译即可 |

#### 这套能力能拓展吗（铰链树是通用模型）

能。`reflect` 是**单铰链**折叠、`net` 是**铰链树**折叠，二者同源：都是「绕一条 3D 直线转一个角度、
变换沿结构复合」。把铰链树换掉即可推广：

- **棱柱 / 棱锥 / 正四面体 / 正八面体…**：面邻接图 + 生成树枚举同一套代码，只需换面形状与邻接表；
  净图计数随多面体变（正四面体 2 种、正八面体 11 种…）。
- **任意多面体净图**：只要给出面（平面多边形）+ 公共边，引擎不关心是不是盒体。
- **部分折叠 / 二面角**：`net` 的每铰链角度已可配（reflect 的 `foldAngle` 同理），可做「折到 60°」这类探究。
- **剪切展开（不同生成树）对比**：同一多面体不同净图并排，正是「展开图不唯一」的直观课。
- 边界：凹多面体 / 自交净图需要更重的重叠判定；圆面（圆柱 / 圆锥侧面）是曲面，需另行参数化，不在铰链树模型内。

> 实测（`check-reflect-math.js`，30 条）：默认只折一侧且**折过去与另一侧完全重合**；
> `side: both` 两条 flap 各自精确落到对面；`both + 90°` 两底角顶点**在空中相遇（0.000px）**；
> 折一个角只裁出那个角（三角形 flap）、每个顶点各自落到镜像；`overlap` 高亮存在、缺省不高亮；
> `perpBisector` 把 A 精确送到 C；`vertex/onto/through` 把 D 送到 AB 上正确位置 (70,20)；
> 折痕在图形外时整块翻过去；折痕端点用 `midpoint` 构造点也能折。
> 浏览器端到端（`check-fold-play.js`，接管 rAF 驱动帧）：四页各 **23 个 flap 形态**，
> `both` 页 **46 个**（两条 flap 同时动），无异常。

> 实测（`check-reflect-math.js`，按灵犀验收单 §5 逐条量）：
> 终点与镜像点 **0.0000px**、与目标射线 OB **0.147px**（≤2px）、`|OE| = |OA|`；
> **空中感** t=0.5 偏离纸面直线 **42.70px = r·K·sin45°**（精确相等，>12px 肉眼可辨）；
> **匀速** θ 与 π·t 最大偏差 **0.00000 rad**；
> **多顶点** 三角形三顶点各自落位偏差 **0.0000px**、同时抬起比例 **1.000**；
> 终帧保留对应点连线直线虚线、不留半圆残影。
> 浏览器端到端（`check-reflect-play.js`，接管 rAF 手动驱动帧）：**19 帧 / 19 个不同端点**、无异常。

> **版本注意**：`reflect` 在 **1.9.197** 里因 `Normalize` 的 geo.anim 白名单漏了它而**只画静态图**
> （校验侧白名单已含 reflect，两处不同步 → 「校验通过但不播」）。**1.9.198 已修**。
> 用 1.9.197 导入并保存过的折纸课件，`anim` 在保存时已被清空（sidecar 也丢了），
> **需要重新导入 lesson.yaml**；1.9.198 之后保存的不再丢。
> 新增 anim 类型时务必同时改 `DeckPlan.Check.cs` 与 `WholeLessonHtml.Normalize.cs` 两份白名单——
> 回归已加「逐个 anim 类型断言 Build 后播放数据仍带该类型」的投影级守卫。

`duration` 500–10000ms（默认 3000）；`endLabel` 终止射线标签（默认取 `imageLabels[0]`）。
**动画块的 `step` 是「动画那一拍」**，图从第 1 拍就在场（`Warnings.cs:332-334, 392-400`）。

**正例（真实且正确：`灵犀/第六章第6课时 … lesson.yaml:83-104`，P03）**
```yaml
geo:
  objects: [{id: O, type: point, x: 12, y: 70}, {id: A, type: point, x: 90, y: 70},
            {id: B, type: point, x: 74, y: 46}]
  shapes:
    - {type: ray, names: [O, A], labels: [O, A], step: 1}
    - {type: ray, names: [O, B], labels: ['', B], step: 1}
  marks: [{type: angle, at: O, from: A, to: B, label: "1", step: 2}]
```
**反例**
```yaml
geo:
  shapes:
    - {type: ray, names: [O, A]}                    # O/A 未在 objects 定义 → 「构造点引用不到」
    - {type: angle_arc, center: O, from: 0, to: 90} # 类型不支持 + 角度键名错（应 arc + fromDeg/toDeg）
  marks:
    - {type: angle, at: O, from: A, to: B, label: "1"}  # labels 里没 A/B → 标注静默消失
```

**其它硬规则**
- `geo.caption` 建议写教材图号（如「图 6.2-16」），题干引用图号时 Nova 靠它认图（`Warnings.cs:203-213`）。
- **不要写页级 `type: geo`**（`geo` 不是页型）；页型用 `demo` / `practice`。
- 一个图元都没有、也没有 caption / anim 的 geo 块会被整块丢弃（`Normalize.cs:239-240`）。

### 2.10 `errorPair` / `moveVisual` / `distribute`

#### errorPair（易错对比卡）

```yaml
errorPair:
  question: "两位同学都设生产螺母 x 名，谁列对了？"   # ≤80
  right: {head: "✓ 正确", body: "\\(2000x=2\\times1200(22-x)\\)",
          why: "螺母总数 = 2 × 螺栓总数", hl: ["2000x"]}
  wrong: {head: "✗ 错误", body: "\\(1200x=2\\times2000(22-x)\\)",
          why: "把「螺母=2×螺栓」写反了", hl: ["1200x"]}
  foot: "先写「谁 = 2 × 谁」，再代入"                # ≤80
```

| 规则 | 出处 |
|---|---|
| `right` / `wrong` **两侧都必须有 `body`**，缺一侧整块丢弃 | `DeckPlan.cs:1067, 1079`；`Check.cs:159-163` |
| **`hl` 必须逐字匹配 body 原文**（否则不高亮，报「高亮没对上」） | `DeckPlan.cs:1102-1107`；`Check.cs:164-168` |
| **两侧去掉 hl 后必须逐字相同**（差异只在那一处） | `Check.cs:226-236` |
| 有 errorPair 时旧「易错：」揭示条被自动删 | `Normalize.cs:170-172` |
| 排在**所有揭示之后**，占 1 拍 | `DeckExtras.cs:395`（Order 90, BeforeReveal=false） |
| `reveals` 可以为空（errorPair 替代它） | 真实正例：`灵犀/第六章第6课时 …:338-356` |

**反例（真实：`灵犀/第六章第6课时 6.3.2 角的比较与运算 lesson.yaml:338-356`，P16）**
```yaml
errorPair:
  right: {head: "126°43′", body: "借 1° 作 60′：179°60′－53°17′", why: "分不够减向度借 1"}
  wrong: {head: "127°43′", body: "180°－53°＝127°，直接拼 43′",   why: "借位后度位忘记减 1"}
  # ← 没有 hl；两侧 body 结构完全不同
```
后果：学生看到两张**不一样的式子**，而不是「同一道题的两种做法，只差一处」，易错卡的教学价值丢失。
**修法**：让两侧**只有 hl 那一段不同**（去掉 hl 后逐字相同，`Check.cs:226-236`），例如：
```yaml
right: {body: "180°－53°17′ = 179°60′－53°17′", hl: ["179°60′"], why: "借 1° 作 60′，度位减 1"}
wrong: {body: "180°－53°17′ = 180°60′－53°17′", hl: ["180°60′"], why: "借位后度位忘记减 1"}
```
若差异无法收敛到一个子串，**改用 `compare` 两张卡 + `footer` 点出错因，不要用 errorPair**。

#### moveVisual（移项搬家图）

```yaml
moveVisual:
  before: "3x {m1}+ 20{/m1} = {m2}4x{/m2} − 25"
  after:  "3x {m2}− 4x{/m2} = − 25 {m1}− 20{/m1}"
  moves: [{id: m1, tone: hot}, {id: m2, tone: accent}]
  definition: "把等式一边的某项**变号**后移到另一边，叫移项"
  basis: "等式的性质 1"
```

**规则**：`before`/`after` ≤200 且**必须都含 `{` 标记**，否则整块丢弃（`Normalize.cs:178-187`）；
`moves` ≤4 条，每个 `id` 在 before/after **各标记一次**（`Normalize.cs:185`；`Check.cs:171-177`）；
**等式守恒**（去标记后左右两边各自逐字相同，`Check.cs:186-194`）；**必须变号**（`SignFlip(after项)==before项`，`:195-202`）；
`tone` 只认 `hot`/`accent`（`Normalize.cs:184`）；有 moveVisual 时 `stem` 不单独成块、`reveals` 全部 Step=0（`Build.cs:144`；`Warnings.cs:452`）；
占 **3 拍**（图 / 定义 / 依据各一步，`DeckExtras.cs:190, 456-462`）。

#### distribute（分配律展开）

```yaml
distribute:
  factor: "6"
  terms:
    - {before: "\\(\\frac{x}{2}\\)", after: "\\(3x\\)", changed: true}
    - {before: "\\(-\\frac{x-1}{3}\\)", after: "\\(-2(x-1)\\)", changed: true}
  note: "每项都乘 6，分子是多项式要加括号"
  animate: B        # A / B；整课最多 1 页开动画
```

**规则**：`factor` 必填（≤40），缺了整块丢弃（`DeckPlan.cs:1030`；`Normalize.cs:154`）；`terms` **2–4 项**（`Check.cs:546`）；
`before` ≠ `after`（乘开后必然变化，`:552-557`）；整课 **≤1 页**开动画，动画页**不放 steps/compare/cardGrid**（`:558-564`）；
`before`/`after` ≤40、`note` ≤60（`Normalize.cs:141-151`）。

### 2.11 `journey`（渲染器插件 · 线段图 / 行程图）

插件契约：`renderers/_manifest.json`（protocol `renderers/v2`，别名 `segment` → `journey`）。
**数据形状由插件硬校验，写错只丢那一条（v2.1.1 逐字段降级），点数不足才整图兜底。**

| 键 | 硬约束 | 出处（`renderers/journey.js`） |
|---|---|---|
| `points` | **2–6 个字符串**（或 null） | `:50-51, 202-210` |
| `lengths` | **n−1 个正数**，**不要加引号**（字符串会报错，不许退化成等分） | `:213-226` |
| `focus` | 1–n 的整数（关键点加粗） | `:280-285` |
| `spans[]` / `bands[]` | `{from, to}` **1–n 整数且 from ≠ to** | `:229-251` |
| `spans[].label` | 跨段标注文字（如 `x km`） | — |
| `bands[].eq` / `note` | 色带上的式子 / 说明 | — |
| `tone` | **只认 `unk`（蓝·未知量）/ `hot`（红·已知）/ `ok`（绿·算出）** | `:44-48, 264-272` |
| `level` | **只能 0 或 1**（1 = 错层下沉，长带嵌短带时用） | `:286-290` |
| `beat` | **≥1 的整数**；省略 = 一直显示（静态） | `:291-293` |
| `times[]` | **长度 = points 长度**，每项 ≤8 字字符串或 null | `:298-309` |
| `timesBeat` | ≥1 整数（时间整组一起给） | `:311-313` |
| `caption` | ≤20 字 | `:316-318` |
| `motion.actors` | 1–4 个，`{from,to}` 同上 | `:252-262` |

**拍序规则（灵犀侧必须自己保证）**
- 语义是**包含式**：第 k 拍显示所有 `beat ≤ k` 的元素（`journey.js:7`）。
- 总拍数 = `max(beat)`（含 `timesBeat`），**>8 拍 Nova 报「拍数过多」**（`Check.cs:506-512`）。
- **拍号要连续 1…N**：跳号（如 1,2,4）会产生空拍，老师按一次「下一步」画面没变化。
- 推荐拍序：`1 题干 → 2 图 → 3 已知段 → 4 未知段 → 5 时间 → 6 色带式子 → 7 结论`，**≤7 拍**（`灵犀/规范/写教案SOP.md:213-222`）。

**正例（真实且正确：`灵犀/总第06课时 5.2.4 去分母 lesson.yaml:177-192`）**
```yaml
journey:
  caption: "图 5.2-1"
  points: [王家庄, 青山, 翠湖, 绿水]
  lengths: [180, 50, 70]            # n-1 个正数，不加引号
  focus: 3
  times: ["10:00", "13:00", null, "15:00"]   # 与 points 等长，null = 不标
  timesBeat: 3
  spans:
    - {from: 1, to: 3, label: "x km", tone: unk, level: 1, beat: 1}
    - {from: 2, to: 3, label: "50 km", beat: 2}
    - {from: 3, to: 4, label: "70 km", beat: 2}
  bands:
    - {from: 1, to: 4, eq: "王家庄到绿水 = x + 70", note: "5 h", beat: 4}
    - {from: 1, to: 2, eq: "王家庄到青山 = x − 50", note: "3 h", level: 1, beat: 4}
```
拍号集合 = {1,2,3,4} 连续 ✓。`lengths` 按真实比例画，**不要在 `label` 里写出答案数值**。

**反例**
```yaml
journey:
  points: [王家庄, 青山, 绿水]
  lengths: ["180", "50"]                    # 字符串 → 硬校验报错
  spans: [{from: 0, to: 2, tone: blue}]     # from 必须 1 起；tone 只认 unk/hot/ok
  times: ["10:00", "13:00"]                 # 长度 2 ≠ points 3
```

### 2.12 `embed`（外部教具「包间」，1.9.215）

重交互 3D / 仿真 / 互动演示做成一份**自包含 HTML**（零外链、断网可用、按容器自适应大小），放进「包间」：构建时把本地 HTML 内联进课件，仍是单文件、断网可用；播放时装进 `sandbox iframe`（`srcdoc`），支持「操作 / 批注」切换（1.9.220；1.9.259 修批注态点不到「操作」）。

```yaml
embed:
  src: "assets/3d/正方体展开.html"   # 相对 lesson.yaml；本地自包含单文件 ≤5MB
  caption: "拖一拖，看展开图怎么折成正方体"   # ≤40 字
  layout: bottom      # bottom / top / right / left（默认 bottom：题干下整行，给教具最大视窗）
  height: 0.6         # 占剩余内容区高度 0.25–1；0 / 不写 = 占满剩余空间
  alt: "3D 教具加载失败，请刷新"   # 读屏 / 加载失败兜底 ≤120 字
  step: 0             # 可选：显示步号（0/1 进页即显示，>1 到该步才出现）
  after_block: -2     # 可选（编辑器上下移动位置）：-2 自动 / -1 最前 / N 第 N 块之后
```

| 约定 | 说明 |
|---|---|
| 只收本地单文件 | `src` 必须是相对 `lesson.yaml` 存在的 `.html`（≤5MB，`DeckPlan.EmbedMaxBytes`）；外链素材要内联；不收外链 URL |
| 不要滥用 | 不放视频 / 普通图片（那是 figures / video）；不要写 `anim` / `duration`（动画在教具 HTML 内部）；`step` 只表示「第几拍出现」 |
| 主题与键盘 | 包间跟随播放器亮 / 暗主题（`data-theme` / `postMessage`），键盘翻页 / 方向键桥接已支持 |
| 批注切换 | 右上角「操作 / 批注」：操作态教具可点，批注态手写层覆盖；1.9.259 修复批注态 `emb-write` 的动画残留形成层叠上下文导致切换条被墨迹层挡住（模板 157 起，现 158） |
| 校验 | `Check` 报「缺包间 / 包间参数」：`embed.src` 相对 `lesson.yaml` 存在、是 ≤5MB 的 `.html`；`layout` 用 `bottom/top/right/left`；`height` 0–1 |
| 与 `figures` | 可与 `figures` 共存；顺序与编辑器里上下移动（`after_block`）配合 |

---

## 3. 版面与认知约束（灵犀可直接自检的数值阈值表）

### 3.1 硬上限（Nova 会截断 / 丢弃 / 报错）

| 项 | 硬上限 | 超限后果 | 出处 |
|---|---|---|---|
| 每页分钟 | 120 | 静默夹到 120（原为 40，已放宽；规格写 45 原样保留） | `DeckPlan.cs`（`YamlPage`）、`Normalize.cs` |
| Σ页分钟 vs `meta.minutes` | 差 ≤1 | 报「时长偏差」，**不自动改** | `Check.cs:56-57` |
| `title` | 40 字 | 截断 | `DeckPlan.cs:641` |
| `do` | 120 字 | 截断 | `:643` |
| `stem` | 600 字 | 截断 | `:665` |
| `reveals` | **不截断** | 条数多由版面预算提示拆页（原 12/20 硬截断已去掉） | `DeckPlan.cs`（`YamlReveals`）、`Normalize.cs` |
| `items` | **6 条** | 报「必须拆页」（不截断） | `Check.cs:515-518` |
| `compare` | **恰好 2** | 报错，第 3 张不显示 | `Check.cs:151-156` |
| `cardGrid` | **8 张** | 报错，第 9 张起不显示 | `Check.cs:398-401` |
| `steps` | **2–8 步** | 1 步 / >8 报错 | `Check.cs:522-529` |
| `steps` 横向 | **≤2 步** | 报错 | `Check.cs:530-533` |
| `table` 列 | **2–7** | 报错 | `Check.cs:445` |
| `table` 行（含表头） | **≤10** | 报错 | `Check.cs:446-447` |
| `table` 表头行 | **≤2** | 截断 + 报错 | `Blocks.cs:60`；`Check.cs:448` |
| `table` 数据行 | **≤8** | 渲染只画前 8 | `Blocks.cs:70` |
| `table` 单元格 | 60 字截断 / **24 字警告** | 折行 | `DeckPlan.cs:960`；`Check.cs:475` |
| `figures` | **4 张** | 取前 4 | `DeckPlan.cs:59` |
| `figures.width`（左右排） | **0.15–0.45** | 夹回 0.3 | `Check.cs:139` |
| `drag-sort` 筐 | **2–4** | 取前 4；<2 丢整件 | `Normalize.cs:201-213` |
| `drag-sort` 卡 | **2–12**，文字 ≤40 字 | 取前 12 / 截断 | `Normalize.cs:210`；`DeckPlan.cs:743` |
| `moveVisual.moves` | **4 条** | 取前 4 | `Normalize.cs:185` |
| `distribute.terms` | **2–4 项** | 报错 | `Check.cs:546` |
| `distribute` 动画页 | **整课 ≤1** | 报错 | `Check.cs:558-560` |
| `geo.shapes[].step` | **1–9** | 夹取 | `Normalize.cs:357` |
| `geo` 坐标 | **0–100** | 夹取 | `Normalize.cs:323-324, 341` |
| `journey.points` | **2–6** | 逐字段降级 / 兜底 | `journey.js:202` |
| 插件总拍数 | **≤8** | 报「拍数过多」 | `Check.cs:506-512` |
| 封面 | **1 页，必须第 1 页** | 报错 | `Check.cs:568-573` |
| 字号 scale（编辑器） | 0.6–2.0 | 夹取 | `Normalize.cs:80` 等 |

### 3.2 软阈值（版面预算 / 认知提示，只提示不报错）

**单页高度预算**（`BudgetWarnings`，`Warnings.cs:12-85`；**>800px 提示拆页**）

| 组件 | 估算高度 |
|---|---|
| 页头 + 底条固定 | 60 |
| `do` 任务条 | 31 |
| 题干 / 文本块 | `(字数/26 + 1) × 45` |
| geo / image / video / audio 块 | 260 |
| `figures`（top/bottom 整行） | 300 |
| `items` 每条 | `(字数/30 + 1) × 42 + 10` |
| `compare`（2 卡） | 较高卡 `60 + (body/26+1)×36 + Σrows(len/26+1)×30 + formula 56 + result 40`，+ footer 60 |
| `cardGrid` | 最高卡 `56 + (body/26+1)×34 + Σrows×28 + formula 51 + result 38` × 行数（≤3 卡 1 行，4–8 卡 2 行）+ 14 |
| `steps` 横向 | 356 |
| `steps` 纵向 | `(n+1)×fs×1.45 + n×fs×0.72 + 12`，fs = 42/37/34/31/28（n=2/3/4/5/≥6） |
| `distribute` | 92（有 note 113） |
| `moveVisual` | 360 |
| `errorPair` | 190 + question 34 + foot 60 |
| `table` | 行数×56 + 16 + caption 34 + note 30 |
| 插件（journey） | 220 |
| `drag-sort` widget | 279 |
| `reveals` 每条 | 50（>34 字 70） |

**认知提示**（`CognitiveWarnings`，`Warnings.cs:89-127`）

| 项 | 阈值 | 说明 |
|---|---|---|
| 单页组件数 | **≤4** | 组件 = 正文块数 + items(1) + compare(1) + cardGrid(1) + steps(1) + distribute(1) + table(1) + 插件(1) + widget(1) |
| 强调标记 `**…**` / `==…==` | **≤2 处** | 统计正文块 + reveals |
| 整句讲解 | 非 problem 块 **≥60 字且含「。」** 即提示 | **题干（problem）不算**；屏上只留式子 + 关键词，讲解靠嘴 |

**字号阶梯**（播放页 `#body` CSS 变量，设计稿 px）

| 变量 | 值 | 用于 |
|---|---|---|
| `--t2` | 36 | 题干 / 段落 / 要点 |
| `--t3` | 34 | 揭示 / items / 重点框 |
| `--t4` | 38 | 大公式 |
| `--t5` | 24 | 说明 / 依据 / 提示（**≥24 是底线**） |
| `--t6` | 22 | 徽章 / 学生做 / 揭示标签 |
| `--sp-1/2/3/4` | 8 / 16 / 24 / 40 | 间距 4 级标尺 |
| `--content-pad` | 16 | 左基线 |

> 灵犀**不需要写字号**（yaml 无字号字段）；字号由模板决定，老师可在编辑器 A−A＋ 调。灵犀要做的是**控制字数**，让默认字号放得下。

**拍数（老师按键次数）**

| 项 | 建议 |
|---|---|
| 单页总拍数 | **≤7**（`灵犀/规范/写教案SOP.md:215`） |
| 元素占拍 | table 1 / moveVisual 3 / distribute 1 / steps 2n(+1) / items 1 / compare 1 / cardGrid 1 或 n（each）/ footer 1 / errorPair 1 / 插件 max(beat) / geo max(step) / 每条 reveal 1 |
| 顺序 | 题干 → geo → table → moveVisual → distribute → steps → items → compare → cardGrid → footer → 揭示 → errorPair（`DeckExtras.cs` Order 5/10/20/30/40/50/55/60/90；`Warnings.cs:419-459`） |
| 封面 | **1 拍**（进页全显示，按一下直接翻页） | 

## 4. 灵犀侧自检清单（交付前逐条过）

### 4.1 责任矩阵：哪些 Nova 已覆盖，哪些必须灵犀自己保证

**Nova `Check` 已覆盖（会报告或自动修复，灵犀仍应自查以免被自动改）**：
定义页可见定义（自动补，`Check.cs:24`）、死页、展示页占比（`:46-48`）、时长偏差（**只报告不改**，`:56`）、
核心页缺失（自动标 3 页）、题面缺问句、标题重复、揭示绑错题（`on`）、缺图 / 插图参数（夹取）、
compare 2 张、cardGrid ≤8 / tone / mark、steps 链式衔接 / 步数 / 横向 ≤2、table 列跨度 / 行列数 / 高亮越界、
errorPair 两侧 / hl 匹配 / 差异只在 hl、moveVisual id 配对 / 等式守恒 / 变号、distribute 项数 / 动画冲突、
geo 图元类型 / 构造点引用 / 标注引用 / 动画参数、插件未登记 / 拍数 >8、items >6、封面 1 页第 1 页 / period / lesson_name。

**Nova 只提示、不算失败**：单页高度 >800px（`BudgetWarnings`）、组件 >4 / 强调 >2 / 整句讲解（`CognitiveWarnings`）。

**Nova 完全不查 → 灵犀必须自己保证（本文重点）**：

| 检查项 | 不查的后果 |
|---|---|
| **数学答案算得对不对** | 错答案原样投屏（§5.1 P17） |
| **题目数据自洽（整数解 / 符合实际）** | 人数算出 7.71 人 |
| **cycle 是否回跳** | 静默切成 11 个环节（§5.2） |
| **meta.slides 与实际页数一致** | Nova 不读这个键，灵犀 schema 会报 |
| **教案页号与 yaml 页号对齐** | 教研员找不到对应页（§5.1） |
| **拍号连续 1…N** | 只查 max ≤8；跳号 → 老师按键画面不动 |
| **arc 角度键名 `fromDeg`/`toDeg`** | 写 `from`/`to` 静默画退化弧 |
| **表格同列写法一致** | 同列两种字体 |
| **items 用全角｜** | 半角静默不分割徽章 |
| **YamlLite 子集语法（G1/G3/G4）** | PyYAML 通过 ≠ Nova 通过；整份退回模型生成 |
| **steps 的 formula/result 是整串 `\(…\)`** | 混合串被切在 `=` 处，两边残缺 LaTeX |
| **errorPair 有没有 hl** | 无 hl → 退化成普通对比卡 |

### 4.2 可机器校验的规则（伪代码 / Python 思路）

下面这份脚本思路覆盖**Nova 不查但会出事**的全部项。建议放进 `灵犀/工具/校验/contractcheck.py`，
与现有 `tablecheck.py` / `texcheck.py` 并列，**交付前必跑**。

```python
# contractcheck.py — 灵犀侧契约自检（只读，不改文件）
import yaml, re
TYPES = {"cover","demo","compare","cardgrid","predict","drag-sort",
         "define","practice","layered","summary","homework","generic"}
SHOW  = {"cover","demo","summary","homework","generic"}

def check(path):
    raw = open(path, encoding="utf-8").read()
    d = yaml.safe_load(raw); sl = d.get("slides") or d.get("pages") or []
    meta = d.get("meta") or {}; err = []
    E = lambda code, msg: err.append(f"[{code}] {msg}")

    # ── A. YamlLite 子集（Nova 解析器与 PyYAML 不同）──
    lines = raw.split("\n")
    first = next(l.strip() for l in lines if l.strip() and not l.strip().startswith("#"))
    if not re.match(r"^(meta|slides|pages|cycles|lesson|plan)\s*:", first):
        E("G1", "首行不是 meta/slides/… → Nova 退回模型生成（产生费用）")
    for i, l in enumerate(lines, 1):
        st = l.strip()
        if "\t" in l: E("G2", f"L{i} Tab 缩进")
        if re.match(r"^-\s+[|>][-+]?\s*$", st): E("G4", f"L{i} 列表项块标量 → 后续页会丢")
        m = re.match(r"^-\s+([^\"'\[{].*)$", st)      # 裸标量列表项含半角 ": " → 被当映射
        if m and re.search(r":\s", m.group(1)) and not re.match(r"^\w+\s*:", m.group(1)):
            E("G3", f"L{i} 裸标量含半角冒号 → 加引号")

    # ── B. 全局一致性（Nova 不查或只报告不改）──
    if meta.get("slides") not in (None, len(sl)):
        E("META", f"meta.slides={meta['slides']} 实际={len(sl)}")
    total = sum(float(s.get("minutes") or 0) for s in sl)
    if abs(total - float(meta.get("minutes", 45))) > 1:
        E("TIME", f"Σminutes={total:g} ≠ meta.minutes={meta.get('minutes')}")
    groups = []
    for s in sl:                                   # Nova 只比上一组 → 回跳会切出新环节
        c = s.get("cycle") or ""
        if not groups or groups[-1] != c: groups.append(c)
    if len(groups) != len(set(groups)): E("CYCLE", f"环节回跳 → 实际切成 {len(groups)} 段：{groups}")
    if len(groups) > 7: E("CYCLE", f"环节数 {len(groups)} >7")
    titles = {}
    for i, s in enumerate(sl, 1):
        titles.setdefault((s.get("title") or "").strip(), []).append(i)
        if (s.get("type") or "").lower() not in TYPES: E("TYPE", f"P{i} {s.get('type')}")
        if not (s.get("do") or "").strip(): E("DEAD", f"P{i} 无 do")
        if not (s.get("stem") or "").strip() and s.get("type") != "cover": E("STEM", f"P{i} 无 stem")
        if float(s.get("minutes") or 0) > 40: E("TIME", f"P{i} 单页 >40 会被夹")
    for t, ps in titles.items():
        if len(ps) > 1: E("DUP", f"标题重复 {t} → {ps}")
    show = sum(1 for s in sl if (s.get("type") or "") in SHOW)
    if len(sl) >= 10 and show * 2 > len(sl): E("SHOW", f"展示页 {show}/{len(sl)} >50%")

    # ── C. 逐页元素契约 ──
    for i, s in enumerate(sl, 1):
        P = f"P{i:02d}"
        rev = s.get("reveals") or []
        if len(rev) > 12: E("REV", f"{P} {len(rev)} 条 >12 会被截断")
        if len(rev) > 6 and s.get("type") != "homework": E("REV", f"{P} {len(rev)} 条 >6 建议合并")
        if s.get("type") == "drag-sort" and len(rev) > 5: E("REV", f"{P} 拖拽页揭示 >5 必溢出")

        items = s.get("items") or []
        if s.get("type") != "drag-sort":
            if len(items) > 6: E("ITEMS", f"{P} {len(items)} 条 >6 必须拆页")
            for it in items:
                if isinstance(it, str) and "|" in it and "｜" not in it:
                    E("ITEMS", f"{P} 半角竖线不分割徽章：{it[:30]}")
            if len(items) == 1: E("ITEMS", f"{P} 单条请用 stem，不要用 items")
        # steps / compare / cardGrid / table 行列跨度 / errorPair hl 匹配 / geo 引用 /
        # journey from-to-tone-level：Nova Check 已覆盖（§4.1），这里只补 Nova 不查的：
        for x in (s.get("steps") or []):                      # 混合串 Nova 不查
            for key in ("formula", "result"):
                v = (x.get(key) or "").strip()
                if v and not re.fullmatch(r"\\\(.*\\\)", v, re.S):
                    E("STEPS-MIX", f"{P} {key} 不是整串 \\(…\\)：{v[:30]}")

        tb = s.get("table")
        if tb:   # 同列写法一致性（Nova 不查）：混用 \(…\) 与纯文本 → 字体不一致
            def cells(r):
                return (r.replace("|", "｜").split("｜") if isinstance(r, str)
                        else [(c.get("t", "") if isinstance(c, dict) else c) for c in r])
            rows = [cells(r) for r in (tb.get("rows") or [])]
            for ci in range(max((len(r) for r in rows), default=0)):
                if len({"tex" if "\\(" in str(r[ci]) else "txt" for r in rows if ci < len(r)}) > 1:
                    E("TBL-MIX", f"{P} 第{ci+1}列混用公式与纯文本")

        ep = s.get("errorPair")
        if ep and not ((ep.get("right") or {}).get("hl") or (ep.get("wrong") or {}).get("hl")):
            E("EP-NOHL", f"{P} errorPair 没有 hl → 学生看不出错在哪一处")

        for sh in ((s.get("geo") or {}).get("shapes") or []):
            if sh.get("type") == "arc" and ("from" in sh or "to" in sh):
                E("GEO-ARC", f"{P} arc 角度键必须写 fromDeg/toDeg（from/to 被忽略 → 退化弧）")

        j = s.get("journey") or s.get("segment")
        if j:
            n = len(j.get("points") or [])
            L = j.get("lengths")
            if L is not None and (len(L) != n-1 or
                                  any(not isinstance(v, (int, float)) or v <= 0 for v in L)):
                E("JV", f"{P} lengths 必须 n-1 个正数（不要加引号）")
            if j.get("times") is not None and len(j["times"]) != n:
                E("JV", f"{P} times 长度 ≠ points")
            beats = {x["beat"] for k in ("spans", "bands") for x in (j.get(k) or []) if x.get("beat")}
            if j.get("timesBeat"): beats.add(j["timesBeat"])
            if beats and sorted(beats) != list(range(1, max(beats)+1)):
                E("JV-GAP", f"{P} 拍号不连续 {sorted(beats)} → 老师按键画面不动")

        if re.search(r"(?<!\\)\$[^$]+\$", yaml.dump(s, allow_unicode=True)):
            E("TEX", f"{P} 用了 $…$，Nova 只认 \\(…\\)")

    # ── D. 答案验算（Nova 完全不查，最重要）──
    # 用 sympy 把 stem/items 里的 \(…\) 转成方程求solve，与 reveal 声称的「解得 x=…」比对：
    #   eq = sympify(re.sub(r"\\frac\{(.*?)\}\{(.*?)\}", r"((\1)/(\2))", tex))
    #   claimed = re.search(r"解得\s*\\?\(?\s*x\s*=\s*([-\d./]+)", reveal)
    #   solve(eq) != claimed → E("ANSWER", …)
    # 最低要求：① 把声称解代回原方程，左右两边数值相等；
    #           ② 人数/件数/天数类答案必须是正整数（§5.1 P17 就是这条没做）。
    return err
```

### 4.3 交付前 checklist（人过一遍，10 条）

1. [ ] `yaml.safe_load` 通过；**首行是 `meta:`**；无 Tab；无 `- |`；所有标量加引号。
2. [ ] `Σ minutes == meta.minutes`（±1）；`meta.slides == 实际页数`。
3. [ ] `cycle` 单调分段，4–6 个环节，**无回跳**；每环节 3–6 页。
4. [ ] 每页有 `title`（唯一）/ `type`（白名单）/ `do`（学生祈使句 ≤30 字）/ `stem`（完整问句）。
5. [ ] **每道例题的每个小问都有答案，且答案验算通过**（代回原方程 / 整数解检查）。
6. [ ] `reveals` 是规范解答：解：开头、一行一步、末条结论；≤5 条（拖拽页 ≤5）；至少一条错例。
7. [ ] `items` 用**全角｜**、≤6 条；单题不用 items；拖拽卡 ≤40 字、bin 自己判对。
8. [ ] 元素选型按结构关系（对立→compare 2 张；等重→cardGrid；变形链→steps；解题流程→reveals）。
9. [ ] `geo` 的 arc 用 `fromDeg/toDeg`；`journey` 拍号连续 1…N、`lengths` 不加引号。
10. [ ] **教案页号与 yaml 页号逐页对齐**；教案时间分配表合计 = `meta.minutes`；
      跑 `contractcheck.py` + `tablecheck.py` + `texcheck.py` + Nova 回归装配（§4.4）。

### 4.4 用 Nova 做最终验收（不改 Nova 代码）

```bash
# 装配 + 校验 + 版面预算，一次看全（退出码 = 失败条数）；--dump 会写出 plan.html
dotnet run --project G:/Nova/tests/Nova.DeckRegression -- --dump <输出目录> --plan "<lesson.yaml>"
```
输出打印 `Check` 的 issues、`BudgetWarnings`（约 Npx）、`CognitiveWarnings`；
用浏览器打开 `plan.html` 逐页翻，看左下角溢出角标。**这是灵犀唯一能拿到 Nova 真实判定的入口，交付前必跑。**

## 5. 真实样本诊断（3 份，逐页）

### 5.1 `灵犀/总第07课时 5.3 配套与工程问题 lesson.yaml`（19 页）

| 页 | 行号 | 偏离 | 课堂后果 |
|---|---|---|---|
| 全局 | `:10` vs 各页 minutes | **Σminutes = 76，meta.minutes = 45**（差 +31） | `Check` 报「时长偏差」但不改；老师按 45 分钟备课，实际要 76 分钟 → **后半节课上不完** |
| 全局 | `:99,124,146,158,172,195,207,219,234,246` | **「探究新知」独占 P03–P12 共 10 页 49 分钟**；没有「例题精讲」环节 | 环节条只有 4 段，其中一段占全课 2/3；老师看不出「现在在讲例题还是在做练习」 |
| P02 | `:95` 附近 | `items` 只有 1 条式子、无徽章 | 渲染成「1. 式子」，多余序号；单题应写进 `stem` |
| P03 | `:97-122` | table(5 行) + items(2 条) + reveals(3 条) + stem → **估算 830px > 800** | `BudgetWarnings` 提示拆页；投影时下半页可能看不到 |
| P03 | `:103-110` | 表格第 3 列**第 1 行纯文本、第 2–4 行 LaTeX** | 同列两种字体，学生看不出是同一通式的四个实例 |
| P07 | `:183` | `minutes: 8` 单页 | 一页讲 8 分钟 = 6 条揭示 + 表格，节奏偏慢；建议拆成「读题填表」+「设列解答」两页各 4 分钟 |
| P12 | `:244-256` | `reveals` **8 条**（审/设/列/解/验/答/教材原文/关键） | 超过推荐 5 条；8 条 × 50–70px ≈ 480px，加题干逼近预算 |
| **P17** | **`:332`** | **B 组答案算错**：`18(18-x)=2×12x` 的解是 `x=54/7≈7.71`，reveal 写 `x=10.8` | **投在一体机上的答案是错的**；且 reveal 自己承认「不是整数，说明数据要重设」——把命题失误当教学内容 |
| **P17** | **`:334`** | **D 组答案算错**：`3(40-x)=2×5x` 的解是 `x=120/13≈9.23`，reveal 写 `x=12`（验算：A=60、B=84，需 B=2A=120，不成立） | 同上；学生按 x=12 验算会发现不配套，**老师当场被问住** |
| P17 | `:325` | `stem` 只有 12 字「按自己的水平选一组完成。」 | 学生翻到这页不知道做什么，要往下读 items |
| P17 | `:327,329` | B/D 组是**自编题**（教材 P135 没有），且数据设出非整数解 | 违反 `guards`「禁止增加 stem 以外的题目」「编造比缺失更严重」（`灵犀/规范/方法论/…:262-273`） |
| 教案 | `灵犀/总第07课时 … 教案.md:45,75,98` | **详案标题页号错位**：`### P04 详案 · 例 1 读题` 但 yaml P04 是「预备②工作量」；`### P07 详案 · 例 2 读题` 但 yaml P07 是「例1表格」 | 教研员按教案找不到对应页；详案比页表**落后 2 页**（改过页序没同步详案） |
| 教案 | `…教案.md:133-147` | **时间分配表合计 52**，页号范围也错位（表里 P16–P17 = 小结作业，yaml 是 P18–P19） | **三个互相矛盾的时长：教案 52 / meta 45 / yaml 76** |
| 教案 | `…教案.md:41` | P17 易错栏写「数据设出非整数」 | 灵犀**知道**数据有问题仍然交付 → 自检清单缺「答案验算」这一条 |

**修复顺序**：① 验算并替换 P17 的 B/D 组（改教材原题或整数解数据）；② Σminutes 压回 45（砍 P03/P04 预备页各 2 分钟、P07 拆页、P12 合并揭示）；③ P07/P10 归到「例题精讲」；④ 同步教案详案页号与时间表。

### 5.2 `灵犀/第六章第6课时 6.3.2 角的比较与运算 lesson.yaml`（18 页）

| 页 | 行号 | 偏离 | 课堂后果 |
|---|---|---|---|
| 全局 | `:10` vs 各页 | **Σminutes = 55，meta = 45**（+10） | 同上，上不完 |
| 全局 | cycle 行 `61,71,81,106,131,156,182,206,218,231,244,256,272,294,309,338,358,369` | **环节回跳 → Nova 切成 11 个环节组**（探究新知 ×4、当堂练习 ×3、例题精讲 ×2） | 左侧环节条 11 段、多数只有 1–2 页；「环节」失去教学意义，老师翻课时定位困难 |
| 全局 | type 序列 | **demo 8 页**（P02,03,04,06,07,10,11,13）+ cover + summary = **10/18 展示页** | `Check.cs:46-48` 触发「展示页偏多：10/18（动作页应 ≥50%）」——**这是 Nova 会报的硬问题** |
| P03/P04 | `:81,106` | 「清障 1/2」标 `demo` | 清障页应让学生先说（`predict`）再揭示，标 demo 变成老师讲 |
| P05 | `:131` | 「练一练」夹在两段探究新知中间，cycle 写「当堂练习」 | 制造环节回跳；应归入探究新知（做一做）或把整段练习后移 |
| P08 | `:206` | 「角平分线：定义与几何语言」标 `define` 但 cycle 是「探究新知」，且**前面 P04 已经讲过角平分线** | 定义出现两次，第二次才给正式定义 → 顺序倒置 |
| **P16** | **`:338-356`** | `errorPair` **没有 `hl`**，且两侧 body 结构完全不同（`179°60′－53°17′` vs `180°－53°＝127°`） | 学生看到两个不同式子，**看不出「只差借位那一处」**；易错卡退化成普通对比卡 |
| P18 | `:369` | `type: layered` 但标题「分层作业」、cycle「小结作业」 | 应为 `homework`；`layered` 的默认「学生做」是「先做必做再挑战选做」，与作业页不符 |
| 全局 | — | **没有 `homework` 页** | 作业要求混在 layered 里，`Check` 的展示页统计也受影响 |

**修法**：① 环节重排成 5 段单调（情境导入 P01–02 / 探究新知 P03–06 / 例题精讲 P07–11 / 当堂练习 P12–16 / 小结作业 P17–18）；② P03/P04/P06/P13 从 `demo` 改 `predict` → 展示页降到 6/18；③ P16 的 errorPair 补 `hl` 并让两侧只差高亮处（做不到就改 `compare` + `footer`）；④ Σminutes 压回 45；⑤ P18 改 `homework`。

### 5.3 `灵犀/总第13课时 第五章 竞赛升华 lesson.yaml`（19 页）

| 页 | 行号 | 偏离 | 课堂后果 |
|---|---|---|---|
| 全局 | `:11` | **`meta.slides: 18`，实际 19 页** | Nova 不读这个键 → 不报错；灵犀自己的 schema 校验会报（`灵犀/规范/方法论/…:379` 坑 10 就是这个） |
| 全局 | `:10` vs 各页 | **Σminutes = 55，meta = 45**（+10） | 同上 |
| 全局 | `:7` | `lesson_type: 拓展课` | Nova 不读；且「拓展课」不在 `LessonTypeCatalog` 的 7 种课型里（`LessonTypeCatalog.cs:103-104`），下游教案生成对不上课型动作序列 |
| 全局 | cycle | **「探究新知」独占 P03–P13 共 11 页 36 分钟** | 环节条 4 段，一段占 2/3 |
| P12 | `:223` | `reveals` **7 条** | 超推荐；不定方程的整数解讨论应拆成「列举」+「整除判据」两页 |
| P16 | `:288` | `reveals` **7 条**，且 `type: summary`、cycle「当堂练习」 | 「七关总结」与 P18「课堂小结」**两个 summary 页**，内容重复 |
| P14 | `:260` | 全课**只有 1 页 `practice`** | 竞赛课以 predict/demo 为主可以理解，但「学生动手算」的页太少；建议把 P05/P07/P09 的「先做」部分独立成 practice |
| P17 | — | `items` 4 条 + `reveals` 4 条，`type: layered` | 合规 ✓（可作为正例参考） |

**修法**：① `meta.slides` 改 19；② Σminutes 压回 45（P14 压轴 6→4，P12 拆页后各 2）；③ 合并 P16/P18 两个小结；④ P03–P13 按关卡分成 2–3 个环节，**环节名统一且必须单调**。

## 6. 教案本身的质量规则（让下游 yaml 自然合规）

### 6.1 教案与 yaml 的分工（灵犀已有结论，保留）

`灵犀/规范/方法论/灵犀教案生产经验（活文档）.md:18-24`：教案给人看（页级动作表 / 追问 / 易错 / 为什么这样排），
yaml 给机器看（题干 / 答案 / 页型 / 时长）。**本文补充硬规则：教案页号必须与 yaml 页序逐页一致**（§5.1 的错位就是反例）。
建议教案页表由 yaml 生成（`title`/`type`/`cycle`/`minutes` 四列），人只补「追问 / 易错 / 为什么」三列。

### 6.2 课型 → 动作序列 → 页型（Nova 的 `LessonTypeCatalog`）

Nova 的教案提示词按**课型 = 一组教学动作**组织（`LessonTypeCatalog.cs:32-101`）。灵犀写教案时**先声明课型，再按动作顺序排页**，下游 yaml 的页型序列就自然合规。

| 课型 | 动作序列（不能缺，相邻可合并） | 建议页型映射 | 必须有 |
|---|---|---|---|
| **概念形成课** | 情境冲突 → 归纳共性 → 定义与符号 → **反例辨析** → 例题 → 变式 → 小结 | predict → predict → **define** → **errorPair/compare** → practice → practice → summary | `反例`、`定义` |
| **法则 / 公式课** | 算例对比 → 猜规则 → 验证 → 法则表述 → 例题 → 变式 → **错例纠正** → 小结 | compare → predict → practice → **define** → practice → practice → **errorPair** → summary | `错例\|纠错`、`法则\|公式` |
| **定理证明课** | 情境猜想 → 操作/测量探究 → **条件与结论分离** → 证明 → 应用 → 小结 | predict → demo(geo) → **define** → demo(steps) → practice → summary | `证明`、`条件`、`结论` |
| **图形与变换课** | 观察 → 动手操作 → **尺规作图** → 说理 → 练习 → 小结 | demo(geo) → predict → **demo(geo + arc 短弧)** → define → practice → summary | `作图\|尺规\|动手`、`理由\|说理\|依据` |
| **统计与概率课** | 问题 → 收集数据 → **整理成图表** → 分析 → 决策/估计 → 小结 | predict → practice → **table** → predict → practice → summary | `数据`、`统计图\|图表\|表格` |
| **建模应用课** | 情境 → **审设列** → 解 → **验** → **答** → 变式 → 小结 | predict → predict → demo(steps) → practice → practice → practice → summary | `检验\|验算\|验证`、`答` |
| **章起始 / 结构课** | 章前图 → 知识框架 → 前后联系 → 学习路径 → 小结 | demo → **table/cardGrid** → demo → demo → summary | `框架\|思维导图\|知识结构`、`联系\|位置`；允许 1–2 页无例题 |

出处：`LessonTypeCatalog.cs:35-99`（`Actions`/`MustHave`/`Rule`/`CycleRule`）。**验收**：`Validate` 把整课文本摊平，逐项查 `MustHave` 同义词（`:124-136`）→ **灵犀自查：教案与 yaml 文本里必须真的出现这些词**（「反例」「检验」「答」…），不能只靠页型暗示。

**非新授课**（`TeachingDocWindow.xaml.cs:786-795`，`MethodRule`）：

| 课型 | 结构 | 注意 |
|---|---|---|
| 习题课 | 典型题精讲 → 同类变式 → 易错纠正 → 当堂检测 | **不重讲概念**；每题写解题策略 + 易错点；最后归纳方法 |
| 复习课 | 知识框架（表格/结构图）→ 基础回顾 → 典型综合 → 易错辨析 → 当堂检测 | 综合题要同时用 ≥2 个知识点 |
| 试卷讲评 | 考试数据与错误分布 → 错因归类 → 典型题重讲 → 同类变式 → 订正与补偿 | **不逐题流水账**；没有真实试卷时**不要编造平均分/人数**，改用「常见错误类型」 |

> §5.3 的「竞赛升华」标 `lesson_type: 拓展课` 不在以上任何一类 → 建议归「习题课」或「复习课」，
> 并按对应结构排页（当前 19 页里只有 1 页 practice，与习题课结构不符）。

### 6.3 难度档位（`DifficultyRule`，`TeachingDocWindow.xaml.cs:769-781`）

| 档位 | 要求 |
|---|---|
| 中考中档 | 「挑战提升」达本地区中考中档，**不超纲** |
| **中考压轴（默认）** | 综合 ≥2 个知识点、≥2 步转化；可动点/分类讨论/多解；**只用本课与已学知识** |
| 竞赛初赛（可超纲） | ≥1 道需构造/分类讨论/逆向思考；可适度超纲，**但不引入本课完全没有铺垫的知识** |

→ 灵犀写「挑战提升 / D 组」时**先声明档位**，再按档位命题。
§5.1 的 P17 D 组既不是教材题、又算错，属于「命题不受档位约束」的典型。

### 6.4 教案写作的 8 条硬规则（综合灵犀 SOP + Nova 契约）

1. **先清障再上新课**（`灵犀/规范/写教案SOP.md:45-70`）：识别障碍 → 预备清障 1–2 页 → 练一练 → 上新课。
   **清障超过 2 页 = 该拆课时**；同一个例子串到底、不换数、配一句口诀。
   清障页用 `table` + `predict`，**不要标 demo**（§5.2 的 P03/P04 就是标错了）。
2. **教材原文一字不差**（`灵犀/规范/方法论/…:245-257`）：定义、性质、例题题干照抄。
   Nova 会把「等号两边都是整式」自动改成教材原话（`Check.cs:40`），把「所以」渲染成「∴」（`mathWords`）——**写「故」不写「所以」**。
3. **一道题拆多页，每页都给题面**（SOP §1.5）：短题抄全题干 + 指令；长题给条件摘要 + 指令。自检：扫所有「例」开头的页，`stem` <20 字的就是漏了题面。
4. **页型 = 教学动作**（SOP §3）：先问「这页学生做什么」再定 type。**动作页 ≥50%（Nova 硬线）/ ≥80%（灵犀目标）**；只是「看」的页换页型。
5. **元素选型看结构关系**（SOP §3）：对立→compare；等重→cardGrid；变形链→steps；**解题流程→reveals**；空间关系→journey；表格数据→table；易错→errorPair；移项→moveVisual。
6. **高度先算**（SOP §4 + 本文 §3.2）：`60 + 31(do) + Σ组件 + Σ揭示 ≤ 800`。放不下按优先级：删老师能口头讲的文本 → 式子横排 → 合并同类 reveals → **拆页（最后手段）**。
7. **拍序当教学设计**（SOP §5）：每拍 = 老师一个动作，**≤7 拍**；省略 beat = 静态（故意的，但容易忘）。
8. **忍住不编**（`灵犀/规范/方法论/…:526-534`）：可以补充「呈现方式」，不能补充「教学内容」。
   **本文加强一条：补充的题必须自己验算**（§5.1 的 P17 是反面教材）。
   教案里写「数据设出非整数」当作易错点 = 把命题失误转嫁给学生，**禁止**。

### 6.5 教案必备成分（SOP §7 + 本文补充）

| 成分 | 必须有 | 与 yaml 的关系 |
|---|---|---|
| 页表（页号 / 教材页 / 呈现方式 / 问题 / 易错） | ✅ | **页号必须与 yaml 页序一致**；建议由 yaml 生成前四列 |
| 每页「为什么这样排」 | ✅ | 不上屏，只留教案 |
| 关键追问（学生卡住时问什么） | ✅ | 上屏的追问走 `errorPair.question` 或 `reveals` 末条 |
| 易错预判 | ✅ | 对应 `errorPair` / `reveals` 错例条 |
| **时间分配表** | ✅ | **合计必须 = `meta.minutes` = Σ页分钟**（三个数一致） |
| 板书设计 | ✅（教案里） | **yaml 无字段**，不要塞 |
| **课型声明 + 难度档位** | ✅（本文新增） | 决定动作序列与 D 组命题约束（§6.2/6.3） |
| **答案验算记录** | ✅（本文新增） | 每道自编题附「代回验算」一行；Nova 不查，灵犀必须查 |

## 附录 A：最小合规骨架（直接抄，5 页示例）

```yaml
meta:
  title: "总第 NN 课时 · X.X.X 课题"
  grade: "七年级"
  subject: "数学"
  textbook: "人教版（2024）七年级数学上册"
  chapter: "第 X 章 ×××"
  minutes: 45
  brand: "Nova 课件"
  edition: "人教版 2024"
  lesson_no: "X.X.X"
  lesson_name: "课题"
  period: "第 NN 课时"
slides:
  - title: "课题"
    type: cover
    cycle: "情境导入"
    stem: "X.X.X 课题"
    do: "看课题，说出今天要解决什么问题"
    minutes: 1
    reveals: ["本课三条目标：①… ②… ③…"]
  - title: "例1：×××"
    type: practice
    cycle: "例题精讲"
    stem: "（教材原文题干，含完整问句）"
    do: "先独立完成，再对照答案"
    minutes: 4
    core: true
    reveals:
      - "解：…（第一步）"
      - "…（第二步）"
      - "答：…"
      - "错例：…。提醒：…"
  - title: "分层提高：B / C / D 组"
    type: layered
    cycle: "当堂练习"
    stem: "下面三组题按水平选一组完成，只列方程并求解："
    do: "选一组做，做完同桌互查"
    minutes: 4
    items: ["B1｜…（≤37 汉字）", "C2｜…", "D3｜…"]
    reveals: ["B1：解：… 答：…", "C2：解：… 答：…", "D3：解：… 答：…"]
  - title: "五句话小结"
    type: summary
    cycle: "小结作业"
    stem: "合上内容，说出本节课的五句话。"
    do: "先自己说，再对照"
    minutes: 3
    reveals: ["① …（每条 ≤40 字）", "② …"]
  - title: "分层作业与预告"
    type: homework
    cycle: "小结作业"
    stem: "完成教材 P××× 练习 1—2，选做 B 组，挑战 D 组，预习 X.X。"
    do: "记下作业要求，标出不会的先问"
    minutes: 1
    items: ["必做1｜P××× 练习1", "必做2｜P××× 练习2", "选做｜B 组", "挑战｜D 组", "预习｜X.X"]
```

> 中间页按 §1.1 对照表补：探究（predict）/ 定义（define + boxCaption）/ 易错（errorPair）/
> 变形链（steps）/ 表格（table）/ 几何（geo）/ 行程（journey）。
> **Σminutes 必须 = 45**；cycle 五段单调不回跳。

## 附录 B：本文引用的源码位置速查

| 主题 | 文件:行 |
|---|---|
| 页型白名单 / 别名 | `DeckPlan.cs:18-22`；`DeckPlan.Warnings.cs:906-918` |
| YAML 子集解析器 / 首行判定 | `DeckPlan.cs:1215-1488` / `:400-409` |
| 逐页字段与上限 / reveals 12 条截断 | `DeckPlan.cs:576-669` / `:676-707` |
| items 与拖拽卡分流 / 卡片 40 字 | `DeckPlan.cs:582-595, 713-764` |
| compare / cardGrid / 插件数据 | `DeckPlan.cs:771-821` / `:827-889` |
| table | `DeckPlan.cs:895-1009`；`WholeLessonHtml.Blocks.cs:49-103` |
| distribute / errorPair / moveVisual / steps | `DeckPlan.cs:1025-1184` |
| figures / geo | `DeckPlan.cs:36-151` |
| 装配主入口 / meta / cycle 分组 | `DeckPlan.Warnings.cs:797-904` |
| trustPlan 落地 / stem 按页型落块 | `DeckPlan.Build.cs:17-164` / `:170-248` |
| 硬校验 Check | `DeckPlan.Check.cs:17-583` |
| 版面预算 / 认知提示 / 步号编排 | `DeckPlan.Warnings.cs:12-137` / `:322-486` |
| 元素注册表（顺序 / 占拍）/ FlowBeats | `DeckExtras.cs:156-497` / `:447-462` |
| Normalize 夹取 / 数据模型 | `WholeLessonHtml.Normalize.cs:16-430`；`WholeLessonModels.cs:18-924` |
| journey 插件契约 | `renderers/journey.js:50-51, 190-320, 460-500`；`renderers/_manifest.json` |
| 课型动作序列 / 难度规则 | `LessonTypeCatalog.cs:32-136`；`TeachingDocWindow.xaml.cs:764-809` |
| 金标准样例 | `tests/Nova.DeckRegression/golden/*.yaml` |
| 灵犀 SOP / 方法论 / 排版 | `灵犀/规范/写教案SOP.md`；`灵犀/规范/方法论/灵犀教案生产经验（活文档）.md`；`灵犀/规范/排版/Nova排版规范v3.md` |
| 灵犀 geo schema（arc 键名有误） | `灵犀/规范/管线/schema.geo.json` |

## 7. P1：内置模型写规格（1.9.206，不依赖灵犀的路）

- 整堂课件窗口新增「模型写规格」：内置模型按契约包（guide+schema+示例）直接写 lesson.yaml →
  双闸校验（schema 结构 + Check 语义）→ 报错喂回修复（≤3 轮）→ 通过后 **0 调用装配**保存；
  校验不过绝不装配、绝不保存，报错进步骤日志。
- 提示词单源化：页级规划的页型白名单、正文提示词的硬规则块（orbit/fixed/变换/expr 白名单/拍序/题面三要素）
  都从规范包同一张表派生（`ContractPack.PromptRules / PageTypeWhitelist`），改注册表即改所有提示词。
- 装配路径未知键告警：导入/模型写的 yaml 若有未知键/类型/enum 问题，步骤日志写「规范结构提示（不阻断）」，
  不再静默丢字段；语义问题仍由 Check 报。
- 灵犀定位变化：从必需上游变成可选同级作者——两边消费同一份 contract/，谁写都过同一道双闸。

### 7.1 P2：修订闭环（1.9.207，模型改到老师满意）

- 整堂课件窗口「修订（模型改到满意）」栏：意见输入 → 「按意见修改」→ 双闸校验（不过自动修复 ≤2 轮）→
  **页级 diff 摘要**（+新增/−删除/改：题干/揭示/分钟/页型/交互/几何/条目）→ 「接受本轮」才装配保存；
  「回退上一接受版」可退到任意已接受版；会话存 `DataRoot/revisions/<课题>.json`（原子写、留 30 轮），重启可续。
- 「自动打磨到全绿」：把 Check + 认知提示 + 版面预算喂回模型逐轮修（≤4 轮），每轮自动接受并装配；
  本地模型 token 自由时适用；仍有提示就停下交还老师。
- 地基：`DeckYaml.Write(WholeLesson)` 把**任何来源**的课件（导入规格/pipeline/模型写规格）转回 lesson.yaml，
  修订不再局限于导入的规格；发射器只写作者面字段（gen 像/步号不写），往返不变性进回归。
- 助教定位落地：模型只提议、接受权在老师；每轮 grounding＝契约硬规则+当前 yaml+意见+上轮报错。
  将来模型更强时可直接生成 HTML 助教页（文本/图像/声音），本闭环的确认机制照旧适用。

### 7.2 已有课件接入修订（1.9.208）

- 修订栏「修订选中课件」：整堂页面列表里选一份已有课件 → 一键载入为 grounding（sidecar 优先、否则嵌入 HTML 还原 → DeckYaml.Write）。
- 修订栏「载入文件…」：任选 .html 载入。
- 课件库右键「模型修订…」：带原文件开整堂窗口并自动展开修订栏；接受后覆盖原文件（接受按钮即确认）。
- 修订栏内置模型快选（端点下拉 + 模型名输入，与主表单双向同步），改模型不用滚回表单。

## 8. 课件编辑器更新（1.9.233–1.9.260）与对已生成课件的影响

> 这一节记录「按规格装配 / 模型写规格」之后，**老师在课件编辑器里能继续做什么**，以及这些改动保存在哪里、会不会动到已生成的课件。
> 结论先行：**编辑器改动只写课件 sidecar，不改变 `lesson.yaml` 契约**；重新导入 / 重新生成 / 走 YAML 修订会以新内容重建课件，老师的后编辑不会自动带入。

### 8.1 老师侧后编辑能力（1.9.233 起）

| 能力 | 版本 | 数据落点（sidecar `lesson`） | 说明 |
|---|---|---|---|
| 任意元素上下调序（工具条 ↑↓ / 左上角 ⠿ 拖动柄，带落点线） | 1.9.233 / 1.9.235 | `slides[].layout`（元素键列表 `b:0` / `f:0` / `embed` / `r:0` / `x:table`…） | 正文块 / 插图 / 揭示卡 / 表格 / 流程条 / 卡片 / 易错卡 / 外部教具 / 插件都能换序；步号保持 |
| 框选 / 跨类型多选 + 整组调序 / 复制 / 就地复制 / 删除 | 1.9.236 | 同上 + 剪贴板 | Ctrl/Shift 点选、Ctrl+A 全选；整组拖动 ⠿ |
| 分栏容器（2–4 栏卡片，每栏标题 / 富文本正文 / 配图 / 配色） | 1.9.237（1.9.238 修删最后一块） | `blocks[].type = "cols"` + `blocks[].columns[]`（`title/text/tone/img/caption`） | 就是正文块，可拖序、多选、设步号、跨页复制；图片 data URI 内嵌仍是单文件 |
| 自由图形（矩形 / 圆角矩形 / 椭圆 / 直线 / 箭头 / 文本框） | 1.9.239–1.9.243 | `slides[].free[]`（`kind/x/y/w/h/rot/fill/stroke/strokeW/text/color/scale/step`） | 页面百分比定位，叠在正文之上，不影响流式正文；支持拖动 / 缩放 / 旋转 / 步号 / 层序 / 多选对齐分布（1.9.241）/ 框选（1.9.242）/ 组合 `group`、锁定 `locked`（1.9.246） |
| 自由图片（插入本地图片，data URI 单文件）+ 裁剪 | 1.9.244 / 1.9.245 | `free[]` 增加 `kind: "image"`、`img`、`fit`（cover/contain）、`cropX/cropY/cropW/cropH` | 可换图、旋转、步号、层序；裁剪按原图百分比记录，框体按裁剪后宽高比自动调整不拉伸 |
| 教学环节修改（名称 / 分钟 / 顺序 / 新增 / 删除 / 页面跨环节移动） | 1.9.246 | `cycles[]`（`label/minutes/slides` 顺序） | 删除环节时页自动并入相邻环节不丢页；可撤销重做 |
| 正文卡片「自由画布」（任意元素拖动 / 缩放 / 旋转 / 锁定，可一键恢复流式） | 1.9.247 / 1.9.248 修重叠 / 1.9.264 补全 | `slides[].layoutMode = "canvas"` + `slides[].canvasPos{}`（元素键 → 百分比矩形 `{x,y,w,h,rot,z,locked}`；并排图组键 `b:0+f:0`） | 默认仍 `flow`（空）。1.9.264 起：正文块 / 插图 / 揭示卡 / 整件元素 / 任务条都能直接拖动、8 向缩放、手柄旋转（Shift 15° 吸附）、层级、锁定；支持 Ctrl/Shift 点选与框选多选、整组拖动、对齐 / 等距 / 等宽等高 / 整组锁定 / 就地复制 / 批量删除、方向键微调；右下角属性面板可精确输入 X / Y / 宽 / 高 / 旋转 / 层级；顶栏「整课自由画布」一键全课转换 / 全课恢复。插入 / 删除 / 复制 / 粘贴元素时画布坐标下标自动平移不串位；yaml 重新装配时按「同类型 + 内容 + 顺序」把老师版式对齐到新元素下标（含旋转 / 层级 / 锁定） |
| 步骤 / 隐藏相关修复 | 1.9.240 / 1.9.230–1.9.232 | 步号编译 / Normalize | 只有自由图形的页不再被判空页、步号保存后不丢；插图 / 包间可设步号并上下移动 |
| 封面页「封面自由排版」：品牌 / 版本 / 章节 / 节号 / 课题 / 课时 / 单位 / 水印 / 分割线可拖动定位 | 1.9.263（模板 158） | `slides[].layoutMode = "canvas"` + `canvasPos` 的 `cv:<字段>` / `cv:rule` | 点顶栏「封面自由排版」测量并进入，可直接拖动封面各行；「恢复封面排版」回模板（位置保留）；自由图形 / 图片仍可叠加；yaml 仍只写 `meta` 封面字段 |
| 旧式封面自由排版（无六要素 meta 的老课件封面：页标题 / 教材定位 / 目标条 / 目标卡） | 1.9.264（模板 160 / 1.9.265 模板 161） | `slides[].layoutMode = "canvas"` + `canvasPos` 的 `cv:title` / `cv:meta` / `cv:goals`（以及 `task` / 正文块键） | 旧式封面同样可点「封面自由排版」进入：标题可拖动 / 缩放 / 旋转、双击改字，目标卡双击改字；「恢复封面排版」回到原 `is-cover` 排版（位置保留） |

> 更早的编辑器能力（1.9.150–1.9.208，已写入上文各节）：注册表驱动的整件元素选中 / 双击改字 / 右栏表单 / 插入删除、元素性质转换（1.9.184）、语义色与局部强调（1.9.185–1.9.186）、封面逐行字号（1.9.187）、复制粘贴与重排步号（1.9.183）等。

### 8.2 对已生成课件的影响（逐条）

1. **数据是向后兼容的（旧课件默认流式布局不变）**
   `free`、`layout`、`layoutMode`、`canvasPos`、`blocks[].columns` 都是**新增可选字段**；旧课件没有这些字段仍走原流式排版。`layoutMode` 为空 / `flow` 时完全按原顺序渲染；设了 `canvas` 但没有 `canvasPos` 时回落流式。
2. **模板版本升到 161（编辑器这一轮 147 → 161）：旧课件播放时会自动按新模板重编译**
   库里的原 HTML **不原地改写**：`PlayablePath` 检测模板版本落后时，按 sidecar 里的结构化 `lesson` 重编译到播放缓存（`playcache`）再播放。所以 1.9.259 包间批注修复、1.9.263 封面自由排版、1.9.264 自由画布旋转 / 层级 / 锁定与旧式封面画布样式、1.9.265 条目徽章列宽量测与自由画布插图缩放等模板改动，对旧课件**下次播放即生效**（依赖 sidecar 存在）。
3. **播放前更新检测（1.9.255）：首次打开可能多一次确认框**
   当 sidecar 比库内 HTML 新（>2 秒）且重新构建的数据（`const D`）与 HTML 内嵌的不同，播放前会弹「课件内容有更新」：
   - 「立即更新」：按最新 sidecar 重写库内 HTML 并播放（会覆盖旧 HTML）；
   - 「暂不更新」：本次按旧版播放，并把该内容签名记进 sidecar `htmlSkippedData`，**同一版本不再反复弹**。
   外部工具更新了 yaml / 教案 / 教具但 HTML 未落盘时，以前会静默播旧版，现在会明确提示。
4. **编辑器后编辑不会进入 `lesson.yaml`，但重新产出时会保留（1.9.261 起）**
   老师加的自由图形 / 自由图片 / 裁剪、分栏、调序、画布坐标、环节改名改序等只存在于 sidecar，不写进 `lesson.yaml`；`DeckYaml.Write`（修订 grounding）也仍只写作者面核心字段。**但从 1.9.261 起，Nova 在覆盖已有课件前会做三方合并：**
   - 基线 = 旧 yaml 快照（sidecar `sources.yamlText`）重建的课件；
   - 旧版 = 当前 sidecar 里的 `lesson`（老师编辑后的完整课件）；
   - 新版 = 新 yaml 装配结果。

   合并规则：老师没改过的字段应用新 yaml（yaml 更新生效）；yaml 没改过的字段保留老师修改（编辑不丢）；**同一字段双方都改了会弹窗按页让老师选择「保留我的修改」或「用 yaml 更新」，只覆盖冲突字段**（未冲突的编辑器产物 / 其他字段始终保留）；取消则原课件不动、本次另存为新文件。教学环节改名 / 调序按页标题重合对齐；没有旧 yaml 快照时至少保留自由图形 / 排版 / 封面字号等编辑器产物。图片 / 包间等外部资源文件更新会正确应用新内容（基线用旧 sidecar 的内嵌资源，不会因磁盘已更新而误判「yaml 没改」）。数组按下标逐项合并，同一项双方都改也会进入冲突选择。覆盖链路包括：规格装配（含同名覆盖）、播放前外部 yaml 升级、模型写规格、修订闭环接受 / 回退、整章重跑。修订 / 重写时仍保留原 yaml 快照作为后续合并基线。
   - 自由画布坐标按元素下标存储（`b:0` / `r:1` / `f:0`）；1.9.264 起合并时按「同类型 + 内容相近 + 顺序」对齐旧、新元素，老师给旧元素的版式（位置 / 旋转 / 层级 / 锁定）会跟到对应新下标上，yaml 增删元素不串位、不残留旧键。
   - 灵犀不需要在 yaml 里写自由图形 / 画布坐标（不在契约内，写了也不读）；老师改了某页内容而 yaml 也改了同一字段时，会弹冲突选择框由老师决定（默认保留老师修改）。
   - 若希望用 yaml 彻底重做一份课件、放弃全部老师修改：在课件库用新的课题/文件名另存，或先删除/移走旧课件再装配。
5. **旧版本 Nova 打开新课件有丢字段风险**
   新版 sidecar 里的 `free` / `columns` / `canvasPos`（含 `rot/z/locked` 与封面 `cv:*`、旧式封面 `cv:title/cv:meta/cv:goals`）等字段，旧版编辑器不认识，保存一次可能被丢弃。建议统一升级到 **1.9.265+**（云端最新 1.9.259；1.9.260–1.9.265 待发版）。
6. **包间（embed）批注修复 / 封面与自由画布依赖模板 161**
   包间批注修复（`body.annot-on #pagewrap .embedbox.emb-write` 清掉 `rvIn` 动画残留的 `transform` 层叠上下文）在 1.9.259 引入；封面自由排版的 `cover-canvas` 样式在 1.9.263 引入；1.9.264 模板 160 增加自由画布旋转 / 层级 / 锁定渲染、旧式封面画布样式（`body.is-cover.body-canvas`），并让播放器快捷键忽略 Ctrl / ⌘ / Alt 组合键（避免 Ctrl+A 全选误触翻页）。不改课件数据；旧课件需要模板重编译（见第 2 条）才能生效。

### 8.3 给灵犀的结论

- **yaml 仍是唯一内容源**：继续按本文写 `embed / cells / until / labelDx / card.geo` 等新能力即可；不要试图写画布 / 自由图形 / 编辑器布局字段。
- **老师的后编辑是二次加工，会与 yaml 更新合并**：可以放心继续按教案迭代 `lesson.yaml`——老师在编辑器里的修改（自由图形 / 图片 / 排版 / 文字 / 环节调整等）会在重新装配 / 升级 / 修订时保留；真正冲突的字段由老师按页选择以谁为准。
- **自检入口不变**：schema 结构闸 + Nova Check 语义闸 + `--dump --plan` 预览；模板重编译与更新提示由 Nova 自动处理。
