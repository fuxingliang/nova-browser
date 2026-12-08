using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// 密码管理器窗口（"密码大师"）：列出 Nova 密码库全部记录，
/// 支持搜索 / 打开站点 / 编辑 / 复制密码 / 删除 / 清空 / 手动添加。
/// 密码库由 PasswordStore 以 DPAPI 加密存储，本机当前用户可解密。
/// </summary>
public partial class PasswordManagerWindow : Window
{
    private readonly MainWindow _main;

    public PasswordManagerWindow(MainWindow main)
    {
        InitializeComponent();
        _main = main;
        RefreshList();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>按搜索词过滤刷新列表。</summary>
    private void RefreshList()
    {
        var q = SearchBox.Text.Trim();
        PwdList.Items.Clear();
        var items = PasswordStore.All()
            .Where(e => q.Length == 0
                        || e.Host.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || e.Username.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.UpdatedAt);
        foreach (var e in items) PwdList.Items.Add(e);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshList();

    private PasswordEntry? Selected => PwdList.SelectedItem as PasswordEntry;

    private void PwdList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Selected is { } entry) OpenSite(entry);
    }

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } entry) OpenSite(entry);
    }

    private void OpenSite(PasswordEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Host)) return;
        _main.OpenUrlInNewTab("https://" + entry.Host); // 交给 Nova 在前台新标签打开
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        if (PasswordEditDialog.Ask(this, null) is { } entry)
        {
            PasswordStore.Save(entry);
            RefreshList();
        }
    }

    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } old) return;
        if (PasswordEditDialog.Ask(this, old) is { } updated)
        {
            PasswordStore.Remove(old); // 按引用删除旧记录
            PasswordStore.Save(updated);
            RefreshList();
        }
    }

    private void CopyPasswordButton_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry) return;
        try
        {
            Clipboard.SetText(entry.Password);
            MessageBox.Show("密码已复制到剪贴板。", "Nova 密码管理器",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch { /* 剪贴板被占用 */ }
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry) return;
        if (MessageBox.Show($"删除 {entry.Host} 的登录密码？", "Nova 密码管理器",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        PasswordStore.Remove(entry);
        RefreshList();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (PwdList.Items.Count == 0) return;
        if (MessageBox.Show("确定清除全部保存的密码？", "Nova 密码管理器",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        PasswordStore.Clear();
        RefreshList();
    }

    /// <summary>密码编辑对话框（添加 / 编辑共用）：host / 用户名 / 密码三个输入框。</summary>
    private static class PasswordEditDialog
    {
        public static PasswordEntry? Ask(Window owner, PasswordEntry? old)
        {
            var hostBox = new TextBox
            {
                Text = old?.Host ?? "",
                Style = (Style)owner.FindResource("InputBox"),
            };
            var userBox = new TextBox
            {
                Text = old?.Username ?? "",
                Style = (Style)owner.FindResource("InputBox"),
            };
            var passBox = new TextBox
            {
                Text = old?.Password ?? "",
                Style = (Style)owner.FindResource("InputBox"),
            };
            PasswordEntry? result = null;
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(MakeLabel(owner, "站点（如 mail.qq.com）"));
            panel.Children.Add(hostBox);
            panel.Children.Add(MakeLabel(owner, "用户名"));
            panel.Children.Add(userBox);
            panel.Children.Add(MakeLabel(owner, "密码"));
            panel.Children.Add(passBox);
            var btns = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0),
            };
            Window win = null!;
            var ok = MakeButton(owner, "保存", true, () =>
            {
                result = new PasswordEntry
                {
                    Host = hostBox.Text.Trim(),
                    Username = userBox.Text,
                    Password = passBox.Text,
                };
                win.Close();
            });
            var cancel = MakeButton(owner, "取消", false, () => win.Close());
            btns.Children.Add(ok);
            btns.Children.Add(cancel);
            panel.Children.Add(btns);
            win = new Window
            {
                Title = old == null ? "添加密码" : "编辑密码",
                Content = panel,
                Width = 340,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = owner,
                Background = ThemeManager.Brush("PanelAlt"),
                FontFamily = new FontFamily("Segoe UI"),
            };
            win.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (e.Key == Key.Escape) win.Close();
            };
            win.ShowDialog();
            if (result != null && (result.Host.Length == 0 || result.Username.Length == 0 || result.Password.Length == 0))
            {
                MessageBox.Show("站点 / 用户名 / 密码都不能为空。", "Nova 密码管理器",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }
            return result;
        }

        private static TextBlock MakeLabel(Window owner, string text) => new()
        {
            Text = text,
            FontSize = 11,
            Foreground = ThemeManager.Brush("TextMuted"),
            Margin = new Thickness(0, 8, 0, 3),
        };

        private static Button MakeButton(Window owner, string text, bool primary, Action onClick)
        {
            var b = new Button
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
            b.Click += (_, _) => onClick();
            return b;
        }
    }
}
