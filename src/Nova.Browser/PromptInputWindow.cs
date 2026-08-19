using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Nova.Browser;

/// <summary>通用文本输入小窗（新建文件夹名等）。Input = null 表示取消。</summary>
internal sealed class PromptInputWindow : Window
{
    private readonly TextBox _box;

    /// <summary>输入内容（取消时为 null）。</summary>
    public string? Input { get; private set; }

    public PromptInputWindow(string title, string label, string defaultValue = "", Window? owner = null)
    {
        Title = title;
        Width = 400;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        if (owner != null) Owner = owner;

        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 8) });
        _box = new TextBox
        {
            Text = defaultValue,
            Height = 28,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
        };
        _box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; Confirm(); }
            else if (e.Key == Key.Escape) DialogResult = false;
        };
        panel.Children.Add(_box);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };
        var ok = new Button { Content = "确定", Width = 80, Height = 30, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        ok.Click += (_, _) => Confirm();
        var cancel = new Button { Content = "取消", Width = 80, Height = 30, IsCancel = true };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        Content = panel;
        Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }

    private void Confirm()
    {
        var v = _box.Text.Trim();
        if (v.Length == 0)
        {
            MessageBox.Show(this, "输入不能为空。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Input = v;
        DialogResult = true;
    }
}
