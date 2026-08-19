using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// 导入其他浏览器书签为 NTP 卡片（"换浏览器成本低"）：
/// - 标准 Chromium Bookmarks JSON（Chrome / Edge / 傲游 Maxthon / 360 / QQ / Brave / Vivaldi / Opera 等）
/// - 傲游"快捷访问"卡片（QuickAccess/QaConfig.dat）是傲游私有加密格式，无法解析；
///   但其书签（Bookmarks）为标准格式可导入——书签通常已覆盖常用站点。
/// </summary>
public static class BookmarkImporter
{
    /// <summary>探测已安装浏览器的书签文件（浏览器名 → Bookmarks 文件路径）。</summary>
    public static List<(string Name, string File)> DetectSources()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var list = new List<(string, string)>();

        void Add(string name, string root)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;
            // 优先 Default / Profile 1，再兜底任意含 Bookmarks 的一级 profile 目录
            var candidates = new[] { "Default", "Profile 1" }
                .Select(p => Path.Combine(root, p))
                .Concat(Directory.EnumerateDirectories(root));
            foreach (var d in candidates)
            {
                var bm = Path.Combine(d, "Bookmarks");
                if (File.Exists(bm)) { list.Add((name, bm)); break; }
            }
        }

        Add("Google Chrome", Path.Combine(local, "Google", "Chrome", "User Data"));
        Add("Microsoft Edge", Path.Combine(local, "Microsoft", "Edge", "User Data"));
        Add("傲游浏览器 Maxthon", Path.Combine(local, "Maxthon", "User Data"));
        Add("360 安全浏览器", Path.Combine(local, "360Chrome", "Chrome", "User Data"));
        Add("360 极速浏览器", Path.Combine(local, "360chrome", "User Data"));
        Add("QQ 浏览器", Path.Combine(local, "Tencent", "QQBrowser", "User Data"));
        Add("搜狗高速浏览器", Path.Combine(roaming, "SogouExplorer", "User Data"));
        Add("Brave", Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"));
        Add("Vivaldi", Path.Combine(local, "Vivaldi", "User Data"));
        Add("Opera", Path.Combine(roaming, "Opera Software", "Opera Stable"));
        return list;
    }

    /// <summary>解析 Chromium Bookmarks JSON → NTP 卡片（递归全部 url 节点，按 URL 去重，保留顺序）。</summary>
    public static List<NtpCard> Parse(string file)
    {
        var cards = new List<NtpCard>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("roots", out var roots)) return cards;
            foreach (var prop in roots.EnumerateObject())
                Walk(prop.Value, cards, seen);
        }
        catch { /* 文件损坏则返回空列表 */ }
        return cards;
    }

    private static void Walk(JsonElement node, List<NtpCard> cards, HashSet<string> seen)
    {
        if (node.ValueKind != JsonValueKind.Object) return;
        if (node.TryGetProperty("type", out var t) && t.GetString() == "url")
        {
            var name = node.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            var url = node.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
            if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase) && seen.Add(url))
            {
                cards.Add(new NtpCard
                {
                    Name = string.IsNullOrWhiteSpace(name) ? url : name,
                    Url = url,
                    Icon = string.IsNullOrWhiteSpace(name) ? "🌐" : name.Trim()[..1], // 首字卡面，更有辨识度
                });
            }
            return;
        }
        if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in children.EnumerateArray())
                Walk(c, cards, seen);
        }
    }
}

/// <summary>导入书签对话框：列出探测到的浏览器来源，任选一个导入（或手动选择文件）。</summary>
internal sealed class ImportBookmarksDialog : Window
{
    public static void Show(Window owner)
    {
        var win = new ImportBookmarksDialog { Owner = owner };
        win.ShowDialog();
    }

    private readonly List<(string Name, string File)> _sources;

    private ImportBookmarksDialog()
    {
        _sources = BookmarkImporter.DetectSources();
        var panel = new StackPanel { Margin = new Thickness(16) };
        var title = new TextBlock
        {
            Text = "导入浏览器书签",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeManager.Brush("TextPrimary"),
        };
        var desc = new TextBlock
        {
            Text = "选择要导入的浏览器书签（将追加为 NTP 快捷卡片，按网址去重）。\n傲游的「快捷访问」卡片为傲游私有加密格式，其书签可导入。",
            FontSize = 12,
            Foreground = ThemeManager.Brush("TextMuted"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 10),
        };
        panel.Children.Add(title);
        panel.Children.Add(desc);

        var list = new ListBox
        {
            Height = 180,
            Background = ThemeManager.Brush("Panel"),
            Foreground = ThemeManager.Brush("TextPrimary"),
            FontSize = 13,
            BorderBrush = ThemeManager.Brush("Border"),
            BorderThickness = new Thickness(1),
        };
        foreach (var (name, file) in _sources)
            list.Items.Add(new ListBoxItem { Content = name, Tag = file, Padding = new Thickness(8, 6, 8, 6) });
        if (_sources.Count == 0)
            list.Items.Add(new ListBoxItem
            {
                Content = "未检测到已安装浏览器的书签，可点下方「手动选择文件…」",
                IsEnabled = false,
                Padding = new Thickness(8, 6, 8, 6),
            });
        panel.Children.Add(list);

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };
        Window winRef = null!;
        var import = MakeButton("导入", true, () =>
        {
            string? file = null;
            if (list.SelectedItem is ListBoxItem { IsEnabled: true, Tag: string f }) file = f;
            if (file == null)
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择 Bookmarks 书签文件",
                    Filter = "书签文件 (Bookmarks)|Bookmarks|所有文件 (*.*)|*.*",
                };
                if (dlg.ShowDialog(winRef) != true) return;
                file = dlg.FileName;
            }
            Import(file, winRef);
        });
        var manual = MakeButton("手动选择文件…", false, () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择 Bookmarks 书签文件",
                Filter = "书签文件 (Bookmarks)|Bookmarks|所有文件 (*.*)|*.*",
            };
            if (dlg.ShowDialog(winRef) != true) return;
            Import(dlg.FileName, winRef);
        });
        var cancel = MakeButton("取消", false, () => winRef.Close());
        btnRow.Children.Add(manual);
        btnRow.Children.Add(import);
        btnRow.Children.Add(cancel);
        panel.Children.Add(btnRow);

        winRef = new Window
        {
            Title = "导入浏览器书签",
            Content = panel,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeManager.Brush("PanelAlt"),
            FontFamily = new FontFamily("Segoe UI"),
        };
        winRef.KeyDown += (_, e) => { if (e.Key == Key.Escape) winRef.Close(); };
        winRef.ShowDialog();
    }

    private void Import(string file, Window win)
    {
        var cards = BookmarkImporter.Parse(file);
        if (cards.Count == 0)
        {
            MessageBox.Show(win, "未解析到任何书签（文件可能损坏或不是 Chrome 系书签格式）。", "导入书签",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // 追加导入（按 URL 去重：保留现有卡片）
        var existing = new HashSet<string>(NtpCards.All.Select(c => c.Url), StringComparer.OrdinalIgnoreCase);
        var merged = new List<NtpCard>(NtpCards.All);
        merged.AddRange(cards.Where(c => existing.Add(c.Url)));
        NtpCards.Save(merged);
        MessageBox.Show(win, $"已导入 {cards.Count} 个书签为 NTP 快捷卡片（去重后共 {merged.Count} 张）。", "导入书签",
            MessageBoxButton.OK, MessageBoxImage.Information);
        win.Close();
    }

    private static Button MakeButton(string text, bool primary, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            Width = primary ? 80 : 108,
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
