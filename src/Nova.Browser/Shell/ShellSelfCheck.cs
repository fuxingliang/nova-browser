using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nova.Browser.Agent;

namespace Nova.Browser.Shell;

/// <summary>
/// Phase 0 启动自检（仅 DEBUG 调用）：验证事件总线 / 视图注册表 / 视图状态 / 密度字典 / 形态状态是否可用。
/// 结果写到 <c>App.DataRoot/shell/selfcheck.log</c>，不影响任何现有功能。
/// </summary>
public static class ShellSelfCheck
{
    private const string ProbeViewId = "selfcheck.view";

    public static string Run()
    {
        var lines = new List<string>();
        var ok = true;

        void Check(string name, Func<bool> test)
        {
            bool pass;
            try { pass = test(); }
            catch (Exception ex) { pass = false; lines.Add("  异常：" + ex.Message); }
            if (!pass) ok = false;
            lines.Add((pass ? "PASS  " : "FAIL  ") + name);
        }

        Check("EventBus 分发", () =>
        {
            var got = 0;
            using var token = EventBus.Subscribe<string>(null, _ => got++);
            EventBus.Publish("ping");
            return got == 1;
        });

        Check("EventBus 退订", () =>
        {
            var got = 0;
            var token = EventBus.Subscribe<string>(null, _ => got++);
            token.Dispose();
            EventBus.Publish("ping");
            return got == 0;
        });

        Check("ViewHost 注册与查询", () =>
        {
            ViewHost.Register(new ViewDescriptor { Id = ProbeViewId, Title = "自检", Factory = () => null });
            return ViewHost.TryGet(ProbeViewId, out _);
        });

        Check("ViewHost 无容器时不创建界面", () => ViewHost.Open(ProbeViewId) is null);

        Check("视图状态读写", () =>
        {
            ViewHost.SaveState(ProbeViewId, "{\"page\":3}");
            var s = ViewHost.LoadState(ProbeViewId);
            return s is not null && s.Contains("3");
        });

        Check("密度字典已加载", () =>
            System.Windows.Application.Current?.TryFindResource("Shell.ControlHeight") is not null);

        Check("形态状态往返", () =>
        {
            var before = ShellModeManager.Current;
            ShellModeManager.Apply(ShellMode.Teach);
            var switched = ShellModeManager.Current == ShellMode.Teach;
            ShellModeManager.Apply(before);
            return switched && ShellModeManager.Current == before;
        });

        // 每迁入一个视图都自动校验：工厂能创建出 UI 元素（XAML 能解析、构造不抛）
        Check("已注册视图工厂可创建", () =>
        {
            foreach (var d in ViewHost.Descriptors)
            {
                if (string.Equals(d.Id, ProbeViewId, StringComparison.OrdinalIgnoreCase)) continue; // 探针工厂故意返回 null
                var content = d.Factory();
                if (content is not System.Windows.UIElement) return false;
            }
            return true;
        });

        // 迁出视图后，原来的独立窗口入口必须还能用（只做创建校验，不显示）
        // 注意：创建的窗口必须 Close——留着不关会让 WPF 认为"还有窗口没关"，退出程序时进程不退。
        Check("一键备课独立窗口外壳可创建", () =>
        {
            var w = new LessonPipelineWindow(null!);
            var ok = w.Pipeline is not null;
            try { w.Close(); } catch { /* 未显示的窗口关闭失败不影响结论 */ }
            return ok;
        });

        // ── 跨形态任务层（M6）──────────────────────────────────────────────────

        Check("任务层生命周期", () =>
        {
            var t = TaskRunner.Start("自检任务", ProbeViewId);
            var activeDuring = TaskRunner.HasActive;
            TaskRunner.Report(t.Id, 0.5, "自检进度");
            var mid = TaskRunner.Active.Any(x => x.Id == t.Id && x.Progress == 0.5);
            TaskRunner.Complete(t.Id, ok: true);
            var doneAfter = !TaskRunner.HasActive;
            TaskRunner.Complete(t.Id, ok: true); // 幂等：已结束再调用不应复活
            return activeDuring && mid && doneAfter;
        });

        Check("按视图归属取消任务", () =>
        {
            var cancelled = false;
            TaskRunner.Start("自检取消", "owner-x", () => cancelled = true);
            var n = TaskRunner.CancelOwnedBy("owner-x");
            return n == 1 && cancelled && TaskRunner.Active.Count == 0;
        });

        Check("跨形态进度指示窗口可创建", () =>
        {
            var w = new TaskIndicatorWindow();
            w.SetTexts("自检", "进行中", "查看");
            var ok = w.TitleText.Text == "自检";
            try { w.Close(); } catch { /* 未显示的窗口关闭失败不影响结论 */ }
            return ok;
        });

        // ── AI 单例化（共享运行时；不读写用户会话磁盘、不改变 CurrentSession）──────────────

        Check("AI 多面板共享同一运行时与同一 Service", () =>
        {
            var svc = AgentRuntime.Shared.Service;
            var prevHost = svc.ActiveHost;
            var prevSession = svc.CurrentSession;
            var prevNotify = AgentRuntime.Shared.NotifyPanel;
            var p1 = new Nova.Browser.Controls.AgentChatPanel();
            var p2 = new Nova.Browser.Controls.AgentChatPanel();
            try
            {
                p1.Attach(new SelfCheckHost { Scope = "global" });
                p2.Attach(new SelfCheckHost { Scope = "library" });
                return ReferenceEquals(p1.ServiceForCheck, svc) &&
                       ReferenceEquals(p2.ServiceForCheck, svc) &&
                       svc.IsSharedMode &&
                       ReferenceEquals(svc.CurrentSession, prevSession);
            }
            finally
            {
                p1.DetachForCheck();
                p2.DetachForCheck();
                svc.SetActiveHost(prevHost);
                AgentRuntime.Shared.NotifyPanel = prevNotify;
            }
        });

        Check("AI 焦点切换只改上下文宿主不改会话", () =>
        {
            var svc = AgentRuntime.Shared.Service;
            var prevHost = svc.ActiveHost;
            var prevSession = svc.CurrentSession;
            try
            {
                var a = new SelfCheckHost { Scope = "global" };
                var b = new SelfCheckHost { Scope = "courseware", CoursewarePath = "D:\\selfcheck\\demo.html" };
                svc.SetActiveHost(a);
                var firstOk = ReferenceEquals(svc.ActiveHost, a);
                svc.SetActiveHost(b);
                return firstOk && ReferenceEquals(svc.ActiveHost, b) &&
                       ReferenceEquals(svc.CurrentSession, prevSession);
            }
            finally { svc.SetActiveHost(prevHost); }
        });

        Check("AI 按形态过滤工具：浏览只读 / 备课全量 / 课堂不改课件", () =>
        {
            var svc = AgentRuntime.Shared.Service;
            var beforeMode = ShellModeManager.Current;
            try
            {
                var globalHost = new SelfCheckHost { Scope = "global" };
                ShellModeManager.Apply(ShellMode.Browse);
                var browseTools = svc.ToolsForHost(globalHost);
                var browseRoOk = svc.PromptModeForHost(globalHost) == "browse_ro" &&
                                 browseTools.Find("web.search") is not null &&
                                 browseTools.Find("deck.draft") is null &&
                                 browseTools.Find("deck.apply_yaml") is null &&
                                 browseTools.Find("courseware.open") is null &&
                                 browseTools.Find("aid.import") is null &&
                                 browseTools.Find("file.write") is null;

                ShellModeManager.Apply(ShellMode.Teach);
                var teachTools = svc.ToolsForHost(globalHost);
                var teachOk = svc.PromptModeForHost(globalHost) is null &&
                              teachTools.Find("deck.draft") is not null &&
                              teachTools.Find("deck.apply_yaml") is not null &&
                              teachTools.Find("deck.save_draft") is not null;

                var classHost = new SelfCheckReviewHost { Scope = "courseware" };
                var classTools = svc.ToolsForHost(classHost);
                var classOk = svc.PromptModeForHost(classHost) == "classroom" &&
                              classTools.Find("classroom.review") is not null &&
                              classTools.Find("deck.read") is not null &&
                              classTools.Find("deck.apply_yaml") is null &&
                              classTools.Find("deck.save_draft") is null &&
                              classTools.Find("courseware.open") is null &&
                              classTools.Find("file.write") is null;

                return browseRoOk && teachOk && classOk;
            }
            finally { ShellModeManager.Apply(beforeMode); }
        });

        // 清理自检痕迹：注销临时视图 + 删掉写进偏好的状态，绝不污染真实导航与用户数据
        try { ViewHost.Unregister(ProbeViewId); } catch { /* 清理失败不影响启动 */ }
        try { if (ShellPrefs.Data.ViewStates.Remove(ProbeViewId)) ShellPrefs.Save(); } catch { }

        var report = (ok ? "OK" : "FAILED") + " · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                     + Environment.NewLine + string.Join(Environment.NewLine, lines);

        try
        {
            var dir = Path.Combine(App.DataRoot, "shell");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "selfcheck.log"), report + Environment.NewLine, new UTF8Encoding(false));
        }
        catch { /* 自检日志写不进去不影响启动 */ }

        return report;
    }

    private class SelfCheckHost : IAgentHost
    {
        public string Scope { get; set; } = "global";
        public string? CoursewarePath { get; set; }
        public string CoursewareTitle => "自检";
        public string SelectedPage => "";
        public Task<string> GetCurrentYamlAsync(CancellationToken ct) => Task.FromResult("");
        public Task<AgentApplyOutcome> ApplyYamlAsync(string yaml, string source, string note, CancellationToken ct)
            => Task.FromResult(new AgentApplyOutcome { Ok = false });
        public Task<AgentApplyOutcome> GenerateYamlAsync(string yaml, string source, string note, CancellationToken ct)
            => Task.FromResult(new AgentApplyOutcome { Ok = false });
        public Task<AgentApplyOutcome> RevertAsync(string? checkpointId, CancellationToken ct)
            => Task.FromResult(new AgentApplyOutcome { Ok = false });
        public Task<AgentApplyOutcome> OpenCoursewareAsync(string path, CancellationToken ct)
            => Task.FromResult(new AgentApplyOutcome { Ok = false });
        public Task<string> ConfirmAsync(string tool, string action, string summary, string risk, CancellationToken ct)
            => Task.FromResult("deny");
        public Task<string> PlayAsync(int page, CancellationToken ct) => Task.FromResult("");
    }

    private sealed class SelfCheckReviewHost : SelfCheckHost, IAgentReviewHost
    {
        public Task<string> PlayReviewFileAsync(string htmlPath, string title, CancellationToken ct) => Task.FromResult("");
    }
}
