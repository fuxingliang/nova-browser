using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>一帧远端画面（低清 JPEG + 原始像素尺寸与光标归一化坐标）。</summary>
public sealed record AssistFrame(int Seq, int W, int H, double Cx, double Cy, byte[] Jpeg);

/// <summary>
/// 远程协助协议（服务端 features/assist.py）：全部走校园服务器 HTTPS JSON 轮询。
/// 老师端创建房间拿 6 位协助码；协助方输入协助码申请；老师端允许后，
/// 老师端约 0.8 秒上传一帧低清屏幕截图，协助方的鼠标/键盘操作进入指令队列由老师端执行。
/// 会话默认最长 4 小时（服务端 YUN_ASSIST_TTL 可调），任一方可随时断开。
/// </summary>
public static class RemoteAssistApi
{
    public static async Task<(bool Ok, string Error, JsonElement Data)> PostAsync(string path, object body)
    {
        var c = CampusAuth.Shared;
        if (!c.IsLoggedIn) return (false, "not_logged_in", default);
        if (string.IsNullOrEmpty(c.ServerBase)) return (false, "no_server", default);
        return await c.PostJsonAsync(path, body);
    }

    public static async Task<(bool Ok, string Error, JsonElement Data)> GetAsync(string path)
    {
        var c = CampusAuth.Shared;
        if (!c.IsLoggedIn) return (false, "not_logged_in", default);
        if (string.IsNullOrEmpty(c.ServerBase)) return (false, "no_server", default);
        return await c.GetJsonAsync(path);
    }

    public static string HostErrorText(string err) => err switch
    {
        "not_logged_in" => "请先登录校园账号（右上角头像 → 登录）再发起远程协助",
        "no_server" => "未配置校园服务器地址",
        "code_invalid" => "协助码不存在或已过期，请让对方重新生成",
        "room_busy" => "对方正在被其他人协助，请稍后再试",
        "room_closed" => "这次协助已经结束，请让对方重新生成协助码",
        "forbidden" => "没有权限（请确认双方都已登录校园账号）",
        "" => "",
        _ => err.StartsWith("network:", StringComparison.OrdinalIgnoreCase)
            ? "无法连接服务器，请检查网络后重试"
            : "操作失败：" + err,
    };
}

internal static class AssistJson
{
    public static string Str(JsonElement el, string name)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
            if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
        }
        return "";
    }

    public static int Int(JsonElement el, string name, int def = 0)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
            if (v.ValueKind == JsonValueKind.Number) return (int)v.GetDouble();
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        }
        return def;
    }

    public static double Dbl(JsonElement el, string name, double def = 0)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n)) return n;
            if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), out var s)) return s;
        }
        return def;
    }

    public static bool Bool(JsonElement el, string name, bool def = false)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            if (v.ValueKind == JsonValueKind.Number) return v.TryGetInt32(out var n) && n != 0;
        }
        return def;
    }
}

/// <summary>屏幕抓取（主屏物理像素 → 低清 JPEG）与远端输入注入（Win32 SendInput）。</summary>
public static class RemoteScreen
{
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int n);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    /// <summary>主屏整屏抓图并缩到不超过 maxW 的 JPEG（低帧率共享用，默认质量 40）。</summary>
    public static (byte[] Jpeg, int W, int H, double Cx, double Cy)? Capture(int maxW = 1100, int quality = 40)
    {
        try
        {
            int capW = GetSystemMetrics(SM_CXSCREEN);
            int capH = GetSystemMetrics(SM_CYSCREEN);
            if (capW < 16 || capH < 16) return null;
            using var full = new System.Drawing.Bitmap(capW, capH, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = System.Drawing.Graphics.FromImage(full))
                g.CopyFromScreen(0, 0, 0, 0, new System.Drawing.Size(capW, capH), System.Drawing.CopyPixelOperation.SourceCopy);
            double scale = Math.Min(1.0, (double)maxW / capW);
            int w = Math.Max(16, (int)Math.Round(capW * scale));
            int h = Math.Max(16, (int)Math.Round(capH * scale));
            using var small = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g2 = System.Drawing.Graphics.FromImage(small))
            {
                g2.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g2.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighSpeed;
                g2.DrawImage(full, 0, 0, w, h);
            }
            using var ms = new MemoryStream();
            var codec = Array.Find(System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders(),
                c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
            if (codec != null)
            {
                var enc = new System.Drawing.Imaging.EncoderParameters(1);
                enc.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                small.Save(ms, codec, enc);
            }
            else small.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
            double cx = -1, cy = -1;
            if (GetCursorPos(out var pt))
            {
                cx = Math.Clamp((double)pt.X / capW, 0, 1);
                cy = Math.Clamp((double)pt.Y / capH, 0, 1);
            }
            return (ms.ToArray(), w, h, cx, cy);
        }
        catch
        {
            return null;
        }
    }

    // ── 输入注入 ────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public MOUSEINPUT mi;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private static readonly int InputSize = Marshal.SizeOf<INPUT>();

    private static void SendMouse(uint flags, int dx, int dy, int data)
    {
        var inp = new INPUT
        {
            type = 0,
            mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = unchecked((uint)data), dwFlags = flags, time = 0, dwExtraInfo = IntPtr.Zero }
        };
        SendInput(1, new[] { inp }, InputSize);
    }

    private static void SendKey(ushort vk, bool down)
    {
        var inp = new INPUT
        {
            type = 1,
            ki = new KEYBDINPUT { wVk = vk, wScan = 0, dwFlags = down ? 0u : KEYEVENTF_KEYUP, time = 0, dwExtraInfo = IntPtr.Zero }
        };
        SendInput(1, new[] { inp }, InputSize);
    }

    private static void SendChar(char ch)
    {
        var down = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE, time = 0, dwExtraInfo = IntPtr.Zero } };
        var up = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP, time = 0, dwExtraInfo = IntPtr.Zero } };
        SendInput(2, new[] { down, up }, InputSize);
    }

    /// <summary>归一化画面坐标（0..1，相对主屏）→ 虚拟桌面绝对坐标（0..65535）。</summary>
    private static (int Ax, int Ay) ToAbsolute(double nx, double ny)
    {
        int capW = Math.Max(1, GetSystemMetrics(SM_CXSCREEN));
        int capH = Math.Max(1, GetSystemMetrics(SM_CYSCREEN));
        double px = Math.Clamp(nx, 0, 1) * capW;
        double py = Math.Clamp(ny, 0, 1) * capH;
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vw <= 1) vw = capW;
        if (vh <= 1) vh = capH;
        int ax = (int)Math.Round((px - vx) * 65535.0 / (vw - 1));
        int ay = (int)Math.Round((py - vy) * 65535.0 / (vh - 1));
        return (Math.Clamp(ax, 0, 65535), Math.Clamp(ay, 0, 65535));
    }

    public static void MoveTo(double nx, double ny)
    {
        var (ax, ay) = ToAbsolute(nx, ny);
        SendMouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, ax, ay, 0);
    }

    /// <summary>
    /// 远端要发键盘事件前调用：如果当前前台窗口正是老师端的「远程协助」小窗，
    /// 把焦点让回本进程最上层的其他窗口（主窗口 / 设置窗等），否则按键会打进小窗里。
    /// </summary>
    private static void EnsureNovaForeground(IntPtr assistHwnd)
    {
        try
        {
            var fg = GetForegroundWindow();
            if (assistHwnd == IntPtr.Zero || fg != assistHwnd) return;
            uint me = (uint)Environment.ProcessId;
            IntPtr target = IntPtr.Zero;
            EnumWindows((h, _) =>
            {
                if (h == assistHwnd || !IsWindowVisible(h) || IsIconic(h)) return true;
                GetWindowThreadProcessId(h, out uint pid);
                if (pid != me) return true;
                target = h;
                return false; // EnumWindows 按 Z 序从上到下，第一个匹配的就是最上层
            }, IntPtr.Zero);
            if (target != IntPtr.Zero) SetForegroundWindow(target);
        }
        catch { /* 注入失败也不影响后续指令 */ }
    }

    /// <summary>执行一条服务端下发的指令（已由服务端校验类型与数值范围）。</summary>
    public static void Execute(JsonElement cmd, IntPtr assistHwnd)
    {
        try
        {
            var t = AssistJson.Str(cmd, "t");
            double x = AssistJson.Dbl(cmd, "x");
            double y = AssistJson.Dbl(cmd, "y");
            switch (t)
            {
                case "m":
                    MoveTo(x, y);
                    break;
                case "md":
                    MoveTo(x, y);
                    SendMouse(AssistJson.Int(cmd, "b") == 1 ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN, 0, 0, 0);
                    break;
                case "mu":
                    MoveTo(x, y);
                    SendMouse(AssistJson.Int(cmd, "b") == 1 ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP, 0, 0, 0);
                    break;
                case "dbl":
                    MoveTo(x, y);
                    SendMouse(MOUSEEVENTF_LEFTDOWN, 0, 0, 0);
                    SendMouse(MOUSEEVENTF_LEFTUP, 0, 0, 0);
                    Thread.Sleep(45);
                    SendMouse(MOUSEEVENTF_LEFTDOWN, 0, 0, 0);
                    SendMouse(MOUSEEVENTF_LEFTUP, 0, 0, 0);
                    break;
                case "wheel":
                    MoveTo(x, y);
                    SendMouse(MOUSEEVENTF_WHEEL, 0, 0, AssistJson.Int(cmd, "d"));
                    break;
                case "key":
                {
                    int vk = AssistJson.Int(cmd, "vk");
                    if (vk <= 0 || vk > 255) break;
                    EnsureNovaForeground(assistHwnd);
                    SendKey((ushort)vk, AssistJson.Int(cmd, "down") != 0);
                    break;
                }
                case "text":
                {
                    var s = AssistJson.Str(cmd, "s");
                    if (s.Length == 0) break;
                    EnsureNovaForeground(assistHwnd);
                    foreach (var ch in s)
                    {
                        if (ch == '\r') continue;
                        if (ch == '\n' || ch == '\t')
                        {
                            var vk = (ushort)(ch == '\n' ? 0x0D : 0x09);
                            SendKey(vk, true);
                            SendKey(vk, false);
                        }
                        else SendChar(ch);
                    }
                    break;
                }
            }
        }
        catch { /* 输入注入失败忽略 */ }
    }
}

/// <summary>
/// 被协助方（老师端）会话：创建房间 → 轮询加入申请/指令 → 连接后定时截屏上传。
/// 所有公开状态变化通过 <see cref="Changed"/> 通知界面刷新。
/// </summary>
public sealed class RemoteAssistHostSession : IDisposable
{
    public string Rid = "", Code = "", HostKey = "";
    public string Status = "idle";   // idle / waiting / pending / connected / closed / error
    public string GuestName = "";
    public string CloseReason = "";
    public string Error = "";
    public DateTime ExpiresAt = DateTime.MinValue;
    public IntPtr AssistHwnd = IntPtr.Zero;

    public event Action? Changed;

    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _frameTimer;
    private readonly List<JsonElement> _cmdQueue = new();
    private bool _busy, _capturing, _executing, _cursorOn;
    private int _cmdSeq, _frameSeq;
    private DateTime _lastOk = DateTime.MinValue;

    /// <summary>连接状态变化时同步虚拟光标（连接显示、断开隐藏）。</summary>
    private void SyncCursor(bool on)
    {
        if (on == _cursorOn) return;
        _cursorOn = on;
        if (on) RemoteAssistInput.BeginSession();
        else RemoteAssistInput.EndSession();
    }

    public RemoteAssistHostSession()
    {
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _pollTimer.Tick += async (_, _) => await PollOnceAsync();
        _frameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _frameTimer.Tick += async (_, _) => await CaptureOnceAsync();
    }

    public TimeSpan Remaining => ExpiresAt > DateTime.Now ? ExpiresAt - DateTime.Now : TimeSpan.Zero;
    public bool Running => Status is "waiting" or "pending" or "connected";

    public async Task<bool> StartAsync(string name)
    {
        Error = "";
        var (ok, err, data) = await RemoteAssistApi.PostAsync("/assist/host", new { name });
        if (!ok)
        {
            Error = RemoteAssistApi.HostErrorText(err);
            Status = "error";
            Changed?.Invoke();
            return false;
        }
        Rid = AssistJson.Str(data, "rid");
        Code = AssistJson.Str(data, "code");
        HostKey = AssistJson.Str(data, "host_key");
        int ttl = AssistJson.Int(data, "ttl_sec", 4 * 3600);
        ExpiresAt = DateTime.Now.AddSeconds(ttl);
        Status = "waiting";
        GuestName = "";
        _cmdSeq = 0;
        _frameSeq = 0;
        _lastOk = DateTime.UtcNow;
        lock (_cmdQueue) _cmdQueue.Clear();
        _pollTimer.Start();
        _frameTimer.Start();
        Changed?.Invoke();
        return true;
    }

    public async Task ApproveAsync(bool allow)
    {
        if (Rid.Length == 0) return;
        var (ok, err, _) = await RemoteAssistApi.PostAsync("/assist/decide",
            new { rid = Rid, host_key = HostKey, allow });
        if (!ok)
        {
            Error = RemoteAssistApi.HostErrorText(err);
            Changed?.Invoke();
            return;
        }
        Error = "";
        Status = allow ? "connected" : "waiting";
        SyncCursor(Status == "connected");
        if (!allow) GuestName = "";
        Changed?.Invoke();
    }

    public async Task CloseAsync(string reason = "closed")
    {
        var rid = Rid;
        var key = HostKey;
        StopTimers();
        SyncCursor(false);
        if (Status != "closed")
        {
            Status = "closed";
            CloseReason = reason;
            Changed?.Invoke();
        }
        Rid = "";
        HostKey = "";
        if (rid.Length > 0 && key.Length > 0)
        {
            try { await RemoteAssistApi.PostAsync("/assist/close", new { rid, key, reason }); } catch { }
        }
    }

    private void StopTimers()
    {
        _pollTimer.Stop();
        _frameTimer.Stop();
        lock (_cmdQueue) _cmdQueue.Clear();
    }

    private void Finish(string status, string reason)
    {
        StopTimers();
        SyncCursor(false);
        Status = status;
        CloseReason = reason;
        Changed?.Invoke();
    }

    private async Task PollOnceAsync()
    {
        if (_busy || !Running || Rid.Length == 0) return;
        _busy = true;
        try
        {
            var (ok, err, data) = await RemoteAssistApi.GetAsync(
                $"/assist/poll?rid={Uri.EscapeDataString(Rid)}&role=host&key={Uri.EscapeDataString(HostKey)}&cmd_seq={_cmdSeq}");
            if (!ok)
            {
                if (err is "room_not_found" or "forbidden")
                {
                    Finish("closed", "closed");
                    return;
                }
                if ((DateTime.UtcNow - _lastOk).TotalSeconds > 20 && Error.Length == 0)
                {
                    Error = "与服务器连接中断，正在重试…";
                    Changed?.Invoke();
                }
                return;
            }
            _lastOk = DateTime.UtcNow;
            var st = AssistJson.Str(data, "status");
            var guest = AssistJson.Str(data, "guest_name");
            int exp = AssistJson.Int(data, "expires_in", -1);
            if (exp >= 0) ExpiresAt = DateTime.Now.AddSeconds(exp);
            var changed = false;
            if (Error.Length > 0 && st.Length > 0) { Error = ""; changed = true; }
            if (st == "rejected") st = "waiting";   // 老师点了拒绝：回到等待新的申请
            if (st.Length > 0 && st != Status)
            {
                Status = st;
                changed = true;
            }
            if (st == "waiting" || st == "pending")
            {
                if (guest != GuestName) { GuestName = guest; changed = true; }
            }
            if (Status == "connected")
            {
                if (guest != GuestName) { GuestName = guest; changed = true; }
                if (data.TryGetProperty("commands", out var cmds) && cmds.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<JsonElement>();
                    foreach (var c in cmds.EnumerateArray())
                    {
                        int seq = AssistJson.Int(c, "seq");
                        if (seq > _cmdSeq)
                        {
                            _cmdSeq = seq;
                            list.Add(c.Clone());
                        }
                    }
                    if (list.Count > 0) EnqueueCommands(list);
                }
            }
            if (Status == "closed")
            {
                Finish("closed", AssistJson.Str(data, "close_reason"));
                return;
            }
            SyncCursor(Status == "connected");
            if (changed) Changed?.Invoke();
        }
        finally
        {
            _busy = false;
        }
    }

    private void EnqueueCommands(List<JsonElement> list)
    {
        lock (_cmdQueue) _cmdQueue.AddRange(list);
        if (_executing) return;
        _executing = true;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    JsonElement? next = null;
                    lock (_cmdQueue)
                    {
                        if (_cmdQueue.Count == 0)
                        {
                            _executing = false;
                            return;
                        }
                        next = _cmdQueue[0];
                        _cmdQueue.RemoveAt(0);
                    }
                    if (next is { } cmd)
                    {
                        try
                        {
                            var app = Application.Current;
                            // BeginInvoke 不阻塞：点开模态对话框（如「设置」ShowDialog）时，
                            // 后续指令仍能在模态窗的嵌套消息循环里继续按顺序执行；
                            // Dispatcher 队列 FIFO 保证按下/抬起/文字的先后顺序不乱。
                            app?.Dispatcher.BeginInvoke(DispatcherPriority.Input,
                                new Action(() => RemoteAssistInput.Execute(cmd)));
                        }
                        catch { /* 应用退出 / 窗口已关：忽略这条指令 */ }
                    }
                    await Task.Yield();
                }
            }
            catch
            {
                lock (_cmdQueue) { _executing = false; }
            }
        });
    }

    private async Task CaptureOnceAsync()
    {
        if (_capturing || Status != "connected" || Rid.Length == 0) return;
        if (DateTime.Now >= ExpiresAt) return;
        _capturing = true;
        try
        {
            var cap = await Task.Run(() => RemoteScreen.Capture());
            if (cap is { } c && Status == "connected" && Rid.Length > 0)
            {
                int seq = ++_frameSeq;
                // 远端光标位置：优先报虚拟光标（画面上画出的那个），没有虚拟光标时退回真实光标
                double cx = c.Cx, cy = c.Cy;
                if (RemoteAssistInput.TryGetCursorNormalized(out var vx, out var vy))
                {
                    cx = vx;
                    cy = vy;
                }
                await RemoteAssistApi.PostAsync("/assist/frame", new
                {
                    rid = Rid,
                    host_key = HostKey,
                    seq,
                    w = c.W,
                    h = c.H,
                    cx = Math.Round(cx, 4),
                    cy = Math.Round(cy, 4),
                    b64 = Convert.ToBase64String(c.Jpeg),
                });
            }
        }
        catch { /* 单帧失败不中断会话 */ }
        finally
        {
            _capturing = false;
        }
    }

    public void Dispose()
    {
        _pollTimer.Stop();
        _frameTimer.Stop();
    }
}

/// <summary>协助方（设计者端）会话：输入协助码加入 → 轮询画面 → 下发鼠标 / 键盘指令。</summary>
public sealed class RemoteAssistGuestSession : IDisposable
{
    public string Rid = "", GuestKey = "", HostName = "";
    public string Status = "idle";   // idle / pending / connected / rejected / closed
    public string Error = "";
    public string CloseReason = "";
    public DateTime ExpiresAt = DateTime.MinValue;
    public bool HostOnline { get; private set; }
    public AssistFrame? LastFrame { get; private set; }

    public event Action? Changed;

    private readonly DispatcherTimer _pollTimer;
    private readonly Queue<Dictionary<string, object?>> _cmdQueue = new();
    private bool _busy, _pumping;
    private int _frameSeq;
    private DateTime _lastOk = DateTime.MinValue;

    public RemoteAssistGuestSession()
    {
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _pollTimer.Tick += async (_, _) => await PollOnceAsync();
    }

    public TimeSpan Remaining => ExpiresAt > DateTime.Now ? ExpiresAt - DateTime.Now : TimeSpan.Zero;
    public bool Connected => Status == "connected";
    public bool Running => Status is "pending" or "connected";

    public async Task<bool> JoinAsync(string code, string name)
    {
        Error = "";
        var (ok, err, data) = await RemoteAssistApi.PostAsync("/assist/join", new { code = code.Trim(), name });
        if (!ok)
        {
            Error = RemoteAssistApi.HostErrorText(err);
            Changed?.Invoke();
            return false;
        }
        Rid = AssistJson.Str(data, "rid");
        GuestKey = AssistJson.Str(data, "guest_key");
        HostName = AssistJson.Str(data, "host_name");
        int exp = AssistJson.Int(data, "expires_in", 4 * 3600);
        ExpiresAt = DateTime.Now.AddSeconds(exp);
        Status = "pending";
        HostOnline = true;
        LastFrame = null;
        _frameSeq = 0;
        _lastOk = DateTime.UtcNow;
        lock (_cmdQueue) _cmdQueue.Clear();
        _pollTimer.Start();
        Changed?.Invoke();
        return true;
    }

    public void SendCommand(Dictionary<string, object?> cmd)
    {
        if (Status != "connected" || Rid.Length == 0) return;
        lock (_cmdQueue)
        {
            if (_cmdQueue.Count >= 200) return;   // 网络卡时丢新指令，避免越积越滞后
            _cmdQueue.Enqueue(cmd);
        }
        if (!_pumping)
        {
            _pumping = true;
            _ = PumpCommandsAsync();
        }
    }

    private async Task PumpCommandsAsync()
    {
        try
        {
            while (true)
            {
                Dictionary<string, object?>? cmd;
                lock (_cmdQueue)
                {
                    if (_cmdQueue.Count == 0)
                    {
                        _pumping = false;
                        return;
                    }
                    cmd = _cmdQueue.Dequeue();
                }
                if (Status != "connected" || Rid.Length == 0) continue;
                var (ok, _, _) = await RemoteAssistApi.PostAsync("/assist/cmd",
                    new { rid = Rid, guest_key = GuestKey, cmd });
                if (!ok && Status != "connected")
                {
                    lock (_cmdQueue) _cmdQueue.Clear();
                }
            }
        }
        catch
        {
            lock (_cmdQueue) _pumping = false;
        }
    }

    public async Task CloseAsync(string reason = "closed")
    {
        var rid = Rid;
        var key = GuestKey;
        StopTimer();
        if (Status != "closed")
        {
            Status = "closed";
            CloseReason = reason;
            Changed?.Invoke();
        }
        Rid = "";
        GuestKey = "";
        if (rid.Length > 0 && key.Length > 0)
        {
            try { await RemoteAssistApi.PostAsync("/assist/close", new { rid, key, reason }); } catch { }
        }
    }

    private void StopTimer()
    {
        _pollTimer.Stop();
        lock (_cmdQueue) _cmdQueue.Clear();
    }

    private void Finish(string status, string reason)
    {
        StopTimer();
        Status = status;
        CloseReason = reason;
        Changed?.Invoke();
    }

    private async Task PollOnceAsync()
    {
        if (_busy || !Running || Rid.Length == 0) return;
        _busy = true;
        try
        {
            var (ok, err, data) = await RemoteAssistApi.GetAsync(
                $"/assist/poll?rid={Uri.EscapeDataString(Rid)}&role=guest&key={Uri.EscapeDataString(GuestKey)}&frame_seq={_frameSeq}");
            if (!ok)
            {
                if (err is "room_not_found" or "forbidden")
                {
                    Finish("closed", "closed");
                    return;
                }
                if ((DateTime.UtcNow - _lastOk).TotalSeconds > 20 && Error.Length == 0)
                {
                    Error = "与服务器连接中断，正在重试…";
                    Changed?.Invoke();
                }
                return;
            }
            _lastOk = DateTime.UtcNow;
            var changed = false;
            if (Error.Length > 0) { Error = ""; changed = true; }
            var st = AssistJson.Str(data, "status");
            int exp = AssistJson.Int(data, "expires_in", -1);
            if (exp >= 0) ExpiresAt = DateTime.Now.AddSeconds(exp);
            var hn = AssistJson.Str(data, "host_name");
            if (hn.Length > 0 && hn != HostName) { HostName = hn; changed = true; }
            var online = AssistJson.Bool(data, "host_online", true);
            if (online != HostOnline) { HostOnline = online; changed = true; }
            if (st.Length > 0 && st != Status && st is "pending" or "connected" or "rejected" or "closed")
            {
                Status = st;
                changed = true;
            }
            if (Status == "connected" && data.TryGetProperty("frame", out var fr) && fr.ValueKind == JsonValueKind.Object)
            {
                var seq = AssistJson.Int(fr, "seq");
                var b64 = AssistJson.Str(fr, "b64");
                if (seq > _frameSeq && b64.Length > 0)
                {
                    try
                    {
                        var bytes = Convert.FromBase64String(b64);
                        _frameSeq = seq;
                        LastFrame = new AssistFrame(
                            seq,
                            Math.Max(1, AssistJson.Int(fr, "w", 1280)),
                            Math.Max(1, AssistJson.Int(fr, "h", 720)),
                            AssistJson.Dbl(fr, "cx", -1),
                            AssistJson.Dbl(fr, "cy", -1),
                            bytes);
                        changed = true;
                    }
                    catch { /* 坏帧跳过，等下一帧 */ }
                }
            }
            if (Status is "rejected" or "closed")
            {
                Finish(Status, AssistJson.Str(data, "close_reason"));
                return;
            }
            if (changed) Changed?.Invoke();
        }
        finally
        {
            _busy = false;
        }
    }

    public void Dispose()
    {
        _pollTimer.Stop();
    }
}
