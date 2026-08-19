using System;
using System.Collections.Generic;
using System.Windows;

namespace Nova.Browser;

/// <summary>界面语言：简体中文（默认）/ 英语。</summary>
public enum LocaleId { ZhCn, EnUs }

/// <summary>
/// 本地化系统：文案全部收敛为资源字典里的 Str.* 键（XAML 用 DynamicResource 引用，
/// 切换时整本换字典、立即全局生效），与 ThemeManager 同一范式。代码里用 Get/Format 取文本。
/// </summary>
public static class LocaleManager
{
    public static LocaleId Current { get; private set; } = LocaleId.ZhCn;

    /// <summary>语言切换完成（窗口可借此刷新代码里动态设置的文本）。</summary>
    public static event Action? Changed;

    private static readonly Dictionary<LocaleId, string> Urns = new()
    {
        [LocaleId.ZhCn] = "Localization/Strings.zh-CN.xaml",
        [LocaleId.EnUs] = "Localization/Strings.en-US.xaml",
    };

    /// <summary>语言短码（传给 NTP / 阅读页做文案切换）：zh / en。</summary>
    public static string Code => Current == LocaleId.EnUs ? "en" : "zh";

    /// <summary>切换语言：立即换字典并持久化。选同一语言则不重复操作。</summary>
    public static void Apply(LocaleId id)
    {
        if (Current == id) return;
        Current = id;
        Persist();
        SwapDictionary();
        Changed?.Invoke();
    }

    /// <summary>启动时按保存的设置加载语言（Current 还是默认值，强制换字典）。</summary>
    public static void LoadSaved()
    {
        if (Enum.TryParse<LocaleId>(AppSettings.Language, true, out var id) && id != Current)
            Current = id;
        SwapDictionary();
        Changed?.Invoke();
    }

    /// <summary>取当前语言文本；找不到键返回键名本身（便于排查漏翻）。</summary>
    public static string Get(string key)
        => Application.Current?.Resources[key] as string ?? key;

    /// <summary>取当前语言文本并做 {0}/{1}… 格式化。</summary>
    public static string Format(string key, params object[] args)
        => string.Format(Get(key), args);

    private static void Persist()
    {
        AppSettings.Language = Current.ToString();
        AppSettings.Save();
    }

    private static void SwapDictionary()
    {
        var app = Application.Current;
        if (app == null) return;
        var md = app.Resources.MergedDictionaries;
        for (var i = md.Count - 1; i >= 0; i--)
        {
            if (md[i].Source?.OriginalString.Contains("/Localization/", StringComparison.OrdinalIgnoreCase) == true)
                md.RemoveAt(i);
        }
        md.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/{Urns[Current]}", UriKind.Absolute)
        });
    }
}

/// <summary>LocaleManager 取词便捷别名：代码里取当前语言文本用 Locale.Get / Locale.Format。</summary>
public static class Locale
{
    public static string Get(string key) => LocaleManager.Get(key);
    public static string Format(string key, params object[] args) => LocaleManager.Format(key, args);
}
