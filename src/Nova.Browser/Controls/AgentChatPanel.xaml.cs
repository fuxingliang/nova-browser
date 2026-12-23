using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Nova.Browser.Agent;

namespace Nova.Browser.Controls;

/// <summary>
/// 课件助手对话区（WebView2 承载 HTML/JS）：WPF 只管容器与主题变量，消息全部走 JSON 桥。
/// 可挂进整课课件 / 课件编辑 / 课件库 / 主窗口全局侧栏，共用同一套前端资源。
/// </summary>
public partial class AgentChatPanel : UserControl
{
    private WebView2? _webView;
    private CoreWebView2? _core;
    private IAgentHost? _host;
    private CoursewareAgentService? _service;
    private bool _initStarted;
    private int _maxContextTokens = AgentContextBudget.DefaultMaxTokens;
    private string _historySessionId = "";
    private AgentToastWindow? _toast;
    private bool _askedInRun;
    private string _lastErrorMessage = "";
    private string _photoToken = "";
    private LessonRelay? _photoRelay;
    private int _photoCount;
    private string _photoUrl = "";
    private string _photoHint = "";
    private bool _photoQrVisible;
    private bool _llmHook;
    private bool _sharedHook;
    private Window? _hookedWindow;
    private bool _sawRunStart;

    /// <summary>老师通过面板内「调整宽度」菜单请求宿主调整侧栏宽度（narrow / normal / wide / half / collapse）。</summary>
    public event Action<string>? WidthRequested;

    /// <summary>诊断 / 自检用：当前面板挂载的运行时服务（全进程应为同一实例）。</summary>
    internal CoursewareAgentService? ServiceForCheck => _service;

    /// <summary>自检用：从未显示过的临时面板摘除订阅（不触发共享运行时状态变化）。</summary>
    internal void DetachForCheck()
    {
        HookShared(false);
        UnhookWindow();
        AgentRuntime.Shared.UnregisterPanel(this);
        _host = null;
    }

    public AgentChatPanel()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            DismissToast();
            StopCamera();
            if (_llmHook) { _llmHook = false; LlmProfileCloud.Applied -= OnLlmProfileApplied; }
            HookShared(false);
            UnhookWindow();
            AgentRuntime.Shared.UnregisterPanel(this);
        };
    }

    /// <summary>宿主窗口在 Loaded 后调用：绑定到全进程共享的 AgentRuntime（只上报本面板宿主，不再各自 new service）。</summary>
    public void Attach(IAgentHost host)
    {
        _host = host;
        _service = AgentRuntime.Shared.Service;
        AgentRuntime.Shared.RegisterPanel(this);
        HookShared(true);
        HookWindow();
        // 后台自动打开（ShowActivated=false）的窗口 Attach 不抢焦点宿主；前台窗口或尚未有焦点宿主时才上报
        var win = Window.GetWindow(this);
        if (win is null || win.IsActive || _service.ActiveHost is not Window { IsLoaded: true })
            AgentRuntime.Shared.FocusHost(this, host);
        if (!_llmHook)
        {
            _llmHook = true;
            LlmProfileCloud.Applied += OnLlmProfileApplied;
        }
        ResolveContextLimit();
        // 侧栏类入口（浏览器全局侧栏）打开时才绑定：延迟到这一刻才创建 WebView2
        if (!_initStarted && IsLoaded) _ = EnsureInitAsync();
        if (_core is not null)
        {
            SendState();
            SendHistory(true);
            SendSessions();
            SendPendingAttachments();
        }
    }

    /// <summary>由共享运行时回调：所有存活面板同步同一份会话 / 历史 / 附件 / 模型状态。</summary>
    public void SyncFromRuntime(bool forceHistory)
    {
        if (_core is null || _service is null) return;
        SendState();
        SendHistory(forceHistory);
        SendSessions();
        SendPendingAttachments();
    }

    private void HookShared(bool attach)
    {
        if (attach && !_sharedHook)
        {
            _service ??= AgentRuntime.Shared.Service;
            _service.SharedStateChanged += OnSharedStateChanged;
            _sharedHook = true;
        }
        else if (!attach && _sharedHook)
        {
            if (_service is not null) _service.SharedStateChanged -= OnSharedStateChanged;
            _sharedHook = false;
        }
    }

    private void OnSharedStateChanged(bool forceHistory)
    {
        try { Dispatcher.BeginInvoke(new Action(() => SyncFromRuntime(forceHistory))); } catch { /* 面板销毁中 */ }
    }

    private void HookWindow()
    {
        var win = Window.GetWindow(this);
        if (ReferenceEquals(_hookedWindow, win)) return;
        UnhookWindow();
        if (win is not null)
        {
            win.Activated += OnHostWindowActivated;
            _hookedWindow = win;
        }
    }

    private void UnhookWindow()
    {
        if (_hookedWindow is not null)
        {
            _hookedWindow.Activated -= OnHostWindowActivated;
            _hookedWindow = null;
        }
    }

    private void OnHostWindowActivated(object? sender, EventArgs e)
    {
        // 多窗口同屏时「最后获焦窗口」驱动当前上下文（页码 / 课件路径 / 可用课堂工具），但不切会话、不打断任务
        if (_host is not null) AgentRuntime.Shared.FocusHost(this, _host);
    }

    private void OnLlmProfileApplied()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _service?.ReloadModelFromSettings();
            ResolveContextLimit();
            SendState();
        }));
    }

    /// <summary>当前会话 id（用于把这段对话交接给整课课件窗口继续使用）。</summary>
    public string CurrentSessionId => _service?.CurrentSession?.Id ?? "";

    /// <summary>把当前会话绑定到某份课件，并刷新会话列表（上下文在窗口之间保持连续）。</summary>
    public void BindCurrentSessionToCourseware(string path, string title = "")
    {
        if (_service is null || string.IsNullOrWhiteSpace(path)) return;
        _service.BindCurrentSessionToCourseware(path, title);
        SendState();
        SendSessions();
    }

    /// <summary>采纳另一窗口的会话（整课课件窗口切到全局侧栏刚产出课件的那段对话）。</summary>
    public void AdoptExternalSession(string sessionId)
    {
        if (_service is null || string.IsNullOrWhiteSpace(sessionId) || _service.IsRunning) return;
        if (!_service.AdoptSession(sessionId)) return;
        _historySessionId = "";
        SendState();
        SendHistory(true);
        SendSessions();
        SendPendingAttachments();
    }

    private void OpenModelManager()
    {
        var owner = Window.GetWindow(this) ?? Application.Current?.MainWindow;
        if (owner is null) return;
        var dlg = new MarkingModelWindow(owner);
        dlg.ShowDialog();
        // 添加/删除/修改端点后立即刷新模型列表；当前模型若是被删的端点则回退默认
        _service?.ReloadModelFromSettings();
        _maxContextTokens = _service is not null
            ? AgentContextBudget.CachedMaxTokens(_service.CurrentModel.BaseUrl, _service.CurrentModel.Model)
            : _maxContextTokens;
        ResolveContextLimit();
        SendState();
    }

    /// <summary>宿主转来的高风险确认（如覆盖老师编辑的冲突）：走对话区确认卡，等待老师选择。</summary>
    public Task<string> ConfirmAsync(string tool, string action, string summary, string risk, CancellationToken ct)
    {
        // 即使本面板还没 Attach（或已被隐藏卸载），确认卡也走共享权限闸，由当前可见面板展示
        var service = _service ?? AgentRuntime.Shared.Service;
        return service.RequestGateAsync(tool, action, summary, risk, ct);
    }

    /// <summary>
    /// 刷新模型目录并探测当前模型的上下文窗口（手动设置优先，其次 /api/health、/api/models、/models），
    /// 更新用量悬浮卡与模型设置面板。
    /// </summary>
    private void ResolveContextLimit(bool force = false)
    {
        var cfg = _service?.CurrentModel;
        if (cfg is null) return;
        _maxContextTokens = AgentContextBudget.CachedMaxTokens(cfg.BaseUrl, cfg.Model);
        _ = Task.Run(async () =>
        {
            try
            {
                var svc = _service;
                if (svc is not null) await svc.RefreshModelCatalogAsync();
                if (force) AgentContextBudget.Forget(cfg.BaseUrl, cfg.Model);
                var info = await AgentContextBudget.ResolveContextAsync(cfg.BaseUrl, cfg.Model, force);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    _maxContextTokens = info.MaxTokens;
                    SendState();
                });
            }
            catch { /* 探测失败保持默认值 */ }
        });
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        HookWindow();
        if (_host is null) return;   // 尚未挂载宿主（如侧栏还没打开）：先不创建 WebView2
        AgentRuntime.Shared.RegisterPanel(this);
        HookShared(true);
        if (Window.GetWindow(this) is { IsActive: true }) AgentRuntime.Shared.FocusHost(this, _host);
        await EnsureInitAsync();
    }

    private async Task EnsureInitAsync()
    {
        if (_initStarted) return;
        _initStarted = true;
        await InitAsync();
    }

    private async Task InitAsync()
    {
        try
        {
            var index = EnsureWebFiles();
            _webView = new WebView2();
            WebHost.Child = _webView;
            _webView.CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = Path.Combine(App.DataRoot, "agent-webview2"),
                AdditionalBrowserArguments = "--no-first-run --no-default-browser-check",
            };
            await _webView.EnsureCoreWebView2Async();
            var core = _webView.CoreWebView2;
            _core = core;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            // Ctrl+滚轮 改为页面内「只缩放文字」（app.js 自己接管），关掉 WebView2 自带的整页缩放
            core.Settings.IsZoomControlEnabled = false;
            core.WebMessageReceived += OnWebMessage;
            core.Navigate(new Uri(index).AbsoluteUri);
            LoadingText.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            LoadingText.Text = "课件助手加载失败：" + ex.GetBaseException().Message;
        }
    }

    private static string EnsureWebFiles()
    {
        var dir = Path.Combine(App.DataRoot, "agent-ui");
        Directory.CreateDirectory(dir);
        var asm = typeof(AgentChatPanel).Assembly;
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (!name.StartsWith("Nova.Agent.", StringComparison.Ordinal)) continue;
            var file = name switch
            {
                "Nova.Agent.index.html" => "index.html",
                "Nova.Agent.style.css" => "style.css",
                "Nova.Agent.app.js" => "app.js",
                _ => "",
            };
            if (file.Length == 0) continue;
            using var stream = asm.GetManifestResourceStream(name);
            if (stream is null) continue;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd();
            var target = Path.Combine(dir, file);
            try
            {
                if (!File.Exists(target) || !string.Equals(File.ReadAllText(target, Encoding.UTF8), text, StringComparison.Ordinal))
                    File.WriteAllText(target, text, new UTF8Encoding(false));
            }
            catch { /* 写不了就以现有文件为准 */ }
        }
        return Path.Combine(dir, "index.html");
    }

    private void EmitEvent(JsonObject ev)
    {
        var evType = ev["type"]?.GetValue<string>() ?? "";
        void Send()
        {
            if (evType == "run_start") _sawRunStart = true;
            try
            {
                Post(new JsonObject { ["kind"] = "event", ["event"] = ev });
            }
            catch { /* 面板已关闭 */ }
            // 实时过程事件只同步给本轮所属宿主窗口（避免另一个整课窗口误画别人的草稿直播层）；run_end 收尾隐藏直播层
            if (_host is IAgentLiveHost live && (evType == "live" || evType == "run_end") &&
                ReferenceEquals(_host, _service?.CurrentRunHost))
            {
                try { live.OnAgentLive(ev); } catch { /* 宿主直播失败不影响对话 */ }
            }
            // 中途打开 / 中途才初始化的面板没赶上 run_start：run_end 后用完整会话历史对齐（此刻前端已把 running 置 false）
            if (evType == "run_end")
            {
                if (!_sawRunStart) _ = Dispatcher.BeginInvoke(new Action(() => SendHistory(true)));
                _sawRunStart = false;
            }
            // 上下文压缩后刷新用量条与会话状态
            if (evType == "context_compressed") SendState();
            // 窗口最小化 / 不在前台时：任务完成或需要老师做决定 → 弹 Windows 通知条（多面板只弹一次）
            try { MaybeNotify(evType, ev); } catch { /* 通知失败不影响对话 */ }
        }
        if (Dispatcher.CheckAccess()) Send();
        else Dispatcher.BeginInvoke(Send);
    }

    private void DismissToast()
    {
        try { _toast?.Dismiss(); } catch { /* 已关闭 */ }
        _toast = null;
    }

    /// <summary>任务完成 / 需要决策时弹通知（仅在调用者窗口最小化或不在前台时，避免打扰正在操作的用户）。</summary>
    private void MaybeNotify(string evType, JsonObject ev)
    {
        switch (evType)
        {
            case "run_start":
                _askedInRun = false;
                _lastErrorMessage = "";
                break;
            case "error":
                _lastErrorMessage = ev["message"]?.GetValue<string>() ?? "";
                break;
            case "ask":
                _askedInRun = ShowToast("decision", "需要您做决定",
                    ev["question"]?.GetValue<string>() ?? "智能体正在等待您的选择",
                    "\uE897", "点击返回选择", "ask");
                break;
            case "gate_pending":
                _askedInRun = ShowToast("decision", "需要您确认",
                    ev["summary"]?.GetValue<string>() ?? ev["action"]?.GetValue<string>() ?? "有操作等待您确认",
                    "\uE7BA", "点击返回确认", "gate");
                break;
            case "run_end":
            {
                var status = ev["status"]?.GetValue<string>() ?? "ok";
                var asked = _askedInRun;
                _askedInRun = false;
                if (status == "stopped" || asked) break; // 手动停止 / 决策通知已覆盖本轮
                if (status == "error")
                {
                    ShowToast("error", "任务出错",
                        _lastErrorMessage.Length > 0 ? _lastErrorMessage : "任务执行出错，点击查看详情",
                        "\uE783", "点击返回查看", "run");
                }
                else
                {
                    long elapsed = 0;
                    try { elapsed = ev["elapsedMs"]?.GetValue<long>() ?? 0; } catch { /* 忽略 */ }
                    var duration = FormatElapsed(elapsed);
                    var snippet = LastAssistantSnippet();
                    var body = duration.Length > 0 && snippet.Length > 0 ? duration + " · " + snippet
                        : (snippet.Length > 0 ? snippet : duration);
                    ShowToast("done", "任务已完成", body, "\uE930", "点击返回查看", "run");
                }
                break;
            }
        }
    }

    private bool ShowToast(string kind, string title, string message, string glyph, string hint, string target)
    {
        var win = Window.GetWindow(this);
        if (win is null || !win.IsLoaded || !win.IsVisible) return false;
        // 多面板共享同一事件流时只由一个面板弹通知（本轮发起者 / 第一个存活面板）
        if (!AgentRuntime.Shared.ShouldNotify(this)) return false;
        // 老师正在看这个窗口：不打扰
        if (win.WindowState != WindowState.Minimized && win.IsActive) return false;

        DismissToast();
        var toast = new AgentToastWindow();
        toast.AttachOwner(win);
        toast.Closed += (_, _) => { if (ReferenceEquals(_toast, toast)) _toast = null; };
        _toast = toast;

        var where = (_host?.CoursewareTitle ?? "").Trim();
        var heading = string.IsNullOrWhiteSpace(where) ? title : title + " · " + where;
        var body = (message ?? "").Trim();
        if (body.Length == 0) body = "点击通知返回窗口查看";
        else if (body.Length > 90) body = body[..90] + "…";
        toast.ShowNotice(heading, body, glyph, hint, kind, () =>
        {
            RestoreCallerWindow(win);
            try { Post(new JsonObject { ["kind"] = "focus", ["target"] = target }); } catch { /* 面板已关闭 */ }
        });
        return true;
    }

    private static void RestoreCallerWindow(Window win)
    {
        try
        {
            if (!win.IsVisible) win.Show();
            if (win.WindowState == WindowState.Minimized)
                win.WindowState = WindowMinimizeMemory.Recall(win);
            win.Activate();
            // 被其他应用/置顶窗口盖住时，短暂置顶一次把它带到最前
            if (!win.Topmost)
            {
                win.Topmost = true;
                win.Topmost = false;
            }
            win.Focus();
        }
        catch { /* 窗口可能已关闭 */ }
    }

    private static string FormatElapsed(long ms)
    {
        var sec = Math.Max(0, (int)Math.Round(ms / 1000.0));
        if (sec < 60) return sec + " 秒";
        return $"{sec / 60} 分 {sec % 60} 秒";
    }

    private string LastAssistantSnippet()
    {
        try
        {
            var msgs = _service?.CurrentSession?.Messages;
            if (msgs is null) return "";
            for (var i = msgs.Count - 1; i >= 0; i--)
            {
                var m = msgs[i];
                if (m.Role != "assistant" || m.Hidden || string.IsNullOrWhiteSpace(m.Content)) continue;
                var text = m.Content.Replace("\r", " ").Replace("\n", " ").Replace("**", "")
                    .Replace("`", "").Replace("#", " ").Trim();
                while (text.Contains("  ")) text = text.Replace("  ", " ");
                if (text.Length == 0) continue;
                return text.Length > 46 ? text[..46] + "…" : text;
            }
        }
        catch { /* 摘要失败用默认文案 */ }
        return "";
    }

    private void Post(JsonObject obj)
    {
        _core?.PostWebMessageAsJson(obj.ToJsonString());
    }

    /// <summary>宿主切换了当前课件/选中页后，让面板刷新顶部上下文（会话指针不自动换，模型不用重来）。</summary>
    public void RefreshContext()
    {
        HookWindow();
        if (_host is not null && Window.GetWindow(this) is { IsActive: true, IsVisible: true })
            AgentRuntime.Shared.FocusHost(this, _host);
        SendState();
        SendHistory(false);
        SendSessions();
        SendPendingAttachments();
    }

    private static JsonObject AttachmentJson(AgentAttachment a, bool withThumb)
    {
        var o = new JsonObject
        {
            ["id"] = a.Id,
            ["kind"] = a.Kind,
            ["name"] = a.Name,
            ["mime"] = a.Mime,
            ["size"] = a.Size,
            ["width"] = a.Width,
            ["height"] = a.Height,
        };
        if (withThumb)
        {
            var thumb = AgentAttachmentStore.ThumbnailDataUrl(a);
            if (thumb.Length > 0) o["thumb"] = thumb;
        }
        return o;
    }

    /// <summary>把当前待发送的图片附件（带缩略图 data URL）发给前端预览。</summary>
    private void SendPendingAttachments()
    {
        if (_core is null || _service is null) return;
        var arr = new JsonArray();
        foreach (var a in _service.PendingAttachments) arr.Add(AttachmentJson(a, true));
        Post(new JsonObject { ["kind"] = "pending_attachments", ["attachments"] = arr });
    }

    private void HandleAttachImage(string dataUrl, string name)
    {
        if (_service is null) return;
        try
        {
            var (att, err) = _service.AddAttachment(dataUrl, name);
            if (att is null)
                Post(new JsonObject { ["kind"] = "notice", ["text"] = err.Length > 0 ? err : "添加图片失败" });
            SendPendingAttachments();
        }
        catch (Exception ex)
        {
            Post(new JsonObject { ["kind"] = "notice", ["text"] = "添加图片失败：" + ex.GetBaseException().Message });
        }
    }

    // ── 拍照到输入框：输入框下方「拍照」按钮 → 右下角二维码（同网直连 + 校园云中继）→ 手机照片加入待发送图片 ──

    private async Task StartCameraAsync()
    {
        if (_host is null) return;
        if (_photoToken.Length > 0)
        {
            // 拍照会话保持连接：收起二维码只是隐藏，再点「拍照」重新显示同一个二维码
            _photoQrVisible = true;
            SendPhotoQr(_photoUrl, _photoHint);
            return;
        }
        if (!SmallExamServer.Shared.EnsureStarted())
        {
            Post(new JsonObject { ["kind"] = "notice", ["text"] = "拍照服务启动失败：请检查端口占用后重试（也可用图片按钮从相册选图）" });
            return;
        }
        var token = Guid.NewGuid().ToString("N")[..10];
        _photoToken = token;
        _photoCount = 0;
        SmallExamServer.Shared.AgentPhotoToken = token;
        SmallExamServer.Shared.AgentPhotoReceived += OnAgentPhotoReceived;
        SmallExamServer.Shared.AgentPhotoTextReceived += OnAgentPhotoTextReceived;
        var lanUrl = SmallExamServer.Shared.BaseUrl + "/agentphoto?t=" + token;
        var lanOk = SmallExamServer.Shared.LanIp != "127.0.0.1";
        if (lanOk)
            SendPhotoQr(lanUrl, "手机与电脑连同一个 Wi-Fi；扫码拍照，拍完自动加到输入框（可连续拍多张）。");
        else
        {
            _photoUrl = lanUrl;
            _photoHint = "正在准备拍照码…";
            _photoQrVisible = true;
            Post(new JsonObject { ["kind"] = "photo_qr", ["open"] = true, ["img"] = "", ["hint"] = _photoHint, ["count"] = 0 });
        }
        try
        {
            var relay = new LessonRelay(SmallExamServer.Shared,
                (bytes, ext) => SmallExamServer.Shared.DeliverAgentPhoto(bytes, ext),
                text => SmallExamServer.Shared.DeliverAgentPhotoText(text),
                "agentphoto");
            _photoRelay = relay;
            var relayUrl = await relay.EnsureStartedAsync(lanUrl);
            if (_photoToken != token) return; // 等待外网中继时会话已结束
            if (relayUrl.Length > 0)
            {
                _photoUrl = relayUrl;
                _photoHint = "手机扫码拍照：同一个 Wi-Fi 直连电脑，不同网络自动走外网中继；拍完自动加到输入框。";
                if (_photoQrVisible) SendPhotoQr(_photoUrl, _photoHint);
            }
            else if (!lanOk)
            {
                _photoUrl = "";
                _photoHint = "未检测到局域网地址，且外网中继不可用：请先让电脑连上 Wi-Fi，或登录校园账号后再试。";
                if (_photoQrVisible) SendPhotoQr("", _photoHint);
            }
        }
        catch { /* 外网中继失败：继续用局域网二维码 */ }
    }

    private void SendPhotoQr(string url, string hint)
    {
        _photoUrl = url ?? "";
        _photoHint = hint ?? "";
        _photoQrVisible = true;
        var png = _photoUrl.Length > 0 ? QrCodeHelper.CreatePng(_photoUrl, 8) : null;
        var img = png is null ? "" : "data:image/png;base64," + Convert.ToBase64String(png);
        Post(new JsonObject
        {
            ["kind"] = "photo_qr",
            ["open"] = true,
            ["img"] = img,
            ["url"] = _photoUrl,
            ["hint"] = _photoHint,
            ["count"] = _photoCount,
        });
    }

    private void OnAgentPhotoReceived(LessonPhoto photo)
    {
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                if (_photoToken.Length == 0 || _service is null)
                {
                    try { File.Delete(photo.Path); } catch { /* 会话已关闭 */ }
                    return;
                }
                var dataUrl = BoardPhoneWindow.EncodeJpeg(photo.Path);
                try { File.Delete(photo.Path); } catch { /* 文件被占用就留在临时目录 */ }
                if (dataUrl.Length == 0)
                {
                    Post(new JsonObject { ["kind"] = "notice", ["text"] = "手机照片读不出来，请重拍一张" });
                    return;
                }
                var (att, err) = _service.AddAttachment(dataUrl, "拍照-" + DateTime.Now.ToString("HHmmss") + ".jpg");
                if (att is null)
                {
                    Post(new JsonObject { ["kind"] = "notice", ["text"] = err.Length > 0 ? err : "添加照片失败" });
                    return;
                }
                _photoCount++;
                SendPendingAttachments();
                if (_photoQrVisible)
                    Post(new JsonObject { ["kind"] = "photo_qr", ["open"] = true, ["count"] = _photoCount });
                else
                    Post(new JsonObject { ["kind"] = "notice", ["text"] = $"手机拍来第 {_photoCount} 张照片，已加入输入框（拍照仍保持连接）" });
            }
            catch (Exception ex)
            {
                Post(new JsonObject { ["kind"] = "notice", ["text"] = "添加照片失败：" + ex.GetBaseException().Message });
            }
            await Task.CompletedTask;
        }));
    }

    private void OnAgentPhotoTextReceived(string text)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_photoToken.Length == 0) return;
            try { Post(new JsonObject { ["kind"] = "insert_text", ["text"] = text ?? "" }); } catch { /* 面板已关闭 */ }
        }));
    }

    private void StopCamera()
    {
        var token = _photoToken;
        _photoToken = "";
        _photoCount = 0;
        _photoUrl = "";
        _photoHint = "";
        _photoQrVisible = false;
        if (token.Length > 0)
        {
            SmallExamServer.Shared.AgentPhotoReceived -= OnAgentPhotoReceived;
            SmallExamServer.Shared.AgentPhotoTextReceived -= OnAgentPhotoTextReceived;
            if (SmallExamServer.Shared.AgentPhotoToken == token) SmallExamServer.Shared.AgentPhotoToken = "";
        }
        var relay = _photoRelay;
        _photoRelay = null;
        try { relay?.Stop(); } catch { /* 中继已停止 */ }
        try { Post(new JsonObject { ["kind"] = "photo_qr", ["open"] = false }); } catch { /* 面板已关闭 */ }
    }

    /// <summary>自动分组：同一章节目录下的课件归为一组，组名取目录名（如「第1章 有理数」）；非课件按 scope 分组。</summary>
    private static (string Key, string Label, string CoursewareName) SessionGroupOf(AgentSessionSummary s)
    {
        if (!string.IsNullOrWhiteSpace(s.CoursewarePath))
        {
            var full = s.CoursewarePath;
            var name = Path.GetFileNameWithoutExtension(full);
            if (name.StartsWith("整课-", StringComparison.Ordinal)) name = name[3..];
            var dirName = "";
            var dirFull = "";
            try
            {
                dirFull = Path.GetDirectoryName(full) ?? "";
                if (dirFull.Length > 0)
                    dirName = Path.GetFileName(dirFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            catch { /* ignore */ }
            var generic = dirName.Length == 0 || dirName.Length > 40 ||
                          dirName.Equals("cloud", StringComparison.OrdinalIgnoreCase) ||
                          dirName.Equals("local", StringComparison.OrdinalIgnoreCase) ||
                          dirName.Equals("data", StringComparison.OrdinalIgnoreCase) ||
                          dirName.Equals("courseware", StringComparison.OrdinalIgnoreCase);
            if (!generic)
                return ("dir:" + dirFull.ToLowerInvariant(), dirName, name);
            return ("file:" + full.ToLowerInvariant(), name, name);
        }
        var scope = (s.Scope ?? "").Trim().ToLowerInvariant();
        if (scope == "global") return ("scope:global", "通用助手", "");
        if (scope == "teach") return ("scope:teach", "教学形态", "");
        return ("scope:library", "课件库与工作台", "");
    }

    /// <summary>把所有上下文的历史会话摘要发给前端（对话管理抽屉，自动分组显示，不局限于当前课件）。</summary>
    private void SendSessions()
    {
        if (_core is null || _host is null || _service is null) return;
        try
        {
            _service.SyncContext();
            _service.EnsureSession();
            var list = _service.ListAllSessions();
            var arr = new JsonArray();
            foreach (var s in list)
            {
                var g = SessionGroupOf(s);
                arr.Add(new JsonObject
                {
                    ["id"] = s.Id,
                    ["title"] = s.Title,
                    ["updatedAt"] = s.UpdatedAt,
                    ["createdAt"] = s.CreatedAt,
                    ["messageCount"] = s.MessageCount,
                    ["isEmpty"] = s.IsEmpty,
                    ["status"] = s.Status,
                    ["coursewarePath"] = s.CoursewarePath,
                    ["groupKey"] = g.Key,
                    ["groupLabel"] = g.Label,
                    ["coursewareName"] = g.CoursewareName,
                });
            }
            // 当前空会话（尚未发消息）不在 ListAll 里，仍要出现在列表顶部方便识别
            var cur = _service.CurrentSession;
            if (cur is not null && cur.Messages.Count == 0 && !list.Any(x => string.Equals(x.Id, cur.Id, StringComparison.Ordinal)))
            {
                var g = SessionGroupOf(new AgentSessionSummary
                {
                    Id = cur.Id,
                    Scope = cur.Scope,
                    CoursewarePath = cur.CoursewarePath,
                    WorkspacePath = cur.WorkspacePath,
                });
                arr.Insert(0, new JsonObject
                {
                    ["id"] = cur.Id,
                    ["title"] = cur.Title,
                    ["updatedAt"] = cur.UpdatedAt,
                    ["createdAt"] = cur.CreatedAt,
                    ["messageCount"] = 0,
                    ["isEmpty"] = true,
                    ["status"] = cur.LastStatus,
                    ["coursewarePath"] = cur.CoursewarePath,
                    ["groupKey"] = g.Key,
                    ["groupLabel"] = g.Label,
                    ["coursewareName"] = g.CoursewareName,
                });
            }
            Post(new JsonObject
            {
                ["kind"] = "sessions",
                ["groupLabel"] = _service.ContextLabel(),
                ["currentId"] = _service.CurrentSession?.Id ?? "",
                ["sessions"] = arr,
            });
        }
        catch { /* 列表失败不影响对话 */ }
    }

    /// <summary>
    /// 把会话里已有的问答发回前端（跨窗口 / 重新打开时恢复历史）。
    /// 只在会话变化或 force（页面刚加载）时发，避免每次状态刷新都重建消息流。
    /// </summary>
    private void SendHistory(bool force)
    {
        if (_core is null || _service is null) return;
        var session = _service.CurrentSession;
        if (session is null) return;
        if (!force && string.Equals(session.Id, _historySessionId, StringComparison.Ordinal)) return;
        _historySessionId = session.Id;
        var arr = new JsonArray();
        // 历史回放：用户输入 + 助手的文字叙述（含带工具调用的中间叙述，便于重开后仍能看到任务过程；
        // 工具调用流水不重放，只保留可读的对话内容）
        var visible = session.Messages
            .Where(m => !m.Hidden && !string.IsNullOrWhiteSpace(m.Content) &&
                        (m.Role == "user" || m.Role == "assistant"))
            .TakeLast(200)
            .ToList();
        foreach (var m in visible)
        {
            var mo = new JsonObject { ["role"] = m.Role, ["content"] = m.Content, ["createdAt"] = m.CreatedAt };
            if (m.Attachments is { Count: > 0 })
            {
                var aa = new JsonArray();
                foreach (var a in m.Attachments) aa.Add(AttachmentJson(a, true));
                mo["attachments"] = aa;
            }
            arr.Add(mo);
        }
        var hist = new JsonObject { ["kind"] = "history", ["sessionId"] = session.Id, ["messages"] = arr };
        if (session.Tasks is { Count: > 0 }) hist["tasks"] = AgentEvents.TaskArray(session.Tasks);
        Post(hist);
    }

    private void SendState()
    {
        if (_core is null || _host is null || _service is null) return;
        // 会话按课件共享：先按当前宿主上下文取到对应会话（可能已由另一个窗口更新磁盘）
        _service.SyncContext();
        _service.EnsureSession();
        var models = new JsonArray();
        var index = 0;
        var current = _service.CurrentModel;
        var choices = _service.ModelChoices();
        for (var i = 0; i < choices.Length; i++)
        {
            var ep = choices[i];
            var label = string.IsNullOrWhiteSpace(ep.Name) ? ep.Display : ep.Name;
            var ci = AgentContextBudget.PeekResolution(ep.BaseUrl, ep.Model);
            var manual = AgentContextBudget.ManualLimit(ep.BaseUrl, ep.Model);
            var local = Uri.TryCreate(ep.BaseUrl, UriKind.Absolute, out var uri) && uri.IsLoopback;
            models.Add(new JsonObject
            {
                ["label"] = label,
                ["name"] = label,
                ["model"] = ep.Model,
                ["baseUrl"] = ep.BaseUrl,
                ["local"] = local,
                ["context"] = new JsonObject
                {
                    ["limit"] = manual > 0 ? manual : ci.MaxTokens,
                    ["manual"] = manual,
                    ["auto"] = ci.AutoTokens,
                    ["detected"] = ci.Detected,
                    ["source"] = manual > 0 ? "manual" : ci.Source,
                    ["service"] = ci.Service ?? "",
                },
            });
            if (string.Equals((ep.BaseUrl ?? "").TrimEnd('/'), current.BaseUrl, StringComparison.OrdinalIgnoreCase) &&
                string.Equals((ep.Model ?? "").Trim(), current.Model, StringComparison.OrdinalIgnoreCase))
                index = i;
        }
        var used = AgentContextBudget.UsedTokens(_service.CurrentSession);
        var curRes = AgentContextBudget.PeekResolution(current.BaseUrl, current.Model);
        var curManual = AgentContextBudget.ManualLimit(current.BaseUrl, current.Model);
        var state = new JsonObject
        {
            ["kind"] = "state",
            ["running"] = _service.IsRunning,
            ["readOnlyMode"] = _service.PromptModeForHost(_host) == "browse_ro",
            ["context"] = new JsonObject
            {
                ["title"] = _host.CoursewareTitle,
                ["path"] = _host.CoursewarePath ?? "",
                ["scope"] = _host.Scope,
                ["selectedPage"] = _host.SelectedPage,
            },
            ["contextUsage"] = new JsonObject
            {
                ["usedTokens"] = used,
                ["maxTokens"] = _maxContextTokens,
                ["manual"] = curManual,
                ["autoTokens"] = curRes.AutoTokens,
                ["detected"] = curRes.Detected,
                ["source"] = curManual > 0 ? "manual" : curRes.Source,
                ["service"] = curRes.Service ?? "",
            },
            ["models"] = models,
            ["modelIndex"] = index,
            ["theme"] = ThemeVars(),
            ["approval"] = ApprovalJson(),
            ["dirs"] = AgentUiPrefs.AuthorizedDirsJson(),
            ["webSearch"] = AgentUiPrefs.Load().WebSearch,
        };
        Post(state);
    }

    private static JsonObject ApprovalJson()
    {
        var d = AgentUiPrefs.Load();
        return new JsonObject
        {
            ["mode"] = AgentApproval.Normalize(d.ApprovalMode),
            ["askDelete"] = d.AskDelete,
            ["askConflict"] = d.AskConflict,
            ["askCloud"] = d.AskCloud,
            ["askRawFile"] = d.AskRawFile,
            ["askRename"] = d.AskRename,
            ["concurrency"] = AgentApproval.Concurrency,
        };
    }

    private static JsonObject ThemeVars()
    {
        var vars = new JsonObject();
        void Put(string cssKey, string resKey)
        {
            try
            {
                if (Application.Current?.TryFindResource(resKey) is SolidColorBrush b)
                    vars[cssKey] = $"#{b.Color.R:X2}{b.Color.G:X2}{b.Color.B:X2}";
            }
            catch { /* 资源缺失用前端默认色 */ }
        }
        Put("bg", "Theme.Bg");
        Put("panel", "Theme.Panel");
        Put("panel-alt", "Theme.PanelAlt");
        Put("border", "Theme.Border");
        Put("text", "Theme.TextPrimary");
        Put("text-secondary", "Theme.TextSecondary");
        Put("text-muted", "Theme.TextMuted");
        Put("text-faint", "Theme.TextFaint");
        Put("accent", "Theme.Accent");
        Put("accent-strong", "Theme.AccentStrong");
        Put("danger", "Theme.Danger");
        return vars;
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? raw;
        try { raw = e.TryGetWebMessageAsString(); }
        catch { raw = null; }
        if (string.IsNullOrWhiteSpace(raw))
        {
            try { raw = e.WebMessageAsJson; } catch { raw = null; }
        }
        if (string.IsNullOrWhiteSpace(raw)) return;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            var type = Str(root, "type");
            switch (type)
            {
                case "ready":
                    ResolveContextLimit();
                    SendState();
                    SendHistory(true);
                    SendSessions();
                    SendPendingAttachments();
                    break;
                case "send":
                    _ = HandleSendAsync(Str(root, "text"));
                    break;
                case "attach_image":
                    HandleAttachImage(Str(root, "dataUrl"), Str(root, "name"));
                    break;
                case "start_camera":
                    _ = StartCameraAsync();
                    break;
                case "hide_camera":
                    _photoQrVisible = false;
                    break;
                case "close_camera":
                    StopCamera();
                    break;
                case "remove_attachment":
                    if (_service?.RemovePendingAttachment(Str(root, "id")) == true) SendPendingAttachments();
                    break;
                case "set_web_search":
                {
                    var prefs = AgentUiPrefs.Load();
                    prefs.WebSearch = root.TryGetProperty("on", out var wsv) && wsv.ValueKind == JsonValueKind.True;
                    AgentUiPrefs.Save();
                    SendState();
                    AgentRuntime.Shared.BroadcastState(false);
                    if (prefs.WebSearch && WebResearch.DeepSeekEndpoint() is null)
                    {
                        Post(new JsonObject
                        {
                            ["kind"] = "notice",
                            ["text"] = "联网搜索已开启，但还没配置 DeepSeek Key（点下方模型菜单里的「添加 / 管理云端模型」，添加 https://api.deepseek.com/v1 并填 Key 后才能搜）",
                        });
                    }
                    break;
                }
                case "stop":
                    _service?.Stop();
                    break;
                case "permit":
                    _service?.ResolveGate(Str(root, "permitId"), Str(root, "action"));
                    break;
                case "open_model_manager":
                    OpenModelManager();
                    break;
                case "pick_model":
                    if (root.TryGetProperty("index", out var iv) && iv.TryGetInt32(out var idx) && _service is not null)
                    {
                        var choices = _service.ModelChoices();
                        if (idx >= 0 && idx < choices.Length)
                        {
                            _service.UseModel(choices[idx]);
                            _maxContextTokens = AgentContextBudget.CachedMaxTokens(_service.CurrentModel.BaseUrl, _service.CurrentModel.Model);
                            ResolveContextLimit();
                            SendState();
                        }
                    }
                    break;
                case "set_model_context":
                {
                    if (_service is null) break;
                    var baseUrl = Str(root, "baseUrl");
                    var model = Str(root, "model");
                    var tokens = root.TryGetProperty("tokens", out var tv) && tv.TryGetInt32(out var ti) ? ti : 0;
                    _service.SetContextLimit(baseUrl, model, tokens);
                    var cur = _service.CurrentModel;
                    _maxContextTokens = AgentContextBudget.CachedMaxTokens(cur.BaseUrl, cur.Model);
                    SendState();
                    AgentRuntime.Shared.BroadcastState(false);
                    if (tokens <= 0) ResolveContextLimit(force: true);
                    break;
                }
                case "refresh_model_context":
                    ResolveContextLimit(force: true);
                    SendState();
                    break;
                case "set_approval":
                {
                    var prefs = AgentUiPrefs.Load();
                    var mode = Str(root, "mode");
                    if (mode.Length > 0) prefs.ApprovalMode = AgentApproval.Normalize(mode);
                    if (root.TryGetProperty("flags", out var flags) && flags.ValueKind == JsonValueKind.Object)
                    {
                        bool Flag(string name, bool cur)
                            => flags.TryGetProperty(name, out var fv) &&
                               (fv.ValueKind == JsonValueKind.True || fv.ValueKind == JsonValueKind.False)
                                ? fv.GetBoolean() : cur;
                        prefs.AskDelete = Flag("askDelete", prefs.AskDelete);
                        prefs.AskConflict = Flag("askConflict", prefs.AskConflict);
                        prefs.AskCloud = Flag("askCloud", prefs.AskCloud);
                        prefs.AskRawFile = Flag("askRawFile", prefs.AskRawFile);
                        prefs.AskRename = Flag("askRename", prefs.AskRename);
                    }
                    if (root.TryGetProperty("concurrency", out var cv) && cv.TryGetInt32(out var ci))
                        prefs.Concurrency = Math.Clamp(ci, 1, 12);
                    AgentUiPrefs.Save();
                    SendState();
                    AgentRuntime.Shared.BroadcastState(false);
                    break;
                }
                case "add_authorized_dir":
                {
                    var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择要授权给课件助手的工作目录" };
                    var owner = Window.GetWindow(this);
                    var picked = owner is not null ? dlg.ShowDialog(owner) == true : dlg.ShowDialog() == true;
                    if (picked)
                    {
                        if (AgentUiPrefs.AddAuthorizedDir(dlg.FolderName, out var addErr))
                            SendState();
                        else
                            Post(new JsonObject { ["kind"] = "notice", ["text"] = addErr });
                    }
                    break;
                }
                case "remove_authorized_dir":
                    if (AgentUiPrefs.RemoveAuthorizedDir(Str(root, "path"))) SendState();
                    break;
                case "set_authorized_dir_writable":
                {
                    var writable = root.TryGetProperty("writable", out var wv) && wv.ValueKind == JsonValueKind.True;
                    if (AgentUiPrefs.SetAuthorizedDirWritable(Str(root, "path"), writable)) SendState();
                    break;
                }
                case "revert":
                    _ = HandleRevertAsync(Str(root, "checkpointId"));
                    break;
                case "open_artifact":
                    _ = OpenArtifactAsync(Str(root, "path"), Str(root, "kind"));
                    break;
                case "agent_width":
                    try { WidthRequested?.Invoke(Str(root, "action")); } catch { /* 宿主不支持调整宽度时忽略 */ }
                    break;
                case "compress":
                    if (_service is not null) _ = HandleCompressAsync();
                    break;
                case "list_sessions":
                    SendSessions();
                    break;
                case "new_session":
                    if (_service is null) break;
                    if (_service.IsRunning) { Post(new JsonObject { ["kind"] = "notice", ["text"] = "请先等本轮完成或点停止，再新建对话" }); break; }
                    _service.NewSession(_host);
                    SendState();
                    SendHistory(true);
                    SendSessions();
                    SendPendingAttachments();
                    Post(new JsonObject { ["kind"] = "notice", ["text"] = "已新建对话" });
                    break;
                case "switch_session":
                    if (_service is null) break;
                    if (_service.IsRunning) { Post(new JsonObject { ["kind"] = "notice", ["text"] = "请先等本轮完成或点停止，再切换对话" }); break; }
                    _ = HandleSwitchSessionAsync(Str(root, "id"));
                    break;
                case "rename_session":
                    if (_service is null) break;
                    if (!_service.RenameSession(Str(root, "id"), Str(root, "title")))
                        Post(new JsonObject { ["kind"] = "notice", ["text"] = "重命名失败：标题不能为空" });
                    SendSessions();
                    break;
                case "delete_session":
                    if (_service is null) break;
                    if (_service.IsRunning) { Post(new JsonObject { ["kind"] = "notice", ["text"] = "请先等本轮完成或点停止，再删除对话" }); break; }
                    if (!_service.DeleteSession(Str(root, "id")))
                        Post(new JsonObject { ["kind"] = "notice", ["text"] = "删除失败：对话不存在" });
                    else
                    {
                        SendState();
                        SendHistory(true);
                        SendSessions();
                        SendPendingAttachments();
                    }
                    break;
                case "clear_session":
                    if (_service is null) break;
                    if (_service.IsRunning) { Post(new JsonObject { ["kind"] = "notice", ["text"] = "请先等本轮完成或点停止，再清空对话" }); break; }
                    if (_service.ClearCurrentSession())
                    {
                        SendState();
                        SendHistory(true);
                        SendSessions();
                        SendPendingAttachments();
                        Post(new JsonObject { ["kind"] = "notice", ["text"] = "已清空当前对话" });
                    }
                    break;
                case "clean_empty_sessions":
                    if (_service is null) break;
                    if (_service.IsRunning) { Post(new JsonObject { ["kind"] = "notice", ["text"] = "请先等本轮完成或点停止，再清理空对话" }); break; }
                    var removed = _service.CleanEmptySessions();
                    SendSessions();
                    Post(new JsonObject { ["kind"] = "notice", ["text"] = removed > 0 ? $"已清理 {removed} 个空对话" : "没有可清理的空对话" });
                    break;
                default:
                    break;
            }
        }
        catch { /* 非法消息忽略 */ }
    }

    private async Task HandleSwitchSessionAsync(string id)
    {
        if (_service is null) return;
        try
        {
            var result = await _service.SwitchSessionAsync(id, default, _host);
            if (result.Session is null)
            {
                Post(new JsonObject
                {
                    ["kind"] = "notice",
                    ["text"] = string.IsNullOrWhiteSpace(result.Error) ? "切换对话失败" : result.Error,
                });
                return;
            }
            SendState();
            SendHistory(true);
            SendSessions();
            SendPendingAttachments();
        }
        catch (Exception ex)
        {
            Post(new JsonObject { ["kind"] = "notice", ["text"] = "切换对话失败：" + ex.GetBaseException().Message });
        }
    }

    private async Task HandleCompressAsync()
    {
        if (_service is null) return;
        try
        {
            Post(new JsonObject { ["kind"] = "notice", ["text"] = "正在把早期对话整理成摘要…" });
            var msg = await _service.CompressContextAsync();
            Post(new JsonObject { ["kind"] = "notice", ["text"] = msg });
        }
        catch (Exception ex)
        {
            Post(new JsonObject { ["kind"] = "notice", ["text"] = "压缩失败：" + ex.GetBaseException().Message });
        }
        finally
        {
            SendState();
        }
    }

    private async Task HandleSendAsync(string text)
    {
        // 只发图片时 text 为空：是否允许发送由 service 按待发送附件判断
        if (_service is null) return;
        try
        {
            if (_host is not null) AgentRuntime.Shared.FocusHost(this, _host);
            _service.NotifyUserReplied();
            await _service.SendAsync(text, default, _host);
        }
        catch (Exception ex)
        {
            EmitEvent(AgentEvents.Error("发送失败：" + ex.GetBaseException().Message));
        }
        finally
        {
            // 本轮结束后刷新上下文用量（usage 已回填）与会话列表（标题 / 时间 / 状态）
            SendState();
            SendSessions();
            SendPendingAttachments();
        }
    }

    private async Task OpenArtifactAsync(string path, string kind)
    {
        var full = (path ?? "").Trim();
        if (full.Length == 0 || !File.Exists(full))
        {
            Post(new JsonObject { ["kind"] = "notice", ["text"] = "产物文件不存在（可能已被移动或删除）：" + full });
            return;
        }
        var isHtml = full.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                     full.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
        // 课件类产物优先在 Nova 里打开；这是老师显式点击，所以允许把窗口显示出来（AI 后台读写不弹窗）
        if (isHtml && _host is not null)
        {
            try
            {
                var outcome = await AgentDeckBridge.OpenForUserAsync(Window.GetWindow(this), _host, full, CancellationToken.None);
                if (outcome.Ok) return;
            }
            catch { /* 宿主打开失败时退回默认程序 */ }
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Post(new JsonObject { ["kind"] = "notice", ["text"] = "无法打开产物：" + ex.GetBaseException().Message });
        }
    }

    private async Task HandleRevertAsync(string checkpointId)
    {
        if (_host is null) return;
        try
        {
            var outcome = await _host.RevertAsync(string.IsNullOrWhiteSpace(checkpointId) ? null : checkpointId, CancellationToken.None);
            Post(new JsonObject
            {
                ["kind"] = "notice",
                ["text"] = outcome.Ok ? "已回退到上一版" : (outcome.Error.Length > 0 ? outcome.Error : "回退失败"),
            });
        }
        catch (Exception ex)
        {
            Post(new JsonObject { ["kind"] = "notice", ["text"] = "回退失败：" + ex.GetBaseException().Message });
        }
    }

    private static string Str(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";
}
