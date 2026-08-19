using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>备份文件的负载结构。</summary>
public sealed class BackupData
{
    public int Version { get; set; } = 1;
    public DateTime ExportedAt { get; set; }
    public SettingsSnapshot Settings { get; set; } = new();
    public List<NtpCard> NtpCards { get; set; } = new();
    public List<BookmarkFolder> Bookmarks { get; set; } = new();
}

/// <summary>AppSettings 的完整快照（导出/导入用）。</summary>
public sealed class SettingsSnapshot
{
    public string HomePage { get; set; } = "https://www.bing.com";
    public string SearchEngineId { get; set; } = "bing";
    public bool AdBlockEnabled { get; set; } = true;
    public bool BackgroundThrottleEnabled { get; set; } = true;
    public string ThemeId { get; set; } = "Dark";
    public int MaxPageWidth { get; set; }
    public int PageFontSize { get; set; } = 16;
    public int MinPageFontSize { get; set; }
    public string PageFontFamily { get; set; } = "";
    public string DownloadFolder { get; set; } = "";
}

/// <summary>
/// 本地数据备份：设置 + NTP 卡片打包成一个 AES-256 加密的 .nova 文件，
/// 用户自行放到网盘/设备间同步，零服务器成本、无隐私风险。
/// </summary>
public static class DataBackup
{
    private const int SaltSize = 16;

    public static async Task ExportAsync(string filePath, string password)
    {
        var data = new BackupData
        {
            ExportedAt = DateTime.Now,
            Settings = new SettingsSnapshot
            {
                HomePage = AppSettings.HomePage,
                SearchEngineId = AppSettings.SearchEngineId,
                AdBlockEnabled = AppSettings.AdBlockEnabled,
                BackgroundThrottleEnabled = AppSettings.BackgroundThrottleEnabled,
                ThemeId = AppSettings.ThemeId,
                MaxPageWidth = AppSettings.MaxPageWidth,
                PageFontSize = AppSettings.PageFontSize,
                MinPageFontSize = AppSettings.MinPageFontSize,
                PageFontFamily = AppSettings.PageFontFamily,
                DownloadFolder = AppSettings.DownloadFolder,
            },
            NtpCards = NtpCards.All,
            Bookmarks = Bookmarks.Clone(),
        };
        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllBytesAsync(filePath, Encrypt(json, password));
    }

    /// <summary>导入备份。密码错误返回 false + 错误信息。</summary>
    public static async Task<(bool Ok, string Error)> ImportAsync(string filePath, string password)
    {
        try
        {
            var json = Decrypt(await File.ReadAllBytesAsync(filePath), password);
            var data = JsonSerializer.Deserialize<BackupData>(json);
            if (data == null || data.Settings == null)
                return (false, "备份文件格式不正确");
            if (data.Version > 1)
                return (false, "备份来自更高版本，暂不支持导入");

            // 应用设置（主题等即时项走 ThemeManager / 各标签实时广播）
            var s = data.Settings;
            AppSettings.HomePage = string.IsNullOrWhiteSpace(s.HomePage) ? AppSettings.HomePage : s.HomePage;
            AppSettings.SearchEngineId = string.IsNullOrWhiteSpace(s.SearchEngineId) ? AppSettings.SearchEngineId : s.SearchEngineId;
            AppSettings.AdBlockEnabled = s.AdBlockEnabled;
            AppSettings.BackgroundThrottleEnabled = s.BackgroundThrottleEnabled;
            AppSettings.ThemeId = string.IsNullOrWhiteSpace(s.ThemeId) ? AppSettings.ThemeId : s.ThemeId;
            AppSettings.MaxPageWidth = Math.Max(0, s.MaxPageWidth);
            AppSettings.PageFontSize = Math.Clamp(s.PageFontSize, 0, 40);
            AppSettings.MinPageFontSize = Math.Clamp(s.MinPageFontSize, 0, 40);
            AppSettings.PageFontFamily = s.PageFontFamily ?? "";
            AppSettings.DownloadFolder = s.DownloadFolder ?? "";
            AppSettings.Save();

            if (data.NtpCards is { Count: > 0 })
                NtpCards.Save(data.NtpCards);

            if (data.Bookmarks is { Count: > 0 })
                Bookmarks.Save(data.Bookmarks);

            // 让运行中的窗口立即生效
            if (Enum.TryParse<ThemeId>(AppSettings.ThemeId, true, out var themeId))
                ThemeManager.Apply(themeId);
            foreach (var w in MainWindow.AllWindows)
                foreach (var tab in w.AllTabs())
                {
                    _ = tab.View.ApplyAdBlockSettingAsync();
                    _ = tab.View.ApplyPagePrefsAsync();
                }
            return (true, "");
        }
        catch (CryptographicException)
        {
            return (false, "密码错误，无法解密备份");
        }
        catch (Exception ex)
        {
            return (false, "导入失败：" + ex.Message);
        }
    }

    private static byte[] Encrypt(string plain, string password)
    {
        using var aes = Aes.Create();
        aes.KeySize = 256;
        using var derive = new Rfc2898DeriveBytes(password, SaltSize, 100_000, HashAlgorithmName.SHA256);
        aes.Key = derive.GetBytes(32);
        aes.IV = derive.GetBytes(16);
        using var ms = new MemoryStream();
        ms.Write(derive.Salt, 0, derive.Salt.Length);
        ms.Write(aes.IV, 0, aes.IV.Length);
        using (var cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write, leaveOpen: true))
        using (var sw = new StreamWriter(cs, new UTF8Encoding(false)))
        {
            sw.Write(plain);
        }
        return ms.ToArray();
    }

    private static string Decrypt(byte[] data, string password)
    {
        using var aes = Aes.Create();
        aes.KeySize = 256;
        var salt = data.AsSpan(0, SaltSize).ToArray();
        aes.IV = data.AsSpan(SaltSize, 16).ToArray();
        using var derive = new Rfc2898DeriveBytes(password, salt, 100_000, HashAlgorithmName.SHA256);
        aes.Key = derive.GetBytes(32);
        using var ms = new MemoryStream(data, SaltSize + 16, data.Length - SaltSize - 16);
        using var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Read);
        using var sr = new StreamReader(cs, new UTF8Encoding(false));
        return sr.ReadToEnd();
    }
}
