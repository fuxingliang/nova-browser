using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Nova.Browser;

public enum TeachingDocKind
{
    LessonPlan,
    Worksheet,
}

/// <summary>
/// 教案与练习单共用的备课窗口：左侧文档库，右侧按类型显示不同表单。
/// 文本模型产出结构化 JSON，本地编译成 A4 打印版 HTML；不需要识图。
/// </summary>
public partial class TeachingDocWindow : Window
{
    private sealed class ModelChoice
    {
        public string Label { get; init; } = "";
        public string BaseUrl { get; init; } = "";
        public string Model { get; init; } = "";
        public override string ToString() => Label;
    }

    private readonly TeachingDocKind _kind;
    private readonly string _folder;
    private readonly string _kindLabel;
    private readonly LessonPack? _pack;
    /// <summary>打开已生成的教案时传入 sidecar 路径（浏览 + 按新要求修改）。</summary>
    private readonly string? _openPlanPath;
    private string? _lastPath;
    private string? _lastJson;
    private LessonPlan? _lastPlan;
    private CoursewareTags? _lastTags;
    private List<CoursewareItem> _items = [];
    private bool _busy;
    private bool _libraryLoading;
    private bool _tagFilling;
    private CancellationTokenSource? _cts;

    // 生成过程的步骤日志与计时：让老师看到「现在在做什么、花了多久」
    private readonly Stopwatch _stepWatch = new();
    private readonly List<string> _stepLines = [];
    private readonly DispatcherTimer _stepTicker = new() { Interval = TimeSpan.FromSeconds(1) };
    private TimeSpan _lastMark;
    private string _statusBase = "";

    /// <summary>老师手工选定的同课教案（练习单用）；为空时按课题自动匹配。</summary>
    private LessonPack? _linkedPlan;
    /// <summary>程序设置下拉选中项时，屏蔽 SelectionChanged 回填课题。</summary>
    private bool _planPicking;

    private sealed class PlanChoice
    {
        public string Label { get; init; } = "";
        public LessonPack? Pack { get; init; }
    }

    /// <summary>教案窗口的「新授课型」选项；Spec 为空表示让模型按课题自动判定。</summary>
    private sealed class MethodChoice
    {
        public string Label { get; init; } = "";
        public LessonTypeSpec? Spec { get; init; }
    }

    public TeachingDocWindow(Window owner, TeachingDocKind kind, LessonPack? pack = null,
        string? openPlanPath = null)
    {
        InitializeComponent();
        _stepTicker.Tick += (_, _) => RefreshStatus();
        Owner = owner;
        _kind = kind;
        _pack = pack;
        _openPlanPath = openPlanPath;
        _kindLabel = kind == TeachingDocKind.LessonPlan ? "教案" : "练习单";
        _folder = Path.Combine(AppSettings.GetLessonFolder(),
            kind == TeachingDocKind.LessonPlan ? "教案" : "练习单");

        Title = kind == TeachingDocKind.LessonPlan ? "教案设计" : "练习单与分层作业";
        HeaderTitle.Text = Title;
        HeaderIcon.Text = kind == TeachingDocKind.LessonPlan ? "\uE70F" : "\uE8A5";
        HeaderSubtitle.Text = kind == TeachingDocKind.LessonPlan
            ? "生成可打印的完整教案"
            : "按基础 / 提高 / 拓展分层，打印即用";
        LibraryTitle.Text = kind == TeachingDocKind.LessonPlan ? "教案库" : "练习单库";
        GenerateButton.Content = kind == TeachingDocKind.LessonPlan ? "生成教案" : "生成练习单";
        PlanFields.Visibility = kind == TeachingDocKind.LessonPlan ? Visibility.Visible : Visibility.Collapsed;
        SheetFields.Visibility = kind == TeachingDocKind.LessonPlan ? Visibility.Collapsed : Visibility.Visible;
        SheetPlanRow.Visibility = kind == TeachingDocKind.Worksheet ? Visibility.Visible : Visibility.Collapsed;
        PlanHint.Visibility = kind == TeachingDocKind.Worksheet ? Visibility.Visible : Visibility.Collapsed;
        ExportWordButton.Visibility = kind == TeachingDocKind.LessonPlan ? Visibility.Visible : Visibility.Collapsed;
        InitPlanOptions();

        RequirementBox.Text = kind == TeachingDocKind.LessonPlan
            ? "重点讲清知识的发生过程；安排 2 次学生板演；作业分基础与提高两层。"
            : "基础题模仿例题，提高题需要两步以上，拓展题联系生活情境。";
        StatusText.Text = kind == TeachingDocKind.LessonPlan
            ? "填好课题后点“生成教案”。生成完可在浏览器里打印或存 PDF。"
            : "填好课题与题量后点“生成练习单”。答案与解析可勾选。";

        Loaded += (_, _) =>
        {
            BuildModelChoices();
            InitTags();
            ApplyPackContext();
            ReloadPlanPicker();
            LoadLibrary();
            if (_openPlanPath is { Length: > 0 }) LoadExistingPlan(_openPlanPath);
        };
        Closed += (_, _) => { try { _cts?.Cancel(); } catch { /* 已释放 */ } };
    }

    private void InitPlanOptions()
    {
        var items = new List<MethodChoice>
        {
            new() { Label = "自动判定（按课题选最合适）", Spec = null },
        };
        foreach (var spec in LessonTypeCatalog.All)
            items.Add(new MethodChoice { Label = spec.Name, Spec = spec });
        MethodBox.ItemsSource = items;
        MethodBox.SelectedIndex = 0;
    }

    /// <summary>老师指定的新授课型；选「自动判定」时返回 null，由模型判断后写进 lessonType。</summary>
    private LessonTypeSpec? CurrentMethodSpec() => (MethodBox.SelectedItem as MethodChoice)?.Spec;

    private void BuildModelChoices()
    {
        var choices = new List<ModelChoice>
        {
            new()
            {
                Label = $"Nova 默认模型（{AppSettings.LlmModel}）",
                BaseUrl = AppSettings.LlmBaseUrl,
                Model = AppSettings.LlmModel,
            },
        };

        foreach (var ep in AppSettings.LlmEndpoints)
        {
            if (string.IsNullOrWhiteSpace(ep.BaseUrl)) continue;
            if (string.Equals(ep.BaseUrl.TrimEnd('/'), AppSettings.LlmBaseUrl.TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase))
                continue;
            var model = ep.Model;
            if (string.IsNullOrWhiteSpace(model))
                AppSettings.LlmModelByBase.TryGetValue(AppSettings.LlmServiceKey(ep.BaseUrl), out model);
            choices.Add(new ModelChoice { Label = ep.Display, BaseUrl = ep.BaseUrl, Model = model ?? "" });
        }

        ModelBox.ItemsSource = choices;
        // 默认端点若是本机网关（未启动会直接拒连），优先选已配置的第一个云端端点
        ModelBox.SelectedIndex =
            AppSettings.LlmBaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase)
            && choices.Count > 1 ? 1 : 0;
        ModelBox.SelectionChanged += (_, _) =>
        {
            if (ModelBox.SelectedItem is ModelChoice choice)
                ModelNameBox.Text = InferModel(choice.BaseUrl, choice.Model);
        };
        if (ModelBox.SelectedItem is ModelChoice selected)
            ModelNameBox.Text = InferModel(selected.BaseUrl, selected.Model);
    }

    private static string InferModel(string baseUrl, string configured)
    {
        if (configured.Length > 0) return configured;
        var b = baseUrl.ToLowerInvariant();
        if (b.Contains("deepseek")) return "deepseek-chat";
        if (b.Contains("bigmodel")) return "glm-4.5";
        if (b.Contains("siliconflow")) return "Qwen/Qwen2.5-72B-Instruct";
        return "";
    }

    // ==================== 这份文档属于 ====================

    /// <summary>默认跟随教学工作台：年级 / 学科 / 章节都先按当前进度填好，老师可再手改。</summary>
    private void InitTags()
    {
        var ctx = CoursewareTags.FromContext();
        _tagFilling = true;
        try
        {
            if (ctx.Grade.Length > 0) GradeBox.Text = ctx.Grade;
            SelectSubject(ctx.Subject);
            CoursewareActions.FillChapters(ChapterBox, GradeBox.Text.Trim(), ComboText(SubjectBox), ctx.ChapterId);
        }
        finally { _tagFilling = false; }
        UpdateTagHint();
    }

    private void SelectSubject(string subject)
    {
        if (subject.Length == 0) return;
        foreach (var item in SubjectBox.Items)
        {
            if (item is ComboBoxItem { Content: string text } && text == subject)
            {
                SubjectBox.SelectedItem = item;
                return;
            }
        }
    }

    /// <summary>从备课包打开时：带入课题与这一课的年级 / 学科 / 章节。</summary>
    private void ApplyPackContext()
    {
        if (_pack is null) return;
        _tagFilling = true;
        try
        {
            TopicBox.Text = _pack.Title;
            if (_pack.Grade.Length > 0) GradeBox.Text = _pack.Grade;
            SelectSubject(_pack.Subject);
            if (_pack.ChapterId.Length > 0)
                CoursewareActions.FillChapters(ChapterBox, GradeBox.Text.Trim(), ComboText(SubjectBox),
                    _pack.ChapterId);
        }
        finally { _tagFilling = false; }
        if (_pack.HasPlan) _linkedPlan = _pack;
        UpdateTagHint();
        StatusText.Text = $"已带入备课包「{_pack.Title}」；生成的{_kindLabel}会自动挂到这一课。";
    }

    // ==================== 同课教案 ====================

    /// <summary>刷新「同课教案」下拉：列出所有已生成的教案，第一项是自动匹配。</summary>
    private void ReloadPlanPicker()
    {
        if (PlanPickerBox is null) return;
        var plans = LessonPack.ListAll().Where(p => p.HasPlan).ToList();
        var items = new List<PlanChoice> { new() { Label = "（不指定，按课题自动匹配）", Pack = null } };
        foreach (var p in plans)
        {
            var date = p.PlanAt == DateTime.MinValue ? "" : " · " + p.PlanAt.ToString("MM-dd HH:mm");
            items.Add(new PlanChoice { Label = p.Title + date, Pack = p });
        }
        var selectedId = _linkedPlan?.Id;
        _planPicking = true;
        try
        {
            PlanPickerBox.ItemsSource = items;
            PlanPickerBox.SelectedItem = items.FirstOrDefault(i => i.Pack?.Id == selectedId) ?? items[0];
        }
        finally { _planPicking = false; }
        if (_linkedPlan is null)
            PlanHint.Text = plans.Count == 0
                ? "还没有教案。先切到「教案设计」生成一份，练习题就能和它的例题、挑战题对齐。"
                : "没有选中教案时，会按「年级 + 学科 + 章节 + 课题」自动匹配同课教案。";
        else
            UpdatePlanHint();
    }

    private void PlanPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_planPicking) return;
        if (PlanPickerBox.SelectedItem is not PlanChoice choice) return;
        _linkedPlan = choice.Pack;
        if (choice.Pack is null)
        {
            UpdatePlanHint();
            return;
        }
        _tagFilling = true;
        try
        {
            if (choice.Pack.Title.Length > 0) TopicBox.Text = choice.Pack.Title;
            if (choice.Pack.Grade.Length > 0) GradeBox.Text = choice.Pack.Grade;
            SelectSubject(choice.Pack.Subject);
            if (choice.Pack.ChapterId.Length > 0)
                CoursewareActions.FillChapters(ChapterBox, GradeBox.Text.Trim(), ComboText(SubjectBox),
                    choice.Pack.ChapterId);
        }
        finally { _tagFilling = false; }
        UpdateTagHint();
        UpdatePlanHint();
    }

    private void UpdatePlanHint()
    {
        if (PlanHint is null) return;
        PlanHint.Text = _linkedPlan is { HasPlan: true } p
            ? $"将按教案《{p.Title}》出题：基础题覆盖知识点，提高题对应例题方法，拓展题对齐课堂挑战。"
            : "没有指定教案：生成时会按「年级 + 学科 + 章节 + 课题」自动匹配同课教案。";
    }

    /// <summary>打开「备课包」：从任一生成窗口都能看到同一课的另外两份资料。</summary>
    private void PackButton_Click(object sender, RoutedEventArgs e)
    {
        var pack = _linkedPlan ?? _pack;
        if (pack is null)
        {
            var topic = TopicBox.Text.Trim();
            if (topic.Length == 0)
            {
                StatusText.Text = "先填写课题，才能把它放进备课包。";
                TopicBox.Focus();
                return;
            }
            pack = LessonPack.FromContext(topic, CurrentTags());
        }
        new LessonPackWindow(this, pack).Show();
    }

    private void FollowContext_Click(object sender, RoutedEventArgs e)
    {
        InitTags();
        StatusText.Text = "已按工作台的教学进度重新填好";
    }

    private void SubjectBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => RebuildChapters("");

    private void GradeBox_LostFocus(object sender, RoutedEventArgs e) => RebuildChapters("");

    private void ChapterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_tagFilling || TagHint is null) return;
        UpdateTagHint();
    }

    private void RebuildChapters(string keepId)
    {
        // XAML 加载时学科下拉的 IsSelected 会先触发一次 SelectionChanged，此时后面的控件还没建好
        if (_tagFilling || ChapterBox is null || GradeBox is null || SubjectBox is null) return;
        _tagFilling = true;
        try
        {
            CoursewareActions.FillChapters(ChapterBox, GradeBox.Text.Trim(), ComboText(SubjectBox), keepId);
        }
        finally { _tagFilling = false; }
        UpdateTagHint();
    }

    private CoursewareTags CurrentTags()
        => CoursewareActions.Tags(GradeBox.Text.Trim(), ComboText(SubjectBox), ChapterBox);

    private void UpdateTagHint()
    {
        var tags = CurrentTags();
        TagHint.Text = tags.IsEmpty
            ? "没选也行，生成后能在课件库里补"
            : "生成后写入文档：" + tags.Summary;
    }

    // ==================== 生成过程提示 ====================

    /// <summary>开始一轮生成：清空步骤日志、启动计时与每秒刷新。</summary>
    private void BeginSteps()
    {
        _stepLines.Clear();
        StepLog.Text = "";
        StepLog.Visibility = Visibility.Collapsed;
        _lastMark = TimeSpan.Zero;
        _stepWatch.Restart();
        _stepTicker.Start();
    }

    /// <summary>记一条步骤（带本步耗时），同时把它作为当前状态显示。</summary>
    private void Step(string text)
    {
        var now = _stepWatch.Elapsed;
        var delta = now - _lastMark;
        _lastMark = now;
        _stepLines.Add("· " + text + (delta.TotalSeconds >= 0.2 ? $"　{delta.TotalSeconds:0.0} 秒" : ""));
        StepLog.Text = string.Join("\n", _stepLines);
        StepLog.Visibility = Visibility.Visible;
        SetStatus(text);
    }

    /// <summary>只改当前状态（不新增步骤行），用于「正在…」这类进行中的提示。</summary>
    private void SetStatus(string text)
    {
        _statusBase = text;
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        if (!_stepWatch.IsRunning) return;
        StatusText.Text = $"{_statusBase}（已用 {_stepWatch.Elapsed.TotalSeconds:0} 秒）";
    }

    /// <summary>结束：停表，在日志末尾补总用时，状态栏显示最终结果。</summary>
    private void EndSteps(string finalStatus)
    {
        _stepWatch.Stop();
        _stepTicker.Stop();
        if (_stepLines.Count > 0)
        {
            StepLog.Text = string.Join("\n", _stepLines) +
                           $"\n总用时 {_stepWatch.Elapsed.TotalSeconds:0.0} 秒";
            StepLog.Visibility = Visibility.Visible;
        }
        StatusText.Text = finalStatus;
    }

    // ==================== 生成 ====================

    private async void GenerateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (ModelBox.SelectedItem is not ModelChoice choice)
        {
            StatusText.Text = "没有可用模型：请先在 Nova 设置里添加模型端点。";
            return;
        }

        var topic = TopicBox.Text.Trim();
        if (topic.Length == 0)
        {
            StatusText.Text = "先填写课题，例如“一元一次方程的移项”。";
            TopicBox.Focus();
            return;
        }

        var grade = GradeBox.Text.Trim();
        var subject = ComboText(SubjectBox);
        var duration = int.TryParse(DurationBox.Text.Trim(), out var d) && d >= 20 && d <= 120 ? d : 45;
        var requirements = RequirementBox.Text.Trim();
        var model = ModelNameBox.Text.Trim();
        if (model.Length == 0) model = InferModel(choice.BaseUrl, choice.Model);
        if (model.Length == 0)
        {
            StatusText.Text = "请填写模型名（例如 deepseek-chat、glm-4.5）。";
            ModelNameBox.Focus();
            return;
        }

        var lessonType = ComboText(LessonTypeBox);
        var basic = ParseCount(BasicCountBox.Text, 4);
        var improve = ParseCount(ImproveCountBox.Text, 3);
        var challenge = ParseCount(ChallengeCountBox.Text, 2);
        var withAnswers = AnswersCheck.IsChecked == true;
        var withAnalysis = AnalysisCheck.IsChecked == true;

        _busy = true;
        GenerateButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        ResultPanel.Visibility = Visibility.Collapsed;
        StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x93, 0xA1, 0xB8));
        BeginSteps();
        Step($"准备提示词：{grade}{subject} · {lessonType} · {duration} 分钟");

        _cts?.Cancel();
        _cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            var tags = CurrentTags();
            var difficulty = ComboText(DifficultyBox);
            var methodSpec = ComboText(LessonTypeBox) == "新授课" ? CurrentMethodSpec() : null;
            var prompt = _kind == TeachingDocKind.LessonPlan
                ? BuildPlanPrompt(grade, subject, lessonType, duration, topic, requirements,
                    ProgressivePlanCheck.IsChecked == true, difficulty, methodSpec)
                : BuildSheetPrompt(grade, subject, topic, requirements, basic, improve, challenge, withAnalysis);
            if (_kind == TeachingDocKind.Worksheet)
            {
                // 练习单对齐同一课的教案与整课课件：基础→知识点，提高→例题，拓展→课堂挑战/作业
                if (_linkedPlan is null)
                {
                    _linkedPlan = _pack ?? LessonPack.FindPlan(grade, subject, topic, tags.ChapterId);
                    if (_linkedPlan is not null)
                    {
                        UpdatePlanHint();
                        ReloadPlanPicker();
                    }
                }
                var packId = _linkedPlan?.Id ?? _pack?.Id ?? LessonPack.MakeId(grade, subject, tags.ChapterId, topic);
                var planBrief = LessonPack.PlanBrief(packId);
                var wholeBrief = LessonPack.WholeBrief(packId);
                if (planBrief.Length + wholeBrief.Length > 0)
                {
                    prompt += "\n\n【本课已有的教案与整堂课件，出题必须对齐】\n" +
                              (planBrief.Length > 0 ? "教案：\n" + planBrief + "\n" : "") +
                              (wholeBrief.Length > 0 ? "整堂课件：\n" + wholeBrief + "\n" : "") +
                              "\n要求：基础题覆盖教案的知识点；提高题对应课件例题的方法但不照抄；" +
                              "拓展题对应课堂挑战或作业的难度；不要出现教案和课件都没讲过的知识点。";
                    Step("已带入本课教案与整堂课件的要点");
                }
                else
                {
                    Step("没有找到同课教案/整课，按课题独立出题");
                }
            }
            var researchNote = "";
            List<WebResearch.ResearchSource> researchSources = [];
            if (_kind == TeachingDocKind.LessonPlan && WebResearchCheck.IsChecked == true)
            {
                SetStatus($"正在联网检索「{topic}」的教学设计参考…");
                var research = await WebResearch.SearchLessonAsync(
                    grade, subject, topic, _cts.Token);
                if (research.Brief.Length > 0)
                {
                    prompt += "\n\n【网络参考资料（只借鉴教学结构、题型与易错点，不要照抄；" +
                              "与教材、课标或老师要求冲突时，以教材和老师要求为准）】\n" + research.Brief;
                    researchSources = research.Sources;
                    researchNote = $"，参考了 {research.Used} 条网络资料";
                    Step($"联网检索：找到 {research.Found} 份，已参考 {research.Used} 份");
                }
                else
                {
                    var reason = research.Error.Length > 60 ? research.Error[..60] + "…" : research.Error;
                    researchNote = research.Error.Contains("未配置")
                        ? "（未配置 DeepSeek 搜索，已跳过联网参考）"
                        : $"（联网参考未成功：{reason}，已按教材生成）";
                    Step("联网参考未成功，按教材生成：" + reason);
                }
            }
            var endpoint = new LlmEndpoint { Name = choice.Label, BaseUrl = choice.BaseUrl, Model = model };

            SetStatus($"正在用「{model}」生成{_kindLabel}…（通常需要 20–60 秒）");
            var (text, error) = await LlmClient.ChatAsync(prompt, model, _cts.Token, endpoint,
                "你是严谨的中学备课助手，只输出合法 JSON，不输出 Markdown 或解释。");
            Step($"模型已返回（{text?.Length ?? 0} 字）");

            object? doc = Parse(text);
            if (doc is null)
            {
                SetStatus("第一次输出无法解析，正在重试…");
                Step("首次输出无法解析：" + _parseReason + "，正在重试");
                // 第二次要求：明确告知上次的问题，并大幅精简，避免再次写到一半被截断
                (text, error) = await LlmClient.ChatAsync(
                    prompt + "\n\n上次输出无法解析：" + _parseReason +
                    "。请重新输出完整 JSON：字符串里的反斜杠要写两个（例如 \\(x^{2}\\)）；" +
                    "这次压到 4500–5500 字：教师活动每个环节 3 个编号分点、每点 1 句（40 字以内），" +
                    "例题只写题干 + 关键 2–3 步 + 答案，变式每题 1 行；环节、例题、作业一项都不能少，" +
                    "确保结尾完整，不要加 Markdown。",
                    model, _cts.Token, endpoint,
                    "你是严谨的中学备课助手，只输出合法 JSON，不输出 Markdown 或解释。");
                doc = Parse(text);
                Step($"重试已返回（{text?.Length ?? 0} 字）");
            }

            if (doc is null)
            {
                if (text is { Length: > 0 }) SaveRawDebug(text, _kind == TeachingDocKind.LessonPlan ? "教案" : "练习单");
                EndSteps("生成失败：" + (_parseReason.Length > 0 ? _parseReason
                    : error.Length > 0 ? error : "模型没有返回可解析的 JSON。"));
                if (text is { Length: > 0 })
                {
                    ResultPanel.Visibility = Visibility.Visible;
                    ResultTitle.Text = "模型返回内容无法解析";
                    ResultMeta.Text = "可点“生成”重试，或换一个文本模型（原文已存到 data\\logs）";
                    ResultSummary.Text = text.Length > 400 ? text[..400] : text;
                }
                return;
            }

            // 递进式教案：模型偶尔会退回「导入/新授/练习/小结」四段平铺，
            // 缺挑战提升或环节太少时自动补一轮，避免生成一份“难度持平”的教案。
            if (_kind == TeachingDocKind.LessonPlan && ProgressivePlanCheck.IsChecked == true
                && doc is LessonPlan flat && NeedsProgressiveRetry(flat))
            {
                SetStatus("教案缺少「综合 → 挑战」的递进，正在补一轮…");
                Step("教案递进不足，正在补齐综合应用与挑战提升");
                var drill = IsDrillType(flat.LessonType);
                var repairTail = drill
                    ? "\n\n上次输出结构不完整：请保留已有内容，但必须补齐 4–6 个环节，" +
                      "按「基础回顾 → 典型题精讲 → 同类变式 → 易错纠正 → 当堂检测」组织（按课型取舍），" +
                      "作业至少分必做 / 选做两层。只输出完整 JSON。"
                    : "\n\n上次输出缺少递进：请保留已有内容，但必须补齐 5–7 个环节，" +
                      "新增「综合应用」和「挑战提升」两个环节，" + DifficultyRule(difficulty) +
                      "作业也要有「挑战：…」一项。只输出完整 JSON。";
                var (betterText, _) = await LlmClient.ChatAsync(
                    prompt + repairTail,
                    model, _cts.Token, endpoint,
                    "你是严谨的中学备课助手，只输出合法 JSON，不输出 Markdown 或解释。");
                if (Parse(betterText) is LessonPlan better && !NeedsProgressiveRetry(better))
                {
                    doc = better;
                    text = betterText;
                    Step($"已补齐递进（{better.Process.Count} 个环节）");
                }
                else
                {
                    Step("补齐未成功，保留原稿");
                }
            }

            _lastJson = LlmJson.Extract(text);
            var path = _kind == TeachingDocKind.LessonPlan
                ? SavePlan((LessonPlan)doc, tags, researchSources)
                : SaveSheet((Worksheet)doc, withAnswers, withAnalysis, tags);
            _lastPath = path;
            _lastTags = tags;
            Step("已保存：" + Path.GetFileName(path));

            ShowResult(doc, withAnswers, withAnalysis);
            EndSteps($"已生成并保存：{Path.GetFileName(path)}{researchNote}，可先预览、共享");
            LoadLibrary();
            SelectDoc(path);
            Preview(path);
        }
        catch (OperationCanceledException)
        {
            EndSteps("生成已取消或超时。可以重试，或把要求写得更短一些。");
        }
        catch (Exception ex)
        {
            EndSteps("生成失败：" + ex.GetBaseException().Message);
        }
        finally
        {
            _busy = false;
            _stepTicker.Stop();
            GenerateButton.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    private static int ParseCount(string text, int fallback) =>
        int.TryParse(text.Trim(), out var n) && n >= 1 && n <= 15 ? n : fallback;

    /// <summary>习题 / 复习 / 讲评课：不要求「综合 → 挑战」收口，结构另有一套。</summary>
    internal static bool IsDrillType(string? lessonType)
    {
        var t = lessonType ?? "";
        return t.Contains("习题") || t.Contains("复习") || t.Contains("讲评");
    }

    /// <summary>教案是否缺「综合 → 挑战」的递进：环节不足 5 个、没有挑战提升、作业没有挑战项。
    /// 习题 / 复习 / 讲评按自己的结构查（4 个以上环节 + 分层作业），不硬要挑战环节。</summary>
    private static bool NeedsProgressiveRetry(LessonPlan plan)
    {
        if (IsDrillType(plan.LessonType))
            return plan.Process.Count < 4 || plan.Homework.Count < 2;
        if (plan.Process.Count < 5) return true;
        if (!plan.Process.Any(p => p.Phase.Contains("挑战"))) return true;
        if (!plan.Homework.Any(h => h.Contains("挑战"))) return true;
        return false;
    }

    private void ShowResult(object doc, bool withAnswers, bool withAnalysis)
    {
        ResultPanel.Visibility = Visibility.Visible;
        if (doc is LessonPlan plan)
        {
            _lastPlan = plan;
            ResultTitle.Text = plan.Title;
            ResultMeta.Text = $"{plan.Grade} · {plan.Subject} · {plan.LessonType} · {plan.Duration} 分钟";
            ResultSummary.Text = plan.Objectives.Count > 0
                ? "教学目标：" + string.Join("；", plan.Objectives)
                : "已生成，可在浏览器中打印或存 PDF。";
            return;
        }

        var sheet = (Worksheet)doc;
        _lastPlan = null;
        ResultTitle.Text = sheet.Title;
        ResultMeta.Text = $"{sheet.Grade} · {sheet.Subject} · " +
                          $"基础 {sheet.Basic.Count} / 提高 {sheet.Improve.Count} / 拓展 {sheet.Challenge.Count}" +
                          (withAnswers ? " · 含答案" : " · 不含答案") +
                          (withAnalysis ? " · 含解析" : "");
        ResultSummary.Text = "已生成 A4 打印版，可直接打印或在浏览器里另存 PDF。";
    }

    /// <summary>在上一版 JSON 基础上按老师的新要求整体重写，生成一个新版本文件。</summary>
    private async void ModifyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_lastJson is null)
        {
            StatusText.Text = "先生成一份文档，再按新要求修改。";
            return;
        }

        var instruction = ModifyBox.Text.Trim();
        if (instruction.Length == 0)
        {
            StatusText.Text = "写下要怎么改，例如“再简单一点”“压到 8 页”“换一道例题”。";
            ModifyBox.Focus();
            return;
        }

        if (ModelBox.SelectedItem is not ModelChoice choice)
        {
            StatusText.Text = "没有可用模型：请先在 Nova 设置里添加模型端点。";
            return;
        }
        var model = ModelNameBox.Text.Trim();
        if (model.Length == 0) model = InferModel(choice.BaseUrl, choice.Model);
        if (model.Length == 0)
        {
            StatusText.Text = "请填写模型名。";
            return;
        }

        _busy = true;
        GenerateButton.IsEnabled = false;
        ModifyButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x93, 0xA1, 0xB8));
        StatusText.Text = "正在按新要求修改…";

        _cts?.Cancel();
        _cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            var endpoint = new LlmEndpoint { Name = choice.Label, BaseUrl = choice.BaseUrl, Model = model };
            var (text, error) = await LlmClient.ChatAsync(BuildModifyPrompt(instruction), model, _cts.Token,
                endpoint, "你是严谨的中学备课助手，只输出合法 JSON，不输出 Markdown 或解释。");
            var doc = Parse(text);
            if (doc is null)
            {
                StatusText.Text = "修改失败：" + (error.Length > 0 ? error : "模型没有返回可解析的 JSON。");
                return;
            }

            _lastJson = LlmJson.Extract(text);
            var withAnswers = AnswersCheck.IsChecked == true;
            var withAnalysis = AnalysisCheck.IsChecked == true;
            var tags = CurrentTags();
            var path = _kind == TeachingDocKind.LessonPlan
                ? SavePlan((LessonPlan)doc, tags)
                : SaveSheet((Worksheet)doc, withAnswers, withAnalysis, tags);
            _lastPath = path;
            _lastTags = tags;
            ShowResult(doc, withAnswers, withAnalysis);
            ModifyBox.Text = "";
            StatusText.Text = $"已生成新版本：{Path.GetFileName(path)}";
            LoadLibrary();
            SelectDoc(path);
            Preview(path);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "修改已取消或超时。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "修改失败：" + ex.GetBaseException().Message;
        }
        finally
        {
            _busy = false;
            GenerateButton.IsEnabled = true;
            ModifyButton.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    private string BuildModifyPrompt(string instruction) => $$"""
        你是初中老师的备课助手。下面是上一版 JSON：
        {{_lastJson}}

        老师的新要求：{{instruction}}

        请在上一版基础上修改，输出完整的新 JSON：
        - 结构、字段名与上一版保持一致；
        - 不要 Markdown、不要解释；
        - 数学式子写成 x^2、(x+1)/2，不要用 LaTeX；
        - 只输出 JSON，确保结尾完整。
        """;

    /// <summary>挑战题难度档位（教案 / 练习单 / 课件共用同一套说法）。</summary>
    internal const string DifficultyMiddle = "中考中档";
    internal const string DifficultyFinal = "中考压轴";
    internal const string DifficultyContest = "竞赛初赛（可超纲）";

    internal static string DifficultyRule(string difficulty) => difficulty switch
    {
        DifficultyContest =>
            "「挑战提升」要达到初中竞赛初赛水平（希望杯、华杯、全国初中数学联赛初赛这一档）：" +
            "至少 1 道需要构造、分类讨论或逆向思考的题，可以从本课知识出发延伸到竞赛常见模型；" +
            "允许适度超出教材范围，但不要引入本课完全没有铺垫的知识。",
        DifficultyMiddle =>
            "「挑战提升」达到本地区中考中档题水平，不能超纲。",
        _ =>
            "「挑战提升」达到本地区中考压轴题水平（通常是最后两道解答题的难度）：" +
            "综合两个以上知识点、需要两步以上转化，可以出现动点、分类讨论、多解等压轴常见情境，" +
            "但只用本课与已学知识，不超纲。",
    };

    /// <summary>课型设计规范：新授课给出动作顺序与硬性要求；习题 / 复习 / 讲评给出各自的结构。</summary>
    internal static string MethodRule(LessonTypeSpec? spec, string lessonType)
    {
        if (lessonType == "习题课")
            return "- 本课是习题课：不要重讲概念。按「典型题精讲 → 同类变式 → 易错纠正 → 当堂检测」组织；" +
                   "题目分层（基础巩固 / 方法提炼 / 综合迁移），每道题都写清解题策略与易错点，最后归纳方法。";
        if (lessonType == "复习课")
            return "- 本课是复习课：先用知识框架（表格或结构图）把本单元串起来，再按「基础回顾 → 典型综合 → " +
                   "易错辨析 → 当堂检测」组织；综合题要同时用到两个以上知识点。";
        if (lessonType == "试卷讲评")
            return "- 本课是试卷讲评课：先给本次考试的数据与典型错误分布，再按「错因归类 → 典型题重讲 → " +
                   "同类变式 → 订正与补偿练习」组织；不要逐题流水账。" +
                   "没有提供真实试卷与成绩时，不要编造班级平均分 / 人数，改用「常见错误类型」呈现。";
        if (spec is null)
        {
            var names = string.Join("、", LessonTypeCatalog.All.Select(s => s.Name));
            return "- 课型判断：先按课题判断本课最合适的课型（" + names +
                   "），把判断出的真实课型名写进 lessonType（不要照抄示例文字），再按该课型的动作顺序组织教学过程：" +
                   "概念形成课要有归纳共性与反例辨析；法则 / 公式课要先由算例猜规则再验证；" +
                   "定理证明课要把条件与结论分开、证明一步一依据；图形变换课要有动手操作或尺规作图；" +
                   "统计概率课要走「数据 → 图表 → 分析 → 决策」；建模应用课要审设列解验答齐全；" +
                   "章起始课要有知识框架与学习路径。";
        }
        return "- 本课课型：" + spec.Name + "。教学过程按这个动作顺序组织：" +
               string.Join(" → ", spec.Actions) + "。\n" +
               "  课型硬性要求：" + spec.Rule;
    }

    /// <summary>一键流水线用：与窗口共用同一份教案提示词与解析规则。</summary>
    internal static string BuildPlanPromptText(string grade, string subject, string lessonType, int duration,
        string topic, string requirements, bool progressive, string difficulty, LessonTypeSpec? methodSpec)
        => BuildPlanPrompt(grade, subject, lessonType, duration, topic, requirements, progressive,
            difficulty, methodSpec);

    internal static LessonPlan? ParsePlanText(string? text, out string reason)
        => ParseCore(text, TeachingDocKind.LessonPlan, out reason) as LessonPlan;

    internal static bool IsPlanFlat(LessonPlan plan) => NeedsProgressiveRetry(plan);

    private static string BuildPlanPrompt(string grade, string subject, string lessonType, int duration,
        string topic, string requirements, bool progressive, string difficulty, LessonTypeSpec? methodSpec)
    {
        var difficultyRule = DifficultyRule(difficulty);
        var methodRule = MethodRule(methodSpec, lessonType);
        var drill = IsDrillType(lessonType) || IsDrillType(methodSpec?.Name);
        var lessonTypeText = methodSpec?.Name ??
                             (lessonType == "新授课" ? "新授课（先判断具体课型）" : lessonType);
        var lessonTypeJson = methodSpec is not null
            ? methodSpec.Name
            : lessonType == "新授课"
                ? "先判断出的课型名（如「概念形成课」「法则 / 公式课」「定理证明课」）"
                : lessonType;
        var progressiveRule = progressive
            ? drill
                ? "- 本课按「递进式」设计：题目由基础 → 提高 → 综合逐层加深，每道典型题讲完立刻配 1 道同类变式；\n" +
                  "  最后安排当堂检测（讲评课再加补偿练习），不要硬加「挑战提升」环节。\n" +
                  "  最后 1–2 道综合迁移题按这个难度设计：" + difficultyRule + "\n" +
                  "- 例题必须分步板书（每一步写清依据），例题后立刻给 1 道同类变式让学生仿做（边讲边练）；\n" +
                  "  变式题与例题只差一步或一个条件，不要另起炉灶。\n"
                : "- 本课按「递进式」设计：每个知识点先把概念讲透，概念揭示后立刻配 1–2 道针对性练习；\n" +
                  "  所有知识点讲完后安排 1 个综合应用环节；最后安排「挑战提升」，难度逐级抬高。\n" +
                  "  " + difficultyRule + "\n" +
                  "- 例题必须分步板书（每一步写清依据），例题后立刻给 1 道同类变式让学生仿做（边讲边练）；\n" +
                  "  变式题与例题只差一步或一个条件，不要另起炉灶。\n"
            : "- 课时紧张时可只保留 5–6 个环节，但例题与练习仍要由浅入深：\n" +
              "  至少 1 道基础题、1 道提高题、1 道综合题，最后留 1 道比课堂例题稍难的思考题。\n" +
              "  " + difficultyRule + "\n";
        return $$"""
        你是初中{{subject}}老师的备课助手。请写一份老师能直接照着上课、也能直接打印的教案。

        课题：{{topic}}
        年级：{{grade}}
        课型：{{lessonTypeText}}
        课时：{{duration}} 分钟
        老师要求：
        {{(requirements.Length > 0 ? requirements : "按新课标常规课堂组织：情境导入 → 探究新知 → 例题精讲 → 分层练习 → 综合应用 → 挑战提升 → 小结作业；难点拆开讲，例题给分步。")}}

        请输出一个 JSON 对象（不要 Markdown、不要解释），结构如下：
        {
          "title": "教案标题",
          "grade": "{{grade}}",
          "subject": "{{subject}}",
          "lessonType": "{{lessonTypeJson}}",
          "duration": {{duration}},
          "analysis": "教材与学情分析，100–200 字；写清学生已有基础、本课新在哪里、最容易卡在哪里",
          "knowledge": [
            "知识点名称：一句话定义 / 判定条件 / 关键步骤（含易错点）",
            "方程的解：使方程左右两边相等的未知数的值叫做方程的解；解方程就是求方程解的过程"
          ],
          "objectives": ["教学目标1", "教学目标2", "教学目标3"],
          "keyPoints": ["教学重点"],
          "difficulties": ["教学难点"],
          "materials": ["教学准备"],
          "process": [
            {"phase":"情境导入","minutes":"5","teacher":"具体问题、追问、预设学生回答","student":"学生要做的具体任务","intent":"这个环节解决什么、暴露什么"},
            {"phase":"概念/方法","minutes":"12","teacher":"...","student":"...","intent":"..."},
            {"phase":"例题精讲","minutes":"15","teacher":"例1、例2 的题面、分步板书、追问与易错纠正","student":"...","intent":"..."},
            {"phase":"变式练习","minutes":"8","teacher":"基础→提高的变式题，巡视记录典型错误","student":"...","intent":"..."},
            {"phase":"综合应用","minutes":"8","teacher":"至少用到两个知识点的综合题","student":"...","intent":"..."},
            {"phase":"挑战提升","minutes":"5","teacher":"按难度档位要求的 1 道挑战题，只给分步提示","student":"...","intent":"..."},
            {"phase":"小结作业","minutes":"4","teacher":"...","student":"...","intent":"..."}
          ],
          "board": "板书设计，用换行表示分行；要能看出知识结构与例题递进",
          "homework": ["必做：基础题", "必做：基础题", "选做：提高题", "挑战：1 道略高于课堂挑战的题"],
          "reflection": "课后反思提示，60 字以内"
        }

        结构要求：
        - 先列全知识点（knowledge）：本课教材里出现的概念、法则、公式、方法、辨析点都要单独列一条，
          像「方程的解」「解方程」这类相邻概念也不能合并或省略；每条写清定义 / 判定条件 / 关键步骤 / 易错点，
          不要用教学目标代替知识点。
        - 教学过程中每条 knowledge 都必须落实：出现明确的定义或要点，并配至少 1 道例题、变式或辨析；
          只有标题没有讲解的知识点视为遗漏。
        - 教学过程 5–7 个环节，minutes 之和等于 {{duration}}（允许 ±2 分钟）。
        - 环节顺序必须由浅入深：{{(drill
              ? "基础回顾 → 典型题精讲 → 同类变式 → 易错纠正 → 当堂检测 / 订正补偿 → 小结作业（不要硬加「挑战提升」环节）"
              : "导入 → 概念/方法 → 例题精讲 → 变式练习 → 综合应用 → 挑战提升 → 小结作业（不能把「挑战提升」放到「例题精讲」前面）")}}；
          也不能所有环节难度持平。
        - 全课至少 2 道例题：例1 为基础（直接套用），例2 为提高或综合（需要转化、两步以上或结合两个知识点）。
        - 变式练习至少 3 道：基础 1–2 道、提高 1 道、综合 1 道；综合题必须同时用到本课至少两个知识点。
        {{(drill
            ? "- 当堂检测至少 2 道（基础 + 提高）；试卷讲评的补偿练习要针对本课列出的主要错因。"
            : "- 「挑战提升」至少 1 道；只给分步提示，不要直接给完整答案。")}}
        - 新授与练习环节各写出 1–2 个学生最可能犯的错误，以及老师怎么追问、怎么纠正。
        {{methodRule}}
        {{progressiveRule}}
        - 每个环节的教师活动都要写具体例题、追问和分步；学生活动写明确任务；intent 写清本环节解决什么问题。
        - 每个环节的教师活动至少 3 个编号分点：具体问题 / 讲解或板演 / 追问 / 预设学生回答；
          例题写完整题干 + 分步板书 + 易错提醒，变式写出题目与答案。
        - 篇幅按内容需要：讲清楚为止，该详细的地方不要省；但必须一次写完、JSON 完整收尾。
          接近输出上限时先压缩措辞（每点 1–2 句），不要压缩题目、环节与知识点。
        - 情境、例题、练习必须写完整题面：已知条件 + 明确的问题（求什么 / 判断什么 / 证明什么）+ 答案或结论；
          只有条件没有问题视为不合格。
        - 所有数学式子必须包在 \( … \) 里（独立成行的用 \[ … \]），
          不允许出现裸露的 LaTeX 命令（如 \frac、x^{2} 直接写在中文里）。
        - 教学目标 2–4 条，可观察、可评价，不要空话。
        - 作业分三层：必做基础、选做提高、挑战 1 道；挑战题不要与课堂上的挑战题重复。
        - 数学式子（数学 / 物理 / 化学）用 LaTeX：行内写 \( … \)，独立成行的式子写 \[ … \]；
          分数 \frac{}{}、根号 \sqrt{}、上下标 x^{2}、a_{1}。JSON 字符串里的反斜杠要写两个，例如 \\(x^{2}\\)。
          语文、英语等按原文书写。
        - 只输出 JSON，确保结尾完整。
        """;
    }

    private static string BuildSheetPrompt(string grade, string subject, string topic, string requirements,
        int basic, int improve, int challenge, bool withAnalysis) => $$"""
        你是初中{{subject}}老师的命题助手。请生成一份分层练习单。

        课题：{{topic}}
        年级：{{grade}}
        题量：基础 {{basic}} 题、提高 {{improve}} 题、拓展 {{challenge}} 题
        老师要求：
        {{(requirements.Length > 0 ? requirements : "基础题模仿例题，提高题需要两步以上，拓展题联系生活情境。")}}

        请输出一个 JSON 对象（不要 Markdown、不要解释），结构如下：
        {
          "title": "练习单标题",
          "grade": "{{grade}}",
          "subject": "{{subject}}",
          "topic": "{{topic}}",
          "instructions": "作答要求，一句话",
          "basic":   [{"q":"题目","answer":"答案","analysis":"解析","tip":"提示"}],
          "improve": [{"q":"题目","answer":"答案","analysis":"解析","tip":"提示"}],
          "challenge":[{"q":"题目","answer":"答案","analysis":"解析","tip":"提示"}]
        }

        要求：
        - basic 恰好 {{basic}} 题、improve 恰好 {{improve}} 题、challenge 恰好 {{challenge}} 题。
        - 不出选择题，以填空、计算、解答为主，便于纸面作答。
        - 基础题紧扣知识点；提高题需要两步以上；拓展题综合或开放。
        - answer 简短明确；{{(withAnalysis ? "analysis 用 1–2 句写关键步骤。" : "analysis 输出空字符串。")}}
        - tip 只给必要的思路提示，可以留空字符串。
        - 数学式子（数学 / 物理 / 化学）用 LaTeX：行内写 \( … \)，独立成行写 \[ … \]；
          JSON 字符串里的反斜杠要写两个，例如 \\(x^{2}\\)。语文、英语等按原文书写。
        - 只输出 JSON，确保结尾完整。
        """;

    private string _parseReason = "";

    private object? Parse(string? text)
    {
        var result = ParseCore(text, _kind, out var reason);
        _parseReason = reason;
        return result;
    }

    /// <summary>解析模型输出（教案 / 练习单共用）；reason 给出失败原因，供一键流水线复用。</summary>
    internal static object? ParseCore(string? text, TeachingDocKind kind, out string reason)
    {
        reason = "";
        var json = LlmJson.Extract(text);
        if (json is null) { reason = "没有找到 JSON 对象"; return null; }
        if (!JsonRepair.IsBalanced(json))
        {
            reason = "输出被截断（JSON 结尾不完整，通常是内容太长写到了输出上限）";
            return null;
        }
        // 模型写公式时常用单个反斜杠（\(、\frac），JSON 会把 \f 当换页符，必须先修补转义
        json = JsonRepair.Repair(json);
        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            if (kind == TeachingDocKind.LessonPlan)
            {
                var plan = JsonSerializer.Deserialize<LessonPlan>(json, options);
                if (plan is null) return null;
                plan.Title = (plan.Title ?? "").Trim();
                plan.Grade = (plan.Grade ?? "").Trim();
                plan.Subject = (plan.Subject ?? "").Trim();
                plan.LessonType = (plan.LessonType ?? "").Trim();
                plan.Analysis = plan.Analysis ?? "";
                plan.Board = plan.Board ?? "";
                plan.Reflection = plan.Reflection ?? "";
                plan.Objectives = Clean(plan.Objectives);
                plan.Knowledge = Clean(plan.Knowledge);
                plan.KeyPoints = Clean(plan.KeyPoints);
                plan.Difficulties = Clean(plan.Difficulties);
                plan.Materials = Clean(plan.Materials);
                plan.Homework = Clean(plan.Homework);
                plan.Process ??= [];
                foreach (var phase in plan.Process)
                {
                    phase.Phase = phase.Phase ?? "";
                    phase.Minutes = phase.Minutes ?? "";
                    phase.Teacher = phase.Teacher ?? "";
                    phase.Student = phase.Student ?? "";
                    phase.Intent = phase.Intent ?? "";
                }
                plan.Process.RemoveAll(p => string.IsNullOrWhiteSpace(p.Phase) && string.IsNullOrWhiteSpace(p.Teacher));
                if (plan.Objectives.Count == 0 && plan.Process.Count == 0)
                {
                    reason = "JSON 里没有教学目标，也没有教学过程";
                    return null;
                }
                return plan;
            }
            else
            {
                var sheet = JsonSerializer.Deserialize<Worksheet>(json, options);
                if (sheet is null) return null;
                sheet.Title = (sheet.Title ?? "").Trim();
                sheet.Grade = (sheet.Grade ?? "").Trim();
                sheet.Subject = (sheet.Subject ?? "").Trim();
                sheet.Topic = (sheet.Topic ?? "").Trim();
                sheet.Instructions = sheet.Instructions ?? "";
                sheet.Basic = CleanQuestions(sheet.Basic);
                sheet.Improve = CleanQuestions(sheet.Improve);
                sheet.Challenge = CleanQuestions(sheet.Challenge);
                if (sheet.Basic.Count + sheet.Improve.Count + sheet.Challenge.Count == 0)
                {
                    reason = "JSON 里没有任何题目";
                    return null;
                }
                return sheet;
            }
        }
        catch (JsonException ex)
        {
            reason = "JSON 语法错误：" + ex.Message;
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>无法解析时把模型原文落盘（data\logs），便于判断是截断还是公式转义写坏。</summary>
    private static void SaveRawDebug(string raw, string step)
    {
        try
        {
            var dir = Path.Combine(App.DataRoot, "logs");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, $"{step}-{DateTime.Now:yyyyMMdd-HHmmss}.txt"),
                raw, new UTF8Encoding(false));
        }
        catch { /* 落盘失败不影响主流程 */ }
    }

    private static List<string> Clean(List<string>? items) =>
        (items ?? []).Select(i => (i ?? "").Trim()).Where(i => i.Length > 0).ToList();

    private static List<WorksheetQuestion> CleanQuestions(List<WorksheetQuestion>? items)
    {
        var list = (items ?? []).Where(q => q is not null).ToList();
        foreach (var q in list)
        {
            q.Q = (q.Q ?? "").Trim();
            q.Answer = (q.Answer ?? "").Trim();
            q.Analysis = (q.Analysis ?? "").Trim();
            q.Tip = (q.Tip ?? "").Trim();
        }
        list.RemoveAll(q => q.Q.Length == 0);
        return list;
    }

    // ==================== 存档 ====================

    private string SavePlan(LessonPlan plan, CoursewareTags tags,
        List<WebResearch.ResearchSource>? sources = null)
    {
        // 课题以老师填的为准：文件名、页头、备课包都用它，模型自己改写的标题不覆盖
        var userTopic = TopicBox.Text.Trim();
        plan.Title = userTopic.Length > 0
            ? userTopic
            : (plan.Title.Trim().Length > 0 ? plan.Title.Trim() : "教案");
        plan.Grade = plan.Grade.Trim().Length > 0 ? plan.Grade.Trim() : GradeBox.Text.Trim();
        plan.Subject = plan.Subject.Trim().Length > 0 ? plan.Subject.Trim() : ComboText(SubjectBox);
        plan.LessonType = plan.LessonType.Trim().Length > 0 ? plan.LessonType.Trim() : ComboText(LessonTypeBox);

        // 同一课题重新生成覆盖同名文件（云端同一条记录，各端名字一致）；被占用时自动加序号
        var path = CoursewareStore.WriteDocFile(_folder, $"教案-{SafeName(plan.Title)}",
            TeachingDocHtml.BuildLessonPlan(plan, sources));

        // 包 id 以老师输入的课题为准（模型可能把标题改写），这样同课的整课 / 练习才能对上
        var packTopic = TopicBox.Text.Trim();
        var pack = _linkedPlan ?? _pack ?? LessonPack.FromContext(packTopic.Length > 0 ? packTopic : plan.Title, tags);
        var sidecar = new
        {
            kind = "lesson-plan",
            pack_id = pack.Id,
            pack_role = "plan",
            pack_title = pack.Title,
            title = plan.Title,
            grade = plan.Grade,
            subject = plan.Subject,
            lessonType = plan.LessonType,
            duration = plan.Duration,
            term = tags.Term,
            textbook = tags.Textbook,
            chapter = tags.ChapterId,
            chapter_name = tags.ChapterName,
            chapter_path = tags.ChapterPath.Split('/', StringSplitOptions.RemoveEmptyEntries),
            createdAt = DateTime.Now.ToString("o"),
            html = Path.GetFileName(path),
            // 结构化原文：同课的整堂课件 / 练习单生成时按它对齐目标、重难点与环节
            plan,
        };
        LessonPack.SaveManifest(pack);
        WriteSidecar(path, sidecar);
        return path;
    }

    private string SaveSheet(Worksheet sheet, bool withAnswers, bool withAnalysis, CoursewareTags tags)
    {
        // 练习单同样以老师填的课题为准
        var userTopic = TopicBox.Text.Trim();
        sheet.Title = userTopic.Length > 0
            ? userTopic
            : (sheet.Title.Trim().Length > 0 ? sheet.Title.Trim() : "练习单");
        sheet.Grade = sheet.Grade.Trim().Length > 0 ? sheet.Grade.Trim() : GradeBox.Text.Trim();
        sheet.Subject = sheet.Subject.Trim().Length > 0 ? sheet.Subject.Trim() : ComboText(SubjectBox);
        sheet.Topic = userTopic.Length > 0
            ? userTopic
            : (sheet.Topic.Trim().Length > 0 ? sheet.Topic.Trim() : TopicBox.Text.Trim());
        sheet.WithAnswers = withAnswers;
        sheet.WithAnalysis = withAnalysis;
        if (!withAnalysis)
            foreach (var q in sheet.Basic.Concat(sheet.Improve).Concat(sheet.Challenge))
                q.Analysis = "";

        // 同一课题重新生成覆盖同名文件（云端同一条记录，各端名字一致）；被占用时自动加序号
        var path = CoursewareStore.WriteDocFile(_folder, $"练习-{SafeName(sheet.Title)}",
            TeachingDocHtml.BuildWorksheet(sheet));

        var packTopic = TopicBox.Text.Trim();
        var pack = _linkedPlan ?? _pack ?? LessonPack.FromContext(packTopic.Length > 0 ? packTopic : sheet.Title, tags);
        var sidecar = new
        {
            kind = "worksheet",
            pack_id = pack.Id,
            pack_role = "sheet",
            pack_title = pack.Title,
            title = sheet.Title,
            grade = sheet.Grade,
            subject = sheet.Subject,
            topic = sheet.Topic,
            basic = sheet.Basic.Count,
            improve = sheet.Improve.Count,
            challenge = sheet.Challenge.Count,
            withAnswers,
            withAnalysis,
            term = tags.Term,
            textbook = tags.Textbook,
            chapter = tags.ChapterId,
            chapter_name = tags.ChapterName,
            chapter_path = tags.ChapterPath.Split('/', StringSplitOptions.RemoveEmptyEntries),
            createdAt = DateTime.Now.ToString("o"),
            html = Path.GetFileName(path),
            // 结构化原文：后续按练习反向查看 / 重出时可复用
            sheet,
        };
        LessonPack.SaveManifest(pack);
        WriteSidecar(path, sidecar);
        return path;
    }

    private static void WriteSidecar(string path, object sidecar)
    {
        // kind 已写在对象里，这里只负责把教学上下文（学期 / 年级 / 章节）补齐
        TeachingContext.WriteSidecar(path, sidecar, "");
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in name.Trim())
            sb.Append(invalid.Contains(c) || c == '\\' || c == '/' ? '_' : c);
        var text = sb.ToString().Trim().TrimEnd('.');
        if (text.Length == 0) text = "文档";
        return text.Length > 32 ? text[..32] : text;
    }

    // ==================== 文档库 ====================

    private string KindKey => _kind == TeachingDocKind.LessonPlan ? "lesson-plan" : "worksheet";

    private async void LoadLibrary()
    {
        if (_libraryLoading) return;
        _libraryLoading = true;
        try
        {
            // 与课件库同一个数据源：文档被拖进自建文件夹后，这里照样能看到
            var kind = KindKey;
            var items = await Task.Run(() => CoursewareStore.Scan()
                .Where(x => x.Kind == kind)
                .ToList());
            items.Sort((a, b) => b.Modified.CompareTo(a.Modified));
            _items = items;
            DocList.ItemsSource = items;
            CountText.Text = $"{items.Count} 份";
        }
        finally { _libraryLoading = false; }
    }

    private void SelectDoc(string path)
    {
        var hit = _items.FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        if (hit is null) return;
        DocList.SelectedItem = hit;
        DocList.ScrollIntoView(hit);
    }

    private List<CoursewareItem> SelectedDocs()
        => DocList.SelectedItems.Cast<CoursewareItem>().ToList();

    private void DocList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DocList.SelectedItem is CoursewareItem item) Preview(item.Path);
    }

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (DocList.SelectedItem is CoursewareItem item) Preview(item.Path);
        else StatusText.Text = "先在左边选一份文档。";
    }

    // ══════════════════ 共享 / 归类 / 管理 ══════════════════

    private void MenuOpen_Click(object sender, RoutedEventArgs e) => OpenButton_Click(sender, e);

    private void MenuShareGroup_Click(object sender, RoutedEventArgs e) => ShareSelected("group");
    private void MenuShareGrade_Click(object sender, RoutedEventArgs e) => ShareSelected("grade");
    private void MenuShareSchool_Click(object sender, RoutedEventArgs e) => ShareSelected("school");

    private void ShareSelected(string scope)
    {
        var targets = SelectedDocs()
            .Select(x => new CoursewareShareTarget(x.Path, x.Title, x.Tags))
            .ToList();
        CoursewareActions.OpenShareMenu(this, DocList, targets, CurrentTags(), m => StatusText.Text = m);
    }

    private void ShareResultButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPath is not { Length: > 0 } path || !File.Exists(path))
        {
            StatusText.Text = "还没有生成好的文档";
            return;
        }
        var tags = _lastTags ?? CurrentTags();
        CoursewareActions.OpenShareMenu(this, ShareResultButton,
            [new CoursewareShareTarget(path, Path.GetFileNameWithoutExtension(path), tags)],
            tags, m => StatusText.Text = m);
    }

    private void MenuSharedLibrary_Click(object sender, RoutedEventArgs e)
        => CoursewareActions.OpenSharedLibrary(this);

    private async void MenuTag_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = await CoursewareActions.ApplyTagsAsync(SelectedDocs(), CurrentTags());
        LoadLibrary();
    }

    private async void MenuRename_Click(object sender, RoutedEventArgs e)
    {
        var (message, path) = await CoursewareActions.RenameAsync(this, SelectedDocs());
        if (message.Length > 0) StatusText.Text = message;
        if (path.Length == 0) return;
        LoadLibrary();
        SelectDoc(path);
    }

    private async void MenuDelete_Click(object sender, RoutedEventArgs e)
    {
        var message = await CoursewareActions.DeleteAsync(this, SelectedDocs());
        if (message.Length == 0) return;
        ResultPanel.Visibility = Visibility.Collapsed;
        _lastPath = null;
        _lastTags = null;
        LoadLibrary();
        StatusText.Text = message;
    }

    private void MenuShowInFolder_Click(object sender, RoutedEventArgs e)
        => CoursewareActions.ShowInFolder(SelectedDocs().FirstOrDefault(), m => StatusText.Text = m);

    private void OpenLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        CoursewareActions.OpenLibrary(this);
        LoadLibrary();
    }

    private void ResultOpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPath is { Length: > 0 } path && File.Exists(path)) Preview(path);
    }

    /// <summary>导出 Word：与在线教案同源，公式转成可读文本，Word / WPS 直接能打开。</summary>
    private void ExportWordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPlan is null)
        {
            StatusText.Text = "先生成一份教案，再导出 Word。";
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Word 文档 (*.docx)|*.docx",
            FileName = (_lastPath is { Length: > 0 } p ? Path.GetFileNameWithoutExtension(p) : _lastPlan.Title) + ".docx",
            InitialDirectory = _lastPath is { Length: > 0 } q ? Path.GetDirectoryName(q) : _folder,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            DocxExport.WriteLessonPlan(dlg.FileName, _lastPlan);
            StatusText.Text = "已导出 Word：" + Path.GetFileName(dlg.FileName);
        }
        catch (Exception ex)
        {
            StatusText.Text = "导出失败：" + ex.GetBaseException().Message;
        }
    }

    private void ResultHomeworkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPath is not { Length: > 0 } path || !File.Exists(path))
        {
            StatusText.Text = "先生成文档，再布置为作业。";
            return;
        }
        new HomeworkWindow(Owner, path, ResultTitle.Text.Trim(), ComboText(SubjectBox)).Show();
    }

    /// <summary>打开已生成的教案 sidecar：填回结构化数据，可直接预览 / 导出 Word / 按新要求改。</summary>
    private void LoadExistingPlan(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                StatusText.Text = "教案文件不存在，可能已被移动或删除。";
                return;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (!doc.RootElement.TryGetProperty("plan", out var planEl) ||
                planEl.ValueKind != JsonValueKind.Object)
            {
                StatusText.Text = "这个文件里没有结构化教案，只能直接打开预览。";
                Preview(path);
                return;
            }
            _lastJson = planEl.GetRawText();
            var plan = ParsePlanText(_lastJson, out var reason);
            if (plan is null)
            {
                StatusText.Text = "教案内容无法解析：" + reason;
                Preview(path);
                return;
            }
            _lastPlan = plan;
            // sidecar 是 .json；预览 / 导出仍用同名的 .html
            var htmlPath = Path.ChangeExtension(path, ".html");
            _lastPath = File.Exists(htmlPath) ? htmlPath : path;
            _tagFilling = true;
            try
            {
                if (plan.Title.Length > 0) TopicBox.Text = plan.Title;
                if (plan.Grade.Length > 0) GradeBox.Text = plan.Grade;
                SelectSubject(plan.Subject);
            }
            finally { _tagFilling = false; }
            ShowResult(plan, true, true);
            if (File.Exists(htmlPath)) Preview(htmlPath);
            StatusText.Text = "已打开这份教案：下面写修改要求，点「按新要求修改」会生成新版本，仍挂在这一课。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "打开教案失败：" + ex.GetBaseException().Message;
        }
    }

    private void Preview(string path)
    {
        try
        {
            if (Owner is MainWindow main)
            {
                main.OpenUrlInNewTab(new Uri(path).AbsoluteUri);
                return;
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "打开失败：" + ex.Message;
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
        => CoursewareActions.ShowInFolder(SelectedDocs().FirstOrDefault(), m => StatusText.Text = m);

    private static string ComboText(ComboBox box) =>
        box.SelectedItem is ComboBoxItem item ? item.Content?.ToString() ?? "" : "";

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
