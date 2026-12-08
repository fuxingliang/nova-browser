using System.Windows;

namespace Nova.Browser;

/// <summary>
/// 授权续期窗口：展示当前到期时间，输入新的续期授权码后延长有效期。
/// 续期成功 DialogResult = true。
/// </summary>
public partial class LicenseRenewWindow : Window
{
    private readonly CampusAuth _auth;

    /// <summary>用指定窗口的校园账号会话续期（私密窗口传入各自的独立会话）。</summary>
    public LicenseRenewWindow(CampusAuth auth)
    {
        InitializeComponent();
        _auth = auth;
        InfoText.Text = auth.IsLoggedIn
            ? $"当前账号：{auth.Phone}（{auth.OrgName}）"
            : "请先登录校园账号。";
        ExpireText.Text = auth.IsLoggedIn
            ? $"授权到期时间：{(string.IsNullOrEmpty(auth.LicenseExpireAt) ? "未知" : auth.LicenseExpireAt.Replace("T", " ")[..19])}"
            : "";
        // 铺满 Owner 并把浏览器内容整体压暗，让本对话框成为视觉焦点
        SourceInitialized += (_, _) => ModalOverlay.Attach(this);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private async void Renew_Click(object sender, RoutedEventArgs e)
    {
        var code = (CodeBox.Text ?? "").Trim();
        if (code.Length == 0) { StatusText.Text = "请输入续期授权码。"; return; }
        RenewButton.IsEnabled = false;
        StatusText.Text = "正在续期…";
        var (ok, err) = await _auth.RenewAsync(code);
        RenewButton.IsEnabled = true;
        if (!ok) { StatusText.Text = CampusAuth.ErrorText(err); return; }
        DialogResult = true;
    }
}
