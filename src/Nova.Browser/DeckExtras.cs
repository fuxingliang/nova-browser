namespace Nova.Browser;

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// 编辑器「就地改字」字段：在画面上点到 <see cref="Sel"/> 匹配的元素，改的就是这条数据字段。
/// 通用引擎（DeckEditorHtml 的 startExtraField）按这张表分派，新增元素不用再写双击分支。
/// </summary>
public sealed class DeckExtraField
{
    /// <summary>匹配容器（closest）：可写多段，如 `.stp-card [data-f]`。</summary>
    public required string Sel { get; init; }

    /// <summary>
    /// 字段名。支持三种特殊写法：
    /// `@attr` = 从元素的 data-attr 取字段名（如 data-f / data-mvf）；
    /// `@itemTag` / `@itemText` = 并列条目 `标签｜正文` 的两半；
    /// `@self` = 整件元素本身（字符串元素，如结论条）。
    /// 其余为点路径（如 `right.head`），可指向嵌套对象。
    /// </summary>
    public required string Field { get; init; }

    /// <summary>索引来源（逗号分隔，按层级）：i / ci / ri / si / di；空 = 无索引（整件一个值）。</summary>
    public string Index { get; init; } = "";

    /// <summary>索引基（0 = 0 基；1 = 插件用 1 基的 data-pi / data-si 这类）。</summary>
    public int IndexBase { get; init; }

    /// <summary>
    /// rich = rich()+mathWords；math = 只 mathWords；plain = 纯文本（esc）；
    /// head = 保留圆形徽章的标题；itemTag / itemText = 并列条目的两半。
    /// </summary>
    public string Wrap { get; init; } = "rich";

    /// <summary>写回后的联动：nextStep = 流程条改 result 时同步下一步 formula。</summary>
    public string Sync { get; init; } = "";
}

/// <summary>
/// 插件内部节拍字段：每条带 data-pbeat 的元素（跨段标注 / 色带 / 时间标注）都能单独改「第几拍」。
/// 一般由 editor.json 的 `fields` 自动推断（`spans.@si.label` → 拍号 `spans.@si.beat`）；
/// 整组共用一个拍号（如时间标注的 `timesBeat`）时在 editor.json 的 `beats` 里显式写一条（不带 index）。
/// </summary>
public sealed class DeckExtraBeatField
{
    /// <summary>匹配该条元素的容器选择器（与 fields 同款，如 `[data-si]`）。</summary>
    public required string Sel { get; init; }
    /// <summary>拍号字段的点路径，如 `spans.@si.beat`；不带索引 = 整组一个值（`timesBeat`）。</summary>
    public required string Field { get; init; }
    /// <summary>索引来源：si / bi / ti …；空 = 整组共用一个拍号。</summary>
    public string Index { get; init; } = "";
    public int IndexBase { get; init; }
    /// <summary>角标提示用的中文名（如「跨段标注」）。</summary>
    public string Label { get; init; } = "";
}

/// <summary>右栏表单的一项（通用渲染 / 通用写回）。</summary>
public sealed class DeckExtraFormField
{
    public required string Label { get; init; }
    public required string Id { get; init; }
    /// <summary>text / textarea / select / rows。</summary>
    public string Kind { get; init; } = "text";
    /// <summary>数据路径（相对 s），如 `footer`、`distribute.factor`、`errorPair.right.head`。</summary>
    public string Path { get; init; } = "";
    /// <summary>rows 的列名（每行用｜分隔），第 1 列是主字段。</summary>
    [JsonConverter(typeof(LenientStringArrayConverter))]
    public string[] Cols { get; init; } = [];
    /// <summary>rows 的列对应的数据字段名（空 = 字符串数组，整行就是一条；单列 changed 会按「变号/true/是」转布尔）。</summary>
    [JsonConverter(typeof(LenientStringArrayConverter))]
    public string[] Fields { get; init; } = [];
    /// <summary>rows 每列的类型（n = 数字，t / s = 文本），空格分隔；插件 list+object 映射时自动生成。</summary>
    public string Types { get; init; } = "";
    /// <summary>select 的选项：`value=label;value=label`（插件也常写成数组，见 LenientOptionsConverter）。</summary>
    [JsonConverter(typeof(LenientOptionsConverter))]
    public string Options { get; init; } = "";
    /// <summary>插件 form 的 list 元素类型（text / number / object）：Nova 把它们映射成 csv / numbers / 行式表格。</summary>
    public string ItemKind { get; init; } = "";
    /// <summary>插件 form 的 list+object 行内子字段定义（label / id / kind / options），映射成 rows 用。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement ItemFields { get; init; }
}

/// <summary>
/// 页级额外元素（渲染在正文块之后、可单独占步）的注册项。
/// 新增一种元素时只在这里加一行，播放器渲染之外的四处全部由这张表派生：
/// 步号编译、空拍判断、隐藏规则、**编辑器的选中 / 双击改字 / 工具条 / 右栏表单 / 插入 / 删除**。
/// </summary>
public sealed class DeckExtraDef
{
    /// <summary>数据与编辑器里的键（movevisual / distribute / steps / items / compare / footer / errorpair）。</summary>
    public required string Key { get; init; }
    /// <summary>中文名（编辑器工具条 / 右栏）。</summary>
    public required string Name { get; init; }
    /// <summary>编步顺序（与渲染 DOM 顺序一致）。</summary>
    public required int Order { get; init; }
    /// <summary>是否排在揭示之前；errorPair = false（讲完解答才出现）。</summary>
    public required bool BeforeReveal { get; init; }
    public required Func<WholeSlide, int> GetStep { get; init; }
    public required Action<WholeSlide, int> SetStep { get; init; }
    /// <summary>占几拍；没有内容返回 0。</summary>
    public required Func<WholeSlide, int> Beats { get; init; }
    /// <summary>渲染根节点的 class（隐藏规则 / 编辑器跳过用）。</summary>
    public required string[] CssClasses { get; init; }
    /// <summary>编辑器里数据字段名（camelCase）：s[EditorList]。空 = 编辑器不支持选中。</summary>
    public string EditorList { get; init; } = "";
    /// <summary>课件数据里的字段名（camelCase，编辑器与播放器共用）。</summary>
    public string DataField { get; init; } = "";
    /// <summary>内容形态：list / str / obj（编辑器判断「有没有内容」）。</summary>
    public string EditorContent { get; init; } = "one";
    /// <summary>占拍规则：one / flow / move（编辑器 renumber 用）。</summary>
    public string EditorBeats { get; init; } = "one";
    public string EditorScale { get; init; } = "";
    public string EditorFont { get; init; } = "";

    // ── 编辑器能力（全部由注册表派生；空 = 该元素不支持这一项，工具条会自动隐藏） ──

    /// <summary>选中后「✎ 编辑」/ 双击的默认目标（相对元素容器）。</summary>
    public string EditorMain { get; init; } = "";
    /// <summary>就地改字字段表。</summary>
    public DeckExtraField[] EditorFields { get; init; } = [];
    /// <summary>插件内部节拍字段：每条 data-pbeat 元素都能单独改「第几拍」。</summary>
    public DeckExtraBeatField[] EditorBeatFields { get; init; } = [];
    /// <summary>右栏表单。</summary>
    public DeckExtraFormField[] EditorForm { get; init; } = [];
    /// <summary>右栏表单下方的一句说明。</summary>
    public string EditorHint { get; init; } = "";
    /// <summary>「＋插入」的初始数据（JSON，值就是 s[EditorList] 的值）。空 = 不能插入。</summary>
    public string EditorInsert { get; init; } = "";
    /// <summary>插入方式：set = 覆盖；append = 追加（并列条目）。</summary>
    public string EditorInsertMode { get; init; } = "set";
    /// <summary>删除时怎么置空：null / emptyList / emptyText。</summary>
    public string EditorDelete { get; init; } = "emptyList";
    /// <summary>工具条额外按钮：itemAdd / itemDel / layout / toneA / toneB。</summary>
    public string[] EditorBar { get; init; } = [];
    /// <summary>「＋ 一条」新记录（JSON；`%n%` 会替换成序号；字符串元素直接给 JSON 字符串）。</summary>
    public string EditorRow { get; init; } = "";
    /// <summary>记录条数下限（itemDel 用，默认 1）。</summary>
    public int EditorRowMin { get; init; } = 1;
    /// <summary>记录条数上限（itemAdd 用，0 = 不限）。</summary>
    public int EditorRowMax { get; init; }
}

/// <summary>
/// 元素注册表：唯一的「有哪些页级元素、各占几拍、排在哪里、编辑器怎么改」定义。
/// 顺序 = 渲染 DOM 顺序（题干 → 搬家图 → 分配律 → 流程条 → 并列条目 → 对比卡 → 结论条 → 揭示 → 易错卡）。
/// </summary>
public static class DeckExtras
{
    public static readonly DeckExtraDef[] All =
    [
        new()
        {
            // 表格是题干的一部分：排在正文之后、其它页级元素之前
            Key = "table", Name = "表格", Order = 5, BeforeReveal = true,
            GetStep = s => s.TableStep, SetStep = (s, v) => s.TableStep = v,
            Beats = s => s.Table is not null && ((s.Table.Head?.Count ?? 0) > 0 || (s.Table.Rows?.Count ?? 0) > 0) ? 1 : 0,
            CssClasses = ["tbl-wrap"],
            EditorList = "table", EditorContent = "obj", EditorBeats = "one",
            EditorScale = "tableScale", EditorFont = "tableFont",
            EditorMain = ".tbl-cap, .tbl td",
            EditorFields =
            [
                new() { Sel = ".tbl-cap", Field = "caption", Wrap = "rich" },
                new() { Sel = ".tbl-note", Field = "note", Wrap = "math" },
                new() { Sel = ".tbl td, .tbl th", Field = "@cell", Wrap = "math" },
            ],
            EditorForm =
            [
                new() { Label = "表题（可空，含表号）", Id = "edXTblCap", Path = "table.caption" },
                new() { Label = "表头（每行：格｜格；跨列写「文字(2)」，最多 2 行）", Id = "edXTblHead", Kind = "table", Path = "table.head" },
                new() { Label = "数据行（每行：格｜格｜格；空格留空，最多 8 行）", Id = "edXTblRows", Kind = "table", Path = "table.rows" },
                new() { Label = "列对齐（left/center/right，逗号分隔，可空）", Id = "edXTblAlign", Kind = "csv", Path = "table.align" },
                new() { Label = "高亮行（1 基，逗号分隔，不含表头）", Id = "edXTblHlR", Kind = "csv", Path = "table.highlight.rows" },
                new() { Label = "高亮列（1 基，逗号分隔）", Id = "edXTblHlC", Kind = "csv", Path = "table.highlight.cols" },
                new() { Label = "高亮单格（行-列，逗号分隔，如 2-3）", Id = "edXTblHlX", Kind = "csv", Path = "table.highlight.cells" },
                new() { Label = "脚注（单位 / 出处，可空）", Id = "edXTblNote", Path = "table.note" },
            ],
            EditorHint = "也可以在画面上双击表题 / 任意单元格改字；表头跨列写「文字(2)」。一页最多 1 张表（两张 = 两个问题，请拆页）。",
            EditorInsert = """
{"caption":"表 1　示例表格","head":[[{"t":"项目","span":1},{"t":"数量","span":1},{"t":"单价","span":1}]],"rows":[[{"t":"铅笔","span":1},{"t":"2","span":1},{"t":"3","span":1}]],"align":[],"highlight":{"rows":[],"cols":[],"cells":[]},"note":""}
""",
            EditorDelete = "null",
        },
        new()
        {
            Key = "movevisual", Name = "移项搬家图", Order = 10, BeforeReveal = true,
            GetStep = s => s.MoveVisualStep, SetStep = (s, v) => s.MoveVisualStep = v,
            Beats = MoveVisualBeats,
            CssClasses = ["mv", "mv-wrap", "mv-def", "mv-basis"],
            EditorList = "moveVisual", EditorContent = "obj", EditorBeats = "move",
            EditorMain = ".mv-def-t, .mv-row",
            EditorFields =
            [
                new() { Sel = ".mv-row[data-mvf=before]", Field = "@mvf", Wrap = "plain" },
                new() { Sel = ".mv-row[data-mvf=after]", Field = "@mvf", Wrap = "plain" },
                new() { Sel = ".mv-def-t[data-mvf=definition]", Field = "@mvf", Wrap = "rich" },
                new() { Sel = ".mv-basis[data-mvf=basis]", Field = "@mvf", Wrap = "math" },
            ],
            EditorForm =
            [
                new() { Label = "原方程（用 {id}…{/id} 标记要连线的项，含符号）", Id = "edXMvBefore", Kind = "textarea", Path = "moveVisual.before" },
                new() { Label = "移项后", Id = "edXMvAfter", Kind = "textarea", Path = "moveVisual.after" },
                new() { Label = "定义（支持 **加粗**）", Id = "edXMvDef", Kind = "textarea", Path = "moveVisual.definition" },
                new() { Label = "依据", Id = "edXMvBasis", Path = "moveVisual.basis" },
            ],
            EditorHint = "也可以在画面上双击「原方程 / 移项后 / 定义 / 依据」改字；搬家图是结构型示意图，不提供整体字号。",
            EditorInsert = """
{"before":"3x {a}+ 20{/a} = 4x","after":"3x = 4x {a}− 20{/a}","moves":[{"id":"a","tone":"hot"}],"definition":"把 **+20** 从左边搬到右边，符号变成 **-20**","basis":"移项必须变号"}
""",
            EditorDelete = "null",
        },
        new()
        {
            Key = "distribute", Name = "分配律展开", Order = 20, BeforeReveal = true,
            GetStep = s => s.DistributeStep, SetStep = (s, v) => s.DistributeStep = v,
            Beats = s => s.Distribute is null ? 0 : 1,
            CssClasses = ["dst"],
            EditorList = "distribute", EditorContent = "obj", EditorBeats = "one",
            EditorScale = "distributeScale", EditorFont = "distributeFont",
            EditorMain = ".dst-fac, .dst-term, .dst-note",
            EditorFields =
            [
                new() { Sel = ".dst-fac", Field = "factor", Wrap = "math" },
                new() { Sel = ".dst-term[data-f=before]", Field = "@f", Index = "di", Wrap = "math" },
                new() { Sel = ".dst-term[data-f=after]", Field = "@f", Index = "di", Wrap = "math" },
                new() { Sel = ".dst-note", Field = "note", Wrap = "math" },
            ],
            EditorForm =
            [
                new() { Label = "括号前的因数", Id = "edXDstFac", Path = "distribute.factor" },
                new() { Label = "括号内每一项（每行：原项｜乘开｜变号）", Id = "edXDstTerms", Kind = "rows", Path = "distribute.terms", Cols = ["原项", "乘开", "变号"], Fields = ["before", "after", "changed"] },
                new() { Label = "说明", Id = "edXDstNote", Path = "distribute.note" },
                new() { Label = "动画", Id = "edXDstAnim", Kind = "select", Path = "distribute.animate", Options = "=静态（三行对照）;B=B 脉冲 + 落位" },
            ],
            EditorHint = "也可以在画面上双击因数 / 原项 / 结果 / 说明改字；选中后工具条可调字号与步号。",
            EditorInsert = """
{"animate":"","factor":"\\(6\\)","note":"6 乘遍括号内每一项","terms":[{"before":"\\(x\\)","after":"\\(6x\\)","changed":false},{"before":"\\(-2000\\)","after":"\\(-12000\\)","changed":false}]}
""",
            EditorDelete = "null",
        },
        new()
        {
            Key = "steps", Name = "流程条", Order = 30, BeforeReveal = true,
            GetStep = s => s.StepsStep, SetStep = (s, v) => s.StepsStep = v,
            Beats = FlowBeats,
            CssClasses = ["flw", "stp2"],
            EditorList = "steps", EditorContent = "list", EditorBeats = "flow",
            EditorScale = "stepsScale", EditorFont = "stepsFont",
            EditorMain = ".stp-card [data-f=title], .stp-card [data-f=label], .flw-eq, .flw-op [data-f=title]",
            EditorFields =
            [
                new() { Sel = ".stp-card [data-f=label]", Field = "label", Index = "si", Wrap = "plain" },
                new() { Sel = ".stp-card [data-f]", Field = "@f", Index = "si", Wrap = "math" },
                new() { Sel = ".flw-eq", Field = "@f", Index = "si", Wrap = "math", Sync = "nextStep" },
                new() { Sel = ".flw-op [data-f]", Field = "@f", Index = "si", Wrap = "math" },
            ],
            EditorForm =
            [
                new() { Label = "流程条（每行：标签｜动作｜式子｜结果｜备注；2–8 步）", Id = "edXSteps", Kind = "rows", Path = "steps", Cols = ["标签", "动作", "式子", "结果", "备注"], Fields = ["label", "title", "formula", "result", "note"] },
                new() { Label = "流程条布局", Id = "edXStepsLay", Kind = "select", Path = "stepsLayout", Options = "=自动（纵向流水线）;horizontal=横向（2 步卡片 + →）;vertical=纵向（式子流水线，末式解完变绿）" },
            ],
            EditorHint = "也可以在画面上双击某一步改字；选中流程条后工具条有「＋ 一步 / − 末步 / 布局」。",
            EditorInsert = """
[{"label":"","title":"在这里写第 1 步","formula":"","result":"","note":""},{"label":"","title":"在这里写第 2 步","formula":"","result":"","note":""}]
""",
            EditorDelete = "emptyList",
            EditorBar = ["itemAdd", "itemDel", "layout"],
            EditorRow = """
{"label":"","title":"在这里写第 %n% 步","formula":"","result":"","note":""}
""",
            EditorRowMin = 2, EditorRowMax = 8,
        },
        new()
        {
            Key = "items", Name = "并列条目", Order = 40, BeforeReveal = true,
            GetStep = s => s.ItemsStep, SetStep = (s, v) => s.ItemsStep = v,
            Beats = s => s.Items?.Count > 0 ? 1 : 0,
            CssClasses = ["ilist"],
            EditorList = "items", EditorContent = "list", EditorBeats = "one",
            EditorScale = "itemsScale", EditorFont = "itemsFont",
            EditorMain = ".li-text, .li-badge",
            EditorFields =
            [
                new() { Sel = ".li-badge", Field = "@itemTag", Index = "i", Wrap = "plain" },
                new() { Sel = ".li-text", Field = "@itemText", Index = "i", Wrap = "math" },
            ],
            EditorForm =
            [
                new() { Label = "并列条目（每行：标签｜正文）", Id = "edXItems", Kind = "rows", Path = "items", Cols = ["标签", "正文"] },
            ],
            EditorHint = "也可以在画面上双击徽章 / 正文改字；选中后工具条有「＋ 条目 / − 末条」。",
            EditorInsert = """
["1｜第一条","2｜第二条","3｜第三条"]
""",
            EditorInsertMode = "append",
            EditorDelete = "emptyList",
            EditorBar = ["itemAdd", "itemDel"],
            EditorRow = """
"在这里写第 %n% 条"
""",
            EditorRowMin = 1,
        },
        new()
        {
            Key = "compare", Name = "对比卡", Order = 50, BeforeReveal = true,
            GetStep = s => s.CompareStep, SetStep = (s, v) => s.CompareStep = v,
            Beats = s => (s.Compare?.Count(CardHasContent) ?? 0) >= 2 ? 1 : 0,
            CssClasses = ["cmp2"],
            EditorList = "compare", EditorContent = "list", EditorBeats = "one",
            EditorScale = "compareScale", EditorFont = "compareFont",
            EditorMain = ".cmp-h, .cmp-tag, .cmp-body",
            EditorFields =
            [
                new() { Sel = ".cmp-h i", Field = "mark", Index = "ci", Wrap = "plain" },
                new() { Sel = ".cmp-h", Field = "head", Index = "ci", Wrap = "head" },
                new() { Sel = ".cmp-tag", Field = "tag", Index = "ci", Wrap = "math" },
                new() { Sel = ".cmp-row", Field = "rows", Index = "ci,ri", Wrap = "math" },
                new() { Sel = ".cmp-body", Field = "body", Index = "ci", Wrap = "math" },
                new() { Sel = ".cmp-res", Field = "result", Index = "ci", Wrap = "math" },
                new() { Sel = ".cmp-verdict", Field = "verdict", Index = "ci", Wrap = "plain" },
                new() { Sel = ".cmp-f", Field = "formula", Index = "ci", Wrap = "rich" },
            ],
            EditorForm =
            [
                new() { Label = "对比卡（每张一行：标题｜胶囊｜正文｜结论｜公式）", Id = "edXCmp", Kind = "rows", Path = "compare", Cols = ["标题", "胶囊", "正文", "结论", "公式"], Fields = ["head", "tag", "body", "result", "formula"] },
            ],
            EditorHint = "徽章、逐行、判定请直接在画面上双击；选中后工具条可切换两张卡的配色。",
            EditorInsert = """
[{"head":"甲","mark":"①","tag":"","tone":"blue","body":"在这里写第一条","rows":[],"formula":"","result":"","verdict":""},{"head":"乙","mark":"②","tag":"","tone":"green","body":"在这里写第二条","rows":[],"formula":"","result":"","verdict":""}]
""",
            EditorDelete = "emptyList",
            EditorBar = ["toneA", "toneB"],
        },
        new()
        {
            Key = "cardgrid", Name = "卡片网格", Order = 55, BeforeReveal = true,
            GetStep = s => s.CardGridStep, SetStep = (s, v) => s.CardGridStep = v,
            Beats = s => CardGridBeats(s),
            // 逐卡揭示时每张卡各占一拍：隐藏规则也要覆盖 .cmp-card（它自己带 .rv）
            CssClasses = ["cg", "cmp-card"],
            EditorList = "cardGrid", EditorContent = "list", EditorBeats = "cards",
            EditorScale = "cardGridScale", EditorFont = "cardGridFont",
            EditorMain = ".cmp-h, .cmp-tag, .cmp-body",
            EditorFields =
            [
                new() { Sel = ".cmp-h i", Field = "mark", Index = "ci", Wrap = "plain" },
                new() { Sel = ".cmp-h", Field = "head", Index = "ci", Wrap = "head" },
                new() { Sel = ".cmp-tag", Field = "tag", Index = "ci", Wrap = "math" },
                new() { Sel = ".cmp-row", Field = "rows", Index = "ci,ri", Wrap = "math" },
                new() { Sel = ".cmp-body", Field = "body", Index = "ci", Wrap = "math" },
                new() { Sel = ".cmp-res", Field = "result", Index = "ci", Wrap = "math" },
                new() { Sel = ".cmp-verdict", Field = "verdict", Index = "ci", Wrap = "plain" },
                new() { Sel = ".cmp-f", Field = "formula", Index = "ci", Wrap = "rich" },
            ],
            EditorForm =
            [
                new() { Label = "卡片（每张一行：徽章｜标题｜胶囊｜配色｜正文｜结论｜公式）", Id = "edXCgCards", Kind = "rows", Path = "cardGrid", Cols = ["徽章", "标题", "胶囊", "配色", "正文", "结论", "公式"], Fields = ["mark", "head", "tag", "tone", "body", "result", "formula"] },
                new() { Label = "布局", Id = "edXCgVs", Kind = "flag", Path = "cardGridVs", Options = "false=并列（不加 VS）;true=对立（只用于 2 张卡，中间加 VS）" },
                new() { Label = "揭示方式", Id = "edXCgEach", Kind = "flag", Path = "cardGridEach", Options = "false=整组一次出现;true=逐卡揭示（每张一拍，按 ①②③④ 顺序）" },
            ],
            EditorHint = "卡数决定布局（1 居中 / 2 横排 / 3 三栏 / 4 两行两列 / 5–6 三列 / 7–8 四列），最多 8 张；也在画面上双击改字。",
            EditorInsert = """
[{"mark":"①","head":"卡片一","tone":"blue","body":"在这里写第一条","rows":[],"formula":"","result":"","verdict":""},{"mark":"②","head":"卡片二","tone":"green","body":"在这里写第二条","rows":[],"formula":"","result":"","verdict":""}]
""",
            EditorDelete = "emptyList",
            EditorBar = ["toneA", "toneB", "itemAdd", "itemDel", "layout"],
            EditorRow = """
{"mark":"%n%","head":"卡片 %n%","tone":"blue","body":"正文","rows":[],"formula":"","result":"","verdict":""}
""",
            EditorRowMin = 1, EditorRowMax = 8,
        },
        new()
        {
            Key = "footer", Name = "结论条", Order = 60, BeforeReveal = true,
            GetStep = s => s.FooterStep, SetStep = (s, v) => s.FooterStep = v,
            Beats = s => s.Footer?.Trim().Length > 0 ? 1 : 0,
            CssClasses = ["cmp-foot"],
            EditorList = "footer", EditorContent = "str", EditorBeats = "one",
            EditorScale = "footerScale", EditorFont = "footerFont",
            EditorMain = ".cmp-foot",
            EditorFields = [new() { Sel = ".cmp-foot", Field = "@self" }],
            EditorForm = [new() { Label = "结论条", Id = "edXFoot", Path = "footer" }],
            EditorHint = "也可以直接在画面上双击结论条改字。",
            EditorInsert = """
"在这里写一句话结论"
""",
            EditorDelete = "emptyText",
        },
        new()
        {
            // 易错对比卡排在揭示之后（讲完解答才「关闭」错误），不参与正文之后的顺序
            Key = "errorpair", Name = "易错对比卡", Order = 90, BeforeReveal = false,
            GetStep = s => s.ErrorPairStep, SetStep = (s, v) => s.ErrorPairStep = v,
            Beats = s => s.ErrorPair is null ? 0 : 1,
            CssClasses = ["errp"],
            EditorList = "errorPair", DataField = "errorPair", EditorContent = "obj", EditorBeats = "one",
            EditorScale = "errorPairScale", EditorFont = "errorPairFont",
            EditorMain = ".errp-q, .errp .cmp-h, .errp .cmp-body",
            EditorFields =
            [
                new() { Sel = ".errp-q", Field = "question", Wrap = "math" },
                new() { Sel = ".cmp-card[data-side=right] .cmp-h", Field = "right.head", Wrap = "head" },
                new() { Sel = ".cmp-card[data-side=right] .cmp-body", Field = "right.body", Wrap = "math" },
                new() { Sel = ".cmp-card[data-side=right] .cmp-why", Field = "right.why", Wrap = "math" },
                new() { Sel = ".cmp-card[data-side=wrong] .cmp-h", Field = "wrong.head", Wrap = "head" },
                new() { Sel = ".cmp-card[data-side=wrong] .cmp-body", Field = "wrong.body", Wrap = "math" },
                new() { Sel = ".cmp-card[data-side=wrong] .cmp-why", Field = "wrong.why", Wrap = "math" },
                new() { Sel = ".errp .cmp-foot", Field = "foot", Wrap = "math" },
            ],
            EditorForm =
            [
                new() { Label = "追问（卡片上方一句，可空）", Id = "edXEpQ", Path = "errorPair.question" },
                new() { Label = "正确 · 标题", Id = "edXEpRh", Path = "errorPair.right.head" },
                new() { Label = "正确 · 式子", Id = "edXEpRb", Kind = "textarea", Path = "errorPair.right.body" },
                new() { Label = "正确 · 正因", Id = "edXEpRw", Path = "errorPair.right.why" },
                new() { Label = "错误 · 标题", Id = "edXEpWh", Path = "errorPair.wrong.head" },
                new() { Label = "错误 · 式子", Id = "edXEpWb", Kind = "textarea", Path = "errorPair.wrong.body" },
                new() { Label = "错误 · 错因", Id = "edXEpWw", Path = "errorPair.wrong.why" },
                new() { Label = "铁律（底部红条）", Id = "edXEpF", Path = "errorPair.foot" },
            ],
            EditorHint = "高亮字（hl）请用「本页 JSON」或 YAML 精确指定；画面上双击标题 / 式子 / 错因也能改。",
            EditorInsert = """
{"question":"哪一处符号错了？","right":{"head":"正确做法","body":"\\(3x+2x=32-7\\)","why":"移项要变号","hl":["+2x"]},"wrong":{"head":"典型错误","body":"\\(3x-2x=32-7\\)","why":"忘了变号","hl":["-2x"]},"foot":"移项必须变号"}
""",
            EditorDelete = "null",
        },
        // ── 渲染器插件（renderers/*.js）：每项自动生成一行，编辑器能力读 `<type>.editor.json` ──
        .. PluginDefs(),
    ];

    /// <summary>按编步顺序（Order）取。</summary>
    public static IEnumerable<DeckExtraDef> Ordered => All.OrderBy(d => d.Order);

    /// <summary>排在揭示之前的元素（正文块之后依次登场的那一串）。</summary>
    public static IEnumerable<DeckExtraDef> BeforeReveals => Ordered.Where(d => d.BeforeReveal);

    /// <summary>本页是否有任何额外元素（空页判定用）。</summary>
    public static bool AnyContent(WholeSlide s) => All.Any(e => e.Beats(s) > 0);

    /// <summary>
    /// 流程条 v4 流水线占几拍：每一行式子 / 每一行动作各 1 拍（n 步 = 2n 拍，最后一步有 result 再 +1）；
    /// 显式 steps_layout: horizontal 的横向卡片仍是整块 1 拍。
    /// </summary>
    /// <summary>
    /// 卡片有没有内容：播放器按这个过滤后才决定画不画，占拍必须用同一套判据，
    /// 否则一张空卡会让整块不渲染却照样占拍（「下一步」空点）。
    /// </summary>
    private static bool CardHasContent(WholeCompareCard? c)
        => c is not null && ((c.Head?.Length ?? 0) > 0 || (c.Mark?.Length ?? 0) > 0 ||
                             (c.Body?.Length ?? 0) > 0 || (c.Rows?.Count ?? 0) > 0 ||
                             (c.Formula?.Length ?? 0) > 0);

    private static int CardGridBeats(WholeSlide s)
    {
        var n = s.CardGrid?.Count(CardHasContent) ?? 0;
        if (n == 0) return 0;
        return s.CardGridEach && n > 1 ? Math.Min(n, 8) : 1;
    }

    public static int FlowBeats(WholeSlide s)
    {
        if (s.Steps is null || s.Steps.Count <= 0) return 0;
        if (s.StepsLayout == "horizontal") return 1;
        var tail = s.Steps[^1].Result;
        return s.Steps.Count * 2 + (string.IsNullOrWhiteSpace(tail) ? 0 : 1);
    }

    /// <summary>搬家图占几拍：图 1 拍 + 定义 1 拍 + 依据 1 拍（没写定义 / 依据的少算）。</summary>
    public static int MoveVisualBeats(WholeSlide s)
    {
        if (s.MoveVisual is null) return 0;
        return 1 + ((s.MoveVisual.Definition?.Trim().Length ?? 0) > 0 ? 1 : 0)
                 + ((s.MoveVisual.Basis?.Trim().Length ?? 0) > 0 ? 1 : 0);
    }

    /// <summary>
    /// 渲染器插件（renderers/*.js）自动生成注册行：数据放在 slide 的 [JsonExtensionData]（s[type]），
    /// 步号 / 字号 / 字体用 `&lt;type&gt;Step / Scale / Font`；占拍按数据里的最大 beat 算。
    /// 编辑器字段表 / 表单 / 插入数据读 `<type>.editor.json`，C# 这边不需要为新插件改代码。
    /// </summary>
    private static IEnumerable<DeckExtraDef> PluginDefs()
    {
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var i = 0;
        foreach (var p in RendererPlugins.All)
        {
            PluginEditorMeta? meta = null;
            if (p.EditorJson.Length > 0)
            {
                try { meta = JsonSerializer.Deserialize<PluginEditorMeta>(p.EditorJson, opts); }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[renderer] editor.json 解析失败：" + ex.Message);
                    meta = null;
                }
            }
            var insert = meta is null || meta.Insert.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? "" : meta.Insert.GetRawText();
            var fields = MapPluginFields(meta);
            yield return new DeckExtraDef
            {
                Key = p.Type,
                Name = meta?.Name is { Length: > 0 } nm ? nm : p.Name,
                Order = meta?.Order is > 0 ? meta.Order : 70 + i * 5,
                BeforeReveal = true,
                GetStep = s => s.GetPluginStep(p.Type),
                SetStep = (s, v) => s.SetPluginStep(p.Type, v),
                Beats = s => s.PluginData(p.Type) is { } d ? RendererPlugins.Beats(d) : 0,
                CssClasses = ["plug", "plug-" + p.Type],
                EditorList = p.Type, EditorContent = "obj", EditorBeats = "plugin",
                EditorScale = p.Type + "Scale", EditorFont = p.Type + "Font",
                EditorMain = meta?.Main ?? "",
                EditorFields = fields,
                EditorBeatFields = MapPluginBeats(meta, fields),
                EditorForm = MapPluginForm(meta, p.Type),
                EditorHint = meta?.Hint ?? "",
                EditorInsert = insert,
                EditorDelete = meta?.Del is { Length: > 0 } del ? del : "null",
                EditorBar = meta?.Bar ?? [],
                EditorRow = meta?.Row ?? "",
                EditorRowMin = meta?.RowMin is > 0 ? meta.RowMin : 1,
                EditorRowMax = meta?.RowMax is > 0 ? meta.RowMax : 0,
            };
            i++;
        }
    }

    /// <summary>`renderers/&lt;type&gt;.editor.json` 的形状（字段名与 DeckExtraDef 的编辑器元数据一一对应）。</summary>
    private sealed class PluginEditorMeta
    {
        public string Name { get; set; } = "";
        public int Order { get; set; }
        public string Main { get; set; } = "";
        public string Hint { get; set; } = "";
        public string Del { get; set; } = "null";
        public JsonElement Insert { get; set; }
        public string[] Bar { get; set; } = [];
        public string Row { get; set; } = "";
        public int RowMin { get; set; } = 1;
        public int RowMax { get; set; }
        /// <summary>插件统一声明的下标基（v2 的 data-pi 是 1 基）；字段自己没写时继承。</summary>
        public int IndexBase { get; set; }
        public DeckExtraField[] Fields { get; set; } = [];
        /// <summary>显式声明的内部节拍字段（整组共用拍号如 `timesBeat` 必须写这里）；不写则从 fields 推断。</summary>
        public DeckExtraBeatField[] Beats { get; set; } = [];
        public DeckExtraFormField[] Form { get; set; } = [];
    }

    /// <summary>
    /// 插件内部节拍字段：显式 `beats` 优先；没写时从就地改字字段推断——
    /// `spans.@si.label` 这种「数组.@索引.子字段」自动补一条 `spans.@si.beat`（拍号字段统一叫 beat）。
    /// </summary>
    private static DeckExtraBeatField[] MapPluginBeats(PluginEditorMeta? meta, DeckExtraField[] fields)
    {
        if (meta is null) return [];
        var list = new List<DeckExtraBeatField>();
        foreach (var b in meta.Beats)
        {
            if (b.Sel.Length == 0 || b.Field.Length == 0) continue;
            list.Add(b.IndexBase == 0 && meta.IndexBase > 0
                ? new DeckExtraBeatField { Sel = b.Sel, Field = b.Field, Index = b.Index, IndexBase = meta.IndexBase, Label = b.Label }
                : b);
        }
        foreach (var f in fields)
        {
            var at = f.Field.IndexOf(".@", StringComparison.Ordinal);
            if (at <= 0 || f.Index.Length == 0) continue;
            var parts = f.Field.Split('.');
            if (parts.Length != 3) continue;                   // 只推断「数组.@索引.子字段」这一层
            var beatPath = string.Join('.', parts.Take(parts.Length - 1)) + ".beat";
            if (list.Any(x => x.Field == beatPath)) continue;
            list.Add(new DeckExtraBeatField
            {
                Sel = f.Sel, Field = beatPath, Index = f.Index, IndexBase = f.IndexBase, Label = parts[0],
            });
        }
        return list.ToArray();
    }

    /// <summary>插件字段表：字段没写 IndexBase 时继承根上的 indexBase（v2 常见写法）。</summary>
    private static DeckExtraField[] MapPluginFields(PluginEditorMeta? meta)
    {
        if (meta is null) return [];
        return meta.Fields.Select(f => f.IndexBase == 0 && meta.IndexBase > 0
            ? new DeckExtraField
            {
                Sel = f.Sel, Field = f.Field, Index = f.Index,
                IndexBase = meta.IndexBase, Wrap = f.Wrap, Sync = f.Sync,
            }
            : f).ToArray();
    }

    /// <summary>
    /// 插件 form → Nova 通用表单：`list` + itemKind text/number 映射成 csv / numbers，
    /// `list` + object 映射成行式表格（每行一条记录，数字列自动转数字）；
    /// `object`（嵌套对象）暂不支持，走「本页 JSON」；path 补上插件 type 前缀（`caption` → `journey.caption`）。
    /// </summary>
    private static DeckExtraFormField[] MapPluginForm(PluginEditorMeta? meta, string type)
    {
        if (meta is null) return [];
        var list = new List<DeckExtraFormField>();
        foreach (var f in meta.Form)
        {
            var kind = f.Kind;
            if (kind == "list")
            {
                if (string.Equals(f.ItemKind, "text", StringComparison.OrdinalIgnoreCase)) kind = "csv";
                else if (string.Equals(f.ItemKind, "number", StringComparison.OrdinalIgnoreCase)) kind = "numbers";
                else if (string.Equals(f.ItemKind, "object", StringComparison.OrdinalIgnoreCase)) kind = "rows";
                else continue;
            }
            else if (kind == "object") continue;
            var path = f.Path;
            if (path.Length > 0 && !path.StartsWith(type + ".", StringComparison.Ordinal))
                path = type + "." + path;
            if (kind == "rows")
            {
                var items = ItemFieldsOf(f.ItemFields);
                if (items.Count == 0) continue;
                list.Add(new DeckExtraFormField
                {
                    Label = f.Label, Id = f.Id, Kind = "rows", Path = path,
                    Cols = items.Select(x => x.Label).ToArray(),
                    Fields = items.Select(x => x.Id).ToArray(),
                    Types = string.Join(" ", items.Select(x => x.Type)),
                    ItemKind = "object",
                });
                continue;
            }
            list.Add(new DeckExtraFormField
            {
                Label = f.Label, Id = f.Id, Kind = kind, Path = path,
                Cols = f.Cols, Fields = f.Fields, Options = f.Options, ItemKind = f.ItemKind,
            });
        }
        return list.ToArray();
    }

    /// <summary>
    /// 插件 list+object 的行内子字段：label + id + kind（number → n；数值选项的 select → n，其余 → s）。
    /// select 的可选值会写进列名（如「语义色(unk/hot/ok)」「层(0/1)」），老师一眼看到能填什么。
    /// </summary>
    private static List<(string Label, string Id, string Type)> ItemFieldsOf(JsonElement el)
    {
        var list = new List<(string Label, string Id, string Type)>();
        if (el.ValueKind != JsonValueKind.Array) return list;
        foreach (var it in el.EnumerateArray())
        {
            if (it.ValueKind != JsonValueKind.Object) continue;
            var id = it.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() ?? "" : "";
            if (id.Length == 0) continue;
            var label = it.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "" : "";
            var kind = it.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() ?? "text" : "text";
            var type = kind switch
            {
                "number" => "n",
                "select" => OptionsAllNumeric(it) ? "n" : "s",
                _ => "t",
            };
            if (label.Length == 0) label = id;
            if (kind == "select" && it.TryGetProperty("options", out var op) && op.ValueKind == JsonValueKind.Array)
            {
                var opts = op.EnumerateArray()
                    .Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.ToString())
                    .Where(x => x.Length > 0).ToArray();
                if (opts.Length > 0) label += "(" + string.Join("/", opts) + ")";
            }
            list.Add((label, id, type));
        }
        return list;
    }

    private static bool OptionsAllNumeric(JsonElement item)
        => !item.TryGetProperty("options", out var op) || op.ValueKind != JsonValueKind.Array
           || op.EnumerateArray().All(x => x.ValueKind == JsonValueKind.Number);
}

/// <summary>
/// select 选项兼容：Nova 内部是 `value=label;value=label` 字符串，
/// 插件 editor.json 常写成 `["unk", "hot", "ok"]` 数组——读数组时展开成 `unk=unk;hot=hot;…`。
/// </summary>
public sealed class LenientOptionsConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return reader.GetString() ?? "";
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return "";
        }
        var parts = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            var s = reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString() ?? "",
                JsonTokenType.Number => reader.TryGetInt64(out var l) ? l.ToString() : reader.GetDouble().ToString("0.##"),
                JsonTokenType.True => "true",
                JsonTokenType.False => "false",
                _ => "",
            };
            if (s.Length > 0) parts.Add(s + "=" + s);
        }
        return string.Join(";", parts);
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        => writer.WriteStringValue(value);
}

/// <summary>
/// 字符串数组兼容：Nova 的 rows 用 `["before","after"]`；插件的 `object` 表单会在同名字段放对象数组
/// （`fields: [{label,id,…}]`），读到时只保留字符串项、对象项跳过——型别不对不至于整份 editor.json 解析失败。
/// </summary>
public sealed class LenientStringArrayConverter : JsonConverter<string[]>
{
    public override string[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return [];
        if (reader.TokenType == JsonTokenType.String) return [reader.GetString() ?? ""];
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return [];
        }
        var list = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    list.Add(reader.GetString() ?? "");
                    break;
                case JsonTokenType.Number:
                    list.Add(reader.TryGetInt64(out var l) ? l.ToString() : reader.GetDouble().ToString("0.##"));
                    break;
                default:
                    using (var _ = JsonDocument.ParseValue(ref reader)) { }
                    break;
            }
        }
        return list.ToArray();
    }

    public override void Write(Utf8JsonWriter writer, string[] value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var s in value) writer.WriteStringValue(s ?? "");
        writer.WriteEndArray();
    }
}
