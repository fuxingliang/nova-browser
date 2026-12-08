using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using QRCoder;

namespace Nova.Browser;

/// <summary>
/// 校园账号登录/激活窗口：三个页签（登录、首次激活、扫码登录）。
/// 成功后 DialogResult = true，调用方随即刷新授权状态。
/// 服务器地址不在此页展示/编辑（避免泄露与误改），统一在「设置 → 校园账号」中配置。
/// </summary>
public partial class LoginWindow : Window
{
    private readonly CampusAuth _auth;

    /// <summary>是否从「切换账号」进入：此时账号已登录，扫码成功后直接替换当前账号，无需先退出。</summary>
    private readonly bool _switchAccount;

    /// <summary>扫码登录的轮询取消源：切走页签 / 关窗时立刻停，不留下后台循环。</summary>
    private CancellationTokenSource? _qrCts;

    /// <summary>用指定窗口的校园账号会话登录/激活（私密窗口传入各自的独立会话）。</summary>
    /// <param name="switchAccount">已登录账号的「切换账号」入口：文案改为扫码优先，并滚到二维码。</param>
    public LoginWindow(CampusAuth auth, bool switchAccount = false)
    {
        InitializeComponent();
        _auth = auth;
        _switchAccount = switchAccount;
        LoginPhoneBox.Text = AppSettings.CampusPhone ?? "";
        ActPhoneBox.Text = AppSettings.CampusPhone ?? "";
        if (switchAccount)
        {
            Title = "切换账号";
            IntroText.Text = "用手机扫描下方二维码即可切换账号，当前账号不用先退出；也可以在下方用另一账号的手机号和密码登录。";
        }
        // 铺满 Owner 并把浏览器内容整体压暗，让本对话框成为视觉焦点
        SourceInitialized += (_, _) => ModalOverlay.Attach(this);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        var phone = (LoginPhoneBox.Text ?? "").Trim();
        var pwd = LoginPasswordBox.Password;
        if (phone.Length == 0 || pwd.Length == 0) { StatusText.Text = "请填写手机号与密码。"; return; }
        SetBusy(true, "正在登录…");
        var (ok, err) = await _auth.LoginAsync(phone, pwd);
        SetBusy(false, "");
        if (!ok) { StatusText.Text = CampusAuth.ErrorText(err); return; }
        DialogResult = true;
    }

    private async void Activate_Click(object sender, RoutedEventArgs e)
    {
        var phone = (ActPhoneBox.Text ?? "").Trim();
        var name = (ActNameBox.Text ?? "").Trim();
        var code = (ActCodeBox.Text ?? "").Trim();
        var pwd = ActPasswordBox.Password;
        var pwd2 = ActPassword2Box.Password;
        if (phone.Length == 0 || name.Length == 0 || code.Length == 0 || pwd.Length == 0)
        {
            StatusText.Text = "请完整填写手机号、姓名、授权码与密码。"; return;
        }
        if (pwd != pwd2) { StatusText.Text = "两次输入的密码不一致。"; return; }
        SetBusy(true, "正在激活…");
        var (ok, err, ordinal, total) = await _auth.ActivateAsync(phone, pwd, code, name);
        SetBusy(false, "");
        if (!ok) { StatusText.Text = CampusAuth.ErrorText(err); return; }
        // 注册成功：先给新老师一个欢迎弹窗（第 N 位 + 总人数 + 祝福），再关闭登录窗口
        new WelcomeWindow(name, ordinal, total) { Owner = this }.ShowDialog();
        DialogResult = true;
    }

    // ── 扫码登录 ────────────────────────────────────────────────────

    /// <summary>二维码是否已可轮询（窗口加载完成前不启动）。</summary>
    private bool _ready;

    /// <summary>
    /// 扫码登录：二维码就放在「登录」页签里（密码表单下方）。
    /// 只在「登录」页签可见时轮询；切到「激活」或关窗立即停。
    /// </summary>
    private async void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        if (Tabs is null || LoginTab is null) return;
        if (!ReferenceEquals(Tabs.SelectedItem, LoginTab)) { StopQr(); return; }
        await StartQrLoginAsync();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _ready = true;
        if (Tabs is not null && ReferenceEquals(Tabs.SelectedItem, LoginTab))
            await StartQrLoginAsync();
        // 切换账号：把二维码滚进视野，让「扫码」成为第一眼看到的主操作
        if (_switchAccount)
            _ = Dispatcher.BeginInvoke(new Action(() => QrBox.BringIntoView()),
                System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void QrRefresh_Click(object sender, RoutedEventArgs e) => _ = StartQrLoginAsync();

    protected override void OnClosed(EventArgs e)
    {
        StopQr();
        base.OnClosed(e);
    }

    private void StopQr()
    {
        try { _qrCts?.Cancel(); } catch { /* 忽略 */ }
        _qrCts?.Dispose();
        _qrCts = null;
    }

    /// <summary>开一张新码并持续轮询；手机确认后直接 DialogResult = true。</summary>
    private async Task StartQrLoginAsync()
    {
        if (_auth is null) return;
        StopQr();
        var cts = new CancellationTokenSource();
        _qrCts = cts;

        QrImage.Source = null;
        QrStatus.Text = "正在生成二维码…";
        QrRefreshButton.IsEnabled = false;

        try
        {
            var (ok, err, key, poll, url, sec) = await _auth.CreateQrLoginAsync(cts.Token);
            if (cts.IsCancellationRequested) return;
            if (!ok || url.Length == 0)
            {
                QrStatus.Text = CampusAuth.ErrorText(err);
                return;
            }

            // 按显示尺寸生成（模块整数像素、不缩放），并用 L 级纠错让模块更大：
            // 屏幕上的码更锐利、单模块像素更多，手机在 1.5~2 米外也能扫到
            QrImage.Source = QrCodeHelper.CreateFitted(url, 300, QRCodeGenerator.ECCLevel.L);
            QrStatus.Text = "请用手机扫码并登录（手机会自动确认）";
            QrRefreshButton.IsEnabled = true;

            var deadline = DateTime.UtcNow.AddSeconds(Math.Max(30, sec));
            while (!cts.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                try { await Task.Delay(2000, cts.Token); }
                catch (OperationCanceledException) { return; }
                if (cts.IsCancellationRequested) return;

                var (pok, status, perr) = await _auth.PollQrLoginAsync(key, poll, cts.Token);
                if (cts.IsCancellationRequested) return;
                if (pok) { DialogResult = true; return; }
                if (status == "pending") continue;

                QrStatus.Text = CampusAuth.ErrorText(perr);
                return;
            }
            if (!cts.IsCancellationRequested)
                QrStatus.Text = "二维码已过期，请点「刷新二维码」。";
        }
        catch (OperationCanceledException) { /* 切页签/关窗，正常退出 */ }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested) QrStatus.Text = "扫码登录失败：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_qrCts, cts)) QrRefreshButton.IsEnabled = true;
        }
    }

    private void SetBusy(bool busy, string status)
    {
        LoginButton.IsEnabled = !busy;
        ActivateButton.IsEnabled = !busy;
        if (status.Length > 0) StatusText.Text = status;
    }
}
