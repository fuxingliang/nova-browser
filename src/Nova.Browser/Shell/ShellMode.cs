using System;

namespace Nova.Browser.Shell;

/// <summary>
/// 外壳形态：浏览（默认启动）/ 教学。
/// Phase 0 只做状态 + 持久化 + 事件；真正切换窗口由 Phase 1 的 Shell 订阅事件完成。
/// </summary>
public enum ShellMode { Browse, Teach }

public sealed record ShellModeChangedEvent(ShellMode Mode, ShellMode Previous);

public static class ShellModeManager
{
    public static ShellMode Current { get; private set; } = ShellMode.Browse;

    /// <summary>启动时按保存的偏好恢复形态（默认浏览）。</summary>
    public static void LoadSaved() => Current = Parse(ShellPrefs.Data.Mode);

    /// <summary>切换形态：改状态 → 持久化 → 发事件（订阅方负责真正换外壳）。</summary>
    public static void Apply(ShellMode mode)
    {
        if (mode == Current) return;
        var prev = Current;
        Current = mode;
        ShellPrefs.Data.Mode = mode == ShellMode.Teach ? "teach" : "browse";
        ShellPrefs.Save();
        EventBus.Publish(new ShellModeChangedEvent(mode, prev));
    }

    /// <summary>在两种形态之间切换，返回切换后的形态。</summary>
    public static ShellMode Toggle()
    {
        var next = Current == ShellMode.Browse ? ShellMode.Teach : ShellMode.Browse;
        Apply(next);
        return next;
    }

    private static ShellMode Parse(string? s)
        => string.Equals(s, "teach", StringComparison.OrdinalIgnoreCase) ? ShellMode.Teach : ShellMode.Browse;
}
