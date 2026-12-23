using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Nova.Browser.Controls;

namespace Nova.Browser;

/// <summary>
/// WH_KEYBOARD_LL 全局低级键盘钩子：
/// - 截图热键（默认 F1）**全局生效**：只要 Nova 在运行，无论前台/后台/最小化/最大化，
///   任意软件里按截图热键都能唤起选区截图（Snipaste 式；代价是抢占其他软件的同一按键，
///   可在设置里改键或禁用）；纯键（未按修饰键），订阅方返回 true 则吞掉该键
/// - F10 且 Nova 前台时触发（纯 F10），订阅方返回 true 则吞掉该键（分屏开关）
/// - F9 且 Nova 前台时触发（纯 F9），订阅方返回 true 则吞掉该键（阅读模式开关）
/// - F11 且 Nova 前台时触发（纯 F11），订阅方返回 true 则吞掉该键（全屏开关）
/// - Ctrl+Shift+T 且 Nova 前台时触发（Alt 未按），订阅方返回 true 则吞掉该键（重新打开已关闭标签）
/// - 任意时刻的 Esc 上报，订阅方返回 true 则吞掉（如"悬停贴图 Esc 即删"）
/// 钩子回调运行在安装线程（UI 线程）的消息循环里，可直接操作 WPF 对象。
/// 只拦截上述按键，其余按键一律放行，不干扰其他软件。
/// </summary>
public sealed class KeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYUP = 0x0105;
    private const uint LLKHF_UP = 0x80; // KBDLLHOOKSTRUCT.flags：键已松开（keyup 过渡位）
    private const int VK_ESCAPE = 0x1B;
    private const int VK_F11 = 0x7A;
    private const int VK_T = 0x54;
    private const int VK_A = 0x41;
    private const int VK_F = 0x46;
    private const int VK_H = 0x48;
    private const int VK_OEM_PLUS = 0xBB;    // = / + 键（Ctrl+= 与 Ctrl++ 都是放大）
    private const int VK_OEM_MINUS = 0xBD;   // - / _ 键
    private const int VK_ADD = 0x6B;         // 小键盘 +
    private const int VK_SUBTRACT = 0x6D;    // 小键盘 -
    private const int VK_0 = 0x30;           // 主键盘 0
    private const int VK_NUMPAD0 = 0x60;     // 小键盘 0
    private const int VK_P = 0x50;           // P（Ctrl+P 打印）
    private const int VK_K = 0x4B;           // K（Ctrl+Alt+K 手机输入）
    private const int VK_G = 0x47;           // G（Win+G 游戏栏：Nova 前台时吞掉）
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const int VK_F12 = 0x7B;         // F12（开发者工具）
    private const uint GA_ROOT = 2;
    private const uint GW_OWNER = 4; // GetWindow：获取窗口的属主（owned window 链）

    private readonly IntPtr _ownerHwnd;
    private readonly IntPtr _hook;
    private readonly HookProc _proc; // 保持委托引用，防止被 GC
    private readonly HashSet<int> _downKeys = new(); // 当前按住的键：keydown 加入、keyup 移除，用于长按重复检测
    private readonly HashSet<int> _fired = new();    // 本次"按下→抬起"周期内已触发过动作的键：抬起前同一键不重复触发
    /// <summary>刚吞掉 Win+G：随后要一并吞掉 Win 的抬起，否则松手时会弹出开始菜单。</summary>
    private bool _winGArmed;

    /// <summary>截图热键（默认 F1）：**全局生效**——只要 Nova 在运行，任意软件前台按它都唤起
    /// 选区截图（Snipaste 式）。返回 true 吞掉该键（其他软件收不到，可在设置里改键/禁用）。</summary>
    public Func<bool>? CaptureHotkey;

    /// <summary>录屏热键（默认 F2）：与截图热键同为**全局生效**——任意软件前台按它都唤起
    /// 选区录屏。返回 true 吞掉该键。</summary>
    public Func<bool>? RecordingHotkey;

    /// <summary>F10 且 Nova 前台时触发；返回 true 吞掉该键（分屏开关，WebView2 聚焦时也可靠）。</summary>
    public Func<bool>? SplitHotkey;

    /// <summary>F9 且 Nova 前台时触发；返回 true 吞掉该键（阅读模式开关，WebView2 聚焦时也可靠）。</summary>
    public Func<bool>? ReaderHotkey;

    /// <summary>F11 且 Nova 前台时触发；返回 true 吞掉该键（全屏开关，WebView2 聚焦时也可靠）。</summary>
    public Func<bool>? FullScreenHotkey;

    /// <summary>Ctrl+Shift+T 且 Nova 前台时触发；返回 true 吞掉该键（重新打开已关闭标签）。</summary>
    public Func<bool>? ReopenTabHotkey;

    /// <summary>Ctrl+Shift+A 且 Nova 前台时触发；返回 true 吞掉该键（全局 AI 助手侧栏）。</summary>
    public Func<bool>? AgentHotkey;

    /// <summary>Ctrl+F 且 Nova 前台时触发；返回 true 吞掉该键（页面内查找，WebView2 聚焦时也可靠）。</summary>
    public Func<bool>? FindHotkey;

    /// <summary>Ctrl+H 且 Nova 前台时触发；返回 true 吞掉该键（打开历史记录）。</summary>
    public Func<bool>? HistoryHotkey;

    /// <summary>Ctrl++/= 且 Nova 前台时触发；返回 true 吞掉该键（页面放大）。</summary>
    public Func<bool>? ZoomInHotkey;

    /// <summary>Ctrl+- 且 Nova 前台时触发；返回 true 吞掉该键（页面缩小）。</summary>
    public Func<bool>? ZoomOutHotkey;

    /// <summary>Ctrl+0 且 Nova 前台时触发；返回 true 吞掉该键（缩放重置 100%）。</summary>
    public Func<bool>? ZoomResetHotkey;

    /// <summary>Ctrl+P 且 Nova 前台时触发；返回 true 吞掉该键（打印当前页面）。</summary>
    public Func<bool>? PrintHotkey;

    /// <summary>Ctrl+Alt+K 且 Nova 前台时触发；返回 true 吞掉该键（手机输入二维码）。</summary>
    public Func<bool>? PhoneInputHotkey;

    /// <summary>F12（纯键）且 Nova 前台时触发；返回 true 吞掉该键（开发者工具）。</summary>
    public Func<bool>? DevToolsHotkey;

    /// <summary>任意时刻的 Esc 上报；返回 true 吞掉该键。</summary>
    public Func<bool>? EscapePressed;

    public KeyboardHook(IntPtr ownerHwnd)
    {
        _ownerHwnd = ownerHwnd;
        _proc = HookCallback;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandleW(null), 0);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = (int)wParam;
            var kbd = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var vk = (int)kbd.vkCode;
            var isUp = msg is WM_KEYUP or WM_SYSKEYUP || (kbd.flags & LLKHF_UP) != 0;

            if (isUp)
            {
                _downKeys.Remove(vk); // keyup：释放 → 移出按下集合
                _fired.Remove(vk);    // 周期结束：抬起后允许再次触发（"完整按下+抬起才算一次"）
                // Win+G 被吞掉后，Win 的抬起也要吞：否则系统会认为"单独按了 Win 键"而弹出开始菜单。
                if (_winGArmed && (vk == VK_LWIN || vk == VK_RWIN))
                {
                    _winGArmed = false;
                    return (IntPtr)1;
                }
            }
            else
            {
                // keydown：Add 返回 false = 该键已在按下集合 → 长按自动重复。
                // 注意：WH_KEYBOARD_LL 的 lParam 是 KBDLLHOOKSTRUCT，不是 WM_KEYDOWN 的
                // lParam 格式，没有"重复计数/previous-key-state"位（那是上层消息才有的）；
                // 必须自己跟踪按下状态才能正确识别"按住不放只算一次"。
                var isRepeat = !_downKeys.Add(vk);
                // 本"按下→抬起"周期内该键已触发过动作 → 抬起前不再触发。这是比 isRepeat
                // 更硬的防线：即使系统/驱动把长按误报成多次独立 keydown（如焦点切换后
                // 状态被重置），同一周期内也只会触发一次，不会重复开-关窗口。
                var cycleFired = _fired.Contains(vk);

                // 快捷键动态读设置（0 = 禁用），改设置无需重启、实时生效
                var cap = AppSettings.CaptureHotkey;
                var rec = AppSettings.RecordingHotkey;
                var reader = AppSettings.ReaderHotkey;
                var split = AppSettings.SplitHotkey;
                if (vk == cap || vk == rec || vk == reader || vk == split || vk == VK_F11 || vk == VK_ESCAPE)
                {
                    var plain = IsPlain();
                    var novaFg = IsNovaForeground();
                    bool handled = false;
                    // 长按重复（isRepeat）或本周期已触发过（cycleFired）都不再触发动作
                    if (!isRepeat && !cycleFired)
                    {
                        if (vk == cap)
                            // 截图热键全局生效：不要求 Nova 前台（后台/最小化/别的软件里按都唤起），
                            // 多窗口防重由订阅方（MainWindow）完成——非激活且非 Primary 的窗口不响应
                            handled = plain && CaptureHotkey?.Invoke() == true;
                        else if (vk == rec)
                            // 录屏热键（默认 F2）与截图热键同样全局生效
                            handled = plain && RecordingHotkey?.Invoke() == true;
                        else if (vk == reader)
                            handled = plain && novaFg && ReaderHotkey?.Invoke() == true;
                        else if (vk == split)
                            handled = plain && novaFg && SplitHotkey?.Invoke() == true;
                        else if (vk == VK_F11)
                            handled = plain && novaFg && FullScreenHotkey?.Invoke() == true;
                        else
                            handled = EscapePressed?.Invoke() == true;
                    }
                    if (handled)
                    {
                        _fired.Add(vk);
                        return (IntPtr)1; // 吞掉该键
                    }
                    // 长按重复 / 周期残留时也吞键：截图/录屏热键（纯 F1/F2）是 Nova 全局独占键——
                    // 即使 Nova 在后台（最小化/桌面前台）也必须吞掉，否则 F1 会漏给 Windows
                    // 打开"如何获取 Windows 帮助"（Edge）。其余热键仅在 Nova 前台才吞，
                    // 防止长按 F9/F10 反复切模式漏给网页。
                    if ((isRepeat || cycleFired)
                        && (novaFg || ((vk == cap || vk == rec) && plain)))
                        return (IntPtr)1;
                }
                else
                {
                    var novaFg = IsNovaForeground();
                    // Win+G（Xbox 游戏栏）：教学一体机常把 Game Bar 精简掉，按下会弹
                    // 「需要使用新应用以打开此 ms-gamingoverlay 链接，在 Microsoft Store 中查找应用」。
                    // Nova 前台时直接吞掉；长按重复也吞，避免漏一次就触发协议。
                    if (vk == VK_G && IsWin() && novaFg)
                    {
                        if (!isRepeat && !cycleFired)
                        {
                            _fired.Add(vk);
                            _winGArmed = true; // 松手时连 Win 抬起一起吞，避免弹出开始菜单
                        }
                        return (IntPtr)1;
                    }
                    if (!isRepeat && !cycleFired)
                    {
                        // 首次按下且本周期未触发才触发动作（吞掉）
                        if (vk == VK_T && IsCtrlShift() && novaFg && ReopenTabHotkey?.Invoke() == true)
                        {
                            _fired.Add(vk);
                            return (IntPtr)1; // 吞掉 Ctrl+Shift+T（重新打开已关闭标签），网页收不到
                        }
                        if (vk == VK_A && IsCtrlShift() && novaFg && AgentHotkey?.Invoke() == true)
                        {
                            _fired.Add(vk);
                            return (IntPtr)1; // 吞掉 Ctrl+Shift+A（AI 助手侧栏），网页收不到
                        }
                        if (vk == VK_F && IsCtrl() && novaFg && FindHotkey?.Invoke() == true)
                        {
                            _fired.Add(vk);
                            return (IntPtr)1; // 吞掉 Ctrl+F（页面内查找），网页收不到
                        }
                        if (vk == VK_H && IsCtrl() && novaFg && HistoryHotkey?.Invoke() == true)
                        {
                            _fired.Add(vk);
                            return (IntPtr)1; // 吞掉 Ctrl+H（打开历史记录），网页收不到（WebView2 聚焦时也可靠）
                        }
                        if ((vk is VK_OEM_PLUS or VK_ADD) && IsCtrl() && novaFg && ZoomInHotkey?.Invoke() == true)
                        {
                            _fired.Add(vk);
                            return (IntPtr)1; // 吞掉 Ctrl++（页面放大），网页收不到（WebView2 聚焦时也可靠）
                        }
                        if ((vk is VK_OEM_MINUS or VK_SUBTRACT) && IsCtrl() && novaFg && ZoomOutHotkey?.Invoke() == true)
                        {
                            _fired.Add(vk);
                            return (IntPtr)1; // 吞掉 Ctrl+-（页面缩小），网页收不到（WebView2 聚焦时也可靠）
                        }
                        if ((vk is VK_0 or VK_NUMPAD0) && IsCtrl() && novaFg && ZoomResetHotkey?.Invoke() == true)
                        {
                            _fired.Add(vk);
                            return (IntPtr)1; // 吞掉 Ctrl+0（缩放重置 100%），网页收不到（WebView2 聚焦时也可靠）
                        }
                        if (vk == VK_P && IsCtrl() && novaFg && PrintHotkey?.Invoke() == true)
                        {
                            _fired.Add(vk);
                            return (IntPtr)1; // 吞掉 Ctrl+P（打印当前页面），网页收不到（WebView2 聚焦时也可靠）
                        }
                        if (vk == VK_F12 && IsPlain() && novaFg && DevToolsHotkey?.Invoke() == true)
                        {
                            _fired.Add(vk);
                            return (IntPtr)1; // 吞掉 F12（开发者工具），网页收不到（WebView2 聚焦时也可靠）
                        }
                        if (vk == VK_K && IsCtrlAlt() && novaFg && PhoneInputHotkey?.Invoke() == true)
                        {
                            _fired.Add(vk);
                            return (IntPtr)1; // 吞掉 Ctrl+Alt+K（手机输入），网页收不到
                        }
                    }
                    else if (novaFg && (isRepeat || cycleFired))
                    {
                        // 长按重复（或本周期已触发过）：不重复触发动作，但 Nova 前台（含子窗口
                        // 如历史窗口）时**吞掉**——否则重复键落到历史窗口上，其 e.IsRepeat 防线
                        // 在焦点切换后不可靠，会把刚打开的窗口又关掉。
                        if ((vk == VK_T && IsCtrlShift())
                            || (vk == VK_A && IsCtrlShift())
                            || (vk == VK_F && IsCtrl())
                            || (vk == VK_H && IsCtrl())
                            || ((vk is VK_OEM_PLUS or VK_ADD) && IsCtrl())
                            || ((vk is VK_OEM_MINUS or VK_SUBTRACT) && IsCtrl())
                            || ((vk is VK_0 or VK_NUMPAD0) && IsCtrl())
                            || (vk == VK_P && IsCtrl())
                            || (vk == VK_F12 && IsPlain())
                            || (vk == VK_K && IsCtrlAlt()))
                            return (IntPtr)1;
                    }
                }
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>Win 键按住（Win+G 游戏栏组合键）。</summary>
    private static bool IsWin()
        => (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0
        || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;

    /// <summary>纯 F1（未按 Ctrl/Shift/Alt）。</summary>
    private static bool IsPlain()
        => (GetAsyncKeyState(0x10) & 0x8000) == 0   // Shift
        && (GetAsyncKeyState(0x11) & 0x8000) == 0   // Ctrl
        && (GetAsyncKeyState(0x12) & 0x8000) == 0;  // Alt

    /// <summary>Ctrl+Shift 按住且 Alt 未按（重新打开已关闭标签的组合键）。</summary>
    private static bool IsCtrlShift()
        => (GetAsyncKeyState(0x11) & 0x8000) != 0   // Ctrl 按住
        && (GetAsyncKeyState(0x10) & 0x8000) != 0   // Shift 按住
        && (GetAsyncKeyState(0x12) & 0x8000) == 0;  // Alt 未按

    /// <summary>Ctrl+Alt 按住且 Shift 未按（手机输入 Ctrl+Alt+K）。</summary>
    private static bool IsCtrlAlt()
        => (GetAsyncKeyState(0x11) & 0x8000) != 0   // Ctrl 按住
        && (GetAsyncKeyState(0x12) & 0x8000) != 0   // Alt 按住
        && (GetAsyncKeyState(0x10) & 0x8000) == 0;  // Shift 未按

    /// <summary>Ctrl 按住且 Shift/Alt 未按（页面内查找 Ctrl+F 的组合键）。</summary>
    private static bool IsCtrl()
        => (GetAsyncKeyState(0x11) & 0x8000) != 0   // Ctrl 按住
        && (GetAsyncKeyState(0x10) & 0x8000) == 0   // Shift 未按
        && (GetAsyncKeyState(0x12) & 0x8000) == 0;  // Alt 未按

    /// <summary>前台窗口是主窗口、主窗口的子窗口（WebView 等）、Nova 子窗口
    /// （历史/设置/密码等，Owner 链指向主窗口）、截图覆盖窗、或贴图窗口。
    /// 扩展 owner 链是关键：历史窗口激活后，若不把它算作 Nova 前台，
    /// 长按 Ctrl+H 的重复键会被放行落到历史窗口上（e.IsRepeat 防线在焦点切换后不可靠），
    /// 导致"打开后又自己关闭"。</summary>
    private bool IsNovaForeground()
    {
        var fg = GetForegroundWindow();
        if (fg == _ownerHwnd || GetAncestor(fg, GA_ROOT) == _ownerHwnd) return true;
        // Nova 子窗口（历史/设置/密码管理器等）：沿 owner 链向上找主窗口
        for (var h = fg; h != IntPtr.Zero; h = GetWindow(h, GW_OWNER))
        {
            if (h == _ownerHwnd) return true;
        }
        // 贴图窗口（无属主、独立 HWND）：点击贴图后其成为前台，按 F1 也应能接着截图
        foreach (var p in PostitWindow.Live)
        {
            if (new WindowInteropHelper(p).Handle == fg) return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    /// <summary>WH_KEYBOARD_LL 回调的 lParam 结构（不是 WM_KEYDOWN 的 lParam 位域格式！）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;      // +0 虚拟键码
        public uint scanCode;    // +4 扫描码
        public uint flags;       // +8 LLKHF_*（0x80 = 键已松开）
        public uint time;        // +12 消息时间戳
        public UIntPtr dwExtraInfo; // +16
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
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
}
