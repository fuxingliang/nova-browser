using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Nova.Browser.Agent;

namespace Nova.Browser;

/// <summary>
/// 教学工作台：按“课前备课 → 课中上课 → 课后作业 → 资源沉淀”组织入口。
/// 已上线的模块直接打开；未上线的模块保留卡片与说明，点击只在底部提示，后续接入不改布局。
/// </summary>
public partial class TeachingWorkbenchWindow : Window, IAgentHost
{
    public sealed class WorkItem
    {
        public string Title { get; init; } = "";
        public string Desc { get; init; } = "";
        public string Glyph { get; init; } = "";
        public string Action { get; init; } = "";
        public bool Ready { get; init; }
        public string Status => Ready ? "可用" : "规划中";
    }

    private readonly Window _owner;
    private readonly CampusAuth _auth;
    private bool _ctxLoading;

    public TeachingWorkbenchWindow(Window owner)
    {
        InitializeComponent();
        try { _agentWidth = AgentUiPrefs.GetPanelWidth("workbench", 380); } catch { /* 用默认宽度 */ }
        AgentPanel.WidthRequested += AgentWidth_Requested;
        _owner = owner;
        _auth = owner is MainWindow main ? main.Campus : CampusAuth.Shared;
        Owner = owner;
        StatusText.Text = "教学资料：" + TeachingCloud.LastStatus;
        TeachingCloud.StatusChanged += OnCloudStatus;
        Closed += (_, _) => TeachingCloud.StatusChanged -= OnCloudStatus;
        Loaded += (_, _) =>
        {
            AgentPanel.Attach(this);
            LoadContext();
        };

        BeforeItems.ItemsSource = new[]
        {
            new WorkItem
            {
                Title = "备课包", Glyph = "\uE838", Action = "pack", Ready = true,
                Desc = "教案、整堂课件、练习单按同一课题打包，生成时互相对齐。",
            },
            new WorkItem
            {
                Title = "讲题课件", Glyph = "\uE7BE", Action = "lesson", Ready = true,
                Desc = "拍题或出题，自动生成一道题的讲解课件。",
            },
            new WorkItem
            {
                Title = "整课课件", Glyph = "\uE8F1", Action = "whole", Ready = true,
                Desc = "写课题与要求，生成整堂课 HTML 课件，答案可不出。",
            },
            new WorkItem
            {
                Title = "教案设计", Glyph = "\uE70F", Action = "plan", Ready = true,
                Desc = "教学目标、重难点、教学过程、板书设计，可打印。",
            },
            new WorkItem
            {
                Title = "练习单 / 分层作业", Glyph = "\uE8A5", Action = "sheet", Ready = true,
                Desc = "基础 / 提高 / 拓展三层，A4 打印，答案可选。",
            },
        };

        DuringItems.ItemsSource = new[]
        {
            new WorkItem
            {
                Title = "课堂讲评", Glyph = "\uE722", Action = "review", Ready = true,
                Desc = "手机拍照上传，匿名或表扬，多份解答对比投屏。",
            },
            new WorkItem
            {
                Title = "课件库", Glyph = "\uE8B7", Action = "library", Ready = true,
                Desc = "讲题 / 整课 / 讲评 / 教案 / 练习集中管理。",
            },
            new WorkItem
            {
                Title = "计时与随机点名", Glyph = "\uE916", Action = "tools", Ready = true,
                Desc = "课堂计时、随机抽人、小组计分。",
            },
            new WorkItem
            {
                Title = "白板批注", Glyph = "\uE70F", Action = "whiteboard", Ready = true,
                Desc = "独立白板，手写 / 批注 / 保存 PNG。",
            },
        };

        AfterItems.ItemsSource = new[]
        {
            new WorkItem
            {
                Title = "AI 自动阅卷", Glyph = "\uE9D5", Action = "automark", Ready = true,
                Desc = "在当前阅卷页按题判分，可选自动提交。",
            },
            new WorkItem
            {
                Title = "小考线", Glyph = "\uE8FD", Action = "smallexam", Ready = true,
                Desc = "手机拍纸质答卷，配准切割后逐题判分。",
            },
            new WorkItem
            {
                Title = "作业收发", Glyph = "\uE724", Action = "homework", Ready = true,
                Desc = "台账：布置、收回、批改与附件（随账号同步）。",
            },
            new WorkItem
            {
                Title = "成绩与学情", Glyph = "\uE9D2", Action = "scores", Ready = true,
                Desc = "平均分、及格率、分数段、题目得分率。",
            },
        };

        ResourceItems.ItemsSource = new[]
        {
            new WorkItem
            {
                Title = "资源嗅探", Glyph = "\uE721", Action = "sniffer", Ready = true,
                Desc = "抓取当前网页的图片 / 视频 / 音频。",
            },
            new WorkItem
            {
                Title = "校本题库", Glyph = "\uE8F1", Action = "bank", Ready = true,
                Desc = "录入与筛选题目，按难度导出练习单。",
            },
            new WorkItem
            {
                Title = "错题本", Glyph = "\uE734", Action = "mistakes", Ready = true,
                Desc = "按班级 / 学生 / 知识点记录，CSV 导出。",
            },
            new WorkItem
            {
                Title = "班级管理和名册", Glyph = "\uE77B", Action = "roster", Ready = true,
                Desc = "班级库与名册、家长绑定：缺考/请假也能发码、批量打印、导出表格。",
            },
        };
    }

    private void Card_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WorkItem item }) return;
        // 整个教学平台需登录：从工作台进入任一模块前再确认一次（覆盖“开着工作台后退出登录”）
        if (!TeachingGate.EnsureLogin(_owner, _auth)) return;

        switch (item.Action)
        {
            case "pack":
                new LessonPackWindow(_owner).Show();
                break;
            case "lesson":
                new LessonStudioWindow(_owner).Show();
                break;
            case "whole":
                new WholeLessonWindow(_owner).Show();
                break;
            case "plan":
                new TeachingDocWindow(_owner, TeachingDocKind.LessonPlan).Show();
                break;
            case "sheet":
                new TeachingDocWindow(_owner, TeachingDocKind.Worksheet).Show();
                break;
            case "review":
                new ClassroomReviewWindow(_owner).Show();
                break;
            case "library":
                new CoursewareLibraryWindow(_owner).Show();
                break;
            case "tools":
                ClassroomToolsWindow.ShowOrActivate(_owner);
                break;
            case "whiteboard":
                new WhiteboardWindow(_owner).Show();
                break;
            case "scores":
                new ScoreAnalysisWindow(_owner).Show();
                break;
            case "bank":
                new QuestionBankWindow(_owner).Show();
                break;
            case "mistakes":
                new MistakeBookWindow(_owner).Show();
                break;
            case "homework":
                new HomeworkWindow(_owner).Show();
                break;
            case "roster":
                new ClassRosterWindow(_owner).Show();
                break;
            case "automark":
                if (_owner is MainWindow mainMark) _ = mainMark.OpenAutoMarkAsync();
                break;
            case "smallexam":
                if (_owner is MainWindow mainExam) _ = mainExam.OpenSmallExamAsync();
                break;
            case "sniffer":
                if (_owner is MainWindow mainSniffer) mainSniffer.OpenSniffer();
                break;
            default:
                StatusText.Text = $"「{item.Title}」已列入规划：{item.Desc} 入口已保留，接入后无需改布局。";
                break;
        }
    }

    /// <summary>手动同步：云端为准。平时改动会自动上传，这里用于换电脑后立即拉取。</summary>
    private async void SyncCloud_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "正在与云端同步…";
        // 逐个文件回报"上传 2/5：xxx（1.2 MB）"，教室网慢时能看出卡在哪个文件
        StatusText.Text = await TeachingCloud.SyncAsync(progress: s => Dispatcher.Invoke(() => StatusText.Text = s));
    }

    private void OnCloudStatus()
    {
        try
        {
            Dispatcher.BeginInvoke(() => StatusText.Text = "教学资料：" + TeachingCloud.LastStatus);
        }
        catch { /* 窗口已关闭 */ }
    }

    private async void HealthButton_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "正在自检：文档目录、模型端点、讲题引擎…";
        var report = await TeachingHealth.CheckAsync();
        StatusText.Text = "自检完成。";
        MessageBox.Show(this, report, "教学环境自检", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    // ==================== 课件助手（IAgentHost，与课件库共享会话） ====================

    private bool _agentCollapsed;
    private string _agentCoursewarePath = "";
    private string _agentCoursewareTitle = "";

    public string Scope => "workbench";
    public string? CoursewarePath => _agentCoursewarePath.Length > 0 ? _agentCoursewarePath : null;
    public string CoursewareTitle => _agentCoursewareTitle.Length > 0 ? _agentCoursewareTitle : "教学工作台";
    public string SelectedPage => "";

    private void SetAgentCourseware(string? path)
    {
        var full = "";
        try { full = string.IsNullOrWhiteSpace(path) ? "" : Path.GetFullPath(path); }
        catch { full = (path ?? "").Trim(); }
        _agentCoursewarePath = full;
        _agentCoursewareTitle = "";
        if (full.Length > 0 && File.Exists(full))
        {
            try { _agentCoursewareTitle = CoursewareLibraryWindow.LoadLesson(full)?.Title ?? ""; } catch { /* 用文件名 */ }
            if (_agentCoursewareTitle.Length == 0) _agentCoursewareTitle = Path.GetFileNameWithoutExtension(full);
        }
    }

    public Task<string> GetCurrentYamlAsync(CancellationToken ct)
        => AgentDeckBridge.GetYamlAsync(this, _agentCoursewarePath, ct);

    public async Task<AgentApplyOutcome> ApplyYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.ApplyAsync(this, _agentCoursewarePath, yaml, source, note, ct);
        if (outcome.Ok)
        {
            SetAgentCourseware(outcome.Path);
            await AgentDeckBridge.BindSessionAsync(this, AgentPanel, _agentCoursewarePath, _agentCoursewareTitle);
        }
        return outcome;
    }

    public async Task<AgentApplyOutcome> GenerateYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.GenerateAsync(this, yaml, source, note, ct);
        if (outcome.Ok)
        {
            SetAgentCourseware(outcome.Path);
            await AgentDeckBridge.BindSessionAsync(this, AgentPanel, _agentCoursewarePath, _agentCoursewareTitle);
        }
        return outcome;
    }

    public async Task<AgentApplyOutcome> RevertAsync(string? checkpointId, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.RevertAsync(this, _agentCoursewarePath, checkpointId, ct);
        if (outcome.Ok) SetAgentCourseware(outcome.Path.Length > 0 ? outcome.Path : _agentCoursewarePath);
        return outcome;
    }

    public async Task<AgentApplyOutcome> OpenCoursewareAsync(string path, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.OpenAsync(this, path, ct);
        if (outcome.Ok)
        {
            SetAgentCourseware(outcome.Path.Length > 0 ? outcome.Path : path);
            await AgentDeckBridge.BindSessionAsync(this, AgentPanel, _agentCoursewarePath, _agentCoursewareTitle);
        }
        return outcome;
    }

    public Task<string> ConfirmAsync(string tool, string action, string summary, string risk, CancellationToken ct)
        => OnUiAsync(() => AgentPanel.ConfirmAsync(tool, action, summary, risk, ct));

    public Task<string> PlayAsync(int page, CancellationToken ct)
        => AgentDeckBridge.PlayAsync(this, _agentCoursewarePath, page, ct);

    private Task<T> OnUiAsync<T>(Func<Task<T>> fn)
    {
        if (Dispatcher.CheckAccess()) return fn();
        return Dispatcher.InvokeAsync(fn).Task.Unwrap();
    }

    private double _agentWidth = 380;

    private void AgentToggle_Click(object sender, RoutedEventArgs e)
    {
        _agentCollapsed = !_agentCollapsed;
        var w = Controls.AgentPanelLayout.ClampWidth(_agentWidth, ActualWidth > 0 ? ActualWidth : Width);
        AgentCol.Width = _agentCollapsed ? new GridLength(0) : new GridLength(w);
        AgentPanel.Visibility = _agentCollapsed ? Visibility.Collapsed : Visibility.Visible;
        AgentToggleButton.Content = _agentCollapsed ? "展开 AI 助手" : "AI 助手";
    }

    /// <summary>面板顶栏「⇔」预设宽度（一体机触屏不用拖分隔条）。</summary>
    private void AgentWidth_Requested(string action)
    {
        if (string.Equals(action, "collapse", StringComparison.OrdinalIgnoreCase))
        {
            if (!_agentCollapsed) AgentToggle_Click(this, new RoutedEventArgs());
            return;
        }
        var w = Controls.AgentPanelLayout.ResolveWidth(action, ActualWidth > 0 ? ActualWidth : Width);
        if (w <= 0) return;
        _agentWidth = w;
        if (_agentCollapsed)
        {
            _agentCollapsed = false;
            AgentPanel.Visibility = Visibility.Visible;
            AgentToggleButton.Content = "AI 助手";
        }
        AgentCol.Width = new GridLength(w);
        try { AgentUiPrefs.SetPanelWidth("workbench", w); } catch { /* 忽略 */ }
    }

    // ==================== 教学上下文 ====================

    private void LoadContext()
    {
        _ctxLoading = true;
        try
        {
            var ctx = TeachingContext.Current;
            var term = ctx.Term.Length > 0 ? ctx.Term : TeachingCurriculum.CurrentTerm();
            TermBox.ItemsSource = new[] { TeachingCurriculum.CurrentTerm(), term }.Distinct().ToArray();
            TermBox.Text = term;
            GradeBox.ItemsSource = TeachingCurriculum.Grades;
            GradeBox.Text = ctx.Grade;
            SubjectBox.ItemsSource = TeachingCurriculum.Subjects;
            SubjectBox.Text = ctx.Subject;
            TextbookBox.ItemsSource = TeachingCurriculum.Textbooks;
            // 默认教材：该年级学科有 2024 新教材就用新教材，高中用 2019 教材
            TextbookBox.Text = ctx.Textbook.Length > 0
                ? ctx.Textbook
                : TeachingCurriculum.PreferredTextbook(ctx.Grade, ctx.Subject);
            RebuildChapters(ctx.ChapterId);
        }
        finally { _ctxLoading = false; }
        ShowContextStatus();
    }

    private void RebuildChapters(string? selectId)
    {
        var grade = GradeBox.Text.Trim();
        var subject = SubjectBox.Text.Trim();
        var textbook = TextbookBox.Text.Trim();
        var chapters = TeachingCurriculum.Chapters(grade, subject, textbook).ToList();

        // 切年级 / 学科后原教材可能没有对应册次（如初中教材切到高一），自动换到合适版本
        if (chapters.Count == 0 && subject.Length > 0)
        {
            var better = TeachingCurriculum.PreferredTextbook(grade, subject);
            if (better.Length > 0 && better != textbook)
            {
                textbook = better;
                TextbookBox.Text = better;
                chapters = TeachingCurriculum.Chapters(grade, subject, textbook).ToList();
            }
        }

        var items = new List<TeachingCurriculum.Node> { new() { Id = "", Name = "（不指定章节）" } };
        items.AddRange(chapters);
        ChapterBox.ItemsSource = items;
        var hit = items.FirstOrDefault(x => x.Id.Length > 0 && x.Id == (selectId ?? ""));
        ChapterBox.SelectedItem = hit ?? items[0];
        ChapterBox.Text = hit?.Name ?? "";
    }

    private void Context_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ctxLoading) return;
        _ctxLoading = true;
        try
        {
            // 年级 / 学科 / 教材变了，章节列表跟着换
            if (!ReferenceEquals(sender, TermBox))
            {
                if (sender is ComboBox box && box.SelectedItem is string picked && picked.Length > 0)
                    box.Text = picked;
                RebuildChapters(TeachingContext.Current.ChapterId);
            }
        }
        finally { _ctxLoading = false; }
        SaveContext();
    }

    private void Chapter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ctxLoading) return;
        SaveContext();
    }

    private void Context_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_ctxLoading) return;
        SaveContext();
    }

    /// <summary>输入框里按回车就提交（离开焦点会触发 LostFocus 保存）。</summary>
    private void Context_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (sender is ComboBox box)
            box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
    }

    private void Chapter_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_ctxLoading) return;
        var typed = (ChapterBox.Text ?? "").Trim();
        var current = ChapterBox.SelectedItem as TeachingCurriculum.Node;
        if (current is not null && current.Id.Length > 0 && current.Name == typed)
        {
            SaveContext();
            return;
        }
        if (typed.Length == 0)
        {
            ChapterBox.SelectedItem = (ChapterBox.ItemsSource as IEnumerable<TeachingCurriculum.Node>)?.FirstOrDefault();
            SaveContext();
            return;
        }
        // 直接输入的新章节：建一棵自建节点，挂在当前年级 / 学科 / 教材下
        var grade = GradeBox.Text.Trim() is { Length: > 0 } g ? g : "未分年级";
        var subject = SubjectBox.Text.Trim() is { Length: > 0 } s ? s : "未分学科";
        var textbook = TextbookBox.Text.Trim() is { Length: > 0 } t ? t : "自编";
        var volume = TeachingCurriculum.Volumes(grade, subject, textbook).FirstOrDefault()?.Volume ?? grade;
        var node = TeachingCurriculum.AddCustomChapter(grade, subject, textbook, volume, typed);
        _ctxLoading = true;
        try { RebuildChapters(node.Id); }
        finally { _ctxLoading = false; }
        SaveContext();
    }

    private void SaveContext()
    {
        if (_ctxLoading) return;
        var ctx = TeachingContext.Current;
        ctx.Term = TermBox.Text.Trim();
        ctx.Grade = GradeBox.Text.Trim();
        ctx.Subject = SubjectBox.Text.Trim();
        ctx.Textbook = TextbookBox.Text.Trim();
        if (ChapterBox.SelectedItem is TeachingCurriculum.Node node && node.Id.Length > 0)
            ctx.SetChapter(node);
        else
            ctx.SetChapter(null);
        ctx.Save();
        ShowContextStatus();
    }

    private void ShowContextStatus()
    {
        var ctx = TeachingContext.Current;
        var parts = new[] { ctx.Term, ctx.Grade, ctx.Subject, ctx.Textbook, ctx.ChapterName }
            .Where(x => x.Length > 0);
        var text = string.Join(" · ", parts);
        StatusText.Text = text.Length > 0
            ? "当前教学进度：" + text + "（新建课件 / 教案 / 练习单会自动带上）"
            : "还没选年级和章节：选好后，新建内容会自动归类。";
    }
}

/// <summary>
/// 教学平台统一门禁：教学工作台及其下所有模块（讲题 / 整课课件、教案、练习单、课堂讲评、
/// 课件库、课堂工具、白板、成绩、题库、错题、作业、名单、资源嗅探）都必须登录校园账号。
/// 授权到期与功能位仍由各模块自行核验（例如 AI 阅卷还要求单位开放 marking）。
/// </summary>
internal static class TeachingGate
{
    /// <summary>未登录时弹登录窗；返回是否已登录。取消登录返回 false，调用方不要继续打开模块。</summary>
    public static bool EnsureLogin(Window owner, CampusAuth auth)
    {
        if (auth.IsLoggedIn) return true;
        return new LoginWindow(auth) { Owner = owner }.ShowDialog() == true;
    }
}
