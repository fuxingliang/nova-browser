using System;

namespace Nova.Browser.Controls;

/// <summary>
/// 助手侧栏宽度的预设换算（一体机触屏不方便拖 4px 分隔条时，用面板顶栏「⇔」菜单选宽度）。
/// </summary>
public static class AgentPanelLayout
{
    public const double Narrow = 360;
    public const double Normal = 460;
    public const double Wide = 640;

    /// <summary>把预设动作换算成宽度像素；返回 0 表示该动作不设宽度（如 collapse，由宿主决定收起 / 展开）。</summary>
    public static double ResolveWidth(string? action, double windowWidth, double fallback = Normal)
    {
        var win = windowWidth > 0 ? windowWidth : 1280;
        double w = (action ?? "").Trim().ToLowerInvariant() switch
        {
            "narrow" => Narrow,
            "normal" => Normal,
            "wide" => Wide,
            "half" => Math.Max(460, win * 0.5),
            "reset" => fallback,
            _ => 0,
        };
        if (w <= 0) return 0;
        return ClampWidth(w, win);
    }

    /// <summary>宽度限制：至少 300，且给左侧内容留约 420 像素，避免撑爆窗口。</summary>
    public static double ClampWidth(double width, double windowWidth)
    {
        var win = windowWidth > 0 ? windowWidth : 1280;
        var max = Math.Max(320, win - 420);
        return Math.Round(Math.Clamp(width, 300, max));
    }
}
