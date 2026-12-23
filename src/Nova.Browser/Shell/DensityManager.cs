using System;
using System.Windows;

namespace Nova.Browser.Shell;

/// <summary>界面密度：compact（键鼠）/ touch（一体机大按钮，触控目标 ≥ 48 DIP）。</summary>
public enum UiDensity { Compact, Touch }

public sealed record DensityChangedEvent(UiDensity Density);

/// <summary>
/// 密度切换：整本换资源字典，XAML 用 DynamicResource 引用 <c>Shell.*</c> 尺寸键即时生效。
/// 字典放在 <c>Shell/</c> 而不是 <c>Theme/</c>：ThemeManager 按 <c>/Theme/</c> 标记整本替换，
/// 两套互不干扰（主题换色、密度换尺寸，可以同时用）。
/// </summary>
public static class DensityManager
{
    private const string Marker = "/Shell/Density.";

    public static UiDensity Current { get; private set; } = UiDensity.Compact;

    /// <summary>启动时按保存的偏好加载密度（默认 compact）。</summary>
    public static void LoadSaved()
    {
        Current = string.Equals(ShellPrefs.Data.Density, "touch", StringComparison.OrdinalIgnoreCase)
            ? UiDensity.Touch
            : UiDensity.Compact;
        Swap();
    }

    /// <summary>切换密度：改状态 → 持久化 → 换字典 → 发事件。</summary>
    public static void Apply(UiDensity density)
    {
        if (density == Current) return;
        Current = density;
        ShellPrefs.Data.Density = density == UiDensity.Touch ? "touch" : "compact";
        ShellPrefs.Save();
        Swap();
        EventBus.Publish(new DensityChangedEvent(density));
    }

    private static void Swap()
    {
        var app = Application.Current;
        if (app is null) return;
        var md = app.Resources.MergedDictionaries;
        for (var i = md.Count - 1; i >= 0; i--)
        {
            if (md[i].Source?.OriginalString.Contains(Marker, StringComparison.OrdinalIgnoreCase) == true)
                md.RemoveAt(i);
        }
        var file = Current == UiDensity.Touch ? "Density.Touch.xaml" : "Density.Compact.xaml";
        md.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Shell/{file}", UriKind.Absolute)
        });
    }
}
