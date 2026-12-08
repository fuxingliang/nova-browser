using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nova.Browser.Controls;

namespace Nova.Browser;

/// <summary>
/// 板书「云端习题」：把板书「＋题目」里存过的题从云端取回来，多选追加到当前题目组；
/// 也在这里删除不要的题（支持批量）。
/// </summary>
internal sealed class BoardCloudQuestionsWindow : Window
{
    private static readonly Dictionary<BrowserTab, BoardCloudQuestionsWindow> Open = new();

    private readonly BrowserTab _tab;
    private readonly StackPanel _list;
    private readonly TextBlock _status;
    private readonly Button _insert;
    private readonly Button _delete;
    private readonly List<Tile> _tiles = [];

    private sealed class Tile
    {
        public BoardCloudQuestions.Item Item { get; init; } = null!;
        public CheckBox Box { get; init; } = null!;
    }

    /// <summary>给一块板书打开云端习题窗；同一块板书已开着就激活它。</summary>
    public static void ShowFor(BrowserTab tab)
    {
        if (Open.TryGetValue(tab, out var win))
        {
            win.Activate();
            return;
        }
        var w = new BoardCloudQuestionsWindow(tab);
        Open[tab] = w;
        w.Show();
    }

    private BoardCloudQuestionsWindow(BrowserTab tab)
    {
        _tab = tab;
        Title = "云端习题";
        Width = 780;
        Height = 640;
        MinWidth = 560;
        MinHeight = 420;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Owner = Window.GetWindow(tab);
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Theme.Bg");
        SetResourceReference(ForegroundProperty, "Theme.TextPrimary");

        var panel = new DockPanel { Margin = new Thickness(18) };

        var head = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        head.Children.Add(new TextBlock
        {
            Text = "云端习题（最近 30 道）",
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6),
        });
        head.Children.Add(new TextBlock
        {
            Text = "板书「＋题目」里保存的题会自动存一份到云端，旧的自动淘汰。" +
                   "勾选几道点「加到板书」就追加到当前题目组；看不清楚就点「查看」放大（公式已排版），不要的题也可以删掉。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA0)),
        });
        DockPanel.SetDock(head, Dock.Top);
        panel.Children.Add(head);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = true };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var all = SmallBtn("全选");
        all.Click += (_, _) => { foreach (var t in _tiles) t.Box.IsChecked = true; };
        var none = SmallBtn("全不选");
        none.Click += (_, _) => { foreach (var t in _tiles) t.Box.IsChecked = false; };
        _delete = SmallBtn("删除所选");
        _delete.Margin = new Thickness(8, 0, 0, 0);
        _delete.IsEnabled = false;
        _delete.Click += async (_, _) => await DeleteAsync(_tiles.Where(t => t.Box.IsChecked == true).ToList());
        _insert = SmallBtn("加到板书");
        _insert.Margin = new Thickness(8, 0, 0, 0);
        _insert.IsEnabled = false;
        _insert.Click += async (_, _) => await InsertAsync();
        var close = SmallBtn("关闭");
        close.Margin = new Thickness(8, 0, 0, 0);
        close.Click += (_, _) => Close();
        buttons.Children.Add(all);
        buttons.Children.Add(new Border { Width = 8 });
        buttons.Children.Add(none);
        buttons.Children.Add(_delete);
        buttons.Children.Add(_insert);
        buttons.Children.Add(close);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);

        _status = new TextBlock
        {
            Text = "正在读取云端…",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA0)),
        };
        footer.Children.Add(_status);
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);

        _list = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        var scroll = new ScrollViewer
        {
            Content = _list,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(0, 2, 0, 2),
        };
        panel.Children.Add(scroll);

        Content = panel;
        Closed += (_, _) => Open.Remove(tab);
        Loaded += async (_, _) => await ReloadAsync();
    }

    private static Button SmallBtn(string text) => new()
    {
        Content = text,
        Height = 32,
        MinWidth = 76,
        Padding = new Thickness(12, 0, 12, 0),
    };

    private async Task ReloadAsync()
    {
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            _status.Text = "没有登录校园账号，云端习题用不了：先在设置里登录。";
            return;
        }
        _tiles.Clear();
        _list.Children.Clear();
        var (ok, error, items) = await BoardCloudQuestions.ListAsync();
        if (!ok)
        {
            _status.Text = "读取失败：" + CampusAuth.ErrorText(error);
            return;
        }
        if (items.Count == 0)
        {
            _status.Text = "云端还没有题目：在板书「＋题目」里保存一次，就会自动存到云端。";
            UpdateButtons();
            return;
        }
        _status.Text = $"共 {items.Count} 道，勾选（可多选）后点「加到板书」或「删除所选」";
        foreach (var item in items) AddTile(item);
        UpdateButtons();
    }

    private void AddTile(BoardCloudQuestions.Item item)
    {
        // 列表里用「看得懂的纯文本」：\frac{2}{a+1} → 2/(a+1)，不再显示 LaTeX 源码，
        // 也不会出现分数被撑到上一行的问题；一行看不全就点「查看」看完整版。
        var text = new TextBlock
        {
            Text = Shorten(LatexPlain.ToPlain(item.Body), 180),
            FontSize = 14,
            LineHeight = 23,
            MaxWidth = 520,
            TextWrapping = TextWrapping.Wrap,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Theme.TextPrimary");
        var box = new CheckBox
        {
            Content = text,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new Thickness(6, 4, 6, 4),
        };
        box.Checked += (_, _) => UpdateButtons();
        box.Unchecked += (_, _) => UpdateButtons();

        var when = new TextBlock
        {
            Text = When(item.CreatedAt),
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA0)),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 10, 0),
        };
        var view = new Button
        {
            Content = "查看",
            Height = 30,
            MinWidth = 62,
            Margin = new Thickness(0, 6, 6, 0),
            VerticalAlignment = VerticalAlignment.Top,
            ToolTip = "放大看这道题（公式已排版，一体机上用）",
        };
        view.Click += (_, _) => BoardCloudPreviewWindow.ShowText(this, item.Body);
        var del = new Button
        {
            Content = "删除",
            Height = 30,
            MinWidth = 62,
            Margin = new Thickness(0, 6, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            ToolTip = "从云端删掉这道题（板书里已经加过的不会动）",
        };
        var tile = new Tile { Item = item, Box = box };
        del.Click += async (_, _) => await DeleteAsync([tile]);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
        };
        actions.Children.Add(view);
        actions.Children.Add(del);

        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(box, 0);
        Grid.SetColumn(when, 1);
        Grid.SetColumn(actions, 2);
        row.Children.Add(box);
        row.Children.Add(when);
        row.Children.Add(actions);

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1D, 0x24, 0x2C)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x31, 0x3B, 0x48)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 2, 8, 2),
            Child = row,
        };
        row.Tag = border;
        _tiles.Add(tile);
        _list.Children.Add(border);
    }

    /// <summary>列表预览按整行截断，避免把公式截一半；完整内容点「查看」。</summary>
    private static string Shorten(string plain, int max)
    {
        plain = plain.Trim();
        if (plain.Length <= max) return plain;
        var cut = plain.LastIndexOf('\n', Math.Min(max, plain.Length - 1));
        var end = cut > max / 2 ? cut : max;
        return plain[..end].TrimEnd() + "…";
    }

    private static string When(string createdAt)
    {
        if (DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var t))
            return t.ToLocalTime().ToString("MM-dd HH:mm");
        return "";
    }

    private void UpdateButtons()
    {
        var n = _tiles.Count(t => t.Box.IsChecked == true);
        _insert.Content = n > 0 ? $"加到板书（{n}）" : "加到板书";
        _insert.IsEnabled = n > 0;
        _delete.Content = n > 0 ? $"删除所选（{n}）" : "删除所选";
        _delete.IsEnabled = n > 0;
    }

    private async Task InsertAsync()
    {
        var picked = _tiles.Where(t => t.Box.IsChecked == true).Select(t => t.Item.Body).ToList();
        if (picked.Count == 0) return;
        _insert.IsEnabled = false;
        var ok = await _tab.AddBoardQuestionsAsync(picked);
        if (!ok)
        {
            _status.Text = "没加上：板书页可能已经关掉或换页了。";
            _insert.IsEnabled = true;
            return;
        }
        Close();
    }

    private async Task DeleteAsync(IReadOnlyList<Tile> targets)
    {
        if (targets.Count == 0) return;
        if (targets.Count > 1 &&
            MessageBox.Show(this, $"从云端删掉选中的 {targets.Count} 道题？删掉后找不回来（板书里已加的不受影响）。",
                "删除云端习题", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        _delete.IsEnabled = false;
        var (ok, error, removed) = await BoardCloudQuestions.DeleteAsync(targets.Select(t => t.Item.Id));
        if (!ok)
        {
            _status.Text = "删除失败：" + CampusAuth.ErrorText(error);
            UpdateButtons();
            return;
        }
        foreach (var tile in targets)
        {
            _tiles.Remove(tile);
            if (tile.Box.Parent is Grid row && row.Tag is Border border)
                _list.Children.Remove(border);
        }
        _status.Text = $"已从云端删掉 {removed} 道题（板书里已加的不受影响）";
        if (_tiles.Count == 0) _status.Text = "云端还没有题目：在板书「＋题目」里保存一次，就会自动存到云端。";
        UpdateButtons();
    }
}
