using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Nova.Browser.Agent;
using Nova.Browser.Agent.Render;

namespace Nova.Browser;

/// <summary>
/// 整课课件工作台：老师写课题与要求，文本模型产出整堂课结构，本地编译成单文件 HTML。
/// 答案与 AI 讲解默认隐藏，课堂上由老师按键显示；老师要求“不出答案”时直接不生成。
/// </summary>
public partial class WholeLessonWindow : Window, IAgentHost, IAgentLiveHost
{
    private sealed class ModelChoice
    {
        public string Label { get; init; } = "";
        public string BaseUrl { get; init; } = "";
        public string Model { get; init; } = "";
        public override string ToString() => Label;
    }

    private LessonPlayerWindow? _player;
    private CoursewareEditorWindow? _editor;
    private readonly LessonPack? _pack;
    private string? _lastPath;
    private CoursewareTags? _lastTags;
    /// <summary>从课件库右键「重新生成本课件」进来：记住原文件，生成后覆盖它。</summary>
    private CoursewareItem? _regenItem;
    private string _replacePath = "";
    private List<CoursewareItem> _items = [];
    private bool _busy;
    /// <summary>批量导入的同名取舍：0=还没问，1=覆盖，2=另存副本，3=跳过。第一次冲突问一次，其余沿用。</summary>
    private int _batchSameName;
    private bool _libraryLoading;
    private bool _stateRestored;
    private bool _restoringState;
    private bool _tagFilling;
    private CancellationTokenSource? _cts;

    // 生成环境记录：谁生的、多久、调了几次、花了多少 token —— 存进 sidecar，下次能复盘
    private readonly Stopwatch _genWatch = new();
    private DateTime _genStartedAt;
    private string _genModel = "";
    private string _genEndpoint = "";
    private int _genCalls;
    private int _genPromptTokens;
    private int _genCompletionTokens;
    private bool _genUsageReported;
    /// <summary>这次保存是不是直接复用了库里已有的同内容课件（没有新建副本）。</summary>
    private bool _lastSavedReused;
    /// <summary>预计要调几次模型（提纲 1 次 + 每环节 1 次 + 自检 1 次），用来估“还要多久”。</summary>
    private int _genExpectedCalls;
    private readonly DispatcherTimer _genTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    // 生成步骤日志：老师能看到「现在做到哪一步、这一步花了多久」
    private readonly List<string> _stepLines = [];
    private TimeSpan _lastStepMark;

    /// <summary>从 Word / PPT 导入的原稿素材（只取文字层，作为生成依据；为空表示没导入）。</summary>
    private string _sourceDocPath = "";
    private string _planDocPath = "";   // 导入的页级规划（可选）：生成时跳过页面动作规划
    private string _planAssetDir = "";  // 规格所在目录（资源基准）：修订接受后会清 _planDocPath，但图片 / 包间仍要按它找
    private string _planDocText = "";   // 从剪贴板导入的规划原文（优先于文件）
    /// <summary>这次装配实际读入的 lesson.yaml（路径 + 正文）：存进 sidecar，播放时据此发现外部升级。</summary>
    private string _planDocUsedPath = "";
    private string _planDocUsedText = "";
    private string _sourceDocTitle = "";
    private string _sourceDocText = "";
    /// <summary>课题框当前值的来源：""=空 / doc=导入教案自动填 / plan=规格 meta 覆盖 / manual=老师手写。
    /// 换一份教案 / 规格时据此决定能不能改写课题——否则会沿用上一节课的课题名，
    /// 生成时按同名保存，把原来的课件覆盖掉（封面与内容不符）。</summary>
    private string _topicSource = "";
    /// <summary>程序在改课题框（不是老师输入）：TextChanged 里据此跳过「老师手写」判定。</summary>
    private bool _topicSetting;
    /// <summary>这份导入是教案（Word / PDF）而不是课件原稿（PPT / 希沃）：课件要照它写。</summary>
    private bool _sourceDocIsPlan;
    /// <summary>希沃原稿里的截图（几何课件题目全在图里）：生成前用视觉模型逐页读成文字。</summary>
    private List<LessonSourceDoc.SourcePicture> _sourcePictures = [];
    /// <summary>截图识别结果缓存：同一个文件重复生成时不再重复识图。</summary>
    private static readonly Dictionary<string, string> ScreenOcrCache = [];
    /// <summary>本地教材索引取出的本章原文（例题 / 习题 / 图号），为空表示没用上。</summary>
    private string _textbookBrief = "";

    /// <summary>老师手工选定的同课教案；为空时按课题自动匹配。</summary>
    private LessonPack? _linkedPlan;
    /// <summary>程序设置下拉选中项时，屏蔽 SelectionChanged 回填课题（避免改掉老师刚打的课题）。</summary>
    private bool _planPicking;

    private sealed class PlanChoice
    {
        public string Label { get; init; } = "";
        public LessonPack? Pack { get; init; }
    }

    public WholeLessonWindow(Window owner, LessonPack? pack = null, bool skipRestoreUi = false)
    {
        InitializeComponent();
        AgentPanel.WidthRequested += AgentWidth_Requested;
        Owner = owner;
        _pack = pack;
        if (skipRestoreUi) _stateRestored = true;
        _genTimer.Tick += (_, _) => UpdateElapsed();
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) =>
        {
            BuildModelChoices();
            InitTags();
            ApplyPackContext();
            ApplyRegenSeed();
            ReloadPlanPicker();
            if (_pack is not null || _regenItem is not null || _revSeedPath.Length > 0) _stateRestored = true;
            LoadLibrary();
            SyncRevModelBoxes();
            ModelBox.SelectionChanged += ModelBox_Changed;
            ModelNameBox.TextChanged += ModelNameBox_Changed;
            if (_revSeedPath.Length > 0)
            {
                LoadForRevision(_revSeedPath);
                RevToggle.IsChecked = true;
                RevPanel.Visibility = Visibility.Visible;
            }
            // 右侧课件助手：恢复上次分栏宽度 / 折叠状态，并绑定宿主上下文
            RestoreAgentLayout();
            AgentPanel.Attach(this);
        };
        Closed += (_, _) =>
        {
            SaveLessonUiState();
            try { _cts?.Cancel(); } catch { /* 已释放 */ }
            try { _player?.Close(); } catch { /* 已关闭 */ }
        };
    }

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
            choices.Add(new ModelChoice
            {
                Label = ep.Display,
                BaseUrl = ep.BaseUrl,
                Model = model ?? "",
            });
        }

        ModelBox.ItemsSource = choices;
        ModelBox.SelectedIndex =
            AppSettings.LlmBaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase)
            && choices.Count > 1 ? 1 : 0;
        ModelBox.SelectionChanged += (_, _) =>
        {
            if (ModelBox.SelectedItem is ModelChoice choice)
                ModelNameBox.Text = InferModel(choice.BaseUrl, choice.Model);
            UpdateSettingsSummary();
        };
        ModelNameBox.TextChanged += (_, _) => UpdateSettingsSummary();
        if (ModelBox.SelectedItem is ModelChoice selected)
            ModelNameBox.Text = InferModel(selected.BaseUrl, selected.Model);
        UpdateSettingsSummary();
    }

    private void UpdateSettingsSummary()
    {
        if (SettingsSummary is null) return;
        var name = ModelNameBox.Text.Trim();
        var endpoint = (ModelBox.SelectedItem as ModelChoice)?.Label ?? "";
        SettingsSummary.Text = name.Length > 0
            ? (endpoint.Length > 0 ? endpoint + " · " + name : name)
            : endpoint;
    }

    private void SettingsToggle_Click(object sender, RoutedEventArgs e)
        => SettingsPanel.Visibility = SettingsPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;

    private static string InferModel(string baseUrl, string configured)
    {
        if (configured.Length > 0) return configured;
        var b = baseUrl.ToLowerInvariant();
        if (b.Contains("deepseek")) return "deepseek-chat";
        if (b.Contains("bigmodel")) return "glm-4.5";
        if (b.Contains("siliconflow")) return "Qwen/Qwen2.5-72B-Instruct";
        return "";
    }

    // ==================== 这份课件属于 ====================

    /// <summary>默认跟随教学工作台：年级 / 学科 / 章节都先按当前进度填好，老师可再手改。</summary>
    private void InitTags()
    {
        var ctx = CoursewareTags.FromContext();
        _tagFilling = true;
        try
        {
            // 年级与学科都走教材树：和讲题课件同一份选项，避免各写一套
            var grades = TeachingCurriculum.Grades.ToList();
            GradeBox.ItemsSource = grades;
            GradeBox.SelectedItem = grades.Contains(ctx.Grade) ? ctx.Grade
                : grades.Contains("八年级") ? "八年级" : grades.FirstOrDefault();

            var subjects = TeachingCurriculum.Subjects.ToList();
            SubjectBox.ItemsSource = subjects;
            SubjectBox.SelectedItem = subjects.Contains(ctx.Subject) ? ctx.Subject
                : subjects.Contains("数学") ? "数学" : subjects.FirstOrDefault();

            CoursewareActions.FillChapters(ChapterBox, ComboText(GradeBox), ComboText(SubjectBox), ctx.ChapterId);
        }
        finally { _tagFilling = false; }
        UpdateTagHint();
    }

    private void FollowContext_Click(object sender, RoutedEventArgs e)
    {
        InitTags();
        StatusText.Text = "已按工作台的教学进度重新填好";
    }

    /// <summary>从备课包打开时：带入课题与这一课的年级 / 学科 / 章节。</summary>
    private void ApplyPackContext()
    {
        if (_pack is null) return;
        _tagFilling = true;
        try
        {
            SetTopic(_pack.Title, "doc");
            if (_pack.Grade.Length > 0 && GradeBox.Items.Contains(_pack.Grade))
                GradeBox.SelectedItem = _pack.Grade;
            if (_pack.Subject.Length > 0 && SubjectBox.Items.Contains(_pack.Subject))
                SubjectBox.SelectedItem = _pack.Subject;
            if (_pack.ChapterId.Length > 0)
                CoursewareActions.FillChapters(ChapterBox, ComboText(GradeBox), ComboText(SubjectBox), _pack.ChapterId);
        }
        finally { _tagFilling = false; }
        if (_pack.HasPlan) _linkedPlan = _pack;
        UpdateTagHint();
        StatusText.Text = $"已带入备课包「{_pack.Title}」；会按教案的目标、重难点与环节来写课件。";
    }

    // ==================== 重新生成本课件 ====================

    /// <summary>课件库右键「重新生成本课件」：记下原文件，生成后覆盖它（不新增副本）。</summary>
    public void SeedRegenerate(CoursewareItem item)
    {
        _regenItem = item;
        _replacePath = item.Path;
    }

    /// <summary>课件库右键「模型修订…」：以原课件为 grounding，接受后覆盖原文件（接受按钮即确认）。</summary>
    public void SeedRevision(CoursewareItem item)
    {
        _regenItem = item;
        _replacePath = item.Path;
        _revSeedPath = item.Path;
    }

    /// <summary>已有课件 → 修订 grounding：sidecar 优先、否则嵌入 HTML 还原，再转回 yaml。</summary>
    internal static string? RevisionYamlFromHtml(string htmlPath)
    {
        var lesson = CoursewareLibraryWindow.LoadLesson(htmlPath);
        return lesson is null ? null : DeckYaml.Write(lesson);
    }

    private bool LoadForRevision(string htmlPath)
    {
        // 直接留一份带资源正文的 lesson（包间 HTML / 插图 data URI）：修订接受后重建时按页接回来
        var full = CoursewareLibraryWindow.LoadLesson(htmlPath);
        var yaml = full is null ? null : DeckYaml.Write(full);
        if (yaml is null)
        {
            RevDiffText.Text = "读不出这份课件（sidecar 与嵌入 HTML 都失败）。";
            return false;
        }
        _planDocPath = "";
        _planDocText = yaml;
        // 修订接受后覆盖原课件（同时三方合并保留老师编辑；不另存副本）
        _replacePath = htmlPath;
        _lastLesson = full ?? DeckPlan.BuildLessonFromYaml(yaml, "载入修订");
        AssembleCheck.IsChecked = true;
        if (_lastLesson is not null) SetTopic(_lastLesson.Title, "doc");
        PlanDocHint.Text = "已载入已有课件：" + Path.GetFileName(htmlPath) + "（修订 grounding）";
        PlanDocClear.Visibility = Visibility.Visible;
        RevDiffText.Text = "已载入「" + Path.GetFileNameWithoutExtension(htmlPath) + "」，提意见即可修订；接受后覆盖原文件。";
        return true;
    }

    /// <summary>把原课件的生成记录回填到界面：课题、要求、时长、开关、模型、归属。</summary>
    private void ApplyRegenSeed()
    {
        if (_regenItem is null) return;
        JsonObject? root = null, gen = null;
        try
        {
            var sidecar = Path.ChangeExtension(_regenItem.Path, ".json");
            if (File.Exists(sidecar) && JsonNode.Parse(File.ReadAllText(sidecar)) is JsonObject obj)
            {
                root = obj;
                gen = obj["gen"] as JsonObject;
            }
        }
        catch { /* sidecar 坏了就只带课题与归属 */ }

        static string Str(JsonObject? o, string key)
            => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        static bool Flag(JsonObject? o, string key, bool fallback)
            => o?[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

        var topic = Str(gen, "topic");
        if (topic.Length == 0) topic = Str(root, "title");
        if (topic.Length == 0) topic = _regenItem.Title;
        SetTopic(topic, "doc");
        RequirementBox.Text = Str(gen, "requirements");
        DurationBox.Text = (int.TryParse(root?["duration"]?.ToString(), out var d) && d is >= 20 and <= 120
            ? d : 45).ToString();
        // 默认全关（只保留「按规格装配」）：这些开关只在模型生成路线用得上
        ChecksCheck.IsChecked = Flag(gen, "withChecks", false);
        ProgressiveCheck.IsChecked = Flag(gen, "progressive", false);
        ReviewCheck.IsChecked = Flag(gen, "selfCheck", false);

        // 归属沿用这份课件原来的年级 / 学科 / 章节
        var tags = _regenItem.Tags;
        _tagFilling = true;
        try
        {
            if (tags.Grade.Length > 0 && GradeBox.Items.Contains(tags.Grade))
                GradeBox.SelectedItem = tags.Grade;
            if (tags.Subject.Length > 0 && SubjectBox.Items.Contains(tags.Subject))
                SubjectBox.SelectedItem = tags.Subject;
            if (tags.ChapterId.Length > 0)
                CoursewareActions.FillChapters(ChapterBox, ComboText(GradeBox), ComboText(SubjectBox), tags.ChapterId);
        }
        finally { _tagFilling = false; }
        UpdateTagHint();

        // 原来用哪个端点 / 模型，就选回哪个
        var model = Str(gen, "model");
        var endpoint = Str(gen, "endpoint");
        if (model.Length > 0) ModelNameBox.Text = model;
        if (endpoint.Length > 0 && ModelBox.ItemsSource is IEnumerable<ModelChoice> all)
        {
            var hit = all.FirstOrDefault(x =>
                string.Equals(x.BaseUrl.TrimEnd('/'), endpoint.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            if (hit is not null) ModelBox.SelectedItem = hit;
        }
        UpdateSettingsSummary();

        // 自动带入上次产出时配套的 lesson.yaml / 教案 MD（读最新文件）：外部升级后点「重新生成」直接按新版装配
        var deckDir = Path.GetDirectoryName(_regenItem.Path) ?? "";
        var src = DeckSources.FromJson(root?["sources"]);
        var yamlFile = ResolvePrevSource(src.YamlPath, gen, "planDoc", deckDir, ".yaml", ".yml");
        if (yamlFile.Length == 0)
            yamlFile = ResolvePrevSource(src.YamlPath, gen, "sourceDoc", deckDir, ".yaml", ".yml");
        var mdFile = ResolvePrevSource(src.MdPath, gen, "sourceDoc", deckDir, ".md", ".markdown");
        if (mdFile.Length == 0)
            mdFile = ResolvePrevSource(src.MdPath, gen, "planDoc", deckDir, ".md", ".markdown");
        if (yamlFile.Length == 0 && mdFile.Length > 0) yamlFile = DeckPair.FindPlanForDoc(mdFile);
        if (mdFile.Length == 0 && yamlFile.Length > 0) mdFile = DeckPair.FindDocForPlan(yamlFile);
        var attached = new List<string>();
        // 先教案后规格：规格 meta.title 是权威，最后覆盖课题
        if (mdFile.Length > 0 && ApplySourceDoc(mdFile)) attached.Add(Path.GetFileName(mdFile));
        if (yamlFile.Length > 0 && ApplyPlanFile(yamlFile, auto: true)) attached.Add(Path.GetFileName(yamlFile));
        UpdateSettingsSummary();
        if (attached.Count > 0)
            ShowPairBanner("✅ 已自动带入上次配套的：" + string.Join("、", attached),
                "均按外部文件最新内容载入；点「生成整课」会按新版覆盖同一个课件。");
        StatusText.Text = "按原课件重新生成「" + Path.GetFileNameWithoutExtension(_regenItem.Path) +
                          "」：课题、要求、开关与模型已照原记录填好" +
                          (attached.Count > 0 ? "，并自动带入上次配套的 " + string.Join("、", attached) + "（取最新内容）" : "") +
                          "，点「生成整课」会覆盖同一个文件。";
    }

    /// <summary>找上次配套的外部文件：优先 sidecar 记的完整路径，其次旧记录的 gen 文件名（在课件目录兜底）。</summary>
    private static string ResolvePrevSource(string recordedPath, JsonObject? gen, string genKey,
        string deckDir, params string[] exts)
    {
        static bool ExtOk(string p, string[] allowed)
        {
            var e = Path.GetExtension(p).ToLowerInvariant();
            return allowed.Any(x => string.Equals(e, x, StringComparison.OrdinalIgnoreCase));
        }
        if (recordedPath.Length > 0)
        {
            if (File.Exists(recordedPath)) return recordedPath;
            var beside = Path.Combine(deckDir, Path.GetFileName(recordedPath));
            if (File.Exists(beside)) return beside;
        }
        if (gen?[genKey] is JsonValue v && v.TryGetValue<string>(out var raw))
        {
            var name = (raw ?? "").Trim();
            if (name.Length > 0 && name != "剪贴板" && ExtOk(name, exts))
            {
                var direct = Path.IsPathRooted(name) ? name : Path.Combine(deckDir, name);
                if (File.Exists(direct)) return direct;
            }
        }
        return "";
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
                ? "还没有教案。先在「教案设计」里生成一份，这里就能选它来写整堂课。"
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
            if (choice.Pack.Title.Length > 0) SetTopic(choice.Pack.Title, "doc");
            if (choice.Pack.Grade.Length > 0 && GradeBox.Items.Contains(choice.Pack.Grade))
                GradeBox.SelectedItem = choice.Pack.Grade;
            if (choice.Pack.Subject.Length > 0 && SubjectBox.Items.Contains(choice.Pack.Subject))
                SubjectBox.SelectedItem = choice.Pack.Subject;
            if (choice.Pack.ChapterId.Length > 0)
                CoursewareActions.FillChapters(ChapterBox, ComboText(GradeBox), ComboText(SubjectBox), choice.Pack.ChapterId);
        }
        finally { _tagFilling = false; }
        UpdateTagHint();
        UpdatePlanHint();
    }

    private void UpdatePlanHint()
    {
        if (PlanHint is null) return;
        PlanHint.Text = _linkedPlan is { HasPlan: true } p
            ? $"将按教案《{p.Title}》来写：环节与分钟数、目标与重难点沿用教案，例题、变式、练习与参考答案照教案原文，不另编题。"
            : "没有指定教案：生成时会按「年级 + 学科 + 章节 + 课题」自动匹配同课教案。";
    }

    private void SubjectBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => RebuildChapters("");

    private void GradeBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => RebuildChapters("");

    private void ChapterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_tagFilling || TagHint is null) return;
        UpdateTagHint();
    }

    private void RebuildChapters(string keepId)
    {
        // XAML 加载时下拉的 IsSelected 会先触发一次 SelectionChanged，此时后面的控件还没建好
        if (_tagFilling || ChapterBox is null || GradeBox is null || SubjectBox is null) return;
        _tagFilling = true;
        try
        {
            CoursewareActions.FillChapters(ChapterBox, ComboText(GradeBox), ComboText(SubjectBox), keepId);
        }
        finally { _tagFilling = false; }
        UpdateTagHint();
    }

    private CoursewareTags CurrentTags()
        => CoursewareActions.Tags(ComboText(GradeBox), ComboText(SubjectBox), ChapterBox);

    private void UpdateTagHint()
    {
        var tags = CurrentTags();
        TagHint.Text = tags.IsEmpty ? "没选也行，生成后能在课件库里补" : tags.Summary;
        if (CtxText is not null)
            CtxText.Text = tags.IsEmpty
                ? "填课题 → 自动成课 → 课堂播放"
                : "填课题 → 自动成课 · " + tags.Summary;
    }

    // ==================== 生成 ====================

    /// <summary>打开「备课包」：从任一生成窗口都能看到同一课的另外两份资料。</summary>
    private void PackButton_Click(object sender, RoutedEventArgs e)
    {
        var pack = _pack;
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

    /// <summary>从 Word / PPT 导入原稿：只取标题与文字要点，生成时作为内容依据（不搬版式）。</summary>
    private void SourceDocButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入 Word / Markdown / PowerPoint / 希沃课件原稿",
            Filter = "Word / Markdown / PowerPoint / 希沃 (*.docx;*.md;*.markdown;*.pptx;*.ppsx;*.pptm;*.enbx)|" +
                     "*.docx;*.md;*.markdown;*.pptx;*.ppsx;*.pptm;*.enbx|" +
                     "Word (*.docx)|*.docx|Markdown (*.md;*.markdown)|*.md;*.markdown|" +
                     "PowerPoint (*.pptx;*.ppsx;*.pptm)|*.pptx;*.ppsx;*.pptm|" +
                     "希沃白板 (*.enbx)|*.enbx|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        if (!ApplySourceDoc(dlg.FileName)) return;
        // 教案旁边常常放着同一课时的 lesson.yaml 规格：自动带上，别让老师再点一次「导入页级规划」
        if (_sourceDocIsPlan && _planDocPath.Length == 0 && _planDocText.Length == 0)
        {
            var plan = DeckPair.FindPlanForDoc(dlg.FileName);
            if (plan.Length > 0 && ApplyPlanFile(plan, auto: true))
            {
                StatusText.Text = "已导入教案，并自动匹配到同名规格：" + Path.GetFileName(plan) +
                                  "（按规格装配，0 次模型调用）。";
                ShowPairBanner("✅ 已自动带入同课时规格：" + Path.GetFileName(plan),
                    "《" + _sourceDocTitle + "》将按 lesson.yaml 装配：题干、答案、卡片逐字照规格，0 次模型调用。" +
                    "不需要时点规格行右侧「移除」。");
            }
        }
    }

    /// <summary>自动配对提示条：导入教案 / 规格后，让老师一眼看到「另一份被自动带进来了、会怎么生成」。</summary>
    private void ShowPairBanner(string title, string detail)
    {
        PairBannerTitle.Text = title;
        PairBannerDetail.Text = detail;
        PairBanner.Visibility = Visibility.Visible;
    }

    private void HidePairBanner() => PairBanner.Visibility = Visibility.Collapsed;

    /// <summary>教案 / 原稿内容落地（按钮导入与自动配对共用）。返回 false 表示读不出来。</summary>
    private bool ApplySourceDoc(string path)
    {
        var (ok, title, text, warning) = LessonSourceDoc.Read(path);
        if (!ok)
        {
            StatusText.Text = warning;
            return false;
        }
        _sourceDocPath = path;
        _sourceDocTitle = title;
        _sourceDocText = text;
        // Word / PDF 一般是「教学设计」：当成教案原文，课件照它写；PPT / 希沃才是要重排的课件原稿
        var ext = Path.GetExtension(path).ToLowerInvariant();
        _sourceDocIsPlan = ext is ".docx" or ".md" or ".markdown" or ".pdf";
        // 希沃课件（尤其几何）的内容多半是截图：先记下每页有哪些图，生成时用视觉模型读
        _sourcePictures = path.EndsWith(".enbx", StringComparison.OrdinalIgnoreCase)
            ? LessonSourceDoc.ReadEnbxPictures(path)
            : [];
        // 导入教案 = 以这份教案为准：课题总要跟着换（规格随后自动配对时会再用规格 meta.title 覆盖）。
        // 只在课题为空时填的话，换第二份教案会沿用上一节课的题目，生成按同名把原课件覆盖掉。
        if (_sourceDocTitle.Length > 0 && !string.Equals(TopicBox.Text.Trim(), _sourceDocTitle, StringComparison.Ordinal))
            SetTopic(_sourceDocTitle, "doc");
        SourceDocHint.Text = "已导入：" + Path.GetFileName(path) + "（" + text.Length + " 字" +
                             (_sourceDocIsPlan ? "，按教案原文使用" : "") +
                             (_sourcePictures.Count > 0 ? " / " + _sourcePictures.Count + " 张截图，生成时逐页识图" : "") +
                             (warning.Length > 0 ? "；" + warning : "") + "）";
        SourceDocClear.Visibility = Visibility.Visible;
        if (_sourceDocIsPlan)
            PlanHint.Text = $"将按导入的教案《{_sourceDocTitle}》原文来写：环节、例题、变式、练习与参考答案照它，不另编题。";
        StatusText.Text = _sourceDocIsPlan
            ? "已导入教案：课件的环节、例题、练习与参考答案都照这份教案写。"
            : _sourcePictures.Count > 0
                ? "已导入原稿：这一份的题目在截图里，生成时会先用视觉模型逐页读图，再按内容重排。"
                : "已导入原稿：生成时会把里面的知识点与例题重排成课件，不照抄版式。";
        return true;
    }

    private void SourceDocClear_Click(object sender, RoutedEventArgs e)
    {
        _sourceDocPath = "";
        _sourceDocTitle = "";
        _sourceDocText = "";
        _sourceDocIsPlan = false;
        _sourcePictures = [];
        // 课题是这份教案带进来的就一起清掉：留着旧课题生成，会按同名把上一份课件覆盖掉
        ClearTopicIfFrom("doc");
        SourceDocHint.Text = "可选：已有教案 / 课件原稿时导入，内容会作为生成依据";
        SourceDocClear.Visibility = Visibility.Collapsed;
        if (_planDocPath.Length > 0 || _planDocText.Length > 0)
            ShowPairBanner("✅ 规格已就绪：将按 lesson.yaml 装配",
                "教案已移除，不影响按规格装配（题干、答案、卡片仍与规格逐字一致，0 次模型调用）。");
        else HidePairBanner();
        ReloadPlanPicker();
    }

    /// <summary>
    /// 导入页级规划（可选）：文件里只排课堂动作（环节 / 标题 / 页型 / 学生做 / 分钟 / 核心 / 删减），
    /// 不写题干与答案。导入后跳过「页面动作规划」这一步，正文仍按教案与课题写。
    /// </summary>
    private void PlanDocButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入页级规划（页面动作清单）",
            Filter = "页级规划 (*.yaml;*.yml;*.json;*.md;*.txt;*.csv)|*.yaml;*.yml;*.json;*.md;*.txt;*.csv|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        if (!ApplyPlanFile(dlg.FileName, auto: false)) return;
        // 导入规格后，同目录里若有同一课时的教案（md / docx），自动带上
        if (_sourceDocPath.Length == 0)
        {
            var doc = DeckPair.FindDocForPlan(dlg.FileName);
            if (doc.Length > 0 && ApplySourceDoc(doc))
            {
                StatusText.Text = "已导入规格：" + Path.GetFileName(dlg.FileName) +
                                  "，并自动带入同课时的教案：" + Path.GetFileName(doc) +
                                  (AssembleCheck.IsChecked == true ? "（按规格装配，0 次模型调用）。" : "。");
                ShowPairBanner("✅ 已自动带入同课时教案：" + Path.GetFileName(doc),
                    "规格 " + Path.GetFileName(dlg.FileName) + " 与教案已配对：按规格装配，0 次模型调用。");
            }
            else
            {
                ShowPairBanner("✅ 已识别 lesson.yaml 规格：" + Path.GetFileName(dlg.FileName),
                    "将按规格装配（0 次模型调用）。同目录没找到同课时教案，不影响装配。");
            }
        }
    }

    /// <summary>页级规划 / lesson.yaml 落地（按钮导入与自动配对共用）。返回 false 表示读不出来。</summary>
    private bool ApplyPlanFile(string path, bool auto)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex)
        {
            StatusText.Text = "读取失败：" + ex.GetBaseException().Message;
            return false;
        }
        if (text.Trim().Length == 0)
        {
            StatusText.Text = "这个文件是空的。";
            return false;
        }
        _planDocPath = path;
        _planAssetDir = Path.GetDirectoryName(path) ?? "";
        _planDocText = "";   // 文件优先于之前从剪贴板导入的内容
        _planDocUsedPath = "";
        _planDocUsedText = "";
        var isSpec = PlanLooksLikeSpec();
        if (isSpec) AssembleCheck.IsChecked = true;   // 规格就是源码：自动打开「按规格装配」，不再让模型重写正文
        PlanDocHint.Text = (auto ? "自动匹配：" : "已导入：") + Path.GetFileName(path) + (isSpec
            ? "（识别为 lesson.yaml 规格：按规格装配，0 次模型调用）"
            : "（生成时优先按它排页；YAML 里没标环节的页会按顺序平均分，解析失败退回自动规划）");
        PlanDocClear.Visibility = Visibility.Visible;
        StatusText.Text = SyncTopicFromPlan(text)
            ? (isSpec
                ? $"已识别为 lesson.yaml 规格：课题改为「{TopicBox.Text.Trim()}」，生成时按规格装配（不调用模型）。"
                : $"已导入页级规格：课题按规格改为「{TopicBox.Text.Trim()}」，年级 / 学科同步。")
            : (isSpec
                ? "已识别为 lesson.yaml 规格：生成时按规格装配（不调用模型）。"
                : "已导入页级规划：跳过「页面动作规划」，正文仍按教案与课题写。");
        return true;
    }

    /// <summary>程序设置课题并记下来源（导入文件自动填 vs 老师手写）。</summary>
    private void SetTopic(string title, string source)
    {
        _topicSetting = true;
        try { TopicBox.Text = title; } finally { _topicSetting = false; }
        _topicSource = source;
    }

    private void TopicBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_topicSetting) return;
        _topicSource = TopicBox.Text.Trim().Length == 0 ? "" : "manual";
    }

    /// <summary>清掉课题框里由导入文件自动填的那个名字（老师手写的不动）。</summary>
    private void ClearTopicIfFrom(string source)
    {
        if (_topicSource != source) return;
        _topicSetting = true;
        try { TopicBox.Text = ""; } finally { _topicSetting = false; }
        _topicSource = "";
    }

    /// <summary>
    /// 导入页级规格后把课题（以及年级 / 学科）对齐到规格的 meta：界面上还留着上一节课的题目时，
    /// 生成出来会存成旧课件同名文件，把原来的课件覆盖掉（实测：重新生成 5.1.1 时导入 5.1.2 的规格）。
    /// 返回 true 表示规格里写了 title、界面课题已改。
    /// </summary>
    private bool SyncTopicFromPlan(string text)
    {
        var (title, grade, subject, _) = DeckPlan.ReadYamlMeta(text);
        if (title.Length == 0) return false;
        SetTopic(title, "plan");
        _tagFilling = true;
        try
        {
            if (grade.Length > 0 && GradeBox.Items.Contains(grade)) GradeBox.SelectedItem = grade;
            if (subject.Length > 0 && SubjectBox.Items.Contains(subject)) SubjectBox.SelectedItem = subject;
        }
        finally { _tagFilling = false; }
        UpdateTagHint();
        return true;
    }

    private void PlanDocClear_Click(object sender, RoutedEventArgs e)
    {
        _planDocPath = "";
        _planDocText = "";
        _planDocUsedPath = "";
        _planDocUsedText = "";
        // 课题是这份规格带进来的就一起清掉（教案还在时由教案标题接管下一次导入）
        ClearTopicIfFrom("plan");
        PlanDocHint.Text = "可选：已有页级规格（如灵犀产出的页面清单）时导入";
        PlanDocClear.Visibility = Visibility.Collapsed;
        if (_sourceDocPath.Length > 0)
            ShowPairBanner("已保留教案：" + Path.GetFileName(_sourceDocPath),
                "规格已移除：生成时会调用模型按教案写课件（不再按规格装配）。");
        else HidePairBanner();
    }

    /// <summary>
    /// 批量导入：一次多选教案或 lesson.yaml。每份文件自动配对同课时的另一份
    /// （教案 → 找同名 / 同课题的 lesson.yaml；规格 → 找同课时教案），逐份按规格装配并保存，
    /// 全程 0 次模型调用。没有配到规格的教案会被列出来跳过（按规格装配要求规格存在）。
    /// </summary>
    private async void BatchImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "批量导入教案 / lesson.yaml（可多选）",
            Multiselect = true,
            Filter = "教案与规格 (*.docx;*.md;*.markdown;*.pdf;*.yaml;*.yml)|*.docx;*.md;*.markdown;*.pdf;*.yaml;*.yml|" +
                     "教案 (*.docx;*.md;*.markdown;*.pdf)|*.docx;*.md;*.markdown;*.pdf|" +
                     "规格 (*.yaml;*.yml)|*.yaml;*.yml|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        var plans = new List<string>();
        var skipped = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in dlg.FileNames)
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            // 选了规格就用它；选了教案就自动找同课时的规格（老师不用两份都选）
            var plan = ext is ".yaml" or ".yml" ? file : DeckPair.FindPlanForDoc(file);
            if (plan.Length == 0 || !File.Exists(plan))
            {
                skipped.Add(Path.GetFileName(file) + "（同目录没有同课时 lesson.yaml）");
                continue;
            }
            if (!seen.Add(plan)) continue;   // 同一份规格被教案与 yaml 各选一次时只装一遍
            plans.Add(plan);
        }
        if (plans.Count == 0)
        {
            MessageBox.Show("这些文件都没配对到 lesson.yaml，无法按规格装配：\n\n" +
                            string.Join("\n", skipped.Take(8)) +
                            "\n\n批量导入要求每份教案旁边有同一课时的 lesson.yaml（文件名通常带课时号）。",
                "批量导入", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var list = string.Join("\n", plans.Take(10).Select(p => "· " + Path.GetFileNameWithoutExtension(p)));
        if (plans.Count > 10) list += "\n…共 " + plans.Count + " 份";
        var skipText = skipped.Count > 0
            ? "\n\n跳过 " + skipped.Count + " 份：\n" + string.Join("\n", skipped.Take(5)) + (skipped.Count > 5 ? "\n…" : "")
            : "";
        if (MessageBox.Show($"将按规格装配 {plans.Count} 份整课课件（0 次模型调用）：\n{list}{skipText}\n\n开始？",
                "批量导入", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;

        HidePairBanner();
        _stepLines.Clear();
        _genWatch.Restart();
        _lastStepMark = TimeSpan.Zero;
        var ok = new List<string>();
        var bad = new List<string>();
        var skip = new List<string>();
        _batchSameName = 0;   // 每批重新问一次同名取舍
        // 批量期间不许再点生成 / 批量：两批会共用 _stepLines / _replacePath / TopicBox
        _busy = true;
        GenerateButton.IsEnabled = false;
        BatchImportButton.IsEnabled = false;
        try
        {
            for (var i = 0; i < plans.Count; i++)
            {
                StatusText.Text = $"批量装配 {i + 1}/{plans.Count}：{Path.GetFileName(plans[i])}…";
                // 单份失败（文件被占用 / 写盘异常）不能掀掉整批，更不能让 async void 把进程带崩
                try
                {
                    var (saved, message) = await BatchAssembleOneAsync(plans[i]);
                    if (saved.Length > 0) ok.Add(saved);
                    else if (message.StartsWith("同名已存在")) skip.Add(Path.GetFileName(plans[i]) + "：" + message);
                    else bad.Add(Path.GetFileName(plans[i]) + "：" + message);
                }
                catch (Exception ex)
                {
                    bad.Add(Path.GetFileName(plans[i]) + "：" + ex.GetBaseException().Message);
                }
                await Task.Delay(1);   // 让状态栏刷新
            }
            FinishSteps();
            StatusText.Text = $"批量装配完成：成功 {ok.Count} 份" +
                              (skip.Count > 0 ? $"，跳过 {skip.Count} 份" : "") +
                              (bad.Count > 0 ? $"，失败 {bad.Count} 份" : "") + "。";
            MessageBox.Show(
                $"批量装配完成：成功 {ok.Count} 份" +
                (skip.Count > 0 ? $"，跳过 {skip.Count} 份" : "") +
                (bad.Count > 0 ? $"，失败 {bad.Count} 份" : "") +
                "\n\n成功：\n" + (ok.Count > 0 ? string.Join("\n", ok.Take(12).Select(x => Path.GetFileName(x))) : "无") +
                (ok.Count > 12 ? "\n…" : "") +
                (skip.Count > 0 ? "\n\n跳过（同名按选择跳过）：\n" + string.Join("\n", skip.Take(8)) + (skip.Count > 8 ? "\n…" : "") : "") +
                (bad.Count > 0 ? "\n\n失败：\n" + string.Join("\n", bad.Take(8)) + (bad.Count > 8 ? "\n…" : "") : ""),
                "批量导入", MessageBoxButton.OK, MessageBoxImage.Information);
            LoadLibrary();
            if (ok.Count > 0)
            {
                // 打开最后一份，方便老师立刻核对
                var last = ok[^1];
                if (File.Exists(last)) { SelectLesson(last); OpenPlayer(last); }
            }
        }
        catch (Exception ex)
        {
            FinishSteps();
            StatusText.Text = "批量装配中断：" + ex.GetBaseException().Message;
        }
        finally
        {
            _busy = false;
            GenerateButton.IsEnabled = true;
            BatchImportButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 批量导入的单份：读 lesson.yaml → 按规格装配（0 次模型调用）→ 保存。
    /// 同名课件已存在时不弹窗、不覆盖，返回原因让汇总里列出来。
    /// </summary>
    private async Task<(string Saved, string Message)> BatchAssembleOneAsync(string planPath)
    {
        string text;
        try { text = File.ReadAllText(planPath); }
        catch (Exception ex) { return ("", "读取失败：" + ex.GetBaseException().Message); }
        var dir = Path.GetDirectoryName(planPath) ?? "";
        WholeLesson? lesson;
        try { lesson = DeckPlan.BuildLessonFromYaml(text, "", dir); }
        catch (Exception ex) { return ("", "解析失败：" + ex.GetBaseException().Message); }
        if (lesson is null || lesson.Cycles.Count == 0)
            return ("", "读不出页面（不是规格型 lesson.yaml）");

        Normalize(lesson, lesson.Grade, lesson.Subject, lesson.Duration > 0 ? lesson.Duration : 45, lesson.Title);
        DeckPlan.DeriveAll(lesson);
        foreach (var issue in DeckPlan.Check(lesson, trustPlan: true))
            Step(Path.GetFileName(planPath) + "：" + issue);

        // 同名取舍：第一次冲突时弹一次三选，本次批量其余同名沿用同一选择，然后继续往下走
        var tags = TagsForLesson(lesson, CurrentTags());
        var baseName = SafeName(lesson.Title);
        var target = Path.Combine(TargetFolder(tags, baseName, lesson.Title), "整课-" + baseName + ".html");
        var exists = File.Exists(target);
        if (exists && _batchSameName == 0)
        {
            var ans = MessageBox.Show(this,
                "已存在同名课件：\n" + Path.GetFileName(target) + "\n\n是：覆盖它（原内容不保留）\n否：另存为副本（原文件保留）\n取消：跳过这一份\n\n本次批量其余同名课件按相同选择处理。",
                "批量导入 · 同名取舍", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.No);
            _batchSameName = ans == MessageBoxResult.Yes ? 1 : ans == MessageBoxResult.No ? 2 : 3;
        }
        if (exists && _batchSameName == 3)
            return ("", "同名已存在，按选择跳过（" + Path.GetFileName(target) + "）");

        SetTopic(lesson.Title, "plan");
        _genModel = "规格装配（不调用模型）";
        _genEndpoint = "";
        _genCalls = 0;
        _genPromptTokens = 0;
        _genCompletionTokens = 0;
        _genUsageReported = false;
        _genExpectedCalls = 0;

        var gen = BuildGenInfo(lesson.Title, "", false, false, false, "", Path.GetFileName(planPath));
        // 每份课件用自己课题的备课包（不能沿用窗口里上一节课的包）
        var prevReplace = _replacePath;
        if (exists && _batchSameName == 1) _replacePath = target;   // 覆盖：写回原文件（云端同一条记录）
        var pairedDoc = DeckPair.FindDocForPlan(planPath);
        var sources = DeckSources.Build(planPath, text, pairedDoc, "");
        var saved = await SaveLesson(lesson, tags, gen, LessonPack.FromContext(lesson.Title, tags),
            forceFresh: exists && _batchSameName == 2, sources: sources);
        _replacePath = prevReplace;
        Step("已保存：" + Path.GetFileName(saved));
        await Task.CompletedTask;
        return (saved, "");
    }

    /// <summary>批量的标签：以规格 meta 的年级 / 学科 / 教材 / 章节优先，缺的沿用工作台上下文。</summary>
    private static CoursewareTags TagsForLesson(WholeLesson lesson, CoursewareTags fallback)
    {
        if (lesson.Grade.Length == 0 && lesson.Subject.Length == 0 && lesson.Chapter.Length == 0)
            return fallback;
        // 规格里的章节与当前工作台上下文不同（例如工作台停在第4章、这次做第1章）：
        // 不能沿用旧章节的 Id/Path，否则课件归到新章节目录却带着旧章节标签；目录仍按 lesson.Chapter 建。
        var chapterChanged = lesson.Chapter.Length > 0 &&
                             !string.Equals(lesson.Chapter.Trim(), (fallback.ChapterName ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        return new CoursewareTags
        {
            Term = fallback.Term,
            Grade = lesson.Grade.Length > 0 ? lesson.Grade : fallback.Grade,
            Subject = lesson.Subject.Length > 0 ? lesson.Subject : fallback.Subject,
            Textbook = lesson.Textbook.Length > 0 ? lesson.Textbook : fallback.Textbook,
            ChapterId = chapterChanged ? "" : fallback.ChapterId,
            ChapterName = lesson.Chapter.Length > 0 ? lesson.Chapter : fallback.ChapterName,
            ChapterPath = chapterChanged ? "" : fallback.ChapterPath,
        };
    }

    /// <summary>
    /// 导入的内容能不能直接按规格装配出页面（= 规格型 lesson.yaml，含 slides/pages 与题干 / 答案 / 卡片）。
    /// 是的话生成时必须走「按规格装配」：否则会调用模型重写正文，既花钱又会改内容。
    /// </summary>
    private bool PlanLooksLikeSpec()
    {
        try
        {
            var text = _planDocText;
            if (text.Trim().Length == 0 && _planDocPath.Length > 0 && File.Exists(_planDocPath))
                text = File.ReadAllText(_planDocPath);
            if (text.Trim().Length == 0) return false;
            var dir = _planDocPath.Length > 0 ? Path.GetDirectoryName(_planDocPath) ?? "" : "";
            var spec = DeckPlan.BuildLessonFromYaml(text, TopicBox.Text.Trim(), dir);
            return spec is not null && spec.Cycles.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 从剪贴板导入表格：Excel / 飞书 / 网页复制时剪贴板里带 HTML，
    /// 按 &lt;tr&gt;/&lt;td&gt; 还原行列，避免纯文本被压成一列。
    /// </summary>
    private void PlanPasteButton_Click(object sender, RoutedEventArgs e)
    {
        string text = "";
        try
        {
            if (Clipboard.GetDataObject() is { } data && data.GetDataPresent(DataFormats.Html))
                text = DeckPlan.HtmlTableToText(data.GetData(DataFormats.Html) as string);
            if (text.Length == 0 && Clipboard.ContainsText())
                text = Clipboard.GetText();
        }
        catch (Exception ex)
        {
            StatusText.Text = "读剪贴板失败：" + ex.GetBaseException().Message;
            return;
        }
        if (text.Trim().Length == 0)
        {
            StatusText.Text = "剪贴板里没有可用的表格。先在灵犀 / Excel / 飞书里选中整张表复制，再点这里。";
            return;
        }
        _planDocText = text;
        _planDocPath = "";
        var isSpecPaste = PlanLooksLikeSpec();
        if (isSpecPaste) AssembleCheck.IsChecked = true;
        var rows = text.Replace("\r", "").Split('\n').Count(x => x.Trim().Length > 0);
        PlanDocHint.Text = $"已从剪贴板导入{(isSpecPaste ? " lesson.yaml 规格" : "表格")}（{rows} 行）" +
                           (isSpecPaste ? "：按规格装配，0 次模型调用" : "");
        PlanDocClear.Visibility = Visibility.Visible;
        StatusText.Text = SyncTopicFromPlan(text)
            ? (isSpecPaste
                ? $"已识别为 lesson.yaml 规格：课题改为「{TopicBox.Text.Trim()}」，生成时按规格装配（不调用模型）。"
                : $"已从剪贴板导入页级规格：课题按规格改为「{TopicBox.Text.Trim()}」。")
            : (isSpecPaste
                ? "已识别为 lesson.yaml 规格：生成时按规格装配（不调用模型）。"
                : "已从剪贴板导入页级规划：生成时跳过自动规划，正文仍按教案与课题写。");
        if (isSpecPaste)
            ShowPairBanner("✅ 已从剪贴板导入 lesson.yaml 规格",
                "题干、答案、卡片按剪贴板内容逐字装配，0 次模型调用；教案可选，不影响装配。");
    }

    /// <summary>
    /// 导入的 Word 教案取原文：走 DocxToHtml（表格、上下标、公式比纯文本版准），
    /// 再按 LessonPlanSource 的规则去掉设计意图 / 教学反思这类备课说明。
    /// </summary>
    private static string ReadPlanDocText(string path, string fallbackText)
    {
        try
        {
            if (Path.GetExtension(path).ToLowerInvariant() == ".docx")
            {
                var conv = DocxToHtml.Convert(path);
                if (conv.Ok)
                {
                    var html = LessonPlanSource.HtmlToText(conv.BodyHtml);
                    if (html.Length > 0) return html;
                }
            }
        }
        catch { /* 读不出来就用纯文本版 */ }
        return LessonPlanSource.StripTeacherNotes(fallbackText);
    }

    /// <summary>
    /// 把希沃原稿里的截图逐页交给视觉模型读成文字：题目、选项、小问照抄，式子转 LaTeX，
    /// 图形用一句话描述点线角关系。结果按「第N页（截图识别）」拼起来，接在原稿文字后面。
    /// 同一份文件重复生成时用缓存，不重复识图。
    /// </summary>
    private async Task<string> RecognizeSourceScreensAsync(string model, LlmEndpoint endpoint, string system,
        CancellationToken ct)
    {
        var info = new FileInfo(_sourceDocPath);
        var key = _sourceDocPath + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
        if (ScreenOcrCache.TryGetValue(key, out var cached))
        {
            Step("原稿截图：用上次的识别结果，不重复识图");
            return cached;
        }

        var pages = _sourcePictures.GroupBy(p => p.Page).OrderBy(g => g.Key).ToList();
        var sb = new StringBuilder();
        var done = 0;
        var failed = 0;
        foreach (var group in pages)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            StatusText.Text = $"正在识别原稿截图（{done}/{pages.Count} 页）…";
            // 按页面上从上到下、从左到右排，模型才按读题顺序读
            var pics = group.OrderBy(p => p.Y).ThenBy(p => p.X).ToList();
            var pageText = new StringBuilder();
            for (var i = 0; i < pics.Count; i += 4)
            {
                var batch = pics.Skip(i).Take(4).ToList();
                var prompt = $$"""
                    这是中学课件同一页里的 {{batch.Count}} 张截图（按页面上从上到下的顺序）。请把里面的内容完整读成文字：
                    - 题目、选项、小问逐字照抄，题号、数字、条件、单位一个都不能改；有多道题就按顺序全读出来；
                    - 数学式子用 LaTeX 行内写法 \( ... \)；
                    - 图里有几何图形时，用一句话说明图中点、线、角的关系（例如"射线 OB、OC 在 ∠AOD 内部，∠AOB=∠BOC=∠COD"）；
                    - 只输出这一页的内容，不要解释、不要总结、不要加"图片中"这类前缀。
                    """;
                var (reply, error) = await LlmClient.ChatWithImagesAsync(
                    prompt,
                    batch.Select(p => new LlmClient.ImageInput(p.Mime, p.Data)).ToList(),
                    model, ct, endpoint, system, 8000, disableThinking: true);
                if (reply is null)
                {
                    failed++;
                    Step($"第 {group.Key} 页截图没认出来：{error}");
                    continue;
                }
                pageText.Append(reply.Trim()).Append('\n');
            }
            if (pageText.Length > 0)
                sb.Append("第").Append(group.Key).Append("页（截图识别）：\n").Append(pageText).Append('\n');
            Step($"原稿截图 {done}/{pages.Count} 页");
        }
        var result = sb.ToString();
        if (result.Length > 0) ScreenOcrCache[key] = result;
        if (failed > 0) Step($"有 {failed} 批截图没认出来，其余页照常");
        return result;
    }

    private async void GenerateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        // 规格装配不调用模型：没有配置模型端点时也允许直接按 lesson.yaml 装配
        var assembling = AssembleCheck.IsChecked == true;
        // 导入了 lesson.yaml 却把「按规格装配」取消了勾选：先问清楚再花钱（否则会调用模型重写正文）
        if (!assembling && PlanLooksLikeSpec())
        {
            var ans = MessageBox.Show(this,
                "已导入 lesson.yaml 规格，但「按规格装配」没有勾选。\n\n" +
                "「是」= 按规格装配：0 次模型调用，题干 / 答案 / 卡片与规格逐字一致。\n" +
                "「否」= 调用模型重写正文：会改动内容，并产生 6–10 次模型费用。",
                "按规格装配？", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (ans == MessageBoxResult.Cancel) return;
            if (ans == MessageBoxResult.Yes)
            {
                assembling = true;
                AssembleCheck.IsChecked = true;
            }
        }
        var choice = ModelBox.SelectedItem as ModelChoice;
        if (choice is null && !assembling)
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

        var grade = ComboText(GradeBox);
        var subject = ComboText(SubjectBox);
        var lessonType = ComboText(TypeBox);
        var methodChoice = ComboText(MethodBox);
        var duration = int.TryParse(DurationBox.Text.Trim(), out var d) && d >= 20 && d <= 120 ? d : 45;
        var requirements = RequirementBox.Text.Trim();
        var withChecks = ChecksCheck.IsChecked == true;
        var progressive = ProgressiveCheck.IsChecked == true;
        var selfCheck = ReviewCheck.IsChecked == true;
        // Word / PDF 导入的是「教学设计」：当教案原文用（照它写）；
        // PPT / 希沃才是课件原稿，走「内容必须完整保留、按内容重排」那套规则
        var sourceBrief = _sourceDocIsPlan ? "" : _sourceDocText;
        var importedPlanText = _sourceDocIsPlan && _sourceDocPath.Length > 0
            ? ReadPlanDocText(_sourceDocPath, _sourceDocText)
            : "";

        var model = ModelNameBox.Text.Trim();
        if (model.Length == 0 && choice is not null) model = InferModel(choice.BaseUrl, choice.Model);
        if (!assembling && model.Length == 0)
        {
            StatusText.Text = "请填写模型名（例如 deepseek-chat、glm-4.5）。";
            ModelNameBox.Focus();
            return;
        }

        _busy = true;
        GenerateButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        ResultPanel.Visibility = Visibility.Collapsed;
        StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x93, 0xA1, 0xB8));
        StatusText.Text = $"正在设计「{topic}」的课堂结构…";

        _cts?.Cancel();
        // 分步生成：提纲 1 次 + 每个环节 1 次，串行调用，课时长时要留够时间；
        // 有希沃截图时还要先逐页识图，整体放宽到 45 分钟
        _cts = new CancellationTokenSource(TimeSpan.FromMinutes(_sourcePictures.Count > 0 ? 45 : 20));
        try
        {
            // 规格装配：有 lesson.yaml 就按规格直接生成，不调用模型（内容 100% 来自规格）
            if (assembling)
            {
                _genStartedAt = DateTime.Now;
                _genWatch.Restart();
                _stepLines.Clear();
                StepLog.Visibility = Visibility.Collapsed;
                Step($"规格装配：{grade}{subject} · {lessonType} · {duration} 分钟");
                if (await AssembleFromPlanAsync(grade, subject, duration, topic, requirements, lessonType))
                    return;
                // 导入的确实是规格却装配不出来：停下来报错，绝不静默转付费生成
                // （原来只写一行日志就继续调模型，6–10 次费用还把正文改写了）
                if (PlanLooksLikeSpec())
                {
                    FinishSteps();
                    StatusText.Text = "规格装配失败：lesson.yaml 读不出页面，未调用模型。请按步骤日志检查格式后重试。";
                    return;
                }
                Step("导入的不是规格型 lesson.yaml，改用模型生成");
                if (choice is null || model.Length == 0)
                {
                    FinishSteps();
                    StatusText.Text = "规格装配失败，且没有可用的模型。请检查 lesson.yaml，或配置模型后重试。";
                    return;
                }
            }
            var endpoint = new LlmEndpoint
            {
                Name = choice!.Label,
                BaseUrl = choice.BaseUrl,
                Model = model,
            };
            // 记录这次生成的环境：模型、端点、开始时间；token / 调用次数由回调累加
            _genModel = model;
            _genEndpoint = endpoint.BaseUrl;
            _genStartedAt = DateTime.Now;
            _genCalls = 0;
            _genPromptTokens = 0;
            _genCompletionTokens = 0;
            _genUsageReported = false;
            _genExpectedCalls = 0;
            _genWatch.Restart();
            _stepLines.Clear();
            _lastStepMark = TimeSpan.Zero;
            StepLog.Visibility = Visibility.Collapsed;
            const string system = "你是严谨的中学备课助手，只输出合法 JSON，不输出 Markdown 代码围栏或解释。";
            Step($"准备提纲：{grade}{subject} · {lessonType} · {duration} 分钟");
            if (sourceBrief.Length > 0)
                Step($"原稿素材：{Path.GetFileName(_sourceDocPath)}（{sourceBrief.Length} 字）");
            // 希沃几何课件的题目全在截图里：先用视觉模型逐页读成文字，否则生成的就是另一节课
            if (_sourcePictures.Count > 0 && sourceBrief.Length < 2500)
            {
                StatusText.Text = "正在识别原稿里的截图（视觉模型逐页读图）…";
                Progress.IsIndeterminate = true;
                var ocr = await RecognizeSourceScreensAsync(model, endpoint, system, _cts.Token);
                if (ocr.Length > 0)
                {
                    sourceBrief += "\n\n【原稿截图识别（视觉模型逐页读出；同样不得删题、不得改数字与条件）】\n" + ocr;
                    Step($"原稿截图识别完成：{_sourcePictures.Count} 张 → {ocr.Length} 字");
                }
            }
            // 把原稿切成一条条题目：提纲里要逐条认领，生成后再逐条核对，这是“内容不缺失”的机械保险
            var sourceItems = sourceBrief.Length > 0
                ? LessonSourceDoc.ExtractItems(sourceBrief)
                : new List<LessonSourceDoc.SourceItem>();
            // 新授课：先定课型（自动判定或老师指定）——课型决定环节动作序列与课型验收
            LessonTypeSpec? methodSpec = null;
            var detected = false;
            if (lessonType == "新授课")
            {
                if (methodChoice.Length > 0 && methodChoice != LessonTypeCatalog.Auto)
                {
                    methodSpec = LessonTypeCatalog.Find(methodChoice);
                    if (methodSpec is not null) Step($"课型：{methodSpec.Name}（老师指定）");
                }
                else
                {
                    detected = true;
                    StatusText.Text = "正在判定新授课型…";
                    methodSpec = await DetectLessonTypeAsync(topic, grade, subject, requirements,
                        model, endpoint, system, _cts.Token, OnUsage, 2000);   // 推理模型思考也吃 token，别给太小
                    if (methodSpec is null)
                    {
                        methodSpec = LessonTypeCatalog.Concept;
                        Step("课型判定没成功，按「概念形成课」生成");
                    }
                    // 判定结果写回下拉：老师想改判，直接选另一个课型再生成即可
                    SelectComboText(MethodBox, methodSpec.Name);
                }
            }
            var progressiveUsed = progressive && methodSpec is null;
            // 提纲出完前不知道有几页，先用不确定态；有环节数后切成百分比
            Progress.IsIndeterminate = true;
            Progress.Value = 0;
            ElapsedText.Visibility = Visibility.Visible;
            UpdateElapsed();
            _genTimer.Start();
            void OnUsage(LlmUsage u)
            {
                _genCalls++;
                if (u.TotalTokens <= 0) return;
                _genPromptTokens += u.PromptTokens;
                _genCompletionTokens += u.CompletionTokens;
                _genUsageReported = true;
            }

            // 第 1 步：提纲。单独一次请求，让它先把"几个环节、每环节几页"定下来
            var maxOut = AppSettings.NormalizeMaxOutputTokens(AppSettings.LlmMaxOutputTokens);
            var outlinePrompt = BuildOutlinePrompt(grade, subject, lessonType, duration, topic, requirements,
                withChecks, progressiveUsed, methodSpec, sourceBrief, sourceItems);
            if (sourceItems.Count > 0)
                Step($"原稿条目：{sourceItems.Count} 条，提纲里逐条认领，生成后逐条核对");
            // 同一课题已有教案时，把教案的目标 / 重难点 / 环节当成硬约束，课件只负责“长肉”
            var packTags = CurrentTags();
            if (_linkedPlan is null)
            {
                // 没手工选教案：按课题自动匹配（去掉课时号/修改版等修饰后宽松比较）
                _linkedPlan = LessonPack.FindPlan(grade, subject, topic, packTags.ChapterId);
                if (_linkedPlan is not null)
                {
                    UpdatePlanHint();
                    ReloadPlanPicker();
                }
            }
            var packId = _linkedPlan?.Id ?? _pack?.Id ?? LessonPack.MakeId(grade, subject, packTags.ChapterId, topic);
            var planBrief = LessonPack.PlanBrief(packId);
            // 教案原文（例题 / 变式 / 练习 / 参考答案都在里面）：导入的 Word 教案没有结构化字段，
            // 以前这里只拿到空摘要，课件就变成"另编一节课"。现在有教案就读原文，逐环节照着写。
            // 本窗口「从文档导入」的教案优先（是老师刚刚的明确动作），其次才用同课教案包
            var planFull = importedPlanText.Length > 0
                ? importedPlanText
                : _linkedPlan is { HasPlan: true } || planBrief.Length > 0
                    ? LessonPack.PlanFullText(packId)
                    : "";
            if (importedPlanText.Length > 0)
                Step($"已带入导入的教案《{_sourceDocTitle}》原文 {planFull.Length} 字");

            // 教材索引：本地有本章索引时，把例题原文 / 习题取来当硬依据（没有就照旧）
            var textbook = TextbookIndex.Find(grade, subject, packTags.ChapterName, "", packTags.Textbook);
            var textbookSection = "";
            _textbookBrief = textbook?.Brief ?? "";
            if (textbook is not null)
            {
                textbookSection = "\n\n【教材原文（" + textbook.Book + " · " + textbook.SectionId + " " +
                                  textbook.SectionName + "）】\n" + textbook.Brief +
                                  "\n要求：例题的条件、数字、小问与结论必须与教材一致；优先使用教材例题，" +
                                  "不要另编同型题替代；教材没有的知识点不要臆造。";
                Step($"教材索引：{textbook.SectionId} {textbook.SectionName} · 例题 {textbook.Examples} · " +
                     $"习题 {textbook.Exercises} · 图 {textbook.Figures}");
            }
            // 教案里如果直接给了「配套课件 / 页面建议」，提纲就照这份页面清单排
            var planPages = planFull.Length > 0
                ? LessonPlanSource.Section(planFull, "配套课件", "课件制作建议", "页面建议", "课件页面")
                : "";
            if (planFull.Length > 0)
            {
                outlinePrompt += "\n\n【本课教案原文（课件必须照着这份教案写，不是参考）】\n" + planFull +
                                 (planPages.Length > 0
                                     ? "\n\n【教案给出的课件页面建议（slides 的标题与顺序照它来）】\n" + planPages
                                     : "") +
                                 "\n要求：\n" +
                                 "- 环节名称、顺序与分钟数沿用教案；教学目标与重难点沿用教案。\n" +
                                 "- 教案里的例题、变式、练习、小问、参考答案都要在 slides 里有位置：不得删题、不得删小问、不得改数字与条件。\n" +
                                 "- 不要另编教案里没有的例题去替代；教案没提的知识点不要新增。\n" +
                                 "- 教案里的【设计意图】【教学反思】是写给老师的备课说明：不要变成页面，也不要写进任何块。\n" +
                                 "- 页面标题用知识点或题型；不要出现「学法指导 / 设计意图 / 注意事项 / 学习提示 / 知识拓展」这类页面。\n" +
                                 (planPages.Length > 0
                                     ? "- 页面按教案的「课件页面建议」排：标题、先后顺序与页数照它，不要自行改标题。\n" +
                                       "- 教案的某页题目多到一页放不下（如分层练习十几题），拆成 2–3 页，标题沿用原页名，题一道都不能删。\n" +
                                       "- 与上面通用规则（每环节页数范围、每页内容）冲突时，以教案和它的页面建议为准。\n"
                                     : "") +
                                 "只输出 JSON。";
                var planTitle = _linkedPlan?.Title ?? "";
                if (planTitle.Length == 0) planTitle = _sourceDocTitle;
                Step($"已带入教案《{planTitle}》原文 {planFull.Length} 字" +
                     (planPages.Length > 0 ? $"（含页面建议 {planPages.Length} 字）" : ""));
            }
            else if (planBrief.Length > 0)
            {
                outlinePrompt += "\n\n【本课已有教案，必须遵循】\n" + planBrief +
                                 "\n要求：环节名称、顺序与分钟数沿用教案；教学目标与重难点沿用教案；" +
                                 "例题、练习与作业难度要和教案一致，不要新增教案没提过的知识点。\n只输出 JSON。";
                Step($"已带入教案《{_linkedPlan?.Title}》摘要");
            }
            else
            {
                Step("没有找到同课教案，按课题独立设计");
            }
            // 网络资料单独拼：重试时去掉它，减少模型要「想」的东西
            var researchSection = "";
            if (ResearchCheck.IsChecked == true)
            {
                StatusText.Text = $"正在联网检索「{topic}」的教学设计参考…";
                var research = await WebResearch.SearchLessonAsync(grade, subject, topic, _cts.Token);
                if (research.Brief.Length > 0)
                {
                    var brief = research.Brief.Length > 4000 ? research.Brief[..4000] + "…" : research.Brief;
                    researchSection = "\n\n【网络参考资料（只借鉴环节结构、题型与易错点，不要照抄；" +
                                      "与教材、课标或老师要求冲突时，以教材和老师要求为准）】\n" + brief;
                    Step($"联网检索：找到 {research.Found} 份，已参考 {research.Used} 份");
                }
                else
                {
                    var reason = research.Error.Length > 60 ? research.Error[..60] + "…" : research.Error;
                    Step("联网参考未成功，按教材生成：" + reason);
                }
            }
            // 提纲本身不大：默认不发送 max_tokens，交给模型 / 厂商默认上限（用户也可在设置里明确填写）
            var outlineMax = maxOut;
            var (text, error) = await LlmClient.ChatAsync(
                outlinePrompt + textbookSection + researchSection, model, _cts.Token, endpoint, system, outlineMax, OnUsage, completeOutput: true);
            var lesson = text is null ? null : ParseOutline(text, out error);
            if (lesson is null)
            {
                // 重试不再带网络资料：模型要处理的东西越少，思考越短、越容易写出正文
                // 有原稿时不能靠“压缩”换完整：环节可以减少，但条目一条都不能丢
                var retry = sourceItems.Count > 0
                    ? outlinePrompt + "\n\n上次输出无法解析或没写完。这次从简：3 个环节即可，环节内页数不限，" +
                      "但原稿条目清单里的每一条都要照旧认领进 cover，一条都不能漏；直接输出完整 JSON，不要展开思考。"
                    : outlinePrompt + "\n\n上次输出无法解析或没写完。请从简重写：3 个环节、每环节 1-2 页，" +
                      "直接输出完整 JSON，不要展开思考。";
                StatusText.Text = sourceItems.Count > 0
                    ? "课堂结构没写完整，正在减少环节后重试…"
                    : "课堂结构没写完整，正在压缩后重试…";
                Step(sourceItems.Count > 0 ? "提纲没写完整，减少环节后重试（原稿条目照旧全保留）" : "提纲没写完整，压缩后重试");
                (text, error) = await LlmClient.ChatAsync(retry, model, _cts.Token, endpoint, system,
                    outlineMax, OnUsage, completeOutput: true, enableThinking: true);
                lesson = text is null ? null : ParseOutline(text, out error);
            }
            if (lesson is null)
            {
                FinishSteps();
                ShowParseFailure("课堂结构", text, error);
                return;
            }
            Step($"课堂结构已定：{lesson.Cycles.Count} 个环节");
            if (sourceItems.Count > 0)
                Step($"原稿条目：{sourceItems.Count} 条，写完后整课核对");

            // 第 1.5 步：页级规划（P2）。先排「每页的课堂动作」，正文生成时按它写。
            // 规划失败不阻断：后面 DeckPlan.FillCycle 会按内容自动补齐页型与学生动作。
            var pagePlans = new Dictionary<int, List<DeckPlan.PagePlan>>();
            var plannedByFile = false;
            if (lesson.Cycles.Count > 0)
            {
                // 优先用导入的页级规划（老师 / 灵犀已经排好页），不再花一次调用去规划
                if (_planDocText.Length == 0 && _planDocPath.Length > 0)
                {
                    try { _planDocText = File.ReadAllText(_planDocPath); }
                    catch (Exception ex)
                    {
                        Step("导入的页级规划读取失败，改用自动规划：" + ex.GetBaseException().Message);
                    }
                }
                if (_planDocText.Length > 0)
                {
                    pagePlans = DeckPlan.ParseDoc(_planDocText, lesson.Cycles.Select(c => c.Label).ToList());
                    plannedByFile = pagePlans.Count > 0;
                    var from = _planDocPath.Length > 0 ? Path.GetFileName(_planDocPath) : "剪贴板";
                    Step(plannedByFile
                        ? $"已导入页级规划（{from}）：{pagePlans.Values.Sum(p => p.Count)} 页（{pagePlans.Count}/{lesson.Cycles.Count} 环节）"
                        : $"导入的页级规划解析不出页面，改用自动规划：{from}");
                }
                if (!plannedByFile)
                {
                    StatusText.Text = "正在排每一页的课堂动作…";
                    var planPrompt = BuildPagePlanPrompt(lesson, methodSpec,
                        planFull.Length > 0 || sourceBrief.Length > 0);
                    var (planText, planErr) = await LlmClient.ChatAsync(
                        planPrompt, model, _cts.Token, endpoint, system, maxOut, OnUsage, completeOutput: true);
                    pagePlans = DeckPlan.Parse(planText, lesson.Cycles.Count);
                    Step(pagePlans.Count > 0
                        ? $"页面动作已规划：{pagePlans.Values.Sum(p => p.Count)} 页（{pagePlans.Count}/{lesson.Cycles.Count} 环节）"
                        : "页面动作规划未成功，按内容自动补齐：" + planErr);
                }
            }

            // 有了环节数就能估总工作量：提纲已完成，剩下每环节 1 次；开了自检再算一次复查
            _genExpectedCalls = (detected ? 1 : 0) + (plannedByFile ? 1 : 2) + lesson.Cycles.Count * (selfCheck ? 2 : 1);
            Progress.IsIndeterminate = false;

            // 第 2 步：逐环节写页面。一次只写 1-3 页，公式再多也不会撞上单次输出上限
            var total = lesson.Cycles.Count;
            for (var ci = 0; ci < total; ci++)
            {
                var cycle = lesson.Cycles[ci];
                var label = cycle.Label.Length > 0 ? cycle.Label : $"第 {ci + 1} 环节";
                StatusText.Text = $"正在写第 {ci + 1}/{total} 个环节「{label}」…";
                // 本环节对应的教案原文：例题、变式、练习与参考答案照它写，不要另编同型题
                var planMaterial = planFull.Length > 0
                    ? LessonPlanSource.ForCycle(planFull, ci, total, cycle.Label)
                    : "";
                // 教案里的题：写完逐条核对，漏的补页（只用环节正文，不含附加的参考答案，免得把答案当题核对）
                var planBody = planFull.Length > 0
                    ? LessonPlanSource.PhaseBody(planFull, ci, total, cycle.Label)
                    : "";
                var planItems = planBody.Length > 0
                    ? LessonSourceDoc.ExtractItems(planBody).Where(IsLikelyQuestion).ToList()
                    : new List<LessonSourceDoc.SourceItem>();
                // 本环节的页级规划：标题 / 页型 / 学生做 / 分钟，喂给正文生成
                pagePlans.TryGetValue(ci, out var cyclePlan);
                var actionPlan = cyclePlan is null
                    ? ""
                    : string.Join("\n", cyclePlan.Select((p, pi) =>
                        $"{pi + 1}. {p.Title}｜{p.Type}｜{p.Do}｜{p.Minutes:0.#} 分钟" +
                        (p.Core ? "｜核心" : "") + (p.Cut > 0 ? $"｜删减 {p.Cut}" : "")));
                var prompt = BuildCyclePrompt(lesson, cycle, ci, total, withChecks,
                    methodSpec, sourceBrief, _textbookBrief, planMaterial, actionPlan);
                var (cycleText, cycleError) = await LlmClient.ChatAsync(
                    prompt, model, _cts.Token, endpoint, system, maxOut, OnUsage, completeOutput: true);
                var slides = cycleText is null ? null : ParseCycleSlides(cycleText, out cycleError);
                // 只有「输出真的被截断」才逐页补写；页数比提纲少但 JSON 完整，说明模型把内容合并到
                // 更少的页里（允许），不再硬补一页——补出来的那页往往是重复内容，白等一轮
                var truncated = cycleText is not null &&
                                ExtractJson(cycleText) is { } cycleJson && !JsonRepair.IsBalanced(cycleJson);
                var planned = cycle.Slides.Count;
                slides ??= [];
                // 关思考是为了快；真写不出来时开一次思考再试（质量兜底），再不行才退回逐页写
                if (slides.Count == 0)
                {
                    Step($"「{label}」第一次没写出页面，开着思考再试一次");
                    var (retryText, retryErr) = await LlmClient.ChatAsync(
                        prompt, model, _cts.Token, endpoint, system, maxOut, OnUsage,
                        completeOutput: true, enableThinking: true);
                    if (retryText is not null && ParseCycleSlides(retryText, out retryErr) is { Count: > 0 } retried)
                    {
                        slides = retried;
                        truncated = ExtractJson(retryText) is { } rj && !JsonRepair.IsBalanced(rj);
                    }
                }
                if (planned > 0 && slides.Count > planned) slides = slides.Take(planned).ToList();
                if (slides.Count == 0 || (truncated && slides.Count < planned))
                {
                    StatusText.Text = slides.Count == 0
                        ? $"「{label}」没写完整，改为逐页写（不删内容）…"
                        : $"「{label}」只写到 {slides.Count}/{planned} 页，正在补写剩下的…";
                    Step($"「{label}」{slides.Count}/{Math.Max(planned, slides.Count)} 页，缺的逐页补写");
                    var need = planned > 0 ? planned : 2;
                    for (var pi = slides.Count; pi < need; pi++)
                    {
                        var pagePrompt = BuildCyclePagePrompt(lesson, cycle, ci, total, pi,
                            withChecks, methodSpec, sourceBrief, _textbookBrief, planMaterial);
                        var (oneText, oneErr) = await LlmClient.ChatAsync(
                            pagePrompt, model, _cts.Token, endpoint, system, maxOut, OnUsage, completeOutput: true);
                        var one = oneText is null ? null : ParseCycleSlides(oneText, out oneErr);
                        if (one is { Count: > 0 })
                        {
                            slides.Add(one[0]);
                        }
                        else
                        {
                            Step($"第 {pi + 1} 页没写出来：{oneErr}");
                            break;
                        }
                    }
                }
                if (slides.Count == 0)
                {
                    FinishSteps();
                    ShowParseFailure($"第 {ci + 1} 个环节「{label}」", cycleText, cycleError);
                    return;
                }
                // 有原稿 / 有教案时允许更多页：内容完整比页数整齐重要
                var pageCap = sourceBrief.Length > 0 || planFull.Length > 0 ? 8 : 4;
                // 页级规划给了页数：允许因补漏题多出 2 页，但不让补页把一节课撑成 30 页
                var cyclePlanCount = cyclePlan?.Count ?? 0;
                var cycleCap = cyclePlanCount > 0
                    ? Math.Min(pageCap, Math.Max(cyclePlanCount, 2) + 2)
                    : pageCap;
                cycle.Slides = slides.Take(cycleCap).ToList();
                // 页级规划落地：按顺序把 type / do / 分钟 / 核心 / 删减顺序补到页上
                // （自动规划只补空字段；老师导入的规划以规划为准）
                DeckPlan.FillCycle(cycle, cyclePlan, ci == total - 1, trustPlan: plannedByFile);
                if (plannedByFile && cyclePlan is not null && cycle.Slides.Count > cyclePlan.Count)
                {
                    var dropped = cycle.Slides.Count - cyclePlan.Count;
                    cycle.Slides = cycle.Slides.Take(cyclePlan.Count).ToList();
                    Step($"「{label}」比规划多写 {dropped} 页，已按规划页数收齐");
                }
                Step($"第 {ci + 1}/{total} 环节「{label}」：{cycle.Slides.Count} 页");

                // 导入的页级规划是权威页表：模型写少了就按规划逐页补写，
                // 规划要求拖拽却没带 widget 的页，也要重写这一页；
                // 不再按「教案缺题」随意加页（那会把封面 / 目标 / 已有例题又写一遍）。
                if (plannedByFile && cyclePlan is not null)
                {
                    var todo = new List<int>();
                    for (var pi = cycle.Slides.Count; pi < cyclePlan.Count; pi++) todo.Add(pi);
                    if (todo.Count == 0)
                        for (var pi = 0; pi < cyclePlan.Count; pi++)
                            if (DeckPlan.NeedsWidget(cycle.Slides[pi], cyclePlan[pi].Type)) todo.Add(pi);
                    if (todo.Count > 0)
                    {
                        var shortfall = cyclePlan.Count - cycle.Slides.Count;
                        StatusText.Text = shortfall > 0
                            ? $"「{label}」按页级规划还差 {shortfall} 页，正在补写…"
                            : $"「{label}」有 {todo.Count} 页缺少规划要求的交互件，正在重写…";
                        Step(shortfall > 0
                            ? $"「{label}」规划 {cyclePlan.Count} 页，已写 {cycle.Slides.Count} 页，按规划补写"
                            : $"「{label}」按规划重写缺交互件的页：{string.Join("、", todo.Select(i => cyclePlan[i].Title))}");
                        foreach (var pi in todo)
                        {
                            var pp = cyclePlan[pi];
                            var isNew = pi >= cycle.Slides.Count;
                            if (isNew)
                                // 先放一个占位页，BuildCyclePagePrompt 才能按页码取到标题
                                cycle.Slides.Add(new WholeSlide
                                {
                                    Title = pp.Title, Type = pp.Type, Do = pp.Do,
                                    Minutes = pp.Minutes, Core = pp.Core, Cut = pp.Cut,
                                });
                            var pagePrompt = BuildCyclePagePrompt(lesson, cycle, ci, total, pi,
                                withChecks, methodSpec, sourceBrief, _textbookBrief, planMaterial, pp);
                            var (oneText, oneErr) = await LlmClient.ChatAsync(
                                pagePrompt, model, _cts.Token, endpoint, system, maxOut, OnUsage, completeOutput: true);
                            var one = oneText is null ? null : ParseCycleSlides(oneText, out oneErr);
                            if (one is not { Count: > 0 })
                            {
                                if (isNew) cycle.Slides.RemoveAt(pi);
                                Step($"「{label}」第 {pi + 1} 页（{pp.Title}）没写出来：{oneErr}");
                                continue;
                            }
                            var filled = one[0];
                            if (string.IsNullOrWhiteSpace(filled.Title)) filled.Title = pp.Title;
                            if (pp.Type.Length > 0) filled.Type = pp.Type;   // 规划页型优先
                            if (pp.Do.Length > 0) filled.Do = pp.Do;
                            if (pp.Minutes > 0) filled.Minutes = pp.Minutes;
                            filled.Core = pp.Core || filled.Core;
                            if (pp.Cut > 0) filled.Cut = pp.Cut;
                            cycle.Slides[pi] = filled;
                            Step($"「{label}」按规划{(isNew ? "补" : "重写")}第 {pi + 1} 页：{pp.Title}");
                        }
                    }
                    DeckPlan.FillCycle(cycle, cyclePlan, ci == total - 1, trustPlan: true);
                }

                // 自检：机器先查结构，再请模型以教研员身份查逻辑
                if (selfCheck && cycle.Slides.Any(s => (s.Blocks ?? []).Any(b => b.Type == "problem")))
                {
                    var issues = ValidateCycle(cycle);
                    StatusText.Text = $"正在复查「{label}」的图形与解题逻辑…";
                    var (reviewText, _) = await LlmClient.ChatAsync(
                        BuildReviewPrompt(cycle, issues, planMaterial.Length > 0), model, _cts.Token, endpoint, system, maxOut, OnUsage);
                    var fixedSlides = reviewText is null ? null : ParseCycleSlides(reviewText, out _);
                    // 页数必须一致，否则宁可保留原稿，避免整套页面规划被打乱
                    if (fixedSlides is { Count: > 0 } && fixedSlides.Count == cycle.Slides.Count)
                    {
                        // 防退化：自检只准改错，不准把页改薄。公式/表格被改没、或信息量明显下降，就保留原稿。
                        var kept = 0;
                        for (var pi = 0; pi < fixedSlides.Count; pi++)
                        {
                            var before = cycle.Slides[pi];
                            var after = fixedSlides[pi];
                            if ((HasRichBlock(before) && !HasRichBlock(after)) ||
                                SlideWeight(after) < SlideWeight(before) * 0.92)
                            {
                                fixedSlides[pi] = before;
                                kept++;
                            }
                        }
                        cycle.Slides = fixedSlides;
                        if (kept > 0) StatusText.Text = $"「{label}」已复查，其中 {kept} 页改写后变薄，保留原稿";
                        Step($"「{label}」复查完成" + (kept > 0 ? $"，保留 {kept} 页原稿" : ""));
                    }
                    else
                    {
                        Step($"「{label}」复查未通过，保留原稿");
                    }
                }
                // 教案条目核对：教案里本环节的题，课件没写到的补页放回来（最多补 3 页）
                // 模型很容易在一页里只写前两题（14 道分层练习只剩 2 道），这一步是硬保险。
                // 最后一个环节多是「小结 / 作业」的结构性内容，不按题目核对，免得补出重复页。
                // 导入页级规划时不补：老师已经指定了页表，硬补只会把封面 / 目标 / 已有例题再写一遍。
                if (plannedByFile)
                {
                    var grams0 = LessonSourceDoc.Bigrams(LessonText(cycle.Slides));
                    var miss0 = planItems.Where(it => !LessonSourceDoc.Covers(grams0, it))
                        .Select(it => it.Key).ToList();
                    if (miss0.Count > 0)
                        Step($"「{label}」教案可能缺 {miss0.Count} 条（{string.Join("、", miss0.Take(4))}）；" +
                             "已按导入的页级规划写，不再自动补页");
                }
                else
                for (var guard = 0; guard < 3 && planItems.Count > 0 && ci < total - 1; guard++)
                {
                    var grams = LessonSourceDoc.Bigrams(LessonText(cycle.Slides));
                    var missing = planItems.Where(it => !LessonSourceDoc.Covers(grams, it)).ToList();
                    // 教案里「（1）（2）…」成组对象（如 8 个式子）：课件里写的个数明显少于教案，就补一页
                    var inlineGroup = LessonPlanSource.InlineGroup(planBody);
                    if (inlineGroup.Length > 0)
                    {
                        var planTags = LessonPlanSource.CountTags(inlineGroup);
                        var slideTags = LessonPlanSource.CountTags(LessonText(cycle.Slides));
                        if (planTags >= 3 && slideTags * 5 < planTags * 4)
                            missing.Add(new LessonSourceDoc.SourceItem
                            {
                                Key = "成组对象",
                                Text = inlineGroup,
                                Grams = LessonSourceDoc.Bigrams(inlineGroup),
                            });
                    }
                    if (missing.Count == 0 || cycle.Slides.Count >= cycleCap) break;
                    StatusText.Text = $"「{label}」有 {missing.Count} 条教案内容没写进去，正在补页…";
                    Step($"「{label}」教案缺 {missing.Count} 条：" +
                         string.Join("、", missing.Take(6).Select(m => m.Key)));
                    var coverPrompt = BuildCoverPagePrompt(lesson, cycle, ci, total, missing,
                        methodSpec, _textbookBrief, planMaterial);
                    var (coverText, coverErr) = await LlmClient.ChatAsync(
                        coverPrompt, model, _cts.Token, endpoint, system, maxOut, OnUsage, completeOutput: true);
                    var coverSlides = coverText is null ? null : ParseCycleSlides(coverText, out coverErr);
                    if (coverSlides is not { Count: > 0 })
                    {
                        Step($"「{label}」补页没成功：{coverErr}");
                        break;
                    }
                    if (IsDuplicateSlide(cycle, coverSlides[0]))
                    {
                        Step($"「{label}」补页与已有页重复，已跳过");
                        break;
                    }
                    var room = Math.Max(0, cycleCap - cycle.Slides.Count);
                    var added = coverSlides.Take(Math.Min(2, room)).ToList();
                    foreach (var cs in added) cycle.Slides.Add(cs);
                    Step($"「{label}」已补 {added.Count} 页，放回教案内容");
                }
                // 补页之后再过一遍：新页也要有页型 / 学生做 / 交互件
                DeckPlan.FillCycle(cycle, cyclePlan, ci == total - 1, trustPlan: plannedByFile);
            }

            lesson.Cycles.RemoveAll(c => c.Slides.Count == 0);
            if (lesson.Cycles.Count == 0)
            {
                FinishSteps();
                StatusText.Text = "生成的内容没有可用的页面，请换一个文本模型重试。";
                return;
            }

            // 原稿总核对：整课写完后，逐条确认原稿条目都在（缺的写进步骤，老师一眼能看到）
            if (sourceItems.Count > 0)
            {
                var all = LessonSourceDoc.Bigrams(LessonText(lesson.Cycles.SelectMany(c => c.Slides)));
                var lost = sourceItems.Where(it => !LessonSourceDoc.Covers(all, it)).Select(it => it.Key).ToList();
                Step(lost.Count == 0
                    ? $"原稿核对：{sourceItems.Count} 条全部写进课件"
                    : $"原稿核对：{sourceItems.Count - lost.Count}/{sourceItems.Count} 条已写入；可能缺 {string.Join("、", lost)}");
            }

            // 课型验收：概念课有反例、法则课有错例纠正、证明课分离条件与结论、建模课有验和答……
            // 只提示不阻断（老师可能故意省略某一环），提示写进步骤，方便改判后重新生成
            if (methodSpec is not null)
            {
                var typeIssues = LessonTypeCatalog.Validate(lesson, methodSpec);
                Step(typeIssues.Count == 0
                    ? $"课型验收：通过（{methodSpec.Name}）"
                    : $"课型验收：{methodSpec.Name} 缺 {string.Join("、", typeIssues)}");
            }

            Normalize(lesson, grade, subject, duration, topic);
            // 页级硬校验（§7.2）放在 Normalize 之后：补出来的定义页、被整理过的块也一起校验
            DeckPlan.DeriveAll(lesson);
            var deckIssues = DeckPlan.Check(lesson);
            Step(deckIssues.Count == 0
                ? "页级校验：通过（无死页 · 题面完整 · 步骤时间线已编）"
                : "页级校验：" + string.Join("；", deckIssues));
            var deckSlides = lesson.Cycles.SelectMany(c => c.Slides).ToList();
            var actionPages = deckSlides.Count(s =>
                s.Type is "predict" or "drag-sort" or "practice" or "layered");
            var actionPct = deckSlides.Count == 0 ? 0 : actionPages * 100 / deckSlides.Count;
            Step($"课堂动作：{actionPages}/{deckSlides.Count} 页要学生动手或动口（{actionPct}%，目标 ≥ 60%）");
            _genWatch.Stop();
            if (methodSpec is not null) lesson.LessonType = lessonType + " · " + methodSpec.Name;
            var tags = CurrentTags();
            var gen = BuildGenInfo(topic, requirements, withChecks, progressiveUsed,
                selfCheck, methodSpec?.Name ?? "", _sourceDocPath.Length > 0 ? Path.GetFileName(_sourceDocPath) : "",
                _planDocPath.Length > 0 ? Path.GetFileName(_planDocPath) : (_planDocText.Length > 0 ? "剪贴板" : ""));
            var path = await SaveLesson(lesson, tags, gen);
            _lastPath = path;
            _lastTags = tags;
            Step("已保存：" + Path.GetFileName(path));
            FinishSteps();

            StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x93, 0xA1, 0xB8));
            ResultPanel.Visibility = Visibility.Visible;
            ResultTitle.Text = lesson.Title;
            var pageCount = lesson.Cycles.Sum(c => c.Slides.Count);
            ResultMeta.Text = $"{lesson.Grade} · {lesson.Subject} · {lesson.Cycles.Count} 个环节 · {pageCount} 页 · " + GenSummary();
            ResultSummary.Text = "已生成。可按“播放这份课件”进入课堂。";
            StatusText.Text = _lastSavedReused
                ? $"库里已有完全相同的内容，直接复用：{Path.GetFileName(path)}（没有新建副本）"
                : $"已生成并保存：{Path.GetFileName(path)}，可先预览、共享，再进课堂";
            LoadLibrary();
            SelectLesson(path);
            OpenPlayer(path);
        }
        catch (OperationCanceledException)
        {
            FinishSteps();
            StatusText.Text = "生成已取消或超时。可以重试，或把要求写得更短一些。";
        }
        catch (Exception ex)
        {
            FinishSteps();
            StatusText.Text = "生成失败：" + ex.GetBaseException().Message;
        }
        finally
        {
            _busy = false;
            GenerateButton.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
            _genTimer.Stop();
            _genWatch.Stop();
            ElapsedText.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 规格装配：导入的 lesson.yaml 就是源码，页数 / 页型 / 题干 / 答案 / 拖拽卡全部原样装配，
    /// 一次模型都不调用。返回 false 表示这份规划不能直接装配（没导入 / 不是 YAML / 没有页），
    /// 调用方可以退回模型生成。
    /// </summary>
    /// <summary>「模型写规格」提示词：任务 + 老师要求/教案 + 契约包（guide+schema+示例，单源随升级变）。</summary>
    internal static string BuildSpecPrompt(string grade, string subject, int duration, string topic,
        string lessonType, string requirements, string sourcePlan)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"任务：为「{topic}」写一份完整 lesson.yaml（{grade} · {subject} · {lessonType} · {duration} 分钟）。");
        sb.AppendLine("要求：页型/元素/字段一律按下面契约；题干＝条件+明确问句+答案；reveals＝规范解答（解：开头、一行一步、末条结论）；");
        sb.AppendLine("几何/函数/数轴课至少 1–2 页 geo；角随滑块变的页用 widget slider + orbit；分钟合计≈课时；每环节至少 1 页 core。");
        sb.AppendLine("范围与顺序：只讲本课题（本节）内容，不得提前引入后续小节的知识点；新授课按「情境导入 → 探究新知（先概念/定义）→ 例题精讲 → 当堂练习 → 小结作业」组织，例题放在对应概念讲解之后。");
        sb.AppendLine("版面控制：每页 reveals 最多 3 条、每条不超过 40 字；题干与答案精炼，避免 4 条以上长解答在最小缩放（0.76）下纵向溢出。");
        sb.AppendLine("定义卡规则：type: define 的黄色框只放教材原话的定义 / 法则 / 结论（陈述句，数学定义不得改写、不得自编）；提问 / 辨析 / 练习用 predict / practice / demo 页，不要用 define；提示 / 方法 / 情境 / 类比等重点框写 boxCaption（提示 / 方法 / 情境 / 类比…），不要沿用「定义」标题。");
        if (requirements.Length > 0) sb.AppendLine("老师要求：" + requirements);
        if (sourcePlan.Length > 0)
        {
            var src = sourcePlan.Length > 12000 ? sourcePlan[..12000] + "…" : sourcePlan;
            sb.AppendLine("教案原文（内容以它为准，题不能漏）：");
            sb.AppendLine(src);
        }
        sb.AppendLine();
        sb.AppendLine(ContractPack.SpecContext());
        sb.AppendLine();
        sb.AppendLine("只输出 lesson.yaml 本体（meta + slides），不要代码围栏、不要解释。");
        return sb.ToString();
    }

    private static string StripYamlFences(string t)
    {
        var s = t.Trim();
        if (!s.StartsWith("```")) return s;
        var nl = s.IndexOf('\n');
        if (nl > 0) s = s[(nl + 1)..];
        var end = s.LastIndexOf("```", StringComparison.Ordinal);
        if (end >= 0) s = s[..end];
        return s.Trim();
    }

    /// <summary>
    /// 不依赖灵犀的路：内置模型按契约写 lesson.yaml → 双闸校验 → 报错喂回修复（≤3 轮）→ 0 调用装配。
    /// 校验不过绝不装配（宁可停下报错，也不把坏规格存成课件）。
    /// </summary>
    private async void SpecWriteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var choice = ModelBox.SelectedItem as ModelChoice;
        if (choice is null) { StatusText.Text = "没有可用模型：请先在 Nova 设置里添加模型端点。"; return; }
        var topic = TopicBox.Text.Trim();
        if (topic.Length == 0) { StatusText.Text = "先填写课题，例如“一元一次方程的移项”。"; TopicBox.Focus(); return; }
        var grade = ComboText(GradeBox);
        var subject = ComboText(SubjectBox);
        var lessonType = ComboText(TypeBox);
        var duration = int.TryParse(DurationBox.Text.Trim(), out var d) && d >= 20 && d <= 120 ? d : 45;
        var requirements = RequirementBox.Text.Trim();
        var model = ModelNameBox.Text.Trim();
        if (model.Length == 0) model = InferModel(choice.BaseUrl, choice.Model);
        if (model.Length == 0) { StatusText.Text = "请填写模型名（例如 deepseek-chat）。"; ModelNameBox.Focus(); return; }
        var endpoint = new LlmEndpoint { Name = choice.Label, BaseUrl = choice.BaseUrl, Model = model };

        _busy = true;
        GenerateButton.IsEnabled = false;
        SpecWriteButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        _cts?.Cancel();
        _cts = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        _genModel = model;
        _genEndpoint = endpoint.BaseUrl;
        _genStartedAt = DateTime.Now;
        _genCalls = 0;
        _genPromptTokens = 0;
        _genCompletionTokens = 0;
        _genUsageReported = false;
        _genWatch.Restart();
        _stepLines.Clear();
        StepLog.Visibility = Visibility.Collapsed;
        void Usage(LlmUsage u)
        {
            _genCalls++;
            if (u.TotalTokens <= 0) return;
            _genPromptTokens += u.PromptTokens;
            _genCompletionTokens += u.CompletionTokens;
            _genUsageReported = true;
        }
        try
        {
            Step($"模型写规格：{grade}{subject} · {lessonType} · {duration} 分钟（契约 v{ContractPack.ContractVersion}）");
            var source = _sourceDocIsPlan ? "" : _sourceDocText;
            var prompt = BuildSpecPrompt(grade, subject, duration, topic, lessonType, requirements, source);
            const string system = "你是 Nova 课件规格作者。只输出 lesson.yaml 本体，不要代码围栏、不要解释。";
            string? yaml = null;
            var errs = new List<string>();
            for (var round = 1; round <= 3; round++)
            {
                var (text, error) = await LlmClient.ChatAsync(prompt, model, _cts.Token, endpoint, system,
                    AppSettings.NormalizeMaxOutputTokens(AppSettings.LlmMaxOutputTokens), Usage, completeOutput: true);
                if (text is null) { Step("模型调用失败：" + error); errs = new List<string> { "模型调用失败：" + error }; break; }
                yaml = StripYamlFences(text);
                errs = ContractPack.ValidateYaml(yaml);
                Step($"第 {round} 轮双闸校验：{(errs.Count == 0 ? "通过" : errs.Count + " 条报错")}");
                if (errs.Count == 0) break;
                foreach (var x in errs.Take(6)) Step("校验：" + x);
                if (round < 3) prompt = ContractPack.RepairPrompt(yaml, errs);
            }
            if (yaml is null || errs.Count > 0)
            {
                FinishSteps();
                StatusText.Text = $"模型写规格未通过校验（{errs.Count} 条），未装配、未保存。报错见步骤日志。";
                return;
            }
            _planDocPath = "";
            _planDocText = yaml;
            AssembleCheck.IsChecked = true;
            PlanDocHint.Text = $"模型写规格（契约 v{ContractPack.ContractVersion}）";
            PlanDocClear.Visibility = Visibility.Visible;
            SyncTopicFromPlan(yaml);
            var calls = _genCalls;
            Step("双闸通过，按规格装配（0 次额外调用）");
            await AssembleFromPlanAsync(grade, subject, duration, TopicBox.Text.Trim(), requirements, lessonType);
            _genCalls = calls;
            _genModel = model + "（模型写规格）";
        }
        finally
        {
            _busy = false;
            GenerateButton.IsEnabled = true;
            SpecWriteButton.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    // ── 修订闭环（P2）：老师意见 → 模型改 → 双闸 → diff → 接受才装配；会话可续可回退 ──
    private string _revSeedPath = "";
    private List<DeckRevision> _revs = [];
    private string _revPending = "";
    private string _revBase = "";
    private WholeLesson? _lastLesson;

    private void RevLoadSelected_Click(object sender, RoutedEventArgs e)
    {
        if (LessonList.SelectedItem is not CoursewareItem it) { RevDiffText.Text = "先在上方列表选中一份课件。"; return; }
        LoadForRevision(it.Path);
    }

    private void RevLoadFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "整课课件|*.html|所有文件|*.*" };
        if (dlg.ShowDialog() == true) LoadForRevision(dlg.FileName);
    }

    private bool _revModelSync;
    private void SyncRevModelBoxes()
    {
        _revModelSync = true;
        try
        {
            RevModelBox.ItemsSource = ModelBox.ItemsSource;
            RevModelBox.SelectedItem = ModelBox.SelectedItem;
            RevModelName.Text = ModelNameBox.Text;
        }
        finally { _revModelSync = false; }
    }
    private void RevModelBox_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_revModelSync) return;
        _revModelSync = true;
        try { ModelBox.SelectedItem = RevModelBox.SelectedItem; } finally { _revModelSync = false; }
    }
    private void ModelBox_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_revModelSync) return;
        _revModelSync = true;
        try
        {
            RevModelBox.ItemsSource = ModelBox.ItemsSource;
            RevModelBox.SelectedItem = ModelBox.SelectedItem;
        }
        finally { _revModelSync = false; }
    }
    private void RevModelName_Changed(object sender, TextChangedEventArgs e)
    {
        if (_revModelSync) return;
        _revModelSync = true;
        try { ModelNameBox.Text = RevModelName.Text; } finally { _revModelSync = false; }
    }
    private void ModelNameBox_Changed(object sender, TextChangedEventArgs e)
    {
        if (_revModelSync) return;
        _revModelSync = true;
        try { RevModelName.Text = ModelNameBox.Text; } finally { _revModelSync = false; }
    }

    private void RevToggle_Click(object sender, RoutedEventArgs e)
    {
        var open = RevToggle.IsChecked == true;
        RevPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        RevToggle.Content = open ? "修订（模型改到满意）▴" : "修订（模型改到满意）▾";
        if (open && _revs.Count == 0)
        {
            _revs = DeckRevisions.Load(TopicBox.Text.Trim());
            RefreshRevHistory();
        }
    }

    private string CurrentYaml()
    {
        if (_planDocText.Trim().Length > 0) return _planDocText;
        if (_planDocPath.Length > 0) { try { return File.ReadAllText(_planDocPath); } catch { } }
        return _lastLesson is not null ? DeckYaml.Write(_lastLesson) : "";
    }

    private void RefreshRevHistory()
    {
        RevHistory.Items.Clear();
        foreach (var r in _revs.TakeLast(12))
            RevHistory.Items.Add($"v{r.Version} {(r.Accepted ? "✓" : "…")} {r.Instruction} | {r.Diff.Split('\n')[0]} | {(r.Errors.Count == 0 ? "双闸过" : r.Errors.Count + " 报错")}");
    }

    /// <summary>本轮改动逐行着色：+ 绿 / − 红 / 改 琥珀；0 改动也明确说出来，不让老师两眼一抹黑。</summary>
    private void ShowRevDiff(string diff, string note)
    {
        RevDiffText.Inlines.Clear();
        var lines = diff.Replace("\r", "").Split('\n');
        var summary = (Brush)FindResource("Theme.TextPrimary");
        var normal = (Brush)FindResource("Theme.TextSecondary");
        var add = new SolidColorBrush(Color.FromRgb(0x54, 0xB8, 0x6E));
        var del = (Brush)FindResource("Theme.Danger");
        var mod = new SolidColorBrush(Color.FromRgb(0xD9, 0x9A, 0x2B));
        var zero = lines.Length > 0 && lines[0].StartsWith("+0 −0 改0");
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var fg = i == 0 ? summary
                : line.StartsWith("+") ? add
                : line.StartsWith("−") ? del
                : line.StartsWith("改") ? mod
                : normal;
            RevDiffText.Inlines.Add(new Run((i > 0 ? "\n" : "") + line) { Foreground = fg });
        }
        if (zero)
            RevDiffText.Inlines.Add(new Run("\n模型这一轮没有改动任何页面（输出与当前课件逐页一致）。") { Foreground = mod });
        if (note.Length > 0)
            RevDiffText.Inlines.Add(new Run("\n" + note) { Foreground = (Brush)FindResource("Theme.TextMuted") });
    }

    private async void RevApply_Click(object sender, RoutedEventArgs e)
    {
        var instruction = RevInput.Text.Trim();
        if (instruction.Length == 0) { RevDiffText.Text = "先写修改意见，例如「第 3 页改成拖拽分类」。"; return; }
        await RevTurnAsync(instruction, autoAccept: false);
    }

    private async void RevPolish_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var choice = ModelBox.SelectedItem as ModelChoice;
        if (choice is null) { RevDiffText.Text = "没有可用模型：请先在设置里添加端点。"; return; }
        for (var round = 1; round <= 4; round++)
        {
            var yaml = CurrentYaml();
            var lesson = DeckPlan.BuildLessonFromYaml(yaml, TopicBox.Text.Trim());
            if (lesson is null) { RevDiffText.Text = "当前课件转不回 yaml，无法打磨。"; return; }
            var issues = DeckPlan.Check(lesson, trustPlan: true)
                .Concat(DeckPlan.CognitiveWarnings(lesson))
                .Concat(DeckPlan.BudgetWarnings(lesson)).ToList();
            if (issues.Count == 0) { RevDiffText.Text = "已全绿：Check / 认知 / 版面 0 提示。"; return; }
            RevDiffText.Text = $"自动打磨第 {round} 轮：{issues.Count} 条提示待修…";
            var ok = await RevTurnAsync("自动打磨第 " + round + " 轮", autoAccept: true, polishIssues: issues);
            if (!ok) return;
        }
        RevDiffText.Text = "自动打磨 4 轮后仍有提示，见历史；可继续提意见或手动编辑。";
    }

    /// <summary>一轮修订：grounding=契约+当前yaml+意见+上轮报错；双闸不过自动修复≤2轮；产出待接受。</summary>
    private async Task<bool> RevTurnAsync(string instruction, bool autoAccept, List<string>? polishIssues = null)
    {
        if (_busy) return false;
        var choice = ModelBox.SelectedItem as ModelChoice;
        if (choice is null) { RevDiffText.Text = "没有可用模型。"; return false; }
        var baseYaml = CurrentYaml();
        if (baseYaml.Trim().Length == 0) { RevDiffText.Text = "先生成或导入一份课件，再修订。"; return false; }
        var model = ModelNameBox.Text.Trim();
        if (model.Length == 0) model = InferModel(choice.BaseUrl, choice.Model);
        if (model.Length == 0) { RevDiffText.Text = "请填写模型名。"; return false; }
        var endpoint = new LlmEndpoint { Name = choice.Label, BaseUrl = choice.BaseUrl, Model = model };
        RevDiffText.Text = polishIssues is not null
            ? "自动打磨中（" + model + "）…"
            : "模型修改中（" + model + "），完成后这里逐行显示改了什么…";
        _busy = true;
        GenerateButton.IsEnabled = false;
        SpecWriteButton.IsEnabled = false;
        RevApplyButton.IsEnabled = false;
        RevPolishButton.IsEnabled = false;
        RevAcceptButton.IsEnabled = false;
        try
        {
            var lastErrors = _revs.Count > 0 ? _revs[^1].Errors : new List<string>();
            // 普通修订走页面级：只让模型输出改动/新增/删除的页，未改页逐字保留（整份 8k tokens → 补丁 1–2k）。
            // 自动打磨暂时仍整份（提示可能横跨多页）；补丁解析失败/校验不过自动退回整份重写。
            var pageMode = polishIssues is null;
            var prompt = pageMode
                ? DeckRevisions.PageTurnPrompt(baseYaml, instruction, lastErrors)
                : DeckRevisions.AutoPolishPrompt(baseYaml, polishIssues!);
            const string system = "你是 Nova 课件修订助手。严格按用户要求的格式输出：页面级补丁只输出改动页，整份重写才输出完整 lesson.yaml；不要围栏、不要解释。";
            string? yaml = null;
            var errs = new List<string>();
            for (var round = 1; round <= 3; round++)
            {
                var reported = 0;
                var (text, error) = await LlmClient.ChatAsync(prompt, model, _cts?.Token ?? CancellationToken.None,
                    endpoint, system, AppSettings.NormalizeMaxOutputTokens(AppSettings.LlmMaxOutputTokens), null, completeOutput: true,
                    onProgress: n =>
                    {
                        if (n - reported < 400) return;
                        reported = n;
                        Dispatcher.BeginInvoke(() =>
                            RevDiffText.Text = pageMode
                                ? $"模型正在写改动的页… 已接收 {n:n0} 字（未改页面保持原样）"
                                : $"模型正在写完整份 lesson.yaml… 已接收 {n:n0} 字（约 {n / 3:n0} tokens）");
                    });
                _genCalls++;
                if (text is null) { errs = new List<string> { "模型调用失败：" + error }; break; }
                var reply = StripYamlFences(text);
                if (pageMode)
                {
                    var merged = DeckRevisions.MergePagePatch(baseYaml, reply, out var mergeErr);
                    if (merged is null)
                    {
                        RevDiffText.Text = "页面级补丁解析失败（" + mergeErr + "），改为整份重写…";
                        pageMode = false;
                        prompt = DeckRevisions.TurnPrompt(baseYaml, instruction, lastErrors);
                        continue;
                    }
                    yaml = merged;
                }
                else
                {
                    yaml = reply;
                }
                errs = ContractPack.ValidateYaml(yaml);
                if (errs.Count == 0) break;
                // 校验不过：修复轮改回整份（页面补丁无法表达跨页结构问题），保证能收敛
                pageMode = false;
                if (round < 3) prompt = ContractPack.RepairPrompt(yaml, errs);
            }
            var rev = new DeckRevision
            {
                Version = _revs.Count + 1,
                Instruction = instruction,
                Yaml = yaml ?? "",
                Errors = errs,
                Diff = yaml is null ? "（无产出）" : DeckRevisions.Diff(baseYaml, yaml),
                Accepted = false,
            };
            _revs.Add(rev);
            _revBase = baseYaml;
            DeckRevisions.Save(TopicBox.Text.Trim(), _revs);
            RefreshRevHistory();
            if (errs.Count > 0 || yaml is null)
            {
                RevDiffText.Text = "本轮未过双闸（" + errs.Count + " 条），未装配：\n" + string.Join("\n", errs.Take(6));
                return false;
            }
            if (autoAccept)
            {
                await AcceptRevisionAsync(rev);
                ShowRevDiff(rev.Diff, "（自动打磨已接受并装配）");
            }
            else
            {
                _revPending = yaml;
                RevAcceptButton.IsEnabled = true;
                ShowRevDiff(rev.Diff, "（点「接受本轮」才装配保存；不满意可继续提意见或回退）");
            }
            return true;
        }
        finally
        {
            _busy = false;
            GenerateButton.IsEnabled = true;
            SpecWriteButton.IsEnabled = true;
            RevApplyButton.IsEnabled = true;
            RevPolishButton.IsEnabled = true;
        }
    }

    private async void RevAccept_Click(object sender, RoutedEventArgs e)
    {
        var rev = _revs.LastOrDefault(r => !r.Accepted && r.Errors.Count == 0);
        if (rev is null) { RevDiffText.Text = "没有待接受的轮次。"; return; }
        await AcceptRevisionAsync(rev);
        ShowRevDiff(rev.Diff, "（已接受并装配保存）");
    }

    private async Task AcceptRevisionAsync(DeckRevision rev)
    {
        rev.Accepted = true;
        _revPending = "";
        RevAcceptButton.IsEnabled = false;
        _planDocPath = "";
        _planDocText = rev.Yaml;
        AssembleCheck.IsChecked = true;
        SyncTopicFromPlan(rev.Yaml);
        DeckRevisions.Save(TopicBox.Text.Trim(), _revs);
        RefreshRevHistory();
        var grade = ComboText(GradeBox);
        var subject = ComboText(SubjectBox);
        var lessonType = ComboText(TypeBox);
        var duration = int.TryParse(DurationBox.Text.Trim(), out var d) && d >= 20 && d <= 120 ? d : 45;
        await AssembleFromPlanAsync(grade, subject, duration, TopicBox.Text.Trim(), RequirementBox.Text.Trim(), lessonType);
    }

    private async void RevUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var accepted = _revs.Where(r => r.Accepted).ToList();
        var target = accepted.Count >= 2 ? accepted[^2].Yaml : _revBase;
        if (target.Trim().Length == 0) { RevDiffText.Text = "没有可回退的版本。"; return; }
        var rev = new DeckRevision
        {
            Version = _revs.Count + 1,
            Instruction = "回退到上一接受版",
            Yaml = target,
            Diff = DeckRevisions.Diff(CurrentYaml(), target),
            Accepted = true,
        };
        _revs.Add(rev);
        DeckRevisions.Save(TopicBox.Text.Trim(), _revs);
        RefreshRevHistory();
        _planDocPath = "";
        _planDocText = target;
        AssembleCheck.IsChecked = true;
        var grade = ComboText(GradeBox);
        var subject = ComboText(SubjectBox);
        var lessonType = ComboText(TypeBox);
        var duration = int.TryParse(DurationBox.Text.Trim(), out var d) && d >= 20 && d <= 120 ? d : 45;
        await AssembleFromPlanAsync(grade, subject, duration, TopicBox.Text.Trim(), RequirementBox.Text.Trim(), lessonType);
        ShowRevDiff(rev.Diff, "（已回退并装配）");
    }

    /// <summary>
    /// 修订后的 yaml 只有 embed.src（正文是装配期产物）：把上一版已内联的包间 HTML 按页标题接回来。
    /// 新页 / 改了标题的页按目录重新读，由 BuildLessonFromYaml 的 ResolveEmbeds 负责。
    /// </summary>
    private void RestoreEmbedHtml(WholeLesson lesson)
    {
        if (_lastLesson is null) return;
        var byTitle = _lastLesson.Cycles.SelectMany(c => c.Slides)
            .Where(x => x.Embed is { Html.Length: > 0 })
            .GroupBy(x => x.Title)
            .ToDictionary(g => g.Key, g => g.First().Embed!);
        if (byTitle.Count == 0) return;
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
        {
            if (s.Embed is null || s.Embed.Html.Length > 0) continue;
            if (byTitle.TryGetValue(s.Title, out var old)) s.Embed.Html = old.Html;
        }
    }

    private async Task<bool> AssembleFromPlanAsync(string grade, string subject, int duration,
        string topic, string requirements, string lessonType, bool openPlayer = true, CancellationToken ct = default)
    {
        var text = _planDocText;
        if (text.Length == 0 && _planDocPath.Length > 0)
        {
            try { text = File.ReadAllText(_planDocPath); }
            catch (Exception ex)
            {
                Step("读取规划失败：" + ex.GetBaseException().Message);
                return false;
            }
        }
        if (text.Trim().Length == 0)
        {
            Step("没有导入 lesson.yaml，无法按规格装配");
            return false;
        }
        // 未知键/类型/enum 在装配路径也告警（以前错键静默丢）；只提示不阻断，语义闸仍由 Check 报
        foreach (var se in ContractPack.ValidateStructure(text).Take(6))
            Step("规范结构提示（不阻断）：" + se);

        WholeLesson? lesson;
        try
        {
            // 修订接受后 _planDocPath 会清空，但资源仍按规格所在目录找（图片 / 包间）
            var planDir = _planDocPath.Length > 0 ? Path.GetDirectoryName(_planDocPath) ?? "" : _planAssetDir;
            lesson = DeckPlan.BuildLessonFromYaml(text, topic, planDir);
            // 从已经内联过的课件修订过来时，yaml 里只有 embed.src：把上一版正文按页标题接回来
            if (lesson is not null) RestoreEmbedHtml(lesson);
        }
        catch (Exception ex)
        {
            Step("解析 lesson.yaml 失败：" + ex.GetBaseException().Message);
            return false;
        }
        if (lesson is null || lesson.Cycles.Count == 0)
        {
            Step("lesson.yaml 里没读出可用的页面，无法按规格装配");
            return false;
        }
        _lastLesson = lesson;   // 修订闭环的 grounding：任何来源的课件都能转回 yaml 再改

        // 规格里的 meta.title 是权威：界面上的课题可能还留着上一节课（「重新生成」带进来的旧题），
        // 以规格为准——否则会存成旧课件的文件名，把原来的课件覆盖掉
        if (!string.Equals(lesson.Title, topic, StringComparison.Ordinal))
        {
            Step($"课题按规格改为「{lesson.Title}」");
            topic = lesson.Title;
            SetTopic(topic, "plan");
        }

        // 装配 = 0 次模型调用；生成环境里写清楚，事后一眼能看出这份课件没有经过模型
        _genModel = "规格装配（不调用模型）";
        _genEndpoint = "";
        _genCalls = 0;
        _genPromptTokens = 0;
        _genCompletionTokens = 0;
        _genUsageReported = false;
        _genExpectedCalls = 0;

        var pageTotal = lesson.Cycles.Sum(c => c.Slides.Count);
        var planName = _planDocPath.Length > 0 ? Path.GetFileName(_planDocPath) : "剪贴板";
        Step($"读入规格：{planName} · {lesson.Cycles.Count} 个环节 · {pageTotal} 页");

        Normalize(lesson, grade, subject, duration, topic);
        lesson.LessonType = lessonType;
        DeckPlan.DeriveAll(lesson);
        var issues = DeckPlan.Check(lesson, trustPlan: true);
        Step(issues.Count == 0
            ? "页级校验：通过（题干 / 答案 / 卡片均按规格落地）"
            : "页级校验：" + string.Join("；", issues));
        var budget = DeckPlan.BudgetWarnings(lesson);
        if (budget.Count > 0)
            Step($"版面预算：{budget.Count} 页可能放不下（{string.Join("、", budget.Take(4))}），建议拆页");
        var cognitive = DeckPlan.CognitiveWarnings(lesson);
        if (cognitive.Count > 0)
            Step($"认知提示：{cognitive.Count} 条（{string.Join("；", cognitive.Take(3))}）");

        // 记下这次装配实际读入的 lesson.yaml：SaveLesson 写进 sidecar，播放时据此发现外部 yaml 升级
        _planDocUsedPath = _planDocPath;
        _planDocUsedText = text;

        var slides = lesson.Cycles.SelectMany(c => c.Slides).ToList();
        var figs = slides.SelectMany(x => x.Figures).ToList();
        if (figs.Count > 0)
            Step($"插图：{figs.Count(f => f.Data.Length > 0)}/{figs.Count} 张已内嵌（课件仍是单文件）");
        var embeds = slides.Where(x => x.Embed is not null).Select(x => x.Embed!).ToList();
        if (embeds.Count > 0)
            Step($"外部教具：{embeds.Count(e => e.Html.Length > 0)}/{embeds.Count} 个已内联（课件仍是单文件）");
        var actionPages = slides.Count(s => s.Type is "predict" or "drag-sort" or "practice" or "layered");
        Step($"规格页型：{actionPages}/{slides.Count} 页要学生动手或动口");
        _genWatch.Stop();

        // 标签以规格 meta 优先（与批量导入同一条规则）：沿用工作台上下文会把上一节课的章节挂到这份课件上
        var tags = TagsForLesson(lesson, CurrentTags());
        var gen = BuildGenInfo(topic, requirements, false, false, false, "", planName);
        var path = await SaveLesson(lesson, tags, gen, ct: ct);
        _lastPath = path;
        _lastTags = tags;
        Step("已保存：" + Path.GetFileName(path));
        FinishSteps();

        StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x93, 0xA1, 0xB8));
        ResultPanel.Visibility = Visibility.Visible;
        ResultTitle.Text = lesson.Title;
        ResultMeta.Text = $"{lesson.Grade} · {lesson.Subject} · {lesson.Cycles.Count} 个环节 · {slides.Count} 页 · 规格装配（0 次模型调用）";
        ResultSummary.Text = "已按 lesson.yaml 装配完成，内容与规格逐字一致。可按“播放这份课件”进入课堂。";
        StatusText.Text = _lastSavedReused
            ? $"库里已有完全相同的内容，直接复用：{Path.GetFileName(path)}（没有新建副本）"
            : $"已按规格装配并保存：{Path.GetFileName(path)}";
        LoadLibrary();
        SelectLesson(path);
        if (_canvasMode) _ = ShowCanvasAsync(path);
        if (openPlayer) OpenPlayer(path);
        await Task.CompletedTask;
        return true;
    }

    private static string MathRule(string subject)
    {
        // 数学表达是数学老师用不用的第一道门槛：宁可少写一页，也不能把公式写成 x^2 这种纯文本
        return subject.Contains("数学") || subject.Contains("物理") || subject.Contains("化学")
            ? """
              数学表达（最重要）：
              - 一切式子都用 LaTeX：行内写 \( ... \)，独立成行的公式单独放一个段落（同样用 \( ... \) 包住，不要带 $ 或 \[ \]）。
              - 分数用 \frac{}{}，根号 \sqrt{}，上下标 a^{2}、a_{1}，角 \angle A，度 ^\circ，三角形 \triangle ABC。
              - 禁止写成 x^2、(x+1)/2、根号3 这类纯文本；题干、步骤、答案里的式子同样要 LaTeX。
              - 几何图形用 geo 块，不要用文字描述代替必须的图。
              """
            : "式子按学科惯例书写；确实需要公式时同样用行内 \\( ... \\)。";
    }

    /// <summary>第 1 步：只出提纲。输出小，不会被模型单次上限截断。</summary>
    internal static string BuildOutlinePrompt(string grade, string subject, string lessonType, int duration,
        string topic, string requirements, bool withChecks, bool progressive, LessonTypeSpec? methodSpec,
        string sourceBrief, List<LessonSourceDoc.SourceItem> sourceItems)
    {
        var checksRule = withChecks
            ? "- 每个环节的最后一页是「随堂检测」：1 道小题（判断 / 填空 / 简答 / 证明片段），学生能独立动手。\n"
            : "";
        var progressiveRule = progressive
            ? lessonType == "新授课"
                ? """
                  - 课型按「层层递进」设计：每个知识点先把概念讲清讲透，概念揭示后立刻配 2–3 道针对性练习；
                    所有知识点讲完后安排 1 页综合练习；课堂小结之后安排「挑战自我」提高题，逐级加深、可接近竞赛难度。
                    「挑战自我」至少 2 道题，且不得与作业选做重复。环节顺序要体现：概念 → 练习 → 综合 → 挑战。
                  """
                : """
                  - 本课是习题 / 复习 / 讲评课：不重讲概念，按「基础回顾 → 典型题精讲 → 同类变式 → 综合迁移」逐层加深；
                    重点放在解题策略、方法提炼与易错纠正，最后安排当堂检测。
                  """
            : "";
        var methodRule = methodSpec is null
            ? ""
            : $$"""
              - 本课是新授课中的「{{methodSpec.Name}}」：环节顺序按这套教学动作展开（相邻动作可以合并，但不能缺）——
                {{string.Join(" → ", methodSpec.Actions)}}。
              - {{methodSpec.Rule}}
              - 课型动作只决定环节顺序；教材、课标、老师要求优先。若某个动作不适合本课，可以并进相邻环节，
                不要为了凑动作硬加页。
              """;
        var fromSource = sourceBrief.Length > 0;
        var practiceRule = fromSource
            ? "- 原稿已有配套练习的，按原稿讲练，不要额外加题；原稿缺的类型再补 1 道同型练习。"
            : "- 问题驱动 + 讲练结合：情境导入只提出问题，不揭晓结论；每个例题之后必须有 1–2 道同型练习（可以同页）。";
        var substanceRule =
            "- 每页都要有实质内容：至少 1 道例题 / 1 组练习 / 1 条定义或结论；一句过渡并进上一页，不要单独成页。";
        var spanRule = fromSource
            ? $"- 3 到 8 个环节，各环节 minutes 之和 = {duration}（允许 ±2 分钟）。\n" +
              "- 页数按原稿内容量来（10 到 30 页），不设上限：原稿里的每一项都要有位置，宁可多一页，不能漏题。"
            : $"- 3 到 6 个环节，各环节 minutes 之和 = {duration}（允许 ±2 分钟）。\n" +
              "- 每个环节 2 到 4 页，全课 10 到 18 页；一页只承担一个教学动作。";
        var dupRule = fromSource
            ? "- 原稿里本来就是同型题组的，照原稿保留，不要为了「不重复」删题。"
            : "- 同一环节里不要出结构相同的题（换个数字不算新题）。";
        var sourceRule = !fromSource ? "" : $$"""

            【原稿素材（内容必须完整保留，展示顺序可以重排）】
            {{sourceBrief}}
            要求：
            - 原稿里的每道例题、每个小问、每个结论都要保留：可以调整先后、合并到同一页、改写讲解方式，
              但不得删题、不得删小问、不得改动数字与条件。
            - 原稿没有的知识点不要臆造；素材与本课主题无关时，按课题独立设计。
            """;
        var itemRule = sourceItems.Count == 0
            ? ""
            : "\n【原稿条目清单（每条都必须出现在某个环节的页面标题里，一条都不能漏）】\n" +
              string.Join("\n", sourceItems.Select((it, i) =>
                  $"[{i + 1}] {it.Key}：{(it.Text.Length > 40 ? it.Text[..40] + "…" : it.Text).Replace("\n", " ")}"));
        return $$"""
            你是初中{{subject}}老师的备课助手。请为 {{duration}} 分钟的{{lessonType}}设计一份课堂提纲。
            重点只有三件事：**教学流程、例题、练习与提高题**；不要写教学目标、重难点、讲解提示，也不要设计花哨的版式。

            课题：{{topic}}
            年级：{{grade}}
            老师要求：
            {{(requirements.Length > 0 ? requirements : "按新课标常规课堂组织：情境导入 → 探究新知 → 例题精讲 → 当堂练习 → 小结作业。")}}
            {{sourceRule}}
            {{itemRule}}

            只输出一个 JSON（不要 Markdown、不要解释）：
            {
              "title": "课题",
              "grade": "{{grade}}",
              "subject": "{{subject}}",
              "lessonType": "{{lessonType}}",
              "duration": {{duration}},
              "cycles": [
                {"label":"情境导入","minutes":4,"slides":[{"title":"页标题"}]}
              ],
              "homework": {"必做":["基础题"],"选做":["提高题"]}
            }

            要求：
            {{spanRule}}
            {{substanceRule}}
            {{dupRule}}
            {{practiceRule}}
            - 第一页是课题页，最后一页是课堂小结，最后一环节含作业布置。
            {{checksRule}}
            {{progressiveRule}}
            {{methodRule}}
            - slides 这一步只写标题（不超过 16 字）；正文下一步再写。
            - 只输出 JSON，确保结尾完整。
            """;
    }

    /// <summary>第 2 步：只写一个环节的页面。单次输出小，公式再多也不会被截断。</summary>
    internal static string BuildCyclePrompt(WholeLesson lesson, WholeCycle cycle, int index, int total,
        bool withChecks, LessonTypeSpec? methodSpec, string sourceBrief,
        string textbookBrief = "", string planMaterial = "", string actionPlan = "")
    {
        var plan = cycle.Slides.Select((s, i) => $"{i + 1}. {s.Title}").ToList();
        var planText = plan.Count > 0
            ? string.Join("\n", plan)
            : "（提纲没给页面，按本环节安排 1-2 页）";
        // 页级规划：先定课堂动作，再写正文；没有规划就按提纲写
        var actionPlanRule = actionPlan.Length == 0
            ? ""
            : "\n本环节的页面动作规划（按顺序写，几页就写几页；标题与页型照它，不要改）：\n" + actionPlan +
              "\n每页的 type / do 必须与规划一致；规划里写 drag-sort 的页，必须带 widget。";
        var cyclesText = string.Join("\n", lesson.Cycles.Select((c, i) =>
            $"{(i == index ? "→ 当前" : "  ")}{i + 1}. {c.Label}（{c.Minutes} 分钟）"));
        // 原稿素材：每环节都带全文（最多 8000 字），只写本环节该写的题
        var sourceRule = sourceBrief.Length == 0
            ? ""
            : "\n\n【原稿素材（内容必须完整保留；本环节只写属于它的题，其他环节的题不要搬过来）】\n" +
              sourceBrief +
              "\n要求：本环节涉及的原稿题目，题干、数字、小问一个都不能删，不得改题；可以调整讲解顺序与步骤写法。";
        // 教材原文：本环节用到的例题必须与教材一致
        var textbookRule = textbookBrief.Length == 0
            ? ""
            : "\n\n【教材原文（本课对应章节；本环节用到的例题，题干、条件、数字必须与教材一致，" +
              "优先用教材例题，不要另编同型题替代）】\n" + textbookBrief;
        // 教案原文：老师自己写/导入的教案，本环节就照它写——例题、变式、练习、小问照搬，参考答案写进 reveal
        var planRule = planMaterial.Length == 0
            ? ""
            : "\n\n【本环节对应的教案原文（照它写，不是参考）】\n" + planMaterial +
              "\n\n【教案是写给老师看的，课件是上课用的：备课语言要改成课堂内容】\n" +
              "- 【教师活动】/【教师引导】里的问题 → 写成 text(lead) 的一句问句或 problem；操作说明直接当题干，不要保留标签。\n" +
              "- 【师生共识】/【板书定义】→ 结论本身，写成 box（重点框）。\n" +
              "- 【学生活动】/【设计意图】/【教学反思】这类备课说明一律不出现。\n" +
              "- 【参考答案】→ 写进 reveal（以「解：」开头、一行一步），不要单独做一页「参考答案」。\n" +
              "- 教案里用（1）（2）（3）… 或 A/B/C/D 列出的一组对象（式子、选项、要判断的对象），必须一项不漏地写出来。\n" +
              "\n要求：本环节的例题、变式、练习，题干 / 数字 / 条件 / 小问一律照教案原文搬，不得删题、不得删小问、不得改数字；" +
              "不要另编教案里没有的同型题来替代，也不要新增教案没提的知识点。";
        var pageRule = planMaterial.Length > 0
            ? "页数与规划一致（提纲给了几页就写几页，最多 5 页）；标题沿用规划。"
            : "页数与规划一致（1 到 3 页），标题沿用规划。";
        var typeRule = lesson.LessonType.Contains("习题")
            ? "- 本课是习题课：不要重讲概念；题目分层（基础巩固 / 方法提炼 / 综合迁移），每题写清解题策略与易错点，最后归纳方法。\n"
            : lesson.LessonType.Contains("复习")
                ? "- 本课是复习课：先用知识框架把本单元串起来，再按「基础回顾 → 典型综合 → 易错辨析」组织；综合题至少用到两个知识点。\n"
                : lesson.LessonType.Contains("讲评")
                    ? "- 本课是试卷讲评：按错因归类讲，不逐题流水账；每类错因给典型题 + 同类变式 + 纠正方法。\n" +
                      "  没有提供真实试卷与成绩时，不要编造班级平均分、人数这类具体数据，改用「常见错误类型」呈现。\n"
                    : "";
        // 最后一环节的收口按课型分流：习题 / 复习 / 讲评不是「挑战题」收口
        var lastRule = index != total - 1
            ? ""
            : lesson.LessonType.Contains("讲评")
                ? "- 本环节是最后一环节：按「订正 → 补偿练习」收口；补偿题针对本课列出的主要错因，不要硬凑挑战题。\n"
                : lesson.LessonType.Contains("习题")
                    ? "- 本环节是最后一环节：当堂检测 + 方法归纳；检测题分层（基础 / 提高），最后 1 页归纳解题方法，不要硬凑挑战题。\n"
                    : lesson.LessonType.Contains("复习")
                        ? "- 本环节是最后一环节：当堂检测（覆盖本单元重点）+ 易错再辨析，不要硬凑挑战题。\n"
                        : methodSpec?.AllowNoProblemPages != true
                            ? "- 本环节是最后一环节：挑战自我页至少 2 道题、难度逐级加深，且不与作业题重复。\n"
                            : "- 本环节是最后一环节：按课型收口（学习路径 / 小结 / 作业），不要硬凑挑战题。\n";
        // 题面完整性 + LaTeX 包裹：只有条件没有问题、或裸 LaTeX 直接进中文，都算不合格
        var shapeRule =
            "- 情境 / 例题 / 练习必须写完整题面：已知条件 + 明确的问题（求什么 / 判断什么 / 证明什么）+ 答案或结论；" +
            "只写条件不写问题视为不合格。\n" +
            "- 情境导入 / 应用题页必须把「问题」写成一句明确的问句放在正文末尾" +
            "（如「两人第一次相遇在出发后多少分钟？」），不能只写条件、把问题只放进 Do 或讲解里。\n" +
            "- 所有数学式子必须包在 \\( … \\) 里（独立成行的用 \\[ … \\]）；" +
            "不允许出现裸露的 LaTeX 命令（\\frac、x^{2} 直接写在中文里）。\n";
        // 忠实于教案 / 教材：改数字、换题、漏式子、含参跳步，都是这一批实际踩过的坑
        var fidelityRule =
            "- 情境与题目照教案 / 教材原文：数据、单位、问法一个都不能改" +
            "（如 1 km、3 km、0.8 km/h 不能改成「3 分钟」「每分钟 0.8 km」）；教案里的例题原样使用，不得换成自编题。\n" +
            "- 「少多少 / 差多少」这类求差的问题不是相等关系，不能用来列方程；遇到这种问法，改用原题里能列方程的相等关系。\n" +
            "- 「观察下列式子 / 判断下列各式」这类页，必须把每个式子逐条写进主区（box 的 items），不能只写一句「观察下面五个式子」。\n" +
            "- 含参题（如 (m-1)x^|m|-3x+5=0）：把每个候选值代回原式，逐项写出化简结果再判断，不能跳步；有多个解必须列全。\n" +
            "- 定义句照教材原话引用，不得改写；同一份课件里同一个定义只能有一种表述" +
            "（一元一次方程：只含一个未知数，含有未知数的式子都是整式，未知数的次数都是 1）。\n";
        var extraRules = typeRule + lastRule + shapeRule + fidelityRule +
            (methodSpec is null
                ? ""
                : "- 本课是「" + methodSpec.Name + "」：本环节若承担其中的教学动作（" +
                  string.Join(" → ", methodSpec.Actions) + "），必须把该动作写出来；" + methodSpec.CycleRule +
                  "课型动作只决定顺序，教材、课标与老师要求优先；本环节若不宜承担某个动作，可留给相邻环节，不要硬加页。\n") +
            "- 同一环节内不要出结构相同的题（换个数字不算新题）；每页至少 1 道例题 / 1 组练习 / 1 条定义或结论。\n" +
            "- 过渡语不要单独占一页；页数按提纲来。\n" +
            "- 页面主区只放「定义 / 题干 / 结论 / 图」；推导、归纳、易错提醒由老师口头讲，不要写进页面。\n";

        // 页 = 学生的一个动作，不是知识罗列
        var pageActionRule =
            "每页先定「学生做什么」，再排内容：type 从 cover / demo / compare / predict / drag-sort / define / " +
            "practice / layered / summary / homework / generic 里选一个；do 用一句话写清学生这一页要动手或动口的事；\n" +
            "定义 / 结论 / 答案一律写进 reveal（一条一行），页面初始不得出现结论与答案；\n" +
            "例外：type=define 的定义页，定义本身必须写成 box（重点框），不能只藏在 reveal 里——" +
            "Do 写「齐读定义」时，学生必须能在页面上读到这段定义。\n" +
            "type=define 只放教材原话的定义 / 法则 / 结论（陈述句，数学定义必须与教材一致、不得改写或加戏）；" +
            "提问 / 辨析 / 练习（如「请问…吗？」「判断…」「试一试」）不要用 define，改用 predict / practice / demo；" +
            "只是提示 / 方法 / 情境 / 类比的重点框，box 的 caption 写提示 / 方法 / 情境 / 类比，不要写「定义」。\n" +
            "需要学生动手分类的页（最多 2 页）必须带 widget：" +
            "{\"kind\":\"drag-sort\",\"bins\":[\"是方程\",\"不是方程\"],\"items\":[{\"text\":\"3x+5=8\",\"bin\":0}]}，" +
            "bins 2–3 个，items 3–8 个，bin 写正确筐的下标（0 起）；blocks 里只放题干，不要再重复卡片文字；" +
            "对象必须取自本页教案 / 例题原文，教案没有对应内容时才自拟。\n" +
            "有 widget 的页，正文只写题干 / 指令，不要再把卡片里的对象（式子、判断句）列一遍。\n" +
            "widget 卡片上的文字：纯式子直接写（如 2x+3x=10）；需要中文说明时只把公式部分包进 \\( … \\)，" +
            "不要把中文包进公式里。\n" +
            "例题 / 判断题的待判断对象（式子、选项）必须在主区完整列出，揭示里只放结论 / 答案。\n" +
            "揭示（reveal）就是「规范解答」，学生做完后照着它核对与模仿：以「解：」开头（几何证明用「证明：」），" +
            "一行一步、每步一条 reveal 卡，按教材书写规范写全：去括号 / 移项 / 合并同类项 / " +
            "系数化为 1 各占一行，最后一条写结论或「答：……」；不要写「分析」「思路」这类口语，也不要把解答压成一大段。\n" +
            "学生先做的页（type=practice / predict / layered）：主区只放题干，规范解答全部写进 reveal；" +
            "演示页（demo，老师边讲边写）同样把完整解答写进 reveal。\n" +
            "本环节至少 1 页 core:true；cut 写删减顺序（1 最先删，0 表示不删）。";

        return $$"""
            你在写整课课件《{{lesson.Title}}》的第 {{index + 1}}/{{total}} 个环节。

            课件信息：{{lesson.Grade}} · {{lesson.Subject}} · {{(methodSpec is null ? lesson.LessonType : lesson.LessonType + " · " + methodSpec.Name)}} · {{lesson.Duration}} 分钟

            整课环节安排：
            {{cyclesText}}

            当前环节：{{cycle.Label}}（{{cycle.Minutes}} 分钟）
            这一环节的页面规划：
            {{planText}}
            {{actionPlanRule}}
            {{sourceRule}}
            {{textbookRule}}
            {{planRule}}

            只输出这一环节的 slides，JSON 结构：
            {
              "slides": [
                {
                  "title": "页标题",
                  "type": "predict",
                  "do": "学生先独立做，做完举手，不急着对答案",
                  "core": true,
                  "cut": 0,
                  "reveal": [
                    {"content": "解：设……"},
                    {"content": "……"},
                    {"content": "答：……"}
                  ],
                  "blocks": [
                    {"type":"text","style":"lead","text":"一句问题（导入页不要给结论）"},
                    {"type":"text","style":"bullets","items":["要点1","要点2"]},
                    {"type":"box","caption":"定义","items":["含有未知数的等式叫做方程"]},
                    {"type":"problem","badge":"例题","text":"题干（数学式子用 \\( … \\) 包起来）"},
                    {"type":"problem","badge":"练一练","text":"同型练习题干"},
                    {"type":"geo","caption":"图 1","shapes":[{"type":"segment","pts":[[25,70],[75,70]],"labels":["A","B"]}],"marks":[]}
                  ]
                }
              ]
            }

            要求：
            - {{pageRule}}
            - {{pageActionRule}}
            - 一页只讲一个动作，主区块 1 到 3 个，不要堆满；一页正文不超过 3 行。
            - 情境导入页只呈现情境和问题，不得写出结论、答案或解题方法；这一页的最后一句话必须是一个问题。
            - 每道例题（badge「例题」）后紧跟 1–2 道「练一练」（badge 写「练一练」）：题干独立可做、与例题同型稍变。
            - 文字像课本、不像讲义；术语用教材原词，不要编造教材没有的结论。
            - 强调：要学生记住的词用 **关键词** 括起来（一页最多 2 处）；关键等式 / 结论用 ==...== 括起来。
            {{extraRules}}

            {{MathRule(lesson.Subject)}}

            可用块类型七种：
            - text：style = bullets（items 分条）/ lead（一句问题）/ para（一段话，text 字段）；
            - box：重点框，caption 写框标题（如「定义」），items 一行一条，适合定义 / 判定 / 性质 / 结论；
            - problem：题干 + 题号角标（badge），只写题干，解答放 reveal；
            - image：src 写图片地址（http(s) 或相对路径），caption 写说明；
            - video / audio：src 写媒体地址，caption 写说明（没有真实素材就不要输出）；
            - geo：几何图（静图 / 动图）与函数图像，见下面的写法。几何、函数、数轴类的课必须用 geo 画图，不要用文字描述图形。

            geo 的写法（坐标是 0–100 的版面百分比，x 向右、y 向下，像看图那样直接写数）：
            {"type":"geo","caption":"图 1","shapes":[
              {"type":"segment","pts":[[20,75],[80,75]],"labels":["A","B"]},
              {"type":"point","pts":[[50,25]],"label":"C"},
              {"type":"segment","pts":[[20,75],[50,25]],"dash":true,"step":2},
              {"type":"axes","pts":[[50,50]],"range":5},
              {"type":"func","expr":"x^2-2*x+1","step":3}
            ],"marks":[{"type":"right","at":"A","from":"B","to":"C"}]}
            - shapes 的类型：point（一点，label 是字母）/ segment / line / ray（两点）/ polygon（顶点按顺序，labels 是各顶点字母）/
              rect（对角两点）/ circle（圆心 + 圆上一点）/ axes（坐标系，pts 是原点，range 是半径）/ numberline（数轴，range 是半径）/
              func（函数曲线，expr 用 x 写，如 x^2-2*x+1，与同页 axes 共用坐标系）。
            - step = 第几档画出来（1 起）：要演示作图过程（作辅助线、逐层构造）时写 1、2、3，讲课按「下一步」逐档出现（几何动图）；
              静态图一律写 1 或不写。
            - 几何动画（演示「点动成线 / 线动成面 / 面动成体」这类动态过程时用）：geo 里加 anim 字段——
              anim: point（点动成线，objects 给起点 / 终点两个 point，shapes 给轨迹 segment）/
              anim: line（线动成面，shapes 给初始 segment 和扫过的 rect）/
              anim: plane（面动成体，必须配 preset：rect-rotate-cylinder 矩形→圆柱（r、h）/
              right-triangle-rotate-cone 直角三角形→圆锥（r、h）/ trapezoid-rotate-frustum 直角梯形→圆台（r1、r2、h）/
              semicircle-rotate-sphere 半圆→球（r））；duration 是时长毫秒（500–10000，默认 3000）；
              step 写动画在第几拍播放（到那一拍自动播，没到拍显示静态首帧）。
              例：{"type":"geo","caption":"面动成体","anim":"plane","preset":"rect-rotate-cylinder","r":2,"h":3,"duration":3000,"step":2}
            - marks：right（直角，at 是直角顶点、from/to 是两边上的点）/ angle（角，label 写度数如 53°）/ tick（等长刻线，label 写 1/2 区分组）。
            - 图形要有字母（点用 label，多边形用 labels），题干里才好说「∠ABC」。
            数学式子一律写成行内 \( … \)，不要用公式块或表格（已删除）。

            JSON 注意：字符串里的 LaTeX 反斜杠必须写两个（\\frac、\\angle、\\triangle），
            单反斜杠会让 JSON 失效（\f 会变成换页符）。
            只输出 JSON，确保结尾完整。
            """ + "\n" + ContractPack.PromptRules();
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>复查时回喂给模型的 JSON：camelCase、中文不转义，和模型自己写的格式一致。</summary>
    private static readonly JsonSerializerOptions PromptJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>这页有没有「硬内容」（例题 / 几何图）——被改没了就说明改坏了。</summary>
    internal static bool HasRichBlock(WholeSlide s)
        => (s.Blocks ?? []).Any(b => b.Type is "problem" or "geo");

    /// <summary>一页的信息量估分：文字 + 例题 / 几何图的权重。用来防止自检把页改薄。</summary>
    internal static double SlideWeight(WholeSlide s)
    {
        double w = 0;
        foreach (var b in s.Blocks ?? [])
        {
            w += (b.Text ?? "").Length + string.Join("", b.Items ?? []).Length;
            if (b.Type == "problem") w += 30;
            if (b.Type == "geo") w += 50;
        }
        return w;
    }

    /// <summary>只把「像题目」的教案条目拿去核对：教案里的「1. 问题呈现」这类流程小标题不算题目。</summary>
    private static bool IsLikelyQuestion(LessonSourceDoc.SourceItem it)
    {
        var t = it.Text ?? "";
        return t.Length >= 10 && (t.Contains('？') || t.Contains('?') || t.Contains("（　") ||
                                  t.Contains("下列") || t.Contains("填空") || t.Contains("选择") ||
                                  t.Contains("判断") || t.Contains("解方程") || t.Contains("______"));
    }

    /// <summary>机器先查一遍：例题没题干、媒体块没地址 —— 这些不用模型也能判定。</summary>
    internal static List<string> ValidateCycle(WholeCycle cycle)
    {
        var issues = new List<string>();
        for (var i = 0; i < cycle.Slides.Count; i++)
        {
            var s = cycle.Slides[i];
            var tag = $"第 {i + 1} 页《{s.Title}》";
            foreach (var b in s.Blocks ?? [])
            {
                switch (b.Type)
                {
                    case "problem":
                        if (string.IsNullOrWhiteSpace(b.Text)) issues.Add($"{tag}：例题没有题干");
                        break;
                    case "image":
                    case "video":
                    case "audio":
                        if (string.IsNullOrWhiteSpace(b.Src)) issues.Add($"{tag}：{b.Type} 块没有地址");
                        break;
                }
            }
        }
        return issues;
    }

    /// <summary>
    /// 第 1.5 步：页级规划（P2）。只排「每页的课堂动作」——标题 / 页型 / 学生做 / 分钟 / 核心 / 删减顺序，
    /// 不写题干与答案；正文生成时把这份规划当上下文，保证每页都有学生动作。
    /// </summary>
    internal static string BuildPagePlanPrompt(WholeLesson lesson, LessonTypeSpec? methodSpec, bool hasSource)
    {
        var cycles = string.Join("\n", lesson.Cycles.Select((c, i) =>
            $"{i + 1}. {c.Label}（{c.Minutes} 分钟）"));
        var spec = methodSpec is null
            ? ""
            : "课型：" + methodSpec.Name + "（" + string.Join(" → ", methodSpec.Actions) + "）。" + methodSpec.CycleRule;
        // 课型的硬性内容要落到页上：概念课必须有 define 页（黑体定义 + 判定条件），不能只在标题里带过
        var mustRule = methodSpec is null || methodSpec.MustHave.Length == 0
            ? ""
            : "8. 本课型必须覆盖：" + string.Join("、", methodSpec.MustHave) +
              "。定义类内容单独排 1 页 define（黑体定义 + 判定条件，不写例题），不要只在标题或讲稿里带过。" +
              (methodSpec.Name.Contains("概念")
                  ? " 本课若有两个核心概念（如「方程」和「一元一次方程」），每个概念各 1 页 define，且都排在练习页之前。"
                  : "");
        var typeRule = lesson.LessonType.Contains("习题")
            ? "9. 习题课：不要排概念讲解页；按「典型题 → 同类变式 → 易错纠正 → 当堂检测」排，题目分层，最后 1 页方法归纳。"
            : lesson.LessonType.Contains("复习")
                ? "9. 复习课：先排 1 页知识框架（summary），再按「基础回顾 → 典型综合 → 易错辨析 → 当堂检测」排；综合题要跨两个以上知识点。"
                : lesson.LessonType.Contains("讲评")
                    ? "9. 试卷讲评：按「错因归类 → 典型题重讲 → 同类变式 → 订正与补偿」排，不要逐题排页。"
                    : "";
        return $$"""
            你在给一节课排「每一页的课堂动作」，不是写课件内容。

            课：{{lesson.Title}}（{{lesson.Grade}} · {{lesson.Subject}} · {{lesson.Duration}} 分钟）
            {{spec}}
            环节：
            {{cycles}}
            {{(hasSource ? "本课有老师的教案：页数按教案内容量安排，教案里的题不能漏。" : "")}}

            只输出 JSON，不要解释、不要代码围栏：
            {
              "cycles": [
                {"index": 1, "pages": [
                  {"title": "页标题（不超过 16 字）", "type": "predict",
                   "do": "学生这一页要做什么（动手或动口）", "minutes": 6, "core": true, "cut": 0}
                ]}
              ]
            }

            规则：
            1. 页数就是课堂动作的数量：45 分钟课总共 12–20 页，每环节 1–6 页，最后环节 2–4 页。
            2. type 只能取：{{string.Join(" / ", ContractPack.PageTypeWhitelist)}}。
            3. 至少一半的页是「停下来等学生」的动作页（predict / drag-sort / practice / layered），纯展示页（cover / demo / summary / homework / generic）不超过 4 页。
            4. 需要学生动手分类的页（最多 2 页）排 drag-sort；do 里写清学生怎么拖、要发现什么。其他页不要设计交互件。
            5. 每个环节至少 1 页 core:true；可删的页按删除顺序写 cut（1 最先删），不删的写 0。
            6. minutes 之和接近 {{lesson.Duration}} 分钟（误差 15% 以内）。
            7. 标题沿用提纲，不要另起炉灶；不要写题干、答案、公式，也不要写备课说明。
            另：几何 / 函数 / 数轴类的课，至少 1–2 页要放几何图（geo），不要只排文字页；需要演示作图过程的页在 do 里写明「逐档作图」。
            define 只用于承载教材原话定义 / 法则 / 结论的页（陈述句）；提问 / 辨析 / 练习排 predict / practice / demo，不要排 define。
            {{mustRule}}
            {{typeRule}}
            """;
    }

    /// <summary>
    /// 逐页补写：环节输出被截断时，按提纲规划一页一页写。
    /// 只让模型写这一页，输出立刻变小，既不会截断，也不会为了"写完整"把别的页删掉。
    /// </summary>
    internal static string BuildCyclePagePrompt(WholeLesson lesson, WholeCycle cycle, int index, int total,
        int pageIndex, bool withChecks, LessonTypeSpec? methodSpec,
        string sourceBrief, string textbookBrief = "", string planMaterial = "",
        DeckPlan.PagePlan? plannedPage = null)
    {
        var prompt = BuildCyclePrompt(lesson, cycle, index, total, withChecks,
            methodSpec, sourceBrief, textbookBrief, planMaterial);
        var plan = pageIndex < cycle.Slides.Count ? cycle.Slides[pageIndex] : null;
        var planText = plan is null ? "按本环节目标自行安排这一页" : plan.Title;
        var pages = Math.Max(cycle.Slides.Count, pageIndex + 1);
        // 导入的页级规划：这一页的动作已由老师定死，页型与交互件必须照办
        var rigid = plannedPage is null || plannedPage.Type.Length == 0
            ? ""
            : $"\n【这一页的动作由老师指定，不能改】标题：{plannedPage.Title}；页型 type 必须是 {plannedPage.Type}" +
              (plannedPage.Do.Length > 0 ? $"；学生做：{plannedPage.Do}" : "") +
              (plannedPage.Stem.Length > 0
                  ? $"；题干必须原样使用（一字不改）：{plannedPage.Stem}"
                  : "") +
              (plannedPage.Minutes > 0 ? $"；约 {plannedPage.Minutes:0.#} 分钟" : "") +
              (DeckPlan.IsInteractive(plannedPage.Type)
                  ? $"；这一页必须带 widget（kind={plannedPage.Type}），对象整组取自本页教案原文，不许另编"
                  : "") +
              "。";
        return prompt +
               $"\n\n【这次只写第 {pageIndex + 1} 页（这一环节共 {pages} 页）】这一页的规划：{planText}。{rigid}" +
               "slides 数组里只放这 1 个对象，其他页不要出现；一定要把 JSON 收尾（宁可步骤写短一点，也不能截断）。";
    }

    /// <summary>
    /// 内容补漏：本环节认领的原稿条目没写进去时，专门补 1 页把它们放回来。
    /// 只补缺的条目，不重写整环节，避免把已经写好的页改薄。
    /// </summary>
    private static string BuildCoverPagePrompt(WholeLesson lesson, WholeCycle cycle, int index, int total,
        List<LessonSourceDoc.SourceItem> missing, LessonTypeSpec? methodSpec,
        string textbookBrief = "", string planMaterial = "")
    {
        var prompt = BuildCyclePrompt(lesson, cycle, index, total, false, methodSpec, "",
            textbookBrief, planMaterial);
        var list = string.Join("\n\n", missing.Select(m => "【" + m.Key + "】\n" + m.Text));
        return prompt + $$"""

            【这一页专门补漏】本环节的教案 / 原稿条目里，下面这些在已写的页面中没有出现，必须补成一页：
            {{list}}
            要求：
            - slides 里只放 1 个对象（1 页）；页标题点明这一页对应的小专题。
            - 条目的题干、数字、小问、结论一个都不能改、不能删；同组题可以一页多题。
            - 不要重复已经写过的内容，不要另起新知识点。
            - JSON 必须收尾（宁可步骤写短一点，也不能截断）。
            """;
    }

    /// <summary>一整段（或一组页）里的全部可读文字，用来核对原稿内容有没有写进去。</summary>
    private static string LessonText(IEnumerable<WholeSlide> slides)
    {
        var sb = new StringBuilder();
        foreach (var s in slides)
        {
            sb.Append(s.Title).Append('\n').Append(s.Do).Append('\n');
            foreach (var b in s.Blocks ?? [])
            {
                sb.Append(b.Text).Append('\n').Append(b.Caption).Append('\n');
                foreach (var x in b.Items ?? []) sb.Append(x).Append('\n');
            }
            foreach (var r in s.Reveal) sb.Append(r.Content).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>a 的二元组有多少比例出现在 b 里（0–1）。</summary>
    private static double Overlap(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0) return 0;
        var hit = 0;
        foreach (var g in a)
            if (b.Contains(g)) hit++;
        return (double)hit / a.Count;
    }

    /// <summary>补页去重：候选页有一半以上的二元组已经出现在某一页里，就当模型的重复页丢掉。</summary>
    internal static bool IsDuplicateSlide(WholeCycle cycle, WholeSlide candidate)
    {
        var cg = LessonSourceDoc.Bigrams(LessonText([candidate]));
        if (cg.Count < 8) return false;
        foreach (var s in cycle.Slides)
        {
            if (Overlap(cg, LessonSourceDoc.Bigrams(LessonText([s]))) >= 0.6) return true;
        }
        return false;
    }

    /// <summary>第 2.5 步：请模型以教研员身份复查这一环节，只改有问题的页，页数不变。</summary>
    internal static string BuildReviewPrompt(WholeCycle cycle, List<string> issues, bool fromPlan = false)
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, object> { ["slides"] = cycle.Slides }, PromptJson);
        var issueText = issues.Count > 0
            ? string.Join("\n", issues.Select(x => "- " + x))
            : "（机器检查未发现结构问题，请重点查学科逻辑）";
        // 有教案时，本环节的题是照教案原文搬的：同型题是教案有意的分层编排，不能当「重复题」换掉
        var planRule = fromPlan
            ? "4. 题目重复：本条不适用——本环节的题目来自老师教案，同组同型题是教案有意编排的（如分层练习），" +
              "不要当作重复题替换，也不要改题干、数字、小问与答案；只有题干或答案确实写错时才改。\n"
            : "4. 题目重复：同一环节里出现结构相同的题（只换了数字），视为错误，要换成不同结构的题。\n";
        return $$"""
            下面是一节初中课堂某个环节的课件 JSON，老师马上要用它上课。请你以资深教研员兼命题人的身份逐页复查。

            环节：{{cycle.Label}}

            机器检查发现的问题：
            {{issueText}}

            复查重点（按严重程度）：
            1. 学科硬错误：结论写错、判定条件不全（如 SAS 必须写明两边及其夹角）、对应关系错、推理跳步、取值范围或单位漏写。
            2. 例题与练习的题面：必须是「条件 + 明确的问题 + 完整解答」，解答放在 reveal 里（以「解：」开头、一行一步）。
            {{planRule}}

            规则（必须遵守）：
            1. 页数必须与原文一致（{{cycle.Slides.Count}} 页）。
            2. 不许删减：块的数量、例题的题干不许精简或合并。
            3. 没有发现问题的页，必须逐字原样返回（题号、数值、标点都不改）。
            4. 只有确实有错的页才重写，且重写时保留原有全部内容，只补上缺少的条件或改正错误。
            5. 页面主区出现结论或答案的，移进 reveal，保证页面初始不出现答案。
            6. 学生先做的页（practice / predict / layered）：主区只留题干，规范解答全部在 reveal。
            7. 页型只能是 cover / demo / compare / predict / drag-sort / define / practice / layered / summary / homework / generic。
            LaTeX 反斜杠写两个。只输出完整 JSON：{"slides":[...]}，不要解释、不要代码围栏。

            原文 JSON：
            {{json}}
            """;
    }

    internal static WholeLesson? ParseOutline(string text, out string reason)
    {
        reason = "";
        var json = ExtractJson(text);
        if (json is null) { reason = "没有找到 JSON 对象"; return null; }
        if (!JsonRepair.IsBalanced(json))
        {
            // 被截断时先救回完整部分（至少 2 个环节才可用），救不回来才让上层重试
            try
            {
                var salvaged = JsonRepair.Salvage<WholeLesson>(json, JsonOpts);
                if (salvaged is not null)
                {
                    WholeLessonHtml.Normalize(salvaged);
                    if (salvaged.Cycles.Count >= 2) return salvaged;
                }
            }
            catch { }
            reason = "输出被截断（结尾不完整）";
            return null;
        }
        try
        {
            var lesson = JsonSerializer.Deserialize<WholeLesson>(JsonRepair.Repair(json), JsonOpts);
            if (lesson is null) { reason = "JSON 为空"; return null; }
            // v2 的 cycles 与 v1 的 slides 都能接：v1 在 Normalize 里升级成"单环节"
            WholeLessonHtml.Normalize(lesson);
            if (lesson.Cycles.Count == 0) { reason = "没有可用的环节（cycles）"; return null; }
            return lesson;
        }
        catch (JsonException ex)
        {
            reason = "JSON 语法错误：" + ex.Message;
            return null;
        }
    }

    private sealed class CycleReply
    {
        public List<WholeSlide>? Slides { get; set; }
    }

    internal static List<WholeSlide>? ParseCycleSlides(string text, out string reason)
    {
        reason = "";
        var json = ExtractJson(text);
        if (json is null) { reason = "没有找到 JSON 对象"; return null; }
        if (!JsonRepair.IsBalanced(json))
        {
            // 被截断时救回已经写完的页：少几页可以补写，但绝不整段丢掉再"压缩"
            try
            {
                var salvaged = json.TrimStart().StartsWith('[')
                    ? JsonRepair.Salvage<List<WholeSlide>>(json, JsonOpts) as List<WholeSlide>
                    : JsonRepair.Salvage<CycleReply>(json, JsonOpts)?.Slides;
                if (salvaged is not null)
                {
                    salvaged.RemoveAll(s => (s.Blocks?.Count ?? 0) == 0 && string.IsNullOrWhiteSpace(s.Title));
                    if (salvaged.Count > 0) return salvaged;
                }
            }
            catch { }
            reason = "输出被截断（结尾不完整）";
            return null;
        }
        try
        {
            var fixedJson = JsonRepair.Repair(json);
            var slides = json.TrimStart().StartsWith('[')
                ? JsonSerializer.Deserialize<List<WholeSlide>>(fixedJson, JsonOpts)
                : JsonSerializer.Deserialize<CycleReply>(fixedJson, JsonOpts)?.Slides;
            if (slides is null) { reason = "没有 slides"; return null; }
            slides.RemoveAll(s => (s.Blocks?.Count ?? 0) == 0 && string.IsNullOrWhiteSpace(s.Title));
            if (slides.Count == 0) { reason = "slides 里没有内容"; return null; }
            return slides;
        }
        catch (JsonException ex)
        {
            reason = "JSON 语法错误：" + ex.Message;
            return null;
        }
    }

    /// <summary>失败时把模型原文落盘并展示前 400 字，下次能直接看出是截断还是公式转义写坏了。</summary>
    private void ShowParseFailure(string step, string? raw, string reason)
    {
        StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0x8A, 0x7A));
        StatusText.Text = $"{step}生成失败：{(reason.Length > 0 ? reason : "模型没有返回可解析的 JSON")}";
        if (string.IsNullOrWhiteSpace(raw)) return;
        var path = SaveRawDebug(raw, step);
        ResultPanel.Visibility = Visibility.Visible;
        ResultTitle.Text = $"{step}的输出无法解析";
        ResultMeta.Text = path.Length > 0 ? "原文已保存到 " + path : "可点“生成”重试，或换一个文本模型";
        ResultSummary.Text = raw.Length > 400 ? raw[..400] : raw;
    }

    private static string SaveRawDebug(string raw, string step)
    {
        try
        {
            var dir = Path.Combine(App.DataRoot, "logs");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"whole-{DateTime.Now:yyyyMMdd-HHmmss}-{SafeName(step)}.txt");
            File.WriteAllText(path, raw, new UTF8Encoding(false));
            return path;
        }
        catch { return ""; }
    }

    private static string? ExtractJson(string text)
    {
        var t = text.Trim();
        if (t.StartsWith("```", StringComparison.Ordinal))
        {
            var firstLine = t.IndexOf('\n');
            if (firstLine >= 0) t = t[(firstLine + 1)..];
            var endFence = t.LastIndexOf("```", StringComparison.Ordinal);
            if (endFence >= 0) t = t[..endFence];
            t = t.Trim();
        }
        var objStart = t.IndexOf('{');
        var arrStart = t.IndexOf('[');
        // 模型偶尔直接给数组（只写 slides）：谁先出现按谁切
        if (arrStart >= 0 && (objStart < 0 || arrStart < objStart))
        {
            var arrEnd = t.LastIndexOf(']');
            return arrEnd > arrStart ? t[arrStart..(arrEnd + 1)] : null;
        }
        var start = objStart;
        var end = t.LastIndexOf('}');
        return start >= 0 && end > start ? t[start..(end + 1)] : null;
    }

    private static void Normalize(WholeLesson lesson, string grade, string subject, int duration, string topic)
    {
        // 课题以老师填的为准：文件名、页头都用它，模型自己改写的标题不覆盖
        lesson.Title = string.IsNullOrWhiteSpace(topic)
            ? (string.IsNullOrWhiteSpace(lesson.Title) ? "整课课件" : lesson.Title.Trim())
            : topic.Trim();
        lesson.Grade = string.IsNullOrWhiteSpace(lesson.Grade) ? grade : lesson.Grade.Trim();
        lesson.Subject = string.IsNullOrWhiteSpace(lesson.Subject) ? subject : lesson.Subject.Trim();
        lesson.Duration = lesson.Duration > 0 ? lesson.Duration : duration;
        lesson.LessonType = string.IsNullOrWhiteSpace(lesson.LessonType) ? "" : lesson.LessonType.Trim();
    }

    /// <summary>生成环境快照：写进 sidecar，下次能照着复现同一份课件。</summary>
    private object BuildGenInfo(string topic, string requirements, bool withChecks,
        bool progressive, bool selfCheck, string lessonMethod, string sourceDoc, string planDoc = "") => new
    {
        model = _genModel,
        endpoint = _genEndpoint,
        startedAt = _genStartedAt.ToString("o"),
        seconds = Math.Round(_genWatch.Elapsed.TotalSeconds, 1),
        calls = _genCalls,
        promptTokens = _genPromptTokens,
        completionTokens = _genCompletionTokens,
        totalTokens = _genPromptTokens + _genCompletionTokens,
        usageReported = _genUsageReported,
        topic,
        requirements,
        withChecks,
        progressive,
        selfCheck,
        lessonMethod,
        sourceDoc,
        planDoc,
        // 每一步的耗时随课件一起存下来：事后能看出慢在提纲、某个环节，还是补写
        steps = _stepLines.ToArray(),
    };

    /// <summary>记一条生成步骤（带本步耗时）；底栏只显示最近 6 条，避免长课时把界面撑高。</summary>
    private void Step(string text)
    {
        var now = _genWatch.Elapsed;
        var delta = now - _lastStepMark;
        _lastStepMark = now;
        _stepLines.Add("· " + text + (delta.TotalSeconds >= 0.2 ? $"　{delta.TotalSeconds:0.0} 秒" : ""));
        var skip = Math.Max(0, _stepLines.Count - 6);
        StepLog.Text = (skip > 0 ? "…\n" : "") + string.Join("\n", _stepLines.Skip(skip));
        StepLog.Visibility = Visibility.Visible;
    }

    /// <summary>结束时补一行总用时（从提纲开始到保存，都用同一个秒表）。</summary>
    private void FinishSteps()
    {
        if (_stepLines.Count == 0) return;
        _stepLines.Add($"总用时 {_genWatch.Elapsed.TotalSeconds:0.0} 秒");
        var skip = Math.Max(0, _stepLines.Count - 7);
        StepLog.Text = (skip > 0 ? "…\n" : "") + string.Join("\n", _stepLines.Skip(skip));
        StepLog.Visibility = Visibility.Visible;
    }

    /// <summary>每秒刷新「已用 1 分 12 秒 · 38% · 预计还需 2 分钟」，同时推进进度条：按已完成的调用数推进。</summary>
    private void UpdateElapsed()
    {
        if (!_genWatch.IsRunning) return;
        var s = _genWatch.Elapsed.TotalSeconds;
        var elapsed = s >= 60 ? $"{(int)(s / 60)} 分 {(int)(s % 60)} 秒" : $"{(int)s} 秒";
        var pct = _genExpectedCalls > 0
            ? Math.Min(99, (int)Math.Round(100.0 * _genCalls / _genExpectedCalls))
            : 0;
        if (_genExpectedCalls > 0)
        {
            Progress.IsIndeterminate = false;
            Progress.Value = pct;
        }
        var percent = pct > 0 ? $" · {pct}%" : "";
        if (_genExpectedCalls > 0 && _genCalls >= _genExpectedCalls)
        {
            ElapsedText.Text = $"已用 {elapsed}{percent} · 快好了";
            return;
        }
        if (pct > 0)
        {
            var remain = s * (_genExpectedCalls - _genCalls) / Math.Max(_genCalls, 1);
            ElapsedText.Text = $"已用 {elapsed}{percent} · 预计还需 {ShortSpan(remain)}";
            return;
        }
        ElapsedText.Text = $"已用 {elapsed}{percent}";
    }

    private static string ShortSpan(double seconds)
    {
        if (seconds < 45) return "不到 1 分钟";
        var m = (int)Math.Round(seconds / 60.0);
        return m <= 1 ? "1 分钟左右" : $"{m} 分钟左右";
    }

    /// <summary>一行话说清这次生成花了多久、几次调用、多少 token。</summary>
    private string GenSummary()
    {
        var s = _genWatch.Elapsed.TotalSeconds;
        var time = s >= 60 ? $"{(int)(s / 60)} 分 {(int)Math.Round(s % 60)} 秒" : $"{s:0.#} 秒";
        var text = $"用时 {time} · {_genCalls} 次调用";
        if (_genUsageReported)
            text += $" · {_genPromptTokens + _genCompletionTokens:n0} tokens（入 {_genPromptTokens:n0} / 出 {_genCompletionTokens:n0}）";
        return text;
    }

    /// <summary>
    /// 要覆盖的文件是不是同一节课：优先比 sidecar 里的标题，读不到再比文件名。
    /// 「重新生成」只覆盖同一课时；课题换成另一课（导入别的规格）时另存新文件，不覆盖原课件。
    /// </summary>
    private static bool IsSameLesson(string path, string baseName, string title)
    {
        try
        {
            var sidecar = Path.ChangeExtension(path, ".json");
            if (File.Exists(sidecar) && JsonNode.Parse(File.ReadAllText(sidecar)) is JsonObject o &&
                o["title"] is JsonValue v && v.TryGetValue<string>(out var t) && t.Trim().Length > 0)
                return string.Equals(t.Trim(), (title ?? "").Trim(), StringComparison.Ordinal);
        }
        catch { /* sidecar 读不出来就按文件名比 */ }
        var name = Path.GetFileNameWithoutExtension(path);
        return name.Equals($"整课-{baseName}", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith($"整课-{baseName} (", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>冲突摘要（给对话区确认卡用）：列出前几处冲突并说明允许 / 拒绝各代表什么。</summary>
    private static string BuildConflictSummary(IReadOnlyList<MergeConflict> conflicts)
    {
        var pages = conflicts.Select(c => c.PageKey).Distinct().Count();
        var sb = new StringBuilder();
        sb.Append($"检测到 {conflicts.Count} 处冲突（涉及 {pages} 页）：这些字段本次 yaml 和你在课件编辑器里的修改都改过。\n");
        foreach (var c in conflicts.Take(6))
        {
            var where = c.PageKey == "全局" ? c.PageTitle : $"《{c.PageTitle}》";
            sb.Append($"· {where} · {c.Field}：你的修改「{ClipConflictPreview(c.OldPreview)}」→ 新内容「{ClipConflictPreview(c.NewPreview)}」\n");
        }
        if (conflicts.Count > 6) sb.Append($"……还有 {conflicts.Count - 6} 处冲突\n");
        sb.Append("允许：冲突字段以本次 yaml 为准（覆盖你的修改，其余内容照常合并）。\n");
        sb.Append("拒绝：冲突字段保留你的修改，其余内容照常合并。");
        return sb.ToString();
    }

    private static string ClipConflictPreview(string text)
    {
        var one = (text ?? "").Replace("\r", "").Replace("\n", " ").Trim();
        return one.Length <= 30 ? one : one[..30] + "…";
    }

    private async Task<string> SaveLesson(WholeLesson lesson, CoursewareTags tags, object? gen = null, LessonPack? forcePack = null, bool forceFresh = false, DeckSources? sources = null, CancellationToken ct = default)
    {
        var src = sources ?? BuildSources();
        var baseName = SafeName(lesson.Title);
        // 默认落到章节目录（第6章 几何图形）；旧版还躺在「整课课件」根目录的，顺带搬过去再覆盖
        var folder = CoursewareStore.WholeLessonFolder(tags);
        var legacy = Path.Combine(WholeFolder(), $"整课-{baseName}.html");
        // 正在编辑的那份已经在目标目录里时，不用再去动根目录的同名旧版
        var editingSame = _replacePath.Length > 0 && IsSameLesson(_replacePath, baseName, lesson.Title)
            && string.Equals(Path.GetDirectoryName(_replacePath), folder, StringComparison.OrdinalIgnoreCase);
        if (!editingSame && File.Exists(legacy) && IsSameLesson(legacy, baseName, lesson.Title))
        {
            var adopted = CoursewareStore.AdoptIntoFolder(legacy, folder);
            if (string.Equals(_replacePath, legacy, StringComparison.OrdinalIgnoreCase)) _replacePath = adopted;
            folder = Path.GetDirectoryName(adopted) ?? folder;
        }
        Directory.CreateDirectory(folder);
        var html = WholeLessonHtml.Build(lesson);
        var packTopic = TopicBox.Text.Trim();
        var pack = forcePack ?? _linkedPlan ?? _pack ?? LessonPack.FromContext(packTopic.Length > 0 ? packTopic : lesson.Title, tags);
        // 内容完全相同就复用库里那份，改名保存不再堆出"同内容不同名"的副本
        if (CoursewareStore.FindSameContent(html) is { } same)
        {
            _lastSavedReused = true;
            // 复用旧文件时也把它挂到当前备课包，避免同课资料对不上
            try { LessonPack.Attach(same, pack); } catch { /* 挂不上不影响课件 */ }
            // 复用的是旧文件：把这次配套的外部 yaml / md 快照补进它的 sidecar，下次播放 / 重新生成才认得出
            if (src.HasAny) DeckSources.PatchSidecar(Path.ChangeExtension(same, ".json"), src);
            return same;
        }
        _lastSavedReused = false;
        // 同一课时重新生成：覆盖同名文件（云端始终是同一条记录，各台电脑看到的文件名一致），
        // 不再堆出带时间戳的副本；文件正被播放占用时自动退到带序号的名字。
        // 但课题已经改成另一课时（重新生成 5.1.1 时导入了 5.1.2 的规格），就不能再写回原文件。
        var replace = _replacePath.Length > 0 && IsSameLesson(_replacePath, baseName, lesson.Title)
            ? _replacePath
            : "";
        if (_replacePath.Length > 0 && replace.Length == 0)
        {
            _replacePath = "";
            Step("课题已换，原课件保留不动（新课件另存一份）");
        }
        // 同名课件已存在且这次不是「重新生成同一份」：不做静默覆盖。
        // 标题来自 lesson.yaml 的 meta.title，很容易撞上同一节课；悄悄覆盖会丢掉老师改过的版本。
        var fresh = false;
        var sameNamePath = Path.Combine(folder, $"整课-{baseName}.html");
        if (replace.Length == 0 && File.Exists(sameNamePath))
        {
            if (forceFresh)
            {
                fresh = true;
                Step("同名课件已存在，按批量选择另存为新文件（原文件保留）");
            }
            else if (_agentSaveMode)
            {
                fresh = true;
                Step("同名课件已存在，助手自动另存为新文件（原文件保留）");
            }
            else
            {
                var ans = MessageBox.Show(
                    $"已存在同名课件：\n整课-{baseName}.html\n\n是：覆盖它（保留你在课件编辑器里的修改并合并新内容）\n否：另存为 整课-{baseName} (2).html",
                    "同名课件", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                fresh = ans != MessageBoxResult.Yes;
                Step(fresh ? "同名课件已存在，另存为新文件（原文件保留）" : "同名课件已存在，按选择覆盖");
            }
        }
        // 要覆盖的旧课件：sidecar 里的 lesson JSON 是唯一真源，用三方合并保留老师在编辑器里的修改
        var overwriteTarget = replace.Length > 0
            ? replace
            : (!fresh && File.Exists(sameNamePath) ? sameNamePath : "");
        var preservedEdits = false;
        var resolvedConflicts = 0;
        JsonNode? oldSourcesJson = null;
        JsonNode? mergePending = null;
        if (overwriteTarget.Length > 0 && File.Exists(overwriteTarget))
        {
            oldSourcesJson = LessonMerge.ReadSidecarSources(overwriteTarget);
            var oldLesson = LessonMerge.LoadFromSidecar(overwriteTarget);
            if (oldLesson is not null)
            {
                var oldYaml = LessonMerge.ReadSidecarYaml(overwriteTarget, out var oldYamlPath);
                var baseDir = oldYamlPath.Length > 0
                    ? Path.GetDirectoryName(oldYamlPath) ?? ""
                    : Path.GetDirectoryName(overwriteTarget) ?? "";
                var conflicts = LessonMerge.FindConflicts(oldLesson, lesson, oldYaml, baseDir);
                MergeChoice? choice = null;
                if (conflicts.Count > 0)
                {
                    if (_agentSaveMode)
                    {
                        // 助手修订：改走对话区确认卡（不弹模态窗）；拒绝 = 保留编辑器里的修改，其余照常合并
                        var decision = await AgentPanel.ConfirmAsync(
                            "deck.conflict",
                            "覆盖课件编辑器里的修改",
                            BuildConflictSummary(conflicts),
                            "本次 yaml 与课件编辑器里的修改冲突；覆盖老师编辑属于高风险操作，需要老师确认。选择「本会话总是允许」后本次会话的冲突不再询问",
                            ct);
                        if (decision == "deny")
                        {
                            choice = new MergeChoice();
                            Step("冲突字段按确认卡保留课件编辑器里的修改，其余内容照常合并");
                        }
                        else
                        {
                            choice = new MergeChoice { AllUseYaml = true };
                            Step("冲突字段按确认卡采用本次 yaml 更新");
                        }
                        resolvedConflicts = conflicts.Count;
                    }
                    else
                    {
                        var dlgOwner = IsVisible
                            ? this
                            : System.Windows.Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible && w.IsActive);
                        choice = MergeConflictWindow.Ask(dlgOwner, conflicts);
                        if (choice is null)
                        {
                            // 取消覆盖：原课件保持不动，本次另存为新文件
                            replace = "";
                            fresh = true;
                            _replacePath = "";
                            Step("已取消合并：原课件保持不动，本次另存为新文件");
                        }
                        else resolvedConflicts = conflicts.Count;
                    }
                }
                if (choice is not null || conflicts.Count == 0)
                {
                    mergePending = LessonMerge.PendingNode(conflicts, choice);
                    var mergedLesson = LessonMerge.MergeWithExisting(oldLesson, lesson, oldYaml, baseDir, out var changed, choice);
                    if (changed)
                    {
                        lesson = mergedLesson;
                        html = WholeLessonHtml.Build(lesson);
                        preservedEdits = true;
                    }
                }
            }
        }
        var path = replace.Length > 0
            ? replace
            : fresh
                ? CoursewareStore.WriteDocFileFresh(folder, $"整课-{baseName}", html)
                : CoursewareStore.WriteDocFile(folder, $"整课-{baseName}", html);
        if (replace.Length > 0) File.WriteAllText(path, html, new UTF8Encoding(false));
        try
        {
            var sidecar = new
            {
                pack_id = pack.Id,
                pack_role = "whole",
                pack_title = pack.Title,
                title = lesson.Title,
                grade = lesson.Grade,
                subject = lesson.Subject,
                duration = lesson.Duration,
                slides = lesson.Cycles.Sum(c => c.Slides.Count),
                cycles = lesson.Cycles.Count,
                term = tags.Term,
                textbook = tags.Textbook,
                chapter = tags.ChapterId,
                chapter_name = tags.ChapterName,
                chapter_path = tags.ChapterPath.Split('/', StringSplitOptions.RemoveEmptyEntries),
                createdAt = DateTime.Now.ToString("o"),
                html = Path.GetFileName(path),
                // 生成环境：模型 / 端点 / 耗时 / 调用次数 / token / 开关 —— 下次想复现同一份课件时按它来
                gen,
                // 结构化原文：以后逐页编辑时按它重建 HTML，而不是让模型整份重来
                lesson,
                // 配套外部源文件（lesson.yaml / 教案 MD）的快照与哈希：播放时据此发现外部升级。
                // 修订 / 模型重写没有新的外部 yaml 时沿用旧快照（作为后续升级合并的基线）
                sources = src.HasAny ? src.ToJson() : oldSourcesJson ?? src.ToJson(),
                // 冲突选择保留老师后仍跳过的 yaml 更新（课件库显示角标提醒）
                mergePending,
            };
            LessonPack.SaveManifest(pack);
            TeachingContext.WriteSidecar(path, sidecar, "whole");
        }
        catch { /* 元数据失败不影响课件 */ }
        if (preservedEdits)
        {
            _lastLesson = lesson;
            Step(resolvedConflicts > 0
                ? $"已合并保留课件编辑器里的修改（{resolvedConflicts} 处冲突按你的选择处理）"
                : "已合并保留课件编辑器里的修改（自由图形 / 图片 / 排版 / 文字等）");
        }
        return path;
    }

    /// <summary>本次产出用到的外部 lesson.yaml / 教案 MD 快照（没有外部文件时为空）。</summary>
    private DeckSources BuildSources()
    {
        var yamlPath = _planDocPath.Length > 0 && File.Exists(_planDocPath) &&
                       string.Equals(_planDocUsedPath, _planDocPath, StringComparison.OrdinalIgnoreCase)
            ? _planDocPath : "";
        var yamlText = yamlPath.Length > 0 ? _planDocUsedText : "";
        return DeckSources.Build(yamlPath, yamlText, _sourceDocPath, _sourceDocText);
    }

    // ==================== 课件库 ====================

    private static string WholeFolder()
    {
        var dir = Path.Combine(AppSettings.GetLessonFolder(), "整课课件");
        try { Directory.CreateDirectory(dir); } catch { /* 目录不可用时由保存提示 */ }
        return dir;
    }

    /// <summary>这份整课课件会写到哪个目录：默认章节目录；旧版还在「整课课件」根目录的就顺带搬进章节目录。</summary>
    private static string TargetFolder(CoursewareTags tags, string baseName, string title)
    {
        var folder = CoursewareStore.WholeLessonFolder(tags);
        var legacy = Path.Combine(WholeFolder(), $"整课-{baseName}.html");
        if (!File.Exists(legacy) || !IsSameLesson(legacy, baseName, title)) return folder;
        var adopted = CoursewareStore.AdoptIntoFolder(legacy, folder);
        return Path.GetDirectoryName(adopted) ?? folder;
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in name.Trim())
            sb.Append(invalid.Contains(c) || c == '\\' || c == '/' ? '_' : c);
        var text = sb.ToString().Trim().TrimEnd('.');
        if (text.Length == 0) text = "整课课件";
        return text.Length > 32 ? text[..32] : text;
    }

    private async void LoadLibrary() => await LoadLibraryCoreAsync();

    private async Task LoadLibraryCoreAsync()
    {
        if (_libraryLoading) return;
        _libraryLoading = true;
        try
        {
            // 与课件库同一个数据源：整课课件被拖进自建文件夹后，这里照样能看到
            var items = await Task.Run(() => CoursewareStore.Scan()
                .Where(x => x.Kind == "whole")
                .ToList());
            items.Sort((a, b) => b.Modified.CompareTo(a.Modified));
            _items = items;
            ApplyFilter();
            if (!_stateRestored)
            {
                _stateRestored = true;
                RestoreLessonUiState();
            }
        }
        finally { _libraryLoading = false; }
    }

    /// <summary>恢复上次离开整课窗口时的状态：选中的课件与页面（关闭窗口 / 重启 Nova 后接着看）。</summary>
    private void RestoreLessonUiState()
    {
        try
        {
            var prefs = AgentUiPrefs.Load();
            var savedPath = (prefs.WholeLessonPath ?? "").Trim();
            if (savedPath.Length == 0) return;
            var hit = _items.FirstOrDefault(x => string.Equals(x.Path, savedPath, StringComparison.OrdinalIgnoreCase));
            if (hit is null)
            {
                // 课件被移动 / 改名：按文件名兜底找一下
                var name = Path.GetFileName(savedPath);
                hit = _items.FirstOrDefault(x => string.Equals(Path.GetFileName(x.Path), name, StringComparison.OrdinalIgnoreCase));
            }
            if (hit is null || !File.Exists(hit.Path)) return;
            _restoringState = true;
            try
            {
                _agentSelectedPage = (prefs.WholeLessonPage ?? "").Trim();
                SelectLesson(hit.Path);
            }
            finally { _restoringState = false; }
            if (!_canvasMode) _ = ShowCanvasAsync(hit.Path);
        }
        catch { /* 恢复失败按默认空状态启动 */ }
    }

    /// <summary>保存整课窗口离开时的课件与页面选中状态（每次切换课件 / 页面都保存，防止异常退出丢状态）。</summary>
    private void SaveLessonUiState()
    {
        if (_restoringState) return;
        try
        {
            var prefs = AgentUiPrefs.Load();
            var path = !string.IsNullOrWhiteSpace(_canvasPath) && File.Exists(_canvasPath) ? _canvasPath : "";
            if (path.Length == 0 && !string.IsNullOrWhiteSpace(_lastPath) && File.Exists(_lastPath)) path = _lastPath;
            if (path.Length > 0) prefs.WholeLessonPath = path;
            var page = path.Length > 0 &&
                       string.Equals(_canvasItemsPath, path, StringComparison.OrdinalIgnoreCase) &&
                       CanvasPageList.SelectedItem is CanvasPageItem selected
                ? selected.Title
                : _agentSelectedPage;
            if (!string.IsNullOrWhiteSpace(page)) prefs.WholeLessonPage = page;
            AgentUiPrefs.Save();
        }
        catch { /* 记不住状态不影响使用 */ }
    }

    private void ApplyFilter()
    {
        var q = (SearchBox?.Text ?? "").Trim();
        var view = q.Length == 0
            ? _items
            : _items.Where(x => x.Title.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        LessonList.ItemsSource = view;
        CountText.Text = view.Count == _items.Count ? $"{view.Count} 份" : $"{view.Count} / {_items.Count} 份";
        if (EmptyHint is not null)
            EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (SearchPlaceholder is not null)
            SearchPlaceholder.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void RequirementBox_TextChanged(object sender, TextChangedEventArgs e)
        => RequirementPlaceholder.Visibility = RequirementBox.Text.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        LoadLibrary();
        StatusText.Text = "已刷新课件库";
    }

    private void SelectLesson(string path)
    {
        var hit = _items.FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        if (hit is null) return;
        LessonList.SelectedItem = hit;
        LessonList.ScrollIntoView(hit);
    }

    /// <summary>在课件库里选中一份课时，把它的生成环境显示出来（模型 / 耗时 / 调用次数 / token）。</summary>
    private void LessonList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LessonList.SelectedItem is not CoursewareItem item) return;
        var info = ReadGenSummary(item.Path);
        if (info.Length > 0) StatusText.Text = info;
        // 选中即切换助手的「当前课件」目标：老师点哪份，大模型就改哪份
        TrySyncAgentTarget(item);
        // 选中一份课件 → 中间切到画布（页缩略图 + 大图预览）；生成过程中不打断
        TryShowCanvasForSelection();
    }

    private void TrySyncAgentTarget(CoursewareItem item)
    {
        if (_busy || string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path)) return;
        if (string.Equals(_lastPath, item.Path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_replacePath, item.Path, StringComparison.OrdinalIgnoreCase))
            return;
        var lesson = CoursewareLibraryWindow.LoadLesson(item.Path);
        if (lesson is null || lesson.Cycles.Count == 0) return;
        _lastPath = item.Path;
        _replacePath = item.Path;
        _lastLesson = lesson;
        _planDocPath = "";
        _planDocText = DeckYaml.Write(lesson);
        if (!_restoringState) _agentSelectedPage = "";
        try { AgentPanel.RefreshContext(); } catch { /* 面板未就绪 */ }
        SaveLessonUiState();
    }

    private static string ReadGenSummary(string htmlPath)
    {
        try
        {
            var side = Path.ChangeExtension(htmlPath, ".json");
            if (!File.Exists(side)) return "";
            using var doc = JsonDocument.Parse(File.ReadAllText(side));
            if (!doc.RootElement.TryGetProperty("gen", out var g)) return "";
            var model = g.TryGetProperty("model", out var m) ? m.GetString() ?? "" : "";
            var calls = g.TryGetProperty("calls", out var c) && c.TryGetInt32(out var cv) ? cv : 0;
            var sec = g.TryGetProperty("seconds", out var s) && s.TryGetDouble(out var sv) ? sv : 0;
            var tok = g.TryGetProperty("totalTokens", out var t) && t.TryGetInt32(out var tv) ? tv : 0;
            var parts = new List<string>();
            if (model.Length > 0) parts.Add("模型 " + model);
            if (sec > 0) parts.Add($"用时 {(int)(sec / 60)} 分 {(int)Math.Round(sec % 60)} 秒");
            if (calls > 0) parts.Add($"{calls} 次调用");
            if (tok > 0) parts.Add($"{tok:n0} tokens");
            return parts.Count > 0 ? "生成环境：" + string.Join(" · ", parts) : "";
        }
        catch { return ""; }
    }

    private List<CoursewareItem> SelectedItems()
        => LessonList.SelectedItems.Cast<CoursewareItem>().ToList();

    private void LessonList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LessonList.SelectedItem is CoursewareItem item) OpenPlayer(item.Path);
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (LessonList.SelectedItem is CoursewareItem item) OpenPlayer(item.Path);
        else StatusText.Text = "先在左边选一份课件。";
    }

    private void ResultPlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPath is { Length: > 0 } path && File.Exists(path)) OpenPlayer(path);
    }

    private void ResultEditButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPath is not { Length: > 0 } path || !File.Exists(path))
        {
            StatusText.Text = "还没有可编辑的课件，先生成一份。";
            return;
        }
        try { _editor?.Close(); } catch { /* 已关闭 */ }
        _editor = new CoursewareEditorWindow(path);
        _editor.Closed += (_, _) => _editor = null;
        _editor.Show();
    }

    // ══════════════════ 共享 / 归类 / 管理 ══════════════════

    private void MenuPlay_Click(object sender, RoutedEventArgs e) => PlayButton_Click(sender, e);

    /// <summary>右键旧课件：课题 / 要求 / 开关 / 模型照原记录回填，点生成后覆盖它。</summary>
    private void MenuRegen_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            StatusText.Text = "正在生成，等这一次完成后再切换。";
            return;
        }
        if (LessonList.SelectedItem is not CoursewareItem item)
        {
            StatusText.Text = "先在左边选一份课件。";
            return;
        }
        SeedRegenerate(item);
        ApplyRegenSeed();
        TopicBox.Focus();
    }

    /// <summary>右键「编辑内容」与下方「编辑选中」同一个入口：打开可视化课件编辑器。</summary>
    private void MenuEdit_Click(object sender, RoutedEventArgs e)
    {
        if (LessonList.SelectedItem is not CoursewareItem item)
        {
            StatusText.Text = "先在左边选一份课件。";
            return;
        }
        OpenEditor(item);
    }

    private void MenuPreview_Click(object sender, RoutedEventArgs e)
    {
        if (LessonList.SelectedItem is not CoursewareItem item) return;
        if (Owner is MainWindow main) main.OpenUrlInNewTab(new Uri(item.Path).AbsoluteUri);
        else OpenPlayer(item.Path);
    }

    private void MenuShareGroup_Click(object sender, RoutedEventArgs e) => ShareSelected("group");
    private void MenuShareGrade_Click(object sender, RoutedEventArgs e) => ShareSelected("grade");
    private void MenuShareSchool_Click(object sender, RoutedEventArgs e) => ShareSelected("school");

    private void ShareSelected(string scope)
    {
        var targets = SelectedItems()
            .Select(x => new CoursewareShareTarget(x.Path, x.Title, x.Tags))
            .ToList();
        CoursewareActions.OpenShareMenu(this, LessonList, targets, CurrentTags(), m => StatusText.Text = m);
    }

    private void ShareResultButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPath is not { Length: > 0 } path || !File.Exists(path))
        {
            StatusText.Text = "还没有生成好的课件";
            return;
        }
        var tags = _lastTags ?? CurrentTags();
        CoursewareActions.OpenShareMenu(this, ShareResultButton,
            [new CoursewareShareTarget(path, System.IO.Path.GetFileNameWithoutExtension(path), tags)],
            tags, m => StatusText.Text = m);
    }

    private void MenuSharedLibrary_Click(object sender, RoutedEventArgs e)
        => CoursewareActions.OpenSharedLibrary(this);

    private async void MenuTag_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = await CoursewareActions.ApplyTagsAsync(SelectedItems(), CurrentTags());
        LoadLibrary();
    }

    private async void MenuRename_Click(object sender, RoutedEventArgs e)
    {
        var (message, path) = await CoursewareActions.RenameAsync(this, SelectedItems());
        if (message.Length > 0) StatusText.Text = message;
        if (path.Length == 0) return;
        LoadLibrary();
        SelectLesson(path);
    }

    private async void MenuDelete_Click(object sender, RoutedEventArgs e)
    {
        var message = await CoursewareActions.DeleteAsync(this, SelectedItems());
        if (message.Length == 0) return;
        ResultPanel.Visibility = Visibility.Collapsed;
        _lastPath = null;
        _lastTags = null;
        LoadLibrary();
        if (_canvasMode) ShowForm();
        StatusText.Text = message;
    }

    private void MenuShowInFolder_Click(object sender, RoutedEventArgs e)
        => CoursewareActions.ShowInFolder(SelectedItems().FirstOrDefault(), m => StatusText.Text = m);

    private void OpenLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        CoursewareActions.OpenLibrary(this);
        LoadLibrary();
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
        => CoursewareActions.ShowInFolder(SelectedItems().FirstOrDefault(), m => StatusText.Text = m);

    /// <summary>同一时间只保留一个课堂播放窗口，避免多个 WebView2 抢同一个用户数据目录。</summary>
    private void OpenPlayer(string path)
    {
        try { _player?.Close(); } catch { /* 已关闭 */ }
        _player = new LessonPlayerWindow(path);
        _player.Closed += (_, _) => _player = null;
        _player.Show();
    }

    /// <summary>课件编辑器：同一套渲染器上叠编辑层，保存时写回 sidecar 并重生成 HTML。</summary>
    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItems().FirstOrDefault();
        if (item is null)
        {
            StatusText.Text = "先在左侧选中一份课件，再点「编辑选中」。";
            return;
        }
        OpenEditor(item);
    }

    private void OpenEditor(CoursewareItem item)
    {
        // 没有 .json 也能编辑：编辑器会退回读 HTML 里内嵌的 D，保存时补写 sidecar。
        // 原来这里直接拒绝并叫老师「重新生成一份」，白花一次模型钱。
        if (!File.Exists(Path.ChangeExtension(item.Path, ".json")))
        {
            WholeLesson? embedded = null;
            try { embedded = WholeLessonHtml.LessonFromEmbeddedHtml(File.ReadAllText(item.Path)); }
            catch { /* 读不出来就当不支持 */ }
            if (embedded is null)
            {
                StatusText.Text = "这份课件没有结构化数据（.json），也无法从内嵌数据还原；整课 / 讲评课件才支持可视化编辑。";
                return;
            }
        }
        try { _editor?.Close(); } catch { /* 已关闭 */ }
        _editor = new CoursewareEditorWindow(item.Path);
        _editor.Closed += (_, _) => _editor = null;
        _editor.Show();
    }

    private static string ComboText(ComboBox box) => box.SelectedItem switch
    {
        ComboBoxItem { Content: { } content } => content.ToString() ?? "",
        string s => s,
        null => "",
        var other => other.ToString() ?? "",
    };

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    // ==================== 中间画布（页缩略图 + 选中页大图预览） ====================

    private sealed class CanvasPageItem
    {
        public int Index { get; init; }
        public string Title { get; init; } = "";
        public string ImagePath { get; init; } = "";
        public BitmapImage? Thumb { get; init; }
        public string Label => $"{Index}. {Title}";
    }

    private bool _canvasMode;
    private bool _canvasBinding;
    private string _canvasPath = "";
    private string _canvasLessonKey = "";
    private string _canvasRenderingKey = "";
    private string _canvasItemsPath = "";
    private List<CanvasPageItem> _canvasItems = [];
    private CancellationTokenSource? _canvasCts;
    private readonly Dictionary<string, List<CanvasPageItem>> _canvasCache = new(StringComparer.OrdinalIgnoreCase);
    private WholeLesson? _canvasLesson;
    private readonly Dictionary<string, BitmapImage> _canvasPreviewCache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _canvasPreviewCts;
    private string _canvasPreviewRenderingKey = "";

    private string CanvasPath()
    {
        if (LessonList.SelectedItem is CoursewareItem item && File.Exists(item.Path)) return item.Path;
        if (_lastPath is { Length: > 0 } p && File.Exists(p)) return p;
        return "";
    }

    private void TryShowCanvasForSelection()
    {
        if (_busy) return;
        var path = CanvasPath();
        if (path.Length == 0) return;
        _ = ShowCanvasAsync(path);
    }

    private void ShowForm()
    {
        _canvasMode = false;
        try { _canvasPreviewCts?.Cancel(); } catch { /* 忽略 */ }
        _canvasPreviewRenderingKey = "";
        CanvasLoading.Visibility = Visibility.Collapsed;
        CanvasLayer.Visibility = Visibility.Collapsed;
        FormLayer.Visibility = Visibility.Visible;
        try { TopicBox.Focus(); } catch { /* 焦点失败不影响 */ }
    }

    private void FormCanvasButton_Click(object sender, RoutedEventArgs e)
    {
        var path = CanvasPath();
        if (path.Length == 0)
        {
            StatusText.Text = "先从左边选一份课件，或先生成一份。";
            return;
        }
        _ = ShowCanvasAsync(path);
    }

    private void CanvasNewLesson_Click(object sender, RoutedEventArgs e) => ShowForm();

    private void CanvasPlay_Click(object sender, RoutedEventArgs e)
    {
        if (_canvasPath.Length > 0 && File.Exists(_canvasPath)) OpenPlayer(_canvasPath);
    }

    private void CanvasEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_canvasPath.Length == 0 || !File.Exists(_canvasPath)) return;
        OpenEditorForPath(_canvasPath);
    }

    private void OpenEditorForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try { _editor?.Close(); } catch { /* 已关闭 */ }
        _editor = new CoursewareEditorWindow(path);
        _editor.Closed += (_, _) => _editor = null;
        _editor.Show();
    }

    private async Task ShowCanvasAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        if (!string.Equals(_canvasPath, path, StringComparison.OrdinalIgnoreCase))
        {
            try { _canvasPreviewCts?.Cancel(); } catch { /* 忽略 */ }
            _canvasPreviewRenderingKey = "";
        }
        _canvasMode = true;
        _canvasPath = path;
        CanvasLayer.Visibility = Visibility.Visible;
        FormLayer.Visibility = Visibility.Collapsed;

        WholeLesson? lesson = null;
        try { lesson = CoursewareLibraryWindow.LoadLesson(path); } catch { /* 读不出再用内存里的 */ }
        if (lesson is null || lesson.Cycles.Count == 0)
        {
            if (_lastLesson is not null && string.Equals(_lastPath, path, StringComparison.OrdinalIgnoreCase))
                lesson = _lastLesson;
        }
        if (lesson is null || lesson.Cycles.Count == 0)
        {
            _canvasLesson = null;
            CanvasLoading.Visibility = Visibility.Collapsed;
            CanvasTitle.Text = "课件画布";
            CanvasMeta.Text = "";
            CanvasPageList.ItemsSource = null;
            CanvasPreview.Source = null;
            CanvasHint.Text = "读不出这份课件的数据";
            CanvasHint.Visibility = Visibility.Visible;
            return;
        }

        _canvasLesson = lesson;
        var pages = lesson.Cycles.Sum(c => c.Slides.Count);
        CanvasTitle.Text = lesson.Title;
        CanvasMeta.Text = $"{lesson.Grade} · {lesson.Subject} · {lesson.Cycles.Count} 个环节 · {pages} 页 · {Path.GetFileName(path)}";

        var ticks = File.GetLastWriteTimeUtc(path).Ticks;
        var key = path + "|" + ticks;
        if (_canvasCache.TryGetValue(key, out var cached) && cached.Count > 0)
        {
            _canvasItems = cached;
            _canvasItemsPath = path;
            BindCanvasPages(cached);
            return;
        }
        if (string.Equals(_canvasLessonKey, key, StringComparison.OrdinalIgnoreCase) && _canvasItems.Count > 0)
        {
            BindCanvasPages(_canvasItems);
            return;
        }
        if (string.Equals(_canvasRenderingKey, key, StringComparison.OrdinalIgnoreCase))
            return; // 同一版正在渲染

        try { _canvasCts?.Cancel(); } catch { /* 忽略 */ }
        _canvasCts = new CancellationTokenSource();
        var ct = _canvasCts.Token;
        _canvasRenderingKey = key;
        CanvasHint.Visibility = Visibility.Collapsed;
        var baseMeta = CanvasMeta.Text;

        // 同一份课件之前显示过的缩略图：模型修改后多数页没变，先留着当占位，不整屏清空等重渲染
        var stale = _canvasItems.Count > 0 &&
                    string.Equals(_canvasItemsPath, path, StringComparison.OrdinalIgnoreCase)
            ? _canvasItems : null;
        var plan = DeckRenderService.PlanCanvasThumbs(lesson, 960, 540);
        if (plan.Count == 0)
        {
            CanvasPageList.ItemsSource = null;
            CanvasPreview.Source = null;
            CanvasLoading.Visibility = Visibility.Collapsed;
            CanvasHint.Text = "页面预览生成失败：没有页面";
            CanvasHint.Visibility = Visibility.Visible;
            _canvasRenderingKey = "";
            return;
        }
        var missingCount = plan.Count(p => !p.Cached);
        var instant = missingCount == 0 || stale is not null;
        if (instant)
        {
            // 已缓存页 + 旧画面占位立即上屏；缺的页在后台只补渲染内容有变化的页
            var initial = BuildCanvasItems(plan, stale);
            _canvasItems = initial;
            _canvasItemsPath = path;
            if (missingCount == 0)
            {
                _canvasLessonKey = key;
                _canvasCache[key] = initial;
                TrimCanvasCache(key);
                _canvasRenderingKey = "";
                BindCanvasPages(initial);
                return;
            }
            BindCanvasPages(initial, renderHi: false);
        }
        else
        {
            CanvasPageList.ItemsSource = null;
            CanvasPreview.Source = null;
            // 分析 / 预览进度盖在画布内容区正中，而不是只在角落显示一小行字
            CanvasLoadingTitle.Text = "正在分析课件";
            CanvasLoadingText.Text = $"正在生成页面预览（共 {pages} 页，首次打开会稍慢）…";
            CanvasLoadingBar.IsIndeterminate = true;
            CanvasLoading.Visibility = Visibility.Visible;
        }

        try
        {
            // 只渲染缓存未命中的页（960×540 缩略图；画布只看外观，不做版面量测）
            var renderPath = path;
            var (slots, err) = await DeckRenderService.RenderCanvasThumbsAsync(
                lesson, renderPath, 960, 540, null, ct,
                onProgress: (done, total) =>
                {
                    if (!_canvasMode || !string.Equals(_canvasPath, renderPath, StringComparison.OrdinalIgnoreCase)) return;
                    if (instant) CanvasMeta.Text = $"{baseMeta} · 正在更新预览 {done}/{total}…";
                    else CanvasLoadingText.Text = $"正在分析课件页面 {done}/{total}…";
                });
            if (ct.IsCancellationRequested || !_canvasMode ||
                !string.Equals(_canvasPath, path, StringComparison.OrdinalIgnoreCase)) return;
            CanvasMeta.Text = baseMeta;
            if (slots is null || slots.Count == 0)
            {
                if (!instant)
                {
                    CanvasLoading.Visibility = Visibility.Collapsed;
                    CanvasHint.Text = "页面预览生成失败：" + (err.Length > 0 ? err : "没有页面");
                    CanvasHint.Visibility = Visibility.Visible;
                }
                else if (err.Length > 0)
                {
                    StatusText.Text = "页面预览更新失败：" + err;
                }
                return;
            }
            var items = BuildCanvasItems(slots, stale);
            if (items.Count == 0 || (!instant && items.All(x => x.Thumb is null)))
            {
                CanvasLoading.Visibility = Visibility.Collapsed;
                CanvasHint.Text = "页面预览生成失败";
                CanvasHint.Visibility = Visibility.Visible;
                return;
            }
            _canvasLessonKey = key;
            _canvasItems = items;
            _canvasItemsPath = path;
            _canvasCache[key] = items;
            TrimCanvasCache(key);
            _canvasRenderingKey = "";
            BindCanvasPages(items);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            CanvasMeta.Text = baseMeta;
            if (_canvasMode && string.Equals(_canvasPath, path, StringComparison.OrdinalIgnoreCase))
            {
                if (instant)
                {
                    StatusText.Text = "页面预览更新失败：" + ex.GetBaseException().Message;
                }
                else
                {
                    CanvasLoading.Visibility = Visibility.Collapsed;
                    CanvasHint.Text = "页面预览生成失败：" + ex.GetBaseException().Message;
                    CanvasHint.Visibility = Visibility.Visible;
                }
            }
        }
        finally
        {
            if (string.Equals(_canvasRenderingKey, key, StringComparison.OrdinalIgnoreCase))
                _canvasRenderingKey = "";
        }
    }

    /// <summary>用缓存槽 + 旧画面占位拼出缩略图列表：缓存命中的页用新图，未命中的先用同一份课件的旧缩略图顶上。</summary>
    private static List<CanvasPageItem> BuildCanvasItems(IReadOnlyList<DeckCanvasSlot> slots, IReadOnlyList<CanvasPageItem>? stale)
    {
        var items = new List<CanvasPageItem>();
        var sameCount = stale is not null && stale.Count == slots.Count;
        foreach (var slot in slots)
        {
            BitmapImage? thumb = null;
            var imagePath = slot.ImagePath;
            if (slot.Cached && File.Exists(slot.ImagePath))
            {
                thumb = LoadBitmap(slot.ImagePath, 320);
            }
            else if (stale is not null)
            {
                var old = stale.FirstOrDefault(x => string.Equals(x.Title, slot.Title, StringComparison.OrdinalIgnoreCase))
                          ?? (sameCount && slot.Index >= 1 && slot.Index <= stale.Count ? stale[slot.Index - 1] : null);
                if (old is not null)
                {
                    thumb = old.Thumb;
                    if (old.ImagePath.Length > 0) imagePath = old.ImagePath;
                }
            }
            items.Add(new CanvasPageItem
            {
                Index = slot.Index,
                Title = slot.Title,
                ImagePath = imagePath,
                Thumb = thumb,
            });
        }
        return items;
    }

    private void TrimCanvasCache(string keepKey)
    {
        if (_canvasCache.Count <= 6) return;
        var drop = _canvasCache.Keys
            .Where(k => !string.Equals(k, keepKey, StringComparison.OrdinalIgnoreCase))
            .Take(_canvasCache.Count - 6)
            .ToList();
        foreach (var d in drop) _canvasCache.Remove(d);
    }

    private void BindCanvasPages(List<CanvasPageItem> items, bool renderHi = true)
    {
        _canvasBinding = true;
        try
        {
            CanvasPageList.ItemsSource = null;
            CanvasPageList.ItemsSource = items;
            var want = _agentSelectedPage;
            var pick = items.FirstOrDefault(x => string.Equals(x.Title, want, StringComparison.OrdinalIgnoreCase)) ?? items[0];
            CanvasPageList.SelectedItem = pick;
            ShowCanvasPreview(pick, renderHi);
            if (pick is not null && !string.Equals(_agentSelectedPage, pick.Title, StringComparison.Ordinal))
            {
                _agentSelectedPage = pick.Title;
                AgentPanel.RefreshContext();
            }
        }
        finally
        {
            _canvasBinding = false;
            CanvasLoading.Visibility = Visibility.Collapsed;
            CanvasHint.Visibility = Visibility.Collapsed;
        }
        SaveLessonUiState();
    }

    private void CanvasPageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_canvasBinding) return;
        if (CanvasPageList.SelectedItem is not CanvasPageItem item) return;
        ShowCanvasPreview(item);
        _agentSelectedPage = item.Title;
        AgentPanel.RefreshContext();
        SaveLessonUiState();
    }

    private void ShowCanvasPreview(CanvasPageItem? item, bool renderHi = true)
    {
        if (item is null)
        {
            CanvasPreview.Source = null;
            return;
        }
        var key = CanvasPreviewKey(item.Index);
        if (key.Length > 0 && _canvasPreviewCache.TryGetValue(key, out var cached))
        {
            CanvasPreview.Source = cached;
            CanvasHint.Visibility = Visibility.Collapsed;
            return;
        }
        // 先拿缩略图放大占位（立即有画面），再在后台按大窗口比例渲染一张高清页替换
        CanvasPreview.Source = LoadBitmap(item.ImagePath, 1600);
        if (CanvasPreview.Source is null)
        {
            CanvasHint.Text = "预览图读取失败";
            CanvasHint.Visibility = Visibility.Visible;
        }
        else CanvasHint.Visibility = Visibility.Collapsed;
        // 缩略图还在后台更新时先不排队渲染大图，等更新完重新绑定时再触发
        if (renderHi) _ = RenderCanvasPreviewHiAsync(item);
    }

    private string CanvasPreviewKey(int pageIndex)
    {
        if (_canvasLesson is null || string.IsNullOrWhiteSpace(_canvasPath) || !File.Exists(_canvasPath)) return "";
        try
        {
            var ticks = File.GetLastWriteTimeUtc(_canvasPath).Ticks;
            return $"{_canvasPath}|{ticks}|{pageIndex}";
        }
        catch { return ""; }
    }

    /// <summary>
    /// 中间大图按 1600×900 视口重新渲染：960×540 时模板里的 CSS 最小字号会把字相对放大得很大，
    /// 换到大窗口比例后字号/版式自动按全屏课件的样子适配。
    /// </summary>
    private async Task RenderCanvasPreviewHiAsync(CanvasPageItem item)
    {
        var lesson = _canvasLesson;
        var path = _canvasPath;
        var key = CanvasPreviewKey(item.Index);
        if (lesson is null || string.IsNullOrWhiteSpace(path) || key.Length == 0) return;
        if (_canvasPreviewCache.TryGetValue(key, out var cached))
        {
            if (StillShowingCanvasPage(path, item.Index)) CanvasPreview.Source = cached;
            return;
        }
        if (string.Equals(_canvasPreviewRenderingKey, key, StringComparison.OrdinalIgnoreCase)) return;
        try { _canvasPreviewCts?.Cancel(); } catch { /* 忽略 */ }
        _canvasPreviewCts = new CancellationTokenSource();
        var ct = _canvasPreviewCts.Token;
        _canvasPreviewRenderingKey = key;
        try
        {
            // 同样按页内容寻址缓存：未改动的页直接复用上次的高清图，改过的页才渲染
            var plan = DeckRenderService.PlanCanvasThumbs(lesson, 1600, 900);
            var slot = plan.FirstOrDefault(p => p.Index == item.Index);
            var imgPath = slot is not null && slot.Cached && File.Exists(slot.ImagePath) ? slot.ImagePath : "";
            if (imgPath.Length == 0)
            {
                var (pages, _) = await DeckRenderService.RenderCanvasThumbsAsync(
                    lesson, path + "#big", 1600, 900, [item.Index], ct);
                var pg = pages?.FirstOrDefault(p => p.Index == item.Index);
                if (pg is not null && pg.ImagePath.Length > 0 && File.Exists(pg.ImagePath)) imgPath = pg.ImagePath;
            }
            if (ct.IsCancellationRequested || !_canvasMode ||
                !string.Equals(_canvasPath, path, StringComparison.OrdinalIgnoreCase)) return;
            if (imgPath.Length == 0) return;
            var bmp = LoadBitmap(imgPath, 1920);
            if (bmp is null) return;
            _canvasPreviewCache[key] = bmp;
            if (_canvasPreviewCache.Count > 6)
            {
                foreach (var k in _canvasPreviewCache.Keys
                             .Where(k => !string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                             .Take(_canvasPreviewCache.Count - 6).ToList())
                    _canvasPreviewCache.Remove(k);
            }
            if (StillShowingCanvasPage(path, item.Index))
            {
                CanvasPreview.Source = bmp;
                CanvasHint.Visibility = Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException) { }
        catch { /* 高清渲染失败就保留缩略图放大画面 */ }
        finally
        {
            if (string.Equals(_canvasPreviewRenderingKey, key, StringComparison.OrdinalIgnoreCase))
                _canvasPreviewRenderingKey = "";
        }
    }

    private bool StillShowingCanvasPage(string path, int pageIndex)
        => _canvasMode && string.Equals(_canvasPath, path, StringComparison.OrdinalIgnoreCase)
           && CanvasPageList.SelectedItem is CanvasPageItem sel && sel.Index == pageIndex;

    private static BitmapImage? LoadBitmap(string path, int decodeWidth)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = Math.Max(64, decodeWidth);
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    // ==================== 课件助手（IAgentHost） ====================

    private string _agentSelectedPage = "";
    private bool _agentCollapsed;

    public string Scope => "courseware";
    public string? CoursewarePath =>
        !string.IsNullOrWhiteSpace(_replacePath) ? _replacePath :
        (!string.IsNullOrWhiteSpace(_lastPath) ? _lastPath : "");
    public string CoursewareTitle =>
        !string.IsNullOrWhiteSpace(_lastLesson?.Title) ? _lastLesson!.Title : TopicBox.Text.Trim();
    public string SelectedPage => _agentSelectedPage;

    public Task<string> GetCurrentYamlAsync(CancellationToken ct)
    {
        return OnUiAsync(() => Task.FromResult(CurrentYaml()));
    }

    public Task<AgentApplyOutcome> ApplyYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        return OnUiAsync(() => ApplyAgentYamlCoreAsync(yaml, source, note, ct, clearReplace: false));
    }

    public Task<AgentApplyOutcome> OpenCoursewareAsync(string path, CancellationToken ct)
    {
        return OnUiAsync(async () =>
        {
            if (_busy)
                return new AgentApplyOutcome { Ok = false, Error = "当前有生成/修改任务在运行，稍后再切换课件" };
            var full = "";
            try { full = Path.GetFullPath(path ?? ""); } catch { /* 非法路径 */ }
            if (full.Length == 0 || !File.Exists(full))
                return new AgentApplyOutcome { Ok = false, Error = "找不到这份课件：" + path };
            var lesson = CoursewareLibraryWindow.LoadLesson(full);
            if (lesson is null || lesson.Cycles.Count == 0)
                return new AgentApplyOutcome { Ok = false, Error = "这份资料不是可编辑的整课课件" };
            _replacePath = full;
            _lastPath = full;
            _lastLesson = lesson;
            _planDocPath = "";
            _planDocText = DeckYaml.Write(lesson);
            _agentSelectedPage = "";
            SetTopic(lesson.Title, "doc");
            SyncFormTagsFromLesson(full, lesson);
            LoadLibrary();
            SelectLesson(full);
            _ = ShowCanvasAsync(full);
            try { AgentPanel.RefreshContext(); } catch { /* 面板未就绪 */ }
            await Task.CompletedTask;
            return new AgentApplyOutcome { Ok = true, Path = full };
        });
    }

    /// <summary>把表单里的年级/学科/章节同步成指定课件的 sidecar 标签，避免给打开的课件保存时换错目录或丢章节 id。</summary>
    private void SyncFormTagsFromLesson(string path, WholeLesson lesson)
    {
        try
        {
            var grade = lesson.Grade;
            var subject = lesson.Subject;
            var chapterId = "";
            try
            {
                var side = Path.ChangeExtension(path, ".json");
                if (File.Exists(side) && JsonNode.Parse(File.ReadAllText(side)) is JsonObject o)
                {
                    if (o["grade"] is JsonValue gv && gv.TryGetValue<string>(out var gs) && gs.Length > 0) grade = gs;
                    if (o["subject"] is JsonValue sv && sv.TryGetValue<string>(out var ss) && ss.Length > 0) subject = ss;
                    if (o["chapter"] is JsonValue cv && cv.TryGetValue<string>(out var cs)) chapterId = cs;
                }
            }
            catch { /* sidecar 坏了就用 lesson 自带字段 */ }
            _tagFilling = true;
            try
            {
                if (grade.Length > 0 && GradeBox.Items.Contains(grade)) GradeBox.SelectedItem = grade;
                if (subject.Length > 0 && SubjectBox.Items.Contains(subject)) SubjectBox.SelectedItem = subject;
                CoursewareActions.FillChapters(ChapterBox, ComboText(GradeBox), ComboText(SubjectBox), chapterId);
            }
            finally { _tagFilling = false; }
            UpdateTagHint();
        }
        catch { /* 表单同步失败不影响切换目标 */ }
    }

    public Task<AgentApplyOutcome> GenerateYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        return OnUiAsync(() => ApplyAgentYamlCoreAsync(yaml, source, note, ct, clearReplace: true));
    }

    /// <summary>让整课窗口的 AI 面板切到另一段会话（如浏览器全局侧栏刚产出课件的对话），上下文接着用。</summary>
    public void AdoptAgentSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        _ = OnUiAsync(() =>
        {
            AgentPanel.AdoptExternalSession(sessionId);
            return Task.FromResult(true);
        });
    }

    public Task<AgentApplyOutcome> RevertAsync(string? checkpointId, CancellationToken ct)
    {
        return OnUiAsync(() =>
        {
            var path = CoursewarePath ?? "";
            var res = AgentCheckpointStore.Revert(path, checkpointId);
            if (!res.Ok)
                return Task.FromResult(new AgentApplyOutcome { Ok = false, Error = res.Error });
            try
            {
                var lesson = CoursewareLibraryWindow.LoadLesson(path);
                if (lesson is not null)
                {
                    _lastLesson = lesson;
                    _planDocPath = "";
                    _planDocText = DeckYaml.Write(lesson);
                    SetTopic(lesson.Title, "doc");
                }
                LoadLibrary();
                SelectLesson(path);
                if (_canvasMode) _ = ShowCanvasAsync(path);
            }
            catch { /* 界面刷新失败不影响文件回退 */ }
            return Task.FromResult(new AgentApplyOutcome { Ok = true, Path = path });
        });
    }

    public Task<string> ConfirmAsync(string tool, string action, string summary, string risk, CancellationToken ct)
        => OnUiAsync(() => AgentPanel.ConfirmAsync(tool, action, summary, risk, ct));

    public Task<string> PlayAsync(int page, CancellationToken ct)
    {
        return OnUiAsync(() =>
        {
            var path = CoursewarePath ?? "";
            if (path.Length == 0 || !File.Exists(path))
                return Task.FromResult("当前没有可播放的课件");
            try
            {
                try { _player?.Close(); } catch { /* 已关闭 */ }
                _player = new LessonPlayerWindow(path, startPage: page);
                _player.Closed += (_, _) => _player = null;
                _player.Show();
                return Task.FromResult("");
            }
            catch (Exception ex)
            {
                return Task.FromResult("打开播放器失败：" + ex.GetBaseException().Message);
            }
        });
    }

    // ==================== Agent 实时直播（草稿流式 / 正在改哪一页） ====================

    private readonly StringBuilder _liveDraftText = new();
    private readonly List<string> _liveDraftPages = [];
    private DispatcherTimer? _liveHideTimer;
    private DispatcherTimer? _bannerHideTimer;

    private static string LiveStr(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    private static int LiveInt(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
    private static bool LiveBool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public void OnAgentLive(JsonObject ev)
    {
        if (Dispatcher.CheckAccess()) HandleAgentLive(ev);
        else Dispatcher.BeginInvoke(new Action(() => HandleAgentLive(ev)));
    }

    private void HandleAgentLive(JsonObject ev)
    {
        var type = LiveStr(ev["type"]);
        if (type == "run_end")
        {
            HideAgentLiveBannerSoon(0);
            if (AgentLiveLayer.Visibility == Visibility.Visible) HideAgentLiveLayerSoon(500);
            return;
        }
        if (type != "live") return;
        var kind = LiveStr(ev["kind"]);
        switch (kind)
        {
            case "draft_start":
                _liveHideTimer?.Stop();
                _liveDraftText.Clear();
                _liveDraftPages.Clear();
                var topic = LiveStr(ev["topic"]);
                if (topic.Length == 0) topic = "课件草稿";
                AgentLiveTitle.Text = $"正在起草《{topic}》";
                AgentLiveMeta.Text = "模型正在写 lesson.yaml，页面会边写边出现…";
                AgentLiveBar.IsIndeterminate = true;
                AgentLiveText.Text = "";
                AgentLivePages.Children.Clear();
                AgentLiveLayer.Visibility = Visibility.Visible;
                break;
            case "draft_delta":
            {
                var chunk = LiveStr(ev["chunk"]);
                if (chunk.Length == 0) return;
                _liveDraftText.Append(chunk);
                var all = _liveDraftText.ToString();
                UpdateLiveDraftPages(all);
                AgentLiveMeta.Text = $"已接收 {all.Length} 字 · 已成形 {_liveDraftPages.Count} 页";
                AgentLiveText.Text = all.Length > 1800 ? "…\n" + all[^1800..] : all;
                AgentLiveScroll.ScrollToEnd();
                break;
            }
            case "draft_done":
            {
                var ok = LiveBool(ev["ok"]);
                if (ok)
                {
                    var title = LiveStr(ev["title"]);
                    var pages = LiveInt(ev["pages"]);
                    var chars = LiveInt(ev["chars"]);
                    AgentLiveTitle.Text = title.Length > 0 ? $"草稿已生成：{title}" : "草稿已生成";
                    AgentLiveMeta.Text = $"{pages} 页 · {chars} 字 · 接下来进入评审与修改";
                    AgentLiveBar.IsIndeterminate = false;
                    AgentLiveBar.Value = 100;
                }
                else
                {
                    AgentLiveTitle.Text = "起草未完成";
                    AgentLiveMeta.Text = LiveStr(ev["error"]);
                    AgentLiveBar.IsIndeterminate = false;
                }
                HideAgentLiveLayerSoon(1600);
                break;
            }
            case "page_editing":
            {
                var page = LiveInt(ev["page"]);
                var title = LiveStr(ev["title"]);
                if (page > 0 && title.Length > 0) _agentSelectedPage = title;
                CanvasEditBannerText.Text = page > 0 ? $"正在修改第 {page} 页《{title}》…" : $"正在应用修改：{title}";
                CanvasEditBanner.Visibility = Visibility.Visible;
                _bannerHideTimer?.Stop();
                break;
            }
            case "page_edited":
            {
                var page = LiveInt(ev["page"]);
                var title = LiveStr(ev["title"]);
                var ok = LiveBool(ev["ok"]);
                CanvasEditBannerText.Text = ok
                    ? (page > 0 ? $"第 {page} 页《{title}》已更新" : "修改已应用")
                    : (page > 0 ? $"第 {page} 页《{title}》未保存" : "修改未保存");
                CanvasEditBanner.Visibility = Visibility.Visible;
                HideAgentLiveBannerSoon(1500);
                break;
            }
        }
    }

    /// <summary>从流式 YAML 里认出已写出的页面标题，在直播区做成逐渐出现的页面标签。</summary>
    private void UpdateLiveDraftPages(string yaml)
    {
        var titles = new List<string>();
        try
        {
            foreach (Match m in Regex.Matches(yaml, @"-\s*title:\s*(?:""([^""]*)""|'([^']*)'|([^\r\n]+))"))
            {
                var t = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value).Trim();
                if (t.Length > 0 && !titles.Contains(t)) titles.Add(t);
            }
        }
        catch { return; }
        if (titles.Count == _liveDraftPages.Count) return;
        _liveDraftPages.Clear();
        _liveDraftPages.AddRange(titles);
        AgentLivePages.Children.Clear();
        for (var i = 0; i < titles.Count && i < 60; i++)
        {
            var border = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 6),
            };
            border.SetResourceReference(Border.BackgroundProperty, "Theme.Panel");
            border.SetResourceReference(Border.BorderBrushProperty, "Theme.Border");
            var tb = new TextBlock { Text = $"{i + 1}. {titles[i]}", FontSize = 11.5 };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "Theme.TextSecondary");
            border.Child = tb;
            AgentLivePages.Children.Add(border);
        }
    }

    private void HideAgentLiveLayerSoon(int delayMs)
    {
        _liveHideTimer?.Stop();
        _liveHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(0, delayMs)) };
        _liveHideTimer.Tick += (_, _) =>
        {
            _liveHideTimer?.Stop();
            AgentLiveLayer.Visibility = Visibility.Collapsed;
            AgentLiveText.Text = "";
        };
        _liveHideTimer.Start();
    }

    private void HideAgentLiveBannerSoon(int delayMs)
    {
        _bannerHideTimer?.Stop();
        _bannerHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(0, delayMs)) };
        _bannerHideTimer.Tick += (_, _) =>
        {
            _bannerHideTimer?.Stop();
            CanvasEditBanner.Visibility = Visibility.Collapsed;
        };
        _bannerHideTimer.Start();
    }

    private bool _agentSaveMode;

    private async Task<AgentApplyOutcome> ApplyAgentYamlCoreAsync(string yaml, string source, string note, CancellationToken ct, bool clearReplace)
    {
        if (_busy)
            return new AgentApplyOutcome { Ok = false, Error = "当前有生成/修订任务在运行，请稍后再试" };
        if (string.IsNullOrWhiteSpace(yaml))
            return new AgentApplyOutcome { Ok = false, Error = "没有收到可应用的 lesson.yaml" };
        _planDocPath = "";
        _planDocText = yaml;
        AssembleCheck.IsChecked = true;
        SyncTopicFromPlan(yaml);
        var (yamlTitle, _, _, _) = DeckPlan.ReadYamlMeta(yaml);
        if (clearReplace)
        {
            // 新课件：不覆盖当前打开的旧课件
            _replacePath = "";
        }
        else
        {
            // 修订当前课件本身（而不是触发同名覆盖确认框）：三方合并仍由 SaveLesson 负责
            var targetPath = CoursewarePath;
            if (!string.IsNullOrWhiteSpace(targetPath) && File.Exists(targetPath))
            {
                var targetLesson = CoursewareLibraryWindow.LoadLesson(targetPath);
                var oldTitle = targetLesson?.Title ?? "";
                var wantTitle = yamlTitle.Length > 0 ? yamlTitle : TopicBox.Text.Trim();
                if (wantTitle.Length > 0 && oldTitle.Length > 0 &&
                    !string.Equals(wantTitle.Trim(), oldTitle.Trim(), StringComparison.Ordinal))
                {
                    // 改标题 = 原地改名当前课件（移动 HTML + sidecar），避免另存一份把旧文件留在库里
                    var item = new CoursewareItem { Path = targetPath, Title = oldTitle, Kind = "whole" };
                    var renamed = await CoursewareStore.RenameAsync(item, wantTitle);
                    if (!renamed.Ok || renamed.Path.Length == 0)
                        return new AgentApplyOutcome
                        {
                            Ok = false,
                            Error = "改文件名失败：" + (renamed.Error.Length > 0 ? renamed.Error : "未知错误"),
                        };
                    targetPath = renamed.Path;
                    _lastPath = targetPath;
                    targetLesson = CoursewareLibraryWindow.LoadLesson(targetPath) ?? targetLesson;
                    _lastLesson = targetLesson ?? _lastLesson;
                }
                _replacePath = targetPath;
                // 给已有课件应用 yaml 时，按它的 sidecar 标签同步表单（避免章节 id 丢失 / 目录跑偏）
                if (targetLesson is not null) SyncFormTagsFromLesson(targetPath, targetLesson);
            }
        }
        var grade = ComboText(GradeBox);
        var subject = ComboText(SubjectBox);
        var lessonType = ComboText(TypeBox);
        var duration = int.TryParse(DurationBox.Text.Trim(), out var d) && d >= 20 && d <= 120 ? d : 45;
        _busy = true;
        _agentSaveMode = true;
        try
        {
            var ok = await AssembleFromPlanAsync(grade, subject, duration, TopicBox.Text.Trim(),
                RequirementBox.Text.Trim(), lessonType, openPlayer: false, ct: ct);
            if (!ok)
                return new AgentApplyOutcome
                {
                    Ok = false,
                    Error = "装配/保存失败：" + (StatusText.Text ?? "").Trim(),
                };
            var savedPath = _lastPath ?? CoursewarePath ?? "";
            if (savedPath.Length > 0)
            {
                _replacePath = savedPath;
                _lastPath = savedPath;
                await LoadLibraryCoreAsync();
                SelectLesson(savedPath);
            }
            AgentPanel.RefreshContext();
            if (_canvasMode) _ = ShowCanvasAsync(CanvasPath());
            return new AgentApplyOutcome { Ok = true, Path = savedPath };
        }
        catch (OperationCanceledException)
        {
            return new AgentApplyOutcome { Ok = false, Error = "已取消：本次修改没有写入课件" };
        }
        catch (Exception ex)
        {
            return new AgentApplyOutcome { Ok = false, Error = "保存异常：" + ex.GetBaseException().Message };
        }
        finally
        {
            _agentSaveMode = false;
            _busy = false;
        }
    }

    private Task<T> OnUiAsync<T>(Func<Task<T>> fn)
    {
        if (Dispatcher.CheckAccess()) return fn();
        return Dispatcher.InvokeAsync(fn).Task.Unwrap();
    }

    private const double DefaultAgentWidth = 400;

    /// <summary>恢复上次记下的助手分栏宽度与折叠状态（首次用默认 400 / 展开）。</summary>
    private void RestoreAgentLayout()
    {
        try
        {
            var prefs = AgentUiPrefs.Load();
            var w = prefs.WholeAgentWidth;
            if (double.IsNaN(w) || w < 300 || w > 1400) w = DefaultAgentWidth;
            w = Controls.AgentPanelLayout.ClampWidth(w, ActualWidth > 0 ? ActualWidth : Width);
            _agentCollapsed = prefs.WholeAgentCollapsed;
            AgentCol.Width = _agentCollapsed ? new GridLength(0) : new GridLength(w);
            AgentPanel.Visibility = _agentCollapsed ? Visibility.Collapsed : Visibility.Visible;
            AgentToggleButton.Content = _agentCollapsed ? "展开 AI 助手" : "AI 助手";
        }
        catch { /* 记不住就用默认布局 */ }
    }

    private void SaveAgentLayout()
    {
        try
        {
            var prefs = AgentUiPrefs.Load();
            if (!_agentCollapsed && AgentCol.ActualWidth >= 280 && AgentCol.ActualWidth <= 1400)
                prefs.WholeAgentWidth = Math.Round(AgentCol.ActualWidth);
            prefs.WholeAgentCollapsed = _agentCollapsed;
            AgentUiPrefs.Save();
        }
        catch { /* 忽略 */ }
    }

    private void AgentToggle_Click(object sender, RoutedEventArgs e)
    {
        _agentCollapsed = !_agentCollapsed;
        var w = DefaultAgentWidth;
        try
        {
            var saved = AgentUiPrefs.Load().WholeAgentWidth;
            if (!double.IsNaN(saved) && saved >= 300 && saved <= 1400) w = saved;
        }
        catch { /* 用默认宽度 */ }
        w = Controls.AgentPanelLayout.ClampWidth(w, ActualWidth > 0 ? ActualWidth : Width);
        AgentCol.Width = _agentCollapsed ? new GridLength(0) : new GridLength(w);
        AgentPanel.Visibility = _agentCollapsed ? Visibility.Collapsed : Visibility.Visible;
        AgentToggleButton.Content = _agentCollapsed ? "展开 AI 助手" : "AI 助手";
        SaveAgentLayout();
    }

    /// <summary>面板顶栏「⇔」预设宽度：narrow / normal / wide / half / collapse（一体机触屏不用拖分隔条）。</summary>
    private void AgentWidth_Requested(string action)
    {
        if (string.Equals(action, "collapse", StringComparison.OrdinalIgnoreCase))
        {
            if (!_agentCollapsed) AgentToggle_Click(this, new RoutedEventArgs());
            return;
        }
        var w = Controls.AgentPanelLayout.ResolveWidth(action, ActualWidth > 0 ? ActualWidth : Width);
        if (w <= 0) return;
        if (_agentCollapsed)
        {
            _agentCollapsed = false;
            AgentPanel.Visibility = Visibility.Visible;
            AgentToggleButton.Content = "AI 助手";
        }
        AgentCol.Width = new GridLength(w);
        SaveAgentLayout();
    }

    private void AgentSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) => SaveAgentLayout();

    private void AgentSplitter_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_agentCollapsed) return;
        AgentCol.Width = new GridLength(DefaultAgentWidth);
        SaveAgentLayout();
    }

    // ==================== F11 真全屏 ====================

    private bool _isFullScreen;
    private WindowState _fsPrevState;
    private bool _fsPrevTopmost;
    private double _fsPrevLeft, _fsPrevTop, _fsPrevWidth, _fsPrevHeight;

    private void WholeWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullScreen();
            e.Handled = true;
        }
    }

    private void ToggleFullScreen()
    {
        try
        {
            if (!_isFullScreen)
            {
                _fsPrevState = WindowState;
                _fsPrevTopmost = Topmost;
                _fsPrevLeft = Left;
                _fsPrevTop = Top;
                _fsPrevWidth = Width;
                _fsPrevHeight = Height;
                _isFullScreen = true;
                WindowState = WindowState.Normal;
                FitToMonitorFull();
            }
            else
            {
                _isFullScreen = false;
                Topmost = _fsPrevTopmost;
                WindowState = WindowState.Normal;
                Left = _fsPrevLeft;
                Top = _fsPrevTop;
                Width = _fsPrevWidth;
                Height = _fsPrevHeight;
                if (_fsPrevState == WindowState.Maximized)
                    WindowState = WindowState.Maximized;
            }
        }
        catch { /* 全屏失败不影响使用 */ }
    }

    /// <summary>铺满所在显示器的完整边界（含任务栏区域）并置顶（与播放器同一套做法）。</summary>
    private void FitToMonitorFull()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var screen = hwnd != IntPtr.Zero ? System.Windows.Forms.Screen.FromHandle(hwnd) : null;
        var source = PresentationSource.FromVisual(this);
        if (screen is null || source?.CompositionTarget is null)
        {
            Left = 0;
            Top = 0;
            Width = SystemParameters.PrimaryScreenWidth;
            Height = SystemParameters.PrimaryScreenHeight;
            Topmost = true;
            return;
        }
        var scale = source.CompositionTarget.TransformFromDevice;
        var tl = scale.Transform(new Point(screen.Bounds.Left, screen.Bounds.Top));
        var br = scale.Transform(new Point(screen.Bounds.Right, screen.Bounds.Bottom));
        Left = tl.X;
        Top = tl.Y;
        Width = Math.Max(320, br.X - tl.X);
        Height = Math.Max(240, br.Y - tl.Y);
        Topmost = true;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
    }

    // ==================== 无边框窗口最大化：不遮盖任务栏 ====================

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        // 首帧 Maximized 时 WM_GETMINMAXINFO 可能尚未挂上钩子：再触发一次 Normal→Maximized，
        // 让最大化矩形按工作区（屏幕 - 任务栏）重新计算。
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;

        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        var dpi = VisualTreeHelper.GetDpi(this);
        mmi.ptMinTrackSize.X = (int)(MinWidth * dpi.DpiScaleX);
        mmi.ptMinTrackSize.Y = (int)(MinHeight * dpi.DpiScaleY);
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero)
        {
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref mi))
            {
                // 最大化区域限制在当前显示器的「工作区」（屏幕 - 任务栏），任务栏保持可见
                var r = mi.rcWork;
                mmi.ptMaxSize.X = r.Right - r.Left;
                mmi.ptMaxSize.Y = r.Bottom - r.Top;
                mmi.ptMaxPosition.X = r.Left;
                mmi.ptMaxPosition.Y = r.Top;
            }
        }
        Marshal.StructureToPtr(mmi, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    // ==================== 新授课型（课型 = 一组教学动作） ====================

    private void TypeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MethodPanel is null || TypeBox is null) return;   // XAML 初始化阶段控件还没建好
        MethodPanel.Visibility = ComboText(TypeBox) == "新授课" ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>把下拉切到指定文字（判定结果回填；老师想改判直接改选，再点生成即可）。</summary>
    private static void SelectComboText(ComboBox box, string text)
    {
        var key = text.Replace(" ", "").Replace("　", "");
        foreach (var obj in box.Items)
        {
            if (obj is not ComboBoxItem item) continue;
            var label = (item.Content?.ToString() ?? "").Replace(" ", "").Replace("　", "");
            if (label == key) { box.SelectedItem = item; return; }
        }
    }

    /// <summary>写提纲前先判一次课型（小请求、小输出）；失败返回 null，由调用方退回概念形成课。</summary>
    private async Task<LessonTypeSpec?> DetectLessonTypeAsync(string topic, string grade, string subject,
        string requirements, string model, LlmEndpoint endpoint, string system, CancellationToken token,
        Action<LlmUsage> onUsage, int maxOut)
    {
        var prompt = $$"""
            你是初中{{subject}}教研员。请判断这节课属于哪一种新授课课型，只输出 JSON：
            {"type":"概念形成课 | 法则 / 公式课 | 定理证明课 | 图形与变换课 | 统计与概率课 | 建模应用课 | 章起始 / 结构课","why":"20 字内的依据"}
            判断依据：要学的是新概念 → 概念形成课；学运算规则或公式 → 法则 / 公式课；学定理并证明 → 定理证明课；
            图形性质、作图与变换 → 图形与变换课；数据与随机 → 统计与概率课；用数学解决实际问题 → 建模应用课；
            一章 / 一单元的开头与知识结构 → 章起始 / 结构课。
            课题：{{topic}}
            年级：{{grade}}
            老师要求：{{(requirements.Length > 0 ? requirements : "无")}}
            只输出 JSON。
            """;
        try
        {
            var (text, _) = await LlmClient.ChatAsync(prompt, model, token, endpoint, system, maxOut, onUsage);
            if (string.IsNullOrWhiteSpace(text)) return null;
            var start = text.IndexOf('{');
            var end = text.LastIndexOf('}');
            if (start < 0 || end <= start) return null;
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            var type = doc.RootElement.TryGetProperty("type", out var t) ? (t.GetString() ?? "") : "";
            var why = doc.RootElement.TryGetProperty("why", out var w) ? (w.GetString() ?? "") : "";
            var spec = LessonTypeCatalog.Find(type);
            if (spec is not null)
                Step("课型判定：" + spec.Name + (why.Length > 0 ? "（" + why + "）" : ""));
            return spec;
        }
        catch
        {
            return null;   // 判定失败不影响生成
        }
    }
}
