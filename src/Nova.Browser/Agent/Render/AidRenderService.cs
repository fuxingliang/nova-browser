using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;

namespace Nova.Browser.Agent.Render;

public sealed class AidMatrixShot
{
    public int[] Size { get; init; } = [0, 0];
    public string Theme { get; init; } = "light";
    public string State { get; init; } = "initial";
    public string ImagePath { get; init; } = "";
    public JsonObject Metrics { get; init; } = new();
}

public sealed class AidMatrixResult
{
    public List<AidMatrixShot> Shots { get; } = new();
    public JsonObject Metrics { get; } = new();
    public List<string> Actions { get; } = new();
    /// <summary>自定义 actions 执行过程中是否真的改变过状态（键 = 尺寸/主题）。</summary>
    public Dictionary<string, bool> ComboChanged { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 外部教具离屏渲染矩阵：把教具 HTML 复制并注入探测脚本，用隐藏 WebView2 在
/// 尺寸 × 主题 × 状态（初始 / 交互后 / 重置）下截图 + DOM 量测（溢出 / 越界 / 裁切 / 重叠 / 命中区 / 最小字号）。
/// </summary>
public static class AidRenderService
{
    public static async Task<(AidMatrixResult? Result, string Error)> RenderAsync(
        string htmlPath,
        IReadOnlyList<(int W, int H)> sizes,
        IReadOnlyList<string> themes,
        bool proj,
        CancellationToken ct,
        IReadOnlyList<JsonObject>? actions = null)
    {
        var app = Application.Current;
        if (app is null) return (null, "离屏渲染需要 WPF 应用环境");
        if (!app.Dispatcher.CheckAccess())
        {
            return await app.Dispatcher
                .InvokeAsync(() => RenderAsync(htmlPath, sizes, themes, proj, ct, actions))
                .Task.Unwrap();
        }

        string src;
        try { src = File.ReadAllText(htmlPath); }
        catch (Exception ex) { return (null, "读取教具 HTML 失败：" + ex.GetBaseException().Message); }
        if (string.IsNullOrWhiteSpace(src)) return (null, "教具 HTML 为空");

        string root;
        string probePath;
        try
        {
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(src)))[..12].ToLowerInvariant();
            root = Path.Combine(App.DataRoot, "agent", "aid-matrix", key);
            Directory.CreateDirectory(root);
            probePath = Path.Combine(root, "probe.html");
            File.WriteAllText(probePath, InjectProbe(src), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            return (null, "准备教具渲染页面失败：" + ex.GetBaseException().Message);
        }

        try
        {
            var first = sizes.Count > 0 ? sizes[0] : (1280, 720);
            var (result, error) = await OffscreenWebHost.WithHostAsync(first.Item1, first.Item2, async host =>
            {
                var res = new AidMatrixResult();
                var readyExpr = "!!(window.__novaAidProbe && window.__novaAidProbe.ready)";
                foreach (var (w, h) in sizes)
                {
                    ct.ThrowIfCancellationRequested();
                    await host.ResizeAsync(w, h);
                    foreach (var theme in themes)
                    {
                        ct.ThrowIfCancellationRequested();
                        // 每个「尺寸 × 主题」组合都重新加载页面，保证初始状态干净
                        await host.NavigateAsync(probePath, ct);
                        if (!await host.WaitForFlagAsync(readyExpr, 8000, ct))
                            return (Result: (AidMatrixResult?)null, Error: "教具页面脚本未就绪");
                        await ApplyEnvAsync(host, theme, proj);
                        await Task.Delay(140, ct);

                        await CaptureAsync(host, res, root, w, h, theme, "initial", ct);

                        if (actions is { Count: > 0 })
                        {
                            // actions 逐条在 C# 执行：wait 用真正的异步等待（JS 里忙等会冻结页面、动画/定时器都不走）
                            var logs = new List<string>();
                            var changed = false;
                            foreach (var act in actions)
                            {
                                ct.ThrowIfCancellationRequested();
                                var kind = ActionKind(act);
                                if (kind == "wait")
                                {
                                    var ms = Math.Clamp(ActionMs(act), 0, 800);
                                    if (ms > 0) await Task.Delay(ms, ct);
                                    logs.Add($"wait:{ms}ms");
                                    continue;
                                }
                                var one = new JsonArray();
                                one.Add(act.DeepClone());
                                var raw = await host.EvalAsync("window.__novaAidProbe.runActions(" + one.ToJsonString() + ")");
                                var (alogs, achanged) = ParseActionResult(raw);
                                logs.AddRange(alogs);
                                changed |= achanged;
                            }
                            if (logs.Count > 0)
                                res.Actions.Add($"{w}x{h}/{theme}: " + string.Join(", ", logs));
                            res.ComboChanged[$"{w}x{h}/{theme}"] = changed;
                        }
                        else
                        {
                            var actRaw = await host.EvalAsync("window.__novaAidProbe.interact()");
                            var acts = TryParseStringList(actRaw);
                            if (acts.Count > 0)
                                res.Actions.Add($"{w}x{h}/{theme}: " + string.Join(", ", acts));
                        }
                        await Task.Delay(300, ct);
                        await CaptureAsync(host, res, root, w, h, theme, "interact", ct);

                        var resetRaw = await host.EvalAsync("window.__novaAidProbe.reset()");
                        var resetFound = false;
                        try
                        {
                            if (JsonNode.Parse(resetRaw) is JsonObject ro &&
                                ro["found"] is JsonValue fv && fv.TryGetValue<bool>(out var found)) resetFound = found;
                        }
                        catch { /* 解析失败按未找到重置按钮处理 */ }
                        if (resetFound)
                        {
                            await Task.Delay(300, ct);
                        }
                        else
                        {
                            // 没有重置按钮：重新载入页面当作重置（同时会在聚合里提示缺重置）
                            await host.NavigateAsync(probePath, ct);
                            if (!await host.WaitForFlagAsync(readyExpr, 8000, ct))
                                return (Result: (AidMatrixResult?)null, Error: "教具页面重载后脚本未就绪");
                            await ApplyEnvAsync(host, theme, proj);
                            await Task.Delay(140, ct);
                        }
                        await CaptureAsync(host, res, root, w, h, theme, "reset", ct);
                    }
                }
                Aggregate(res);
                foreach (var shot in res.Shots) shot.Metrics.Remove("canvasCells");
                return (Result: (AidMatrixResult?)res, Error: "");
            }, ct);
            if (result is not null) WriteManifest(root, htmlPath, result);
            return (result, error);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (null, "教具矩阵渲染失败：" + ex.GetBaseException().Message);
        }
    }

    private static async Task ApplyEnvAsync(OffscreenWebHost host, string theme, bool proj)
    {
        await host.EvalAsync($"window.__novaAidProbe.applyTheme({JsonSerializer.Serialize(theme)})");
        if (proj) await host.EvalAsync("window.__novaAidProbe.setProj(true)");
    }

    private static async Task CaptureAsync(
        OffscreenWebHost host, AidMatrixResult res, string root,
        int w, int h, string theme, string state, CancellationToken ct)
    {
        var metrics = new JsonObject();
        try
        {
            var mraw = await host.EvalAsync("window.__novaAidProbe.measure()");
            if (JsonNode.Parse(mraw) is JsonObject mo) metrics = mo;
        }
        catch { /* 量测失败保留空对象 */ }
        var path = Path.Combine(root, $"{w}x{h}-{theme}-{state}.png");
        try
        {
            var png = await host.CapturePngAsync();
            await File.WriteAllBytesAsync(path, png, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            path = "";
            metrics["captureError"] = ex.GetBaseException().Message;
        }
        res.Shots.Add(new AidMatrixShot
        {
            Size = [w, h],
            Theme = theme,
            State = state,
            ImagePath = path,
            Metrics = metrics,
        });
    }

    private static void Aggregate(AidMatrixResult res)
    {
        var aggX = 0;
        var aggY = 0;
        var minFont = double.MaxValue;
        var clipped = new List<string>();
        var overlap = new List<string>();
        var outOfView = new List<string>();
        var hitSmall = new List<string>();
        var errors = new List<string>();
        var shotsWithIssues = 0;

        var interactionIssues = new List<string>();
        var resetIssues = new List<string>();
        var themeIssues = new List<string>();
        var actionErrors = new List<string>();
        foreach (var a in res.Actions)
            if (a.Contains("失败：", StringComparison.Ordinal) && actionErrors.Count < 12) actionErrors.Add(a);
        var hasActions = res.Actions.Any(a => !a.Contains("失败：", StringComparison.Ordinal));

        AidMatrixShot? Find(int w, int h, string theme, string state) =>
            res.Shots.FirstOrDefault(s => s.Size[0] == w && s.Size[1] == h &&
                                          string.Equals(s.Theme, theme, StringComparison.OrdinalIgnoreCase) &&
                                          string.Equals(s.State, state, StringComparison.OrdinalIgnoreCase));

        foreach (var shot in res.Shots)
        {
            var m = shot.Metrics;
            var ox = ToInt(m["overflowX"]);
            var oy = ToInt(m["overflowY"]);
            aggX = Math.Max(aggX, ox);
            aggY = Math.Max(aggY, oy);
            var prefix = $"{shot.Size[0]}×{shot.Size[1]}/{shot.Theme}/{shot.State}";

            var pageClip = Collect(m["clipped"], x =>
                $"{Str(x["el"])}（横 {ToInt(x["overflowX"])} / 纵 {ToInt(x["overflowY"])}px）");
            var pageOverlap = Collect(m["overlap"], x =>
                $"{Str(x["a"])} ∩ {Str(x["b"])}（{Math.Round(ToDouble(x["ratio"]) * 100)}%）");
            var pageOut = Collect(m["outOfView"], x => $"{Str(x["el"])}（超出 {ToInt(x["px"])}px）");
            var pageSmall = Collect(m["hitTargetsSmall"], x => $"{Str(x["el"])}（{ToInt(x["w"])}×{ToInt(x["h"])}px）");
            var pageErr = StringList(m["errors"]);

            foreach (var s in pageClip) clipped.Add(prefix + "：" + s);
            foreach (var s in pageOverlap) overlap.Add(prefix + "：" + s);
            foreach (var s in pageOut) outOfView.Add(prefix + "：" + s);
            foreach (var s in pageSmall) hitSmall.Add(prefix + "：" + s);
            foreach (var e in pageErr)
                if (!errors.Contains(e)) errors.Add(e);

            var font = ToDouble(m["fontMinPx"]);
            if (font > 0) minFont = Math.Min(minFont, font);
            if (ox > 2 || oy > 2 || pageClip.Count > 0 || pageOverlap.Count > 0 ||
                pageOut.Count > 0 || pageSmall.Count > 0 || pageErr.Count > 0)
                shotsWithIssues++;
        }

        // 交互 / 重置：对比 initial ↔ interact ↔ reset 的状态指纹（文本 / 表单值 + 画布分格颜色）
        var combos = res.Shots.Select(s => (s.Size[0], s.Size[1], s.Theme)).Distinct().ToList();
        foreach (var (w, h, theme) in combos)
        {
            var init = Find(w, h, theme, "initial");
            var inter = Find(w, h, theme, "interact");
            var reset = Find(w, h, theme, "reset");
            if (init is null || inter is null) continue;
            var comboKey = $"{w}x{h}/{theme}";
            var changed = (res.ComboChanged.TryGetValue(comboKey, out var actChanged) && actChanged) ||
                          DomSigChanged(init, inter) || CanvasDiff(init, inter) >= 3;
            if (hasActions && !changed && interactionIssues.Count < 8)
                interactionIssues.Add($"{w}×{h}/{theme}：交互后状态没有变化（点击 / 拖拽可能无效，或改用 actions 指定真实操作）");
            if (changed && reset is not null)
            {
                var resetChanged = DomSigChanged(init, reset) || CanvasDiff(init, reset) >= 3;
                if (resetChanged && resetIssues.Count < 8)
                    resetIssues.Add($"{w}×{h}/{theme}：点「重置」后没有回到初始状态（检查重置按钮 / 重置逻辑）");
            }
        }

        // 暗色主题：同一尺寸 / 状态下亮暗两套的计算背景色与文字色完全相同 → 说明没有真正适配暗色
        var themeChecked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (w, h, _) in combos)
        {
            if (!themeChecked.Add($"{w}x{h}")) continue;
            foreach (var state in new[] { "initial", "interact" })
            {
                var l = Find(w, h, "light", state);
                var d = Find(w, h, "dark", state);
                if (l is null || d is null) continue;
                var lbg = Str(l.Metrics["themeBg"]);
                var dbg = Str(d.Metrics["themeBg"]);
                var lfg = Str(l.Metrics["themeFg"]);
                var dfg = Str(d.Metrics["themeFg"]);
                if (lbg.Length == 0 || dbg.Length == 0) continue;
                if (string.Equals(lbg, dbg, StringComparison.Ordinal) &&
                    string.Equals(lfg, dfg, StringComparison.Ordinal))
                {
                    if (themeIssues.Count < 6)
                        themeIssues.Add($"{w}×{h}/{state}：暗色主题下背景 / 文字颜色与亮色相同（bg={lbg}），可能未适配暗色主题");
                    break;
                }
            }
        }

        res.Metrics["overflowX"] = aggX;
        res.Metrics["overflowY"] = aggY;
        res.Metrics["clipped"] = ToJsonArray(clipped);
        res.Metrics["overlap"] = ToJsonArray(overlap);
        res.Metrics["outOfView"] = ToJsonArray(outOfView);
        res.Metrics["hitTargetsSmall"] = ToJsonArray(hitSmall);
        res.Metrics["consoleErrors"] = ToJsonArray(errors);
        res.Metrics["fontMinPx"] = minFont == double.MaxValue ? 0 : Math.Round(minFont, 1);
        res.Metrics["shotsWithIssues"] = shotsWithIssues;
        res.Metrics["shots"] = res.Shots.Count;
        res.Metrics["interactionIssues"] = ToJsonArray(interactionIssues);
        res.Metrics["resetIssues"] = ToJsonArray(resetIssues);
        res.Metrics["themeIssues"] = ToJsonArray(themeIssues);
        res.Metrics["actionErrors"] = ToJsonArray(actionErrors);
    }

    private static void WriteManifest(string root, string htmlPath, AidMatrixResult res)
    {
        try
        {
            var shots = new JsonArray();
            foreach (var shot in res.Shots)
                shots.Add(new JsonObject
                {
                    ["path"] = shot.ImagePath,
                    ["size"] = new JsonArray(shot.Size[0], shot.Size[1]),
                    ["theme"] = shot.Theme,
                    ["state"] = shot.State,
                });
            var obj = new JsonObject
            {
                ["htmlPath"] = htmlPath,
                ["generatedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["shots"] = shots,
            };
            File.WriteAllText(Path.Combine(root, "matrix.json"), obj.ToJsonString(), new UTF8Encoding(false));
        }
        catch { /* 清单写不进去不影响矩阵结果 */ }
    }

    /// <summary>读取某份教具 HTML 最近一次 render_matrix 的截图清单（html 内容变了会失配返回 null）。</summary>
    public static JsonObject? LoadLastMatrix(string htmlPath)
    {
        try
        {
            var src = File.ReadAllText(htmlPath);
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(src)))[..12].ToLowerInvariant();
            var p = Path.Combine(App.DataRoot, "agent", "aid-matrix", key, "matrix.json");
            if (!File.Exists(p)) return null;
            return JsonNode.Parse(File.ReadAllText(p)) as JsonObject;
        }
        catch { return null; }
    }

    private static string InjectProbe(string html)
    {
        var idx = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        const string tag = "<script>\n" + ProbeScript + "\n</script>\n";
        return idx >= 0 ? html[..idx] + tag + html[idx..] : html + tag;
    }

    private static List<string> TryParseStringList(string raw)
    {
        try { return JsonSerializer.Deserialize<List<string>>(raw) ?? []; }
        catch { return []; }
    }

    private static string ActionKind(JsonObject act)
    {
        if (act["action"] is JsonValue av && av.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
            return s.Trim().ToLowerInvariant();
        if (act["type"] is JsonValue tv && tv.TryGetValue<string>(out var s2) && !string.IsNullOrWhiteSpace(s2))
            return s2.Trim().ToLowerInvariant();
        return "";
    }

    private static int ActionMs(JsonObject act)
    {
        try
        {
            if (act["ms"] is JsonValue mv)
            {
                if (mv.TryGetValue<int>(out var i)) return i;
                if (mv.TryGetValue<double>(out var d)) return (int)Math.Round(d);
            }
        }
        catch { /* 非法毫秒按默认值 */ }
        return 100;
    }

    /// <summary>兼容新格式 { logs:[], changed:bool } 与旧格式 [..]。</summary>
    private static (List<string> Logs, bool Changed) ParseActionResult(string raw)
    {
        var logs = new List<string>();
        var changed = false;
        try
        {
            var node = JsonNode.Parse(raw);
            if (node is JsonObject o)
            {
                if (o["logs"] is JsonArray arr)
                    foreach (var n in arr)
                        if (n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s)) logs.Add(s);
                if (o["changed"] is JsonValue cv && cv.TryGetValue<bool>(out var b)) changed = b;
                return (logs, changed);
            }
            if (node is JsonArray ja)
            {
                foreach (var n in ja)
                    if (n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s)) logs.Add(s);
            }
        }
        catch { /* 解析失败按无日志处理 */ }
        return (logs, changed);
    }

    private static bool DomSigChanged(AidMatrixShot a, AidMatrixShot b)
    {
        var x = Str(a.Metrics["domSig"]);
        var y = Str(b.Metrics["domSig"]);
        return x.Length > 0 && y.Length > 0 && !string.Equals(x, y, StringComparison.Ordinal);
    }

    /// <summary>画布分格颜色（4 位量化）差异格数：容差过滤抗锯齿 / 亚像素抖动，只认真实绘制变化。</summary>
    private static int CanvasDiff(AidMatrixShot a, AidMatrixShot b)
    {
        var ca = a.Metrics["canvasCells"] as JsonArray;
        var cb = b.Metrics["canvasCells"] as JsonArray;
        if (ca is null || cb is null || ca.Count == 0 || ca.Count != cb.Count)
        {
            var x = Str(a.Metrics["canvasSig"]);
            var y = Str(b.Metrics["canvasSig"]);
            return x.Length > 0 && y.Length > 0 && !string.Equals(x, y, StringComparison.Ordinal) ? 99 : 0;
        }
        var diff = 0;
        for (var i = 0; i < ca.Count; i++)
        {
            var va = ToInt(ca[i]);
            var vb = ToInt(cb[i]);
            var d = Math.Abs((va >> 8) - (vb >> 8)) +
                    Math.Abs(((va >> 4) & 15) - ((vb >> 4) & 15)) +
                    Math.Abs((va & 15) - (vb & 15));
            if (d >= 6) diff++;
        }
        return diff;
    }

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

    private static List<string> StringList(JsonNode? arr)
    {
        var list = new List<string>();
        if (arr is not JsonArray a) return list;
        foreach (var item in a)
        {
            var s = Str(item);
            if (s.Length > 0) list.Add(s);
        }
        return list;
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

    // 注入到教具页面的探测脚本：主题切换、模拟交互、重置、DOM 量测。
    private const string ProbeScript = """
(function(){
  var THEMES = {
    light: {
      "--paper":"#ffffff","--bg":"#ffffff","--card":"#f7f8fa","--card2":"#eef1f5","--line":"#d9dee6",
      "--ink":"#1d2430","--ink2":"#4a5568","--muted":"#7a8699","--hot":"#c0392b","--accent":"#1f4e79",
      "--accent-soft":"rgba(31,78,121,.10)","--ok":"#1e8449","--ok-bg":"#eaf7ef","--ok-line":"#a7dcc0",
      "--warm-bg":"#fff7e6","--warm-line":"#f0d59a","--warm-ink":"#7a5a12","--box-bg":"#f3f7fb",
      "--box-line":"#c9d8e8","--kw":"#1f4e79"
    },
    dark: {
      "--paper":"#10161a","--bg":"#10161a","--card":"#18222a","--card2":"#1f2c36","--line":"#2f3d48",
      "--ink":"#e6efea","--ink2":"#b8c8c0","--muted":"#7f948b","--hot":"#ff7a6b","--accent":"#ffd279",
      "--accent-soft":"rgba(255,210,121,.12)","--ok":"#7ee0a2","--ok-bg":"rgba(126,224,162,.12)",
      "--ok-line":"rgba(126,224,162,.4)","--warm-bg":"rgba(255,210,121,.12)","--warm-line":"rgba(255,210,121,.4)",
      "--warm-ink":"#ffd279","--box-bg":"rgba(108,184,255,.08)","--box-line":"rgba(108,184,255,.35)","--kw":"#ffd279"
    }
  };
  function applyTheme(theme){
    var t = theme === "dark" ? "dark" : "light";
    var r = document.documentElement;
    if (!r) return t;
    r.setAttribute("data-theme", t);
    r.setAttribute("data-nova-theme", t);
    r.style.colorScheme = t;
    var msg = { kind: "nova-theme", theme: t, dark: t === "dark", vars: THEMES[t] };
    try { window.dispatchEvent(new CustomEvent("nova-theme", { detail: msg })); } catch(e){}
    try { window.dispatchEvent(new MessageEvent("message", { data: msg })); } catch(e){}
    return t;
  }
  function setProj(on){
    try { if (document.body) document.body.classList.toggle("proj", !!on); } catch(e){}
  }
  function isVisible(el){
    if (!el || !el.getBoundingClientRect) return false;
    var cs = getComputedStyle(el);
    if (cs.display === "none" || cs.visibility === "hidden" || Number(cs.opacity) === 0) return false;
    var r = el.getBoundingClientRect();
    return r.width > 0.5 && r.height > 0.5;
  }
  function label(el){
    if (!el) return "";
    var tag = String(el.tagName || "").toLowerCase();
    var id = el.id ? "#" + el.id : "";
    var cls = "";
    if (el.className && typeof el.className === "string")
      cls = el.className.split(/\s+/).filter(Boolean).slice(0, 3).join(".");
    var txt = String(el.textContent || "").replace(/\s+/g, " ").trim().slice(0, 20);
    return tag + id + (cls ? "." + cls : "") + (txt ? "「" + txt + "」" : "");
  }
  function isClickable(el){
    if (!el || el.nodeType !== 1) return false;
    var tag = String(el.tagName || "").toLowerCase();
    if (tag === "button") return true;
    if (tag === "a" && el.hasAttribute("href")) return true;
    if (tag === "input" && /^(button|submit|checkbox|radio)$/i.test(el.type || "")) return true;
    if (el.getAttribute && el.getAttribute("role") === "button") return true;
    if (el.hasAttribute && (el.hasAttribute("onclick") || el.hasAttribute("tabindex"))) return true;
    return false;
  }
  function clickables(){
    var list = [];
    var all = document.querySelectorAll("button, a[href], input, [role=button], [onclick], [tabindex]");
    Array.prototype.forEach.call(all, function(el){
      if (isVisible(el) && !el.disabled) list.push(el);
    });
    return list;
  }
  function resetMatch(el){
    var s = [el.id || "", typeof el.className === "string" ? el.className : "", el.textContent || "",
      el.getAttribute("aria-label") || "", el.getAttribute("title") || "", el.getAttribute("data-action") || ""].join(" ");
    return /重置|重来|重新开始|清空|\breset\b|\brestart\b/i.test(s);
  }
  function reset(){
    var all = document.querySelectorAll("button, a, input[type=button], [role=button], [onclick], .btn, .chip, .tab");
    for (var k = 0; k < all.length; k++){
      var el = all[k];
      if (!isVisible(el)) continue;
      if (resetMatch(el)){
        try { el.click(); } catch(e){}
        return { found: true, el: label(el) };
      }
    }
    return { found: false };
  }
  function fire(el, type, x, y, extra){
    try {
      var init = { bubbles: true, cancelable: true, clientX: x, clientY: y,
        pointerId: 1, pointerType: "mouse", isPrimary: true, buttons: 1 };
      if (extra) for (var k in extra) init[k] = extra[k];
      var ev;
      if (type.indexOf("pointer") === 0){
        try { ev = new PointerEvent(type, init); }
        catch(e){ ev = new MouseEvent(type.replace("pointer", "mouse"), init); }
      } else if (type.indexOf("mouse") === 0){
        ev = new MouseEvent(type, init);
      } else {
        ev = new Event(type, { bubbles: true });
      }
      el.dispatchEvent(ev);
    } catch(e){}
  }
  function interact(){
    var actions = [];
    // 1) 点一下第一个非重置按钮
    var btns = clickables().filter(function(el){ return !resetMatch(el); });
    for (var k = 0; k < btns.length; k++){
      var b = btns[k];
      var r = b.getBoundingClientRect();
      if (r.width < 1 || r.height < 1) continue;
      var cx = r.left + r.width / 2, cy = r.top + r.height / 2;
      fire(b, "pointerdown", cx, cy);
      fire(b, "pointerup", cx, cy, { buttons: 0 });
      try { b.click(); } catch(e){}
      actions.push("click:" + label(b));
      break;
    }
    // 2) 滑块 / 数值输入：改到 70% 并派发 input/change
    Array.prototype.forEach.call(document.querySelectorAll('input[type="range"]'), function(inp){
      if (actions.length >= 4) return;
      try {
        var min = Number(inp.min || 0), max = Number(inp.max || 100);
        inp.value = String(min + (max - min) * 0.7);
        inp.dispatchEvent(new Event("input", { bubbles: true }));
        inp.dispatchEvent(new Event("change", { bubbles: true }));
        actions.push("range:" + label(inp));
      } catch(e){}
    });
    // 3) 画布 / 拖拽区：模拟一次 pointer 拖拽
    var drags = document.querySelectorAll("canvas, [data-drag], [data-draggable], .draggable, [touch-action=none]");
    if (!drags.length && document.body) drags = [document.body];
    for (var d = 0; d < drags.length && actions.length < 5; d++){
      var c = drags[d];
      if (!isVisible(c)) continue;
      var cr = c.getBoundingClientRect();
      if (cr.width < 20 || cr.height < 20) continue;
      var x0 = cr.left + cr.width * 0.35, y0 = cr.top + cr.height * 0.5;
      var x1 = cr.left + cr.width * 0.65, y1 = cr.top + cr.height * 0.5;
      fire(c, "pointerdown", x0, y0);
      for (var s = 1; s <= 6; s++)
        fire(c, "pointermove", x0 + (x1 - x0) * s / 6, y0 + (y1 - y0) * s / 6);
      fire(c, "pointerup", x1, y1, { buttons: 0 });
      fire(c, "pointercancel", x1, y1, { buttons: 0 });
      actions.push("drag:" + label(c));
      break;
    }
    return actions;
  }
  function queryEl(sel, text){
    if (sel){
      try { var hit = document.querySelector(sel); if (hit) return hit; } catch(e){}
      return null;
    }
    if (text){
      var all = document.querySelectorAll("button, a, [role=button], .btn, .chip, .tab, input[type=button], input[type=submit]");
      for (var i = 0; i < all.length; i++){
        var el = all[i];
        if (isVisible(el) && String(el.textContent || el.value || "").indexOf(text) >= 0) return el;
      }
    }
    return null;
  }
  function numOr(v, fb){ var n = Number(v); return isFinite(n) ? n : fb; }
  function cellsDiff(a, b){
    if (!a || !b || a.length !== b.length) return 99;
    var diff = 0;
    for (var i = 0; i < a.length; i++){
      var x = a[i], y = b[i];
      var d = Math.abs((x >> 8) - (y >> 8)) +
              Math.abs(((x >> 4) & 15) - ((y >> 4) & 15)) +
              Math.abs((x & 15) - (y & 15));
      if (d >= 6) diff++;
    }
    return diff;
  }
  function runActions(actions){
    var log = [];
    var everChanged = false;
    if (!Array.isArray(actions)) return { logs: log, changed: false };
    var prevDom = domSnapshot(), prevCells = canvasCells().cells;
    function afterAction(){
      try {
        var d = domSnapshot(), q = canvasCells().cells;
        if (d !== prevDom || cellsDiff(prevCells, q) >= 3) everChanged = true;
        prevDom = d; prevCells = q;
      } catch(e){}
    }
    for (var i = 0; i < actions.length && i < 20; i++){
      var a = actions[i] || {};
      var type = String(a.action || a.type || "").toLowerCase();
      var sel = a.selector ? String(a.selector) : "";
      var txt = a.text ? String(a.text) : "";
      try {
        if (type === "click"){
          var el = queryEl(sel, txt);
          if (!el){ log.push("失败：找不到 click 目标 " + (sel || txt)); continue; }
          var r = el.getBoundingClientRect();
          if (r.width < 1 || r.height < 1){ log.push("失败：click 目标不可见 " + (sel || txt)); continue; }
          var cx = r.left + r.width / 2, cy = r.top + r.height / 2;
          fire(el, "pointerdown", cx, cy);
          fire(el, "pointerup", cx, cy, { buttons: 0 });
          try { el.click(); } catch(e){}
          log.push("click:" + label(el));
        } else if (type === "set" || type === "fill"){
          var el = queryEl(sel, "");
          if (!el){ log.push("失败：找不到 set 目标 " + sel); continue; }
          if (el.type === "checkbox" || el.type === "radio"){
            el.checked = a.value === true || a.value === "true" || a.value === 1 || a.value === "1" || a.value === "checked";
          } else {
            el.value = String(a.value == null ? "" : a.value);
          }
          el.dispatchEvent(new Event("input", { bubbles: true }));
          el.dispatchEvent(new Event("change", { bubbles: true }));
          log.push("set:" + label(el) + "=" + String(a.value));
        } else if (type === "drag" || type === "pointer"){
          var el = queryEl(sel, "");
          if (!el){ log.push("失败：找不到 drag 目标 " + sel); continue; }
          if (!isVisible(el)){ log.push("失败：drag 目标不可见 " + sel); continue; }
          var fr = Array.isArray(a.from) ? a.from : [0.35, 0.5];
          var to = Array.isArray(a.to) ? a.to : [0.65, 0.5];
          var er = el.getBoundingClientRect();
          var p0x = er.left + er.width * numOr(fr[0], 0.35), p0y = er.top + er.height * numOr(fr[1], 0.5);
          var p1x = er.left + er.width * numOr(to[0], 0.65), p1y = er.top + er.height * numOr(to[1], 0.5);
          fire(el, "pointerdown", p0x, p0y);
          for (var s = 1; s <= 8; s++)
            fire(el, "pointermove", p0x + (p1x - p0x) * s / 8, p0y + (p1y - p0y) * s / 8);
          fire(el, "pointerup", p1x, p1y, { buttons: 0 });
          fire(el, "pointercancel", p1x, p1y, { buttons: 0 });
          log.push("drag:" + label(el));
        } else if (type === "key"){
          var k = String(a.key || "");
          try {
            document.dispatchEvent(new KeyboardEvent("keydown", { key: k, bubbles: true }));
            document.dispatchEvent(new KeyboardEvent("keyup", { key: k, bubbles: true }));
          } catch(e){}
          log.push("key:" + k);
        } else if (type === "eval" || type === "script"){
          try {
            var ev = eval(String(a.js || a.script || ""));
            log.push("eval:" + String(ev === undefined ? "ok" : ev).slice(0, 80));
          } catch(e){ log.push("失败：eval 报错 " + (e && e.message || e)); }
        } else if (type === "wait"){
          // 等待由外层 C# 用 Task.Delay 执行（JS 忙等会冻结页面渲染与定时器）
          var ms = Math.max(0, Math.min(800, Number(a.ms) || 100));
          log.push("wait:" + ms + "ms");
        } else {
          log.push("失败：未知动作 " + type);
        }
      } catch(e){
        log.push("失败：" + type + " 执行异常 " + (e && e.message || e));
      }
      afterAction();
    }
    return { logs: log, changed: everChanged };
  }
  function fnv(s){
    var h = 2166136261;
    s = String(s || "");
    for (var i = 0; i < s.length; i++){ h ^= s.charCodeAt(i); h = Math.imul(h, 16777619); }
    return (h >>> 0).toString(16);
  }
  function domSnapshot(){
    var parts = [];
    try { parts.push(String(document.body ? document.body.innerText : "").replace(/\s+/g, " ").trim()); } catch(e){}
    try {
      var fields = document.querySelectorAll("input,select,textarea");
      for (var i = 0; i < fields.length; i++){
        var f = fields[i];
        var v = (f.type === "checkbox" || f.type === "radio") ? (f.checked ? "1" : "0") : String(f.value);
        parts.push((f.id || f.name || f.type || "f") + "=" + v);
      }
    } catch(e){}
    try { parts.push("els:" + document.querySelectorAll("*").length); } catch(e){}
    return fnv(parts.join("\u0001"));
  }
  // 画布分格颜色（4 位量化，每通道 0~15）：供 runActions 的「是否真的改变」判定与 measure 输出使用
  function canvasCells(){
    var parts = [], cells = [];
    try {
      var list = document.querySelectorAll("canvas");
      for (var i = 0; i < list.length; i++){
        var c = list[i], w = c.width, h = c.height;
        if (!w || !h) continue;
        var sig = "";
        try {
          var cctx = c.getContext("2d");
          if (cctx){
            for (var gy = 0; gy < 8; gy++) for (var gx = 0; gx < 8; gx++){
              var sx = Math.floor((gx + 0.5) * w / 8), sy = Math.floor((gy + 0.5) * h / 8);
              var d = cctx.getImageData(sx, sy, 1, 1).data;
              cells.push(((d[0] >> 4) << 8) | ((d[1] >> 4) << 4) | (d[2] >> 4));
              sig += d[0].toString(16) + d[1].toString(16) + d[2].toString(16) + d[3].toString(16);
            }
          }
        } catch(e){ sig = w + "x" + h; }
        parts.push(i + ":" + fnv(sig));
      }
    } catch(e){}
    return { sig: fnv(parts.join("|")), cells: cells };
  }
  function effectiveBg(){
    function pick(el){
      if (!el) return "";
      try {
        var bg = getComputedStyle(el).backgroundColor || "";
        if (bg && bg !== "transparent" && bg !== "rgba(0, 0, 0, 0)") return bg;
      } catch(e){}
      return "";
    }
    var b = pick(document.body) || pick(document.documentElement);
    if (b) return b;
    try {
      var kids = document.body ? document.body.querySelectorAll("*") : [];
      for (var i = 0; i < kids.length && i < 60; i++){
        var c = pick(kids[i]);
        if (c) return c;
      }
    } catch(e){}
    return "rgb(255, 255, 255)";
  }
  function measure(){
    var out = {
      ok: true, overflowX: 0, overflowY: 0, clipped: [], overlap: [], outOfView: [],
      hitTargetsSmall: [], fontMinPx: 0, interactive: 0, errors: [],
      domSig: "", canvasSig: "", canvasCells: [], themeBg: "", themeFg: ""
    };
    var root = document.documentElement, body = document.body;
    if (!root) return out;
    var vw = window.innerWidth, vh = window.innerHeight;
    out.overflowX = Math.max(0, Math.round(Math.max(root.scrollWidth, body ? body.scrollWidth : 0) - vw));
    out.overflowY = Math.max(0, Math.round(Math.max(root.scrollHeight, body ? body.scrollHeight : 0) - vh));

    var cands = [];
    function push(el){
      if (!el || el.nodeType !== 1) return;
      if (cands.indexOf(el) >= 0) return;
      if (!isVisible(el)) return;
      cands.push(el);
    }
    var controls = clickables();
    controls.forEach(push);
    Array.prototype.forEach.call(document.querySelectorAll("input, select, textarea, canvas"), push);
    Array.prototype.forEach.call(document.querySelectorAll("h1,h2,h3,h4,p,li,label,span,div,td,th,figcaption"), function(el){
      if (cands.length > 180) return;
      if (el.children.length > 3) return;
      var hasText = false;
      for (var n = el.firstChild; n; n = n.nextSibling)
        if (n.nodeType === 3 && String(n.nodeValue || "").trim().length > 0){ hasText = true; break; }
      if (hasText) push(el);
    });
    if (body) push(body);

    // 1) 越出视口
    cands.forEach(function(el){
      if (out.outOfView.length >= 12 || el === body) return;
      var r = el.getBoundingClientRect();
      var over = Math.max(Math.round(-r.left), Math.round(r.right - vw),
        Math.round(-r.top), Math.round(r.bottom - vh));
      if (over > 2) out.outOfView.push({ el: label(el), px: over });
    });
    // 2) 裁切
    Array.prototype.forEach.call(document.querySelectorAll("*"), function(el){
      if (out.clipped.length >= 10) return;
      if (!isVisible(el)) return;
      var txt = String(el.textContent || "").trim();
      if (txt.length < 2) return;
      var cs = getComputedStyle(el);
      var hideX = cs.overflowX === "hidden" || cs.overflowX === "clip";
      var hideY = cs.overflowY === "hidden" || cs.overflowY === "clip";
      if (!hideX && !hideY) return;
      var dw = hideX ? el.scrollWidth - el.clientWidth : 0;
      var dh = hideY ? el.scrollHeight - el.clientHeight : 0;
      if (dw <= 3 && dh <= 3) return;
      out.clipped.push({ el: label(el), overflowX: Math.max(0, Math.round(dw)), overflowY: Math.max(0, Math.round(dh)) });
    });
    // 3) 控件互相重叠
    var rects = controls.map(function(el){ return { el: el, r: el.getBoundingClientRect() }; });
    for (var a = 0; a < rects.length && out.overlap.length < 8; a++){
      for (var b = a + 1; b < rects.length && out.overlap.length < 8; b++){
        var A = rects[a], B = rects[b];
        if (A.el.contains(B.el) || B.el.contains(A.el)) continue;
        var ix = Math.min(A.r.right, B.r.right) - Math.max(A.r.left, B.r.left);
        var iy = Math.min(A.r.bottom, B.r.bottom) - Math.max(A.r.top, B.r.top);
        if (ix <= 2 || iy <= 2) continue;
        var inter = ix * iy;
        var small = Math.min(A.r.width * A.r.height, B.r.width * B.r.height);
        if (small <= 0) continue;
        if (inter / small >= 0.3)
          out.overlap.push({ a: label(A.el), b: label(B.el), ratio: Math.round(inter / small * 100) / 100 });
      }
    }
    // 4) 命中区过小（< 44px）
    controls.forEach(function(el){
      if (out.hitTargetsSmall.length >= 12) return;
      var r = el.getBoundingClientRect();
      if (r.width < 44 || r.height < 44)
        out.hitTargetsSmall.push({ el: label(el), w: Math.round(r.width), h: Math.round(r.height) });
    });
    // 5) 最小字号（可见的正文直接文字节点）
    var minFs = Infinity, minWho = "";
    cands.forEach(function(el){
      var hasText = false;
      for (var n = el.firstChild; n; n = n.nextSibling)
        if (n.nodeType === 3 && String(n.nodeValue || "").trim().length > 0){ hasText = true; break; }
      if (!hasText) return;
      var fs = parseFloat(getComputedStyle(el).fontSize) || 0;
      if (fs > 0 && fs < minFs){ minFs = fs; minWho = label(el); }
    });
    out.fontMinPx = isFinite(minFs) ? Math.round(minFs * 10) / 10 : 0;
    if (minWho) out.fontMinEl = minWho;
    out.interactive = controls.length;
    try { out.errors = (window.__novaErrors || []).slice(-5); } catch(e){}
    try { out.domSig = domSnapshot(); } catch(e){}
    try { var cs = canvasCells(); out.canvasSig = cs.sig; out.canvasCells = cs.cells; } catch(e){}
    try { out.themeBg = effectiveBg(); } catch(e){}
    try { out.themeFg = getComputedStyle(document.body || document.documentElement).color || ""; } catch(e){}
    return out;
  }
  window.__novaAidProbe = {
    ready: true,
    applyTheme: applyTheme,
    setProj: setProj,
    interact: interact,
    runActions: runActions,
    reset: reset,
    measure: measure
  };
})();
""";
}
