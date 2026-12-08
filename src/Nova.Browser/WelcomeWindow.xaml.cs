using System.Windows;

namespace Nova.Browser;

/// <summary>
/// 激活成功后的欢迎弹窗：第 N 位用户 / 当前总人数 / 祝福语。
/// 只在「注册并激活」成功后出现，日常登录不打扰。
/// </summary>
public partial class WelcomeWindow : Window
{
    public WelcomeWindow(string name, int ordinal, int total)
    {
        InitializeComponent();

        var who = string.IsNullOrWhiteSpace(name) ? "" : name.Trim();
        WelcomeTitle.Text = who.Length > 0 ? $"欢迎你，{who}老师" : "欢迎你，老师";
        OrdinalText.Text = ordinal > 0
            ? $"你是 Nova 浏览器的第 {ordinal} 位用户"
            : "欢迎成为 Nova 的一员";
        TotalText.Text = total > 1
            ? $"当前已有 {total} 位老师和你一起使用 Nova"
            : "你是 Nova 的第一位老师";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
