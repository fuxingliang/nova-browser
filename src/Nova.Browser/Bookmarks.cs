using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Nova.Browser;

/// <summary>一条书签。</summary>
public sealed class BookmarkItem
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
}

/// <summary>一个书签文件夹。</summary>
public sealed class BookmarkFolder
{
    public string Name { get; set; } = "默认";
    public List<BookmarkItem> Items { get; set; } = new();
}

/// <summary>
/// 书签数据：%LocalAppData%\Nova\bookmarks.json，文件夹分类。
/// 与 NTP 卡片分离（卡片是快捷入口、书签是完整收藏），备份时一起导出。
/// </summary>
public static class Bookmarks
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nova", "bookmarks.json");

    private static List<BookmarkFolder> _folders = Load();

    public static IReadOnlyList<BookmarkFolder> Folders => _folders;

    public static void Save(IEnumerable<BookmarkFolder> folders)
    {
        _folders = folders.Select(f => new BookmarkFolder
        {
            Name = string.IsNullOrWhiteSpace(f.Name) ? "默认" : f.Name.Trim(),
            Items = f.Items.Where(i => !string.IsNullOrWhiteSpace(i.Url)).ToList(),
        }).ToList();
        if (_folders.Count == 0) _folders.Add(new BookmarkFolder());
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(_folders, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public static List<BookmarkFolder> Clone() => new(_folders.Select(f => new BookmarkFolder
    {
        Name = f.Name,
        Items = f.Items.Select(i => new BookmarkItem { Name = i.Name, Url = i.Url }).ToList(),
    }));

    private static List<BookmarkFolder> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<BookmarkFolder> { new() };
            var list = JsonSerializer.Deserialize<List<BookmarkFolder>>(File.ReadAllText(FilePath));
            if (list is { Count: > 0 }) return list;
            return new List<BookmarkFolder> { new() };
        }
        catch { return new List<BookmarkFolder> { new() }; }
    }
}
