using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Nova.Browser;

/// <summary>
/// 页级规划与硬校验（做减法后的简洁版）。
/// <para>规划：先让模型只排「课堂动作序列」——每页标题 / 页型 / 学生做 / 分钟 / 核心 / 删减，不写正文。</para>
/// <para>校验：只保留对「课堂能不能上」有意义的检查——定义页有定义、题目对象可见、死页、时长、核心页、
/// 题面有没有问句；步骤时间线在最后统一编译。</para>
/// </summary>
public static partial class DeckPlan
{
    private static readonly string[] PageTypes =
    [
        "cover", "demo", "compare", "cardgrid", "predict", "drag-sort",
        "define", "practice", "layered", "summary", "homework", "generic",
    ];

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>
    /// 解析页级插图：`figures: [{id, src, caption, anchor, layout, width, alt}]`。
    /// 只保留路径等元数据；图片内容由 BuildLessonFromYaml 按规划文件目录读取并内嵌。
    /// </summary>
    private static List<WholeFigure> YamlFigures(List<object?> items)
    {
        var list = new List<WholeFigure>();
        foreach (var item in items)
        {
            if (item is not Dictionary<string, object?> m) continue;
            var src = YamlStr(m, "src");
            if (src.Length == 0) continue;
            var layout = YamlStr(m, "layout").Trim().ToLowerInvariant();
            if (layout.Length == 0) layout = "right";
            var width = ParseNum(YamlStr(m, "width"));
            if (width <= 0) width = 0.3;
            var afterRaw = YamlStr(m, "after_block");
            if (afterRaw.Length == 0) afterRaw = YamlStr(m, "afterBlock");
            var afterBlock = -2;
            if (afterRaw.Trim().Length > 0) afterBlock = (int)Math.Round(ParseNum(afterRaw));
            list.Add(new WholeFigure
            {
                Id = Trim(YamlStr(m, "id"), 40),
                Src = src,
                Caption = Trim(YamlStr(m, "caption"), 60),
                Anchor = Trim(YamlStr(m, "anchor"), 60),
                Layout = layout,
                Width = width,
                Alt = Trim(YamlStr(m, "alt"), 120),
                Step = (int)Math.Round(ParseNum(YamlStr(m, "step"))),
                AfterBlock = afterBlock,
            });
        }
        return list.Take(4).ToList();
    }

    /// <summary>
    /// 解析页级外部教具：`embed: {src, caption, layout, height, alt}`。
    /// 只收本地 HTML 路径；正文由装配阶段按 lesson.yaml 目录读入（单文件离线）。
    /// </summary>
    private static WholeEmbed? YamlEmbed(Dictionary<string, object?>? m)
    {
        if (m is null) return null;
        var src = YamlStr(m, "src");
        if (src.Length == 0) return null;
        var layout = YamlStr(m, "layout").Trim().ToLowerInvariant();
        if (layout is not ("bottom" or "top" or "right" or "left")) layout = "bottom";
        var afterRaw = YamlStr(m, "after_block");
        if (afterRaw.Length == 0) afterRaw = YamlStr(m, "afterBlock");
        var afterBlock = -2;
        if (afterRaw.Trim().Length > 0) afterBlock = (int)Math.Round(ParseNum(afterRaw));
        return new WholeEmbed
        {
            Src = src,
            Caption = Trim(YamlStr(m, "caption"), 40),
            Layout = layout,
            Height = Math.Clamp(ParseNum(YamlStr(m, "height")), 0, 1),
            Alt = Trim(YamlStr(m, "alt"), 120),
            Step = (int)Math.Round(ParseNum(YamlStr(m, "step"))),
            AfterBlock = afterBlock,
        };
    }

    /// <summary>外部教具单文件体积上限：5MB（复杂 3D / 仿真也够用；再大就该拆或压缩素材）。</summary>
    public const int EmbedMaxBytes = 5 * 1024 * 1024;

    /// <summary>
    /// 按 <paramref name="baseDir"/> 把 embed.src 指向的 HTML 读进内存（播放时走 iframe srcdoc）。
    /// 读不到就留空 Html，由 Check 报「缺包间」；课件保持单文件。返回成功内联的个数。
    /// </summary>
    private static int ResolveEmbeds(WholeLesson lesson, string baseDir)
    {
        if (baseDir.Length == 0) return 0;
        var done = 0;
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
        {
            var e = s.Embed;
            if (e is null || e.Html.Length > 0 || e.Src.Length == 0) continue;
            var html = ReadEmbedHtml(e.Src, baseDir, "");
            if (html is null) continue;
            e.Html = html;
            e.BaseDir = baseDir;
            done++;
        }
        return done;
    }

    /// <summary>
    /// 读外部教具正文（只收本地单文件 HTML）：先按 <paramref name="baseDir"/>（lesson.yaml 所在目录），
    /// 再按 <paramref name="deckDir"/>（课件所在目录，编辑器插入的教具在 assets/教具/）。
    /// 读不到返回 null，由调用方保留已有正文 / 报「缺包间」。
    /// </summary>
    public static string? ReadEmbedHtml(string src, string baseDir, string deckDir)
    {
        var rel = (src ?? "").Replace('\\', '/').TrimStart('/');
        if (rel.Length == 0 || rel.Contains("://")) return null;
        foreach (var dir in new[] { baseDir, deckDir })
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var path = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) continue;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".html" or ".htm")) continue;
            try
            {
                if (new FileInfo(path).Length > EmbedMaxBytes) continue;
                return File.ReadAllText(path);
            }
            catch { /* 读不到就试下一个目录 */ }
        }
        return null;
    }

    /// <summary>
    /// 把 figures 的 src 按 <paramref name="baseDir"/>（lesson.yaml 所在目录）读成 data URI。
    /// 课件保持单文件：拷到别的电脑、投到一体机都不用再带图片目录。返回成功内嵌的张数。
    /// </summary>
    private static int ResolveFigures(WholeLesson lesson, string baseDir)
    {
        if (baseDir.Length == 0) return 0;
        var done = 0;
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
        foreach (var f in s.Figures)
        {
            if (f.Data.Length > 0 || f.Src.Length == 0) continue;
            var rel = f.Src.Replace('\\', '/').TrimStart('/');
            var path = Path.Combine(baseDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) continue;
            var mime = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".svg" => "image/svg+xml",
                _ => "",
            };
            if (mime.Length == 0) continue;
            try
            {
                f.Data = "data:" + mime + ";base64," + Convert.ToBase64String(File.ReadAllBytes(path));
                done++;
            }
            catch { /* 读不到就留给校验器报「缺图」 */ }
        }
        return done;
    }

    /// <summary>
    /// 页级几何图（YAML `geo`）：整棵子树按 JSON 规则取值，直接反序列化成 geo 块——
    /// 与编辑器 / 课件数据同一套字段（objects / shapes / marks），不另写一套解析。
    /// </summary>
    private static WholeBlock? YamlGeo(Dictionary<string, object?>? m)
    {
        if (m is null) return null;
        try
        {
            PreprocessGeoCoordExprs(m);
            ResolveCellNames(m);
            var json = JsonSerializer.Serialize(NormalizeYamlJson(m));
            var b = JsonSerializer.Deserialize<WholeBlock>(json, JsonOpts);
            if (b is null) return null;
            b.Type = "geo";
            // rotate 的字段别名：需求单写 sweep / endLabel，家族化原型写 angle / imageLabels —— 两套都收
            if (string.Equals(b.Anim, "rotate", StringComparison.OrdinalIgnoreCase))
            {
                if (b.Sweep == 0) b.Sweep = b.Angle;
                if (b.EndLabel.Length == 0 && b.ImageLabels.Count > 0) b.EndLabel = b.ImageLabels[0];
            }
            return b;
        }
        catch { return null; }
    }

    /// <summary>
    /// 任意展开图 cells 允许写点名（[[A,B,C,D],…]）而不是坐标：用同一 geo 块里的 point 定义换成 [x,y]，
    /// 模型不用手抄 24 个坐标，相邻格也天然共用同一点（铰链识别不会因四舍五入断掉）。
    /// </summary>
    private static void ResolveCellNames(Dictionary<string, object?> m)
    {
        if (!m.TryGetValue("cells", out var co) || co is not List<object?> cells) return;
        var ids = new Dictionary<string, (double X, double Y)>(StringComparer.Ordinal);
        if (m.TryGetValue("objects", out var oo) && oo is List<object?> objects)
        {
            foreach (var o in objects)
            {
                if (o is not Dictionary<string, object?> om) continue;
                var id = YamlStr(om, "id").Trim();
                var type = YamlStr(om, "type").Trim().ToLowerInvariant();
                if (id.Length == 0 || (type.Length > 0 && type != "point")) continue;
                if (double.TryParse(YamlStr(om, "x"), out var x) && double.TryParse(YamlStr(om, "y"), out var y))
                    ids[id] = (x, y);
            }
        }
        foreach (var c in cells)
        {
            if (c is not List<object?> pts) continue;
            for (var i = 0; i < pts.Count; i++)
            {
                if (pts[i] is not string sid) continue;
                if (ids.TryGetValue(sid.Trim(), out var q))
                    pts[i] = new List<object?> { q.X, q.Y };
            }
        }
    }

    /// <summary>深拷贝一个 geo 块（导入的规划可能被多页 / 多次装配共用）。</summary>
    private static WholeBlock CopyGeo(WholeBlock g) => new()
    {
        Type = "geo",
        Caption = g.Caption,
        Step = g.Step,
        Anim = g.Anim, Duration = g.Duration, Preset = g.Preset,
        R = g.R, H = g.H, R1 = g.R1, R2 = g.R2,
        Sweep = g.Sweep, Angle = g.Angle, EndLabel = g.EndLabel,
        ImageLabels = new List<string>(g.ImageLabels),
        Axis = new List<string>(g.Axis),
        Side = g.Side, FoldAngle = g.FoldAngle, Overlap = g.Overlap,
        Net = g.Net, NetDims = new List<double>(g.NetDims), NetWhich = g.NetWhich, NetMode = g.NetMode,
        Cells = g.Cells.Select(c => c.Select(p => new List<double>(p)).ToList()).ToList(),
        Center = g.Center, Dx = g.Dx, Dy = g.Dy, From = g.From, To = g.To, K = g.K,
        Crease = g.Crease is null ? null : new WholeCrease
        {
            PerpBisector = new List<string>(g.Crease.PerpBisector), Vertex = g.Crease.Vertex,
            Onto = new List<string>(g.Crease.Onto), Through = g.Crease.Through,
            Near = g.Crease.Near, Side = g.Crease.Side,
        },
        Objects = g.Objects.Select(o => new GeoObject
        {
            Id = o.Id, Type = o.Type, A = o.A, B = o.B, P = o.P, Ratio = o.Ratio,
            XExpr = o.XExpr, YExpr = o.YExpr,
            Line = new List<string>(o.Line), L1 = new List<string>(o.L1), L2 = new List<string>(o.L2),
            X = o.X, Y = o.Y,
            C1 = o.C1, C2 = o.C2, Center = o.Center, R1 = o.R1, R2 = o.R2,
            Through1 = new List<string>(o.Through1), Through2 = new List<string>(o.Through2), Side = o.Side,
            Src = o.Src, Dx = o.Dx, Dy = o.Dy, Ang = o.Ang, K = o.K, Gen = o.Gen,
            Orbit = o.Orbit is null ? null : new WholeOrbit { Center = o.Orbit.Center, R = o.Orbit.R, Deg = o.Orbit.Deg },
        }).ToList(),
        Shapes = g.Shapes.Select(sh => new GeoShape
        {
            Type = sh.Type, Pts = sh.Pts.Select(p => new List<double>(p)).ToList(),
            Names = new List<string>(sh.Names), Label = sh.Label, Labels = new List<string>(sh.Labels),
            Expr = sh.Expr, Range = sh.Range, Step = sh.Step, Until = sh.Until, Dash = sh.Dash, Major = sh.Major,
            Center = sh.Center, R = sh.R, FromDeg = sh.FromDeg, ToDeg = sh.ToDeg,
            Through = new List<string>(sh.Through), Near = sh.Near, Span = sh.Span, Color = sh.Color,
            Width = sh.Width, Dot = sh.Dot, Gen = sh.Gen, Fixed = sh.Fixed,
            LabelDx = new List<double>(sh.LabelDx), LabelDy = new List<double>(sh.LabelDy),
        }).ToList(),
        Marks = g.Marks.Select(mk => new GeoMark
        {
            Type = mk.Type, At = mk.At, From = mk.From, To = mk.To, Label = mk.Label, Side = mk.Side, Step = mk.Step,
            Radius = mk.Radius, Color = mk.Color, Until = mk.Until, LabelDx = mk.LabelDx, LabelDy = mk.LabelDy,
        }).ToList(),
    };

    /// <summary>深拷贝一个卡片小图（导入的规划可能被多页 / 多次装配共用）。</summary>
    internal static WholeCardGeo? CopyCardGeo(WholeCardGeo? g)
    {
        if (g is null) return null;
        var b = CopyGeo(new WholeBlock
        {
            Caption = g.Caption, Anim = g.Anim, Duration = g.Duration,
            Objects = g.Objects ?? [], Shapes = g.Shapes ?? [], Marks = g.Marks ?? [],
        });
        return new WholeCardGeo
        {
            Caption = b.Caption, Anim = b.Anim, Duration = b.Duration,
            Objects = b.Objects, Shapes = b.Shapes, Marks = b.Marks,
        };
    }

    /// <summary>一页的规划：只描述课堂动作，不承载正文。</summary>
    public sealed class PagePlan
    {
        public string Title { get; set; } = "";
        public string Type { get; set; } = "";
        public string Do { get; set; } = "";
        public double Minutes { get; set; }
        public bool Core { get; set; }
        public int Cut { get; set; }

        /// <summary>拖拽页的筐名（来自 YAML 的 items，例如「是方程」「不是方程」）。</summary>
        public List<string> WidgetBins { get; set; } = [];
        /// <summary>拖拽页的卡片（Text + 正确筐下标）；导入后强制使用，不让模型另编。</summary>
        public List<PlannedCard> Cards { get; set; } = [];
        /// <summary>滑块探究件（YAML widget.kind=slider）；导入后原样落地。</summary>
        public WholeWidget? Slider { get; set; }

        /// <summary>导入的揭示内容（答案 / 规范解答）：导入规划时原样使用，不采用模型写的解答。</summary>
        public List<string> Reveals { get; set; } = [];

        /// <summary>每条揭示绑定的题干对象（与 Reveals 同下标，空 = 不绑定，`*` = 通用结论）。</summary>
        public List<string> RevealOn { get; set; } = [];
        /// <summary>每条揭示的字号倍率 / 字体 / 语义色（与 Reveals 同下标；0 / 空 = 默认）。</summary>
        public List<double> RevealScales { get; set; } = [];
        public List<string> RevealFonts { get; set; } = [];
        public List<string> RevealColors { get; set; } = [];

        // 元素级字号 / 字体（YAML 页级字段：compareScale/compareFont 等；scale=0 / font 空 = 未写，不覆盖）
        public double ItemsScale { get; set; }
        public string ItemsFont { get; set; } = "";
        public double CompareScale { get; set; }
        public string CompareFont { get; set; } = "";
        public double CardGridScale { get; set; }
        public string CardGridFont { get; set; } = "";
        public double FooterScale { get; set; }
        public string FooterFont { get; set; } = "";
        public double StepsScale { get; set; }
        public string StepsFont { get; set; } = "";
        public double TableScale { get; set; }
        public string TableFont { get; set; } = "";
        public double DistributeScale { get; set; }
        public string DistributeFont { get; set; } = "";
        public double ErrorPairScale { get; set; }
        public string ErrorPairFont { get; set; } = "";

        /// <summary>页级插图（YAML `figures`）：装配时按规划文件目录读图并内嵌为 data URI。</summary>
        public List<WholeFigure> Figures { get; set; } = [];

        /// <summary>页级外部教具（YAML `embed`）：装配时按规划文件目录读入 HTML 正文，单文件离线。</summary>
        public WholeEmbed? Embed { get; set; }

        /// <summary>并列条目（YAML `items`，题组 / 多问 / 分层题）：渲染成悬挂缩进的列表。</summary>
        public List<string> ListItems { get; set; } = [];

        /// <summary>对比卡（YAML `compare`，恰好 2 张）：两张卡并排 + 中间 VS。</summary>
        public List<WholeCompareCard> Compare { get; set; } = [];

        /// <summary>卡片网格（YAML `cardGrid`，1–8 张）：卡片是原语，布局由容器自动决定。</summary>
        public List<WholeCompareCard> CardGrid { get; set; } = [];

        /// <summary>卡片网格是否对立（仅 2 卡时有效）：true 中间加 VS，等价于对比卡。</summary>
        public bool CardGridVs { get; set; }

        /// <summary>卡片网格逐卡揭示：每张卡各占一拍（按 ①②③④ 顺序）。</summary>
        public bool CardGridEach { get; set; }

        /// <summary>表格（YAML `table`，1–8 行数据 + 1–2 行表头）。</summary>
        public WholeTable? Table { get; set; }

        /// <summary>
        /// 渲染器插件（`renderers/` 里登记的 type，如 journey）：键 = type，值 = 该页的原始数据。
        /// 插件只负责渲染，步号 / 编辑器 / 校验仍由 Nova 侧统一处理。
        /// </summary>
        public Dictionary<string, JsonElement> Plugins { get; set; } = new(StringComparer.Ordinal);

        /// <summary>对比页底部的结论条（YAML `footer`）。</summary>
        public string Footer { get; set; } = "";

        /// <summary>流程条（YAML `steps`，灵犀《steps 流水线实现规格》）：2–8 步先后流程。</summary>
        public List<WholeStep> Steps { get; set; } = [];

        /// <summary>流程条布局：horizontal / vertical；空 = 纵向流水线（v4 起不再按步数自动横向，横向要显式写）。</summary>
        public string StepsLayout { get; set; } = "";

        /// <summary>分配律展开（YAML `distribute`）：因数同时乘进括号内每一项，三行逐列对齐。</summary>
        public WholeDistribute? Distribute { get; set; }

        /// <summary>易错对比卡（YAML `errorPair`）：正确 / 错误并排，只高亮变号的那一处。</summary>
        public WholeErrorPair? ErrorPair { get; set; }

        /// <summary>移项搬家图（YAML `moveVisual`）：上下两行 + 交叉箭头 + 定义 / 依据，替代 reveals 文字。</summary>
        public WholeMoveVisual? MoveVisual { get; set; }

        /// <summary>导入的题干（学生屏幕上要原样看到的文字）：导入规划时覆盖模型写的题干。</summary>
        public string Stem { get; set; } = "";

        /// <summary>页级几何图（YAML `geo`）：构造点 / 图元 / 标注原样落地，屏幕上的图不再靠模型写。</summary>
        public WholeBlock? Geo { get; set; }

        /// <summary>define 页重点框标题（YAML `boxCaption`，≤12 字）：引入 / 方法 / 情境 / 类比…，空 = 「定义」。</summary>
        public string BoxCaption { get; set; } = "";
    }

    /// <summary>页级规划里的一张拖拽卡。</summary>
    public sealed class PlannedCard
    {
        public string Text { get; set; } = "";
        public int Bin { get; set; } = -1;
    }

    private sealed class PlanReply
    {
        public List<PlanCycle>? Cycles { get; set; }
    }

    private sealed class PlanCycle
    {
        public int Index { get; set; }
        public List<PagePlan>? Pages { get; set; }
    }

    /// <summary>解析页级规划。环节序号 1 起；没写序号按出现顺序。解析失败返回空表，不阻断生成。</summary>
    public static Dictionary<int, List<PagePlan>> Parse(string? text, int cycleCount)
    {
        var result = new Dictionary<int, List<PagePlan>>();
        if (string.IsNullOrWhiteSpace(text) || cycleCount <= 0) return result;
        var json = ExtractObject(text!);
        if (json.Length == 0) return result;

        PlanReply? reply = null;
        try
        {
            reply = JsonSerializer.Deserialize<PlanReply>(JsonRepair.Repair(json), JsonOpts);
        }
        catch
        {
            try { reply = JsonRepair.Salvage<PlanReply>(json, JsonOpts); }
            catch { /* 规划失败不影响正文生成 */ }
        }
        if (reply?.Cycles is null) return result;

        for (var i = 0; i < reply.Cycles.Count; i++)
        {
            var c = reply.Cycles[i];
            if (c?.Pages is null || c.Pages.Count == 0) continue;
            var ci = c.Index >= 1 ? c.Index - 1 : i;
            if (ci < 0 || ci >= cycleCount || result.ContainsKey(ci)) continue;
            result[ci] = c.Pages
                .Where(p => p is not null)
                .Select(p => new PagePlan
                {
                    Title = Trim(p.Title, 40),
                    Type = NormalizeType(p.Type),
                    Do = Trim(p.Do, 120),
                    Minutes = Math.Clamp(p.Minutes, 0, 40),
                    Core = p.Core,
                    Cut = Math.Clamp(p.Cut, 0, 99),
                })
                .Where(p => p.Title.Length > 0 || p.Type.Length > 0)
                .Take(8)
                .ToList();
        }
        return result;
    }

    /// <summary>
    /// 导入现成的页级规划：支持 JSON（同 <see cref="Parse"/>）、YAML 与 Markdown / 制表符表格。
    /// 表格列：环节 | 标题 | 页型 | 学生做 | 分钟 | 核心 | 删减（表头可少列，按列名识别）。
    /// YAML 两种写法：<c>cycles: [{name, pages: [...]}]</c>，或平铺 <c>pages / slides</c>（每页用 cycle 标环节）。
    /// </summary>
    public static Dictionary<int, List<PagePlan>> ParseDoc(string? text, IReadOnlyList<string> cycleLabels)
    {
        var result = new Dictionary<int, List<PagePlan>>();
        if (string.IsNullOrWhiteSpace(text) || cycleLabels.Count == 0) return result;
        var body = text.Trim();
        if (body.StartsWith('{') || body.StartsWith('['))
            return Parse(body, cycleLabels.Count);
        if (LooksLikeYaml(body))
            return ParseYamlPlan(body, cycleLabels);

        var rows = new List<string[]>();
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("```")) continue;
            if (line.Contains('|'))
            {
                var cells = line.Trim('|').Split('|').Select(x => x.Trim()).ToArray();
                if (cells.All(x => x.Length == 0 || x.All(ch => ch is '-' or ':'))) continue;
                rows.Add(cells);
            }
            else if (line.Contains('\t'))
            {
                rows.Add(line.Split('\t').Select(x => x.Trim()).ToArray());
            }
            else
            {
                var cells = Regex.Split(line, @"\s{2,}")
                    .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
                if (cells.Length >= 3) rows.Add(cells);
            }
        }
        if (rows.Count == 0) return result;

        var first = rows[0];
        var hasHeader = first.Any(c => c is "标题" or "页标题" or "页型" or "学生做" or "学生要做");
        var col = new Dictionary<string, int>(StringComparer.Ordinal);
        if (hasHeader)
        {
            for (var i = 0; i < first.Length; i++)
            {
                var key = first[i] switch
                {
                    "环节" or "环节名" or "cycle" => "cycle",
                    "标题" or "页标题" or "页面" or "title" => "title",
                    "页型" or "类型" or "type" => "type",
                    "学生做" or "学生要做" or "动作" or "do" => "do",
                    "分钟" or "时长" or "minutes" => "minutes",
                    "核心" or "core" => "core",
                    "删减" or "删减顺序" or "cut" => "cut",
                    _ => "",
                };
                if (key.Length > 0 && !col.ContainsKey(key)) col[key] = i;
            }
            rows.RemoveAt(0);
        }
        else
        {
            col["cycle"] = 0; col["title"] = 1; col["type"] = 2; col["do"] = 3;
            col["minutes"] = 4; col["core"] = 5; col["cut"] = 6;
        }

        var groups = new Dictionary<string, List<PagePlan>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var row in rows)
        {
            string Cell(string key) =>
                col.TryGetValue(key, out var i) && i >= 0 && i < row.Length ? row[i].Trim() : "";
            var title = Cell("title");
            var type = NormalizeType(Cell("type"));
            if (title.Length == 0 && type.Length == 0) continue;
            var plan = new PagePlan
            {
                Title = Trim(title, 40),
                Type = type,
                Do = Trim(Cell("do"), 120),
                Minutes = ParseNum(Cell("minutes")),
                Core = Cell("core") is "是" or "√" or "true" or "True" or "1" or "核心",
                Cut = (int)Math.Clamp(ParseNum(Cell("cut")), 0, 99),
            };
            var key = Cell("cycle");
            if (!groups.TryGetValue(key, out var list))
            {
                list = [];
                groups[key] = list;
                order.Add(key);
            }
            list.Add(plan);
        }

        for (var gi = 0; gi < order.Count; gi++)
        {
            var ci = MatchCycle(order[gi], cycleLabels);
            if (ci < 0) ci = gi;
            if (ci >= cycleLabels.Count) ci = cycleLabels.Count - 1;
            if (result.ContainsKey(ci)) continue;
            result[ci] = groups[order[gi]].Take(8).ToList();
        }
        return result;
    }

    // ── YAML 页级规划：给 WPS 灵犀 / 模型产出的 lesson.yaml 直接用 ──

    /// <summary>首行是 lesson / meta / slides / pages / cycles / plan 这类键，就当 YAML 处理。</summary>
    private static bool LooksLikeYaml(string body)
    {
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("---")) continue;
            return Regex.IsMatch(line, @"^(lesson|meta|slides|pages|cycles|plan|环节|页面)\s*:");
        }
        return false;
    }

    /// <summary>
    /// YAML → 页级规划。形状 A：<c>cycles: [{name/index, pages: [...]}]</c>；
    /// 形状 B：平铺 <c>pages / slides</c>，每页用 <c>cycle</c>（序号或环节名）标归属；
    /// 整份都没标环节时，按顺序平均分到各环节（不阻断生成）。
    /// </summary>
    private static Dictionary<int, List<PagePlan>> ParseYamlPlan(string text, IReadOnlyList<string> cycleLabels)
    {
        var result = new Dictionary<int, List<PagePlan>>();
        Dictionary<string, object?>? root;
        try { root = YamlLite(text) as Dictionary<string, object?>; }
        catch { return result; }
        if (root is null) return result;

        // 形状 A：按环节分组
        var cycles = YamlList(root, "cycles");
        if (cycles.Count > 0)
        {
            var groups = new List<(int? Ci, string Name, List<PagePlan> Pages)>();
            foreach (var item in cycles)
            {
                if (item is not Dictionary<string, object?> c) continue;
                var pages = YamlPages(YamlList(c, "pages")).Take(8).ToList();
                if (pages.Count == 0) continue;
                int? ci = null;
                if (int.TryParse(YamlStr(c, "index"), out var idx) && idx >= 1) ci = idx - 1;
                groups.Add((ci, YamlStr(c, "name"), pages));
            }
            AssignYamlGroups(groups, cycleLabels, result);
            return result;
        }

        // 形状 B：平铺列表（相邻同环节的页归一组，保持原顺序）
        var flat = YamlList(root, "pages");
        if (flat.Count == 0) flat = YamlList(root, "slides");
        if (flat.Count == 0) return result;

        var seqGroups = new List<(int? Ci, string Name, List<PagePlan> Pages)>();
        var hasCycle = false;
        var lastKey = "\u0000";
        foreach (var item in flat)
        {
            if (item is not Dictionary<string, object?> m) continue;
            var page = YamlPage(m);
            if (page.Title.Length == 0 && page.Type.Length == 0 && page.Stem.Length == 0 &&
                !PagePlanHasContent(page)) continue;
            var raw = YamlStr(m, "cycle");
            if (raw.Length == 0) raw = YamlStr(m, "part");
            if (raw.Length == 0) raw = YamlStr(m, "环节");
            int? ci = null;
            if (int.TryParse(raw, out var n) && n >= 1) ci = n - 1;
            if (raw.Length > 0) hasCycle = true;
            var key = raw.Length > 0 ? raw : lastKey;   // 没写 cycle 的页跟着上一页
            if (seqGroups.Count == 0 || key != lastKey)
            {
                seqGroups.Add((ci, raw, []));
                lastKey = key;
            }
            var bucket = seqGroups[^1].Pages;
            if (bucket.Count < 8) bucket.Add(page);
        }
        if (hasCycle)
        {
            AssignYamlGroups(seqGroups, cycleLabels, result);
            return result;
        }

        // 兜底：没有任何环节信息 —— 按顺序平均分
        var all = seqGroups.SelectMany(g => g.Pages).ToList();
        if (all.Count == 0) return result;
        var count = Math.Min(cycleLabels.Count, all.Count);
        var size = all.Count / count;
        var rem = all.Count % count;
        var at = 0;
        for (var c = 0; c < count; c++)
        {
            var take = size + (c < rem ? 1 : 0);
            result[c] = all.Skip(at).Take(take).Take(8).ToList();
            at += take;
        }
        return result;
    }

    /// <summary>
    /// 环节配对：先按序号 / 环节名精确配对，配不上的按顺序填空位；
    /// 组数比环节多时（比如灵犀多出「分层练习」），把多出来的并入前一个环节，避免丢页。
    /// 灵犀的环节名（情境引入 / 概念建构 / …）和教案（从算术到方程 / 方程的定义 / …）常常对不上，
    /// 但两边都是教学顺序，所以顺序兜底能把页放回正确的位置。
    /// </summary>
    private static void AssignYamlGroups(List<(int? Ci, string Name, List<PagePlan> Pages)> groups,
        IReadOnlyList<string> cycleLabels, Dictionary<int, List<PagePlan>> result)
    {
        var n = groups.Count;
        var idx = new int[n];
        var used = new HashSet<int>();
        for (var i = 0; i < n; i++)
        {
            var g = groups[i];
            var ci = g.Ci ?? (g.Name.Length > 0 ? MatchCycle(g.Name, cycleLabels) : -1);
            idx[i] = ci >= 0 && ci < cycleLabels.Count && !used.Contains(ci) ? ci : -1;
            if (idx[i] >= 0)
            {
                used.Add(idx[i]);
                result[idx[i]] = g.Pages;
            }
        }

        var start = 0;
        while (start < n)
        {
            if (idx[start] >= 0) { start++; continue; }
            var end = start;
            while (end < n && idx[end] < 0) end++;
            var prev = start == 0 ? -1 : idx[start - 1];
            var next = end < n ? idx[end] : cycleLabels.Count;
            var slots = new List<int>();
            for (var k = prev + 1; k < next && k < cycleLabels.Count; k++)
                if (!used.Contains(k)) slots.Add(k);

            var extra = end - start - slots.Count;
            var assignEnd = end;
            if (extra > 0)
            {
                if (prev >= 0)
                {
                    // 尾段 / 中间多出来的组：并入前一个环节（接在后面）
                    var merged = groups.Skip(start).Take(extra).SelectMany(x => x.Pages).ToList();
                    MergeCyclePages(result, prev, merged, false);
                    start += extra;
                }
                else
                {
                    // 开头多出来的组：前面的照常填空位，最后 extra 组并入后一个环节（放在前面）
                    var merged = groups.Skip(end - extra).Take(extra).SelectMany(x => x.Pages).ToList();
                    var target = next < cycleLabels.Count ? next : cycleLabels.Count - 1;
                    MergeCyclePages(result, target, merged, true);
                    assignEnd = end - extra;
                }
            }
            for (var k = start; k < assignEnd; k++)
            {
                var slot = slots[k - start];
                result[slot] = groups[k].Pages;
                used.Add(slot);
            }
            start = end;
        }
    }

    /// <summary>把一组页并入某个环节（prepend = 放在该环节原有页之前），每环节最多 8 页。</summary>
    private static void MergeCyclePages(Dictionary<int, List<PagePlan>> result, int ci,
        List<PagePlan> pages, bool prepend)
    {
        if (!result.TryGetValue(ci, out var existing))
        {
            result[ci] = pages.Take(8).ToList();
            return;
        }
        result[ci] = (prepend ? pages.Concat(existing) : existing.Concat(pages)).Take(8).ToList();
    }

    private static List<PagePlan> YamlPages(List<object?> items)
        => items.OfType<Dictionary<string, object?>>()
            .Select(YamlPage)
            .Where(p => p.Title.Length > 0 || p.Type.Length > 0)
            .ToList();

    /// <summary>页里有没有实际内容：只写 items / cardGrid / table / figures 的页也是合法页，不能整页丢掉。</summary>
    private static bool PagePlanHasContent(PagePlan p)
        => p.ListItems.Count > 0 || p.Cards.Count > 0 || p.Reveals.Count > 0 || p.Figures.Count > 0
        || p.Embed is not null
        || p.Compare.Count > 0 || p.CardGrid.Count > 0 || p.Steps.Count > 0 || p.Plugins.Count > 0
        || p.Table is not null || p.Distribute is not null || p.ErrorPair is not null
        || p.MoveVisual is not null || p.Geo is not null || p.Footer.Trim().Length > 0;

    private static PagePlan YamlPage(Dictionary<string, object?> m)
    {
        var minutes = ParseNum(YamlStr(m, "minutes"));
        if (minutes <= 0) minutes = ParseNum(YamlStr(m, "min"));
        if (minutes <= 0) minutes = ParseNum(YamlStr(m, "分钟"));
        var pageType = NormalizeType(YamlStr(m, "type"));
        var itemNodes = YamlList(m, "items");
        if (itemNodes.Count == 0) itemNodes = YamlList(m, "cards");
        var (bins, cards) = YamlCards(itemNodes);
        // items 有两种用法：「式子 → 筐」是拖拽卡；「标签｜正文」是并列条目（题组 / 多问 / 分层题）。
        // 只有显式 drag-sort（或没写页型但带箭头）才当拖拽件，其余原样落成列表——
        // 不区分会让题组页的 5 道题被当成「没给卡片」而整段丢掉。
        var asWidget = pageType == "drag-sort" || (pageType.Length == 0 && YamlHasArrows(itemNodes));
        var listItems = new List<string>();
        if (!asWidget)
        {
            bins = [];
            cards = [];
            listItems = YamlStrings(itemNodes);
        }
        var revealScales = new List<double>();
        var revealFonts = new List<string>();
        var revealColors = new List<string>();
        var reveals = YamlReveals(YamlList(m, "reveals"), out var revealOn, out revealScales, out revealFonts, out revealColors);
        if (reveals.Count == 0) reveals = YamlReveals(YamlList(m, "reveal"), out revealOn, out revealScales, out revealFonts, out revealColors);
        if (reveals.Count == 0) reveals = YamlReveals(YamlList(m, "揭示"), out revealOn, out revealScales, out revealFonts, out revealColors);
        var figures = YamlFigures(YamlList(m, "figures"));
        if (figures.Count == 0) figures = YamlFigures(YamlList(m, "figure"));
        var embed = YamlEmbed(m.TryGetValue("embed", out var embNode) && embNode is Dictionary<string, object?> embMap
            ? embMap : null);
        var compare = YamlCompare(YamlList(m, "compare"));
        if (compare.Count == 0) compare = YamlCompare(YamlList(m, "对比"));
        // 卡片网格（cardGrid）：{vs, cards:[…]}；也接受直接给一组卡片
        var (cgCards, cgVs, cgEach) = YamlCardGrid(m);
        var table = YamlTable(m.TryGetValue("table", out var tn) && tn is Dictionary<string, object?> tm ? tm : null);
        if (table is null && m.TryGetValue("表格", out var tn2) && tn2 is Dictionary<string, object?> tm2)
            table = YamlTable(tm2);
        var stepNodes = YamlList(m, "steps");
        if (stepNodes.Count == 0) stepNodes = YamlList(m, "流程");
        var steps = YamlSteps(stepNodes);
        var stepsLayout = NormalizeStepsLayout(YamlStr(m, "steps_layout"));
        if (stepsLayout.Length == 0) stepsLayout = NormalizeStepsLayout(YamlStr(m, "stepsLayout"));
        if (stepsLayout.Length == 0) stepsLayout = NormalizeStepsLayout(YamlStr(m, "布局"));
        var distribute = YamlDistribute(m.TryGetValue("distribute", out var dnode) && dnode is Dictionary<string, object?> dm
            ? dm : null);
        if (distribute is null && m.TryGetValue("分配律", out var dcn) && dcn is Dictionary<string, object?> dcm)
            distribute = YamlDistribute(dcm);
        var errorPair = YamlErrorPair(m.TryGetValue("errorPair", out var epn) && epn is Dictionary<string, object?> epm
            ? epm : null);
        if (errorPair is null && m.TryGetValue("errorpair", out var epn2) && epn2 is Dictionary<string, object?> epm2)
            errorPair = YamlErrorPair(epm2);
        if (errorPair is null && m.TryGetValue("易错对比", out var epn3) && epn3 is Dictionary<string, object?> epm3)
            errorPair = YamlErrorPair(epm3);
        var moveVisual = YamlMoveVisual(m.TryGetValue("moveVisual", out var mvn) && mvn is Dictionary<string, object?> mvm
            ? mvm : null);
        if (moveVisual is null && m.TryGetValue("movevisual", out var mvn2) && mvn2 is Dictionary<string, object?> mvm2)
            moveVisual = YamlMoveVisual(mvm2);
        if (moveVisual is null && m.TryGetValue("搬家图", out var mvn3) && mvn3 is Dictionary<string, object?> mvm3)
            moveVisual = YamlMoveVisual(mvm3);
        var plugins = YamlPlugins(m);
        var geo = YamlGeo(m.TryGetValue("geo", out var gn0) && gn0 is Dictionary<string, object?> gm0 ? gm0 : null);
        if (geo is null && m.TryGetValue("几何图", out var gn1) && gn1 is Dictionary<string, object?> gm1)
            geo = YamlGeo(gm1);
        if (geo is null && m.TryGetValue("geometry", out var gn2) && gn2 is Dictionary<string, object?> gm2)
            geo = YamlGeo(gm2);
        var boxCaption = Trim(YamlStr(m, "boxCaption"), 12);
        if (boxCaption.Length == 0) boxCaption = Trim(YamlStr(m, "box_caption"), 12);
        if (boxCaption.Length == 0) boxCaption = Trim(YamlStr(m, "框题"), 12);
        return new PagePlan
        {
            Title = Trim(YamlStr(m, "title"), 40),
            Type = NormalizeType(YamlStr(m, "type")),
            Do = Trim(YamlStr(m, "do"), 120),
            Minutes = Math.Clamp(minutes, 0, 120),
            Core = YamlBool(YamlStr(m, "core")),
            Cut = (int)Math.Clamp(ParseNum(YamlStr(m, "cut")), 0, 99),
            WidgetBins = bins,
            Cards = cards,
            ListItems = listItems,
            Compare = compare,
            CardGrid = cgCards,
            CardGridVs = cgVs,
            CardGridEach = cgEach,
            Table = table,
            Plugins = plugins,
            Footer = Trim(YamlStr(m, "footer"), 200),
            Steps = steps,
            StepsLayout = stepsLayout,
            Distribute = distribute,
            ErrorPair = errorPair,
            MoveVisual = moveVisual,
            Reveals = reveals,
            RevealOn = revealOn,
            RevealScales = revealScales,
            RevealFonts = revealFonts,
            RevealColors = revealColors,
            ItemsScale = YamlExtraScale(m, "itemsScale"),
            ItemsFont = YamlExtraFont(m, "itemsFont"),
            CompareScale = YamlExtraScale(m, "compareScale"),
            CompareFont = YamlExtraFont(m, "compareFont"),
            CardGridScale = YamlExtraScale(m, "cardGridScale"),
            CardGridFont = YamlExtraFont(m, "cardGridFont"),
            FooterScale = YamlExtraScale(m, "footerScale"),
            FooterFont = YamlExtraFont(m, "footerFont"),
            StepsScale = YamlExtraScale(m, "stepsScale"),
            StepsFont = YamlExtraFont(m, "stepsFont"),
            TableScale = YamlExtraScale(m, "tableScale"),
            TableFont = YamlExtraFont(m, "tableFont"),
            DistributeScale = YamlExtraScale(m, "distributeScale"),
            DistributeFont = YamlExtraFont(m, "distributeFont"),
            ErrorPairScale = YamlExtraScale(m, "errorPairScale"),
            ErrorPairFont = YamlExtraFont(m, "errorPairFont"),
            Figures = figures,
            Embed = embed,
            Stem = TrimBlock(YamlStr(m, "stem").Length > 0 ? YamlStr(m, "stem") : YamlStr(m, "题干"), 600),
            Geo = geo,
            BoxCaption = boxCaption,
            Slider = YamlSlider(m),
        };
    }

    /// <summary>point 的 x/y 写成算式字符串（引用 v）时移到 xExpr/yExpr，X/Y 留 0 占位。</summary>
    private static void PreprocessGeoCoordExprs(Dictionary<string, object?> m)
    {
        if (!m.TryGetValue("objects", out var on) || on is not List<object?> objs) return;
        foreach (var o in objs)
        {
            if (o is not Dictionary<string, object?> od) continue;
            foreach (var axis in new[] { "x", "y" })
            {
                // 只把「含 v 或运算符」的字符串当算式；纯数字字符串留给 NormalizeYamlJson 转数值
                if (od.TryGetValue(axis, out var vv) && vv is string es && es.Trim().Length > 0 &&
                    !double.TryParse(es.Trim(), out _))
                {
                    od[axis + "Expr"] = es.Trim();
                    od[axis] = 0;
                }
            }
        }
    }

    /// <summary>滑块探究件（widget.kind=slider）：一个自变量 + 读数 + 不变量结论。</summary>
    private static WholeWidget? YamlSlider(Dictionary<string, object?> m)
    {
        if (!m.TryGetValue("widget", out var wn) || wn is not Dictionary<string, object?> wm) return null;
        if (!string.Equals(YamlStr(wm, "kind"), "slider", StringComparison.OrdinalIgnoreCase)) return null;
        var w = new WholeWidget
        {
            Kind = "slider",
            Label = YamlStr(wm, "label"),
            Unit = YamlStr(wm, "unit"),
            Foot = YamlStr(wm, "foot"),
            Min = ParseNum(YamlStr(wm, "min")),
            Max = ParseNum(YamlStr(wm, "max")),
            Step = ParseNum(YamlStr(wm, "step")),
            Initial = ParseNum(YamlStr(wm, "initial")),
        };
        if (w.Step <= 0) w.Step = 1;
        foreach (var r in YamlList(wm, "readouts"))
        {
            if (r is not Dictionary<string, object?> rm) continue;
            w.Readouts.Add(new WholeSliderReadout { Label = YamlStr(rm, "label"), Expr = YamlStr(rm, "expr") });
        }
        return w;
    }

    /// <summary>
    /// 取一组揭示：列表逐条取，单个字符串按行拆。
    /// 支持 `{on: "3x+5", text: "是代数式，没有等号"}`——`on` 是这条揭示对应的题干对象，
    /// 校验器据此核对「解答没配错题」；字符串写法没有绑定，on 留空。
    /// </summary>
    private static List<string> YamlReveals(List<object?> items, out List<string> on,
        out List<double> scales, out List<string> fonts, out List<string> colors)
    {
        var list = new List<string>();
        on = [];
        scales = [];
        fonts = [];
        colors = [];
        foreach (var item in items)
        {
            if (item is string s)
            {
                foreach (var line in s.Replace("\r", "").Split('\n'))
                {
                    var t = line.Trim();
                    if (t.Length == 0) continue;
                    list.Add(t);
                    on.Add("");
                    scales.Add(0);
                    fonts.Add("");
                    colors.Add("");
                }
            }
            else if (item is Dictionary<string, object?> m)
            {
                var t = YamlStr(m, "content");
                if (t.Length == 0) t = YamlItemText(m);
                if (t.Length == 0) continue;
                list.Add(t);
                on.Add(YamlStr(m, "on"));
                var sc = ParseNum(YamlStr(m, "scale"));
                scales.Add(sc > 0 ? Math.Round(Math.Clamp(sc, 0.6, 2), 2) : 0);
                fonts.Add(YamlExtraFont(m, "font"));
                colors.Add(YamlRevealColor(YamlStr(m, "color")));
            }
        }
        // 不截断：静默丢答案比版面溢出严重，条数多由版面预算提示拆页
        return list;
    }

    /// <summary>元素级字号倍率：compareScale / compare_scale，0.6–2；0 = 未写。</summary>
    private static double YamlExtraScale(Dictionary<string, object?> m, string key)
    {
        var raw = YamlStr(m, key);
        if (raw.Length == 0) raw = YamlStr(m, key.Replace("Scale", "_scale"));
        var n = ParseNum(raw);
        return n > 0 ? Math.Round(Math.Clamp(n, 0.6, 2), 2) : 0;
    }

    /// <summary>元素级字体：compareFont / compare_font（英文系统字体名，如 KaiTi / Microsoft YaHei）。</summary>
    private static string YamlExtraFont(Dictionary<string, object?> m, string key)
    {
        var s = YamlStr(m, key);
        if (s.Length == 0) s = YamlStr(m, key.Replace("Font", "_font"));
        return Trim(s, 40);
    }

    private static string YamlRevealColor(string raw)
    {
        var c = (raw ?? "").Trim().ToLowerInvariant();
        return c is "hot" or "ok" or "accent" or "kw" or "box" or "ink" ? c : "";
    }

    /// <summary>
    /// 解析拖拽页的 items：支持「3x+5 → 不是方程」这样的字符串，也支持 {text, bin} 映射。
    /// 筐名按首次出现的顺序编号。
    /// </summary>
    private static (List<string> Bins, List<PlannedCard> Cards) YamlCards(List<object?> items)
    {
        var bins = new List<string>();
        var cards = new List<PlannedCard>();
        foreach (var item in items)
        {
            string text, bin;
            if (item is Dictionary<string, object?> m)
            {
                text = YamlStr(m, "text");
                bin = YamlStr(m, "bin");
                if (bin.Length == 0) bin = YamlStr(m, "to");
            }
            else if (item is string s)
            {
                var line = s.Trim();
                var at = line.LastIndexOf('→');
                var len = 1;
                if (at < 0) { at = line.LastIndexOf("->", StringComparison.Ordinal); len = 2; }
                if (at > 0) { text = line[..at].Trim(); bin = line[(at + len)..].Trim(); }
                else { text = line; bin = ""; }
            }
            else continue;
            if (text.Length == 0) continue;
            var bi = -1;
            if (bin.Length > 0)
            {
                bi = bins.IndexOf(bin);
                if (bi < 0) { bins.Add(bin); bi = bins.Count - 1; }
            }
            cards.Add(new PlannedCard { Text = Trim(text, 40), Bin = bi });
        }
        return (bins, cards);
    }

    /// <summary>
    /// 表格字符串行分格：只认全角｜；半角 | 仅在两侧都有空格时才当分隔符，
    /// 否则 `|m|−2=1` 这种绝对值会被切碎（与编辑器表单同一套规则）。
    /// </summary>
    private static string[] SplitRowCells(string line)
        => line.Contains('｜') ? line.Split('｜') : Regex.Split(line, @"\s\|\s");

    private static List<object?> YamlList(Dictionary<string, object?> map, string key)
    {
        if (!map.TryGetValue(key, out var v)) return [];
        if (v is List<object?> list) return list;
        // 单标量（`reveals: 解：x=5`，不写 `-`）也算一条，别整段丢掉
        return v is string s && s.Trim().Length > 0 ? [s] : [];
    }

    /// <summary>items 是否是「式子 → 筐」这种拖拽卡（带箭头或显式 bin）。</summary>
    private static bool YamlHasArrows(List<object?> items)
    {
        foreach (var item in items)
        {
            if (item is Dictionary<string, object?> m)
            {
                if (YamlStr(m, "bin").Length > 0 || YamlStr(m, "to").Length > 0) return true;
            }
            else if (item is string s && (s.Contains('→') || s.Contains("->", StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 对比卡（YAML `compare`，灵犀《对比卡最小实现》）：每项一张卡。
    /// head + mark 是标题行，tag 是胶囊，body / rows 二选一（rows 优先），formula 是贴底公式条，
    /// result / verdict 是验证结论。tone 决定配色（blue / green / red / amber）。
    /// </summary>
    private static List<WholeCompareCard> YamlCompare(List<object?> items)
    {
        var list = new List<WholeCompareCard>();
        foreach (var item in items)
        {
            if (item is not Dictionary<string, object?> m) continue;
            var card = new WholeCompareCard
            {
                Head = TrimBlock(YamlStr(m, "head"), 40),
                Mark = Trim(YamlStr(m, "mark"), 4),
                Tag = Trim(YamlStr(m, "tag"), 16),
                Tone = NormalizeTone(YamlStr(m, "tone")),
                Body = TrimBlock(YamlStr(m, "body"), 300),
                Rows = YamlStrings(YamlList(m, "rows")),
                Formula = TrimBlock(YamlStr(m, "formula"), 200),
                Result = TrimBlock(YamlStr(m, "result"), 120),
                Verdict = Trim(YamlStr(m, "verdict"), 20),
            };
            // 卡片小图（cardGrid 专用）：结构与页级 geo 同构，但只收静态子集。
            // 这里原样反序列化，白名单 / anim / step 交给 DeckPlan.Check 报错，渲染端自己过滤。
            if (m.TryGetValue("geo", out var gnode) && gnode is Dictionary<string, object?> gm)
            {
                try
                {
                    // 卡片小图不许坐标算式：非数字字符串转成 xExpr，留给 Check 报错（不在这里静默丢整幅图）
                    PreprocessGeoCoordExprs(gm);
                    var gj = JsonSerializer.Serialize(NormalizeYamlJson(gm));
                    card.Geo = JsonSerializer.Deserialize<WholeCardGeo>(gj, JsonOpts);
                }
                catch { card.Geo = null; }
            }
            if (card.Head.Length == 0 && card.Mark.Length == 0 && card.Body.Length == 0 &&
                card.Rows.Count == 0 && card.Formula.Length == 0) continue;
            list.Add(card);
        }
        return list;
    }

    /// <summary>
    /// 卡片网格（YAML `cardGrid`，灵犀《Nova-卡片网格cardGrid规范》）：{vs, cards:[…]}，
    /// 也接受直接给一组卡片（`cardGrid: [{head…}, …]`）。每张卡的字段与对比卡完全相同
    /// （head / mark / tag / tone / body / rows / formula / result / verdict），渲染时复用同一套卡片。
    /// </summary>
    private static (List<WholeCompareCard> Cards, bool Vs, bool Each) YamlCardGrid(Dictionary<string, object?> page)
    {
        object? node = null;
        foreach (var k in new[] { "cardGrid", "cardgrid", "card_grid", "卡片网格" })
            if (page.TryGetValue(k, out var v) && v is not null) { node = v; break; }
        if (node is null) return ([], false, false);
        var vs = false;
        var each = false;
        List<object?> items;
        if (node is Dictionary<string, object?> m)
        {
            vs = YamlBool(YamlStr(m, "vs"));
            each = YamlBool(YamlStr(m, "each"));
            if (!each) each = YamlBool(YamlStr(m, "逐卡"));
            items = YamlList(m, "cards");
            if (items.Count == 0) items = YamlList(m, "card");
        }
        else if (node is List<object?> list) items = list;
        else return ([], false, false);
        return (YamlCompare(items), vs, each);
    }

    /// <summary>
    /// 渲染器插件（`renderers/_manifest.json` 里登记的 type，如 journey）：页内写了对应键就把整段数据收下。
    /// 数据形状由插件自己定（schema / 校验器归写作者），Nova 只负责原样落地与渲染。
    /// </summary>
    private static Dictionary<string, JsonElement> YamlPlugins(Dictionary<string, object?> m)
    {
        var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in RendererPlugins.All)
        {
            // 认 manifest 的 type / 中文 name / 旧别名（segment → journey），旧 yaml 继续能装配
            var keys = new List<string> { p.Type, p.Name };
            keys.AddRange(RendererPlugins.Aliases
                .Where(kv => string.Equals(kv.Value, p.Type, StringComparison.Ordinal))
                .Select(kv => kv.Key));
            object? node = null;
            foreach (var k in keys)
            {
                if (m.TryGetValue(k, out node) && node is Dictionary<string, object?>) break;
                node = null;
            }
            if (node is not Dictionary<string, object?> obj) continue;
            try
            {
                var json = JsonSerializer.Serialize(NormalizeYamlJson(obj));
                map[p.Type] = JsonSerializer.Deserialize<JsonElement>(json);
            }
            catch { /* 数据写坏按没有这个元素处理，渲染时会走插件自己的兜底 */ }
        }
        return map;
    }

    /// <summary>
    /// YAML 值 → JSON 值：数字串转数字、true/false 转布尔。
    /// 插件的 lengths / from / to / beat 都按数字判断，YamlLite 的标量全是字符串，不转就会退化成等分。
    /// </summary>
    private static object? NormalizeYamlJson(object? node, string? key = null)
    {
        // 明确是文字的键保持字符串（点名叫「1」也不能被转成数字；插件对 points 做字符串硬校验）
        if (key is "points" or "caption" or "label" or "eq" or "note" or "name" or "tone" or "title")
        {
            return node switch
            {
                null => null,
                List<object?> list => list.Select(x => x == null ? null : x.ToString()).ToList(),
                _ => node.ToString(),
            };
        }
        switch (node)
        {
            case null:
                return null;
            case string s:
                var t = s.Trim();
                if (t.Length == 0) return "";
                if (bool.TryParse(t, out var b)) return b;
                if (t.All(c => char.IsDigit(c) || c is '.' or '-' or '+') &&
                    double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                    return d;
                return s;
            case List<object?> list:
                return list.Select(x => NormalizeYamlJson(x)).ToList();
            case Dictionary<string, object?> map:
                return map.ToDictionary(k => k.Key, k => NormalizeYamlJson(k.Value, k.Key), StringComparer.Ordinal);
            default:
                return node;
        }
    }

    /// <summary>
    /// 表格（YAML `table`，灵犀《Nova-table 表格元素规范》）：caption / head（1–2 行）/ rows（1–8 行）/
    /// align / highlight / note。单元格是字符串；只有表头可写 `{ t, span }` 跨列。
    /// </summary>
    private static WholeTable? YamlTable(Dictionary<string, object?>? m)
    {
        if (m is null) return null;
        var caption = YamlStr(m, "caption");
        if (caption.Length == 0) caption = YamlStr(m, "表题");
        var note = YamlStr(m, "note");
        if (note.Length == 0) note = YamlStr(m, "脚注");
        if (note.Length == 0) note = YamlStr(m, "说明");
        var head = YamlTableRows(YamlList(m, "head"));
        if (head.Count == 0) head = YamlTableRows(YamlList(m, "表头"));
        var rows = YamlTableRows(YamlList(m, "rows"));
        if (rows.Count == 0) rows = YamlTableRows(YamlList(m, "数据行"));
        if (rows.Count == 0) rows = YamlTableRows(YamlList(m, "数据"));
        // 不截断条数：超过规范由校验器报「拆页」，渲染只画前 8 行
        if (head.Count == 0 && rows.Count == 0) return null;

        var align = new List<string>();
        foreach (var node in YamlList(m, "align"))
            if (node is string a) align.Add(NormalizeAlign(a));
        if (align.Count == 0)
            foreach (var part in YamlStr(m, "align").Split([',', '，'], StringSplitOptions.RemoveEmptyEntries))
                align.Add(NormalizeAlign(part));

        var hl = new WholeTableHighlight();
        var hnode = m.TryGetValue("highlight", out var hv) && hv is Dictionary<string, object?> hm ? hm : null;
        if (hnode is null && m.TryGetValue("高亮", out var hv2) && hv2 is Dictionary<string, object?> hm2) hnode = hm2;
        if (hnode is not null)
        {
            hl.Rows = YamlInts(YamlList(hnode, "rows"), YamlStr(hnode, "rows"));
            hl.Cols = YamlInts(YamlList(hnode, "cols"), YamlStr(hnode, "cols"));
            hl.Cells = YamlStrings(YamlList(hnode, "cells"));
            if (hl.Cells.Count == 0)
                hl.Cells = YamlStr(hnode, "cells").Split([',', '，'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        }

        return new WholeTable
        {
            Caption = TrimBlock(caption, 60),
            Note = TrimBlock(note, 120),
            Head = head,
            Rows = rows,
            Align = align,
            Highlight = hl,
        };
    }

    private static List<List<WholeTableCell>> YamlTableRows(List<object?> items)
    {
        var rows = new List<List<WholeTableCell>>();
        foreach (var item in items)
        {
            var row = YamlTableRow(item);
            if (row.Count > 0) rows.Add(row);
        }
        return rows;
    }

    /// <summary>一行表格：内联列表 `["a", {t:"b", span:2}]`，也接受 `"a｜b｜c"` 字符串。</summary>
    private static List<WholeTableCell> YamlTableRow(object? node)
    {
        var cells = new List<WholeTableCell>();
        if (node is string line)
        {
            foreach (var part in SplitRowCells(line))
                cells.Add(new WholeTableCell { T = Trim(part, 60) });
            return cells;
        }
        if (node is not List<object?> list) return cells;
        foreach (var c in list)
        {
            if (c is string s)
            {
                cells.Add(new WholeTableCell { T = Trim(s, 60) });
                continue;
            }
            if (c is not Dictionary<string, object?> cm) continue;
            var t = YamlStr(cm, "t");
            if (t.Length == 0) t = YamlStr(cm, "text");
            if (t.Length == 0) t = YamlStr(cm, "content");
            if (t.Length == 0) t = YamlStr(cm, "值");
            var span = (int)ParseNum(YamlStr(cm, "span"));
            if (span <= 0) span = (int)ParseNum(YamlStr(cm, "跨列"));
            cells.Add(new WholeTableCell { T = Trim(t, 60), Span = Math.Clamp(span <= 0 ? 1 : span, 1, 7) });
        }
        return cells;
    }

    /// <summary>对齐值归一：left / center / right（认中文）；认不出来留空 = 默认。</summary>
    private static string NormalizeAlign(string a) => a.Trim().ToLowerInvariant() switch
    {
        "left" or "左" => "left",
        "right" or "右" => "right",
        "center" or "中" or "居中" => "center",
        _ => "",
    };

    private static List<int> YamlInts(List<object?> items, string raw)
    {
        var list = new List<int>();
        foreach (var it in items)
        {
            var n = (int)ParseNum(it as string ?? "");
            if (n > 0) list.Add(n);
        }
        if (list.Count == 0)
        {
            foreach (var part in raw.Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries))
            {
                var n = (int)ParseNum(part);
                if (n > 0) list.Add(n);
            }
        }
        return list.Distinct().ToList();
    }

    /// <summary>对比卡配色：认英文与中文写法，认不出来的一律按 blue（不阻断装配）。</summary>
    private static string NormalizeTone(string tone) => tone.Trim().ToLowerInvariant() switch
    {
        "green" or "绿" or "绿色" or "correct" or "good" or "ok" => "green",
        "red" or "红" or "红色" or "bad" or "wrong" => "red",
        "amber" or "黄" or "黄色" or "warn" or "warning" => "amber",
        _ => "blue",
    };


    /// <summary>
    /// 分配律展开（YAML `distribute`）：factor 是括号前的因数，terms 是括号内每一项（before / after / changed），
    /// note 是一句话说明，animate 只认 A / B。缺 factor 或没有任何一项返回 null（按没有这个字段处理）。
    /// </summary>
    private static WholeDistribute? YamlDistribute(Dictionary<string, object?>? m)
    {
        if (m is null) return null;
        var factor = YamlStr(m, "factor");
        if (factor.Length == 0) factor = YamlStr(m, "因数");
        if (factor.Length == 0) return null;
        var note = YamlStr(m, "note");
        if (note.Length == 0) note = YamlStr(m, "备注");
        var animate = YamlStr(m, "animate").Trim().ToUpperInvariant();
        if (animate is not ("A" or "B")) animate = "";
        var terms = new List<WholeDistributeTerm>();
        foreach (var node in YamlList(m, "terms"))
        {
            if (node is not Dictionary<string, object?> t) continue;
            var before = YamlStr(t, "before");
            if (before.Length == 0) before = YamlStr(t, "原项");
            var after = YamlStr(t, "after");
            if (after.Length == 0) after = YamlStr(t, "结果");
            if (before.Length == 0 && after.Length == 0) continue;
            terms.Add(new WholeDistributeTerm
            {
                Before = before, After = after, Changed = YamlBool(YamlStr(t, "changed")),
            });
        }
        if (terms.Count == 0) return null;
        return new WholeDistribute { Animate = animate, Factor = factor, Terms = terms, Note = note };
    }

    /// <summary>
    /// 易错对比卡（YAML `errorPair`，灵犀《Nova-易错对比卡规范》）：question 是上方追问，
    /// right / wrong 是正确 / 错误两侧（head / body / why / hl），foot 是底部一句铁律。
    /// 两侧缺任一侧就返回 null（按没有这个字段处理，回落到旧的「易错：」文字条）。
    /// </summary>
    private static WholeErrorPair? YamlErrorPair(Dictionary<string, object?>? m)
    {
        if (m is null) return null;
        var question = YamlStr(m, "question");
        if (question.Length == 0) question = YamlStr(m, "追问");
        var foot = YamlStr(m, "foot");
        if (foot.Length == 0) foot = YamlStr(m, "铁律");
        var right = YamlErrorSide(m, "right", "正确");
        var wrong = YamlErrorSide(m, "wrong", "错误");
        if (right is null || wrong is null) return null;
        return new WholeErrorPair { Question = question, Right = right, Wrong = wrong, Foot = foot };
    }

    private static WholeErrorPairSide? YamlErrorSide(Dictionary<string, object?> m, string key, string cnKey)
    {
        Dictionary<string, object?>? side = null;
        if (m.TryGetValue(key, out var node) && node is Dictionary<string, object?> d) side = d;
        else if (m.TryGetValue(cnKey, out var node2) && node2 is Dictionary<string, object?> d2) side = d2;
        if (side is null) return null;
        var body = YamlStr(side, "body");
        if (body.Length == 0) body = YamlStr(side, "式子");
        if (body.Length == 0) return null;
        var head = YamlStr(side, "head");
        if (head.Length == 0) head = YamlStr(side, "标题");
        var why = YamlStr(side, "why");
        if (why.Length == 0) why = YamlStr(side, "错因");
        if (why.Length == 0) why = YamlStr(side, "说明");
        var hl = YamlStrings(YamlList(side, "hl"));
        if (hl.Count == 0) hl = YamlStrings(YamlList(side, "高亮"));
        return new WholeErrorPairSide { Head = head, Body = body, Why = why, Hl = hl };
    }

    private static WholeErrorPairSide? CopyErrorSide(WholeErrorPairSide? side)
        => side is null ? null : new WholeErrorPairSide
        {
            Head = side.Head, Body = side.Body, Why = side.Why,
            Hl = new List<string>(side.Hl),
        };

    /// <summary>表格行深拷贝（FillCycle 落地规格时用，避免整页共用同一份对象）。</summary>
    private static List<List<WholeTableCell>> CloneTableRows(List<List<WholeTableCell>>? rows)
        => (rows ?? []).Select(r => r.Select(c => new WholeTableCell { T = c.T, Span = c.Span }).ToList()).ToList();

    /// <summary>易错卡一侧写了 hl 但一个都不在式子里 → true（高亮不生效，需要作者核对）。</summary>
    private static bool HlMiss(WholeErrorPairSide? side)
    {
        if (side is null || side.Hl.Count == 0) return false;
        var body = side.Body ?? "";
        return !side.Hl.Any(h => !string.IsNullOrEmpty(h) && body.Contains(h, StringComparison.Ordinal));
    }

    /// <summary>
    /// 移项搬家图（YAML `moveVisual`，灵犀《Nova-移项搬家图规范》）：before / after 是纯文本 +
    /// `{id}…{/id}` 标记，moves 是每条箭头（id + tone），definition 支持 `**加粗**`，basis 是依据绿条。
    /// before / after 缺一或没有 moves 就返回 null（按没有这个字段处理）。
    /// </summary>
    private static WholeMoveVisual? YamlMoveVisual(Dictionary<string, object?>? m)
    {
        if (m is null) return null;
        var before = YamlStr(m, "before");
        if (before.Length == 0) before = YamlStr(m, "原式");
        var after = YamlStr(m, "after");
        if (after.Length == 0) after = YamlStr(m, "移项后");
        if (before.Length == 0 || after.Length == 0) return null;
        var moves = new List<WholeMove>();
        foreach (var node in YamlList(m, "moves"))
        {
            if (node is not Dictionary<string, object?> mm) continue;
            var id = YamlStr(mm, "id");
            if (id.Length == 0) continue;
            var tone = YamlStr(mm, "tone");
            moves.Add(new WholeMove { Id = id.Trim(), Tone = tone });
        }
        if (moves.Count == 0) return null;
        var def = YamlStr(m, "definition");
        if (def.Length == 0) def = YamlStr(m, "定义");
        var basis = YamlStr(m, "basis");
        if (basis.Length == 0) basis = YamlStr(m, "依据");
        return new WholeMoveVisual { Before = before, After = after, Moves = moves, Definition = def, Basis = basis };
    }

    /// <summary>
    /// 流程条（YAML `steps`）：每项一步。字段 label / title / formula / result / note，
    /// 也认中文「动作 / 原式 / 结果 / 备注」；只写字符串时当成动作名。
    /// </summary>
    private static List<WholeStep> YamlSteps(List<object?> items)
    {
        var list = new List<WholeStep>();
        foreach (var item in items)
        {
            if (item is not Dictionary<string, object?> m)
            {
                if (item is string plain && plain.Trim().Length > 0)
                    list.Add(new WholeStep { Title = TrimBlock(plain, 24) });
                continue;
            }
            var st = new WholeStep
            {
                Label = Trim(YamlStr(m, "label"), 8),
                Title = TrimBlock(FirstText(m, "title", "动作"), 24),
                Formula = TrimBlock(FirstText(m, "formula", "原式"), 120),
                Result = TrimBlock(FirstText(m, "result", "结果"), 120),
                Note = TrimBlock(FirstText(m, "note", "备注", "依据"), 60),
            };
            if (st.Title.Length == 0 && st.Formula.Length == 0) continue;
            list.Add(st);
        }
        return list;
    }

    private static string FirstText(Dictionary<string, object?> m, params string[] keys)
    {
        foreach (var k in keys)
        {
            var v = YamlStr(m, k);
            if (v.Trim().Length > 0) return v;
        }
        return "";
    }

    /// <summary>流程条布局：认英文与中文写法；认不出来留空 = 按步数自动。</summary>
    private static string NormalizeStepsLayout(string v) => v.Trim().ToLowerInvariant() switch
    {
        "horizontal" or "h" or "横" or "横向" or "横排" => "horizontal",
        "vertical" or "v" or "纵" or "纵向" or "纵排" => "vertical",
        _ => "",
    };

    /// <summary>把 YAML 列表原样取成一组文本（字符串直接取，映射取 text / content）。</summary>
    private static List<string> YamlStrings(List<object?> items)
    {
        var list = new List<string>();
        foreach (var item in items)
        {
            var t = item switch
            {
                string s => s,
                Dictionary<string, object?> m => YamlItemText(m),
                _ => "",
            };
            t = t.Trim();
            if (t.Length > 0) list.Add(t);
        }
        // 不在这里截断：条数超限由 Check 报「必须拆页」，静默丢题比版面溢出严重
        return list;
    }

    /// <summary>
    /// 列表项取文本。`- 解: 移项，得 x=5` 里的半角冒号会被当成「键: 值」拆成映射，
    /// 这种只有一个键、又没有 text/content 的映射按原文还原，不能整条丢掉。
    /// </summary>
    private static string YamlItemText(Dictionary<string, object?> m)
    {
        foreach (var k in new[] { "text", "content", "value", "label", "title" })
        {
            var t = YamlStr(m, k);
            if (t.Length > 0) return t;
        }
        if (m.Count == 1)
        {
            var kv = m.First();
            if (kv.Value is string v && v.Trim().Length > 0) return kv.Key + ": " + v.Trim();
        }
        return "";
    }

    private static string YamlStr(Dictionary<string, object?> map, string key)
        => map.TryGetValue(key, out var v) && v is string s ? s.Trim() : "";

    private static bool YamlBool(string s)
        => s is "是" or "√" or "true" or "True" or "TRUE" or "1" or "核心";

    /// <summary>规范包校验用：yaml → 归一化 JSON 节点（解析失败返回 null）。</summary>
    internal static System.Text.Json.Nodes.JsonNode? YamlToJsonForContract(string text)
    {
        try
        {
            var o = YamlLite(text);
            if (o is null) return null;
            return System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(NormalizeYamlJson(o)));
        }
        catch { return null; }
    }

    /// <summary>
    /// 极简 YAML：只覆盖页级规划用到的映射 / 列表 / 标量（含 | 与 &gt; 块文本）。
    /// 不支持锚点、多文档等高级语法；解析失败按「没有规划」处理，不阻断生成。
    /// </summary>
    private static object? YamlLite(string text)
    {
        var lines = new List<(int Indent, string Text)>();
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var l = raw.Replace("\t", "  ");
            if (l.Trim().Length == 0 || l.TrimStart().StartsWith("#") || l.Trim() == "---") continue;
            lines.Add((l.Length - l.TrimStart().Length, l.Trim()));
        }
        // 「- key: value」拆成「-」+ 下一行（缩进 +2），列表项里的映射就好解析了
        // （`- {on: ..., text: ...}` / `- ["a", {t: ..., span: 2}]` 这种行内集合不拆，交给 YamlFlow）
        var flat = new List<(int Indent, string Text)>();
        foreach (var (indent, t) in lines)
        {
            var itemText = t.Length > 2 ? t[2..].TrimStart() : "";
            if (t.Length > 2 && t.StartsWith("- ") &&
                !itemText.StartsWith('{') && !itemText.StartsWith('[') &&
                FindYamlColon(t[2..]) > 0)
            {
                flat.Add((indent, "-"));
                flat.Add((indent + 2, t[2..].Trim()));
            }
            else flat.Add((indent, t));
        }
        if (flat.Count == 0) return null;
        var i = 0;
        return YamlBlock(flat, ref i, flat[0].Indent);
    }

    private static object? YamlBlock(List<(int Indent, string Text)> lines, ref int i, int indent)
    {
        if (i >= lines.Count) return null;
        var t = lines[i].Text;
        return t == "-" || t.StartsWith("- ") ? YamlSeq(lines, ref i, indent) : YamlMap(lines, ref i, indent);
    }

    private static List<object?> YamlSeq(List<(int Indent, string Text)> lines, ref int i, int indent)
    {
        var list = new List<object?>();
        while (i < lines.Count && lines[i].Indent == indent &&
               (lines[i].Text == "-" || lines[i].Text.StartsWith("- ")))
        {
            if (lines[i].Text == "-")
            {
                i++;
                list.Add(i < lines.Count && lines[i].Indent > indent
                    ? YamlBlock(lines, ref i, lines[i].Indent) : null);
                continue;
            }
            var item = lines[i].Text[2..].Trim();
            if (item.StartsWith('{') || item.StartsWith('['))
            {
                i++;
                list.Add(YamlFlow(item));
                continue;
            }
            // 列表项里的块文本（`- |` / `- >`）：正文在更深缩进，必须在这里消费掉，
            // 否则这些行无人认领、逐层 return，会把这一页之后的所有页一起丢掉
            if (item is "|" or ">" or "|-" or ">-" or "|+" or ">+")
            {
                i++;
                list.Add(YamlText(lines, ref i, indent, item[0] == '>'));
                continue;
            }
            if (FindYamlColon(item) > 0)
            {
                list.Add(YamlInlineMap(item, lines, ref i, indent + 2));   // YamlPair 会消费这一行
                continue;
            }
            i++;
            // 多行普通标量：续行缩进更深且不是列表项，并回同一条（留在原地同样会让后续页全丢）
            var plain = item;
            while (i < lines.Count && lines[i].Indent > indent &&
                   lines[i].Text != "-" && !lines[i].Text.StartsWith("- "))
            {
                plain += "\n" + lines[i].Text;
                i++;
            }
            list.Add(YamlScalar(plain));
        }
        return list;
    }

    private static Dictionary<string, object?> YamlInlineMap(string first, List<(int Indent, string Text)> lines,
        ref int i, int keyIndent)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        YamlPair(map, first, lines, ref i, keyIndent);
        while (i < lines.Count && lines[i].Indent == keyIndent &&
               lines[i].Text != "-" && !lines[i].Text.StartsWith("- "))
            YamlPair(map, lines[i].Text, lines, ref i, keyIndent);
        return map;
    }

    private static Dictionary<string, object?> YamlMap(List<(int Indent, string Text)> lines, ref int i, int indent)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        while (i < lines.Count && lines[i].Indent == indent &&
               lines[i].Text != "-" && !lines[i].Text.StartsWith("- "))
            YamlPair(map, lines[i].Text, lines, ref i, indent);
        return map;
    }

    private static void YamlPair(Dictionary<string, object?> map, string text,
        List<(int Indent, string Text)> lines, ref int i, int keyIndent)
    {
        var c = FindYamlColon(text);
        if (c <= 0) { i++; return; }
        var key = YamlUnquote(text[..c].Trim());
        var rest = text[(c + 1)..].Trim();
        i++;
        if (key.Length == 0) return;
        if (rest.Length == 0)
        {
            // 序列可以写在键的同一缩进（灵犀的 lesson.yaml 就是 `slides:` 与 `- title:` 齐平），
            // 只认下一行是列表项，避免把同级的下一个键误当成值
            var sameIndentSeq = i < lines.Count && lines[i].Indent == keyIndent &&
                                (lines[i].Text == "-" || lines[i].Text.StartsWith("- "));
            map[key] = i < lines.Count && (lines[i].Indent > keyIndent || sameIndentSeq)
                ? YamlBlock(lines, ref i, lines[i].Indent) : "";
        }
        else if (rest is "|" or ">" or "|-" or ">-" or "|+" or ">+")
        {
            map[key] = YamlText(lines, ref i, keyIndent, rest[0] == '>');
        }
        else
        {
            var val = rest;
            // 引号标量可以跨行（题组题干常写成多行单引号）：把后续缩进行并回来再还原
            if ((val[0] == '\'' || val[0] == '"') && !YamlQuoteClosed(val, val[0]))
            {
                var sb = new StringBuilder(val);
                while (i < lines.Count && lines[i].Indent > keyIndent)
                {
                    sb.Append('\n').Append(lines[i].Text);
                    i++;
                    if (YamlQuoteClosed(sb.ToString(), val[0])) break;
                }
                val = sb.ToString();
            }
            map[key] = YamlFlow(val) ?? YamlScalar(val);
        }
    }

    /// <summary>引号标量是否已经收尾（跳过 '' 与 \" 这类转义）。</summary>
    private static bool YamlQuoteClosed(string s, char quote)
    {
        for (var k = 1; k < s.Length; k++)
        {
            if (s[k] != quote) continue;
            if (quote == '\'' && k + 1 < s.Length && s[k + 1] == '\'') { k++; continue; }
            if (quote == '"' && s[k - 1] == '\\') continue;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 行内集合：<c>{on: "3x+5", text: "…"}</c> 与 <c>[a, b, c]</c>（灵犀的 YAML 常用这种写法）。
    /// 只处理一层内的标量与嵌套，够页面规划用；不是行内集合返回 null，调用方按普通标量处理。
    /// </summary>
    private static object? YamlFlow(string s)
    {
        var t = (s ?? "").Trim();
        if (t.Length < 2) return null;
        if (t[0] == '{' && t[^1] == '}')
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var part in SplitFlow(t[1..^1]))
            {
                var c = FindYamlColon(part);
                if (c <= 0) continue;
                var key = YamlUnquote(part[..c].Trim());
                if (key.Length == 0) continue;
                var val = part[(c + 1)..].Trim();
                map[key] = YamlFlow(val) ?? YamlScalar(val);
            }
            return map;
        }
        if (t[0] == '[' && t[^1] == ']')
        {
            var list = new List<object?>();
            foreach (var part in SplitFlow(t[1..^1]))
            {
                var v = part.Trim();
                if (v.Length == 0) continue;
                list.Add(YamlFlow(v) ?? YamlScalar(v));
            }
            return list;
        }
        return null;
    }

    /// <summary>按顶层逗号切分行内集合，跳过引号内与嵌套里的逗号。</summary>
    private static List<string> SplitFlow(string s)
    {
        var parts = new List<string>();
        var depth = 0;
        var quote = '\0';
        var start = 0;
        for (var k = 0; k < s.Length; k++)
        {
            var ch = s[k];
            if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
            if (ch is '"' or '\'') { quote = ch; continue; }
            if (ch is '{' or '[') depth++;
            else if (ch is '}' or ']') depth--;
            else if (ch == ',' && depth == 0) { parts.Add(s[start..k]); start = k + 1; }
        }
        parts.Add(s[start..]);
        return parts;
    }

    /// <summary>块文本（| 保留换行，&gt; 折成一行）。</summary>
    private static string YamlText(List<(int Indent, string Text)> lines, ref int i, int keyIndent, bool fold)
    {
        var parts = new List<string>();
        var blockIndent = -1;
        while (i < lines.Count && lines[i].Indent > keyIndent)
        {
            if (blockIndent < 0) blockIndent = lines[i].Indent;
            parts.Add(new string(' ', Math.Max(0, lines[i].Indent - blockIndent)) + lines[i].Text);
            i++;
        }
        return string.Join(fold ? " " : "\n", parts);
    }

    /// <summary>找「键: 值」里的冒号（跳过引号内；必须后面是空格或行尾）。</summary>
    private static int FindYamlColon(string s)
    {
        var quote = '\0';
        for (var k = 0; k < s.Length; k++)
        {
            var ch = s[k];
            if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
            if (ch is '"' or '\'') { quote = ch; continue; }
            if (ch == ':' && (k == s.Length - 1 || s[k + 1] == ' ')) return k;
        }
        return -1;
    }

    private static string YamlScalar(string s)
    {
        var v = s.Trim();
        var quote = '\0';
        for (var k = 0; k < v.Length; k++)
        {
            var ch = v[k];
            if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
            if (ch is '"' or '\'') { quote = ch; continue; }
            if (ch == '#' && k > 0 && char.IsWhiteSpace(v[k - 1])) { v = v[..k].Trim(); break; }
        }
        return YamlUnquote(v);
    }

    private static string YamlUnquote(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') return UnescapeDouble(s[1..^1]);
        if (s.Length >= 2 && s[0] == '\'' && s[^1] == '\'') return s[1..^1].Replace("''", "'");
        return s;
    }

    /// <summary>
    /// YAML 双引号字符串的转义：`\\` → `\`、`\"` → `"`、`\n` → 换行、`\t` → 制表符。
    /// 灵犀的 lesson.yaml 用 `\n` 分行写题组题干——不还原就会把「反斜杠 + n」原样印在题干里
    /// （MathJax 还会把它当非法命令标红）。公式写成 `\\(x\\)` / `\\ne` 的照常还原成 `\(x\)` / `\ne`；
    /// 未知转义（如 `\frac` 少写一个反斜杠）保留原样，不阻断装配。
    /// </summary>
    private static string UnescapeDouble(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch != '\\' || i + 1 >= s.Length) { sb.Append(ch); continue; }
            var n = s[++i];
            switch (n)
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case '0': sb.Append('\0'); break;
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                default: sb.Append('\\').Append(n); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>把剪贴板里的 HTML 表格还原成 TSV（Excel / 飞书 / 网页复制表格时用）。</summary>
    public static string HtmlTableToText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var sb = new StringBuilder();
        const RegexOptions opt = RegexOptions.Singleline | RegexOptions.IgnoreCase;
        foreach (Match tr in Regex.Matches(html, @"<tr[^>]*>(.*?)</tr>", opt))
        {
            var cells = new List<string>();
            foreach (Match td in Regex.Matches(tr.Groups[1].Value, @"<t[dh][^>]*>(.*?)</t[dh]>", opt))
            {
                var cell = Regex.Replace(td.Groups[1].Value, "<[^>]+>", " ");
                cell = System.Net.WebUtility.HtmlDecode(cell)
                    .Replace("\r", " ").Replace("\n", " ").Trim();
                cell = Regex.Replace(cell, @"\s{2,}", " ");
                cells.Add(cell);
            }
            if (cells.Count > 0) sb.AppendLine(string.Join("\t", cells));
        }
        return sb.ToString().Trim();
    }

    private static int MatchCycle(string label, IReadOnlyList<string> cycleLabels)
    {
        var l = (label ?? "").Trim();
        if (l.Length == 0) return -1;
        for (var i = 0; i < cycleLabels.Count; i++)
        {
            var c = (cycleLabels[i] ?? "").Trim();
            if (c.Length == 0) continue;
            if (string.Equals(c, l, StringComparison.OrdinalIgnoreCase) ||
                c.Contains(l, StringComparison.Ordinal) || l.Contains(c, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static double ParseNum(string text)
    {
        var digits = new string((text ?? "").Where(ch => char.IsDigit(ch) || ch == '.' || ch == '-').ToArray());
        return double.TryParse(digits, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

}
