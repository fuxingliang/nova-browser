using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Nova.Browser.Shell;

public enum ShellTaskState { Running, Succeeded, Failed, Cancelled }

/// <summary>
/// 一个跨形态的后台任务（生成课件 / AI 轮次等）。
/// 生命周期独立于视图与形态：**形态切换只是隐藏视图，任务继续跑**（D10 / M6）。
/// </summary>
public sealed class ShellTask
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    /// <summary>发起视图的实例键（用于"一键切回"）。</summary>
    public string OwnerViewKey { get; init; } = "";
    public ShellTaskState State { get; internal set; } = ShellTaskState.Running;
    /// <summary>0..1；null = 进度未知。</summary>
    public double? Progress { get; internal set; }
    public string Status { get; internal set; } = "";
    public string? Error { get; internal set; }
    public DateTime StartedAt { get; init; } = DateTime.Now;
    public DateTime? FinishedAt { get; internal set; }
    internal Action? CancelAction;
}

public sealed record TaskStartedEvent(ShellTask Task);
public sealed record TaskUpdatedEvent(ShellTask Task);
public sealed record TaskFinishedEvent(ShellTask Task);

/// <summary>
/// 任务层：登记 / 进度 / 完成 / 取消，全部线程安全；状态变化通过 <see cref="EventBus"/> 广播。
/// 跨形态进度指示（<see cref="TaskIndicatorHost"/>）与挂起策略都读这里。
/// </summary>
public static class TaskRunner
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, ShellTask> Tasks = new(StringComparer.Ordinal);
    private const int KeepFinished = 20;

    /// <summary>是否有任务在跑（挂起策略用它决定"现在别挂任何东西"）。</summary>
    public static bool HasActive
    {
        get { lock (Gate) return Tasks.Values.Any(t => t.State == ShellTaskState.Running); }
    }

    /// <summary>正在跑的任务快照。</summary>
    public static IReadOnlyList<ShellTask> Active
    {
        get { lock (Gate) return Tasks.Values.Where(t => t.State == ShellTaskState.Running).ToList(); }
    }

    /// <summary>最近完成的任务（进度指示用来显示"已完成 · 点击查看"）。</summary>
    public static ShellTask? LastFinished
    {
        get { lock (Gate) return Tasks.Values.Where(t => t.State != ShellTaskState.Running).OrderByDescending(t => t.FinishedAt).FirstOrDefault(); }
    }

    public static ShellTask Start(string title, string ownerViewKey = "", Action? cancel = null)
    {
        var t = new ShellTask
        {
            Id = "t" + Guid.NewGuid().ToString("N")[..10],
            Title = title ?? "",
            OwnerViewKey = ownerViewKey ?? "",
            CancelAction = cancel,
        };
        lock (Gate) Tasks[t.Id] = t;
        EventBus.Publish(new TaskStartedEvent(t));
        return t;
    }

    /// <summary>上报进度与状态文字；任务已结束则忽略。</summary>
    public static void Report(string taskId, double? progress, string status)
    {
        ShellTask? t;
        lock (Gate)
        {
            if (!Tasks.TryGetValue(taskId, out t) || t.State != ShellTaskState.Running) return;
            t.Progress = progress;
            t.Status = status ?? "";
        }
        EventBus.Publish(new TaskUpdatedEvent(t));
    }

    /// <summary>标记完成（幂等：已结束的任务再调用会被忽略）。</summary>
    public static void Complete(string taskId, bool ok, string? error = null)
    {
        ShellTask? t;
        lock (Gate)
        {
            if (!Tasks.TryGetValue(taskId, out t) || t.State != ShellTaskState.Running) return;
            t.State = ok ? ShellTaskState.Succeeded : ShellTaskState.Failed;
            t.Error = error;
            t.FinishedAt = DateTime.Now;
        }
        EventBus.Publish(new TaskFinishedEvent(t));
        Prune();
    }

    /// <summary>取消任务：调视图给的取消动作，并标记为已取消（幂等）。</summary>
    public static bool Cancel(string taskId)
    {
        ShellTask? t;
        Action? cancel;
        lock (Gate)
        {
            if (!Tasks.TryGetValue(taskId, out t) || t.State != ShellTaskState.Running) return false;
            t.State = ShellTaskState.Cancelled;
            t.Error = "已取消";
            t.FinishedAt = DateTime.Now;
            cancel = t.CancelAction;
        }
        try { cancel?.Invoke(); } catch { /* 取消动作异常不影响状态 */ }
        EventBus.Publish(new TaskFinishedEvent(t));
        Prune();
        return true;
    }

    /// <summary>取消某个视图发起的所有任务（显式关闭视图时用；形态切换隐藏时**不**调用）。</summary>
    public static int CancelOwnedBy(string ownerViewKey)
    {
        if (string.IsNullOrWhiteSpace(ownerViewKey)) return 0;
        List<string> ids;
        lock (Gate) ids = Tasks.Values.Where(t => t.State == ShellTaskState.Running && string.Equals(t.OwnerViewKey, ownerViewKey, StringComparison.OrdinalIgnoreCase)).Select(t => t.Id).ToList();
        var n = 0;
        foreach (var id in ids) if (Cancel(id)) n++;
        return n;
    }

    /// <summary>开发自测用：跑一个假的定时任务，用来肉眼验跨形态进度指示。</summary>
    public static async Task RunFakeAsync(string title, string ownerViewKey, int seconds)
    {
        var t = Start(title, ownerViewKey);
        try
        {
            for (var i = 1; i <= seconds; i++)
            {
                await Task.Delay(1000).ConfigureAwait(false);
                Report(t.Id, (double)i / seconds, $"自测进度 {i}/{seconds} 秒");
            }
            Complete(t.Id, ok: true);
        }
        catch { Complete(t.Id, ok: false, "自测任务异常"); }
    }

    private static void Prune()
    {
        lock (Gate)
        {
            var finished = Tasks.Values.Where(t => t.State != ShellTaskState.Running).OrderByDescending(t => t.FinishedAt).Skip(KeepFinished).Select(t => t.Id).ToList();
            foreach (var id in finished) Tasks.Remove(id);
        }
    }
}
