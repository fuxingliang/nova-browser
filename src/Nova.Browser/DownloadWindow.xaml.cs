using System.Linq;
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

    /// <summary>删除已下载文件到回收站，并移除记录。</summary>
    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadItem item })
        {
            var res = MessageBox.Show(
                $"确定删除到回收站？\n{item.FileName}",
                "删除下载文件", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (res == MessageBoxResult.OK) DownloadManager.Delete(item);
        }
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

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        var finished = DownloadManager.Items.Where(i => i.State is "已完成" or "已取消" or "失败").Count();
        if (finished == 0) return;

        var res = MessageBox.Show(
            $"将移除 {finished} 条已结束记录（文件保留在磁盘，不受影响）。\n\n" +
            "「是」= 只清除成功的记录　「否」= 连同取消/失败的一并清除　「取消」= 不操作",
            "清除已完成", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

        if (res == MessageBoxResult.Yes) DownloadManager.ClearFinished(clearFailed: false);
        else if (res == MessageBoxResult.No) DownloadManager.ClearFinished(clearFailed: true);
    }

    /// <summary>自绘标题栏关闭按钮。</summary>
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
