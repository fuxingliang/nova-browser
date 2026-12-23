using System;

namespace Nova.Browser.Desktop;

/// <summary>桌面操控用的矩形（单位：像素；ScreenRect 用屏幕物理像素，Rect 用模型画布像素）。</summary>
public readonly record struct DesktopRect(double X, double Y, double W, double H)
{
    public double Right => X + W;
    public double Bottom => Y + H;
    public double CenterX => X + W / 2;
    public double CenterY => Y + H / 2;

    public bool Contains(double px, double py)
        => px >= X && px <= Right && py >= Y && py <= Bottom;
}

/// <summary>一个可点击的界面控件（来自 UIA，用于编号选择与引导标示）。</summary>
public sealed class DesktopCandidate
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string AutomationId { get; set; } = "";
    /// <summary>相对模型画布（截图）的像素矩形。</summary>
    public DesktopRect Rect { get; set; }
    /// <summary>屏幕物理像素矩形（浮层高亮用）。</summary>
    public DesktopRect ScreenRect { get; set; }
}

/// <summary>一次窗口截图：模型画布可能按比例缩小，保留物理尺寸与屏幕原点用于坐标换算。</summary>
public sealed class DesktopScreenFrame
{
    public byte[] Png { get; init; } = [];
    public int Width { get; init; }
    public int Height { get; init; }
    public int PhysicalWidth { get; init; }
    public int PhysicalHeight { get; init; }
    public int ScreenX { get; init; }
    public int ScreenY { get; init; }
    public IntPtr WindowHandle { get; init; }
    public string WindowTitle { get; init; } = "";

    public double ScaleX => PhysicalWidth > 0 ? (double)Width / PhysicalWidth : 1;
    public double ScaleY => PhysicalHeight > 0 ? (double)Height / PhysicalHeight : 1;
}
