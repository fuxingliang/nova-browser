using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Nova.Browser.Agent;

/// <summary>
/// 对话式课件助手的服务外壳：持有会话、权限闸、工具注册与 agent loop。
/// 独立测试 / 验收直接 new 时保持单宿主语义；桌面各入口统一挂到 <see cref="AgentRuntime.Shared"/> 的共享实例（EnableSharedMode）。
/// </summary>
public sealed class CoursewareAgentService
{
    private IAgentHost _host;
    private IAgentHost? _activeHost;
    private IAgentHost? _runHost;
    private readonly object _sinkLock = new();
    private readonly List<Action<JsonObject>> _sinks = new();
    private bool _sharedMode;
    private readonly ToolRegistry _masterTools = new();
    private readonly Dictionary<string, ToolRegistry> _modeToolsCache = new(StringComparer.Ordinal);
    private readonly AgentSessionStore _store = new();
    private readonly ToolRegistry _tools = new();
    private readonly AgentGate _gate;
    private readonly AgentLoop _loop;
    private CancellationTokenSource? _cts;
    private bool _running;
    private AgentModelConfig _model = AgentModelConfig.FromSettings();
    private List<LlmEndpoint> _localCatalog = [];
    private string _localCatalogBase = "";
    private static readonly HttpClient CatalogHttp = new() { Timeout = TimeSpan.FromSeconds(3) };

    public AgentSession? CurrentSession { get; private set; }
    public AgentModelConfig CurrentModel => _model;
    /// <summary>是否真的有一轮对话在执行（跑完后必须回到 false，否则新建/切换会话会被一直拦住）。</summary>
    public bool IsRunning => _running;
    public bool IsSharedMode => _sharedMode;
    /// <summary>共享模式下最近获焦 / 显式操作的宿主；运行中不改变本轮 runHost。</summary>
    public IAgentHost ActiveHost => _activeHost ?? _host;
    /// <summary>本轮正在执行的宿主（run 期间固定，切窗口不打断也不串改工具目标）。</summary>
    public IAgentHost? CurrentRunHost => _runHost;
    /// <summary>当前对话待发送的图片附件（选好还没发送的）。</summary>
    public List<AgentAttachment> PendingAttachments { get; } = [];

    /// <summary>共享模式下共享状态（会话 / 模型 / 待发送附件）变化时触发，参数 = 是否需要强制重放历史。</summary>
    public event Action<bool>? SharedStateChanged;

    public CoursewareAgentService(IAgentHost host, Action<JsonObject> emit)
    {
        _host = host;
        _sinks.Add(emit);
        _gate = new AgentGate(EmitToAll);
        // 全量母工具表：共享模式按形态 / 宿主从这里过滤出本轮可用工具
        Tools.DeckTools.Register(_masterTools);
        _masterTools.Register(Tools.DeckTools.ClassroomReview());
        _masterTools.Register(Tools.DeckTools.ClassroomShow());
        _masterTools.Register(Tools.DeckTools.ClassroomLecture());
        _masterTools.Register(Tools.DeckTools.ClassroomPage());

        // 独立实例保持原行为：所有宿主都注册完整课件工具，课堂工具按宿主能力追加
        Tools.DeckTools.Register(_tools);
        if (host is IAgentReviewHost)
        {
            _tools.Register(Tools.DeckTools.ClassroomReview());
            _tools.Register(Tools.DeckTools.ClassroomShow());
            _tools.Register(Tools.DeckTools.ClassroomLecture());
        }
        if (host is IAgentPlaybackHost) _tools.Register(Tools.DeckTools.ClassroomPage());
        _loop = new AgentLoop(_tools, _gate, _store, () => _model);
    }

    /// <summary>切到全进程共享模式：事件多播、焦点宿主可切换、会话指针只随显式动作变化、工具按形态过滤。</summary>
    internal void EnableSharedMode()
    {
        if (_sharedMode) return;
        _sharedMode = true;
        _activeHost = _host;
        _loop.ToolSetProvider = ctx => ToolsForHost(ctx.Host);
        _loop.PromptModeProvider = ctx => PromptModeForHost(ctx.Host);
    }

    /// <summary>订阅共享事件流（gate_pending / gate_done / delta / run_end 等都会发给所有订阅面板）。</summary>
    public IDisposable Subscribe(Action<JsonObject> sink)
    {
        lock (_sinkLock) _sinks.Add(sink);
        return new Subscription(() =>
        {
            lock (_sinkLock) _sinks.Remove(sink);
        });
    }

    private sealed class Subscription : IDisposable
    {
        private Action? _dispose;
        public Subscription(Action dispose) => _dispose = dispose;
        public void Dispose() { var d = Interlocked.Exchange(ref _dispose, null); d?.Invoke(); }
    }

    private void EmitToAll(JsonObject ev)
    {
        Action<JsonObject>[] snapshot;
        lock (_sinkLock) snapshot = _sinks.ToArray();
        foreach (var s in snapshot)
        {
            try { s(ev); } catch { /* 单个订阅者异常不影响其他面板 */ }
        }
    }

    private void NotifyShared(bool forceHistory)
    {
        if (!_sharedMode) return;
        try { SharedStateChanged?.Invoke(forceHistory); } catch { /* 通知失败不影响状态本身 */ }
    }

    /// <summary>老师在任一面板发出回复：其他面板同步把等待中的提问 / 确认卡标记为已回复（与本地 sendText 行为一致）。</summary>
    public void NotifyUserReplied()
    {
        if (_sharedMode) EmitToAll(new JsonObject { ["type"] = "user_replied" });
    }

    public void SetActiveHost(IAgentHost? host)
    {
        if (host is null) return;
        _activeHost = host;
        if (!_running) _host = host;
    }

    /// <summary>共享模式的提示词模式："browse_ro" = 浏览只读（D2），"classroom" = 课堂限定（D7），null = 默认课件全量。</summary>
    public string? PromptModeForHost(IAgentHost? host)
    {
        if (!_sharedMode || host is null) return null;
        if (host is IAgentReviewHost || host is IAgentPlaybackHost) return "classroom";
        if (Nova.Browser.Shell.ShellModeManager.Current == Nova.Browser.Shell.ShellMode.Browse &&
            (string.Equals(host.Scope, "global", StringComparison.OrdinalIgnoreCase) || host is MainWindow))
            return "browse_ro";
        return null;
    }

    private static readonly HashSet<string> BrowseReadOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "context.get", "web.search", "memory.read", "user.ask",
        "file.list", "file.read", "file.search", "file.hash",
    };

    private static readonly HashSet<string> ClassroomReadOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "context.get", "deck.read", "deck.page", "user.ask", "sleep", "web.search", "memory.read",
        "file.list", "file.read", "file.search", "file.hash",
    };

    /// <summary>共享模式本轮可用工具表：浏览只读 / 课堂限定 / 教学全量（同时约束模型 schema 与工具执行）。</summary>
    public ToolRegistry ToolsForHost(IAgentHost? host)
    {
        if (!_sharedMode || host is null) return _tools;
        var mode = PromptModeForHost(host);
        var review = host is IAgentReviewHost;
        var playback = host is IAgentPlaybackHost;
        var key = mode == "browse_ro" ? "browse_ro"
            : mode == "classroom" ? $"classroom:{(review ? 1 : 0)}{(playback ? 1 : 0)}"
            : "full";
        lock (_modeToolsCache)
        {
            if (_modeToolsCache.TryGetValue(key, out var cached)) return cached;
            var reg = new ToolRegistry();
            foreach (var t in _masterTools.All)
            {
                bool include;
                if (mode == "browse_ro")
                    include = BrowseReadOnlyTools.Contains(t.Name);
                else if (mode == "classroom")
                    include = ClassroomReadOnlyTools.Contains(t.Name) ||
                              (review && t.Name is "classroom.review" or "classroom.show" or "classroom.lecture") ||
                              (playback && t.Name == "classroom.page");
                else
                    include = !t.Name.StartsWith("classroom.", StringComparison.OrdinalIgnoreCase);
                if (include) reg.Register(t);
            }
            _modeToolsCache[key] = reg;
            return reg;
        }
    }

    private string CurrentCoursewarePath => (_host.CoursewarePath ?? "").Trim();

    /// <summary>当前上下文 scope（workbench 与课件库共用 library）。</summary>
    private string ContextScope
    {
        get
        {
            var scope = (_host.Scope ?? "courseware").Trim().ToLowerInvariant();
            if (scope == "workbench") scope = "library";
            if (scope.Length == 0) scope = "courseware";
            return scope;
        }
    }

    /// <summary>对话管理列表的分组标题（按当前上下文）。</summary>
    public string ContextLabel()
    {
        var path = CurrentCoursewarePath;
        if (path.Length > 0)
        {
            var name = _host.CoursewareTitle;
            if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(path);
            return "课件 · " + name;
        }
        return ContextScope switch
        {
            "library" => "课件库与工作台",
            "global" => "通用助手",
            "teach" => "教学形态",
            _ => "未指定课件",
        };
    }

    public void EnsureSession()
    {
        // 运行中不清空 / 切换当前会话：本轮 AgentLoop 正持有该 session，宿主刷新上下文（如保存新课件）不能把它换掉
        if (_running && CurrentSession is not null) return;
        // 共享模式：会话只随显式动作（新建 / 切换 / 删除当前 / 采纳）改变；切窗口只切上下文，不偷偷换对话
        if (_sharedMode && CurrentSession is not null)
        {
            try { CurrentSession = _store.RefreshIfNewer(CurrentSession); } catch { /* 刷新失败沿用内存版本 */ }
            return;
        }
        // 同一段对话可能在别的窗口（如全局侧栏 / 整课窗口）刚继续写过：以磁盘较新的版本为准
        if (CurrentSession is not null)
        {
            try { CurrentSession = _store.RefreshIfNewer(CurrentSession); } catch { /* 刷新失败沿用内存版本 */ }
        }
        var path = CurrentCoursewarePath;
        var scope = ContextScope;
        if (CurrentSession is not null)
        {
            var curScope = NormalizeScope(CurrentSession.Scope);
            if (scope == "courseware")
            {
                // 课件窗口：停留在用户当前选择的对话上。点选别的课件不另开空对话、也不切走，
                // 这样可以用同一段对话跨课件连续做任务（用户仍可手动点「新建对话」）
                if (string.Equals(curScope, "courseware", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(CurrentSession.CoursewarePath) && path.Length > 0)
                        _store.BindCourseware(CurrentSession, path, _host.CoursewareTitle);
                    if (!string.IsNullOrWhiteSpace(CurrentSession.CoursewarePath))
                        _store.RememberLastCourseware(CurrentSession.Id);
                    return;
                }
            }
            else if (string.IsNullOrWhiteSpace(CurrentSession.CoursewarePath) &&
                     string.Equals(curScope, scope, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
        if (scope == "courseware")
        {
            // 窗口刚打开 / 还没有会话：优先恢复上次停留的课程对话；没有历史再按当前课件取会话或新建
            var sticky = _store.LoadLastCourseware();
            if (sticky is not null)
            {
                CurrentSession = sticky;
                return;
            }
            if (path.Length > 0)
            {
                CurrentSession = _store.GetOrCreateForCourseware(path, _host.CoursewareTitle);
                _store.RememberLastCourseware(CurrentSession.Id);
                return;
            }
            // 还没打开任何课件 / 没有教学任务：也必须给一个可用会话，否则对话会静默卡住
            // （先建一个未绑定课件的会话；后续产出或打开课件时再绑定到具体课件）
            CurrentSession = _store.GetOrCreate("courseware", "");
            return;
        }
        // 非课件窗口（通用助手 / 课件库）
        if (path.Length > 0)
        {
            CurrentSession = _store.GetOrCreateForCourseware(path, _host.CoursewareTitle);
            return;
        }
        CurrentSession = _store.GetOrCreate(scope, "");
    }

    private static string NormalizeScope(string? scope)
    {
        var s = (scope ?? "").Trim().ToLowerInvariant();
        if (s == "workbench") s = "library";
        return s;
    }

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase); }
    }

    /// <summary>列出当前上下文下的全部会话摘要（对话管理面板，保留兼容）。</summary>
    public List<AgentSessionSummary> ListSessions(int max = 200)
        => _store.ListForContext(ContextScope, CurrentCoursewarePath, "", max);

    /// <summary>列出所有上下文（各课件 / 章节 / 通用助手 / 课件库）的历史会话，供抽屉自动分组展示。</summary>
    public List<AgentSessionSummary> ListAllSessions(int max = 300)
        => _store.ListAll(max)
            .Where(s => !(s.CoursewarePath ?? "").Contains("nova-agent-reg-", StringComparison.OrdinalIgnoreCase))
            .Take(max)
            .ToList();

    /// <summary>把前端传来的图片 data URL 存成当前对话的待发送附件。</summary>
    public (AgentAttachment? Attachment, string Error) AddAttachment(string dataUrl, string name)
    {
        SyncContext();
        EnsureSession();
        if (CurrentSession is null) return (null, "没有可用的对话");
        if (PendingAttachments.Count >= AgentAttachmentStore.MaxPerMessage)
            return (null, $"一次最多添加 {AgentAttachmentStore.MaxPerMessage} 张图片");
        var a = AgentAttachmentStore.SaveDataUrl(CurrentSession.Id, dataUrl, name, out var error);
        if (a is null) return (null, error);
        PendingAttachments.Add(a);
        NotifyShared(false);
        return (a, "");
    }

    public bool RemovePendingAttachment(string id)
    {
        var idx = PendingAttachments.FindIndex(a => string.Equals(a.Id, id, StringComparison.Ordinal));
        if (idx < 0) return false;
        var a = PendingAttachments[idx];
        PendingAttachments.RemoveAt(idx);
        AgentAttachmentStore.DeleteAttachment(a);
        NotifyShared(false);
        return true;
    }

    public void ClearPendingAttachments(bool deleteFiles = true)
    {
        if (deleteFiles)
            foreach (var a in PendingAttachments) AgentAttachmentStore.DeleteAttachment(a);
        var had = PendingAttachments.Count > 0;
        PendingAttachments.Clear();
        if (had) NotifyShared(false);
    }

    private static string ScopeOf(IAgentHost host)
    {
        var scope = (host.Scope ?? "courseware").Trim().ToLowerInvariant();
        if (scope == "workbench") scope = "library";
        return scope.Length == 0 ? "courseware" : scope;
    }

    /// <summary>在当前上下文里新建一份对话并切过去。</summary>
    public AgentSession NewSession(IAgentHost? contextHost = null)
    {
        ClearPendingAttachments();
        var h = contextHost ?? _host;
        var path = (h.CoursewarePath ?? "").Trim();
        var session = _store.CreateForContext(ScopeOf(h), path, "新对话");
        session.EndpointBase = _model.BaseUrl;
        session.Model = _model.Model;
        _store.Save(session);
        CurrentSession = session;
        NotifyShared(true);
        return session;
    }

    /// <summary>
    /// 切换到任意历史会话（全局历史面板）。若会话属于另一份课件，先让宿主窗口打开那份课件，
    /// 保证界面显示的课件、工具上下文与历史对话一致；宿主打不开时返回错误提示。
    /// </summary>
    public async Task<(AgentSession? Session, string Error)> SwitchSessionAsync(string id, CancellationToken ct = default, IAgentHost? contextHost = null)
    {
        if (IsRunning) return (null, "请先等本轮完成或点停止，再切换对话");
        if (string.IsNullOrWhiteSpace(id)) return (null, "找不到该对话（可能已被删除）");
        var session = _store.LoadById(id);
        if (session is null) return (null, "找不到该对话（可能已被删除）");
        if (_sharedMode)
        {
            ClearPendingAttachments();
            _store.Activate(session);
            CurrentSession = session;
            var h = contextHost ?? ActiveHost;
            var sharedSessionPath = (session.CoursewarePath ?? "").Trim();
            // 在课件窗口里切到另一份课件的对话时顺带切窗口；课堂播放器 / 浏览器不强开、不强切窗口
            if (sharedSessionPath.Length > 0 &&
                string.Equals(h.Scope, "courseware", StringComparison.OrdinalIgnoreCase) &&
                !(h is IAgentReviewHost) &&
                !SamePath(sharedSessionPath, h.CoursewarePath ?? ""))
            {
                try { await h.OpenCoursewareAsync(sharedSessionPath, ct); } catch { /* 打不开仍保留会话切换 */ }
            }
            NotifyShared(true);
            return (session, "");
        }
        ClearPendingAttachments();
        var sessionPath = (session.CoursewarePath ?? "").Trim();
        var hostPath = CurrentCoursewarePath;
        if (sessionPath.Length > 0)
        {
            var sameHost = hostPath.Length > 0 && SamePath(sessionPath, hostPath);
            if (!sameHost)
            {
                // 课件库 / 通用助手窗口没有「当前课件」，跨课件切换会让会话与宿主上下文脱节，
                // 明确提示到整课 / 课件编辑窗口打开该对话
                if (!string.Equals(ContextScope, "courseware", StringComparison.OrdinalIgnoreCase))
                {
                    var cwName = Path.GetFileNameWithoutExtension(sessionPath);
                    if (cwName.StartsWith("整课-", StringComparison.Ordinal)) cwName = cwName[3..];
                    return (null, "该对话属于课件「" + cwName + "」，请到整课课件或课件编辑窗口打开");
                }
                // 先激活目标会话再打开课件：OpenCoursewareAsync 内部的 RefreshContext 就不会把会话切回该课件的默认会话
                var oldSession = CurrentSession;
                _store.Activate(session);
                CurrentSession = session;
                AgentApplyOutcome open;
                try { open = await _host.OpenCoursewareAsync(sessionPath, ct); }
                catch (Exception ex) { open = new AgentApplyOutcome { Ok = false, Error = ex.GetBaseException().Message }; }
                if (!open.Ok)
                {
                    if (oldSession is not null)
                    {
                        try { _store.Activate(oldSession); } catch { /* ignore */ }
                        CurrentSession = oldSession;
                    }
                    else CurrentSession = null;
                    return (null, string.IsNullOrWhiteSpace(open.Error) ? "切换对话失败：无法打开该课件" : open.Error);
                }
                return (session, "");
            }
            _store.Activate(session);
            CurrentSession = session;
            return (session, "");
        }
        // 非课件会话（通用助手 / 课件库）只允许在对应窗口切换，避免工具集与上下文不一致
        var scope = NormalizeScope(session.Scope);
        if (hostPath.Length > 0 || !string.Equals(scope, ContextScope, StringComparison.OrdinalIgnoreCase))
            return (null, "该对话属于" + (scope == "global" ? "「通用助手」" : "「课件库与工作台」") + "，请到对应窗口打开");
        _store.Activate(session);
        CurrentSession = session;
        return (session, "");
    }

    /// <summary>重命名会话（同步当前会话对象）。</summary>
    public bool RenameSession(string id, string title)
    {
        var updated = _store.Rename(id, title);
        if (updated is null) return false;
        if (CurrentSession is not null && string.Equals(CurrentSession.Id, id, StringComparison.Ordinal))
        {
            CurrentSession.Title = updated.Title;
            CurrentSession.UpdatedAt = updated.UpdatedAt;
        }
        NotifyShared(false);
        return true;
    }

    /// <summary>删除会话；删的是当前会话时自动切到同上下文最近一份（没有就新建）。</summary>
    public bool DeleteSession(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var wasCurrent = CurrentSession is not null && string.Equals(CurrentSession.Id, id, StringComparison.Ordinal);
        if (wasCurrent) ClearPendingAttachments();
        if (!_store.Delete(id)) return false;
        if (wasCurrent)
        {
            var latest = _store.ListForContext(ContextScope, CurrentCoursewarePath, "", 1);
            var next = latest.Count > 0 ? _store.LoadById(latest[0].Id) : null;
            if (next is not null)
            {
                _store.Activate(next);
                CurrentSession = next;
            }
            else
            {
                CurrentSession = null;
                EnsureSession();
            }
        }
        NotifyShared(wasCurrent);
        return true;
    }

    /// <summary>清空当前会话的消息（保留会话本身）。</summary>
    public bool ClearCurrentSession()
    {
        SyncContext();
        EnsureSession();
        if (CurrentSession is null) return false;
        ClearPendingAttachments();
        _store.RemoveMessages(CurrentSession);
        NotifyShared(true);
        return true;
    }

    /// <summary>清理当前上下文里没有消息的空对话（保留当前会话）。返回清理个数。</summary>
    public int CleanEmptySessions()
    {
        SyncContext();
        EnsureSession();
        return _store.DeleteEmptySessions(ContextScope, CurrentCoursewarePath, "", CurrentSession?.Id ?? "");
    }

    /// <summary>宿主上下文变化后调用：给还没绑定课件的会话补上路径，或切到该课件的共享会话。</summary>
    public void SyncContext()
    {
        // 运行中不按宿主路径切换会话：批量生成时每保存一份新课件宿主都会选中它，
        // 若此时切走会话，界面状态会和本轮正在写入的会话脱节、下一轮也会丢上下文
        if (_running) return;
        var path = _host.CoursewarePath;
        if (CurrentSession is null)
        {
            EnsureSession();
            return;
        }
        if (!string.IsNullOrWhiteSpace(path))
        {
            if (string.IsNullOrWhiteSpace(CurrentSession.CoursewarePath) &&
                string.Equals(NormalizeScope(CurrentSession.Scope), "courseware", StringComparison.OrdinalIgnoreCase))
            {
                // 还没绑定课件的会话（如首轮生成前）：收编为当前打开的这份课件
                _store.BindCourseware(CurrentSession, path, _host.CoursewareTitle);
            }
            // 已绑定某份课件的会话：老师点选别的课件时保持当前对话不变（跨课件连续任务），
            // 不再自动切到新课件并新建空对话；工具每次按宿主当前课件路径执行
        }
    }

    public async Task SendAsync(string userText, CancellationToken externalCt = default, IAgentHost? originHost = null)
    {
        var prevHost = _host;
        var runHost = originHost ?? (_sharedMode ? ActiveHost : _host);
        if (runHost is null) runHost = prevHost;
        _runHost = runHost;
        _host = runHost;
        if (_sharedMode && originHost is not null) _activeHost = runHost;
        try
        {
            await SendCoreAsync(userText, externalCt);
        }
        finally
        {
            _runHost = null;
            _host = _sharedMode ? (_activeHost ?? prevHost) : prevHost;
            NotifyShared(false);
        }
    }

    private async Task SendCoreAsync(string userText, CancellationToken externalCt)
    {
        SyncContext();
        EnsureSession();
        if (CurrentSession is null)
        {
            // 兜底：任何情况下都不能静默丢弃一条用户消息，先尝试建会话，再失败就明确报错
            CurrentSession = _store.GetOrCreate(ContextScope, "");
            if (CurrentSession is null)
            {
                var runId = "r_" + Guid.NewGuid().ToString("N")[..12];
                EmitToAll(AgentEvents.RunStart(runId, ""));
                EmitToAll(AgentEvents.Error("当前没有可用对话，请点「新建对话」后重试"));
                EmitToAll(AgentEvents.RunEnd(runId, "error", 0));
                return;
            }
        }
        var attachments = PendingAttachments.ToList();
        PendingAttachments.Clear();
        var trimmed = (userText ?? "").Trim();
        if (trimmed.Length == 0 && attachments.Count == 0) return;
        // 只发图片不发文字时给一个占位正文（模型看到的是图片 + 占位文字）
        var contentText = trimmed.Length > 0 ? trimmed : "（图片）";
        try { _cts?.Cancel(); } catch { /* ignore */ }
        var runCts = new CancellationTokenSource();
        _cts = runCts;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token, externalCt);
        var runSession = CurrentSession;
        var ctx = new AgentToolContext
        {
            Host = _host,
            Session = runSession,
            Gate = _gate,
            Emit = EmitToAll,
            Model = _model,
        };

        _running = true;
        try
        {
            // 高风险：向云端模型发送课件片段 / 教材片段 / 上传的图片前必须先经老师确认（本地模型不拦）
            // 课堂讲评（播放器侧栏）：老师明确允许直接发云端模型，拍照解题截图无需确认
            var skipCloudGate = _host is IAgentCloudPolicy { SkipCloudModelGate: true };
            if (!skipCloudGate && !IsLocalEndpoint(_model.BaseUrl) && (HasCoursewareContext(runSession) || attachments.Count > 0))
            {
                string decision;
                var imageNote = attachments.Count > 0 ? $"，含 {attachments.Count} 张图片" : "";
                try
                {
                    decision = await _gate.RequestAsync(
                        "cloud.model",
                        "切换到云端模型",
                        $"本轮对话会把课件内容{imageNote}（当前会话 {runSession.Messages.Count} 条消息）发送到云端模型：{_model.Label}",
                        "向云端发送课件片段 / 教材片段 / 上传的图片属于高风险操作，需要老师确认；选择「本会话总是允许」后本次会话不再询问",
                        linked.Token);
                }
                catch (OperationCanceledException) { return; }
                if (decision == "deny")
                {
                    var reply = "已取消：本轮未向云端模型发送课件内容或图片。可以切回本地模型，或在确认卡里选择允许。";
                    var runId = "r_" + Guid.NewGuid().ToString("N")[..12];
                    EmitToAll(AgentEvents.RunStart(runId, runSession.Id));
                    EmitToAll(AgentEvents.Delta(reply));
                    EmitToAll(AgentEvents.RunEnd(runId, "ok", 0));
                    runSession.Messages.Add(new AgentMessage
                    {
                        Role = "user",
                        Content = contentText,
                        Attachments = attachments.Count > 0 ? attachments : null,
                    });
                    runSession.Messages.Add(new AgentMessage { Role = "assistant", Content = reply });
                    _store.Save(runSession);
                    return;
                }
            }

            await _loop.RunTurnAsync(runSession, contentText, ctx, linked.Token, attachments);
        }
        finally
        {
            _running = false;
            // 本轮里 Agent 可能新建 / 改名了课件：
            //  - 会话还没绑定课件（首轮生成前）→ 绑定到宿主当前课件；
            //  - 原来的绑定文件已不存在（原地改名）→ 更新绑定到新路径；
            //  - 只是老师点选了另一份课件（旧文件仍在）→ 不重绑，保留原对话归属，支持跨课件连续任务
            try
            {
                var hostPath = (_host.CoursewarePath ?? "").Trim();
                if (runSession is not null && hostPath.Length > 0 && File.Exists(hostPath) &&
                    string.Equals(NormalizeScope(runSession.Scope), "courseware", StringComparison.OrdinalIgnoreCase))
                {
                    var bound = (runSession.CoursewarePath ?? "").Trim();
                    var needsBind = bound.Length == 0 || !File.Exists(bound);
                    if (needsBind && !SamePath(bound, hostPath))
                    {
                        _store.BindCourseware(runSession, hostPath, _host.CoursewareTitle);
                        _store.RememberLastCourseware(runSession.Id);
                    }
                }
                if (runSession is not null) CurrentSession = runSession;
            }
            catch { /* 绑定失败不影响对话 */ }
            try { runCts.Dispose(); } catch { /* ignore */ }
            if (ReferenceEquals(_cts, runCts)) _cts = null;
        }
    }

    private static bool IsLocalEndpoint(string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return true;
        return Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.IsLoopback;
    }

    /// <summary>当前会话是否带着课件数据（课件路径 / 课件库里选中的课件）：切云端需要确认。</summary>
    private bool HasCoursewareContext(AgentSession s)
    {
        if (!string.IsNullOrWhiteSpace(s.CoursewarePath)) return true;
        return string.Equals(s.Scope, "courseware", StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(_host.CoursewarePath);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { /* ignore */ }
    }

    public bool ResolveGate(string permitId, string action) => _gate.Resolve(permitId, action);

    /// <summary>宿主在工具执行过程中需要老师确认时调用（与工具共用同一个权限闸）。</summary>
    public Task<string> RequestGateAsync(string tool, string action, string summary, string risk, CancellationToken ct)
        => _gate.RequestAsync(tool, action, summary, risk, ct);

    /// <summary>
    /// 手动压缩上下文：与自动压缩同一套机制——把较早的消息交给模型整理成摘要（保留最近一段原文），
    /// 完整消息仍保留在会话记录里供界面回看；摘要失败会退化为确定性摘录。
    /// </summary>
    public async Task<string> CompressContextAsync(CancellationToken ct = default)
    {
        SyncContext();
        EnsureSession();
        if (CurrentSession is null) return "没有可压缩的会话";
        if (CurrentSession.Messages.Count == 0) return "当前对话为空，无需压缩";
        var maxTokens = await AgentContextBudget.ResolveMaxTokensAsync(_model.BaseUrl, _model.Model, ct);
        var used = AgentContextBudget.UsedTokens(CurrentSession);
        var keepTokens = Math.Max(2000, Math.Min((int)(maxTokens * AgentContextCompressor.DefaultKeepRatio), Math.Max(2000, used / 5)));
        var outcome = await AgentContextCompressor.CompressAsync(CurrentSession, _model, keepTokens, null, ct);
        if (!outcome.Compressed)
            return outcome.Error.Length > 0 ? "未压缩：" + outcome.Error : "当前对话较短，无需压缩";
        _store.Save(CurrentSession);
        return $"已压缩上下文：{outcome.Removed} 条早期消息整理为摘要（约 {outcome.Summary.Length} 字），保留最近 {outcome.Kept} 条原文";
    }

    /// <summary>把当前会话绑定到某份课件：全局侧栏产出 / 打开课件后，整课窗口能接着同一段对话。</summary>
    public void BindCurrentSessionToCourseware(string path, string title = "")
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        EnsureSession();
        if (CurrentSession is null) return;
        _store.BindCourseware(CurrentSession, path, title);
        NotifyShared(false);
    }

    /// <summary>采纳另一个窗口刚产出 / 正在使用的会话（整课窗口切换到全局侧栏的这段对话）。</summary>
    public bool AdoptSession(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (_sharedMode && CurrentSession is not null && string.Equals(CurrentSession.Id, id, StringComparison.Ordinal))
        {
            _store.Activate(CurrentSession);
            NotifyShared(false);
            return true;
        }
        var session = _store.LoadById(id);
        if (session is null) return false;
        _store.Activate(session);
        CurrentSession = session;
        NotifyShared(true);
        return true;
    }

    /// <summary>端点 / 云端模型配置更新后重新读取当前模型（被删的模型自动回退默认）。</summary>
    public void ReloadModelFromSettings()
    {
        _model = AgentModelConfig.FromSettings();
        NotifyShared(false);
    }

    public void UseModel(LlmEndpoint ep)
    {
        var baseUrl = (ep.BaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0) baseUrl = AgentModelConfig.FromSettings().BaseUrl;
        _model = new AgentModelConfig
        {
            BaseUrl = baseUrl,
            Model = (ep.Model ?? "").Trim(),
            Label = string.IsNullOrWhiteSpace(ep.Name) ? baseUrl : ep.Name,
        };
        // 记住老师选的模型：其他窗口 / 重启 Nova 后直接沿用，不用每次重选
        var prefs = AgentUiPrefs.Load();
        prefs.SelectedModelBaseUrl = _model.BaseUrl;
        prefs.SelectedModelId = _model.Model;
        prefs.SelectedModelLabel = _model.Label;
        AgentUiPrefs.Save();
        if (CurrentSession is not null)
        {
            CurrentSession.EndpointBase = _model.BaseUrl;
            CurrentSession.Model = _model.Model;
            _store.Save(CurrentSession);
        }
        NotifyShared(false);
    }

    /// <summary>
    /// 刷新本地网关的模型目录（/v1/models 的别名可给出易读名称，/api/models 带 max_model_len）。
    /// 失败保留上次目录；用于对话框里的模型/上下文设置面板。
    /// </summary>
    public async Task RefreshModelCatalogAsync(CancellationToken ct = default)
    {
        var baseUrl = (AppSettings.LlmBaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0) return;
        var root = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? baseUrl[..^3] : baseUrl;
        try
        {
            var entries = new List<AgentContextBudget.ModelCatalogEntry>();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models");
                var apiKey = "";
                try { apiKey = AppSettings.LlmKeyFor(baseUrl); } catch { /* 无密钥 */ }
                if (!string.IsNullOrWhiteSpace(apiKey))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                using var resp = await CatalogHttp.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                    entries = AgentContextBudget.ParseModelCatalog(await resp.Content.ReadAsStringAsync(ct));
            }
            catch { /* 尝试网关目录 */ }
            if (!entries.Any(e => e.MaxContext > 0))
            {
                try
                {
                    using var resp = await CatalogHttp.GetAsync(root + "/api/models", ct);
                    if (resp.IsSuccessStatusCode)
                    {
                        var more = AgentContextBudget.ParseModelCatalog(await resp.Content.ReadAsStringAsync(ct));
                        foreach (var m in more)
                        {
                            var hit = entries.FirstOrDefault(e => string.Equals(e.Id, m.Id, StringComparison.OrdinalIgnoreCase));
                            if (hit is null) entries.Add(m);
                            else if (hit.MaxContext <= 0 && m.MaxContext > 0)
                            {
                                var idx = entries.IndexOf(hit);
                                entries[idx] = hit with
                                {
                                    MaxContext = m.MaxContext,
                                    Service = string.IsNullOrEmpty(hit.Service) ? m.Service : hit.Service,
                                };
                            }
                        }
                    }
                }
                catch { /* 忽略 */ }
            }
            entries = entries
                .Where(e => e.Id.Length > 0 &&
                            !e.Id.Contains("mock", StringComparison.OrdinalIgnoreCase) &&
                            !e.Id.Contains("debug", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var cur = (AppSettings.LlmModel ?? "").Trim();
            entries = entries
                .OrderByDescending(e => cur.Length > 0 && string.Equals(e.Id, cur, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (cur.Length > 0 && !entries.Any(e => string.Equals(e.Id, cur, StringComparison.OrdinalIgnoreCase)))
                entries.Insert(0, new AgentContextBudget.ModelCatalogEntry(cur, cur, 0, ""));
            if (entries.Count == 0) return;

            _localCatalog = entries
                .Select(e => new LlmEndpoint { Name = e.DisplayName, BaseUrl = baseUrl, Model = e.Id })
                .ToList();
            _localCatalogBase = baseUrl;
            // 当前用的就是本地端点：把易读显示名同步到 Label（只改默认占位名，不动用户选过的云端名称）
            if (string.Equals(_model.BaseUrl.TrimEnd('/'), baseUrl, StringComparison.OrdinalIgnoreCase) &&
                _model.Label is "Nova 本地 AI" or "本地 AI（默认）")
            {
                var me = entries.FirstOrDefault(e => string.Equals(e.Id, _model.Model, StringComparison.OrdinalIgnoreCase));
                if (me is not null && !string.IsNullOrWhiteSpace(me.DisplayName))
                    _model = new AgentModelConfig { BaseUrl = _model.BaseUrl, Model = _model.Model, Label = me.DisplayName };
            }
        }
        catch { /* 目录刷新失败保留原选择 */ }
    }

    /// <summary>设置手动上下文长度（tokens &lt;= 0 恢复自动探测）。</summary>
    public void SetContextLimit(string baseUrl, string model, int tokens)
    {
        var b = string.IsNullOrWhiteSpace(baseUrl) ? _model.BaseUrl : baseUrl.Trim();
        var m = string.IsNullOrWhiteSpace(model) ? _model.Model : model.Trim();
        AgentContextBudget.SetManualLimit(b, m, tokens);
    }

    public LlmEndpoint[] ModelChoices()
    {
        var localBase = (AppSettings.LlmBaseUrl ?? "").Trim().TrimEnd('/');
        var list = new List<LlmEndpoint>();
        if (_localCatalog.Count > 0 &&
            string.Equals(_localCatalogBase, localBase, StringComparison.OrdinalIgnoreCase))
        {
            list.AddRange(_localCatalog.Select(e => new LlmEndpoint
            {
                Name = e.Name,
                BaseUrl = e.BaseUrl,
                Model = e.Model,
            }));
        }
        else
        {
            var lm = (AppSettings.LlmModel ?? "").Trim();
            list.Add(new LlmEndpoint
            {
                Name = lm.Length > 0 ? "本地 AI · " + lm : "本地 AI（默认）",
                BaseUrl = localBase,
                Model = lm,
            });
        }
        // 当前选中的本地模型必须出现在列表里（目录尚未刷新 / 手动换了模型名）
        var curModel = (_model.Model ?? "").Trim();
        if (string.Equals(_model.BaseUrl.TrimEnd('/'), localBase, StringComparison.OrdinalIgnoreCase) &&
            curModel.Length > 0 &&
            !list.Any(x => string.Equals(x.Model, curModel, StringComparison.OrdinalIgnoreCase)))
        {
            list.Insert(0, new LlmEndpoint
            {
                Name = curModel,
                BaseUrl = localBase,
                Model = curModel,
            });
        }
        foreach (var ep in AppSettings.LlmEndpoints)
        {
            if (string.IsNullOrWhiteSpace(ep.BaseUrl)) continue;
            if (string.Equals(ep.BaseUrl.TrimEnd('/'), localBase, StringComparison.OrdinalIgnoreCase))
                continue;
            var model = ep.Model;
            if (string.IsNullOrWhiteSpace(model))
                AppSettings.LlmModelByBase.TryGetValue(AppSettings.LlmServiceKey(ep.BaseUrl), out model);
            list.Add(new LlmEndpoint { Name = ep.Display, BaseUrl = ep.BaseUrl, Model = model ?? "" });
        }
        return list.ToArray();
    }
}
