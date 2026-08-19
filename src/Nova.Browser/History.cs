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
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nova", "history.json");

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
        try
        {
            if (!File.Exists(FilePath)) return new List<HistoryItem>();
            var list = JsonSerializer.Deserialize<List<HistoryItem>>(File.ReadAllText(FilePath))
                       ?? new List<HistoryItem>();
            return list.Where(i => !string.IsNullOrWhiteSpace(i.Url))
                       .OrderByDescending(i => i.Time).ToList();
        }
        catch { return new List<HistoryItem>(); } // 文件损坏按空历史处理
    }

    private static void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            lock (Sync)
            {
                File.WriteAllText(FilePath,
                    JsonSerializer.Serialize(_items, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        catch { /* 写历史失败不影响浏览 */ }
    }
}
