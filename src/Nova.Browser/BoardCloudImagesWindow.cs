using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Nova.Browser.Controls;

namespace Nova.Browser;

/// <summary>
/// 板书「云图」：从云端最近的拍照 / 截图中多选，铺到当前黑板上。
/// 用途是「换了电脑、换了教室，昨天那道题还在」——本机板书图片只存在浏览器 localStorage 里。
/// </summary>
internal sealed class BoardCloudImagesWindow : Window
{
    private static readonly Dictionary<BrowserTab, BoardCloudImagesWindow> Open = new();

    private readonly BrowserTab _tab;
    private readonly WrapPanel _grid;
    private readonly TextBlock _status;
    private readonly Button _insert;
    private readonly Button _delete;
    private readonly List<Tile> _tiles = [];

    private sealed class Tile
    {
        public BoardCloudImages.Item Item { get; init; } = null!;
        public CheckBox Box { get; init; } = null!;
        public FrameworkElement Holder { get; init; } = null!;
        public byte[]? Jpeg { get; set; }
    }

    /// <summary>给一块板书打开云图选择窗；同一块板书已开着就激活它。</summary>
    public static void ShowFor(BrowserTab tab)
    {
        if (Open.TryGetValue(tab, out var win))
        {
            win.Activate();
            return;
        }
        var w = new BoardCloudImagesWindow(tab);
        Open[tab] = w;
        w.Show();
    }

    private BoardCloudImagesWindow(BrowserTab tab)
    {
        _tab = tab;
        Title = "云端题图";
        Width = 840;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 720;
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
            Text = "云端题图（最近 100 张）",
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6),
        });
        head.Children.Add(new TextBlock
        {
            Text = "板书上拍的照片、贴的截图会自动存一份到云端，旧的自动淘汰。勾选几道题，点「插入所选」就铺到黑板上；" +
                   "不要的图可以在这里删掉（支持批量）。看不清楚就点图下的「查看」放大。",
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
        _insert = SmallBtn("插入所选");
        _insert.IsEnabled = false;
        _insert.Margin = new Thickness(8, 0, 0, 0);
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
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA0)),
        };
        footer.Children.Add(_status);
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);

        _grid = new WrapPanel { Orientation = Orientation.Horizontal };
        var scroll = new ScrollViewer
        {
            Content = _grid,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 430,
            Padding = new Thickness(0, 2, 6, 2),
        };
        panel.Children.Add(scroll);

        Content = panel;
        Closed += (_, _) => Open.Remove(tab);
        Loaded += async (_, _) => await LoadAsync();
    }

    private static Button SmallBtn(string text) => new()
    {
        Content = text,
        Height = 32,
        MinWidth = 76,
        Padding = new Thickness(12, 0, 12, 0),
    };

    private async Task LoadAsync()
    {
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            _status.Text = "没有登录校园账号，云端题图用不了：先在设置里登录。";
            return;
        }
        var (ok, error, items) = await BoardCloudImages.ListAsync();
        if (!ok)
        {
            _status.Text = "读取失败：" + CampusAuth.ErrorText(error);
            return;
        }
        if (items.Count == 0)
        {
            _status.Text = "云端还没有题图：先在板书上拍一张、或贴一张截图，就会自动存到云端。";
            return;
        }
        _status.Text = $"共 {items.Count} 张，点图片勾选（可多选）；不要的可以单选或批量删除";
        foreach (var item in items) AddTile(item);
        // 缩略图并行下载；下载慢也不挡勾选（勾选只依赖列表元数据）
        await Task.WhenAll(_tiles.ToList().Select(async tile =>
        {
            var jpeg = await BoardCloudImages.DownloadAsync(tile.Item.Id);
            if (jpeg is null) return;
            tile.Jpeg = jpeg;
            SetThumb(tile, jpeg);
        }));
    }

    private void AddTile(BoardCloudImages.Item item)
    {
        var img = new Image
        {
            Width = 176,
            Height = 124,
            Stretch = Stretch.Uniform,
            Source = Placeholder(),
        };
        var caption = new TextBlock
        {
            Text = Label(item),
            FontSize = 11.5,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA0)),
        };
        var stack = new StackPanel { Width = 176 };
        stack.Children.Add(img);
        stack.Children.Add(caption);
        var box = new CheckBox
        {
            Content = stack,
            Padding = new Thickness(6),
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        box.Checked += (_, _) => UpdateButtons();
        box.Unchecked += (_, _) => UpdateButtons();
        var holder = new StackPanel { Width = 190, Margin = new Thickness(0, 0, 6, 12) };
        var tile = new Tile { Item = item, Box = box, Holder = holder };
        var view = new Button
        {
            Content = "查看",
            Height = 30,
            MinWidth = 68,
            Margin = new Thickness(0, 0, 6, 0),
            ToolTip = "放大看这张题图（教室里一体机上用）",
        };
        view.Click += async (_, _) => await ViewAsync(tile);
        var del = new Button
        {
            Content = "删除",
            Height = 30,
            MinWidth = 68,
            ToolTip = "从云端删掉这张图（已铺到黑板上的不会动）",
        };
        del.Click += async (_, _) => await DeleteAsync([tile]);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0),
        };
        actions.Children.Add(view);
        actions.Children.Add(del);
        holder.Children.Add(box);
        holder.Children.Add(actions);
        _tiles.Add(tile);
        _grid.Children.Add(holder);
    }

    /// <summary>放大查看：缩略图已下载就直接用，没下载完就现取一次。</summary>
    private async Task ViewAsync(Tile tile)
    {
        var jpeg = tile.Jpeg ?? await BoardCloudImages.DownloadAsync(tile.Item.Id);
        if (jpeg is null)
        {
            _status.Text = "这张图没下载下来，稍后再试一次。";
            return;
        }
        BoardCloudPreviewWindow.ShowImage(this, jpeg, Label(tile.Item));
    }

    private void SetThumb(Tile tile, byte[] jpeg)
    {
        if (tile.Box.Content is not StackPanel stack || stack.Children.Count == 0) return;
        if (stack.Children[0] is not Image img) return;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 352;   // 2 倍图：一体机 / 高分屏上不糊
            bmp.StreamSource = new MemoryStream(jpeg);
            bmp.EndInit();
            bmp.Freeze();
            img.Source = bmp;
        }
        catch { /* 解不出来就留着占位图 */ }
    }

    private static BitmapSource Placeholder()
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x24, 0x28, 0x2E)), null,
                new Rect(0, 0, 176, 124));
            var ft = new FormattedText("载入中…", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei"), 12, new SolidColorBrush(Color.FromRgb(0x6B, 0x73, 0x80)), 1.0);
            dc.DrawText(ft, new Point((176 - ft.Width) / 2, (124 - ft.Height) / 2));
        }
        var rtb = new RenderTargetBitmap(176, 124, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static string Label(BoardCloudImages.Item item)
    {
        var kind = item.Kind switch { "photo" => "拍照", "shot" => "截图", _ => "图片" };
        var when = "";
        if (DateTimeOffset.TryParse(item.CreatedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var t))
            when = t.ToLocalTime().ToString("MM-dd HH:mm");
        return when.Length > 0 ? kind + " · " + when : kind;
    }

    private void UpdateButtons()
    {
        var n = _tiles.Count(t => t.Box.IsChecked == true);
        _insert.Content = n > 0 ? $"插入所选（{n}）" : "插入所选";
        _insert.IsEnabled = n > 0;
        _delete.Content = n > 0 ? $"删除所选（{n}）" : "删除所选";
        _delete.IsEnabled = n > 0;
    }

    private async Task DeleteAsync(IReadOnlyList<Tile> targets)
    {
        if (targets.Count == 0) return;
        if (targets.Count > 1 &&
            MessageBox.Show(this, $"从云端删掉选中的 {targets.Count} 张图？删掉后找不回来（已铺到黑板上的不受影响）。",
                "删除云端题图", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        _delete.IsEnabled = false;
        var (ok, error, removed) = await BoardCloudImages.DeleteAsync(targets.Select(t => t.Item.Id));
        if (!ok)
        {
            _status.Text = "删除失败：" + CampusAuth.ErrorText(error);
            UpdateButtons();
            return;
        }
        foreach (var tile in targets)
        {
            _tiles.Remove(tile);
            _grid.Children.Remove(tile.Holder);
        }
        _status.Text = $"已从云端删掉 {removed} 张图（已铺到黑板上的不受影响）";
        if (_tiles.Count == 0)
            _status.Text = "云端还没有题图：先在板书上拍一张、或贴一张截图，就会自动存到云端。";
        UpdateButtons();
    }

    private async Task InsertAsync()
    {
        var picked = _tiles.Where(t => t.Box.IsChecked == true).ToList();
        if (picked.Count == 0) return;
        _insert.IsEnabled = false;
        var ok = 0;
        var firstIndex = -1;   // 第一张插入后的位置：插完回到这里，‹ › 按勾选顺序往后翻
        foreach (var t in picked)
        {
            _status.Text = $"正在插入 {ok + 1}/{picked.Count}…";
            var jpeg = t.Jpeg ?? await BoardCloudImages.DownloadAsync(t.Item.Id);
            if (jpeg is null) continue;
            var at = await _tab.AddBoardImageAtAsync(BoardCloudImages.ToDataUrl(jpeg), uploadToCloud: false);
            if (at < 0) continue;
            if (firstIndex < 0) firstIndex = at;
            ok++;
        }
        if (ok == 0)
        {
            _status.Text = "没插进去：板书页可能已经关掉或换页了。";
            _insert.IsEnabled = true;
            return;
        }
        if (firstIndex >= 0) await _tab.SetBoardImageIndexAsync(firstIndex);
        Close();
    }
}
