using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Nova.Browser.Shell;

namespace Nova.Browser;

/// <summary>
/// 一键备课：章节 → 课时 → 教案 → 动作卡（可改）→ 整课课件。
/// 提示词与校验全部复用整课窗口，等同于手动生成的质量。
/// </summary>
public partial class LessonPipelineView : UserControl, IViewStateful, IViewCancellable, IViewTaskOwner
{
    private sealed class ModelChoice
    {
        public string Label { get; init; } = "";
        public string BaseUrl { get; init; } = "";
        public string Model { get; init; } = "";
        public override string ToString() => Label;
    }

    private sealed class MethodChoice
    {
        public string Label { get; init; } = "";
        public LessonTypeSpec? Spec { get; init; }
    }

    private sealed class TypeChoice
    {
        public string Key { get; init; } = "";
        public string Value { get; init; } = "";
    }

    private sealed class CardRow
    {
        public string Cycle { get; set; } = "";
        public int CycleIndex { get; set; }
        public string Title { get; set; } = "";
        public string Type { get; set; } = "";
        public string Do { get; set; } = "";
        public string Minutes { get; set; } = "";
        public bool Core { get; set; }
        public string Cut { get; set; } = "";
    }

    private static readonly List<TypeChoice> TypeChoices =
    [
        new() { Key = "cover", Value = "cover 封面" },
        new() { Key = "demo", Value = "demo 讲解" },
        new() { Key = "compare", Value = "compare 对比" },
        new() { Key = "predict", Value = "predict 先猜" },
        new() { Key = "drag-sort", Value = "drag-sort 拖拽分类" },
        new() { Key = "define", Value = "define 定义" },
        new() { Key = "practice", Value = "practice 练习" },
        new() { Key = "layered", Value = "layered 分层练习" },
        new() { Key = "summary", Value = "summary 小结" },
        new() { Key = "homework", Value = "homework 作业" },
        new() { Key = "generic", Value = "generic 通用" },
    ];

    private readonly ObservableCollection<CardRow> _cards = [];
    private CancellationTokenSource? _cts;
    private bool _busy;
    private string _taskOwnerKey = "";
    private string? _taskId;
    /// <summary>整轮生成计时：日志里显示每一步耗时与总用时。</summary>
    private readonly System.Diagnostics.Stopwatch _watch = new();
    private TimeSpan _lastLogAt = TimeSpan.Zero;
    /// <summary>「已用 / 本课第几环节 / 预计还需」：每秒刷新一次，和整课窗口同一套估算方式。</summary>
    private readonly DispatcherTimer _etaTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _lessonTotal, _lessonIndex, _cycleTotal, _cycleDone;

    // 停在动作卡这一步时，等老师确认需要的上下文
    private PipelineOptions? _pending;
    private CoursewareTags _tags = new();
    private WholeLesson? _pendingLesson;
    private string _pendingPlanFull = "";
    /// <summary>最近一次写出的教案：右侧「教案」面板直接读它，可浏览 / 打开修改。</summary>
    private string _lastPlanPath = "";
    private string _lastPackId = "";
    private string _lastPlanFull = "";
    private string _chapterPlan = "";
    /// <summary>当前列表对应的章节缓存键；切章节时才自动载入，避免把老师手改的列表覆盖掉。</summary>
    private string _cacheKey = "";

    public LessonPipelineView()
    {
        InitializeComponent();
        CardGrid.ItemsSource = _cards;
        _etaTimer.Tick += (_, _) => UpdateEta();
        var ctx = TeachingContext.Current;
        if (ctx.Grade.Length > 0) GradeBox.Text = ctx.Grade;
        if (ctx.Subject.Length > 0) SubjectBox.Text = ctx.Subject;
        if (ctx.ChapterName.Length > 0) ChapterBox.Text = ctx.ChapterName;
        RequirementText();
        InitOptions();
        Loaded += (_, _) =>
        {
            BuildModelChoices();
            RebuildTextbooks();
            RebuildChapters("");
            TryLoadCache();
        };
        // 注意：任务取消**不**挂在 Unloaded 上——形态切换只是隐藏视图，任务必须继续跑。
        // 取消只由 IViewCancellable.CancelRunning 触发（显式关闭视图 / 点「停止」/ 退出程序）。
    }

    private void RequirementText() =>
        StatusText.Text = "填好章节 → 拆课时 → 一键生成。每课时都会先写教案，再排动作卡，最后按动作卡写课件。";

    private void InitOptions()
    {
        var methods = new List<MethodChoice> { new() { Label = "自动判定（按课题选最合适）" } };
        foreach (var spec in LessonTypeCatalog.All)
            methods.Add(new MethodChoice { Label = spec.Name, Spec = spec });
        MethodBox.ItemsSource = methods;
        MethodBox.SelectedIndex = 0;
        TypeColumn.ItemsSource = TypeChoices;
    }

    private void BuildModelChoices()
    {
        var list = new List<ModelChoice>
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
            list.Add(new ModelChoice { Label = ep.Display, BaseUrl = ep.BaseUrl, Model = model ?? "" });
        }
        ModelBox.ItemsSource = list;
        ModelBox.SelectedIndex =
            AppSettings.LlmBaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) && list.Count > 1
                ? 1 : 0;
    }

    // ══════════════════ 选项 ══════════════════

    private PipelineOptions ReadOptions() => new()
    {
        Grade = GradeBox.Text.Trim(),
        Subject = ComboText(SubjectBox),
        Topic = TopicBox.Text.Trim(),
        LessonType = "新授课",
        Method = (MethodBox.SelectedItem as MethodChoice)?.Spec,
        Duration = int.TryParse(DurationBox.Text.Trim(), out var d) && d >= 20 && d <= 120 ? d : 45,
        Difficulty = ComboText(DifficultyBox),
        Model = (ModelBox.SelectedItem as ModelChoice)?.Model ?? "",
        BaseUrl = (ModelBox.SelectedItem as ModelChoice)?.BaseUrl ?? "",
        WithChecks = true,
        SelfCheck = SelfCheckBox.IsChecked == true,
        Research = ResearchCheck.IsChecked == true,
        ChapterPlan = _chapterPlan,
        Textbook = EffectiveTextbook(),
    };

    /// <summary>「自动」= 空串，由 TeachingCurriculum 的推荐版本决定。</summary>
    private string ReadTextbook()
    {
        var text = ComboText(TextbookBox);
        return text.StartsWith("自动", StringComparison.Ordinal) ? "" : text;
    }

    private CoursewareTags BuildTags(PipelineOptions o)
    {
        var tags = CoursewareActions.Tags(o.Grade, o.Subject, ChapterPickBox);
        var book = o.Textbook.Length > 0 ? o.Textbook : tags.Textbook;
        var chapter = ChapterBox.Text.Trim();
        var pickName = (ChapterPickBox.SelectedItem as ChapterPick)?.Name.Trim() ?? "";
        var sameChapter = chapter.Length == 0 || chapter == pickName;
        // 手写的整章不沿用下拉里那一节 id，避免把整章挂到某一节上
        return new CoursewareTags
        {
            Term = tags.Term,
            Grade = o.Grade,
            Subject = o.Subject,
            Textbook = book,
            ChapterId = sameChapter ? tags.ChapterId : "",
            ChapterName = chapter.Length > 0 ? chapter : tags.ChapterName,
            ChapterPath = sameChapter ? tags.ChapterPath : "",
        };
    }

    // ══════════════════ 章节选择 + 拆课时缓存 ══════════════════

    /// <summary>教材版本：默认跟随章节下拉（教学平台里的教材树），也可手动指定。</summary>
    private void RebuildTextbooks()
    {
        const string auto = "自动（跟随所选章节）";
        var items = new List<string> { auto };
        items.AddRange(TeachingCurriculum.Textbooks);
        var keep = ComboText(TextbookBox);
        TextbookBox.ItemsSource = items;
        TextbookBox.SelectedItem = items.Contains(keep) ? keep : auto;
        UpdateTextbookHint();
    }

    /// <summary>实际生效的教材版本：手选优先；否则用所选章节节点自带的版本；再退回年级学科推荐。</summary>
    private string EffectiveTextbook()
    {
        var chosen = ReadTextbook();
        if (chosen.Length > 0) return chosen;
        if (ChapterPickBox.SelectedItem is ChapterPick { Node.Textbook.Length: > 0 } pick)
            return pick.Node.Textbook;
        return TeachingCurriculum.PreferredTextbook(GradeBox.Text.Trim(), ComboText(SubjectBox));
    }

    private void UpdateTextbookHint()
    {
        var book = EffectiveTextbook();
        TextbookHint.Text = book.Length > 0
            ? $"当前按「{book}」写教案与课件；需要换版本可在上面手动指定。"
            : "默认读取教学平台里所选章节的教材版本；也可以手动指定。";
    }

    private void RebuildChapters(string keepId)
    {
        try { CoursewareActions.FillChapters(ChapterPickBox, GradeBox.Text.Trim(), ComboText(SubjectBox), keepId); }
        catch { /* 教材树不可用时保留手写 */ }
    }

    private void ChapterPickBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ChapterPickBox.SelectedItem is not ChapterPick pick) return;
        if (pick.Node.Id.Length == 0) return;   // 「不指定章节」不清掉手写内容
        ChapterBox.Text = pick.Name.Trim();
        UpdateTextbookHint();
        TryLoadCache();
    }

    private void ChapterBox_LostFocus(object sender, RoutedEventArgs e) => TryLoadCache();

    private string CacheKey()
    {
        var grade = GradeBox.Text.Trim();
        var subject = ComboText(SubjectBox);
        // 一律按「章节名」做键：手写和下拉选中同一章时命中同一份缓存；教材版本不同则各存一份
        var name = ChapterBox.Text.Trim();
        if (name.Length == 0) name = (ChapterPickBox.SelectedItem as ChapterPick)?.Name.Trim() ?? "";
        return name.Length == 0
            ? ""
            : LessonPack.MakeId(grade + "|" + EffectiveTextbook(), subject, "", name);
    }

    private string CachePath(string key) =>
        Path.Combine(AppSettings.GetLessonFolder(), ".nova", "chapterplans", key + ".json");

    /// <summary>同一章节拆过一次就存下来：下次进来自动载入，不再花 token 重拆。</summary>
    private bool TryLoadCache()
    {
        var key = CacheKey();
        if (key.Length == 0) return false;
        var path = CachePath(key);
        if (!File.Exists(path)) return false;
        if (key == _cacheKey && LessonList.Items.Count > 0) return true;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = doc.RootElement;
            _chapterPlan = root.TryGetProperty("overview", out var ov) && ov.ValueKind == JsonValueKind.String
                ? (ov.GetString() ?? "").Trim()
                : "";
            var items = new List<LessonSpec>();
            if (root.TryGetProperty("lessons", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray())
                {
                    if (it.ValueKind == JsonValueKind.String)
                    {
                        var s = it.GetString()?.Trim() ?? "";
                        if (s.Length > 0) items.Add(new LessonSpec { Title = s });
                        continue;
                    }
                    if (it.ValueKind != JsonValueKind.Object) continue;
                    var title = it.TryGetProperty("title", out var tv) ? (tv.GetString() ?? "").Trim() : "";
                    var type = it.TryGetProperty("type", out var tyv) ? (tyv.GetString() ?? "").Trim() : "新授课";
                    if (title.Length > 0)
                        items.Add(new LessonSpec { Title = title, Type = type.Length > 0 ? type : "新授课" });
                }
            }
            if (items.Count == 0) return false;
            LessonList.Items.Clear();
            foreach (var item in items) LessonList.Items.Add(item);
            _cacheKey = key;
            UpdateChapterInfo();
            StatusText.Text = $"已载入上次拆好的 {items.Count} 个课时（不耗 token）；要重新拆请点「重新拆」。";
            if (_chapterPlan.Length > 0 && !LogBox.Text.Contains("本章教学计划："))
                Log("本章教学计划：" + _chapterPlan);
            return true;
        }
        catch (Exception ex)
        {
            Log("课时缓存读取失败，忽略：" + ex.GetBaseException().Message);
            return false;
        }
    }

    private void SaveCache()
    {
        var key = CacheKey();
        var items = LessonList.Items.Cast<LessonSpec>().ToList();
        if (key.Length == 0 || items.Count == 0) return;
        try
        {
            var path = CachePath(key);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var data = new
            {
                chapter = ChapterBox.Text.Trim(),
                grade = GradeBox.Text.Trim(),
                subject = ComboText(SubjectBox),
                overview = _chapterPlan,
                lessons = items.Select(l => new { title = l.Title, type = l.Type }).ToList(),
                savedAt = DateTime.Now.ToString("o"),
            };
            File.WriteAllText(path, JsonSerializer.Serialize(data), new UTF8Encoding(false));
            _cacheKey = key;
        }
        catch { /* 缓存失败不影响生成 */ }
    }

    private static string ComboText(ComboBox box)
    {
        if (box.IsEditable && box.Text.Trim().Length > 0) return box.Text.Trim();
        return box.SelectedItem switch
        {
            ComboBoxItem item => item.Content?.ToString()?.Trim() ?? "",
            string s => s.Trim(),
            _ => box.Text.Trim(),
        };
    }

    // ══════════════════ ① 拆课时 ══════════════════

    /// <summary>同一章节拆过就载入缓存；没有缓存才真的调模型。</summary>
    private void SplitButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (TryLoadCache())
        {
            StatusText.Text = $"已载入上次拆好的 {LessonList.Items.Count} 个课时（不耗 token）；要重新拆请点「重新拆」。";
            return;
        }
        _ = SplitAsync();
    }

    private void ResplitButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _ = SplitAsync();
    }

    private async Task SplitAsync()
    {
        var o = ReadOptions();
        var chapter = ChapterBox.Text.Trim();
        if (chapter.Length == 0 && o.Topic.Length == 0)
        {
            StatusText.Text = "先填章节（或课题），再拆课时。";
            return;
        }
        o.Topic = chapter.Length > 0 ? chapter : o.Topic;
        SetBusy(true);
        StatusText.Text = "正在把这一章拆成课时…";
        _cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            var (overview, lessons) = await LessonPipeline.SplitLessonsAsync(o, Step, _cts.Token);
            _chapterPlan = overview;
            if (overview.Length > 0) Log("本章教学计划：" + overview);
            LessonList.Items.Clear();
            foreach (var lesson in lessons) LessonList.Items.Add(lesson);
            if (lessons.Count == 0)
            {
                StatusText.Text = "没拆出课时：可以直接在上面的「课题」里填一课时。";
                return;
            }
            LessonList.SelectedIndex = 0;
            UpdateChapterInfo();
            SaveCache();
            StatusText.Text = $"拆出 {lessons.Count} 个课时（已保存，下次直接载入）：可全选批量生成，也可先选 1–2 个试跑。";
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消。"; }
        catch (Exception ex) { StatusText.Text = "拆课时失败：" + ex.GetBaseException().Message; }
        finally { SetBusy(false); }
    }

    private void GradeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        RebuildTextbooks();
        RebuildChapters("");
    }

    private void SubjectBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RebuildTextbooks();
        RebuildChapters("");
    }

    private void TextbookBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateTextbookHint();
        TryLoadCache();
    }

    // ══════════════════ ② 一键生成 ══════════════════

    private void AddLesson_Click(object sender, RoutedEventArgs e)
    {
        var title = TopicBox.Text.Trim();
        if (title.Length == 0)
        {
            StatusText.Text = "先在「课题」里填这一课时的标题（例如「一元一次方程应用题专题训练」）。";
            return;
        }
        var item = new LessonSpec { Title = title };
        LessonList.Items.Add(item);
        LessonList.SelectedItem = item;
        UpdateChapterInfo();
        SaveCache();
        StatusText.Text = "已加入课时列表（已保存）。";
    }

    private void RemoveLesson_Click(object sender, RoutedEventArgs e)
    {
        var selected = LessonList.SelectedItems.Cast<LessonSpec>().ToList();
        if (selected.Count == 0)
        {
            StatusText.Text = "先在列表里选中要删的课时。";
            return;
        }
        foreach (var item in selected) LessonList.Items.Remove(item);
        UpdateChapterInfo();
        SaveCache();
        StatusText.Text = $"已删除 {selected.Count} 个课时。";
    }

    private void UpdateChapterInfo()
    {
        var items = LessonList.Items.Cast<LessonSpec>().ToList();
        if (items.Count == 0)
        {
            ChapterInfo.Text = "还没有课时：点「① 把这一章拆成课时」，或手动添加。";
            return;
        }
        var byType = items.GroupBy(l => l.Type).Select(g => $"{g.Key} {g.Count()}").ToList();
        ChapterInfo.Text = $"共 {items.Count} 课时（{string.Join(" · ", byType)}）";
    }

    private void RunAllButton_Click(object sender, RoutedEventArgs e)
    {
        var lessons = LessonList.Items.Cast<LessonSpec>()
            .Where(s => s.Title.Trim().Length > 0).ToList();
        StartRun(lessons, autoContinue: true);
    }

    private void RunButton_Click(object sender, RoutedEventArgs e)
    {
        var lessons = LessonList.SelectedItems.Cast<LessonSpec>()
            .Where(s => s.Title.Trim().Length > 0).ToList();
        StartRun(lessons, autoContinue: lessons.Count != 1);
    }

    private void StartRun(List<LessonSpec> lessons, bool autoContinue)
    {
        if (lessons.Count == 0)
        {
            var topic = TopicBox.Text.Trim();
            if (topic.Length == 0)
            {
                StatusText.Text = "先拆课时并选中，或在「课题」里填一课时。";
                return;
            }
            lessons = [new LessonSpec { Title = topic }];
        }
        _ = RunAsync(lessons, autoContinue);
    }

    private async Task RunAsync(List<LessonSpec> lessons, bool autoContinue)
    {
        if (_busy) return;
        _pending = null;
        _pendingLesson = null;
        _pendingPlanFull = "";
        SetBusy(true);
        ConfirmButton.IsEnabled = false;
        ReplanButton.IsEnabled = false;
        _cts = new CancellationTokenSource(TimeSpan.FromMinutes(240));
        _watch.Restart();
        _lastLogAt = TimeSpan.Zero;
        _lessonTotal = lessons.Count;
        _lessonIndex = 0;
        _cycleTotal = 0;
        _cycleDone = 0;
        _etaTimer.Start();
        UpdateEta();
        var modelLabel = (ModelBox.SelectedItem as ModelChoice)?.Label ?? "";
        Log($"开始：{lessons.Count} 个课时 · 模型 {modelLabel} · 自检{(SelfCheckBox.IsChecked == true ? "开" : "关")}");
        var ok = 0;
        var failed = 0;
        try
        {
            foreach (var item in lessons)
            {
                _cts.Token.ThrowIfCancellationRequested();
                _lessonIndex++;
                _cycleTotal = 0;
                _cycleDone = 0;
                UpdateEta();
                var o = ReadOptions();
                // 批量时把「总第 N 课时」写进课件 / 教案名字：老师按名字就能看出全章授课顺序
                o.Topic = lessons.Count > 1 ? $"总第{_lessonIndex}课时 {item.Title}" : item.Title;
                o.LessonType = item.Type;
                // 习题课 / 复习课 / 讲评不套「新授课型」的动作序列
                if (item.Type != "新授课") o.Method = null;
                _tags = BuildTags(o);
                Log("");
                Log($"===== {item.Title}（{item.Type}） =====");

                // 单课时失败（写盘被占用 / 模型返回异常）只跳过这一课，不能掀掉整章：
                // 原来 try/catch 在 foreach 外面，第 3 课出错后面 17 课就不再生成，已花的 token 白费
                try
                {
                    var (plan, planPath, packId) = await LessonPipeline.WritePlanAsync(o, _tags, Step, null, _cts.Token);
                    if (plan is null) { Log("教案没生成出来，跳过这一课时。"); failed++; continue; }
                    var planFull = LessonPack.PlanFullText(packId);
                    _lastPlanPath = planPath;
                    _lastPackId = packId;
                    _lastPlanFull = planFull;
                    UpdatePlanPanel();

                    var lesson = await LessonPipeline.OutlineAsync(o, planFull, _tags, Step, null, _cts.Token);
                    if (lesson is null) { Log("课堂结构没生成出来，跳过这一课时。"); failed++; continue; }

                    var cards = await LessonPipeline.CardsAsync(lesson, o, Step, null, _cts.Token);
                    ShowCards(lesson, cards);
                    CardHint.Text = $"{item.Title}：共 {_cards.Count} 页。";

                    if (StopAtCardsCheck.IsChecked == true && !autoContinue && lessons.Count == 1)
                    {
                        _pending = o;
                        _pendingLesson = lesson;
                        _pendingPlanFull = planFull;
                        ConfirmButton.IsEnabled = true;
                        ReplanButton.IsEnabled = true;
                        StatusText.Text = "动作卡已排好：双击单元格改页型 / 学生做什么 / 分钟，改完点「③ 确认动作卡并生成课件」。";
                        Log("已停在动作卡：改完点「③ 确认动作卡并生成课件」。");
                        return;
                    }
                    if (lessons.Count > 1)
                        Log("批量模式：动作卡不停顿，直接按这份页表生成课件（课件编辑器里还能再调）。");

                    var deck = await LessonPipeline.FillAsync(o, lesson, cards, planFull, _tags, Step, null, _cts.Token);
                    if (deck is null) { Log("课件生成失败，跳过这一课时。"); failed++; continue; }
                    var path = LessonPipeline.SaveDeck(deck, _tags,
                        $"一键备课 · {o.LessonType} · {o.Model} · {DateTime.Now:yyyy-MM-dd HH:mm}");
                    Log("已保存课件：" + path);
                    ok++;
                    StatusText.Text = $"已生成 {ok}/{lessons.Count} 份课件…";
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    failed++;
                    Log("这一课时出错，跳过继续下一课：" + ex.GetBaseException().Message);
                }
            }
            StatusText.Text = $"完成：{ok}/{lessons.Count} 份课件" +
                              (failed > 0 ? $"，{failed} 课时未完成（详见日志）" : "") +
                              "，可在课件库播放或用课件编辑器修改。";
        }
        catch (OperationCanceledException) { StatusText.Text = "已停止。"; }
        catch (Exception ex) { StatusText.Text = "出错：" + ex.GetBaseException().Message; }
        finally
        {
            if (_watch.IsRunning)
            {
                _watch.Stop();
                Log($"结束：总用时 {_watch.Elapsed.TotalSeconds:0.0} 秒");
            }
            _etaTimer.Stop();
            TimeText.Text = $"已用 {ShortSpan(_watch.Elapsed.TotalSeconds)}";
            SetBusy(false);
        }
    }

    // ══════════════════ ③ 确认动作卡并生成课件 ══════════════════

    private async void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _pending is null || _pendingLesson is null) return;
        SetBusy(true);
        ConfirmButton.IsEnabled = false;
        ReplanButton.IsEnabled = false;
        _cts = new CancellationTokenSource(TimeSpan.FromMinutes(45));
        try
        {
            var cards = CardsFromGrid();
            // 老师可能刚在教案窗口改过：按最新教案原文生成课件
            if (_lastPackId.Length > 0)
            {
                var refreshed = LessonPack.PlanFullText(_lastPackId);
                if (refreshed.Length > 0) _pendingPlanFull = refreshed;
            }
            var deck = await LessonPipeline.FillAsync(_pending, _pendingLesson, cards, _pendingPlanFull,
                _tags, Step, null, _cts.Token);
            if (deck is null) { StatusText.Text = "课件生成失败，可以点「重排动作卡」再试。"; return; }
            var path = LessonPipeline.SaveDeck(deck, _tags,
                $"一键备课（动作卡确认）· {_pending.Model} · {DateTime.Now:yyyy-MM-dd HH:mm}");
            Log("已保存课件：" + path);
            StatusText.Text = "课件已生成：" + System.IO.Path.GetFileName(path) + "（可在课件库播放 / 编辑）。";
            _pendingLesson = null;
        }
        catch (OperationCanceledException) { StatusText.Text = "已停止。"; }
        catch (Exception ex) { StatusText.Text = "出错：" + ex.GetBaseException().Message; }
        finally { SetBusy(false); }
    }

    /// <summary>保留教案与课堂结构，只重排动作卡（老师改过要求或上一版不满意时）。</summary>
    private async void ReplanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _pending is null || _pendingLesson is null) return;
        SetBusy(true);
        _cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            var cards = await LessonPipeline.CardsAsync(_pendingLesson, _pending, Step, null, _cts.Token);
            ShowCards(_pendingLesson, cards);
            StatusText.Text = "动作卡已重排，可以继续改或直接生成课件。";
            ConfirmButton.IsEnabled = true;
        }
        catch (OperationCanceledException) { StatusText.Text = "已停止。"; }
        catch (Exception ex) { StatusText.Text = "重排失败：" + ex.GetBaseException().Message; }
        finally { SetBusy(false); }
    }

    // ══════════════════ 动作卡 ══════════════════

    private void ShowCards(WholeLesson lesson, Dictionary<int, List<DeckPlan.PagePlan>> cards)
    {
        _cards.Clear();
        for (var ci = 0; ci < lesson.Cycles.Count; ci++)
        {
            var cycle = lesson.Cycles[ci];
            var label = $"{ci + 1}. {(cycle.Label.Length > 0 ? cycle.Label : "环节")}";
            if (cards.TryGetValue(ci, out var list) && list.Count > 0)
            {
                foreach (var p in list)
                {
                    _cards.Add(new CardRow
                    {
                        Cycle = label, CycleIndex = ci, Title = p.Title, Type = p.Type, Do = p.Do,
                        Minutes = p.Minutes > 0 ? p.Minutes.ToString("0.#") : "",
                        Core = p.Core, Cut = p.Cut > 0 ? p.Cut.ToString() : "",
                    });
                }
                continue;
            }
            for (var si = 0; si < cycle.Slides.Count; si++)
            {
                var s = cycle.Slides[si];
                DeckPlan.Derive(s, ci == lesson.Cycles.Count - 1 && si == cycle.Slides.Count - 1);
                _cards.Add(new CardRow
                {
                    Cycle = label, CycleIndex = ci, Title = s.Title ?? "", Type = s.Type ?? "", Do = s.Do ?? "",
                    Minutes = s.Minutes > 0 ? s.Minutes.ToString("0.#") : "",
                    Core = s.Core, Cut = s.Cut > 0 ? s.Cut.ToString() : "",
                });
            }
        }
    }

    private Dictionary<int, List<DeckPlan.PagePlan>> CardsFromGrid()
    {
        var dict = new Dictionary<int, List<DeckPlan.PagePlan>>();
        foreach (var r in _cards)
        {
            if (!dict.TryGetValue(r.CycleIndex, out var list)) dict[r.CycleIndex] = list = [];
            list.Add(new DeckPlan.PagePlan
            {
                Title = (r.Title ?? "").Trim(),
                Type = (r.Type ?? "").Trim(),
                Do = (r.Do ?? "").Trim(),
                Minutes = double.TryParse((r.Minutes ?? "").Trim(), out var m) && m > 0 ? m : 0,
                Core = r.Core,
                Cut = int.TryParse((r.Cut ?? "").Trim(), out var c) && c > 0 ? c : 0,
            });
        }
        return dict;
    }

    // ══════════════════ 杂项 ══════════════════

    private void Step(string text)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => Step(text)); return; }
        TrackProgress(text);
        Log(text);
        ReportTask(text);
    }

    /// <summary>从步骤文字里读出「本课第几环节 / 共几环节」，用于估算剩余时间。</summary>
    private void TrackProgress(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, @"课堂结构：(\d+) 个环节");
        if (m.Success)
        {
            _cycleTotal = int.Parse(m.Groups[1].Value);
            _cycleDone = 0;
            UpdateEta();
            return;
        }
        m = System.Text.RegularExpressions.Regex.Match(text, @"(?:写第|补写教案环节)\s*(\d+)\s*/\s*(\d+)");
        if (m.Success)
        {
            _cycleDone = Math.Max(0, int.Parse(m.Groups[1].Value) - 1);
            _cycleTotal = int.Parse(m.Groups[2].Value);
            UpdateEta();
            return;
        }
        m = System.Text.RegularExpressions.Regex.Match(text, @"第\s*(\d+)\s*环节「[^」]*」：");
        if (m.Success)
        {
            _cycleDone = Math.Max(_cycleDone, int.Parse(m.Groups[1].Value));
            UpdateEta();
        }
    }

    /// <summary>「已用 1 分 12 秒 · 第 2/18 课时 · 本课环节 3/7 · 预计还需 4 分钟」。</summary>
    private void UpdateEta()
    {
        if (!_watch.IsRunning) return;
        var elapsed = _watch.Elapsed.TotalSeconds;
        var frac = _cycleTotal > 0 ? Math.Clamp((double)_cycleDone / _cycleTotal, 0, 1) : 0;
        var doneLessons = Math.Max(0, _lessonIndex - 1);
        var unitDone = doneLessons + frac;
        var unitTotal = Math.Max(1, _lessonTotal);
        var remain = unitDone > 0.05 ? elapsed / unitDone * Math.Max(0, unitTotal - unitDone) : 0;
        var text = $"已用 {ShortSpan(elapsed)}";
        if (_lessonTotal > 0) text += $" · 第 {Math.Max(1, _lessonIndex)}/{_lessonTotal} 课时";
        if (_cycleTotal > 0) text += $" · 本课环节 {_cycleDone}/{_cycleTotal}";
        if (unitDone > 0.05 && remain > 1) text += $" · 预计还需 {ShortSpan(remain)}";
        TimeText.Text = text;
    }

    private static string ShortSpan(double seconds)
    {
        if (seconds < 60) return $"{seconds:0} 秒";
        var m = (int)(seconds / 60);
        var s = (int)Math.Round(seconds % 60);
        if (s >= 60) { m++; s = 0; }
        return s == 0 ? $"{m} 分钟" : $"{m} 分 {s} 秒";
    }

    private void Log(string text)
    {
        if (text.Length == 0) { LogBox.AppendText("\n"); return; }
        var now = _watch.IsRunning ? _watch.Elapsed : TimeSpan.Zero;
        var delta = now - _lastLogAt;
        _lastLogAt = now;
        var tail = _watch.IsRunning && delta.TotalSeconds >= 0.2 ? $" +{delta.TotalSeconds:0.0}s" : "";
        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}{tail}] {text}\n");
        LogBox.ScrollToEnd();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        SyncTask(busy);
        SplitButton.IsEnabled = !busy;
        ResplitButton.IsEnabled = !busy;
        RunButton.IsEnabled = !busy;
        RunAllButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        ConfirmButton.IsEnabled = !busy && _pendingLesson is not null;
        ReplanButton.IsEnabled = !busy && _pendingLesson is not null;
        CardGrid.IsReadOnly = busy;
        UpdatePlanPanel();
    }

    // ══════════════════ 教案面板 ══════════════════

    private void UpdatePlanPanel()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(UpdatePlanPanel); return; }
        PlanPreview.Text = _lastPlanFull.Length > 0 ? _lastPlanFull : "（还没有教案）";
        var hasFile = _lastPlanPath.Length > 0 && File.Exists(_lastPlanPath);
        PlanEditButton.IsEnabled = !_busy && _lastPackId.Length > 0 && hasFile;
        PlanOpenFileButton.IsEnabled = !_busy && hasFile;
    }

    private void PlanEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPackId.Length == 0) return;
        var pack = LessonPack.Find(_lastPackId);
        if (pack is null || !pack.HasPlan)
        {
            StatusText.Text = "找不到这份教案，可能已被移动或删除。";
            return;
        }
        var owner = Window.GetWindow(this) ?? Application.Current?.MainWindow;
        if (owner is null)
        {
            StatusText.Text = "找不到宿主窗口，无法打开教案窗口。";
            return;
        }
        var win = new TeachingDocWindow(owner, TeachingDocKind.LessonPlan, pack,
            LessonPack.SidecarPath(_lastPlanPath));
        win.Closed += (_, _) =>
        {
            _lastPlanFull = LessonPack.PlanFullText(_lastPackId);
            if (_pending is not null) _pendingPlanFull = _lastPlanFull;
            UpdatePlanPanel();
            Log("教案已更新：生成课件时会用新的教案原文；要重排环节请点「重排动作卡」。");
        };
        win.Show();
    }

    private void PlanOpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPlanPath.Length == 0 || !File.Exists(_lastPlanPath)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_lastPlanPath) { UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = "打开失败：" + ex.GetBaseException().Message; }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { /* 已释放 */ }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { /* 已释放 */ }
        CloseRequested?.Invoke();
    }

    // ── 视图化（P1.2）：宿主决定「关闭」意味着什么 ──────────────────────────

    /// <summary>视图请求宿主关闭自己（独立窗口 → Close()；教学形态标签 → ViewHost.Close）。</summary>
    public event Action? CloseRequested;

    /// <summary>是否显示自带标题栏：独立窗口要；教学形态标签里不要（标签自带标题与关闭）。</summary>
    public bool ShowTitleBar
    {
        set
        {
            TitleBar.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            if (TitleBar.Parent is Grid g && g.RowDefinitions.Count > 0)
                g.RowDefinitions[0].Height = value ? new GridLength(40) : new GridLength(0);
        }
    }

    // ── IViewStateful：关掉标签 / 切换形态后重新打开，填到一半的内容还在 ─────

    private sealed class ViewState
    {
        public string Grade { get; set; } = "";
        public string Subject { get; set; } = "";
        public string Chapter { get; set; } = "";
        public string Topic { get; set; } = "";
        public string Duration { get; set; } = "";
        public bool StopAtCards { get; set; } = true;
        public bool Research { get; set; } = true;
        public bool SelfCheck { get; set; }
    }

    public string SaveState()
    {
        var s = new ViewState
        {
            Grade = GradeBox.Text ?? "",
            Subject = SubjectBox.Text ?? "",
            Chapter = ChapterBox.Text ?? "",
            Topic = TopicBox.Text ?? "",
            Duration = DurationBox.Text ?? "",
            StopAtCards = StopAtCardsCheck.IsChecked == true,
            Research = ResearchCheck.IsChecked == true,
            SelfCheck = SelfCheckBox.IsChecked == true,
        };
        return JsonSerializer.Serialize(s);
    }

    public void RestoreState(string state)
    {
        try
        {
            var s = JsonSerializer.Deserialize<ViewState>(state);
            if (s is null) return;
            if (s.Grade.Length > 0) GradeBox.Text = s.Grade;
            if (s.Subject.Length > 0) SubjectBox.Text = s.Subject;
            if (s.Chapter.Length > 0) ChapterBox.Text = s.Chapter;
            if (s.Topic.Length > 0) TopicBox.Text = s.Topic;
            if (s.Duration.Length > 0) DurationBox.Text = s.Duration;
            StopAtCardsCheck.IsChecked = s.StopAtCards;
            ResearchCheck.IsChecked = s.Research;
            SelfCheckBox.IsChecked = s.SelfCheck;
        }
        catch { /* 状态坏了就按默认值打开 */ }
    }

    // ── IViewCancellable：只在显式关闭 / 停止 / 退出时取消，形态切换隐藏时不取消 ──

    public bool IsRunning => _busy;

    public void CancelRunning()
    {
        try { _cts?.Cancel(); } catch { /* 已释放 */ }
    }

    // ── 跨形态任务（M6）：任务登记在 TaskRunner，形态切换隐藏视图时继续跑 ────────

    public string TaskOwnerKey { get => _taskOwnerKey; set => _taskOwnerKey = value ?? ""; }

    /// <summary>与 _busy 同步：开始跑就登记任务，停下来就结束任务（被取消则记为已取消）。</summary>
    private void SyncTask(bool busy)
    {
        if (busy)
        {
            if (_taskId is null)
                _taskId = TaskRunner.Start("一键备课", _taskOwnerKey,
                    () => { try { _cts?.Cancel(); } catch { /* 已释放 */ } }).Id;
        }
        else if (_taskId is not null)
        {
            var id = _taskId;
            _taskId = null;
            if (_cts?.IsCancellationRequested == true) TaskRunner.Cancel(id);
            else TaskRunner.Complete(id, ok: true);
        }
    }

    /// <summary>把当前步骤与估算进度报给任务层（跨形态进度指示用）。</summary>
    private void ReportTask(string status)
    {
        if (_taskId is null) return;
        double? p = null;
        if (_lessonTotal > 0)
        {
            var frac = _cycleTotal > 0 ? Math.Clamp((double)_cycleDone / _cycleTotal, 0, 1) : 0;
            p = Math.Clamp((Math.Max(0, _lessonIndex - 1) + frac) / Math.Max(1, _lessonTotal), 0, 1);
        }
        TaskRunner.Report(_taskId, p, status);
    }
}
