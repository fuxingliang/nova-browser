using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Nova.Browser.Controls;

namespace Nova.Browser;

/// <summary>
/// 资源嗅探窗口：列出当前页面加载过的图片/视频/音频（performance 资源表 + DOM 扫描），
/// 带类型过滤、图片缩略图，可一键下载。下载时自动带上页面 Referer 与资源域名的 Cookie，
/// 绕过防盗链 / 登录限制——这是浏览器内置下载器做不到的。
/// </summary>
public partial class ResourceSnifferWindow : Window
{
    private static readonly HttpClient Http = new();
    private const string UA =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private readonly BrowserTab _view;
    private readonly string _pageUrl;
    private readonly ObservableCollection<ResourceItem> _items = [];
    private bool _closed;

    public ResourceSnifferWindow(Window owner, BrowserTab view, string pageUrl)
    {
        InitializeComponent();
        Owner = owner;
        _view = view;
        _pageUrl = pageUrl;
        ResourceList.ItemsSource = _items;
        Closed += (_, _) => _closed = true;
        _ = LoadAsync();
    }

    /// <summary>收集页面资源 + 异步加载图片缩略图。</summary>
    private async Task LoadAsync()
    {
        RefreshButton.IsEnabled = false;
        try
        {
            var res = await _view.GetPageResourcesAsync();
            if (_closed) return;
            _items.Clear();
            foreach (var r in res) _items.Add(new ResourceItem(r));
            CountText.Text = $"共 {_items.Count} 个资源";
            foreach (var item in _items) _ = LoadThumbAsync(item);
        }
        finally
        {
            if (!_closed) RefreshButton.IsEnabled = true;
        }
    }

    /// <summary>图片缩略图：带 Referer/Cookie 拉取，解码像素上限 64 防内存暴涨。</summary>
    private async Task LoadThumbAsync(ResourceItem item)
    {
        if (item.Res.Type != "image") return;
        try
        {
            var bytes = await FetchBytesAsync(item.Res.Url);
            if (bytes == null || _closed) return;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 64;
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();
            if (_closed) return;
            item.Thumb = bmp;
        }
        catch { /* 缩略图失败静默，占位图标仍显示 */ }
    }

    private async Task<byte[]?> FetchBytesAsync(string url)
    {
        using var req = await BuildRequestAsync(url);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        return resp.IsSuccessStatusCode ? await resp.Content.ReadAsByteArrayAsync() : null;
    }

    /// <summary>构建下载请求：带 Chrome UA + 页面 Referer（防盗链）+ 资源域名 Cookie（登录态）。</summary>
    private async Task<HttpRequestMessage> BuildRequestAsync(string url)
    {
        var cookie = await _view.GetCookieHeaderAsync(url);
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UA);
        req.Headers.TryAddWithoutValidation("Referer", _pageUrl);
        if (cookie.Length > 0) req.Headers.TryAddWithoutValidation("Cookie", cookie);
        return req;
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private void FilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var tag = (FilterBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var cv = CollectionViewSource.GetDefaultView(_items);
        cv.Filter = tag is null or "all"
            ? null
            : o => ((ResourceItem)o).Res.Type == tag;
    }

    private async void DownloadSelected_Click(object sender, RoutedEventArgs e)
    {
        var sel = ResourceList.SelectedItems.Cast<ResourceItem>().ToList();
        if (sel.Count == 0)
        {
            MessageBox.Show(this, "请先选中要下载的资源。", "资源嗅探",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (sel.Count == 1)
            await DownloadOneAsync(sel[0]);
        else
            await DownloadManyAsync(sel);
    }

    private async void DownloadAll_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        await DownloadManyAsync(_items.ToList());
    }

    private async Task DownloadOneAsync(ResourceItem item)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存资源",
            FileName = item.DownloadName,
            Filter = "所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            await DownloadToFileAsync(item.Res, dlg.FileName);
            ShowOk($"已保存：{Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex)
        {
            ShowError($"下载失败：{ex.Message}");
        }
    }

    private async Task DownloadManyAsync(IReadOnlyList<ResourceItem> items)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择保存文件夹" };
        if (dlg.ShowDialog(this) != true) return;
        var dir = dlg.FolderName;
        var ok = 0;
        var firstErr = "";
        foreach (var item in items)
        {
            var path = UniquePath(Path.Combine(dir, item.DownloadName));
            try
            {
                await DownloadToFileAsync(item.Res, path);
                ok++;
            }
            catch (Exception ex)
            {
                firstErr = firstErr.Length == 0 ? ex.Message : firstErr;
            }
        }
        var msg = $"已下载 {ok}/{items.Count} 个资源。";
        if (firstErr.Length > 0) msg += $"\n失败原因：{firstErr}";
        MessageBox.Show(this, msg, "资源嗅探", MessageBoxButton.OK,
            firstErr.Length > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private async Task DownloadToFileAsync(PageResource r, string savePath)
    {
        using var req = await BuildRequestAsync(r.Url);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        await using var fs = new FileStream(savePath, FileMode.Create, FileAccess.Write, FileShare.None);
        await resp.Content.CopyToAsync(fs);
    }

    /// <summary>重名文件自动追加 (1) (2)…</summary>
    private static string UniquePath(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        var p = path;
        for (var i = 1; File.Exists(p); i++)
            p = Path.Combine(dir, $"{name} ({i}){ext}");
        return p;
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>自绘标题栏关闭按钮。</summary>
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void ShowOk(string msg)
        => MessageBox.Show(this, msg, "资源嗅探", MessageBoxButton.OK, MessageBoxImage.Information);

    private void ShowError(string msg)
        => MessageBox.Show(this, msg, "资源嗅探", MessageBoxButton.OK, MessageBoxImage.Error);
}

/// <summary>资源列表项：绑定数据 + 异步缩略图。</summary>
public sealed class ResourceItem : INotifyPropertyChanged
{
    public PageResource Res { get; }

    public string Name => Res.Name;
    public string Url => Res.Url;

    public string DisplayType => Res.Type switch
    {
        "image" => "图片",
        "video" => "视频",
        _ => "音频"
    };

    public string Glyph => Res.Type switch
    {
        "image" => "\uEB9F", // 照片
        "video" => "\uE714", // 视频
        _ => "\uE8D6"        // 音频
    };

    public string DisplayInfo { get; }

    /// <summary>保存用文件名：清理非法字符；无扩展名时按类型补默认后缀。</summary>
    public string DownloadName
    {
        get
        {
            var n = string.Concat(Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
            if (n.Length == 0) n = "resource";
            if (!Path.HasExtension(n))
                n += Res.Type switch { "image" => ".jpg", "video" => ".mp4", _ => ".mp3" };
            return n;
        }
    }

    private ImageSource? _thumb;
    public ImageSource? Thumb
    {
        get => _thumb;
        set { _thumb = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ResourceItem(PageResource res)
    {
        Res = res;
        var parts = new List<string>();
        if (res.Width > 0 && res.Height > 0) parts.Add($"{res.Width}×{res.Height}");
        if (res.Size > 0) parts.Add(Human(res.Size));
        DisplayInfo = parts.Count > 0 ? string.Join("  ·  ", parts) : "—";
    }

    private static string Human(long b)
        => b >= 1024 * 1024 ? $"{b / 1024.0 / 1024.0:0.#} MB"
           : b >= 1024 ? $"{b / 1024.0:0.#} KB"
           : $"{b} B";

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
