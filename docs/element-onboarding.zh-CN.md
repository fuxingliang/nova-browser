# 页级元素接入规范与流水线

> 目的：**以后新增一个课件元素，只改注册表 + 写渲染，编辑器自动跟上，不需要反复沟通。**
> 建立于 1.9.179（编辑器改为完全由注册表驱动）。改动这条链路前先读本文。

---

## 1. 三个层次，别混淆

| 层次 | 是什么 | 放哪 | 例子 |
|---|---|---|---|
| **元素**（页级元素） | 一页里「一件大事」的语义化的数据 + 呈现 | `src/Nova.Browser/DeckExtras.cs` | 移项搬家图、对比卡、流程条、易错卡 |
| **组件**（渲染原语） | 代码里的绘制函数，不单独占数据字段 | `src/Nova.Browser/Web/WholeLesson/js/*.js`（构建时拼进单文件模板） | `geoHtml / drawGeo`、`.cmp2` 卡片 |
| **内核**（数据 + 视图插件） | 一份数据多种视图 | 暂未落地（数据内核 / 空间内核规划中） | `series[] → 条形/扇形/折线` |

元素是「老师能选、能改、能删」的单位；组件是元素内部的图形零件；内核是未来「同数据多图」的抽象。
**新增元素不等于新增内核**——先问：现有元素能不能组合表达？（items / steps / compare 三件套覆盖了绝大多数题组）

---

## 2. 现有元素能力矩阵（1.9.182 实测）

| 元素 | 选中 | 双击改字 | 工具条 | 右栏表单 | 插入 | 删除 | 步号 | 字号/字体 |
|---|---|---|---|---|---|---|---|---|
| 表格 `table` | ✅ | ✅ 表题 / 任意单元格 | ✅ 步号 | ✅ 8 项（表头 / 数据行 / 对齐 / 高亮行·列·格 / 脚注） | ✅ | ✅ | ✅ 整件 1 拍 | ✅ |
| 行程图 `journey`（插件） | ✅ | ✅ 图注 / 点名 / 标注 / 式子 / 备注 | ✅ 步号 | ✅ 4 项（图注 / 点名 / 段长 / 关键点） | ✅ | ✅ | ✅ 按数据 beat 逐拍 | ✅ |
| 移项搬家图 `movevisual` | ✅ | ✅ 4 处 | ✅ 步号 / 删除 | ✅ 4 字段 | ✅ | ✅ | ✅ 3 拍 | ❌ 结构图不缩放 |
| 分配律 `distribute` | ✅ | ✅ 因数 / 每项 / 说明 | ✅ | ✅ 4 项 | ✅ | ✅ | ✅ | ✅ |
| 流程条 `steps` | ✅ | ✅ 式子 / 动作 / 横卡 | ✅ 增删 / 布局 | ✅ 5 列 + 布局 | ✅ | ✅ | ✅ 逐行 2n 拍 | ✅ |
| 并列条目 `items` | ✅ | ✅ 徽章 / 正文 | ✅ 增删 | ✅ 2 列 | ✅ 追加 | ✅ | ✅ | ✅ |
| 对比卡 `compare` | ✅ | ✅ 8 处 | ✅ 配色 | ✅ 5 列 | ✅ | ✅ | ✅ | ✅ |
| 卡片网格 `cardgrid` | ✅ | ✅ 8 处 | ✅ 配色 / 增删卡 | ✅ 卡片 7 列 + vs 开关 | ✅ | ✅ | ✅ 整组 1 拍 | ✅ |
| 结论条 `footer` | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ | ✅ |
| 易错对比卡 `errorpair` | ✅ | ✅ 8 处 | ✅ | ✅ 8 字段 | ✅ | ✅ | ✅ 揭示之后 | ✅ |

验证入口（每次改完跑）：
```
dotnet run --project tests/Nova.DeckRegression
dotnet run --project tests/Nova.DeckRegression -- --dump dist\deck-preview\regXXX
node dist\deck-preview\check-extras.js <绝对路径>\editor-all.html
```

`check-extras.js` 会对 10 个元素逐个做：选中 → 双击主字段（contenteditable）→ 右栏表单齐全 → 单值写回 → 多行写回 → 删除 → 再插入。任何一项失败都会打印 `key:xxx=0`（`editor-all.html` 上不放 cardgrid / journey，这两项报 `no-el` 属正常）。

---

## 3. 新增元素：必须改的只有两处

### 3.1 注册表一行（`DeckExtras.cs`）

```csharp
new()
{
    Key = "timeline", Name = "时间轴", Order = 70, BeforeReveal = true,
    GetStep = s => s.TimelineStep, SetStep = (s, v) => s.TimelineStep = v,
    Beats = s => s.Timeline is null ? 0 : 1,
    CssClasses = ["tlx"],                       // 渲染根的 class（隐藏规则 / 编辑器跳过）
    EditorList = "timeline", EditorContent = "obj", EditorBeats = "one",
    EditorScale = "timelineScale", EditorFont = "timelineFont",

    // ── 编辑器能力（全部派生，编辑器代码零改动）──
    EditorMain = ".tlx-title",                            // 双击 / ✎ 编辑的默认目标
    EditorFields =                                        // 画面里点哪儿改哪个字段
    [
        new() { Sel = ".tlx-title", Field = "title" },
        new() { Sel = ".tlx-item", Field = "@f", Index = "ti", Wrap = "math" },
    ],
    EditorForm =                                          // 右栏表单
    [
        new() { Label = "时间轴（每行：时间｜事件）", Id = "edXTl", Kind = "rows",
                Path = "timeline.items", Cols = ["时间", "事件"], Fields = ["time", "text"] },
    ],
    EditorHint = "也可以直接在画面上双击改字。",
    EditorInsert = """{"title":"发展过程","items":[{"time":"1840","text":"第一次鸦片战争"}]}""",
    EditorDelete = "null",
    EditorBar = [],                                       // 额外按钮：itemAdd / itemDel / layout / toneA / toneB
    EditorRow = """{"time":"","text":""}""", EditorRowMin = 2, EditorRowMax = 8,
},
```

要点：

- `EditorFields` 是**就地改字的唯一真源**，选择器写「点到哪个元素」，字段写「改哪条数据」。
- 字段名支持 `@attr`（从 `data-f` / `data-mvf` 取）、`@itemTag` / `@itemText`（并列条目的两半）、`@self`（整件是字符串）、点路径（`right.head`）。
- `Index` 是索引来源（对应元素上的 `data-xxx`）：`i / ci / ri / si / di`，逗号分隔表示层级（`ci,ri` = 卡片里的行）。
- `Wrap`：`math`（公式 + 数学词替换）、`rich`（只渲染公式 / 换行，不替换词，适合定义文本）、`plain`（纯文本）、`head`（保留圆形徽章）、`itemTag` / `itemText`。
- `EditorInsert` 必须是**自洽数据**：搬家图要带 `{id}` 标记且每条 move 都配对、易错卡两侧去掉 hl 后必须逐字相同。回归有「插入初始数据自洽」断言，插入后直接保存不能被 `Check` 拦住。

### 3.2 播放器渲染函数（`WholeLessonHtml.cs`）

1. `render()` 里插一段 HTML，**根节点必须带 `data-edx="<Key>"`**（编辑器靠它选中；选中框 CSS 已统一为 `[data-edx].ed-sel`）。
2. 需要就地改字的节点上加**约定属性**，与注册表 `EditorFields` 对上：
   - 记录型：`data-si`（步骤）/ `data-ci`（卡片）/ `data-ri`（行）/ `data-i`（条目）/ `data-di`（分配律项）；
   - 多字段节点：`data-f="formula|result|title|note"`（字段名直接给通用引擎用）；
   - 卡片区分左右：`data-side="right|wrong"`。
3. 步号与字号：`xStepCls(step)` / `xStepAttr(step)` / `xStyle({scale, font})`；数据投影里加 `<key>Step / <key>Scale / <key>Font`，`Normalize()` 里夹取 0.6–2.0。

### 3.3 不用再改的地方（已自动派生）

- 编辑器：选中 / 双击改字 / 工具条 / 右栏表单 / 表单写回 / 「＋插入」/ 删除 / 步号 / 字号字体 / 空拍提示
- C#：`CompileSteps` 的 maxEnd / 分配 / floor / end、`isStepEmpty` 的空拍判断、隐藏 CSS（`__EXTRAHIDE__`）
- 编辑器的 `renumberSlide`、`markBlocks` 跳过、`data-edx` 选中框

若新增元素需要**专属按钮**（如流程条的「布局」、对比卡的「配色扣」），在 `EditorBar` 里声明语义名（`itemAdd / itemDel / layout / toneA / toneB`）；若是全新语义，才需要在编辑器 JS 里加一个 action 函数（这是唯一的「少量手写」）。

### 3.4 元素性质转换（1.9.184，可选）

编辑器工具条「转换 ▾」让老师把选中元素换成另一种性质，而不是绕过渲染契约（揭示卡仍排在正文之后、表格与插图仍跟题干并排）：

| 源 | 目标 | 说明 |
|---|---|---|
| `text` | `box` / `problem` / `reveal` / `items`（仅 bullets）/ `footer`（仅非 bullets） | 正文用 `blockPlain()` 取纯文本，`\\(…\\)` 公式保留 |
| `box` / `problem` | `text` / 另一种 / `reveal` | 标题 / 题面 / 题干各用各的字段（`caption` / `stem` / `q`） |
| `items` / `footer` / `reveal` | `text` | 条目按行一一对应，徽章不丢 |
| `cardgrid` ↔ `compare` | 互为对方 | 只在正好 2 张时开放（对比卡 = 2 卡布局特例） |
| `table` | —— | **不参与**：列跨度 / 高亮 / 对齐 / 表头行数在别的元素里没有对应物 |

实现位置：`DeckEditorHtml.cs` 的 `convertTargets()`（列合法目标）+ `runConvert()`（实际搬运）。**新增文本型元素时**：在 `convertTargets()` 与 `runConvert()` 各加一个分支即可，无需改注册表；转换统一走 `pushUndo()`，转完保持选中。

---

## 4. 流水线（每一步都可验证）

```
① 定语义：这个元素解决哪个教学动作？现有 items / steps / compare 能不能组合？
② 数据模型：WholeSlide 加字段 + Step / Scale / Font；YAML 侧 PagePlan + FillCycle（规格装配要用）
③ 渲染：render() 插 HTML（根带 data-edx、内层带 data-* 约定）→ --dump 看播放页
④ 注册表：DeckExtras 加一行（含 EditorFields / EditorForm / EditorInsert）
⑤ 校验：DeckPlan.Check 加确定性校验（能算的别让模型写）
⑥ 回归：dotnet run --project tests/Nova.DeckRegression（能力矩阵 + 插入自洽自动覆盖新元素）
⑦ 探针：node dist/deck-preview/check-extras.js ...\editor-all.html（10 项全 sel1/edit=true/form=n/n/del1/ins1）
⑧ 文档：更新本文第 2 节矩阵 + AGENTS.md 一条
```

③④ 的顺序不能反：没有 `data-edx` 与约定属性，注册表里的选择器就点不到。

---

## 5. 已知坑

- **注册表里的选择器是「运行时 DOM」**：`.cmp-card[data-side=wrong] .cmp-h` 这种要保证渲染端真的写了 `data-side`。
- **元素自身就是节点**（如结论条 `.cmp-foot`）：`EditorMain` 用自身选择器时，编辑器会先试 `el.matches(sel)` 再 `querySelector`。
- **同一页两个元素同 class**（`compare` / `cardgrid` / `errorpair` 都用 `.cmp-*`）：通用引擎先定位 `[data-edx]` 容器，再在容器内匹配，不会串；`cardgrid` 与 `compare` 另有校验禁止同页。
- **`@attr` 字段名取不到**（元素没写 `data-f`）会静默不响应：探针会报 `edit=false` / `no-main`。
- **新增 `@xxx` 特殊字段**（如表格的 `@cell`）必须同时在 `exAccess` 的 `@attr` 分支里排除：否则字段名会被替换成 `data-cell`（空串），读到的是整件元素对象，编辑框显示 `[object Object]` 且写不回去。
- **嵌套数据结构**（表格单元格 `{t, span}`）在 `EditorFields` 里用点路径 + `Index` 不够时，应在 `exAccess` 里加一个专用分支（读写都按 `data-*` 定位），不要把矩阵塞进通用索引。
- **插入数据不自洽**（搬家图标记不配对、易错卡两侧差异不在 hl）：回归「插入初始数据自洽」会失败。
- **字号**：结构型图示（搬家图）不提供整体缩放，避免箭头与文字间距失配；其余元素都支持。

---

## 6. 渲染器插件（`renderers/`，实验）

存量组件仍然走 C#（注册表 + 渲染函数），**插件只用于新组件实验**。目录：`src/Nova.Browser/renderers/`。

```
renderers/
  _manifest.json        # protocol + plugins[{type,file,version,status}]
  journey.js            # 插件本体：css / render / beats / text / estimateHeight / defaults
  journey.editor.json   # 编辑器元数据（字段表 / 表单 / 插入默认值），形状同 DeckExtraDef 的编辑器部分
```

### 6.1 插件必须遵守（硬约束）

| # | 要求 |
|---|---|
| 1 | `render(data, ctx)` **同步返回 HTML 片段**；`ctx.uid` 必填（SVG id 加前缀），不碰外部 DOM |
| 2 | 一次渲染全部内容：逐拍元素写 `data-pbeat="k"`，**不要按拍重渲染**（Nova 用 applyStep 统一显隐，保证版面高度不跳） |
| 3 | 颜色只用主题变量（`--ink/--ink2/--muted/--accent/--hot/--ok/--card/--line/--warm-bg/--accent-soft`），字号走 `calc(Npx * var(--scale))`；亮暗两套都要能读 |
| 4 | 提供 `beats(data)`（= 数据里最大 beat，最多 8）、`text(data)`（校验 / 揭示匹配）、`estimateHeight?(data,width)`、`defaults()`、`name` |
| 5 | 内部 try/catch 降级成带 `data-renderer-error` 的纯文本；禁止 `Math.random` / `fetch` / `XHR` / 内联事件 |
| 6 | 只增不删；改名或改字段必须升 version 并保留旧字段兼容一个版本 |

### 6.2 Nova 侧自动完成的事（插件作者不用管）

- 构建时把 `renderers/*.js` 内联进课件单文件，CSS 由加载器统一注入（`#nova-renderer-css`）；
- `DeckExtras.PluginDefs()` 按 manifest 自动生成注册行：步号 / 占拍（按最大 beat）/ 隐藏规则 / 缩放字体；
- 播放器 `renderPlugin()` 按 `D.plugins` 分发，外壳（`data-edx`、`.rv`、`data-bstep`、zoom）由 Nova 包；
- 编辑器读 `<type>.editor.json` 合并进 `window.__novaExtras`：选中 / 双击改字 / 右栏表单 / 插入 / 删除 / 步号 / A−A＋ 全部复用现有通用引擎；
- `DeckPlan` 解析页内 `<type>:` 数据（`JsonExtensionData` 落在 `s[type]`）、校验未知 type（插件被删会报「未知渲染器」）、预算与文本派生。

### 6.3 新增一个插件的步骤

1. 放 `renderers/<type>.js` + `renderers/<type>.editor.json`，`_manifest.json` 登记（`status: experimental`）；
2. `dotnet build` 后跑回归（自动覆盖：数据落地 / 拍数 / 注入 / 编辑器元数据 / 插入自洽）；
3. `--dump` 出 `<type>.html` 与 `editor-<type>.html`，用 headless 探针验逐拍显隐、兜底、亮暗配色、就地改字；
4. 更新本文矩阵与 AGENTS.md。

### 6.4 v2 协议补充（1.9.182）

| 项 | 约定 |
|---|---|
| 协议 | manifest `protocol` 认 `renderers/v2`（v1 也兼容）；插件各自的 `protocol` 字段必须与实现一致 |
| 别名 | manifest `aliases: {segment: journey}`：旧 YAML / 旧课件在 `Normalize` 时迁到新 type，`Check` 不会报「未知渲染器」 |
| 编辑器文件 | manifest 的 `editor` 字段优先，其次 `<type>.editor.json`；**`main` 必须是 CSS 选择器**，不是文件名 |
| 字段表 | `field` 支持 `points.@pi` / `bands.@bi.eq`（`@xxx` = 取该 `data-xxx` 下标）；插件用 1 基下标时写 `"indexBase": 1` |
| 表单 | `number`（单个数字）/ `numbers`（逗号分隔数字列表）会写回真数字（空 → null），否则插件对 number 的硬校验会直接进兜底 |
| 公式 | 图内文字用 `foreignObject` + HTML 承载，Nova 的 `typeset([#body])` 会排版（实测 `foreignObject` 内也能出 `mjx-container`），不需要另加管线 |
| SVG 分组 | `sel` 可以直接写分组选择器（如 `[data-pi]` 命中 `<g>`）：Nova 会把编辑落到分组里的文字节点（`foreignObject > *` 或 `<text>`），索引仍取分组上的 `data-*`；不会去改 `<g>` 的 innerHTML |
| 内部节拍 | 每条 `data-pbeat` 元素都能单独改「第几拍」：`editor.json` 的 `beats` 写 `{sel, field, index, indexBase, label}`；不写时从 `fields` 的「数组.@索引.子字段」推断 `数组.@索引.beat`。整组共用一个拍号（如 `timesBeat`）必须显式写、不带 index |
| 插件表单 | `list` + `itemKind: object` 映射成行式表格（每行一条，数字列转真数字，空单元格不写该键）；`object`（嵌套对象）仍走「本页 JSON」 |
| 开发 | `--dev-renderers`（或 `NOVA_DEV_RENDERERS=1`）：不内联、改 `<script src="file:///…/renderers/*.js">`，改一行刷新即生效；发行版不内联 |

---

## 7. 整课播放模板的资源化（模板 120 起）

`WholeLessonHtml.cs` 不再承载 8000+ 行播放模板，只留数据模型 / 装配 / C# 侧渲染数据。模板拆到 `src/Nova.Browser/Web/WholeLesson/`：

```
Web/WholeLesson/
  template.html         # 骨架：head / body / <script> / IIFE 外壳，两个占位
  css/wholelesson.css   # 全部播放样式
  js/01-boot.js         # 偏好、闸门、时间线、交互件、rich / 内容块
  js/02-geo.js          # 几何图 + geo.anim（point/line/plane/rotate…）
  js/03-board-content.js# 板书内容
  js/04-render.js       # 插件分发 + render()
  js/05-flow.js         # 分配律、applyStep、计时、等你、小结等
  js/06-board-editor.js # 手写墨迹层 / 画图 / 全等变换 / 字母 / 同屏对比
```

规则：

- 构建时这三组文件作为 `EmbeddedResource` 打进程序集（`Nova.WholeLesson.*`），运行时由 `WholeLessonAssets` 拼装，输出仍是**单文件 HTML**，部署不带模板目录；
- JS 模块按文件名 `01-…` 排序拼接，全部位于**同一个 IIFE** 内，跨模块仍共享作用域，不需要改函数签名；
- 新增播放端模块：在 `js/` 放文件、按序号命名即可，C# 不用改；
- 改完必须跑 `dotnet run --project tests/Nova.DeckRegression`，再用 `--dump` 对比生成的 HTML（拆分只应产生零字节差异）。

C# 侧也按同样原则拆成 partial class（行为不变，便于继续死磕数学能力）：

```
WholeLessonHtml.cs            # 类声明 + Build / 嵌入 HTML / 可播放路径
WholeLessonModels.cs          # 整课数据契约 + 宽容 JSON 转换器
WholeLessonHtml.Board.cs      # 独立板书 / 黑板页
WholeLessonHtml.Blocks.cs     # BlockData / 表格辅助
WholeLessonHtml.Normalize.cs  # Normalize / NormalizeGeo
WholeLessonHtml.Helpers.cs    # 标题推导 / 错误对比 / MathJax

DeckPlan.cs                   # 页级规划 + YAML 解析
DeckPlan.Build.cs             # FillCycle / Derive / 页型兜底
DeckPlan.Check.cs             # 全课硬校验（含 geo / rotate）
DeckPlan.Warnings.cs          # 版面 / 认知提示
```



