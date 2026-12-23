using System.Windows;
using Nova.Browser.Controls;
using Nova.Browser.Shell;

namespace Nova.Browser.Agent;

/// <summary>
/// 全进程唯一的 AI 助手运行时：持有唯一 <see cref="CoursewareAgentService"/>
/// （会话指针、运行态、取消、模型、待发附件、权限闸、任务清单只一份）。
/// 所有入口（浏览器全局侧栏 / 整课 / 编辑 / 课件库 / 工作台 / 课堂播放器 / 教学 Shell）共享同一个 Service。
/// 焦点只更新上下文宿主，不自动换会话、不打断正在运行的任务（D10）；工具按形态过滤（D2 / D7）。
/// </summary>
public sealed class AgentRuntime
{
    public static AgentRuntime Shared { get; } = new();

    private readonly object _lock = new();
    private readonly List<WeakReference<AgentChatPanel>> _panels = new();

    public CoursewareAgentService Service { get; }

    /// <summary>本轮通知归属的面板（谁发起本轮，完成后点通知就回到谁）；保证多面板同屏时只弹一次通知。</summary>
    public AgentChatPanel? NotifyPanel { get; set; }

    private AgentRuntime()
    {
        Service = new CoursewareAgentService(new UnboundAgentHost(), _ => { });
        Service.EnableSharedMode();
        Service.SharedStateChanged += forceHistory => BroadcastState(forceHistory);
        // 形态切换（浏览 ⇄ 教学）立刻刷新所有存活面板的只读标识与上下文提示
        EventBus.Subscribe<ShellModeChangedEvent>(this, _ => BroadcastState(false));
    }

    public void RegisterPanel(AgentChatPanel panel)
    {
        lock (_lock)
        {
            PruneLocked();
            foreach (var r in _panels)
                if (r.TryGetTarget(out var existing) && ReferenceEquals(existing, panel)) return;
            _panels.Add(new WeakReference<AgentChatPanel>(panel));
        }
    }

    public void UnregisterPanel(AgentChatPanel panel)
    {
        lock (_lock)
        {
            _panels.RemoveAll(r => !r.TryGetTarget(out var p) || ReferenceEquals(p, panel));
            if (ReferenceEquals(NotifyPanel, panel)) NotifyPanel = null;
        }
    }

    /// <summary>某面板获得焦点 / 被用户主动操作：把「当前上下文宿主」切到它，但不换会话、不动正在跑的任务。</summary>
    public void FocusHost(AgentChatPanel? source, IAgentHost host)
    {
        if (host is null) return;
        if (source is not null) NotifyPanel = source;
        Service.SetActiveHost(host);
    }

    /// <summary>只允许一个面板弹系统通知：优先本轮发起者，其次当前仍挂载的第一个面板。</summary>
    public bool ShouldNotify(AgentChatPanel panel)
    {
        lock (_lock)
        {
            PruneLocked();
            if (NotifyPanel is not null)
            {
                foreach (var r in _panels)
                    if (r.TryGetTarget(out var p) && ReferenceEquals(p, NotifyPanel))
                        return ReferenceEquals(p, panel);
            }
            foreach (var r in _panels)
                if (r.TryGetTarget(out var p))
                    return ReferenceEquals(p, panel);
            return ReferenceEquals(NotifyPanel, panel);
        }
    }

    /// <summary>把共享状态（会话 / 历史 / 附件 / 模型 / 用量）同步到所有仍存活的面板。</summary>
    public void BroadcastState(bool forceHistory)
    {
        AgentChatPanel[] targets;
        lock (_lock)
        {
            PruneLocked();
            var list = new List<AgentChatPanel>();
            foreach (var r in _panels)
                if (r.TryGetTarget(out var p)) list.Add(p);
            targets = list.ToArray();
        }
        foreach (var p in targets)
        {
            try
            {
                if (p.Dispatcher.CheckAccess()) p.SyncFromRuntime(forceHistory);
                else p.Dispatcher.BeginInvoke(new Action(() => p.SyncFromRuntime(forceHistory)));
            }
            catch { /* 面板正在销毁，跳过 */ }
        }
    }

    private void PruneLocked()
    {
        _panels.RemoveAll(r => !r.TryGetTarget(out var p) || (Window.GetWindow(p) is { } w && !w.IsLoaded && !p.IsLoaded));
    }

    /// <summary>运行时构造时的占位宿主：正常 UI 永远不会用它跑任务（发送时必带发起面板的 originHost）。</summary>
    private sealed class UnboundAgentHost : IAgentHost
    {
        public string Scope => "global";
        public string? CoursewarePath => null;
        public string CoursewareTitle => "";
        public string SelectedPage => "";
        public Task<string> GetCurrentYamlAsync(CancellationToken ct) => Task.FromResult("");
        public Task<AgentApplyOutcome> ApplyYamlAsync(string yaml, string source, string note, CancellationToken ct)
            => Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "请先打开教学窗口或进入教学形态" });
        public Task<AgentApplyOutcome> GenerateYamlAsync(string yaml, string source, string note, CancellationToken ct)
            => Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "请先进入教学形态" });
        public Task<AgentApplyOutcome> RevertAsync(string? checkpointId, CancellationToken ct)
            => Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "当前没有可回退的课件窗口" });
        public Task<AgentApplyOutcome> OpenCoursewareAsync(string path, CancellationToken ct)
            => Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "当前窗口不支持打开课件" });
        public Task<string> ConfirmAsync(string tool, string action, string summary, string risk, CancellationToken ct)
            => AgentRuntime.Shared.Service.RequestGateAsync(tool, action, summary, risk, ct);
        public Task<string> PlayAsync(int page, CancellationToken ct) => Task.FromResult("当前没有可播放的课件窗口");
    }
}
