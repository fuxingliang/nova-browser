using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser;

/// <summary>
/// 一个渲染器插件（`renderers/*.js`）：只负责把结构化数据渲染成 HTML 片段。
/// 外壳（data-edx / .rv / data-bstep / zoom / 字体）、步进、显隐、编辑器、校验全部在 Nova 侧，
/// 插件不碰 DOM、不碰主题变量以外的样式。
/// </summary>
public sealed class RendererPluginInfo
{
    public required string Type { get; init; }
    public required string Name { get; init; }
    public required string File { get; init; }
    public string Version { get; init; } = "1.0.0";
    public string Status { get; init; } = "experimental";
    /// <summary>插件源码（构建时内联进课件 HTML）。</summary>
    public string Js { get; init; } = "";
    /// <summary>编辑器元数据（`&lt;type&gt;.editor.json`，可空 = 只能改 JSON）。</summary>
    public string EditorJson { get; init; } = "";
}

/// <summary>
/// 渲染器插件注册表：构建时把 `renderers/_manifest.json` 与各插件源码嵌进程序集，
/// 生成课件时内联 <c>&lt;script&gt;</c>。**新增插件只放文件 + 登记 manifest，C# 不用改。**
/// <para>
/// 三条硬约束（规范 §8.3）：render 同步返回字符串、内部必须 try/catch 降级、node --check 通过。
/// Nova 侧另加：颜色只用主题变量、逐拍元素写 data-pbeat（一次渲染，不按拍重渲染）、禁止网络 API。
/// </para>
/// </summary>
public static class RendererPlugins
{
    public const string Protocol = "renderers/v2";
    private const string Prefix = "Nova.Browser.renderers.";

    private static readonly Lazy<(IReadOnlyList<RendererPluginInfo> List, IReadOnlyDictionary<string, string> Aliases)>
        LazyAll = new(Load);

    public static IReadOnlyList<RendererPluginInfo> All => LazyAll.Value.List;

    /// <summary>旧字段名 → 新 type（`segment` → `journey`）：旧 YAML / 旧课件继续能打开。</summary>
    public static IReadOnlyDictionary<string, string> Aliases => LazyAll.Value.Aliases;

    public static bool Any => All.Count > 0;

    public static RendererPluginInfo? Find(string type)
        => All.FirstOrDefault(p => string.Equals(p.Type, type, StringComparison.Ordinal));

    /// <summary>把旧字段名映射到当前 type；不是别名就原样返回。</summary>
    public static string Canonical(string key)
        => Aliases.TryGetValue(key, out var to) ? to : key;

    /// <summary>所有插件的源码（按 manifest 顺序），构建时内联成一个 &lt;script&gt;。</summary>
    public static string JsBundle => string.Join("\n;\n", All.Select(p => p.Js));

    /// <summary>
    /// 开发模式（`--dev-renderers` 或 `NOVA_DEV_RENDERERS=1`）：不内联源码，改用 &lt;script src&gt;
    /// 引用仓库里的 `renderers/*.js`——改一行刷新即生效，不用重新编译。
    /// 发行版不会走到这里；即使误开，也只会去读本机开发目录。
    /// </summary>
    public static bool DevMode
    {
        get
        {
            if (Environment.GetEnvironmentVariable("NOVA_DEV_RENDERERS") == "1") return true;
            try
            {
                return Environment.GetCommandLineArgs()
                    .Any(a => string.Equals(a, "--dev-renderers", StringComparison.OrdinalIgnoreCase));
            }
            catch { return false; }
        }
    }

    /// <summary>开发模式的 renderers 目录（源码仓库里的那一份）。</summary>
    public static string? DevRenderersDir
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("NOVA_RENDERERS_DIR");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(Path.Combine(env, "_manifest.json"))) return env;
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
            {
                var hit = Path.Combine(dir.FullName, "src", "Nova.Browser", "renderers");
                if (File.Exists(Path.Combine(hit, "_manifest.json"))) return hit;
            }
            var cwd = Path.Combine(Environment.CurrentDirectory, "src", "Nova.Browser", "renderers");
            return File.Exists(Path.Combine(cwd, "_manifest.json")) ? cwd : null;
        }
    }

    /// <summary>CSS 注入：读插件注册时带的 `css` 字符串，统一塞进 &lt;style&gt;（单文件不允许外链）。</summary>
    private const string CssInjectScript =
        "(function(){try{var css='';var R=window.NovaRenderers||{};" +
        "Object.keys(R).forEach(function(k){css+='\\n'+(R[k].css||'');});" +
        "var st=document.createElement('style');st.id='nova-renderer-css';st.textContent=css;" +
        "document.head.appendChild(st);}catch(e){}})();";

    /// <summary>构建期内联：插件源码 + CSS 注入。</summary>
    public static string InitScript =>
        "<script id=\"nova-renderers\">\n" + JsBundle + "\n;" + CssInjectScript + "\n</script>";

    /// <summary>开发期外链：逐个 &lt;script src="file:///…/renderers/xxx.js"&gt; + CSS 注入（热改不编译）。</summary>
    public static string DevInitScript
    {
        get
        {
            var dir = DevRenderersDir;
            if (dir is null) return InitScript;
            var sb = new StringBuilder();
            foreach (var p in All)
            {
                var full = Path.Combine(dir, p.File).Replace('\\', '/');
                sb.Append("<script src=\"file:///").Append(full).Append("\"></script>\n");
            }
            sb.Append("<script>").Append(CssInjectScript).Append("</script>");
            return sb.ToString();
        }
    }

    /// <summary>按运行模式取要插进课件的 &lt;script&gt; 块。</summary>
    public static string ScriptBlock => DevMode ? DevInitScript : InitScript;

    /// <summary>
    /// 插件的占拍数：数据里所有 `beat` 属性的最大值（至少 1）。
    /// 与插件声明的 `beats(data)` 必须一致（回归里有断言）；C# 不执行 JS，所以按数据静态算。
    /// 上限放到 32：原来夹到 12，规格写 beat 13 的元素步号超出 StepCount，永远不显示。
    /// 拍数过多由 Check 报「拆页」，不在这里静默截断。
    /// </summary>
    public static int Beats(JsonElement? data)
    {
        if (data is null) return 1;
        var max = 0;
        WalkBeat(data.Value, ref max, 0);
        return Math.Clamp(max <= 0 ? 1 : max, 1, 32);
    }

    private static void WalkBeat(JsonElement el, ref int max, int depth)
    {
        if (depth > 8) return;
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in el.EnumerateObject())
            {
                if (string.Equals(p.Name, "beat", StringComparison.OrdinalIgnoreCase))
                {
                    if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var n))
                        max = Math.Max(max, n);
                    else if (p.Value.ValueKind == JsonValueKind.String &&
                             int.TryParse(p.Value.GetString(), out var m))
                        max = Math.Max(max, m);
                }
                WalkBeat(p.Value, ref max, depth + 1);
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in el.EnumerateArray()) WalkBeat(it, ref max, depth + 1);
        }
    }

    /// <summary>插件数据里的可读文字（校验 / 揭示匹配 / 版面预算用）。</summary>
    public static string Text(JsonElement? data)
    {
        if (data is null) return "";
        var sb = new StringBuilder();
        CollectText(data.Value, sb, 0);
        return sb.ToString().Trim();
    }

    private static void CollectText(JsonElement el, StringBuilder sb, int depth)
    {
        if (depth > 6 || sb.Length > 600) return;
        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in el.EnumerateObject())
            {
                if (string.Equals(p.Name, "tone", StringComparison.OrdinalIgnoreCase)) continue;
                CollectText(p.Value, sb, depth + 1);
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in el.EnumerateArray()) CollectText(it, sb, depth + 1);
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            var s = (el.GetString() ?? "").Trim();
            if (s.Length > 0) sb.Append(s).Append(' ');
        }
    }

    /// <summary>
    /// 把插件数据合并进序列化好的 D JSON：每页多出 `journey` / `journeyStep` / `journeyScale` / `journeyFont`。
    /// 页级投影是匿名对象（动态键写不进去），所以统一在这里后处理。
    /// </summary>
    public static string MergeIntoLessonJson(string json, WholeLesson lesson)
    {
        if (!Any || !lesson.Cycles.Any(c => c.Slides.Any(s => s.PluginTypes.Any()))) return json;
        JsonNode? node;
        try { node = JsonNode.Parse(json); } catch { return json; }
        if (node is not JsonObject root || root["cycles"] is not JsonArray cycles) return json;

        for (var ci = 0; ci < cycles.Count && ci < lesson.Cycles.Count; ci++)
        {
            if (cycles[ci] is not JsonObject cycleNode || cycleNode["slides"] is not JsonArray slides) continue;
            var cycle = lesson.Cycles[ci];
            for (var si = 0; si < slides.Count && si < cycle.Slides.Count; si++)
            {
                if (slides[si] is not JsonObject slideNode) continue;
                var s = cycle.Slides[si];
                foreach (var p in All)
                {
                    var data = s.PluginData(p.Type);
                    if (data is null) continue;
                    try { slideNode[p.Type] = JsonNode.Parse(data.Value.GetRawText()); }
                    catch { continue; }
                    slideNode[p.Type + "Step"] = s.GetPluginStep(p.Type);
                    slideNode[p.Type + "Scale"] = s.GetPluginScale(p.Type);
                    slideNode[p.Type + "Font"] = s.GetPluginFont(p.Type);
                }
            }
        }
        return root.ToJsonString();
    }

    private static (IReadOnlyList<RendererPluginInfo>, IReadOnlyDictionary<string, string>) Load()
    {
        var none = (Empty, EmptyAliases);
        var asm = typeof(RendererPlugins).Assembly;
        var manifest = ReadText(asm, Prefix + "_manifest.json");
        if (manifest is null) return none;

        var list = new List<RendererPluginInfo>();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(manifest);
            var proto = Str(doc.RootElement, "protocol");
            // 协议只认 renderers/vN（v1 旧版也继续能加载）
            if (!proto.StartsWith("renderers/v", StringComparison.Ordinal)) return none;
            if (doc.RootElement.TryGetProperty("aliases", out var al) && al.ValueKind == JsonValueKind.Object)
            {
                foreach (var kv in al.EnumerateObject())
                {
                    var from = kv.Name.Trim();
                    var to = kv.Value.ValueKind == JsonValueKind.String ? (kv.Value.GetString() ?? "").Trim() : "";
                    if (from.Length > 0 && to.Length > 0) aliases[from] = to;
                }
            }
            if (!doc.RootElement.TryGetProperty("plugins", out var plugins) ||
                plugins.ValueKind != JsonValueKind.Array) return none;
            foreach (var p in plugins.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object) continue;
                var type = Str(p, "type");
                var file = Str(p, "file");
                var status = Str(p, "status");
                if (type.Length == 0 || file.Length == 0) continue;
                // 存量组件走 C#（legacy），不进插件表
                if (status is "legacy") continue;
                var js = ReadText(asm, Prefix + file);
                if (js is null) continue;
                // 编辑器元数据：manifest 的 editor 优先，其次 <type>.editor.json
                var editorFile = Str(p, "editor");
                if (editorFile.Length == 0) editorFile = type + ".editor.json";
                list.Add(new RendererPluginInfo
                {
                    Type = type,
                    Name = Str(p, "name") is { Length: > 0 } nm ? nm : type,
                    File = file,
                    Version = Str(p, "version") is { Length: > 0 } v ? v : "1.0.0",
                    Status = status.Length > 0 ? status : "experimental",
                    Js = js,
                    EditorJson = ReadText(asm, Prefix + editorFile) ?? "",
                });
            }
        }
        catch
        {
            return none;
        }
        return (list, aliases);
    }

    private static readonly IReadOnlyList<RendererPluginInfo> Empty = [];
    private static readonly IReadOnlyDictionary<string, string> EmptyAliases =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static string Str(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "").Trim() : "";

    private static string? ReadText(Assembly asm, string name)
    {
        using var st = asm.GetManifestResourceStream(name);
        if (st is null) return null;
        using var reader = new StreamReader(st, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
