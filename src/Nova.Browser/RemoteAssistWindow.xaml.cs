using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 远程协助窗口：
/// - 「请求协助」：老师端生成 6 位协助码，对方加入后由老师点「允许」；连接后收成置顶小窗，随时可点「断开远程协助」。
/// - 「协助他人」：设计者端输入协助码，对方允许后显示对方屏幕画面，鼠标 / 键盘操作直接转发到对方电脑。
/// 会话默认最长 4 小时，任意一方可随时断开。
/// </summary>
public partial class RemoteAssistWindow : Window
{
    /// <summary>当前打开的协助窗口（再次点菜单时激活它而不是再开一个）。</summary>
    public static RemoteAssistWindow? Current { get; private set; }

    // 会话不随窗口关闭而结束（关窗 ≠ 挂断）：只有双方任一方点「断开」才真正结束。
    // 会话由静态字段保活，重新打开窗口时自动接回当前状态。
    private static RemoteAssistHostSession? _sharedHost;
    private static RemoteAssistGuestSession? _sharedGuest;

    private RemoteAssistHostSession? _host;
    private RemoteAssistGuestSession? _guest;
    private bool _hostCompact;
    private bool _switchingMode;
    private int _shownFrameSeq;
    private DateTime _lastMoveSent = DateTime.MinValue;
    private readonly HashSet<int> _keysDown = new();
    private bool _leftDown, _rightDown, _suppressLeftUp;
    private readonly DispatcherTimer _uiTimer;
    private bool _guestEntered;

    public RemoteAssistWindow()
    {
        InitializeComponent();
        Current = this;
        _host = _sharedHost;
        _guest = _sharedGuest;
        if (_host != null) _host.Changed += OnHostChanged;
        if (_guest != null) _guest.Changed += OnGuestChanged;
        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiTimer.Tick += (_, _) => RefreshCountdown();

        Loaded += (_, _) =>
        {
            PreviewKeyDown += OnPreviewKeyDown;
            PreviewKeyUp += OnPreviewKeyUp;
            PreviewTextInput += OnPreviewTextInput;
            TopStatusText.Text = CampusAuth.Shared.IsLoggedIn
                ? "已登录：" + (string.IsNullOrWhiteSpace(CampusAuth.Shared.RealName) ? CampusAuth.Shared.Phone : CampusAuth.Shared.RealName)
                : "未登录校园账号（需先登录才能远程协助）";
            var hwnd = new WindowInteropHelper(this).Handle;
            RemoteAssistInput.SetExcludeHwnd(hwnd);
            if (_host != null) _host.AssistHwnd = hwnd;
            if (_guest?.Running == true)
            {
                SetMode(true);
                OnGuestChanged();
            }
            else if (_host?.Running == true)
            {
                SetMode(false);
                OnHostChanged();
            }
            else
            {
                SetMode(false);
            }
            _uiTimer.Start();
        };
        Closed += (_, _) =>
        {
            _uiTimer.Stop();
            if (Current == this) Current = null;
            // 关窗 ≠ 挂断：会话继续在后台运行（被控端继续被控制、协助端继续在线），
            // 只有任一方主动点「断开」才结束；重新打开「远程协助」会自动接回当前状态。
            if (_host != null) _host.Changed -= OnHostChanged;
            if (_guest != null) _guest.Changed -= OnGuestChanged;
            RemoteAssistInput.SetExcludeHwnd(IntPtr.Zero);
        };
        GuestCodeBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { GuestJoinBtn_Click(GuestJoinBtn, new RoutedEventArgs()); e.Handled = true; }
        };
    }

    private static string MyName()
    {
        var n = CampusAuth.Shared.RealName;
        return string.IsNullOrWhiteSpace(n) ? Environment.UserName : n;
    }

    // ── 模式切换 ────────────────────────────────────────────────────

    private void ModeHostBtn_Click(object sender, RoutedEventArgs e) => SetMode(false);
    private void ModeGuestBtn_Click(object sender, RoutedEventArgs e) => SetMode(true);

    private void SetMode(bool guest)
    {
        if (_switchingMode) return;
        if (guest && _host?.Running == true)
        {
            TopStatusText.Text = "正在等待/进行协助，先断开当前协助再切换";
            return;
        }
        if (!guest && _guest?.Running == true)
        {
            TopStatusText.Text = "正在协助他人，先断开当前连接再切换";
            return;
        }
        _switchingMode = true;
        try
        {
            HostBorder.Visibility = guest ? Visibility.Collapsed : Visibility.Visible;
            GuestPanel.Visibility = guest ? Visibility.Visible : Visibility.Collapsed;
            ModeHostBtn.IsEnabled = guest;
            ModeGuestBtn.IsEnabled = !guest;
            if (guest)
            {
                GuestJoinPanel.Visibility = Visibility.Visible;
                GuestViewPanel.Visibility = Visibility.Collapsed;
                GuestCodeBox.Focus();
            }
        }
        finally
        {
            _switchingMode = false;
        }
    }

    // ── 被协助方（老师端）────────────────────────────────────────────

    private async void HostStartBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            HostIntroError.Text = RemoteAssistApi.HostErrorText("not_logged_in");
            return;
        }
        HostStartBtn.IsEnabled = false;
        HostIntroError.Text = "";
        _host ??= _sharedHost;
        if (_host == null)
        {
            _host = new RemoteAssistHostSession();
            _sharedHost = _host;
        }
        _host.Changed -= OnHostChanged;
        _host.Changed += OnHostChanged;
        _host.AssistHwnd = new WindowInteropHelper(this).Handle;
        var ok = await _host.StartAsync(MyName());
        HostStartBtn.IsEnabled = true;
        if (!ok) HostIntroError.Text = _host.Error;
    }

    private void HostCopyCode_Click(object sender, RoutedEventArgs e)
    {
        if (_host?.Code is not { Length: > 0 } code) return;
        try { Clipboard.SetText(code); } catch { /* 剪贴板被占用时忽略 */ }
    }

    private async void HostAllow_Click(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        HostAllowBtn.IsEnabled = false;
        HostRejectBtn.IsEnabled = false;
        await _host.ApproveAsync(true);
        HostAllowBtn.IsEnabled = true;
        HostRejectBtn.IsEnabled = true;
    }

    private async void HostReject_Click(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        HostAllowBtn.IsEnabled = false;
        HostRejectBtn.IsEnabled = false;
        await _host.ApproveAsync(false);
        HostAllowBtn.IsEnabled = true;
        HostRejectBtn.IsEnabled = true;
    }

    private async void HostStop_Click(object sender, RoutedEventArgs e)
    {
        if (_host != null) await _host.CloseAsync("host_stop");
        ShowHostIdle();
        HostIntroError.Text = "已结束本次协助";
    }

    private void OnHostChanged()
    {
        var h = _host;
        if (h == null) return;
        switch (h.Status)
        {
            case "waiting":
                RestoreWindow();
                HostIntroPanel.Visibility = Visibility.Collapsed;
                HostConnectedPanel.Visibility = Visibility.Collapsed;
                HostCodePanel.Visibility = Visibility.Visible;
                HostCodeText.Text = h.Code;
                HostJoinPanel.Visibility = Visibility.Collapsed;
                HostStopBtn.Content = "结束协助";
                HostStatusText.Text = h.Error.Length > 0
                    ? h.Error
                    : $"等待对方输入协助码…（有效期至 {h.ExpiresAt:HH:mm}，单次最长 4 小时）";
                break;
            case "pending":
                HostIntroPanel.Visibility = Visibility.Collapsed;
                HostConnectedPanel.Visibility = Visibility.Collapsed;
                HostCodePanel.Visibility = Visibility.Visible;
                HostCodeText.Text = h.Code;
                HostJoinPanel.Visibility = Visibility.Visible;
                HostStatusText.Text = "有老师申请协助你，请确认：";
                HostJoinText.Text = $"「{h.GuestName}」请求协助你（对方将能看到你的屏幕并操作鼠标键盘）";
                break;
            case "connected":
                EnterHostCompact(h);
                break;
            case "closed":
                ShowHostIdle();
                HostIntroError.Text = h.CloseReason switch
                {
                    "expired" => "协助已到期（单次最长 4 小时），已自动断开",
                    "host_stop" => "已结束本次协助",
                    "" => "",
                    _ => "远程协助已断开",
                };
                break;
            case "error":
                ShowHostIdle();
                HostIntroError.Text = h.Error;
                break;
            default:
                break;
        }
    }

    private void ShowHostIdle()
    {
        RestoreWindow();
        HostIntroPanel.Visibility = Visibility.Visible;
        HostCodePanel.Visibility = Visibility.Collapsed;
        HostConnectedPanel.Visibility = Visibility.Collapsed;
        HostIntroError.Text = "";
    }

    private void EnterHostCompact(RemoteAssistHostSession h)
    {
        HostIntroPanel.Visibility = Visibility.Collapsed;
        HostCodePanel.Visibility = Visibility.Collapsed;
        HostConnectedPanel.Visibility = Visibility.Visible;
        HostConnectedTitle.Text = $"被远程协助中 · {h.GuestName}";
        HostConnectedSub.Text = $"剩余 {FormatRemain(h.Remaining)} · 对方正在操作你的电脑";
        if (_hostCompact) return;
        _hostCompact = true;
        MinWidth = 0;
        MinHeight = 0;
        Topmost = true;
        TopBar.Visibility = Visibility.Collapsed;
        RootGrid.Margin = new Thickness(10);
        HostBorder.Padding = new Thickness(12);
        HostBorder.BorderThickness = new Thickness(0);
        Width = 360;
        Height = 165;
        var wa = SystemParameters.WorkArea;
        Left = Math.Max(wa.Left, wa.Right - Width - 16);
        Top = wa.Top + 16;
        Activate();
    }

    private void RestoreWindow()
    {
        if (!_hostCompact) return;
        _hostCompact = false;
        Topmost = false;
        TopBar.Visibility = Visibility.Visible;
        RootGrid.Margin = new Thickness(16);
        HostBorder.Padding = new Thickness(24);
        HostBorder.BorderThickness = new Thickness(1);
        MinWidth = 760;
        MinHeight = 520;
        Width = 1060;
        Height = 720;
        var wa = SystemParameters.WorkArea;
        Left = Math.Max(wa.Left, Math.Min(Left, wa.Right - Width - 8));
        Top = Math.Max(wa.Top, Math.Min(Top, wa.Bottom - Height - 8));
    }

    // ── 协助方（设计者端）────────────────────────────────────────────

    private async void GuestJoinBtn_Click(object sender, RoutedEventArgs e)
    {
        var code = (GuestCodeBox.Text ?? "").Trim();
        if (code.Length != 6)
        {
            GuestJoinStatus.Text = "请输入 6 位数字协助码";
            return;
        }
        foreach (var ch in code)
        {
            if (ch < '0' || ch > '9') { GuestJoinStatus.Text = "协助码是 6 位数字"; return; }
        }
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            GuestJoinStatus.Text = RemoteAssistApi.HostErrorText("not_logged_in");
            return;
        }
        GuestJoinBtn.IsEnabled = false;
        GuestJoinStatus.Text = "";
        _guest ??= _sharedGuest;
        if (_guest == null)
        {
            _guest = new RemoteAssistGuestSession();
            _sharedGuest = _guest;
        }
        _guest.Changed -= OnGuestChanged;
        _guest.Changed += OnGuestChanged;
        _shownFrameSeq = 0;
        _guestEntered = false;
        ViewerImage.Source = null;
        ViewerPlaceholder.Visibility = Visibility.Visible;
        CursorDot.Visibility = Visibility.Collapsed;
        var ok = await _guest.JoinAsync(code, MyName());
        GuestJoinBtn.IsEnabled = true;
        if (!ok)
        {
            GuestJoinStatus.Text = _guest.Error;
            return;
        }
        GuestJoinPanel.Visibility = Visibility.Visible;
        GuestViewPanel.Visibility = Visibility.Collapsed;
        GuestJoinStatus.Text = "已提交申请，等待对方点「允许」…";
    }

    private async void GuestStop_Click(object sender, RoutedEventArgs e)
    {
        if (_guest != null) await _guest.CloseAsync("guest_stop");
    }

    private void OnGuestChanged()
    {
        var g = _guest;
        if (g == null) return;
        switch (g.Status)
        {
            case "pending":
                GuestJoinPanel.Visibility = Visibility.Visible;
                GuestViewPanel.Visibility = Visibility.Collapsed;
                GuestJoinStatus.Text = g.Error.Length > 0 ? g.Error : "已提交申请，等待对方点「允许」…";
                break;
            case "connected":
                GuestJoinPanel.Visibility = Visibility.Collapsed;
                GuestViewPanel.Visibility = Visibility.Visible;
                TopStatusText.Text = "正在协助：" + g.HostName;
                if (!_guestEntered)
                {
                    _guestEntered = true;
                    _keysDown.Clear();
                    Dispatcher.BeginInvoke(new Action(() => ViewerImage.Focus()), DispatcherPriority.Input);
                }
                if (g.LastFrame is { } f && f.Seq != _shownFrameSeq) ShowFrame(f);
                UpdateGuestStatus();
                break;
            case "rejected":
                _guestEntered = false;
                TopStatusText.Text = "";
                GuestJoinPanel.Visibility = Visibility.Visible;
                GuestViewPanel.Visibility = Visibility.Collapsed;
                GuestJoinStatus.Text = "对方拒绝了这次协助";
                break;
            case "closed":
                _guestEntered = false;
                TopStatusText.Text = "";
                GuestJoinPanel.Visibility = Visibility.Visible;
                GuestViewPanel.Visibility = Visibility.Collapsed;
                GuestJoinStatus.Text = g.CloseReason switch
                {
                    "expired" => "协助已到期（单次最长 4 小时），已断开",
                    "host_stop" => "对方已断开协助",
                    "window_closed" => "连接已断开",
                    "" => "连接已断开",
                    _ => "连接已断开",
                };
                break;
            case "error":
                _guestEntered = false;
                GuestJoinStatus.Text = g.Error;
                break;
            default:
                break;
        }
    }

    private void UpdateGuestStatus()
    {
        var g = _guest;
        if (g == null) return;
        var text = $"正在协助：{g.HostName} · 剩余 {FormatRemain(g.Remaining)}";
        if (!g.HostOnline) text += " · 对方暂时离线，等待重连…";
        if (g.Error.Length > 0) text += " · " + g.Error;
        GuestStatusText.Text = text;
    }

    private void ShowFrame(AssistFrame f)
    {
        try
        {
            var bmp = new BitmapImage();
            using (var ms = new MemoryStream(f.Jpeg))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
            }
            ViewerImage.Source = bmp;
            ViewerPlaceholder.Visibility = Visibility.Collapsed;
            _shownFrameSeq = f.Seq;
            UpdateCursorDot(f);
        }
        catch { /* 坏帧忽略，等下一帧 */ }
    }

    private (double Ox, double Oy, double Dw, double Dh) DisplayRect(AssistFrame f)
    {
        var cw = ViewerHost.ActualWidth;
        var ch = ViewerHost.ActualHeight;
        if (cw <= 0 || ch <= 0 || f.W <= 0 || f.H <= 0) return (0, 0, 0, 0);
        var scale = Math.Min(cw / f.W, ch / f.H);
        var dw = f.W * scale;
        var dh = f.H * scale;
        return ((cw - dw) / 2, (ch - dh) / 2, dw, dh);
    }

    private void UpdateCursorDot(AssistFrame f)
    {
        if (f.Cx < 0 || f.Cy < 0) { CursorDot.Visibility = Visibility.Collapsed; return; }
        var (ox, oy, dw, dh) = DisplayRect(f);
        if (dw <= 0 || dh <= 0) { CursorDot.Visibility = Visibility.Collapsed; return; }
        CursorDot.Visibility = Visibility.Visible;
        Canvas.SetLeft(CursorDot, ox + f.Cx * dw - CursorDot.Width / 2);
        Canvas.SetTop(CursorDot, oy + f.Cy * dh - CursorDot.Height / 2);
    }

    private bool TryNorm(Point p, out double nx, out double ny)
    {
        nx = ny = 0;
        var f = _guest?.LastFrame;
        if (f == null || _guest?.Connected != true) return false;
        var (ox, oy, dw, dh) = DisplayRect(f);
        if (dw <= 0 || dh <= 0) return false;
        var x = p.X - ox;
        var y = p.Y - oy;
        if (x < 0 || x > dw || y < 0 || y > dh) return false;
        nx = Math.Clamp(x / dw, 0, 1);
        ny = Math.Clamp(y / dh, 0, 1);
        return true;
    }

    private void SendCmd(Dictionary<string, object?> cmd) => _guest?.SendCommand(cmd);

    private void ViewerImage_MouseMove(object sender, MouseEventArgs e)
    {
        if (_guest?.Connected != true) return;
        if (!TryNorm(e.GetPosition(ViewerImage), out var nx, out var ny)) return;
        if ((DateTime.UtcNow - _lastMoveSent).TotalMilliseconds < 30) return;
        _lastMoveSent = DateTime.UtcNow;
        SendCmd(new Dictionary<string, object?> { ["t"] = "m", ["x"] = nx, ["y"] = ny });
    }

    private void ViewerImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_guest?.Connected != true) return;
        ViewerImage.Focus();
        if (!TryNorm(e.GetPosition(ViewerImage), out var nx, out var ny)) return;
        if (e.ClickCount >= 2)
        {
            _suppressLeftUp = true;
            _leftDown = false;
            SendCmd(new Dictionary<string, object?> { ["t"] = "dbl", ["x"] = nx, ["y"] = ny, ["b"] = 0 });
            e.Handled = true;
            return;
        }
        _leftDown = true;
        ViewerImage.CaptureMouse();
        SendCmd(new Dictionary<string, object?> { ["t"] = "md", ["x"] = nx, ["y"] = ny, ["b"] = 0 });
        e.Handled = true;
    }

    private void ViewerImage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_suppressLeftUp)
        {
            _suppressLeftUp = false;
            _leftDown = false;
            e.Handled = true;
            return;
        }
        if (!_leftDown) return;
        _leftDown = false;
        if (ViewerImage.IsMouseCaptured) ViewerImage.ReleaseMouseCapture();
        if (_guest?.Connected != true) return;
        if (!TryNorm(e.GetPosition(ViewerImage), out var nx, out var ny)) return;
        SendCmd(new Dictionary<string, object?> { ["t"] = "mu", ["x"] = nx, ["y"] = ny, ["b"] = 0 });
        e.Handled = true;
    }

    private void ViewerImage_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_guest?.Connected != true) return;
        ViewerImage.Focus();
        if (!TryNorm(e.GetPosition(ViewerImage), out var nx, out var ny)) return;
        _rightDown = true;
        ViewerImage.CaptureMouse();
        SendCmd(new Dictionary<string, object?> { ["t"] = "md", ["x"] = nx, ["y"] = ny, ["b"] = 1 });
        e.Handled = true;
    }

    private void ViewerImage_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_rightDown) return;
        _rightDown = false;
        if (ViewerImage.IsMouseCaptured) ViewerImage.ReleaseMouseCapture();
        if (_guest?.Connected != true) return;
        if (!TryNorm(e.GetPosition(ViewerImage), out var nx, out var ny)) return;
        SendCmd(new Dictionary<string, object?> { ["t"] = "mu", ["x"] = nx, ["y"] = ny, ["b"] = 1 });
        e.Handled = true;
    }

    private void ViewerImage_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _leftDown = false;
        _rightDown = false;
        _suppressLeftUp = false;
    }

    private void ViewerImage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_guest?.Connected != true) return;
        if (!TryNorm(e.GetPosition(ViewerImage), out var nx, out var ny)) return;
        SendCmd(new Dictionary<string, object?> { ["t"] = "wheel", ["x"] = nx, ["y"] = ny, ["d"] = e.Delta });
        e.Handled = true;
    }

    // ── 键盘转发 ────────────────────────────────────────────────────

    private static bool IsModifierKey(Key k) =>
        k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    private static bool IsSpecialKey(Key k) =>
        k is Key.Up or Key.Down or Key.Left or Key.Right or Key.Enter or Key.Escape or Key.Tab or Key.Back
            or Key.Delete or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Insert
            or (>= Key.F1 and <= Key.F24);

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_guest?.Connected != true || !GuestViewPanel.IsVisible) return;
        if (Keyboard.FocusedElement is TextBox) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.ImeProcessed) return;
        var vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0) return;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        var special = IsSpecialKey(key);
        var modifier = IsModifierKey(key);
        if (!special && !ctrl && !modifier) return;   // 普通字符交给 TextInput（支持中文输入法）
        if (_keysDown.Add(vk))
            SendCmd(new Dictionary<string, object?> { ["t"] = "key", ["vk"] = vk, ["down"] = 1 });
        if (special || ctrl || modifier) e.Handled = true;
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (!GuestViewPanel.IsVisible) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0) return;
        if (_keysDown.Remove(vk))
            SendCmd(new Dictionary<string, object?> { ["t"] = "key", ["vk"] = vk, ["down"] = 0 });
    }

    private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_guest?.Connected != true || !GuestViewPanel.IsVisible) return;
        if (Keyboard.FocusedElement is TextBox) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) return;
        var s = e.Text;
        if (string.IsNullOrEmpty(s)) return;
        SendCmd(new Dictionary<string, object?> { ["t"] = "text", ["s"] = s });
    }

    // ── 倒计时刷新 ──────────────────────────────────────────────────

    private void RefreshCountdown()
    {
        if (_hostCompact && _host is { Status: "connected" } h)
        {
            HostConnectedSub.Text = $"剩余 {FormatRemain(h.Remaining)} · 对方正在操作你的电脑";
        }
        if (_guest?.Connected == true) UpdateGuestStatus();
    }

    private static string FormatRemain(TimeSpan t)
    {
        if (t <= TimeSpan.Zero) return "0:00";
        var h = (int)t.TotalHours;
        return h > 0 ? $"{h}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }
}
