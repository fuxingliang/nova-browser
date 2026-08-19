using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nova.Browser;

/// <summary>一条保存的密码记录（登录站点 / 用户名 / 密码）。</summary>
public sealed class PasswordEntry
{
    public string Host { get; set; } = "";      // 站点 host（如 mail.qq.com）
    public string Username { get; set; } = "";   // 登录用户名 / 邮箱
    public string Password { get; set; } = "";   // 密码（整库 DPAPI 加密保护）
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

/// <summary>
/// Nova 密码库（"密码大师"）：DPAPI(CurrentUser) 加密整库 JSON——
/// 本机当前用户无需主密码即可解密（与 Chrome 本地密码存储同级保护）。
/// 文件：%LocalAppData%\Nova\passwords.dat（属"站点数据"，一键清理时一并清除）。
/// </summary>
public static class PasswordStore
{
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nova", "passwords.dat");

    private static List<PasswordEntry> _items = [];

    /// <summary>启动时读一次；解密失败（换用户/损坏）回退空库，不崩溃。</summary>
    public static void Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return;
            var enc = File.ReadAllBytes(StorePath);
            var bytes = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
            var list = JsonSerializer.Deserialize<List<PasswordEntry>>(Encoding.UTF8.GetString(bytes));
            if (list != null) _items = list;
        }
        catch { /* 解密失败回退空库 */ }
    }

    private static void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(_items));
            var enc = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(StorePath, enc);
        }
        catch { /* 写失败不影响使用 */ }
    }

    public static IReadOnlyList<PasswordEntry> All() => _items;

    /// <summary>按 host 查记录（同一站点多账号返回全部）。</summary>
    public static IReadOnlyList<PasswordEntry> ForHost(string host)
        => _items.Where(e => string.Equals(e.Host, host, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>保存：同 host+username 覆盖，否则新增。</summary>
    public static void Save(PasswordEntry entry)
    {
        entry.Host = (entry.Host ?? "").Trim().ToLowerInvariant();
        entry.UpdatedAt = DateTime.Now;
        var idx = _items.FindIndex(e =>
            string.Equals(e.Host, entry.Host, StringComparison.OrdinalIgnoreCase) &&
            e.Username == entry.Username);
        if (idx >= 0) _items[idx] = entry;
        else _items.Add(entry);
        Save();
    }

    public static void Remove(PasswordEntry entry)
    {
        if (_items.Remove(entry)) Save();
    }

    /// <summary>清除全部密码（一键清理调用）。</summary>
    public static void Clear()
    {
        _items.Clear();
        Save();
    }
}
