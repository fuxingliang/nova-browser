using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 判分完成后把成绩自动同步到云端（多端同步的入口）。
/// <para>
/// 规则：
/// - 默认开启，可在设置里关掉（关掉后仍可在「成绩上云」窗口手动上传）；
/// - 判分结束、人工改分后都会调用 <see cref="NotifyChanged"/>，延迟几秒合并多次改动；
/// - 上传失败自动重试（30 秒 → 2 分钟 → 5 分钟，最多 3 次），失败原因记在场次上；
/// - 未登录 / 未开通成绩上云时静默跳过，不打扰老师。
/// </para>
/// </summary>
public static class ScoreAutoSync
{
    private const int MaxRetries = 3;
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(4);

    // 待同步：场次 Id → 到期时间；全部在 UI 线程上读写（判分/改分都发生在 UI 线程）
    private static readonly Dictionary<string, DateTime> _due = new();
    private static readonly Dictionary<string, int> _attempts = new();
    private static readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    private static DispatcherTimer? _timer;

    /// <summary>某个场次的同步状态发生变化（成功 / 失败）。界面可订阅刷新。</summary>
    public static event Action<SmallExamSession>? Changed;

    /// <summary>判分完成 / 人工改分后调用：几秒后自动上传（同一场次多次调用会合并）。</summary>
    public static void NotifyChanged(SmallExamSession session)
    {
        if (!AppSettings.ScoreAutoUpload) return;
        if (session is null || session.Id.Length == 0) return;
        if (SmallExamScorePayload.CountGraded(session) == 0) return;
        if (!SmallExamScorePayload.HasIdentified(session)) return;   // 全是“考生N”占位：先让老师确认身份
        if (!CampusAuth.Shared.IsLoggedIn || !CampusAuth.Shared.HasFeature("score_cloud")) return;

        _due[session.Id] = DateTime.Now + FirstDelay;
        EnsureTimer();
    }

    /// <summary>立刻同步一场（手动「立即同步」按钮用）。</summary>
    public static async Task<(bool Ok, string Error)> SyncNowAsync(SmallExamSession session)
    {
        _due.Remove(session.Id);
        _attempts.Remove(session.Id);
        return await SyncAsync(session);
    }

    private static void EnsureTimer()
    {
        if (_timer is not null) return;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    private static void Tick()
    {
        var now = DateTime.Now;
        foreach (var (id, due) in _due.ToList())
        {
            if (due > now) continue;
            _due.Remove(id);
            var session = SmallExamStore.Sessions.FirstOrDefault(s => s.Id == id);
            if (session is null) continue;
            _ = SyncAsync(session);
        }
        if (_due.Count == 0)
        {
            _timer?.Stop();
            _timer = null;
        }
    }

    private static async Task<(bool Ok, string Error)> SyncAsync(SmallExamSession session)
    {
        if (_inFlight.Contains(session.Id)) return (false, "正在同步");
        if (!CampusAuth.Shared.IsLoggedIn) return (false, "未登录校园账号");
        if (!CampusAuth.Shared.HasFeature("score_cloud")) return (false, "未开通成绩上云");
        if (SmallExamScorePayload.CountGraded(session) == 0) return (false, "没有已判分的答卷");
        if (!SmallExamScorePayload.HasIdentified(session)) return (false, "考生身份还没确认（“考生N”不算），请在列表里点「待确认」选对考生");

        _inFlight.Add(session.Id);
        try
        {
            var res = await SmallExamCloud.UploadScoresAsync(session);
            if (!res.Ok)
            {
                session.CloudSyncError = CampusAuth.ErrorText(res.Error);
                ScheduleRetry(session);
                Changed?.Invoke(session);
                return (false, res.Error);
            }
            session.CloudVer = res.Version;
            if (res.ExamId.Length > 0 && res.ExamId != session.Id) session.CloudExamId = res.ExamId;
            session.CloudSyncedAt = DateTime.Now;
            session.CloudSyncError = "";
            _attempts.Remove(session.Id);
            try { SmallExamStore.Save(); } catch { /* 同步成功但本地保存失败不影响云端数据 */ }
            Changed?.Invoke(session);
            return (true, "");
        }
        catch (Exception ex)
        {
            session.CloudSyncError = ex.GetBaseException().Message;
            ScheduleRetry(session);
            Changed?.Invoke(session);
            return (false, session.CloudSyncError);
        }
        finally
        {
            _inFlight.Remove(session.Id);
        }
    }

    private static void ScheduleRetry(SmallExamSession session)
    {
        _attempts.TryGetValue(session.Id, out var n);
        if (n >= MaxRetries) return;
        _attempts[session.Id] = n + 1;
        var delay = n switch { 0 => TimeSpan.FromSeconds(30), 1 => TimeSpan.FromMinutes(2), _ => TimeSpan.FromMinutes(5) };
        _due[session.Id] = DateTime.Now + delay;
        EnsureTimer();
    }
}
