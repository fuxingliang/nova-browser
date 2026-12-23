using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Nova.Browser.Agent;
using Nova.Browser.Controls;

namespace Nova.Browser;

/// <summary>课堂连播队列：按顺序播放多份课件，播放器内可切换上一份 / 下一份。</summary>
public sealed class LessonPlaylist
{
    public List<string> Paths { get; init; } = [];
    public int Index { get; set; }
}

/// <summary>
/// 课堂全屏播放：只做一件事——把单文件 HTML 铺满屏幕。
/// 退出 / 上一份 / 下一份 / 白板 按钮注入到网页内部，避免 WebView2 的 airspace 遮挡 WPF 浮层。
/// </summary>
public partial class LessonPlayerWindow : Window, IAgentHost, IAgentReviewHost, IAgentPageContextHost, IAgentCloudPolicy, IAgentPlaybackHost
{
    private readonly string _htmlPath;
    private readonly int _startPage;
    private readonly LessonPlaylist? _playlist;
    private readonly Action<string>? _onEdit;
    private readonly WebView2 _webView = new();
    private static LessonPlayerWindow? _current;
    /// <summary>讲评播放时压在下面的课件播放器（关掉讲评后它继续上课）。</summary>
    private LessonPlayerWindow? _stackedUnder;
    /// <summary>本窗口是不是「叠在上面放讲评」的那一层（叠层不新开拍照通道）。</summary>
    private bool _isStacked;

    // ==================== 课堂 AI 侧栏 / 临时讲评 ====================

    private const double DefaultAgentWidth = 420;
    private double _agentWidth = DefaultAgentWidth;
    /// <summary>AI 侧栏是否展开（首次点底部「AI」时延迟创建对话区）。</summary>
    private bool _agentOpen;
    private bool _agentAttached;
    /// <summary>当前播放页号（1 起；由页面脚本随翻页回报）。</summary>
    private int _currentPageNumber = 1;
    /// <summary>当前整课课件的总页数（页面脚本回报；0 = 未知 / 非整课课件）。</summary>
    private int _currentPageTotal;
    /// <summary>正在播放临时讲评课件时，记住原课件与原页以便「返回原课件」。</summary>
    private sealed class ReviewReturnState
    {
        public string Path { get; init; } = "";
        public AgentPageInfo Info { get; init; } = new();
    }
    private ReviewReturnState? _reviewReturn;
    private WholeLesson? _lessonCache;
    private string _lessonCachePath = "";

    /// <summary>正在上课的课件播放器（没有则为空）。</summary>
    public static LessonPlayerWindow? Current => _current;

    private readonly string _remoteToken = Guid.NewGuid().ToString("N")[..10];
    private readonly DispatcherTimer _remoteTimer;
    private readonly DispatcherTimer _postitTimer;
    private CoreWebView2? _core;
    private WhiteboardWindow? _board;
    private bool _disposed;
    /// <summary>课堂投影字号百分比（80–140）：课件本体不动，播放时逐元素放大文字。</summary>
    private int _fontScalePct = Math.Clamp(AppSettings.LessonFontScalePct, 80, 140);
    /// <summary>版式缩放百分比（80–200）：整页等比缩放，版式完全不变，可拖动查看。</summary>
    private int _zoomPct = Math.Clamp(AppSettings.LessonZoomPct, 80, 200);
    /// <summary>字幕开关（默认关闭，切换后记住）。</summary>
    private bool _captionsOn = AppSettings.LessonCaptionsOn;
    /// <summary>沉浸模式（隐藏控制栏只看课件）：连播换份时保持。</summary>
    private bool _immersive;
    /// <summary>是老师主动「退出课堂」而不是被换课件顶掉：用于下课后弹课堂表现榜单。</summary>
    private bool _exitByUser;

    /// <summary>曾被最小化（还原时用来重新铺满显示器并压回最上层）。</summary>
    private bool _wasMinimized;

    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010, SwpShowWindow = 0x0040;
    private const int WmSetIcon = 0x0080;
    private static readonly IntPtr IconSmall = new(0);
    private static readonly IntPtr IconBig = new(1);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PrivateExtractIcons(string lpszFile, int nIconIndex, int cxIcon, int cyIcon,
        [Out] IntPtr[] phicon, [Out] uint[] piconid, uint nIcons, uint nicolors);

    public LessonPlayerWindow(string htmlPath, LessonPlaylist? playlist = null, Action<string>? onEdit = null,
        bool stack = false, int startPage = 0)
    {
        InitializeComponent();
        try { _agentWidth = AgentUiPrefs.GetPanelWidth("player", DefaultAgentWidth); } catch { /* 用默认宽度 */ }
        AgentPanel.WidthRequested += AgentWidth_Requested;
        _playlist = playlist;
        _onEdit = onEdit;
        _startPage = Math.Max(0, startPage);
        _currentPageNumber = _startPage > 0 ? _startPage : 1;
        if (onEdit != null)
            LoadingHint.Text = "Esc 退出 · F2 回编辑 · PgUp / PgDn 换份 · F9 白板 · Ctrl + / − 字号 · Ctrl+Shift + / − 版式";
        _htmlPath = playlist is { Paths.Count: > 0 } && playlist.Index >= 0 && playlist.Index < playlist.Paths.Count
            ? playlist.Paths[playlist.Index]
            : htmlPath;
        // 同一时间只保留一个课堂播放器：否则退出上一份后，旧窗口仍藏在后面继续出声。
        // 例外：上课中要放讲评时叠一层（stack=true），底下那份课件保持原页，关掉讲评就回来。
        var previous = _current;
        if (stack && previous is not null && !ReferenceEquals(previous, this))
        {
            _stackedUnder = previous;
            _isStacked = true;
            Owner = previous;
            previous.SuspendForOverlay();
        }
        else
        {
            _current = this;
            if (previous != null && !ReferenceEquals(previous, this))
            {
                try { previous.Close(); } catch { /* 已关闭 */ }
            }
        }

        // 任务栏按钮显示当前课件名，最小化后一眼能找到（叠在上面的讲评层不单独占任务栏）
        if (_isStacked) ShowInTaskbar = false;
        try
        {
            var lessonName = Path.GetFileNameWithoutExtension(_htmlPath).Trim();
            if (lessonName.StartsWith("整课-", StringComparison.Ordinal)) lessonName = lessonName[3..];
            if (lessonName.Length > 0) Title = "课堂播放 · " + lessonName;
        }
        catch { /* 标题取不到不影响播放 */ }

        RemoteControlHub.Begin(_remoteToken);
        if (_isStacked) RemoteControlHub.ReviewOnTop = true;
        _remoteTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(400),
        };
        _remoteTimer.Tick += (_, _) =>
        {
            PollRemote();
            RefreshBoardPhotoState();
        };

        // 全屏播放器本身是 Topmost：老师一操作页面就会把钉在屏幕上的截图压到下面，
        // 所以定时把贴图重新抬到最上层（不抢焦点），板书整屏展开时也照样看得见。
        _postitTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(700),
        };
        _postitTimer.Tick += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) return; // 最小化切去干别的事时别让贴图继续压着别的窗口
            if (PostitWindow.Live.Count == 0) return;
            foreach (var win in PostitWindow.Live) win.KeepOnTop();
        };

        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
        WebViewHost.Child = _webView;
        _webView.DefaultBackgroundColor = System.Drawing.Color.Black;
        Loaded += async (_, _) =>
        {
            // 铺满所在显示器（含任务栏区域）并重新置顶，全屏时不再露出 Windows 任务栏
            FitToMonitor();
            _remoteTimer.Start();
            _postitTimer.Start();
            await InitAsync();
        };
        Closing += (_, _) => StopPlayback(); // 窗口还没销毁时先暂停媒体
        SourceInitialized += (_, _) => ApplyTaskbarIcon();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) { _wasMinimized = true; return; }
            if (!_wasMinimized) return;
            _wasMinimized = false;
            // 从任务栏还原：重新铺满所在显示器并压回最上层（课件仍停在原页）
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_disposed) return;
                FitToMonitor();
                Activate();
            }));
        };
        // 课堂工具里抽到的「本轮上台名单」→ 板书上的 解1/解2/解3/解4 显示学生姓名
        ClassroomToolsWindow.RoundChanged += OnToolsRoundChanged;
        Closed += (_, _) =>
        {
            ClassroomToolsWindow.RoundChanged -= OnToolsRoundChanged;
            _remoteTimer.Stop();
            _postitTimer.Stop();
            RemoteControlHub.End(_remoteToken);
            try { _board?.Close(); } catch { /* 已关闭 */ }

            // WebView2 是 WinForms 控件，不 Dispose 时窗口关了浏览器进程仍在放声音。
            StopPlayback();
            if (!_disposed)
            {
                _disposed = true;
                try { _webView.Dispose(); } catch { /* 已释放 */ }
                try { WebViewHost.Dispose(); } catch { /* 已释放 */ }
            }

            if (ReferenceEquals(_current, this)) _current = null;

            // 讲评放完：把遥控和课件画面还给下面那节课
            var under = _stackedUnder;
            _stackedUnder = null;
            under?.ResumeFromOverlay();

            // 收图会话留在板书那边：手机拍的照片本来就是给板书用的，关掉播放器不用拆它
            if (_boardPhoto is not null)
            {
                _boardPhoto.PhotoAdded -= OnBoardPhotoAdded;
                _boardPhoto = null;
            }

            // 下课了：今天有课堂记录就把表现榜单投出来
            if (_exitByUser) ShowClassBoard();
        };
    }

    /// <summary>立即停掉页面里的音视频，避免关闭瞬间还漏出一段声音。</summary>
    private void StopPlayback()
    {
        try
        {
            _core?.ExecuteScriptAsync(
                "document.querySelectorAll('audio,video').forEach(function (m) {" +
                "try { m.pause(); m.removeAttribute('src'); m.load(); } catch (e) { } });");
        }
        catch { /* 页面已释放 */ }
    }

    /// <summary>要把另一层（讲评）盖上来：先停遥控轮询、停掉音视频，免得下面继续出声。</summary>
    private void SuspendForOverlay()
    {
        _remoteTimer.Stop();
        _postitTimer.Stop();
        RemoteControlHub.End(_remoteToken);
        StopPlayback();
    }

    /// <summary>上面那层关掉了：收回遥控，重新置顶，课件停在原来那一页。</summary>
    private void ResumeFromOverlay()
    {
        if (_disposed) return;
        RemoteControlHub.Begin(_remoteToken);
        _remoteTimer.Start();
        _postitTimer.Start();
        ReassertTopmost();
    }

    // ==================== 拍照到板书（手机扫码 → 贴到黑板 → 手写批注） ====================

    /// <summary>正在收图的板书拍照会话（不弹窗，二维码画在播放页里）。</summary>
    private BoardPhoneWindow? _boardPhoto;
    private string _photoSignature = "";

    /// <summary>播放页点「拍照」：先把板书标签准备好（不切走），再起一个收图会话，二维码画在页面中央。</summary>
    private void StartPhotoCapture()
    {
        var board = MainWindow.Primary?.EnsureBoardTab(activate: false);
        if (board is null)
        {
            ShowPhotoOverlay("", "没能打开板书标签：请先在「教学 ▾ → 板书」里打开一块黑板，再点「拍照」。");
            return;
        }

        var win = BoardPhoneWindow.EnsureFor(board);
        if (!ReferenceEquals(_boardPhoto, win))
        {
            if (_boardPhoto is not null) _boardPhoto.PhotoAdded -= OnBoardPhotoAdded;
            _boardPhoto = win;
            win.PhotoAdded += OnBoardPhotoAdded;
        }
        _ = StartBoardPhotoAsync(win);
    }

    private async System.Threading.Tasks.Task StartBoardPhotoAsync(BoardPhoneWindow win)
    {
        await win.StartSessionAsync();
        _photoSignature = "";
        ShowPhotoOverlay(win.Url, win.Hint);
        RefreshBoardPhotoState();
    }

    private void OnBoardPhotoAdded(int count)
    {
        RefreshBoardPhotoState();
    }

    private void ShowPhotoOverlay(string url, string hint)
    {
        if (_core is null) return;
        var png = url.Length > 0 ? QrCodeHelper.CreatePng(url, 8) : null;
        var img = png is null ? "" : "data:image/png;base64," + Convert.ToBase64String(png);
        var js = "window.__novaPhotoOpen && window.__novaPhotoOpen(" +
                 JsonSerializer.Serialize(img) + "," +
                 JsonSerializer.Serialize(url) + "," +
                 JsonSerializer.Serialize(hint) + ");";
        _ = _core.ExecuteScriptAsync(js);
    }

    /// <summary>把「已收到几张」同步到二维码浮层，只在数字变化时发。</summary>
    private void RefreshBoardPhotoState()
    {
        if (_boardPhoto is null || _core is null) return;
        var n = _boardPhoto.Count;
        var sig = n.ToString();
        if (sig == _photoSignature) return;
        _photoSignature = sig;
        try
        {
            _ = _core.ExecuteScriptAsync(
                "if (window.__novaPhotoStatus) window.__novaPhotoStatus(" + n + ");");
        }
        catch { /* 页面已释放 */ }
    }

    /// <summary>浮层上点「去板书」：打开板书标签并收起播放器，回来时还是这一页。</summary>
    private void GoToBoard()
    {
        try { _ = _core?.ExecuteScriptAsync("window.__novaPhotoClose && window.__novaPhotoClose();"); }
        catch { /* 页面已释放 */ }
        MainWindow.Primary?.ShowBoardForPlayback();
    }

    /// <summary>老师切到板书：先藏起全屏播放器（不关，回来还在原页）。</summary>
    public void HideForBoard()
    {
        if (_isStacked) return;
        try { Hide(); } catch { /* 已在关闭流程里 */ }
    }

    /// <summary>从板书回到课件：重新显示并压到最上层。</summary>
    public void ReturnFromBoard()
    {
        if (_isStacked) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        ReassertTopmost();
    }

    /// <summary>
    /// 把播放窗口铺满所在显示器的完整边界（包含任务栏区域），并重新压到最上层。
    /// 只设 0,0 + 主屏尺寸在缩放 / 多屏 / 点「全屏」后可能露出任务栏，这里统一兜住。
    /// </summary>
    private void FitToMonitor()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var screen = hwnd != IntPtr.Zero ? System.Windows.Forms.Screen.FromHandle(hwnd) : null;
        var source = PresentationSource.FromVisual(this);
        if (screen is null || source?.CompositionTarget is null)
        {
            Left = 0;
            Top = 0;
            Width = SystemParameters.PrimaryScreenWidth;
            Height = SystemParameters.PrimaryScreenHeight;
            return;
        }

        var scale = source.CompositionTarget.TransformFromDevice;
        var tl = scale.Transform(new System.Windows.Point(screen.Bounds.Left, screen.Bounds.Top));
        var br = scale.Transform(new System.Windows.Point(screen.Bounds.Right, screen.Bounds.Bottom));
        WindowState = WindowState.Normal;
        Left = tl.X;
        Top = tl.Y;
        Width = Math.Max(320, br.X - tl.X);
        Height = Math.Max(240, br.Y - tl.Y);
        Topmost = true;
        ReassertTopmost();
    }

    /// <summary>任务栏偶尔会抢回最上层：不改位置 / 大小，只把窗口重新置顶。</summary>
    private void ReassertTopmost()
    {
        if (WindowState == WindowState.Minimized) return; // 最小化时不要被重新抬到前台
        var h = new WindowInteropHelper(this).Handle;
        if (h == IntPtr.Zero) return;
        SetWindowPos(h, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
    }

    /// <summary>最小化到任务栏：课件继续播放（音频 / 视频不中断），点任务栏按钮回到全屏原页。</summary>
    private void MinimizePlayer()
    {
        if (_isStacked || WindowState == WindowState.Minimized) return;
        WindowState = WindowState.Minimized;
    }

    /// <summary>
    /// 无边框窗口（WindowStyle=None）默认不会把 exe 图标应用到任务栏按钮，
    /// 这里用 WM_SETICON 挂上 Nova 图标，最小化后任务栏一眼能认出是课堂播放。
    /// </summary>
    private void ApplyTaskbarIcon()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var exe = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(exe)) return;
            var handles = new IntPtr[1];
            var ids = new uint[1];
            if (PrivateExtractIcons(exe, 0, 32, 32, handles, ids, 1, 0) != 1 || handles[0] == IntPtr.Zero) return;
            _windowIcon = handles[0];
            _ = SendMessage(hwnd, WmSetIcon, IconSmall, _windowIcon);
            _ = SendMessage(hwnd, WmSetIcon, IconBig, _windowIcon);
        }
        catch { /* 图标设置失败不影响播放 */ }
    }

    private IntPtr _windowIcon;

    /// <summary>「编辑」：关掉全屏播放，把当前课件路径带回工作台回填题目 / 答案。</summary>
    private void ReturnToEditor()
    {
        var edit = _onEdit;
        Close();
        // 连播翻到别的课时后，F2 要编辑「当前这一份」：回传构造时的路径会改到第一份课件上，
        // 保存时按路径写 HTML + sidecar，云端同一条记录各端一起被覆盖
        var path = _playlist is { Paths.Count: > 0 } && _playlist.Index >= 0 && _playlist.Index < _playlist.Paths.Count
            ? _playlist.Paths[_playlist.Index]
            : _htmlPath;
        edit?.Invoke(path);
    }

    // ==================== 投影字号（课件本体不动，播放时放大文字） ====================

    private void AdjustFontScale(int delta) => SetFontScale(_fontScalePct + delta);

    private void SetFontScale(int pct)
    {
        _fontScalePct = Math.Clamp(pct, 80, 140);
        AppSettings.LessonFontScalePct = _fontScalePct;
        try { AppSettings.Save(); } catch { /* 写配置失败不影响本次播放 */ }
        _ = ApplyFontScaleAsync();
    }

    private void AdjustZoom(int delta) => SetZoom(_zoomPct + delta);

    /// <summary>页面里切换字幕后回写偏好（下次打开沿用）。</summary>
    private void SetCaptions(bool on)
    {
        _captionsOn = on;
        AppSettings.LessonCaptionsOn = on;
        try { AppSettings.Save(); } catch { /* 写配置失败不影响本次播放 */ }
    }

    private void SetZoom(int pct)
    {
        _zoomPct = Math.Clamp(pct, 80, 200);
        AppSettings.LessonZoomPct = _zoomPct;
        try { AppSettings.Save(); } catch { /* 写配置失败不影响本次播放 */ }
        _ = ApplyFontScaleAsync();
    }

    /// <summary>
    /// 把当前字号 / 版式放大应用到页面：
    /// 字号按元素放大文字（80–140%）；版式放大整页等比缩放（100–200%，版式不变）。
    /// 两者都不改课件文件，退出播放即恢复原样。
    /// </summary>
    private async Task ApplyFontScaleAsync()
    {
        if (_core is null) return;
        var font = _fontScalePct;
        var zoom = _zoomPct;
        var title = AppSettings.LessonFontTitlePct;
        var stem = AppSettings.LessonFontStemPct;
        var board = AppSettings.LessonFontBoardPct;
        var answer = AppSettings.LessonFontAnswerPct;
        var figure = AppSettings.LessonFontFigurePct;
        var callout = AppSettings.LessonFontCalloutPct;
        var caption = AppSettings.LessonFontCaptionPct;
        var layout = AppSettings.LessonLayoutPreset;
        var js = $$"""
            (function () {
              var f = {{font}}, z = {{zoom}};
              if (window.__novaSetFontScale) window.__novaSetFontScale({
                base: f / 100,
                title: {{title}} / 100,
                stem: {{stem}} / 100,
                board: {{board}} / 100,
                answer: {{answer}} / 100,
                figure: {{figure}} / 100,
                callout: {{callout}} / 100,
                caption: {{caption}} / 100
              });
              if (window.__novaApplyLayout) window.__novaApplyLayout('{{layout}}');
              var fl = document.getElementById('nova-font-label');
              if (fl) {
                fl.textContent = '字号 ' + f + '%';
                fl.title = '整份字号；标题 / 题面 / 板书 / 答案 / 图形 / 提示卡 / 字幕的单独倍率在「讲题课件 → 投影效果」里设置';
              }
              if (window.__novaApplyZoom) window.__novaApplyZoom(z);
            })();
            """;
        try { await _core.ExecuteScriptAsync(js); } catch { /* 页面正在导航：下次注入再应用 */ }
    }

    /// <summary>取走手机端下发的命令并执行（都回主线程，WebView2 导航是同步调用）。</summary>
    private void PollRemote()
    {
        while (RemoteControlHub.Take() is { } command)
        {
            switch (command)
            {
                case "next":
                    StepPage(1);
                    break;
                case "prev":
                    StepPage(-1);
                    break;
                case "filenext":
                    NavigateBy(1);
                    break;
                case "fileprev":
                    NavigateBy(-1);
                    break;
                case "playpause":
                    ToggleMedia();
                    break;
                case "board":
                    OpenWhiteboard();
                    break;
                case "edit":
                    ReturnToEditor();
                    return;
                case "exit":
                    Close();
                    return;
            }
        }
    }

    /// <summary>手机端「播放 / 暂停」：有正在播放的音视频就暂停，否则继续播放；没有媒体时什么也不做。</summary>
    private void ToggleMedia()
    {
        try
        {
            _core?.ExecuteScriptAsync(
                "(function(){" +
                "var l=document.querySelectorAll('video,audio');" +
                "for(var i=0;i<l.length;i++){if(!l[i].paused){try{l[i].pause();}catch(e){}return;}}" +
                "for(var i=0;i<l.length;i++){try{l[i].play();}catch(e){}return;}" +
                "})();");
        }
        catch { /* 页面正在导航：忽略 */ }
    }

    /// <summary>课件内部的"下一步/上一步"：派发方向键给页面，和老师按 → / ← 完全同一条路径。</summary>
    private void StepPage(int delta)
    {
        try
        {
            _core?.ExecuteScriptAsync(
                "window.dispatchEvent(new KeyboardEvent('keydown', { key: '" +
                (delta > 0 ? "ArrowRight" : "ArrowLeft") + "', bubbles: true }))");
        }
        catch { /* 页面正在导航：忽略 */ }
        // 有的课件换页会重建节点：等动画落定后再套一次字号，避免新出现的那段文字变回小号
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(260);
            await ApplyFontScaleAsync();
        });
    }

    private async Task InitAsync()
    {
        try
        {
            _webView.CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = Path.Combine(App.DataRoot, "lesson-webview2"),
                AdditionalBrowserArguments =
                    "--no-first-run --no-default-browser-check " +
                    "--autoplay-policy=no-user-gesture-required",
            };
            await _webView.EnsureCoreWebView2Async();
            var core = _webView.CoreWebView2;
            _core = core;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.WebMessageReceived += (_, e) =>
            {
                var msg = e.TryGetWebMessageAsString();
                switch (msg)
                {
                    case "exit":
                        // 关掉讲评层不算「下课」，不要弹课堂表现榜单
                        _exitByUser = !_isStacked;
                        Close();
                        break;
                    case "minimize":
                        MinimizePlayer();
                        break;
                    case "ai":
                        ToggleAgentPanel();
                        break;
                    case "backlesson":
                        ReturnFromReview();
                        break;
                    case "prev":
                        StepPage(-1);
                        break;
                    case "next":
                        StepPage(1);
                        break;
                    case "fileprev":
                        NavigateBy(-1);
                        break;
                    case "filenext":
                        NavigateBy(1);
                        break;
                    case "whiteboard":
                        OpenWhiteboard();
                        break;
                    case "capture":
                        MainWindow.Primary?.StartRegionCapture();
                        break;
                    case "tools":
                        // 全屏播放器是 Topmost，课堂工具要压在上面才看得见
                        ClassroomToolsWindow.ShowOrActivate(this).Topmost = true;
                        break;
                    case "photo":
                        StartPhotoCapture();
                        break;
                    case "photoboard":
                    case "board":
                        // 播放页侧边「板书」/ 拍照浮层「去板书」：切到板书标签手写批注
                        GoToBoard();
                        break;
                    case "photoclose":
                        // 只收起浮层；收图会话继续留着，手机还能接着拍
                        break;
                    case "record":
                        MainWindow.Primary?.StartRegionRecording();
                        break;
                    case "edit":
                        ReturnToEditor();
                        break;
                    case "fontup":
                        AdjustFontScale(5);
                        break;
                    case "fontdown":
                        AdjustFontScale(-5);
                        break;
                    case "fontreset":
                        SetFontScale(100);
                        break;
                    case "zoomup":
                        AdjustZoom(20);
                        break;
                    case "zoomdown":
                        AdjustZoom(-20);
                        break;
                    case "zoomreset":
                        SetZoom(100);
                        break;
                    case "viewreset":
                        SetFontScale(100);
                        SetZoom(100);
                        break;
                    case "immersiveon":
                        _immersive = true;
                        break;
                    case "immersiveoff":
                        _immersive = false;
                        break;
                    case "captionon":
                        SetCaptions(true);
                        break;
                    case "captionoff":
                        SetCaptions(false);
                        break;
                    default:
                        // 板书上点了同学的名字：stu:<动作>:<第几位>
                        if (msg is not null && msg.StartsWith("stu:", StringComparison.Ordinal))
                        {
                            var parts = msg.Split(':');
                            if (parts.Length == 3 && int.TryParse(parts[2], out var slot))
                                ClassroomToolsWindow.ActOnSlot(slot, parts[1]);
                        }
                        else if (msg is not null && msg.StartsWith("page:", StringComparison.Ordinal))
                        {
                            // 页面翻页（脚本监视 location.hash）：更新当前页号 / 总页数，AI 侧栏跟着刷新「当前页」
                            // 格式：page:#N|M（M 可为 0 / 省略，表示非整课课件）
                            var raw = msg[5..].Trim();
                            var bar = raw.IndexOf('|');
                            var total = 0;
                            if (bar >= 0)
                            {
                                int.TryParse(raw[(bar + 1)..].Trim(), out total);
                                raw = raw[..bar];
                            }
                            raw = raw.Trim().TrimStart('#');
                            var changed = false;
                            if (int.TryParse(raw, out var pn) && pn > 0 && pn != _currentPageNumber)
                            {
                                _currentPageNumber = pn;
                                changed = true;
                            }
                            if (total != _currentPageTotal)
                            {
                                _currentPageTotal = total;
                                changed = true;
                            }
                            if (changed && _agentOpen && _agentAttached)
                            {
                                try { AgentPanel.RefreshContext(); } catch { /* 面板未就绪 */ }
                            }
                        }
                        break;
                }
            };
            // 页面里点「全屏」进入 HTML 全屏时，也确保窗口盖住任务栏
            core.ContainsFullScreenElementChanged += (_, _) =>
            {
                if (core.ContainsFullScreenElement) FitToMonitor();
            };
            core.NavigationCompleted += async (_, e) =>
            {
                LoadingMask.Visibility = Visibility.Collapsed;
                if (!e.IsSuccess)
                {
                    MessageBox.Show(this, "课件加载失败，请检查文件是否完整。",
                        "讲题课件", MessageBoxButton.OK, MessageBoxImage.Warning);
                    Close();
                    return;
                }
                try { await core.ExecuteScriptAsync(BuildOverlayScript()); } catch { /* 注入失败不影响播放 */ }
                PushRoundToPage(ClassroomToolsWindow.CurrentRound);
                // 换页 / 重载后把还在用的拍照二维码重新画出来
                if (_boardPhoto is { Url.Length: > 0 } bp) ShowPhotoOverlay(bp.Url, bp.Hint);
                await ApplyFontScaleAsync();
                // 导航到讲评课件 / 返回原课件后，同步侧栏里的上下文（当前页 / 讲评状态）
                try { if (_agentOpen && _agentAttached) AgentPanel.RefreshContext(); } catch { /* 面板未就绪 */ }
            };
            // 整课课件：旧模板的文件按当前模板重编译到播放缓存，库里的文件不动
            core.Navigate(StartUri(WholeLessonHtml.PlayablePath(_htmlPath, this)).AbsoluteUri);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法启动课堂播放：" + ex.GetBaseException().Message,
                "讲题课件", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
    }

    /// <summary>起始页：模板按 URL #N 定位（1 起）；没有指定页时按原样播放。</summary>
    private Uri StartUri(string playablePath)
    {
        var uri = new Uri(playablePath).AbsoluteUri;
        if (_startPage > 0) uri += "#" + _startPage;
        return new Uri(uri);
    }

    private void NavigateBy(int delta)
    {
        if (_playlist is null || _core is null) return;
        var index = _playlist.Index + delta;
        if (index < 0 || index >= _playlist.Paths.Count) return;

        _playlist.Index = index;
        _reviewReturn = null; // 换份课件 = 离开讲评，回到正常连播
        LoadingMask.Visibility = Visibility.Visible;
        try
        {
            // 整课课件：旧模板的文件按当前模板重编译到播放缓存，库里的文件不动
            _core.Navigate(new Uri(WholeLessonHtml.PlayablePath(_playlist.Paths[index], this)).AbsoluteUri);
        }
        catch { LoadingMask.Visibility = Visibility.Collapsed; }
    }

    /// <summary>下课后自动弹课堂表现榜单（今天有记录才弹，没有记录不打扰）。</summary>
    private void ShowClassBoard()
    {
        try
        {
            var today = DateTime.Today;
            if (ClassroomObservationStore.Load(today, today.AddDays(1)).Count == 0) return;
            var board = new ClassroomBoardWindow(MainWindow.Primary);
            board.Show();
            board.Activate();
        }
        catch
        {
            // 榜单失败不影响下课
        }
    }

    private void OpenWhiteboard()
    {
        if (_board is { IsVisible: true })
        {
            _board.Activate();
            return;
        }

        var wasTopmost = Topmost;
        Topmost = false;
        _board = new WhiteboardWindow(this);
        _board.Closed += (_, _) =>
        {
            Topmost = wasTopmost;
            Activate();
        };
        _board.Show();
    }

    /// <summary>课堂工具的点名名单变化：把姓名推给板书页面（解1～解4 显示对应学生）。</summary>
    private void OnToolsRoundChanged(ClassroomToolsWindow.RoundStudent[] names) => PushRoundToPage(names);

    private void PushRoundToPage(ClassroomToolsWindow.RoundStudent[] names)
    {
        if (_core is null) return;
        try
        {
            var json = JsonSerializer.Serialize(names ?? []);
            _ = _core.ExecuteScriptAsync($"window.__novaSetStudents && window.__novaSetStudents({json});");
        }
        catch { /* 页面正在导航：下次注入再补 */ }
    }

    /// <summary>ExecuteScriptAsync 返回的是 JSON 字符串（外层再包一层引号），这里还原成原文。</summary>
    private static string UnquoteJsString(string? js)
    {
        if (string.IsNullOrEmpty(js)) return "";
        try { return JsonSerializer.Deserialize<string>(js) ?? ""; }
        catch { return js; }
    }

    private string BuildOverlayScript()
    {
        var hasPlaylist = _playlist is not null;
        var inReview = _reviewReturn is not null;
        var hasPrev = hasPlaylist && _playlist!.Index > 0 && !inReview;
        var hasNext = hasPlaylist && _playlist!.Index < _playlist.Paths.Count - 1 && !inReview;
        var captionsOn = _captionsOn;
        var immersive = _immersive;
        var agentOpen = _agentOpen;
        var page = hasPlaylist && !inReview ? $"{_playlist!.Index + 1} / {_playlist.Paths.Count}" : "";

        return $$"""
            (function () {
              // 控制条样式：按钮加大、拉开间距，手机 / 触摸屏也好点；投屏模式下整条隐藏
              if (!document.getElementById('nova-overlay-style')) {
                const st = document.createElement('style');
                st.id = 'nova-overlay-style';
                st.textContent = `
                  .nova-ctl { opacity: 1; transition: opacity .15s ease; touch-action: manipulation;
                              -webkit-tap-highlight-color: transparent; }
                  .nova-ctl:hover { opacity: 1; }
                  .nova-dimmer { transition: opacity .28s ease; }
                  body.cast-mode .nova-ctl, body.cast-mode .nova-dimmer {
                    opacity: 0 !important; pointer-events: none !important;
                  }
                  /* 底部一条控制栏：透明容器，按钮自带底色；顶部一条极细进度 */
                  #nova-dock { position: fixed; left: 0; right: 0; bottom: 0; z-index: 2147483647;
                               display: flex; flex-direction: column; align-items: stretch;
                               padding: 0; transition: opacity .28s ease; background: none;
                               font-family: "Microsoft YaHei UI", system-ui, sans-serif; }
                  #nova-dock-progress { padding: 4px 14px 0; }
                  #nova-dock-progress .progress { height: 3px; }
                  #nova-dock-row { display: flex; align-items: center; gap: 10px; padding: 4px 14px 6px;
                                   flex-wrap: wrap; justify-content: space-between; }
                  #nova-dock-left, #nova-dock-tools, #nova-dock-right { display: flex; align-items: center;
                                                                       gap: 6px; flex-wrap: nowrap; }
                  /* 工具组：默认收起，点「工具」在控制栏上方弹出一块面板，省底部空间 */
                  #nova-dock-tools { position: absolute; right: 14px; bottom: calc(100% + 8px);
                                     display: none; flex-wrap: wrap; justify-content: flex-end;
                                     gap: 8px; padding: 10px 12px; max-width: min(94vw, 1180px);
                                     max-height: 58vh; overflow: auto;
                                     border-radius: 14px; background: rgba(12,16,24,.96);
                                     border: 1px solid rgba(255,255,255,.16);
                                     box-shadow: 0 14px 36px rgba(0,0,0,.55); }
                  body.nova-tools-open #nova-dock-tools { display: flex; }
                  #nova-dock-row .nova-sep { width: 1px; height: 18px; background: rgba(255,255,255,.18); margin: 0 4px; }
                  #nova-dock .nova-ctl { padding: 4px 9px !important; min-height: 30px !important;
                                         min-width: 34px !important; font-size: 12.5px !important; border-radius: 8px !important; }
                  #nova-dock .nova-deck-ctrls { display: flex; align-items: center; gap: 6px; }
                  #nova-dock .nova-deck-ctrls .ctrl { padding: 4px 9px; font-size: 12px; border-radius: 8px;
                                                      min-height: 30px; min-width: 46px; }
                  #nova-dock .nova-deck-ctrls .time { font-size: 11.5px; min-width: 82px; }
                  .nova-deck-footer { display: none !important; }
                  #nova-dock .nova-label { color: #fff; font: 600 12.5px "Microsoft YaHei UI", system-ui, sans-serif;
                                           padding: 0 4px; cursor: pointer; white-space: nowrap; }
                  #nova-dock .nova-scope { color: #ffd279; font: 600 11.5px "Microsoft YaHei UI", system-ui, sans-serif;
                                           padding: 1px 7px; border: 1px solid rgba(255,212,121,.4);
                                           border-radius: 999px; white-space: nowrap; }
                  #nova-dock .nova-adj-name { color: rgba(255,255,255,.82);
                                              font: 600 12.5px "Microsoft YaHei UI", system-ui, sans-serif;
                                              max-width: 300px; overflow: hidden; text-overflow: ellipsis;
                                              white-space: nowrap; }
                  #nova-exit { background: rgba(190,32,32,.85) !important; border-color: rgba(255,140,140,.45) !important; }
                  #nova-min { background: rgba(36,60,96,.85) !important; border-color: rgba(150,185,255,.45) !important; }
                  #nova-ai { background: rgba(88,72,190,.9) !important; border-color: rgba(190,180,255,.5) !important; }
                  #nova-ai.on { background: rgba(124,92,255,.98) !important; border-color: #efe9ff !important; }
                  #nova-back { background: rgba(22,101,52,.92) !important; border-color: rgba(134,239,172,.55) !important; }
                  #nova-page { color: rgba(255,255,255,.6) !important;
                               font: 600 12.5px "Microsoft YaHei UI", system-ui, sans-serif !important; }
                  /* 问导航：多问题目在控制栏上方单列一行（1）（2）（3），点一下跳到该问 */
                  #nova-dock-nav { display: none; align-items: center; gap: 8px; padding: 2px 14px 0;
                                   flex-wrap: wrap; font-family: "Microsoft YaHei UI", system-ui, sans-serif; }
                  body.nova-has-parts #nova-dock-nav { display: flex; }
                  #nova-dock-nav .nova-nav-label { color: rgba(255,255,255,.6); font-size: 12.5px;
                                                   font-weight: 600; white-space: nowrap; }
                  #nova-dock-nav .nova-part { appearance: none; padding: 4px 12px; border-radius: 999px;
                                              border: 1px solid rgba(255,255,255,.24);
                                              background: rgba(255,255,255,.07); color: #e6eefc;
                                              font: 600 13px "Microsoft YaHei UI", system-ui, sans-serif;
                                              cursor: pointer; touch-action: manipulation;
                                              -webkit-tap-highlight-color: transparent; }
                  #nova-dock-nav .nova-part:hover { background: rgba(255,255,255,.14); }
                  #nova-dock-nav .nova-part.active { border-color: #ffd279; color: #ffd279;
                                                     background: rgba(255,210,121,.14); }
                  body.nova-touch #nova-dock-nav .nova-part { min-height: 42px; padding: 8px 16px;
                                                              font-size: 15.5px; }
                  #nova-more { display: none; }
                  #nova-more-panel { position: fixed; right: 14px; bottom: 60px; z-index: 2147483647; display: none;
                                     padding: 8px; border-radius: 12px; background: rgba(12,16,24,.96);
                                     border: 1px solid rgba(255,255,255,.18); gap: 6px; flex-wrap: wrap; max-width: 320px; }
                  #nova-more-panel.open { display: flex; }
                  @media (max-width: 1440px) {
                    #nova-dock .nova-opt { display: none !important; }
                    #nova-more { display: inline-flex !important; }
                  }
                  body.nova-dock-folded #nova-dock { display: none; }
                  /* 收起后右下角只留两个小按钮：控制（展开）/ 退出（二次确认） */
                  #nova-fold-bar { display: none; position: fixed; right: 14px; bottom: 10px;
                                   z-index: 2147483647; align-items: center; gap: 6px; }
                  body.nova-dock-folded #nova-fold-bar { display: flex; }
                  #nova-dock-show, #nova-dock-show-exit, #nova-dock-show-min,
                  #nova-dock-show-ai, #nova-dock-show-back {
                                    padding: 4px 10px; border-radius: 8px; border: 1px solid rgba(255,255,255,.35);
                                    background: rgba(15,18,24,.8); color: #fff; cursor: pointer;
                                    font: 600 12.5px "Microsoft YaHei UI", system-ui, sans-serif;
                                    min-height: 30px; touch-action: manipulation;
                                    -webkit-tap-highlight-color: transparent; }
                  #nova-dock-show-exit { background: rgba(190,32,32,.85) !important;
                                         border-color: rgba(255,140,140,.45) !important; }
                  #nova-dock-show-ai { background: rgba(88,72,190,.9) !important;
                                       border-color: rgba(190,180,255,.5) !important; }
                  #nova-dock-show-ai.on { background: rgba(124,92,255,.98) !important;
                                          border-color: #efe9ff !important; }
                  #nova-dock-show-back { background: rgba(22,101,52,.92) !important;
                                         border-color: rgba(134,239,172,.55) !important; }
                  /* 调整模式：选中任意文字 / 图形后可拖动、缩放、单独调字号 */
                  body.nova-adjusting .nova-dimmer { opacity: 1 !important; }
                  body.nova-adjusting #stage { cursor: default !important; }
                  .nova-sel { outline: 2px dashed #ffd279 !important; outline-offset: 3px !important; }
                  #nova-adjust-bar { display: none; gap: 6px; align-items: center; justify-content: center;
                                     flex-wrap: wrap; padding: 0 14px 6px; }
                  body.nova-adjusting #nova-adjust-bar { display: flex; }
                  /* 退出确认：防止点错直接关掉课堂 */
                  #nova-confirm { position: fixed; inset: 0; z-index: 2147483648; display: none;
                                  align-items: center; justify-content: center; background: rgba(3,6,12,.62); }
                  #nova-confirm.open { display: flex; }
                  #nova-confirm .box { width: 380px; max-width: 86vw; padding: 20px 22px; border-radius: 16px;
                                       background: #111827; border: 1px solid rgba(255,255,255,.16);
                                       box-shadow: 0 18px 48px rgba(0,0,0,.55);
                                       font: 500 15px "Microsoft YaHei UI", system-ui, sans-serif; color: #e6eefc; }
                  #nova-confirm h3 { margin: 0 0 8px; font-size: 18px; color: #fff; }
                  #nova-confirm p { margin: 0 0 16px; color: rgba(230,238,252,.72); line-height: 1.6; font-size: 13.5px; }
                  #nova-confirm .row { display: flex; justify-content: flex-end; gap: 10px; }
                  #nova-confirm button { padding: 8px 14px; border-radius: 9px; font: 600 14px inherit; cursor: pointer;
                                         border: 1px solid rgba(255,255,255,.22); background: rgba(255,255,255,.06); color: #e6eefc; }
                  #nova-confirm button.danger { background: #b91c1c; border-color: #ef4444; color: #fff; }
                  /* 一体机 / 触摸屏：控件不再放大到巨大，跟顶部按钮一个量级（手指点得到，又不占地方） */
                  body.nova-touch #nova-dock-row { gap: 8px; padding: 6px 14px 8px; }
                  body.nova-touch #nova-dock-left, body.nova-touch #nova-dock-tools,
                  body.nova-touch #nova-dock-right { gap: 6px; }
                  body.nova-touch #nova-dock .nova-ctl { min-height: 34px !important; min-width: 40px !important;
                                                        font-size: 13.5px !important; padding: 6px 11px !important;
                                                        border-radius: 9px !important; }
                  body.nova-touch #nova-dock .nova-deck-ctrls { gap: 6px; }
                  body.nova-touch #nova-dock .nova-deck-ctrls .ctrl { min-height: 34px; min-width: 52px;
                                                                      font-size: 13px; padding: 5px 11px;
                                                                      border-radius: 9px; }
                  body.nova-touch #nova-dock .nova-deck-ctrls .time { font-size: 12px; }
                  body.nova-touch #nova-adjust-bar { gap: 8px; padding: 4px 16px 8px; }
                  body.nova-touch #nova-adjust-bar .nova-ctl { min-height: 34px !important; min-width: 40px !important;
                                                               font-size: 13.5px !important; }
                  body.nova-touch #nova-dock-show, body.nova-touch #nova-dock-show-exit,
                  body.nova-touch #nova-dock-show-min {
                                    padding: 6px 11px; font-size: 13.5px; border-radius: 9px; min-height: 34px; }
                  body.nova-touch #nova-more-panel { right: 18px; bottom: 60px; max-width: 420px; gap: 8px; }
                  body.nova-touch #nova-confirm .box { width: 440px; padding: 24px 26px; }
                  body.nova-touch #nova-confirm h3 { font-size: 21px; }
                  body.nova-touch #nova-confirm p { font-size: 15.5px; }
                  body.nova-touch #nova-confirm button { min-height: 52px; padding: 12px 22px; font-size: 17px; }
                  /* 触摸屏上「细选」按钮才出现：手指点哪就选最里面那句（代替 Alt + 点击） */
                  #nova-adj-fine { display: none !important; }
                  body.nova-touch #nova-adj-fine { display: inline-flex !important; }
                  .nova-ctl.on { border-color: #ffd279 !important; color: #ffd279 !important; }
                  /* 放大或调整中：禁用浏览器手势，避免拖动画面时被当成滚动 */
                  body.nova-adjusting #stage, body.nova-zoomed #stage { touch-action: none; }
                  /* 沉浸模式（课件里的「全屏」按钮）：隐藏控制栏，只看课件；右上角留一个退出按钮 */
                  #nova-immersive-exit { display: none; position: fixed; top: 14px; right: 16px; z-index: 2147483647;
                                         padding: 9px 14px; border-radius: 10px; border: 1px solid rgba(255,255,255,.3);
                                         background: rgba(15,18,24,.55); color: #fff; opacity: .6; cursor: pointer;
                                         font: 600 14px "Microsoft YaHei UI", system-ui, sans-serif;
                                         touch-action: manipulation; -webkit-tap-highlight-color: transparent; }
                  #nova-immersive-exit:hover { opacity: 1; }
                  body.nova-touch #nova-immersive-exit { padding: 13px 20px; font-size: 17px; min-height: 50px; }
                  body.nova-immersive #nova-dock, body.nova-immersive #nova-fold-bar,
                  body.nova-immersive #nova-more-panel { display: none !important; }
                `;
                document.head.appendChild(st);
              }
              // 课件里的「暗线薄带」只在播放器里出现（编辑器预览不显示）
              if (document.body && !document.body.classList.contains('nova-player'))
                document.body.classList.add('nova-player');

              // 一体机 / 触摸屏：设备本身支持触摸，或第一次收到触摸时，把底部控件切成大号
              function novaTouchOn() {
                if (document.body && !document.body.classList.contains('nova-touch'))
                  document.body.classList.add('nova-touch');
              }
              if (!window.__novaTouchHook) {
                window.__novaTouchHook = true;
                if ((navigator.maxTouchPoints || 0) > 0) novaTouchOn();
                window.addEventListener('touchstart', novaTouchOn, { capture: true, passive: true });
              }

              function mk(id, text, parent) {
                let b = document.getElementById(id);
                if (!b) {
                  b = document.createElement('button');
                  b.id = id;
                  b.textContent = text;
                  b.className = 'nova-ctl nova-dimmer';
                  Object.assign(b.style, {
                    padding: '6px 12px', borderRadius: '9px',
                    border: '1px solid rgba(255,255,255,.35)',
                    background: 'rgba(15,18,24,.72)', color: '#fff',
                    font: '600 13px "Microsoft YaHei UI", system-ui, sans-serif',
                    cursor: 'pointer', minHeight: '32px', minWidth: '42px'
                  });
                  parent.appendChild(b);
                } else if (b.parentElement !== parent) {
                  parent.appendChild(b);
                }
                return b;
              }

              // 底部一条控制栏：左边是课件自己的播放控制，中间是工具，右边是退出等（全部一行）
              const dock = document.getElementById('nova-dock') || (function () {
                const d = document.createElement('div');
                d.id = 'nova-dock';
                d.className = 'nova-dimmer';
                document.body.appendChild(d);
                return d;
              })();
              const dockProgress = document.getElementById('nova-dock-progress') || (function () {
                const p = document.createElement('div');
                p.id = 'nova-dock-progress';
                dock.appendChild(p);
                return p;
              })();
              const dockRow = document.getElementById('nova-dock-row') || (function () {
                const r = document.createElement('div');
                r.id = 'nova-dock-row';
                dock.appendChild(r);
                return r;
              })();
              const dockLeft = document.getElementById('nova-dock-left') || (function () {
                const g = document.createElement('div');
                g.id = 'nova-dock-left';
                dockRow.appendChild(g);
                return g;
              })();
              const dockTools = document.getElementById('nova-dock-tools') || (function () {
                const g = document.createElement('div');
                g.id = 'nova-dock-tools';
                dockRow.appendChild(g);
                return g;
              })();
              const dockRight = document.getElementById('nova-dock-right') || (function () {
                const g = document.createElement('div');
                g.id = 'nova-dock-right';
                dockRow.appendChild(g);
                return g;
              })();
              const dockDeck = document.getElementById('nova-dock-deck') || (function () {
                const r = document.createElement('div');
                r.id = 'nova-dock-deck';
                dock.appendChild(r);
                return r;
              })();

              const sep = () => {
                const s = document.createElement('span');
                s.className = 'nova-sep';
                return s;
              };

              const prev = mk('nova-prev', '◀ 上一份', dockTools);
              prev.classList.add('nova-opt');
              prev.style.display = '{{(hasPrev ? "block" : "none")}}';
              prev.onclick = () => window.chrome.webview.postMessage('fileprev');

              const next = mk('nova-next', '下一份 ▶', dockTools);
              next.classList.add('nova-opt');
              next.style.display = '{{(hasNext ? "block" : "none")}}';
              next.onclick = () => window.chrome.webview.postMessage('filenext');

              const board = mk('nova-board', '白板', dockTools);
              board.style.display = 'block';
              board.onclick = () => window.chrome.webview.postMessage('whiteboard');
              dockTools.insertBefore(sep(), board);

              // 点名：直接叫出课堂工具（倒计时 / 随机点名 / 小组加分）
              const toolsBtn = mk('nova-tools', '点名', dockTools);
              toolsBtn.title = '课堂工具：倒计时、随机点名、小组加分';
              toolsBtn.onclick = () => window.chrome.webview.postMessage('tools');

              // 拍照到板书：手机扫码拍学生解答，传上来直接铺到黑板
              const photoBtn = mk('nova-photo-btn', '拍照', dockTools);
              photoBtn.title = '手机扫码拍学生解答，直接铺到黑板，随手写批注';
              photoBtn.onclick = () => window.chrome.webview.postMessage('photo');
              photoBtn.style.display = '{{(_isStacked ? "none" : "block")}}';
              // 叠层（放讲评）时，整课模板两侧的「拍照」也一起藏起来
              if ({{(_isStacked ? "true" : "false")}}) {
                const hideCam = document.createElement('style');
                hideCam.textContent = '.edge .ecam{display:none !important}';
                document.head.appendChild(hideCam);
              }

              // 截图 / 录屏：上课时直接在这里发起，截完的贴图会一直浮在板书之上
              const shot = mk('nova-shot', '截图', dockTools);
              shot.title = '选区截图，截完可以拖动、缩放，钉在屏幕上';
              shot.onclick = () => window.chrome.webview.postMessage('capture');

              const recBtn = mk('nova-rec', '录屏', dockTools);
              recBtn.title = '选区录屏（与主窗口录屏按钮一致）';
              recBtn.onclick = () => window.chrome.webview.postMessage('record');

              {{BuildRemoteScript()}}

              {{PhotoOverlayScript}}

              // 投影字号：整份倍率 + 分类倍率（标题 / 题面 / 板书正文 / 提示卡 / 字幕），只放大文字不动画布
              if (!window.__novaFontCfg) {
                window.__novaFontCfg = { base: 1, title: 1, stem: 1, board: 1, answer: 1, figure: 1, callout: 1, caption: 1 };
              }
              if (!window.__novaSetFontScale) {
                window.__novaSetFontScale = function (arg) {
                  var cfg = window.__novaFontCfg;
                  var keys = ['base', 'title', 'stem', 'board', 'answer', 'figure', 'callout', 'caption'];
                  if (typeof arg === 'number') {
                    cfg.base = Math.max(0.8, Math.min(1.4, arg || 1));
                  } else if (arg && typeof arg === 'object') {
                    for (var i0 = 0; i0 < keys.length; i0++) {
                      var k0 = keys[i0];
                      if (arg[k0] == null) continue;
                      cfg[k0] = Math.max(0.6, Math.min(1.8, Number(arg[k0]) || 1));
                    }
                  }
                  if (window.__novaFontPrev) {
                    for (var i = 0; i < window.__novaFontPrev.length; i++) {
                      try {
                        var pe = window.__novaFontPrev[i][0];
                        // 「调整」里单独调过字号的块，不要再被全局字号覆盖
                        if (pe.closest && pe.closest('[data-nova-fs]')) continue;
                        pe.style.fontSize = window.__novaFontPrev[i][1];
                      } catch (e) { }
                    }
                  }
                  window.__novaFontPrev = [];
                  var same = true;
                  for (var i1 = 0; i1 < keys.length; i1++) {
                    if (Math.abs(cfg[keys[i1]] - 1) > 0.005) { same = false; break; }
                  }
                  if (same) return;
                  function catFactor(el) {
                    if (el.closest('.callout,.think,.chip')) return cfg.callout;
                    if (el.closest('.problem,.stem,.question')) return cfg.stem;
                    if (el.closest('.row.answer')) return cfg.answer;
                    if (el.closest('.caption,.foot,.footnote,.motto')) return cfg.caption;
                    if (el.closest('.title,.kicker,.top,.topbar,.head')) return cfg.title;
                    if (el.closest('svg text,.pt-label,.poly-label,.axis-label,.tick-label,.chart-num,.chart-val,.chart-cat,.chart-axis-label,.pie-label,.view-title')) return cfg.figure;
                    return cfg.board;
                  }
                  var root = document.getElementById('stage') || document.body;
                  var nodes = root.querySelectorAll('*');
                  var plan = [];
                  for (var j = 0; j < nodes.length; j++) {
                    var el = nodes[j];
                    if (el.closest && el.closest('[id^="nova-"]')) continue;
                    if (el.closest && el.closest('[data-nova-fs]')) continue;
                    // 连没有直接文字的元素也套一遍：伪元素编号、SVG 标注、公式容器都会跟着宿主字号走
                    var fs = parseFloat(getComputedStyle(el).fontSize);
                    if (!(fs > 0)) continue;
                    var f = cfg.base * catFactor(el);
                    if (Math.abs(f - 1) < 0.005) continue;
                    plan.push([el, fs, el.style.fontSize, f]);
                  }
                  for (var k = 0; k < plan.length; k++) {
                    plan[k][0].style.fontSize = (plan[k][1] * plan[k][3]).toFixed(2) + 'px';
                    window.__novaFontPrev.push([plan[k][0], plan[k][2]]);
                  }
                };
              }

              // 版式预设：只调图文栏宽（不改课件），标准 / 板书优先 / 图文对照
              if (!window.__novaApplyLayout) {
                window.__novaApplyLayout = function (name) {
                  var style = document.getElementById('nova-layout-style');
                  if (!style) {
                    style = document.createElement('style');
                    style.id = 'nova-layout-style';
                    document.head.appendChild(style);
                  }
                  var css = '';
                  if (name === 'board') {
                    css = '#stage:not(.no-figure) .figure{left:36px;width:640px}' +
                          '#stage:not(.no-figure) .board{left:700px;width:1160px}';
                  } else if (name === 'figure') {
                    css = '#stage:not(.no-figure) .figure{left:36px;width:1020px}' +
                          '#stage:not(.no-figure) .board{left:1080px;width:780px}';
                  }
                  style.textContent = css;
                  if (window.__novaApplyZoom && window.__novaView) {
                    window.__novaApplyZoom(window.__novaView.k * 100);
                  }
                };
              }

              // 版式放大：整页等比放大（版式完全不变），100%–200%；放大后拖动查看，并自动跟随当前讲解步骤
              (function () {
                var stage = document.getElementById('stage');
                if (!stage) return;
                var view = window.__novaView || (window.__novaView = { k: 1, cx: 960, cy: 540 });
                function baseScale() {
                  return Math.min(window.innerWidth / 1920, window.innerHeight / 1080) || 1;
                }
                function clampPan() {
                  if (view.k <= 1.001) { view.cx = 960; view.cy = 540; return; }
                  var hw = 960 / view.k, hh = 540 / view.k;
                  view.cx = Math.min(1920 - hw, Math.max(hw, view.cx));
                  view.cy = Math.min(1080 - hh, Math.max(hh, view.cy));
                }
                function styleBox() {
                  var s = document.getElementById('nova-zoom-style');
                  if (!s) {
                    s = document.createElement('style');
                    s.id = 'nova-zoom-style';
                    document.head.appendChild(s);
                  }
                  return s;
                }
                function applyZoom() {
                  if (Math.abs(view.k - 1) < 0.001) {
                    styleBox().textContent = '';
                    document.body.classList.remove('nova-zoomed');
                    stage.style.cursor = '';
                    return;
                  }
                  clampPan();
                  var s = baseScale() * view.k;
                  var tx = (960 - view.cx) * s, ty = (540 - view.cy) * s;
                  styleBox().textContent =
                    '#stage{transform:translate(' + tx.toFixed(2) + 'px,' + ty.toFixed(2) + 'px) scale(' +
                    s.toFixed(4) + ') !important;transform-origin:center center}';
                  document.body.classList.toggle('nova-zoomed', view.k > 1.001);
                  stage.style.cursor = view.k > 1.001 ? 'grab' : '';
                }
                function bestOn() {
                  var on = stage.querySelectorAll('.on'), best = null, at = -1;
                  for (var i = 0; i < on.length; i++) {
                    var el = on[i];
                    if (el.closest && el.closest('[id^="nova-"]')) continue;
                    var a = parseFloat(el.getAttribute('data-at'));
                    if (!isFinite(a)) { if (!best) best = el; continue; }
                    if (a >= at) { at = a; best = el; }
                  }
                  return best;
                }
                function focus(el) {
                  if (!el || view.k <= 1.001) return;
                  var r = el.getBoundingClientRect(), sr = stage.getBoundingClientRect();
                  if (!r.width && !r.height) return;
                  var s = baseScale() * view.k;
                  view.cx = (r.left + r.width / 2 - (sr.left + sr.width / 2)) / s + 960;
                  view.cy = (r.top + r.height / 2 - (sr.top + sr.height / 2)) / s + 540;
                  applyZoom();
                }
                window.__novaApplyZoom = function (pct) {
                  var k = Math.max(0.8, Math.min(2, (Number(pct) || 100) / 100));
                  var was = view.k;
                  view.k = k;
                  // 标签先更新：即使回到 100%（没有 transform）也要显示准确百分比
                  var l = document.getElementById('nova-zoom-label');
                  if (l) l.textContent = '版式 ' + Math.round(k * 100) + '%';
                  if (Math.abs(k - 1) < 0.001) {
                    view.cx = 960; view.cy = 540;
                    applyZoom();
                    return;
                  }
                  if (was <= 1.001) { view.cx = 960; view.cy = 540; }
                  applyZoom();
                  if (k > 1.001) focus(bestOn());
                };
                window.addEventListener('resize', function () { applyZoom(); });
                try {
                  var zoomTimer = 0;
                  new MutationObserver(function (muts) {
                    if (view.k <= 1.001) return;
                    for (var i = 0; i < muts.length; i++) {
                      if (muts[i].attributeName === 'class') {
                        clearTimeout(zoomTimer);
                        zoomTimer = setTimeout(function () { focus(bestOn()); }, 180);
                        return;
                      }
                    }
                  }).observe(stage, { attributes: true, attributeFilter: ['class'], subtree: true });
                } catch (e) { }
                var drag = null;
                window.addEventListener('pointerdown', function (e) {
                  if (view.k <= 1.001 || !e.isPrimary) return;
                  if (document.body.classList.contains('nova-adjusting')) return;
                  if (e.target.closest && e.target.closest('[id^="nova-"]')) return;
                  drag = { x: e.clientX, y: e.clientY, cx: view.cx, cy: view.cy, moved: 0 };
                  stage.style.cursor = 'grabbing';
                }, true);
                window.addEventListener('pointermove', function (e) {
                  if (!drag) return;
                  var s = baseScale() * view.k;
                  var dx = e.clientX - drag.x, dy = e.clientY - drag.y;
                  drag.moved = Math.max(drag.moved, Math.abs(dx) + Math.abs(dy));
                  view.cx = drag.cx - dx / s;
                  view.cy = drag.cy - dy / s;
                  applyZoom();
                }, true);
                window.addEventListener('pointerup', function () {
                  if (!drag) return;
                  stage.style.cursor = 'grab';
                  if (drag.moved > 8) {
                    var stop = function (ev) {
                      ev.stopPropagation(); ev.preventDefault();
                      window.removeEventListener('click', stop, true);
                    };
                    window.addEventListener('click', stop, true);
                  }
                  drag = null;
                }, true);
                // 放大后禁用课件自带的左右滑动翻页，改由底部按钮 / 方向键翻页，避免和拖动冲突
                window.addEventListener('touchstart', function (e) {
                  if ((view.k > 1.001 || document.body.classList.contains('nova-adjusting')) &&
                      e.touches && e.touches.length === 1 &&
                      !(e.target.closest && e.target.closest('[id^="nova-"]'))) {
                    e.stopPropagation();
                  }
                }, { capture: true, passive: true });
                window.addEventListener('touchmove', function (e) {
                  if (view.k > 1.001 || document.body.classList.contains('nova-adjusting')) {
                    e.preventDefault(); e.stopPropagation();
                  }
                }, { capture: true, passive: false });
              })();

              // 调整模式：点选画面上的任意文字 / 图形，拖动移动、按钮缩放（只在本次播放生效）
              (function () {
                var stage = document.getElementById('stage');
                if (!stage) return;
                var sel = null, list = [], drag = null;
                var fsBase = new WeakMap(), fsPrev = new WeakMap();
                var fine = false; // 触摸屏没有 Alt：用「细选」按钮切换成选最里面的一句
                var UNIT = '.row,.callout,.chip,.think,.problem,.title,.kicker,.figure,.board,.caption,.overlay-card,.footnote';
                function adjusting() { return document.body.classList.contains('nova-adjusting'); }
                function visualScale() {
                  return (Math.min(window.innerWidth / 1920, window.innerHeight / 1080) || 1) *
                    (window.__novaView ? window.__novaView.k : 1);
                }
                function stateOf(el) {
                  for (var i = 0; i < list.length; i++) if (list[i].el === el) return list[i];
                  var st = { el: el, tx: 0, ty: 0, s: 1, fs: 1 };
                  list.push(st);
                  return st;
                }
                function paint(st) {
                  st.el.style.translate = st.tx.toFixed(1) + 'px ' + st.ty.toFixed(1) + 'px';
                  st.el.style.scale = String(st.s);
                }
                function hasText(el) {
                  for (var n = el.firstChild; n; n = n.nextSibling) {
                    if (n.nodeType === 3 && n.nodeValue && n.nodeValue.trim()) return true;
                  }
                  return false;
                }
                // 只调整选中这一块内部的文字（逐元素乘系数，先取基准再统一套用，避免连乘）
                function paintFont(st) {
                  var all = [st.el].concat(Array.prototype.slice.call(st.el.querySelectorAll('*')));
                  var plan = [];
                  for (var i = 0; i < all.length; i++) {
                    var el = all[i];
                    if (el.closest && el.closest('[id^="nova-"]')) continue;
                    // 不要求自己有文字：伪元素、SVG 标注也随宿主字号缩放
                    var base = fsBase.get(el);
                    if (base == null) {
                      base = parseFloat(getComputedStyle(el).fontSize) || 0;
                      if (!base) continue;
                      fsBase.set(el, base);
                      fsPrev.set(el, el.style.fontSize);
                    }
                    plan.push([el, base]);
                  }
                  for (var j = 0; j < plan.length; j++) {
                    plan[j][0].style.fontSize = (plan[j][1] * st.fs).toFixed(2) + 'px';
                    plan[j][0].setAttribute('data-nova-fs', '1');
                  }
                }
                function clearFont(st) {
                  var all = [st.el].concat(Array.prototype.slice.call(st.el.querySelectorAll('*')));
                  for (var i = 0; i < all.length; i++) {
                    var el = all[i];
                    if (fsBase.get(el) == null) continue;
                    el.style.fontSize = fsPrev.get(el) || '';
                    el.removeAttribute('data-nova-fs');
                    fsBase.delete(el);
                    fsPrev.delete(el);
                  }
                }
                function fsLabel(st) {
                  var l = document.getElementById('nova-adj-fs-label');
                  if (l) l.textContent = '字号 ' + Math.round((st && st.fs ? st.fs : 1) * 100) + '%';
                }
                function label(el) {
                  var c = (el.getAttribute && el.getAttribute('class') || '').split(' ')[0];
                  return c || el.tagName.toLowerCase();
                }
                function pick(el) {
                  if (sel) sel.classList.remove('nova-sel');
                  sel = (el && el !== stage) ? el : null;
                  if (sel) {
                    sel.classList.add('nova-sel');
                    sel.style.transformOrigin = 'center center';
                  }
                  var nm = document.getElementById('nova-adjust-name');
                  if (nm) nm.textContent = sel
                    ? ('已选中：' + label(sel) + '（拖动 / 缩放 / 调字号）')
                    : (document.body.classList.contains('nova-touch')
                      ? '先点一下文字或图形（点「细选」可选更细的文字）'
                      : '先点一下文字或图形（Alt + 点击可选更细的文字）');
                  fsLabel(sel ? stateOf(sel) : null);
                }
                window.__novaAdjFine = function () {
                  fine = !fine;
                  var b = document.getElementById('nova-adj-fine');
                  if (b) {
                    b.classList.toggle('on', fine);
                    b.textContent = fine ? '细选 ✓' : '细选';
                  }
                };
                window.__novaToggleAdjust = function () {
                  var next = !adjusting();
                  document.body.classList.toggle('nova-adjusting', next);
                  var b = document.getElementById('nova-adjust');
                  if (b) b.textContent = next ? '完成调整' : '调整';
                  if (!next) pick(null);
                };
                window.__novaAdjMove = function (dx, dy) {
                  if (!sel) return;
                  var st = stateOf(sel);
                  st.tx += dx; st.ty += dy;
                  paint(st);
                };
                window.__novaAdjScale = function (d) {
                  if (!sel) return;
                  var st = stateOf(sel);
                  st.s = Math.max(0.4, Math.min(3, Math.round((st.s + d) * 10) / 10));
                  paint(st);
                };
                window.__novaAdjFont = function (d) {
                  if (!sel) return;
                  var st = stateOf(sel);
                  st.fs = Math.max(0.7, Math.min(2.5, Math.round((st.fs + d) * 100) / 100));
                  paintFont(st);
                  fsLabel(st);
                };
                window.__novaAdjReset = function () {
                  if (!sel) return;
                  var st = stateOf(sel);
                  st.tx = 0; st.ty = 0; st.s = 1; st.fs = 1;
                  paint(st);
                  clearFont(st);
                  fsLabel(st);
                };
                window.__novaAdjResetAll = function () {
                  for (var i = 0; i < list.length; i++) {
                    var st = list[i];
                    st.tx = 0; st.ty = 0; st.s = 1; st.fs = 1;
                    paint(st);
                    clearFont(st);
                  }
                  fsLabel(sel ? stateOf(sel) : null);
                };
                // 选中：优先选一块（行 / 卡片 / 图形）；找不到时退到最近的一段文字，
                // 保证画面上任何文字都能被选中（Alt + 点击可选更细的一段）
                function innermostText(node) {
                  var el = node;
                  while (el && el !== stage) {
                    if (el.nodeType === 1 && hasText(el)) return el;
                    el = el.parentElement;
                  }
                  return null;
                }
                function htmlUnit(el) {
                  // SVG 内部元素不吃独立的 translate / scale，往上归到图形的 HTML 容器
                  while (el && el !== stage && el.namespaceURI && el.namespaceURI.indexOf('svg') >= 0) {
                    el = el.parentElement;
                  }
                  return (el && el !== stage) ? el : null;
                }
                window.addEventListener('pointerdown', function (e) {
                  if (!adjusting()) return;
                  if (e.target.closest && e.target.closest('[id^="nova-"]')) return;
                  var t = null;
                  if (e.altKey || fine) {
                    t = innermostText(e.target);
                  } else {
                    t = e.target.closest ? e.target.closest(UNIT) : null;
                    if (!t) t = innermostText(e.target);
                    if (!t && e.target.closest) t = e.target.closest('[data-at]');
                  }
                  if (t) t = htmlUnit(t) || (e.target.closest ? e.target.closest(UNIT) : null);
                  if (t === stage) t = null;
                  pick(t);
                  if (t) {
                    var st = stateOf(t);
                    // 手指点按会有几像素抖动：移动超过阈值才真正拖，避免一点就错位
                    drag = {
                      ox: e.clientX, oy: e.clientY, st: st,
                      tx: st.tx, ty: st.ty, moved: false
                    };
                    e.stopPropagation();
                    e.preventDefault();
                  }
                }, true);
                window.addEventListener('pointermove', function (e) {
                  if (!drag) return;
                  var dx = e.clientX - drag.ox, dy = e.clientY - drag.oy;
                  if (!drag.moved) {
                    if (Math.abs(dx) + Math.abs(dy) < 6) return;
                    drag.moved = true;
                  }
                  var s = visualScale() || 1;
                  drag.st.tx = drag.tx + dx / s;
                  drag.st.ty = drag.ty + dy / s;
                  paint(drag.st);
                  e.stopPropagation();
                }, true);
                window.addEventListener('pointerup', function () { drag = null; }, true);
              })();

              var fontBar = document.getElementById('nova-font-bar');
              if (!fontBar) {
                fontBar = document.createElement('div');
                fontBar.id = 'nova-font-bar';
                Object.assign(fontBar.style, {
                  display: 'flex', alignItems: 'center', gap: '6px'
                });
                dockTools.appendChild(fontBar);
                const scope1 = document.createElement('span');
                scope1.className = 'nova-scope';
                scope1.textContent = '整份';
                scope1.title = '这一组调整影响整份课件；选中某一块后，用第二行单独调它';
                fontBar.appendChild(scope1);
                const fd = mk('nova-font-down', 'A−', fontBar);
                fd.style.minWidth = '52px';
                fd.onclick = function () { window.chrome.webview.postMessage('fontdown'); };
                const fl = document.createElement('span');
                fl.id = 'nova-font-label';
                fl.className = 'nova-dimmer';
                fl.textContent = '字号 {{_fontScalePct}}%';
                fl.title = '双击恢复 100%';
                Object.assign(fl.style, {
                  color: '#fff', font: '600 12.5px "Microsoft YaHei UI", system-ui, sans-serif',
                  padding: '0 6px', cursor: 'pointer', whiteSpace: 'nowrap'
                });
                fl.ondblclick = function () { window.chrome.webview.postMessage('fontreset'); };
                fontBar.appendChild(fl);
                const fu = mk('nova-font-up', 'A+', fontBar);
                fu.style.minWidth = '52px';
                fu.onclick = function () { window.chrome.webview.postMessage('fontup'); };

                fontBar.appendChild(sep());
                const zd = mk('nova-zoom-down', '⊖', fontBar);
                zd.title = '版式缩小（Ctrl + Shift + −）';
                zd.style.minWidth = '48px';
                zd.onclick = function () { window.chrome.webview.postMessage('zoomdown'); };
                const zl = document.createElement('span');
                zl.id = 'nova-zoom-label';
                zl.className = 'nova-dimmer';
                zl.textContent = '版式 {{_zoomPct}}%';
                zl.title = '整页等比放大、版式不变；双击恢复 100%，放大后可拖动查看';
                Object.assign(zl.style, {
                  color: '#fff', font: '600 12.5px "Microsoft YaHei UI", system-ui, sans-serif',
                  padding: '0 6px', cursor: 'pointer', whiteSpace: 'nowrap'
                });
                zl.ondblclick = function () { window.chrome.webview.postMessage('zoomreset'); };
                fontBar.appendChild(zl);
                const zu = mk('nova-zoom-up', '⊕', fontBar);
                zu.title = '版式放大（Ctrl + Shift + =）';
                zu.style.minWidth = '48px';
                zu.onclick = function () { window.chrome.webview.postMessage('zoomup'); };
              } else if (fontBar.parentElement !== dockTools) {
                dockTools.appendChild(fontBar);
              }

              const adjust = mk('nova-adjust', '调整', dockTools);
              adjust.title = '点选画面上的文字 / 图形，拖动或缩放位置（只在本次播放生效，不改课件文件）';
              adjust.onclick = () => { if (window.__novaToggleAdjust) window.__novaToggleAdjust(); };
              dockTools.insertBefore(sep(), adjust);

              const fold = mk('nova-dock-fold', '收起', dockRight);
              fold.title = '收起控制栏（右下角「控制」可再展开）';
              fold.onclick = () => {
                document.body.classList.add('nova-dock-folded');
                try { localStorage.setItem('nova.dock.folded', '1'); } catch (e) {}
              };

              // 工具面板开关：默认收起，点「工具」在控制栏上方展开（白板 / 点名 / 拍照 /
              // 字号 / 版式 / 调整 + 课件页的聚焦 / 跳读 / 等你…），底部只留翻页和环节
              const toolsToggle = mk('nova-dock-tools-toggle', '工具', dockRight);
              toolsToggle.title = '展开 / 收起工具：白板、点名、拍照、截图、录屏、字号、版式、调整…';
              toolsToggle.onclick = function (e) {
                e.stopPropagation();
                const open = document.body.classList.toggle('nova-tools-open');
                toolsToggle.classList.toggle('on', open);
              };
              dockRight.insertBefore(toolsToggle, fold);
              window.addEventListener('pointerdown', function (e) {
                if (!document.body.classList.contains('nova-tools-open')) return;
                if (e.target.closest && e.target.closest('#nova-dock-tools, #nova-dock-tools-toggle')) return;
                document.body.classList.remove('nova-tools-open');
                toolsToggle.classList.remove('on');
              }, true);

              // 退出课堂：二次确认，避免点错直接关掉
              const exit = mk('nova-exit', '退出课堂', dockRight);
              exit.onclick = () => { if (window.__novaConfirmExit) window.__novaConfirmExit(); };

              let page = document.getElementById('nova-page');
              if (!page) {
                page = document.createElement('div');
                page.id = 'nova-page';
                Object.assign(page.style, {
                  position: 'static', color: 'rgba(255,255,255,.75)',
                  font: '600 14px "Microsoft YaHei UI", system-ui, sans-serif',
                  pointerEvents: 'none', padding: '0 6px', whiteSpace: 'nowrap'
                });
                dockRight.appendChild(page);
              } else if (page.parentElement !== dockRight) {
                dockRight.appendChild(page);
              }
              page.className = 'nova-dimmer';
              page.textContent = '{{page}}';
              page.style.display = '{{(hasPlaylist ? "block" : "none")}}';

              // 退出确认浮层：按钮和 Esc 都走这里，避免点错直接关掉课堂
              let confirmBox = document.getElementById('nova-confirm');
              if (!confirmBox) {
                confirmBox = document.createElement('div');
                confirmBox.id = 'nova-confirm';
                confirmBox.innerHTML =
                  '<div class="box"><h3>退出课堂？</h3>' +
                  '<p>将结束本次全屏播放，回到课件库。已生成的内容和成绩不受影响。</p>' +
                  '<div class="row"><button id="nova-confirm-cancel">继续上课</button>' +
                  '<button id="nova-confirm-ok" class="danger">退出课堂</button></div></div>';
                document.body.appendChild(confirmBox);
                confirmBox.addEventListener('click', function (e) {
                  if (e.target === confirmBox) confirmBox.classList.remove('open');
                });
                confirmBox.querySelector('#nova-confirm-ok').onclick = function () {
                  window.chrome.webview.postMessage('exit');
                };
                confirmBox.querySelector('#nova-confirm-cancel').onclick = function () {
                  confirmBox.classList.remove('open');
                };
              }
              window.__novaConfirmExit = function () { confirmBox.classList.add('open'); };

              // 窄屏时把「文件切换 / 遥控 / 编辑」收进「⋯」面板，保证底部只有一行
              let morePanel = document.getElementById('nova-more-panel');
              if (!morePanel) {
                morePanel = document.createElement('div');
                morePanel.id = 'nova-more-panel';
                document.body.appendChild(morePanel);
                [['◀ 上一份', 'nova-prev'], ['下一份 ▶', 'nova-next'],
                 ['遥控', 'nova-remote']].forEach(function (it) {
                  const b = mk('nova-more-' + it[1], it[0], morePanel);
                  b.onclick = function () {
                    const t = document.getElementById(it[1]);
                    if (t) t.click();
                    morePanel.classList.remove('open');
                  };
                });
              }
              const more = mk('nova-more', '⋯', dockRight);
              more.title = '更多（文件切换 / 遥控 / 编辑）';
              more.onclick = function (e) {
                e.stopPropagation();
                morePanel.classList.toggle('open');
              };
              dockRight.insertBefore(more, exit);

              // 最小化到任务栏：切去别的软件处理事情，课件继续播放；点任务栏「课堂播放」回到全屏
              if (!{{(_isStacked ? "true" : "false")}}) {
                // 正在讲评：回来按钮（讲完临时课件回到原课件原页）
                if ({{(inReview ? "true" : "false")}}) {
                  const backBtn = mk('nova-back', '返回原课件', dockRight);
                  backBtn.title = '结束讲评，回到原课件原来的那一页';
                  backBtn.onclick = () => window.chrome.webview.postMessage('backlesson');
                  dockRight.insertBefore(backBtn, exit);
                }
                // 课堂 AI 助手：在「最小化」左边，点开侧栏拍照批改学生解答
                const aiBtn = mk('nova-ai', 'AI', dockRight);
                aiBtn.title = '打开 / 收起 AI 课件助手：拍照批改学生解答，自动生成临时讲评课件';
                aiBtn.onclick = () => window.chrome.webview.postMessage('ai');
                dockRight.insertBefore(aiBtn, exit);
                const minBtn = mk('nova-min', '最小化', dockRight);
                minBtn.title = '最小化到任务栏（课件继续播放，点任务栏图标回到全屏）';
                minBtn.onclick = () => window.chrome.webview.postMessage('minimize');
                dockRight.insertBefore(minBtn, exit);
              }
              window.addEventListener('pointerdown', function (e) {
                if (!morePanel.classList.contains('open')) return;
                if (e.target.closest && e.target.closest('#nova-more-panel, #nova-more')) return;
                morePanel.classList.remove('open');
              }, true);

              // 右下角：控制栏收起后留「控制」（展开）和「退出」（同样二次确认）
              let foldBar = document.getElementById('nova-fold-bar');
              if (!foldBar) {
                foldBar = document.createElement('div');
                foldBar.id = 'nova-fold-bar';
                document.body.appendChild(foldBar);
              }
              let dockShow = document.getElementById('nova-dock-show');
              if (!dockShow) {
                dockShow = document.createElement('button');
                dockShow.id = 'nova-dock-show';
                dockShow.textContent = '控制';
                dockShow.title = '展开底部控制栏';
                dockShow.onclick = () => {
                  document.body.classList.remove('nova-dock-folded');
                  try { localStorage.setItem('nova.dock.folded', '0'); } catch (e) {}
                };
              }
              if (dockShow.parentElement !== foldBar) foldBar.appendChild(dockShow);
              if (!document.getElementById('nova-dock-show-exit')) {
                const foldExit = document.createElement('button');
                foldExit.id = 'nova-dock-show-exit';
                foldExit.textContent = '退出';
                foldExit.title = '退出课堂（会二次确认）';
                foldExit.onclick = () => { if (window.__novaConfirmExit) window.__novaConfirmExit(); };
                foldBar.appendChild(foldExit);
              }
              if (!{{(_isStacked ? "true" : "false")}} && !document.getElementById('nova-dock-show-min')) {
                const foldMin = document.createElement('button');
                foldMin.id = 'nova-dock-show-min';
                foldMin.textContent = '最小化';
                foldMin.title = '最小化到任务栏（课件继续播放）';
                foldMin.onclick = () => window.chrome.webview.postMessage('minimize');
                foldBar.insertBefore(foldMin, document.getElementById('nova-dock-show-exit'));
              }
              if (!{{(_isStacked ? "true" : "false")}}) {
                // 收起状态下同样放「AI」（在最小化左边）与讲评时的「返回原课件」
                const foldBefore = document.getElementById('nova-dock-show-min') ||
                                   document.getElementById('nova-dock-show-exit') || null;
                let foldAi = document.getElementById('nova-dock-show-ai');
                if (!foldAi) {
                  foldAi = document.createElement('button');
                  foldAi.id = 'nova-dock-show-ai';
                  foldAi.textContent = 'AI';
                  foldAi.title = '打开 / 收起 AI 课件助手：拍照批改学生解答';
                  foldAi.onclick = () => window.chrome.webview.postMessage('ai');
                }
                if (foldAi.parentElement !== foldBar) foldBar.insertBefore(foldAi, foldBefore);
                if ({{(inReview ? "true" : "false")}}) {
                  let foldBack = document.getElementById('nova-dock-show-back');
                  if (!foldBack) {
                    foldBack = document.createElement('button');
                    foldBack.id = 'nova-dock-show-back';
                    foldBack.textContent = '返回原课件';
                    foldBack.title = '结束讲评，回到原课件原来的那一页';
                    foldBack.onclick = () => window.chrome.webview.postMessage('backlesson');
                  }
                  if (foldBack.parentElement !== foldBar) foldBar.insertBefore(foldBack, foldBar.firstChild);
                } else {
                  const staleBack = document.getElementById('nova-dock-show-back');
                  if (staleBack && staleBack.parentElement) staleBack.parentElement.removeChild(staleBack);
                }
              }

              // 底部控制条默认收起（整屏沉浸，只留课件）；老师点「控制」展开后本机记住
              let dockFolded = true;
              try { dockFolded = localStorage.getItem('nova.dock.folded') !== '0'; } catch (e) {}
              if (dockFolded) document.body.classList.add('nova-dock-folded');

              // 调整模式的操作条：只作用于「选中的那一块」，与第 1 行的「整份」区分
              let adjBar = document.getElementById('nova-adjust-bar');
              if (!adjBar) {
                adjBar = document.createElement('div');
                adjBar.id = 'nova-adjust-bar';
                dock.insertBefore(adjBar, dockDeck);
                const scope = document.createElement('span');
                scope.className = 'nova-scope';
                scope.textContent = '仅选中块';
                scope.title = '这一行的按钮只影响选中的那一块；上面「整份」才是影响全部';
                adjBar.appendChild(scope);
                const nm = document.createElement('span');
                nm.id = 'nova-adjust-name';
                nm.className = 'nova-adj-name';
                nm.textContent = '先点一下文字或图形（Alt + 点击可选更细的文字）';
                adjBar.appendChild(nm);
                adjBar.appendChild(sep());
                const small = (id, text, title, fn) => {
                  const b = mk(id, text, adjBar);
                  b.title = title;
                  b.onclick = fn;
                  return b;
                };
                // 触摸屏没有 Alt：用「细选」切换成「点哪选最里面那句」，仅触摸屏显示
                small('nova-adj-fine', '细选', '点不到行内某一句时打开：点哪里就选最里面那句',
                  () => window.__novaAdjFine && window.__novaAdjFine());
                adjBar.appendChild(sep());
                small('nova-adj-left', '←', '左移 10 像素', () => window.__novaAdjMove && window.__novaAdjMove(-10, 0));
                small('nova-adj-up', '↑', '上移 10 像素', () => window.__novaAdjMove && window.__novaAdjMove(0, -10));
                small('nova-adj-down', '↓', '下移 10 像素', () => window.__novaAdjMove && window.__novaAdjMove(0, 10));
                small('nova-adj-right', '→', '右移 10 像素', () => window.__novaAdjMove && window.__novaAdjMove(10, 0));
                adjBar.appendChild(sep());
                small('nova-adj-smaller', '缩小', '整块缩小 10%', () => window.__novaAdjScale && window.__novaAdjScale(-0.1));
                small('nova-adj-bigger', '放大', '整块放大 10%', () => window.__novaAdjScale && window.__novaAdjScale(0.1));
                adjBar.appendChild(sep());
                const fsl = document.createElement('span');
                fsl.id = 'nova-adj-fs-label';
                fsl.className = 'nova-label';
                fsl.textContent = '字号 100%';
                fsl.title = '只调整选中这一块里的文字大小，不影响别的元素';
                adjBar.appendChild(fsl);
                small('nova-adj-fs-down', 'A−', '选中文字缩小 5%', () => window.__novaAdjFont && window.__novaAdjFont(-0.05));
                small('nova-adj-fs-up', 'A+', '选中文字放大 5%', () => window.__novaAdjFont && window.__novaAdjFont(0.05));
                adjBar.appendChild(sep());
                small('nova-adj-reset', '还原本块', '只把选中的这一块恢复原样（位置、大小、字号）',
                  () => window.__novaAdjReset && window.__novaAdjReset());
                small('nova-adj-reset-all', '全部还原', '把本次播放里所有调整过的块都恢复原样',
                  () => window.__novaAdjResetAll && window.__novaAdjResetAll());
              }

              // 课件原有底栏：进度条提到控制栏顶部，播放按钮并进同一行（老模板兜底整条搬进来）
              let deckFooter = document.querySelector('#stage .footer') || document.querySelector('.footer');
              if (deckFooter) {
                deckFooter.classList.add('nova-deck-footer');
                const prog = deckFooter.querySelector('.progress');
                if (prog) dockProgress.appendChild(prog);
                const deckCtrls = deckFooter.querySelector('.footer-right');
                if (deckCtrls) {
                  deckCtrls.classList.add('nova-deck-ctrls');
                  dockLeft.appendChild(deckCtrls);
                  const hint = deckFooter.querySelector('.hint');
                  if (hint) hint.style.display = 'none';
                } else if (deckFooter.parentElement !== dockDeck) {
                  dockDeck.appendChild(deckFooter);
                  deckFooter.style.setProperty('display', 'block', 'important');
                }
              }

              // 问导航：多问题目按「（1）（2）（3）」跳转，单问 / 老课件自动不显示
              (function () {
                try {
                  var dbg = window.__NOVA_DEBUG__;
                  // 老课件没有这个调试接口，跳转无从下手：直接不显示导航
                  if (!dbg || typeof dbg.seek !== 'function') return;
                  var lesson = (typeof dbg.lesson === 'function') ? dbg.lesson() : null;
                  var phases = (lesson && lesson.phases) || [];
                  function partNo(label) {
                    if (!label) return '';
                    var m = label.match(/第?\s*[（(]\s*([0-9一二三四五六七八九十]+)\s*[)）]/) ||
                            label.match(/第\s*([一二三四五六七八九十]+)\s*问/);
                    return m ? '（' + m[1] + '）' : '';
                  }
                  var parts = [];
                  for (var i = 0; i < phases.length; i++) {
                    var ph = phases[i];
                    var no = partNo(ph.label);
                    if (!no) continue;
                    var dup = false;
                    for (var d = 0; d < parts.length; d++) if (parts[d].no === no) { dup = true; break; }
                    if (dup) continue;
                    parts.push({ no: no, label: String(ph.label || ''), at: Number(ph.start) || 0 });
                  }
                  // 老课件没有 phases：从板书里的「第（n）问」标题兜底
                  if (parts.length < 2) {
                    var rows = document.querySelectorAll('#stage .board .row.phase, #stage .board .row');
                    for (var r = 0; r < rows.length; r++) {
                      var txt = rows[r].textContent || '';
                      var n2 = partNo(txt);
                      if (!n2) continue;
                      var dup2 = false;
                      for (var d2 = 0; d2 < parts.length; d2++) if (parts[d2].no === n2) { dup2 = true; break; }
                      if (dup2) continue;
                      parts.push({ no: n2, label: txt.trim().slice(0, 40), at: Number(rows[r].getAttribute('data-at')) || 0 });
                    }
                    parts.sort(function (a, b) { return a.at - b.at; });
                  }
                  if (parts.length < 2) return;

                  var nav = document.getElementById('nova-dock-nav');
                  if (!nav) {
                    nav = document.createElement('div');
                    nav.id = 'nova-dock-nav';
                    nav.className = 'nova-dimmer';
                    var lab = document.createElement('span');
                    lab.className = 'nova-nav-label';
                    lab.textContent = '本讲 ' + parts.length + ' 问：';
                    nav.appendChild(lab);
                    for (var k = 0; k < parts.length; k++) {
                      (function (p) {
                        var b = document.createElement('button');
                        b.className = 'nova-part';
                        b.textContent = p.no;
                        b.title = p.label + '（点一下跳到这一问）';
                        b.onclick = function () {
                          try { dbg.seek(Math.max(0, p.at + 0.05)); } catch (e) { }
                          markPart(p.no);
                        };
                        nav.appendChild(b);
                      })(parts[k]);
                    }
                    dock.insertBefore(nav, dockRow);
                  }
                  document.body.classList.add('nova-has-parts');

                  function markPart(no) {
                    var all = nav.querySelectorAll('.nova-part');
                    for (var j = 0; j < all.length; j++) all[j].classList.toggle('active', all[j].textContent === no);
                  }
                  function currentPart() {
                    var now = 0;
                    try { now = (dbg && typeof dbg === 'function') ? Number(dbg().t) || 0 : 0; } catch (e) { }
                    var cur = parts[0].no;
                    for (var j = 0; j < parts.length; j++) if (now >= parts[j].at) cur = parts[j].no;
                    markPart(cur);
                  }
                  setInterval(currentPart, 800);
                  currentPart();
                } catch (e) { }
              })();

              // 字幕：默认关闭（字幕条会压住板书，老师常一手拿笔一手讲）；点课件自带「字幕」或按 C 切换，
              // 开关状态写回设置，下次播放沿用
              if (!document.body.classList.contains('nova-caption-seeded')) {
                document.body.classList.add('nova-caption-seeded');
                if (!{{(captionsOn ? "true" : "false")}}) document.body.classList.add('captions-off');
              }
              var capBtn = document.getElementById('btnCaption');
              function paintCaption() {
                if (!capBtn) return;
                var off = document.body.classList.contains('captions-off');
                capBtn.style.opacity = off ? '.55' : '1';
                capBtn.title = off ? '字幕：关（点一下打开）' : '字幕：开（点一下关闭）';
              }
              paintCaption();
              if (!window.__novaCaptionHook) {
                window.__novaCaptionHook = true;
                var capState = document.body.classList.contains('captions-off');
                new MutationObserver(function () {
                  var off = document.body.classList.contains('captions-off');
                  if (off === capState) return;
                  capState = off;
                  paintCaption();
                  window.chrome.webview.postMessage(off ? 'captionoff' : 'captionon');
                }).observe(document.body, { attributes: true, attributeFilter: ['class'] });
              }

              // 课件里的「全屏」按钮：窗口本身已经是全屏（否则会露出任务栏），
              // 这个按钮改成「沉浸模式」——隐藏控制栏只看课件；再点一次、点右上角或按 Esc 恢复
              if (!window.__novaFsHook) {
                window.__novaFsHook = true;
                window.__novaImmersive = function (on) {
                  document.body.classList.toggle('nova-immersive', on);
                  var b = document.getElementById('btnFull');
                  if (b) {
                    b.textContent = on ? '退出全屏' : '全屏';
                    b.title = on ? '退出全屏（Esc）' : '隐藏控制栏，只看课件';
                  }
                  var x = document.getElementById('nova-immersive-exit');
                  if (x) x.style.display = on ? 'block' : 'none';
                  window.chrome.webview.postMessage(on ? 'immersiveon' : 'immersiveoff');
                };
                var imx = document.getElementById('nova-immersive-exit');
                if (!imx) {
                  imx = document.createElement('button');
                  imx.id = 'nova-immersive-exit';
                  imx.textContent = '退出全屏';
                  imx.onclick = function () { window.__novaImmersive(false); };
                  document.body.appendChild(imx);
                }
                document.addEventListener('click', function (e) {
                  var b = e.target.closest ? e.target.closest('#btnFull') : null;
                  if (!b) return;
                  e.preventDefault();
                  e.stopImmediatePropagation();
                  window.__novaImmersive(!document.body.classList.contains('nova-immersive'));
                }, true);
                if ({{(immersive ? "true" : "false")}}) window.__novaImmersive(true);
              }

              // 鼠标 4 秒不动就淡出，移动或点按再出现；投屏模式下不自动恢复
              const dimmers = () => document.querySelectorAll('.nova-dimmer');
              let novaTimer = null;
              function novaPoke() {
                if (document.body.classList.contains('cast-mode')) return;
                dimmers().forEach(function (el) { el.classList.remove('dim'); });
                clearTimeout(novaTimer);
                novaTimer = setTimeout(function () {
                  dimmers().forEach(function (el) { el.classList.add('dim'); });
                }, 4000);
              }
              window.addEventListener('pointermove', novaPoke, { passive: true });
              window.addEventListener('pointerdown', novaPoke, { passive: true });
              window.addEventListener('keydown', novaPoke);
              novaPoke();

              // AI 侧栏开关状态（按钮高亮 + 文案）：宿主展开 / 收起侧栏时调用
              if (!window.__novaSetAiOpen) {
                window.__novaSetAiOpen = function (open) {
                  const b = document.getElementById('nova-ai');
                  if (b) {
                    b.classList.toggle('on', !!open);
                    b.textContent = open ? 'AI ✓' : 'AI';
                    b.title = open ? '收起 AI 课件助手' : '打开 AI 课件助手：拍照批改学生解答，自动生成临时讲评课件';
                  }
                  const f = document.getElementById('nova-dock-show-ai');
                  if (f) {
                    f.classList.toggle('on', !!open);
                    f.title = open ? '收起 AI 课件助手' : '打开 AI 课件助手：拍照批改学生解答';
                  }
                };
              }
              window.__novaSetAiOpen({{(agentOpen ? "true" : "false")}});

              // 当前页号 / 总页数回报：模板翻页用 history.replaceState 改 location.hash，这里定时比对后通知宿主
              if (!window.__novaPageWatch) {
                window.__novaPageWatch = true;
                (function () {
                  let lastKey = '';
                  function totalPages() {
                    try {
                      return (window.__novaRender && typeof window.__novaRender.count === 'function')
                        ? (window.__novaRender.count() | 0) : 0;
                    } catch (e) { return 0; }
                  }
                  function report() {
                    const total = totalPages();
                    // 没写 hash 的整课课件从第 1 页开始：按 #1 回报
                    const h = location.hash || (total > 0 ? '#1' : '');
                    const key = h + '|' + total;
                    if (key === lastKey) return;
                    lastKey = key;
                    try { window.chrome.webview.postMessage('page:' + h + '|' + total); } catch (e) { }
                  }
                  setInterval(report, 320);
                  report();
                })();
              }

              if (!window.__novaEsc) {
                window.__novaEsc = true;
                window.addEventListener('keydown', function (e) {
                  if (e.key === 'Escape') {
                    const box = document.getElementById('nova-confirm');
                    if (box && box.classList.contains('open')) box.classList.remove('open');
                    else if (document.body.classList.contains('nova-immersive') && window.__novaImmersive)
                      window.__novaImmersive(false);
                    else if (window.__novaConfirmExit) window.__novaConfirmExit();
                  } else if (e.key === 'PageDown' && {{(hasNext ? "true" : "false")}}) {
                    e.preventDefault();
                    window.chrome.webview.postMessage('filenext');
                  } else if (e.key === 'PageUp' && {{(hasPrev ? "true" : "false")}}) {
                    e.preventDefault();
                    window.chrome.webview.postMessage('fileprev');
                  } else if ((e.ctrlKey || e.metaKey) && e.shiftKey && (e.key === '=' || e.key === '+' || e.code === 'Equal')) {
                    e.preventDefault();
                    window.chrome.webview.postMessage('zoomup');
                  } else if ((e.ctrlKey || e.metaKey) && e.shiftKey && (e.key === '-' || e.code === 'Minus' || e.code === 'NumpadSubtract')) {
                    e.preventDefault();
                    window.chrome.webview.postMessage('zoomdown');
                  } else if ((e.ctrlKey || e.metaKey) && (e.key === '=' || e.key === '+' || e.code === 'Equal')) {
                    e.preventDefault();
                    window.chrome.webview.postMessage('fontup');
                  } else if ((e.ctrlKey || e.metaKey) && (e.key === '-' || e.code === 'Minus' || e.code === 'NumpadSubtract')) {
                    e.preventDefault();
                    window.chrome.webview.postMessage('fontdown');
                  } else if ((e.ctrlKey || e.metaKey) && (e.key === '0' || e.code === 'Digit0' || e.code === 'Numpad0')) {
                    e.preventDefault();
                    window.chrome.webview.postMessage('viewreset');
                  } else if (e.key === 'F9') {
                    e.preventDefault();
                    window.chrome.webview.postMessage('whiteboard');
                  } else if (e.key === 'F2') {
                    e.preventDefault();
                    window.chrome.webview.postMessage('edit');
                  }
                });
              }
            })();
            """;
    }

    /// <summary>
    /// 拍照到板书浮层：点「拍照」时在屏幕中央弹二维码，手机扫码直达拍照页；
    /// 照片传到电脑后直接铺到黑板，点「去板书」就切过去写批注。
    /// </summary>
    private const string PhotoOverlayScript = """
        if (!window.__novaPhotoOpen) {
          function phEl(id) { return document.getElementById(id); }
          window.__novaPhotoOpen = function (img, url, hint) {
            let ov = phEl('nova-photo');
            if (!ov) {
              ov = document.createElement('div');
              ov.id = 'nova-photo';
              Object.assign(ov.style, {
                position: 'fixed', inset: '0', zIndex: '2147483647', display: 'none',
                alignItems: 'flex-end', justifyContent: 'flex-end', background: 'transparent',
                padding: '0 18px 96px 0', pointerEvents: 'none',
                font: '500 14px "Microsoft YaHei UI", system-ui, sans-serif'
              });
              const card = document.createElement('div');
              Object.assign(card.style, {
                width: '336px', maxWidth: '92vw', padding: '16px 18px 14px', borderRadius: '16px',
                background: 'rgba(16,23,36,.96)', border: '1px solid rgba(255,255,255,.16)', color: '#e8edf6',
                boxShadow: '0 18px 48px rgba(0,0,0,.55)', textAlign: 'center', pointerEvents: 'auto'
              });
              const h = document.createElement('div');
              h.textContent = '手机扫码 · 拍照到板书';
              Object.assign(h.style, { font: '700 17px "Microsoft YaHei UI",system-ui,sans-serif', marginBottom: '4px' });
              const sub = document.createElement('div');
              sub.textContent = '拍学生的解答 · 传上来直接铺到黑板';
              Object.assign(sub.style, { fontSize: '12px', color: 'rgba(232,237,246,.62)', marginBottom: '12px' });
              const box = document.createElement('div');
              Object.assign(box.style, { background: '#fff', borderRadius: '10px', padding: '8px', display: 'inline-block' });
              const im = document.createElement('img');
              im.id = 'nova-photo-qr';
              Object.assign(im.style, { display: 'block', width: '204px', height: '204px', imageRendering: 'pixelated' });
              box.appendChild(im);
              const tip = document.createElement('div');
              tip.id = 'nova-photo-tip';
              Object.assign(tip.style, {
                marginTop: '10px', fontSize: '12px', lineHeight: '1.65', color: 'rgba(232,237,246,.74)'
              });
              const urlEl = document.createElement('div');
              urlEl.id = 'nova-photo-url';
              Object.assign(urlEl.style, {
                marginTop: '4px', fontSize: '10.5px', color: '#93c5fd', wordBreak: 'break-all', display: 'none'
              });
              const stat = document.createElement('div');
              stat.id = 'nova-photo-stat';
              Object.assign(stat.style, {
                marginTop: '8px', fontSize: '14px', fontWeight: '700', color: '#7fe3c0', minHeight: '20px'
              });
              const row = document.createElement('div');
              Object.assign(row.style, { display: 'flex', gap: '8px', marginTop: '10px' });
              const go = document.createElement('button');
              go.id = 'nova-photo-go';
              go.textContent = '去板书';
              Object.assign(go.style, {
                flex: '1', minHeight: '40px', borderRadius: '10px', border: '0',
                background: '#2563eb', color: '#fff', cursor: 'pointer',
                font: '700 15px "Microsoft YaHei UI",system-ui,sans-serif'
              });
              go.onclick = function () { try { window.chrome.webview.postMessage('photoboard'); } catch (e) { } };
              const closeBtn = document.createElement('button');
              closeBtn.textContent = '关闭';
              Object.assign(closeBtn.style, {
                flex: '0 0 76px', minHeight: '40px', borderRadius: '10px',
                border: '1px solid rgba(255,255,255,.24)', background: 'rgba(255,255,255,.06)',
                color: '#e8edf6', cursor: 'pointer',
                font: '600 13.5px "Microsoft YaHei UI",system-ui,sans-serif'
              });
              closeBtn.onclick = function () {
                window.__novaPhotoClose();
                try { window.chrome.webview.postMessage('photoclose'); } catch (e) { }
              };
              row.appendChild(go);
              row.appendChild(closeBtn);
              card.appendChild(h);
              card.appendChild(sub);
              card.appendChild(box);
              card.appendChild(tip);
              card.appendChild(urlEl);
              card.appendChild(stat);
              card.appendChild(row);
              ov.appendChild(card);
              ov.addEventListener('click', function (e) { e.stopPropagation(); });
              document.body.appendChild(ov);
            }

            const qr = phEl('nova-photo-qr');
            if (qr) {
              qr.src = img || '';
              if (qr.parentElement) qr.parentElement.style.display = img ? 'inline-block' : 'none';
            }
            const tipEl = phEl('nova-photo-tip');
            if (tipEl) tipEl.textContent = hint || '';
            const urlEl = phEl('nova-photo-url');
            if (urlEl) {
              urlEl.textContent = url || '';
              urlEl.style.display = url ? 'block' : 'none';
            }
            ov.style.display = 'flex';
            window.__novaPhotoStatus(0);
          };

          window.__novaPhotoStatus = function (n) {
            const stat = phEl('nova-photo-stat');
            const go = phEl('nova-photo-go');
            if (stat) {
              stat.textContent = n > 0
                ? ('已收到 ' + n + ' 张，已贴到黑板；可以接着拍，或点「去板书」')
                : '等待拍照…';
            }
            if (go) {
              go.style.opacity = '1';
              go.style.cursor = 'pointer';
            }
          };

          window.__novaPhotoClose = function () {
            const ov = phEl('nova-photo');
            if (ov) ov.style.display = 'none';
          };
        }
        """;

    /// <summary>
    /// 遥控按钮与二维码浮层。二维码直接内嵌成 data URI，不依赖页面能否访问本机 HTTP 服务。
    /// 地址优先用云端「一张码」：同网自动回局域网 /hub，跨网进云端兜底页（输入 · 遥控 · 拍照）。
    /// </summary>
    private string BuildRemoteScript()
    {
        var url = "";
        try
        {
            if (SmallExamServer.Shared.EnsureStarted())
                url = MobileHub.EntryUrl; // 统一入口：扫码后选「课堂遥控」
        }
        catch { /* 端口被占用等：下方按未启动提示 */ }

        var isCloud = url.Contains("/api/bridge/go", StringComparison.Ordinal);
        var png = url.Length > 0 ? QrCodeHelper.CreatePng(url, 8) : null;
        var img = png is null ? "" : "data:image/png;base64," + Convert.ToBase64String(png);
        var hint = url.Length == 0
            ? "服务未能启动，手机遥控暂不可用。"
            : SmallExamServer.Shared.LanIp == "127.0.0.1" && !isCloud
                ? "未检测到局域网地址，请先把电脑连上 WiFi 或网线。"
                : "手机扫码即可遥控（输入 · 翻页 · 播放/暂停 · 白板），不在同一 WiFi 也能用。";

        return $$"""
              const remoteUrl = '{{url}}';
              const remoteImg = '{{img}}';
              const rb = mk('nova-remote', '遥控', dockRight);
              rb.classList.add('nova-opt');
              rb.onclick = function () {
                let p = document.getElementById('nova-remote-panel');
                if (!p) {
                  p = document.createElement('div');
                  p.id = 'nova-remote-panel';
                  Object.assign(p.style, {
                    position: 'fixed', right: '18px', top: '76px', zIndex: '2147483647',
                    width: '288px', padding: '16px', borderRadius: '14px',
                    background: 'rgba(12,16,24,.95)', color: '#fff',
                    border: '1px solid rgba(255,255,255,.2)',
                    boxShadow: '0 12px 32px rgba(0,0,0,.45)',
                    font: '500 14px "Microsoft YaHei UI", system-ui, sans-serif',
                    textAlign: 'center', display: 'none'
                  });
                    if (remoteImg) {
                      const im = document.createElement('img');
                      im.src = remoteImg;
                      im.width = 224; im.height = 224;
                      im.style.imageRendering = 'pixelated';
                      im.style.background = '#fff';
                      im.style.borderRadius = '8px';
                      im.style.padding = '8px';
                      p.appendChild(im);
                    }
                    const tip = document.createElement('div');
                    tip.textContent = '{{hint}}';
                    Object.assign(tip.style, { marginTop: '10px', color: 'rgba(255,255,255,.72)', lineHeight: '1.6' });
                    p.appendChild(tip);
                    if (remoteUrl) {
                      const u = document.createElement('div');
                      u.textContent = remoteUrl;
                      Object.assign(u.style, { marginTop: '8px', color: '#93c5fd', wordBreak: 'break-all', fontSize: '12px' });
                      p.appendChild(u);
                    }
                    p.onclick = function (e) { e.stopPropagation(); };
                    document.body.appendChild(p);
                  }
                  p.style.display = p.style.display === 'block' ? 'none' : 'block';
                };
        """;
    }

    // ==================== 课堂 AI 侧栏（IAgentHost / IAgentReviewHost / IAgentPageContextHost） ====================

    /// <summary>当前正在播放的课件路径（连播换份后按队列里的当前份）。</summary>
    private string CurrentPlayPath =>
        _playlist is { Paths.Count: > 0 } && _playlist.Index >= 0 && _playlist.Index < _playlist.Paths.Count
            ? _playlist.Paths[_playlist.Index]
            : _htmlPath;

    private WholeLesson? LoadCurrentLesson()
    {
        var path = CurrentPlayPath;
        if (_lessonCache is not null && string.Equals(_lessonCachePath, path, StringComparison.OrdinalIgnoreCase))
            return _lessonCache;
        WholeLesson? lesson = null;
        try { lesson = CoursewareLibraryWindow.LoadLesson(path); } catch { /* 读不出按无课件数据 */ }
        _lessonCache = lesson;
        _lessonCachePath = path;
        return lesson;
    }

    private AgentPageInfo ComputeCurrentPageInfo()
    {
        var page = Math.Max(1, _currentPageNumber);
        try
        {
            var lesson = LoadCurrentLesson();
            if (lesson is not null) return ClassroomReviewDeck.ReadPage(lesson, page);
        }
        catch { /* 当前页读取失败返回页码 */ }
        return new AgentPageInfo { Page = page };
    }

    public string Scope => "courseware";
    public string? CoursewarePath => CurrentPlayPath;
    public bool SkipCloudModelGate => true;

    public string CoursewareTitle
    {
        get
        {
            try
            {
                var t = LoadCurrentLesson()?.Title ?? "";
                if (!string.IsNullOrWhiteSpace(t)) return t.Trim();
            }
            catch { /* 读不出用文件名 */ }
            try
            {
                var name = Path.GetFileNameWithoutExtension(CurrentPlayPath).Trim();
                if (name.StartsWith("整课-", StringComparison.Ordinal)) name = name[3..];
                return name;
            }
            catch { return ""; }
        }
    }

    public string SelectedPage
    {
        get
        {
            if (_reviewReturn is { } r)
                return (string.IsNullOrWhiteSpace(r.Info.Title) ? $"第 {r.Info.Page} 页" : r.Info.Title) + "（讲评中）";
            try
            {
                var info = ComputeCurrentPageInfo();
                if (!string.IsNullOrWhiteSpace(info.Title)) return info.Title;
                return "第 " + Math.Max(1, _currentPageNumber) + " 页";
            }
            catch { return ""; }
        }
    }

    public AgentPageInfo CurrentPageInfo
    {
        get
        {
            if (_reviewReturn is { } r)
            {
                var head = string.IsNullOrWhiteSpace(r.Info.Context) ? "" : r.Info.Context.TrimEnd() + "\n\n";
                return new AgentPageInfo
                {
                    Page = r.Info.Page,
                    Title = r.Info.Title,
                    Question = r.Info.Question,
                    Answer = r.Info.Answer,
                    Context = head + "（当前正在播放由这批照片生成的临时讲评课件；老师若继续发来解答，仍按上面的原题批改。）",
                };
            }
            return ComputeCurrentPageInfo();
        }
    }

    public Task<string> GetCurrentYamlAsync(CancellationToken ct)
    {
        return OnUiAsync(() =>
        {
            try
            {
                var lesson = LoadCurrentLesson();
                return Task.FromResult(lesson is null ? "" : DeckYaml.Write(lesson));
            }
            catch { return Task.FromResult(""); }
        });
    }

    public Task<AgentApplyOutcome> ApplyYamlAsync(string yaml, string source, string note, CancellationToken ct)
        => Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "课堂播放中不改课件：请退出播放后在整课课件或课件编辑器里修改；这里只做课堂讲评（classroom.review）" });

    public Task<AgentApplyOutcome> GenerateYamlAsync(string yaml, string source, string note, CancellationToken ct)
        => Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "课堂播放中不生成新课件：请到整课课件窗口制作；这里只做课堂讲评（classroom.review）" });

    public Task<AgentApplyOutcome> RevertAsync(string? checkpointId, CancellationToken ct)
        => Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "课堂播放中不支持回退课件：请到整课课件或课件编辑器里操作" });

    public Task<AgentApplyOutcome> OpenCoursewareAsync(string path, CancellationToken ct)
        => Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "课堂播放中不切换课件：请先退出播放，再在课件库 / 整课课件里打开" });

    public Task<string> ConfirmAsync(string tool, string action, string summary, string risk, CancellationToken ct)
        => OnUiAsync(() => AgentPanel.ConfirmAsync(tool, action, summary, risk, ct));

    public Task<string> PlayAsync(int page, CancellationToken ct)
    {
        return OnUiAsync(async () =>
        {
            if (_core is null) return "播放器还在加载，稍后再试";
            try
            {
                if (_reviewReturn is not null)
                {
                    var state = _reviewReturn;
                    _reviewReturn = null;
                    var playable = WholeLessonHtml.PlayablePath(state.Path, this);
                    var target = page > 0 ? page : Math.Max(1, state.Info.Page);
                    var uri = new Uri(playable).AbsoluteUri + "#" + target;
                    LoadingMask.Visibility = Visibility.Visible;
                    _currentPageNumber = 0;
                    _core.Navigate(uri);
                    await WaitForPageAsync(target, 5000, ct);
                }
                else if (page > 0)
                {
                    var err = await JumpToPageAsync(page, ct);
                    if (err.Length > 0) return err;
                }
                return "";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return "切换页失败：" + ex.GetBaseException().Message;
            }
        });
    }

    // ==================== 翻页控制（IAgentPlaybackHost：配合 sleep 做定时自动翻页） ====================

    public Task<string> PlaybackAsync(string action, int page, CancellationToken ct)
    {
        return OnUiAsync(async () =>
        {
            if (_core is null) return "播放器还在加载，稍后再试";
            var act = (action ?? "").Trim().ToLowerInvariant();
            try
            {
                if (act is "next" or "prev")
                {
                    var whole = await IsWholeLessonPageAsync();
                    if (whole && _currentPageTotal > 0)
                    {
                        var target = _currentPageNumber + (act == "next" ? 1 : -1);
                        if (target < 1) return "已经是第一页";
                        if (target > _currentPageTotal) return "已经是最后一页";
                        var jumpErr = await JumpToPageAsync(target, ct);
                        if (jumpErr.Length > 0) return jumpErr;
                        return PageSummary(act == "next" ? "已翻到下一页" : "已回到上一页");
                    }
                    // 非整课课件（如讲题课件）：派发方向键走页面自己的翻页逻辑
                    StepPage(act == "next" ? 1 : -1);
                    await Task.Delay(480, ct);
                    return PageSummary(act == "next" ? "已执行下一页" : "已执行上一页");
                }
                if (act is "first" or "last" or "goto")
                {
                    if (act == "last" && _currentPageTotal <= 0)
                        return "无法跳到最后一页：当前页面不是整课课件，没有页数信息";
                    var target = act == "first" ? 1 : act == "last" ? _currentPageTotal : Math.Max(1, page);
                    var err = await JumpToPageAsync(target, ct);
                    if (err.Length > 0) return err;
                    return PageSummary("已定位到第 " + target + " 页");
                }
                return "不支持的翻页动作：" + action + "（可用 next / prev / first / last / goto）";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return "翻页失败：" + ex.GetBaseException().Message;
            }
        });
    }

    private async Task<bool> IsWholeLessonPageAsync()
    {
        if (_core is null) return false;
        try
        {
            return UnquoteJsString(await _core.ExecuteScriptAsync(
                "String(!!(window.__novaRender && typeof window.__novaRender.goto === 'function'))")) == "true";
        }
        catch { return false; }
    }

    /// <summary>整课课件（含临时讲评 / 临时演示课件）按 #N 定位：改 hash 后刷新，停在目标页且揭示不提前展开。</summary>
    private async Task<string> JumpToPageAsync(int target, CancellationToken ct)
    {
        if (_core is null) return "播放器还在加载，稍后再试";
        if (!await IsWholeLessonPageAsync())
            return "无法按页号跳转：当前页面不是整课课件（可用 next / prev 翻页）";
        var t = Math.Max(1, target);
        if (_currentPageTotal > 0 && t > _currentPageTotal)
            return $"page 超出范围：共 {_currentPageTotal} 页（1–{_currentPageTotal}）";
        if (t == _currentPageNumber && _currentPageTotal > 0) return "";
        _currentPageNumber = 0; // 等新页号回报，避免把旧页号当成已到达
        _ = _core.ExecuteScriptAsync(
            "try{history.replaceState(null,'','#" + t + "');}catch(e){};location.reload();");
        await WaitForPageAsync(t, 5000, ct);
        if (_currentPageNumber != t) _currentPageNumber = t;
        return "";
    }

    private async Task WaitForPageAsync(int target, int timeoutMs, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(200, timeoutMs));
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(120, ct);
            if (_currentPageNumber == target) return;
        }
    }

    private string PageSummary(string prefix)
    {
        var total = _currentPageTotal > 0 ? " / 共 " + _currentPageTotal + " 页" : "";
        return prefix + $"（第 {Math.Max(1, _currentPageNumber)} 页{total}）";
    }

    public Task<string> PlayReviewFileAsync(string htmlPath, string title, CancellationToken ct)
    {
        return OnUiAsync(() =>
        {
            try
            {
                if (_core is null) return Task.FromResult("播放器还在加载，稍后再试");
                if (string.IsNullOrWhiteSpace(htmlPath) || !File.Exists(htmlPath))
                    return Task.FromResult("找不到讲评课件文件");
                // 第一次进入讲评：记住原课件与原页（题目 / 答案快照），讲完点「返回原课件」回到这里
                if (_reviewReturn is null)
                {
                    _reviewReturn = new ReviewReturnState
                    {
                        Path = CurrentPlayPath,
                        Info = ComputeCurrentPageInfo(),
                    };
                }
                LoadingMask.Visibility = Visibility.Visible;
                _currentPageNumber = 1;
                _currentPageTotal = 0;
                var playable = WholeLessonHtml.PlayablePath(htmlPath, this);
                _core.Navigate(new Uri(playable).AbsoluteUri);
                try { if (_agentOpen && _agentAttached) AgentPanel.RefreshContext(); } catch { /* 面板未就绪 */ }
                return Task.FromResult("");
            }
            catch (Exception ex)
            {
                LoadingMask.Visibility = Visibility.Collapsed;
                return Task.FromResult("播放讲评课件失败：" + ex.GetBaseException().Message);
            }
        });
    }

    /// <summary>讲评讲完：回到原课件原来那一页（保留连播队列与当前份）。</summary>
    private void ReturnFromReview()
    {
        var state = _reviewReturn;
        if (state is null) return;
        _reviewReturn = null;
        var page = Math.Max(1, state.Info.Page);
        LoadingMask.Visibility = Visibility.Visible;
        _currentPageNumber = 0;
        _currentPageTotal = 0;
        try
        {
            var playable = WholeLessonHtml.PlayablePath(state.Path, this);
            _core?.Navigate(new Uri(playable).AbsoluteUri + "#" + page);
        }
        catch { LoadingMask.Visibility = Visibility.Collapsed; }
        try { if (_agentOpen && _agentAttached) AgentPanel.RefreshContext(); } catch { /* 面板未就绪 */ }
    }

    private Task<T> OnUiAsync<T>(Func<Task<T>> fn)
    {
        if (Dispatcher.CheckAccess()) return fn();
        return Dispatcher.InvokeAsync(fn).Task.Unwrap();
    }

    /// <summary>底部「AI」按钮：展开 / 收起课堂 AI 助手侧栏（首次展开才创建对话区 WebView2）。</summary>
    private void ToggleAgentPanel()
    {
        if (_isStacked) return;
        _agentOpen = !_agentOpen;
        ApplyAgentLayout();
        if (_agentOpen)
        {
            if (!_agentAttached)
            {
                _agentAttached = true;
                try { AgentPanel.Attach(this); } catch { /* 面板加载失败不影响播放 */ }
            }
            else
            {
                try { AgentPanel.RefreshContext(); } catch { /* 面板未就绪 */ }
            }
        }
        try
        {
            _ = _core?.ExecuteScriptAsync(
                "window.__novaSetAiOpen && window.__novaSetAiOpen(" + (_agentOpen ? "true" : "false") + ");");
        }
        catch { /* 页面已释放 */ }
    }

    private void ApplyAgentLayout()
    {
        var w = AgentPanelLayout.ClampWidth(_agentWidth, ActualWidth > 0 ? ActualWidth : Width);
        AgentCol.Width = _agentOpen ? new GridLength(w) : new GridLength(0);
        AgentSplitCol.Width = _agentOpen ? new GridLength(12) : new GridLength(0);
        AgentSplitter.Visibility = _agentOpen ? Visibility.Visible : Visibility.Collapsed;
        AgentHost.Visibility = _agentOpen ? Visibility.Visible : Visibility.Collapsed;
        AgentPanel.Visibility = _agentOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>面板顶栏「⇔」预设宽度：narrow / normal / wide / half / collapse（一体机触屏不用拖分隔条）。</summary>
    private void AgentWidth_Requested(string action)
    {
        if (_isStacked) return;
        if (string.Equals(action, "collapse", StringComparison.OrdinalIgnoreCase))
        {
            if (_agentOpen) ToggleAgentPanel();
            return;
        }
        var w = AgentPanelLayout.ResolveWidth(action, ActualWidth > 0 ? ActualWidth : Width, DefaultAgentWidth);
        if (w <= 0) return;
        _agentWidth = w;
        if (!_agentOpen) ToggleAgentPanel();
        else AgentCol.Width = new GridLength(w);
        try { AgentUiPrefs.SetPanelWidth("player", w); } catch { /* 忽略 */ }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                // 交给页面弹「退出确认」，避免误按 Esc 直接关掉课堂
                _ = _core?.ExecuteScriptAsync("window.__novaConfirmExit && window.__novaConfirmExit();");
                e.Handled = true;
                return;
            case Key.PageDown:
                if (_playlist is not null && _playlist.Index < _playlist.Paths.Count - 1) NavigateBy(1);
                else StepPage(1);
                e.Handled = true;
                return;
            case Key.PageUp:
                if (_playlist is not null && _playlist.Index > 0) NavigateBy(-1);
                else StepPage(-1);
                e.Handled = true;
                return;
            case Key.F9:
                OpenWhiteboard();
                e.Handled = true;
                return;
            case Key.F2:
                if (_onEdit != null)
                {
                    ReturnToEditor();
                    e.Handled = true;
                }
                return;
        }
        base.OnPreviewKeyDown(e);
    }
}
