using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// 登录表单提交后的"保存密码"确认窗口。
/// 三选一：保存 / 不保存（本次）/ 取消。已存在同站账号时提示"更新"。
/// </summary>
internal sealed class PasswordSavePromptWindow : Window
{
    public enum Choice { Save, NotSave, Cancel }

    public static Choice Ask(Window? owner, string host, string username, bool updating)
    {
        var choice = Choice.Cancel;
        var panel = new StackPanel { Margin = new Thickness(18) };
        var title = new TextBlock
        {
            Text = updating ? "更新密码" : "保存密码",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeManager.Brush("TextPrimary"),
        };
        var body = new TextBlock
        {
            Text = $"站点：{host}\n用户名：{username}\n\n是否{(updating ? "更新" : "保存到 Nova 密码管理器")}？",
            FontSize = 13,
            Foreground = ThemeManager.Brush("TextSecondary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
        };
        panel.Children.Add(title);
        panel.Children.Add(body);
        Window win = null!; // 提前声明：按钮 lambda 需要引用它
        var btns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        btns.Children.Add(MakeButton("保存", true, () => { choice = Choice.Save; win.Close(); }));
        btns.Children.Add(MakeButton("不保存", false, () => { choice = Choice.NotSave; win.Close(); }));
        btns.Children.Add(MakeButton("取消", false, () => { choice = Choice.Cancel; win.Close(); }));
        panel.Children.Add(btns);

        win = new Window
        {
            Title = "Nova 密码管理器",
            Content = panel,
            Width = 360,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = ThemeManager.Brush("PanelAlt"),
            FontFamily = new FontFamily("Segoe UI"),
        };
        win.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { choice = Choice.Cancel; win.Close(); }
        };
        win.ShowDialog();
        return choice;
    }

    private static Button MakeButton(string text, bool primary, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Width = 76,
            Height = 30,
            Margin = new Thickness(8, 0, 0, 0),
            Background = primary ? ThemeManager.Brush("AccentStrong") : ThemeManager.Brush("PanelDark"),
            Foreground = primary ? Brushes.White : ThemeManager.Brush("TextSecondary"),
            BorderThickness = new Thickness(0),
            FontSize = 13,
            Cursor = Cursors.Hand,
        };
        btn.Click += (_, _) => onClick(); // 必须挂 Click，否则按钮点击无效（曾漏挂导致只有标题栏 X 能关窗）
        return btn;
    }
}
