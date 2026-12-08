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
/// NTP 卡片数据：按"档案"分文件保存在 %LocalAppData%\Nova\ 下，与 WebView2 浏览数据
/// 分离存储（一键清理不会误删用户配置的卡片）。
///
/// 档案与校园账号绑定（见 <see cref="DataProfiles"/>）：
/// - local：未登录时的本机卡片（ntp-cards.json）
/// - u{user_no}：某校园账号的卡片（ntp-cards.u123.json）
/// 账号档案始终保存在本机磁盘上，退出登录不会删除 —— 即使服务器到期或不可用，
/// 老师的卡片依然在本地可用（云端同步只是手动推送/拉取的副本）。
/// </summary>
public static class NtpCards
{
    private const string LocalProfile = "local";
    private static string _profile = LocalProfile;

    public static bool IsLocalProfile => _profile == LocalProfile;

    private static string Dir => App.DataRoot;

    private static string FilePath => _profile == LocalProfile
        ? Path.Combine(Dir, "ntp-cards.json")
        : Path.Combine(Dir, "ntp-cards." + _profile + ".json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, // 与 ntp.html 的 JS 字段名（name/url/icon/mode/color）保持一致
    };

    private static List<NtpCard> _cards = Load();

    public static List<NtpCard> All => new(_cards);

    /// <summary>发给 NTP 页面的 JSON 数组字符串（camelCase 键）。</summary>
    public static string ToJson() => JsonSerializer.Serialize(_cards, JsonOpts);

    /// <summary>
    /// 切换数据档案（启动 / 登录 / 退出 / 换账号时由 <see cref="DataProfiles"/> 调用）。返回是否发生变化。
    /// 规则：
    /// - 目标档案已存在 → 读它；
    /// - 从本机档案首次切到账号档案 → 以本机卡片为起点（首次登录不会"丢"卡片）；
    /// - 其它情况（换账号、或本机档案不存在）→ 用默认卡片。
    /// 退出登录只是切回本机档案，账号档案文件仍留在磁盘上。
    /// </summary>
    public static bool SetProfile(string profile)
    {
        profile = string.IsNullOrWhiteSpace(profile) ? LocalProfile : profile.Trim();
        if (profile == _profile) return false;
        var previous = _cards;
        var fromLocal = _profile == LocalProfile;
        _profile = profile;
        if (File.Exists(FilePath))
        {
            _cards = Load();
        }
        else if (profile != LocalProfile && fromLocal)
        {
            _cards = new List<NtpCard>(previous); // 首次登录：以本机卡片为起点
            Persist();
        }
        else
        {
            _cards = Defaults();
        }
        return true;
    }

    public static void Save(IEnumerable<NtpCard> cards)
    {
        _cards = new List<NtpCard>(cards);
        Persist();
    }

    private static void Persist()
    {
        try
        {
            Directory.CreateDirectory(Dir);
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
