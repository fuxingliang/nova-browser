using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nova.Browser;

/// <summary>
/// 整课课件的数据契约（nova.wholelesson/5）：一节课 = 若干环节（分钟数），环节里是页，页里是内容块。
/// <para>
/// 做减法（1.9.133）：只保留六种元素——文本（含数学式子）、重点框、图片、视频、音频、动作卡片（拖拽分类）。
/// 教学目标 / 讲解提示 / 右侧板书条目 / 错答分支 / 参考层 / 表格 / 公式块 / 几何图块 / 翻牌 / 滑块
/// 全部从模型里删除：课件只负责「教学流程 + 例题 + 练习 + 提高」，复杂交互交给板书和老师。
/// </para>
/// </summary>
public sealed class WholeLesson
{
    public string Title { get; set; } = "";
    public string Grade { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Textbook { get; set; } = "";
    public string Chapter { get; set; } = "";
    public string LessonType { get; set; } = "";
    public int Duration { get; set; } = 45;
    public List<WholeCycle> Cycles { get; set; } = [];
    public Dictionary<string, List<string>> Homework { get; set; } = [];

    // ── 封面六要素（YAML `meta`，灵犀《封面规范》）：只写在 meta 里，各课时只改 lesson_no / lesson_name / period ──
    public string Brand { get; set; } = "";
    public string Edition { get; set; } = "";
    public string LessonNo { get; set; } = "";
    public string LessonName { get; set; } = "";
    public string Period { get; set; } = "";
    public string Org { get; set; } = "";
    /// <summary>封面变体：A = 左对齐讲义（默认）/ B = 居中对称（长课题）。</summary>
    public string CoverVariant { get; set; } = "";
    /// <summary>右下角公式水印（纯文本，不走 MathJax）。</summary>
    public string CoverWatermark { get; set; } = "";
    /// <summary>封面各行字号倍率（键 = 封面字段 brand/edition/chapter/no/lesson/period/org/wm，1 = 设计默认）。</summary>
    public Dictionary<string, double> CoverScales { get; set; } = [];
}

public sealed class WholeCycle
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public int Minutes { get; set; }
    public List<WholeSlide> Slides { get; set; } = [];
}

public sealed class WholeSlide
{
    public string Title { get; set; } = "";
    public List<WholeBlock> Blocks { get; set; } = [];

    /// <summary>
    /// 自定义上下顺序（编辑器里把任意元素上移 / 下移后记录）：元素键列表，如 "b:0"（第 0 个正文块）、
    /// "f:0"（第 0 张插图）、"embed"、"r:0"（第 0 张揭示卡）、"x:table"（页级整件元素）。
    /// 空 = 按默认渲染顺序。
    /// </summary>
    public List<string> Layout { get; set; } = [];

    /// <summary>
    /// 页面布局模式（实验）：空 / flow = 默认流式排版；canvas = 各元素按 canvasPos 的百分比矩形自由定位。
    /// </summary>
    public string LayoutMode { get; set; } = "";

    /// <summary>
    /// 自由画布模式（实验）：页面元素键 → 页面百分比矩形位置。键与 s.layout 同一套：
    /// "b:0" / "f:0" / "r:0" / "x:items" / "embed" / "widget" / "task"，并排图组为 "b:0+f:0" 等。
    /// </summary>
    public Dictionary<string, WholeCanvasBox> CanvasPos { get; set; } = [];

    /// <summary>
    /// 自由画布元素（编辑器「插入 → 自由图形」）：按页面宽高百分比自由定位的矩形 / 圆角矩形 /
    /// 椭圆 / 直线 / 箭头 / 文本框；支持拖动、缩放、旋转与对齐吸附，可设显示步号。
    /// </summary>
    public List<WholeFreeElement> Free { get; set; } = [];

    /// <summary>
    /// 页型（nova.wholelesson/5）：cover / demo / compare / predict / drag-sort / define /
    /// practice / layered / summary / homework / generic。
    /// </summary>
    public string? Type { get; set; }

    /// <summary>学生这一页要做什么（动手 / 动口）。空字符串视为纯展示页。</summary>
    public string Do { get; set; } = "";
    /// <summary>揭示闸门：答案 / 解答按步揭示，页面初始不出现结论。</summary>
    [JsonConverter(typeof(LenientRevealListConverter))]
    public List<WholeReveal> Reveal { get; set; } = [];
    /// <summary>核心页：不可删。</summary>
    public bool Core { get; set; }
    /// <summary>删减顺序：1 最先删，0 表示不在删减序列里。</summary>
    public int Cut { get; set; }

    /// <summary>本页预计用时（分钟）。0 表示未标注，由规划或校验补。</summary>
    public double Minutes { get; set; }

    /// <summary>define 页重点框的标题（引入 / 方法 / 情境 / 类比…，空 = 「定义」）。</summary>
    public string BoxCaption { get; set; } = "";

    /// <summary>步骤时间线的总步数：页面元素按步显示（见 DeckPlan.CompileSteps）。</summary>
    public int StepCount { get; set; }

    /// <summary>页级交互件作为一步出现的步号（0 = 交互件不进步线，常显）。</summary>
    public int WidgetStep { get; set; }

    /// <summary>页级交互件：拖拽分类（唯一保留的动作卡片）。没有就按普通内容页渲染。</summary>
    public WholeWidget? Widget { get; set; }

    /// <summary>页级插图（教材原图）：随题干并排或上下，图片已内嵌为 data URI。</summary>
    public List<WholeFigure> Figures { get; set; } = [];

    /// <summary>
    /// 外部教具「包间」（YAML `embed`）：构建期把自包含 HTML 读进 <see cref="WholeEmbed.Html"/>，
    /// 播放时装进 sandbox iframe（srcdoc），课件仍是单文件、断网可用。
    /// </summary>
    public WholeEmbed? Embed { get; set; }

    /// <summary>
    /// 并列条目（YAML `items`）：题组 / 多问 / 分层题的 5 道题，渲染成 grid 列表（悬挂缩进）。
    /// 语法 `标签｜正文`（全角竖线），标签做成徽章；一次性显示，不参与揭示。
    /// </summary>
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Items { get; set; } = [];

    /// <summary>
    /// 对比卡（YAML `compare`，恰好 2 张）：两张卡并排、中间一个 VS。
    /// 变体 A 用 body + formula（方法对比）；变体 B 用 rows + result + verdict（对错验证）。
    /// </summary>
    public List<WholeCompareCard> Compare { get; set; } = [];

    /// <summary>对比页底部的结论条（YAML `footer`）：一句话点出两张卡的差别。</summary>
    public string Footer { get; set; } = "";

    /// <summary>
    /// 流程条（YAML `steps`，灵犀《steps 流水线实现规格》）：2–8 步的先后流程。
    /// 2–3 步横向卡片 + →；4–8 步纵向四列行，最后一行变绿。
    /// </summary>
    public List<WholeStep> Steps { get; set; } = [];

    /// <summary>流程条布局：horizontal / vertical；空 = 按步数自动（≤3 横、≥4 纵）。</summary>
    public string StepsLayout { get; set; } = "";

    /// <summary>流程条作为一个步骤出现的步号（0 = 不占步）。</summary>
    public int StepsStep { get; set; }

    /// <summary>流程条的块级字号 / 字体（编辑器里改）。</summary>
    public double StepsScale { get; set; } = 1.0;
    public string StepsFont { get; set; } = "";

    /// <summary>
    /// 并列条目 / 对比卡 / 结论条的步号（0 = 不占步，进来就显示）。
    /// 与块同一套时间线：>0 时按「下一步」出现，编辑器里点角标可改。
    /// </summary>
    public int ItemsStep { get; set; }
    public int CompareStep { get; set; }
    public int FooterStep { get; set; }

    /// <summary>这三样东西的块级字号 / 字体（编辑器里 A−A＋ / 字体下拉改的，1.0 = 默认）。</summary>
    public double ItemsScale { get; set; } = 1.0;
    public string ItemsFont { get; set; } = "";
    public double CompareScale { get; set; } = 1.0;
    public string CompareFont { get; set; } = "";
    public double FooterScale { get; set; } = 1.0;
    public string FooterFont { get; set; } = "";

    /// <summary>
    /// 分配律展开（YAML `distribute`，灵犀《distribute 字段规范》）：括号前的因数同时乘进括号内每一项。
    /// 三行纵向 grid（原式 / ↓ / 结果），逐项对齐；`Animate = "B"` 时播放脉冲 + 落位动画。
    /// </summary>
    public WholeDistribute? Distribute { get; set; }
    /// <summary>分配律展开作为一个步骤出现的步号（0 = 不占步）。</summary>
    public int DistributeStep { get; set; }
    public double DistributeScale { get; set; } = 1.0;
    public string DistributeFont { get; set; } = "";

    /// <summary>
    /// 易错对比卡（YAML `errorPair`）：正确 / 错误并排，只高亮变号的那一处。
    /// 排在揭示之后（讲完解答才「关闭」错误），一步整件出现。
    /// </summary>
    public WholeErrorPair? ErrorPair { get; set; }
    /// <summary>易错对比卡作为一个步骤出现的步号（0 = 不占步）。</summary>
    public int ErrorPairStep { get; set; }
    /// <summary>易错对比卡的块级字号 / 字体（编辑器 A−A＋ / 字体下拉；1.0 = 默认）。</summary>
    public double ErrorPairScale { get; set; } = 1.0;
    public string ErrorPairFont { get; set; } = "";

    /// <summary>
    /// 移项搬家图（YAML `moveVisual`，灵犀《Nova-移项搬家图规范》）：上下两行方程 + 交叉箭头 +
    /// 定义黄框 + 依据绿条。静态、不飞；有它时不再渲染 reveals（搬家图替代文字描述）。
    /// </summary>
    public WholeMoveVisual? MoveVisual { get; set; }
    /// <summary>搬家图作为一个步骤出现的步号（0 = 不占步）。</summary>
    public int MoveVisualStep { get; set; }

    /// <summary>
    /// 卡片网格（YAML `cardGrid`，灵犀《Nova-卡片网格cardGrid规范》）：1~8 张卡自动布局
    /// （1 居中 / 2 横排 / 3 三栏 / 4 两行两列 / 5–6 三列 / 7–8 四列），卡片是原语、布局由容器管。
    /// </summary>
    public List<WholeCompareCard> CardGrid { get; set; } = [];

    /// <summary>卡片网格是否对立（仅 2 卡时有效）：true 时中间加 VS，等价于对比卡。</summary>
    public bool CardGridVs { get; set; }

    /// <summary>
    /// 卡片网格逐卡揭示：true 时每张卡各占一拍（按 ①②③④ 顺序一张一张出现），
    /// false（默认）= 整组一次出现。步号从 <see cref="CardGridStep"/> 起依次往后排。
    /// </summary>
    public bool CardGridEach { get; set; }

    /// <summary>卡片网格作为一个步骤出现的步号（0 = 不占步）；整组占 1 拍。</summary>
    public int CardGridStep { get; set; }

    /// <summary>卡片网格的块级字号 / 字体（编辑器 A−A＋ / 字体下拉；1.0 = 默认）。</summary>
    public double CardGridScale { get; set; } = 1.0;
    public string CardGridFont { get; set; } = "";

    /// <summary>
    /// 表格（YAML `table`，灵犀《Nova-table 表格元素规范》）：读表题 / 探究记录单 / 三量关系 /
    /// 统计表 / 双层表头；表格是题干的一部分，排在正文之后、其它页级元素之前，整件占 1 拍。
    /// </summary>
    public WholeTable? Table { get; set; }

    /// <summary>表格作为一个步骤出现的步号（0 = 不占步）。</summary>
    public int TableStep { get; set; }

    public double TableScale { get; set; } = 1.0;
    public string TableFont { get; set; } = "";

    /// <summary>
    /// 渲染器插件数据（`renderers/` 里的实验组件，如 journey 行程图）：键 = 插件 type，值 = 插件原始数据。
    /// 用 [JsonExtensionData] 直接落在 D 的页对象上（`s.journey`），编辑器与保存往返都不用改。
    /// 步号 / 字号 / 字体也放在这里（`journeyStep` / `journeyScale` / `journeyFont`），由注册表按约定读写。
    /// </summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>取某个插件的原始数据（没有 / 不是对象返回 null）。</summary>
    public JsonElement? PluginData(string type)
        => Extra is not null && Extra.TryGetValue(type, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    public void SetPlugin(string type, JsonElement data)
    {
        Extra ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        Extra[type] = data;
    }

    public int GetPluginStep(string type)
        => Extra is not null && Extra.TryGetValue(type + "Step", out var v) &&
           v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    public void SetPluginStep(string type, int step)
    {
        Extra ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        Extra[type + "Step"] = JsonSerializer.SerializeToElement(step);
    }

    public double GetPluginScale(string type)
        => Extra is not null && Extra.TryGetValue(type + "Scale", out var v) &&
           v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? Math.Clamp(d, 0.6, 2) : 1.0;

    public string GetPluginFont(string type)
        => Extra is not null && Extra.TryGetValue(type + "Font", out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "").Trim() : "";

    /// <summary>本页携带的插件 type（按注册表顺序）。</summary>
    public IEnumerable<string> PluginTypes
        => RendererPlugins.All.Where(p => PluginData(p.Type) is not null).Select(p => p.Type);

    /// <summary>
    /// 旧字段名迁移（manifest 的 `aliases`，如 `segment` → `journey`）：把数据 / 步号 / 字号 / 字体
    /// 搬到新 type 上。已有新数据时不覆盖。返回搬动的条数。
    /// </summary>
    public int NormalizePluginAliases()
    {
        if (Extra is null || Extra.Count == 0 || RendererPlugins.Aliases.Count == 0) return 0;
        var moved = 0;
        foreach (var (from, to) in RendererPlugins.Aliases)
        {
            if (from.Length == 0 || to.Length == 0 || from == to) continue;
            foreach (var suffix in new[] { "", "Step", "Scale", "Font" })
            {
                var src = from + suffix;
                var dst = to + suffix;
                if (!Extra.TryGetValue(src, out var v)) continue;
                if (!Extra.ContainsKey(dst)) Extra[dst] = v;
                Extra.Remove(src);
                moved++;
            }
        }
        return moved;
    }
}

/// <summary>
/// 对比卡的一张（灵犀《对比卡最小实现》）：head + mark 是标题行，tag 是标题下的胶囊，
/// body 或 rows 二选一（rows 优先），formula 贴底当公式条，result / verdict 是验证结论。
/// tone 决定整卡配色：blue / green / red / amber。
/// </summary>
public sealed class WholeCompareCard
{
    public string Head { get; set; } = "";
    /// <summary>圆形徽章里的单个字符：① ② ✗ ✓。</summary>
    public string Mark { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Tone { get; set; } = "blue";
    public string Body { get; set; } = "";
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Rows { get; set; } = [];
    public string Formula { get; set; } = "";
    public string Result { get; set; } = "";
    public string Verdict { get; set; } = "";

    /// <summary>
    /// 卡片小图（可选）：页级 geo 的静态子集，画在 head 之下、body 之上。
    /// 判断题「看图判断」用；恒为全画，不支持 anim / step / duration。
    /// </summary>
    public WholeCardGeo? Geo { get; set; }
}

/// <summary>
/// 卡片小图：结构与页级 geo 同构（caption / objects / shapes / marks），但只收静态子集。
/// objects 只许 point + 字面 x/y；shapes / marks 的白名单见 DeckPlan.Check。
/// Anim / Duration 只为校验保留（写了会被 Check 报错），渲染端一律忽略。
/// </summary>
public sealed class WholeCardGeo
{
    public string Caption { get; set; } = "";
    public List<GeoObject> Objects { get; set; } = [];
    public List<GeoShape> Shapes { get; set; } = [];
    public List<GeoMark> Marks { get; set; } = [];
    public string Anim { get; set; } = "";
    public double Duration { get; set; }
}

/// <summary>
/// 表格（YAML `table`，灵犀《Nova-table 表格元素规范》）：caption 表题 / head 表头（1–2 行）/
/// rows 数据行（1–8 行）/ align 列对齐 / highlight 高亮 / note 脚注。
/// 单元格统一是字符串；只有表头可以写 `{ t, span }` 跨列。
/// </summary>
public sealed class WholeTable
{
    public string Caption { get; set; } = "";
    [JsonConverter(typeof(LenientTableRowListConverter))]
    public List<List<WholeTableCell>> Head { get; set; } = [];
    [JsonConverter(typeof(LenientTableRowListConverter))]
    public List<List<WholeTableCell>> Rows { get; set; } = [];
    /// <summary>列对齐：left / center / right；空 = 首列 left、其余 center。</summary>
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Align { get; set; } = [];
    public WholeTableHighlight Highlight { get; set; } = new();
    public string Note { get; set; } = "";
}

/// <summary>表格的一个单元格：t 是文字（可含 `\( … \)`），span 只在表头里用于跨列。</summary>
[JsonConverter(typeof(LenientTableCellConverter))]
public sealed class WholeTableCell
{
    public string T { get; set; } = "";
    public int Span { get; set; } = 1;
}

/// <summary>高亮（都是 1 基，不含表头）：rows 整行 / cols 整列 / cells "行-列" 单格。</summary>
public sealed class WholeTableHighlight
{
    [JsonConverter(typeof(LenientIntListConverter))]
    public List<int> Rows { get; set; } = [];
    [JsonConverter(typeof(LenientIntListConverter))]
    public List<int> Cols { get; set; } = [];
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Cells { get; set; } = [];
}

/// <summary>宽容读取整数列表（模型可能写 ["1","2"] 或 1）。</summary>
public sealed class LenientIntListConverter : JsonConverter<List<int>>
{
    public override List<int> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var list = new List<int>();
        if (reader.TokenType == JsonTokenType.Null) return list;
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            var one = ReadInt(ref reader);
            if (one > 0) list.Add(one);
            return list;
        }
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            var v = ReadInt(ref reader);
            if (v > 0) list.Add(v);
        }
        return list;
    }

    private static int ReadInt(ref Utf8JsonReader reader) => reader.TokenType switch
    {
        JsonTokenType.Number => reader.TryGetInt32(out var i) ? i : (int)Math.Round(reader.GetDouble()),
        JsonTokenType.String => int.TryParse(reader.GetString(), out var p) ? p : 0,
        _ => 0,
    };

    public override void Write(Utf8JsonWriter writer, List<int> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var i in value) writer.WriteNumberValue(i);
        writer.WriteEndArray();
    }
}

/// <summary>
/// 宽容读取一个单元格：字符串 / 数字 / `{t, span}`（也认 text / content）。写回时 span≤1 写字符串，
/// 跨列才写对象——YAML 与模型输出两种写法都能进，编辑器存盘也不会突然变形。
/// </summary>
public sealed class LenientTableCellConverter : JsonConverter<WholeTableCell>
{
    public override WholeTableCell Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return new WholeTableCell { T = reader.GetString() ?? "" };
        if (reader.TokenType == JsonTokenType.Number)
            return new WholeTableCell { T = reader.TryGetInt64(out var l) ? l.ToString() : reader.GetDouble().ToString("0.####") };
        if (reader.TokenType == JsonTokenType.True || reader.TokenType == JsonTokenType.False)
            return new WholeTableCell { T = reader.GetBoolean() ? "true" : "false" };
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return new WholeTableCell();
        }
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        var text = "";
        foreach (var key in new[] { "t", "text", "content", "value", "label" })
            if (root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
            {
                text = v.GetString() ?? "";
                break;
            }
        var span = 1;
        if (root.TryGetProperty("span", out var sp))
            span = sp.ValueKind == JsonValueKind.Number ? sp.GetInt32() : int.TryParse(sp.GetString(), out var p) ? p : 1;
        return new WholeTableCell { T = text, Span = Math.Clamp(span, 1, 7) };
    }

    public override void Write(Utf8JsonWriter writer, WholeTableCell value, JsonSerializerOptions options)
    {
        var t = value?.T ?? "";
        var span = value?.Span ?? 1;
        if (span <= 1) { writer.WriteStringValue(t); return; }
        writer.WriteStartObject();
        writer.WriteString("t", t);
        writer.WriteNumber("span", span);
        writer.WriteEndObject();
    }
}

/// <summary>
/// 宽容读取表格的行：标准是二维数组；模型也可能把一行写成 `"a｜b｜c"` 字符串，
/// 这里按全角 / 半角竖线拆成单元格，避免整张表被判成「没写出来」。
/// </summary>
public sealed class LenientTableRowListConverter : JsonConverter<List<List<WholeTableCell>>>
{
    public override List<List<WholeTableCell>> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var rows = new List<List<WholeTableCell>>();
        if (reader.TokenType == JsonTokenType.Null) return rows;
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return rows;
        }
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.StartArray)
            {
                var row = new List<WholeTableCell>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    row.Add(JsonSerializer.Deserialize<WholeTableCell>(ref reader, options) ?? new WholeTableCell());
                rows.Add(row);
            }
            else if (reader.TokenType == JsonTokenType.String)
            {
                rows.Add((reader.GetString() ?? "")
                    .Split(['｜', '|'], StringSplitOptions.None)
                    .Select(x => new WholeTableCell { T = x.Trim() }).ToList());
            }
            else reader.Skip();
        }
        return rows;
    }

    public override void Write(Utf8JsonWriter writer, List<List<WholeTableCell>> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var row in value)
        {
            writer.WriteStartArray();
            foreach (var cell in row)
                JsonSerializer.Serialize(writer, cell ?? new WholeTableCell(), options);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
    }
}

/// <summary>
/// 易错对比卡（YAML `errorPair`，灵犀《Nova-易错对比卡规范》）：把学生最容易错的那一步，
/// 正确式 / 错误式并排等高摆出来，只高亮「变的那一处符号」，各配一句错因，底部压一句铁律。
/// 只在「符号型 / 变号型」易错上用；反例静态、必带 ✗，讲完要「关闭」（点明这是错的）。
/// </summary>
public sealed class WholeErrorPair
{
    /// <summary>卡片上方的一句追问（可空），例如「哪一处符号变了？为什么？」。</summary>
    public string Question { get; set; } = "";
    /// <summary>正确一侧（左、绿、✓）。</summary>
    public WholeErrorPairSide? Right { get; set; }
    /// <summary>典型错误一侧（右、红、✗）。</summary>
    public WholeErrorPairSide? Wrong { get; set; }
    /// <summary>底部一句铁律（红底竖条），例如「移项必须变号」。</summary>
    public string Foot { get; set; } = "";
}

/// <summary>易错对比卡的一侧：head 是标题，body 是这一步的式子（自带 `\( … \)`），
/// why 是一句错因 / 正因，hl 是要精确高亮的原文子串（匹配不到就整段不高亮）。</summary>
public sealed class WholeErrorPairSide
{
    public string Head { get; set; } = "";
    public string Body { get; set; } = "";
    public string Why { get; set; } = "";
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Hl { get; set; } = [];
}

/// <summary>
/// 移项搬家图（灵犀《Nova-移项搬家图规范》）：before / after 是上下两行方程（纯文本 +
/// `{id}…{/id}` 标记要连线的项，含符号），moves 描述每条箭头（id + tone），
/// definition 是定义黄框（支持 `**加粗**`），basis 是依据绿条。
/// </summary>
public sealed class WholeMoveVisual
{
    public string Before { get; set; } = "";
    public string After { get; set; } = "";
    public List<WholeMove> Moves { get; set; } = [];
    public string Definition { get; set; } = "";
    public string Basis { get; set; } = "";
}

/// <summary>搬家图里一条搬运关系：id 对应 before/after 里的 `{id}…{/id}`，tone = hot（红）/ accent（蓝）。</summary>
public sealed class WholeMove
{
    public string Id { get; set; } = "";
    public string Tone { get; set; } = "hot";
}

/// <summary>
/// 流程条的一步（YAML `steps` 的一项）：label 是编号胶囊（留空自动 第一步 / ①），
/// title 是动作名（≤12 字），formula 是这一步的式子，result 只在横向显示（原式 ↓ 结果），
/// note 是依据 / 说明（≤40 字，纵向右列放不下 10 字以上会折行）。
/// </summary>
public sealed class WholeStep
{
    public string Label { get; set; } = "";
    public string Title { get; set; } = "";
    public string Formula { get; set; } = "";
    public string Result { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <summary>
/// 分配律展开（YAML `distribute`）：factor 是括号前的因数，terms 是括号内的每一项（2–4 项）。
/// before + after 自带 `\( … \)`；changed = 这一项要变号（整列红色强调）。
/// Animate 空 = 静态；"B" = 脉冲 + 落位动画（灵犀《distribute 动画规范》）。
/// </summary>
public sealed class WholeDistribute
{
    public string Animate { get; set; } = "";
    public string Factor { get; set; } = "";
    public List<WholeDistributeTerm> Terms { get; set; } = [];
    public string Note { get; set; } = "";
}

/// <summary>分配律展开的一项：before = 括号内的原项，after = 乘开后的结果。</summary>
public sealed class WholeDistributeTerm
{
    public string Before { get; set; } = "";
    public string After { get; set; } = "";
    public bool Changed { get; set; }
}

/// <summary>一条揭示：content = 揭示出来的定义 / 结论 / 解答（一行一条，按步揭示）。</summary>
public sealed class WholeReveal
{
    public string Content { get; set; } = "";
    /// <summary>
    /// 这条揭示对应的题干对象（来自 YAML 的 `reveals: [{on, text}]`）。
    /// 非空时校验器要求它能在本页题干 / 卡片里找到；`*` 表示通用结论，不绑定对象。
    /// </summary>
    public string On { get; set; } = "";
    /// <summary>步骤时间线里的第几步。</summary>
    public int Step { get; set; }
    /// <summary>块级字号缩放（编辑器里 A−A＋ 改的，1.0 = 默认）。</summary>
    public double Scale { get; set; } = 1.0;
    /// <summary>块级字体（空 = 跟随页面默认字体）。</summary>
    public string Font { get; set; } = "";
    /// <summary>整条揭示的文字颜色：hot / ok / accent / kw / box / ink（空 = 默认墨色）。</summary>
    public string Color { get; set; } = "";
}

/// <summary>
/// 页级插图（来自 YAML 的 figures）：教材原图与题干并排或上下摆放。
/// <see cref="Data"/> 是装配时读文件生成的 data URI——课件始终是单文件，换电脑 / 一体机不用带图片目录。
/// </summary>
public sealed class WholeFigure
{
    public string Id { get; set; } = "";
    /// <summary>原始相对路径（相对 lesson.yaml 所在目录），用于报错与溯源。</summary>
    public string Src { get; set; } = "";
    /// <summary>data:image/...;base64,...；空 = 缺图（校验器会报）。</summary>
    public string Data { get; set; } = "";
    /// <summary>图注，居中显示，与教材一字不差。</summary>
    public string Caption { get; set; } = "";
    /// <summary>挂到题干里的哪一句（可选）：命中才与那一问并排；仅用于校验。</summary>
    public string Anchor { get; set; } = "";
    /// <summary>right / left / top / bottom。</summary>
    public string Layout { get; set; } = "right";
    /// <summary>占正文宽度比例（0.15–0.45）。</summary>
    public double Width { get; set; } = 0.3;
    public string Alt { get; set; } = "";
    /// <summary>显示步号（节拍）：0 / 1 = 进页即显示（默认），>1 = 到该步才出现；编辑器里可改。</summary>
    public int Step { get; set; }
    /// <summary>上下移动后的插入位置：-2 = 自动（默认）；-1 = 最前（第一个内容块之前）；N = 第 N 个内容块之后（0 基）。</summary>
    public int AfterBlock { get; set; } = -2;
}

/// <summary>
/// 外部教具「包间」：一份自包含 HTML（3D / 仿真 / 互动演示）在构建期被读进 <see cref="Html"/>，
/// 随页面数据下发，播放端装进 sandbox iframe（srcdoc 赋值）。课件始终是单文件、断网可用。
/// </summary>
public sealed class WholeEmbed
{
    /// <summary>原始相对路径（相对 lesson.yaml 所在目录），用于报错与溯源。</summary>
    public string Src { get; set; } = "";
    /// <summary>装配时读入的 HTML 正文；空 = 缺文件 / 未装配（校验器会报，播放端显示 alt 兜底）。</summary>
    public string Html { get; set; } = "";
    /// <summary>这份教具正文是从哪个目录读的：播放时按它读回最新版本，教具改了课件就自动跟着变。</summary>
    public string BaseDir { get; set; } = "";
    /// <summary>包间图注（显示在下方 / 编辑器工具条上）。</summary>
    public string Caption { get; set; } = "";
    /// <summary>bottom / top / right / left（默认 bottom：题干下整行，给教具最大视窗）。</summary>
    public string Layout { get; set; } = "bottom";
    /// <summary>占剩余内容区高度的比例 0.25–1；0 = 占满剩余空间。</summary>
    public double Height { get; set; }
    /// <summary>读屏 / 加载失败兜底文字。</summary>
    public string Alt { get; set; } = "";
    /// <summary>显示步号（节拍）：0 / 1 = 进页即显示（默认），>1 = 到该步才出现；编辑器里可改。</summary>
    public int Step { get; set; }
    /// <summary>上下移动后的插入位置：-2 = 自动（默认）；-1 = 最前（第一个内容块之前）；N = 第 N 个内容块之后（0 基）。</summary>
    public int AfterBlock { get; set; } = -2;
}

/// <summary>页级交互件：只保留「拖拽分类」。bins 是筐，items 的 bin 是正确筐下标（0 起，-1 = 放哪个都算对）。</summary>
public sealed class WholeWidget
{
    public string Kind { get; set; } = "";
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Bins { get; set; } = [];
    [JsonConverter(typeof(LenientWidgetItemListConverter))]
    public List<WholeWidgetItem> Items { get; set; } = [];
    // ── slider（滑块探究件）：一个自变量 + 若干因变量读数 + 一句不变量结论 ──
    public string Label { get; set; } = "";
    public double Min { get; set; }
    public double Max { get; set; }
    public double Step { get; set; } = 1;
    public double Initial { get; set; }
    public string Unit { get; set; } = "";
    public List<WholeSliderReadout> Readouts { get; set; } = [];
    /// <summary>不变量结论（≤40 字）：装配时并入揭示，走揭示闸门。</summary>
    public string Foot { get; set; } = "";
}

/// <summary>滑块读数：expr 只允许 k±v / v±k / k×v 三种一元式（v = 滑块值），防注入。</summary>
public sealed class WholeSliderReadout
{
    public string Label { get; set; } = "";
    public string Expr { get; set; } = "";
}

/// <summary>拖拽卡：text 是卡面，bin 是正确筐下标（-1 表示未知，放哪个筐都算对）。</summary>
public sealed class WholeWidgetItem
{
    public string Text { get; set; } = "";
    public int Bin { get; set; } = -1;
}

/// <summary>
/// 宽容读取字符串列表：模型常把 items 写成 <c>[{"text": "…"}]</c>、数字或单字符串，
/// 直接反序列化会抛 JsonException，把整页判成「没写出来」。这里统一转成文本：
/// 对象取 text / content / value / label / title，数字与布尔转字符串，null 跳过。
/// </summary>
/// <summary>标量宽容读成字符串：yaml 里 deg: 90 是数字、deg: v 是字符串，统一收（orbit 角度算式用）。</summary>
public class LenientStringConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString() ?? "",
            JsonTokenType.Number => reader.TryGetInt64(out var l) ? l.ToString() : reader.GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture),
            JsonTokenType.True => "true",
            JsonTokenType.False => "false",
            _ => "",
        };
    }
    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}

public class LenientStringListConverter : JsonConverter<List<string>>
{
    // 保留空串：几何 labels 里的 '' 表示「这一位不标字母」，丢了就会被自动补上点名
    private readonly bool _keepBlank;
    public LenientStringListConverter() { }
    protected LenientStringListConverter(bool keepBlank) => _keepBlank = keepBlank;

    public override List<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var list = new List<string>();
        if (reader.TokenType == JsonTokenType.Null) return list;
        if (reader.TokenType == JsonTokenType.String)
        {
            var only = reader.GetString() ?? "";
            if (_keepBlank || !string.IsNullOrWhiteSpace(only)) list.Add(only);
            return list;
        }
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            var one = ReadScalar(ref reader);
            if (_keepBlank || one.Length > 0) list.Add(one);
            return list;
        }
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.StartObject)
            {
                using var doc = JsonDocument.ParseValue(ref reader);
                var text = "";
                foreach (var key in new[] { "text", "content", "value", "label", "title", "item" })
                    if (doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                    {
                        text = v.GetString() ?? "";
                        break;
                    }
                if (text.Length == 0 && doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var first = doc.RootElement.EnumerateObject()
                        .FirstOrDefault(p => p.Value.ValueKind == JsonValueKind.String);
                    if (first.Value.ValueKind == JsonValueKind.String) text = first.Value.GetString() ?? "";
                }
                if (_keepBlank || !string.IsNullOrWhiteSpace(text)) list.Add(text);
                continue;
            }
            var item = ReadScalar(ref reader);
            if (_keepBlank || !string.IsNullOrWhiteSpace(item)) list.Add(item);
        }
        return list;
    }

    private static string ReadScalar(ref Utf8JsonReader reader) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString() ?? "",
        JsonTokenType.Number => reader.TryGetInt64(out var l)
            ? l.ToString()
            : reader.GetDouble().ToString("0.####"),
        JsonTokenType.True => "true",
        JsonTokenType.False => "false",
        _ => "",
    };

    public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var s in value) writer.WriteStringValue(s ?? "");
        writer.WriteEndArray();
    }
}

/// <summary>几何 labels 专用：和 LenientStringListConverter 一样宽容，但保留空串（'' = 这一位不标字母）。</summary>
public sealed class LenientLabelListConverter : LenientStringListConverter
{
    public LenientLabelListConverter() : base(keepBlank: true) { }
}

/// <summary>宽容读取揭示列表：模型常把 reveal 写成字符串数组，直接反序列化会丢掉整页。</summary>
public sealed class LenientRevealListConverter : JsonConverter<List<WholeReveal>>
{
    // 模型输出是 camelCase（content / scale / font），这里按不区分大小写读
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };

    public override List<WholeReveal> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var list = new List<WholeReveal>();
        if (reader.TokenType == JsonTokenType.String)
        {
            list.Add(new WholeReveal { Content = reader.GetString() ?? "" });
            return list;
        }
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return list;
        }
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                var s = reader.GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(new WholeReveal { Content = s });
            }
            else if (reader.TokenType == JsonTokenType.StartObject)
            {
                var r = JsonSerializer.Deserialize<WholeReveal>(ref reader, ReadOpts);
                if (r is not null && !string.IsNullOrWhiteSpace(r.Content)) list.Add(r);
            }
            else reader.Skip();
        }
        return list;
    }

    public override void Write(Utf8JsonWriter writer, List<WholeReveal> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var r in value) JsonSerializer.Serialize(writer, r, options);
        writer.WriteEndArray();
    }
}

/// <summary>宽容读取拖拽卡：模型写字符串数组时按「未定筐」收下，不让整页作废。</summary>
public sealed class LenientWidgetItemListConverter : JsonConverter<List<WholeWidgetItem>>
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };

    public override List<WholeWidgetItem> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var list = new List<WholeWidgetItem>();
        if (reader.TokenType == JsonTokenType.String)
        {
            list.Add(new WholeWidgetItem { Text = reader.GetString() ?? "" });
            return list;
        }
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return list;
        }
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                var s = reader.GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(new WholeWidgetItem { Text = s });
            }
            else if (reader.TokenType == JsonTokenType.StartObject)
            {
                var it = JsonSerializer.Deserialize<WholeWidgetItem>(ref reader, ReadOpts);
                if (it is not null && !string.IsNullOrWhiteSpace(it.Text)) list.Add(it);
            }
            else reader.Skip();
        }
        return list;
    }

    public override void Write(Utf8JsonWriter writer, List<WholeWidgetItem> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var it in value) JsonSerializer.Serialize(writer, it, options);
        writer.WriteEndArray();
    }
}

/// <summary>
/// 页面元素在页面里的百分比矩形位置（自由画布）：左上角 X/Y，宽 W，高 H，均为 0–100；
/// Rot 旋转角度（度，-180–180）、Z 层级（越大越靠上）、Locked 锁定后编辑器不可拖动。
/// </summary>
public sealed class WholeCanvasBox
{
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; } = 100;
    public double H { get; set; } = 100;
    public double Rot { get; set; }
    public int Z { get; set; }
    public bool Locked { get; set; }
}

public sealed class WholeBlock
{
    /// <summary>text / box / image / video / audio / problem / geo（几何图）。</summary>
    public string Type { get; set; } = "text";
    /// <summary>text 的版式：para / lead / bullets。</summary>
    public string Style { get; set; } = "bullets";
    public string Text { get; set; } = "";
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Items { get; set; } = [];
    /// <summary>题号角标（例 5、变式 2）。</summary>
    public string Badge { get; set; } = "";
    /// <summary>重点框标题 / 图片说明 / 音视频说明 / 几何图说明。</summary>
    public string Caption { get; set; } = "";
    /// <summary>图片 / 视频 / 音频地址（http(s) 或相对路径）。</summary>
    public string Src { get; set; } = "";

    /// <summary>几何图元（type=geo 时用）：点 / 线 / 圆 / 多边形 / 坐标系 / 数轴 / 函数曲线。</summary>
    public List<GeoShape> Shapes { get; set; } = [];
    /// <summary>几何标注（type=geo 时用）：直角、角、等长刻线。</summary>
    public List<GeoMark> Marks { get; set; } = [];
    /// <summary>构造点（type=geo 时用）：中点 / 垂足 / 交点由关系求解，图元按名字引用，不写死坐标。</summary>
    public List<GeoObject> Objects { get; set; } = [];

    /// <summary>几何动画（type=geo 时用）：point = 点动成线 / line = 线动成面 / plane = 面动成体（空 = 静态图）。</summary>
    public string Anim { get; set; } = "";
    /// <summary>动画时长（毫秒，500–10000，默认 3000）。</summary>
    public double Duration { get; set; }
    /// <summary>plane 动画的预设：rect-rotate-cylinder / right-triangle-rotate-cone / trapezoid-rotate-frustum / semicircle-rotate-sphere。</summary>
    public string Preset { get; set; } = "";
    /// <summary>plane 动画的底面半径 / 球半径（相对单位）。</summary>
    public double R { get; set; }
    /// <summary>plane 动画的高（相对单位）。</summary>
    public double H { get; set; }
    /// <summary>圆台的上底半径 r1 / 下底半径 r2（相对单位）。</summary>
    public double R1 { get; set; }
    public double R2 { get; set; }
    /// <summary>rotate 动画的扫过角度（度，1–360）：180=平角、360=周角。angle 是它的同义别名（原型写法）。</summary>
    public int Sweep { get; set; }
    public int Angle { get; set; }
    /// <summary>rotate 终止射线的标签（如 B）；imageLabels 是家族化原型的别名（取第一个）。</summary>
    public string EndLabel { get; set; } = "";
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> ImageLabels { get; set; } = [];
    /// <summary>
    /// reflect（轴对称 / 折纸）动画的对称轴 = 折痕：两个构造点名，如 [O, C]。
    /// 被翻折的射线沿轴镜像到另一侧；轴是角平分线时，终帧正好与目标射线重合。
    /// </summary>
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Axis { get; set; } = [];
    /// <summary>
    /// reflect 折哪一侧：点名（折含该点的那侧）/ both（两侧都折）/ +1 / -1；空 = 自动。
    /// 折痕把多边形切成两块，只有选中的那块绕折痕转，另一块留在原位。
    /// </summary>
    public string Side { get; set; } = "";
    /// <summary>reflect 折多少度：180 = 平贴到另一侧（默认），90 = 立起（帐篷 / 二面角），1–180。
    /// 不叫 Angle：那个名字已是 rotate 的 sweep 别名。</summary>
    public double FoldAngle { get; set; }
    /// <summary>reflect 是否高亮「折过去的部分」与「不动部分」的重叠区域（求重叠面积题）。</summary>
    public bool Overlap { get; set; }
    /// <summary>net（立体展开图）：cube = 正方体（11 种净图），cuboid = 长方体（54 种，按 dims 枚举）。</summary>
    public string Net { get; set; } = "";
    /// <summary>长方体三边长（net=cuboid 时用）；cube 忽略。</summary>
    [JsonPropertyName("dims")]
    public List<double> NetDims { get; set; } = [];
    /// <summary>第几种净图（0 起；cube 0–10，cuboid 0–53）。</summary>
    [JsonPropertyName("which")]
    public int NetWhich { get; set; }
    /// <summary>net 播放方向：fold = 展开图折成立体（默认），unfold = 立体拆成展开图。</summary>
    [JsonPropertyName("mode")]
    public string NetMode { get; set; } = "";
    /// <summary>
    /// 任意 6 格展开图（net / stack）：cells = 6 个四点多边形，每点 [x,y]（坐标 0–100）。
    /// 给了 cells 就不再依赖 which：Nova 自动识别相邻边当铰链、逐面折 90°（合法成体 / 非法重叠）；
    /// stack 模式按 cells 顺序一格一格折 180° 叠回（直条/田字/凹字反例）。
    /// </summary>
    [JsonPropertyName("cells")]
    public List<List<List<double>>> Cells { get; set; } = [];
    /// <summary>reflect 折痕的推导给法（与 axis 二选一）：垂直平分线 / 把某顶点折到某边上。</summary>
    public WholeCrease? Crease { get; set; }
    /// <summary>spin / dilate 的中心（点名）。</summary>
    public string Center { get; set; } = "";
    /// <summary>translate 向量（版面单位）；写了 from/to 时以两点差为准。</summary>
    public double Dx { get; set; }
    public double Dy { get; set; }
    /// <summary>translate 向量的起点 / 终点（点名，优先于 dx/dy）。</summary>
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    /// <summary>dilate 的比 k（可负 = 反向位似；0 非法）。</summary>
    public double K { get; set; }

    /// <summary>步骤时间线里的第几步（0 = 不参与逐步显示，始终可见）。</summary>
    public int Step { get; set; }

    /// <summary>块级字号倍率（编辑器 A−/A＋），1 = 默认。</summary>
    public double Scale { get; set; } = 1;
    /// <summary>块级字体（编辑器字体下拉），空 = 默认。</summary>
    public string Font { get; set; } = "";
    /// <summary>整块文字颜色：hot / ok / accent / kw / box / ink（空 = 默认墨色）。</summary>
    public string Color { get; set; } = "";
    /// <summary>分栏容器的栏（type=cols 时用）：每栏 = 可选小标题 + 正文（多行富文本）+ 配色 + 可选图片。</summary>
    public List<WholeColumn> Columns { get; set; } = [];
}

/// <summary>分栏容器里的一栏（type=cols；编辑器「插入 → 分栏容器」）。</summary>
public sealed class WholeColumn
{
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>栏目配色：空 = 默认卡片；blue / green / red / amber。</summary>
    public string Tone { get; set; } = "";
    /// <summary>栏内图片（data URI；空 = 无图）。</summary>
    public string Img { get; set; } = "";
    public string Caption { get; set; } = "";
}

/// <summary>
/// 自由画布元素（editor「插入 → 自由图形」）：位置 / 大小都是页面内容区的百分比（0–100），
/// 渲染时叠在页面内容之上，不影响正文流式排版。
/// </summary>
public sealed class WholeFreeElement
{
    /// <summary>rect / round / ellipse / line / arrow / text。</summary>
    public string Kind { get; set; } = "rect";
    public double X { get; set; } = 20;
    public double Y { get; set; } = 20;
    public double W { get; set; } = 24;
    public double H { get; set; } = 12;
    /// <summary>旋转角度（度，-180–180）。</summary>
    public double Rot { get; set; }
    /// <summary>填充色：空 = 无；blue / green / red / amber / ink / white / soft。</summary>
    public string Fill { get; set; } = "";
    /// <summary>线条颜色（line / arrow）：blue / green / red / amber / ink / white。</summary>
    public string Stroke { get; set; } = "";
    /// <summary>边线 / 线宽（px，0 = 无）。</summary>
    public double StrokeW { get; set; }
    /// <summary>文字（图形内居中 / 文本框内容，支持行内富文本）。</summary>
    public string Text { get; set; } = "";
    /// <summary>文字颜色：hot / ok / accent / kw / box / ink（空 = 默认）。</summary>
    public string Color { get; set; } = "";
    /// <summary>文字大小倍率（1 = 默认）。</summary>
    public double Scale { get; set; } = 1;
    /// <summary>显示步号：0 = 常驻；>0 = 到该步才显示。</summary>
    public int Step { get; set; }
    /// <summary>图片数据（data URI；kind=image 自由图片用）。</summary>
    public string Img { get; set; } = "";
    /// <summary>图片显示方式：cover（铺满裁剪，默认）/ contain（完整显示）。</summary>
    public string Fit { get; set; } = "cover";
    /// <summary>图片裁剪区域（原图百分比，默认整张图 0,0,100,100）。</summary>
    public double CropX { get; set; }
    public double CropY { get; set; }
    public double CropW { get; set; } = 100;
    public double CropH { get; set; } = 100;
    /// <summary>组合 id（同一非空值的自由元素编为一组，整组选中 / 拖动；空 = 未组合）。</summary>
    public string Group { get; set; } = "";
    /// <summary>锁定：编辑器里锁定后不能拖动 / 缩放 / 旋转 / 删除（选中后点解锁恢复）。</summary>
    public bool Locked { get; set; }
}

/// <summary>
/// 几何图元。坐标是 0–100 的版面百分比（x 向右、y 向下），模型直接写「像看图那样」的数；
/// step 是第几档出现（1 起）：同一张图按 1、2、3… 逐档画出来，就是几何动图，1 档 = 静图。
/// </summary>
public sealed class GeoShape
{
    /// <summary>point / segment / line / ray / circle / polygon / rect / axes / numberline / func。</summary>
    public string Type { get; set; } = "segment";
    /// <summary>点坐标：[[x,y], …]。circle 用两点（圆心 + 圆上一点）；rect 用对角两点；line/ray/axes/numberline 用两点定向。</summary>
    public List<List<double>> Pts { get; set; } = [];
    /// <summary>按名字引用构造点（objects 里的 id）：有 names 时优先用它们解析坐标，pts 可以不写。</summary>
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Names { get; set; } = [];
    /// <summary>point 旁 / 图形中央的字母（A、B、∠ABC 之类）。</summary>
    public string Label { get; set; } = "";
    /// <summary>多边形 / 折线每个顶点的字母（写 '' 表示这一位不标字母）。</summary>
    [JsonConverter(typeof(LenientLabelListConverter))]
    public List<string> Labels { get; set; } = [];
    /// <summary>func 的表达式（变量 x，如 x^2-2*x+1），用 axes 的坐标系画。</summary>
    public string Expr { get; set; } = "";
    /// <summary>axes / numberline / func 的显示范围（±Range），0 = 自动。</summary>
    public double Range { get; set; }
    /// <summary>第几档出现（1 起）。</summary>
    public int Step { get; set; } = 1;
    /// <summary>
    /// 第几档消失（可选，0 = 永久可见）：与 step 合成显隐窗口，step ≤ 当前拍 ≤ until 时可见。
    /// 「先画辅助线、到点擦掉、只留结果」（五角星擦去多余的线）用；设了 until 页面会自动多给一拍。
    /// </summary>
    public int Until { get; set; }
    /// <summary>虚线（辅助线）。</summary>
    public bool Dash { get; set; }
    /// <summary>arc 画优弧（默认画劣弧）。</summary>
    public bool Major { get; set; }
    /// <summary>arc 的圆心点名（写法二：center + r + from/to，尺规作图的圆规弧）。</summary>
    public string Center { get; set; } = "";
    /// <summary>arc 半径（百分比单位，写法二用）。</summary>
    public double R { get; set; }
    /// <summary>arc 起止角（度，数学方向：0 = 右、90 = 上，写法二用）。</summary>
    public double FromDeg { get; set; }
    public double ToDeg { get; set; }
    /// <summary>
    /// 投影 / 播放器 / 编辑器用的键是 from/to，模型属性名是 FromDeg/ToDeg：
    /// 不加这两个别名，编辑器保存一次弧的起止角就归零（弧画不出来）。
    /// 两个键都收，老 sidecar 的 fromDeg 也照样读得回来。
    /// </summary>
    [JsonPropertyName("from")]
    public double From { get => FromDeg; set => FromDeg = value; }
    [JsonPropertyName("to")]
    public double To { get => ToDeg; set => ToDeg = value; }
    /// <summary>arc 半径来源：一个点 = 圆心到该点的距离；两个点 = 这两点之间的距离（|AB|）。</summary>
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Through { get; set; } = [];
    /// <summary>arc 只画这个点附近的短弧（配合 span，尺规只保留交点附近那段）。</summary>
    public string Near { get; set; } = "";
    /// <summary>arc 短弧的圆心角（度，0 = 用 from/to）。</summary>
    public double Span { get; set; }
    /// <summary>线色（留空 = 跟随主题）。</summary>
    public string Color { get; set; } = "";
    /// <summary>线宽（CSS px，可选，clamp 2–12）；不填沿用全局线宽。一体机远看加粗用。</summary>
    public double Width { get; set; }
    /// <summary>point 图元点半径（CSS px，可选，clamp 4–16）；不填沿用全局比例。</summary>
    public double Dot { get; set; }
    /// <summary>变换结果自动生成标记（Normalize 幂等重建；step = 动画那一拍，进页不泄底）。</summary>
    public bool Gen { get; set; }
    /// <summary>变换动画里保持不动的参照图元（「动一个、静一个」）：不生成像、不参与移动。</summary>
    public bool Fixed { get; set; }
    /// <summary>
    /// 顶点字母的手动微调（版面百分比，-40–40，0 = 自动），与 labels 一一对应；
    /// point 图元的单字母（label）用第 0 位。编辑器里直接在画布上拖动字母写入。
    /// </summary>
    public List<double> LabelDx { get; set; } = [];
    public List<double> LabelDy { get; set; } = [];
}

/// <summary>orbit 轨道参数。deg 是算式字符串（数字+v+四则+括号），三角函数在渲染器内部算。</summary>
public sealed class WholeOrbit
{
    public string Center { get; set; } = "";
    public double R { get; set; }
    [JsonConverter(typeof(LenientStringConverter))]
    public string Deg { get; set; } = "";
}

/// <summary>几何标注：right（直角小方块）/ angle（角弧 + 度数）/ tick（等长刻线）。</summary>
public sealed class GeoMark
{
    public string Type { get; set; } = "angle";
    /// <summary>顶点（角的顶点 / 直角顶点）。</summary>
    public string At { get; set; } = "";
    /// <summary>角的两边经过的点。</summary>
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    /// <summary>角上写的度数（如 53°）；tick 用它区分第几组等长标记（1、2、3）；len 是长度文字。</summary>
    public string Label { get; set; } = "";
    /// <summary>len 的长度文字放哪一侧：1 = 线上方（默认），-1 = 线下方（同一条线上嵌套标注时错开）。</summary>
    public int Side { get; set; } = 1;
    /// <summary>第几档出现（1 起）。</summary>
    public int Step { get; set; } = 1;
    /// <summary>第几档消失（可选，0 = 永久可见）：与 step 合成显隐窗口，用法同 GeoShape.Until。</summary>
    public int Until { get; set; }
    /// <summary>
    /// angle 角弧半径（画布局部像素，0 = 默认 max(16, 线宽×7)）。
    /// 同一顶点引出的相邻角必须给不同半径，否则两条弧衔接成一条大弧，学生分不清是两个角。
    /// </summary>
    public double Radius { get; set; }
    /// <summary>标注颜色（hex，可选）；不填继承所属图元的 color，再退回主题辅助色。</summary>
    public string Color { get; set; } = "";
    /// <summary>
    /// 标注文字的手动微调（版面百分比，-40–40，0 = 自动位置）：度数 / 长度文字压线时，
    /// 老师在编辑器里用箭头挪开；渲染时叠加在自动位置上。
    /// </summary>
    public double LabelDx { get; set; }
    public double LabelDy { get; set; }
}

/// <summary>
/// 折痕推导（reflect）：灵犀只写教学意图，坐标由 Nova 解算。
/// <c>perpBisector: [A,C]</c> = 把 A 折到 C（折痕是 AC 的垂直平分线）；
/// <c>vertex + onto + through</c> = 把 vertex 折到 onto 这条边上、折痕过 through
/// （落点 = 以 through 为圆心、|through·vertex| 为半径的圆与 onto 的交点）。
/// </summary>
public sealed class WholeCrease
{
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> PerpBisector { get; set; } = [];
    public string Vertex { get; set; } = "";
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Onto { get; set; } = [];
    public string Through { get; set; } = "";
    /// <summary>落点有两个解时，取靠近这个点名的一侧。</summary>
    public string Near { get; set; } = "";
    /// <summary>落点两个解的取舍：1 = 沿 onto 正方向，-1 = 反方向（与构造点 side 同约定）。</summary>
    public int Side { get; set; } = 1;
}

/// <summary>
/// 构造点（与讲题课件 player 的 objects 同一套规格）：坐标是 0–100 的版面百分比，
/// 由关系求解，图元用 names 引用 → 点一挪，线 / 角标 / 刻线全部跟着动。
/// point {id,x,y} / midpoint {id,a,b} / foot {id,p,line:[a,b]} / intersection {id,l1:[a,b],l2:[c,d]}。
/// </summary>
public sealed class GeoObject
{
    public string Id { get; set; } = "";
    /// <summary>point / midpoint / foot / intersection。</summary>
    public string Type { get; set; } = "point";
    /// <summary>midpoint 的两端点。</summary>
    public string A { get; set; } = "";
    public string B { get; set; } = "";
    /// <summary>divide（定比分点）的比：「m:n」即 AE:EB = m:n，缺省 1:1（= midpoint）。</summary>
    public string Ratio { get; set; } = "";
    /// <summary>foot 的点（该点向 line 作垂足）。</summary>
    public string P { get; set; } = "";
    /// <summary>foot 的基准线（两点名的点）。</summary>
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Line { get; set; } = [];
    /// <summary>intersection 的两条线（各两点名的点）。</summary>
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> L1 { get; set; } = [];
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> L2 { get; set; } = [];
    /// <summary>point 的坐标（0–100 版面百分比）。</summary>
    public double X { get; set; }
    public double Y { get; set; }
    /// <summary>坐标算式（引用滑块值 v，如 "10 + v*8"）；非空时运行时求值并 clamp 0–100，X/Y 作占位。</summary>
    public string XExpr { get; set; } = "";
    public string YExpr { get; set; } = "";
    /// <summary>circleintersect 的两个圆心（点名）。</summary>
    public string C1 { get; set; } = "";
    public string C2 { get; set; } = "";
    /// <summary>circleintersect / linecircleintersect 的半径：r 数值，或点名（一个 = 到圆心距离，两个 = 两点距离）。</summary>
    public double R1 { get; set; }
    public double R2 { get; set; }
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Through1 { get; set; } = [];
    [JsonConverter(typeof(LenientStringListConverter))]
    public List<string> Through2 { get; set; } = [];
    /// <summary>两圆 / 线圆交点取哪一个：1 = 上方或沿直线正方向，-1 = 下方或反方向（默认 1）。</summary>
    public double Side { get; set; } = 1;
    /// <summary>linecircleintersect 的圆心（点名）。</summary>
    public string Center { get; set; } = "";
    /// <summary>translate / spin / dilate 生成点：源点名（变换作用于它）。</summary>
    public string Src { get; set; } = "";
    /// <summary>生成点自带的变换参数（translate 向量 / spin 角度 / dilate 比）。</summary>
    public double Dx { get; set; }
    public double Dy { get; set; }
    public double Ang { get; set; }
    public double K { get; set; }
    /// <summary>变换结果自动生成标记：Normalize 幂等重建，灵犀不用手算像的坐标。</summary>
    public bool Gen { get; set; }
    /// <summary>orbit 轨道绑定：点绕 center 按半径 r、角度 deg 转（deg 正=逆时针、0°=正东）。</summary>
    public WholeOrbit? Orbit { get; set; }
}
