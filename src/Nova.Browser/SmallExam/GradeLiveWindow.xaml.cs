using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Nova.Browser;

/// <summary>
/// 「阅卷直播」小窗口：把当前答卷的整页图铺在扫描区，题框随判分逐一点亮，
/// 一条激光线在页面上上下扫描；底部流水显示最近完成的「姓名 + 得分 + 用时」。
/// 可拖动缩放、可收起成一条标题栏；纯界面，不参与判分逻辑。
/// </summary>
public partial class GradeLiveWindow : Window
{
    private readonly ObservableCollection<LiveTile> _tiles = [];
    private readonly ObservableCollection<LiveFeedItem> _feed = [];
    private readonly List<LiveBox> _boxes = [];
    private readonly HashSet<int> _liveQuestions = [];

    private readonly Brush _pendingBg;
    private readonly Brush _pendingFg;

    private bool _collapsed;
    private bool _laserOn;
    private bool _forceClose;
    private double _expandedHeight = 410;

    private int _qTotal;
    private int _qDone;
    private int _paperPageNo;
    private string _paperPrefix = "";

    // 当前页图在扫描区里的显示矩形（用于叠题框与激光）
    private double _pageW;
    private double _pageH;
    private double _viewX, _viewY, _viewW, _viewH;

    public GradeLiveWindow()
    {
        InitializeComponent();
        Tiles.ItemsSource = _tiles;
        Feed.ItemsSource = _feed;

        _pendingBg = TryFindResource("Theme.PanelDark") as Brush ?? new SolidColorBrush(Color.FromRgb(0x23, 0x2B, 0x35));
        _pendingFg = TryFindResource("Theme.TextMuted") as Brush ?? new SolidColorBrush(Color.FromRgb(0x8A, 0x94, 0xA0));

        Loaded += (_, _) => { PlaceNearOwner(); LayoutPage(); };
        Closed += (_, _) => StopLaser();
        Closing += OnClosing;
        ScanHost.SizeChanged += (_, _) => LayoutPage();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                LayoutPage();
                if (_laserOn) StartLaser();
            }
            else
            {
                StopLaserAnimation();   // 收起时只是暂停动画，保留“应该继续扫”的状态
            }
        };
    }

    /// <summary>阅卷进行中，老师点了关闭：窗口被收起而不是销毁，方便随时再打开。</summary>
    public event Action? HiddenByUser;

    /// <summary>主窗口关闭时强制销毁，避免“隐藏的直播窗”把进程留住。</summary>
    public void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_forceClose) return;
        // 点关闭 = 收起，不销毁：判完/关闭后仍能一键重新打开看结果。
        e.Cancel = true;
        StopLaserAnimation();
        Hide();
        HiddenByUser?.Invoke();
    }

    /// <summary>开始一轮判分：清空上一轮的点亮与流水。</summary>
    public void BeginRun(int total)
    {
        _tiles.Clear();
        _feed.Clear();
        ClearBoxes();
        PageImage.Source = null;
        _pageW = 0;
        _pageH = 0;
        _qTotal = 0;
        _qDone = 0;
        RunBar.Maximum = Math.Max(1, total);
        RunBar.Value = 0;
        RunInfo.Text = total > 0 ? $"0 / {total}" : "空闲";
        Headline.Text = "阅卷直播";
        Subline.Text = total > 0 ? "准备中…" : "等待开始";
        CurrentText.Text = total > 0 ? "正在准备答卷…" : "等待下一份…";
        StopLaser();
        Pulse(total > 0);
        LayoutPage();
    }

    /// <summary>
    /// 切换当前正在判的答卷：铺整页校正图 + 按题框叠加方块；没有校正图时退回题号方块。
    /// <paramref name="pageImagePath"/> 是这一页的校正图（aligned/qN.jpg）。
    /// </summary>
    public void BeginPaper(ReceivedPaper paper, IReadOnlyList<ExamQuestion> questions, string? pageImagePath)
    {
        _tiles.Clear();
        ClearBoxes();
        _qTotal = questions.Count;
        _qDone = 0;
        _paperPageNo = paper.PageNo;
        _paperPrefix = paper.WhoText;

        PageImage.Source = null;
        _pageW = 0;
        _pageH = 0;
        if (pageImagePath is { Length: > 0 } && File.Exists(pageImagePath))
        {
            var img = LoadPageImage(pageImagePath, 1400);
            if (img is not null)
            {
                PageImage.Source = img;
                _pageW = img.PixelWidth;
                _pageH = img.PixelHeight;
            }
        }

        var i = 1;
        foreach (var q in questions)
        {
            var label = q.No.Length > 0 ? q.No : i.ToString();

            // 备用：没有整页图时显示的题号方块
            _tiles.Add(new LiveTile
            {
                Label = label,
                ScoreText = "—",
                Background = _pendingBg,
                Foreground = _pendingFg,
                LabelBrush = _pendingFg,
            });

            // 整页图上的题框（按归一化坐标叠在页面上）
            if (_pageW > 0 && q.Bbox is { Length: 4 } b)
            {
                var x1 = Math.Clamp(Math.Min(b[0], b[2]), 0, 1);
                var y1 = Math.Clamp(Math.Min(b[1], b[3]), 0, 1);
                var x2 = Math.Clamp(Math.Max(b[0], b[2]), 0, 1);
                var y2 = Math.Clamp(Math.Max(b[1], b[3]), 0, 1);
                if (x2 - x1 > 0.002 && y2 - y1 > 0.002)
                    _boxes.Add(CreateBox(i - 1, label, x1, y1, x2, y2));
            }
            i++;
        }

        RefreshCurrentText();
        LayoutPage();
        StartLaser();
    }

    /// <summary>某题开始判分：题框变成青色“判定中”，并在框内上下扫一条青色激光。</summary>
    public void QuestionStarted(int index)
    {
        _liveQuestions.Add(index);

        var live = Color.FromRgb(0x22, 0xD3, 0xEE);

        if (index >= 0 && index < _tiles.Count)
        {
            var tile = _tiles[index];
            tile.ScoreText = "…";
            tile.SetColors(Color.FromArgb(0x3D, live.R, live.G, live.B), live);
        }

        var box = _boxes.FirstOrDefault(x => x.Index == index);
        if (box is not null)
        {
            box.Live = true;
            box.Box.BorderBrush = new SolidColorBrush(live);
            box.Box.Background = new SolidColorBrush(Color.FromArgb(0x2E, live.R, live.G, live.B));
            box.Chip.Background = new SolidColorBrush(live);
            box.ChipText.Text = $"{box.Label} · 判定中";
            box.ChipText.Foreground = new SolidColorBrush(Color.FromRgb(0x06, 0x2E, 0x38));
            AnimateBoxScan(box);
        }

        // 有题正在判定时先把整页那条环境激光收起来：视线跟着红色题目激光走，更“精准”。
        if (_laserOn) StopLaserAnimation();

        RefreshCurrentText();
    }

    /// <summary>一题判完：题框/方块点亮并显示得分。score 为 null 表示这题没判成功。</summary>
    public void QuestionDone(int index, int? score, int max)
    {
        _liveQuestions.Remove(index);

        if (index >= 0 && index < _tiles.Count)
        {
            var tile = _tiles[index];
            if (score is int s)
            {
                tile.ScoreText = $"{s}/{max}";
                if (s >= max) tile.SetColors(Color.FromArgb(0x3D, 0x22, 0xC5, 0x5E), Color.FromRgb(0x22, 0xC5, 0x5E));
                else if (s == 0) tile.SetColors(Color.FromArgb(0x3D, 0xEF, 0x44, 0x44), Color.FromRgb(0xEF, 0x44, 0x44));
                else tile.SetColors(Color.FromArgb(0x3D, 0xF5, 0x9E, 0x0B), Color.FromRgb(0xF5, 0x9E, 0x0B));
            }
            else
            {
                tile.ScoreText = $"?/{max}";
                tile.SetColors(Color.FromArgb(0x3D, 0xEF, 0x44, 0x44), Color.FromRgb(0xEF, 0x44, 0x44));
            }
        }

        var box = _boxes.FirstOrDefault(x => x.Index == index);
        if (box is not null)
        {
            StopBoxScan(box);
            ApplyBoxState(box, score, max);
        }

        // 这一轮题都判完了：恢复整页的环境激光。
        if (_liveQuestions.Count == 0 && _laserOn) StartLaser();

        _qDone = Math.Min(_qTotal, _qDone + 1);
        RefreshCurrentText();
    }

    /// <summary>
    /// 一份（一页）判完：停激光，把这位学生的**累计总分**更新到流水最上面
    /// （同一学生只保留一行，判完第 2 页时分数会累加，不再出现两条 44/44、56/56）。
    /// </summary>
    public void EndPaper(ReceivedPaper paper, double seconds, bool ok,
        string studentKey, double total, double totalMax, bool complete, int donePages, int expectedPages)
    {
        StopLaser();

        var existing = _feed.FirstOrDefault(x => x.StudentKey == studentKey);
        if (existing is not null) _feed.Remove(existing);

        var scoreText = totalMax > 0 ? $"{total:0}/{totalMax:0}" : $"{total:0}";
        var brush = !ok
            ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
            : complete
                ? total >= totalMax
                    ? new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E))
                    : new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B))
                : new SolidColorBrush(Color.FromRgb(0x8A, 0xB4, 0xF8));

        _feed.Insert(0, new LiveFeedItem
        {
            StudentKey = studentKey,
            Name = $"{paper.WhoText} · {donePages}/{Math.Max(1, expectedPages)}页",
            Score = scoreText,
            Time = $"{seconds:0.0}s",
            ScoreBrush = brush,
        });
        while (_feed.Count > 4) _feed.RemoveAt(_feed.Count - 1);

        CurrentText.Text = $"{paper.WhoText} 完成 · 等待下一份…";
    }

    /// <summary>每秒刷新一次总体进度（已判/总数、成功数、均速、预计剩余）。</summary>
    public void UpdateRun(int done, int total, int ok, bool paused, double avg, int remainSeconds)
    {
        RunBar.Maximum = Math.Max(1, total);
        RunBar.Value = Math.Min(done, total);

        var sb = new StringBuilder($"{done} / {total}");
        if (ok > 0) sb.Append(" · 成功 ").Append(ok);
        if (avg > 0) sb.Append(" · 均 ").Append(avg.ToString("0.0")).Append("s/份");
        if (remainSeconds > 0) sb.Append(" · 剩 ").Append(FormatShort(remainSeconds));
        RunInfo.Text = sb.ToString();

        if (total <= 0) Subline.Text = "等待开始";
        else if (paused) Subline.Text = "已暂停（已发出的会做完）";
        else if (done >= total) Subline.Text = "已完成";
        else Subline.Text = "阅卷中…";

        Pulse(total > 0 && !paused && done < total);
    }

    /// <summary>整轮结束：停激光、状态灯灭，保留流水方便回看。</summary>
    public void FinishRun(int ok, int total)
    {
        StopLaser();
        Pulse(false);
        Subline.Text = total > 0 ? $"完成：成功 {ok}/{total}" : "等待开始";
        CurrentText.Text = _feed.Count > 0 ? "已结束，可继续核对明细" : "等待下一份…";
        RunBar.Value = RunBar.Maximum;
    }

    // ==================== 页面布局 / 题框 ====================

    /// <summary>整页图按等比缩放居中；题框和激光都跟着这个显示矩形走。</summary>
    private void LayoutPage()
    {
        if (ScanHost is null) return;
        var hostW = ScanHost.ActualWidth;
        var hostH = ScanHost.ActualHeight;
        if (hostW < 20 || hostH < 20) return;

        if (PageImage.Source is null || _pageW <= 0 || _pageH <= 0)
        {
            PageImage.Visibility = Visibility.Collapsed;
            PageCanvas.Visibility = Visibility.Collapsed;
            Tiles.Visibility = Visibility.Visible;
            if (_laserOn) StartLaser();
            return;
        }

        PageImage.Visibility = Visibility.Visible;
        PageCanvas.Visibility = Visibility.Visible;
        Tiles.Visibility = Visibility.Collapsed;

        var scale = Math.Min(hostW / _pageW, hostH / _pageH);
        _viewW = Math.Max(20, _pageW * scale);
        _viewH = Math.Max(20, _pageH * scale);
        _viewX = (hostW - _viewW) / 2;
        _viewY = (hostH - _viewH) / 2;

        PageImage.Width = _viewW;
        PageImage.Height = _viewH;
        Canvas.SetLeft(PageImage, _viewX);
        Canvas.SetTop(PageImage, _viewY);

        foreach (var box in _boxes) PositionBox(box);
        if (_laserOn) StartLaser();
    }

    private LiveBox CreateBox(int index, string label, double x1, double y1, double x2, double y2)
    {
        // 框内的青蓝色激光束：判定某题时上下往返，模拟“模型正在看这一题”。
        // 用上下渐隐的青色光带 + 冷白光芯 + 青色光晕，呈全息 HUD 观感。
        var scanShift = new TranslateTransform();
        var scan = new Rectangle
        {
            Height = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(1, 0, 1, 0),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            RenderTransform = scanShift,
        };
        var beam = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        beam.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x22, 0xD3, 0xEE), 0));
        beam.GradientStops.Add(new GradientStop(Color.FromArgb(0x66, 0x22, 0xD3, 0xEE), 0.30));
        beam.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xE0, 0xFB, 0xFF), 0.50));
        beam.GradientStops.Add(new GradientStop(Color.FromArgb(0x66, 0x22, 0xD3, 0xEE), 0.70));
        beam.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x22, 0xD3, 0xEE), 1));
        scan.Fill = beam;
        scan.Effect = new DropShadowEffect
        {
            Color = Color.FromRgb(0x22, 0xD3, 0xEE),
            BlurRadius = 18,
            ShadowDepth = 0,
            Opacity = 1,
        };

        var box = new Border
        {
            BorderThickness = new Thickness(1.4),
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x8A, 0xB4, 0xF8)),
            IsHitTestVisible = false,
            ClipToBounds = true,
            Child = scan,
        };
        var chipText = new TextBlock
        {
            Text = label,
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC7, 0xD0, 0xDA)),
        };
        var chip = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x17, 0x1D, 0x24)),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4, 0, 4, 1),
            IsHitTestVisible = false,
            Child = chipText,
        };
        PageCanvas.Children.Add(box);
        PageCanvas.Children.Add(chip);
        return new LiveBox
        {
            Index = index,
            Label = label,
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Box = box,
            Chip = chip,
            ChipText = chipText,
            Scan = scan,
            ScanShift = scanShift,
        };
    }

    private void PositionBox(LiveBox box)
    {
        var x = _viewX + box.X1 * _viewW;
        var y = _viewY + box.Y1 * _viewH;
        var w = Math.Max(6, (box.X2 - box.X1) * _viewW);
        var h = Math.Max(6, (box.Y2 - box.Y1) * _viewH);

        box.Box.Width = w;
        box.Box.Height = h;
        Canvas.SetLeft(box.Box, x);
        Canvas.SetTop(box.Box, y);

        box.Chip.Visibility = Visibility.Visible;
        Canvas.SetLeft(box.Chip, Math.Max(2, x));
        Canvas.SetTop(box.Chip, y >= 20 ? y - 18 : y + 2);

        if (box.Live) AnimateBoxScan(box);   // 窗口缩放过，按新高度重排题目激光
    }

    /// <summary>在题框内上下往返的红色激光（判定中）。</summary>
    private static void AnimateBoxScan(LiveBox box)
    {
        var h = box.Box.Height;
        if (h < 8)
        {
            box.Scan.Visibility = Visibility.Collapsed;
            return;
        }

        box.Scan.Visibility = Visibility.Visible;
        box.ScanShift.BeginAnimation(TranslateTransform.YProperty, null);
        var travel = Math.Max(2, h - box.Scan.Height - 2);
        var anim = new DoubleAnimation(0, travel,
            TimeSpan.FromSeconds(Math.Clamp(h / 55.0, 0.55, 1.6)))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        box.ScanShift.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    private static void StopBoxScan(LiveBox box)
    {
        box.Live = false;
        box.ScanShift.BeginAnimation(TranslateTransform.YProperty, null);
        box.ScanShift.Y = 0;
        box.Scan.Visibility = Visibility.Collapsed;
    }

    private static void ApplyBoxState(LiveBox box, int? score, int max)
    {
        Color solid;
        string text;
        if (score is int s)
        {
            solid = s >= max ? Color.FromRgb(0x22, 0xC5, 0x5E)
                : s == 0 ? Color.FromRgb(0xEF, 0x44, 0x44)
                : Color.FromRgb(0xF5, 0x9E, 0x0B);
            text = $"{box.Label} {s}/{max}";
        }
        else
        {
            solid = Color.FromRgb(0xEF, 0x44, 0x44);
            text = $"{box.Label} ?/{max}";
        }

        box.Box.BorderBrush = new SolidColorBrush(solid);
        box.Box.Background = new SolidColorBrush(Color.FromArgb(0x33, solid.R, solid.G, solid.B));
        box.Chip.Background = new SolidColorBrush(solid);
        box.ChipText.Text = text;
        box.ChipText.Foreground = Brushes.White;
    }

    private void RefreshCurrentText()
    {
        CurrentText.Text = _qTotal > 0
            ? $"{_paperPrefix} · 第{_paperPageNo}页 · {_qDone}/{_qTotal} 题"
            : $"{_paperPrefix} · 第{_paperPageNo}页";
    }

    private void ClearBoxes()
    {
        _boxes.Clear();
        _liveQuestions.Clear();
        for (var i = PageCanvas.Children.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(PageCanvas.Children[i], PageImage))
                PageCanvas.Children.RemoveAt(i);
        }
    }

    private static BitmapSource? LoadPageImage(string path, int maxWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.DecodePixelWidth = maxWidth;   // 限制解码内存，整页预览足够清晰
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    // ==================== 激光 / 状态灯 ====================

    private void StartLaser()
    {
        _laserOn = true;
        if (!IsVisible || _collapsed || Body.Visibility != Visibility.Visible)
        {
            StopLaserAnimation();
            return;
        }
        if (ScanHost.ActualWidth < 20) return;

        // 页面上已经有题框时，扫描只由题目上的红色激光负责：
        // 不再出现整页那条白色激光，避免两种光同时出现、忽明忽暗。
        if (PageCanvas.Visibility == Visibility.Visible && _boxes.Count > 0)
        {
            StopLaserAnimation();
            return;
        }

        Laser.Visibility = Visibility.Visible;

        double x, w, y0, y1;
        if (PageCanvas.Visibility == Visibility.Visible)
        {
            x = _viewX;
            w = _viewW;
            y0 = _viewY;
            y1 = _viewY + _viewH;
        }
        else
        {
            x = 0;
            w = ScanHost.ActualWidth;
            y0 = 0;
            y1 = ScanHost.ActualHeight;
        }

        Canvas.SetLeft(Laser, x);
        Laser.Width = Math.Max(20, w);
        Canvas.SetTop(Laser, y0);

        var anim = new DoubleAnimation(y0, Math.Max(y0 + 12, y1 - 3), TimeSpan.FromSeconds(1.6))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Laser.BeginAnimation(Canvas.TopProperty, anim);
    }

    private void StopLaser()
    {
        _laserOn = false;
        StopLaserAnimation();
    }

    private void StopLaserAnimation()
    {
        Laser.BeginAnimation(Canvas.TopProperty, null);
        Laser.Visibility = Visibility.Collapsed;
    }

    /// <summary>状态灯呼吸（绿色 = 正在判；灰色 = 暂停/结束）。</summary>
    private void Pulse(bool on)
    {
        if (on)
        {
            LiveDot.Fill = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
            LiveDot.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0.25, TimeSpan.FromSeconds(0.9))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
            });
        }
        else
        {
            LiveDot.BeginAnimation(UIElement.OpacityProperty, null);
            LiveDot.Opacity = 1;
            LiveDot.Fill = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));
        }
    }

    /// <summary>首次显示时贴在主窗口右下角，避免挡住中间的答卷列表。</summary>
    public void PlaceNearOwner()
    {
        if (Owner is not Window o) return;
        var wa = SystemParameters.WorkArea;
        var left = o.Left + o.ActualWidth - Width - 28;
        var top = o.Top + o.ActualHeight - Height - 96;
        Left = Math.Min(Math.Max(wa.Left + 12, left), Math.Max(wa.Left + 12, wa.Right - Width - 12));
        Top = Math.Min(Math.Max(wa.Top + 12, top), Math.Max(wa.Top + 12, wa.Bottom - Height - 12));
    }

    private void Collapse_Click(object sender, RoutedEventArgs e)
    {
        if (!_collapsed)
        {
            _expandedHeight = Math.Max(240, ActualHeight);
            StopLaser();
            Body.Visibility = Visibility.Collapsed;
            SizeToContent = SizeToContent.Height;
            CollapseButton.Content = "展开";
            CollapseButton.ToolTip = "展开直播面板";
            _collapsed = true;
        }
        else
        {
            SizeToContent = SizeToContent.Manual;
            Body.Visibility = Visibility.Visible;
            Height = _expandedHeight;
            CollapseButton.Content = "收起";
            CollapseButton.ToolTip = "收起后只留标题栏；再点一次展开";
            _collapsed = false;
            LayoutPage();
            if (_qTotal > 0 && _qDone < _qTotal) StartLaser();
        }
    }

    private static string FormatShort(int seconds) =>
        seconds < 60 ? $"{Math.Max(1, seconds)}s" : $"{seconds / 60.0:0.#}min";

    /// <summary>整页图上的一个题框（含左上角的题号/得分小标签）。</summary>
    private sealed class LiveBox
    {
        public int Index;
        public string Label = "";
        public double X1, Y1, X2, Y2;
        public Border Box = null!;
        public Border Chip = null!;
        public TextBlock ChipText = null!;
        public Rectangle Scan = null!;
        public TranslateTransform ScanShift = null!;
        public bool Live;
    }
}

/// <summary>没有整页图时退回的题号方块。</summary>
public sealed class LiveTile : INotifyPropertyChanged
{
    public string Label { get; init; } = "";

    private string _scoreText = "";
    public string ScoreText { get => _scoreText; set { _scoreText = value; Notify(nameof(ScoreText)); } }

    private Brush _background = Brushes.Transparent;
    public Brush Background { get => _background; set { _background = value; Notify(nameof(Background)); } }

    private Brush _foreground = Brushes.Gray;
    public Brush Foreground { get => _foreground; set { _foreground = value; Notify(nameof(Foreground)); } }

    private Brush _labelBrush = Brushes.Gray;
    public Brush LabelBrush { get => _labelBrush; set { _labelBrush = value; Notify(nameof(LabelBrush)); } }

    public void SetColors(Color background, Color foreground)
    {
        Background = new SolidColorBrush(background);
        Foreground = new SolidColorBrush(foreground);
        LabelBrush = new SolidColorBrush(Color.FromArgb(0xB0, foreground.R, foreground.G, foreground.B));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>直播流水里的一条（一位学生的累计总分）。</summary>
public sealed class LiveFeedItem
{
    public string StudentKey { get; init; } = "";
    public string Name { get; init; } = "";
    public string Score { get; init; } = "";
    public string Time { get; init; } = "";
    public Brush ScoreBrush { get; init; } = Brushes.Gray;
}
