using System.Windows;

namespace Nova.Browser;

/// <summary>密码窗口的模式：修改（需登录）/ 忘记密码（凭管理员生成的一次性重置码）。</summary>
public enum PasswordMode { Change, Reset }

/// <summary>
/// 校园账号密码窗口：
///   · 修改密码：当前密码 + 新密码，需已登录；
///   · 忘记密码：手机号 + 一次性重置码 + 新密码，无需登录。
/// 成功后 DialogResult = true。
/// </summary>
public partial class PasswordWindow : Window
{
    private readonly CampusAuth _auth;

    /// <summary>用指定窗口的校园账号会话（私密窗口传入各自的独立会话）。</summary>
    public PasswordWindow(PasswordMode mode, CampusAuth auth)
    {
        InitializeComponent();
        _auth = auth;
        ResetPhoneBox.Text = string.IsNullOrEmpty(auth.Phone) ? (AppSettings.CampusPhone ?? "") : auth.Phone;
        // 铺满 Owner 并把浏览器内容整体压暗，让本对话框成为视觉焦点
        SourceInitialized += (_, _) => ModalOverlay.Attach(this);
        Tabs.SelectedIndex = mode == PasswordMode.Reset ? 1 : 0;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private async void Change_Click(object sender, RoutedEventArgs e)
    {
        if (!_auth.IsLoggedIn) { ChangeStatus.Text = "请先登录校园账号后再修改密码。"; return; }
        var oldp = ChangeOldBox.Password;
        var np = ChangeNewBox.Password;
        var np2 = ChangeNew2Box.Password;
        if (oldp.Length == 0 || np.Length == 0) { ChangeStatus.Text = "请填写当前密码和新密码。"; return; }
        if (np != np2) { ChangeStatus.Text = "两次输入的新密码不一致。"; return; }
        ChangeButton.IsEnabled = false; ChangeStatus.Text = "正在修改…";
        var (ok, err) = await _auth.ChangePasswordAsync(oldp, np);
        ChangeButton.IsEnabled = true;
        if (!ok) { ChangeStatus.Text = CampusAuth.ErrorText(err); return; }
        MessageBox.Show("密码已修改。其它设备的登录已失效，需要重新登录。", "修改密码",
            MessageBoxButton.OK, MessageBoxImage.Information);
        DialogResult = true;
    }

    private async void Reset_Click(object sender, RoutedEventArgs e)
    {
        var phone = (ResetPhoneBox.Text ?? "").Trim();
        var code = (ResetCodeBox.Text ?? "").Trim().ToUpperInvariant();
        var np = ResetNewBox.Password;
        var np2 = ResetNew2Box.Password;
        if (phone.Length == 0 || code.Length == 0 || np.Length == 0)
        {
            ResetStatus.Text = "请完整填写手机号、重置码与新密码。"; return;
        }
        if (np != np2) { ResetStatus.Text = "两次输入的新密码不一致。"; return; }
        ResetButton.IsEnabled = false; ResetStatus.Text = "正在重置…";
        var (ok, err) = await _auth.ResetPasswordByCodeAsync(phone, code, np);
        ResetButton.IsEnabled = true;
        if (!ok)
        {
            ResetStatus.Text = err == "invalid_code" ? "重置码不正确或已失效。" : CampusAuth.ErrorText(err);
            return;
        }
        MessageBox.Show("密码已重置，请用新密码登录。", "忘记密码",
            MessageBoxButton.OK, MessageBoxImage.Information);
        DialogResult = true;
    }
}
