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

/// <summary>会话里的一个窗口：标签列表 + 当前选中标签索引。</summary>
public sealed class SessionWindow
{
    public List<SessionTab> Tabs { get; set; } = [];
    public int SelectedIndex { get; set; }
}

/// <summary>一次会话快照：全部正常（非私密）窗口 + 保存时间。</summary>
public sealed class SessionSnapshot
{
    public List<SessionWindow> Windows { get; set; } = [];
    public DateTime SavedAt { get; set; }
}

/// <summary>
/// 会话持久化：把当前全部正常窗口打开的标签实时写入 %LocalAppData%\Nova\session.json，
/// 崩溃 / 重启后据此一键恢复所有窗口的标签（含各自的固定状态）。
/// 正常退出与崩溃（进程被杀 / 断电）共用同一份文件——退出时同步写一次，
/// 平时每次导航 / 标签增删防抖写一次，所以崩溃最多丢最后一次导航。
/// </summary>
public static class SessionManager
{
    /// <summary>读取兼容层：新格式带 Windows，旧格式（单窗口）顶层是 Tabs。</summary>
    private sealed class Shim
    {
        public List<SessionWindow>? Windows { get; set; }
        public List<SessionTab>? Tabs { get; set; }
        public int SelectedIndex { get; set; }
    }

    private static readonly string SessionPath = Path.Combine(App.DataRoot, "session.json");

    /// <summary>读取上次会话；文件不存在 / 损坏 / 无有效 URL 时返回 null。兼容旧版单窗口格式。</summary>
    public static SessionSnapshot? Load()
    {
        try
        {
            if (!File.Exists(SessionPath)) return null;
            var shim = JsonSerializer.Deserialize<Shim>(File.ReadAllText(SessionPath));
            List<SessionWindow> windows = shim?.Windows ?? new List<SessionWindow>();
            // 旧格式（顶层 Tabs）→ 包成单窗口快照，保证老用户的会话照常恢复
            if (windows.Count == 0 && shim?.Tabs != null)
                windows.Add(new SessionWindow { Tabs = shim.Tabs, SelectedIndex = shim.SelectedIndex });

            foreach (var w in windows)
                w.Tabs.RemoveAll(t => !IsRelevant(t.Url));
            var valid = windows.Where(w => w.Tabs.Count > 0).ToList();
            if (valid.Count == 0) return null;

            var snap = new SessionSnapshot { SavedAt = DateTime.Now };
            foreach (var w in valid) snap.Windows.Add(new SessionWindow { Tabs = w.Tabs, SelectedIndex = w.SelectedIndex });
            return snap;
        }
        catch
        {
            return null; // 文件损坏按无会话处理，不影响启动
        }
    }

    /// <summary>
    /// 写入当前全部窗口的会话快照。先写临时文件再原子替换：
    /// 崩溃瞬间要么旧文件完整、要么新文件完整，绝不会留下半截 JSON。
    /// 失败静默（不影响浏览）。
    /// </summary>
    public static void Save(IReadOnlyList<(System.Collections.Generic.List<(string Url, string Title, bool IsPinned)> Tabs, int SelectedIndex)> windows)
    {
        try
        {
            var dir = Path.GetDirectoryName(SessionPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var snap = new SessionSnapshot { SavedAt = DateTime.Now };
            foreach (var (tabs, selIdx) in windows)
            {
                var list = tabs
                    .Where(t => IsRelevant(t.Url))
                    .Select(t => new SessionTab { Url = t.Url, Title = t.Title ?? "", IsPinned = t.IsPinned })
                    .ToList();
                if (list.Count == 0) continue; // 空窗口不落盘（纯 NTP / about:blank 等）
                snap.Windows.Add(new SessionWindow
                {
                    Tabs = list,
                    SelectedIndex = Math.Clamp(selIdx, 0, list.Count - 1)
                });
            }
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
