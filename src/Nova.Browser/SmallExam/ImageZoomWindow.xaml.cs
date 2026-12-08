using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 图片查看器：滚轮缩放、拖动平移、双击在「适应窗口 / 100%」之间切换。
/// 切图核对、抽屉切图与抽屉原图都复用它，保证所有看图的地方行为一致。
/// <para>
/// 支持一次传入多张（如整场批改图）：左右方向键或工具条按钮连续翻看，
/// 标题始终显示「是谁 · 第几页」，不会看着看着忘了是哪名学生的。
/// </para>
/// </summary>
public partial class ImageZoomWindow : Window
{
    private double _scale = 1;
    private bool _fit = true;
    private bool _dragging;
    private Point _dragStart;
    private double _dragH;
    private double _dragV;

    private readonly IReadOnlyList<(string Label, string Path)> _items;
    private int _index;
    /// <summary>窗口用途（如「批改图」或「7年级数学 · 第1页」），显示在标题最前面。</summary>
    private readonly string _heading;

    /// <summary>单张图片。</summary>
    public ImageZoomWindow(string title, string imagePath, Window owner)
        : this([("", imagePath)], 0, owner, title) { }

    /// <param name="items">按顺序排列的（标签, 图片路径）；标签通常含学生姓名与页码。</param>
    /// <param name="startIndex">先打开第几张。</param>
    /// <param name="heading">标题前缀（窗口用途 / 整场考试名称）。</param>
    public ImageZoomWindow(IReadOnlyList<(string Label, string Path)> items, int startIndex, Window owner,
        string heading = "")
    {
        InitializeComponent();
        Owner = owner;
        _items = items;
        _index = Math.Clamp(startIndex, 0, Math.Max(0, items.Count - 1));
        _heading = heading;

        Loaded += (_, _) =>
        {
            ShowCurrent();
            // 等布局完成拿到 ViewportWidth/Height 后再算「适应窗口」
            Dispatcher.BeginInvoke(new Action(FitToWindow), DispatcherPriority.Loaded);
        };
        StateChanged += (_, _) => UpdateMaxGlyph();
        Scroll.SizeChanged += (_, _) => { if (_fit) FitToWindow(); };
        PreviewKeyDown += OnPreviewKeyDown;
        UpdateNav();
    }

    // ── 多图翻看 ──

    private void ShowCurrent()
    {
        if (_items.Count == 0) { ShowEmpty("没有可查看的图片。"); return; }
        var (label, path) = _items[_index];
        TitleText.Text = string.Join(" · ", new[] { _heading, label }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (TitleText.Text.Length == 0) TitleText.Text = "查看图片";
        Title = TitleText.Text;
        LoadImage(path);
        UpdateNav();
        // 换图后重新适应窗口（上一张的缩放比例通常不适合下一张）
        Dispatcher.BeginInvoke(new Action(FitToWindow), DispatcherPriority.Loaded);
    }

    private void UpdateNav()
    {
        var multi = _items.Count > 1;
        PrevButton.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        NavText.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        NavText.Text = multi ? $"{_index + 1} / {_items.Count}" : "";
        PrevButton.IsEnabled = multi && _index > 0;
        NextButton.IsEnabled = multi && _index < _items.Count - 1;
    }

    private void Move(int delta)
    {
        if (_items.Count < 2) return;
        var j = Math.Clamp(_index + delta, 0, _items.Count - 1);
        if (j == _index) return;
        _index = j;
        ShowCurrent();
    }

    private void PrevButton_Click(object sender, RoutedEventArgs e) => Move(-1);

    private void NextButton_Click(object sender, RoutedEventArgs e) => Move(1);

    private void LoadImage(string path)
    {
        try
        {
            if (!File.Exists(path)) { ShowEmpty("图片文件缺失。"); return; }
            var bmp = SmallExamImage.LoadOriented(path);
            if (bmp is null) { ShowEmpty("图片打不开。"); return; }
            Pic.Source = bmp;
            EmptyText.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            ShowEmpty("图片打不开：" + ex.GetBaseException().Message);
        }
    }

    private void ShowEmpty(string text)
    {
        Pic.Source = null;
        EmptyText.Text = text;
        EmptyText.Visibility = Visibility.Visible;
    }

    private void FitToWindow()
    {
        if (Pic.Source is not BitmapSource b || b.PixelWidth == 0 || b.PixelHeight == 0) return;
        var vw = Scroll.ViewportWidth;
        var vh = Scroll.ViewportHeight;
        if (vw < 10 || vh < 10)
        {
            Dispatcher.BeginInvoke(new Action(FitToWindow), DispatcherPriority.Loaded);
            return;
        }
        SetScale(Math.Min(vw / b.PixelWidth, vh / b.PixelHeight), fit: true);
        Scroll.ScrollToHome();
    }

    private void SetScale(double scale, bool fit)
    {
        _fit = fit;
        _scale = Math.Clamp(scale, 0.05, 10);
        Zoom.ScaleX = _scale;
        Zoom.ScaleY = _scale;
        PercentText.Text = $"{_scale * 100:0}%";
    }

    /// <summary>以视图中心为锚点缩放（工具条 +/− 用）。</summary>
    private void ZoomBy(double factor)
    {
        if (Pic.Source is null) return;
        var cx = (Scroll.HorizontalOffset + Scroll.ViewportWidth / 2) / _scale;
        var cy = (Scroll.VerticalOffset + Scroll.ViewportHeight / 2) / _scale;
        SetScale(_scale * factor, fit: false);
        Scroll.UpdateLayout();
        Scroll.ScrollToHorizontalOffset(cx * _scale - Scroll.ViewportWidth / 2);
        Scroll.ScrollToVerticalOffset(cy * _scale - Scroll.ViewportHeight / 2);
    }

    // ── 工具条 ──
    private void FitButton_Click(object sender, RoutedEventArgs e) => FitToWindow();

    private void ActualSizeButton_Click(object sender, RoutedEventArgs e)
    {
        SetScale(1, fit: false);
        Scroll.UpdateLayout();
        Scroll.ScrollToHorizontalOffset(Math.Max(0, (Scroll.ExtentWidth - Scroll.ViewportWidth) / 2));
        Scroll.ScrollToVerticalOffset(Math.Max(0, (Scroll.ExtentHeight - Scroll.ViewportHeight) / 2));
    }

    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => ZoomBy(1.25);

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => ZoomBy(1 / 1.25);

    // ── 滚轮 / 拖动 / 双击 ──
    private void Scroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Pic.Source is null) return;
        var old = _scale;
        var next = Math.Clamp(old * (e.Delta > 0 ? 1.15 : 1 / 1.15), 0.05, 10);
        if (Math.Abs(next - old) < 0.0001) return;

        // 以鼠标位置为锚点：缩放前后，鼠标下的那一点保持在原处
        var p = e.GetPosition(ImageHost);   // 旧缩放下的内容坐标
        var v = e.GetPosition(Scroll);      // 鼠标在视口里的位置
        SetScale(next, fit: false);
        Scroll.UpdateLayout();
        Scroll.ScrollToHorizontalOffset(p.X * next / old - v.X);
        Scroll.ScrollToVerticalOffset(p.Y * next / old - v.Y);
        e.Handled = true;
    }

    private void Scroll_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Pic.Source is null) return;
        if (e.ClickCount == 2)
        {
            _dragging = false;
            if (_fit) SetScale(1, fit: false);
            else FitToWindow();
            e.Handled = true;
            return;
        }
        _dragging = true;
        _dragStart = e.GetPosition(Scroll);
        _dragH = Scroll.HorizontalOffset;
        _dragV = Scroll.VerticalOffset;
        Scroll.CaptureMouse();
        Scroll.Cursor = Cursors.SizeAll;
    }

    private void Scroll_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Scroll.ReleaseMouseCapture();
        Scroll.Cursor = Cursors.Hand;
    }

    private void Scroll_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetPosition(Scroll);
        Scroll.ScrollToHorizontalOffset(_dragH - (p.X - _dragStart.X));
        Scroll.ScrollToVerticalOffset(_dragV - (p.Y - _dragStart.Y));
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Left:
            case Key.PageUp: Move(-1); break;
            case Key.Right:
            case Key.PageDown: Move(1); break;
            case Key.Add:
            case Key.OemPlus: ZoomBy(1.25); break;
            case Key.Subtract:
            case Key.OemMinus: ZoomBy(1 / 1.25); break;
            case Key.D0:
            case Key.NumPad0: FitToWindow(); break;
            case Key.D1:
            case Key.NumPad1: ActualSizeButton_Click(sender, e); break;
            default: return;
        }
        e.Handled = true;
    }

    // ── 窗口按钮 ──
    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateMaxGlyph() =>
        MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
}
