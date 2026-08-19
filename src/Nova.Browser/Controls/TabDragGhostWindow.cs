using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Nova.Browser.Controls;

/// <summary>
/// 跨窗口拖拽的幽灵卡片窗口（Maxthon 式"标签拖出 → 新窗口"）：顶层小窗口 + 鼠标穿透，
/// 卡片视觉由它跟随鼠标跨越窗口边界。不抢焦点、不占任务栏 / Alt+Tab。
/// 拖出源窗口标签栏后浮现"新建窗口"徽标；松手时原地淡出。
/// </summary>
internal sealed class TabDragGhostWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x00000020;  // 点击穿透
    private const long WS_EX_NOACTIVATE = 0x08000000;   // 不抢焦点
    private const long WS_EX_TOOLWINDOW = 0x00000080;   // 不进 Alt+Tab

    private readonly Border _badge;

    public TabDragGhostWindow(Grid cardVisual)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = null;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Focusable = false;

        var root = new StackPanel { IsHitTestVisible = false };
        root.Children.Add(cardVisual);
        // "新建窗口"徽标：标签被拖出标签栏时浮现，提示松手将新开窗口
        _badge = new Border
        {
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 4, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = ThemeManager.Brush("Hover"),
            BorderBrush = ThemeManager.Brush("Accent"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Child = new TextBlock
            {
                Text = "新建窗口",
                Foreground = ThemeManager.Brush("Link"),
                FontSize = 11,
                Padding = new Thickness(8, 2, 8, 2)
            }
        };
        root.Children.Add(_badge);
        Content = root;
        SizeToContent = SizeToContent.WidthAndHeight;
    }

    public void ShowGhost()
    {
        SourceInitialized += (_, _) => MakeClickThrough();
        Show();
    }

    /// <summary>鼠标穿透：点击 / 悬停直接透过幽灵窗口，不挡任何窗口的操作。</summary>
    private void MakeClickThrough()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)(ex | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
    }

    /// <summary>移到鼠标位置（屏幕 DIP，水平居中于光标、垂直略抬）。</summary>
    public void MoveTo(double screenDipX, double screenDipY)
    {
        if (!IsVisible) return;
        Left = screenDipX - ActualWidth / 2;
        Top = screenDipY - ActualHeight / 2 - 2;
    }

    public void ShowBadge(bool show) => _badge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>松手：原地淡出消失（不飞回槽位——飞行动画会把卡片"飘"到标签栏顶部，与刚恢复的真卡片叠成两个卡片）。</summary>
    public void FadeAndClose()
    {
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(150));
        fade.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// "扔"标签：卡片从当前位置飞向目标槽位（参数是最终窗口 Left/Top，屏幕 DIP），
    /// 落地前淡出，动画结束执行 onLanded（仅执行一次）。飞行期间不拦截任何输入（穿透窗口）。
    /// </summary>
    public void FlyToAndLand(double landLeftDip, double landTopDip, Action onLanded)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var flyX = new DoubleAnimation(landLeftDip, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
        var flyY = new DoubleAnimation(landTopDip, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(120)) { BeginTime = TimeSpan.FromMilliseconds(240) };
        var done = false;
        fade.Completed += (_, _) =>
        {
            if (done) return;
            done = true;
            Close();
            onLanded();
        };
        BeginAnimation(LeftProperty, flyX);
        BeginAnimation(TopProperty, flyY);
        BeginAnimation(OpacityProperty, fade);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);
}
