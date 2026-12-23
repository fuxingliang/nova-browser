using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Web.WebView2.Core;

namespace Nova.Browser;

/// <summary>
/// 远程协助的「虚拟鼠标 / 应用内输入」：
/// 不再用 SendInput 抢占被协助方本机的真实鼠标（光标不再被远程操作抢走），
/// 而是在对方屏幕上画一个虚拟光标，并把鼠标 / 键盘指令直接注入 Nova 自己的窗口：
/// - WPF 控件：视觉树命中 + 自动化模式（按钮点击 / 开关 / 下拉 / 列表项 / 文本框输入 / 滚动）；
/// - 内嵌 WebView2 页面：通过 JS 派发鼠标 / 键盘事件（点击、拖动、滚轮、输入）。
/// 只对 Nova 自己的窗口生效（点到其他程序不注入），被协助方的鼠标可自由使用。
/// </summary>
public static class RemoteAssistInput
{
    // ── Win32 ───────────────────────────────────────────────────────
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int n);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int idx);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int idx, IntPtr val);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hWnd, ref POINT pt);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int L, T, R, B; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_LAYERED = 0x00080000;

    // ── 状态 ────────────────────────────────────────────────────────
    private static VirtualCursorWindow? _cursor;
    private static bool _cursorShown;
    private static int _vx, _vy;                       // 虚拟光标位置（主屏物理像素）
    private static IntPtr _excludeHwnd;                // 不计入点击目标的窗口（被控制机的协助状态小窗）
    private static TextBox? _textBox;                  // 最近点中的 WPF 文本框
    private static PasswordBox? _pwdBox;               // 最近点中的 WPF 密码框
    private static CoreWebView2? _webCore;             // 最近一次点击所在的 WebView2（键盘输入目标）
    private static WebTarget? _downWeb;                // 正在 web 里按住的鼠标（拖动）

    private static readonly Queue<(CoreWebView2 Core, string Script)> JsQueue = new();
    private static bool _jsPumping;

    private sealed class WebTarget
    {
        public CoreWebView2 Core = null!;
        public IntPtr Hwnd;
        public double Dpi = 96;
        public double Zoom = 1;
    }

    /// <summary>被控制机的协助状态窗口（不响应远程点击，避免误点断开）。</summary>
    public static void SetExcludeHwnd(IntPtr hwnd) => _excludeHwnd = hwnd;

    // ── 虚拟光标 ────────────────────────────────────────────────────

    public static void BeginSession()
    {
        RunOnUi(() => { /* 光标在第一条移动指令到来时创建 */ });
    }

    public static void EndSession()
    {
        RunOnUi(() =>
        {
            _cursorShown = false;
            _textBox = null;
            _pwdBox = null;
            _webCore = null;
            _downWeb = null;
            lock (JsQueue) JsQueue.Clear();
            try { _cursor?.Close(); } catch { /* 已关闭 */ }
            _cursor = null;
        });
    }

    public static bool TryGetCursorNormalized(out double nx, out double ny)
    {
        nx = ny = 0;
        if (!_cursorShown) return false;
        var sw = Math.Max(1, GetSystemMetrics(0));
        var sh = Math.Max(1, GetSystemMetrics(1));
        nx = Math.Clamp((double)_vx / sw, 0, 1);
        ny = Math.Clamp((double)_vy / sh, 0, 1);
        return true;
    }

    private static void MoveCursor(int sx, int sy)
    {
        _vx = sx;
        _vy = sy;
        try
        {
            _cursor ??= new VirtualCursorWindow();
            _cursorShown = true;
            _cursor.MoveTo(sx, sy);
        }
        catch { /* 光标窗创建失败不影响输入 */ }
    }

    // ── 执行一条远端指令（任意线程进入，自动切 UI 线程）────────────

    public static void Execute(JsonElement cmd)
    {
        var app = Application.Current;
        if (app == null) return;
        if (app.Dispatcher.CheckAccess()) ExecuteOnUi(cmd);
        else
        {
            try { app.Dispatcher.Invoke(() => ExecuteOnUi(cmd)); } catch { /* 应用退出中 */ }
        }
    }

    private static void RunOnUi(Action act)
    {
        var app = Application.Current;
        if (app == null) { return; }
        if (app.Dispatcher.CheckAccess()) { try { act(); } catch { } return; }
        try { app.Dispatcher.BeginInvoke(act); } catch { }
    }

    private static void ExecuteOnUi(JsonElement cmd)
    {
        var t = AssistJson.Str(cmd, "t");
        var sw = Math.Max(1, GetSystemMetrics(0));
        var sh = Math.Max(1, GetSystemMetrics(1));
        var nx = AssistJson.Dbl(cmd, "x");
        var ny = AssistJson.Dbl(cmd, "y");
        var sx = Math.Clamp((int)Math.Round(Math.Clamp(nx, 0, 1) * sw), 0, sw - 1);
        var sy = Math.Clamp((int)Math.Round(Math.Clamp(ny, 0, 1) * sh), 0, sh - 1);

        switch (t)
        {
            case "m":
                MoveCursor(sx, sy);
                if (_downWeb != null) WebMove(_downWeb, sx, sy);
                break;
            case "md":
                MoveCursor(sx, sy);
                HandleDown(sx, sy, AssistJson.Int(cmd, "b"));
                break;
            case "mu":
                MoveCursor(sx, sy);
                HandleUp(sx, sy, AssistJson.Int(cmd, "b"));
                break;
            case "dbl":
                MoveCursor(sx, sy);
                HandleDoubleClick(sx, sy);
                break;
            case "wheel":
                MoveCursor(sx, sy);
                HandleWheel(sx, sy, AssistJson.Int(cmd, "d"));
                break;
            case "key":
            {
                var vk = AssistJson.Int(cmd, "vk");
                var down = AssistJson.Int(cmd, "down") != 0;
                if (vk <= 0 || vk > 255) break;
                HandleKey(vk, down);
                break;
            }
            case "text":
                HandleText(AssistJson.Str(cmd, "s"));
                break;
        }
    }

    // ── 鼠标 ────────────────────────────────────────────────────────

    private static void HandleDown(int sx, int sy, int button)
    {
        _downWeb = null;
        if (!ResolveTarget(sx, sy, out var source, out var dip, out var web, out var cssX, out var cssY))
            return;
        if (web != null)
        {
            _webCore = web.Core;
            _textBox = null;
            _pwdBox = null;
            _downWeb = web;
            EnqueueJs(web.Core, Call("window.__novaRemote.down(" + cssX + "," + cssY + "," + button + ")"));
            return;
        }
        if (source != null) WpfClick(source, dip);
    }

    private static void HandleUp(int sx, int sy, int button)
    {
        if (_downWeb != null)
        {
            var web = _downWeb;
            _downWeb = null;
            var pt = CssPoint(web, sx, sy);
            EnqueueJs(web.Core, Call("window.__novaRemote.up(" + pt.X + "," + pt.Y + "," + button + ")"));
        }
    }

    private static void HandleDoubleClick(int sx, int sy)
    {
        if (!ResolveTarget(sx, sy, out var source, out var dip, out var web, out var cssX, out var cssY))
            return;
        if (web != null)
        {
            _webCore = web.Core;
            _textBox = null;
            _pwdBox = null;
            EnqueueJs(web.Core, Call("window.__novaRemote.dbl(" + cssX + "," + cssY + ",0)"));
            return;
        }
        if (source != null)
        {
            _webCore = null;
            WpfClick(source, dip);
        }
    }

    private static void HandleWheel(int sx, int sy, int delta)
    {
        if (delta == 0) return;
        if (!ResolveTarget(sx, sy, out var source, out var dip, out var web, out var cssX, out var cssY))
            return;
        if (web != null)
        {
            EnqueueJs(web.Core, Call("window.__novaRemote.wheel(" + cssX + "," + cssY + "," + (-delta) + ")"));
            return;
        }
        if (source != null) WpfWheel(source, dip, delta);
    }

    private static void WebMove(WebTarget web, int sx, int sy)
    {
        var pt = CssPoint(web, sx, sy);
        EnqueueJs(web.Core, Call("window.__novaRemote.move(" + pt.X + "," + pt.Y + ")"));
    }

    private static (int X, int Y) CssPoint(WebTarget web, int sx, int sy)
    {
        if (web.Hwnd == IntPtr.Zero || !GetWindowRect(web.Hwnd, out var r)) return (0, 0);
        var k = Math.Max(0.25, (web.Dpi / 96.0) * (web.Zoom <= 0 ? 1 : web.Zoom));
        return ((int)Math.Round((sx - r.L) / k), (int)Math.Round((sy - r.T) / k));
    }

    // ── 键盘 / 文本 ─────────────────────────────────────────────────

    private static void HandleText(string s)
    {
        if (string.IsNullOrEmpty(s)) return;
        if (_webCore != null)
        {
            EnqueueJs(_webCore, Call("window.__novaRemote.text(" + JsonSerializer.Serialize(s) + ")"));
            return;
        }
        if (_textBox != null && _textBox.IsLoaded)
        {
            var tb = _textBox;
            var text = tb.Text ?? "";
            var start = Math.Clamp(tb.SelectionStart, 0, text.Length);
            var len = Math.Clamp(tb.SelectionLength, 0, text.Length - start);
            text = text.Remove(start, len).Insert(start, s);
            tb.Text = text;
            tb.SelectionStart = start + s.Length;
            tb.SelectionLength = 0;
            tb.CaretIndex = start + s.Length;
            return;
        }
        if (_pwdBox != null && _pwdBox.IsLoaded)
        {
            _pwdBox.Password += s;
        }
    }

    private static void HandleKey(int vk, bool down)
    {
        if (_webCore != null)
        {
            WebKey(_webCore, vk, down);
            return;
        }
        if (!down) return; // WPF 只处理按下
        if (_textBox != null && _textBox.IsLoaded)
        {
            var tb = _textBox;
            var text = tb.Text ?? "";
            var caret = Math.Clamp(tb.CaretIndex, 0, text.Length);
            var selStart = Math.Clamp(tb.SelectionStart, 0, text.Length);
            var selLen = Math.Clamp(tb.SelectionLength, 0, text.Length - selStart);
            switch (vk)
            {
                case 0x08: // Backspace
                    if (selLen > 0)
                    {
                        tb.Text = text.Remove(selStart, selLen);
                        tb.CaretIndex = selStart;
                    }
                    else if (caret > 0)
                    {
                        tb.Text = text.Remove(caret - 1, 1);
                        tb.CaretIndex = caret - 1;
                    }
                    return;
                case 0x2E: // Delete
                    if (selLen > 0)
                    {
                        tb.Text = text.Remove(selStart, selLen);
                        tb.CaretIndex = selStart;
                    }
                    else if (caret < text.Length)
                    {
                        tb.Text = text.Remove(caret, 1);
                        tb.CaretIndex = caret;
                    }
                    return;
                case 0x25: tb.CaretIndex = Math.Max(0, caret - 1); return;
                case 0x27: tb.CaretIndex = Math.Min(text.Length, caret + 1); return;
                case 0x24: tb.CaretIndex = 0; return;
                case 0x23: tb.CaretIndex = text.Length; return;
                case 0x0D: // Enter → 触发同一窗口的默认按钮
                    var win = Window.GetWindow(tb);
                    if (win != null)
                    {
                        var def = FindFirst<Button>(win, b => b.IsDefault && b.IsEnabled && b.IsVisible);
                        if (def != null) ClickButton(def);
                    }
                    return;
            }
            return;
        }
        if (_pwdBox != null && _pwdBox.IsLoaded)
        {
            if (vk == 0x08 && _pwdBox.Password.Length > 0)
                _pwdBox.Password = _pwdBox.Password[..^1];
        }
    }

    private static (string Key, string Code) VkToWebKey(int vk) => vk switch
    {
        0x08 => ("Backspace", "Backspace"),
        0x09 => ("Tab", "Tab"),
        0x0D => ("Enter", "Enter"),
        0x1B => ("Escape", "Escape"),
        0x20 => (" ", "Space"),
        0x21 => ("PageUp", "PageUp"),
        0x22 => ("PageDown", "PageDown"),
        0x23 => ("End", "End"),
        0x24 => ("Home", "Home"),
        0x25 => ("ArrowLeft", "ArrowLeft"),
        0x26 => ("ArrowUp", "ArrowUp"),
        0x27 => ("ArrowRight", "ArrowRight"),
        0x28 => ("ArrowDown", "ArrowDown"),
        0x2E => ("Delete", "Delete"),
        >= 0x30 and <= 0x39 => (((char)vk).ToString(), ((char)vk).ToString()),
        >= 0x41 and <= 0x5A => (((char)(vk + 32)).ToString(), "Key" + (char)vk),
        _ => ("", ""),
    };

    private static void WebKey(CoreWebView2 core, int vk, bool down)
    {
        var (key, code) = VkToWebKey(vk);
        if (key.Length == 0) return;
        EnqueueJs(core, Call("window.__novaRemote.key(" + JsonSerializer.Serialize(key) + ","
            + JsonSerializer.Serialize(code) + "," + vk + "," + (down ? "true" : "false") + ")"));
    }

    // ── 目标解析：屏幕物理坐标 → Nova 窗口（WebView2 或 WPF）────────

    private static bool ResolveTarget(int sx, int sy,
        out HwndSource? source, out Point dip, out WebTarget? web, out int cssX, out int cssY)
    {
        source = null;
        dip = default;
        web = null;
        cssX = cssY = 0;

        var top = FindTopWindowAt(sx, sy);
        if (top == IntPtr.Zero || top == _excludeHwnd) return false;
        GetWindowThreadProcessId(top, out uint pid);
        if (pid != (uint)Environment.ProcessId) return false; // 不是 Nova 窗口：不代操作其他程序

        HwndSource? src = null;
        foreach (PresentationSource ps in PresentationSource.CurrentSources)
        {
            if (ps is HwndSource hs && hs.Handle == top) { src = hs; break; }
        }
        if (src?.RootVisual is not Visual root || src.CompositionTarget == null) return false;

        var pt = new POINT { X = sx, Y = sy };
        if (!ScreenToClient(top, ref pt)) return false;
        dip = src.CompositionTarget.TransformFromDevice.Transform(new Point(pt.X, pt.Y));

        // 先看是不是内嵌 WebView2（主浏览器标签页 / 课件编辑器 / 讲题播放器）
        var wfh = FindFormsHostAt(root, dip);
        if (wfh?.Child is Microsoft.Web.WebView2.WinForms.WebView2 wv && wv.CoreWebView2 is { } core)
        {
            var hwnd = wv.IsHandleCreated ? wv.Handle : IntPtr.Zero;
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out _))
            {
                var dpi = GetDpiForWindow(hwnd);
                if (dpi < 72) dpi = 96;
                var wt = new WebTarget
                {
                    Core = core,
                    Hwnd = hwnd,
                    Dpi = dpi,
                    Zoom = wv.ZoomFactor > 0 ? wv.ZoomFactor : 1,
                };
                var p = CssPoint(wt, sx, sy);
                web = wt;
                cssX = p.X;
                cssY = p.Y;
                return true;
            }
        }

        source = src;
        return true;
    }

    private static IntPtr FindTopWindowAt(int sx, int sy)
    {
        var found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            var ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
            if ((ex & WS_EX_TRANSPARENT) != 0) return true;      // 虚拟光标等点击穿透窗口
            if ((ex & WS_EX_NOACTIVATE) != 0 && (ex & WS_EX_TOOLWINDOW) != 0) return true;
            if (!GetWindowRect(h, out var r)) return true;
            if (sx < r.L || sx >= r.R || sy < r.T || sy >= r.B) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private static System.Windows.Forms.Integration.WindowsFormsHost? FindFormsHostAt(Visual root, Point dip)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        var guard = 0;
        while (stack.Count > 0 && guard++ < 20000)
        {
            var d = stack.Pop();
            if (d is System.Windows.Forms.Integration.WindowsFormsHost wfh)
            {
                if (wfh.IsVisible && wfh.ActualWidth > 0 && wfh.ActualHeight > 0)
                {
                    try
                    {
                        var tl = wfh.TransformToAncestor(root).Transform(new Point(0, 0));
                        if (dip.X >= tl.X && dip.X < tl.X + wfh.ActualWidth &&
                            dip.Y >= tl.Y && dip.Y < tl.Y + wfh.ActualHeight)
                            return wfh;
                    }
                    catch { /* 未连接视觉树 */ }
                }
                continue;
            }
            int n;
            try { n = VisualTreeHelper.GetChildrenCount(d); } catch { n = 0; }
            for (var i = 0; i < n; i++)
            {
                try { stack.Push(VisualTreeHelper.GetChild(d, i)); } catch { }
            }
        }
        return null;
    }

    // ── WPF 控件注入 ────────────────────────────────────────────────

    private static void WpfClick(HwndSource source, Point dip)
    {
        if (source.RootVisual is not Visual root) return;
        _webCore = null;
        _pwdBox = null;

        DependencyObject? hitVisual = null;
        try { hitVisual = VisualTreeHelper.HitTest(root, dip)?.VisualHit; } catch { }
        var chain = new List<DependencyObject>();
        var cur = hitVisual;
        while (cur != null && chain.Count < 80)
        {
            chain.Add(cur);
            try { cur = VisualTreeHelper.GetParent(cur); } catch { break; }
        }

        foreach (var v in chain)
        {
            if (v is TextBox tb)
            {
                _textBox = tb;
                _pwdBox = null;
                try
                {
                    var inv = tb.TransformToAncestor(root).Inverse;
                    var p2 = inv.Transform(dip);
                    var idx = tb.GetCharacterIndexFromPoint(p2, true);
                    tb.CaretIndex = idx < 0 ? (tb.Text?.Length ?? 0) : idx;
                    tb.SelectionLength = 0;
                }
                catch { tb.CaretIndex = tb.Text?.Length ?? 0; }
                return;
            }
            if (v is PasswordBox pb)
            {
                _pwdBox = pb;
                _textBox = null;
                return;
            }
            if (v is ButtonBase bb)
            {
                _textBox = null;
                if (!bb.IsEnabled) return;
                if (bb is ToggleButton toggle)
                {
                    var peer = UIElementAutomationPeer.CreatePeerForElement(toggle);
                    if (peer?.GetPattern(PatternInterface.Toggle) is IToggleProvider tp) { tp.Toggle(); return; }
                    if (peer?.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider sp) { sp.Select(); return; }
                    toggle.IsChecked = !(toggle.IsChecked ?? false);
                    return;
                }
                if (bb is Button btn)
                {
                    ClickButton(btn);
                    return;
                }
                bb.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                return;
            }
            if (v is TabItem ti)
            {
                _textBox = null;
                ti.IsSelected = true;
                return;
            }
            if (v is ComboBox cb)
            {
                _textBox = null;
                cb.IsDropDownOpen = !cb.IsDropDownOpen;
                return;
            }
            if (v is ComboBoxItem cbi)
            {
                SelectComboItem(cbi);
                return;
            }
            if (v is ListBoxItem lbi)
            {
                lbi.IsSelected = true;
                return;
            }
            if (v is TreeViewItem tvi)
            {
                tvi.IsSelected = true;
                return;
            }
            if (v is Expander ex)
            {
                ex.IsExpanded = !ex.IsExpanded;
                return;
            }
        }

        // 通用自动化模式兜底（自定义控件实现了 peer）
        foreach (var v in chain)
        {
            if (v is not UIElement ue || v is not FrameworkElement fe || !fe.IsEnabled) continue;
            var peer = UIElementAutomationPeer.CreatePeerForElement(ue);
            if (peer == null) continue;
            if (peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider ip) { ip.Invoke(); return; }
            if (peer.GetPattern(PatternInterface.Toggle) is IToggleProvider tp) { tp.Toggle(); return; }
            if (peer.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider sp) { sp.Select(); return; }
            if (peer.GetPattern(PatternInterface.ExpandCollapse) is IExpandCollapseProvider ep)
            {
                if (ep.ExpandCollapseState == ExpandCollapseState.Collapsed) ep.Expand();
                else ep.Collapse();
                return;
            }
        }

        // 最后兜底：对命中元素直接触发一次左键按下 / 抬起（处理卡片等自绘 MouseLeftButtonDown 处理器）
        if (hitVisual is FrameworkElement target && target.IsEnabled)
        {
            try
            {
                target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonDownEvent, Source = target });
                target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonUpEvent, Source = target });
            }
            catch { /* 事件触发失败忽略 */ }
        }
    }

    private static void ClickButton(Button btn)
    {
        var peer = UIElementAutomationPeer.CreatePeerForElement(btn);
        if (peer?.GetPattern(PatternInterface.Invoke) is IInvokeProvider ip)
        {
            ip.Invoke();
            return;
        }
        btn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static void SelectComboItem(ComboBoxItem item)
    {
        var ic = ItemsControl.ItemsControlFromItemContainer(item);
        if (ic == null) { item.IsSelected = true; return; }
        var idx = ic.ItemContainerGenerator.IndexFromContainer(item);
        if (idx < 0) { item.IsSelected = true; return; }
        if (ic is ComboBox cb)
        {
            cb.SelectedIndex = idx;
            cb.IsDropDownOpen = false;
        }
        else if (ic is ListBox lb) lb.SelectedIndex = idx;
        else item.IsSelected = true;
    }

    private static void WpfWheel(HwndSource source, Point dip, int delta)
    {
        if (source.RootVisual is not Visual root) return;
        DependencyObject? v = null;
        try { v = VisualTreeHelper.HitTest(root, dip)?.VisualHit; } catch { }
        while (v != null)
        {
            if (v is ScrollViewer sv)
            {
                sv.ScrollToVerticalOffset(sv.VerticalOffset - delta * 0.5);
                return;
            }
            try { v = VisualTreeHelper.GetParent(v); } catch { break; }
        }
        var any = First<ScrollViewer>(root, _ => true);
        any?.ScrollToVerticalOffset(any.VerticalOffset - delta * 0.5);
    }

    private static T? FindFirst<T>(DependencyObject root, Func<T, bool> pred) where T : DependencyObject
        => First(root, pred);

    private static T? First<T>(DependencyObject root, Func<T, bool> pred) where T : DependencyObject
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        var guard = 0;
        while (stack.Count > 0 && guard++ < 20000)
        {
            var d = stack.Pop();
            if (d is T t && pred(t)) return t;
            int n;
            try { n = VisualTreeHelper.GetChildrenCount(d); } catch { n = 0; }
            for (var i = 0; i < n; i++)
            {
                try { stack.Push(VisualTreeHelper.GetChild(d, i)); } catch { }
            }
        }
        return null;
    }

    // ── WebView2（JS 注入）──────────────────────────────────────────

    private const string JsLib = """
(function(){
  if (window.__novaRemote) return;
  var R = {};
  R.pos = { x: 0, y: 0, button: 0, target: null, down: false };
  R.at = function(x, y) { return document.elementFromPoint(x, y) || document.documentElement; };
  R.fire = function(t, type, Ctor, x, y, opts) {
    var o = { bubbles: true, cancelable: true, composed: true, view: window, clientX: x, clientY: y, button: 0, buttons: 0 };
    if (opts) for (var k in opts) o[k] = opts[k];
    var e;
    try { e = new Ctor(type, o); } catch (err) {
      try {
        e = document.createEvent('MouseEvents');
        e.initMouseEvent(type, true, true, window, o.detail || 1, 0, 0, 0, 0, false, false, false, false, o.button || 0, null);
      } catch (e2) { return; }
    }
    try { t.dispatchEvent(e); } catch (e3) {}
  };
  R.ptr = function(t, type, x, y, button, buttons) {
    if (window.PointerEvent) R.fire(t, type, PointerEvent, x, y, { button: button, buttons: buttons, pointerId: 1, pointerType: 'mouse', isPrimary: true, pressure: buttons ? 0.5 : 0 });
  };
  R.mouse = function(t, type, x, y, button, buttons) { R.fire(t, type, MouseEvent, x, y, { button: button, buttons: buttons }); };
  R.focusEl = function(el) {
    var f = el && el.closest ? el.closest('input,textarea,select,button,a,label,[contenteditable=true],[tabindex]') : null;
    if (f && f.focus) { try { f.focus({ preventScroll: true }); } catch (e) { try { f.focus(); } catch (e2) {} } }
    return f || el;
  };
  R.click = function(x, y, button, detail) {
    var el = R.at(x, y);
    var target = R.focusEl(el) || el;
    var buttons = button === 2 ? 2 : 1;
    R.ptr(el, 'pointerover', x, y, 0, 0);
    R.mouse(el, 'mouseover', x, y, 0, 0);
    R.ptr(el, 'pointerdown', x, y, button, buttons);
    R.mouse(el, 'mousedown', x, y, button, buttons);
    R.ptr(el, 'pointerup', x, y, button, 0);
    R.mouse(el, 'mouseup', x, y, button, 0);
    if (button === 0) {
      var tag = (target && target.tagName || '').toLowerCase();
      if (target && (tag === 'button' || tag === 'input' || tag === 'a' || tag === 'label' || tag === 'option' || tag === 'summary' || tag === 'select')) {
        try { target.click(); } catch (e) {}
      } else {
        R.fire(target, 'click', MouseEvent, x, y, { button: 0, detail: detail || 1 });
      }
    } else {
      R.fire(target, 'contextmenu', MouseEvent, x, y, { button: 2 });
    }
    R.pos = { x: x, y: y, button: button, target: target, down: false };
    return true;
  };
  R.dbl = function(x, y, button) {
    R.click(x, y, button, 1);
    R.click(x, y, button, 2);
    var el = R.at(x, y);
    R.mouse(el, 'dblclick', x, y, button, 0);
    return true;
  };
  R.down = function(x, y, button) {
    var el = R.at(x, y);
    var target = R.focusEl(el) || el;
    var buttons = button === 2 ? 2 : 1;
    R.ptr(el, 'pointerdown', x, y, button, buttons);
    R.mouse(el, 'mousedown', x, y, button, buttons);
    R.pos = { x: x, y: y, button: button, target: target, down: true };
    return true;
  };
  R.move = function(x, y) {
    if (R.pos.down) {
      var t = R.pos.target || document;
      var buttons = R.pos.button === 2 ? 2 : 1;
      R.ptr(t, 'pointermove', x, y, R.pos.button, buttons);
      R.mouse(t, 'mousemove', x, y, R.pos.button, buttons);
    } else {
      var el = R.at(x, y);
      R.ptr(el, 'pointermove', x, y, 0, 0);
      R.mouse(el, 'mousemove', x, y, 0, 0);
    }
    R.pos.x = x; R.pos.y = y;
    return true;
  };
  R.up = function(x, y, button) {
    var t = R.pos.target || R.at(x, y) || document;
    R.ptr(t, 'pointerup', x, y, button, 0);
    R.mouse(t, 'mouseup', x, y, button, 0);
    if (button === 0) {
      var tag = (t && t.tagName || '').toLowerCase();
      if (t && (tag === 'button' || tag === 'input' || tag === 'a' || tag === 'label' || tag === 'option' || tag === 'summary' || tag === 'select')) {
        try { t.click(); } catch (e) {}
      } else {
        R.fire(t, 'click', MouseEvent, x, y, { button: 0, detail: 1 });
      }
    }
    R.pos.down = false;
    return true;
  };
  R.wheel = function(x, y, delta) {
    var el = R.at(x, y);
    R.fire(el, 'wheel', WheelEvent, x, y, { button: 0, deltaY: delta, deltaX: 0, deltaMode: 0 });
    var cur = el, scrolled = false;
    while (cur && cur.nodeType === 1) {
      var cs = null;
      try { cs = window.getComputedStyle(cur); } catch (e) {}
      if (cur.scrollHeight > cur.clientHeight + 2 && cs && /(auto|scroll|overlay)/.test(cs.overflowY || '')) {
        cur.scrollTop += delta; scrolled = true; break;
      }
      cur = cur.parentElement;
    }
    if (!scrolled) window.scrollBy(0, delta);
    return true;
  };
  R.text = function(s) {
    var el = document.activeElement;
    if (!el || el === document.body || el === document.documentElement) return false;
    try { if (document.execCommand && document.execCommand('insertText', false, s)) return true; } catch (e) {}
    if (('value' in el) && (el.tagName === 'INPUT' || el.tagName === 'TEXTAREA')) {
      var p = el.selectionStart == null ? el.value.length : el.selectionStart;
      var q = el.selectionEnd == null ? p : el.selectionEnd;
      el.value = el.value.slice(0, p) + s + el.value.slice(q);
      el.selectionStart = el.selectionEnd = p + s.length;
      el.dispatchEvent(new Event('input', { bubbles: true }));
      return true;
    }
    if (el.isContentEditable) {
      try { document.execCommand('insertText', false, s); return true; } catch (e) {}
    }
    return false;
  };
  R.key = function(key, code, keyCode, down) {
    var type = down ? 'keydown' : 'keyup';
    var el = document.activeElement || document.body;
    try { el.dispatchEvent(new KeyboardEvent(type, { key: key, code: code, keyCode: keyCode, which: keyCode, bubbles: true, cancelable: true })); } catch (e) {}
    if (down && key === 'Backspace') { try { document.execCommand('delete'); } catch (e) {} }
    return true;
  };
  window.__novaRemote = R;
})();
""";

    private static string Call(string expr) => "(function(){" + JsLib + "\n" + expr + ";})()";

    private static void EnqueueJs(CoreWebView2 core, string script)
    {
        if (core == null) return;
        lock (JsQueue)
        {
            if (JsQueue.Count > 120) return;
            JsQueue.Enqueue((core, script));
        }
        if (!_jsPumping)
        {
            _jsPumping = true;
            _ = PumpJsAsync();
        }
    }

    private static async Task PumpJsAsync()
    {
        while (true)
        {
            (CoreWebView2 Core, string Script) item;
            lock (JsQueue)
            {
                if (JsQueue.Count == 0)
                {
                    _jsPumping = false;
                    return;
                }
                item = JsQueue.Dequeue();
            }
            try { await item.Core.ExecuteScriptAsync(item.Script); } catch { /* 页面已销毁 */ }
        }
    }

    // ── 虚拟光标窗口 ────────────────────────────────────────────────

    private sealed class VirtualCursorWindow : Window
    {
        public VirtualCursorWindow()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            Topmost = true;
            ShowActivated = false;
            IsHitTestVisible = false;
            Focusable = false;
            ResizeMode = ResizeMode.NoResize;
            Width = 34;
            Height = 34;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -2000;
            Top = -2000;
            var canvas = new Canvas { Width = 34, Height = 34, IsHitTestVisible = false };
            var arrow = new Path
            {
                Data = Geometry.Parse("M 3,2 L 3,25 L 9.5,19 L 14.5,30 L 18.5,28 L 13.5,17.5 L 22,17 Z"),
                Fill = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0x2D, 0x2D)),
                Stroke = Brushes.White,
                StrokeThickness = 1.6,
                StrokeLineJoin = PenLineJoin.Round,
                IsHitTestVisible = false,
            };
            canvas.Children.Add(arrow);
            Content = canvas;
            SourceInitialized += (_, _) =>
            {
                try
                {
                    var h = new WindowInteropHelper(this).Handle;
                    var ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
                    ex |= WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_LAYERED;
                    SetWindowLongPtr(h, GWL_EXSTYLE, new IntPtr(ex));
                }
                catch { /* 样式设置失败也不影响显示 */ }
            };
        }

        public void MoveTo(int px, int py)
        {
            var dipW = SystemParameters.PrimaryScreenWidth;
            var pxW = GetSystemMetrics(0);
            var scale = (dipW > 0 && pxW > 0) ? pxW / dipW : 1.0;
            Left = px / scale - 3;
            Top = py / scale - 3;
            if (!IsVisible) Show();
        }
    }
}
