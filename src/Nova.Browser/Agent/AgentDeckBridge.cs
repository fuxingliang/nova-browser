using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Nova.Browser.Controls;

namespace Nova.Browser.Agent;

/// <summary>
/// 让任意窗口的 AI 助手共享「整课课件」的生成 / 修改能力：
/// 需要产出或修改课件时自动找到（或打开）整课课件窗口执行，
/// 不要求老师自己切窗口、也不要求手动导入 yaml / md。
/// </summary>
public static class AgentDeckBridge
{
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

    private static async Task<(WholeLessonWindow? Win, string Error)> EnsureWindowCoreAsync(
        Window owner, string? openPath, CancellationToken ct)
    {
        var win = FindWindow();
        if (win is null)
        {
            win = new WholeLessonWindow(owner, skipRestoreUi: true) { ShowActivated = false };
            var tcs = new TaskCompletionSource<bool>();
            void OnLoaded(object? s, RoutedEventArgs e) { win.Loaded -= OnLoaded; tcs.TrySetResult(true); }
            win.Loaded += OnLoaded;
            win.Show();
            await tcs.Task;
        }
        else if (!win.IsVisible)
        {
            win.Show();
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

    /// <summary>在整课课件窗口生成并保存一份新课件（没有窗口会自动打开一个，不抢焦点）。</summary>
    public static Task<AgentApplyOutcome> GenerateAsync(Window owner, string yaml, string source, string note, CancellationToken ct)
        => OnUiAsync(owner, async () =>
        {
            var (win, _) = await EnsureWindowCoreAsync(owner, null, ct);
            if (win is null)
                return new AgentApplyOutcome { Ok = false, Error = "无法打开整课课件窗口" };
            return await win.GenerateYamlAsync(yaml, source, note, ct);
        });

    /// <summary>把 yaml 应用到指定课件（或整课窗口当前打开的课件）。</summary>
    public static Task<AgentApplyOutcome> ApplyAsync(Window owner, string path, string yaml, string source, string note, CancellationToken ct)
        => OnUiAsync(owner, async () =>
        {
            var existing = FindWindow();
            var target = (path ?? "").Trim();
            if (target.Length == 0) target = (existing?.CoursewarePath ?? "").Trim();
            if (target.Length == 0)
                return new AgentApplyOutcome { Ok = false, Error = "当前没有关联的课件；新建课件请用 deck.draft + deck.save_draft，或先选定一份课件" };
            var (win, err) = await EnsureWindowCoreAsync(owner, target, ct);
            if (win is null)
                return new AgentApplyOutcome { Ok = false, Error = "无法打开整课课件窗口" };
            if (err.Length > 0)
                return new AgentApplyOutcome { Ok = false, Error = err };
            return await win.ApplyYamlAsync(yaml, source, note, ct);
        });

    /// <summary>在整课课件窗口打开指定课件。</summary>
    public static Task<AgentApplyOutcome> OpenAsync(Window owner, string path, CancellationToken ct)
        => OnUiAsync(owner, async () =>
        {
            var (win, err) = await EnsureWindowCoreAsync(owner, path, ct);
            if (win is null)
                return new AgentApplyOutcome { Ok = false, Error = "无法打开整课课件窗口" };
            if (err.Length > 0)
                return new AgentApplyOutcome { Ok = false, Error = err };
            return new AgentApplyOutcome { Ok = true, Path = win.CoursewarePath ?? path };
        });

    /// <summary>读取指定课件（或整课窗口当前课件）的 yaml；没有课件时返回空串。</summary>
    public static Task<string> GetYamlAsync(Window owner, string path, CancellationToken ct)
        => OnUiAsync(owner, async () =>
        {
            var existing = FindWindow();
            var target = (path ?? "").Trim();
            if (target.Length == 0) target = (existing?.CoursewarePath ?? "").Trim();
            if (target.Length == 0) return "";
            if (existing is null && !File.Exists(target)) return "";
            var (win, err) = await EnsureWindowCoreAsync(owner, target, ct);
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
            var (win, err) = await EnsureWindowCoreAsync(owner, target, ct);
            if (win is null)
                return new AgentApplyOutcome { Ok = false, Error = "无法打开整课课件窗口" };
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
            var (win, err) = await EnsureWindowCoreAsync(owner, target, ct);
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
}
