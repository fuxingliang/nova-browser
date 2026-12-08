using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Nova.Browser.Recording;

/// <summary>
/// 录屏结果通知条（独立置顶小窗，出现在主屏右下角，与 Windows 通知位置一致）。
/// 为什么不用主窗口里的 Popup：F2 是**全局热键**，录屏往往在别的软件前台时发起，
/// 结束后 Nova 可能仍在后台——只有独立置顶窗口才能保证用户一定看得到结果；
/// 同时也避开 WebView2 的空域（airspace）问题。
/// 展示"存到哪了"的完整信息（文件名 / 时长 / 分辨率 / 大小 / 目录）+ 一键打开，12 秒后淡出（悬停暂停）。
/// </summary>
internal sealed class RecordingToastWindow : Window
{
    private const int AutoCloseSeconds = 12;
    private static readonly Rect WorkArea = SystemParameters.WorkArea; // 主屏工作区（DIP）：通知固定出现在主屏
    private static RecordingToastWindow? _current; // 同一时刻只保留一条通知，新通知顶掉旧的

    private readonly DispatcherTimer _timer;
    private readonly string? _filePath;
    private bool _closing;

    private RecordingToastWindow(string title, string line1, string line2, string? detailPath, string? filePath,
        string? notice = null)
    {
        _filePath = filePath;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = null;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        MaxWidth = 460;

        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xEC, 0xF2))
        });
        if (line1.Length > 0)
            body.Children.Add(new TextBlock
            {
                Text = line1,
                FontSize = 12,
                Margin = new Thickness(0, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(0xC7, 0xD0, 0xDA))
            });
        if (line2.Length > 0)
            body.Children.Add(new TextBlock
            {
                Text = line2,
                FontSize = 12,
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA0))
            });
        if (!string.IsNullOrEmpty(detailPath))
            body.Children.Add(new TextBlock
            {
                Text = detailPath,
                FontSize = 11,
                Margin = new Thickness(0, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA0))
            });

        if (!string.IsNullOrEmpty(notice))
            body.Children.Add(new TextBlock
            {
                Text = notice,
                FontSize = 11,
                Margin = new Thickness(0, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0xA0, 0x30))
            });

        if (filePath != null)
        {
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 10, 0, 0)
            };
            actions.Children.Add(MakeActionButton(Locale.Get("Str.RecordOpenVideo"), () => OpenFile(filePath)));
            actions.Children.Add(MakeActionButton(Locale.Get("Str.RecordOpenFolder"), () => OpenFolder(filePath)));
            body.Children.Add(actions);
        }

        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x17, 0x1D, 0x24)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x46, 0x50, 0x5E)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            Child = body,
            Cursor = Cursors.Arrow
        };

        // 定时器先建：下面的事件处理器要用到它（也避免"读未赋值字段"的空引用分析告警）
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(AutoCloseSeconds) };
        _timer.Tick += (_, _) => FadeAndClose();

        Loaded += (_, _) => PlaceBottomRight();
        MouseEnter += (_, _) => _timer.Stop();                       // 鼠标悬停：暂停自动关闭，方便点按钮
        MouseLeave += (_, _) => { if (!_closing) _timer.Start(); };
    }

    /// <summary>保存成功通知：展示文件名 / 时长 / 分辨率 / 大小 / 音轨 / 所在目录，并可一键打开。</summary>
    /// <param name="notice">附加说明（例如麦克风未能录入的原因），为空则不显示。</param>
    public static void ShowSaved(string path, TimeSpan duration, int width, int height, long bytes,
        bool autoSaved, bool hasAudio, bool hasMic = false, string? notice = null)
    {
        var name = Path.GetFileName(path);
        var dir = Path.GetDirectoryName(path) ?? "";
        var audioLabel = Locale.Get(hasAudio
            ? (hasMic ? "Str.RecordAudioBoth" : "Str.RecordAudioSystem")
            : (hasMic ? "Str.RecordAudioMic" : "Str.RecordAudioNone"));
        var line1 = string.Format(Locale.Get("Str.RecordDetailFormat"),
            FormatDuration(duration), $"{width}×{height}", FormatBytes(bytes), audioLabel);
        var line2 = string.Format(Locale.Get("Str.RecordSavedTo"), dir);
        Show(new RecordingToastWindow(
            Locale.Get(autoSaved ? "Str.RecordSavedAuto" : "Str.RecordSaved"), name, line1, line2, path, notice));
    }

    /// <summary>提示类通知（已放弃 / 未保存等）。</summary>
    public static void ShowInfo(string title, string detail)
        => Show(new RecordingToastWindow(title, detail, "", null, null));

    /// <summary>失败通知（编码 / 写盘错误），附原始错误便于排查。</summary>
    public static void ShowError(string title, string detail)
        => Show(new RecordingToastWindow(title, detail, "", null, null));

    private static void Show(RecordingToastWindow toast)
    {
        _current?.FadeAndClose(); // 顶掉上一条，避免堆叠
        _current = toast;
        toast.Show();
        toast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        toast._timer.Start();
    }

    private void PlaceBottomRight()
    {
        var w = ActualWidth > 0 ? ActualWidth : 380;
        var h = ActualHeight > 0 ? ActualHeight : 120;
        Left = WorkArea.Right - w - 16;
        Top = WorkArea.Bottom - h - 16;
    }

    private void FadeAndClose()
    {
        if (_closing) return;
        _closing = true;
        _timer.Stop();
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(260));
        fade.Completed += (_, _) =>
        {
            if (ReferenceEquals(_current, this)) _current = null;
            try { Close(); } catch { /* 已关闭 */ }
        };
        BeginAnimation(OpacityProperty, fade);
    }

    private static void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { /* 文件被移动/无关联播放器时忽略 */ }
    }

    private static void OpenFolder(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch { /* 资源管理器不可用时忽略 */ }
    }

    private static Button MakeActionButton(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Height = 26,
            MinWidth = 76,
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 12,
            Background = new SolidColorBrush(Color.FromRgb(0x2E, 0x5E, 0x8F)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    /// <summary>时长文本：1 小时以内 mm:ss，超过 hh:mm:ss。</summary>
    private static string FormatDuration(TimeSpan d)
        => d.TotalHours >= 1 ? d.ToString(@"hh\:mm\:ss") : d.ToString(@"mm\:ss");

    /// <summary>文件大小：B / KB / MB / GB（保留一位小数，便于一眼估算）。</summary>
    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.0") + " MB";
        return (bytes / 1024.0 / 1024 / 1024).ToString("0.00") + " GB";
    }
}
