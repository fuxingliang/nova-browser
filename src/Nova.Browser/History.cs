using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nova.Browser;

/// <summary>一条浏览历史记录。</summary>
public sealed class HistoryItem
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime Time { get; set; }

    /// <summary>按日期分组显示的标签（今天 / 昨天 / M月d日），供历史窗口分组。</summary>
    [JsonIgnore]
    public string DayLabel
    {
        get
        {
            var d = Time.Date;
            if (d == DateTime.Today) return "今天";
            if (d == DateTime.Today.AddDays(-1)) return "昨天";
            return d.ToString("M月d日");
        }
    }
}

/// <summary>
/// 浏览历史：%LocalAppData%\Nova\history.json。
/// 与"标签内历史链"（后退/前进）区分：这里是跨会话聚合的访问记录，按时间倒序展示。
/// 同一 URL 在 30 秒内的连续访问合并（防快速刷新 / 重定向刷屏）；超出 2000 条丢最旧。
/// </summary>
public static class HistoryStore
{
    private static readonly string FilePath = Path.Combine(App.DataRoot, "history.json");

    private const int MaxEntries = 2000;

    private static readonly object Sync = new();
    private static readonly List<HistoryItem> _items = Load();

    /// <summary>全部记录（新在前）。</summary>
    public static IReadOnlyList<HistoryItem> Items => _items;

    /// <summary>记录一次访问。同 URL 且 30s 内 → 合并更新标题与时间，不新增。</summary>
    public static void Add(string url, string title)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        lock (Sync)
        {
            var now = DateTime.Now;
            var last = _items.FirstOrDefault();
            if (last != null && string.Equals(last.Url, url, StringComparison.OrdinalIgnoreCase)
                && (now - last.Time).TotalSeconds < 30)
            {
                if (!string.IsNullOrWhiteSpace(title)) last.Title = title;
                last.Time = now;
            }
            else
            {
                _items.Insert(0, new HistoryItem { Url = url, Title = title ?? "", Time = now });
                if (_items.Count > MaxEntries)
                    _items.RemoveRange(MaxEntries, _items.Count - MaxEntries);
            }
        }
        Save();
    }

    /// <summary>按关键字过滤（标题 / URL 包含即命中）；空关键字返回全部。</summary>
    public static List<HistoryItem> Search(string keyword)
    {
        lock (Sync)
        {
            if (string.IsNullOrWhiteSpace(keyword)) return _items.ToList();
            var k = keyword.Trim();
            return _items.Where(i =>
                (i.Title?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false)
                || (i.Url?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        }
    }

    /// <summary>清空全部历史（一键清理浏览数据时调用）。</summary>
    public static void Clear()
    {
        lock (Sync) _items.Clear();
        Save();
    }

    private static List<HistoryItem> Load()
    {
        // 主文件读不到 / 损坏 → 回退上一版备份；两者都坏才按空历史（不影响启动）。
        // 平时每次保存都会刷新 .bak，所以正常情况最多只丢最近一次写入。
        return TryRead(FilePath) ?? TryRead(FilePath + ".bak") ?? new List<HistoryItem>();
    }

    private static List<HistoryItem>? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var list = JsonSerializer.Deserialize<List<HistoryItem>>(File.ReadAllText(path));
            if (list == null) return null;
            return list.Where(i => !string.IsNullOrWhiteSpace(i.Url))
                       .OrderByDescending(i => i.Time).ToList();
        }
        catch { return null; } // 文件损坏 → 交给下一级回退处理
    }

    private static void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            lock (Sync)
            {
                var json = JsonSerializer.Serialize(_items, new JsonSerializerOptions { WriteIndented = true });
                // 先备份当前完好版本，再写临时文件原子替换主文件：
                // 崩溃瞬间要么旧主文件完整、要么新主文件完整；即便主文件被外部损坏/误删，
                // Load 还能从 .bak 找回上一版——绝不"整份历史静默清零"。
                if (File.Exists(FilePath)) File.Copy(FilePath, FilePath + ".bak", overwrite: true);
                File.WriteAllText(FilePath + ".tmp", json);
                File.Move(FilePath + ".tmp", FilePath, overwrite: true); // 原子替换
            }
        }
        catch { /* 写历史失败不影响浏览 */ }
    }
}
