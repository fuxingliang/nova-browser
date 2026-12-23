using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Nova.Browser.Desktop;

/// <summary>
/// P1 引导模式（Guide-only）入口：只截屏、识别并高亮提示目标，不发送任何鼠标/键盘输入。
/// 菜单「教学 ▾ → 桌面引导（实验）」打开一个小浮条；用户输入一句指令，浮层在目标窗口上画出框、编号与箭头。
/// </summary>
public static class DesktopGuide
{
    private static DesktopGuidePanel? _panel;

    public static void ShowGuide()
    {
        if (_panel is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }
        var overlay = new DesktopGuideOverlay();
        overlay.Show();
        try
        {
            var panel = new DesktopGuidePanel(overlay);
            _panel = panel;
            panel.Closed += (_, _) =>
            {
                if (ReferenceEquals(_panel, panel)) _panel = null;
                try { overlay.Close(); } catch { /* 已关闭 */ }
            };
            panel.Show();
            panel.Activate();
        }
        catch
        {
            try { overlay.Close(); } catch { /* 已关闭 */ }
            throw;
        }
    }
}

/// <summary>全屏点击穿透浮层：只画目标框、编号标签与箭头，不响应鼠标也不抢占焦点。</summary>
public sealed class DesktopGuideOverlay : Window
{
    private readonly Canvas _canvas = new();

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x00000020;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const long WS_EX_LAYERED = 0x00080000;
    private const long WS_EX_NOACTIVATE = 0x08000000;

    public DesktopGuideOverlay()
    {
        Title = "Nova 桌面引导浮层";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        Content = _canvas;
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            ex |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));
        };
    }

    public IntPtr Handle
    {
        get
        {
            try { return new WindowInteropHelper(this).Handle; }
            catch { return IntPtr.Zero; }
        }
    }

    public void Clear() => _canvas.Children.Clear();

    /// <summary>按屏幕物理像素矩形高亮目标：绿框 + 中心圆环 + 标签（含编号）+ 指向中心的箭头。</summary>
    public void Highlight(DesktopRect screenRect, string label, int? number)
    {
        try
        {
            _canvas.Children.Clear();
            var dpi = VisualTreeHelper.GetDpi(this);
            var (vx, vy) = DesktopCapture.VirtualScreenOrigin();
            double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
            double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
            double x = (screenRect.X - vx) / sx;
            double y = (screenRect.Y - vy) / sy;
            double w = Math.Max(10, screenRect.W / sx);
            double h = Math.Max(10, screenRect.H / sy);
            double overlayW = Width > 0 ? Width : SystemParameters.VirtualScreenWidth;
            double overlayH = Height > 0 ? Height : SystemParameters.VirtualScreenHeight;

            var green = new SolidColorBrush(Color.FromRgb(0, 230, 160));
            var yellow = new SolidColorBrush(Color.FromRgb(255, 235, 60));

            var rect = new Rectangle
            {
                Width = w, Height = h, RadiusX = 4, RadiusY = 4,
                Stroke = green, StrokeThickness = 3,
                Fill = new SolidColorBrush(Color.FromArgb(46, 0, 230, 160)),
            };
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            _canvas.Children.Add(rect);

            // 中心圆环
            var ring = new Ellipse
            {
                Width = 22, Height = 22,
                Stroke = yellow, StrokeThickness = 3,
                Fill = new SolidColorBrush(Color.FromArgb(70, 255, 235, 60)),
            };
            Canvas.SetLeft(ring, x + w / 2 - 11);
            Canvas.SetTop(ring, y + h / 2 - 11);
            _canvas.Children.Add(ring);

            // 标签：优先放在目标上方，上方放不下就放下方
            var text = (number is int n ? $"#{n} " : "") + label;
            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(238, 18, 26, 38)),
                BorderBrush = yellow,
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 5, 10, 5),
                Child = new TextBlock
                {
                    Text = text, Foreground = Brushes.White, FontSize = 15, FontWeight = FontWeights.SemiBold,
                },
            };
            double estimatedW = Math.Min(360, 36 + text.Length * 16.0);
            double bx = Math.Clamp(x + w / 2 - estimatedW / 2, 6, Math.Max(6, overlayW - estimatedW - 6));
            double by = y - 44 >= 6 ? y - 44 : Math.Min(overlayH - 40, y + h + 10);
            Canvas.SetLeft(badge, bx);
            Canvas.SetTop(badge, by);
            _canvas.Children.Add(badge);

            // 箭头：从目标右下方空白处指向中心（不覆盖标签）
            double ax = x + w + 46, ay = y + h + 28;
            double cx = x + w / 2, cy = y + h / 2;
            if (ax > overlayW - 12) ax = Math.Max(12, x - 46);
            if (ay > overlayH - 12) ay = Math.Max(12, y - 28);
            AddArrow(new Point(ax, ay), new Point(cx, cy));
        }
        catch { /* 浮层绘制失败不影响流程 */ }
    }

    private void AddArrow(Point from, Point to)
    {
        var brush = new SolidColorBrush(Color.FromRgb(255, 235, 60));
        var line = new Line
        {
            X1 = from.X, Y1 = from.Y, X2 = to.X, Y2 = to.Y,
            Stroke = brush, StrokeThickness = 3, StrokeEndLineCap = PenLineCap.Round,
        };
        _canvas.Children.Add(line);
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 4) return;
        var ux = dx / len;
        var uy = dy / len;
        var px = -uy;
        var py = ux;
        var p1 = new Point(to.X - ux * 2, to.Y - uy * 2);
        var p2 = new Point(to.X - ux * 16 + px * 7, to.Y - uy * 16 + py * 7);
        var p3 = new Point(to.X - ux * 16 - px * 7, to.Y - uy * 16 - py * 7);
        var poly = new Polygon
        {
            Points = new PointCollection { p1, p2, p3 },
            Fill = brush,
        };
        _canvas.Children.Add(poly);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}

/// <summary>引导浮条：输入一句指令，识别当前目标窗口并让浮层标出位置；不发送任何键鼠输入。</summary>
public sealed class DesktopGuidePanel : Window
{
    private readonly DesktopGuideOverlay _overlay;
    private readonly TextBox _input;
    private readonly TextBlock _status;
    private readonly Button _runBtn;
    private readonly DispatcherTimer _timer;
    private IntPtr _lastTarget;
    private string _lastTitle = "";
    private bool _busy;

    public DesktopGuidePanel(DesktopGuideOverlay overlay)
    {
        _overlay = overlay;

        Title = "Nova 桌面引导（实验）";
        Width = 540;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Math.Max(20, SystemParameters.WorkArea.Right - 564);
        Top = Math.Max(20, SystemParameters.WorkArea.Bottom - 176);

        var root = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(24, 33, 47)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(66, 88, 120)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14),
            Margin = new Thickness(6),
        };
        var stack = new StackPanel();

        // 标题行（可拖动）
        var titleRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 2) };
        var closeBtn = MakeButton("×", Color.FromRgb(52, 66, 90), Brushes.White, 30);
        DockPanel.SetDock(closeBtn, Dock.Right);
        closeBtn.Click += (_, _) => Close();
        var title = new TextBlock
        {
            Text = "Nova 桌面引导（实验）· 只提示，不点击",
            Foreground = Brushes.White,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        titleRow.Children.Add(closeBtn);
        titleRow.Children.Add(title);
        titleRow.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { /* 拖动失败忽略 */ }
            }
        };
        stack.Children.Add(titleRow);

        _input = new TextBox
        {
            Height = 36,
            Margin = new Thickness(0, 10, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(36, 48, 68)),
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(78, 98, 128)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6),
            FontSize = 14,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        _input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _ = RunAsync();
            }
        };
        stack.Children.Add(_input);

        var bottom = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 10, 0, 0) };
        _runBtn = MakeButton("显示引导", Color.FromRgb(37, 99, 235), Brushes.White, 86);
        _runBtn.Click += (_, _) => _ = RunAsync();
        var clearBtn = MakeButton("清除", Color.FromRgb(52, 66, 90), Brushes.White, 58);
        clearBtn.Margin = new Thickness(0, 0, 8, 0);
        clearBtn.Click += (_, _) =>
        {
            _overlay.Clear();
            _status.Text = "已清除标示";
        };
        DockPanel.SetDock(_runBtn, Dock.Right);
        DockPanel.SetDock(clearBtn, Dock.Right);
        _status = new TextBlock
        {
            Text = "切到目标窗口停一下，再回到这里输入指令（如：点击「开始计算」）",
            Foreground = new SolidColorBrush(Color.FromRgb(176, 192, 214)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 8, 0),
        };
        bottom.Children.Add(_runBtn);
        bottom.Children.Add(clearBtn);
        bottom.Children.Add(_status);
        stack.Children.Add(bottom);

        root.Child = stack;
        Content = root;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                _overlay.Clear();
                _status.Text = "已清除标示";
            }
        };

        // 记住打开浮条前的窗口（若当时是 Nova 主窗口也可以引导 Nova）
        var fg = DesktopCapture.GetForegroundWindow();
        if (DesktopCapture.IsUsableWindow(fg, 200, 120))
        {
            _lastTarget = fg;
            _lastTitle = DesktopCapture.TitleOf(fg);
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _timer.Tick += (_, _) => TrackForeground();
        _timer.Start();

        Closed += (_, _) =>
        {
            _timer.Stop();
            try { _overlay.Clear(); } catch { }
        };
    }

    private void TrackForeground()
    {
        try
        {
            var hwnd = DesktopCapture.GetForegroundWindow();
            if (!DesktopCapture.IsUsableWindow(hwnd, 200, 120)) return;
            var self = new WindowInteropHelper(this).Handle;
            var ov = _overlay.Handle;
            if (hwnd == self || (ov != IntPtr.Zero && hwnd == ov)) return;
            if (hwnd == _lastTarget) return;
            _lastTarget = hwnd;
            _lastTitle = DesktopCapture.TitleOf(hwnd);
            if (!_busy) _status.Text = "目标窗口：" + Short(_lastTitle, 24);
        }
        catch { /* 轮询失败忽略 */ }
    }

    private async Task RunAsync()
    {
        if (_busy) return;
        var instruction = (_input.Text ?? "").Trim();
        if (instruction.Length == 0)
        {
            _status.Text = "请输入指令，例如：点击「开始计算」";
            _input.Focus();
            return;
        }
        _busy = true;
        _runBtn.IsEnabled = false;
        _overlay.Clear();
        try
        {
            var self = new WindowInteropHelper(this).Handle;
            var exclude = new HashSet<IntPtr> { self };
            var ov = _overlay.Handle;
            if (ov != IntPtr.Zero) exclude.Add(ov);
            var target = _lastTarget;
            if (!DesktopCapture.IsUsableWindow(target, 80, 60) || exclude.Contains(target))
                target = DesktopCapture.FindFallbackWindow(exclude);
            if (target == IntPtr.Zero)
            {
                _status.Text = "没有找到可引导的窗口";
                return;
            }

            _status.Text = "正在读取窗口画面…";
            Opacity = 0;
            DesktopScreenFrame? frame;
            try
            {
                await Task.Delay(220);
                frame = DesktopCapture.CaptureWindow(target, 1600);
            }
            finally
            {
                Opacity = 1;
            }
            if (frame is null)
            {
                _status.Text = "无法截取目标窗口（可能被遮挡或受保护）";
                return;
            }

            var cands = DesktopUiTree.Collect(target, frame);
            _status.Text = $"正在分析（UIA 候选 {cands.Count} 个）…";
            var outcome = await DesktopPlanner.PlanAsync(frame, cands, instruction);
            if (!outcome.Ok)
            {
                _status.Text = "没找到目标：" + Short(outcome.Error, 34);
                return;
            }

            if (outcome.Mode == "numbered" && outcome.CandidateId is int cid &&
                cands.FirstOrDefault(c => c.Id == cid) is { } chosen)
            {
                _overlay.Highlight(chosen.ScreenRect, "点击「" + chosen.Name + "」", chosen.Id);
                _status.Text = $"已标示「{chosen.Name}」（编号 {chosen.Id} · {outcome.ElapsedMs} ms）";
                WriteAudit(frame, instruction, "numbered", chosen.Id, chosen.Name, chosen.ScreenRect, outcome);
            }
            else
            {
                double nx = outcome.NormX ?? 500, ny = outcome.NormY ?? 500;
                double px = frame.ScreenX + nx / 1000.0 * frame.PhysicalWidth;
                double py = frame.ScreenY + ny / 1000.0 * frame.PhysicalHeight;
                var sr = new DesktopRect(px - 40, py - 30, 80, 60);
                _overlay.Highlight(sr, "目标大概在这里", null);
                _status.Text = $"已按坐标标示（{outcome.ElapsedMs} ms）";
                WriteAudit(frame, instruction, "raw", null, "", sr, outcome);
            }
        }
        catch (Exception ex)
        {
            _status.Text = "引导失败：" + Short(ex.GetBaseException().Message, 34);
        }
        finally
        {
            _busy = false;
            _runBtn.IsEnabled = true;
        }
    }

    private static void WriteAudit(DesktopScreenFrame frame, string instruction, string mode, int? id, string name,
        DesktopRect rect, DesktopPlanner.PlanOutcome outcome)
    {
        try
        {
            var dir = System.IO.Path.Combine(Nova.Browser.App.DataRoot, "agent", "desktop");
            Directory.CreateDirectory(dir);
            var file = System.IO.Path.Combine(dir, "guide-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json");
            var obj = new
            {
                time = DateTime.Now.ToString("O"),
                instruction,
                windowTitle = frame.WindowTitle,
                mode,
                candidateId = id,
                candidateName = name,
                rect = new[] { Math.Round(rect.X), Math.Round(rect.Y), Math.Round(rect.W), Math.Round(rect.H) },
                elapsedMs = outcome.ElapsedMs,
                injectedInputs = 0,
                rawReply = Short(outcome.RawReply, 400),
            };
            File.WriteAllText(file, JsonSerializer.Serialize(obj, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), new System.Text.UTF8Encoding(false));
        }
        catch { /* 审计日志失败不影响引导 */ }
    }

    private static Button MakeButton(string text, Color bg, Brush fg, double minWidth)
    {
        return new Button
        {
            Content = text,
            MinWidth = minWidth,
            Height = 32,
            Background = new SolidColorBrush(bg),
            Foreground = fg,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 13,
            Cursor = Cursors.Hand,
        };
    }

    private static string Short(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var one = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return one.Length <= max ? one : one[..max] + "…";
    }
}
