using System.Windows;
using System.Windows.Input;

namespace Nova.Browser;

/// <summary>轻量输入框：新建文件夹、重命名资料/文件夹都走它，避免各窗口重复拼对话框。</summary>
public partial class TextPromptWindow : Window
{
    private TextPromptWindow()
    {
        InitializeComponent();
    }

    /// <summary>弹出输入框；点取消返回 null。</summary>
    public static string? Ask(Window? owner, string title, string label, string value = "",
        string hint = "", string okText = "确定")
    {
        var dlg = new TextPromptWindow { Owner = owner };
        dlg.TitleText.Text = title;
        dlg.LabelText.Text = label;
        dlg.HintText.Text = hint;
        dlg.HintText.Visibility = hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        dlg.ValueBox.Text = value;
        if (dlg.FindName("OkButton") is System.Windows.Controls.Button ok) ok.Content = okText;
        dlg.Loaded += (_, _) =>
        {
            dlg.ValueBox.Focus();
            dlg.ValueBox.SelectAll();
        };
        return dlg.ShowDialog() == true ? dlg.ValueBox.Text.Trim() : null;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        if (ValueBox.Text.Trim().Length == 0)
        {
            ValueBox.Focus();
            return;
        }
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void ValueBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OkButton_Click(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            DialogResult = false;
        }
    }
}
