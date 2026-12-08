using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Nova.Browser.Controls;

namespace Nova.Browser;

/// <summary>
/// 教材下载窗口：把当前电子课本页面换成一份明文 PDF 落到本机
/// <c>文档\Nova讲题课件\.nova\textbooks\&lt;书名&gt;\source.pdf</c>。
/// 平台自己给的是加密 .edupdf（要解压密码），这里走 CDN 源文件 + 登录签名，直接拿明文。
/// </summary>
public partial class TextbookDownloadWindow : Window
{
    private readonly BrowserTab _view;
    private readonly string _pageUrl;
    private readonly CancellationTokenSource _cts = new();
    private string? _savedDir;
    private bool _busy;

    public TextbookDownloadWindow(Window owner, BrowserTab view)
    {
        InitializeComponent();
        Owner = owner;
        _view = view;
        _pageUrl = view.Url;
        UrlBox.Text = _pageUrl;
        PathBox.Text = TextbookDownloader.TextbooksRoot();

        Log("流程：在 Nova 里登录平台 → 打开电子课本详情页（basic.smartedu.cn/tchMaterial/detail?contentId=…）→ 点下面「下载明文 PDF」。");
        if (TextbookDownloader.ExtractContentId(_pageUrl) is null)
            Log("注意：当前页面地址里没有 contentId。请在「电子课本 / tchMaterial」里打开具体一本课本后再点下载。");
        if (!(_pageUrl.StartsWith("https://basic.smartedu.cn/", StringComparison.OrdinalIgnoreCase)))
            Log("注意：登录凭据按网站域名隔离。请让这个标签停在 basic.smartedu.cn 的课本页面上再点下载。");
        Closed += (_, _) => _cts.Cancel();

        // 已经在课本详情页上：打开窗口就直接开始，不需要再点一次
        if (TextbookDownloader.ExtractContentId(_pageUrl) is not null) _ = RunAsync();
    }

    private async void Download_Click(object sender, RoutedEventArgs e) => await RunAsync();

    private async Task RunAsync()
    {
        if (_busy) return;

        var contentId = TextbookDownloader.ExtractContentId(_pageUrl);
        if (contentId is null)
        {
            Log("这个页面地址里没有 contentId，没法定位教材。请在电子课本详情页（地址含 contentId=…）上再点下载。");
            return;
        }

        var core = _view.CurrentCore;
        if (core is null)
        {
            Log("当前标签页的内核不可用（可能刚崩溃），刷新页面后重试。");
            return;
        }

        _busy = true;
        DownloadBtn.IsEnabled = false;
        Bar.Value = 0;
        try
        {
            Status("读取登录凭据…");
            var (cred, credErr) = await TextbookDownloader.ReadCredentialsAsync(core);
            if (cred is null)
            {
                Log(credErr);
                Status("未登录");
                return;
            }
            Log($"已读到登录凭据（token {cred.AccessToken.Length} 字符）。");

            Status("解析教材信息…");
            var (book, resErr) = await TextbookDownloader.ResolveAsync(contentId, _cts.Token);
            if (book is null)
            {
                Log(resErr);
                Status("解析失败");
                return;
            }
            Log($"书名：{book.Title}");
            Log($"源文件：PDF · {Human(book.Size)} · {book.Urls.Count} 个 CDN 节点");
            if (book.ImageFolder is not null) Log("该书还有逐页图片目录，后面做教材索引可以直接用。");

            var slug = TextbookDownloader.SafeFolderName(book.Title, contentId);
            var dir = Path.Combine(TextbookDownloader.TextbooksRoot(), slug);
            var savePath = Path.Combine(dir, "source.pdf");
            PathBox.Text = savePath;
            Log($"保存到：{savePath}");

            Status("下载中…");
            var progress = new Progress<(long Received, long Total)>(p =>
            {
                if (p.Total <= 0) { Status($"下载中… {Human(p.Received)}"); return; }
                Bar.Value = Math.Min(100, p.Received * 100.0 / p.Total);
                Status($"下载中… {Human(p.Received)} / {Human(p.Total)}（{Bar.Value:0.#}%）");
            });

            var (ok, err) = await TextbookDownloader.DownloadAsync(book, cred, savePath, progress, _cts.Token);
            if (!ok)
            {
                Log("下载失败：" + err);
                Status("下载失败");
                return;
            }

            Bar.Value = 100;
            Status("完成");
            _savedDir = dir;
            var info = new FileInfo(savePath);
            Log($"已保存：{info.Length / 1024.0 / 1024.0:0.#} MB");

            try
            {
                var meta = new
                {
                    contentId = book.ContentId,
                    title = book.Title,
                    format = book.Format,
                    sourceUrl = book.Urls.Count > 0 ? book.Urls[0] : "",
                    imageFolder = book.ImageFolder,
                    capturedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    file = "source.pdf",
                };
                File.WriteAllText(Path.Combine(dir, "book.json"),
                    JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { /* 元数据写不了不影响主流程 */ }

            Log("完成。下一步可以在「教材索引」里解析这本 PDF。");
        }
        catch (OperationCanceledException)
        {
            Status("已取消");
            Log("已取消。");
        }
        catch (Exception ex)
        {
            Status("出错");
            Log("出错：" + ex.Message);
        }
        finally
        {
            _busy = false;
            DownloadBtn.IsEnabled = true;
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = _savedDir ?? Path.GetDirectoryName(PathBox.Text);
        if (string.IsNullOrEmpty(dir)) return;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log("打开目录失败：" + ex.Message);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Status(string text) => StatusText.Text = text;

    private void Log(string text)
    {
        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }

    private static string Human(long bytes)
        => bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024.0:0.#} MB"
           : bytes >= 1024 ? $"{bytes / 1024.0:0.#} KB"
           : $"{bytes} B";
}
