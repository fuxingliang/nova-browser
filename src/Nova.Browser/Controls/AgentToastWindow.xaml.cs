using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Nova.Browser.Controls;

/// <summary>
/// 课件助手的 Windows 通知条：独立置顶小窗，固定在主屏右下角（与系统通知同位置）。
/// 任务完成 / 需要老师做决定时，如果调用者窗口已最小化或不在前台，就弹出这条通知；
/// 20 秒后自动淡出（鼠标悬停暂停计时）；点击通知会把调用者窗口还原到前台并定位到对应卡片。
/// 独立窗口而不放在主窗口里：窗口最小化后 WPF 内部元素不可见，且 WebView2 有 airspace 限制。
/// </summary>
public partial class AgentToastWindow : Window
{
    private const int AutoCloseSeconds = 20;
    private static readonly Rect WorkArea = SystemParameters.WorkArea; // 主屏工作区（DIP）

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly Stopwatch _clock = new();
    private Action? _onClick;
    private Window? _owner;
    private bool _hovered;
    private bool _closing;

    public AgentToastWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        MouseEnter += (_, _) => _hovered = true;   // 悬停暂停自动关闭
        MouseLeave += (_, _) => _hovered = false;
        Closed += OnClosed;
    }

    /// <summary>绑定调用者窗口：老师自己切回窗口时自动收起通知。</summary>
    public void AttachOwner(Window owner)
    {
        _owner = owner;
        owner.Activated += Owner_Returned;
        owner.StateChanged += Owner_Returned;
    }

    /// <summary>
    /// 显示通知。<paramref name="kind"/> 决定图标底色：done=完成（蓝）、decision=需决策（琥珀）、error=出错（红）。
    /// </summary>
    public void ShowNotice(string title, string message, string glyph, string hint, string kind, Action onClick)
    {
        TitleText.Text = title;
        MessageText.Text = message;
        IconGlyph.Text = glyph;
        HintText.Text = hint;
        _onClick = onClick;
        IconBadge.Background = new SolidColorBrush(kind switch
        {
            "decision" => Color.FromRgb(0xB7, 0x79, 0x1F),
            "error" => Color.FromRgb(0xA3, 0x3A, 0x3A),
            _ => Color.FromRgb(0x2E, 0x5E, 0x8F),
        });
        Opacity = 0;
        Show();
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        _clock.Restart();
        _timer.Start();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Left = WorkArea.Right - Width - 4;
        Top = WorkArea.Bottom - Height - 4;
    }

    private void Owner_Returned(object? sender, EventArgs e)
    {
        // 窗口被还原 / 老师切回该窗口：通知任务已完成它的提示使命
        if (_owner is not null && _owner.WindowState != WindowState.Minimized)
            Dismiss();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_hovered || _closing) return;
        if (_clock.Elapsed.TotalSeconds >= AutoCloseSeconds) Dismiss();
    }

    private void Card_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_closing) return;
        e.Handled = true;
        var click = _onClick;
        _onClick = null;
        try { click?.Invoke(); } catch { /* 还原失败不影响关闭通知 */ }
        Dismiss();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Dismiss();
    }

    public void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        _timer.Stop();
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(200));
        fade.Completed += (_, _) =>
        {
            try { Close(); } catch { /* 已关闭 */ }
        };
        BeginAnimation(OpacityProperty, fade);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _timer.Stop();
        _clock.Stop();
        if (_owner is not null)
        {
            _owner.Activated -= Owner_Returned;
            _owner.StateChanged -= Owner_Returned;
            _owner = null;
        }
    }
}
