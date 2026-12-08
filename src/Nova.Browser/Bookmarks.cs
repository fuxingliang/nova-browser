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
    private const string LocalProfile = "local";
    private static string _profile = LocalProfile;

    private static string Dir => App.DataRoot;

    private static string FilePath => _profile == LocalProfile
        ? Path.Combine(Dir, "bookmarks.json")
        : Path.Combine(Dir, "bookmarks." + _profile + ".json");

    private static List<BookmarkFolder> _folders = Load();

    /// <summary>
    /// 切换数据档案（与 NTP 卡片使用同一档案键，见 <see cref="DataProfiles"/>）。返回是否发生变化。
    /// 规则同 <see cref="NtpCards.SetProfile"/>：首次从本机档案切到账号档案时以本机书签为起点；
    /// 退出登录只是切回本机档案，账号档案文件仍保留在磁盘上（服务器不可用也不丢）。
    /// </summary>
    public static bool SetProfile(string profile)
    {
        profile = string.IsNullOrWhiteSpace(profile) ? LocalProfile : profile.Trim();
        if (profile == _profile) return false;
        var previous = _folders;
        var fromLocal = _profile == LocalProfile;
        _profile = profile;
        if (File.Exists(FilePath))
        {
            _folders = Load();
        }
        else if (profile != LocalProfile && fromLocal)
        {
            _folders = previous.Select(f => new BookmarkFolder
            {
                Name = f.Name,
                Items = f.Items.Select(i => new BookmarkItem { Name = i.Name, Url = i.Url }).ToList(),
            }).ToList(); // 首次登录：以本机书签为起点
            Persist();
        }
        else
        {
            _folders = new List<BookmarkFolder> { new() };
        }
        return true;
    }

    public static IReadOnlyList<BookmarkFolder> Folders => _folders;

    public static void Save(IEnumerable<BookmarkFolder> folders)
    {
        _folders = folders.Select(f => new BookmarkFolder
        {
            Name = string.IsNullOrWhiteSpace(f.Name) ? "默认" : f.Name.Trim(),
            Items = f.Items.Where(i => !string.IsNullOrWhiteSpace(i.Url)).ToList(),
        }).ToList();
        if (_folders.Count == 0) _folders.Add(new BookmarkFolder());
        Persist();
    }

    private static void Persist()
    {
        try
        {
            Directory.CreateDirectory(Dir);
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
