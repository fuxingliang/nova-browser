using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Nova.Browser;

/// <summary>
/// 站点权限记忆：host → (权限种类 → 允许/拒绝)。
/// 持久化到 %LocalAppData%\Nova\site-permissions.json——属于"站点数据"，
/// 一键清理时清除（与设置分离，避免残留隐私痕迹）。
/// </summary>
public static class SitePermissions
{
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nova", "site-permissions.json");

    private static Dictionary<string, Dictionary<string, bool>> _map = [];

    public static void Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return;
            var d = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, bool>>>(File.ReadAllText(StorePath));
            if (d != null) _map = d;
        }
        catch { /* 损坏回退空表 */ }
    }

    public static void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(_map));
        }
        catch { /* 写失败不影响使用 */ }
    }

    /// <summary>查询记忆的权限：无记忆返回 null，否则返回是否允许。</summary>
    public static bool? Get(string host, string kind)
        => _map.TryGetValue(host, out var k) && k.TryGetValue(kind, out var v) ? v : null;

    public static void Set(string host, string kind, bool allowed)
    {
        if (!_map.TryGetValue(host, out var k))
        {
            k = [];
            _map[host] = k;
        }
        k[kind] = allowed;
        Save();
    }

    /// <summary>删除单个 host+kind 记忆（空 host 条目一并清理）。</summary>
    public static void Remove(string host, string kind)
    {
        if (_map.TryGetValue(host, out var k) && k.Remove(kind) && k.Count == 0)
            _map.Remove(host);
        Save();
    }

    /// <summary>清除全部权限记忆（一键清理调用）。</summary>
    public static void Clear()
    {
        _map.Clear();
        Save();
    }

    /// <summary>全部记忆条目（设置面板展示用）。</summary>
    public static IEnumerable<(string Host, string Kind, bool Allowed)> All()
        => _map
            .SelectMany(kv => kv.Value.Select(kv2 => (kv.Key, kv2.Key, kv2.Value)))
            .OrderBy(x => x.Item1, StringComparer.Ordinal);

    /// <summary>权限种类的可读中文名。</summary>
    public static string KindName(string kind) => kind switch
    {
        "Camera" => "摄像头",
        "Microphone" => "麦克风",
        "Geolocation" => "位置信息",
        "Notifications" => "通知",
        "Midi" => "MIDI 设备",
        "Clipboard" => "剪贴板",
        "FileSystem" => "文件系统",
        "WindowManagement" => "窗口管理",
        "Fullscreen" => "全屏",
        _ => kind,
    };
}
