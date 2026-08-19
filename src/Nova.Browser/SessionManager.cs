using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Nova.Browser;

/// <summary>会话里的一个标签：URL + 当时的标题（标题用于懒加载占位显示）+ 是否固定。</summary>
public sealed class SessionTab
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public bool IsPinned { get; set; }
}

/// <summary>一次会话快照：所有标签（URL + 标题）+ 当前选中标签索引 + 保存时间。</summary>
public sealed class SessionSnapshot
{
    public List<SessionTab> Tabs { get; set; } = [];
    public int SelectedIndex { get; set; }
    public DateTime SavedAt { get; set; }
}

/// <summary>
/// 会话持久化：把当前打开的标签实时写入 %LocalAppData%\Nova\session.json，
/// 崩溃 / 重启后据此一键恢复全部标签。
/// 正常退出与崩溃（进程被杀 / 断电）共用同一份文件——退出时同步写一次，
/// 平时每次导航 / 标签增删防抖写一次，所以崩溃最多丢最后一次导航。
/// </summary>
public static class SessionManager
{
    private static readonly string SessionPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nova", "session.json");

    /// <summary>读取上次会话；文件不存在 / 损坏 / 无有效 URL 时返回 null。</summary>
    public static SessionSnapshot? Load()
    {
        try
        {
            if (!File.Exists(SessionPath)) return null;
            var snap = JsonSerializer.Deserialize<SessionSnapshot>(File.ReadAllText(SessionPath));
            if (snap == null) return null;
            snap.Tabs.RemoveAll(t => !IsRelevant(t.Url));
            return snap.Tabs.Count > 0 ? snap : null;
        }
        catch
        {
            return null; // 文件损坏按无会话处理，不影响启动
        }
    }

    /// <summary>
    /// 写入当前会话快照。先写临时文件再原子替换：
    /// 崩溃瞬间要么旧文件完整、要么新文件完整，绝不会留下半截 JSON。
    /// 失败静默（不影响浏览）。
    /// </summary>
    public static void Save(IReadOnlyList<(string Url, string Title, bool IsPinned)> tabs, int selectedIndex)
    {
        try
        {
            var dir = Path.GetDirectoryName(SessionPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var snap = new SessionSnapshot
            {
                Tabs = tabs
                    .Where(t => IsRelevant(t.Url))
                    .Select(t => new SessionTab { Url = t.Url, Title = t.Title ?? "", IsPinned = t.IsPinned })
                    .ToList(),
                SelectedIndex = selectedIndex,
                SavedAt = DateTime.Now
            };
            var json = JsonSerializer.Serialize(snap, new JsonSerializerOptions { WriteIndented = true });
            var tmp = SessionPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, SessionPath, overwrite: true); // 原子替换
        }
        catch
        {
            // 写会话失败不影响浏览器使用
        }
    }

    /// <summary>
    /// 过滤掉不应参与恢复的 URL：空白 / about:blank / 非页面协议。
    /// 只保留 http(s) 常规页面与 file 的 NTP——即使会话文件被意外污染
    /// （javascript:/data: 等），恢复时也绝不会产生危险导航。
    /// </summary>
    private static bool IsRelevant(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (url.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return false;
        return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("file://", StringComparison.OrdinalIgnoreCase);
    }
}
