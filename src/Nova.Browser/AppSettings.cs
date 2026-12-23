using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nova.Browser;

/// <summary>一个预置搜索引擎（地址栏 / NTP 搜索框共用）。</summary>
public sealed class SearchEngine
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>{0} 会被替换为 URL 编码后的查询词。</summary>
    public required string UrlTemplate { get; init; }
}

    /// <summary>内置搜索引擎列表。</summary>
public static class SearchEngines
{
    public static readonly SearchEngine[] All =
    [
        new() { Id = "bing", Name = "Bing", UrlTemplate = "https://www.bing.com/search?q={0}" },
        new() { Id = "google", Name = "Google", UrlTemplate = "https://www.google.com/search?q={0}" },
        new() { Id = "baidu", Name = "百度", UrlTemplate = "https://www.baidu.com/s?wd={0}" },
        new() { Id = "duckduckgo", Name = "DuckDuckGo", UrlTemplate = "https://duckduckgo.com/?q={0}" },
        new() { Id = "sogou", Name = "搜狗", UrlTemplate = "https://www.sogou.com/web?query={0}" },
    ];

    public static SearchEngine Get(string? id) =>
        All.FirstOrDefault(e => e.Id == id) ?? All[0];
}

/// <summary>网页背景色调预设（护眼色：降低纯白刺眼感，只染页面底色不改变文字）。</summary>
public sealed class PageBgTint
{
    public required string Id { get; init; }
    /// <summary>显示名（如"暖米黄"）。</summary>
    public required string Name { get; init; }
    /// <summary>色值 hex（#RRGGBB）；null = 不染色，跟随网页自身背景。</summary>
    public string? ColorHex { get; init; }
}

/// <summary>页面背景色调预设列表（设置"外观 → 页面背景"共用）。</summary>
public static class PageBgTints
{
    /// <summary>null 色值 = 不染色：网页保持作者设定的背景，WebView 底色为纯白。</summary>
    public static readonly PageBgTint[] All =
    [
        new() { Id = "none",   Name = "跟随网页",     ColorHex = null },
        new() { Id = "white",  Name = "纯白色",       ColorHex = "#FFFFFF" },
        new() { Id = "warm",   Name = "暖米黄（护眼）", ColorHex = "#FAF3E3" },
        new() { Id = "paper",  Name = "纸本色",       ColorHex = "#F5EFE1" },
        new() { Id = "gray",   Name = "雾灰白",       ColorHex = "#EEF1F4" },
    ];

    public static PageBgTint Get(string? id) =>
        All.FirstOrDefault(t => t.Id == id) ?? All[0];
}

/// <summary>
/// 一个模型服务端点（OpenAI 兼容）：服务地址 + 模型名 + 显示名。
/// 自动阅卷窗口可独立选用（便于对比云端/本地模型的判分效果与速度），不影响网页翻译的模型设置；
/// API Key 不进 settings.json，按服务地址走 SecretStore（DPAPI）加密保存。
/// </summary>
public sealed class LlmEndpoint
{
    /// <summary>稳定标识：记忆"当前选中的阅卷端点"用它，改名/改地址都不会丢选择。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    /// <summary>模型名；留空 = 调用时自动探测该服务的识图模型。</summary>
    public string Model { get; set; } = "";

    /// <summary>下拉框显示文本（WPF 默认取 ToString）。</summary>
    public string Display => Model.Length > 0 ? $"{Name}（{Model}）" : Name;

    public override string ToString() => Display;
}

/// <summary>评分标准里的一个得分点（一道小题）：标签 + 满分 + 评分要点。</summary>
public sealed class RubricItem
{
    /// <summary>得分点标签（如 18(1)）；判分结果按此标签逐项对齐，务必与题目序号一致。</summary>
    public string Label { get; set; } = "";
    /// <summary>该得分点满分（以用户填写为准；模型多给会被标记出来）。</summary>
    public int Max { get; set; }
    /// <summary>评分要点（会随答题卡图一起发给判分模型）。</summary>
    public string Points { get; set; } = "";

    /// <summary>
    /// 题型（选择/填空/判断/解答；"" = 未指定）。
    /// 从参考答案的章节标题（一、选择题…）解析带出，供切割方案按题号自动套用题型。
    /// </summary>
    public string Kind { get; set; } = "";

    public override string ToString() => $"{Label} {Max}分 {Points}".TrimEnd();
}

/// <summary>
/// 一套可保存、可复用的评分标准：名称 + 阅卷要求 + 逐得分点清单。
/// 支持多套并存、随时切换；判分时按得分点逐项下发并校验模型回分（缺项/超满分会被标出）。
/// </summary>
public sealed class MarkingRubric
{
    /// <summary>稳定标识：记忆"当前选中的标准"用它，改名不会丢选择。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    /// <summary>整卷通用阅卷要求（可选）。</summary>
    public string Requirements { get; set; } = "";
    public List<RubricItem> Items { get; set; } = [];

    /// <summary>得分点合计满分。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int TotalMax => Items.Sum(i => i.Max);

    public override string ToString() => Name.Length > 0 ? Name : "(未命名)";

    /// <summary>内置示例标准（智学网 18/19/20 题）：首次运行时作为默认项，免得空白无从下手。</summary>
    public static MarkingRubric BuiltinDefault() => new()
    {
        Name = "智学网 18/19/20（示例）",
        Requirements = "计算题主要看答案，也要有适当步骤；算对一部分可适当给 1~2 分，尽量给分。",
        Items =
        [
            new() { Label = "18(1)", Max = 4, Points = "(-2.5)+3.8+(-7.5)+6.2，正确结果为 0；重在用加法交换律/结合律把相反数先相加。" },
            new() { Label = "18(2)", Max = 4, Points = "1/3+(-2/5)+(-1/3)+3/5，正确结果为 1/5；把同分母或相反数先相加。" },
            new() { Label = "19(1)", Max = 4, Points = "点A表示的数 x 满足 x+5-8=-2，正确 x=1。" },
            new() { Label = "19(2)", Max = 4, Points = "点C表示-2，其相反数 2 即点D=2；A、D 距离=|2-1|=1。" },
            new() { Label = "20(1)", Max = 4, Points = "-3+8-5-4=-4，次日6时气温为 -4℃。" },
            new() { Label = "20(2)", Max = 4, Points = "14时气温 -3+8=5℃，20时 5-5=0℃，最高气温 5℃。" },
        ],
    };
}

/// <summary>
/// 评分标准的「文本 ⇄ 结构化」互转：把老师顺手写的纯文本解析成逐得分点清单。
/// 支持的写法（可混用）：
///   18(1) 4分 要点…            ← 完整标签 + 分数
///   18题(8分，每小题4分)：       ← 组头，建立题号与"每小题满分"
///    (1) 要点…                 ← 组内子题，自动补成 18(1)
///   18题 8分 要点…            ← 裸题号 + 分数
/// 「阅卷要求」只取显式小节（「阅卷要求：…」或渲染出的 "# 阅卷要求"）；其余无法解析的行忽略，
/// 不再把文档标题等混进来。渲染时用 # 段标记，可原样解析回来（往返无损）。
/// </summary>
public static class RubricFormat
{
    /// <summary>
    /// 默认阅卷要求：导入参考答案（或新建标准）时先填上这一段通用说明，老师可再改。
    /// 各科判分口径大体一致，给一段默认值，省得每份都从零写。
    /// </summary>
    public const string DefaultRequirements =
        "按参考答案逐点给分：与参考答案一致（选择题不区分字母大小写）得满分；"
        + "解答题看关键步骤与结果，过程正确、结果错误可给步骤分，结果正确、过程不全适当给分；"
        + "文科主观题（简答 / 论述 / 材料分析 / 作文、书面表达）按要点覆盖与表达给分，作文按档次取分；"
        + "不重复扣分、不倒扣分；笔迹或拍摄不清时结合上下文判断，仍无法判断的不给分；"
        + "填空题多个空按空分别给分。";

    // 标签形如「18(1)」或「18-1」；句点不再当子题号分隔——参考答案里「19．…」几乎都是「题号19 + 答案」
    private static readonly Regex FullItem = new(
        @"^\s*(?<label>\d{1,2}\s*[\(（]\s*\d{1,3}\s*[\)）]|\d{1,2}\s*[-–—]\s*\d{1,3})" +
        @"\s*[:：]?\s*(?:[\(（]?\s*(?<max>\d+(?:\.\d+)?)\s*分\s*[\)）]?)?\s*(?<rest>.*)$",
        RegexOptions.Compiled);

    // 裸题号 + 分值；题号后允许句点/顿号等分隔（19. 4分／19．（4分）／19、4分 都识别）
    private static readonly Regex BareItem = new(
        @"^\s*(?<label>\d{1,2})\s*题?\s*[\.．、:：]?\s*[\(（]?\s*(?<max>\d+(?:\.\d+)?)\s*分\s*[\)）]?\s*(?<rest>.*)$",
        RegexOptions.Compiled);

    // 章节标题：一、选择题（每小题 3 分，共 24 分）——只借它取「每小题满分」，本身不是得分点
    private static readonly Regex SectionHeader = new(
        @"^\s*[一二三四五六七八九十]+\s*[、．.]\s*(?<kind>[^\s（(]{1,8})\s*(?:[（(][^）)]*[）)])?\s*$",
        RegexOptions.Compiled);

    // 一行罗列多个选择题答案：1．B　2．A　3．C …
    private static readonly Regex InlineChoice = new(
        @"^\s*(?<n>\d{1,2})\s*[\.．、]\s*(?<ans>[A-Za-z]{1,4})\s*$",
        RegexOptions.Compiled);

    // 裸题号 + 内容（无分值）：9．10／15．原式=…——满分取章节的「每小题满分」
    private static readonly Regex PlainNumbered = new(
        @"^\s*(?<label>\d{1,2})\s*[\.．、:：]\s*(?<rest>.+)$",
        RegexOptions.Compiled);

    private static readonly Regex GroupHeader = new(
        @"^\s*(?<g>\d{1,2})\s*题\s*(?:[\(（]\s*\d+(?:\.\d+)?\s*分[^\)）]*[\)）])?\s*[:：]?\s*$",
        RegexOptions.Compiled);

    private static readonly Regex SubItem = new(
        @"^\s*[\(（]\s*(?<n>\d{1,3})\s*[\)）]\s*(?:[\(（]?\s*(?<max>\d+(?:\.\d+)?)\s*分\s*[\)）]?)?\s*(?<rest>.*)$",
        RegexOptions.Compiled);

    private static readonly Regex PerItemMax = new(
        @"[每各]\s*小?\s*题\s*[\(（]?\s*(?<m>\d+(?:\.\d+)?)\s*分", RegexOptions.Compiled);

    // 「每空 2 分」：填空题常只给每空分值，题目行不写分数，靠它推算（满分 = 每空分 × 空数）
    private static readonly Regex PerBlankMax = new(
        @"[每各]\s*空\s*[\(（]?\s*(?<m>\d+(?:\.\d+)?)\s*分", RegexOptions.Compiled);

    private static readonly Regex NameLine = new(
        @"^\s*#?\s*名称\s*[:：]\s*(?<n>.+)$", RegexOptions.Compiled);

    // 显式的「阅卷要求」小节（导出文件里的「# 阅卷要求」，参考答案里的「阅卷要求：…」都算）。
    // 只有显式小节里的文字才归入「阅卷要求」；文档标题、错落的「提示：…」等不再混进去。
    private static readonly Regex RequirementsHeading = new(
        @"^\s*[#＃]?\s*[【\[]?\s*(?:阅卷要求|评卷要求|评分要求|阅卷说明|评分原则|评分总则)\s*[】\]]?\s*[:：]?\s*(?<rest>.*)$",
        RegexOptions.Compiled);

    // 【解析】【详解】等「整块讲解」标记：这部分是讲解不是得分点，整块跳过（直到下一个章节标题）
    private static readonly Regex ExplainBlock = new(
        @"^\s*[【\[]\s*(?:解析|详解|分析|点评|思路|命题意图)\s*[】\]]", RegexOptions.Compiled);

    // 残留在要点开头的分值说明（满分已单独取出）：16．（6分，每空1分）→ 去掉「，每空1分）」
    private static readonly Regex ScoreNote = new(
        @"^\s*[，,、]?\s*(?:[每各]\s*(?:空|小?\s*题|步)\s*\d+(?:\.\d+)?\s*分|共\s*\d+(?:\.\d+)?\s*分)\s*[\)）]?\s*",
        RegexOptions.Compiled);

    /// <summary>读取文本里的「名称：xxx」（导出文件带上名称，导入时优先用它）。</summary>
    public static string ParseName(string text)
    {
        foreach (var line in Lines(text))
        {
            var m = NameLine.Match(line);
            if (m.Success) return m.Groups["n"].Value.Trim();
        }
        return "";
    }

    /// <summary>解析得分点（忽略"阅卷要求"等非得分点行）。</summary>
    public static List<RubricItem> ParseItems(string text) => Parse(text).Items;

    /// <summary>把文本解析成「阅卷要求 + 逐得分点」。</summary>
    public static (string Requirements, List<RubricItem> Items) Parse(string text)
    {
        var requirements = new List<string>();
        var items = new List<RubricItem>();
        int? group = null;            // 组头建立的题号（18题(8分，每小题4分)：）
        double? perMax = null;        // 组头/章节头建立的「每小题满分」
        var sectKind = "";            // 章节头建立的题型（选择/填空/判断/解答）
        RubricItem? open = null;      // 当前可继续追加内容的题（参考答案里一题常跨多行）
        var inExplain = false;        // 是否正处于「【解析】」讲解块内（整块跳过，只等下一个章节标题）
        double? perBlank = null;      // 章节头建立的「每空满分」（填空题）
        var inReq = false;            // 是否处于显式的「阅卷要求」小节里（只有这里的内容才当要求）

        // 填空题：章节写了「每空 N 分」而题目行没写分数时，按答案里的空数（「；」分隔）推算满分；
        // 其余情况返回 0（保持原行为，交由老师核对）。
        int FillGuess(string points) =>
            sectKind == QuestionKinds.Fill && perBlank is not null
                ? (int)Math.Round(perBlank.Value * CountBlanks(points)) : 0;

        foreach (var raw in Lines(text))
        {
            var t = raw.Trim();
            if (t.Length == 0) continue;
            var rh = RequirementsHeading.Match(t);
            if (rh.Success)                            // 显式「阅卷要求」小节：其后（进得分点前）的正文归入要求
            {
                inReq = true;
                var rest = rh.Groups["rest"].Value.Trim();
                if (rest.Length > 0) requirements.Add(rest);
                continue;
            }
            if (t.StartsWith("#")) continue; // 段标记 / 注释行

            // 章节标题（一、选择题（每小题 3 分，共 24 分））：取「每小题满分」与题型，本身不是得分点
            var sh = SectionHeader.Match(t);
            if (inExplain && !sh.Success) continue;   // 讲解块内：只认章节标题（用它结束跳过）
            if (ExplainBlock.IsMatch(t)) { inExplain = true; open = null; continue; }
            if (sh.Success)
            {
                inExplain = false;
                group = null;
                sectKind = KindFromSection(sh.Groups["kind"].Value);
                var pm0 = PerItemMax.Match(t);
                perMax = pm0.Success ? double.Parse(pm0.Groups["m"].Value, CultureInfo.InvariantCulture) : null;
                var pb0 = PerBlankMax.Match(t);
                perBlank = pb0.Success ? double.Parse(pb0.Groups["m"].Value, CultureInfo.InvariantCulture) : null;
                open = null;
                continue;
            }

            var gh = GroupHeader.Match(t);
            if (gh.Success)
            {
                group = int.Parse(gh.Groups["g"].Value, CultureInfo.InvariantCulture);
                var pm = PerItemMax.Match(t);
                perMax = pm.Success ? double.Parse(pm.Groups["m"].Value, CultureInfo.InvariantCulture) : null;
                open = null;
                continue;
            }

            // 一行罗列多个选择题答案（1．B　2．A　3．C …）：拆成多题
            var segs = SplitInline(t);
            if (segs is not null)
            {
                foreach (var seg in segs)
                {
                    var m2 = InlineChoice.Match(seg);
                    items.Add(new RubricItem
                    {
                        Label = m2.Groups["n"].Value,
                        Max = (int?)perMax ?? 0,
                        Points = m2.Groups["ans"].Value,
                        Kind = sectKind,
                    });
                }
                open = null;   // 罗列式答案自成一体，不再吸附后续文本（如紧跟的「提示：…」）
                continue;
            }

            var fi = FullItem.Match(t);
            if (fi.Success)
            {
                var fiPoints = Clean(fi.Groups["rest"].Value);
                open = new RubricItem
                {
                    Label = NormalizeLabel(fi.Groups["label"].Value),
                    Max = Score(fi.Groups["max"].Value) ?? (int?)perMax ?? FillGuess(fiPoints),
                    Points = fiPoints,
                    Kind = sectKind,
                };
                items.Add(open);
                continue;
            }

            var si = SubItem.Match(t);
            if (si.Success)
            {
                var n = Trim0(si.Groups["n"].Value);
                // 组头体系：子题各自成项；参考答案体系（上一项是裸题号）：并入该题（22．（1）… 后跟 　（2）…）
                if (group is null && open is not null && IsPlainLabel(open.Label))
                {
                    open.Points = Join(open.Points, "（" + n + "）" + si.Groups["rest"].Value.Trim());
                }
                else
                {
                    open = new RubricItem
                    {
                        Label = group is null ? $"({n})" : $"{group}({n})",
                        Max = Score(si.Groups["max"].Value) ?? (int?)perMax ?? FillGuess(Clean(si.Groups["rest"].Value)),
                        Points = Clean(si.Groups["rest"].Value),
                        Kind = sectKind,
                    };
                    items.Add(open);
                }
                continue;
            }

            var bi = BareItem.Match(t);
            if (bi.Success)
            {
                var biPoints = Clean(bi.Groups["rest"].Value);
                open = new RubricItem
                {
                    Label = bi.Groups["label"].Value,
                    Max = Score(bi.Groups["max"].Value) ?? (int?)perMax ?? FillGuess(biPoints),
                    Points = biPoints,
                    Kind = sectKind,
                };
                items.Add(open);
                continue;
            }

            // 裸题号 + 内容（无分值，如「9．10」「15．原式=…」）：满分取章节的「每小题满分」
            var pn = PlainNumbered.Match(t);
            if (pn.Success)
            {
                var pnPoints = Clean(pn.Groups["rest"].Value);
                open = new RubricItem
                {
                    Label = pn.Groups["label"].Value,
                    Max = (int?)perMax ?? FillGuess(pnPoints),
                    Points = pnPoints,
                    Kind = sectKind,
                };
                items.Add(open);
                continue;
            }

            // 续行：属于上一题（解答题的分步作答等），并入其要点
            if (open is not null)
            {
                open.Points = Join(open.Points, t);
                continue;
            }

            // 只有显式「阅卷要求」小节里、且尚未进入得分点的文字才算要求；文档标题、正文里的「提示：…」等不误收
            if (inReq && items.Count == 0) requirements.Add(t);
        }
        return (string.Join("\n", requirements), items);
    }

    /// <summary>拼接同一条要点的多行内容（用空格连接，保持一行便于往返渲染）。</summary>
    private static string Join(string a, string b)
    {
        a = (a ?? "").Trim();
        b = (b ?? "").Trim();
        if (a.Length == 0) return b;
        if (b.Length == 0) return a;
        return a + " " + b;
    }

    /// <summary>标签是不是纯题号（无括号，如 "9"）；用于区分「题号答案」体系与「组头子题」体系。</summary>
    private static bool IsPlainLabel(string label) =>
        label.Length > 0 && label.All(char.IsDigit);

    /// <summary>填空题的空数：答案里用「；」分隔的段数（「【评分说明】」之后的内容不计）。</summary>
    private static int CountBlanks(string points)
    {
        if (string.IsNullOrWhiteSpace(points)) return 0;
        var cut = points.IndexOf('【');
        if (cut >= 0) points = points[..cut];
        points = points.Trim();
        return points.Length == 0 ? 0 : points.Split('；').Length;
    }

    /// <summary>
    /// 把参考答案里的章节名（一、选择题／三、计算题 …）映射成题型；
    /// 识别不出的章节返回 ""（不强制设题型），避免误判。
    /// </summary>
    private static string KindFromSection(string section)
    {
        if (string.IsNullOrWhiteSpace(section)) return "";
        if (section.Contains("选择") || section.Contains("单选") || section.Contains("多选")) return QuestionKinds.Choice;
        if (section.Contains("填空")) return QuestionKinds.Fill;
        if (section.Contains("判断")) return QuestionKinds.Judge;
        if (section.Contains("解答") || section.Contains("计算") || section.Contains("证明") ||
            section.Contains("应用") || section.Contains("作图") || section.Contains("实验") ||
            section.Contains("探究") || section.Contains("综合")) return QuestionKinds.Solve;
        return "";
    }

    /// <summary>
    /// 把「1．B　2．A　3．C」这类一行多答案拆成多段；只有每段都是「题号 + 选项字母」才拆，
    /// 避免把含小数/负号的普通句子误拆。注意 <c>(?&lt;!\d)</c>：两位数题号（10．C）不能被拆成「1」+「0．C」。
    /// </summary>
    private static List<string>? SplitInline(string t)
    {
        if (!Regex.IsMatch(t, @"^\s*\d{1,2}\s*[\.．、]")) return null;
        var segs = Regex.Split(t, @"(?<!\d)(?=\d{1,2}\s*[\.．、])")
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();
        if (segs.Count < 2) return null;
        return segs.All(s => InlineChoice.IsMatch(s)) ? segs : null;
    }

    /// <summary>把一套标准覆盖为文本内容（要求 + 得分点；名称与 Id 不变）。</summary>
    public static void Apply(string text, MarkingRubric r)
    {
        var (req, items) = Parse(text);
        r.Requirements = req;
        r.Items = items;
    }

    /// <summary>渲染得分点文本（每行「标签 满分分 要点」）。</summary>
    public static string RenderItems(IEnumerable<RubricItem> items) =>
        string.Join("\n", items.Select(i => $"{i.Label} {i.Max}分 {i.Points}".TrimEnd()));

    /// <summary>渲染整套标准为可编辑文本（含 # 段标记，可原样解析回来）。</summary>
    public static string Render(MarkingRubric r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 阅卷要求");
        var req = (r.Requirements ?? "").Trim();
        if (req.Length > 0) sb.AppendLine(req);
        sb.AppendLine();
        sb.AppendLine("# 得分点");
        sb.Append(RenderItems(r.Items));
        return sb.ToString();
    }

    private static string[] Lines(string text) =>
        (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static string Clean(string s) =>
        ScoreNote.Replace(s ?? "", "").Trim().TrimStart('：', ':', '，', ',', '、').Trim();

    private static int? Score(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)
            ? (int)Math.Round(d) : null;
    }

    private static string Trim0(string v)
    {
        var s = (v ?? "").TrimStart('0');
        return s.Length == 0 ? "0" : s;
    }

    /// <summary>标签归一：全角括号/破折号转半角、去掉空白（18（1）→18(1)，18 - 1→18-1）。</summary>
    private static string NormalizeLabel(string s)
    {
        s = (s ?? "").Replace("（", "(").Replace("）", ")")
            .Replace("－", "-").Replace("–", "-").Replace("—", "-")
            .Replace("．", "-").Replace(".", "-");
        return Regex.Replace(s, @"\s+", "");
    }
}

/// <summary>
/// 用户设置：持久化到 %LocalAppData%\Nova\settings.json。
/// 修改后调用 Save()，浏览器各处以 AppSettings.xxx 读取，保持唯一数据源。
/// </summary>
public static class AppSettings
{
    private static readonly string SettingsPath = Path.Combine(App.DataRoot, "settings.json");

    /// <summary>主页按钮 / 启动时打开的页面。</summary>
    public static string HomePage { get; set; } = "https://www.bing.com";

    /// <summary>默认搜索引擎 Id（对应 SearchEngines.All）。</summary>
    public static string SearchEngineId { get; set; } = "bing";

    /// <summary>广告猎手总开关（请求级拦截，默认开启）。</summary>
    public static bool AdBlockEnabled { get; set; } = true;

    /// <summary>后台标签节流总开关（非当前标签自动挂起，默认开启）。</summary>
    public static bool BackgroundThrottleEnabled { get; set; } = true;

    /// <summary>底部状态栏（链接悬停预览 / 加载状态，默认关闭）。</summary>
    public static bool ShowStatusBar { get; set; } = false;

    /// <summary>密码自动保存（Chromium 内核：登录后"保存密码"提示 + 下次自动填充，默认开启）。</summary>
    public static bool PasswordAutosaveEnabled { get; set; } = true;

    /// <summary>主题 Id（ThemeManager：Dark/Light/Cyan/Purple）。</summary>
    public static string ThemeId { get; set; } = "Dark";

    /// <summary>界面语言（LocaleManager：ZhCn/EnUs）。</summary>
    public static string Language { get; set; } = "ZhCn";

    /// <summary>页面列宽限制（0 = 不限制；&gt;0 = 内容最大宽度 px，居中显示）。</summary>
    public static int MaxPageWidth { get; set; }

    /// <summary>页面默认字号（px，0 = 不覆盖）。</summary>
    public static int PageFontSize { get; set; } = 16;

    /// <summary>页面最小字号（px，0 = 不限制）。</summary>
    public static int MinPageFontSize { get; set; }

    /// <summary>页面字体族（空 = 跟随网页；如"微软雅黑"）。</summary>
    public static string PageFontFamily { get; set; } = "";

    /// <summary>页面背景色调 Id（对应 PageBgTints.All，"none" = 不染色、跟随网页自身背景）。</summary>
    public static string PageBgTintId { get; set; } = "none";

    /// <summary>阅读模式配色 Id（"" = 跟随浏览器主题；dark/light/cyan/purple/green/sepia，见 reader.html data-theme）。</summary>
    public static string ReaderThemeId { get; set; } = "";

    /// <summary>阅读模式栏宽（em；0 = 不限宽，默认 46）。</summary>
    public static int ReaderColumnWidthEm { get; set; } = 46;

    /// <summary>阅读模式字号缩放（百分比，默认 100；正文基准 16px × 此比例）。</summary>
    public static int ReaderFontScalePct { get; set; } = 100;

    /// <summary>阅读模式配色有效 Id 列表（"" = 跟随浏览器主题；其余对应 reader.html data-theme）。</summary>
    public static readonly string[] ReaderThemeIds = ["", "dark", "light", "cyan", "purple", "green", "sepia"];

    /// <summary>默认下载目录（空 = 系统"下载"文件夹）。</summary>
    public static string DownloadFolder { get; set; } = "";

    /// <summary>下载前是否弹确认对话框（默认开启）；关闭则直接保存到默认目录。</summary>
    public static bool DownloadConfirmEnabled { get; set; } = true;

    /// <summary>"始终保存此类文件不再询问"的扩展名集合（小写、含点，如 ".pdf"）。</summary>
    public static HashSet<string> DownloadAutoSaveExtensions { get; set; } = [];

    /// <summary>自研下载引擎分段数（1-16，默认 4；服务器不支持 Range 时自动降为单线程）。</summary>
    public static int DownloadSegments { get; set; } = 4;

    /// <summary>全局快捷键（虚拟键码，0 = 禁用）：截图 / 录屏 / 阅读模式 / 分屏。</summary>
    public static int CaptureHotkey { get; set; } = 0x70; // F1
    public static int RecordingHotkey { get; set; } = 0x71; // F2
    public static int ReaderHotkey { get; set; } = 0x78;  // F9
    public static int SplitHotkey { get; set; } = 0x79;   // F10

    /// <summary>录屏默认存盘目录；空串 = 尚未设置 → 每次录完询问保存位置（并记住所选目录）。</summary>
    public static string RecordingFolder { get; set; } = "";

    /// <summary>录屏帧率（5-60）。屏幕内容 15fps 已足够流畅，且体积/CPU 减半。</summary>
    public static int RecordingFps { get; set; } = 15;

    /// <summary>录屏是否同时录制系统声音（WASAPI 环路采集默认播放设备的混音输出，默认开启）。</summary>
    public static bool RecordingAudioEnabled { get; set; } = true;

    /// <summary>录屏是否录制麦克风（讲课声音）。没有可用麦克风时自动退化为只录系统声音。</summary>
    public static bool RecordingMicEnabled { get; set; } = true;

    /// <summary>录屏使用的麦克风设备（WASAPI 端点 ID）；空串 = 跟随系统默认输入设备。</summary>
    public static string RecordingMicDeviceId { get; set; } = "";

    /// <summary>麦克风降噪（高通 100 Hz + 自适应底噪门限），只作用在麦克风这一路。</summary>
    public static bool RecordingMicNoiseReduction { get; set; } = true;

    /// <summary>站点缩放记忆：host → 缩放比例（1.0 = 100%）。切换站点自动套用，重置 100% 后删除。</summary>
    public static Dictionary<string, double> SiteZooms { get; set; } = [];

    /// <summary>WebDAV 云同步：服务器地址（如 https://dav.jianguoyun.com/dav/）。</summary>
    public static string WebDavUrl { get; set; } = "";

    /// <summary>WebDAV 账号（坚果云 = 登录邮箱）。</summary>
    public static string WebDavUser { get; set; } = "";

    /// <summary>WebDAV 密码（坚果云 = 第三方应用授权码）。经 SecretStore（DPAPI）加密保存，不落明文 settings.json。</summary>
    public static string WebDavPassword
    {
        get => SecretStore.WebDavPassword;
        set => SecretStore.WebDavPassword = value;
    }

    /// <summary>Hugging Face 用户 token（read 权限即可；Xet 下载加速 / 私有与 gated 模型）。经 SecretStore（DPAPI）加密保存。</summary>
    public static string HfToken
    {
        get => SecretStore.HfToken;
        set => SecretStore.HfToken = value;
    }

    /// <summary>讲题引擎地址（本地研究服务默认 127.0.0.1:8765；正式版可指向学校服务器）。</summary>
    public static string LessonEngineUrl { get; set; } = "http://127.0.0.1:8765";

    /// <summary>
    /// 课堂播放时课件字号的缩放百分比（100 = 引擎原样；投影到教室后排常需要 110–130）。
    /// 播放器里按 Ctrl+= / Ctrl+- 或点「A− / A+」即可调，按课件内容逐元素放大，不改动原文件。
    /// </summary>
    public static int LessonFontScalePct { get; set; } = 115;

    /// <summary>
    /// 课堂播放的「版式」缩放百分比（80–200；100 = 原样）：整页等比缩放，版式不变，
    /// 放大后可拖动查看、自动跟随当前讲解步骤；降到 100 以下则整页留黑边缩小。
    /// </summary>
    public static int LessonZoomPct { get; set; } = 100;

    /// <summary>分类字号倍率（60–180，100 = 引擎原本大小）：标题 / 题面 / 板书正文 / 答案结论 / 图形标注 / 提示卡 / 字幕口诀。</summary>
    public static int LessonFontTitlePct { get; set; } = 100;
    public static int LessonFontStemPct { get; set; } = 100;
    public static int LessonFontBoardPct { get; set; } = 100;
    public static int LessonFontAnswerPct { get; set; } = 100;
    public static int LessonFontFigurePct { get; set; } = 100;
    public static int LessonFontCalloutPct { get; set; } = 100;
    public static int LessonFontCaptionPct { get; set; } = 100;

    /// <summary>
    /// 投影版式预设：standard（标准双栏）/ board（板书优先）/ figure（图文对照）。
    /// 只影响播放时的图文栏宽，不改课件文件。
    /// </summary>
    public static string LessonLayoutPreset { get; set; } = "standard";

    /// <summary>
    /// 课堂播放是否默认显示字幕（课件底部讲解文字）。默认关闭：字幕条会挡住板书，
    /// 需要时在播放页点「字幕」或按 C 打开，开关状态会记住。
    /// </summary>
    public static bool LessonCaptionsOn { get; set; }

    /// <summary>
    /// 讲题课件缓存目录：**云端是唯一标准**，这里只是这台电脑的离线缓存。
    /// 按校园账号分目录（未登录用 local），同一台电脑登录两个账号也不会互相灌数据；
    /// 换电脑、重装后从云端拉回即可，本地删掉也不会丢。
    /// </summary>
    public static string GetLessonFolder()
    {
        var key = "local";
        try
        {
            if (CampusAuth.Shared.IsLoggedIn && CampusAuth.Shared.UserNo > 0)
                key = "u" + CampusAuth.Shared.UserNo;
        }
        catch { /* 账号状态不可用时用本机目录 */ }
        var dir = Path.Combine(App.DataRoot, "cloud", key);
        try { Directory.CreateDirectory(dir); } catch { /* 目录不可用时由调用方提示 */ }
        return dir;
    }

    /// <summary>
    /// 教材原件目录（PDF / 裁剪图 / 索引）：只落本机、不上云，跨账号共用。
    /// 保留在原来的「文档\Nova讲题课件\.nova\textbooks」，已导入的教材不用重来。
    /// </summary>
    public static string GetTextbookFolder()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Nova讲题课件", ".nova", "textbooks");
        try { Directory.CreateDirectory(dir); } catch { /* 目录不可用时由调用方提示 */ }
        return dir;
    }

    /// <summary>本地 AI 服务基础地址（OpenAI 兼容；默认 llama.cpp 统一入口 http://127.0.0.1:8000/v1）。</summary>
    public static string LlmBaseUrl { get; set; } = "http://127.0.0.1:8000/v1";

    /// <summary>本地 AI 模型名（llama.cpp 可留空用服务端默认；vLLM 需填模型名）。</summary>
    public static string LlmModel { get; set; } = "";

    /// <summary>自动阅卷专用识图模型名（留空 = 自动探测一个具备识图能力的本地模型，跳过翻译专用模型）。</summary>
    public static string LlmMarkingModel { get; set; } = "";

    /// <summary>阅卷可选用的模型端点列表（本地/云端皆可，手工添加）。</summary>
    public static List<LlmEndpoint> LlmEndpoints { get; set; } = [];

    /// <summary>自动阅卷当前选中的端点 Id（空 = 用 Nova 设置里的本地 AI 配置）。</summary>
    public static string LlmMarkingEndpointId { get; set; } = "";

    /// <summary>小考线大模型配置：是否登录后自动加密同步到云端（默认开）。</summary>
    public static bool LlmProfileCloudEnabled { get; set; } = true;

    /// <summary>本机最近一次修改小考线模型配置的时间（与云端时间比较，决定以哪边为准）。</summary>
    public static DateTime LlmProfileLocalChangedAt { get; set; } = DateTime.MinValue;

    /// <summary>最近一次从云端取回/写入的版本时间（服务端 updated_at）。</summary>
    public static string LlmProfileCloudUpdatedAt { get; set; } = "";

    /// <summary>已保存的多套评分标准（自动阅卷可一键切换选用）。</summary>
    public static List<MarkingRubric> Rubrics { get; set; } = [];

    /// <summary>自动阅卷当前选中的评分标准 Id（空/失效时回落到第一套）。</summary>
    public static string RubricId { get; set; } = "";

    /// <summary>自动阅卷送给模型的答题卡图长边上限（像素；0 = 原图直发）。</summary>
    public static int MarkingImageMaxEdge { get; set; }

    /// <summary>
    /// 批改图上是否印参考答案。关掉后每题只印「题号 得分/满分」，
    /// 长答案不会遮住学生手写内容；切换后需要重新生成批改图。
    /// </summary>
    public static bool AnnotateShowAnswers { get; set; } = true;

    /// <summary>
    /// 判分完成后自动把成绩同步到云端（默认开）。关掉后仍可在「成绩上云」里手动上传。
    /// 关闭后手机上、别的电脑上就看不到这场考试，家长也收不到更新。
    /// </summary>
    public static bool ScoreAutoUpload { get; set; } = true;

    /// <summary>自动阅卷单份卷内的逐题并发数（1–20，默认 4）。建议与推理服务的并行槽位数一致。</summary>
    public static int LlmMarkingConcurrency { get; set; } = 4;

    /// <summary>单次请求的输出上限（max_tokens）。0 = 默认不发送 max_tokens，完全跟随模型 / 厂商默认输出；
    /// 用户明确填写时才发送该值（厂商不接受时自动折半并记住实际上限）。</summary>
    public static int LlmMaxOutputTokens { get; set; } = 0;

    /// <summary>用户是否明确设置过单次输出上限（旧版自动保存的旧默认值升级后一次性回退为「不发送」）。</summary>
    public static bool LlmMaxOutputTokensConfigured { get; set; }

    /// <summary>规整输出上限：0 = 不发送；正数夹取到 512–4,000,000。</summary>
    public static int NormalizeMaxOutputTokens(int v) => v <= 0 ? 0 : Math.Clamp(v, 512, 4_000_000);

    /// <summary>DeepSeek 思考强度：auto（默认，结构化 JSON 关思考、其他跟随模型默认）/ none / low / high / max。
    /// 只对 DeepSeek 端点生效，其他厂商不会收到这些参数。</summary>
    public static string LlmReasoningEffort { get; set; } = "auto";

    /// <summary>把界面上的中文选项转成 API 值：自动 → auto，关闭 → none，低 → low，高 → high，最高 → max。</summary>
    public static string NormalizeReasoningEffort(string? value)
    {
        var v = (value ?? "").Trim().ToLowerInvariant();
        return v switch
        {
            "none" or "关闭" => "none",
            "low" or "低" => "low",
            "high" or "高" => "high",
            "max" or "最高" => "max",
            _ => "auto",
        };
    }

    /// <summary>设置界面显示用：auto → 自动（推荐）…</summary>
    public static string ReasoningEffortLabel(string? value) => NormalizeReasoningEffort(value) switch
    {
        "none" => "关闭",
        "low" => "低",
        "high" => "高",
        "max" => "最高",
        _ => "自动（推荐）",
    };

    /// <summary>用户选择「稍后」忽略的更新版本号；同一版本不再反复提示（强制升级不受此限制）。</summary>
    public static string SkippedUpdateVersion { get; set; } = "";

    /// <summary>各服务的模型记忆（key=规范化 base，value=该服务上次保存的生效模型名）——切换预设互不覆盖。</summary>
    public static Dictionary<string, string> LlmModelByBase { get; set; } = new();

    /// <summary>服务地址规范化键（去首尾空白/尾斜杠、转小写），用于按服务记忆 API Key 与模型名。</summary>
    public static string LlmServiceKey(string? baseAddr) => (baseAddr ?? "").Trim().TrimEnd('/').ToLowerInvariant();

    /// <summary>读取指定服务地址的 API Key（各厂商密钥独立保存，互不串扰；本地服务通常留空）。省略参数时用当前配置的服务地址。</summary>
    public static string LlmKeyFor(string? baseUrl = null) => SecretStore.GetLlmKey(baseUrl ?? LlmBaseUrl);

    /// <summary>保存指定服务地址的 API Key（经 DPAPI 加密；空值清除该条目）。</summary>
    public static void SetLlmKey(string baseAddr, string value) => SecretStore.SetLlmKey(baseAddr, value);

    /// <summary>本地 AI 网页翻译总开关（整页双语对照 / 只看中文 / 纯英还原，默认开启）。</summary>
    public static bool LlmTranslateEnabled { get; set; } = true;

    /// <summary>校园服务器默认地址（HTTPS；域名 + Let's Encrypt 证书，系统 CA 直接可信，手机浏览器不再报警）。</summary>
    public const string DefaultCampusServerBase = "https://www.novaxingsha.com";

    /// <summary>历史默认地址（IP 直连 + 自签证书）。升级时仅当用户没改过地址才自动切到域名。</summary>
    public const string LegacyCampusServerBase = "https://110.42.242.125";

    /// <summary>校园服务端根地址（不含 /api）。默认指向学校服务器；教师端可改。</summary>
    public static string CampusServerBase { get; set; } = DefaultCampusServerBase;

    /// <summary>上次登录的手机号（仅用于预填；登录 token 存 SecretStore，不落明文）。</summary>
    public static string CampusPhone { get; set; } = "";

    /// <summary>云同步是否改用坚果云 WebDAV（false = 走学校服务器，默认）。</summary>
    public static bool CloudSyncUseWebDav { get; set; }

    /// <summary>解析并确保默认下载目录存在（目录不可用则回退系统"下载"）。</summary>
    public static string GetDownloadFolder()
    {
        var dir = string.IsNullOrWhiteSpace(DownloadFolder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            : DownloadFolder;
        try { Directory.CreateDirectory(dir); } catch { /* 目录不可用，交由下载流程处理 */ }
        return dir;
    }

    /// <summary>是否 WSL 共享路径（\\wsl.localhost\ 或 \\wsl$\ 前缀，WSL2 自动 SMB 共享）。</summary>
    public static bool IsWslPath(string? path) =>
        (path?.StartsWith(@"\\wsl.localhost\", StringComparison.OrdinalIgnoreCase) ?? false)
        || (path?.StartsWith(@"\\wsl$", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// WSL 路径可用性预检（发行版是否运行中）：可用返回 null；
    /// 不可用返回给用户的说明。非 WSL 路径恒返回 null。
    /// 只探测发行版根（\\wsl.localhost\&lt;发行版&gt;），叶子目录允许尚不存在（下载时创建）。
    /// </summary>
    public static string? CheckWslPath(string dir)
    {
        if (!IsWslPath(dir)) return null;
        var parts = dir.Trim('\\').Split('\\');
        var root = parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}" : dir;
        try { Directory.GetDirectories(root); return null; }
        catch
        {
            return $"WSL 路径不可用：{root}\n" +
                "请确认 WSL 发行版正在运行（终端执行 wsl 启动后重试），" +
                "或把下载目录改回 Windows 路径。";
        }
    }

    /// <summary>
    /// 计算"WSL 浏览"对话框的起始目录（Windows 原生目录选择器会直接打开到该处，
    /// 可直接浏览 / 新建文件夹 / 管理）：优先当前已选且存在的 WSL 路径；
    /// 其次首个运行中发行版（有 root\models 子目录则进入之）；都没有则回退 \\wsl.localhost 根。
    /// </summary>
    public static string GetWslBrowseStart(string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var p = preferred.Trim().TrimEnd('\\');
            if (IsWslPath(p) && Directory.Exists(p)) return p;
        }
        var distro = FirstRunningWslDistro();
        if (distro != null)
        {
            var models = $@"\\wsl.localhost\{distro}\root\models";
            if (Directory.Exists(models)) return models;
            return $@"\\wsl.localhost\{distro}";
        }
        return @"\\wsl.localhost";
    }

    /// <summary>首个运行中（SMB 共享可访问）的 WSL 发行版名，无则 null。</summary>
    public static string? FirstRunningWslDistro()
    {
        foreach (var name in ListWslDistros())
        {
            try { if (Directory.Exists($@"\\wsl.localhost\{name}")) return name; }
            catch { /* 未运行 / 不可访问 */ }
        }
        return null;
    }

    /// <summary>解析 wsl -l -v 输出中的发行版名（未安装 WSL / 命令不可用则返回空数组）。</summary>
    public static string[] ListWslDistros()
    {
        try
        {
            var psi = new ProcessStartInfo("wsl", "-l -v")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                // wsl.exe 实际输出 UTF-16LE（Windows 系统工具惯例），必须用 Unicode 解码，
                // 否则每个 ASCII 字符后跟 NUL 字节导致发行版名全部被过滤（列表为空）
                StandardOutputEncoding = System.Text.Encoding.Unicode,
            };
            using var p = Process.Start(psi);
            if (p == null) return [];
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(8000))
            {
                try { p.Kill(); } catch { }
                return [];
            }
            var names = new List<string>();
            foreach (var raw in output.Split('\n'))
            {
                var name = raw.TrimStart('*').Trim().Split(' ')[0].Trim();
                if (name.Length == 0 || name is "NAME" or "名称") continue;
                // 发行版名只含字母数字/-_.（同时过滤掉编码错乱时读出的表头乱码）
                if (name.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))) continue;
                names.Add(name);
            }
            return names.Distinct().ToArray();
        }
        catch { return []; } // 未安装 WSL / wsl 命令不可用
    }

    public static SearchEngine SearchEngine => SearchEngines.Get(SearchEngineId);

    /// <summary>当前页面背景色调（ColorHex 为 null = 不染色）。</summary>
    public static PageBgTint PageBgTint => PageBgTints.Get(PageBgTintId);

    /// <summary>把搜索词转成搜索引擎 URL。</summary>
    public static string SearchUrl(string query)
        => string.Format(SearchEngine.UrlTemplate, Uri.EscapeDataString(query));

    private sealed class Dto
    {
        public string HomePage { get; set; } = "https://www.bing.com";
        public string SearchEngineId { get; set; } = "bing";
        public bool AdBlockEnabled { get; set; } = true;
        public bool BackgroundThrottleEnabled { get; set; } = true;
        public bool ShowStatusBar { get; set; } = false; // 底部状态栏（链接悬停预览 / 加载状态）
        public bool PasswordAutosaveEnabled { get; set; } = true; // 密码自动保存（内核自动填充）
        public string ThemeId { get; set; } = "Dark";
        public string Language { get; set; } = "ZhCn";
        public int MaxPageWidth { get; set; }
        public int PageFontSize { get; set; } = 16;
        public int MinPageFontSize { get; set; }
        public string PageFontFamily { get; set; } = "";
        public string PageBgTintId { get; set; } = "none";
        public string ReaderThemeId { get; set; } = "";
        public int ReaderColumnWidthEm { get; set; } = 46;
        public int ReaderFontScalePct { get; set; } = 100;
        public string DownloadFolder { get; set; } = "";
        public bool DownloadConfirmEnabled { get; set; } = true;
        public HashSet<string> DownloadAutoSaveExtensions { get; set; } = [];
        public int DownloadSegments { get; set; } = 4;
        public int CaptureHotkey { get; set; } = 0x70;
        public int RecordingHotkey { get; set; } = 0x71;
        public int ReaderHotkey { get; set; } = 0x78;
        public int SplitHotkey { get; set; } = 0x79;
        public string RecordingFolder { get; set; } = "";
        public int RecordingFps { get; set; } = 15;
        public bool RecordingAudioEnabled { get; set; } = true;
        public bool RecordingMicEnabled { get; set; } = true;
        public string RecordingMicDeviceId { get; set; } = "";
        public bool RecordingMicNoiseReduction { get; set; } = true;
        public Dictionary<string, double> SiteZooms { get; set; } = [];
        public string WebDavUrl { get; set; } = "";
        public string WebDavUser { get; set; } = "";
        public string WebDavPassword { get; set; } = "";
        public string LlmBaseUrl { get; set; } = "http://127.0.0.1:8000/v1";
        public string LlmModel { get; set; } = "";
        public string LessonEngineUrl { get; set; } = "http://127.0.0.1:8765";
        public int LessonFontScalePct { get; set; } = 115;
        public int LessonZoomPct { get; set; } = 100;
        public int LessonFontTitlePct { get; set; } = 100;
        public int LessonFontStemPct { get; set; } = 100;
        public int LessonFontBoardPct { get; set; } = 100;
        public int LessonFontAnswerPct { get; set; } = 100;
        public int LessonFontFigurePct { get; set; } = 100;
        public int LessonFontCalloutPct { get; set; } = 100;
        public int LessonFontCaptionPct { get; set; } = 100;
        public string LessonLayoutPreset { get; set; } = "standard";
        public bool LessonCaptionsOn { get; set; }
        public string LlmMarkingModel { get; set; } = "";
        public List<LlmEndpoint> LlmEndpoints { get; set; } = [];
        public string LlmMarkingEndpointId { get; set; } = "";
        public bool LlmProfileCloudEnabled { get; set; } = true;
        public DateTime LlmProfileLocalChangedAt { get; set; }
        public string LlmProfileCloudUpdatedAt { get; set; } = "";
        public List<MarkingRubric> Rubrics { get; set; } = [];
        public string RubricId { get; set; } = "";
        public int MarkingImageMaxEdge { get; set; }
        public bool AnnotateShowAnswers { get; set; } = true;
        public bool ScoreAutoUpload { get; set; } = true;
        public int LlmMarkingConcurrency { get; set; } = 4;
        public int LlmMaxOutputTokens { get; set; } = 0;
        public bool LlmMaxOutputTokensConfigured { get; set; }
        public string LlmReasoningEffort { get; set; } = "auto";
        public string SkippedUpdateVersion { get; set; } = "";
        public Dictionary<string, string> LlmModelByBase { get; set; } = [];
        public bool LlmTranslateEnabled { get; set; } = true;
        public string CampusServerBase { get; set; } = DefaultCampusServerBase;
        public string CampusPhone { get; set; } = "";
        public bool CloudSyncUseWebDav { get; set; }
    }

    /// <summary>启动时读一次；文件不存在或损坏时用默认值。</summary>
    public static void Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) { EnsureRubrics(); return; }
            var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(SettingsPath));
            if (dto == null) { EnsureRubrics(); return; }
            if (!string.IsNullOrWhiteSpace(dto.HomePage)) HomePage = dto.HomePage.Trim();
            if (!string.IsNullOrWhiteSpace(dto.SearchEngineId)) SearchEngineId = dto.SearchEngineId.Trim();
            AdBlockEnabled = dto.AdBlockEnabled;
            BackgroundThrottleEnabled = dto.BackgroundThrottleEnabled;
            ShowStatusBar = dto.ShowStatusBar;
            PasswordAutosaveEnabled = dto.PasswordAutosaveEnabled;
            if (!string.IsNullOrWhiteSpace(dto.ThemeId)) ThemeId = dto.ThemeId.Trim();
            if (!string.IsNullOrWhiteSpace(dto.Language)) Language = dto.Language.Trim();
            MaxPageWidth = Math.Max(0, dto.MaxPageWidth);
            PageFontSize = Math.Clamp(dto.PageFontSize, 0, 40);
            MinPageFontSize = Math.Clamp(dto.MinPageFontSize, 0, 40);
            PageFontFamily = dto.PageFontFamily ?? "";
            // 背景色调：读到的 Id 不在预设表里则回退"跟随网页"（避免无效色值污染所有页面）
            PageBgTintId = PageBgTints.Get(dto.PageBgTintId).ColorHex != null && !string.IsNullOrWhiteSpace(dto.PageBgTintId)
                ? dto.PageBgTintId.Trim() : "none";
            // 阅读模式偏好：配色 Id 不在有效列表则回退"跟随浏览器主题"；栏宽/字号缩放夹取到合法区间
            var readerTheme = (dto.ReaderThemeId ?? "").Trim();
            ReaderThemeId = Array.IndexOf(ReaderThemeIds, readerTheme) >= 0 ? readerTheme : "";
            ReaderColumnWidthEm = Math.Clamp(dto.ReaderColumnWidthEm, 0, 120);
            ReaderFontScalePct = Math.Clamp(dto.ReaderFontScalePct, 80, 160);
            DownloadFolder = dto.DownloadFolder ?? "";
            DownloadConfirmEnabled = dto.DownloadConfirmEnabled;
            DownloadAutoSaveExtensions = dto.DownloadAutoSaveExtensions ?? [];
            DownloadSegments = Math.Clamp(dto.DownloadSegments, 1, 16);
            CaptureHotkey = dto.CaptureHotkey == 0 ? 0 : dto.CaptureHotkey;
            RecordingHotkey = dto.RecordingHotkey == 0 ? 0 : dto.RecordingHotkey;
            ReaderHotkey = dto.ReaderHotkey == 0 ? 0 : dto.ReaderHotkey;
            SplitHotkey = dto.SplitHotkey == 0 ? 0 : dto.SplitHotkey;
            RecordingFolder = dto.RecordingFolder ?? "";
            RecordingFps = Math.Clamp(dto.RecordingFps, 5, 60);
            RecordingAudioEnabled = dto.RecordingAudioEnabled;
            RecordingMicEnabled = dto.RecordingMicEnabled;
            RecordingMicDeviceId = dto.RecordingMicDeviceId ?? "";
            RecordingMicNoiseReduction = dto.RecordingMicNoiseReduction;
            SiteZooms = dto.SiteZooms ?? [];

            // 旧版 WebDAV 密码是明文存 settings.json：首次读到非空值则迁移进 SecretStore（DPAPI）；
            // Save() 不再写该字段，下次保存即从 settings.json 清除明文
            if (!string.IsNullOrEmpty(dto.WebDavPassword) && string.IsNullOrEmpty(SecretStore.WebDavPassword))
                SecretStore.WebDavPassword = dto.WebDavPassword;

            if (!string.IsNullOrWhiteSpace(dto.LlmBaseUrl)) LlmBaseUrl = dto.LlmBaseUrl.Trim();
            LlmModel = dto.LlmModel ?? "";
            if (!string.IsNullOrWhiteSpace(dto.LessonEngineUrl)) LessonEngineUrl = dto.LessonEngineUrl.Trim();
            // 老配置没有这个字段（0）：保持默认的「稍放大」，投影到教室后排更清楚
            if (dto.LessonFontScalePct > 0)
                LessonFontScalePct = Math.Clamp(dto.LessonFontScalePct, 80, 140);
            if (dto.LessonZoomPct > 0)
                LessonZoomPct = Math.Clamp(dto.LessonZoomPct, 80, 200);
            if (dto.LessonFontTitlePct > 0) LessonFontTitlePct = Math.Clamp(dto.LessonFontTitlePct, 60, 180);
            if (dto.LessonFontStemPct > 0) LessonFontStemPct = Math.Clamp(dto.LessonFontStemPct, 60, 180);
            if (dto.LessonFontBoardPct > 0) LessonFontBoardPct = Math.Clamp(dto.LessonFontBoardPct, 60, 180);
            if (dto.LessonFontAnswerPct > 0) LessonFontAnswerPct = Math.Clamp(dto.LessonFontAnswerPct, 60, 180);
            if (dto.LessonFontFigurePct > 0) LessonFontFigurePct = Math.Clamp(dto.LessonFontFigurePct, 60, 180);
            if (dto.LessonFontCalloutPct > 0) LessonFontCalloutPct = Math.Clamp(dto.LessonFontCalloutPct, 60, 180);
            if (dto.LessonFontCaptionPct > 0) LessonFontCaptionPct = Math.Clamp(dto.LessonFontCaptionPct, 60, 180);
            var preset = (dto.LessonLayoutPreset ?? "").Trim();
            LessonLayoutPreset = preset is "standard" or "board" or "figure" ? preset : "standard";
            LessonCaptionsOn = dto.LessonCaptionsOn;
            LlmMarkingModel = dto.LlmMarkingModel ?? "";
            // 端点列表：丢掉没有服务地址的残条目（手工编辑 settings.json 写坏时不至于凭空多出空选项）
            LlmEndpoints = (dto.LlmEndpoints ?? []).Where(e => !string.IsNullOrWhiteSpace(e.BaseUrl)).ToList();
            LlmMarkingEndpointId = dto.LlmMarkingEndpointId ?? "";
            LlmProfileCloudEnabled = dto.LlmProfileCloudEnabled;
            LlmProfileLocalChangedAt = dto.LlmProfileLocalChangedAt;
            LlmProfileCloudUpdatedAt = dto.LlmProfileCloudUpdatedAt ?? "";
            LlmModelByBase = dto.LlmModelByBase ?? new Dictionary<string, string>();
            LlmTranslateEnabled = dto.LlmTranslateEnabled;
            // 老版本默认是 http；升级后自动切到 https（服务器自签证书 + 客户端指纹校验）
            if (!string.IsNullOrWhiteSpace(dto.CampusServerBase))
                CampusServerBase = CampusTls.NormalizeServerBase(dto.CampusServerBase);
            CampusPhone = dto.CampusPhone ?? "";
            CloudSyncUseWebDav = dto.CloudSyncUseWebDav;
            Rubrics = dto.Rubrics ?? [];
            RubricId = dto.RubricId ?? "";
            MarkingImageMaxEdge = dto.MarkingImageMaxEdge;
            AnnotateShowAnswers = dto.AnnotateShowAnswers;
            ScoreAutoUpload = dto.ScoreAutoUpload;
            LlmMarkingConcurrency = Math.Clamp(dto.LlmMarkingConcurrency, 1, 20);
            // 旧版会自动把默认值 65536（或手填的旧值）写进 settings.json：没有新标记就视为没设置过，
            // 升级后默认不发送 max_tokens，跟随模型 / 厂商默认（用户可在设置里重新明确填写）
            LlmMaxOutputTokensConfigured = dto.LlmMaxOutputTokensConfigured && dto.LlmMaxOutputTokens > 0;
            LlmMaxOutputTokens = LlmMaxOutputTokensConfigured ? NormalizeMaxOutputTokens(dto.LlmMaxOutputTokens) : 0;
            LlmReasoningEffort = NormalizeReasoningEffort(dto.LlmReasoningEffort);
            SkippedUpdateVersion = dto.SkippedUpdateVersion ?? "";
            EnsureRubrics();
        }
        catch
        {
            // 配置损坏不影响启动，回退默认值
        }
    }

    /// <summary>保证始终至少有一套可用评分标准，且当前选择有效（首次运行自动内置一套示例）。</summary>
    private static void EnsureRubrics()
    {
        Rubrics = (Rubrics ?? []).Where(r => r is not null).ToList();
        foreach (var r in Rubrics)
        {
            if (string.IsNullOrWhiteSpace(r.Id)) r.Id = Guid.NewGuid().ToString("N")[..8];
            r.Items ??= [];
        }
        if (Rubrics.Count == 0) Rubrics.Add(MarkingRubric.BuiltinDefault());
        if (Rubrics.All(r => r.Id != RubricId)) RubricId = Rubrics[0].Id;
    }

    public static void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(new Dto
                {
                    HomePage = HomePage,
                    SearchEngineId = SearchEngineId,
                    AdBlockEnabled = AdBlockEnabled,
                    BackgroundThrottleEnabled = BackgroundThrottleEnabled,
                    ShowStatusBar = ShowStatusBar,
                    PasswordAutosaveEnabled = PasswordAutosaveEnabled,
                    ThemeId = ThemeId,
                    Language = Language,
                    MaxPageWidth = MaxPageWidth,
                    PageFontSize = PageFontSize,
                    MinPageFontSize = MinPageFontSize,
                    PageFontFamily = PageFontFamily,
                    PageBgTintId = PageBgTintId,
                    ReaderThemeId = ReaderThemeId,
                    ReaderColumnWidthEm = ReaderColumnWidthEm,
                    ReaderFontScalePct = ReaderFontScalePct,
                    DownloadFolder = DownloadFolder,
                    DownloadConfirmEnabled = DownloadConfirmEnabled,
                    DownloadAutoSaveExtensions = DownloadAutoSaveExtensions,
                    DownloadSegments = DownloadSegments,
                    CaptureHotkey = CaptureHotkey,
                    RecordingHotkey = RecordingHotkey,
                    ReaderHotkey = ReaderHotkey,
                    SplitHotkey = SplitHotkey,
                    RecordingFolder = RecordingFolder,
                    RecordingFps = RecordingFps,
                    RecordingAudioEnabled = RecordingAudioEnabled,
                    RecordingMicEnabled = RecordingMicEnabled,
                    RecordingMicDeviceId = RecordingMicDeviceId,
                    RecordingMicNoiseReduction = RecordingMicNoiseReduction,
                    SiteZooms = SiteZooms,
                    WebDavUrl = WebDavUrl,
                    WebDavUser = WebDavUser
                    // 注意：WebDavPassword / HfToken 属敏感凭据，一律经 SecretStore（DPAPI）保存，不写进 settings.json
                    ,
                    LlmBaseUrl = LlmBaseUrl,
                    LlmModel = LlmModel,
                    LessonEngineUrl = LessonEngineUrl,
                    LessonFontScalePct = LessonFontScalePct,
                    LessonZoomPct = LessonZoomPct,
                    LessonFontTitlePct = LessonFontTitlePct,
                    LessonFontStemPct = LessonFontStemPct,
                    LessonFontBoardPct = LessonFontBoardPct,
                    LessonFontAnswerPct = LessonFontAnswerPct,
                    LessonFontFigurePct = LessonFontFigurePct,
                    LessonFontCalloutPct = LessonFontCalloutPct,
                    LessonFontCaptionPct = LessonFontCaptionPct,
                    LessonLayoutPreset = LessonLayoutPreset,
                    LessonCaptionsOn = LessonCaptionsOn,
                    LlmMarkingModel = LlmMarkingModel,
                    LlmEndpoints = LlmEndpoints,
                    LlmMarkingEndpointId = LlmMarkingEndpointId,
                    LlmProfileCloudEnabled = LlmProfileCloudEnabled,
                    LlmProfileLocalChangedAt = LlmProfileLocalChangedAt,
                    LlmProfileCloudUpdatedAt = LlmProfileCloudUpdatedAt,
                    Rubrics = Rubrics,
                    RubricId = RubricId,
                    MarkingImageMaxEdge = MarkingImageMaxEdge,
                    AnnotateShowAnswers = AnnotateShowAnswers,
                    ScoreAutoUpload = ScoreAutoUpload,
                    LlmMarkingConcurrency = LlmMarkingConcurrency,
                    LlmMaxOutputTokens = LlmMaxOutputTokens,
                    LlmMaxOutputTokensConfigured = LlmMaxOutputTokensConfigured,
                    LlmReasoningEffort = LlmReasoningEffort,
                    SkippedUpdateVersion = SkippedUpdateVersion,
                    LlmModelByBase = LlmModelByBase,
                    LlmTranslateEnabled = LlmTranslateEnabled,
                    CampusServerBase = CampusServerBase,
                    CampusPhone = CampusPhone,
                    CloudSyncUseWebDav = CloudSyncUseWebDav
                },
                new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // 写配置失败不影响浏览器使用
        }
    }
}
