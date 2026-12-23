using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Nova.Browser;

/// <summary>把整课数据编译成可离线、可投影、可隐藏答案的单文件 HTML。</summary>
public static partial class WholeLessonHtml
{
    public const int SchemaVersion = 5;

    /// <summary>模板版本：样式和交互都编译进 HTML，升版本后旧课件在播放时按当前模板重编译。</summary>
    public const int TemplateVersion = 162;

    private static readonly JsonSerializerOptions SidecarJsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>取出 HTML 内嵌的课件数据（`const D = …;` 的 JSON 部分），用于判断 HTML 与 sidecar 是否同一版内容。</summary>
    private static string ExtractDataJson(string html)
    {
        const string marker = "const D = ";
        var at = html.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return "";
        var start = at + marker.Length;
        var lf = html.IndexOf(";\n(function", start, StringComparison.Ordinal);
        var crlf = html.IndexOf(";\r\n(function", start, StringComparison.Ordinal);
        var end = lf >= 0 && (crlf < 0 || lf < crlf) ? lf : crlf;
        return end > start ? html[start..end] : "";
    }

    /// <summary>页型白名单：不在表里的一律降级为空（按普通内容页播放），不阻断老师上课。</summary>
    private static readonly string[] PageTypes =
    [
        "cover", "demo", "compare", "cardgrid", "predict", "drag-sort",
        "define", "practice", "layered", "summary", "homework", "generic",
    ];

    public static string Build(WholeLesson lesson) => Build(lesson, inlineMathJax: false);

    /// <summary>
    /// 生成课件 HTML。
    /// <paramref name="inlineMathJax"/> = false（默认，播放 / 存储用）：公式库只引同目录的
    /// `nova-mathjax-&lt;hash&gt;.js`，取不到依次退回自家服务器、jsDelivr；
    /// = true（「导出单文件」用）：把库整段内联，生成一份拿到任何地方都能离线打开的 HTML。
    /// </summary>
    public static string Build(WholeLesson lesson, bool inlineMathJax)
    {
        Normalize(lesson);
        // 页数 / 步骤线：每次编译都按当前模板与内容重编一次，播放端只认步骤游标
        DeckPlan.CompileSteps(lesson);
        var pages = lesson.Cycles.Sum(c => c.Slides.Count);
        var data = new
        {
            schema = $"nova.wholelesson/{SchemaVersion}",
            title = lesson.Title.Length > 0 ? lesson.Title : "整课课件",
            grade = lesson.Grade,
            subject = lesson.Subject,
            textbook = lesson.Textbook,
            chapter = lesson.Chapter,
            lessonType = lesson.LessonType,
            duration = lesson.Duration > 0 ? lesson.Duration : 45,
            pages,
            // 额外元素的渲染根节点 class：播放器 walk() 用它一次性显示（不拆节拍）
            exCss = DeckExtras.All.SelectMany(e => e.CssClasses).ToArray(),
            homework = lesson.Homework,
            // 渲染器插件清单（renderers/_manifest.json 的实验组件）：播放器按 type 分发到 window.NovaRenderers
            plugins = RendererPlugins.All.Select(p => new { type = p.Type, name = p.Name }).ToList(),
            // 封面六要素（只写在 meta 里）：播放器渲染 cover 页时用
            brand = lesson.Brand,
            edition = lesson.Edition,
            lessonNo = lesson.LessonNo,
            lessonName = lesson.LessonName,
            period = lesson.Period,
            org = lesson.Org,
            coverVariant = lesson.CoverVariant,
            coverWatermark = lesson.CoverWatermark,
            coverScales = lesson.CoverScales,
            cycles = lesson.Cycles.Select(c => new
            {
                id = c.Id,
                label = c.Label,
                minutes = c.Minutes,
                slides = c.Slides.Select(s => new
                {
                    title = s.Title,
                    type = s.Type,
                    @do = s.Do,
                    minutes = s.Minutes,
                    core = s.Core,
                    cut = s.Cut,
                    stepCount = s.StepCount,
                    layout = s.Layout ?? [],
                    widgetStep = s.WidgetStep,
                    reveal = s.Reveal.Select(r => new { content = r.Content, step = r.Step, scale = r.Scale, font = r.Font, color = r.Color, on = r.On }).ToList(),
                    // 并列条目（题组 / 多问 / 分层题）：`标签｜正文`，渲染成悬挂缩进列表
                    items = s.Items,
                    // 对比卡：两张卡并排 + 中间 VS；footer 是页面底部结论条
                    compare = s.Compare.Select(c => new
                    {
                        head = c.Head, mark = c.Mark, tag = c.Tag, tone = c.Tone,
                        body = c.Body, rows = c.Rows, formula = c.Formula,
                        result = c.Result, verdict = c.Verdict,
                    }).ToList(),
                    footer = s.Footer,
                    // 卡片网格（cardGrid）：1–8 张卡自动布局；vs=true 且 2 张时中间加 VS
                    cardGrid = s.CardGrid.Select(c => new
                    {
                        head = c.Head, mark = c.Mark, tag = c.Tag, tone = c.Tone,
                        body = c.Body, rows = c.Rows, formula = c.Formula,
                        result = c.Result, verdict = c.Verdict,
                        // 卡片小图（可选）：head 之下、body 之上；静态子集，见 CardGeoPayload
                        geo = CardGeoPayload(c.Geo),
                    }).ToList(),
                    cardGridVs = s.CardGridVs,
                    cardGridEach = s.CardGridEach,
                    cardGridStep = s.CardGridStep,
                    cardGridScale = s.CardGridScale,
                    cardGridFont = s.CardGridFont,
                    // 表格（table）：表题 / 表头 / 数据行 / 对齐 / 高亮 / 脚注
                    table = s.Table is null ? null : new
                    {
                        caption = s.Table.Caption,
                        head = s.Table.Head.Select(r => r.Select(c => new { t = c.T, span = c.Span }).ToList()).ToList(),
                        rows = s.Table.Rows.Select(r => r.Select(c => new { t = c.T, span = c.Span }).ToList()).ToList(),
                        align = s.Table.Align,
                        highlight = new
                        {
                            rows = s.Table.Highlight.Rows,
                            cols = s.Table.Highlight.Cols,
                            cells = s.Table.Highlight.Cells,
                        },
                        note = s.Table.Note,
                    },
                    tableStep = s.TableStep,
                    tableScale = s.TableScale,
                    tableFont = s.TableFont,
                    // 流程条（steps）：2–3 步横向卡片 / 4–8 步纵向四列行
                    steps = s.Steps.Select(x => new
                    {
                        label = x.Label, title = x.Title, formula = x.Formula,
                        result = x.Result, note = x.Note,
                    }).ToList(),
                    stepsLayout = s.StepsLayout,
                    stepsStep = s.StepsStep,
                    stepsScale = s.StepsScale,
                    stepsFont = s.StepsFont,
                    // 分配律展开：三行（原式 / ↓ / 结果），animate=B 时播放脉冲动画
                    distribute = s.Distribute is null ? null : new
                    {
                        animate = s.Distribute.Animate,
                        factor = s.Distribute.Factor,
                        terms = s.Distribute.Terms.Select(t => new
                        {
                            before = t.Before, after = t.After, changed = t.Changed,
                        }).ToList(),
                        note = s.Distribute.Note,
                    },
                    distributeStep = s.DistributeStep,
                    distributeScale = s.DistributeScale,
                    distributeFont = s.DistributeFont,
                    // 易错对比卡：正确 / 错误并排，只高亮变号的那一处
                    errorPair = s.ErrorPair is null ? null : new
                    {
                        question = s.ErrorPair.Question,
                        right = new
                        {
                            head = s.ErrorPair.Right?.Head ?? "",
                            body = s.ErrorPair.Right?.Body ?? "",
                            why = s.ErrorPair.Right?.Why ?? "",
                            hl = s.ErrorPair.Right?.Hl ?? [],
                        },
                        wrong = new
                        {
                            head = s.ErrorPair.Wrong?.Head ?? "",
                            body = s.ErrorPair.Wrong?.Body ?? "",
                            why = s.ErrorPair.Wrong?.Why ?? "",
                            hl = s.ErrorPair.Wrong?.Hl ?? [],
                        },
                        foot = s.ErrorPair.Foot,
                    },
                    errorPairStep = s.ErrorPairStep,
                    errorPairScale = s.ErrorPairScale,
                    errorPairFont = s.ErrorPairFont,
                    // 移项搬家图：上下两行 + 交叉箭头 + 定义黄框 + 依据绿条（静态）
                    moveVisual = s.MoveVisual is null ? null : new
                    {
                        before = s.MoveVisual.Before,
                        after = s.MoveVisual.After,
                        moves = s.MoveVisual.Moves.Select(m => new { id = m.Id, tone = m.Tone }).ToList(),
                        definition = s.MoveVisual.Definition,
                        basis = s.MoveVisual.Basis,
                    },
                    moveVisualStep = s.MoveVisualStep,
                    // 额外元素（步号 + 占拍）统一由注册表给出：播放器据此判断「这一步有没有新元素」
                    extras = DeckExtras.Ordered.Select(e => new
                    {
                        k = e.Key,
                        step = e.GetStep(s),
                        beats = e.Beats(s),
                    }).ToList(),
                    // 三样额外元素的步号与块级字号 / 字体（编辑器里改）
                    itemsStep = s.ItemsStep,
                    compareStep = s.CompareStep,
                    footerStep = s.FooterStep,
                    itemsScale = s.ItemsScale,
                    itemsFont = s.ItemsFont,
                    compareScale = s.CompareScale,
                    compareFont = s.CompareFont,
                    footerScale = s.FooterScale,
                    footerFont = s.FooterFont,
                    // 教材插图：data 是装配时内嵌的 data URI（单文件交付）
                    figures = s.Figures.Select(f => new
                    {
                        id = f.Id, src = f.Src, data = f.Data, caption = f.Caption,
                        anchor = f.Anchor, layout = f.Layout, width = f.Width, alt = f.Alt,
                        step = f.Step, afterBlock = f.AfterBlock,
                    }).ToList(),
                    // 外部教具：html 是构建期内联的正文，播放端 iframe.srcdoc 赋值（未内联时给 alt 兜底）
                    embed = s.Embed is null ? null : new
                    {
                        src = s.Embed.Src, html = s.Embed.Html, caption = s.Embed.Caption,
                        layout = s.Embed.Layout, height = s.Embed.Height, alt = s.Embed.Alt,
                        step = s.Embed.Step, afterBlock = s.Embed.AfterBlock,
                    },
                    widget = s.Widget is null ? null : new
                    {
                        kind = s.Widget.Kind,
                        bins = s.Widget.Bins,
                        items = s.Widget.Items.Select(x => new { text = x.Text, bin = x.Bin }).ToList(),
                        label = s.Widget.Label, min = s.Widget.Min, max = s.Widget.Max,
                        step = s.Widget.Step, initial = s.Widget.Initial, unit = s.Widget.Unit,
                        foot = s.Widget.Foot,
                        readouts = s.Widget.Readouts.Select(r => new { label = r.Label, expr = r.Expr }).ToList(),
                    },
                    layoutMode = s.LayoutMode,
                    canvasPos = s.CanvasPos.ToDictionary(kv => kv.Key, kv => new
                    {
                        x = kv.Value.X, y = kv.Value.Y, w = kv.Value.W, h = kv.Value.H,
                        rot = kv.Value.Rot, z = kv.Value.Z, locked = kv.Value.Locked,
                    }),
                    blocks = s.Blocks.Select(BlockData).ToList(),
                    // 自由画布元素（自由图形 / 文本框）：百分比定位，叠在页面内容之上
                    free = (s.Free ?? []).Select(f => new
                    {
                        kind = f.Kind, x = f.X, y = f.Y, w = f.W, h = f.H, rot = f.Rot,
                        fill = f.Fill, stroke = f.Stroke, strokeW = f.StrokeW,
                        text = f.Text, color = f.Color, scale = f.Scale, step = f.Step,
                        img = f.Img, fit = f.Fit,
                        cropX = f.CropX, cropY = f.CropY, cropW = f.CropW, cropH = f.CropH,
                        group = f.Group, locked = f.Locked,
                    }).ToList(),
                }).ToList(),
            }).ToList(),
        };
        var json = RendererPlugins.MergeIntoLessonJson(JsonSerializer.Serialize(data), lesson)
            .Replace("</", "<\\/");
        // 额外元素的隐藏规则由注册表生成（新增元素只改 DeckExtras，不用回来补 CSS 选择器）
        var extraHide = string.Join(",", DeckExtras.All
            .SelectMany(e => e.CssClasses)
            .Select(c => "#body ." + c + ".rv:not(.in)"));
        var loader = inlineMathJax
            ? "<script>" + MathJaxJs.Value + "</script>"
            : MathLoaderExternal
                .Replace("__MATHJAXFILE__", MathJaxFile.Value)
                .Replace("__MATHJAXSRC__", MathJaxServerUrl);
        var html = WholeLessonAssets.Template
            .Replace("/*__WHOLE_CSS__*/", WholeLessonAssets.Css)
            .Replace("/*__WHOLE_JS__*/", WholeLessonAssets.Js)
            .Replace("__DATA__", json)
            .Replace("__MATHJAXLOADER__", loader)
            .Replace("__TPL__", TemplateVersion.ToString())
            .Replace("__EXTRAHIDE__", extraHide);
        // 渲染器插件：源码内联在 <body> 开头（主渲染脚本之前注册 window.NovaRenderers）；
        // 开发模式（--dev-renderers）改用 <script src> 指向仓库里的 renderers/*.js（热改不编译）
        if (RendererPlugins.Any)
        {
            var bodyAt = html.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
            var bodyEnd = bodyAt >= 0 ? html.IndexOf('>', bodyAt) : -1;
            if (bodyEnd >= 0) html = html.Insert(bodyEnd + 1, "\n" + RendererPlugins.ScriptBlock);
        }
        return html;
    }

    /// <summary>
    /// 从一份已生成的课件 HTML 里还原结构化原文（`const D = { … };`）。
    /// 用于「没有 .json sidecar」的课件（复制 / 改名 / 另存）：编辑器据此照样能打开。
    /// JSON 是常量，用大括号配平（跳过字符串里的括号与转义）定位结尾，避免非贪婪正则截断。
    /// </summary>
    public static WholeLesson? LessonFromEmbeddedHtml(string html)
    {
        const string marker = "const D = ";
        var at = html.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var start = html.IndexOf('{', at + marker.Length);
        if (start < 0) return null;
        var end = MatchJsonObjectEnd(html, start);
        if (end < 0) return null;
        try
        {
            return JsonSerializer.Deserialize<WholeLesson>(html[start..(end + 1)],
                new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
                    AllowTrailingCommas = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                });
        }
        catch
        {
            return null;
        }
    }

    /// <summary>从 start 的 `{` 开始配平大括号，跳过字符串内容与转义；返回配平的 `}` 下标。</summary>
    private static int MatchJsonObjectEnd(string text, int start)
    {
        var depth = 0;
        var inStr = false;
        var esc = false;
        for (var i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (inStr)
            {
                if (esc) { esc = false; continue; }
                if (ch == '\\') { esc = true; continue; }
                if (ch == '"') inStr = false;
                continue;
            }
            if (ch == '"') { inStr = true; continue; }
            if (ch == '{') depth++;
            else if (ch == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// 播放前确保这份课件跑的是当前模板：旧模板的文件不在库里原地重写，
    /// 而是按 sidecar 里的结构化原文重编译到播放缓存目录，播放缓存那份。
    /// <para>
    /// 不在库里原地重写的原因：打开一节课就会改掉文件内容，之后「同一个内容」会出现
    /// 两份（一份刚生成的、一份被刷新过的），同步后就成了重复文件，清理时又不知道该留哪份。
    /// </para>
    /// </summary>
    public static string PlayablePath(string htmlPath, System.Windows.Window? owner = null)
    {
        try
        {
            if (!File.Exists(htmlPath)) return htmlPath;
            var current = File.ReadAllText(htmlPath, Encoding.UTF8);
            if (!current.Contains("nova.wholelesson/", StringComparison.Ordinal)) return htmlPath;

            var templateFresh = current.Contains($"nova-whole-template\" content=\"{TemplateVersion}\"", StringComparison.Ordinal);
            var sidecar = Path.ChangeExtension(htmlPath, ".json");
            var deckDir = Path.GetDirectoryName(Path.GetFullPath(htmlPath)) ?? "";

            WholeLesson? lesson = null;
            JsonObject? sideObj = null;
            if (File.Exists(sidecar))
            {
                try
                {
                    sideObj = JsonNode.Parse(File.ReadAllText(sidecar, Encoding.UTF8)) as JsonObject;
                    if (sideObj?["lesson"] is JsonObject rawLesson)
                        lesson = JsonSerializer.Deserialize<WholeLesson>(rawLesson.ToJsonString(),
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                catch { /* sidecar 损坏就按原文件播放 */ }
            }

            // 外部 lesson.yaml / 教案 MD 版本升级：弹确认框（附变化摘要），确认后按新版本重编并覆盖课件
            var sourceAsked = false;
            if (lesson is not null && sideObj is not null &&
                TryUpgradeFromSources(htmlPath, sidecar, sideObj, ref lesson, owner, out sourceAsked) && File.Exists(htmlPath))
            {
                current = File.ReadAllText(htmlPath, Encoding.UTF8);
                templateFresh = current.Contains($"nova-whole-template\" content=\"{TemplateVersion}\"", StringComparison.Ordinal);
            }

            // 外部教具被改过（assets/教具 里的 HTML 更新了）：播放前把最新正文换进来，课件自动跟着变
            var embedChanged = false;
            var embedStamp = new StringBuilder();
            if (lesson is not null)
            {
                foreach (var e in lesson.Cycles.SelectMany(c => c.Slides).Select(s => s.Embed))
                {
                    if (e is null || e.Src.Length == 0) continue;
                    var latest = DeckPlan.ReadEmbedHtml(e.Src, e.BaseDir, deckDir);
                    if (latest is null) continue;
                    if (!string.Equals(latest, e.Html, StringComparison.Ordinal)) { e.Html = latest; embedChanged = true; }
                    embedStamp.Append('|').Append(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(latest)))[..12]);
                }
            }

            // sidecar 的结构化内容比播放用 HTML 新（外部工具更新了课件、或重新生成后 HTML 未落盘）：
            // 否则会一直按旧 HTML 静默播放，老师改过的 yaml / md / 教具变化像“检测不到”一样。
            if (!sourceAsked && lesson is not null && sideObj is not null && templateFresh && File.Exists(sidecar)
                && File.GetLastWriteTimeUtc(sidecar) > File.GetLastWriteTimeUtc(htmlPath).AddSeconds(2))
            {
                var builtHtml = Build(lesson);
                var wantD = ExtractDataJson(builtHtml);
                var haveD = ExtractDataJson(current);
                if (wantD.Length > 0 && haveD.Length > 0 && !string.Equals(wantD, haveD, StringComparison.Ordinal))
                {
                    var sig = DeckSources.Hash(wantD);
                    var skippedSig = sideObj["htmlSkippedData"] is JsonValue hv && hv.TryGetValue<string>(out var hs) ? hs ?? "" : "";
                    if (string.Equals(sig, skippedSig, StringComparison.Ordinal))
                        return htmlPath;   // 老师上次选了「暂不更新」，按旧版播放，不反复打扰
                    var askOwner = owner ?? System.Windows.Application.Current?.Windows
                        .OfType<System.Windows.Window>().FirstOrDefault(w => w.IsVisible && w.IsActive);
                    var okHtml = ConfirmDialog.Ask(askOwner, "课件内容有更新",
                        "检测到这份课件的内容已更新（配套的 lesson.yaml / 教案 / 教具或结构化内容有变化），但当前播放用的 HTML 还是旧版。\n\n" +
                        "确认：按最新内容重新生成并播放（会覆盖库里的课件）；取消：本次仍按旧版播放（此版本不再提醒）。",
                        "立即更新", "暂不更新");
                    if (!okHtml)
                    {
                        sideObj["htmlSkippedData"] = sig;
                        try { File.WriteAllText(sidecar, sideObj.ToJsonString(SidecarJsonOpts), new UTF8Encoding(false)); } catch { /* 记不住只是下次再问 */ }
                        return htmlPath;
                    }
                    try
                    {
                        File.WriteAllText(htmlPath, builtHtml, new UTF8Encoding(false));
                        current = builtHtml;
                        sideObj.Remove("htmlSkippedData");
                        try { File.WriteAllText(sidecar, sideObj.ToJsonString(SidecarJsonOpts), new UTF8Encoding(false)); } catch { /* 课件已更新 */ }
                        CoursewareStore.Forget(htmlPath);
                        embedChanged = false;
                        return htmlPath;
                    }
                    catch { /* 写不进去就继续走缓存重编 */ }
                }
            }

            if (templateFresh && !embedChanged) return htmlPath;
            if (lesson is null || lesson.Cycles.Count == 0) return htmlPath;

            // 缓存键 = 原路径 + 修改时间 + 模板版本 + 教具正文指纹：教具一改就换一份，不会读到旧的
            var stamp = $"{Path.GetFullPath(htmlPath)}|{File.GetLastWriteTimeUtc(htmlPath).Ticks}|{TemplateVersion}{embedStamp}";
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)))[..16].ToLowerInvariant();
            var dir = Path.Combine(App.DataRoot, "playcache");
            Directory.CreateDirectory(dir);
            var cached = Path.Combine(dir, key + ".html");
            if (!File.Exists(cached))
            {
                var html = Build(lesson);
                if (html.Length < 10_000) return htmlPath;
                File.WriteAllText(cached, html, new UTF8Encoding(false));
                // 缓存只留最近 30 份：一节课一份，几十份足够，不会越攒越多
                try
                {
                    var old = new DirectoryInfo(dir).GetFiles("*.html");
                    if (old.Length > 40)
                        foreach (var f in old.OrderBy(x => x.LastWriteTimeUtc).Take(old.Length - 30))
                            try { f.Delete(); } catch { /* 正在播放的那份删不掉就算了 */ }
                }
                catch { /* 清理失败不影响播放 */ }
            }
            // 公式库按内容哈希写到同一目录（缓存命中也要补：清缓存只删 html，库文件丢了要能自愈）
            EnsureMathJaxFile(dir);
            // 只留当前版本的库文件：MathJax 升级后旧 hash 的 2MB 文件不再堆积
            try
            {
                var keep = MathJaxFile.Value;
                foreach (var f in new DirectoryInfo(dir).GetFiles("nova-mathjax-*.js"))
                    if (!string.Equals(f.Name, keep, StringComparison.Ordinal))
                        try { f.Delete(); } catch { /* 正在被播放页加载，下次再删 */ }
            }
            catch { /* 清理失败不影响播放 */ }
            return cached;
        }
        catch
        {
            return htmlPath;   // 重编译失败就按原文件播放，不阻断上课
        }
    }

    /// <summary>
    /// 播放前检查 sidecar 里记录的配套 lesson.yaml / 教案 MD 是否有新版本：
    /// 有变化就弹确认框并附简要差异；确认后按新 YAML 重编并覆盖库里的课件与 sidecar，
    /// 选「暂不升级」则记住该版本哈希、本次按原课件播放。返回 true 表示课件已升级重写。
    /// </summary>
    private static bool TryUpgradeFromSources(string htmlPath, string sidecar, JsonObject sideObj, ref WholeLesson lesson,
        System.Windows.Window? owner, out bool asked)
    {
        asked = false;
        var src = DeckSources.FromJson(sideObj["sources"]);
        if (!src.HasAny) return false;

        var yamlNow = "";
        var yamlChanged = false;
        if (src.YamlPath.Length > 0 && File.Exists(src.YamlPath))
        {
            try { yamlNow = File.ReadAllText(src.YamlPath, Encoding.UTF8); } catch { /* 读不到按没变 */ }
            if (yamlNow.Length > 0)
            {
                var h = DeckSources.Hash(yamlNow);
                if (h != src.YamlHash && h != src.YamlSkipped) yamlChanged = true;
            }
        }
        var mdNow = "";
        var mdChanged = false;
        if (src.MdPath.Length > 0 && File.Exists(src.MdPath))
        {
            try { mdNow = File.ReadAllText(src.MdPath, Encoding.UTF8); } catch { /* 读不到按没变 */ }
            if (mdNow.Length > 0)
            {
                var h = DeckSources.Hash(mdNow);
                if (h != src.MdHash && h != src.MdSkipped) mdChanged = true;
            }
        }
        if (!yamlChanged && !mdChanged) return false;
        asked = true;

        var canRebuild = yamlNow.Length > 0;
        var sb = new StringBuilder("检测到这份课件配套的外部文件已升级：\n");
        if (yamlChanged)
        {
            var oldYaml = src.YamlText.Length > 0 ? src.YamlText : DeckYaml.Write(lesson);
            string diff;
            try { diff = (DeckRevisions.Diff(oldYaml, yamlNow) ?? "").Trim(); }
            catch { diff = ""; }
            sb.Append("\n【lesson.yaml】").Append(Path.GetFileName(src.YamlPath)).Append('\n');
            sb.Append(diff.Length > 0 && diff != "+0 −0 改0"
                ? DeckSources.LimitLines(diff, 5)
                : "（内容有调整）");
            sb.Append('\n');
        }
        if (mdChanged)
        {
            sb.Append("\n【教案 MD】").Append(Path.GetFileName(src.MdPath)).Append('\n');
            sb.Append(DeckSources.LimitLines(DeckSources.MdDiffSummary(src.MdText, mdNow), 4)).Append('\n');
        }
        sb.Append('\n');
        if (canRebuild)
        {
            if (mdChanged && !yamlChanged)
                sb.Append("注意：课件页面由 lesson.yaml 装配，本次只更新了教案 MD；确认后会记录最新教案，页面如需跟着变请同步更新 lesson.yaml。\n");
            sb.Append("升级会自动保留你在课件编辑器里的修改（自由图形 / 图片 / 排版 / 文字等）并合并新内容。\n");
            sb.Append("确认：立即按新版本升级这份课件；取消：暂不升级（本次按旧版播放，此版本不再提醒）。");
        }
        else
        {
            sb.Append("本课件没有可装配的 lesson.yaml，教案 MD 更新不会自动改变已生成页面；确认后记录最新教案，可用右键「重新生成本课件」按新教案重做。");
        }

        var askOwner = owner ?? System.Windows.Application.Current?.Windows
            .OfType<System.Windows.Window>().FirstOrDefault(w => w.IsVisible && w.IsActive);
        var ok = ConfirmDialog.Ask(askOwner, yamlChanged ? "外部课件源已升级" : "教案 MD 已升级",
            sb.ToString(), canRebuild ? "立即升级" : "知道了", "暂不升级");
        if (!ok)
        {
            if (yamlChanged) src.YamlSkipped = DeckSources.Hash(yamlNow);
            if (mdChanged) src.MdSkipped = DeckSources.Hash(mdNow);
            DeckSources.PatchSidecar(sidecar, src);
            return false;
        }

        if (!canRebuild)
        {
            if (mdChanged) { src.MdHash = DeckSources.Hash(mdNow); src.MdText = mdNow; src.MdSkipped = ""; }
            DeckSources.PatchSidecar(sidecar, src);
            return false;
        }

        var yamlDir = Path.GetDirectoryName(src.YamlPath) ?? "";
        WholeLesson? renewed;
        try { renewed = DeckPlan.BuildLessonFromYaml(yamlNow, lesson.Title, yamlDir); }
        catch { renewed = null; }
        if (renewed is null || renewed.Cycles.Count == 0)
        {
            System.Windows.MessageBox.Show(
                "新的 lesson.yaml 解析不出可用页面，已继续使用原课件。\n请检查文件格式后再播放。",
                "外部升级失败", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return false;
        }
        if (renewed.LessonType.Length == 0) renewed.LessonType = lesson.LessonType;
        // 老师可能在课件编辑器里改过这份课件：三方合并（旧 yaml 基线 / 当前 sidecar / 新 yaml），
        // 保留编辑器修改（自由图形 / 图片 / 排版 / 文字等），同时应用新 yaml 的内容更新；
        // 双方都改过的冲突页交给老师选择以谁为准
        var mergeConflicts = LessonMerge.FindConflicts(lesson, renewed, src.YamlText, yamlDir);
        MergeChoice? mergeChoice = null;
        if (mergeConflicts.Count > 0)
        {
            mergeChoice = MergeConflictWindow.Ask(askOwner, mergeConflicts);
            if (mergeChoice is null)
            {
                // 取消升级：记住这个版本暂不提醒，本次按旧课件播放
                if (yamlChanged) src.YamlSkipped = DeckSources.Hash(yamlNow);
                if (mdChanged) src.MdSkipped = DeckSources.Hash(mdNow);
                DeckSources.PatchSidecar(sidecar, src);
                return false;
            }
        }
        renewed = LessonMerge.MergeWithExisting(lesson, renewed, src.YamlText, yamlDir, out _, mergeChoice);
        var html = Build(renewed);
        if (html.Length < 10_000) return false;

        // 确认升级后写回库里的课件与 sidecar：课件永久是新版，下次播放不再重复询问
        File.WriteAllText(htmlPath, html, new UTF8Encoding(false));
        if (mdNow.Length > 0)
        {
            src.MdHash = DeckSources.Hash(mdNow);
            src.MdText = mdNow;
        }
        src.YamlHash = DeckSources.Hash(yamlNow);
        src.YamlText = yamlNow;
        src.YamlSkipped = "";
        src.MdSkipped = "";
        sideObj["lesson"] = JsonSerializer.SerializeToNode(renewed);
        sideObj["title"] = renewed.Title;
        sideObj["slides"] = renewed.Cycles.Sum(c => c.Slides.Count);
        sideObj["cycles"] = renewed.Cycles.Count;
        sideObj["duration"] = renewed.Duration;
        sideObj["sources"] = src.ToJson();
        // 冲突中保留老师的部分 = 仍跳过的 yaml 更新；全按 yaml 或没有冲突则清掉旧标记
        var pendingNode = LessonMerge.PendingNode(mergeConflicts, mergeChoice);
        if (pendingNode is not null) sideObj["mergePending"] = pendingNode;
        else sideObj.Remove("mergePending");
        try
        {
            File.WriteAllText(sidecar, sideObj.ToJsonString(SidecarJsonOpts), new UTF8Encoding(false));
        }
        catch { /* sidecar 写失败不影响已升级的课件 */ }
        lesson = renewed;
        CoursewareStore.Forget(htmlPath);
        return true;
    }

    /// <summary>
    /// 白板「画图」叠层：复用整课模板，只留整屏黑板 + 画图工具条（同一套画图内核）。
    /// 白板窗口用 WebView2 加载这一页；手写仍由白板的 InkCanvas 负责。
    /// </summary>
}
