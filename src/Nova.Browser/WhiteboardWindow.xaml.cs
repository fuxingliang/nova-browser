using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Nova.Browser;

/// <summary>
/// 课堂白板：一块 1280 宽、上下 4 块竖排的画布（1280×3200）。
/// - 单指/鼠标书写，双指拖动缩放，笔优先（手掌按屏不落笔）；
/// - 手掌压在屏幕上大面积擦除；滑扫清屏；
/// - 多块白板切换、撤销重做、背景颜色/底纹、全屏、保存 PNG。
/// 不叠加在网页上（WebView2 是独立 HWND），单独开窗用于投影书写。
/// </summary>
public partial class WhiteboardWindow : Window
{
    private const double PageWidth = 1280d;
    private const int BlockCount = 4;                 // 上下 4 块
    private const double BlockHeight = 800d;          // 每块 1280×800
    private const double PageHeight = BlockHeight * BlockCount;
    private const double MinZoom = 0.25d;
    private const double MaxZoom = 3.0d;
    private const double PalmDiameter = 96d;          // 手掌擦的屏幕直径
    private const double SwipeClearDistance = 320d;   // 滑扫清屏的最小滑动距离

    private static readonly Color DefaultColor = Color.FromRgb(0x1B, 0x24, 0x33);

    private enum Tool { Pen, Highlighter, EraseStroke, ErasePoint, Palm, Hand }

    /// <summary>一块板书：独立笔迹与独立撤销栈。</summary>
    private sealed class BoardPage
    {
        public StrokeCollection Strokes { get; } = new();
        public Stack<StrokeEdit> Undo { get; } = new();
        public Stack<StrokeEdit> Redo { get; } = new();
        /// <summary>这一块上的画图内容（画图叠层的整页 JSON，切页 / 退出画图时存这里）。</summary>
        public string GeoJson { get; set; } = "";
    }

    /// <summary>一次笔迹变更（新增 / 删除），用于撤销重做。</summary>
    private sealed class StrokeEdit
    {
        public List<Stroke> Added { get; } = new();
        public List<Stroke> Removed { get; } = new();
    }

    private readonly List<BoardPage> _pages = new();
    private int _pageIndex;
    private int _blockIndex;          // 当前看的是第几块（0 起）

    private Tool _tool = Tool.Pen;
    private Color _penColor = DefaultColor;
    private double _penWidth = 4;
    private const double HighlighterWidth = 20;

    private string _bgColorHex = "#FFFFFF";
    private string _bgPattern = "none";
    private bool _darkBackground;
    private double _zoom = 1;

    private bool _suppressHistory;
    private bool _penActive;
    private bool _fullscreen;
    private WindowState _prevWindowState;

    // 触摸
    private readonly Dictionary<int, Point> _touches = new();
    private bool _gestureActive;
    private Point _gestureCenter;
    private double _gestureDistance = 1;
    private double _gestureZoom = 1;
    private Point _gestureContent;
    private bool _palmErasing;
    private bool _fingerPanning;
    private Point _fingerPanStart;
    private double _fingerPanOffsetX, _fingerPanOffsetY;

    // 滑扫清屏
    private bool _swipeArmed;
    private bool _swipeTracking;
    private bool _swipeMoved;
    private Point _swipeStart;

    // 鼠标拖动
    private bool _mousePanning;
    private Point _mousePanStart;
    private double _mousePanOffsetX, _mousePanOffsetY;

    private DispatcherTimer? _hintTimer;
    private readonly DispatcherTimer _remoteTimer;

    // 画图叠层：WebView2 加载 WholeLessonHtml.BuildBoardPage()，和课件里的画图是同一套内核
    private bool _geoReady;
    private bool _geoSyncing;
    private TaskCompletionSource<bool>? _geoNav;

    public WhiteboardWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;

        Board.DefaultDrawingAttributes = new DrawingAttributes
        {
            Color = DefaultColor,
            Width = 4,
            Height = 4,
            FitToCurve = true,
            StylusTip = StylusTip.Ellipse,
            IgnorePressure = false,
        };
        Board.EraserShape = new EllipseStylusShape(20, 20);
        Board.UseCustomCursor = true;
        Board.Cursor = Cursors.Pen;

        // 触摸屏上直接用手指书写：关闭“长按右键”和手势，避免一按就变成右键菜单/滚动
        Stylus.SetIsPressAndHoldEnabled(Board, false);
        Stylus.SetIsFlicksEnabled(Board, false);
        Stylus.SetIsTapFeedbackEnabled(Board, false);

        _pages.Add(new BoardPage());
        Board.Strokes = _pages[0].Strokes;
        Board.Strokes.StrokesChanged += OnStrokesChanged;

        // 手机端「白板控制」：打开期间才接收命令
        WhiteboardRemoteHub.Begin();
        _remoteTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _remoteTimer.Tick += (_, _) => PollRemote();

        BindInput();
        ApplyBackground(_bgColorHex, _bgPattern);
        RebuildPageStrip();
        UpdateUndoButtons();

        Loaded += (_, _) =>
        {
            // 打开先按「一屏一块」铺好；想 1:1 或铺满宽度可点 100% / 适应宽度
            Scroller.ScrollToHome();
            FitBlockToViewport();
            Board.Focus();
            _remoteTimer.Start();
            UpdateStatus();
            ShowHint($"上下 {BlockCount} 块 · 单指书写 · 双指拖动/缩放 · 往下拖是第 2 块");
        };
        StateChanged += (_, _) => PushRemoteState();
        Closed += (_, _) =>
        {
            _remoteTimer.Stop();
            WhiteboardRemoteHub.End();
        };
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private BoardPage? CurrentPage =>
        _pageIndex >= 0 && _pageIndex < _pages.Count ? _pages[_pageIndex] : null;

    // ==================== 输入 ====================

    private void BindInput()
    {
        Viewport.PreviewTouchDown += Viewport_PreviewTouchDown;
        Viewport.PreviewTouchMove += Viewport_PreviewTouchMove;
        Viewport.PreviewTouchUp += Viewport_PreviewTouchUp;
        Viewport.PreviewMouseDown += Viewport_PreviewMouseDown;
        Viewport.PreviewMouseMove += Viewport_PreviewMouseMove;
        Viewport.PreviewMouseUp += Viewport_PreviewMouseUp;
        Viewport.PreviewMouseWheel += Viewport_PreviewMouseWheel;

        // 笔优先：笔在屏上时，手掌/手指不落笔；大面积触摸仍可按手掌擦
        Board.StylusDown += (_, e) =>
        {
            if (e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Stylus) _penActive = true;
        };
        Board.StylusUp += (_, e) =>
        {
            if (e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Stylus) _penActive = false;
        };
        Board.LostStylusCapture += (_, _) => _penActive = false;
    }

    // ==================== 撤销 / 重做 ====================

    private void OnStrokesChanged(object? sender, StrokeCollectionChangedEventArgs e)
    {
        if (_suppressHistory) return;
        var page = CurrentPage;
        if (page == null || !ReferenceEquals(sender, page.Strokes)) return;
        if (e.Added.Count == 0 && e.Removed.Count == 0) return;

        var edit = new StrokeEdit();
        edit.Added.AddRange(e.Added);
        edit.Removed.AddRange(e.Removed);
        page.Undo.Push(edit);
        page.Redo.Clear();
        UpdateUndoButtons();
        UpdateStatus();
    }

    /// <summary>整批删除（手掌擦）合并成一次撤销。</summary>
    private void RemoveStrokesAsOneEdit(IReadOnlyList<Stroke> strokes)
    {
        var page = CurrentPage;
        if (page == null || strokes.Count == 0) return;

        _suppressHistory = true;
        try
        {
            foreach (var stroke in strokes) page.Strokes.Remove(stroke);
        }
        finally
        {
            _suppressHistory = false;
        }

        var edit = new StrokeEdit();
        edit.Removed.AddRange(strokes);
        page.Undo.Push(edit);
        page.Redo.Clear();
        UpdateUndoButtons();
        UpdateStatus();
    }

    private void UndoButton_Click(object sender, RoutedEventArgs e) => Undo();

    private void RedoButton_Click(object sender, RoutedEventArgs e) => Redo();

    private void Undo()
    {
        var page = CurrentPage;
        if (page == null || page.Undo.Count == 0) return;
        var edit = page.Undo.Pop();

        _suppressHistory = true;
        try
        {
            foreach (var stroke in edit.Added.Where(page.Strokes.Contains).ToList())
                page.Strokes.Remove(stroke);
            foreach (var stroke in edit.Removed.Where(s => !page.Strokes.Contains(s)))
                page.Strokes.Add(stroke);
        }
        finally
        {
            _suppressHistory = false;
        }

        page.Redo.Push(edit);
        UpdateUndoButtons();
        UpdateStatus();
    }

    private void Redo()
    {
        var page = CurrentPage;
        if (page == null || page.Redo.Count == 0) return;
        var edit = page.Redo.Pop();

        _suppressHistory = true;
        try
        {
            foreach (var stroke in edit.Removed.Where(page.Strokes.Contains).ToList())
                page.Strokes.Remove(stroke);
            foreach (var stroke in edit.Added.Where(s => !page.Strokes.Contains(s)))
                page.Strokes.Add(stroke);
        }
        finally
        {
            _suppressHistory = false;
        }

        page.Undo.Push(edit);
        UpdateUndoButtons();
        UpdateStatus();
    }

    private void UpdateUndoButtons()
    {
        UndoButton.IsEnabled = CurrentPage?.Undo.Count > 0;
        RedoButton.IsEnabled = CurrentPage?.Redo.Count > 0;
    }

    // ==================== 工具 ====================

    private void SetTool(Tool tool)
    {
        _tool = tool;
        _swipeArmed = false;
        SwipeClearButton.IsChecked = false;

        PenTool.IsChecked = tool == Tool.Pen;
        HighlighterTool.IsChecked = tool == Tool.Highlighter;
        EraseTool.IsChecked = tool == Tool.EraseStroke;
        ErasePointTool.IsChecked = tool == Tool.ErasePoint;
        PalmTool.IsChecked = tool == Tool.Palm;
        HandTool.IsChecked = tool == Tool.Hand;

        HidePalmCursor();

        switch (tool)
        {
            case Tool.Pen:
                Board.EditingMode = InkCanvasEditingMode.Ink;
                Board.Cursor = Cursors.Pen;
                ApplyDrawingAttributes();
                break;
            case Tool.Highlighter:
                Board.EditingMode = InkCanvasEditingMode.Ink;
                Board.Cursor = Cursors.Pen;
                ApplyDrawingAttributes();
                break;
            case Tool.EraseStroke:
                Board.EditingMode = InkCanvasEditingMode.EraseByStroke;
                Board.Cursor = Cursors.Cross;
                break;
            case Tool.ErasePoint:
                Board.EditingMode = InkCanvasEditingMode.EraseByPoint;
                Board.Cursor = Cursors.Cross;
                break;
            case Tool.Palm:
            case Tool.Hand:
                Board.EditingMode = InkCanvasEditingMode.None;
                Board.Cursor = Cursors.Hand;
                break;
        }

        UpdateStatus();
    }

    private void ApplyDrawingAttributes()
    {
        var attrs = Board.DefaultDrawingAttributes;
        if (_tool == Tool.Highlighter)
        {
            attrs.Color = Color.FromArgb(0x66, _penColor.R, _penColor.G, _penColor.B);
            attrs.Width = HighlighterWidth;
            attrs.Height = HighlighterWidth;
            attrs.IsHighlighter = true;
            attrs.IgnorePressure = true;
        }
        else
        {
            attrs.Color = _penColor;
            attrs.Width = _penWidth;
            attrs.Height = _penWidth;
            attrs.IsHighlighter = false;
            attrs.IgnorePressure = false;
        }
        attrs.FitToCurve = true;
        attrs.StylusTip = StylusTip.Ellipse;
        CurrentColorDot.Background = new SolidColorBrush(_penColor);
    }

    private void PenTool_Click(object sender, RoutedEventArgs e) => SetTool(Tool.Pen);
    private void HighlighterTool_Click(object sender, RoutedEventArgs e) => SetTool(Tool.Highlighter);
    private void EraseTool_Click(object sender, RoutedEventArgs e) => SetTool(Tool.EraseStroke);
    private void ErasePointTool_Click(object sender, RoutedEventArgs e) => SetTool(Tool.ErasePoint);
    private void PalmTool_Click(object sender, RoutedEventArgs e) => SetTool(Tool.Palm);
    private void HandTool_Click(object sender, RoutedEventArgs e) => SetTool(Tool.Hand);

    private void ColorButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hex }) return;
        SetPenColor((Color)ColorConverter.ConvertFromString(hex));
        if (_tool is not (Tool.Pen or Tool.Highlighter)) SetTool(Tool.Pen);
    }

    private void MoreColorButton_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            Color = System.Drawing.Color.FromArgb(_penColor.R, _penColor.G, _penColor.B),
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        SetPenColor(Color.FromRgb(dialog.Color.R, dialog.Color.G, dialog.Color.B));
        if (_tool is not (Tool.Pen or Tool.Highlighter)) SetTool(Tool.Pen);
    }

    private void SetPenColor(Color color)
    {
        _penColor = color;
        CurrentColorDot.Background = new SolidColorBrush(color);
        if (_tool is Tool.Pen or Tool.Highlighter) ApplyDrawingAttributes();
    }

    private void WidthButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !double.TryParse(tag, out var width)) return;
        _penWidth = width;
        if (_tool != Tool.Pen) SetTool(Tool.Pen);
        else ApplyDrawingAttributes();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e) => ClearCurrentPage(true);

    private void ClearCurrentPage(bool ask)
    {
        var page = CurrentPage;
        if (page == null || page.Strokes.Count == 0) return;
        if (ask && MessageBox.Show(this, "清空白板？可以用「撤销」恢复。", "清空白板",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        page.Strokes.Clear();
        ShowHint("已清空当前白板（可撤销）");
    }

    // ==================== 背景 ====================

    private void BackgroundButton_Click(object sender, RoutedEventArgs e)
        => BgPopup.IsOpen = !BgPopup.IsOpen;

    private void BgColorButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hex }) return;
        ApplyBackground(hex, _bgPattern);
        BgPopup.IsOpen = false;
    }

    private void BgPatternButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string pattern }) return;
        ApplyBackground(_bgColorHex, pattern);
        BgPopup.IsOpen = false;
    }

    private void ApplyBackground(string hex, string pattern)
    {
        _bgColorHex = hex;
        _bgPattern = pattern;

        var color = (Color)ColorConverter.ConvertFromString(hex);
        PageHost.Background = BuildPageBrush(color, pattern);
        _darkBackground = Luminance(color) < 0.42;

        // 深色背景把深色笔自动换成白笔，避免“写了看不见”
        if (_darkBackground && Luminance(_penColor) < 0.5)
            SetPenColor(Colors.White);
        else if (!_darkBackground && Luminance(_penColor) > 0.9)
            SetPenColor(DefaultColor);

        AdaptInkToBackground();
        RefreshBlockGuides();
        UpdateStatus();
    }

    /// <summary>4 块之间的虚线分隔与「第 n 块」编号；随背景深浅自动换色。</summary>
    private void RefreshBlockGuides()
    {
        BlockGuides.Children.Clear();
        AddBlockGuides(BlockGuides);
    }

    /// <summary>把分块参考线画到指定画布上（界面用，导出 PNG 也用）。</summary>
    private void AddBlockGuides(Canvas canvas)
    {
        var lineColor = _darkBackground
            ? Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x3A, 0x1B, 0x24, 0x33);
        var textColor = _darkBackground
            ? Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x70, 0x1B, 0x24, 0x33);
        var lineBrush = new SolidColorBrush(lineColor);
        var textBrush = new SolidColorBrush(textColor);
        lineBrush.Freeze();
        textBrush.Freeze();

        for (var i = 1; i < BlockCount; i++)
        {
            canvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = 0,
                Y1 = BlockHeight * i,
                X2 = PageWidth,
                Y2 = BlockHeight * i,
                Stroke = lineBrush,
                StrokeThickness = 2,
                StrokeDashArray = new DoubleCollection { 8, 8 },
            });
        }

        for (var i = 0; i < BlockCount; i++)
        {
            var label = new TextBlock
            {
                Text = $"第 {i + 1} 块",
                FontSize = 24,
                Foreground = textBrush,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(label, 22);
            Canvas.SetTop(label, BlockHeight * i + 16);
            canvas.Children.Add(label);
        }
    }

    /// <summary>切换背景时只改“近乎纯黑/纯白”的笔迹，彩色板书保持原样。</summary>
    private void AdaptInkToBackground()
    {
        foreach (var page in _pages)
        {
            foreach (var stroke in page.Strokes)
            {
                var attrs = stroke.DrawingAttributes;
                var color = attrs.Color;
                if (_darkBackground && Luminance(color) < 0.3)
                    attrs.Color = Color.FromArgb(color.A, 0xFF, 0xFF, 0xFF);
                else if (!_darkBackground && Luminance(color) > 0.9 && color.A > 0)
                    attrs.Color = Color.FromArgb(color.A, DefaultColor.R, DefaultColor.G, DefaultColor.B);
            }
        }
    }

    private static double Luminance(Color c) => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;

    private static Brush BuildPageBrush(Color color, string pattern)
    {
        var baseBrush = new SolidColorBrush(color);
        baseBrush.Freeze();
        if (string.Equals(pattern, "none", StringComparison.Ordinal)) return baseBrush;

        var dark = Luminance(color) < 0.42;
        var lineColor = dark ? Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1E, 0x00, 0x00, 0x00);
        var tile = pattern == "lines" ? 64d : 40d;

        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(baseBrush, null,
            new RectangleGeometry(new Rect(0, 0, tile, tile))));

        if (pattern == "dots")
        {
            var dotBrush = new SolidColorBrush(lineColor);
            dotBrush.Freeze();
            group.Children.Add(new GeometryDrawing(dotBrush, null,
                new EllipseGeometry(new Point(tile / 2, tile / 2), 1.4, 1.4)));
        }
        else
        {
            var pen = new Pen(new SolidColorBrush(lineColor), 1);
            pen.Freeze();
            var lines = new GeometryGroup();
            if (pattern == "grid")
            {
                lines.Children.Add(new LineGeometry(new Point(0, tile), new Point(tile, tile)));
                lines.Children.Add(new LineGeometry(new Point(tile, 0), new Point(tile, tile)));
            }
            else
            {
                lines.Children.Add(new LineGeometry(new Point(0, tile), new Point(tile, tile)));
            }
            group.Children.Add(new GeometryDrawing(null, pen, lines));
        }

        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, tile, tile),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
        };
        brush.Freeze();
        return brush;
    }

    // ==================== 缩放与平移 ====================

    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => ApplyZoom(_zoom * 1.15, null);

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => ApplyZoom(_zoom / 1.15, null);

    private void ZoomResetButton_Click(object sender, RoutedEventArgs e) => ApplyZoom(1.0, null);

    private void FitButton_Click(object sender, RoutedEventArgs e) => FitPage();

    private void FitPage()
    {
        // 画布是上下 4 块的长条：只按宽度铺满，纵向继续滚动，别把字缩成一条线
        var zoom = Math.Min(1.0, Math.Max(1, Viewport.ActualWidth - 24) / PageWidth);
        ApplyZoom(zoom, null);
        Scroller.ScrollToHorizontalOffset(0);
    }

    /// <summary>打开时先保证「一屏正好看见一整块」，老师不用先找底部。</summary>
    private void FitBlockToViewport()
    {
        if (Viewport.ActualHeight < 100) return;
        var zoom = Math.Clamp((Viewport.ActualHeight - 8) / BlockHeight, 0.6, 1.0);
        ApplyZoom(zoom, null);
    }

    /// <summary>以锚点（视口坐标）为中心缩放，锚点下的内容保持不动。</summary>
    private void ApplyZoom(double zoom, Point? anchor)
    {
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        if (Math.Abs(zoom - _zoom) < 0.0005) return;

        var anchorPoint = anchor ?? new Point(Viewport.ActualWidth / 2, Viewport.ActualHeight / 2);
        var contentX = (Scroller.HorizontalOffset + anchorPoint.X) / _zoom;
        var contentY = (Scroller.VerticalOffset + anchorPoint.Y) / _zoom;

        _zoom = zoom;
        PageHost.LayoutTransform = new ScaleTransform(_zoom, _zoom);
        Scroller.UpdateLayout();
        Scroller.ScrollToHorizontalOffset(contentX * _zoom - anchorPoint.X);
        Scroller.ScrollToVerticalOffset(contentY * _zoom - anchorPoint.Y);

        ZoomTextButton.Content = $"{_zoom * 100:0}%";
        UpdateStatus();
    }

    /// <summary>滚动时更新「当前在第几块」，全屏没状态栏时口头提示。</summary>
    private void Scroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        var block = CurrentBlockIndex();
        if (block == _blockIndex) return;
        _blockIndex = block;
        UpdateStatus();
        if (_fullscreen) ShowHint($"第 {_blockIndex + 1} / {BlockCount} 块");
    }

    /// <summary>视口中心落在第几块（0 起）。</summary>
    private int CurrentBlockIndex()
    {
        var centerY = (Scroller.VerticalOffset + Scroller.ViewportHeight / 2) / Math.Max(0.01, _zoom);
        return Math.Clamp((int)Math.Floor(centerY / BlockHeight), 0, BlockCount - 1);
    }

    private void Viewport_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;   // 普通滚轮留给滚动条
        ApplyZoom(_zoom * (e.Delta > 0 ? 1.1 : 1 / 1.1), e.GetPosition(Viewport));
        e.Handled = true;
    }

    // ==================== 鼠标：抓手/滑扫 ====================

    private void Viewport_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        Board.Focus();

        // 全屏时右上角「退出全屏」是浮在画布上的按钮：抓手模式下如果先抢了这次点击，
        // 按钮就永远点不动 —— 命中浮层控件时直接放行
        if (IsOverlayHit(e.OriginalSource)) return;

        var handMode = _tool == Tool.Hand || Keyboard.IsKeyDown(Key.Space);
        if (e.ChangedButton == MouseButton.Middle || (e.ChangedButton == MouseButton.Left && handMode))
        {
            _mousePanning = true;
            _mousePanStart = e.GetPosition(Viewport);
            _mousePanOffsetX = Scroller.HorizontalOffset;
            _mousePanOffsetY = Scroller.VerticalOffset;
            Viewport.CaptureMouse();
            Board.Cursor = Cursors.ScrollAll;
            e.Handled = true;
            return;
        }

        if (_swipeArmed && e.ChangedButton == MouseButton.Left)
        {
            _swipeTracking = true;
            _swipeMoved = false;
            _swipeStart = e.GetPosition(Viewport);
            Viewport.CaptureMouse();
            e.Handled = true;
        }
    }

    private void Viewport_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_mousePanning)
        {
            var p = e.GetPosition(Viewport);
            Scroller.ScrollToHorizontalOffset(_mousePanOffsetX - (p.X - _mousePanStart.X));
            Scroller.ScrollToVerticalOffset(_mousePanOffsetY - (p.Y - _mousePanStart.Y));
            e.Handled = true;
            return;
        }

        if (_swipeTracking)
        {
            var p = e.GetPosition(Viewport);
            if ((p - _swipeStart).Length >= SwipeClearDistance) _swipeMoved = true;
            e.Handled = true;
        }
    }

    private void Viewport_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_mousePanning)
        {
            _mousePanning = false;
            Viewport.ReleaseMouseCapture();
            Board.Cursor = _tool is Tool.EraseStroke or Tool.ErasePoint ? Cursors.Cross
                : _tool is Tool.Hand or Tool.Palm ? Cursors.Hand
                : Cursors.Pen;
            ShowEdgeHint();
            e.Handled = true;
            return;
        }

        if (_swipeTracking)
        {
            _swipeTracking = false;
            Viewport.ReleaseMouseCapture();
            if (_swipeMoved) SwipeClearPage();
            else ShowHint("滑动距离太短，请从屏幕一侧划到另一侧");
            _swipeMoved = false;
            e.Handled = true;
        }
    }

    // ==================== 触摸：单指书写 / 双指拖动缩放 / 手掌擦 ====================

    private void Viewport_PreviewTouchDown(object? sender, TouchEventArgs e)
    {
        var tp = e.GetTouchPoint(Viewport);
        _touches[e.TouchDevice.Id] = tp.Position;

        // 手指点在全屏退出按钮上时放行，别被手掌擦 / 抓手吞掉
        if (e.OriginalSource is DependencyObject src && IsOverlayHit(src)) return;

        // 笔在写时，触摸一律按“手掌”处理：擦除而不是落笔，也不进双指手势（避免误缩放手写内容）
        if (_penActive)
        {
            if (!_palmErasing) StartPalmErase(tp.Position);
            else MovePalmCursor(tp.Position);
            e.Handled = true;
            return;
        }

        if (_touches.Count == 1)
        {
            if (_swipeArmed)
            {
                _swipeTracking = true;
                _swipeMoved = false;
                _swipeStart = tp.Position;
                e.Handled = true;
                return;
            }

            if (_tool == Tool.Hand)
            {
                _fingerPanning = true;
                _fingerPanStart = tp.Position;
                _fingerPanOffsetX = Scroller.HorizontalOffset;
                _fingerPanOffsetY = Scroller.VerticalOffset;
                e.Handled = true;
                return;
            }

            if (_tool == Tool.Palm || IsPalm(tp))
            {
                StartPalmErase(tp.Position);
                e.Handled = true;
                return;
            }

            return;   // 单指交给 InkCanvas 书写
        }

        // 第二根手指：取消当前笔画，进入拖动/缩放
        EndPalmErase();
        _fingerPanning = false;
        if (!_gestureActive) BeginGesture();
        e.Handled = true;
    }

    private void Viewport_PreviewTouchMove(object? sender, TouchEventArgs e)
    {
        if (!_touches.ContainsKey(e.TouchDevice.Id)) return;
        var tp = e.GetTouchPoint(Viewport);
        _touches[e.TouchDevice.Id] = tp.Position;

        if (_gestureActive)
        {
            if (_touches.Count >= 2) UpdateGesture();
            e.Handled = true;
            return;
        }

        if (_fingerPanning)
        {
            Scroller.ScrollToHorizontalOffset(_fingerPanOffsetX - (tp.Position.X - _fingerPanStart.X));
            Scroller.ScrollToVerticalOffset(_fingerPanOffsetY - (tp.Position.Y - _fingerPanStart.Y));
            e.Handled = true;
            return;
        }

        if (_palmErasing)
        {
            MovePalmCursor(tp.Position);
            EraseAt(BoardPoint(tp.Position), PalmDiameter / _zoom);
            e.Handled = true;
            return;
        }

        if (_swipeTracking)
        {
            if ((tp.Position - _swipeStart).Length >= SwipeClearDistance) _swipeMoved = true;
            e.Handled = true;
        }
    }

    private void Viewport_PreviewTouchUp(object? sender, TouchEventArgs e)
    {
        _touches.Remove(e.TouchDevice.Id);

        if (_gestureActive && _touches.Count < 2) _gestureActive = false;

        if (_touches.Count == 0)
        {
            if (_palmErasing) EndPalmErase();
            if (_fingerPanning) _fingerPanning = false;
            if (_swipeTracking)
            {
                _swipeTracking = false;
                if (_swipeMoved) SwipeClearPage();
                else ShowHint("滑动距离太短，请从屏幕一侧划到另一侧");
                _swipeMoved = false;
            }
            if (_tool is Tool.Pen or Tool.Highlighter)
                Board.EditingMode = InkCanvasEditingMode.Ink;
        }
    }

    private void BeginGesture()
    {
        Board.EditingMode = InkCanvasEditingMode.None;   // 取消第一根手指已经落下的笔
        _gestureActive = true;

        var pts = _touches.Values.Take(2).ToList();
        _gestureCenter = new Point((pts[0].X + pts[1].X) / 2, (pts[0].Y + pts[1].Y) / 2);
        _gestureDistance = Math.Max(16, (pts[0] - pts[1]).Length);
        _gestureZoom = _zoom;
        _gestureContent = new Point(
            (Scroller.HorizontalOffset + _gestureCenter.X) / _zoom,
            (Scroller.VerticalOffset + _gestureCenter.Y) / _zoom);
        ShowHint("双指：拖动平移 · 捏合缩放");
    }

    private void UpdateGesture()
    {
        var pts = _touches.Values.Take(2).ToList();
        var center = new Point((pts[0].X + pts[1].X) / 2, (pts[0].Y + pts[1].Y) / 2);
        var distance = Math.Max(16, (pts[0] - pts[1]).Length);

        var zoom = Math.Clamp(_gestureZoom * distance / _gestureDistance, MinZoom, MaxZoom);
        _zoom = zoom;
        PageHost.LayoutTransform = new ScaleTransform(zoom, zoom);
        Scroller.UpdateLayout();
        Scroller.ScrollToHorizontalOffset(_gestureContent.X * zoom - center.X);
        Scroller.ScrollToVerticalOffset(_gestureContent.Y * zoom - center.Y);
        ZoomTextButton.Content = $"{zoom * 100:0}%";
    }

    private static bool IsPalm(TouchPoint tp) =>
        tp.Size.Width >= 32 || tp.Size.Height >= 32;

    private Point BoardPoint(Point viewportPoint) =>
        Board.PointFromScreen(Viewport.PointToScreen(viewportPoint));

    // ==================== 手掌擦 ====================

    private void StartPalmErase(Point viewportPoint)
    {
        _palmErasing = true;
        MovePalmCursor(viewportPoint);
        EraseAt(BoardPoint(viewportPoint), PalmDiameter / _zoom);
    }

    private void EndPalmErase()
    {
        _palmErasing = false;
        HidePalmCursor();
    }

    private void MovePalmCursor(Point viewportPoint)
    {
        PalmCursor.Visibility = Visibility.Visible;
        Canvas.SetLeft(PalmCursor, viewportPoint.X - PalmDiameter / 2);
        Canvas.SetTop(PalmCursor, viewportPoint.Y - PalmDiameter / 2);
    }

    private void HidePalmCursor() => PalmCursor.Visibility = Visibility.Collapsed;

    private void EraseAt(Point point, double diameter)
    {
        var page = CurrentPage;
        if (page == null || page.Strokes.Count == 0) return;

        var hits = page.Strokes.Where(s => s.HitTest(point, diameter)).ToList();
        if (hits.Count == 0) return;
        RemoveStrokesAsOneEdit(hits);
    }

    // ==================== 滑扫清屏 ====================

    private void SwipeClearButton_Click(object sender, RoutedEventArgs e)
    {
        _swipeArmed = SwipeClearButton.IsChecked == true;
        if (_swipeArmed)
        {
            Board.EditingMode = InkCanvasEditingMode.None;
            Board.Cursor = Cursors.Cross;
            ShowHint("滑扫清屏：用手指或鼠标从屏幕一侧划过");
        }
        else
        {
            SetTool(_tool);
        }
        UpdateStatus();
    }

    private void SwipeClearPage()
    {
        var page = CurrentPage;
        if (page == null) return;
        if (page.Strokes.Count == 0)
        {
            ShowHint("本页没有内容");
            EndSwipeMode();
            return;
        }

        var animation = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150))
        {
            AutoReverse = true,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        animation.Completed += (_, _) =>
        {
            Board.BeginAnimation(OpacityProperty, null);
            Board.Opacity = 1;
            page.Strokes.Clear();
            ShowHint("已清空本页（可撤销）");
        };
        Board.BeginAnimation(OpacityProperty, animation);
        EndSwipeMode();
    }

    private void EndSwipeMode()
    {
        _swipeArmed = false;
        SwipeClearButton.IsChecked = false;
        SetTool(_tool);
    }

    // ==================== 板书分页 ====================

    private void RebuildPageStrip()
    {
        PageItems.Children.Clear();
        var accent = Application.Current.TryFindResource("Theme.AccentStrong") as Brush;

        for (var i = 0; i < _pages.Count; i++)
        {
            var index = i;
            var button = new Button
            {
                Content = (i + 1).ToString(),
                Style = (Style)FindResource("ActBtn"),
                Height = 30,
                MinWidth = 40,
                Padding = new Thickness(6, 0, 6, 0),
                Margin = new Thickness(i == 0 ? 0 : 4, 0, 0, 0),
                Tag = index,
                ToolTip = $"第 {i + 1} 块板书（Ctrl+PgUp/PgDn 切换）",
            };
            if (i == _pageIndex)
            {
                button.Background = accent ?? Brushes.SteelBlue;
                button.Foreground = Brushes.White;
            }
            button.Click += (_, _) => SwitchPage(index);
            PageItems.Children.Add(button);
        }
    }

    private void AddPageButton_Click(object sender, RoutedEventArgs e) => AddPage();

    private void AddPage()
    {
        _pages.Add(new BoardPage());
        SwitchPage(_pages.Count - 1);
        ShowHint($"已新建白板 {_pages.Count}（上下 {BlockCount} 块）");
    }

    private void DeletePageButton_Click(object sender, RoutedEventArgs e)
    {
        var page = CurrentPage;
        if (page == null) return;

        if (_pages.Count == 1)
        {
            if (page.Strokes.Count == 0) return;
            if (MessageBox.Show(this, "这是最后一块白板，清空它？", "删除白板",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            page.Strokes.Clear();
            ShowHint("已清空当前白板（可撤销）");
            return;
        }

        if (MessageBox.Show(this, $"删除白板 {_pageIndex + 1}？删除后无法恢复。", "删除白板",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        page.Strokes.StrokesChanged -= OnStrokesChanged;
        _pages.RemoveAt(_pageIndex);
        var next = Math.Min(_pageIndex, _pages.Count - 1);
        _pageIndex = -1;
        SwitchPage(next);
    }

    private void SwitchPage(int index)
    {
        if (index < 0 || index >= _pages.Count) return;
        if (index == _pageIndex) return;

        var oldPage = CurrentPage;
        if (oldPage != null) oldPage.Strokes.StrokesChanged -= OnStrokesChanged;
        _pageIndex = index;

        Board.Strokes = _pages[index].Strokes;
        Board.Strokes.StrokesChanged += OnStrokesChanged;

        RebuildPageStrip();
        UpdateUndoButtons();
        UpdateStatus();
        // 画图叠层跟着换页：先把上一页的图形存回去，再载入这一页的
        if (oldPage != null && GeoModeButton.IsChecked == true && _geoReady) _ = SwitchGeoAsync(oldPage);
        // 全屏时状态栏和页签都藏起来了，切页后必须给个口头的"你在第几块白板"
        if (_fullscreen) ShowHint($"白板 {_pageIndex + 1} / {_pages.Count}");
    }

    /// <summary>点击落在浮层按钮（全屏退出）上时返回 true，避免抓手模式把它吞掉。</summary>
    private bool IsOverlayHit(object? source)
    {
        if (FullscreenExitButton.Visibility != Visibility.Visible) return false;
        var node = source as DependencyObject;
        while (node != null)
        {
            if (ReferenceEquals(node, FullscreenExitButton)) return true;
            node = node switch
            {
                Visual or System.Windows.Media.Media3D.Visual3D => VisualTreeHelper.GetParent(node),
                FrameworkContentElement content => content.Parent,
                _ => null,
            };
        }
        return false;
    }

    /// <summary>拖到画布边缘时提醒一句，免得老师以为白板卡住了。</summary>
    private void ShowEdgeHint()
    {
        var tips = new List<string>();
        if (Scroller.VerticalOffset <= 1) tips.Add($"上面到头了（第 1 块）");
        if (Scroller.VerticalOffset >= Scroller.ScrollableHeight - 1) tips.Add($"下面到头了（第 {BlockCount} 块）");
        if (Scroller.ScrollableWidth > 1 && Scroller.HorizontalOffset <= 1) tips.Add("左边到头了");
        if (Scroller.ScrollableWidth > 1 && Scroller.HorizontalOffset >= Scroller.ScrollableWidth - 1) tips.Add("右边到头了");
        if (tips.Count == 0) return;

        var next = Scroller.VerticalOffset >= Scroller.ScrollableHeight - 1
            ? (_fullscreen ? "换一块白板按 Ctrl+PgDn" : "换一块白板点底部页签或按 Ctrl+PgDn")
            : $"往下拖就是第 {_blockIndex + 2} 块";
        ShowHint($"{string.Join("、", tips)} · {next}");
    }

    // ==================== 手机端白板控制 ====================

    private void PollRemote()
    {
        while (WhiteboardRemoteHub.Take() is { } command)
        {
            if (!ApplyRemoteCommand(command)) return;
        }
        PushRemoteState();
    }

    /// <summary>执行手机端命令；返回 false 表示窗口已关闭。</summary>
    private bool ApplyRemoteCommand(string command)
    {
        switch (command)
        {
            case "max": ToggleMaximize(); break;
            case "full": ToggleFullscreen(); break;
            case "center": CenterOnScreen(); break;
            case "left": MoveBy(-80, 0); break;
            case "right": MoveBy(80, 0); break;
            case "up": MoveBy(0, -80); break;
            case "down": MoveBy(0, 80); break;

            case "newpage": AddPage(); break;
            case "prevpage": SwitchPage(_pageIndex - 1); break;
            case "nextpage": SwitchPage(_pageIndex + 1); break;

            case "undo": Undo(); break;
            case "redo": Redo(); break;
            case "clear": ClearCurrentPage(false); break;
            case "save": SaveCurrentPage(); break;

            case "pen": SetTool(Tool.Pen); break;
            case "highlighter": SetTool(Tool.Highlighter); break;
            case "eraser": SetTool(Tool.EraseStroke); break;
            case "palmeraser": SetTool(Tool.Palm); break;
            case "hand": SetTool(Tool.Hand); break;

            case "fit": FitPage(); break;
            case "zoom100": ApplyZoom(1.0, null); break;

            case "bgwhite": ApplyBackground("#FFFFFF", "none"); break;
            case "bgcream": ApplyBackground("#FFFDF3", "none"); break;
            case "bggreen": ApplyBackground("#0F3D2E", "none"); break;
            case "bgblack": ApplyBackground("#1E1E1E", "none"); break;
            case "bggrid": ApplyBackground(_bgColorHex, _bgPattern == "grid" ? "none" : "grid"); break;

            case "close":
                Close();
                return false;
        }
        return true;
    }

    private void ToggleMaximize()
    {
        if (_fullscreen) ToggleFullscreen();
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateStatus();
    }

    private void RestoreFromMaximized()
    {
        if (_fullscreen) ToggleFullscreen();
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
    }

    private void CenterOnScreen()
    {
        RestoreFromMaximized();
        var area = SystemParameters.WorkArea;
        var w = ActualWidth > 0 ? ActualWidth : Width;
        var h = ActualHeight > 0 ? ActualHeight : Height;
        Left = area.Left + Math.Max(0, (area.Width - w) / 2);
        Top = area.Top + Math.Max(0, (area.Height - h) / 2);
    }

    private void MoveBy(double dx, double dy)
    {
        RestoreFromMaximized();
        var area = SystemParameters.WorkArea;
        var w = ActualWidth > 0 ? ActualWidth : Width;
        var h = ActualHeight > 0 ? ActualHeight : Height;
        Left = Math.Clamp(Left + dx, area.Left - w + 160, area.Right - 160);
        Top = Math.Clamp(Top + dy, area.Top, area.Bottom - 120);
    }

    private void PushRemoteState()
    {
        WhiteboardRemoteHub.Update(new WhiteboardSnapshot(
            true, _pageIndex, _pages.Count, ToolName(_tool), _zoom,
            _fullscreen, !_fullscreen && WindowState == WindowState.Maximized, _bgColorHex));
    }

    // ==================== 全屏 ====================

    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        var chrome = WindowChrome.GetWindowChrome(this);
        _fullscreen = !_fullscreen;

        if (_fullscreen)
        {
            _prevWindowState = WindowState;
            TitleRow.Height = new GridLength(0);
            ToolRow.Height = new GridLength(0);
            PageRow.Height = new GridLength(0);
            TitleBar.Visibility = Visibility.Collapsed;
            ToolBarBorder.Visibility = Visibility.Collapsed;
            PageBar.Visibility = Visibility.Collapsed;
            FullscreenExitButton.Visibility = Visibility.Visible;
            if (chrome != null)
            {
                chrome.CaptionHeight = 0;
                WindowChrome.SetWindowChrome(this, chrome);
            }
            WindowState = WindowState.Maximized;
            ShowHint("已进入全屏 · F11 或 Esc 退出");
        }
        else
        {
            TitleRow.Height = new GridLength(40);
            ToolRow.Height = GridLength.Auto;
            PageRow.Height = GridLength.Auto;
            TitleBar.Visibility = Visibility.Visible;
            ToolBarBorder.Visibility = Visibility.Visible;
            PageBar.Visibility = Visibility.Visible;
            FullscreenExitButton.Visibility = Visibility.Collapsed;
            if (chrome != null)
            {
                chrome.CaptionHeight = 40;
                WindowChrome.SetWindowChrome(this, chrome);
            }
            WindowState = _prevWindowState;
        }

        UpdateStatus();
    }

    // ==================== 快捷键 ====================

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_fullscreen) ToggleFullscreen();
            else if (_swipeArmed) EndSwipeMode();
            else if (_tool != Tool.Pen) SetTool(Tool.Pen);
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.Z)
        {
            if (shift) Redo(); else Undo();
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.Y)
        {
            Redo();
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.S)
        {
            SaveCurrentPage();
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key is Key.PageUp or Key.PageDown)
        {
            SwitchPage(_pageIndex + (e.Key == Key.PageDown ? 1 : -1));
            e.Handled = true;
            return;
        }

        if (!ctrl && e.Key is >= Key.D1 and <= Key.D5)
        {
            SetTool((Tool)(e.Key - Key.D1));
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space)
        {
            Board.Cursor = Cursors.ScrollAll;
            e.Handled = false;
        }
    }

    // ==================== 画图叠层 ====================

    private async void GeoModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (GeoModeButton.IsChecked == true) await EnterGeoAsync();
        else await LeaveGeoAsync();
    }

    private async Task EnterGeoAsync()
    {
        GeoLayer.Visibility = Visibility.Visible;
        GeoLoading.Visibility = Visibility.Visible;
        GeoLoadingText.Text = "画图工具加载中…";
        try
        {
            if (!_geoReady) await InitGeoAsync();
            GeoLoading.Visibility = Visibility.Collapsed;
            await ImportGeoAsync(CurrentPage);
            GeoView.Focus();
            ShowHint("画图：点「画图 ▾」选工具 · 右下角「退出画图」回到手写");
        }
        catch (Exception ex)
        {
            GeoLoading.Visibility = Visibility.Visible;
            GeoLoadingText.Text = "画图工具加载失败：" + ex.GetBaseException().Message;
        }
    }

    private async Task LeaveGeoAsync()
    {
        await CaptureGeoAsync(CurrentPage);
        GeoLayer.Visibility = Visibility.Collapsed;
        Board.Focus();
        ShowHint("已退出画图，图形留着；再点「画图」继续");
    }

    /// <summary>第一次进画图：把画图页写到本机临时目录，用独立数据目录起一个 WebView2。</summary>
    private async Task InitGeoAsync()
    {
        var folder = Path.Combine(App.DataRoot, "WebView2Whiteboard");
        Directory.CreateDirectory(folder);
        var htmlPath = Path.Combine(folder, "board.html");
        File.WriteAllText(htmlPath, WholeLessonHtml.BuildBoardPage(), new UTF8Encoding(false));

        var env = await CoreWebView2Environment.CreateAsync(null, folder);
        await GeoView.EnsureCoreWebView2Async(env);

        var settings = GeoView.CoreWebView2.Settings;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;   // Ctrl+F 之类不抢课堂按键
        GeoView.CoreWebView2.NavigationCompleted += (_, args) => _geoNav?.TrySetResult(args.IsSuccess);
        GeoView.CoreWebView2.WebMessageReceived += (_, args) =>
        {
            if (args.TryGetWebMessageAsString() != "nova-exit-geo") return;
            GeoModeButton.IsChecked = false;   // 程序改 IsChecked 不会触发 Click
            _ = LeaveGeoAsync();
        };

        _geoNav = new TaskCompletionSource<bool>();
        GeoView.CoreWebView2.Navigate(new Uri(htmlPath).AbsoluteUri);
        await Task.WhenAny(_geoNav.Task, Task.Delay(10_000));
        _geoNav = null;
        _geoReady = true;
    }

    /// <summary>把这一页存的图形交给画图层（没有就清空）。</summary>
    private async Task ImportGeoAsync(BoardPage? page)
    {
        if (!_geoReady || GeoView.CoreWebView2 == null) return;
        var json = page?.GeoJson ?? "";
        var call = string.IsNullOrEmpty(json)
            ? "__geoImport(null)"
            : "__geoImport(" + JsonSerializer.Serialize(json) + ")";
        try { await GeoView.CoreWebView2.ExecuteScriptAsync(call); } catch { }
    }

    /// <summary>把画图层的当前内容存回这一页。</summary>
    private async Task CaptureGeoAsync(BoardPage? page)
    {
        if (!_geoReady || page == null || GeoView.CoreWebView2 == null) return;
        if (GeoLayer.Visibility != Visibility.Visible) return;
        try
        {
            var raw = await GeoView.CoreWebView2.ExecuteScriptAsync(
                "window.__geoExport ? window.__geoExport() : ''");
            page.GeoJson = JsonSerializer.Deserialize<string>(raw) ?? "";
        }
        catch
        {
            // 画图层崩了也不能影响白板本身：这一页保持原样
        }
    }

    private async Task SwitchGeoAsync(BoardPage oldPage)
    {
        if (_geoSyncing) return;
        _geoSyncing = true;
        try
        {
            await CaptureGeoAsync(oldPage);
            await ImportGeoAsync(CurrentPage);
        }
        finally
        {
            _geoSyncing = false;
        }
    }

    // ==================== 保存 ====================

    private void SaveButton_Click(object sender, RoutedEventArgs e) => SaveCurrentPage();

    private async void SaveCurrentPage()
    {
        try
        {
            var page = CurrentPage;
            if (page == null) return;

            var folder = EnsureSaveFolder();
            var path = Path.Combine(folder,
                $"白板-第{_pageIndex + 1}张-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            RenderPageToPng(page, path);

            // 画图叠层正开着：顺手把图形也导出成一张 PNG，不然「保存本页」只存到了手写
            if (_geoReady && GeoLayer.Visibility == Visibility.Visible && GeoView.CoreWebView2 != null)
            {
                using var stream = new MemoryStream();
                await GeoView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
                File.WriteAllBytes(Path.ChangeExtension(path, null) + "-画图.png", stream.ToArray());
            }

            StatusText.Text = $"已保存：{Path.GetFileName(path)}";
            ShowHint($"已保存白板 {_pageIndex + 1} 的第 {_blockIndex + 1} 块位置");
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存失败：" + ex.GetBaseException().Message;
        }
    }

    private void SaveAllButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var pages = _pages.Where(p => p.Strokes.Count > 0).ToList();
            if (pages.Count == 0)
            {
                ShowHint("还没有可保存的内容");
                return;
            }

            var folder = EnsureSaveFolder();
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var saved = 0;
            for (var i = 0; i < _pages.Count; i++)
            {
                if (_pages[i].Strokes.Count == 0) continue;
                var path = Path.Combine(folder, $"白板-{stamp}-第{i + 1}张.png");
                RenderPageToPng(_pages[i], path);
                saved++;
            }

            StatusText.Text = $"已保存 {saved} 张白板";
            ShowHint($"已保存 {saved} 张白板到「白板」文件夹");
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存失败：" + ex.GetBaseException().Message;
        }
    }

    private static string EnsureSaveFolder()
    {
        var folder = Path.Combine(AppSettings.GetLessonFolder(), "白板");
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>离屏渲染一整块板书，按笔迹范围裁切后保存为 PNG。</summary>
    private void RenderPageToPng(BoardPage page, string path)
    {
        var strokes = new StrokeCollection(page.Strokes.Select(s => s.Clone()));
        var host = new Grid
        {
            Width = PageWidth,
            Height = PageHeight,
            Background = BuildPageBrush((Color)ColorConverter.ConvertFromString(_bgColorHex), _bgPattern),
        };
        // 导出时也把分块虚线和编号画上，打印/贴到课件里能看清是哪一块
        var guides = new Canvas { Width = PageWidth, Height = PageHeight, IsHitTestVisible = false };
        AddBlockGuides(guides);
        host.Children.Add(guides);
        var ink = new InkCanvas
        {
            Width = PageWidth,
            Height = PageHeight,
            Background = Brushes.Transparent,
            Strokes = strokes,
            EditingMode = InkCanvasEditingMode.None,
            IsHitTestVisible = false,
        };
        host.Children.Add(ink);
        host.Measure(new Size(PageWidth, PageHeight));
        host.Arrange(new Rect(0, 0, PageWidth, PageHeight));
        host.UpdateLayout();

        var bitmap = new RenderTargetBitmap((int)PageWidth, (int)PageHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host);

        var bounds = strokes.GetBounds();
        if (bounds.IsEmpty)
            bounds = new Rect(0, 0, PageWidth, PageHeight);
        else
        {
            bounds.Inflate(48, 48);
            bounds.Intersect(new Rect(0, 0, PageWidth, PageHeight));
        }

        BitmapSource output = bitmap;
        if (bounds.Width >= 8 && bounds.Height >= 8 &&
            (bounds.Width < PageWidth - 1 || bounds.Height < PageHeight - 1))
        {
            output = new CroppedBitmap(bitmap,
                new Int32Rect((int)bounds.X, (int)bounds.Y, (int)bounds.Width, (int)bounds.Height));
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(output));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(EnsureSaveFolder()) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "打开文件夹失败：" + ex.Message;
        }
    }

    // ==================== 状态与提示 ====================

    private void UpdateStatus()
    {
        var count = CurrentPage?.Strokes.Count ?? 0;
        StatusText.Text = $"白板 {_pageIndex + 1}/{_pages.Count} · 第 {_blockIndex + 1}/{BlockCount} 块 · " +
                          $"{ToolName(_tool)} · 缩放 {_zoom * 100:0}% · {count} 笔";
        PageTitleHint.Text = _darkBackground
            ? $"上下 {BlockCount} 块 · 深色背景已切白笔"
            : $"上下 {BlockCount} 块 · 单指书写 · 双指拖动缩放";
        PushRemoteState();
    }

    private static string ToolName(Tool tool) => tool switch
    {
        Tool.Pen => "笔",
        Tool.Highlighter => "荧光笔",
        Tool.EraseStroke => "整笔擦",
        Tool.ErasePoint => "局部擦",
        Tool.Palm => "手掌擦",
        Tool.Hand => "抓手",
        _ => "",
    };

    private void ShowHint(string text)
    {
        HintText.Text = text;
        HintBadge.Visibility = Visibility.Visible;

        _hintTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
        _hintTimer.Stop();
        _hintTimer.Tick -= HintTimer_Tick;
        _hintTimer.Tick += HintTimer_Tick;
        _hintTimer.Start();
    }

    private void HintTimer_Tick(object? sender, EventArgs e)
    {
        _hintTimer?.Stop();
        HintBadge.Visibility = Visibility.Collapsed;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
