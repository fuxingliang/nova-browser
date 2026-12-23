using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser.Agent;

/// <summary>老师额外授权给课件助手访问的工作目录（默认只读；勾选可写后写入仍需确认）。</summary>
public sealed class AgentAuthorizedDir
{
    public string Path { get; set; } = "";
    public string Label { get; set; } = "";
    public bool Writable { get; set; }
}

/// <summary>课件助手界面记忆（窗口分栏宽度 / 折叠状态）：落在 DataRoot/agent/ui.json。</summary>
public static class AgentUiPrefs
{
    public sealed class Data
    {
        public double WholeAgentWidth { get; set; } = 400;
        public bool WholeAgentCollapsed { get; set; }
        /// <summary>整课课件窗口上次离开时选中的课件路径与页面标题（重开窗口 / 重启 Nova 后恢复）。</summary>
        public string WholeLessonPath { get; set; } = "";
        public string WholeLessonPage { get; set; } = "";
        /// <summary>审批方式：manual 手动 / auto 自动（默认，只问高风险） / full 完全访问 / custom 自定义。</summary>
        public string ApprovalMode { get; set; } = "auto";
        /// <summary>自定义模式下各类操作是否询问（默认同「自动审批」）。</summary>
        public bool AskDelete { get; set; } = true;
        public bool AskConflict { get; set; } = true;
        public bool AskCloud { get; set; } = true;
        public bool AskRawFile { get; set; } = true;
        public bool AskRename { get; set; } = false;
        /// <summary>并发数：识图评审分批 / 同轮只读工具并行（本地模型并发 4，云端可更大）。</summary>
        public int Concurrency { get; set; } = 4;
        /// <summary>手动指定的上下文长度（key = baseUrl|model 归一化，值 = token 数；0/缺省 = 自动探测）。</summary>
        public Dictionary<string, int> ContextLimits { get; set; } = new();
        /// <summary>老师授权给课件助手读取 / 写入的工作目录（内置的课件库、教材、工作区等之外）。</summary>
        public List<AgentAuthorizedDir> AuthorizedDirs { get; set; } = new();
        /// <summary>联网搜索开关（输入框下方按钮，默认关闭）：开启后模型可调用 web.search（DeepSeek 搜索 API）。</summary>
        public bool WebSearch { get; set; }
        /// <summary>老师上次在助手里选中的模型（跨窗口 / 重启沿用，不用每次重新选择）。</summary>
        public string SelectedModelBaseUrl { get; set; } = "";
        public string SelectedModelId { get; set; } = "";
        public string SelectedModelLabel { get; set; } = "";
        /// <summary>各窗口助手侧栏宽度（key = whole / editor / library / workbench / player / browser）。</summary>
        public Dictionary<string, double> PanelWidths { get; set; } = new();
    }

    private static readonly object GateLock = new();
    private static Data? _cached;

    private static string FilePath => Path.Combine(App.DataRoot, "agent", "ui.json");

    public static Data Load()
    {
        lock (GateLock)
        {
            if (_cached is not null) return _cached;
            try
            {
                _cached = File.Exists(FilePath)
                    ? JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath, Encoding.UTF8), AgentJson.Options) ?? new Data()
                    : new Data();
            }
            catch { _cached = new Data(); }
            return _cached;
        }
    }

    public static void Save()
    {
        lock (GateLock)
        {
            if (_cached is null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(_cached, AgentJson.Options), new UTF8Encoding(false));
            }
            catch { /* 记不住布局不影响使用 */ }
        }
    }

    public static double GetPanelWidth(string key, double fallback)
    {
        lock (GateLock)
        {
            var d = Load();
            d.PanelWidths ??= new();
            return d.PanelWidths.TryGetValue(key, out var w) && !double.IsNaN(w) && w >= 280 && w <= 1600 ? w : fallback;
        }
    }

    public static void SetPanelWidth(string key, double width)
    {
        if (width < 280 || width > 1600) return;
        lock (GateLock)
        {
            var d = Load();
            d.PanelWidths ??= new();
            d.PanelWidths[key] = Math.Round(width);
        }
        Save();
    }

    // ── 工作目录授权（对标主流智能体：老师把资料文件夹加入工作目录，助手即可读取）──

    private static readonly string[] ReservedDirAliases =
    {
        "workspace", "courseware", "agent", "contract", "textbook", "dir", "dirs", "auth",
        "工作区", "课件库", "契约", "教材", "授权", "授权目录",
    };

    /// <summary>规范化目录路径（保留盘符根，去掉末尾分隔符）。</summary>
    public static string NormalizeDirPath(string? path)
    {
        try
        {
            var full = Path.GetFullPath((path ?? "").Trim().Trim('"'));
            var root = Path.GetPathRoot(full) ?? "";
            if (full.Length > root.Length)
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full;
        }
        catch { return ""; }
    }

    public static IReadOnlyList<AgentAuthorizedDir> GetAuthorizedDirs()
    {
        lock (GateLock)
        {
            var d = Load();
            if (d.AuthorizedDirs is null) d.AuthorizedDirs = new();
            return d.AuthorizedDirs;
        }
    }

    public static bool AddAuthorizedDir(string? path, out string error)
    {
        error = "";
        var full = NormalizeDirPath(path);
        if (full.Length == 0) { error = "目录路径不合法"; return false; }
        if (!Directory.Exists(full)) { error = "目录不存在：" + full; return false; }
        lock (GateLock)
        {
            var d = Load();
            d.AuthorizedDirs ??= new();
            if (d.AuthorizedDirs.Any(x => SameDir(x.Path, full)))
            {
                error = "该目录已在工作目录列表中：" + full;
                return false;
            }
            var label = MakeDirLabel(full, d.AuthorizedDirs);
            d.AuthorizedDirs.Add(new AgentAuthorizedDir { Path = full, Label = label, Writable = false });
        }
        Save();
        return true;
    }

    public static bool RemoveAuthorizedDir(string? pathOrLabel)
    {
        var key = (pathOrLabel ?? "").Trim();
        if (key.Length == 0) return false;
        var full = NormalizeDirPath(key);
        var removed = false;
        lock (GateLock)
        {
            var d = Load();
            d.AuthorizedDirs ??= new();
            removed = d.AuthorizedDirs.RemoveAll(x =>
                string.Equals(x.Label, key, StringComparison.OrdinalIgnoreCase) ||
                (full.Length > 0 && SameDir(x.Path, full))) > 0;
        }
        if (removed) Save();
        return removed;
    }

    public static bool SetAuthorizedDirWritable(string? pathOrLabel, bool writable)
    {
        var key = (pathOrLabel ?? "").Trim();
        if (key.Length == 0) return false;
        var full = NormalizeDirPath(key);
        var changed = false;
        lock (GateLock)
        {
            var d = Load();
            d.AuthorizedDirs ??= new();
            foreach (var x in d.AuthorizedDirs)
            {
                if (!string.Equals(x.Label, key, StringComparison.OrdinalIgnoreCase) &&
                    !(full.Length > 0 && SameDir(x.Path, full))) continue;
                x.Writable = writable;
                changed = true;
            }
        }
        if (changed) Save();
        return changed;
    }

    /// <summary>按名称或路径查授权目录；名称优先（大小写不敏感）。</summary>
    public static AgentAuthorizedDir? FindAuthorizedDir(string? nameOrPath)
    {
        var key = (nameOrPath ?? "").Trim();
        if (key.Length == 0) return null;
        var full = NormalizeDirPath(key);
        lock (GateLock)
        {
            var d = Load();
            d.AuthorizedDirs ??= new();
            return d.AuthorizedDirs.FirstOrDefault(x =>
                       string.Equals(x.Label, key, StringComparison.OrdinalIgnoreCase)) ??
                   (full.Length > 0 ? d.AuthorizedDirs.FirstOrDefault(x => SameDir(x.Path, full)) : null);
        }
    }

    /// <summary>给前端状态用的授权目录列表。</summary>
    public static JsonArray AuthorizedDirsJson()
    {
        var arr = new JsonArray();
        foreach (var d in GetAuthorizedDirs())
        {
            var full = NormalizeDirPath(d.Path);
            if (full.Length == 0) continue;
            arr.Add(new JsonObject
            {
                ["path"] = full,
                ["label"] = string.IsNullOrWhiteSpace(d.Label) ? Path.GetFileName(full) : d.Label,
                ["writable"] = d.Writable,
                ["exists"] = Directory.Exists(full),
            });
        }
        return arr;
    }

    private static bool SameDir(string? a, string? b)
    {
        var na = NormalizeDirPath(a);
        var nb = NormalizeDirPath(b);
        return na.Length > 0 && string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
    }

    private static string MakeDirLabel(string full, List<AgentAuthorizedDir> existing)
    {
        var root = Path.GetPathRoot(full) ?? "";
        var name = full.Length > root.Length ? Path.GetFileName(full) : "";
        if (string.IsNullOrWhiteSpace(name) && root.Length > 0)
            name = root.TrimEnd('\\', '/').TrimEnd(':') + "盘";
        if (string.IsNullOrWhiteSpace(name)) name = "目录";
        var chars = name.Trim().Select(ch => "<>:\"/\\|?*".IndexOf(ch) >= 0 ? '_' : ch).ToArray();
        name = new string(chars).Trim();
        if (name.Length > 40) name = name[..40];
        if (name.Length == 0) name = "目录";

        bool Taken(string s) => ReservedDirAliases.Contains(s, StringComparer.OrdinalIgnoreCase) ||
                                existing.Any(x => string.Equals(x.Label, s, StringComparison.OrdinalIgnoreCase));
        if (!Taken(name)) return name;
        for (var n = 2; n < 1000; n++)
        {
            var candidate = name + "-" + n;
            if (!Taken(candidate)) return candidate;
        }
        return name + "-" + Guid.NewGuid().ToString("N")[..4];
    }
}
