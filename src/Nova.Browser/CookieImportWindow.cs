using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Nova.Browser.Controls;

namespace Nova.Browser;

/// <summary>
/// 「导入登录 Cookie」对话框：从傲游 / Chrome 的 profile 里读取目标网站的登录 Cookie，
/// 写入 Nova 的 WebView2 profile（共享 CookieManager，全窗口生效），免去重新登录。
/// </summary>
internal sealed class CookieImportWindow : Window
{
    private readonly ListBox _sourceList = new();
    private readonly TextBox _domainBox = new();
    private readonly TextBlock _feedback = new();
    private readonly Button _importButton;

    private CookieImportWindow(Window? owner, string defaultDomain)
    {
        Title = "导入登录 Cookie";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Owner = owner;
        Background = ThemeManager.Brush("PanelAlt");
        FontFamily = new FontFamily("Segoe UI");
        ResizeMode = ResizeMode.NoResize;

        var panel = new StackPanel { Margin = new Thickness(20) };

        panel.Children.Add(new TextBlock
        {
            Text = "导入其他浏览器的登录 Cookie",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeManager.Brush("TextPrimary"),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "把傲游 / Chrome 中已登录网站的 Cookie 复制到 Nova，无需重新登录。" +
                   "仅读取，不修改来源浏览器。导入后刷新对应网页即生效。",
            FontSize = 13,
            Foreground = ThemeManager.Brush("TextSecondary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        });

        panel.Children.Add(new TextBlock
        {
            Text = "来源浏览器（选中一个 profile）",
            FontSize = 13,
            Foreground = ThemeManager.Brush("TextPrimary"),
            Margin = new Thickness(0, 16, 0, 6),
        });

        _sourceList.Background = ThemeManager.Brush("Bg");
        _sourceList.BorderBrush = ThemeManager.Brush("Border");
        _sourceList.Foreground = ThemeManager.Brush("TextPrimary");
        _sourceList.FontSize = 13;
        _sourceList.Height = 118;
        _sourceList.SelectionMode = SelectionMode.Single;
        PopulateSources(defaultDomain);
        if (_sourceList.Items.Count > 0) _sourceList.SelectedIndex = 0;
        panel.Children.Add(_sourceList);

        panel.Children.Add(new TextBlock
        {
            Text = "目标网站域名（导入该域名及其子域的登录 Cookie）",
            FontSize = 13,
            Foreground = ThemeManager.Brush("TextPrimary"),
            Margin = new Thickness(0, 16, 0, 6),
        });
        _domainBox.Text = defaultDomain;
        _domainBox.Height = 30;
        _domainBox.FontSize = 13;
        _domainBox.Background = ThemeManager.Brush("Bg");
        _domainBox.Foreground = ThemeManager.Brush("TextPrimary");
        _domainBox.BorderBrush = ThemeManager.Brush("Border");
        _domainBox.Padding = new Thickness(8, 0, 8, 0);
        _domainBox.VerticalContentAlignment = VerticalAlignment.Center;
        panel.Children.Add(_domainBox);
        panel.Children.Add(new TextBlock
        {
            Text = "目标为 Google / YouTube 时，认证链（google.com、accounts.google.com、youtube.com）会自动一并导入。",
            FontSize = 12,
            Foreground = ThemeManager.Brush("TextSecondary"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        });

        _feedback.Foreground = ThemeManager.Brush("AccentStrong");
        _feedback.FontSize = 13;
        _feedback.TextWrapping = TextWrapping.Wrap;
        _feedback.Margin = new Thickness(0, 14, 0, 0);
        panel.Children.Add(_feedback);

        var btns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        var cancel = MakeButton("取消", false, () => Close());
        _importButton = MakeButton("导入", true, () => Import());
        btns.Children.Add(cancel);
        btns.Children.Add(_importButton);
        panel.Children.Add(btns);

        Content = panel;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };
        Loaded += (_, _) => _domainBox.Focus();
    }

    public static void Show(Window? owner, string? defaultDomain)
        => new CookieImportWindow(owner, defaultDomain ?? "").ShowDialog();

    /// <summary>扫描本机傲游 / Chrome 的 profile，填充来源列表。</summary>
    private void PopulateSources(string defaultDomain)
    {
        foreach (var src in CookieImporter.DetectSources())
        {
            var match = src.GoogleMatchCount >= 0 ? $"含 {src.GoogleMatchCount} 条 Google/YouTube Cookie" : "（浏览器运行中，请关闭后重试）";
            var item = new ListBoxItem { Tag = src };
            item.Content = new StackPanel
            {
                Children =
                {
                    new TextBlock
                    {
                        Text = $"{src.Browser} · {src.ProfileName}",
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = ThemeManager.Brush("TextPrimary"),
                    },
                    new TextBlock
                    {
                        Text = match,
                        FontSize = 12,
                        Foreground = ThemeManager.Brush("TextSecondary"),
                    },
                },
            };
            _sourceList.Items.Add(item);
        }
        if (_sourceList.Items.Count == 0)
        {
            _sourceList.Visibility = Visibility.Collapsed;
            _feedback.Foreground = ThemeManager.Brush("TextSecondary");
            _feedback.Text = "未检测到傲游 / Chrome 的 profile（Cookie 库或 Local State 缺失）。";
        }
    }

    /// <summary>读取 → 解密 → 写入 Nova profile。</summary>
    private void Import()
    {
        if (_sourceList.SelectedItem is not ListBoxItem { Tag: CookieImporter.SourceProfile src })
        {
            SetFeedback("请先选择一个来源浏览器。", false);
            return;
        }
        var domain = _domainBox.Text.Trim().TrimStart('.').ToLowerInvariant();
        if (domain.Length == 0)
        {
            SetFeedback("请输入目标网站域名，例如 youtube.com。", false);
            return;
        }

        _importButton.IsEnabled = false;
        SetFeedback("正在读取 Cookie…", true);
        try
        {
            var cookies = CookieImporter.ReadCookies(src.CookiesDbPath, src.LocalStatePath, domain);
            if (cookies.Count == 0)
            {
                SetFeedback("未在该浏览器中找到该网站的 Cookie（可能未登录过该网站，或浏览器正在运行导致读取失败）。", false);
                return;
            }
            SetFeedback($"读取到 {cookies.Count} 条 Cookie，正在写入 Nova…", true);
            var tab = MainWindow.AllWindows.FirstOrDefault(w => !w.IsPrivate)?.ActiveTab;
            if (tab == null)
            {
                SetFeedback("没有可用的浏览器标签页，无法写入。", false);
                return;
            }
            var ok = CookieImporter.Import(tab, cookies);
            SetFeedback(ok == 0
                ? "写入失败：没有一条 Cookie 写入成功（来源浏览器可能正在运行，请关闭后重试）。"
                : $"导入完成：已写入 {ok} 条 Cookie。刷新网页即可看到登录状态。", ok > 0);
        }
        catch (Exception ex)
        {
            SetFeedback("导入失败：" + ex.Message, false);
        }
        finally
        {
            _importButton.IsEnabled = true;
        }
    }

    private void SetFeedback(string text, bool success)
    {
        _feedback.Foreground = success ? ThemeManager.Brush("AccentStrong") : ThemeManager.Brush("CloseHover");
        _feedback.Text = text;
    }

    private static Button MakeButton(string text, bool primary, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Width = primary ? 92 : 76,
            Height = 30,
            Margin = new Thickness(8, 0, 0, 0),
            Background = primary ? ThemeManager.Brush("AccentStrong") : ThemeManager.Brush("PanelDark"),
            Foreground = primary ? Brushes.White : ThemeManager.Brush("TextSecondary"),
            BorderThickness = new Thickness(0),
            FontSize = 13,
            Cursor = Cursors.Hand,
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
