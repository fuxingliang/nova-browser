using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// WH_MOUSE_LL 全局低级鼠标钩子：去掉系统边框（WM_NCCALCSIZE=0）后的四边缩放补偿。
/// 边框去掉后，左右下边缘被 WebView2 子窗口吃掉，父窗口的 WM_NCHITTEST 收不到消息。
/// 这里全局监听"左键按下"：若光标落在本窗口边缘带内（WindowFromPoint 的窗口沿
/// GetParent 链能到达本窗口，天然正确处理多窗口遮挡关系），就向本窗口发 WM_NCLBUTTONDOWN + HT*，
/// 让系统接管缩放拖动（DefWindowProc 的 sizing 循环不依赖真实非客户区），并吞掉原始
/// 点击（网页收不到）。同时在 WM_MOUSEMOVE 时进入边缘带显示缩放箭头（并吞掉移动，
/// 防止子窗口用 WM_SETCURSOR 把光标改回去），给用户可见的拖拽提示。
/// 只拦边缘上的左键按下/移动，其余一切放行，不干扰其他软件。
/// </summary>
public sealed class ResizeMouseHook : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_NCLBUTTONDOWN = 0x00A1;

    // WM_NCHITTEST 命中码（与 MainWindow.WndProc 一致；顶部由原生路径处理，这里只用下/左/右及下两角）
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;

    /// <summary>三边缩放带宽度（像素），按边非对称：右边缘收窄避免与网页滚动条（约 15px 宽）打架；
    /// 左边缘无滚动条可稍宽容错手抖；底边取中间值。有光标反馈后用户能精确看到抓取位置。</summary>
    private const int EdgeLeft = 8;
    private const int EdgeRight = 4;
    private const int EdgeBottom = 6;

    /// <summary>下两角角区边长（像素）：角是斜向拖拽的入口，比边带大方得多才好抓。</summary>
    private const int Corner = 16;

    /// <summary>迟滞余量：缩放光标已显示后，判定整体外扩这么多像素才释放（防微抖跨边界乱闪）；
    /// 左键按下时若光标正在显示（_active）也用放宽档，容忍按下瞬间的手抖，
    /// 避免本想抓边缘却滑出带外变成网页内容选择。</summary>
    private const int Hysteresis = 6;

    private readonly Window _owner;
    private readonly IntPtr _hook;
    private readonly HookProc _proc; // 保持委托引用，防止被 GC
    private readonly DispatcherTimer _keepAlive; // 静止时也持续钉住缩放光标（网页动画会主动重置光标）
    private bool _active; // 当前处于边缘带光标状态

    public ResizeMouseHook(Window owner)
    {
        _owner = owner;
        _proc = HookCallback;
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandleW(null), 0);
        _keepAlive = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(30)
        };
        _keepAlive.Tick += (_, _) => KeepCursor();
    }

    private void SetActive(bool on)
    {
        if (on == _active) return;
        _active = on;
        if (on) _keepAlive.Start(); else _keepAlive.Stop();
    }

    /// <summary>定时器补光标：鼠标静止时网页动画/Chromium 会把光标改回页面光标，
    /// 只要还在边缘带（含迟滞区）就周期性重新 SetCursor 钉住。</summary>
    private void KeepCursor()
    {
        if (!_active) { _keepAlive.Stop(); return; }
        GetCursorPos(out var pt);
        var cur = CursorFor(HitTest(pt, extended: true, allowOutside: true));
        if (cur == IntPtr.Zero) { SetActive(false); return; }
        SetCursor(cur);
    }

    /// <summary>实时取窗口句柄：WPF 可能在 SourceInitialized 之后重建 HWND，缓存的旧句柄会导致归属判断恒失败。</summary>
    private IntPtr LiveHwnd => new WindowInteropHelper(_owner).Handle;

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = (int)wParam;
            if (msg == WM_LBUTTONDOWN)
            {
                var pt = Marshal.PtrToStructure<POINT>(lParam); // MSLLHOOKSTRUCT 首字段即 pt
                // 缩放光标正在显示时用放宽档（含矩形外迟滞区）：用户明明瞄着双箭头按下，
                // 按下瞬间手抖一两像素仍应视为抓边缘，而不是滑出带外变成网页内容选择。
                var ht = HitTest(pt, extended: _active, allowOutside: _active);
                if (ht != 0)
                {
                    SetActive(false); // 缩放期间交给系统 sizing 循环管光标
                    // 异步投递：钩子回调里不能同步 SendMessage——系统缩放是模态循环，
                    // 在 LL 钩子回调里陷进去会超时被系统废弃钩子。WPF 默认把 NC 消息
                    // 转 DefWindowProc 启动缩放循环；lParam 需为屏幕坐标 MAKELPARAM。
                    var lp = new IntPtr((pt.Y << 16) | (pt.X & 0xFFFF));
                    PostMessage(LiveHwnd, WM_NCLBUTTONDOWN, (IntPtr)ht, lp);
                    return (IntPtr)1; // 吞掉原始点击，网页/子控件收不到
                }
            }
            else if (msg == WM_MOUSEMOVE)
            {
                // 光标反馈：进入边缘带显示缩放箭头（顶部由原生路径自带箭头，这里只管下/左/右）。
                // 按住左键时不干预（系统缩放循环/网页拖拽需要原始移动）。
                if ((GetAsyncKeyState(0x01) & 0x8000) == 0)
                {
                    var pt = Marshal.PtrToStructure<POINT>(lParam);
                    // 已激活时用放宽档（迟滞区），防鼠标微抖跨边界乱闪
                    var cur = CursorFor(HitTest(pt, extended: _active, allowOutside: true));
                    if (cur != IntPtr.Zero)
                    {
                        SetCursor(cur);
                        SetActive(true);
                        // 吞掉移动：否则子窗口收到 WM_MOUSEMOVE 后会用 WM_SETCURSOR 把光标改回网页光标。
                        // 实测吞掉后光标物理位置不再更新，需手动补位置（同值 SetCursorPos 不产生新事件）
                        SetCursorPos(pt.X, pt.Y);
                        return (IntPtr)1;
                    }
                    SetActive(false);
                }
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>HT* 命中码 → 对应缩放光标；0 表示不在边缘带。</summary>
    private static IntPtr CursorFor(int ht) => ht switch
    {
        HTLEFT or HTRIGHT => CurSizeWE,
        HTBOTTOM => CurSizeNS,
        HTBOTTOMLEFT => CurSizeNESW,
        HTBOTTOMRIGHT => CurSizeNWSE,
        _ => IntPtr.Zero
    };

    // 系统标准缩放光标（MAKEINTRESOURCE 编号）
    private static readonly IntPtr CurSizeNWSE = LoadCursor(IntPtr.Zero, (IntPtr)32642);
    private static readonly IntPtr CurSizeNESW = LoadCursor(IntPtr.Zero, (IntPtr)32643);
    private static readonly IntPtr CurSizeWE = LoadCursor(IntPtr.Zero, (IntPtr)32644);
    private static readonly IntPtr CurSizeNS = LoadCursor(IntPtr.Zero, (IntPtr)32645);

    /// <summary>光标在本窗口边缘带/角区内返回对应 HT*，否则 0。
    /// extended=true 时整体外扩 Hysteresis（光标迟滞防抖 + 按下瞬间容错）；
    /// allowOutside 仅光标反馈/已激活按下用（可探出矩形外），冷启动按下必须在矩形内。</summary>
    private int HitTest(POINT pt, bool extended, bool allowOutside)
    {
        // 最大化时没有缩放需求（还原按钮/任务栏各自处理）
        if (_owner.WindowState != WindowState.Normal || !_owner.IsVisible) return 0;

        var ownerHwnd = LiveHwnd;
        if (!GetWindowRect(ownerHwnd, out var r)) return 0;

        if (pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom)
        {
            // 矩形内：光标下的窗口必须嵌在本窗口内——沿 GetParent 链向上走，能碰到本窗口即归属。
            // 不能用 GetAncestor(GA_ROOT) 对比顶层祖先：WebView2 内容窗（Chrome_RenderWidgetHostHWND）
            // 运行在独立子进程，GA_ROOT 语义对跨进程子窗不可靠；GetParent 链对进程内外都稳定。
            // 另一窗口叠在本窗口上时，其父链不会到达本窗口，天然排除误触发。
            var under = WindowFromPoint(pt);
            if (under == IntPtr.Zero) return 0;
            var inside = under == ownerHwnd;
            for (var h = under; !inside && h != IntPtr.Zero;)
            {
                h = GetParent(h);
                if (h == ownerHwnd) inside = true;
            }
            if (!inside) return 0;
        }
        else
        {
            // 矩形外只有放宽档会走到（光标迟滞/已激活按下的容错），且需满足：
            // 调用方允许探出（冷启动按下不允许，避免误吞窗口边缘外的任务栏/桌面点击）+ 本窗口在前台。
            if (!allowOutside || GetForegroundWindow() != ownerHwnd) return 0;
        }

        // 按边非对称带宽，放宽档整体外扩 Hysteresis；角区比边带大方得多，方便对角线拖拽
        var pad = extended ? Hysteresis : 0;
        var leftW = EdgeLeft + pad;
        var rightW = EdgeRight + pad;
        var bottomW = EdgeBottom + pad;
        var cornerW = Corner + pad;

        // 显式钳制命中区域为矩形外扩最大宽度的环带：下方带条件本身是单边约束，
        // 对矩形外的点会无限延伸（窗口右/下/左方整个屏幕都被误判成边缘带），必须先围死。
        var maxW = Math.Max(Math.Max(leftW, rightW), Math.Max(bottomW, cornerW));
        if (pt.X < r.Left - maxW || pt.X >= r.Right + maxW || pt.Y < r.Top || pt.Y >= r.Bottom + maxW) return 0;

        // 顶部（含上两角）是 WPF 标签栏区域，父窗口能原生收到 WM_NCHITTEST，
        // 由 WndProc 的热区逻辑处理；钩子不插手，避免与原生路径双重触发引起异常。
        // 钩子只补偿被 WebView2 吃掉的下/左/右三边及下两角。
        var lCorner = pt.X < r.Left + cornerW;
        var rCorner = pt.X >= r.Right - cornerW;
        var bCorner = pt.Y >= r.Bottom - cornerW;
        if (lCorner && bCorner) return HTBOTTOMLEFT;
        if (rCorner && bCorner) return HTBOTTOMRIGHT;
        if (pt.X < r.Left + leftW) return HTLEFT;
        if (pt.X >= r.Right - rightW) return HTRIGHT;
        if (pt.Y >= r.Bottom - bottomW) return HTBOTTOM;
        return 0;
    }

    public void Dispose()
    {
        _keepAlive.Stop();
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
