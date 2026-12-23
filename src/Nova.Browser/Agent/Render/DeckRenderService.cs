using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;

namespace Nova.Browser.Agent.Render;

/// <summary>单页渲染结果：截图路径 + DOM 版面量测。</summary>
public sealed class DeckRenderPage
{
    /// <summary>页序号（从 1 开始）。</summary>
    public int Index { get; init; }
    public string Title { get; init; } = "";
    public string ImagePath { get; init; } = "";
    public JsonObject Metrics { get; init; } = new();
}

/// <summary>画布缩略图的单页缓存槽：按页内容哈希对应一张 PNG，未变化的页直接复用。</summary>
public sealed class DeckCanvasSlot
{
    /// <summary>页序号（从 1 开始）。</summary>
    public int Index { get; init; }
    public string Title { get; init; } = "";
    /// <summary>缓存 PNG 路径（Cached=false 时是待写入的目标路径）。</summary>
    public string ImagePath { get; set; } = "";
    public bool Cached { get; set; }
    public string CacheKey { get; init; } = "";
}

/// <summary>一次 deck.render 的完整结果。</summary>
public sealed class DeckRenderResult
{
    public int TotalPages { get; init; }
    public bool Truncated { get; init; }
    public List<DeckRenderPage> Pages { get; } = new();
    public JsonObject Metrics { get; } = new();
    public List<string> JsErrors { get; } = new();
}

/// <summary>
/// 整课课件离屏渲染：把 lesson 编译成单文件 HTML 写到 DataRoot/agent/render/&lt;key&gt;/，
/// 用隐藏 WebView2 逐页切到「终态」截图并量测版面（越界 / 裁切 / 重叠 / 最小字号）。
/// </summary>
public static class DeckRenderService
{
    /// <summary>一次调用最多渲染的页数（整份课件一般 10–30 页）。</summary>
    public const int MaxPagesPerCall = 60;

    public static async Task<(DeckRenderResult? Result, string Error)> RenderAsync(
        WholeLesson lesson,
        string deckKey,
        int? pageIndex,
        string? pageTitle,
        int width,
        int height,
        double scale,
        bool measure,
        bool proj,
        CancellationToken ct,
        Action<int, int>? onProgress = null)
    {
        var app = Application.Current;
        if (app is null) return (null, "离屏渲染需要 WPF 应用环境");
        if (!app.Dispatcher.CheckAccess())
        {
            return await app.Dispatcher
                .InvokeAsync(() => RenderAsync(lesson, deckKey, pageIndex, pageTitle, width, height, scale, measure, proj, ct, onProgress))
                .Task.Unwrap();
        }

        string root;
        string htmlPath;
        try
        {
            root = Path.Combine(App.DataRoot, "agent", "render", SafeKey(deckKey));
            Directory.CreateDirectory(root);
            htmlPath = Path.Combine(root, "deck.html");
            var html = WholeLessonHtml.Build(lesson);
            File.WriteAllText(htmlPath, html, new UTF8Encoding(false));
            WholeLessonHtml.EnsureMathJaxFile(root);
        }
        catch (Exception ex)
        {
            return (null, "编译渲染页面失败：" + ex.GetBaseException().Message);
        }

        try
        {
            var result = await OffscreenWebHost.WithHostAsync(width, height, async host =>
            {
                await host.NavigateAsync(htmlPath, ct);
                var ready = await host.WaitForFlagAsync(
                    "!!(window.__novaRender && window.__novaRender.ready && window.__novaRender.ready())",
                    12000, ct);
                if (!ready) return (Result: (DeckRenderResult?)null, Error: "渲染页面脚本未就绪（整课脚本可能出错）");

                if (proj)
                {
                    await host.EvalAsync("window.__novaRender.setProj(true)");
                    await Task.Delay(160, ct);
                }
                if (Math.Abs(scale - 1) > 0.001)
                {
                    var pct = (scale * 100).ToString("0.##", CultureInfo.InvariantCulture);
                    await host.EvalAsync($"window.__novaApplyZoom && window.__novaApplyZoom({pct})");
                    await Task.Delay(260, ct);
                }

                var titles = new List<string>();
                try
                {
                    var raw = await host.EvalAsync("window.__novaRender.titles()");
                    titles = JsonSerializer.Deserialize<List<string>>(raw) ?? [];
                }
                catch { /* 标题读不到就按空标题处理 */ }
                var total = titles.Count;
                if (total == 0)
                {
                    var countRaw = await host.EvalAsync("window.__novaRender.count()");
                    if (int.TryParse(countRaw, out var n)) total = n;
                }
                if (total == 0) return (Result: (DeckRenderResult?)null, Error: "课件里没有可渲染的页");

                var targets = new List<int>();
                var truncated = false;
                if (pageIndex.HasValue)
                {
                    var p = pageIndex.Value;
                    if (p < 1 || p > total)
                        return (Result: (DeckRenderResult?)null, Error: $"page 超出范围：共 {total} 页（1–{total}）");
                    targets.Add(p - 1);
                }
                else if (!string.IsNullOrWhiteSpace(pageTitle))
                {
                    var q = pageTitle.Trim();
                    var qLoose = Loose(q);
                    for (var k = 0; k < total; k++)
                    {
                        var t = k < titles.Count ? titles[k] : "";
                        if (t.Contains(q, StringComparison.OrdinalIgnoreCase) || Loose(t).Contains(qLoose, StringComparison.Ordinal))
                            targets.Add(k);
                    }
                    if (targets.Count == 0)
                    {
                        var hint = string.Join("、", titles.Where(t => t.Length > 0).Take(12));
                        return (Result: (DeckRenderResult?)null,
                            Error: $"没有标题包含「{q}」的页。可用页标题：{hint}");
                    }
                }
                else
                {
                    for (var k = 0; k < total; k++) targets.Add(k);
                    if (targets.Count > MaxPagesPerCall)
                    {
                        targets = targets.Take(MaxPagesPerCall).ToList();
                        truncated = true;
                    }
                }

                var result = new DeckRenderResult { TotalPages = total, Truncated = truncated };
                var aggX = 0;
                var aggY = 0;
                var aggClipped = new List<string>();
                var aggOverlap = new List<string>();
                var aggOut = new List<string>();
                var aggFont = double.MaxValue;
                var pagesWithIssues = 0;

                foreach (var idx in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    await host.EvalAsync($"window.__novaRender.goto({idx})");
                    var done = await host.WaitForFlagAsync("window.__novaRender.done()", 6000, ct);

                    var metrics = new JsonObject();
                    if (measure)
                    {
                        var mraw = await host.EvalAsync("window.__novaRender.measure()");
                        if (JsonNode.Parse(mraw) is JsonObject mo) metrics = mo;
                    }
                    if (!done) metrics["timeout"] = true;

                    var pageNo = idx + 1;
                    var title = metrics["pageTitle"] is JsonValue tv && tv.TryGetValue<string>(out var ts) && !string.IsNullOrWhiteSpace(ts)
                        ? ts
                        : (idx < titles.Count ? titles[idx] : "");
                    var imgPath = Path.Combine(root, $"p{pageNo:00}.png");
                    try
                    {
                        var png = await host.CapturePngAsync();
                        await File.WriteAllBytesAsync(imgPath, png, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        imgPath = "";
                        metrics["captureError"] = ex.GetBaseException().Message;
                    }

                    result.Pages.Add(new DeckRenderPage { Index = pageNo, Title = title, ImagePath = imgPath, Metrics = metrics });
                    try { onProgress?.Invoke(result.Pages.Count, targets.Count); } catch { /* 进度回调失败不影响渲染 */ }
                    if (!measure) continue;

                    var ox = ToInt(metrics["overflowX"]);
                    var oy = ToInt(metrics["overflowY"]);
                    aggX = Math.Max(aggX, ox);
                    aggY = Math.Max(aggY, oy);
                    var pageClip = Collect(metrics["clipped"], x =>
                    {
                        var e = Str(x["el"]);
                        var dx = ToInt(x["overflowX"]);
                        var dy = ToInt(x["overflowY"]);
                        var parts = new List<string>();
                        if (dx > 0) parts.Add("横 " + dx + "px");
                        if (dy > 0) parts.Add("纵 " + dy + "px");
                        return $"{e}（{string.Join("/", parts)}）";
                    });
                    var pageOverlap = Collect(metrics["overlap"], x =>
                        $"{Str(x["a"])} ∩ {Str(x["b"])}（{Math.Round(ToDouble(x["ratio"]) * 100)}%）");
                    var pageOut = Collect(metrics["outOfView"], x => $"{Str(x["el"])}（超出 {ToInt(x["px"])}px）");
                    var pageFont = ToDouble(metrics["fontMinPx"]);
                    if (pageFont > 0) aggFont = Math.Min(aggFont, pageFont);

                    var prefix = $"第{pageNo}页《{title}》";
                    aggClipped.AddRange(pageClip.Select(s => prefix + "：" + s));
                    aggOverlap.AddRange(pageOverlap.Select(s => prefix + "：" + s));
                    aggOut.AddRange(pageOut.Select(s => prefix + "：" + s));
                    if (ox > 2 || oy > 2 || pageClip.Count > 0 || pageOverlap.Count > 0 || pageOut.Count > 0 || !done)
                        pagesWithIssues++;
                }

                result.Metrics["overflowX"] = aggX;
                result.Metrics["overflowY"] = aggY;
                result.Metrics["clipped"] = ToJsonArray(aggClipped);
                result.Metrics["overlap"] = ToJsonArray(aggOverlap);
                result.Metrics["outOfView"] = ToJsonArray(aggOut);
                result.Metrics["fontMinPx"] = aggFont == double.MaxValue ? 0 : Math.Round(aggFont, 1);
                result.Metrics["pagesWithIssues"] = pagesWithIssues;
                result.Metrics["renderedPages"] = result.Pages.Count;

                try
                {
                    var eraw = await host.EvalAsync("window.__novaErrors || []");
                    var errs = JsonSerializer.Deserialize<List<string>>(eraw) ?? [];
                    foreach (var e in errs.Where(e => !string.IsNullOrWhiteSpace(e)).Take(10)) result.JsErrors.Add(e);
                }
                catch { /* 脚本错误收集失败不影响结果 */ }

                return (Result: (DeckRenderResult?)result, Error: "");
            }, ct);
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (null, "离屏渲染失败：" + ex.GetBaseException().Message);
        }
    }

    // ==================== 画布预览：按页内容寻址缓存 ====================
    // 模型改一页就重渲染整堂课（16 页要 5–8 秒），大部分页面其实没变。
    // 这里给每页按「模板版本 + 视口尺寸 + 课件级共享字段 + 该页内容 + 页码」哈希缓存 PNG，
    // 只有内容有变的页才启动离屏渲染；其余页直接从磁盘缓存读，几乎零等待。

    private static readonly JsonSerializerOptions CacheJsonOpts = new() { WriteIndented = false };
    private static int _pageCachePruned;
    private static string PageCacheDir => Path.Combine(App.DataRoot, "agent", "render-cache", "pages");

    /// <summary>准备画布缓存槽（不启动 WebView2）：归一化课件、算每页哈希、检查缓存是否命中。必须在 WPF UI 线程调用。</summary>
    public static List<DeckCanvasSlot> PlanCanvasThumbs(WholeLesson lesson, int width, int height)
    {
        var list = new List<DeckCanvasSlot>();
        try
        {
            WholeLessonHtml.Normalize(lesson);
            DeckPlan.CompileSteps(lesson);
            var pages = lesson.Cycles.Sum(c => c.Slides.Count);
            if (pages == 0) return list;
            var dir = PageCacheDir;
            Directory.CreateDirectory(dir);
            PrunePageCache(dir);
            // 课件级共享字段（任何一项变了都会影响每一页的渲染结果）
            var shared = JsonSerializer.Serialize(new
            {
                v = WholeLessonHtml.TemplateVersion,
                w = width,
                h = height,
                title = lesson.Title,
                grade = lesson.Grade,
                subject = lesson.Subject,
                textbook = lesson.Textbook,
                chapter = lesson.Chapter,
                lessonType = lesson.LessonType,
                duration = lesson.Duration,
                homework = lesson.Homework,
                brand = lesson.Brand,
                edition = lesson.Edition,
                lessonNo = lesson.LessonNo,
                lessonName = lesson.LessonName,
                period = lesson.Period,
                org = lesson.Org,
                coverVariant = lesson.CoverVariant,
                coverWatermark = lesson.CoverWatermark,
                coverScales = lesson.CoverScales,
                cycles = lesson.Cycles.Select(c => new { c.Id, c.Label, c.Minutes }).ToList(),
            }, CacheJsonOpts);
            var sharedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(shared)))[..16].ToLowerInvariant();
            var pageNo = 0;
            foreach (var c in lesson.Cycles)
            {
                foreach (var s in c.Slides)
                {
                    pageNo++;
                    var slideJson = JsonSerializer.Serialize(s, CacheJsonOpts);
                    var raw = $"{sharedHash}|{pageNo}/{pages}|{c.Id}|{slideJson}";
                    var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..24].ToLowerInvariant();
                    var path = Path.Combine(dir, key + ".png");
                    var cached = false;
                    try { cached = File.Exists(path) && new FileInfo(path).Length > 0; } catch { /* 读取失败按未缓存处理 */ }
                    list.Add(new DeckCanvasSlot { Index = pageNo, Title = s.Title ?? "", ImagePath = path, Cached = cached, CacheKey = key });
                }
            }
        }
        catch { /* 规划失败返回已有部分 */ }
        return list;
    }

    /// <summary>清理太旧的画布缓存（每进程只在第一次用到缓存时做一次）。</summary>
    private static void PrunePageCache(string dir)
    {
        if (Interlocked.Exchange(ref _pageCachePruned, 1) != 0) return;
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-14);
            foreach (var f in new DirectoryInfo(dir).GetFiles("*.png"))
            {
                if (f.LastWriteTimeUtc >= cutoff) continue;
                try { f.Delete(); } catch { /* 单个文件删不掉不影响 */ }
            }
        }
        catch { /* 清理失败不影响渲染 */ }
    }

    /// <summary>
    /// 画布缩略图渲染：只渲染缓存未命中的页（其余页直接返回缓存路径），一页没变时不启动离屏 WebView2。
    /// <paramref name="onlyIndexes"/> 非空时只处理这些页（用于大图高清预览按需渲染）。
    /// </summary>
    public static async Task<(List<DeckCanvasSlot>? Pages, string Error)> RenderCanvasThumbsAsync(
        WholeLesson lesson,
        string deckKey,
        int width,
        int height,
        IReadOnlyCollection<int>? onlyIndexes,
        CancellationToken ct,
        Action<int, int>? onProgress = null)
    {
        var app = Application.Current;
        if (app is null) return (null, "离屏渲染需要 WPF 应用环境");
        if (!app.Dispatcher.CheckAccess())
        {
            return await app.Dispatcher
                .InvokeAsync(() => RenderCanvasThumbsAsync(lesson, deckKey, width, height, onlyIndexes, ct, onProgress))
                .Task.Unwrap();
        }

        var plan = PlanCanvasThumbs(lesson, width, height);
        if (plan.Count == 0) return (null, "课件里没有可渲染的页");
        var targets = onlyIndexes is null
            ? plan
            : plan.Where(p => onlyIndexes.Contains(p.Index)).ToList();
        if (targets.Count == 0) return (null, "没有要渲染的页");
        var missing = targets.Where(p => !p.Cached).ToList();
        if (missing.Count == 0) return (targets, "");

        string root;
        string htmlPath;
        try
        {
            root = Path.Combine(App.DataRoot, "agent", "render", SafeKey(deckKey));
            Directory.CreateDirectory(root);
            htmlPath = Path.Combine(root, "deck.html");
            var html = WholeLessonHtml.Build(lesson);
            File.WriteAllText(htmlPath, html, new UTF8Encoding(false));
            WholeLessonHtml.EnsureMathJaxFile(root);
        }
        catch (Exception ex)
        {
            return (null, "编译渲染页面失败：" + ex.GetBaseException().Message);
        }

        try
        {
            var error = "";
            await OffscreenWebHost.WithHostAsync(width, height, async host =>
            {
                await host.NavigateAsync(htmlPath, ct);
                var ready = await host.WaitForFlagAsync(
                    "!!(window.__novaRender && window.__novaRender.ready && window.__novaRender.ready())",
                    12000, ct);
                if (!ready)
                {
                    error = "渲染页面脚本未就绪（整课脚本可能出错）";
                    return 0;
                }
                // 预览用投影视角：隐藏教师板书区与两侧工具条，课件本体占满宽度（上课时板书可收起，不该占掉三分之一）
                await host.EvalAsync("document.body.classList.add('render-preview')");
                var done = 0;
                foreach (var slot in missing)
                {
                    ct.ThrowIfCancellationRequested();
                    await host.EvalAsync($"window.__novaRender.goto({slot.Index - 1})");
                    await host.WaitForFlagAsync("window.__novaRender.done()", 6000, ct);
                    try
                    {
                        var png = await host.CapturePngAsync();
                        var tmp = slot.ImagePath + ".tmp";
                        await File.WriteAllBytesAsync(tmp, png, ct);
                        File.Move(tmp, slot.ImagePath, overwrite: true);
                        slot.Cached = true;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        /* 单页截图失败不影响别的页，下次还会重试这一页 */
                    }
                    done++;
                    try { onProgress?.Invoke(done, missing.Count); } catch { /* 进度回调失败不影响渲染 */ }
                }
                return 0;
            }, ct);
            if (error.Length > 0) return (null, error);
            return (targets, "");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (null, "离屏渲染失败：" + ex.GetBaseException().Message);
        }
    }

    private static string SafeKey(string key)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(key ?? ""));
        return Convert.ToHexString(bytes)[..12].ToLowerInvariant();
    }

    private static string Loose(string s) =>
        new string((s ?? "").Where(c => !char.IsWhiteSpace(c) && c != '《' && c != '》' && c != '：' && c != ':').ToArray());

    private static string Str(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static int ToInt(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        return 0;
    }

    private static double ToDouble(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        return 0;
    }

    private static List<string> Collect(JsonNode? arr, Func<JsonNode, string> fmt)
    {
        var list = new List<string>();
        if (arr is not JsonArray a) return list;
        foreach (var item in a)
        {
            if (item is null) continue;
            try { list.Add(fmt(item)); } catch { /* 单条格式异常跳过 */ }
        }
        return list;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (var s in items) arr.Add(s);
        return arr;
    }
}
