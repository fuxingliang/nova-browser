using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Nova.Browser.Controls;

namespace Nova.Browser.Recording;

/// <summary>
/// 录制中的悬浮控制条：计时 / 分辨率 / 暂停继续 / 停止保存 / 放弃录制。
/// 业界标准做法：
/// - 无边框、置顶、不抢焦点（ShowActivated=false）：录制期间用户可继续操作被录的窗口；
/// - 分层窗口（AllowsTransparency），可拖动（按住控制条任意空白处），默认贴在录制区域正下方，下方放不下自动翻到上方；
/// - 结束走 <see cref="ScreenRecorder"/> 的异步 Finalize，停止后本窗口保持"正在保存…"直到
///   主流程（保存/提示）完成后由外部关闭。
/// </summary>
internal sealed class RecordingControlBarWindow : Window
{
    private readonly ScreenRecorder _recorder;
    private readonly DispatcherTimer _timer;
    private readonly Ellipse _dot;
    private readonly TextBlock _state;
    private readonly TextBlock _time;
    private readonly TextBlock _info;
    private readonly ToolButton _pause;
    private readonly ToolButton _stop;
    private readonly ToolButton _discard;
    private readonly double _regionX, _regionY, _regionW, _regionH;

    private bool _blink;
    private bool _unsubscribed;

    /// <summary>控制条已请求结束（停止/放弃已点击或已保存），防重复点击。</summary>
    public bool StopRequested { get; private set; }

    public RecordingControlBarWindow(ScreenRecorder recorder,
        double dipX, double dipY, double dipW, double dipH)
    {
        _recorder = recorder;
        _regionX = dipX;
        _regionY = dipY;
        _regionW = dipW;
        _regionH = dipH;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = null;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;

        _dot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30)),
            VerticalAlignment = VerticalAlignment.Center
        };
        _state = new TextBlock
        {
            Text = Locale.Get("Str.RecordRecording"),
            FontSize = 12,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xEC, 0xF2))
        };
        _time = new TextBlock
        {
            Text = "00:00:00",
            FontFamily = new FontFamily("Consolas, Segoe UI"),
            FontSize = 15,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0xB4, 0xF8))
        };
        _info = new TextBlock
        {
            Text = $"{recorder.Width}×{recorder.Height} · {recorder.Fps}fps",
            FontSize = 11,
            Margin = new Thickness(12, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA0))
        };
        _pause = MakeButton("\uE769", Locale.Get("Str.RecordPause"), Locale.Get("Str.RecordPauseTip"), TogglePause);
        _stop = MakeButton("\uE71A", Locale.Get("Str.RecordStop"), Locale.Get("Str.RecordStopTip"), () => Finish(save: true));
        _discard = MakeButton("\uE711", Locale.Get("Str.RecordDiscard"), Locale.Get("Str.RecordDiscardTip"), () => Finish(save: false));

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 6, 6, 6) };
        row.Children.Add(_dot);
        row.Children.Add(_state);
        row.Children.Add(_time);
        row.Children.Add(_info);
        row.Children.Add(new Rectangle
        {
            Width = 1,
            Height = 18,
            Margin = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush(Color.FromRgb(0x46, 0x50, 0x5E))
        });
        row.Children.Add(_pause.Button);
        row.Children.Add(_stop.Button);
        row.Children.Add(_discard.Button);
        row.Children.Add(new TextBlock
        {
            Text = Locale.Get("Str.RecordHotkeyHint"),
            FontSize = 11,
            Margin = new Thickness(6, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA0))
        });

        var frame = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x17, 0x1D, 0x24)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x46, 0x50, 0x5E)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = row,
            ToolTip = Locale.Get("Str.RecordDragTip")
        };
        // 按住控制条空白处即可拖动；落在按钮上的按下不拖窗（否则点"暂停"会变成拖窗）
        frame.MouseLeftButtonDown += (_, e) =>
        {
            if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
            try { DragMove(); } catch { /* 未按下左键等情况忽略 */ }
        };
        Content = frame;

        Loaded += (_, _) => Reposition();
        SourceInitialized += (_, _) => ExcludeFromCapture();
        _recorder.StateChanged += OnStateChanged;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += OnTick;
        _timer.Start();
    }

    /// <summary>贴在录制区域正下方；下方空间不足则翻到上方，横向夹取在虚拟屏幕内。</summary>
    private void Reposition()
    {
        var w = ActualWidth > 0 ? ActualWidth : 360;
        var h = ActualHeight > 0 ? ActualHeight : 40;
        var left = _regionX + _regionW / 2 - w / 2;
        var top = _regionY + _regionH + 8;
        var vTop = SystemParameters.VirtualScreenTop;
        var vBottom = vTop + SystemParameters.VirtualScreenHeight;
        if (top + h > vBottom - 4)
        {
            var above = _regionY - h - 8;
            top = above >= vTop + 4 ? above : Math.Max(vTop + 4, vBottom - h - 4);
        }
        var vLeft = SystemParameters.VirtualScreenLeft;
        var vRight = vLeft + SystemParameters.VirtualScreenWidth;
        Left = Math.Max(vLeft + 4, Math.Min(left, vRight - w - 4));
        Top = top;
    }

    /// <summary>
    /// 让控制条对屏幕截取"隐形"：录屏引擎带 CAPTUREBLT（为了让截图贴图入镜，会连分层窗口一起拍），
    /// 全屏录制时控制条正落在录制区内，不加这个排除就会出现在成片里。
    /// WDA_EXCLUDEFROMCAPTURE = 只在显示器上显示，任何截屏/录屏 API 都读不到它。
    /// </summary>
    private void ExcludeFromCapture()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) _ = SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
    }

    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_recorder.IsRunning && StopRequested) return;
        _time.Text = _recorder.Elapsed.ToString(@"hh\:mm\:ss");
        _blink = !_blink;
        // 录制中红点呼吸闪烁；暂停时暗显，一眼看出没在录
        _dot.Opacity = _recorder.IsPaused ? 0.2 : (_blink ? 1.0 : 0.35);
    }

    /// <summary>状态变化（暂停/继续）——立即刷新按钮与文字，不等定时器轮询。</summary>
    private void OnStateChanged() => Dispatcher.BeginInvoke(new Action(() =>
    {
        var paused = _recorder.IsPaused;
        _pause.Glyph.Text = paused ? "\uE768" : "\uE769";
        _pause.Label.Text = paused ? Locale.Get("Str.RecordResume") : Locale.Get("Str.RecordPause");
        _state.Text = paused ? Locale.Get("Str.RecordPaused") : Locale.Get("Str.RecordRecording");
        _dot.Opacity = paused ? 0.2 : 1.0;
    }));

    private void TogglePause()
    {
        if (StopRequested) return;
        _recorder.TogglePause();
    }

    /// <summary>请求结束录制并切到"正在保存…"外观（窗口由主流程收尾后关闭）。</summary>
    public void Finish(bool save)
    {
        if (StopRequested) return;
        StopRequested = true;
        _timer.Stop();
        _state.Text = Locale.Get("Str.RecordSaving");
        _dot.Opacity = 0.2;
        _pause.Button.IsEnabled = false;
        _stop.Button.IsEnabled = false;
        _discard.Button.IsEnabled = false;
        if (save) _recorder.Stop();
        else _recorder.Cancel();
    }

    /// <summary>结束收尾：解除事件订阅并关闭窗口（主流程调用）。</summary>
    public void CloseSafe()
    {
        if (!_unsubscribed)
        {
            _unsubscribed = true;
            _recorder.StateChanged -= OnStateChanged;
        }
        _timer.Stop();
        try { Close(); } catch { /* 已关闭 */ }
    }

    /// <summary>原始命中对象是否位于某个按钮内部（视觉树向上找 ButtonBase）。</summary>
    private static bool IsInsideButton(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is ButtonBase) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    // ==================== 控件构造 ====================

    private sealed record ToolButton(ToggleButton Button, TextBlock Glyph, TextBlock Label);

    /// <summary>控制条按钮：图标 + 文字（深色圆角，复用截图/贴图工具条同款模板）。</summary>
    private static ToolButton MakeButton(string glyph, string text, string tip, Action onClick)
    {
        var glyphText = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(glyphText);
        row.Children.Add(label);

        var btn = new ToggleButton
        {
            Content = row,
            ToolTip = tip,
            Height = 26,
            Margin = new Thickness(1),
            Padding = new Thickness(8, 0, 8, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x1D, 0x24, 0x2C)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xC7, 0xD0, 0xDA)),
            Cursor = Cursors.Hand,
            Template = PostitWindow.ToolButtonTemplate()
        };
        btn.Click += (_, _) => { btn.IsChecked = false; onClick(); };
        return new ToolButton(btn, glyphText, label);
    }
}
