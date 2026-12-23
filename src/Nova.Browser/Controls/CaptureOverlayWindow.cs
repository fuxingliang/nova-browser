using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Nova.Browser.Controls;

/// <summary>
/// 截图覆盖窗口的背景：一张图 + 它在窗口（虚拟屏幕 DIP 坐标）中的位置与显示尺寸。
/// Dim 是同一张图预先压暗 35% 的版本（显示用：遮罩烘焙进像素，一体机软件渲染下拖动选框不再每帧做全屏半透明叠加）。
/// 全屏截图 = 抓屏图铺满整个窗口（0,0,窗口宽,窗口高）；网页视口模式 = 按网页坐标换算。
/// 裁剪换算统一用"源像素宽 ÷ 显示 DIP 宽"的缩放比，两种模式通用。
/// </summary>
public sealed record CaptureBackground(BitmapSource Source, BitmapSource Dim, double X, double Y, double Width, double Height);

/// <summary>
/// Snipaste 式截图覆盖窗口：全屏"暂停屏幕"（背景 = 全屏截图，1:1 铺满整个虚拟屏幕），
/// 完整流程：左键框选 → 松手工具条浮现 → 可继续编辑选区（拖拽移动 / 缩放手柄 /
/// 右键重新框选 / Esc 取消）→ 选工具即执行。
/// - 窗口背景必须不透明，否则会露出下层 WebView2 渲染窗口（画面没有"暂停"）
/// - 选区坐标 = 窗口坐标（全屏窗口从虚拟屏幕原点开始），回调时转回屏幕 DIP 坐标
/// </summary>
public sealed class CaptureOverlayWindow : Window
{
    /// <summary>
    /// 截图结果：直接给出从背景图裁剪出的 BitmapSource（免二次抓图）+ 选区屏幕坐标（WPF DIP）
    /// + 选区显示尺寸（DIP，贴图 1:1 的硬依据）+ 所选工具。
    /// </summary>
    public sealed record Result(BitmapSource Image,
        double X, double Y, double Width, double Height, string Tool);

    public const string ToolPin = "pin";
    public const string ToolSave = "save";
    public const string ToolCopy = "copy";
    public const string ToolOcr = "ocr";
    /// <summary>送 AI：把选区贴进已打开的 AI 网页输入框（一体机没有键盘，由 Nova 代按 Ctrl+V）。</summary>
    public const string ToolAi = "ai";
    public const string ToolDraw = "draw";
    public const string ToolCancel = "cancel";
    /// <summary>录屏模式：确认选区并开始录制（独立覆盖窗的"开始录制"按钮）。</summary>
    public const string ToolRecord = "record";

    internal const double MaskAlpha = 0.35;   // 选区外遮罩透明度（Snipaste 风格，DrawLayer 自绘用）
    internal const int HandleSize = 8;        // 缩放手柄边长（DrawLayer 自绘用）
    private const double MinSel = 10;        // 选区最小边长

    private readonly Action<Result> _onComplete;
    private readonly bool _recording;         // true = 录屏选区模式（工具条只有"开始录制/取消"）
    private readonly double _bgX, _bgY, _bgW, _bgH;      // 视口截图在窗口中的位置/尺寸（DIP）
    private readonly double _screenLeft, _screenTop;     // 虚拟屏幕原点（窗口坐标 → 屏幕坐标）

    private readonly DrawLayer _drawLayer;        // 自绘层：选区框/手柄/尺寸全用 DrawingContext 绘制
    private readonly StackPanel _toolbar;
    private readonly Border _toolbarFrame;
    private readonly Border _hint;
    private readonly BitmapSource _bgSource; // 背景图（内存图，选工具时直接裁剪，免二次抓图）
    private readonly ImageBrush _brightBrush; // 选区高亮：原图一块 Viewbox 盖在暗图上
    private readonly Rectangle _brightImg;

    private Rect _sel;              // 当前选区（窗口坐标，规范化）
    private bool _selecting;        // 正在框选
    private Point _anchor;          // 框选起点
    private Point _last;            // 最近鼠标点
    private int _handle = -1;       // -1 无；0-7 缩放手柄；8 移动选区
    private Point _dragLast;
    private bool _toolbarShown;
    private bool _done;

    // 手柄 0-7：左上 / 上中 / 右上 / 右中 / 右下 / 下中 / 左下 / 左中
    private static readonly Cursor[] HandleCursors =
    {
        Cursors.SizeNWSE, Cursors.SizeNS, Cursors.SizeNESW, Cursors.SizeWE,
        Cursors.SizeNWSE, Cursors.SizeNS, Cursors.SizeNESW, Cursors.SizeWE,
    };

    /// <param name="recording">true = 录屏选区模式：工具条只有「开始录制 / 取消」，提示文案同步切换。</param>
    public CaptureOverlayWindow(CaptureBackground bg, Action<Result> onComplete, bool recording = false)
    {
        _onComplete = onComplete;
        _recording = recording;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Cursor = Cursors.Cross;

        // 覆盖整个虚拟屏幕；背景不透明深色（盖住下层 WebView2 → 画面"暂停"）
        _screenLeft = SystemParameters.VirtualScreenLeft;
        _screenTop = SystemParameters.VirtualScreenTop;
        Left = _screenLeft;
        Top = _screenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x0E, 0x12));

        // 背景图按调用方算好的位置/尺寸铺设（全屏截图 = 铺满整个窗口，1:1 所见即所截）
        _bgSource = bg.Source;
        _bgX = bg.X;
        _bgY = bg.Y;
        _bgW = bg.Width;
        _bgH = bg.Height;

        var canvas = new Canvas();
        Content = canvas;

        // 1. 背景图——用预先压暗 35% 的暗图铺满（静止不动，拖动选框时不再每帧整屏半透明混合）；
        //    同时保留原图供选工具后直接裁剪（秒出，不二次抓图）。
        var dimImg = new Image
        {
            Source = bg.Dim ?? _bgSource,
            Width = _bgW,
            Height = _bgH,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(dimImg, BitmapScalingMode.LowQuality);
        Canvas.SetLeft(dimImg, _bgX);
        Canvas.SetTop(dimImg, _bgY);
        canvas.Children.Add(dimImg);

        // 1b. 选区高亮：用原图的一块 Viewbox 覆盖在暗图上（只重绘选区这一小块）
        _brightBrush = new ImageBrush(_bgSource)
        {
            Stretch = Stretch.Fill,
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 0, 0),
        };
        _brightImg = new Rectangle
        {
            Fill = _brightBrush,
            Width = 0,
            Height = 0,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(_brightImg, BitmapScalingMode.LowQuality);
        canvas.Children.Add(_brightImg);

        // 2. 自绘层（选区框 / 手柄 / 尺寸标签）：只占选区附近一块（见 RenderSelection），
        //    重绘面积小，一体机软件渲染下拖拽也跟手。
        _drawLayer = new DrawLayer
        {
            Width = Width,
            Height = Height,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(_drawLayer, 0);
        Canvas.SetTop(_drawLayer, 0);
        canvas.Children.Add(_drawLayer);

        // 3. 工具条（选区下方浮现，选工具即执行）
        _toolbar = new StackPanel { Orientation = Orientation.Horizontal };
        if (_recording)
        {
            // 录屏模式：只有"开始录制 / 取消"两个动作，文字按钮让意图一目了然
            _toolbar.Children.Add(MakeTextButton("\uE714", Locale.Get("Str.RecordStart"), Locale.Get("Str.RecordStartTip"),
                () => Complete(ToolRecord)));
            _toolbar.Children.Add(MakeTextButton("\uE711", Locale.Get("Str.RecordCancelShort"), Locale.Get("Str.RecordCancelTip"),
                () => Complete(ToolCancel)));
        }
        else
        {
            _toolbar.Children.Add(MakeOverlayTool("\uE718", "贴图", () => Complete(ToolPin)));
            _toolbar.Children.Add(MakeOverlayTool("\uE74E", "存盘", () => Complete(ToolSave)));
            _toolbar.Children.Add(MakeOverlayTool("\uE8C8", "复制", () => Complete(ToolCopy)));
            _toolbar.Children.Add(MakeOverlayTool("\uE943", "识别", () => Complete(ToolOcr))); // 文字识别（Windows OCR）
            _toolbar.Children.Add(MakeOverlayTool("\uE8BD", "送 AI", () => Complete(ToolAi))); // 贴进已打开的 AI 网页输入框
            _toolbar.Children.Add(MakeOverlayTool("\uE70F", "写字", () => Complete(ToolDraw)));
            _toolbar.Children.Add(MakeOverlayTool("\uE711", "取消", () => Complete(ToolCancel)));
        }
        _toolbarFrame = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1D, 0x24)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x46, 0x50, 0x5E)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = _toolbar,
            Visibility = Visibility.Collapsed
        };
        canvas.Children.Add(_toolbarFrame);

        // 4. 底部提示条（框选前显示，不拦截鼠标）
        _hint = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xEA, 0x17, 0x1D, 0x24)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x31, 0x3B, 0x48)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 6, 14, 6),
            Child = new TextBlock
            {
                Text = _recording
                    ? Locale.Get("Str.RecordSelectHint")
                    : "按住左键框选截图区域 · 右键重新框选 · Esc 取消",
                Foreground = new SolidColorBrush(Color.FromRgb(0xC7, 0xD0, 0xDA)),
                FontSize = 13
            },
            IsHitTestVisible = false
        };
        canvas.Children.Add(_hint);
        _hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(_hint, Math.Max(4, (Width - _hint.DesiredSize.Width) / 2));
        Canvas.SetTop(_hint, Height - 52);

        // 统一用窗口预览事件处理交互（先于子元素），保证任何位置都能框选
        PreviewMouseLeftButtonDown += OnPreviewLeftDown;
        PreviewMouseMove += OnPreviewMove;
        PreviewMouseLeftButtonUp += OnPreviewLeftUp;
        PreviewMouseRightButtonDown += OnPreviewRightDown;
        // 一体机触摸：手指点在工具条上直接触发按钮，不依赖触摸→鼠标的提升
        PreviewTouchDown += OnPreviewTouchDown;
        PreviewKeyDown += OnPreviewKeyDown;

        _sel = new Rect(0, 0, 0, 0);
        RenderSelection();
    }

    // ==================== 交互 ====================

    private void OnPreviewLeftDown(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition((UIElement)Content);
        if (_selecting || _handle >= 0) return;

        // 工具条上的点击交给按钮（选工具即执行），绝不能落入"选区外→重新框选"分支
        if (IsOverToolbar(p)) return;

        if (_sel.Width > 0 && _sel.Height > 0)
        {
            var h = HitTestHandle(p);
            if (h >= 0) // 缩放手柄
            {
                _handle = h;
                _dragLast = p;
                HideToolbar();
                CaptureInput();
                e.Handled = true;
                return;
            }
            if (_sel.Contains(p)) // 选区内部 → 移动（拖拽时工具条隐藏）
            {
                _handle = 8;
                _dragLast = p;
                HideToolbar();
                CaptureInput();
                e.Handled = true;
                return;
            }
            // 选区外点击 → 重新框选
        }
        StartSelect(p);
        CaptureInput();
        e.Handled = true;
    }

    private void OnPreviewMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition((UIElement)Content);
        if (_selecting)
        {
            _last = ClampToBg(p);
            UpdateSelection();
            e.Handled = true;
            return;
        }
        if (_handle >= 0) // 拖拽/缩放中
        {
            var dx = p.X - _dragLast.X;
            var dy = p.Y - _dragLast.Y;
            _dragLast = p;
            if (_handle == 8) MoveSelection(dx, dy);
            else ResizeSelection(_handle, dx, dy);
            UpdateSelection();
            e.Handled = true;
            return;
        }
        // 悬停光标提示（手柄 / 可移动 / 可框选）
        if (_sel.Width > 0 && _sel.Height > 0)
        {
            var h = HitTestHandle(p);
            if (h >= 0) Cursor = HandleCursors[h];
            else if (_sel.Contains(p)) Cursor = Cursors.SizeAll;
            else Cursor = Cursors.Cross;
        }
    }

    private void OnPreviewLeftUp(object sender, MouseButtonEventArgs e)
    {
        ((UIElement)Content).ReleaseMouseCapture();
        if (_selecting)
        {
            _selecting = false;
            if (_sel.Width < MinSel || _sel.Height < MinSel)
            {
                ClearSelectionUi(); // 点击没拖动 → 当作用户想重新框选
            }
            else
            {
                ShowToolbar();      // 松手 → 工具条浮现，进入编辑模式
                RenderSelection();
            }
            e.Handled = true;
            return;
        }
        if (_handle >= 0)
        {
            _handle = -1;
            if (_sel.Width >= MinSel && _sel.Height >= MinSel) ShowToolbar(); // 停下 → 工具条回来
            else ClearSelectionUi();
            e.Handled = true;
        }
    }

    /// <summary>触摸屏上「手指点按钮」常常没被提升成鼠标按下；这里直接把工具条上的触点转成按钮点击。</summary>
    private void OnPreviewTouchDown(object? sender, TouchEventArgs e)
    {
        var p = e.GetTouchPoint((UIElement)Content).Position;
        if (!IsOverToolbar(p)) return;
        var hit = ((UIElement)Content).InputHitTest(p) as DependencyObject;
        var btn = Ancestor<ButtonBase>(hit);
        if (btn is null) return;
        e.Handled = true;   // 不再进入框选，也不会再被提升成一次鼠标按下（避免点两次）
        btn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btn));
    }

    private static T? Ancestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T t) return t;
            try { node = VisualTreeHelper.GetParent(node); }
            catch { return null; }
        }
        return null;
    }

    private void OnPreviewRightDown(object sender, MouseButtonEventArgs e)
    {
        // 右键：重新框选（清空当前选区与工具条）
        _selecting = false;
        _handle = -1;
        ((UIElement)Content).ReleaseMouseCapture();
        ClearSelectionUi();
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Complete(ToolCancel); // Esc：取消本次截图 / 录屏
            e.Handled = true;
            return;
        }
        // 录屏模式：选区就绪后按 Enter 直接开录（键盘流用户不必去点工具条）
        if (_recording && e.Key == Key.Enter && _sel.Width >= MinSel && _sel.Height >= MinSel)
        {
            Complete(ToolRecord);
            e.Handled = true;
        }
    }

    // ==================== 选区逻辑 ====================

    private void StartSelect(Point p)
    {
        ClearSelectionUi();
        _selecting = true;
        _anchor = ClampToBg(p);
        _last = _anchor;
        _sel = new Rect(_anchor, new Size(0, 0));
        RenderSelection();
    }

    private void ClearSelectionUi()
    {
        _sel = new Rect(0, 0, 0, 0);
        _toolbarShown = false;
        _toolbarFrame.Visibility = Visibility.Collapsed;
        _hint.Visibility = Visibility.Visible;
        RenderSelection();
    }

    private void UpdateSelection()
    {
        if (_selecting)
        {
            var x = Math.Min(_anchor.X, _last.X);
            var y = Math.Min(_anchor.Y, _last.Y);
            var w = Math.Abs(_last.X - _anchor.X);
            var h = Math.Abs(_last.Y - _anchor.Y);
            _sel = new Rect(x, y, w, h);
        }
        RenderSelection();
    }

    private void MoveSelection(double dx, double dy)
    {
        var x = Math.Max(_bgX, Math.Min(_sel.X + dx, _bgX + _bgW - _sel.Width));
        var y = Math.Max(_bgY, Math.Min(_sel.Y + dy, _bgY + _bgH - _sel.Height));
        _sel = new Rect(x, y, _sel.Width, _sel.Height);
    }

    private void ResizeSelection(int h, double dx, double dy)
    {
        var r = _sel;
        switch (h)
        {
            case 0: r.X += dx; r.Y += dy; r.Width -= dx; r.Height -= dy; break;
            case 1: r.Y += dy; r.Height -= dy; break;
            case 2: r.Y += dy; r.Width += dx; r.Height -= dy; break;
            case 3: r.Width += dx; break;
            case 4: r.Width += dx; r.Height += dy; break;
            case 5: r.Height += dy; break;
            case 6: r.X += dx; r.Width -= dx; r.Height += dy; break;
            case 7: r.X += dx; r.Width -= dx; break;
        }
        // 最小尺寸约束（向左/上收边时保持另一边不动）
        if (r.Width < MinSel)
        {
            if (h is 0 or 6 or 7) r.X -= MinSel - r.Width;
            r.Width = MinSel;
        }
        if (r.Height < MinSel)
        {
            if (h is 0 or 1 or 2) r.Y -= MinSel - r.Height;
            r.Height = MinSel;
        }
        // 夹取在背景（视口）范围内
        var minX = _bgX;
        var minY = _bgY;
        var maxX = _bgX + _bgW;
        var maxY = _bgY + _bgH;
        r.Width = Math.Min(r.Width, maxX - minX);
        r.Height = Math.Min(r.Height, maxY - minY);
        r.X = Math.Max(minX, Math.Min(r.X, maxX - r.Width));
        r.Y = Math.Max(minY, Math.Min(r.Y, maxY - r.Height));
        _sel = r;
    }

    private Point ClampToBg(Point p)
        => new(Math.Max(_bgX, Math.Min(p.X, _bgX + _bgW)),
               Math.Max(_bgY, Math.Min(p.Y, _bgY + _bgH)));

    /// <summary>点击是否落在工具条区域内（工具条在选区下方，属于选区外，但应交给按钮处理）。</summary>
    private bool IsOverToolbar(Point p)
    {
        if (_toolbarFrame.Visibility != Visibility.Visible) return false;
        var size = MeasureToolbar();
        var r = new Rect(Canvas.GetLeft(_toolbarFrame), Canvas.GetTop(_toolbarFrame), size.Width, size.Height);
        return r.Contains(p);
    }

    /// <summary>工具条实际尺寸（按钮数量随模式变化，宽度不再写死）。</summary>
    private Size MeasureToolbar()
    {
        _toolbarFrame.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return new Size(
            Math.Max(_toolbarFrame.DesiredSize.Width, _toolbarFrame.ActualWidth),
            Math.Max(_toolbarFrame.DesiredSize.Height, _toolbarFrame.ActualHeight));
    }

    private int HitTestHandle(Point p)
    {
        if (_sel.Width < MinSel || _sel.Height < MinSel) return -1;
        for (var i = 0; i < 8; i++)
        {
            var pt = HandlePoint(i, _sel);
            if (Math.Abs(p.X - pt.X) <= HandleSize && Math.Abs(p.Y - pt.Y) <= HandleSize) return i;
        }
        return -1;
    }

    // ==================== 渲染 ====================

    private void RenderSelection()
    {
        var s = _sel;
        var editable = s.Width >= MinSel && s.Height >= MinSel;

        if (s.Width <= 0 || s.Height <= 0)
        {
            _drawLayer.Visibility = Visibility.Collapsed;
            _brightImg.Visibility = Visibility.Collapsed;
        }
        else
        {
            // 自绘层只占选区外扩一圈（手柄 + 尺寸标签），重绘面积小，一体机上也跟手
            const double pad = 44;
            var bx = Math.Max(0, s.X - pad);
            var by = Math.Max(0, s.Y - pad);
            var bx2 = Math.Min(Width, s.Right + pad);
            var by2 = Math.Min(Height, s.Bottom + pad);
            Canvas.SetLeft(_drawLayer, bx);
            Canvas.SetTop(_drawLayer, by);
            _drawLayer.Width = Math.Max(1, bx2 - bx);
            _drawLayer.Height = Math.Max(1, by2 - by);
            _drawLayer.OriginX = bx;
            _drawLayer.OriginY = by;
            _drawLayer.Visibility = Visibility.Visible;

            // 选区高亮：按原图像素取一块 Viewbox 盖在暗图上（不透明、不混合，近似零成本）
            var sx = _bgSource.PixelWidth / _bgW;
            var sy = _bgSource.PixelHeight / _bgH;
            var vx = Math.Max(0, (s.X - _bgX) * sx);
            var vy = Math.Max(0, (s.Y - _bgY) * sy);
            var vw = Math.Min(_bgSource.PixelWidth - vx, s.Width * sx);
            var vh = Math.Min(_bgSource.PixelHeight - vy, s.Height * sy);
            _brightBrush.Viewbox = new Rect(vx, vy, Math.Max(1, vw), Math.Max(1, vh));
            Canvas.SetLeft(_brightImg, s.X);
            Canvas.SetTop(_brightImg, s.Y);
            _brightImg.Width = s.Width;
            _brightImg.Height = s.Height;
            _brightImg.Visibility = Visibility.Visible;
        }

        // 交给自绘层重绘：只 InvalidateVisual 一张小画布，跳过 WPF 布局管线
        _drawLayer.Selection = s;
        _drawLayer.ShowHandles = !_selecting && _toolbarShown && editable;
        _drawLayer.ShowSize = editable;
        _drawLayer.SizeText = $"{Math.Round(s.Width)} × {Math.Round(s.Height)}";
        _drawLayer.InvalidateVisual();

        if (_toolbarShown) PositionToolbar();
    }

    /// <summary>8 个缩放手柄的锚点坐标（DrawLayer 自绘也用）。</summary>
    internal static Point HandlePoint(int i, Rect s)
    {
        var cx = s.X + s.Width / 2;
        var cy = s.Y + s.Height / 2;
        return i switch
        {
            0 => new Point(s.X, s.Y),
            1 => new Point(cx, s.Y),
            2 => new Point(s.Right, s.Y),
            3 => new Point(s.Right, cy),
            4 => new Point(s.Right, s.Bottom),
            5 => new Point(cx, s.Bottom),
            6 => new Point(s.X, s.Bottom),
            _ => new Point(s.X, cy),
        };
    }

    private void ShowToolbar()
    {
        _toolbarShown = true;
        _toolbarFrame.Visibility = Visibility.Visible;
        _hint.Visibility = Visibility.Collapsed;
        PositionToolbar();
    }

    private void HideToolbar()
    {
        _toolbarShown = false;
        _toolbarFrame.Visibility = Visibility.Collapsed;
    }

    private void PositionToolbar()
    {
        var size = MeasureToolbar();
        const double gap = 8, edge = 4;
        var tx = _sel.X + _sel.Width / 2 - size.Width / 2;
        var ty = _sel.Bottom + gap;
        // 选区贴屏幕底边时下方放不下 → 翻到选区上方；
        // 整屏框选时上下都没地方 → 直接放进选区顶部居中（跟着选区所在的那块屏走，不会跑到别的显示器）。
        if (ty + size.Height > Height - edge)
        {
            var above = _sel.Y - size.Height - gap;
            ty = above >= edge ? above : _sel.Y + gap;
        }
        // 水平：选区够宽就贴着选区居中（保证和选区在同一块屏），否则退回窗口居中
        if (_sel.Width >= size.Width + edge * 2)
            tx = Math.Max(_sel.X + edge, Math.Min(tx, _sel.Right - size.Width - edge));
        Canvas.SetLeft(_toolbarFrame, Math.Max(edge, Math.Min(tx, Width - size.Width - edge)));
        Canvas.SetTop(_toolbarFrame, Math.Max(edge, Math.Min(ty, Height - size.Height - edge)));
    }

    /// <summary>截图工具条按钮：比贴图工具条大一档（42×38），一体机上手指也点得中。</summary>
    private static ToggleButton MakeOverlayTool(string glyph, string tip, Action onClick)
    {
        var btn = PostitWindow.MakeToolButton(glyph, tip, onClick);
        btn.Width = 42;
        btn.Height = 38;
        btn.FontSize = 16;
        return btn;
    }

    /// <summary>录屏工具条的"图标 + 文字"按钮（复用截图工具条的同款深色圆角样式）。</summary>
    private static ToggleButton MakeTextButton(string glyph, string text, string tip, Action onClick)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center
        });
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 13.5,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        var btn = new ToggleButton
        {
            Content = row,
            ToolTip = tip,
            Height = 38,
            Margin = new Thickness(1),
            Padding = new Thickness(14, 0, 14, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x1D, 0x24, 0x2C)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xC7, 0xD0, 0xDA)),
            Cursor = Cursors.Hand,
            Template = PostitWindow.ToolButtonTemplate()
        };
        btn.Click += (_, _) => { btn.IsChecked = false; onClick(); };
        return btn;
    }

    private void CaptureInput() => ((UIElement)Content).CaptureMouse();

    // ==================== 完成 ====================

    private void Complete(string tool)
    {
        if (_done) return;
        _done = true;

        // 直接从内存背景图裁剪选区（背景 = 全屏截图，选区已在背景范围内被夹取）：
        // 跳过二次抓图 + 编解码，贴图/存盘/复制秒出。
        var scale = _bgSource.PixelWidth / _bgW; // 显示 DIP → 原始像素（背景等比拉伸，宽高比例一致）
        var px = (int)Math.Round((_sel.X - _bgX) * scale);
        var py = (int)Math.Round((_sel.Y - _bgY) * scale);
        var pw = (int)Math.Round(_sel.Width * scale);
        var ph = (int)Math.Round(_sel.Height * scale);
        px = Math.Clamp(px, 0, _bgSource.PixelWidth - 1);
        py = Math.Clamp(py, 0, _bgSource.PixelHeight - 1);
        pw = Math.Max(1, Math.Min(pw, _bgSource.PixelWidth - px));
        ph = Math.Max(1, Math.Min(ph, _bgSource.PixelHeight - py));
        var image = new CroppedBitmap(_bgSource, new Int32Rect(px, py, pw, ph));

        // 窗口坐标 → 屏幕 DIP 坐标（覆盖窗口铺满虚拟屏幕，原点即虚拟屏幕原点）
        var sx = _sel.X + _screenLeft;
        var sy = _sel.Y + _screenTop;
        var result = new Result(image, sx, sy, _sel.Width, _sel.Height, tool);

        Close();          // 先关覆盖窗口，再执行工具（贴图窗口不会被盖住）
        _onComplete(result);
    }
}

/// <summary>
/// 截图覆盖窗口的自绘层：遮罩 / 选区虚线框 / 缩放手柄 / 尺寸标签全部用 DrawingContext 绘制。
/// 全屏截图下 WPF 是软件渲染，UIElement 布局在每次鼠标移动时开销大（全屏矩形重绘卡顿）；
/// 自绘只重绘本画布（InvalidateVisual），拖拽框选明显更丝滑。覆盖全窗、不拦截鼠标。
/// 画刷/笔/尺寸文字全部缓存（静态冻结 / 值变化才重建），拖拽中零每帧分配。
/// </summary>
internal sealed class DrawLayer : Canvas
{
    // 静态冻结画刷/笔：OnRender 每帧复用，避免软件渲染下的每帧 GC 分配
    private static readonly SolidColorBrush FillBrush = Freeze(
        new SolidColorBrush(Color.FromArgb(0x20, 0x8A, 0xB4, 0xF8)));
    private static readonly Pen BorderPen = Freeze(new Pen(
        new SolidColorBrush(Color.FromRgb(0x8A, 0xB4, 0xF8)), 1.5)
    {
        DashStyle = new DashStyle([6, 4], 0)
    });
    private static readonly SolidColorBrush HandleBrush = Freeze(
        new SolidColorBrush(Color.FromRgb(0x8A, 0xB4, 0xF8)));
    private static readonly Pen HandlePen = Freeze(new Pen(Brushes.White, 1));
    private static readonly SolidColorBrush SizeBrush = Freeze(
        new SolidColorBrush(Color.FromRgb(0xC7, 0xD0, 0xDA)));
    private static readonly SolidColorBrush SizeBgBrush = Freeze(
        new SolidColorBrush(Color.FromArgb(0xE6, 0x17, 0x1D, 0x24)));
    private readonly TranslateTransform _shift = new();

    /// <summary>本画布在窗口中的位置（Selection 使用窗口坐标，OnRender 时整体平移回局部坐标）。</summary>
    public double OriginX { get; set; }
    public double OriginY { get; set; }

    public Rect Selection { get; set; }
    public bool ShowHandles { get; set; }
    public bool ShowSize { get; set; }

    private string _sizeTextValue = "";
    private FormattedText? _sizeText; // 缓存：文字没变就不重建（每帧赋值同文本的场景）

    /// <summary>尺寸标签文字；值变化时才重建 FormattedText（拖拽中框选尺寸逐像素变，文字变才重建）。</summary>
    public string SizeText
    {
        set
        {
            if (_sizeTextValue == value) return;
            _sizeTextValue = value;
            _sizeText = value.Length == 0
                ? null
                : new FormattedText(value, System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12,
                    SizeBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var s = Selection;
        if (s.Width <= 0 || s.Height <= 0) return;
        // 遮罩已烘焙进暗化底图（见 CaptureOverlayWindow），这里只画选区框 / 手柄 / 尺寸标签
        var w = OriginX + ActualWidth;
        var h = OriginY + ActualHeight;
        _shift.X = -OriginX;
        _shift.Y = -OriginY;
        dc.PushTransform(_shift);

        // 选区虚线框 + 半透明填充
        dc.DrawRectangle(FillBrush, BorderPen, s);

        // 缩放手柄（编辑模式才显示）
        if (ShowHandles)
        {
            var hs = CaptureOverlayWindow.HandleSize;
            for (var i = 0; i < 8; i++)
            {
                var pt = CaptureOverlayWindow.HandlePoint(i, s);
                dc.DrawRectangle(HandleBrush, HandlePen,
                    new Rect(pt.X - hs / 2.0, pt.Y - hs / 2.0, hs, hs));
            }
        }

        // 尺寸标签（选区上缘深色小胶囊）
        if (ShowSize && _sizeText is { } ft)
        {
            var lw = ft.Width + 12;
            var lh = ft.Height + 4;
            var lx = Math.Max(4, Math.Min(s.X + s.Width / 2 - lw / 2, w - lw - 4));
            var ly = Math.Max(4, Math.Min(s.Y - lh - 6 < 4 ? s.Bottom + 8 : s.Y - lh - 6, h - lh - 4));
            dc.DrawRoundedRectangle(SizeBgBrush, null, new Rect(lx, ly, lw, lh), 4, 4);
            dc.DrawText(ft, new Point(lx + 6, ly + 2));
        }
        dc.Pop();
    }

    private static T Freeze<T>(T o) where T : Freezable
    {
        o.Freeze();
        return o;
    }
}
