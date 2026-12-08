using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ShapePath = System.Windows.Shapes.Path;

namespace Nova.Browser;

/// <summary>引导的一步：<see cref="TargetName"/> 为空 = 居中的整段说明（不挖洞）。</summary>
public sealed class TourStep
{
    /// <summary>要圈出来的控件名（窗口 XAML 里的 x:Name）；找不到就退化成居中说明。</summary>
    public string? TargetName { get; init; }
    public string Title { get; init; } = "";
    /// <summary>正文：每调用一次取一次，方便写「当前还没配模型」这类随状态变化的提示。</summary>
    public Func<string> Body { get; init; } = () => "";
    /// <summary>进入这一步前先做的准备：展开折叠面板、把窗口从收缩条展开等。null = 不做。</summary>
    public Action? Prepare { get; init; }
}

/// <summary>哪些引导已经看过（存在数据目录 tours.json，不参与云同步）。</summary>
public static class TourStore
{
    private static string FilePath => System.IO.Path.Combine(App.DataRoot, "tours.json");

    private static Dictionary<string, bool> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            return JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(FilePath)) ?? [];
        }
        catch { return []; }
    }

    public static bool HasSeen(string key) => Load().TryGetValue(key, out var v) && v;

    public static void MarkSeen(string key)
    {
        try
        {
            var map = Load();
            map[key] = true;
            Directory.CreateDirectory(App.DataRoot);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(map));
        }
        catch { /* 记不住就下次再问，不影响使用 */ }
    }
}

/// <summary>
/// 界面内分步引导：在目标窗口上方盖一层半透明遮罩，把当前这一步要点的控件圈出来，
/// 旁边浮一张说明卡（上一步 / 下一步 / 跳过）。
/// <para>
/// 不新建窗口、不进 AdornerLayer，而是直接挂到窗口 Content 的根面板上——
/// 这样坐标全在同一棵可视化树里（不用换算屏幕坐标 / DPI），窗口缩放、最大化都不会跑位。
/// </para>
/// </summary>
public sealed class GuidedTour
{
    private static readonly Dictionary<Window, GuidedTour> Running = [];

    private readonly Window _host;
    private readonly Panel _root;
    private readonly Canvas _canvas = new() { ClipToBounds = true };
    private readonly ShapePath _mask = new();
    private readonly Border _ring = new() { IsHitTestVisible = false };
    private readonly Border _bubble = new();
    private readonly TextBlock _stepText = new();
    private readonly TextBlock _title = new();
    private readonly TextBlock _body = new();
    private readonly Button _prev;
    private readonly Button _next;

    private readonly IReadOnlyList<TourStep> _steps;
    private readonly string _key;
    private int _index;

    /// <summary>开始一段引导；同一窗口已经在引导中就不重复开。</summary>
    public static void Start(Window host, string key, IReadOnlyList<TourStep> steps)
    {
        if (steps.Count == 0) return;
        if (Running.ContainsKey(host)) return;
        if (host.Content is not Panel root) return;
        var tour = new GuidedTour(host, root, key, steps);
        Running[host] = tour;
        tour.Attach();
    }

    /// <summary>这个窗口是不是已经在引导中（避免「首次打开」的询问框和教程页触发的引导打架）。</summary>
    public static bool IsRunning(Window host) => Running.ContainsKey(host);

    private GuidedTour(Window host, Panel root, string key, IReadOnlyList<TourStep> steps)
    {
        _host = host;
        _root = root;
        _key = key;
        _steps = steps;

        var accent = ThemeBrush("Theme.Accent", Color.FromRgb(0x3B, 0x82, 0xF6));

        _mask.Fill = new SolidColorBrush(Color.FromArgb(0xA8, 6, 9, 12));
        _ring.BorderBrush = accent;
        _ring.BorderThickness = new Thickness(2);
        _ring.CornerRadius = new CornerRadius(9);

        _stepText.FontSize = 11.5;
        _stepText.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA6, 0xB2));
        _stepText.VerticalAlignment = VerticalAlignment.Center;
        _title.FontSize = 15.5;
        _title.FontWeight = FontWeights.SemiBold;
        _title.Foreground = ThemeBrush("Theme.TextPrimary", Color.FromRgb(0xEE, 0xF3, 0xEE));
        _title.TextWrapping = TextWrapping.Wrap;
        _body.FontSize = 13;
        _body.LineHeight = 21;
        _body.TextWrapping = TextWrapping.Wrap;
        _body.Margin = new Thickness(0, 7, 0, 0);
        _body.Foreground = ThemeBrush("Theme.TextSecondary", Color.FromRgb(0xC2, 0xCC, 0xD6));

        _prev = SmallButton("上一步");
        _prev.Click += (_, _) => Go(-1);
        _next = SmallButton("下一步");
        _next.Background = accent;
        _next.BorderBrush = accent;
        _next.Foreground = Brushes.White;
        _next.Click += (_, _) => Go(1);
        var skip = SmallButton("跳过");
        skip.Margin = new Thickness(0, 0, 8, 0);
        skip.Click += (_, _) => Finish();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(skip);
        buttons.Children.Add(_prev);
        buttons.Children.Add(_next);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };
        DockPanel.SetDock(_stepText, Dock.Left);
        footer.Children.Add(_stepText);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);

        var panel = new StackPanel();
        panel.Children.Add(_title);
        panel.Children.Add(_body);
        panel.Children.Add(footer);

        _bubble.Background = ThemeBrush("Theme.Panel", Color.FromRgb(0x1B, 0x23, 0x29));
        _bubble.BorderBrush = ThemeBrush("Theme.BorderStrong", Color.FromRgb(0x3A, 0x46, 0x50));
        _bubble.BorderThickness = new Thickness(1);
        _bubble.CornerRadius = new CornerRadius(11);
        _bubble.Padding = new Thickness(16, 14, 16, 13);
        _bubble.Width = 372;
        _bubble.Child = panel;
        _bubble.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            BlurRadius = 22, ShadowDepth = 5, Opacity = 0.45, Color = Colors.Black,
        };

        _canvas.Children.Add(_mask);
        _canvas.Children.Add(_ring);
        _canvas.Children.Add(_bubble);
    }

    private static Button SmallButton(string text) => new()
    {
        Content = text,
        Height = 30,
        MinWidth = 68,
        Padding = new Thickness(12, 0, 12, 0),
        Margin = new Thickness(6, 0, 0, 0),
        FontSize = 12.5,
    };

    private Brush ThemeBrush(string key, Color fallback)
        => _host.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    private void Attach()
    {
        // 铺满整个窗口内容（Grid 有标题栏那一行，跨行跨列才不会只盖住第一行）
        _canvas.HorizontalAlignment = HorizontalAlignment.Left;
        _canvas.VerticalAlignment = VerticalAlignment.Top;
        if (_root is Grid)
        {
            Grid.SetRow(_canvas, 0);
            Grid.SetColumn(_canvas, 0);
            Grid.SetRowSpan(_canvas, 99);
            Grid.SetColumnSpan(_canvas, 99);
        }
        Panel.SetZIndex(_canvas, 9000);
        // 窗口是 WindowStyle=None + WindowChrome：不声明的话标题栏那一条会当成拖动区，
        // 说明卡落在上方时按钮点不动。
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(_canvas, true);
        _root.Children.Add(_canvas);
        _root.SizeChanged += OnRootSizeChanged;
        _host.PreviewKeyDown += OnKeyDown;
        _host.Closed += OnHostClosed;
        Show(0);
    }

    private void OnHostClosed(object? sender, EventArgs e) => Detach();

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_steps.Count == 0) return;
        Render();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Right:
            case Key.Enter:
                Go(1);
                e.Handled = true;
                break;
            case Key.Left:
                Go(-1);
                e.Handled = true;
                break;
            case Key.Escape:
                Finish();
                e.Handled = true;
                break;
        }
    }

    private void Go(int delta)
    {
        var next = _index + delta;
        if (next < 0) return;
        if (next >= _steps.Count) { Finish(); return; }
        Show(next);
    }

    private void Show(int index)
    {
        _index = Math.Clamp(index, 0, _steps.Count - 1);
        var step = _steps[_index];
        _title.Text = step.Title;
        _body.Text = step.Body();
        _stepText.Text = $"第 {_index + 1} / {_steps.Count} 步";
        _prev.IsEnabled = _index > 0;
        _next.Content = _index == _steps.Count - 1 ? "开始使用" : "下一步";

        // 目标可能在折叠区 / 滚动区里：先展开（准备动作），再滚到可见，最后算位置
        if (step.Prepare is { } prepare)
        {
            try { prepare(); } catch { /* 准备失败就按原样显示 */ }
            // 展开会触发重新布局，等布局跑完再定位一次，避免圈到旧位置
            _host.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_canvas.Parent is not null) Render();
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
        if (Find(step) is { } target)
        {
            try { target.BringIntoView(); } catch { /* 不在滚动区时会抛，忽略 */ }
        }
        Render();
    }

    private FrameworkElement? Find(TourStep step)
    {
        if (string.IsNullOrEmpty(step.TargetName)) return null;
        if (_host.FindName(step.TargetName) is not FrameworkElement el) return null;
        if (!el.IsVisible || el.ActualWidth < 1 || el.ActualHeight < 1) return null;
        return el;
    }

    /// <summary>按当前这一步重排遮罩、圈选框和说明卡；找不到目标就整屏变暗、说明卡居中。</summary>
    private void Render()
    {
        var w = Math.Max(1, _root.ActualWidth);
        var h = Math.Max(1, _root.ActualHeight);
        _canvas.Width = w;
        _canvas.Height = h;

        var hole = Rect.Empty;
        if (Find(_steps[_index]) is { } target)
        {
            try
            {
                var p = target.TransformToAncestor(_root).Transform(new Point(0, 0));
                hole = new Rect(p.X - 7, p.Y - 7, target.ActualWidth + 14, target.ActualHeight + 14);
            }
            catch { hole = Rect.Empty; }   // 还没进可视化树 / 已被移走
        }
        hole.Intersect(new Rect(0, 0, w, h));

        var full = new RectangleGeometry(new Rect(0, 0, w, h));
        if (hole.IsEmpty)
        {
            _mask.Data = full;
            _ring.Visibility = Visibility.Collapsed;
        }
        else
        {
            _mask.Data = new CombinedGeometry(
                GeometryCombineMode.Exclude, full, new RectangleGeometry(hole, 9, 9));
            _ring.Visibility = Visibility.Visible;
            _ring.Width = hole.Width;
            _ring.Height = hole.Height;
            Canvas.SetLeft(_ring, hole.X);
            Canvas.SetTop(_ring, hole.Y);
        }

        _bubble.Measure(new Size(_bubble.Width, double.PositiveInfinity));
        var bw = _bubble.Width;
        var bh = _bubble.DesiredSize.Height;
        double left, top;
        if (hole.IsEmpty)
        {
            left = (w - bw) / 2;
            top = (h - bh) / 2;
        }
        else
        {
            left = Math.Clamp(hole.X, 12, Math.Max(12, w - bw - 12));
            if (hole.Bottom + 14 + bh <= h - 12) top = hole.Bottom + 14;
            else if (hole.Top - 14 - bh >= 12) top = hole.Top - 14 - bh;
            else top = Math.Clamp(hole.Bottom - bh - 10, 12, Math.Max(12, h - bh - 12));
        }
        Canvas.SetLeft(_bubble, Math.Clamp(left, 8, Math.Max(8, w - bw - 8)));
        Canvas.SetTop(_bubble, Math.Clamp(top, 8, Math.Max(8, h - bh - 8)));
    }

    private void Finish()
    {
        TourStore.MarkSeen(_key);
        Detach();
    }

    private void Detach()
    {
        if (Running.TryGetValue(_host, out var cur) && ReferenceEquals(cur, this)) Running.Remove(_host);
        _root.SizeChanged -= OnRootSizeChanged;
        _host.PreviewKeyDown -= OnKeyDown;
        _host.Closed -= OnHostClosed;
        try { _root.Children.Remove(_canvas); } catch { /* 窗口已在关闭流程里 */ }
    }
}
