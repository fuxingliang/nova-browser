using System;
using System.Collections.Generic;
using System.Windows;

namespace Nova.Browser;

/// <summary>
/// 单个学生的家长绑定码：给老师"补发"用（家长后来才要绑、或绑定条弄丢了）。
/// 码是明文的，服务端只存摘要，所以**关掉这个窗口就再也看不到这个码**，要重新生成。
/// </summary>
public partial class ParentCodeWindow : Window
{
    private readonly string _code;
    private readonly string _url;

    public ParentCodeWindow(string studentName, string studentNo, string className, string code, string url, string expiresAt)
    {
        InitializeComponent();
        _code = code ?? "";
        _url = url ?? "";

        StudentText.Text = studentName.Length > 0 ? studentName : (studentNo.Length > 0 ? "学号 " + studentNo : "该学生");
        var bits = new List<string>();
        if (className.Length > 0) bits.Add("班级 " + className);
        if (studentNo.Length > 0) bits.Add("学号 " + studentNo);
        bits.Add("绑定码只显示这一次，关掉窗口就得重新生成");
        SubText.Text = string.Join(" · ", bits);

        CodeText.Text = _code;
        UrlRun.Text = _url;
        ExpireText.Text = expiresAt.Length > 0
            ? "有效期至 " + SmallExamCloud.DateText(expiresAt) + "（家长绑定成功后不再受此限制）"
            : "";

        var img = QrCodeHelper.Create(_url, 10);
        if (img is not null) QrImage.Source = img;
        else QrImage.Visibility = Visibility.Collapsed;
    }

    private void CopyCodeButton_Click(object sender, RoutedEventArgs e) => Copy(_code);
    private void CopyUrlButton_Click(object sender, RoutedEventArgs e) => Copy(_url);

    private void Copy(string text)
    {
        try
        {
            Clipboard.SetText(text ?? "");
            ExpireText.Text = "已复制到剪贴板：" + text;
        }
        catch (Exception ex)
        {
            ExpireText.Text = "复制失败（剪贴板被别的程序占用）：" + ex.Message;
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
