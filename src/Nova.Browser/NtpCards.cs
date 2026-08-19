using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Nova.Browser;

/// <summary>新标签页（NTP）上的快捷卡片（Maxthon 式，两种样式：背景色卡 / 网页截图）。</summary>
public sealed class NtpCard
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Icon { get; set; } = "";
    /// <summary>卡片样式：color=背景色卡（默认），shot=网页截图（favicon 卡面）。</summary>
    public string Mode { get; set; } = "color";
    /// <summary>色卡背景色 hex（如 "#3A6EA5"）；空则按索引自动取色板。</summary>
    public string Color { get; set; } = "";
}

/// <summary>
/// NTP 卡片数据：持久化到 %LocalAppData%\Nova\ntp-cards.json，与 WebView2 浏览数据
/// 分离存储（一键清理不会误删用户配置的卡片）。
/// </summary>
public static class NtpCards
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nova", "ntp-cards.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, // 与 ntp.html 的 JS 字段名（name/url/icon/mode/color）保持一致
    };

    private static List<NtpCard> _cards = Load();

    public static List<NtpCard> All => new(_cards);

    /// <summary>发给 NTP 页面的 JSON 数组字符串（camelCase 键）。</summary>
    public static string ToJson() => JsonSerializer.Serialize(_cards, JsonOpts);

    public static void Save(IEnumerable<NtpCard> cards)
    {
        _cards = new List<NtpCard>(cards);
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(_cards, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = true,
                }));
        }
        catch { /* 写失败下次再写，不影响浏览 */ }
    }

    private static List<NtpCard> Defaults() => new()
    {
        new() { Name = "GitHub", Url = "https://github.com", Icon = "🐙" },
        new() { Name = "Bilibili", Url = "https://www.bilibili.com", Icon = "▶️" },
        new() { Name = "YouTube", Url = "https://www.youtube.com", Icon = "📺" },
        new() { Name = "翻译", Url = "https://translate.google.com", Icon = "🌐" },
        new() { Name = "Gmail", Url = "https://mail.google.com", Icon = "✉️" },
        new() { Name = "ChatGPT", Url = "https://chat.openai.com", Icon = "🤖" },
        new() { Name = "QQ 邮箱", Url = "https://mail.qq.com", Icon = "📮" },
        new() { Name = "163 邮箱", Url = "https://mail.163.com", Icon = "📧" },
        new() { Name = "微信网页版", Url = "https://wx.qq.com", Icon = "💬" },
    };

    private static List<NtpCard> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return Defaults();
            var list = JsonSerializer.Deserialize<List<NtpCard>>(File.ReadAllText(FilePath), JsonOpts);
            return list is { Count: > 0 } ? list : Defaults();
        }
        catch { return Defaults(); }
    }
}
