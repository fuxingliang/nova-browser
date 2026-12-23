using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Forms.Integration;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Nova.Browser;

/// <summary>大屏表彰的展示模式（每次考试老师都可以选不同的，窗口里按 M / 数字键 1-5 随时切换）。</summary>
public enum ScoreShowcaseMode
{
    /// <summary>群雄争霸：总览 + 分层卡片榜单。</summary>
    Classic,
    /// <summary>王者归来：一位一位登台亮相，追光灯 + 彩带。</summary>
    Runway,
    /// <summary>群星璀璨：像电影片尾一样名字自下而上滚动（按行预渲染位图，低配也顺滑）。</summary>
    Credits,
    /// <summary>金榜题名：状元 / 榜眼 / 探花领奖台 + 上榜名次。</summary>
    Podium,
    /// <summary>捷报频传：烟花夜空 + 逐位喜报。</summary>
    Fireworks,
}

/// <summary>
/// 成绩大屏表彰（投影 / 一体机整屏展示）：后排也能看清的大字版，共五种模式：
/// 群雄争霸（总览 + 榜单卡片）、王者归来（单人登台追光 + 彩带）、群星璀璨（片尾字幕滚动）、
/// 金榜题名（前三名领奖台 + 上榜名次）、捷报频传（烟花 + 喜报）。
/// 画面按 1920×1080 设计再等比缩放（Viewbox），任何分辨率 / DPI 下版式与字号观感一致。
/// 操作：← → 翻页/下一位，M 换模式，空格暂停（片尾字幕 ↑↓ 调速度），Esc 退出。
/// </summary>
public sealed class ScoreShowcaseWindow : Window
{
    private enum Tier { Overview, Perfect, Excellent, Pass, Effort }

    private sealed record ShowStudent(string Name, string ClassName, string No, double Total, double Rate);

    private sealed record PageModel(Tier Tier, string Title, string Subtitle, List<ShowStudent> Items);

    private readonly string _examTitle;
    private readonly string _examSub;
    private readonly double _full;
    private readonly List<ShowStudent> _rows;
    private readonly List<PageModel> _pages = new();
    private readonly List<(ShowStudent Student, Tier Tier)> _runway = new();
    private readonly List<(ShowStudent Student, Tier Tier, int Rank)> _ranked = new();

    // ── 舞台与分层 ──
    private readonly Grid _stage = new() { Width = 1920, Height = 1080 };
    private readonly Canvas _backdrop = new() { IsHitTestVisible = false };
    private readonly Grid _content = new() { Margin = new Thickness(56, 0, 56, 8) };
    private readonly Grid _modeRoot = new();
    private readonly Canvas _fx = new() { IsHitTestVisible = false };
    private readonly TextBlock _secTitle = new();
    private readonly TextBlock _secSub = new();
    private readonly TextBlock _pageNo = new();
    private readonly TextBlock _hint = new();
    private readonly StackPanel _modeBar = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _navBar = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private Grid? _classicHeader;

    // ── 王者归来 ──
    private readonly Grid _runwayLayer = new();
    private readonly Grid _runwayCenter = new();
    private readonly TextBlock _rwCounter = new() { FontSize = 34, FontWeight = FontWeights.SemiBold };
    private readonly DispatcherTimer _runwayTimer = new() { Interval = TimeSpan.FromMilliseconds(3500) };
    private int _runwayIndex;
    private bool _runwayPaused;

    // ── 群星璀璨（片尾字幕：按行预渲染成位图再滚动，避免每帧重排上百个文字块） ──
    private sealed class CreditBlock
    {
        public double Height, PadTop;
        public string? BigText; public double BigSize; public Brush BigColor = TextPrimary; public FontWeight BigWeight = FontWeights.Bold;
        public string? MidText; public double MidSize; public Brush MidColor = TextMuted; public FontWeight MidWeight = FontWeights.Normal;
        public string? SubText; public double SubSize; public Brush SubColor = TextMuted; public FontWeight SubWeight = FontWeights.Normal;
        public Brush? Accent;
    }

    private readonly Grid _creditsHost = new() { ClipToBounds = true };
    private readonly Canvas _creditsStrip = new();
    private readonly TranslateTransform _creditsShift = new();
    private readonly List<CreditBlock> _creditBlocks = new();
    private double[] _creditTops = [];
    private readonly Dictionary<int, BitmapSource> _creditBitmaps = new();
    private readonly Dictionary<int, Image> _creditShown = new();
    private double _creditsOffset, _creditsTotal, _creditsSpeed = 120;
    private int _creditWinMin = -1, _creditWinMax = -1;
    private bool _creditsPaused;

    // ── 金榜题名（领奖台） ──
    private readonly Grid _podiumLayer = new();
    private readonly Grid _podiumContent = new();
    private readonly TextBlock _pdCounter = new() { FontSize = 34, FontWeight = FontWeights.SemiBold };
    private int _podiumPage, _podiumPages = 1;
    private const int PodiumListPerPage = 12;

    // ── 捷报频传（烟花 + 喜报） ──
    private readonly Grid _fireworksLayer = new();
    private readonly Grid _fwCenter = new();
    private readonly TextBlock _fwCounter = new() { FontSize = 34, FontWeight = FontWeights.SemiBold };
    private readonly FireworksView _fireworks = new() { IsHitTestVisible = false };
    private readonly DispatcherTimer _fwTimer = new() { Interval = TimeSpan.FromMilliseconds(3000) };
    private readonly Random _fwRnd = new(37);
    private double _fwClock;
    private int _fwIndex;
    private bool _fwPaused;

    // ── 大屏背景音乐（V2 热血版 SVG，隐藏 WebView2 播放）与底部起伏频谱 ──
    private readonly ShowcaseSpectrumView _spectrum = new();
    private WindowsFormsHost? _musicHost;
    private WebView2? _musicView;
    private readonly DispatcherTimer _spectrumTimer = new() { Interval = TimeSpan.FromMilliseconds(55) };
    private bool _musicReady, _musicPlaying, _spectrumBusy;

    // ── 片头（开场动画，音乐先起，再揭晓榜单） ──
    private readonly Grid _introLayer = new() { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private DispatcherTimer? _introTimer;
    private bool _introActive;
    private bool _showStarted;

    // ── 通用 ──
    private readonly DispatcherTimer _autoTimer = new() { Interval = TimeSpan.FromSeconds(9) };
    private int _classicIndex;
    private Button? _autoButton;
    private Button? _pauseButton;
    private ScoreShowcaseMode _mode;
    private TimeSpan _lastFrame = TimeSpan.MinValue;
    private DateTime _lastWheel = DateTime.MinValue;
    private bool _soundOn = true;
    private Button? _soundButton;

    public ScoreShowcaseWindow(string examTitle, string examSub,
        IReadOnlyList<SmallExamScorePayload.StudentScore> rows, double full,
        ScoreShowcaseMode mode = ScoreShowcaseMode.Classic)
    {
        _examTitle = examTitle.Trim().Length > 0 ? examTitle.Trim() : "成绩表彰";
        _examSub = examSub;
        _mode = mode;
        // 满分兜底：个别老数据缺满分时按本场最高分折算，避免所有人 0%
        _full = full > 0 ? full : rows.Select(r => r.Total).DefaultIfEmpty(0).Max();
        _rows = rows.Select(r => new ShowStudent(
                r.Name.Length > 0 ? r.Name : $"学号 {r.No}", r.ClassName, r.No, r.Total,
                _full > 0 ? Math.Clamp(r.Total / _full * 100, 0, 100) : 0))
            .ToList();

        Title = "成绩表彰 · 大屏展示";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
        Background = Frozen("#070C15");
        SnapsToDevicePixels = true;

        BuildPages();
        BuildRunwayList();

        var root = new Grid();
        var bg = new LinearGradientBrush(
            (Color)ColorConverter.ConvertFromString("#0D1524"),
            (Color)ColorConverter.ConvertFromString("#070C15"), 90);
        bg.Freeze();
        root.Background = bg;

        _stage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(160) });
        _stage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _stage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(68) });
        _stage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(96) });

        // 0) 背景特效层（追光 / 星点），各模式按需填充
        Grid.SetRowSpan(_backdrop, 4);
        Panel.SetZIndex(_backdrop, 0);
        _stage.Children.Add(_backdrop);

        // 1) 经典布局顶部（仅群雄争霸显示）
        var header = new Grid { Margin = new Thickness(64, 32, 64, 8) };
        _classicHeader = header;
        Panel.SetZIndex(header, 5);
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _secTitle.FontSize = 72;
        _secTitle.FontWeight = FontWeights.Bold;
        _secTitle.Foreground = TextPrimary;
        _secSub.FontSize = 30;
        _secSub.Foreground = TextMuted;
        _secSub.Margin = new Thickness(2, 6, 0, 0);
        left.Children.Add(_secTitle);
        left.Children.Add(_secSub);
        header.Children.Add(left);

        var right = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            MaxWidth = 760,
        };
        right.Children.Add(new TextBlock
        {
            Text = _examTitle,
            FontSize = 30,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        right.Children.Add(new TextBlock
        {
            Text = _examSub,
            FontSize = 22,
            Foreground = TextMuted,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0),
        });
        _pageNo.FontSize = 26;
        _pageNo.FontWeight = FontWeights.Bold;
        _pageNo.Foreground = AccentGold;
        _pageNo.HorizontalAlignment = HorizontalAlignment.Right;
        _pageNo.Margin = new Thickness(0, 8, 0, 0);
        right.Children.Add(_pageNo);
        Grid.SetColumn(right, 1);
        header.Children.Add(right);
        Grid.SetRow(header, 0);
        _stage.Children.Add(header);

        // 2) 群雄争霸内容区
        Panel.SetZIndex(_content, 5);
        Grid.SetRow(_content, 1);
        _stage.Children.Add(_content);

        // 3) 整屏模式层（其余四种模式）
        Grid.SetRowSpan(_modeRoot, 4);
        Panel.SetZIndex(_modeRoot, 20);
        _stage.Children.Add(_modeRoot);

        // 3.5) 底部音频起伏频谱（所有模式共用，跟随真实音频频段）
        Grid.SetRow(_spectrum, 2);
        Panel.SetZIndex(_spectrum, 15);
        _stage.Children.Add(_spectrum);

        // 4) 彩带 / 闪白层（不吃点击）
        Grid.SetRowSpan(_fx, 4);
        Panel.SetZIndex(_fx, 100);
        _stage.Children.Add(_fx);

        // 5) 底部：提示 + 模式切换 + 对应操作按钮
        var footer = new Grid { Margin = new Thickness(64, 4, 64, 28), VerticalAlignment = VerticalAlignment.Bottom };
        Panel.SetZIndex(footer, 120);
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var footLeft = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _hint.FontSize = 16;
        _hint.Foreground = TextFaint;
        _hint.Margin = new Thickness(0, 0, 0, 8);
        footLeft.Children.Add(_hint);
        footLeft.Children.Add(_modeBar);
        footer.Children.Add(footLeft);
        Grid.SetColumn(_navBar, 1);
        footer.Children.Add(_navBar);
        Grid.SetRow(footer, 3);
        _stage.Children.Add(footer);

        // 6) 片头层（最高层，开场覆盖全屏，任意键/点击可跳过）
        Grid.SetRowSpan(_introLayer, 4);
        Panel.SetZIndex(_introLayer, 130);
        _stage.Children.Add(_introLayer);
        _introLayer.MouseDown += (_, _) => { if (_introActive) FinishIntro(true); };

        root.Children.Add(new Viewbox
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _stage,
        });
        Content = root;

        // 定时器
        _autoTimer.Tick += (_, _) =>
        {
            if (_introActive) return;
            if (_mode == ScoreShowcaseMode.Classic)
            {
                if (_classicIndex < _pages.Count - 1) ShowPage(_classicIndex + 1);
                else StopAuto();
            }
            else if (_mode == ScoreShowcaseMode.Podium)
            {
                if (_podiumPage < _podiumPages - 1) ShowPodiumPage(_podiumPage + 1);
                else StopAuto();
            }
        };
        _runwayTimer.Tick += (_, _) =>
        {
            if (_introActive) return;
            if (_mode == ScoreShowcaseMode.Runway && !_runwayPaused)
                ShowRunwayStudent(_runwayIndex + 1);
        };
        _fwTimer.Tick += (_, _) =>
        {
            if (_introActive) return;
            if (_mode == ScoreShowcaseMode.Fireworks && !_fwPaused)
                ShowFireworksStudent(_fwIndex + 1);
        };
        _spectrumTimer.Tick += async (_, _) => await PollSpectrumAsync();
        CompositionTarget.Rendering += OnFrame;
        Closed += (_, _) =>
        {
            _autoTimer.Stop();
            _runwayTimer.Stop();
            _fwTimer.Stop();
            _spectrumTimer.Stop();
            _introTimer?.Stop();
            CompositionTarget.Rendering -= OnFrame;
            try { _musicView?.Dispose(); } catch { }
            try { _musicHost?.Dispose(); } catch { }
        };
        Loaded += (_, _) =>
        {
            Focus();
            ShowOpeningIntro();
            _ = StartMusicAsync();
            _spectrumTimer.Start();
        };
        PreviewKeyDown += OnKeyDown;
        PreviewMouseWheel += OnWheel;
    }

    // ==================== 数据准备 ====================

    private void BuildPages()
    {
        var perfect = new List<ShowStudent>();
        var excellent = new List<ShowStudent>();
        var pass = new List<ShowStudent>();
        var effort = new List<ShowStudent>();
        foreach (var s in _rows)
        {
            if (_full > 0 && s.Total >= _full - 0.01) perfect.Add(s);
            else if (s.Rate >= 80) excellent.Add(s);
            else if (s.Rate >= 60) pass.Add(s);
            else effort.Add(s);
        }
        foreach (var list in new[] { perfect, excellent, pass, effort })
            list.Sort((a, b) => b.Total != a.Total ? b.Total.CompareTo(a.Total)
                : string.Compare(a.Name, b.Name, StringComparison.CurrentCulture));

        _pages.Add(new PageModel(Tier.Overview, "成绩表彰", $"{_rows.Count} 人 · 满分 {_full:0.#} 分", []));
        AddTier(Tier.Perfect, "满分闪耀", $"满分 {_full:0.#} 分 · 全班榜样", perfect, 6);
        AddTier(Tier.Excellent, "优秀之星", "得分率 80% 以上 · 再接再厉", excellent, 12);
        AddTier(Tier.Pass, "稳步前行", "得分率 60% 以上 · 继续加油", pass, 12);
        AddTier(Tier.Effort, "未来可期", "别灰心 · 下次一定行", effort, 12);
    }

    private void AddTier(Tier tier, string title, string subtitle, List<ShowStudent> items, int perPage)
    {
        if (items.Count == 0) return;
        var count = (int)Math.Ceiling(items.Count / (double)perPage);
        for (var i = 0; i < count; i++)
        {
            var sub = count > 1 ? $"{subtitle} · 第 {i + 1}/{count} 页" : subtitle;
            _pages.Add(new PageModel(tier, title, sub,
                items.Skip(i * perPage).Take(perPage).ToList()));
        }
    }

    private void BuildRunwayList()
    {
        foreach (var tier in new[] { Tier.Perfect, Tier.Excellent, Tier.Pass, Tier.Effort })
        {
            var list = _rows.Where(s => TierOf(s) == tier)
                .OrderByDescending(s => s.Total)
                .ThenBy(s => s.Name, StringComparer.CurrentCulture);
            foreach (var s in list) _runway.Add((s, tier));
        }
        // 金榜题名：按总分排名（同分同名次）
        var ordered = _rows.OrderByDescending(s => s.Total)
            .ThenBy(s => s.Name, StringComparer.CurrentCulture)
            .ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var rank = i > 0 && Math.Abs(ordered[i].Total - ordered[i - 1].Total) < 0.001
                ? _ranked[i - 1].Rank
                : i + 1;
            _ranked.Add((ordered[i], TierOf(ordered[i]), rank));
        }
        var rest = Math.Max(0, _ranked.Count - 3);
        _podiumPages = 1 + (rest + PodiumListPerPage - 1) / PodiumListPerPage;
    }

    private Tier TierOf(ShowStudent s)
    {
        if (_full > 0 && s.Total >= _full - 0.01) return Tier.Perfect;
        if (s.Rate >= 80) return Tier.Excellent;
        if (s.Rate >= 60) return Tier.Pass;
        return Tier.Effort;
    }

    // ==================== 模式切换 ====================

    private void SetMode(ScoreShowcaseMode mode)
    {
        _mode = mode;
        _autoTimer.Stop();
        _runwayTimer.Stop();
        _fwTimer.Stop();
        _fx.Children.Clear();
        _backdrop.Children.Clear();
        _modeRoot.Children.Clear();
        _creditsPaused = false;
        _runwayPaused = false;
        _fwPaused = false;
        _creditsOffset = 0;
        _lastFrame = TimeSpan.MinValue;

        RebuildModeBar();
        _navBar.Children.Clear();
        _autoButton = null;
        _pauseButton = null;

        if (mode == ScoreShowcaseMode.Classic)
        {
            _classicHeader!.Visibility = Visibility.Visible;
            _secTitle.Visibility = Visibility.Visible;
            _secSub.Visibility = Visibility.Visible;
            _pageNo.Visibility = Visibility.Visible;
            _content.Visibility = Visibility.Visible;
            _modeRoot.Visibility = Visibility.Collapsed;

            ShowPage(_classicIndex);
            _hint.Text = "← / → 或滚轮翻页 · M / 1-5 换模式 · S 音效 · Esc 退出";
            _navBar.Children.Add(NavButton("‹ 上一页", () => ShowPage(_classicIndex - 1)));
            _navBar.Children.Add(NavButton("下一页 ›", () => ShowPage(_classicIndex + 1), primary: true));
            _autoButton = NavButton("自动播放：关", ToggleAuto);
            _navBar.Children.Add(_autoButton);
            _navBar.Children.Add(NavButton("退出", Close));
            return;
        }

        // 其余模式：整屏布置，隐藏经典标题栏
        _content.Visibility = Visibility.Collapsed;
        _classicHeader!.Visibility = Visibility.Collapsed;
        _secTitle.Visibility = Visibility.Collapsed;
        _secSub.Visibility = Visibility.Collapsed;
        _pageNo.Visibility = Visibility.Collapsed;
        _modeRoot.Visibility = Visibility.Visible;

        switch (mode)
        {
            case ScoreShowcaseMode.Runway:
                BuildRunwayLayer();
                ShowRunwayStudent(_runwayIndex);
                _runwayTimer.Start();
                _hint.Text = "← / → 上一位 / 下一位 · 空格 暂停 · M / 1-5 换模式 · S 音效 · Esc 退出";
                _navBar.Children.Add(NavButton("‹ 上一位", () => StepRunway(-1)));
                _navBar.Children.Add(NavButton("下一位 ›", () => StepRunway(1), primary: true));
                _pauseButton = NavButton("暂停", ToggleRunwayPause);
                _navBar.Children.Add(_pauseButton);
                _navBar.Children.Add(NavButton("退出", Close));
                break;
            case ScoreShowcaseMode.Credits:
                BuildCreditsLayer();
                _hint.Text = "↑ / ↓ 调速度 · 空格 暂停 · M / 1-5 换模式 · S 音效 · Esc 退出";
                _navBar.Children.Add(NavButton("慢一点", () => AdjustCreditsSpeed(-40)));
                _navBar.Children.Add(NavButton("快一点", () => AdjustCreditsSpeed(40)));
                _pauseButton = NavButton("暂停", ToggleCreditsPause);
                _navBar.Children.Add(_pauseButton);
                _navBar.Children.Add(NavButton("从头播放", RestartCredits));
                _navBar.Children.Add(NavButton("退出", Close));
                break;
            case ScoreShowcaseMode.Podium:
                BuildPodiumLayer();
                ShowPodiumPage(_podiumPage);
                _hint.Text = "← / → 或滚轮翻页 · M / 1-5 换模式 · S 音效 · Esc 退出";
                _navBar.Children.Add(NavButton("‹ 上一页", () => ShowPodiumPage(_podiumPage - 1)));
                _navBar.Children.Add(NavButton("下一页 ›", () => ShowPodiumPage(_podiumPage + 1), primary: true));
                _autoButton = NavButton("自动播放：关", ToggleAuto);
                _navBar.Children.Add(_autoButton);
                _navBar.Children.Add(NavButton("退出", Close));
                break;
            case ScoreShowcaseMode.Fireworks:
                BuildFireworksLayer();
                ShowFireworksStudent(_fwIndex);
                _fwTimer.Start();
                _hint.Text = "← / → 上一位 / 下一位 · 空格 暂停 · M / 1-5 换模式 · S 音效 · Esc 退出";
                _navBar.Children.Add(NavButton("‹ 上一位", () => StepFireworks(-1)));
                _navBar.Children.Add(NavButton("下一位 ›", () => StepFireworks(1), primary: true));
                _pauseButton = NavButton("暂停", ToggleFireworksPause);
                _navBar.Children.Add(_pauseButton);
                _navBar.Children.Add(NavButton("退出", Close));
                break;
        }
    }

    private static readonly (ScoreShowcaseMode Mode, string Label)[] ModeLabels =
    [
        (ScoreShowcaseMode.Classic, "群雄争霸"),
        (ScoreShowcaseMode.Runway, "王者归来"),
        (ScoreShowcaseMode.Credits, "群星璀璨"),
        (ScoreShowcaseMode.Podium, "金榜题名"),
        (ScoreShowcaseMode.Fireworks, "捷报频传"),
    ];

    private void RebuildModeBar()
    {
        _modeBar.Children.Clear();
        for (var i = 0; i < ModeLabels.Length; i++)
        {
            var (mode, label) = ModeLabels[i];
            var active = mode == _mode;
            var pill = new Button
            {
                Content = new TextBlock
                {
                    Text = label,
                    FontSize = 16,
                    FontWeight = active ? FontWeights.Bold : FontWeights.Normal,
                    Foreground = active ? Brushes.White : TextMuted,
                },
                Background = active ? Frozen("#2563EB") : Frozen("#162338"),
                BorderBrush = active ? Frozen("#60A5FA") : Frozen("#33465F"),
                BorderThickness = new Thickness(1.5),
                Padding = new Thickness(13, 7, 13, 7),
                Margin = new Thickness(0, 0, 7, 0),
                Cursor = Cursors.Hand,
                Template = RoundedButtonTemplate(12),
            };
            var m = mode;
            pill.Click += (_, _) => { if (_mode != m) SetMode(m); };
            _modeBar.Children.Add(pill);
        }
        // 音效开关（Qwen-SVG 思路：纯代码合成音效，不依赖外部素材）
        _soundButton = new Button
        {
            Content = MakeSoundLabel(),
            Background = Frozen("#162338"),
            BorderBrush = Frozen("#33465F"),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(13, 7, 13, 7),
            Margin = new Thickness(6, 0, 0, 0),
            Cursor = Cursors.Hand,
            Template = RoundedButtonTemplate(12),
        };
        _soundButton.Click += (_, _) => ToggleSound();
        _modeBar.Children.Add(_soundButton);
    }

    private TextBlock MakeSoundLabel() => new()
    {
        Text = _soundOn ? "音效：开" : "音效：关",
        FontSize = 16,
        FontWeight = _soundOn ? FontWeights.Bold : FontWeights.Normal,
        Foreground = _soundOn ? AccentGold : TextMuted,
    };

    private void ToggleSound()
    {
        _soundOn = !_soundOn;
        if (_soundButton is not null) _soundButton.Content = MakeSoundLabel();
        // 背景音乐跟着音效开关走：关掉时暂停，再点开时从当前小节续播
        if (_musicReady && (_soundOn != _musicPlaying)) _ = SetMusicPlayingAsync(_soundOn);
        if (_soundOn) PlaySfx("ding");
    }

    // ==================== 片头 / 背景音乐 / 底部频谱数据 ====================

    private static string ModeName(ScoreShowcaseMode mode)
    {
        foreach (var (m, label) in ModeLabels)
            if (m == mode) return label;
        return "成绩表彰";
    }

    /// <summary>开场片头：先亮片名与光晕、音乐同步响起，后半段才揭晓榜单（任意键/点击可跳过）。</summary>
    private void ShowOpeningIntro()
    {
        _introActive = true;
        _showStarted = false;
        _introLayer.IsHitTestVisible = true;
        _introLayer.Visibility = Visibility.Visible;
        _introLayer.BeginAnimation(OpacityProperty, null);
        _introLayer.Opacity = 1;
        _introLayer.Children.Clear();

        _introLayer.Children.Add(new Rectangle { Fill = Grad("#10213A", "#050912") });
        var glowWrap = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var glow = new Ellipse
        {
            Width = 1180, Height = 1180,
            Fill = RadialGlow("#55FFD54F", "#00FFD54F"),
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
        };
        var gs = new ScaleTransform(1, 1);
        glow.RenderTransform = gs;
        glow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1, TimeSpan.FromSeconds(1.6))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        });
        gs.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1.06, TimeSpan.FromSeconds(2.2))
        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        gs.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1.06, TimeSpan.FromSeconds(2.2))
        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        glowWrap.Children.Add(glow);
        glowWrap.Children.Add(BuildIntroRing(880, "#FFD54F", 0.24, 2.0, 22, 1));
        glowWrap.Children.Add(BuildIntroRing(650, "#60A5FA", 0.17, 1.6, 16, -1));
        _introLayer.Children.Add(glowWrap);

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = "N O V A   ·   成 绩 表 彰 大 屏",
            FontSize = 22, Foreground = TextMuted, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.85,
        });

        var title = new TextBlock
        {
            Text = _examTitle,
            FontSize = 96, FontWeight = FontWeights.Bold, Foreground = GoldGradient,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 1640, TextAlignment = TextAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            { Color = Colors.Black, BlurRadius = 26, ShadowDepth = 0, Opacity = 0.55 },
        };
        var titleScale = new ScaleTransform(1.12, 1.12);
        title.RenderTransform = titleScale;
        title.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(420)));
        titleScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.12, 1, TimeSpan.FromMilliseconds(780))
        { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 } });
        titleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.12, 1, TimeSpan.FromMilliseconds(780))
        { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 } });
        stack.Children.Add(title);

        if (_examSub.Trim().Length > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = _examSub, FontSize = 30, Foreground = TextMuted,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0),
            });
        }

        var line = new Border
        {
            Height = 3, Width = 600, Background = GoldGradient, Opacity = 0.9,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 28, 0, 24),
            RenderTransformOrigin = new Point(0.5, 0.5),
        };
        var lineScale = new ScaleTransform(0.02, 1);
        line.RenderTransform = lineScale;
        lineScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.02, 1, TimeSpan.FromMilliseconds(900))
        { BeginTime = TimeSpan.FromMilliseconds(180), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        stack.Children.Add(line);

        var reveal = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0 };
        reveal.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(560))
        { BeginTime = TimeSpan.FromMilliseconds(520) });
        reveal.Children.Add(new TextBlock
        {
            Text = $"第 一 幕   ·   {ModeName(_mode)}", FontSize = 42, FontWeight = FontWeights.Bold,
            Foreground = AccentGold, HorizontalAlignment = HorizontalAlignment.Center,
        });
        reveal.Children.Add(new TextBlock
        {
            Text = $"共 {_rows.Count} 位同学  ·  满分 {_full:0.#} 分  ·  即将揭晓",
            FontSize = 27, Foreground = TextPrimary, Opacity = 0.9,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0),
        });
        stack.Children.Add(reveal);
        _introLayer.Children.Add(stack);

        var skip = new TextBlock
        {
            Text = "按任意键 / 点击跳过片头  ·  背景音乐：热血升级版",
            FontSize = 20, Foreground = TextFaint, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 34), Opacity = 0,
        };
        skip.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(600))
        { BeginTime = TimeSpan.FromMilliseconds(900) });
        _introLayer.Children.Add(skip);

        _introTimer ??= new DispatcherTimer();
        _introTimer.Stop();
        _introTimer.Tick -= IntroTimerTick;
        _introTimer.Tick += IntroTimerTick;
        _introTimer.Interval = TimeSpan.FromMilliseconds(3400);
        _introTimer.Start();
    }

    private static FrameworkElement BuildIntroRing(double size, string color, double opacity, double thickness, double dashGap, int dir)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)) { Opacity = opacity };
        brush.Freeze();
        var ellipse = new Ellipse
        {
            Width = size, Height = size,
            Stroke = brush, StrokeThickness = thickness,
            StrokeDashArray = new DoubleCollection { 2, dashGap },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
        };
        var rot = new RotateTransform(0);
        ellipse.RenderTransform = rot;
        rot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360 * dir, TimeSpan.FromSeconds(26))
        { RepeatBehavior = RepeatBehavior.Forever });
        return ellipse;
    }

    private void IntroTimerTick(object? sender, EventArgs e) => FinishIntro(false);

    private void FinishIntro(bool skipped)
    {
        if (!_introActive) return;
        _introActive = false;
        _introTimer?.Stop();
        _introLayer.IsHitTestVisible = false;
        if (skipped)
        {
            _introLayer.BeginAnimation(OpacityProperty, null);
            _introLayer.Visibility = Visibility.Collapsed;
            _introLayer.Children.Clear();
            RevealAfterIntro();
            return;
        }
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(560))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
        };
        fade.Completed += (_, _) =>
        {
            _introLayer.Visibility = Visibility.Collapsed;
            _introLayer.Children.Clear();
            _introLayer.Opacity = 1;
        };
        _introLayer.BeginAnimation(OpacityProperty, fade);
        RevealAfterIntro();
    }

    private void RevealAfterIntro()
    {
        if (_showStarted) return;
        _showStarted = true;
        SetMode(_mode);
        Focus();
    }

    /// <summary>把内嵌的 V2 热血版 SVG 写到数据目录，用隐藏 WebView2 播放（关闭自动播放限制）。</summary>
    private async Task StartMusicAsync()
    {
        try
        {
            var folder = System.IO.Path.Combine(App.DataRoot, "showcase-music");
            System.IO.Directory.CreateDirectory(folder);
            var svgPath = System.IO.Path.Combine(folder, "showcase-v2.svg");
            using (var stream = typeof(ScoreShowcaseWindow).Assembly.GetManifestResourceStream("Nova.Browser.ShowcaseMusicV2.svg"))
            {
                if (stream is null) return;
                using var fs = System.IO.File.Create(svgPath);
                stream.CopyTo(fs);
            }
            if (Content is not Grid rootGrid) return;
            _musicView = new WebView2
            {
                CreationProperties = new CoreWebView2CreationProperties
                {
                    UserDataFolder = System.IO.Path.Combine(folder, "wv2"),
                    AdditionalBrowserArguments = "--no-first-run --no-default-browser-check --autoplay-policy=no-user-gesture-required",
                },
            };
            _musicHost = new WindowsFormsHost
            {
                Width = 1, Height = 1,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
            };
            _musicHost.Child = _musicView;
            rootGrid.Children.Add(_musicHost);
            await _musicView.EnsureCoreWebView2Async();
            var core = _musicView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            var nav = new TaskCompletionSource<bool>();
            core.NavigationCompleted += (_, args) => nav.TrySetResult(args.IsSuccess);
            core.Navigate(new Uri(svgPath).AbsoluteUri);
            await Task.WhenAny(nav.Task, Task.Delay(8000));
            if (!nav.Task.IsCompleted || !nav.Task.Result) return;
            _musicReady = true;
            await Task.Delay(180);
            if (_soundOn && !_musicPlaying)
            {
                await SetMusicPlayingAsync(true);
                // AudioContext 有时首次 resume 是异步的：稍后再触发一次，确保出声
                await Task.Delay(350);
                if (_soundOn) await SetMusicPlayingAsync(true);
            }
        }
        catch { _musicReady = false; }
    }

    /// <summary>直接调用 SVG 暴露的 __novaStart / __novaStop（不依赖 SVGElement.click，避免不可靠）。</summary>
    private async Task SetMusicPlayingAsync(bool on)
    {
        try
        {
            if (!_musicReady || _musicView?.CoreWebView2 is null) return;
            var script = on
                ? "(function(){ if(window.__novaStart){ window.__novaStart(); return 'started'; } var b=document.getElementById('playBtn'); if(b){ b.dispatchEvent(new MouseEvent('click',{bubbles:true,cancelable:true,view:window})); } return 'clicked'; })()"
                : "(function(){ if(window.__novaStop){ window.__novaStop(); return 'stopped'; } var b=document.getElementById('playBtn'); if(b){ b.dispatchEvent(new MouseEvent('click',{bubbles:true,cancelable:true,view:window})); } return 'clicked'; })()";
            await _musicView.CoreWebView2.ExecuteScriptAsync(script);
            _musicPlaying = on;
        }
        catch { }
    }

    private async Task PollSpectrumAsync()
    {
        if (_spectrumBusy || !_musicReady || _musicView?.CoreWebView2 is null) return;
        _spectrumBusy = true;
        try
        {
            var raw = await _musicView.CoreWebView2.ExecuteScriptAsync("window.__novaEq || []");
            if (!string.IsNullOrEmpty(raw) && raw.Length > 4)
            {
                var values = JsonSerializer.Deserialize<double[]>(raw);
                if (values is { Length: > 0 }) _spectrum.SetTargets(values);
            }
        }
        catch { }
        finally { _spectrumBusy = false; }
    }

    private void CycleMode()
    {
        var idx = Array.FindIndex(ModeLabels, x => x.Mode == _mode);
        SetMode(ModeLabels[(idx + 1) % ModeLabels.Length].Mode);
    }

    // ==================== 群雄争霸（经典榜单） ====================

    private void ShowPage(int index)
    {
        if (_pages.Count == 0) return;
        _classicIndex = Math.Max(0, Math.Min(index, _pages.Count - 1));
        var page = _pages[_classicIndex];
        _secTitle.Text = page.Title;
        _secTitle.Foreground = page.Tier switch
        {
            Tier.Perfect => AccentGold,
            Tier.Excellent => AccentBlue,
            Tier.Pass => AccentGreen,
            Tier.Effort => AccentOrange,
            _ => TextPrimary,
        };
        _secSub.Text = page.Subtitle;
        _pageNo.Text = $"{_classicIndex + 1} / {_pages.Count}";

        _content.Children.Clear();
        _fx.Children.Clear();
        if (page.Tier == Tier.Overview) RenderOverview();
        else RenderCards(page);
        if (page.Tier == Tier.Perfect) PlayConfetti(56);
        PlaySfx(page.Tier == Tier.Perfect ? "fanfare" : "whoosh");
        if (_autoTimer.IsEnabled) { _autoTimer.Stop(); _autoTimer.Start(); }
    }

    private void ToggleAuto()
    {
        if (_autoTimer.IsEnabled) StopAuto();
        else
        {
            _autoTimer.Start();
            if (_autoButton is not null) _autoButton.Content = MakeButtonText("自动播放：开", Brushes.White);
        }
    }

    private void StopAuto()
    {
        _autoTimer.Stop();
        if (_autoButton is not null) _autoButton.Content = MakeButtonText("自动播放：关", TextPrimary);
    }

    private void RenderOverview()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var avg = _rows.Count > 0 ? _rows.Average(r => r.Total) : 0;
        var passRate = _rows.Count > 0 ? _rows.Count(r => r.Rate >= 60) * 100.0 / _rows.Count : 0;
        var excRate = _rows.Count > 0 ? _rows.Count(r => r.Rate >= 80) * 100.0 / _rows.Count : 0;
        var perfect = _rows.Count(r => _full > 0 && r.Total >= _full - 0.01);
        var excellentAll = _rows.Count(r => r.Rate >= 80);
        var pass = _rows.Count(r => r.Rate >= 60 && r.Rate < 80);
        var effort = _rows.Count(r => r.Rate < 60);

        var stats = new UniformGrid { Columns = 4 };
        stats.Children.Add(StatCard("平均分", avg.ToString("0.#"), "满分 " + _full.ToString("0.#") + " 分", AccentBlue));
        stats.Children.Add(StatCard("参考人数", $"{_rows.Count} 人", "本场已判分答卷", TextPrimary));
        stats.Children.Add(StatCard("及格率", $"{passRate:0}%", "60% 及以上", AccentGreen));
        stats.Children.Add(StatCard("优秀率", $"{excRate:0}%", "80% 及以上", AccentGold));
        Grid.SetRow(stats, 0);
        grid.Children.Add(stats);

        var dist = new UniformGrid { Columns = 4 };
        dist.Children.Add(TierCard("满分", perfect, AccentGold));
        dist.Children.Add(TierCard("优秀（80%+）", excellentAll, AccentBlue));
        dist.Children.Add(TierCard("及格（60%+）", pass, AccentGreen));
        dist.Children.Add(TierCard("待提升", effort, AccentOrange));
        Grid.SetRow(dist, 1);
        grid.Children.Add(dist);
        _content.Children.Add(grid);

        var i = 0;
        foreach (UIElement child in stats.Children) AnimateIn(child, i++);
        foreach (UIElement child in dist.Children) AnimateIn(child, i++);
    }

    private static Border StatCard(string label, string value, string sub, Brush accent)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = label, FontSize = 30, Foreground = TextMuted,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = value, FontSize = 92, FontWeight = FontWeights.Bold, Foreground = accent,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0),
        });
        panel.Children.Add(new TextBlock
        {
            Text = sub, FontSize = 24, Foreground = TextFaint,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0),
        });
        return new Border
        {
            Margin = new Thickness(16),
            CornerRadius = new CornerRadius(26),
            BorderThickness = new Thickness(2),
            BorderBrush = BorderDark,
            Background = CardDark,
            Child = panel,
        };
    }

    private static Border TierCard(string label, int count, Brush accent)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = count.ToString(), FontSize = 104, FontWeight = FontWeights.Bold, Foreground = accent,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = label, FontSize = 32, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0),
        });
        return new Border
        {
            Margin = new Thickness(16),
            CornerRadius = new CornerRadius(26),
            BorderThickness = new Thickness(3),
            BorderBrush = accent,
            Background = CardDark,
            Child = panel,
        };
    }

    private void RenderCards(PageModel page)
    {
        var grid = new UniformGrid { Columns = page.Tier == Tier.Perfect ? 3 : 4 };
        var order = 0;
        foreach (var s in page.Items)
        {
            var card = page.Tier switch
            {
                Tier.Perfect => BuildPerfectCard(s),
                Tier.Excellent => BuildExcellentCard(s),
                Tier.Pass => BuildPassCard(s),
                _ => BuildEffortCard(s),
            };
            grid.Children.Add(card);
            AnimateIn(card, order++);
        }
        _content.Children.Add(grid);
    }

    private Border BuildPerfectCard(ShowStudent s)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(PulseBadge("★ 满 分 ★", 30, GoldBadge, strong: true));
        panel.Children.Add(new TextBlock
        {
            Text = s.Name,
            FontSize = 56,
            FontWeight = FontWeights.Bold,
            Foreground = GoldInk,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 10, 0, 0),
        });
        var meta = MetaLine(s);
        if (meta.Length > 0)
            panel.Children.Add(new TextBlock
            {
                Text = meta, FontSize = 24, Foreground = GoldMeta,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0),
            });
        panel.Children.Add(new TextBlock
        {
            Text = $"满分 {_full:0.#} 分 · 100%",
            FontSize = 36,
            FontWeight = FontWeights.Bold,
            Foreground = GoldInk,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 0),
        });
        return new Border
        {
            Margin = new Thickness(16),
            CornerRadius = new CornerRadius(28),
            BorderThickness = new Thickness(4),
            BorderBrush = Frozen("#FFF3C4"),
            Background = GoldGradient,
            Child = panel,
        };
    }

    private Border BuildExcellentCard(ShowStudent s)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = "★ 优秀", FontSize = 28, FontWeight = FontWeights.Bold, Foreground = AccentGold,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = s.Name, FontSize = 42, FontWeight = FontWeights.Bold, Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 8, 0, 0),
        });
        var meta = MetaLine(s);
        if (meta.Length > 0)
            panel.Children.Add(new TextBlock
            {
                Text = meta, FontSize = 22, Foreground = BlueSoft,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0),
            });
        panel.Children.Add(new TextBlock
        {
            Text = $"{s.Total:0.#} 分 · {s.Rate:0}%",
            FontSize = 34,
            FontWeight = FontWeights.Bold,
            Foreground = AccentBlue,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0),
        });
        return new Border
        {
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(24),
            BorderThickness = new Thickness(2.5),
            BorderBrush = AccentBlue,
            Background = BlueCard,
            Child = panel,
        };
    }

    private Border BuildPassCard(ShowStudent s)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = s.Name, FontSize = 38, FontWeight = FontWeights.Bold, Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"{s.Total:0.#} 分 · {s.Rate:0}%",
            FontSize = 30, FontWeight = FontWeights.SemiBold, Foreground = AccentGreen,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0),
        });
        panel.Children.Add(new TextBlock
        {
            Text = Phrase(s.Name, PassPhrases),
            FontSize = 23, Foreground = GreenSoft,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        return new Border
        {
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(24),
            BorderThickness = new Thickness(2.5),
            BorderBrush = AccentGreen,
            Background = GreenCard,
            Child = panel,
        };
    }

    private Border BuildEffortCard(ShowStudent s)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = s.Name, FontSize = 38, FontWeight = FontWeights.Bold, Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        panel.Children.Add(new TextBlock
        {
            Text = Phrase(s.Name, EffortPhrases),
            FontSize = 25, FontWeight = FontWeights.SemiBold, Foreground = OrangeSoft,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var gap = _full > 0 ? Math.Max(0, _full * 0.6 - s.Total) : 0;
        if (gap > 0.01)
            panel.Children.Add(new TextBlock
            {
                Text = $"{s.Total:0.#} 分 · 距及格还差 {gap:0.#} 分",
                FontSize = 22, Foreground = OrangeMuted,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0),
            });
        return new Border
        {
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(24),
            BorderThickness = new Thickness(2.5),
            BorderBrush = AccentOrange,
            Background = OrangeCard,
            Child = panel,
        };
    }

    // ==================== 王者归来（星光红毯） ====================

    private void BuildRunwayLayer()
    {
        BuildBackdrop(stars: true, beams: true);
        _runwayLayer.Children.Clear();
        _runwayCenter.Children.Clear();
        _runwayCenter.HorizontalAlignment = HorizontalAlignment.Center;
        _runwayCenter.VerticalAlignment = VerticalAlignment.Center;
        _runwayCenter.IsHitTestVisible = false;

        var glow = new Ellipse
        {
            Width = 1150, Height = 1150,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Fill = RadialGlow("#5AFFE08A", "#00FFE08A"),
            Opacity = 0.55,
        };
        var gs = new ScaleTransform(1, 1);
        glow.RenderTransformOrigin = new Point(0.5, 0.5);
        glow.RenderTransform = gs;
        gs.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 1.12, TimeSpan.FromSeconds(3.2))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        gs.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 1.12, TimeSpan.FromSeconds(3.2))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        _runwayLayer.Children.Add(glow);
        _runwayLayer.Children.Add(_runwayCenter);

        _rwCounter.HorizontalAlignment = HorizontalAlignment.Left;
        _rwCounter.VerticalAlignment = VerticalAlignment.Top;
        _rwCounter.Margin = new Thickness(64, 46, 0, 0);
        _runwayLayer.Children.Add(_rwCounter);
        _runwayLayer.Children.Add(BuildTopRightExam());

        _modeRoot.Visibility = Visibility.Visible;
        _modeRoot.Children.Add(_runwayLayer);
    }

    private StackPanel BuildTopRightExam()
    {
        var topRight = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 42, 64, 0),
            MaxWidth = 720,
            IsHitTestVisible = false,
        };
        topRight.Children.Add(new TextBlock
        {
            Text = _examTitle, FontSize = 30, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (_examSub.Length > 0)
            topRight.Children.Add(new TextBlock
            {
                Text = _examSub, FontSize = 22, Foreground = TextMuted,
                HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0),
            });
        return topRight;
    }

    private void StepRunway(int delta)
    {
        if (_runway.Count == 0) return;
        ShowRunwayStudent(_runwayIndex + delta);
        if (!_runwayPaused) { _runwayTimer.Stop(); _runwayTimer.Start(); }
    }

    private void ToggleRunwayPause()
    {
        _runwayPaused = !_runwayPaused;
        if (_runwayPaused) _runwayTimer.Stop();
        else { _runwayTimer.Start(); ShowRunwayStudent(_runwayIndex); }
        if (_pauseButton is not null)
            _pauseButton.Content = MakeButtonText(_runwayPaused ? "继续" : "暂停", _runwayPaused ? AccentGold : TextPrimary);
    }

    private void ShowRunwayStudent(int index)
    {
        if (_runway.Count == 0) return;
        var count = _runway.Count;
        _runwayIndex = ((index % count) + count) % count;
        var (s, tier) = _runway[_runwayIndex];
        var accent = TierAccent(tier);
        _rwCounter.Text = $"★ 王者归来 · 第 {_runwayIndex + 1} / {count} 位";
        _rwCounter.Foreground = accent;

        _runwayCenter.Children.Clear();
        _fx.Children.Clear();

        // 光爆涟漪
        var ripple = new Ellipse
        {
            Width = 620, Height = 620,
            Stroke = accent,
            StrokeThickness = 10,
            Opacity = 0.0,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        var rs = new ScaleTransform(0.25, 0.25);
        ripple.RenderTransformOrigin = new Point(0.5, 0.5);
        ripple.RenderTransform = rs;
        ripple.BeginAnimation(OpacityProperty, new DoubleAnimation(0.95, 0, TimeSpan.FromMilliseconds(850)));
        rs.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.25, 2.7, TimeSpan.FromMilliseconds(850))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        rs.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.25, 2.7, TimeSpan.FromMilliseconds(850))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        _runwayCenter.Children.Add(ripple);

        // 闪白（按层级颜色）
        var flash = new Rectangle { Width = 1920, Height = 1080, Fill = accent, Opacity = 0.22 };
        flash.BeginAnimation(OpacityProperty, new DoubleAnimation(0.22, 0, TimeSpan.FromMilliseconds(520))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        _fx.Children.Add(flash);

        var panel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var badgeText = tier switch
        {
            Tier.Perfect => "★ 满 分 闪 耀 ★",
            Tier.Excellent => "★ 优 秀 之 星 ★",
            Tier.Pass => "稳 步 前 行",
            _ => "未 来 可 期",
        };
        panel.Children.Add(PulseBadge(badgeText, 46, accent, strong: tier == Tier.Perfect || tier == Tier.Excellent));

        var nameBlock = new TextBlock
        {
            Text = s.Name,
            FontSize = 148,
            FontWeight = FontWeights.Bold,
            Foreground = tier == Tier.Perfect ? AccentGold : TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 1760,
            Margin = new Thickness(0, 18, 0, 0),
        };
        var ns = new ScaleTransform(1.55, 1.55);
        nameBlock.RenderTransformOrigin = new Point(0.5, 0.5);
        nameBlock.RenderTransform = ns;
        ns.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1.55, 1, TimeSpan.FromMilliseconds(620))
            {
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 },
            });
        ns.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1.55, 1, TimeSpan.FromMilliseconds(620))
            {
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 },
            });
        panel.Children.Add(nameBlock);

        var meta = MetaLine(s);
        if (meta.Length > 0)
            panel.Children.Add(new TextBlock
            {
                Text = meta, FontSize = 38, Foreground = TextMuted,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0),
            });

        var scoreText = tier == Tier.Perfect
            ? $"满分 {_full:0.#} 分 · 100%"
            : $"{s.Total:0.#} 分 · {s.Rate:0}%";
        panel.Children.Add(new TextBlock
        {
            Text = scoreText, FontSize = 70, FontWeight = FontWeights.Bold, Foreground = accent,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 24, 0, 0),
        });

        AddEncouragement(panel, s, tier, 44, 40);

        panel.Opacity = 0;
        var ty = new TranslateTransform(0, 120);
        panel.RenderTransform = ty;
        panel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        ty.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(120, 0, TimeSpan.FromMilliseconds(560))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        _runwayCenter.Children.Add(panel);

        if (tier == Tier.Perfect) PlayConfetti(72);
        else if (tier == Tier.Excellent) PlayConfetti(26);
        PlaySfx(tier == Tier.Perfect ? "fanfare" : "ding");
    }

    /// <summary>及格 / 未及格的鼓励语 + 未及格时补一句「距及格还差 X 分」。</summary>
    private void AddEncouragement(StackPanel panel, ShowStudent s, Tier tier, double phraseSize, double gapSize)
    {
        var phrase = tier switch
        {
            Tier.Pass => Phrase(s.Name, PassPhrases),
            Tier.Effort => Phrase(s.Name, EffortPhrases),
            _ => "",
        };
        if (phrase.Length > 0)
            panel.Children.Add(new TextBlock
            {
                Text = phrase, FontSize = phraseSize, FontWeight = FontWeights.SemiBold,
                Foreground = tier == Tier.Pass ? GreenSoft : OrangeSoft,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 20, 0, 0),
            });
        if (tier == Tier.Effort && _full > 0)
        {
            var gap = Math.Max(0, _full * 0.6 - s.Total);
            panel.Children.Add(new TextBlock
            {
                Text = gap > 0.01 ? $"距及格只差 {gap:0.#} 分，加油！" : "已经及格，继续冲！",
                FontSize = gapSize, Foreground = OrangeMuted,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0),
            });
        }
    }

    private static Brush TierAccent(Tier tier) => tier switch
    {
        Tier.Perfect => AccentGold,
        Tier.Excellent => AccentBlue,
        Tier.Pass => AccentGreen,
        _ => AccentOrange,
    };

    // ==================== 群星璀璨（片尾字幕：按行缓存位图滚动） ====================

    private void BuildCreditsLayer()
    {
        BuildBackdrop(stars: true, beams: false);

        _creditBlocks.Clear();
        _creditTops = [];
        _creditBitmaps.Clear();
        _creditShown.Clear();
        _creditsStrip.Children.Clear();
        _creditWinMin = _creditWinMax = -1;

        BuildCreditBlocks();
        _creditTops = new double[_creditBlocks.Count];
        var y = 0.0;
        for (var i = 0; i < _creditBlocks.Count; i++)
        {
            _creditTops[i] = y;
            y += _creditBlocks[i].Height;
        }
        _creditsTotal = y;

        _creditsStrip.RenderTransform = _creditsShift;
        _creditsShift.Y = 1080;
        _creditsOffset = 1080;

        _creditsHost.Children.Clear();
        _creditsHost.Children.Add(_creditsStrip);
        if (_creditsHost.OpacityMask is null)
        {
            var mask = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.0));
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.09));
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.82));
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 1.0));
            _creditsHost.OpacityMask = mask;
        }

        _modeRoot.Visibility = Visibility.Visible;
        _modeRoot.Children.Add(_creditsHost);
    }

    private void BuildCreditBlocks()
    {
        void Spacer(double h) => _creditBlocks.Add(new CreditBlock { Height = h });

        void Lines(string? big, double bigSize, Brush bigColor, FontWeight bigWeight,
            string? mid = null, double midSize = 0, Brush? midColor = null, FontWeight? midWeight = null,
            string? sub = null, double subSize = 0, Brush? subColor = null, FontWeight? subWeight = null,
            Brush? accent = null, double padTop = 0)
        {
            double h = padTop;
            if (!string.IsNullOrEmpty(big)) h += bigSize * 1.55 + 8;
            if (!string.IsNullOrEmpty(mid)) h += midSize * 1.55 + 6;
            if (!string.IsNullOrEmpty(sub)) h += subSize * 1.55 + 4;
            if (accent is not null) h += 30;
            _creditBlocks.Add(new CreditBlock
            {
                Height = h, PadTop = padTop,
                BigText = big, BigSize = bigSize, BigColor = bigColor, BigWeight = bigWeight,
                MidText = mid, MidSize = midSize, MidColor = midColor ?? TextMuted, MidWeight = midWeight ?? FontWeights.Normal,
                SubText = sub, SubSize = subSize, SubColor = subColor ?? TextMuted, SubWeight = subWeight ?? FontWeights.Normal,
                Accent = accent,
            });
        }

        Spacer(100);
        Lines(_examTitle, 92, TextPrimary, FontWeights.Bold);
        if (_examSub.Length > 0) Lines(_examSub, 38, TextMuted, FontWeights.Normal);
        Lines("— 成 绩 表 彰 —", 46, AccentGold, FontWeights.SemiBold, padTop: 16);

        AddCreditSection(Tier.Perfect, "★ 满 分 闪 耀 ★", $"满分 {_full:0.#} 分 · 全班榜样", AccentGold);
        AddCreditSection(Tier.Excellent, "★ 优 秀 之 星 ★", "得分率 80% 以上 · 再接再厉", AccentBlue);
        AddCreditSection(Tier.Pass, "稳 步 前 行", "得分率 60% 以上 · 继续加油", AccentGreen);
        AddCreditSection(Tier.Effort, "未 来 可 期", "别灰心 · 下次一定行", AccentOrange);

        Spacer(100);
        Lines("继续努力，下次更棒！", 86, AccentGold, FontWeights.Bold,
            "每一份认真，都值得被看见", 40, TextMuted);
        Spacer(280);
    }

    private void AddCreditSection(Tier tier, string title, string subtitle, Brush accent)
    {
        var items = _rows.Where(s => TierOf(s) == tier)
            .OrderByDescending(s => s.Total)
            .ThenBy(s => s.Name, StringComparer.CurrentCulture)
            .ToList();
        if (items.Count == 0) return;
        _creditBlocks.Add(new CreditBlock { Height = 110 });
        _creditBlocks.Add(new CreditBlock
        {
            Height = 108 * 1.55 + 8 + 36 * 1.55 + 6 + 30,
            BigText = title, BigSize = 108, BigColor = accent, BigWeight = FontWeights.Bold,
            MidText = subtitle, MidSize = 36, MidColor = TextMuted,
            Accent = accent,
        });
        foreach (var s in items)
        {
            var meta = MetaLine(s);
            var score = tier == Tier.Perfect ? $"满分 {_full:0.#} 分 · 100%" : $"{s.Total:0.#} 分 · {s.Rate:0}%";
            var line = score + (meta.Length > 0 ? "  ·  " + meta : "");
            var phrase = tier switch
            {
                Tier.Pass => Phrase(s.Name, PassPhrases),
                Tier.Effort => Phrase(s.Name, EffortPhrases),
                _ => null,
            };
            var block = new CreditBlock { PadTop = 26 };
            double h = block.PadTop;
            block.BigText = s.Name;
            block.BigSize = 76;
            block.BigColor = tier == Tier.Perfect ? AccentGold : TextPrimary;
            block.BigWeight = FontWeights.Bold;
            h += 76 * 1.55 + 8;
            block.MidText = line;
            block.MidSize = 34;
            block.MidColor = tier switch
            {
                Tier.Perfect => GoldMeta,
                Tier.Excellent => BlueSoft,
                Tier.Pass => GreenSoft,
                _ => OrangeMuted,
            };
            h += 34 * 1.55 + 6;
            if (phrase is not null)
            {
                block.SubText = phrase;
                block.SubSize = 30;
                block.SubColor = tier == Tier.Pass ? GreenSoft : OrangeSoft;
                h += 30 * 1.55 + 4;
            }
            block.Height = h;
            _creditBlocks.Add(block);
        }
    }

    private static FrameworkElement BuildCreditVisual(CreditBlock b)
    {
        var canvas = new Canvas { Width = 1920, Height = Math.Max(1, b.Height) };
        var y = b.PadTop;
        void Add(string? text, double size, Brush color, FontWeight weight, double extraGap)
        {
            if (string.IsNullOrEmpty(text)) return;
            var tb = new TextBlock
            {
                Text = text,
                FontSize = size,
                Foreground = color,
                FontWeight = weight,
                Width = 1920,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            Canvas.SetLeft(tb, 0);
            Canvas.SetTop(tb, y);
            canvas.Children.Add(tb);
            y += size * 1.55 + extraGap;
        }
        Add(b.BigText, b.BigSize, b.BigColor, b.BigWeight, 8);
        Add(b.MidText, b.MidSize, b.MidColor, b.MidWeight, 6);
        Add(b.SubText, b.SubSize, b.SubColor, b.SubWeight, 4);
        if (b.Accent is not null)
        {
            var line = new Border
            {
                Width = 520,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = b.Accent,
                Opacity = 0.75,
            };
            Canvas.SetLeft(line, (1920 - 520) / 2);
            Canvas.SetTop(line, y + 14);
            canvas.Children.Add(line);
        }
        return canvas;
    }

    /// <summary>把一行字幕渲染成位图缓存：滚动时每帧只需平移几张位图，不再每帧重排重画上百个文字块。</summary>
    private BitmapSource RenderCreditBlock(int index)
    {
        var b = _creditBlocks[index];
        var h = (int)Math.Ceiling(Math.Max(1, b.Height));
        var visual = BuildCreditVisual(b);
        visual.Measure(new Size(1920, h));
        visual.Arrange(new Rect(0, 0, 1920, h));
        visual.UpdateLayout();
        var rtb = new RenderTargetBitmap(1920, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>只维护视口附近几张位图（提前 240px 预渲染），缓存上限 18 张，低内存也不卡。</summary>
    private void UpdateCreditsWindow()
    {
        var n = _creditBlocks.Count;
        if (n == 0) return;
        var top = -_creditsOffset;
        var bottom = top + 1080;
        const double pre = 240;
        var first = 0;
        while (first < n && _creditTops[first] + _creditBlocks[first].Height <= top - 60) first++;
        var last = first;
        while (last < n && _creditTops[last] < bottom + pre) last++;
        var keepMin = Math.Max(0, first - 1);
        var keepMax = Math.Min(n, last + 1);
        if (keepMin == _creditWinMin && keepMax == _creditWinMax) return;
        _creditWinMin = keepMin;
        _creditWinMax = keepMax;

        if (_creditShown.Count > 0)
        {
            foreach (var idx in _creditShown.Keys.ToList())
                if (idx < keepMin || idx >= keepMax)
                {
                    _creditsStrip.Children.Remove(_creditShown[idx]);
                    _creditShown.Remove(idx);
                }
        }
        for (var i = keepMin; i < keepMax; i++)
        {
            if (_creditShown.ContainsKey(i)) continue;
            if (!_creditBitmaps.TryGetValue(i, out var bmp))
            {
                bmp = RenderCreditBlock(i);
                _creditBitmaps[i] = bmp;
            }
            var img = new Image
            {
                Source = bmp,
                Width = 1920,
                Height = _creditBlocks[i].Height,
                Stretch = Stretch.Fill,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(img, 0);
            Canvas.SetTop(img, _creditTops[i]);
            _creditsStrip.Children.Add(img);
            _creditShown[i] = img;
        }
        // 淘汰窗口外的旧位图（只保留 18 张，避免了整卷 100 多行位图占满内存）
        if (_creditBitmaps.Count > 22)
        {
            foreach (var key in _creditBitmaps.Keys.Where(k => !_creditShown.ContainsKey(k))
                         .OrderBy(k => k).Take(_creditBitmaps.Count - 18).ToList())
                _creditBitmaps.Remove(key);
        }
    }

    private void RestartCredits()
    {
        _creditsOffset = 1080;
        _creditsShift.Y = 1080;
        _creditWinMin = _creditWinMax = -1;
        UpdateCreditsWindow();
        _creditsPaused = false;
        if (_pauseButton is not null) _pauseButton.Content = MakeButtonText("暂停", TextPrimary);
    }

    private void AdjustCreditsSpeed(double delta)
    {
        _creditsSpeed = Math.Max(60, Math.Min(360, _creditsSpeed + delta));
    }

    private void ToggleCreditsPause()
    {
        _creditsPaused = !_creditsPaused;
        if (_pauseButton is not null)
            _pauseButton.Content = MakeButtonText(_creditsPaused ? "继续" : "暂停", _creditsPaused ? AccentGold : TextPrimary);
    }

    // ==================== 金榜题名（领奖台） ====================

    private void BuildPodiumLayer()
    {
        BuildBackdrop(stars: true, beams: true);
        _podiumLayer.Children.Clear();
        _podiumContent.Children.Clear();
        _podiumContent.Margin = new Thickness(70, 150, 70, 130);

        var glow = new Ellipse
        {
            Width = 1250, Height = 1250,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = RadialGlow("#55FFD54F", "#00FFD54F"),
            IsHitTestVisible = false,
            Opacity = 0.5,
        };
        var gs = new ScaleTransform(1, 1);
        glow.RenderTransformOrigin = new Point(0.5, 0.5);
        glow.RenderTransform = gs;
        gs.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 1.1, TimeSpan.FromSeconds(3.4))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        gs.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 1.1, TimeSpan.FromSeconds(3.4))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        _podiumLayer.Children.Add(glow);

        _podiumContent.HorizontalAlignment = HorizontalAlignment.Stretch;
        _podiumContent.VerticalAlignment = VerticalAlignment.Stretch;
        _podiumLayer.Children.Add(_podiumContent);

        _pdCounter.HorizontalAlignment = HorizontalAlignment.Left;
        _pdCounter.VerticalAlignment = VerticalAlignment.Top;
        _pdCounter.Margin = new Thickness(64, 46, 0, 0);
        _podiumLayer.Children.Add(_pdCounter);
        _podiumLayer.Children.Add(BuildTopRightExam());

        _modeRoot.Visibility = Visibility.Visible;
        _modeRoot.Children.Add(_podiumLayer);
    }

    private void ShowPodiumPage(int page)
    {
        _podiumPage = Math.Max(0, Math.Min(page, Math.Max(0, _podiumPages - 1)));
        var showPodium = _podiumPage == 0 && _ranked.Count > 0;
        _pdCounter.Text = $"★ 金榜题名 · 第 {_podiumPage + 1} / {_podiumPages} 页";
        _pdCounter.Foreground = AccentGold;

        _podiumContent.Children.Clear();
        _fx.Children.Clear();
        if (showPodium) RenderPodiumTop();
        else RenderPodiumList();

        if (showPodium) PlayConfetti(72);
        PlaySfx(showPodium ? "fanfare" : "whoosh");
        if (_autoTimer.IsEnabled) { _autoTimer.Stop(); _autoTimer.Start(); }
    }

    private void RenderPodiumTop()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.18, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 三甲：第 1 名居中最高，第 2 名左，第 3 名右
        var first = _ranked.FirstOrDefault(x => x.Rank == 1);
        var second = _ranked.FirstOrDefault(x => x.Rank == 2);
        var third = _ranked.FirstOrDefault(x => x.Rank == 3);

        if (first.Student is not null)
        {
            var b = PodiumColumn(first.Student, 1, "状元", 620, GoldGradient, Frozen("#FFF3C4"), GoldInk, GoldMeta);
            Grid.SetColumn(b, 1);
            grid.Children.Add(b);
            AnimatePodium(b, delayMs: 140);
        }
        if (second.Student is not null)
        {
            var b = PodiumColumn(second.Student, 2, "榜眼", 480, SilverGradient, Frozen("#EAF2FA"), Frozen("#1B2838"), Frozen("#41546B"));
            Grid.SetColumn(b, 0);
            grid.Children.Add(b);
            AnimatePodium(b, delayMs: 40);
        }
        if (third.Student is not null)
        {
            var b = PodiumColumn(third.Student, 3, "探花", 410, BronzeGradient, Frozen("#FFE8D2"), Frozen("#3B2410"), Frozen("#6B4423"));
            Grid.SetColumn(b, 2);
            grid.Children.Add(b);
            AnimatePodium(b, delayMs: 90);
        }
        // 舞台反光地面
        var floor = new Border
        {
            Height = 12,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(30, 0, 30, 0),
            CornerRadius = new CornerRadius(6),
            Background = AccentGold,
            Opacity = 0.55,
        };
        Panel.SetZIndex(floor, 0);
        // 把地面放到所有列后面：插到最前
        grid.Children.Insert(0, floor);
        _podiumContent.Children.Add(grid);
    }

    private static Border PodiumColumn(ShowStudent s, int place, string title, double height,
        Brush background, Brush border, Brush ink, Brush subInk)
    {
        var panel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(14, 26, 14, 0),
        };
        if (place == 1)
            panel.Children.Add(PulseBadge("★", 64, subInk, strong: true));
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = place == 1 ? 48 : 42,
            FontWeight = FontWeights.Bold,
            Foreground = subInk,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, place == 1 ? 4 : 18, 0, 0),
        });
        panel.Children.Add(new TextBlock
        {
            Text = s.Name,
            FontSize = place == 1 ? 76 : 60,
            FontWeight = FontWeights.Bold,
            Foreground = ink,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
        });
        var meta = MetaLine(s);
        if (meta.Length > 0)
            panel.Children.Add(new TextBlock
            {
                Text = meta,
                FontSize = 26,
                Foreground = subInk,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0),
            });
        panel.Children.Add(new TextBlock
        {
            Text = $"{s.Total:0.#} 分 · {s.Rate:0}%",
            FontSize = place == 1 ? 52 : 40,
            FontWeight = FontWeights.Bold,
            Foreground = ink,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 16, 0, 0),
        });
        return new Border
        {
            Height = height,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(20, 0, 20, 12),
            CornerRadius = new CornerRadius(28, 28, 6, 6),
            BorderThickness = new Thickness(4),
            BorderBrush = border,
            Background = background,
            Child = panel,
        };
    }

    private static void AnimatePodium(Border b, int delayMs)
    {
        b.Opacity = 0;
        var ty = new TranslateTransform(0, 240);
        b.RenderTransform = ty;
        var begin = TimeSpan.FromMilliseconds(delayMs);
        var dur = TimeSpan.FromMilliseconds(620);
        b.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { BeginTime = begin });
        ty.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(240, 0, dur)
            {
                BeginTime = begin,
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.16 },
            });
    }

    private void RenderPodiumList()
    {
        var rest = _ranked.Skip(3).ToList();
        var start = (_podiumPage - 1) * PodiumListPerPage;
        var items = rest.Skip(start).Take(PodiumListPerPage).ToList();
        if (items.Count == 0) return;

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(100) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = new TextBlock
        {
            Text = "上 榜 英 雄",
            FontSize = 66,
            FontWeight = FontWeights.Bold,
            Foreground = AccentGold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        var board = new UniformGrid { Columns = 4 };
        var order = 0;
        foreach (var (s, tier, rank) in items)
        {
            var accent = TierAccent(tier);
            var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            panel.Children.Add(new TextBlock
            {
                Text = $"第 {rank} 名",
                FontSize = 34,
                FontWeight = FontWeights.Bold,
                Foreground = accent,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            panel.Children.Add(new TextBlock
            {
                Text = s.Name,
                FontSize = 46,
                FontWeight = FontWeights.Bold,
                Foreground = TextPrimary,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 4, 0, 0),
            });
            var meta = MetaLine(s);
            if (meta.Length > 0)
                panel.Children.Add(new TextBlock
                {
                    Text = meta, FontSize = 22, Foreground = TextMuted,
                    HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0),
                });
            panel.Children.Add(new TextBlock
            {
                Text = $"{s.Total:0.#} 分 · {s.Rate:0}%",
                FontSize = 32,
                FontWeight = FontWeights.SemiBold,
                Foreground = accent,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0),
            });
            var card = new Border
            {
                Margin = new Thickness(12),
                CornerRadius = new CornerRadius(22),
                BorderThickness = new Thickness(2),
                BorderBrush = accent,
                Background = CardDark,
                Child = panel,
            };
            board.Children.Add(card);
            AnimateIn(card, order++);
        }
        Grid.SetRow(board, 1);
        grid.Children.Add(board);
        _podiumContent.Children.Add(grid);
    }

    // ==================== 捷报频传（烟花 + 喜报） ====================

    private sealed class FireworksView : FrameworkElement
    {
        private sealed class Dot
        {
            public double X, Y, Vx, Vy, Life, MaxLife, Size;
            public SolidColorBrush Brush = Brushes.White;
        }

        private readonly List<Dot> _dots = new();
        private readonly Random _rnd = new(41);

        public bool HasDots => _dots.Count > 0;

        public void Burst(double x, double y, Color color, int count = 24, double speed = 460)
        {
            for (var i = 0; i < count; i++)
            {
                var ang = _rnd.NextDouble() * Math.PI * 2;
                var sp = speed * (0.3 + _rnd.NextDouble() * 0.95);
                var d = new Dot
                {
                    X = x, Y = y,
                    Vx = Math.Cos(ang) * sp,
                    Vy = Math.Sin(ang) * sp,
                    Life = 0,
                    MaxLife = 0.85 + _rnd.NextDouble() * 0.9,
                    Size = 2.5 + _rnd.NextDouble() * 4.2,
                    Brush = new SolidColorBrush(color),
                };
                d.Brush.Opacity = 1;
                _dots.Add(d);
            }
        }

        public void Advance(double dt)
        {
            if (_dots.Count == 0) return;
            for (var i = _dots.Count - 1; i >= 0; i--)
            {
                var d = _dots[i];
                d.Life += dt;
                if (d.Life >= d.MaxLife) { _dots.RemoveAt(i); continue; }
                d.Vy += 240 * dt;
                var drag = Math.Max(0, 1 - 0.55 * dt);
                d.Vx *= drag;
                d.Vy *= drag;
                d.X += d.Vx * dt;
                d.Y += d.Vy * dt;
                d.Brush.Opacity = Math.Clamp(1 - d.Life / d.MaxLife, 0, 1);
            }
            InvalidateVisual();
        }

        public void Clear()
        {
            _dots.Clear();
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            foreach (var d in _dots)
            {
                var r = d.Size * (0.4 + 0.6 * Math.Clamp(1 - d.Life / d.MaxLife, 0, 1));
                dc.DrawEllipse(d.Brush, null, new Point(d.X, d.Y), r, r);
            }
        }
    }

    private void BuildFireworksLayer()
    {
        BuildBackdrop(stars: true, beams: false);
        _fireworks.Clear();
        _fwClock = 0;
        _fireworksLayer.Children.Clear();
        _fwCenter.Children.Clear();

        _fireworks.Width = 1920;
        _fireworks.Height = 1080;
        _fireworksLayer.Children.Add(_fireworks);

        _fwCenter.HorizontalAlignment = HorizontalAlignment.Center;
        _fwCenter.VerticalAlignment = VerticalAlignment.Center;
        _fwCenter.IsHitTestVisible = false;
        _fireworksLayer.Children.Add(_fwCenter);
        _fwCenter.Width = 1920;
        _fwCenter.Height = 1080;

        _fwCounter.HorizontalAlignment = HorizontalAlignment.Left;
        _fwCounter.VerticalAlignment = VerticalAlignment.Top;
        _fwCounter.Margin = new Thickness(64, 46, 0, 0);
        _fireworksLayer.Children.Add(_fwCounter);
        _fireworksLayer.Children.Add(BuildTopRightExam());

        _modeRoot.Visibility = Visibility.Visible;
        _modeRoot.Children.Add(_fireworksLayer);
    }

    private void StepFireworks(int delta)
    {
        if (_runway.Count == 0) return;
        ShowFireworksStudent(_fwIndex + delta);
        if (!_fwPaused) { _fwTimer.Stop(); _fwTimer.Start(); }
    }

    private void ToggleFireworksPause()
    {
        _fwPaused = !_fwPaused;
        if (_fwPaused) _fwTimer.Stop();
        else { _fwTimer.Start(); ShowFireworksStudent(_fwIndex); }
        if (_pauseButton is not null)
            _pauseButton.Content = MakeButtonText(_fwPaused ? "继续" : "暂停", _fwPaused ? AccentGold : TextPrimary);
    }

    private void ShowFireworksStudent(int index)
    {
        if (_runway.Count == 0) return;
        var count = _runway.Count;
        _fwIndex = ((index % count) + count) % count;
        var (s, tier) = _runway[_fwIndex];
        var accent = TierAccent(tier);
        _fwCounter.Text = $"★ 捷报频传 · 第 {_fwIndex + 1} / {count} 位";
        _fwCounter.Foreground = accent;

        _fwCenter.Children.Clear();
        _fx.Children.Clear();

        // 烟花：按层级颜色在四周炸开
        var color = TierColor(tier);
        _fireworks.Burst(360 + _fwRnd.Next(120), 260 + _fwRnd.Next(120), color, 26, 500);
        _fireworks.Burst(1380 + _fwRnd.Next(120), 220 + _fwRnd.Next(120), color, 26, 500);
        _fireworks.Burst(960, 170, color, 30, 560);

        // 喜报横幅：不及格的同学改发鼓励横幅，不用「喜报」二字
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = tier == Tier.Effort ? "★ 加 油 ★" : "★ 喜  报 ★",
            FontSize = 54,
            FontWeight = FontWeights.Bold,
            Foreground = AccentGold,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        var tierText = tier switch
        {
            Tier.Perfect => "满 分 闪 耀 · 全 班 榜 样",
            Tier.Excellent => "优 秀 之 星 · 80% 以 上",
            Tier.Pass => "稳 步 前 行 · 及 格 以 上",
            _ => "未 来 可 期 · 继 续 加 油",
        };
        panel.Children.Add(new TextBlock
        {
            Text = tierText,
            FontSize = 36,
            FontWeight = FontWeights.SemiBold,
            Foreground = accent,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0),
        });
        panel.Children.Add(new TextBlock
        {
            Text = s.Name,
            FontSize = 100,
            FontWeight = FontWeights.Bold,
            Foreground = tier == Tier.Perfect ? AccentGold : TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 1500,
            Margin = new Thickness(0, 12, 0, 0),
        });
        var meta = MetaLine(s);
        if (meta.Length > 0)
            panel.Children.Add(new TextBlock
            {
                Text = meta, FontSize = 30, Foreground = TextMuted,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0),
            });
        var scoreText = tier == Tier.Perfect
            ? $"满分 {_full:0.#} 分 · 100%"
            : $"{s.Total:0.#} 分 · 得分率 {s.Rate:0}%";
        panel.Children.Add(new TextBlock
        {
            Text = scoreText,
            FontSize = 52,
            FontWeight = FontWeights.Bold,
            Foreground = accent,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 18, 0, 0),
        });
        AddEncouragement(panel, s, tier, 36, 32);

        var frame = new Border
        {
            Width = 1180,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(40, 26, 40, 32),
            CornerRadius = new CornerRadius(28),
            BorderThickness = new Thickness(4),
            BorderBrush = AccentGold,
            Background = ScrollGradient,
            Child = panel,
        };
        // 卷轴入场：从下方升起 + 轻微回弹
        frame.Opacity = 0;
        var ty = new TranslateTransform(0, 150);
        frame.RenderTransformOrigin = new Point(0.5, 0.5);
        frame.RenderTransform = ty;
        frame.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        ty.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(150, 0, TimeSpan.FromMilliseconds(620))
            { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.16 } });
        _fwCenter.Children.Add(frame);
        PlaySfx(tier == Tier.Perfect ? "fanfare" : "boom");
    }

    private static Color TierColor(Tier tier) => tier switch
    {
        Tier.Perfect => Color.FromRgb(0xFF, 0xD5, 0x4F),
        Tier.Excellent => Color.FromRgb(0x38, 0xBD, 0xF8),
        Tier.Pass => Color.FromRgb(0x34, 0xD3, 0x99),
        _ => Color.FromRgb(0xFB, 0x92, 0x3C),
    };

    // ==================== 逐帧驱动（片尾字幕滚动 / 烟花粒子） ====================

    private void OnFrame(object? sender, EventArgs e)
    {
        var now = DateTime.Now.TimeOfDay;
        if (_lastFrame == TimeSpan.MinValue) { _lastFrame = now; return; }
        var dt = (now - _lastFrame).TotalSeconds;
        _lastFrame = now;
        if (dt <= 0 || dt > 0.2) dt = 0.016;

        // 底部频谱在所有模式下都保持起伏（有音频读真实频段，否则柔和律动）
        _spectrum.Update(dt);

        if (_introActive) return;

        if (_mode == ScoreShowcaseMode.Credits)
        {
            if (_creditsPaused) return;
            _creditsOffset -= _creditsSpeed * dt;
            if (_creditsOffset < -_creditsTotal - 120) _creditsOffset = 1080;
            _creditsShift.Y = _creditsOffset;
            UpdateCreditsWindow();
        }
        else if (_mode == ScoreShowcaseMode.Fireworks)
        {
            if (_fwPaused) return;
            _fwClock += dt;
            if (_fwClock >= 0.42)
            {
                _fwClock = 0;
                _fireworks.Burst(220 + _fwRnd.NextDouble() * 1480, 90 + _fwRnd.NextDouble() * 480,
                    FireworksColors[_fwRnd.Next(FireworksColors.Length)], 20, 420);
            }
            _fireworks.Advance(dt);
        }
    }

    private static readonly Color[] FireworksColors =
    [
        Color.FromRgb(0xFF, 0xD5, 0x4F), Color.FromRgb(0xFF, 0x8A, 0x65),
        Color.FromRgb(0x4D, 0xD0, 0xE1), Color.FromRgb(0xF0, 0x62, 0x92),
        Color.FromRgb(0x81, 0xC7, 0x84), Color.FromRgb(0xFF, 0xFF, 0xFF),
    ];

    // ==================== 背景特效 ====================

    private void BuildBackdrop(bool stars, bool beams)
    {
        _backdrop.Children.Clear();
        if (stars)
        {
            var rnd = new Random(23);
            for (var i = 0; i < 54; i++)
            {
                var size = 3 + rnd.Next(5);
                var star = new Ellipse
                {
                    Width = size, Height = size,
                    Fill = Frozen(i % 5 == 0 ? "#FFE08A" : "#CFE3FF"),
                    Opacity = 0.15 + rnd.NextDouble() * 0.35,
                };
                Canvas.SetLeft(star, rnd.NextDouble() * 1920);
                Canvas.SetTop(star, rnd.NextDouble() * 1080);
                var twinkle = new DoubleAnimation(
                    0.15 + rnd.NextDouble() * 0.25, 0.85,
                    TimeSpan.FromMilliseconds(1200 + rnd.Next(1800)))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    BeginTime = TimeSpan.FromMilliseconds(rnd.Next(2500)),
                };
                star.BeginAnimation(OpacityProperty, twinkle);
                _backdrop.Children.Add(star);
            }
        }
        if (beams)
        {
            var defs = new (double X, double Angle, string Color, double Opacity)[]
            {
                (380, -14, "#FFD54F", 0.20),
                (1010, 10, "#38BDF8", 0.16),
                (1550, -9, "#F472B6", 0.15),
            };
            foreach (var (x, angle, color, opacity) in defs)
            {
                var poly = new Polygon
                {
                    Points = new PointCollection([new Point(0, 0), new Point(220, 0), new Point(520, 980), new Point(-300, 980)]),
                    Fill = BeamBrush(color, opacity),
                    IsHitTestVisible = false,
                };
                poly.RenderTransformOrigin = new Point(0.5, 0);
                var rot = new RotateTransform(angle);
                poly.RenderTransform = rot;
                Canvas.SetLeft(poly, x - 110);
                Canvas.SetTop(poly, -40);
                var anim = new DoubleAnimation(angle - 13, angle + 13, TimeSpan.FromSeconds(4.2 + Math.Abs(angle) * 0.08))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                };
                rot.BeginAnimation(RotateTransform.AngleProperty, anim);
                _backdrop.Children.Add(poly);
            }
        }
    }

    private static LinearGradientBrush BeamBrush(string color, double opacity)
    {
        var c = (Color)ColorConverter.ConvertFromString(color);
        var b = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop(Color.FromArgb((byte)(opacity * 255), c.R, c.G, c.B), 0),
                new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1),
            },
        };
        b.Freeze();
        return b;
    }

    private static RadialGradientBrush RadialGlow(string center, string edge)
    {
        var b = new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop((Color)ColorConverter.ConvertFromString(center), 0),
                new GradientStop((Color)ColorConverter.ConvertFromString(edge), 1),
            },
        };
        b.Freeze();
        return b;
    }

    // ==================== 输入 ====================

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        if (_introActive) { FinishIntro(true); e.Handled = true; return; }
        if (e.Key == Key.M) { CycleMode(); e.Handled = true; return; }
        if (e.Key == Key.S) { ToggleSound(); e.Handled = true; return; }
        // 数字键 1-5 直接切模式
        var digit = (int)e.Key;
        if (digit >= (int)Key.D1 && digit <= (int)Key.D5)
        {
            SetMode(ModeLabels[digit - (int)Key.D1].Mode);
            e.Handled = true;
            return;
        }

        switch (_mode)
        {
            case ScoreShowcaseMode.Classic:
                switch (e.Key)
                {
                    case Key.Right:
                    case Key.Down:
                    case Key.PageDown:
                    case Key.Space:
                        ShowPage(_classicIndex + 1);
                        e.Handled = true;
                        break;
                    case Key.Left:
                    case Key.Up:
                    case Key.PageUp:
                        ShowPage(_classicIndex - 1);
                        e.Handled = true;
                        break;
                    case Key.Home:
                        ShowPage(0);
                        e.Handled = true;
                        break;
                    case Key.End:
                        ShowPage(_pages.Count - 1);
                        e.Handled = true;
                        break;
                }
                break;
            case ScoreShowcaseMode.Runway:
                switch (e.Key)
                {
                    case Key.Right:
                    case Key.Down:
                    case Key.PageDown:
                        StepRunway(1);
                        e.Handled = true;
                        break;
                    case Key.Left:
                    case Key.Up:
                    case Key.PageUp:
                        StepRunway(-1);
                        e.Handled = true;
                        break;
                    case Key.Space:
                        ToggleRunwayPause();
                        e.Handled = true;
                        break;
                    case Key.Home:
                        ShowRunwayStudent(0);
                        e.Handled = true;
                        break;
                }
                break;
            case ScoreShowcaseMode.Credits:
                switch (e.Key)
                {
                    case Key.Space:
                        ToggleCreditsPause();
                        e.Handled = true;
                        break;
                    case Key.Up:
                    case Key.Right:
                        AdjustCreditsSpeed(40);
                        e.Handled = true;
                        break;
                    case Key.Down:
                    case Key.Left:
                        AdjustCreditsSpeed(-40);
                        e.Handled = true;
                        break;
                    case Key.Home:
                        RestartCredits();
                        e.Handled = true;
                        break;
                }
                break;
            case ScoreShowcaseMode.Podium:
                switch (e.Key)
                {
                    case Key.Right:
                    case Key.Down:
                    case Key.PageDown:
                    case Key.Space:
                        ShowPodiumPage(_podiumPage + 1);
                        e.Handled = true;
                        break;
                    case Key.Left:
                    case Key.Up:
                    case Key.PageUp:
                        ShowPodiumPage(_podiumPage - 1);
                        e.Handled = true;
                        break;
                    case Key.Home:
                        ShowPodiumPage(0);
                        e.Handled = true;
                        break;
                    case Key.End:
                        ShowPodiumPage(_podiumPages - 1);
                        e.Handled = true;
                        break;
                }
                break;
            case ScoreShowcaseMode.Fireworks:
                switch (e.Key)
                {
                    case Key.Right:
                    case Key.Down:
                    case Key.PageDown:
                        StepFireworks(1);
                        e.Handled = true;
                        break;
                    case Key.Left:
                    case Key.Up:
                    case Key.PageUp:
                        StepFireworks(-1);
                        e.Handled = true;
                        break;
                    case Key.Space:
                        ToggleFireworksPause();
                        e.Handled = true;
                        break;
                    case Key.Home:
                        ShowFireworksStudent(0);
                        e.Handled = true;
                        break;
                }
                break;
        }
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastWheel).TotalMilliseconds < 260) return;
        _lastWheel = now;
        if (_mode == ScoreShowcaseMode.Classic)
        {
            ShowPage(_classicIndex + (e.Delta < 0 ? 1 : -1));
            e.Handled = true;
        }
        else if (_mode == ScoreShowcaseMode.Podium)
        {
            ShowPodiumPage(_podiumPage + (e.Delta < 0 ? 1 : -1));
            e.Handled = true;
        }
    }

    // ==================== 公共小件 ====================

    private static TextBlock PulseBadge(string text, double fontSize, Brush brush, bool strong)
    {
        var badge = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = FontWeights.Bold,
            Foreground = brush,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
        };
        var pulse = new ScaleTransform(1, 1);
        badge.RenderTransformOrigin = new Point(0.5, 0.5);
        badge.RenderTransform = pulse;
        var anim = new DoubleAnimation(1.0, strong ? 1.10 : 1.05, TimeSpan.FromMilliseconds(strong ? 820 : 1100))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        pulse.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        pulse.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        return badge;
    }

    private static string MetaLine(ShowStudent s)
        => string.Join(" · ", new[] { s.ClassName, s.No.Length > 0 ? "学号 " + s.No : "" }.Where(x => x.Length > 0));

    private static readonly string[] PassPhrases =
    [
        "稳扎稳打，再进一步！",
        "基础不错，继续加油！",
        "保持节奏，冲刺优秀！",
        "每一次认真都算数！",
    ];

    private static readonly string[] EffortPhrases =
    [
        "别灰心，下次一定行！",
        "找到错题，迎头赶上！",
        "每天进步一点点！",
        "把基础题拿下就是突破！",
    ];

    /// <summary>按姓名固定挑一句鼓励语（同一人每次展示都一样，不跳来跳去）。</summary>
    private static string Phrase(string name, string[] pool)
    {
        var h = 0;
        foreach (var c in name) h = (h * 31 + c) & 0x7fffffff;
        return pool[h % pool.Length];
    }

    // ==================== 动效 ====================

    private static void AnimateIn(UIElement element, int order)
    {
        if (element is not FrameworkElement fe) return;
        var scale = new ScaleTransform(0.92, 0.92);
        var trans = new TranslateTransform(0, 42);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(trans);
        fe.RenderTransformOrigin = new Point(0.5, 0.5);
        fe.RenderTransform = group;
        fe.Opacity = 0;
        var begin = TimeSpan.FromMilliseconds(Math.Min(order, 14) * 65);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(450));
        fe.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { BeginTime = begin, EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1, dur) { BeginTime = begin, EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1, dur) { BeginTime = begin, EasingFunction = ease });
        trans.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(42, 0, dur) { BeginTime = begin, EasingFunction = ease });
    }

    private void PlayConfetti(int count)
    {
        var rnd = new Random(11 + _runwayIndex * 7 + _podiumPage * 13);
        var colors = new[] { "#FFD54F", "#FF8A65", "#4DD0E1", "#81C784", "#F06292", "#FFFFFF", "#FFB74D" };
        for (var i = 0; i < count; i++)
        {
            var w = 10 + rnd.Next(13);
            var h = 8 + rnd.Next(9);
            var rect = new Rectangle
            {
                Width = w,
                Height = h,
                RadiusX = 2,
                RadiusY = 2,
                Fill = Frozen(colors[rnd.Next(colors.Length)]),
                Opacity = 0.95,
            };
            Canvas.SetLeft(rect, rnd.NextDouble() * 1920);
            Canvas.SetTop(rect, -30);
            var tr = new TranslateTransform(0, 0);
            var rot = new RotateTransform(0, w / 2.0, h / 2.0);
            var group = new TransformGroup();
            group.Children.Add(rot);
            group.Children.Add(tr);
            rect.RenderTransform = group;
            _fx.Children.Add(rect);
            var dur = new Duration(TimeSpan.FromMilliseconds(2300 + rnd.Next(1800)));
            var begin = TimeSpan.FromMilliseconds(rnd.Next(550));
            tr.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 1180, dur) { BeginTime = begin });
            tr.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, -100 + rnd.Next(200), dur) { BeginTime = begin });
            rot.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360 + rnd.Next(720), dur) { BeginTime = begin });
        }
    }

    private void PlaySfx(string name)
    {
        if (_soundOn) SoundFx.Play(name);
    }

    /// <summary>
    /// 纯代码合成音效（借鉴 Qwen-SVG 的 CodeAudio 思路：不依赖任何外部音频素材，代码即声音）：
    /// 用简单正弦波/包络现场生成 PCM，内存 WAV 交给系统异步播放，零资源、零外链、断网可用。
    /// </summary>
    private static class SoundFx
    {
        [DllImport("winmm.dll")]
        private static extern bool PlaySound(IntPtr data, IntPtr mod, uint flags);
        private const uint SND_ASYNC = 0x0001, SND_NODEFAULT = 0x0002, SND_MEMORY = 0x0004;
        private const int Rate = 22050;
        private static readonly Dictionary<string, IntPtr> Cache = new();
        private static readonly List<GCHandle> Pinned = new();
        private static readonly object Gate = new();

        public static void Play(string name)
        {
            IntPtr ptr;
            lock (Gate)
            {
                if (!Cache.TryGetValue(name, out ptr))
                {
                    var wav = Build(name);
                    // 异步播放期间内存必须保持有效：把 WAV 数组固定住（只占几 KB，随进程存活）
                    var handle = GCHandle.Alloc(wav, GCHandleType.Pinned);
                    Pinned.Add(handle);
                    ptr = handle.AddrOfPinnedObject();
                    Cache[name] = ptr;
                }
            }
            try { PlaySound(ptr, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT); }
            catch { /* 静音 / 音频设备异常不影响展示 */ }
        }

        private static byte[] Build(string name) => name switch
        {
            "ding" => Make(0.45, Ding),
            "fanfare" => Make(1.05, Fanfare),
            "whoosh" => Make(0.28, Whoosh),
            "boom" => Make(0.65, Boom),
            _ => Make(0.1, _ => 0),
        };

        private static byte[] Make(double seconds, Func<double, double> fn)
        {
            var n = (int)(Rate * seconds);
            var data = new byte[44 + n * 2];
            void W(int pos, int v)
            {
                data[pos] = (byte)v; data[pos + 1] = (byte)(v >> 8);
                data[pos + 2] = (byte)(v >> 16); data[pos + 3] = (byte)(v >> 24);
            }
            data[0] = (byte)'R'; data[1] = (byte)'I'; data[2] = (byte)'F'; data[3] = (byte)'F';
            W(4, 36 + n * 2);
            data[8] = (byte)'W'; data[9] = (byte)'A'; data[10] = (byte)'V'; data[11] = (byte)'E';
            data[12] = (byte)'f'; data[13] = (byte)'m'; data[14] = (byte)'t'; data[15] = (byte)' ';
            W(16, 16); W(20, 1); W(22, 1); W(24, Rate); W(28, Rate * 2); W(32, 2); W(34, 16);
            data[36] = (byte)'d'; data[37] = (byte)'a'; data[38] = (byte)'t'; data[39] = (byte)'a';
            W(40, n * 2);
            for (var i = 0; i < n; i++)
            {
                var t = (double)i / Rate;
                var v = Math.Clamp(fn(t), -1, 1);
                var s = (short)Math.Round(v * 32767 * 0.55);
                data[44 + i * 2] = (byte)(s & 0xFF);
                data[45 + i * 2] = (byte)((s >> 8) & 0xFF);
            }
            return data;
        }

        private static double Ding(double t)
        {
            var env = Math.Exp(-t * 7.5);
            return env * (Math.Sin(2 * Math.PI * 880 * t) + 0.45 * Math.Sin(2 * Math.PI * 1320 * t));
        }

        private static double Fanfare(double t)
        {
            // C5 E5 G5 C6 四个上行音，最后一个拖长
            var notes = new[] { 523.25, 659.25, 783.99, 1046.5 };
            var idx = t < 0.18 ? 0 : t < 0.36 ? 1 : t < 0.54 ? 2 : 3;
            var start = idx == 0 ? 0 : idx == 1 ? 0.18 : idx == 2 ? 0.36 : 0.54;
            var lt = t - start;
            var len = idx == 3 ? 0.5 : 0.18;
            if (lt < 0 || lt > len) return 0;
            var env = Math.Min(1, lt * 60) * Math.Exp(-lt * (idx == 3 ? 3.2 : 6.5));
            var f = notes[idx];
            return env * (Math.Sin(2 * Math.PI * f * lt) + 0.35 * Math.Sin(4 * Math.PI * f * lt));
        }

        private static double Whoosh(double t)
        {
            var env = Math.Sin(Math.PI * Math.Min(1, t / 0.28));
            env *= env;
            return env * 0.5 * Math.Sin(2 * Math.PI * (180 + 900 * t / 0.28) * t);
        }

        private static double Boom(double t)
        {
            var env = Math.Exp(-t * 6);
            var rand = Math.Sin(t * 1731.7) * Math.Sin(t * 977.3);   // 便宜伪噪声
            var low = Math.Sin(2 * Math.PI * (120 - 50 * t) * t);
            return env * (0.8 * low + 0.35 * rand * Math.Exp(-t * 14));
        }
    }

    // ==================== 按钮与样式 ====================

    private static Button NavButton(string text, Action onClick, bool primary = false)
    {
        var btn = new Button
        {
            Content = MakeButtonText(text, primary ? Brushes.White : TextPrimary),
            Background = primary ? Frozen("#2563EB") : Frozen("#1B283B"),
            BorderBrush = primary ? Frozen("#60A5FA") : Frozen("#33465F"),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(16, 9, 16, 9),
            Margin = new Thickness(8, 0, 0, 0),
            Cursor = Cursors.Hand,
            Template = RoundedButtonTemplate(16),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static TextBlock MakeButtonText(string text, Brush brush) => new()
    {
        Text = text,
        FontSize = 18,
        FontWeight = FontWeights.SemiBold,
        Foreground = brush,
    };

    private static ControlTemplate RoundedButtonTemplate(double radius)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(Control.Background))
            { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding(nameof(Control.BorderBrush))
            { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding(nameof(Control.BorderThickness))
            { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding(nameof(Control.Padding))
            { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(cp);
        return new ControlTemplate(typeof(Button)) { VisualTree = border };
    }

    private static SolidColorBrush Frozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private static readonly SolidColorBrush TextPrimary = Frozen("#F2F7FC");
    private static readonly SolidColorBrush TextMuted = Frozen("#9DB2C8");
    private static readonly SolidColorBrush TextFaint = Frozen("#66798F");
    private static readonly SolidColorBrush AccentGold = Frozen("#FFD54F");
    private static readonly SolidColorBrush AccentBlue = Frozen("#38BDF8");
    private static readonly SolidColorBrush AccentGreen = Frozen("#34D399");
    private static readonly SolidColorBrush AccentOrange = Frozen("#FB923C");
    private static readonly SolidColorBrush GoldInk = Frozen("#3A2600");
    private static readonly SolidColorBrush GoldBadge = Frozen("#8A5A00");
    private static readonly SolidColorBrush GoldMeta = Frozen("#6B4A10");
    private static readonly SolidColorBrush BlueSoft = Frozen("#93C5FD");
    private static readonly SolidColorBrush GreenSoft = Frozen("#A7F3D0");
    private static readonly SolidColorBrush OrangeSoft = Frozen("#FDE68A");
    private static readonly SolidColorBrush OrangeMuted = Frozen("#FDBA74");
    private static readonly SolidColorBrush BorderDark = Frozen("#243449");
    private static readonly LinearGradientBrush CardDark = Grad("#132033", "#0E1828");
    private static readonly LinearGradientBrush BlueCard = Grad("#17324F", "#0F2238");
    private static readonly LinearGradientBrush GreenCard = Grad("#12382F", "#0D2822");
    private static readonly LinearGradientBrush OrangeCard = Grad("#3A2A16", "#261B0D");
    private static readonly LinearGradientBrush GoldGradient = Grad("#FFE08A", "#FFB300");
    private static readonly LinearGradientBrush SilverGradient = Grad("#E8F0F8", "#9FB3C8");
    private static readonly LinearGradientBrush BronzeGradient = Grad("#F4CBA3", "#C08552");
    private static readonly LinearGradientBrush ScrollGradient = Grad("#5A1216", "#2A080B");

    private static LinearGradientBrush Grad(string from, string to)
    {
        var b = new LinearGradientBrush(
            (Color)ColorConverter.ConvertFromString(from),
            (Color)ColorConverter.ConvertFromString(to), 90);
        b.Freeze();
        return b;
    }
}
