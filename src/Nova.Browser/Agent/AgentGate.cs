using System.Text.Json.Nodes;
using System.Threading;

namespace Nova.Browser.Agent;

/// <summary>
/// 权限闸：普通操作直接放行（默认全自动）；只有高风险操作才挂起等老师点确认。
/// 裁决：allow（就这一步）/ always（本会话内该工具不再问）/ trust（以后信任，落盘留口子）/ deny（拒绝）。
/// 挂起不设超时（老师可能在忙，超时自动拒绝会让人莫名其妙）；取消本轮会放开挂起并视为拒绝。
/// </summary>
public sealed class AgentGate
{
    private sealed class Pending
    {
        public required TaskCompletionSource<string> Tcs { get; init; }
        public required string Tool { get; init; }
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Pending> _pending = new();
    private readonly HashSet<string> _sessionAllowed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _trusted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<JsonObject> _emit;

    public AgentGate(Action<JsonObject> emit)
    {
        _emit = emit;
    }

    public bool IsAllowed(string tool)
    {
        lock (_lock) return _sessionAllowed.Contains(tool) || _trusted.Contains(tool);
    }

    /// <summary>向老师要确认；返回 allow / always / trust / deny。</summary>
    public async Task<string> RequestAsync(string tool, string action, string summary, string risk, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tool)) tool = "unknown";
        if (IsAllowed(tool)) return "allow";
        if (!AgentApproval.ShouldAsk(tool)) return "allow";

        var permitId = "pm_" + Guid.NewGuid().ToString("N")[..10];
        var pending = new Pending
        {
            Tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously),
            Tool = tool,
        };
        lock (_lock) _pending[permitId] = pending;
        _emit(AgentEvents.GatePending(permitId, tool, action, summary, risk));

        var decision = "deny";
        try
        {
            decision = await pending.Tcs.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            decision = "deny";
            throw;
        }
        finally
        {
            lock (_lock) _pending.Remove(permitId);
            _emit(AgentEvents.GateDone(permitId, decision == "deny" ? "deny" : decision));
        }

        if (decision is "always")
            lock (_lock) _sessionAllowed.Add(tool);
        else if (decision is "trust")
            lock (_lock) _trusted.Add(tool);
        return decision;
    }

    /// <summary>WebView2 确认卡按钮回调：permitId + allow/always/trust/deny。</summary>
    public bool Resolve(string permitId, string action)
    {
        Pending? p;
        lock (_lock) _pending.TryGetValue(permitId, out p);
        if (p is null) return false;
        var normalized = action is "always" or "trust" or "deny" ? action : "allow";
        return p.Tcs.TrySetResult(normalized);
    }

    public bool HasPending
    {
        get { lock (_lock) return _pending.Count > 0; }
    }
}

/// <summary>
/// 审批策略（对标 Trae）：手动审批（所有重要操作都问）/ 自动审批（默认，只问删除、覆盖老师编辑、上云等高危操作）/
/// 完全访问（全部自动） / 自定义（逐类勾选）。策略存在 DataRoot/agent/ui.json，窗口间共用。
/// </summary>
public static class AgentApproval
{
    public const string Manual = "manual";
    public const string Auto = "auto";
    public const string Full = "full";
    public const string Custom = "custom";

    public static string Normalize(string? mode)
    {
        var m = (mode ?? "").Trim().ToLowerInvariant();
        return m is Manual or Auto or Full or Custom ? m : Auto;
    }

    public static string Category(string tool) => tool switch
    {
        "deck.apply.delete" or "deck.patch.delete" or "file.delete" => "delete",
        "deck.conflict" => "conflict",
        "cloud.model" => "cloud",
        "courseware.rename" => "rename",
        _ => "rawfile",
    };

    public static bool ShouldAsk(string tool)
    {
        var data = AgentUiPrefs.Load();
        var mode = Normalize(data.ApprovalMode);
        if (mode == Full) return false;
        if (mode == Manual) return true;
        var cat = Category(tool);
        if (mode == Auto)
        {
            // 自动审批：删除、覆盖老师编辑、向云端发送、直接改写课件库文件才问；改文件名/工作区读写自动放行
            return cat is "delete" or "conflict" or "cloud" or "rawfile";
        }
        return cat switch
        {
            "delete" => data.AskDelete,
            "conflict" => data.AskConflict,
            "cloud" => data.AskCloud,
            "rename" => data.AskRename,
            _ => data.AskRawFile,
        };
    }

    public static int Concurrency => Math.Clamp(AgentUiPrefs.Load().Concurrency, 1, 12);
}
