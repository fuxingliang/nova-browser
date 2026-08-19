using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Web.WebView2.Core;
using Nova.Browser.Controls;

namespace Nova.Browser;

/// <summary>
/// 「登录态移花接木」：读取其他 Chromium 内核浏览器（傲游 Maxthon / Chrome）Cookie 库中
/// 目标网站的登录 Cookie（Local State 里的 DPAPI 密钥 + v10 AES-256-GCM / v1 AES-128-CBC 解密），
/// 经 WebView2 CookieManager 写入 Nova 共享 profile，免去重新登录。
/// 只读来源库，不改动来源浏览器数据。Edge 的 Cookie 用 v20 应用绑定加密，本机其它进程无法解密，不支持。
/// </summary>
public static class CookieImporter
{
    /// <summary>一个可用的来源 profile。</summary>
    public sealed record SourceProfile(
        string Browser, string ProfileName, string CookiesDbPath, string LocalStatePath, int GoogleMatchCount);

    /// <summary>解密后的 Cookie。</summary>
    public sealed record CookieData(
        string Name, string Value, string Domain, string Path,
        bool Secure, bool HttpOnly, bool Session, double? ExpiresUnix, int SameSite);

    /// <summary>
    /// 探测本机 Chromium 系浏览器的用户 profile（傲游 / Chrome）。
    /// 排除 Edge：其 Cookie 使用 v20 应用绑定加密，无法迁移。
    /// </summary>
    public static List<SourceProfile> DetectSources()
    {
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roots = new (string Name, string Root)[]
        {
            ("傲游浏览器", Path.Combine(localApp, "Maxthon", "User Data")),
            ("Google Chrome", Path.Combine(localApp, "Google", "Chrome", "User Data")),
        };
        var result = new List<SourceProfile>();
        foreach (var (browser, root) in roots)
        {
            if (!Directory.Exists(root)) continue;
            var localState = Path.Combine(root, "Local State");
            if (!File.Exists(localState)) continue;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (name is "System Profile" or "Policy" or "Snapshots" or "Guest Profile") continue;
                if (!File.Exists(Path.Combine(dir, "Preferences"))) continue; // 非 profile 目录（组件目录等）
                var cookiesDb = Path.Combine(dir, "Network", "Cookies");
                if (!File.Exists(cookiesDb)) continue;
                result.Add(new SourceProfile(browser, name, cookiesDb, localState, SafeCountGoogle(cookiesDb)));
            }
        }
        return result;
    }

    /// <summary>读取并解密目标域名（含 Google/YouTube 认证链）的 Cookie。</summary>
    public static List<CookieData> ReadCookies(string cookiesDb, string localStatePath, string domain)
    {
        var key = GetEncryptionKey(localStatePath);
        var list = new List<CookieData>();
        using var conn = OpenReadOnly(cookiesDb);
        // 各 Chromium 版本 cookies 表列名有差异：按实际存在列构建查询，老版本缺列也能读
        var cols = new HashSet<string>();
        using (var p = conn.CreateCommand())
        {
            p.CommandText = "PRAGMA table_info(cookies)";
            using var pr = p.ExecuteReader();
            while (pr.Read()) cols.Add(pr.GetString(1));
        }
        var have = new[]
        {
            "host_key", "name", "value", "encrypted_value", "path",
            "expires_utc", "is_secure", "is_httponly", "has_expires", "samesite", "top_frame_site_key",
        }.Where(cols.Contains).ToList();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT " + string.Join(", ", have) + " FROM cookies";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var host = GetStr(r, r.GetOrdinal("host_key"));
            if (host is null || !IsRelevant(host, domain)) continue;
            // 跳过分区 Cookie（Partitioned）：登录态 Cookie 不带分区键
            var top = have.Contains("top_frame_site_key") ? GetStr(r, r.GetOrdinal("top_frame_site_key")) : null;
            if (!string.IsNullOrEmpty(top)) continue;

            var enc = r.GetFieldValue<byte[]>(r.GetOrdinal("encrypted_value"));
            var valueBytes = enc.Length > 0
                ? DecryptValueBytes(enc, key)
                : (GetStr(r, r.GetOrdinal("value")) is { } v ? Encoding.UTF8.GetBytes(v) : Array.Empty<byte>());
            // 傲游（Maxthon）会在值前预置 SHA256(host_key) 魔数前缀再加密；标准 Chromium（Chrome）没有。
            // 命中才剥离，Chrome 天然不受影响。
            var value = valueBytes.Length > 32 && valueBytes.AsSpan(0, 32).SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(host)))
                ? Encoding.UTF8.GetString(valueBytes, 32, valueBytes.Length - 32)
                : Encoding.UTF8.GetString(valueBytes);
            var hasExpires = !have.Contains("has_expires") || r.GetInt64(r.GetOrdinal("has_expires")) != 0;
            double? expires = null;
            if (hasExpires)
                expires = r.GetInt64(r.GetOrdinal("expires_utc")) / 1_000_000.0 - 11644473600.0; // 1601 微秒 → Unix 秒
            list.Add(new CookieData(
                GetStr(r, r.GetOrdinal("name")) ?? "",
                value,
                host,
                GetStr(r, r.GetOrdinal("path")) ?? "/",
                have.Contains("is_secure") && r.GetInt64(r.GetOrdinal("is_secure")) != 0,
                have.Contains("is_httponly") && r.GetInt64(r.GetOrdinal("is_httponly")) != 0,
                !hasExpires,
                expires,
                have.Contains("samesite") ? (int)r.GetInt64(r.GetOrdinal("samesite")) : -1));
        }
        return list;
    }

    /// <summary>把 Cookie 写入 Nova 的 WebView2 profile（共享 CookieManager）。返回成功条数。</summary>
    public static int Import(BrowserTab tab, IEnumerable<CookieData> cookies)
    {
        var core = tab.CurrentCore;
        if (core == null) return 0;
        var mgr = core.CookieManager;
        var ok = 0;
        foreach (var c in cookies)
        {
            try
            {
                var cookie = mgr.CreateCookie(c.Name, c.Value, c.Domain, c.Path);
                cookie.IsHttpOnly = c.HttpOnly;
                cookie.IsSecure = c.Secure;
                cookie.SameSite = c.SameSite switch
                {
                    0 => CoreWebView2CookieSameSiteKind.None,
                    2 => CoreWebView2CookieSameSiteKind.Strict,
                    _ => CoreWebView2CookieSameSiteKind.Lax,
                };
                if (cookie.SameSite == CoreWebView2CookieSameSiteKind.None && !cookie.IsSecure)
                    cookie.IsSecure = true; // SameSite=None 必须带 Secure，否则 Chromium 拒绝写入
                cookie.Expires = c.Session || c.ExpiresUnix is not { } unix
                    ? DateTime.MinValue                     // 会话 Cookie
                    : DateTimeOffset.FromUnixTimeSeconds((long)unix).UtcDateTime; // Unix 秒 → UTC
                mgr.AddOrUpdateCookie(cookie);
                ok++;
            }
            catch { /* 单条失败（过期/非法值）不影响整体 */ }
        }
        return ok;
    }

    /// <summary>从 URL 提取默认目标域名（去 www.）。</summary>
    public static string? DeriveDomain(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var host = uri.Host;
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        return host.Length == 0 ? null : host;
    }

    // ==================== 内部实现 ====================

    /// <summary>只读打开 Cookie 库（WAL 模式下浏览器运行中也能并发读；被独占锁定时抛异常由调用方提示）。</summary>
    private static SqliteConnection OpenReadOnly(string cookiesDb)
    {
        var conn = new SqliteConnection($"Data Source={cookiesDb};Mode=ReadOnly");
        conn.Open();
        return conn;
    }

    private static string? GetStr(SqliteDataReader r, int ord) => r.IsDBNull(ord) ? null : r.GetString(ord);

    /// <summary>域名相关性：目标域名的精确/子域；目标为 Google/YouTube 时认证链互相关联。</summary>
    private static bool IsRelevant(string host, string domain)
    {
        host = host.TrimStart('.');
        domain = domain.TrimStart('.');
        var isGoogle = host == "google.com" || host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase);
        var isYouTube = host == "youtube.com" || host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase);
        var targetGoogle = domain == "google.com" || domain.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase) ||
                           domain == "youtube.com" || domain.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase);
        if (targetGoogle) return isGoogle || isYouTube;
        return host == domain || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Local State → DPAPI 解出 AES 密钥（标准 Chromium 方案）。</summary>
    private static byte[] GetEncryptionKey(string localStatePath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(localStatePath));
        if (!doc.RootElement.TryGetProperty("os_crypt", out var os) ||
            !os.TryGetProperty("encrypted_key", out var k) || k.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("Local State 缺少 os_crypt.encrypted_key");
        var blob = Convert.FromBase64String(k.GetString()!);
        if (blob.Length > 5 && blob[0] == (byte)'D' && blob[1] == (byte)'P' && blob[2] == (byte)'A' &&
            blob[3] == (byte)'P' && blob[4] == (byte)'I')
            return ProtectedData.Unprotect(blob.AsSpan(5).ToArray(), null, DataProtectionScope.CurrentUser);
        throw new NotSupportedException("不支持的密钥格式（Edge 应用绑定加密无法迁移）");
    }

    /// <summary>Chromium Cookie 值解密：v10 = AES-256-GCM，v1 = AES-128-CBC，其余为明文。返回原始字节。</summary>
    private static byte[] DecryptValueBytes(byte[] data, byte[] key)
    {
        if (data.Length == 0) return Array.Empty<byte>();
        if (data.Length >= 15 && data[0] == (byte)'v' && data[1] == (byte)'1' && data[2] == (byte)'0')
        {
            var nonce = data.AsSpan(3, 12);
            var cipher = data.AsSpan(15, data.Length - 31);
            var tag = data.AsSpan(data.Length - 16);
            var plain = new byte[cipher.Length];
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(nonce, cipher, tag, plain);
            return plain;
        }
        if (data.Length >= 19 && data[0] == (byte)'v' && data[1] == (byte)'1')
        {
            var iv = data.AsSpan(3, 16);
            var cipher = data.AsSpan(19).ToArray();
            using var aes = Aes.Create();
            aes.Key = key.AsSpan(0, 16).ToArray();
            aes.IV = iv.ToArray();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var dec = aes.CreateDecryptor();
            return dec.TransformFinalBlock(cipher, 0, cipher.Length);
        }
        return data; // 明文 Cookie
    }

    /// <summary>统计 profile 里 Google/YouTube 相关 Cookie 数（显示用；被占用时返回 -1）。</summary>
    private static int SafeCountGoogle(string cookiesDb)
    {
        try
        {
            using var conn = OpenReadOnly(cookiesDb);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*) FROM cookies
                WHERE host_key LIKE '%.google.com' OR host_key LIKE '%.youtube.com'
                   OR host_key = 'google.com' OR host_key = 'youtube.com'
                """;
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
        catch { return -1; }
    }
}
