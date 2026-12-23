using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Nova.Browser.Controls;

namespace Nova.Browser.Agent;

/// <summary>
/// 让任意窗口的 AI 助手共享「整课课件」的生成 / 修改能力。
///
/// 关键约定（产物卡，不自动跳窗）：
/// AI 后台读写课件（生成 / 应用 / 读取 / 回退）**不弹出窗口**——已有整课窗口就复用，
/// 没有就建一个不可见的窗口执行；只有老师显式「打开 / 播放」（点产物卡、courseware.open、deck.play）
/// 才把窗口显示出来。
/// </summary>
public static class AgentDeckBridge
{
    private static bool _exitHooked;

    private static Task<T> OnUiAsync<T>(Window owner, Func<Task<T>> fn)
    {
        if (owner.Dispatcher.CheckAccess()) return fn();
        return owner.Dispatcher.InvokeAsync(fn).Task.Unwrap();
    }

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase); }
    }

    private static WholeLessonWindow? FindWindow()
        => Application.Current?.Windows.OfType<WholeLessonWindow>().FirstOrDefault(w => w.IsLoaded);

    /// <summary>退出程序 / 主窗口关闭时收尾后台隐藏窗口：隐藏窗口也算"还开着"，不关会让进程退不出去。</summary>
    private static void HookExit()
    {
        if (_exitHooked) return;
        _exitHooked = true;
        if (Application.Current is not { } app) return;
        app.Exit += (_, _) => CloseHiddenWindows();
        if (app.MainWindow is { } main) main.Closed += (_, _) => CloseHiddenWindows();
    }

    /// <summary>由桥接层创建、当前处于后台隐藏状态的整课窗口（显式打开时要还原成正常可见窗口）。</summary>
    private static readonly HashSet<WholeLessonWindow> HiddenBackgroundWindows = new();

    private static void CloseHiddenWindows()
    {
        var wins = Application.Current?.Windows.OfType<WholeLessonWindow>().ToList();
        if (wins is null) return;
        foreach (var w in wins)
        {
            if (w.IsVisible) continue;
            try { w.Close(); } catch { /* 已关闭 */ }
        }
        HiddenBackgroundWindows.Clear();
    }

    /// <summary>后台执行用的窗口：不可见、不占任务栏、放到屏幕外，避免在老师面前闪一下。</summary>
    private static void PrepareHidden(WholeLessonWindow win)
    {
        win.ShowInTaskbar = false;
        win.Opacity = 0;
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        win.Left = -32000;
        win.Top = -32000;
    }

    private static void ShowWindow(WholeLessonWindow win)
    {
        try
        {
            var fromBackground = HiddenBackgroundWindows.Remove(win);
            win.Opacity = 1;
            win.ShowInTaskbar = true;
            win.ShowActivated = true;
            if (!win.IsVisible)
            {
                // WPF 不允许 ShowActivated=false + Maximized 一起 Show：先 Normal 再显示
                win.WindowState = WindowState.Normal;
                win.Show();
            }
            if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
            if (fromBackground)
            {
                var area = SystemParameters.WorkArea;
                var w = win.ActualWidth > 0 ? win.ActualWidth : 1200;
                var h = win.ActualHeight > 0 ? win.ActualHeight : 800;
                win.Left = area.Left + Math.Max(0, (area.Width - w) / 2);
                win.Top = area.Top + Math.Max(0, (area.Height - h) / 2);
                // 后台建的窗口按整课窗口的默认习惯最大化显示
                win.WindowState = WindowState.Maximized;
            }
            win.Activate();
        }
        catch { /* 显示失败不影响已完成的写入 */ }
    }

    private static async Task<(WholeLessonWindow? Win, string Error)> EnsureWindowCoreAsync(
        Window owner, string? openPath, CancellationToken ct, bool show)
    {
        HookExit();
        var win = FindWindow();
        if (win is null)
        {
            win = new WholeLessonWindow(owner, skipRestoreUi: true);
            // 整课窗口 XAML 默认最大化，而 WPF 不允许 ShowActivated=false + Maximized 一起 Show：
            // 先置 Normal 再 Show，显示路径在 Loaded 之后再恢复最大化
            win.ShowActivated = false;
            win.WindowState = WindowState.Normal;
            if (!show) PrepareHidden(win);
            var tcs = new TaskCompletionSource<bool>();
            void OnLoaded(object? s, RoutedEventArgs e) { win.Loaded -= OnLoaded; tcs.TrySetResult(true); }
            win.Loaded += OnLoaded;
            win.Show();
            await tcs.Task;
            if (!show)
            {
                try { win.Hide(); } catch { /* 保持后台 */ }
                HiddenBackgroundWindows.Add(win);
            }
            else { try { win.WindowState = WindowState.Maximized; } catch { /* 保持普通窗口 */ } }
        }
        else if (show && !win.IsVisible)
        {
            ShowWindow(win);
        }

        var path = (openPath ?? "").Trim();
        if (path.Length > 0 && File.Exists(path))
        {
            var cur = (win.CoursewarePath ?? "").Trim();
            if (cur.Length == 0 || !SamePath(cur, path))
            {
                var open = await win.OpenCoursewareAsync(path, ct);
                if (!open.Ok)
                    return (win, string.IsNullOrWhiteSpace(open.Error) ? "打开课件失败" : open.Error);
            }
        }
        return (win, "");
    }

    /// <summary>在整课课件窗口生成并保存一份新课件（后台执行，不弹窗）。</summary>
    public static Task<AgentApplyOutcome> GenerateAsync(Window owner, string yaml, string source, string note, CancellationToken ct)
        => OnUiAsync(owner, async () =>
        {
            var (win, _) = await EnsureWindowCoreAsync(owner, null, ct, show: false);
            if (win is null)
                return new AgentApplyOutcome { Ok = false, Error = "无法准备整课课件窗口" };
            return await win.GenerateYamlAsync(yaml, source, note, ct);
        });

    /// <summary>把 yaml 应用到指定课件（或整课窗口当前打开的课件）；后台执行，不弹窗。</summary>
    public static Task<AgentApplyOutcome> ApplyAsync(Window owner, string path, string yaml, string source, string note, CancellationToken ct)
        => OnUiAsync(owner, async () =>
        {
            var existing = FindWindow();
            var target = (path ?? "").Trim();
            if (target.Length == 0) target = (existing?.CoursewarePath ?? "").Trim();
            if (target.Length == 0)
                return new AgentApplyOutcome { Ok = false, Error = "当前没有关联的课件；新建课件请用 deck.draft + deck.save_draft，或先选定一份课件" };
            var (win, err) = await EnsureWindowCoreAsync(owner, target, ct, show: false);
            if (win is null)
                return new AgentApplyOutcome { Ok = false, Error = "无法准备整课课件窗口" };
            if (err.Length > 0)
                return new AgentApplyOutcome { Ok = false, Error = err };
            return await win.ApplyYamlAsync(yaml, source, note, ct);
        });

    /// <summary>在整课课件窗口打开指定课件（显式打开动作，会显示窗口）。</summary>
    public static Task<AgentApplyOutcome> OpenAsync(Window owner, string path, CancellationToken ct)
        => OnUiAsync(owner, async () =>
        {
            var (win, err) = await EnsureWindowCoreAsync(owner, path, ct, show: true);
            if (win is null)
                return new AgentApplyOutcome { Ok = false, Error = "无法打开整课课件窗口" };
            if (err.Length > 0)
                return new AgentApplyOutcome { Ok = false, Error = err };
            return new AgentApplyOutcome { Ok = true, Path = win.CoursewarePath ?? path };
        });

    /// <summary>老师点产物卡：打开课件并把窗口显示出来（AI 后台路径不会走到这里）。</summary>
    public static Task<AgentApplyOutcome> OpenForUserAsync(Window? owner, IAgentHost host, string path, CancellationToken ct)
    {
        if (host is WholeLessonWindow self)
            return OnUiAsync(self, async () =>
            {
                var outcome = await self.OpenCoursewareAsync(path, ct);
                if (outcome.Ok) ShowWindow(self);
                return outcome;
            });
        var win = owner ?? Application.Current?.MainWindow;
        if (win is null) return Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "没有可用的窗口" });
        return OpenAsync(win, path, ct);
    }

    /// <summary>读取指定课件（或整课窗口当前课件）的 yaml；没有课件时返回空串。后台执行，不弹窗。</summary>
    public static Task<string> GetYamlAsync(Window owner, string path, CancellationToken ct)
        => OnUiAsync(owner, async () =>
        {
            var existing = FindWindow();
            var target = (path ?? "").Trim();
            if (target.Length == 0) target = (existing?.CoursewarePath ?? "").Trim();
            if (target.Length == 0) return "";
            if (existing is null && !File.Exists(target)) return "";
            var (win, err) = await EnsureWindowCoreAsync(owner, target, ct, show: false);
            if (win is null || err.Length > 0) return "";
            return await win.GetCurrentYamlAsync(ct);
        });

    public static Task<AgentApplyOutcome> RevertAsync(Window owner, string path, string? checkpointId, CancellationToken ct)
        => OnUiAsync(owner, async () =>
        {
            var existing = FindWindow();
            var target = (path ?? "").Trim();
            if (target.Length == 0) target = (existing?.CoursewarePath ?? "").Trim();
            if (target.Length == 0)
                return new AgentApplyOutcome { Ok = false, Error = "当前没有关联的课件，无法回退" };
            var (win, err) = await EnsureWindowCoreAsync(owner, target, ct, show: false);
            if (win is null)
                return new AgentApplyOutcome { Ok = false, Error = "无法准备整课课件窗口" };
            if (err.Length > 0)
                return new AgentApplyOutcome { Ok = false, Error = err };
            return await win.RevertAsync(checkpointId, ct);
        });

    public static Task<string> PlayAsync(Window owner, string path, int page, CancellationToken ct)
        => OnUiAsync(owner, async () =>
        {
            var existing = FindWindow();
            var target = (path ?? "").Trim();
            if (target.Length == 0) target = (existing?.CoursewarePath ?? "").Trim();
            if (target.Length == 0)
                return "当前没有可播放的课件";
            var (win, err) = await EnsureWindowCoreAsync(owner, target, ct, show: true);
            if (win is null) return "无法打开整课课件窗口";
            if (err.Length > 0) return err;
            return await win.PlayAsync(page, ct);
        });

    /// <summary>
    /// 把发起者的会话绑定到这份课件，并让整课窗口也切到同一段对话（上下文不断开）。
    /// </summary>
    public static Task BindSessionAsync(Window owner, AgentChatPanel panel, string path, string title)
        => OnUiAsync(owner, async () =>
        {
            var win = FindWindow();
            var sid = panel.CurrentSessionId;
            if (win is not null && sid.Length > 0 && !string.IsNullOrWhiteSpace(path))
            {
                panel.BindCurrentSessionToCourseware(path, title);
                win.AdoptAgentSession(sid);
            }
            await Task.CompletedTask;
            return true;
        });

    /// <summary>开发自测：后台（不弹窗）生成一份课件，把结果写进 App.DataRoot/shell/bridge-check.log。</summary>
    internal static async Task RunHiddenGenerateCheckAsync(Window owner, string yamlPath)
    {
        var lines = new List<string>();
        void Log(string s) => lines.Add(DateTime.Now.ToString("HH:mm:ss") + " " + s);
        try
        {
            var yaml = File.ReadAllText(yamlPath);
            Log("yaml=" + yamlPath + " 长度=" + yaml.Length);
            Log("开始前整课窗口数=" + (Application.Current?.Windows.OfType<WholeLessonWindow>().Count() ?? 0));
            var outcome = await GenerateAsync(owner, yaml, "selfcheck", "后台生成验证", CancellationToken.None);
            Log("outcome.Ok=" + outcome.Ok + " path=" + outcome.Path + " error=" + outcome.Error);
            Log("产物文件存在=" + (outcome.Path.Length > 0 && File.Exists(outcome.Path)));
            var wins = Application.Current?.Windows.OfType<WholeLessonWindow>().ToList() ?? new List<WholeLessonWindow>();
            Log("结束后整课窗口数=" + wins.Count + " 其中可见=" + wins.Count(w => w.IsVisible));
            // 再验「老师显式打开」：应把后台窗口显示出来（最大化），而不是新开一个
            if (outcome.Ok && outcome.Path.Length > 0)
            {
                var opened = await OpenAsync(owner, outcome.Path, CancellationToken.None);
                Log("显式打开 Ok=" + opened.Ok + " error=" + opened.Error);
                var after = Application.Current?.Windows.OfType<WholeLessonWindow>().ToList() ?? new List<WholeLessonWindow>();
                Log("打开后整课窗口数=" + after.Count + " 其中可见=" + after.Count(w => w.IsVisible) +
                    " 窗口状态=" + string.Join(",", after.Select(w => w.WindowState.ToString())));
            }
        }
        catch (Exception ex) { Log("异常：" + ex.GetBaseException().Message); }
        try
        {
            var dir = Path.Combine(App.DataRoot, "shell");
            Directory.CreateDirectory(dir);
            File.WriteAllLines(Path.Combine(dir, "bridge-check.log"), lines);
        }
        catch { /* 日志写不进去不影响结论 */ }
    }
}
