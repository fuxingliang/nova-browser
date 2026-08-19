using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// 站点权限询问窗口：网站首次请求摄像头/麦克风/位置/通知等权限时弹出。
/// 四选一：允许 / 拒绝（仅本次）/ 记住并允许 / 记住并拒绝（写入 SitePermissions）。
/// </summary>
internal sealed class PermissionPromptWindow : Window
{
    public enum Choice { Allow, Deny, AllowRemember, DenyRemember }

    public static Choice Ask(Window? owner, string host, string kind)
    {
        var choice = Choice.Deny;
        var panel = new StackPanel { Margin = new Thickness(18) };
        var title = new TextBlock
        {
            Text = "权限请求",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeManager.Brush("TextPrimary"),
        };
        var body = new TextBlock
        {
            Text = $"网站 {host} 请求使用「{SitePermissions.KindName(kind)}」\n是否允许？",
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
        btns.Children.Add(MakeButton("允许", true, () => { choice = Choice.Allow; win.Close(); }));
        btns.Children.Add(MakeButton("拒绝", false, () => { choice = Choice.Deny; win.Close(); }));
        btns.Children.Add(MakeButton("记住并允许", true, () => { choice = Choice.AllowRemember; win.Close(); }));
        btns.Children.Add(MakeButton("记住并拒绝", false, () => { choice = Choice.DenyRemember; win.Close(); }));
        panel.Children.Add(btns);

        win = new Window
        {
            Title = "Nova 权限请求",
            Content = panel,
            Width = 400,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = ThemeManager.Brush("PanelAlt"),
            FontFamily = new FontFamily("Segoe UI"),
        };
        win.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { choice = Choice.Deny; win.Close(); }
        };
        win.ShowDialog();
        return choice;
    }

    private static Button MakeButton(string text, bool primary, Action onClick)
        => new()
        {
            Content = text,
            Width = primary ? 96 : 76,
            Height = 30,
            Margin = new Thickness(8, 0, 0, 0),
            Background = primary ? ThemeManager.Brush("AccentStrong") : ThemeManager.Brush("PanelDark"),
            Foreground = primary ? Brushes.White : ThemeManager.Brush("TextSecondary"),
            BorderThickness = new Thickness(0),
            FontSize = 13,
            Cursor = Cursors.Hand,
        };
}
