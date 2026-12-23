using System.IO;
using System.Text;
using Nova.Browser;
using Nova.Browser.Agent;

namespace Nova.Acceptance;

/// <summary>
/// 无头宿主：把整课课件窗口的 IAgentHost 能力落到沙箱里的真实 HTML + sidecar 文件上。
/// 工具（deck.draft / edit_page / aid.import / courseware.* 等）走真实实现与真实文件读写，不依赖 WPF 窗口。
/// </summary>
internal sealed class AcceptanceHost : IAgentHost
{
    private string _fallbackYaml = "";

    public string Scope { get; set; } = "courseware";
    public string? CoursewarePath { get; set; }
    public string CoursewareTitle { get; set; } = "";
    public string SelectedPage { get; set; } = "";
    public List<string> Opened { get; } = [];
    public List<string> ApplyNotes { get; } = [];
    public List<string> GateCalls { get; } = [];
    public List<string> PlayCalls { get; } = [];
    /// <summary>为 true 时 gate 一律放行；为 false 时返回 deny（验收拒绝路径）。</summary>
    public bool AllowGate { get; set; } = true;
    /// <summary>课件新建 / 切换后回调（模拟真实窗口的 AgentDeckBridge.BindSessionAsync：把当前对话绑定到新课件）。</summary>
    public Action<string, string>? OnCoursewareChanged { get; set; }

    public Task<string> GetCurrentYamlAsync(CancellationToken ct)
    {
        var path = CoursewarePath ?? "";
        if (path.Length > 0 && File.Exists(path))
        {
            try
            {
                var lesson = CoursewareLibraryWindow.LoadLesson(path);
                if (lesson is not null) return Task.FromResult(DeckYaml.Write(lesson));
            }
            catch { /* 读不出来用缓存 */ }
        }
        return Task.FromResult(_fallbackYaml);
    }

    public Task<AgentApplyOutcome> ApplyYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        var path = CoursewarePath ?? "";
        if (path.Length == 0 || !File.Exists(path))
            return Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "当前没有打开的课件" });
        var outcome = SaveYaml(path, yaml, CoursewareTitle, overwrite: true);
        if (outcome.Ok)
        {
            ApplyNotes.Add(source + ":" + note);
            OnCoursewareChanged?.Invoke(outcome.Path, CoursewareTitle);
        }
        return Task.FromResult(outcome);
    }

    public Task<AgentApplyOutcome> GenerateYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        var outcome = SaveYaml("", yaml, CoursewareTitle, overwrite: false);
        if (outcome.Ok)
        {
            ApplyNotes.Add("generate:" + note);
            OnCoursewareChanged?.Invoke(outcome.Path, CoursewareTitle);
        }
        return Task.FromResult(outcome);
    }

    /// <summary>验收夹具初始化：把 yaml 落成一份真实课件并设为当前课件。</summary>
    public (bool Ok, string Path, string Error) SeedYaml(string yaml)
    {
        var outcome = SaveYaml("", yaml, Fixtures.BaseTitle, overwrite: false);
        return (outcome.Ok, outcome.Path, outcome.Error);
    }

    private AgentApplyOutcome SaveYaml(string target, string yaml, string fallbackTitle, bool overwrite)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(yaml))
                return new AgentApplyOutcome { Ok = false, Error = "没有收到可应用的 lesson.yaml" };
            var (metaTitle, metaGrade, metaSubject, metaChapter) = DeckPlan.ReadYamlMeta(yaml);
            var title = metaTitle.Length > 0 ? metaTitle : fallbackTitle;
            if (title.Length == 0) title = "验收测试课件";
            var grade = metaGrade.Length > 0 ? metaGrade : "七年级";
            var subject = metaSubject.Length > 0 ? metaSubject : "数学";
            var tags = new CoursewareTags
            {
                Grade = grade,
                Subject = subject,
                ChapterName = metaChapter,
                Textbook = "人教版（2024）七年级数学上册",
            };
            var folder = target.Length > 0 ? (Path.GetDirectoryName(target) ?? "") : CoursewareStore.WholeLessonFolder(tags);
            var lesson = DeckPlan.BuildLessonFromYaml(yaml, title, folder);
            if (lesson is null || lesson.Cycles.Count == 0)
                return new AgentApplyOutcome { Ok = false, Error = "yaml 里没有读出可用的页面" };
            if (string.IsNullOrWhiteSpace(lesson.Title)) lesson.Title = title;
            if (string.IsNullOrWhiteSpace(lesson.Grade)) lesson.Grade = grade;
            if (string.IsNullOrWhiteSpace(lesson.Subject)) lesson.Subject = subject;
            WholeLessonHtml.Normalize(lesson);
            DeckPlan.DeriveAll(lesson);
            DeckPlan.CompileSteps(lesson);
            var html = WholeLessonHtml.Build(lesson);

            string path;
            if (overwrite && target.Length > 0)
            {
                path = target;
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? folder);
                File.WriteAllText(path, html, new UTF8Encoding(false));
            }
            else
            {
                Directory.CreateDirectory(folder);
                var baseName = "整课-" + SafeName(lesson.Title);
                path = CoursewareStore.WriteDocFileFresh(folder, baseName, html);
            }

            var sidecar = new
            {
                pack_role = "whole",
                title = lesson.Title,
                grade = lesson.Grade,
                subject = lesson.Subject,
                duration = lesson.Duration,
                slides = lesson.Cycles.Sum(c => c.Slides.Count),
                cycles = lesson.Cycles.Count,
                chapter = tags.ChapterName,
                chapter_name = tags.ChapterName,
                html = Path.GetFileName(path),
                createdAt = DateTime.Now.ToString("o"),
                lesson,
            };
            TeachingContext.WriteSidecar(path, sidecar, "whole");
            _fallbackYaml = yaml;
            CoursewarePath = path;
            CoursewareTitle = lesson.Title;
            return new AgentApplyOutcome { Ok = true, Path = path };
        }
        catch (Exception ex)
        {
            return new AgentApplyOutcome { Ok = false, Error = ex.GetBaseException().Message };
        }
    }

    public Task<AgentApplyOutcome> OpenCoursewareAsync(string path, CancellationToken ct)
    {
        string full;
        try { full = Path.GetFullPath(path ?? ""); }
        catch { return Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "课件路径不合法" }); }
        if (!File.Exists(full))
            return Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "找不到这份课件：" + path });
        var lesson = CoursewareLibraryWindow.LoadLesson(full);
        if (lesson is null || lesson.Cycles.Count == 0)
            return Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "这份资料不是可编辑的整课课件" });
        CoursewarePath = full;
        CoursewareTitle = lesson.Title;
        Opened.Add(full);
        OnCoursewareChanged?.Invoke(full, lesson.Title);
        return Task.FromResult(new AgentApplyOutcome { Ok = true, Path = full });
    }

    public Task<AgentApplyOutcome> RevertAsync(string? checkpointId, CancellationToken ct)
    {
        var path = CoursewarePath ?? "";
        var res = AgentCheckpointStore.Revert(path, checkpointId);
        if (!res.Ok) return Task.FromResult(new AgentApplyOutcome { Ok = false, Error = res.Error });
        var lesson = CoursewareLibraryWindow.LoadLesson(path);
        if (lesson is not null) CoursewareTitle = lesson.Title;
        return Task.FromResult(new AgentApplyOutcome { Ok = true, Path = path });
    }

    public Task<string> ConfirmAsync(string tool, string action, string summary, string risk, CancellationToken ct)
    {
        GateCalls.Add(tool + "|" + action);
        return Task.FromResult(AllowGate ? "allow" : "deny");
    }

    public Task<string> PlayAsync(int page, CancellationToken ct)
    {
        PlayCalls.Add(page.ToString());
        return Task.FromResult("");
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in (name ?? "").Trim())
            sb.Append(invalid.Contains(c) || c is '\\' or '/' ? '_' : c);
        var text = sb.ToString().Trim().TrimEnd('.');
        if (text.Length == 0) text = "整课课件";
        return text.Length > 32 ? text[..32] : text;
    }
}
