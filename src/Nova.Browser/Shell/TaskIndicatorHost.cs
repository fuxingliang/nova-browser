using System;
using System.Windows;
using System.Windows.Threading;

namespace Nova.Browser.Shell;

/// <summary>
/// 跨形态进度指示（M6）：教学形态隐藏（老师切去上网）时，在屏幕右下角显示后台任务进度；
/// 任务结束后提示并保留几秒；点「查看」切回教学形态并定位到发起视图。
/// 教学形态可见时不显示（那边自己看得到）。
/// </summary>
public static class TaskIndicatorHost
{
    private static TaskIndicatorWindow? _win;
    private static DispatcherTimer? _hideTimer;
    private static string _ownerKey = "";
    private static bool _installed;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        EventBus.Subscribe<TaskStartedEvent>(null, _ => Refresh());
        EventBus.Subscribe<TaskUpdatedEvent>(null, _ => Refresh());
        EventBus.Subscribe<TaskFinishedEvent>(null, _ => Refresh());
        EventBus.Subscribe<ShellModeChangedEvent>(null, _ => Refresh());
        if (Application.Current is { } app) app.Exit += (_, _) => CloseWindow();
    }

    private static void Refresh()
    {
        var app = Application.Current;
        if (app is null) return;
        app.Dispatcher.BeginInvoke(new Action(RefreshOnUi));
    }

    private static void RefreshOnUi()
    {
        try
        {
            var active = TaskRunner.Active;
            var inBrowse = ShellModeManager.Current == ShellMode.Browse;

            if (active.Count > 0 && inBrowse)
            {
                var t = active[0];
                _ownerKey = t.OwnerViewKey;
                EnsureWindow();
                var pct = t.Progress is { } p ? $" · {p * 100:0}%" : "";
                var status = (t.Status.Length > 0 ? t.Status : "进行中") + pct;
                if (status.Length > 48) status = status[..48] + "…";
                _win!.SetTexts(t.Title, status, "查看");
                ShowAtCorner();
                StopHideTimer();
                return;
            }

            // 没有在跑的任务：刚结束的话提示几秒再收（文案中性，不谎报成功/失败）
            var last = TaskRunner.LastFinished;
            if (_win is { IsVisible: true } && last is not null && inBrowse)
            {
                _ownerKey = last.OwnerViewKey;
                _win.SetTexts(last.Title, last.State == ShellTaskState.Cancelled ? "已取消" : "已结束", "查看");
                StartHideTimer();
                return;
            }

            HideWindow();
        }
        catch { /* 指示器异常不影响主流程 */ }
    }

    private static void EnsureWindow()
    {
        if (_win is not null) return;
        var w = new TaskIndicatorWindow();
        w.JumpRequested += () =>
        {
            try
            {
                ShellHost.EnterTeach();
                if (_ownerKey.Length > 0) ViewHost.FocusInstance(_ownerKey);
            }
            catch { /* 切回失败不影响当前形态 */ }
        };
        w.Closed += (_, _) => { if (ReferenceEquals(_win, w)) _win = null; };
        _win = w;
    }

    private static void ShowAtCorner()
    {
        if (_win is null) return;
        _win.Show();
        _win.UpdateLayout();
        var wa = SystemParameters.WorkArea;
        _win.Left = Math.Max(wa.Left, wa.Right - _win.ActualWidth - 16);
        _win.Top = Math.Max(wa.Top, wa.Bottom - _win.ActualHeight - 16);
    }

    private static void StartHideTimer()
    {
        if (_hideTimer is null)
        {
            _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            _hideTimer.Tick += (_, _) => { StopHideTimer(); HideWindow(); };
        }
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private static void StopHideTimer() => _hideTimer?.Stop();

    private static void HideWindow()
    {
        try { _win?.Hide(); } catch { /* 忽略 */ }
    }

    private static void CloseWindow()
    {
        var w = _win;
        _win = null;
        try { w?.Close(); } catch { /* 忽略 */ }
    }
}
