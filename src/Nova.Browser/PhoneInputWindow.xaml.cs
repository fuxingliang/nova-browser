using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 手机连接窗口：二维码本身就是「扫码登录 / 切换电脑账号」的入口，手机确认后电脑立即切换为扫码人的账号；
/// 登录完成后手机页继续提供输入、遥控、白板、讲评、小考（同一 WiFi 下）。
/// 二维码是一次性登录码（5 分钟），过期后点「刷新二维码」重新生成。
/// </summary>
public partial class PhoneInputWindow : Window
{
    private static PhoneInputWindow? _current;
    private readonly DispatcherTimer _timer;
    private bool _loading;

    public static void ShowOrActivate(Window? owner)
    {
        if (_current is { IsVisible: true })
        {
            _current.Activate();
            _ = _current.RefreshQrAsync();
            return;
        }

        _current = new PhoneInputWindow(owner);
        _current.Show();
    }

    private PhoneInputWindow(Window? owner)
    {
        InitializeComponent();
        if (owner != null && !ReferenceEquals(owner, this)) Owner = owner;

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _timer.Tick += (_, _) => UpdateStatus();
        _timer.Start();

        Loaded += (_, _) => _ = RefreshQrAsync();
        HubLoginService.Succeeded += OnLoginSucceeded;
        Closed += (_, _) =>
        {
            _timer.Stop();
            HubLoginService.Succeeded -= OnLoginSucceeded;
            if (ReferenceEquals(_current, this)) _current = null;
        };
    }

    /// <summary>切换成功后自动关闭：任务已完成，窗口继续留着反而挡住教室投影。</summary>
    private void OnLoginSucceeded()
    {
        if (!IsVisible) return;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(400); // 留一点时间让右下角的「已切换账号」提示被看到
            if (IsVisible) Close();
        }).Task.Unwrap();
    }

    /// <summary>生成「扫码即登录/切换」的二维码；窗口关掉后后台仍会继续等待手机确认。</summary>
    private async Task RefreshQrAsync()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            if (!SmallExamServer.Shared.EnsureStarted())
            {
                QrImage.Source = null;
                UrlText.Text = "局域网服务启动失败，请检查网络或防火墙后点「刷新二维码」。";
                StatusText.Text = "";
                return;
            }

            SmallExamServer.Shared.RefreshAddress();

            var url = await HubLoginService.CreateUrlAsync(""); // 空 = 确认后自动分流（同网局域网 / 跨网云端）
            if (url.Length == 0) url = MobileHub.Url; // 云端不可达时退回局域网总入口（仍可用输入/遥控）

            QrImage.Source = QrCodeHelper.CreateFitted(url, 250);
            UrlText.Text = url;
            UpdateStatus();
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateStatus()
    {
        var campus = CampusAuth.Shared;
        var acct = campus.IsLoggedIn
            ? "当前电脑账号：" + (string.IsNullOrEmpty(campus.RealName) ? campus.Phone : campus.RealName)
            : "当前电脑账号：未登录";

        const string hint = "手机扫码并确认后，这台电脑自动切换为扫码人的账号（原账号下线），不需要先在电脑上退出。\n"
                          + "手机不在同一 WiFi 也能用：文字输入、遥控、小考拍照会自动走云端。";

        string input;
        var (text, target, at) = PhoneInputHub.Last;
        if (at == default)
        {
            input = "等待手机发送…";
        }
        else if (target == "没有可用输入框")
        {
            input = "收到文字，但电脑上没有可用的输入框。\n请先在电脑上点一下要填写的位置，再发一次。";
        }
        else
        {
            var preview = text.Replace('\n', ' ');
            if (preview.Length > 24) preview = preview[..24] + "…";
            input = $"已接收 {PhoneInputHub.SentCount} 条 · 最近填入：{target}\n「{preview}」";
        }

        StatusText.Text = string.Join("\n", new[] { acct, hint, input }.Where(s => s.Length > 0));
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(UrlText.Text); }
        catch { /* 剪贴板被占用时忽略 */ }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _ = RefreshQrAsync();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
