using System;
using System.Collections.Generic;
using System.Windows;

namespace Nova.Browser;

/// <summary>
/// 手机看批改图的二维码窗口：手机与电脑在同一局域网时，扫码打开本机服务上的
/// <c>/review</c> 页面；批改图始终留在电脑上，不上传云端。
/// </summary>
public partial class ReviewQrWindow : Window
{
    private readonly string _url;

    public ReviewQrWindow(string sessionName, string url, int ready, int total)
    {
        InitializeComponent();
        _url = url ?? "";

        SessionText.Text = sessionName.Length > 0 ? sessionName : "本次小考";

        var bits = new List<string>();
        bits.Add(total > 0 ? $"共 {total} 页答卷" : "还没有答卷");
        if (total > 0) bits.Add(ready > 0 ? $"已生成 {ready} 张批改图" : "尚未生成批改图");
        SubText.Text = string.Join(" · ", bits);

        UrlText.Text = _url;

        var img = QrCodeHelper.Create(_url, 10);
        if (img is not null) QrImage.Source = img;
        else QrImage.Visibility = Visibility.Collapsed;

        if (total > 0 && ready == 0)
            HintText.Text = "还没有生成批改图：请先关闭本窗口，用「更多 → 批改图…」生成后再扫码。";
    }

    private void CopyUrlButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_url);
            StatusText.Text = "已复制到剪贴板：" + _url;
        }
        catch (Exception ex)
        {
            StatusText.Text = "复制失败（剪贴板被别的程序占用）：" + ex.Message;
        }
    }

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_url)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = "打开失败：" + ex.Message;
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
