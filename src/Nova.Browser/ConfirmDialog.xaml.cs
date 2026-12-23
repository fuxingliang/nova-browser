using System.Windows;
using System.Windows.Input;

namespace Nova.Browser;

/// <summary>
/// 统一的确认框：与主界面同一套深色标题栏和按钮样式，替代系统 MessageBox，
/// 让多层弹窗的外观一致（Enter = 确定，Esc = 取消）。
/// </summary>
public partial class ConfirmDialog : Window
{
    private ConfirmDialog()
    {
        InitializeComponent();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; }
            else if (e.Key == Key.Enter) { DialogResult = true; e.Handled = true; }
        };
    }

    /// <summary>弹出确认框，返回 true 表示用户点了确认。</summary>
    public static bool Ask(Window? owner, string title, string message,
        string okText = "确定", string cancelText = "取消", string? note = null)
    {
        var dlg = new ConfirmDialog();
        if (owner is not null && owner.IsVisible)
        {
            dlg.Owner = owner;
            // 全屏播放器等置顶窗口：确认框也要置顶，否则可能被压在置顶窗口后面看不见
            if (owner.Topmost) dlg.Topmost = true;
        }
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.Title = title;
        dlg.TitleText.Text = title;
        dlg.MessageText.Text = message;
        if (!string.IsNullOrWhiteSpace(note))
        {
            dlg.NoteText.Text = note;
            dlg.NoteText.Visibility = Visibility.Visible;
        }
        dlg.OkButton.Content = okText;
        dlg.CancelButton.Content = cancelText;
        return dlg.ShowDialog() == true;
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
