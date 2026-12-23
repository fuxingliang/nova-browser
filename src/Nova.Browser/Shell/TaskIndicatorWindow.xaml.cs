using System;
using System.Windows;

namespace Nova.Browser.Shell;

/// <summary>
/// 跨形态进度指示的小浮窗（M6）：教学形态隐藏、切到上网时显示后台任务进度；
/// 点「查看」切回教学形态并定位到发起视图。由 <see cref="TaskIndicatorHost"/> 托管。
/// </summary>
public partial class TaskIndicatorWindow : Window
{
    /// <summary>老师点「查看」。</summary>
    public event Action? JumpRequested;

    public TaskIndicatorWindow() => InitializeComponent();

    public void SetTexts(string title, string status, string jumpText)
    {
        TitleText.Text = title ?? "";
        StatusText.Text = status ?? "";
        JumpButton.Content = string.IsNullOrWhiteSpace(jumpText) ? "查看" : jumpText;
    }

    private void Jump_Click(object sender, RoutedEventArgs e) => JumpRequested?.Invoke();
}
