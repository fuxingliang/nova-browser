using System.Windows;
using System.Windows.Controls;

namespace Nova.Browser;

/// <summary>下载管理器窗口：实时进度 + 暂停/继续/取消 + 打开文件/文件夹 + 历史。</summary>
public partial class DownloadWindow : Window
{
    public DownloadWindow()
    {
        InitializeComponent();
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadItem item }) DownloadManager.Pause(item);
    }

    private void ResumeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadItem item }) DownloadManager.Resume(item);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadItem item }) DownloadManager.Cancel(item);
    }

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadItem item }) DownloadManager.OpenFile(item);
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadItem item }) DownloadManager.OpenFolder(item);
    }

    /// <summary>复制下载地址到剪贴板（供 IDM / 迅雷等外部工具使用）。</summary>
    private void CopyUrlButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DownloadItem item } || string.IsNullOrEmpty(item.Url)) return;
        try
        {
            System.Windows.Clipboard.SetText(item.Url);
            if (sender is Button b)
            {
                b.Content = "已复制";
                b.ToolTip = "下载地址已复制到剪贴板";
                // 1.6 秒后恢复图标
                var t = new System.Windows.Threading.DispatcherTimer
                    { Interval = TimeSpan.FromSeconds(1.6) };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    b.Content = "\uE71B";
                    b.ToolTip = "复制下载地址";
                };
                t.Start();
            }
        }
        catch { /* 剪贴板被占用等 */ }
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e) => DownloadManager.ClearFinished();

    /// <summary>自绘标题栏关闭按钮。</summary>
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
