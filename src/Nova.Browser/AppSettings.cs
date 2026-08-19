using System.IO;
using System.Linq;
using System.Text.Json;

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

/// <summary>
/// 用户设置：持久化到 %LocalAppData%\Nova\settings.json。
/// 修改后调用 Save()，浏览器各处以 AppSettings.xxx 读取，保持唯一数据源。
/// </summary>
public static class AppSettings
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nova", "settings.json");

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

    /// <summary>默认下载目录（空 = 系统"下载"文件夹）。</summary>
    public static string DownloadFolder { get; set; } = "";

    /// <summary>下载前是否弹确认对话框（默认开启）；关闭则直接保存到默认目录。</summary>
    public static bool DownloadConfirmEnabled { get; set; } = true;

    /// <summary>"始终保存此类文件不再询问"的扩展名集合（小写、含点，如 ".pdf"）。</summary>
    public static HashSet<string> DownloadAutoSaveExtensions { get; set; } = [];

    /// <summary>自研下载引擎分段数（1-16，默认 4；服务器不支持 Range 时自动降为单线程）。</summary>
    public static int DownloadSegments { get; set; } = 4;

    /// <summary>全局快捷键（虚拟键码，0 = 禁用）：截图 / 阅读模式 / 分屏。</summary>
    public static int CaptureHotkey { get; set; } = 0x70; // F1
    public static int ReaderHotkey { get; set; } = 0x78;  // F9
    public static int SplitHotkey { get; set; } = 0x79;   // F10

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

    /// <summary>本地 AI 服务基础地址（OpenAI 兼容；默认 llama.cpp 统一入口 http://localhost:8000/v1）。</summary>
    public static string LlmBaseUrl { get; set; } = "http://localhost:8000/v1";

    /// <summary>本地 AI 模型名（llama.cpp 可留空用服务端默认；vLLM 需填模型名）。</summary>
    public static string LlmModel { get; set; } = "";

    /// <summary>本地 AI 网页翻译总开关（整页双语对照 / 只看中文 / 纯英还原，默认开启）。</summary>
    public static bool LlmTranslateEnabled { get; set; } = true;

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

    public static SearchEngine SearchEngine => SearchEngines.Get(SearchEngineId);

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
        public string DownloadFolder { get; set; } = "";
        public bool DownloadConfirmEnabled { get; set; } = true;
        public HashSet<string> DownloadAutoSaveExtensions { get; set; } = [];
        public int DownloadSegments { get; set; } = 4;
        public int CaptureHotkey { get; set; } = 0x70;
        public int ReaderHotkey { get; set; } = 0x78;
        public int SplitHotkey { get; set; } = 0x79;
        public Dictionary<string, double> SiteZooms { get; set; } = [];
        public string WebDavUrl { get; set; } = "";
        public string WebDavUser { get; set; } = "";
        public string WebDavPassword { get; set; } = "";
        public string LlmBaseUrl { get; set; } = "http://localhost:8000/v1";
        public string LlmModel { get; set; } = "";
        public bool LlmTranslateEnabled { get; set; } = true;
    }

    /// <summary>启动时读一次；文件不存在或损坏时用默认值。</summary>
    public static void Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(SettingsPath));
            if (dto == null) return;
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
            DownloadFolder = dto.DownloadFolder ?? "";
            DownloadConfirmEnabled = dto.DownloadConfirmEnabled;
            DownloadAutoSaveExtensions = dto.DownloadAutoSaveExtensions ?? [];
            DownloadSegments = Math.Clamp(dto.DownloadSegments, 1, 16);
            CaptureHotkey = dto.CaptureHotkey == 0 ? 0 : dto.CaptureHotkey;
            ReaderHotkey = dto.ReaderHotkey == 0 ? 0 : dto.ReaderHotkey;
            SplitHotkey = dto.SplitHotkey == 0 ? 0 : dto.SplitHotkey;
            SiteZooms = dto.SiteZooms ?? [];

            // 旧版 WebDAV 密码是明文存 settings.json：首次读到非空值则迁移进 SecretStore（DPAPI）；
            // Save() 不再写该字段，下次保存即从 settings.json 清除明文
            if (!string.IsNullOrEmpty(dto.WebDavPassword) && string.IsNullOrEmpty(SecretStore.WebDavPassword))
                SecretStore.WebDavPassword = dto.WebDavPassword;

            if (!string.IsNullOrWhiteSpace(dto.LlmBaseUrl)) LlmBaseUrl = dto.LlmBaseUrl.Trim();
            LlmModel = dto.LlmModel ?? "";
            LlmTranslateEnabled = dto.LlmTranslateEnabled;
        }
        catch
        {
            // 配置损坏不影响启动，回退默认值
        }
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
                    DownloadFolder = DownloadFolder,
                    DownloadConfirmEnabled = DownloadConfirmEnabled,
                    DownloadAutoSaveExtensions = DownloadAutoSaveExtensions,
                    DownloadSegments = DownloadSegments,
                    CaptureHotkey = CaptureHotkey,
                    ReaderHotkey = ReaderHotkey,
                    SplitHotkey = SplitHotkey,
                    SiteZooms = SiteZooms,
                    WebDavUrl = WebDavUrl,
                    WebDavUser = WebDavUser
                    // 注意：WebDavPassword / HfToken 属敏感凭据，一律经 SecretStore（DPAPI）保存，不写进 settings.json
                    ,
                    LlmBaseUrl = LlmBaseUrl,
                    LlmModel = LlmModel,
                    LlmTranslateEnabled = LlmTranslateEnabled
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
