using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Nova.Browser.Recording;

/// <summary>
/// 录制中的区域边框（业界常见做法：把"正在录制的范围"可视化，避免用户误以为录了别处）。
/// 两个关键设计，保证成片画面绝对干净：
/// 1) 边框画在**录制区域之外**（窗口按区域向外扩 <see cref="Edge"/> 像素），
///    即使录屏引擎把本窗口拍进去也不会污染画面；
/// 2) 窗口是分层（AllowsTransparency）+ WS_EX_TRANSPARENT 的点击穿透窗，
///    录制期间用户在区域内的任何点击/悬停都会透过它落到真正的目标程序上。
/// 不抢焦点、不进 Alt+Tab：录制时用户还能照常操作被录的软件。
/// </summary>
internal sealed class RecordingFrameWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x00000020; // 点击穿透
    private const long WS_EX_NOACTIVATE = 0x08000000;  // 不抢焦点
    private const long WS_EX_TOOLWINDOW = 0x00000080;  // 不进 Alt+Tab

    /// <summary>边框宽度（DIP）：整体绘在录制区域外侧，故不会出现在录像里。</summary>
    private const double Edge = 3;

    public RecordingFrameWindow(double dipX, double dipY, double dipW, double dipH)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = null;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Focusable = false;

        Left = dipX - Edge;
        Top = dipY - Edge;
        Width = dipW + Edge * 2;
        Height = dipH + Edge * 2;

        Content = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30)),
            BorderThickness = new Thickness(Edge),
            IsHitTestVisible = false
        };

        SourceInitialized += (_, _) => MakeClickThrough();
    }

    /// <summary>鼠标穿透：录制期间区域内的操作照常传给目标程序（本窗口只为"画一圈红框"）。</summary>
    private void MakeClickThrough()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)(ex | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);
}
