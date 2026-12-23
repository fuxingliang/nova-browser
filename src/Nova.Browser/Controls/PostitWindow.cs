using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nova.Browser.Controls;

/// <summary>
/// Snipaste 式贴图窗口：截图成功后把图片"钉"在屏幕最上层，
/// 图片下方浮出一排工具条（置顶 / 存盘 / 复制 / 写字 / 关闭），让用户选择处理方式。
/// - 无边框、无任务栏图标、不抢焦点（WS_EX_NOACTIVATE），浏览网页时贴图始终浮在最上面
/// - 按住左键拖动移动，滚轮缩放（写字标注中禁用，避免标注坐标漂移）
/// - 写字：用 InkCanvas 在图上手写标注，存盘 / 复制时标注一并合成进原图
/// - 每次截图贴一张，可多张并存
/// </summary>
public sealed class PostitWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    /// <summary>底部工具条 5 个按钮（30 + 2 margin）× 5 = 160px：小截图时窗口宽可能被它撑大。</summary>
    private const double ToolbarWidth = 160;

    /// <summary>当前所有存活的贴图窗口（用于"悬停贴图 Esc 即删"）。</summary>
    public static readonly List<PostitWindow> Live = new();

    private readonly BitmapSource _source;
    private readonly Image _image;
    private readonly InkCanvas _ink;
    private readonly ToggleButton _drawButton;
    private readonly double? _dipW;   // 目标显示尺寸（WPF DIP）= 框选 CSS × 网页缩放：贴图与网页 1:1 的硬依据
    private readonly double? _dipH;
    private double _scale = 1.0;
    private double _dpiScale = 1.0; // 显示器 DPI 缩放：物理像素 → WPF DIP（仅整页截图无选区尺寸时用）
    private bool _dragging;
    private Point _dragScreen;      // 鼠标拖拽：上一帧指针的屏幕坐标
    // 触摸：与板书图片同一套指针逻辑 —— 单指拖动，双指按两指中点锚定缩放并跟随中点平移
    private readonly Dictionary<int, Point> _touchPts = new(); // 触摸 deviceId → 屏幕 DIP 坐标
    private Point _touchLast;       // 单指拖动上一帧屏幕坐标
    private bool _pinching;
    private int _pinchIdA = -1, _pinchIdB = -1;   // 双指期间固定这两根手指，防止第三指误触换对导致窗口乱跳
    private double _pinchBaseScale = 1, _pinchD0 = 1;
    private double _pinchFx, _pinchFy;   // 起始时刻两指中点落在图片里的比例位置
    private double _pinchOx, _pinchOy;   // 图片左上角相对窗口的偏移
    // 双指手势防抖：起始死区、距离与中点低通平滑、缩放下限参考距离（商业截图软件手感）
    private double _pinchStartD, _pinchSmoothD, _pinchMx, _pinchMy;
    private bool _pinchEngaged;
    // 右下角缩放柄的触摸拖动（直接走触摸事件，不等 WPF Thumb 的触摸→鼠标提升，避免迟钝）
    private int _gripTouchId = -1;
    private Point _gripStartScreen;
    private double _gripStartScale, _gripStartW, _gripStartH;
    // 单指拖动死区，过滤按压时的轻微抖动
    private Point _touchStart;
    private bool _touchMoved;
    private long _touchFirstDownAt;   // 第一根手指按下的时刻（毫秒）：判断双指是否“几乎同时按下”
    private StackPanel _toolbar = null!;

    public PostitWindow(BitmapSource source, double? dipWidth = null, double? dipHeight = null)
    {
        _source = source;
        _dipW = dipWidth;
        _dipH = dipHeight;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        // 关键：透明窗口必须开 AllowsTransparency，否则 Background=Transparent 无效，
        // 小截图时被工具条撑大的窗口区域会显示为黑色（而非透明）。
        AllowsTransparency = true;
        ShowInTaskbar = false;
        ShowActivated = false;   // 显示时不激活，不打断用户当前操作
        Topmost = true;          // 钉在屏幕最上层（可由"置顶"按钮切换）
        SizeToContent = SizeToContent.WidthAndHeight;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.Manual;

        // ---- 图片区：深色底板 + 截图 + 手写标注层（同原点对齐，缩放只改元素宽高） ----
        // 关键：图片必须贴窗口左上角（HorizontalAlignment=Left）。若居中/拉伸，小截图时
        // 底部工具条把窗口撑宽，图片会被居中推移，贴图就偏离选区（偏移 = (窗口宽-图片宽)/2）。
        var grid = new Grid();
        _image = new Image
        {
            Source = source,
            Width = source.PixelWidth,
            Height = source.PixelHeight,
            Stretch = Stretch.Fill,
            Margin = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Cursor = Cursors.SizeAll
        };
        _ink = new InkCanvas
        {
            Width = source.PixelWidth,
            Height = source.PixelHeight,
            Margin = new Thickness(2),
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _ink.DefaultDrawingAttributes.Color = Color.FromRgb(0xE8, 0x4A, 0x3A); // Snipaste 式红笔
        _ink.DefaultDrawingAttributes.Width = 3;
        _ink.DefaultDrawingAttributes.Height = 3;
        _ink.DefaultDrawingAttributes.FitToCurve = true;
        grid.Children.Add(_image);
        grid.Children.Add(_ink);

        // 右下角拖拽柄：鼠标拖动改变贴图大小（等比），触摸屏双指捏合也走同一套 _scale
        var gripHost = new Border
        {
            Width = 18,
            Height = 18,
            Background = new SolidColorBrush(Color.FromArgb(0x55, 0x2A, 0x34, 0x40)),
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 3, 3),
            ToolTip = "拖动改大小"
        };
        var grip = new Thumb
        {
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeNWSE,
            ToolTip = "拖动改大小"
        };
        grip.DragDelta += OnResizeDrag;
        gripHost.Child = grip;
        grid.Children.Add(gripHost);

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x10, 0x15, 0x1A)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x46, 0x50, 0x5E)), // 外框蓝灰，避免太黑
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left, // 不被工具条宽度拉伸，图片始终贴窗口左上
            VerticalAlignment = VerticalAlignment.Top,
            Child = grid
        };

        // ---- 底部工具条（Snipaste 风格：截图下方一排实用按钮） ----
        _toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1D, 0x24)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 1, 0, 0)
        };
        // 「置顶」：点击只负责把贴图重新压到最上层并保持置顶，不做“点一下取消置顶”的切换。
        // 一体机上老师点置顶本来就是要它留在最前面；若切成不置顶，窗口立刻掉到浏览器后面，
        // 后面的工具条按钮就再也点不到，看起来像“按钮失灵 / 截图窗口不见了”。
        var pinButton = MakeToolButton("\uE718", "置顶（保持最上层，点击带到最前）", initiallyChecked: true);
        pinButton.Click += (_, _) =>
        {
            pinButton.IsChecked = true;
            Topmost = true;
            KeepOnTop();
        };
        _drawButton = MakeToolButton("\uE70F", "写字");
        _drawButton.Checked += (_, _) => EnterDrawing();
        _drawButton.Unchecked += (_, _) => ExitDrawing();
        _toolbar.Children.Add(pinButton);
        _toolbar.Children.Add(MakeToolButton("\uE74E", "存盘", () => Save()));
        _toolbar.Children.Add(MakeToolButton("\uE8C8", "复制", () => Copy()));
        _toolbar.Children.Add(_drawButton);
        _toolbar.Children.Add(MakeToolButton("\uE711", "关闭", () => Close()));

        var dock = new DockPanel();
        DockPanel.SetDock(border, Dock.Top);
        DockPanel.SetDock(_toolbar, Dock.Bottom);
        dock.Children.Add(border);
        dock.Children.Add(_toolbar);
        Content = dock;

        _image.MouseLeftButtonDown += OnDragStart;
        _image.MouseMove += OnDragMove;
        _image.MouseLeftButtonUp += OnDragEnd;
        _image.MouseWheel += OnZoom;

        // 触摸屏：与板书图片同一套指针逻辑（先于子元素接管触摸，不依赖 WPF Manipulation 与触摸→鼠标提升）：
        // 单指拖动贴图；双指以两指中点为锚缩放并跟随中点平移；点在工具条上直接触发按钮（一体机必点得到）。
        PreviewTouchDown += OnPreviewTouchDown;
        PreviewTouchMove += OnPreviewTouchMove;
        PreviewTouchUp += OnPreviewTouchUp;
        LostTouchCapture += (_, e) =>
        {
            var id = e.TouchDevice.Id;
            if (id == _gripTouchId) _gripTouchId = -1;
            _touchPts.Remove(id);
            if (id == _pinchIdA || id == _pinchIdB) ResetPinch();
            if (_touchPts.Count < 2) ResetPinch();
        };

        // 窗口任意位置点击都激活贴图（可接收键盘 Esc 删除），包括工具条按钮
        PreviewMouseLeftButtonDown += (_, _) => OnActivateForKeyboard(this, null!);

        // Esc：删除贴图（需先点击贴图激活，NOACTIVATE 窗口默认不接收键盘）
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };

        Live.Add(this);
        Closed += (_, _) => Live.Remove(this);

        PositionNearCursor();
    }

    /// <summary>关闭全部贴图（主窗口全部关闭 / 应用退出时调用）。
    /// 否则贴图作为独立顶层窗口会按 WPF「最后一个窗口关闭才退出」的规则把整个进程留在后台，
    /// 占着单实例互斥体，老师再次打开 Nova 就会看到「已在运行但没有窗口」。</summary>
    public static void CloseAll()
    {
        foreach (var w in Live.ToArray())
        {
            try { w.Close(); } catch { /* 已关闭 */ }
        }
    }

    /// <summary>
    /// 返回光标所在点下的贴图窗口（物理像素坐标），没有则 null。
    /// 供低级键盘钩子"悬停贴图按 Esc 即删"使用：不点击、不抢焦点。
    /// WPF 内容全部渲染在窗口唯一 HWND 内（无子 HWND），WindowFromPoint 直接命中。
    /// </summary>
    public static PostitWindow? FindAtCursor()
    {
        GetCursorPos(out var pt);
        var hwnd = WindowFromPoint(pt);
        if (hwnd == IntPtr.Zero) return null;
        foreach (var w in Live)
        {
            if (new WindowInteropHelper(w).Handle == hwnd) return w;
        }
        return null;
    }

    /// <summary>
    /// 首次点击贴图：临时移除 WS_EX_NOACTIVATE 并激活窗口，让贴图获得键盘焦点
    /// （此后按 Esc 删除贴图）。不点击时贴图仍浮在网页上不抢焦点。
    /// </summary>
    private void OnActivateForKeyboard(object? sender, MouseButtonEventArgs e)
    {
        if (IsKeyboardFocusWithin) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, style & ~WS_EX_NOACTIVATE);
        Activate();
    }

    /// <summary>贴到鼠标附近（截图完成后光标就在截图区域旁），并保证不超出工作区。
    /// GetCursorPos 给的是物理像素，Left/Top 是 WPF DIP，150% 缩放下要先换算。</summary>
    private void PositionNearCursor()
    {
        GetCursorPos(out var pt);
        const int offset = 14;
        var scale = SystemDpiScale();
        var w = Math.Max(_image.Width + 4, ToolbarWidth);   // 窗口实际宽可能被工具条撑大
        var h = _image.Height;
        var wa = SystemParameters.WorkArea;
        double x = pt.X / scale + offset;
        double y = pt.Y / scale + offset;
        if (x + w > wa.Right) x = wa.Right - w - offset;
        if (y + h > wa.Bottom) y = wa.Bottom - h - offset;
        Left = Math.Max(wa.Left, x);
        Top = Math.Max(wa.Top, y);
    }

    /// <summary>系统 DPI 缩放（物理像素 ÷ DIP）：虚拟屏幕物理宽 ÷ WPF 虚拟屏幕宽。</summary>
    private static double SystemDpiScale()
    {
        try
        {
            var physical = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            var dip = SystemParameters.VirtualScreenWidth;
            return physical > 0 && dip > 0 ? physical / dip : 1.0;
        }
        catch { return 1.0; }
    }

    /// <summary>
    /// 把贴图钉到指定屏幕坐标（选区截图：选区左上角），让贴图和截图位置完全重合，
    /// 模仿 Snipaste "在哪里截图就在哪里显示"。窗口未布局前 ActualWidth 无效，
    /// 用图片尺寸估算，仅用于把贴图夹取在工作区内。
    /// </summary>
    public void PositionAt(double screenX, double screenY)
    {
        const int toolbarH = 32;                       // 底部工具条高度
        const int frame = 3;                           // 窗口左边框(1) + 图片 Margin(2)，让图片左上角对齐选区
        var wa = SystemParameters.WorkArea;
        var w = Math.Max((_dipW ?? _image.Width) + 4, ToolbarWidth); // 图片 + 边框，工具条可能更宽
        var h = (_dipH ?? _image.Height) + 4 + toolbarH;             // 图片 + 边框 + 工具条
        var x = Math.Max(wa.Left, Math.Min(screenX - frame, wa.Right - w - 8));
        var y = Math.Max(wa.Top, Math.Min(screenY - frame, wa.Bottom - h - 8));
        Left = x;
        Top = y;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // NOACTIVATE：点击贴图不抢焦点；TOOLWINDOW：不出现在任务栏 / Alt+Tab
        var hwnd = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

        // 拿到真实 DPI 缩放后修正显示尺寸：原始像素 ÷ dpiScale = WPF DIP。
        // 否则 4k 屏 150% 缩放下贴图会比选区大 50%。
        _dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        UpdateImageSize();
    }

    /// <summary>
    /// 按当前缩放系数刷新图片/标注层显示尺寸（WPF DIP）。
    /// 选区截图：直接使用目标 DIP 尺寸（框选 CSS × 网页缩放），贴图与网页 1:1，
    /// 不依赖 DPR / GetDpi 是否一致（否则小截图会被放大）。
    /// 整页截图（无目标尺寸）：原始像素 ÷ dpiScale 换算。
    /// </summary>
    private void UpdateImageSize()
    {
        GetBaseSize(out var bw, out var bh);
        var w = bw * _scale;
        var h = bh * _scale;
        _image.Width = w;
        _image.Height = h;
        _ink.Width = w;   // 标注层跟随，坐标仍在同一空间
        _ink.Height = h;
    }

    /// <summary>scale = 1 时的显示尺寸（WPF DIP），由选区目标尺寸或原始像素 ÷ DPI 换算得到。</summary>
    private void GetBaseSize(out double w, out double h)
    {
        if (_dipW is { } dw && _dipH is { } dh)
        {
            w = dw;
            h = dh;
        }
        else
        {
            w = _source.PixelWidth / _dpiScale;
            h = _source.PixelHeight / _dpiScale;
        }
    }

    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        // 记「屏幕 DIP」坐标而不是窗口内坐标：拖拽时窗口自己在动，窗口内坐标跟着变，
        // 差值会反复叠加（一体机触屏上尤其明显，贴图会左右乱跳）。
        // 用 Left/Top + 窗口内坐标得到屏幕 DIP，而不是 PointToScreen（它给物理像素，
        // 150% 缩放下差值会大 1.5 倍，贴图比鼠标跑得快）。
        _dragScreen = ScreenDip(e.GetPosition(this));
        _image.CaptureMouse();
        e.Handled = true;
    }

    private void OnDragMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var now = ScreenDip(e.GetPosition(this));
        var dx = now.X - _dragScreen.X;
        var dy = now.Y - _dragScreen.Y;
        if (dx == 0 && dy == 0) return;
        _dragScreen = now;
        Left += dx;
        Top += dy;
        ClampToWorkArea();
    }

    private void OnDragEnd(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        _image.ReleaseMouseCapture();
    }

    /// <summary>窗口内 DIP 坐标 → 屏幕 DIP 坐标（Left/Top 本身就是 DIP）。</summary>
    private Point ScreenDip(Point local) => new(Left + local.X, Top + local.Y);

    private void OnZoom(object sender, MouseWheelEventArgs e)
    {
        if (_drawButton.IsChecked == true) return; // 写字标注中不缩放
        _scale = Math.Clamp(_scale * (e.Delta > 0 ? 1.1 : 1 / 1.1), 0.2, 3.0);
        UpdateImageSize();
        ClampToWorkArea();
    }

    /// <summary>右下角拖拽柄：按宽度变化等比缩放（鼠标 / 触摸都生效）。</summary>
    private void OnResizeDrag(object sender, DragDeltaEventArgs e)
    {
        if (_image.Width <= 1) return;
        var target = Math.Max(48, _image.Width + e.HorizontalChange);
        _scale = Math.Clamp(target / _image.Width * _scale, 0.2, 3.0);
        UpdateImageSize();
        ClampToWorkArea();
    }

    /// <summary>把贴图窗口收进工作区：缩放 / 拖动 / 双指后都不允许整个窗口跑到屏幕外“消失”。
    /// 图片比屏幕还大时只保证边缘留一段可见，不再把窗口硬拽到左上角（避免缩放时突然“自动居中”跳动）。</summary>
    private void ClampToWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        if (wa.Width <= 0 || wa.Height <= 0) return;
        var w = Math.Max(_image.Width + 6, ToolbarWidth);
        var h = _image.Height + 6 + 32;   // 图片 + 边框 + 工具条
        const double keep = 72;
        double minX, maxX, minY, maxY;
        if (w <= wa.Width) { minX = wa.Left; maxX = wa.Right - w; }
        else { minX = wa.Left - w + keep; maxX = wa.Right - keep; }
        if (h <= wa.Height) { minY = wa.Top; maxY = wa.Bottom - h; }
        else { minY = wa.Top - h + keep; maxY = wa.Bottom - keep; }
        if (minX <= maxX) Left = Math.Clamp(Left, minX, maxX);
        if (minY <= maxY) Top = Math.Clamp(Top, minY, maxY);
    }

    /// <summary>一体机触摸：点在工具条上直接触发按钮，不再依赖触摸→鼠标提升（点置顶后其他按钮也能点）。</summary>
    private void OnPreviewTouchDown(object? sender, TouchEventArgs e)
    {
        var p = e.GetTouchPoint(this).Position;
        if (HitToolbar(p))
        {
            e.Handled = true;
            var hit = InputHitTest(p) as DependencyObject;
            var btn = Ancestor<ToggleButton>(hit);
            if (btn is null) return;
            // 先切换选中态（置顶 / 写字靠 Checked / Unchecked），再补一次 Click（存盘 / 复制 / 关闭走 Click）
            btn.IsChecked = !(btn.IsChecked ?? false);
            btn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btn));
            return;
        }
        if (_drawButton.IsChecked == true) return;   // 写字模式：触摸交给 InkCanvas 画
        // 右下角缩放柄：直接走触摸事件自己算缩放，不等 WPF Thumb 的触摸→鼠标提升（否则拖了要等半天）
        if (Ancestor<Thumb>(InputHitTest(p) as DependencyObject) is not null)
        {
            _dragging = false;
            _gripTouchId = e.TouchDevice.Id;
            _gripStartScreen = ScreenDip(p);
            _gripStartScale = _scale;
            GetBaseSize(out var bw, out var bh);
            _gripStartW = bw * _scale;
            _gripStartH = bh * _scale;
            try { CaptureTouch(e.TouchDevice); } catch { }
            ResetPinch();
            e.Handled = true;
            return;
        }

        _dragging = false;   // 触摸接管时结束可能残留的鼠标拖拽
        var screen = ScreenDip(p);
        _touchPts[e.TouchDevice.Id] = screen;
        try { CaptureTouch(e.TouchDevice); } catch { }
        e.Handled = true;
        if (_touchPts.Count == 1)
        {
            _touchLast = screen;
            _touchStart = screen;
            _touchMoved = false;
            _touchFirstDownAt = Environment.TickCount64;
            ResetPinch();
        }
        else if (_touchPts.Count >= 2 && !_pinching)
        {
            // 只有两根手指“几乎同时按下”、且第一根还没开始拖动时才进入缩放；
            // 单指拖动过程中掌缘 / 误触多出来的触点直接忽略（否则单指拖动会变成缩放）
            if (_touchPts.Count == 2 && !_touchMoved && Environment.TickCount64 - _touchFirstDownAt <= 300)
            {
                // 固定双指期间使用的两根手指：第三根手指（掌缘误触）按下不重置基准，避免窗口乱跳
                var ids = new List<int>(_touchPts.Keys);
                _pinchIdA = ids[0];
                _pinchIdB = ids[1];
                BeginPinch();
            }
            else
            {
                _touchPts.Remove(e.TouchDevice.Id);
                try { ReleaseTouchCapture(e.TouchDevice); } catch { }
            }
        }
    }

    private void OnPreviewTouchMove(object? sender, TouchEventArgs e)
    {
        // 右下角缩放柄的触摸拖动（直接处理，响应跟手）
        if (e.TouchDevice.Id == _gripTouchId)
        {
            var gs = ScreenDip(e.GetTouchPoint(this).Position);
            var dx = gs.X - _gripStartScreen.X;
            var dy = gs.Y - _gripStartScreen.Y;
            var k = 1 + (dx / Math.Max(1, _gripStartW) + dy / Math.Max(1, _gripStartH)) / 2;
            var gz = Math.Clamp(_gripStartScale * k, 0.2, 3.0);
            if (Math.Abs(gz - _scale) > 0.0005)
            {
                _scale = gz;
                UpdateImageSize();
                ClampToWorkArea();
            }
            e.Handled = true;
            return;
        }
        if (!_touchPts.ContainsKey(e.TouchDevice.Id)) return;
        if (_drawButton.IsChecked == true){ _touchPts.Remove(e.TouchDevice.Id); return; }
        var screen = ScreenDip(e.GetTouchPoint(this).Position);
        _touchPts[e.TouchDevice.Id] = screen;
        e.Handled = true;

        if (_pinching)
        {
            var pts = TwoTouches();
            if (pts.Length < 2)
            {
                ResetPinch();
            }
            else
            {
                var mx = (pts[0].X + pts[1].X) / 2;
                var my = (pts[0].Y + pts[1].Y) / 2;
                var d = Math.Max(1, Math.Sqrt((pts[0].X - pts[1].X) * (pts[0].X - pts[1].X) +
                                              (pts[0].Y - pts[1].Y) * (pts[0].Y - pts[1].Y)));
                // 1) 起始死区：两指距离变化不足 14 DIP 时先不缩放，过滤落指抖动
                if (!_pinchEngaged)
                {
                    if (Math.Abs(d - _pinchStartD) < 14) return;
                    _pinchEngaged = true;
                    _pinchSmoothD = d;
                    _pinchMx = mx;
                    _pinchMy = my;
                    _pinchD0 = d;
                    _pinchBaseScale = _scale;
                    ReAnchorPinch(mx, my);
                    return;
                }
                // 2) 低通平滑手指距离与中点，避免触摸跳点让画面乱颤
                _pinchSmoothD += (d - _pinchSmoothD) * 0.22;
                _pinchMx += (mx - _pinchMx) * 0.22;
                _pinchMy += (my - _pinchMy) * 0.22;
                // 3) 缩放曲线：参考底数 260 DIP + 0.8 次幂，手指动一点只轻微缩放；
                //    单帧最多 ±3.5%，一体机触点跳数时也不会一下放/缩过头
                const double floor = 260;
                var ratio = (_pinchSmoothD + floor) / (_pinchD0 + floor);
                var z = Math.Clamp(_pinchBaseScale * Math.Pow(ratio, 0.8), 0.2, 3.0);
                z = Math.Clamp(z, _scale * 0.965, _scale * 1.035);
                if (Math.Abs(z - _scale) > 0.0005)
                {
                    _scale = z;
                    UpdateImageSize();
                }
                // 两指中点下的那块图始终留在手指下面：缩放 + 平移同时生效
                GetBaseSize(out var bw, out var bh);
                Left = _pinchMx - _pinchOx - _pinchFx * (bw * _scale);
                Top = _pinchMy - _pinchOy - _pinchFy * (bh * _scale);
                ClampToWorkArea();
                return;
            }
        }
        if (_touchPts.Count == 1)
        {
            // 单指拖动死区：按压时手指轻微抖动不拖走贴图
            if (!_touchMoved)
            {
                var tx = screen.X - _touchStart.X;
                var ty = screen.Y - _touchStart.Y;
                if (Math.Abs(tx) + Math.Abs(ty) < 6) return;
                _touchMoved = true;
                _touchLast = screen;
                return;
            }
            var dx = screen.X - _touchLast.X;
            var dy = screen.Y - _touchLast.Y;
            _touchLast = screen;
            if (dx != 0 || dy != 0)
            {
                Left += dx;
                Top += dy;
                ClampToWorkArea();
            }
        }
    }

    private void OnPreviewTouchUp(object? sender, TouchEventArgs e)
    {
        if (e.TouchDevice.Id == _gripTouchId)
        {
            _gripTouchId = -1;
            try { ReleaseTouchCapture(e.TouchDevice); } catch { }
            e.Handled = true;
            return;
        }
        if (!_touchPts.ContainsKey(e.TouchDevice.Id)) return;
        var id = e.TouchDevice.Id;
        _touchPts.Remove(id);
        try { ReleaseTouchCapture(e.TouchDevice); } catch { }
        e.Handled = true;
        if (id == _pinchIdA || id == _pinchIdB) ResetPinch();
        if (_touchPts.Count < 2) ResetPinch();
        if (_touchPts.Count == 1)
        {
            // 双指抬起一根后：剩下一根接着拖动，从当前位置起算，不跳一下
            foreach (var kv in _touchPts) { _touchLast = kv.Value; _touchStart = kv.Value; _touchMoved = true; break; }
        }
    }

    private void ResetPinch()
    {
        _pinching = false;
        _pinchIdA = -1;
        _pinchIdB = -1;
        _pinchEngaged = false;
    }

    /// <summary>以当前中点和图片位置重置双指锚点（进入有效缩放时调用，避免跨越死区时画面跳一下）。</summary>
    private void ReAnchorPinch(double mx, double my)
    {
        var ori = _image.TranslatePoint(new Point(0, 0), this);
        _pinchOx = ori.X;
        _pinchOy = ori.Y;
        _pinchFx = (mx - (Left + _pinchOx)) / Math.Max(1, _image.Width);
        _pinchFy = (my - (Top + _pinchOy)) / Math.Max(1, _image.Height);
    }

    private Point[] TwoTouches()
    {
        if (_pinchIdA >= 0 && _pinchIdB >= 0 &&
            _touchPts.TryGetValue(_pinchIdA, out var a) &&
            _touchPts.TryGetValue(_pinchIdB, out var b))
            return new[] { a, b };
        var list = new List<Point>();
        foreach (var kv in _touchPts)
        {
            list.Add(kv.Value);
            if (list.Count == 2) break;
        }
        return list.ToArray();
    }

    private void BeginPinch()
    {
        var pts = TwoTouches();
        if (pts.Length < 2) return;
        var mx = (pts[0].X + pts[1].X) / 2;
        var my = (pts[0].Y + pts[1].Y) / 2;
        _pinchStartD = _pinchD0 = Math.Max(1, Math.Sqrt((pts[0].X - pts[1].X) * (pts[0].X - pts[1].X) +
                                                       (pts[0].Y - pts[1].Y) * (pts[0].Y - pts[1].Y)));
        _pinchSmoothD = _pinchStartD;
        _pinchMx = mx;
        _pinchMy = my;
        _pinchEngaged = false;
        ReAnchorPinch(mx, my);
        _pinchBaseScale = _scale;
        _pinching = true;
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

    /// <summary>触点是否落在底部工具条上（点按钮时不能当成拖动贴图）。</summary>
    private bool HitToolbar(Point p)
    {
        if (_toolbar.ActualWidth <= 0 || _toolbar.ActualHeight <= 0) return false;
        var origin = _toolbar.TranslatePoint(new Point(0, 0), this);
        return new Rect(origin, new Size(_toolbar.ActualWidth, _toolbar.ActualHeight)).Contains(p);
    }

    /// <summary>
    /// 重新压到最上层（HWND_TOPMOST + 不激活）。全屏课堂播放器本身也是 Topmost，
    /// 老师点了播放页之后会把贴图压到下面，播放器定时调用它把贴图再抬回来。
    /// </summary>
    public void KeepOnTop()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
    }

    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010, SwpShowWindow = 0x0040;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    private void EnterDrawing()
    {
        _ink.Visibility = Visibility.Visible;
        _ink.IsHitTestVisible = true;
        _ink.EditingMode = InkCanvasEditingMode.Ink;
        _image.Cursor = Cursors.Pen;
    }

    /// <summary>截图工具"写字"：贴图后直接进入手写标注模式。</summary>
    public void EnterDrawMode() => EnterDrawing();

    private void ExitDrawing()
    {
        // 停止继续画，但已画笔画保留显示（贴图上的标注是永久的，Snipaste 同款）。
        // 同时把手势交还图片（IsHitTestVisible=false），贴图仍可拖拽移动。
        _ink.EditingMode = InkCanvasEditingMode.None;
        _ink.IsHitTestVisible = false;
        _image.Cursor = Cursors.SizeAll;
    }

    /// <summary>
    /// 当前成品图：无标注直接返回原图；有标注则把笔画（WPF DIP 坐标）按
    /// "显示 DIP → 原始像素"的比例换算回原始像素空间后合成。存盘 / 复制都走这里，
    /// 保证带标注的截图保存/复制后坐标不错位。比例直接用 原始像素宽 ÷ 当前显示宽，
    /// 无论显示尺寸来自框选 CSS 还是 DPI 换算都精确。
    /// </summary>
    private BitmapSource GetCombined()
    {
        if (_ink.Strokes.Count == 0) return _source;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(_source, new Rect(0, 0, _source.PixelWidth, _source.PixelHeight));
            var s = _source.PixelWidth / _image.Width; // DIP → 原始像素
            if (s != 1.0)
                dc.PushTransform(new ScaleTransform(s, s));
            _ink.Strokes.Draw(dc);
            if (s != 1.0)
                dc.Pop();
        }
        var rtb = new RenderTargetBitmap(_source.PixelWidth, _source.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        return rtb;
    }

    private void Save()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存截图",
            Filter = "PNG 图片 (*.png)|*.png",
            FileName = $"Nova截图-{DateTime.Now:yyyyMMdd-HHmmss}.png"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(GetCombined()));
            using var fs = System.IO.File.Create(dlg.FileName);
            encoder.Save(fs);
        }
        catch
        {
            // 写盘失败（文件被占用等）静默处理
        }
    }

    private void Copy()
    {
        try { Clipboard.SetImage(GetCombined()); }
        catch { /* 剪贴板被占用等 */ }
    }

    /// <summary>工具条按钮：深色圆角，悬停高亮；置顶/写字这类开关按钮选中时蓝色高亮。
    /// internal：供 CaptureOverlayWindow（Snipaste 式截图工具条）复用同款样式。</summary>
    internal static ToggleButton MakeToolButton(string glyph, string toolTip,
        Action? onClick = null, bool initiallyChecked = false)
    {
        var btn = new ToggleButton
        {
            Content = glyph,
            ToolTip = toolTip,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 12,
            Width = 30,
            Height = 26,
            Margin = new Thickness(1),          // 紧凑排列
            Background = new SolidColorBrush(Color.FromRgb(0x1D, 0x24, 0x2C)), // 不透明深色底
            Foreground = new SolidColorBrush(Color.FromRgb(0xC7, 0xD0, 0xDA)),
            Cursor = Cursors.Hand,
            IsChecked = initiallyChecked,
            Template = ToolButtonTemplate()
        };
        if (onClick != null)
            btn.Click += (_, _) => { btn.IsChecked = false; onClick(); }; // 普通动作按钮点击后恢复未选中
        return btn;
    }

    internal static ControlTemplate ToolButtonTemplate()
    {
        var template = new ControlTemplate(typeof(ToggleButton));
        var bg = new FrameworkElementFactory(typeof(Border), "Bg");
        bg.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        // 默认不透明深色底；悬停 / 选中 / 按下触发器再覆盖
        bg.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x1D, 0x24, 0x2C)));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        bg.AppendChild(presenter);
        template.VisualTree = bg;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty,
            new SolidColorBrush(Color.FromRgb(0x2A, 0x34, 0x40)), "Bg"));
        var checkedT = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        checkedT.Setters.Add(new Setter(Border.BackgroundProperty,
            new SolidColorBrush(Color.FromRgb(0x2E, 0x5E, 0x8F)), "Bg"));
        var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty,
            new SolidColorBrush(Color.FromRgb(0x3A, 0x46, 0x55)), "Bg"));
        template.Triggers.Add(hover);
        template.Triggers.Add(checkedT);
        template.Triggers.Add(pressed);
        return template;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    private const int SM_CXVIRTUALSCREEN = 78;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern long GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern long SetWindowLong(IntPtr hWnd, int nIndex, long dwNewLong);
}
