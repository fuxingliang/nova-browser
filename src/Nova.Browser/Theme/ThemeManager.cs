using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>内置主题：深色（默认）/ 浅色 / 科技青蓝 / 潮流紫。</summary>
public enum ThemeId { Dark, Light, Cyan, Purple }

/// <summary>
/// 主题系统：配色全部收敛为资源字典里的 Theme.* 键（XAML 用 DynamicResource 引用，
/// 切换时整本换字典、立即全局生效）。代码里的画刷统一走 Brush()/Color() 取当前主题色。
/// </summary>
public static class ThemeManager
{
    public static ThemeId Current { get; private set; } = ThemeId.Dark;

    /// <summary>主题切换完成（窗口可借此刷新 WebView 底色等）。</summary>
    public static event Action? Changed;

    private static readonly Dictionary<ThemeId, string> Urns = new()
    {
        [ThemeId.Dark] = "Theme/Dark.xaml",
        [ThemeId.Light] = "Theme/Light.xaml",
        [ThemeId.Cyan] = "Theme/Cyan.xaml",
        [ThemeId.Purple] = "Theme/Purple.xaml",
    };

    /// <summary>当前主题的小写名（dark/light/cyan/purple），传给 NTP / 阅读页做配色。</summary>
    public static string Id => Current switch
    {
        ThemeId.Dark => "dark",
        ThemeId.Light => "light",
        ThemeId.Cyan => "cyan",
        _ => "purple",
    };

    /// <summary>切换主题：立即换字典并持久化。选同一主题则不重复操作。</summary>
    public static void Apply(ThemeId id)
    {
        if (Current == id) return;
        Current = id;
        Persist();
        SwapDictionary();
        Changed?.Invoke();
    }

    /// <summary>启动时按保存的设置加载主题（Current 还是默认值，强制换字典）。</summary>
    public static void LoadSaved()
    {
        if (Enum.TryParse<ThemeId>(AppSettings.ThemeId, true, out var id) && id != Current)
            Current = id;
        SwapDictionary();
        Changed?.Invoke();
    }

    private static void Persist()
    {
        AppSettings.ThemeId = Current.ToString();
        AppSettings.Save();
    }

    private static void SwapDictionary()
    {
        var app = Application.Current;
        if (app == null) return;
        var md = app.Resources.MergedDictionaries;
        for (var i = md.Count - 1; i >= 0; i--)
        {
            if (md[i].Source?.OriginalString.Contains("/Theme/", StringComparison.OrdinalIgnoreCase) == true)
                md.RemoveAt(i);
        }
        md.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/{Urns[Current]}", UriKind.Absolute)
        });
    }

    /// <summary>当前主题的画刷（key 如 "Bg" / "Panel" / "Accent"，对应 Theme.Bg 等）。</summary>
    public static SolidColorBrush Brush(string key)
        => Application.Current.Resources[$"Theme.{key}"] as SolidColorBrush ?? Brushes.Transparent;

    /// <summary>当前主题的颜色。</summary>
    public static Color Color(string key)
        => Brush(key).Color;

    /// <summary>WebView2 的 DefaultBackgroundColor 用的是 System.Drawing.Color，单独转换。</summary>
    public static System.Drawing.Color DrawingColor(string key)
    {
        var c = Color(key);
        return System.Drawing.Color.FromArgb(c.A, c.R, c.G, c.B);
    }
}
