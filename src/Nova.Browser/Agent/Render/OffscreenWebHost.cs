using System.IO;
using System.Windows;
using System.Windows.Forms.Integration;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Nova.Browser.Agent.Render;

/// <summary>
/// 隐藏窗口里的 WebView2：给 deck.render / aid.render_matrix 做离屏渲染、截图与 DOM 量测。
/// 窗口放在屏幕外（不抢焦点、不进任务栏），WebView2 带防遮挡节流参数，保证后台也能正常排版与绘制。
/// 每次渲染用完即关（不常驻，避免主窗口关闭后隐藏窗口把应用挂住）；串行执行，所有调用都在 WPF UI 线程。
/// </summary>
internal sealed class OffscreenWebHost : IDisposable
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly Window _window;
    private readonly WebView2 _webView;
    private CoreWebView2? _core;
    private int _width;
    private int _height;

    private OffscreenWebHost()
    {
        _window = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            Width = 1280,
            Height = 720,
            Background = Brushes.Black,
            Title = "Nova Agent Render",
        };
        _webView = new WebView2();
        _window.Content = new WindowsFormsHost { Child = _webView };
        _window.Show();
        // 离屏窗口必须真正隐藏：窗口放到屏幕外时 WebView2 的合成层在部分机器上仍会出现在左上角，
        // 用户会看到课件页面在角落里一闪而过。加上防遮挡节流参数后，隐藏窗口照样能正常排版与截图。
        _window.Hide();
        _width = 1280;
        _height = 720;
    }

    public CoreWebView2 Core => _core ?? throw new InvalidOperationException("离屏 WebView2 尚未初始化");

    /// <summary>串行执行离屏渲染（渲染 / 矩阵截图互斥），用完即关并释放锁。</summary>
    public static Task<T> WithHostAsync<T>(int width, int height, Func<OffscreenWebHost, Task<T>> body, CancellationToken ct = default)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return Task.FromException<T>(new InvalidOperationException("离屏渲染需要 WPF 应用环境"));
        if (!dispatcher.CheckAccess())
            return dispatcher.InvokeAsync(() => WithHostAsync(width, height, body, ct)).Task.Unwrap();
        return WithHostCoreAsync(width, height, body, ct);
    }

    private static async Task<T> WithHostCoreAsync<T>(int width, int height, Func<OffscreenWebHost, Task<T>> body, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        OffscreenWebHost? host = null;
        try
        {
            host = new OffscreenWebHost();
            await host.InitAsync();
            await host.ResizeAsync(width, height);
            return await body(host);
        }
        finally
        {
            try { host?.Dispose(); } catch { /* 关闭失败不影响结果 */ }
            Gate.Release();
        }
    }

    private async Task InitAsync()
    {
        _webView.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = Path.Combine(App.DataRoot, "agent-render-webview2"),
            AdditionalBrowserArguments =
                "--no-first-run --no-default-browser-check " +
                "--disable-features=CalculateNativeWinOcclusion " +
                "--disable-backgrounding-occluded-windows --disable-renderer-backgrounding " +
                "--disable-background-timer-throttling --autoplay-policy=no-user-gesture-required",
        };
        await _webView.EnsureCoreWebView2Async();
        var core = _webView.CoreWebView2;
        _core = core;
        var s = core.Settings;
        s.AreDefaultContextMenusEnabled = false;
        s.AreDevToolsEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsZoomControlEnabled = false;
        // 页面脚本错误收进 window.__novaErrors：教具矩阵截图与课件渲染都用它兜底
        await core.AddScriptToExecuteOnDocumentCreatedAsync("""
            (function(){
              window.__novaErrors = [];
              try {
                var ce = console.error.bind(console);
                console.error = function(){
                  try { window.__novaErrors.push(Array.prototype.map.call(arguments, String).join(" ")); } catch(_){}
                  return ce.apply(console, arguments);
                };
                window.addEventListener("error", function(e){
                  try { window.__novaErrors.push("error: " + (e.message || e.error || "")); } catch(_){}
                });
                window.addEventListener("unhandledrejection", function(e){
                  try { window.__novaErrors.push("unhandledrejection: " + ((e.reason && e.reason.message) || e.reason || "")); } catch(_){}
                });
              } catch(_){}
            })();
            """);
    }

    public async Task ResizeAsync(int width, int height)
    {
        width = Math.Clamp(width, 320, 3840);
        height = Math.Clamp(height, 240, 2160);
        if (width == _width && height == _height) return;
        _width = width;
        _height = height;
        _window.Width = width;
        _window.Height = height;
        // 等窗口尺寸落定 + 页面 resize / fitStage 重算
        await Task.Delay(320);
    }

    /// <summary>导航到本地 HTML 文件并等加载完成；带时间戳查询参数避免旧缓存。</summary>
    public async Task NavigateAsync(string htmlPath, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(htmlPath);
        if (!File.Exists(full)) throw new FileNotFoundException("渲染页面不存在", full);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e) => tcs.TrySetResult(e.IsSuccess);
        Core.NavigationCompleted += OnCompleted;
        try
        {
            var uri = new Uri(full).AbsoluteUri + "?r=" + DateTime.UtcNow.Ticks;
            Core.Navigate(uri);
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            var ok = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(25), ct);
            if (!ok) throw new InvalidOperationException("离屏页面加载失败：" + Path.GetFileName(full));
        }
        finally
        {
            Core.NavigationCompleted -= OnCompleted;
        }
    }

    /// <summary>执行脚本，返回 WebView2 的 JSON 文本（字符串结果会带引号）。</summary>
    public async Task<string> EvalAsync(string js)
    {
        try { return await Core.ExecuteScriptAsync(js); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "null";
        }
    }

    public async Task<byte[]> CapturePngAsync()
    {
        using var ms = new MemoryStream();
        await Core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
        return ms.ToArray();
    }

    /// <summary>轮询页面 JS 里的布尔标志（executeScript 不等 Promise，只能轮询）。</summary>
    public async Task<bool> WaitForFlagAsync(string jsBoolExpr, int timeoutMs, CancellationToken ct = default)
    {
        var deadline = Environment.TickCount64 + Math.Max(200, timeoutMs);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var raw = await EvalAsync(jsBoolExpr);
            if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) return true;
            if (Environment.TickCount64 >= deadline) return false;
            await Task.Delay(50, ct);
        }
    }

    public void Dispose()
    {
        try { _core?.Stop(); } catch { /* ignore */ }
        try { _window.Close(); } catch { /* ignore */ }
        try { _webView.Dispose(); } catch { /* ignore */ }
        _core = null;
    }
}
