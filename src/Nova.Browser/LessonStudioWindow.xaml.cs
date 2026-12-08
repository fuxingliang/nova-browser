using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Nova.Browser;

/// <summary>
/// 教学工作台：左边课件库，右边“题目 → 自动生成”。
/// 生成交给本机/校园服务器的讲题引擎，Nova 只负责收题、保存和课堂播放。
/// </summary>
public partial class LessonStudioWindow : Window
{
    private sealed class ModelChoice
    {
        public string Label { get; init; } = "";
        public string BaseUrl { get; init; } = "";
        public string ApiKey { get; init; } = "";
        public string Model { get; init; } = "";
        public override string ToString() => Label;
    }

    private LessonPlayerWindow? _player;
    private readonly LessonRelay _lessonRelay;
    private string? _lastLessonPath;
    private CoursewareTags? _lastLessonTags;
    private List<CoursewareItem> _allLessons = [];
    private bool _libraryLoaded;
    private bool _libraryLoading;
    private bool _tagFilling;
    private string _problemBeforeImport = "";
    private string _answerBeforeImport = "";
    private string _importedProblemText = "";
    private bool _hasImportUndo;
    /// <summary>最近获得焦点的输入框：点数学符号键时不抢焦点，符号插到它里面。</summary>
    private TextBox? _lastInputBox;
    /// <summary>非空表示正在编辑这份课件：生成时覆盖它，而不是新建。</summary>
    private string? _editingPath;

    /// <summary>生成过程的分段提示：按已用时间往下走，让老师知道现在卡在哪一步、还要等多久。</summary>
    private static readonly (int At, string Text)[] GenerateStages =
    [
        (0, "① 读题、排讲解步骤…（约 20–40 秒）"),
        (40, "② 做题并做数学校验…（约 10–20 秒）"),
        (70, "③ 逐句配音…（最慢的一步，约 1–2 分钟）"),
        (165, "④ 排版成片…（马上就好）"),
        (200, "步骤多，还在跑；可以切到别的窗口等…"),
    ];

    private readonly System.Windows.Threading.DispatcherTimer _stageTimer =
        new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime _busySince;

    public LessonStudioWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        _lessonRelay = new LessonRelay(SmallExamServer.Shared);
        SmallExamServer.Shared.LessonPhotoReceived += OnLessonPhotoReceived;
        PhonePopup.Closed += (_, _) =>
        {
            // 浮层关掉后立即断开手机上传通道（口令作废、中继停止）
            SmallExamServer.Shared.LessonToken = "";
            _lessonRelay.Stop();
        };
        Closed += (_, _) =>
        {
            SmallExamServer.Shared.LessonPhotoReceived -= OnLessonPhotoReceived;
            HidePhonePanel();
        };
        Loaded += (_, _) =>
        {
            EngineUrlBox.Text = AppSettings.LessonEngineUrl;
            BuildModelChoices();
            InitTags();
            LoadLibrary();
            MathPreview.Render(AnswerPreview, MathText.ToTex(AnswerBox.Text));
        };
    }

    private void BuildModelChoices()
    {
        var choices = new List<ModelChoice>();
        var defaultChoice = new ModelChoice
        {
            Label = $"Nova 默认模型（{AppSettings.LlmModel}）",
            BaseUrl = AppSettings.LlmBaseUrl,
            ApiKey = AppSettings.LlmKeyFor(),
            Model = AppSettings.LlmModel,
        };
        choices.Add(defaultChoice);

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
                ApiKey = AppSettings.LlmKeyFor(ep.BaseUrl),
                Model = model ?? "",
            });
        }

        ModelBox.ItemsSource = choices;
        // 默认端点若是 localhost 的 mock/未启动服务，优先用已经配置好的云端端点
        ModelBox.SelectedIndex =
            AppSettings.LlmBaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase)
            && choices.Count > 1 ? 1 : 0;
        UpdateSettingsSummary();
    }

    /// <summary>收起状态下的一行摘要：当前模型 + 生成服务地址。</summary>
    private void UpdateSettingsSummary()
    {
        var model = ModelBox.SelectedItem as ModelChoice;
        var engine = EngineUrlBox.Text.Trim();
        if (engine.Length == 0) engine = AppSettings.LessonEngineUrl;
        var host = Uri.TryCreate(engine, UriKind.Absolute, out var uri)
            ? (uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}")
            : engine;
        SettingsSummary.Text = $"{(model?.Label ?? "未选模型")} · 引擎 {host}";
    }

    private void SettingsToggle_Click(object sender, RoutedEventArgs e)
    {
        var open = SettingsPanel.Visibility != Visibility.Visible;
        SettingsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SettingsToggle.Content = open ? "收起设置" : "生成设置";
    }

    private void ModelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateSettingsSummary();

    private void EngineUrlBox_LostFocus(object sender, RoutedEventArgs e)
        => UpdateSettingsSummary();

    /// <summary>左栏只列根目录的讲题课件；整课 / 讲评 / 教案 / 练习单与文件夹统一进「课件库」。</summary>
    private async void LoadLibrary()
    {
        if (_libraryLoading) return;
        _libraryLoading = true;
        try
        {
            // 扫描放后台：课件多了也不卡窗口
            var items = await Task.Run(() => CoursewareStore.Scan()
                .Where(x => x.Folder.Length == 0 && x.Kind == "lesson")
                .ToList());
            items.Sort((a, b) => b.Modified.CompareTo(a.Modified));
            _allLessons = items;
            _libraryLoaded = true;
            ApplyFilter();
            UpdateCtxText();
        }
        finally { _libraryLoading = false; }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_libraryLoaded) ApplyFilter();
    }

    private void LibraryFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_libraryLoaded) ApplyFilter();
    }

    /// <summary>按搜索词与「只看当前章节」过滤左栏；筛选只影响显示，不动磁盘文件。</summary>
    private void ApplyFilter()
    {
        var query = (SearchBox.Text ?? "").Trim();
        var ctx = TeachingContext.Current;
        var checkedOnly = OnlyCurrentBox.IsChecked == true;
        var onlyCurrent = checkedOnly && HasContext(ctx);

        IEnumerable<CoursewareItem> view = _allLessons;
        if (query.Length > 0)
            view = view.Where(x => x.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        if (onlyCurrent)
            view = view.Where(x => MatchesContext(x, ctx));

        var list = view.ToList();
        LessonList.ItemsSource = list;
        CountText.Text = list.Count == _allLessons.Count
            ? $"{list.Count} 份"
            : $"{list.Count} / {_allLessons.Count} 份";
        EmptyHint.Text = _allLessons.Count == 0
            ? "还没有课件。\n在右边粘题或截图，生成第一份。"
            : "没有匹配的课件。\n清空搜索或关掉筛选试试。";
        EmptyHint.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FilterHint.Text = checkedOnly ? DescribeContext(ctx) : "";
    }

    private static bool HasContext(TeachingContext ctx)
        => ctx.ChapterId.Length > 0 || ctx.Grade.Length > 0 || ctx.Subject.Length > 0;

    private static bool MatchesContext(CoursewareItem item, TeachingContext ctx)
    {
        if (ctx.ChapterId.Length > 0)
        {
            if (item.ChapterId.Length > 0)
                return item.ChapterId == ctx.ChapterId || item.ChapterPath.Contains(ctx.ChapterId);
            // 老课件没有 chapter_path：退化为按章节名匹配
            return item.ChapterName.Length > 0 && item.ChapterName == ctx.ChapterName;
        }
        if (ctx.Grade.Length > 0 && !string.Equals(item.Grade, ctx.Grade, StringComparison.Ordinal)) return false;
        if (ctx.Subject.Length > 0 && !string.Equals(item.Subject, ctx.Subject, StringComparison.Ordinal)) return false;
        if (ctx.Term.Length > 0 && item.Term.Length > 0
            && !string.Equals(item.Term, ctx.Term, StringComparison.Ordinal)) return false;
        return true;
    }

    private static string DescribeContext(TeachingContext ctx)
    {
        var text = string.Join(" · ", new[] { ctx.Grade, ctx.Subject, ctx.ChapterName }
            .Where(x => x.Length > 0));
        return text.Length > 0 ? text : "还没选年级 / 章节";
    }

    /// <summary>刷新列表后把刚生成的课件选中并滚到可见位置，老师不用再找。</summary>
    private void SelectLesson(string path)
    {
        var hit = FindVisibleLesson(path);
        if (hit is null && _libraryLoaded)
        {
            // 新课件可能被当前筛选挡住：先清筛选再选
            if (OnlyCurrentBox.IsChecked == true) OnlyCurrentBox.IsChecked = false;
            if (!string.IsNullOrEmpty(SearchBox.Text)) SearchBox.Text = "";
            ApplyFilter();
            hit = FindVisibleLesson(path);
        }
        LessonList.SelectedItem = hit;
        if (hit is not null) LessonList.ScrollIntoView(hit);
    }

    private CoursewareItem? FindVisibleLesson(string path)
        => (LessonList.ItemsSource as IEnumerable<CoursewareItem>)?.FirstOrDefault(
            x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));

    // ══════════════════ 本次归类（与教学工作台上下文联动） ══════════════════

    /// <summary>章节下拉项：册/章/节，缩进显示层级。</summary>
    private sealed class ChapterPick
    {
        public TeachingCurriculum.Node Node { get; init; } = new();
        public bool IsSection { get; init; }
        public string Name => Node.Id.Length == 0 ? "（不指定章节）" : (IsSection ? "　" + Node.Name : Node.Name);
        public override string ToString() => Name;
    }

    private const string NoChoice = "不限";

    private void InitTags()
    {
        var ctx = CoursewareTags.FromContext();
        _tagFilling = true;
        try
        {
            var grades = new List<string> { NoChoice };
            grades.AddRange(TeachingCurriculum.Grades);
            TagGradeBox.ItemsSource = grades;
            TagGradeBox.SelectedItem = grades.Contains(ctx.Grade) ? ctx.Grade : NoChoice;

            var subjects = new List<string> { NoChoice };
            subjects.AddRange(TeachingCurriculum.Subjects);
            TagSubjectBox.ItemsSource = subjects;
            TagSubjectBox.SelectedItem = subjects.Contains(ctx.Subject) ? ctx.Subject : NoChoice;
        }
        finally { _tagFilling = false; }

        RebuildChapters(ctx.ChapterId);
        UpdateTagHint();
        UpdateCtxText();
        UpdateMathTools();
    }

    private static string ComboValue(ComboBox box)
        => box.SelectedItem as string is { } s && s != NoChoice ? s : "";

    private void RebuildChapters(string keepId)
    {
        var grade = ComboValue(TagGradeBox);
        var subject = ComboValue(TagSubjectBox);
        var list = new List<ChapterPick> { new() };
        try
        {
            foreach (var chapter in TeachingCurriculum.Chapters(grade, subject, null))
            {
                list.Add(new ChapterPick { Node = chapter });
                foreach (var section in chapter.Children)
                    list.Add(new ChapterPick { Node = section, IsSection = true });
            }
        }
        catch { /* 教材树不可用时只留「不指定章节」 */ }

        _tagFilling = true;
        try
        {
            TagChapterBox.ItemsSource = list;
            var keep = keepId.Length == 0
                ? null
                : list.FirstOrDefault(x => string.Equals(x.Node.Id, keepId, StringComparison.OrdinalIgnoreCase));
            // 章节不在当前年级/学科下时，退回教学上下文里的章节
            if (keep is null && keepId.Length > 0)
            {
                var ctx = TeachingContext.Current;
                var node = TeachingCurriculum.Find(keepId);
                if (node is not null && (ctx.Grade.Length == 0 || grade.Length == 0 || ctx.Grade == grade))
                    keep = new ChapterPick { Node = node };
            }
            TagChapterBox.SelectedItem = keep ?? list[0];
        }
        finally { _tagFilling = false; }
    }

    private void TagFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_tagFilling) return;
        RebuildChapters("");
        UpdateTagHint();
        UpdateMathTools();
    }

    /// <summary>
    /// 符号条 / 公式预览只对数理化生有用；选了语文、英语、史地政就收起来，
    /// 免得老师误以为要写公式（引擎那边也会换成对应学科的提示词）。
    /// </summary>
    private void UpdateMathTools()
    {
        var mathy = IsMathSubject();
        MathBar.Visibility = mathy ? Visibility.Visible : Visibility.Collapsed;
        AnswerPreviewBox.Visibility = mathy ? Visibility.Visible : Visibility.Collapsed;
        AnswerHint.Text = mathy
            ? "直接写就行：√232、23/43、3^4，下方预览就是课件里的样子；上面的按钮只是帮你插符号，不会出现 LaTeX；Ctrl+Enter 直接生成。"
            : "分小问就换行写；Ctrl+Enter 直接生成。";
    }

    /// <summary>数理化生才走「自然数学 → LaTeX」；语文、英语、史地政按原文送入引擎。</summary>
    private bool IsMathSubject()
    {
        var subject = ComboValue(TagSubjectBox);
        return subject.Length == 0
            || subject.Contains("数学") || subject.Contains("物理")
            || subject.Contains("化学") || subject.Contains("生物");
    }

    private void TagChapter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_tagFilling) return;
        UpdateTagHint();
    }

    /// <summary>本次生成要写进课件的标签：下拉优先，章节带上祖先链。</summary>
    private CoursewareTags CurrentTags()
    {
        var grade = ComboValue(TagGradeBox);
        var subject = ComboValue(TagSubjectBox);
        var term = TeachingContext.Current.Term;
        if (TagChapterBox.SelectedItem is not ChapterPick { Node.Id.Length: > 0 } pick)
            return new CoursewareTags
            {
                Term = term, Grade = grade, Subject = subject,
                Textbook = TeachingCurriculum.PreferredTextbook(grade, subject),
            };

        var fromNode = CoursewareTags.FromNode(pick.Node, term);
        return new CoursewareTags
        {
            Term = term,
            Grade = grade.Length > 0 ? grade : fromNode.Grade,
            Subject = subject.Length > 0 ? subject : fromNode.Subject,
            Textbook = fromNode.Textbook,
            ChapterId = fromNode.ChapterId,
            ChapterName = fromNode.ChapterName,
            ChapterPath = fromNode.ChapterPath,
        };
    }

    private void FollowContext_Click(object sender, RoutedEventArgs e)
    {
        InitTags();
        StatusText.Text = "已按工作台的年级 / 章节重新填好";
    }

    private void UpdateTagHint()
    {
        var tags = CurrentTags();
        TagHint.Text = tags.IsEmpty ? "（没选也行，生成后能在课件库里补）" : tags.Summary;
    }

    private void UpdateCtxText()
    {
        var tags = CurrentTags();
        CtxText.Text = tags.IsEmpty
            ? "给题 → 自动生成 → 课堂播放 · 还没选年级和章节"
            : $"给题 → 自动生成 → 课堂播放 · {tags.Summary}";
    }

    private static string FormatDuration(double seconds)
    {
        var total = (int)Math.Round(seconds);
        return $"{total / 60}:{total % 60:00}";
    }

    private async void GenerateButton_Click(object sender, RoutedEventArgs e)
    {
        var rawProblem = ProblemBox.Text.Trim();
        if (rawProblem.Length == 0)
        {
            // 编辑模式下没题目：只保存标题 / 归属，不用重新生成
            if (_editingPath is { Length: > 0 } editingPath)
            {
                SaveMetaOnly(editingPath);
                return;
            }
            StatusText.Text = "请先粘贴题目";
            ProblemBox.Focus();
            return;
        }
        if (ModelBox.SelectedItem is not ModelChoice model)
        {
            StatusText.Text = "没有可用模型，请先在设置里添加模型端点";
            return;
        }

        var engine = EngineUrlBox.Text.Trim();
        if (engine.Length == 0) engine = AppSettings.LessonEngineUrl;
        AppSettings.LessonEngineUrl = engine;
        AppSettings.Save();

        StatusText.Text = "正在检查讲题引擎…";
        var (engineOk, engineDetail) = await LessonEngineLauncher.EnsureRunningAsync(CancellationToken.None);
        if (!engineOk)
        {
            ShowResult(false, engineDetail + "\n\n请把 NovaLessonEngine.exe 放到 Nova 安装目录，或手动启动后点「检测」。");
            StatusText.Text = "讲题引擎未就绪";
            return;
        }

        HidePhonePanel();
        ClearResult();
        var tags = CurrentTags();
        var title = TitleBox.Text.Trim();
        // 老师写的是自然数学（√232、23/43、3^4）：送引擎前转成行内公式，sidecar 仍存自然写法；
        // 语文、英语、史地政按原文送入，不做公式转换
        var mathy = IsMathSubject();
        var problem = mathy ? MathText.ToTex(rawProblem) : rawProblem;
        var rawAnswer = AnswerBox.Text.Trim();
        var answer = mathy ? MathText.ToTex(rawAnswer) : rawAnswer;
        var target = _editingPath;
        var editing = target is { Length: > 0 };
        SetBusy(true, editing ? "正在更新讲题课件…" : "正在生成讲题课件…");
        StartGenerateStages();
        try
        {
            var result = await LessonEngineClient.GenerateAsync(
                problem,
                answer,
                new LessonEngineClient.Endpoint
                {
                    BaseUrl = model.BaseUrl,
                    ApiKey = model.ApiKey,
                    Model = model.Model,
                    Label = model.Label,
                },
                tags,
                CancellationToken.None);

            if (!result.Ok)
            {
                ShowResult(false, result.Error);
                StatusText.Text = "生成失败";
                return;
            }

            // 源（题目 / 答案 / 分镜）跟着课件一起存：以后随时能回来改
            var source = new LessonEngineClient.SourceInfo
            {
                Problem = rawProblem,
                Answer = rawAnswer,
                Title = title,
                Model = model.Label,
            };
            var path = LessonEngineClient.SaveLesson(result, tags,
                title.Length > 0 ? title : null, target, source);
            LoadLibrary();
            ShowResult(true, result, path, tags);
            SelectLesson(path);
            if (editing)
            {
                _editingPath = path;
                EditBannerText.Text =
                    $"正在编辑：{System.IO.Path.GetFileNameWithoutExtension(path)}\n" +
                    "已按新内容更新（旧版留在 .nova\\versions），可继续改动后再更新。";
                StatusText.Text = "已更新这份课件（旧版已留底，课件库可继续编辑）";
            }
            else
            {
                StatusText.Text = "已生成并保存，可先预览、共享，再进课堂（课堂里 Ctrl + / − 调字号，默认 115%）";
            }
        }
        catch (Exception ex)
        {
            ShowResult(false, ex.GetBaseException().Message);
            StatusText.Text = "生成失败";
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private void ImportProblemButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ImportPopup.IsOpen) HidePhonePanel(); // 换导入方式时先收起手机二维码
        ImportPopup.IsOpen = !ImportPopup.IsOpen;
    }

    /// <summary>下拉已展开时再点按钮：先关掉并吞掉 Click，避免“关掉又立刻打开”。</summary>
    private void ImportProblemButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!ImportPopup.IsOpen) return;
        ImportPopup.IsOpen = false;
        e.Handled = true;
    }

    private async void PasteImageButton_Click(object sender, RoutedEventArgs e)
    {
        ImportPopup.IsOpen = false;
        BitmapSource? image = null;
        try
        {
            if (Clipboard.ContainsImage()) image = Clipboard.GetImage();
        }
        catch (Exception ex)
        {
            StatusText.Text = "读取剪贴板失败：" + ex.GetBaseException().Message;
            return;
        }
        if (image == null)
        {
            StatusText.Text = "剪贴板里没有图片：先截图（Win+Shift+S），再点这里";
            return;
        }
        await ExtractFromImageAsync(image, "剪贴板截图");
    }

    private async void PickImageButton_Click(object sender, RoutedEventArgs e)
    {
        ImportPopup.IsOpen = false;
        var dlg = new OpenFileDialog
        {
            Title = "选择题目图片",
            Filter = "图片 (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(dlg.FileName);
            bitmap.EndInit();
            bitmap.Freeze();
            await ExtractFromImageAsync(bitmap, System.IO.Path.GetFileName(dlg.FileName));
        }
        catch (Exception ex)
        {
            StatusText.Text = "读取图片失败：" + ex.GetBaseException().Message;
        }
    }

    private async void PhoneButton_Click(object sender, RoutedEventArgs e)
    {
        ImportPopup.IsOpen = false;
        if (PhonePopup.IsOpen)
        {
            HidePhonePanel();
            return;
        }
        if (!SmallExamServer.Shared.EnsureStarted())
        {
            StatusText.Text = "拍题服务启动失败，请检查端口占用后重试";
            return;
        }
        var token = Guid.NewGuid().ToString("N")[..10];
        SmallExamServer.Shared.LessonToken = token;
        var lanUrl = SmallExamServer.Shared.BaseUrl + "/lesson?t=" + token;
        PhoneQr.Source = null;
        PhoneHint.Text = "正在准备拍题码…";
        PhoneStatus.Text = "";
        PhonePopup.IsOpen = true;

        var relayUrl = await _lessonRelay.EnsureStartedAsync(lanUrl);
        if (SmallExamServer.Shared.LessonToken != token)
        {
            // 等待中继时用户已收起面板
            _lessonRelay.Stop();
            return;
        }

        var url = relayUrl.Length > 0 ? relayUrl : lanUrl;
        var qr = QrCodeHelper.Create(url, 8);
        PhoneQr.Source = qr;
        PhoneQr.Visibility = qr is null ? Visibility.Collapsed : Visibility.Visible;
        if (relayUrl.Length > 0)
        {
            PhoneHint.Text = "手机扫码即可拍题：同一 Wi-Fi 直连电脑，不同网络走外网中继。";
            PhoneStatus.Text = "外网中继已开启";
        }
        else if (SmallExamServer.Shared.LanIp == "127.0.0.1")
        {
            PhoneHint.Text = "未检测到局域网地址，且外网中继未开启：请先把电脑连上 Wi-Fi，或登录校园账号后重试。";
            PhoneStatus.Text = _lessonRelay.Status;
        }
        else
        {
            PhoneHint.Text = "手机与电脑连同一 Wi-Fi，扫码后拍题目；照片只传到这台电脑。";
            PhoneStatus.Text = _lessonRelay.Status;
        }
    }

    private void ClosePhonePanel_Click(object sender, RoutedEventArgs e) => HidePhonePanel();

    private void HidePhonePanel()
    {
        PhonePopup.IsOpen = false;
        PhoneQr.Source = null;
        SmallExamServer.Shared.LessonToken = "";
        _lessonRelay.Stop();
    }

    /// <summary>手机上传完成（后台线程）：切回 UI 线程，读图后走同一个识别流程。</summary>
    private void OnLessonPhotoReceived(LessonPhoto photo)
    {
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (!PhonePopup.IsOpen)
            {
                try { File.Delete(photo.Path); } catch { }
                return;
            }
            PhoneStatus.Text = $"已收到手机照片 #{photo.Seq}，正在识别…";
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.UriSource = new Uri(photo.Path);
                bitmap.EndInit();
                bitmap.Freeze();
                try { File.Delete(photo.Path); } catch { /* 文件被占用就留给用户清理 */ }
                HidePhonePanel();
                await ExtractFromImageAsync(bitmap, "手机照片");
            }
            catch (Exception ex)
            {
                PhoneStatus.Text = "读取手机照片失败：" + ex.GetBaseException().Message;
            }
        }));
    }

    /// <summary>图片 → 题干：识别结果回填到输入框，老师核对后再生成。</summary>
    private async Task ExtractFromImageAsync(BitmapSource source, string label)
    {
        if (ModelBox.SelectedItem is not ModelChoice model)
        {
            StatusText.Text = "没有可用模型，请先在设置里添加模型端点";
            return;
        }

        var engine = EngineUrlBox.Text.Trim();
        if (engine.Length == 0) engine = AppSettings.LessonEngineUrl;
        AppSettings.LessonEngineUrl = engine;
        AppSettings.Save();

        StatusText.Text = "正在检查讲题引擎…";
        var (engineOk, engineDetail) = await LessonEngineLauncher.EnsureRunningAsync(CancellationToken.None);
        if (!engineOk)
        {
            ShowExtractError(engineDetail + "\n\n请把 NovaLessonEngine.exe 放到 Nova 安装目录，或手动启动后点「检测连接」。");
            StatusText.Text = "讲题引擎未就绪";
            return;
        }

        SetBusy(true, $"正在识别{label}里的题目…");
        ClearResult();
        try
        {
            var (bytes, mime) = EncodePng(FitToMaxSide(source, 1800));
            var result = await LessonEngineClient.ExtractAsync(
                bytes,
                mime,
                new LessonEngineClient.Endpoint
                {
                    BaseUrl = model.BaseUrl,
                    ApiKey = model.ApiKey,
                    Model = model.Model,
                    Label = model.Label,
                },
                CurrentTags(),
                CancellationToken.None);

            if (!result.Ok)
            {
                ShowExtractError(result.Error);
                StatusText.Text = "识别失败";
                return;
            }

            _problemBeforeImport = ProblemBox.Text;
            _answerBeforeImport = AnswerBox.Text;
            _importedProblemText = result.Problem;
            _hasImportUndo = true;
            ProblemBox.Text = result.Problem;
            // 老师已经写过答案就不覆盖识别结果，只填空着的
            if (!string.IsNullOrWhiteSpace(result.Answer) && string.IsNullOrWhiteSpace(AnswerBox.Text))
                AnswerBox.Text = result.Answer;
            ProblemSourceText.Text = $"来自：{label} · 已识别";
            ProblemSourcePanel.Visibility = Visibility.Visible;
            var note = result.Warnings.Count > 0 ? "（" + string.Join("；", result.Warnings) + "）" : "";
            StatusText.Text = "已识别，请核对题目后再生成" + note;
            ProblemBox.Focus();
            ProblemBox.CaretIndex = ProblemBox.Text.Length;
        }
        catch (Exception ex)
        {
            ShowExtractError(ex.GetBaseException().Message);
            StatusText.Text = "识别失败";
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    /// <summary>撤销本次图片导入，恢复导入前的题目与答案。</summary>
    private void UndoImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasImportUndo) return;
        _hasImportUndo = false;
        ProblemBox.Text = _problemBeforeImport;
        AnswerBox.Text = _answerBeforeImport;
        ProblemSourcePanel.Visibility = Visibility.Collapsed;
        StatusText.Text = "已撤销导入，恢复原来的题目";
    }

    /// <summary>老师手动改题后，来源标签与「撤销导入」不再代表当前内容，直接收掉。</summary>
    private void ProblemBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_hasImportUndo || ProblemBox.Text == _importedProblemText) return;
        _hasImportUndo = false;
        ProblemSourcePanel.Visibility = Visibility.Collapsed;
    }

    // ══════════════════ 数学符号 / 公式输入 ══════════════════

    /// <summary>
    /// 符号键要插进「上一次点过的输入框」。按钮已设 Focusable=False，
    /// 点它不会让输入框失焦，这里只是兜底记录当前目标。
    /// </summary>
    private void InputBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box) _lastInputBox = box;
    }

    /// <summary>字符类符号：Unicode 在 MathJax 与普通文本里都能正常显示。</summary>
    private static readonly Dictionary<string, string> MathChars = new()
    {
        ["le"] = "≤",
        ["ge"] = "≥",
        ["ne"] = "≠",
        ["pm"] = "±",
        ["pi"] = "π",
        ["angle"] = "∠",
        ["triangle"] = "△",
        ["perp"] = "⊥",
        ["parallel"] = "∥",
    };

    private void MathKey_Click(object sender, RoutedEventArgs e)
    {
        // 处理器挂在 WrapPanel 上（Button.Click 冒泡上来），sender 是面板本身，
        // 真正的按键要看事件源，否则取不到 Tag、点了没反应。
        var button = e.Source as Button ?? FindButton(e.OriginalSource as DependencyObject);
        if (button is not { Tag: string tag } || tag.Length == 0) return;
        var box = _lastInputBox ?? AnswerBox;

        // 公式键不弹窗、不写 LaTeX：只插人类写法，边写边看下方预览
        switch (tag)
        {
            case "sqrt":
                InsertPlain(box, "√");
                return;
            case "frac":
                InsertPlain(box, "/");
                return;
            case "sup":
                InsertPlain(box, "^2", selectTail: true);
                return;
            case "sub":
                InsertPlain(box, "_2", selectTail: true);
                return;
        }

        InsertMathText(box, tag);
    }

    private static Button? FindButton(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is Button b) return b;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    /// <summary>
    /// 插一段纯文本：有选中就替换，光标落到末尾；<paramref name="selectTail"/> 为真时选中末尾那个字符
    /// （例如插 <c>^2</c> 后 2 处于选中状态，直接打自己的指数就替换掉了）。
    /// </summary>
    private void InsertPlain(TextBox box, string text, bool selectTail = false)
    {
        var full = box.Text ?? "";
        var start = Math.Clamp(box.SelectionStart, 0, full.Length);
        var length = Math.Clamp(box.SelectionLength, 0, full.Length - start);
        box.Text = full.Remove(start, length).Insert(start, text);
        box.SelectionStart = selectTail && text.Length > 1 ? start + text.Length - 1 : start + text.Length;
        box.SelectionLength = selectTail && text.Length > 1 ? 1 : 0;
        box.Focus();
        _lastInputBox = box;
    }

    /// <summary>答案框变了就重排预览：自然写法先转公式，再按课件里的样子显示。</summary>
    private void AnswerBox_TextChanged(object sender, TextChangedEventArgs e)
        => MathPreview.Render(AnswerPreview, MathText.ToTex(AnswerBox.Text));

    /// <summary>字符类符号插到光标处（有选中就替换）。</summary>
    private void InsertMathText(TextBox box, string tag)
    {
        var text = box.Text ?? "";
        var start = Math.Clamp(box.SelectionStart, 0, text.Length);
        var length = Math.Clamp(box.SelectionLength, 0, text.Length - start);

        string insert;
        if (tag.StartsWith("txt:", StringComparison.Ordinal))
            insert = tag[4..];
        else if (MathChars.TryGetValue(tag, out var ch))
            insert = ch;
        else
            return;

        box.Text = text.Remove(start, length).Insert(start, insert);
        box.CaretIndex = start + insert.Length;
        box.SelectionLength = 0;
        box.Focus();
        _lastInputBox = box;
    }

    /// <summary>题目 / 答案里按 Ctrl+Enter 直接生成，不用再挪鼠标点按钮。</summary>
    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        GenerateButton_Click(sender, e);
    }

    /// <summary>长边超过 maxSide 时按比例缩小；网页/微信截图通常原样不动。</summary>
    private static BitmapSource FitToMaxSide(BitmapSource source, int maxSide)
    {
        var longest = Math.Max(source.PixelWidth, source.PixelHeight);
        if (longest <= maxSide) return source;
        var scaled = new TransformedBitmap(source, new ScaleTransform(maxSide / (double)longest, maxSide / (double)longest));
        scaled.Freeze();
        return scaled;
    }

    private static (byte[] Bytes, string Mime) EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return (stream.ToArray(), "image/png");
    }

    /// <summary>开始新一轮识别 / 生成前清掉上一份结果，避免误点旧课件的预览。</summary>
    private void ClearResult()
    {
        _lastLessonPath = null;
        ResultPanel.Visibility = Visibility.Collapsed;
        ResultActions.Visibility = Visibility.Collapsed;
    }

    private void ShowResult(bool ok, LessonEngineClient.Result result, string? path = null,
        CoursewareTags? tags = null)
    {
        _lastLessonPath = ok ? path : null;
        _lastLessonTags = ok ? tags : null;
        ResultPanel.Visibility = Visibility.Visible;
        ResultActions.Visibility = ok && path is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        ResultTitle.Text = ok ? $"已生成：{result.Title}" : "生成失败";
        ResultMeta.Text = ok
            ? $"{FormatDuration(result.Duration)} · {result.Id}" + (tags is null || tags.IsEmpty ? "" : $" · {tags.Summary}")
            : "";
        ResultWarning.Text = ok
            ? string.Join("\n", result.Warnings)
            : result.Error;
        ResultWarning.Foreground = ok
            ? new SolidColorBrush(Color.FromRgb(0xE0, 0xA0, 0x30))
            : new SolidColorBrush(Color.FromRgb(0xE0, 0x6A, 0x6A));
    }

    private void ShowExtractError(string error)
    {
        _lastLessonPath = null;
        ResultPanel.Visibility = Visibility.Visible;
        ResultActions.Visibility = Visibility.Collapsed;
        ResultTitle.Text = "识别失败";
        ResultMeta.Text = "";
        ResultWarning.Text = error;
        ResultWarning.Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0x6A, 0x6A));
    }

    /// <summary>预览：在主窗标签页里打开，先看排版与动画；确认后再进课堂全屏播放。</summary>
    private void PreviewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastLessonPath is not { Length: > 0 } path) return;
        if (Owner is MainWindow main)
        {
            main.OpenUrlInNewTab(new Uri(path).AbsoluteUri);
            return;
        }
        OpenPlayer(path);
    }

    private void PlayResultButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastLessonPath is { Length: > 0 } path) OpenPlayer(path);
    }

    private void ShowResult(bool ok, string error)
        => ShowResult(ok, new LessonEngineClient.Result { Ok = ok, Error = error });

    private void SetBusy(bool busy, string? status)
    {
        GenerateButton.IsEnabled = !busy;
        ImportProblemButton.IsEnabled = !busy;
        PasteImageButton.IsEnabled = !busy;
        PickImageButton.IsEnabled = !busy;
        PhoneButton.IsEnabled = !busy;
        SettingsToggle.IsEnabled = !busy;
        ModelBox.IsEnabled = !busy;
        EngineUrlBox.IsEnabled = !busy;
        ProbeButton.IsEnabled = !busy;
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!busy) _stageTimer.Stop();
        if (status != null) StatusText.Text = status;
    }

    /// <summary>按秒刷新生成进度：每一步写清在做什么、大概还要多久，不让老师干等一句「1–3 分钟」。</summary>
    private void StartGenerateStages()
    {
        _busySince = DateTime.Now;
        _stageTimer.Tick -= StageTimer_Tick;
        _stageTimer.Tick += StageTimer_Tick;
        StageTimer_Tick(null, EventArgs.Empty);
        _stageTimer.Start();
    }

    private void StageTimer_Tick(object? sender, EventArgs e)
    {
        var elapsed = Math.Max(0, (int)(DateTime.Now - _busySince).TotalSeconds);
        var line = GenerateStages[0].Text;
        foreach (var stage in GenerateStages)
        {
            if (elapsed >= stage.At) line = stage.Text;
        }
        StatusText.Text = $"{line} · 已用 {elapsed / 60}:{elapsed % 60:00}";
    }

    private async void ProbeButton_Click(object sender, RoutedEventArgs e)
    {
        var url = EngineUrlBox.Text.Trim();
        if (url.Length == 0) return;
        AppSettings.LessonEngineUrl = url;
        AppSettings.Save();
        StatusText.Text = "正在检测讲题引擎…";
        var (ok, detail) = await LessonEngineLauncher.EnsureRunningAsync(CancellationToken.None);
        StatusText.Text = detail;
        StatusText.Foreground = ok
            ? new SolidColorBrush(Color.FromRgb(0x3D, 0xBE, 0x6A))
            : new SolidColorBrush(Color.FromRgb(0xE0, 0xA0, 0x30));
    }

    private List<CoursewareItem> SelectedLessons()
        => LessonList.SelectedItems.OfType<CoursewareItem>().ToList();

    private void LessonList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (SelectedLessons().FirstOrDefault() is { } item)
            OpenPlayer(item.Path);
    }

    private void PlaySelectedButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedLessons();
        if (selected.Count == 0)
        {
            StatusText.Text = "先在左边选一份课件";
            return;
        }
        if (selected.Count == 1)
        {
            OpenPlayer(selected[0].Path);
            return;
        }
        try { _player?.Close(); } catch { /* 已关闭 */ }
        var paths = selected.Select(x => x.Path).ToList();
        _player = new LessonPlayerWindow(paths[0], new LessonPlaylist { Paths = paths }, _ => Activate());
        _player.Closed += (_, _) => _player = null;
        _player.Show();
        StatusText.Text = $"连播 {paths.Count} 份课件";
    }

    private void MenuPlay_Click(object sender, RoutedEventArgs e) => PlaySelectedButton_Click(sender, e);

    private void MenuPreview_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedLessons().FirstOrDefault();
        if (item is null) return;
        if (Owner is MainWindow main) main.OpenUrlInNewTab(new Uri(item.Path).AbsoluteUri);
        else OpenPlayer(item.Path);
    }

    // ══════════════════ 编辑已有课件 ══════════════════

    private void MenuEdit_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedLessons().FirstOrDefault();
        if (item is null)
        {
            StatusText.Text = "先在左边选一份课件";
            return;
        }
        EnterEditMode(item.Path);
    }

    private void EditResultButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastLessonPath is { Length: > 0 } path) EnterEditMode(path);
    }

    /// <summary>
    /// 把一份课件载回表单：题目 / 答案 / 标题 / 标签都填好，生成时覆盖原文件。
    /// 旧版本课件没存过源（没有 <c>source</c>），仍可改标题与标签后重新生成。
    /// </summary>
    private void EnterEditMode(string path)
    {
        if (path.Length == 0 || !File.Exists(path))
        {
            StatusText.Text = "这份课件已经不在了";
            return;
        }
        if (IsPptxDeck(path))
        {
            StatusText.Text = "这份课件由 PowerPoint 转换而来：要改内容请修改原 PPT 后重新导入";
            return;
        }
        var source = LessonEngineClient.ReadSource(path);
        var item = _allLessons.FirstOrDefault(
            x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        var title = source is { Title.Length: > 0 } ? source.Title : System.IO.Path.GetFileNameWithoutExtension(path);

        _editingPath = path;
        _hasImportUndo = false;
        ProblemSourcePanel.Visibility = Visibility.Collapsed;
        EditBanner.Visibility = Visibility.Visible;
        FormTitle.Text = "编辑讲题";
        GenerateButton.Content = "更新课件";
        TitleBox.Text = title;
        ProblemBox.Text = source?.Problem ?? "";
        AnswerBox.Text = source?.Answer ?? "";
        if (item is not null) FillTags(item.Tags);

        EditBannerText.Text = source is null
            ? $"正在编辑：{title}\n这份课件是之前生成的，没存题目原文：可以直接改标题 / 标签后更新，" +
              "或点「另存为新课件」重新出一份。"
            : $"正在编辑：{title}\n改完点「更新课件」会覆盖这份文件（旧版自动留底）；" +
              "想保留原文件就点「另存为新课件」。";
        ClearResult();
        StatusText.Text = source is null
            ? "已进入编辑：可改标题 / 归属，或粘贴新题目后更新"
            : "已载入原题目与答案，改完点「更新课件」";
        ProblemBox.Focus();
        ProblemBox.CaretIndex = ProblemBox.Text.Length;
    }

    private void ExitEdit_Click(object sender, RoutedEventArgs e)
    {
        ExitEditMode(keepInput: false);
        StatusText.Text = "已退出编辑，回到新建讲题";
    }

    /// <summary>保留当前题目 / 答案，但下一次生成另存为新课件，原课件不动。</summary>
    private void SaveAsNew_Click(object sender, RoutedEventArgs e)
    {
        if (_editingPath is null) return;
        ExitEditMode(keepInput: true);
        TitleBox.Text = "";
        StatusText.Text = "已转为新建：下一次生成会另存新课件，原课件不动";
    }

    private void ExitEditMode(bool keepInput)
    {
        _editingPath = null;
        EditBanner.Visibility = Visibility.Collapsed;
        FormTitle.Text = "新建讲题";
        GenerateButton.Content = "生成课件";
        if (!keepInput)
        {
            TitleBox.Text = "";
            ProblemBox.Text = "";
            AnswerBox.Text = "";
        }
        ClearResult();
    }

    /// <summary>把课件现有标签填回「这份课件属于」三个下拉，避免编辑时被默认值覆盖。</summary>
    private void FillTags(CoursewareTags tags)
    {
        _tagFilling = true;
        try
        {
            TagGradeBox.SelectedItem = tags.Grade.Length > 0
                && TagGradeBox.ItemsSource is IEnumerable<string> grades && grades.Contains(tags.Grade)
                ? tags.Grade
                : NoChoice;
            TagSubjectBox.SelectedItem = tags.Subject.Length > 0
                && TagSubjectBox.ItemsSource is IEnumerable<string> subjects && subjects.Contains(tags.Subject)
                ? tags.Subject
                : NoChoice;
        }
        finally { _tagFilling = false; }
        RebuildChapters(tags.ChapterId);
        UpdateTagHint();
    }

    /// <summary>只更新标题与归属（不重新出片）：老课件没有题目原文时也能改元数据。</summary>
    private async void SaveMetaOnly(string path)
    {
        var tags = CurrentTags();
        if (!tags.IsEmpty) CoursewareStore.ApplyTags(path, tags);
        var title = TitleBox.Text.Trim();
        if (title.Length > 0) CoursewareStore.WriteField(path, "title", title);
        CoursewareStore.WriteField(path, "updated", DateTime.Now.ToString("s"));
        CoursewareStore.Forget(path);
        await TeachingCloud.UploadOneAsync(path);
        LoadLibrary();
        SelectLesson(path);
        if (_allLessons.FirstOrDefault(
                x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)) is { } item)
            FillTags(item.Tags);
        StatusText.Text = "已保存标题 / 归属（没有题目，未重新出片；想重新生成请先贴题目）";
    }

    /// <summary>sidecar 里标了 <c>source.format = pptx</c> 的，是 PowerPoint 转来的整课课件。</summary>
    private static bool IsPptxDeck(string htmlPath)
    {
        try
        {
            var sidecar = System.IO.Path.ChangeExtension(htmlPath, ".json");
            if (!File.Exists(sidecar)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(sidecar));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("source", out var src)
                   && src.ValueKind == JsonValueKind.Object
                   && src.TryGetProperty("format", out var format)
                   && format.ValueKind == JsonValueKind.String
                   && format.GetString() == "pptx";
        }
        catch { return false; }
    }

    private void OpenLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        new CoursewareLibraryWindow(this).ShowDialog();
        LoadLibrary();
    }

    private void MenuSharedLibrary_Click(object sender, RoutedEventArgs e)
        => new SharedLibraryWindow(this).ShowDialog();

    // ══════════════════ 生成后共享 / 列表右键管理 ══════════════════

    /// <summary>要共享的一份资料（路径 + 标题 + 现有标签）。</summary>
    private sealed record ShareTarget(string Path, string Title, CoursewareTags Tags);

    private void ShareResultButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastLessonPath is not { Length: > 0 } path)
        {
            StatusText.Text = "还没有生成好的课件";
            return;
        }
        var tags = _lastLessonTags ?? CurrentTags();
        OpenShareMenu(ShareResultButton,
            [new ShareTarget(path, System.IO.Path.GetFileNameWithoutExtension(path), tags)]);
    }

    private void MenuShareGroup_Click(object sender, RoutedEventArgs e) => ShareSelected("group");
    private void MenuShareGrade_Click(object sender, RoutedEventArgs e) => ShareSelected("grade");
    private void MenuShareSchool_Click(object sender, RoutedEventArgs e) => ShareSelected("school");

    /// <summary>右键菜单里的三档共享：直接按 scope 走，不再弹第二层菜单。</summary>
    private void ShareSelected(string scope)
    {
        var targets = SelectedLessons()
            .Select(x => new ShareTarget(x.Path, x.Title, x.Tags)).ToList();
        if (targets.Count == 0)
        {
            StatusText.Text = "先在左边选课件";
            return;
        }
        _ = ShareAsync(targets, scope);
    }

    private void OpenShareMenu(UIElement anchor, List<ShareTarget> targets)
    {
        var ctx = CurrentTags();
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Top };
        menu.SetResourceReference(BackgroundProperty, "Theme.Panel");
        menu.SetResourceReference(ForegroundProperty, "Theme.TextPrimary");
        menu.SetResourceReference(BorderBrushProperty, "Theme.Border");

        var hint = new MenuItem
        {
            Header = ctx.IsEmpty ? "提示：还没选年级 / 学科，共享到备课组前先在上方选好" : $"标签：{ctx.Summary}",
            IsEnabled = false,
            FontSize = 10.5,
        };
        hint.SetResourceReference(ForegroundProperty, "Theme.TextMuted");
        menu.Items.Add(hint);
        menu.Items.Add(new Separator());
        foreach (var (scope, label) in new[] { ("group", "共享到备课组（同年级同科目）"), ("grade", "共享到本年级"), ("school", "共享到全校") })
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) => await ShareAsync(targets, scope);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private async Task ShareAsync(List<ShareTarget> targets, string scope)
    {
        var tags = CurrentTags();
        if (!tags.HasGradeSubject) tags = CoursewareTags.FromContext();
        int ok = 0, fail = 0;
        string firstError = "", scopeLabel = "";
        foreach (var target in targets)
        {
            var itemTags = target.Tags;
            // 课件自己没标签、但本次归类有：先补写 sidecar，再共享
            if (!itemTags.HasGradeSubject && tags.HasGradeSubject)
            {
                CoursewareStore.ApplyTags(target.Path, tags);
                itemTags = tags;
            }
            if (scope == "group" && !itemTags.HasGradeSubject)
            {
                fail++;
                firstError = "先在上方「这份课件属于」里选年级 / 学科";
                continue;
            }
            if (scope == "grade" && itemTags.Grade.Length == 0)
            {
                fail++;
                firstError = "先在上方「这份课件属于」里选年级";
                continue;
            }

            StatusText.Text = $"正在共享：{target.Title}";
            var (good, error, _, _, label) = await TeachingCloud.ShareAsync(target.Path, scope, itemTags);
            if (good) { ok++; scopeLabel = label; }
            else { fail++; if (firstError.Length == 0) firstError = error; }
        }
        LoadLibrary();
        StatusText.Text = ok > 0
            ? $"已共享 {ok} 份到{scopeLabel}" + (fail > 0 ? $"，{fail} 份失败：{firstError}" : "（内容相同的会自动去重）")
            : "共享失败：" + (firstError.Length > 0 ? firstError : "未知错误");
    }

    private async void MenuTag_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedLessons();
        if (items.Count == 0) return;
        var tags = CurrentTags();
        if (tags.IsEmpty)
        {
            StatusText.Text = "先在上方「这份课件属于」里选年级 / 学科 / 章节";
            return;
        }
        var (ok, failed) = await CoursewareStore.ApplyTagsAsync(items, tags);
        LoadLibrary();
        StatusText.Text = $"已把 {ok} 份标成「{tags.Summary}」" + (failed > 0 ? $"，{failed} 份失败" : "");
    }

    private async void MenuRename_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedLessons();
        if (items.Count != 1)
        {
            StatusText.Text = "重命名一次只改一份；请只选一份。";
            return;
        }
        var item = items[0];
        var name = TextPromptWindow.Ask(this, "重命名课件", "新名称（不用写 .html）", item.Title,
            "改名会同步云端，避免下次同步又出现一份旧的");
        if (name is null) return;
        var (ok, error, path) = await CoursewareStore.RenameAsync(item, name);
        LoadLibrary();
        if (ok) SelectLesson(path);
        // 正在编辑的这份被改名了：改指向新路径，别让下一次更新写回旧文件名
        if (ok && _editingPath is { Length: > 0 } editing
            && string.Equals(editing, item.Path, StringComparison.OrdinalIgnoreCase))
            EnterEditMode(path);
        StatusText.Text = ok
            ? "已重命名为：" + System.IO.Path.GetFileNameWithoutExtension(path)
            : "重命名失败：" + error;
    }

    private async void MenuDuplicate_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedLessons();
        if (items.Count != 1)
        {
            StatusText.Text = "复制一次只处理一份；请只选一份。";
            return;
        }
        var (ok, error, path) = await CoursewareStore.DuplicateAsync(items[0]);
        LoadLibrary();
        if (ok) SelectLesson(path);
        StatusText.Text = ok
            ? "已复制一份：" + System.IO.Path.GetFileNameWithoutExtension(path)
            : "复制失败：" + error;
    }

    private async void MenuDelete_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedLessons();
        if (items.Count == 0) return;
        var what = items.Count == 1 ? $"「{items[0].Title}」" : $"选中的 {items.Count} 份课件";
        if (MessageBox.Show(this,
                $"把{what}移到回收站？\n\n云端副本会一并删掉；本地可在「课件库 → 回收站…」里恢复。",
                "删除课件", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        int ok = 0;
        string firstError = "";
        foreach (var item in items)
        {
            var (good, error) = await CoursewareStore.TrashAsync(item);
            if (good) ok++;
            else if (firstError.Length == 0) firstError = error;
        }
        if (_editingPath is { Length: > 0 } editing
            && items.Any(x => string.Equals(x.Path, editing, StringComparison.OrdinalIgnoreCase)))
            ExitEditMode(keepInput: false);
        ClearResult();
        LoadLibrary();
        StatusText.Text = $"已移到回收站 {ok} 份" + (firstError.Length > 0 ? "：" + firstError : "（课件库 → 回收站 可恢复）");
    }

    private void MenuShowInFolder_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedLessons().FirstOrDefault();
        var folder = item is null
            ? AppSettings.GetLessonFolder()
            : System.IO.Path.GetDirectoryName(item.Path) ?? AppSettings.GetLessonFolder();
        try { Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = "打开文件夹失败：" + ex.GetBaseException().Message; }
    }

    /// <summary>同一时间只保留一个课堂播放窗口，避免多个 WebView2 抢同一个用户数据目录。</summary>
    private void OpenPlayer(string path)
    {
        try { _player?.Close(); } catch { /* 已关闭 */ }
        // 播放器里的「编辑」把当前这份课件带回本窗口，改完直接更新它
        _player = new LessonPlayerWindow(path, onEdit: editPath =>
        {
            Activate();
            EnterEditMode(editPath);
        });
        _player.Closed += (_, _) => _player = null;
        _player.Show();
    }

    /// <summary>导入课件：讲题 HTML 直接拷进课件库；PowerPoint 自动转成「整课课件」的 HTML。</summary>
    private async void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "导入文件（HTML / PowerPoint / Word / PDF）",
            Filter = "可导入的文件 (*.html;*.pptx;*.ppsx;*.pptm;*.docx;*.pdf)|" +
                     "*.html;*.pptx;*.ppsx;*.pptm;*.docx;*.pdf|" +
                     "讲题课件 (*.html)|*.html|" +
                     "PowerPoint (*.pptx;*.ppsx;*.pptm)|*.pptx;*.ppsx;*.pptm|" +
                     "Word / PDF (*.docx;*.pdf)|*.docx;*.pdf|所有文件 (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) != true) return;

        // Word / PDF 要先问清转成教案还是练习单（一份选择用于本次所有文档）
        var docFiles = dlg.FileNames.Count(p => IsDocFile(p));
        var docKind = "";
        if (docFiles > 0) docKind = DocImportWindow.Ask(this, docFiles) ?? "";

        var folder = AppSettings.GetLessonFolder();
        var converted = new List<string>();
        var docs = new List<string>();
        var problems = new List<string>();
        var htmlCount = 0;
        SetBusy(true, "正在导入…");
        try
        {
            foreach (var src in dlg.FileNames)
            {
                var ext = System.IO.Path.GetExtension(src).ToLowerInvariant();
                if (ext is ".pptx" or ".ppsx" or ".pptm")
                {
                    StatusText.Text = $"正在把 {System.IO.Path.GetFileName(src)} 转成课件…";
                    var (ok, error, path, slides, warnings) =
                        await CoursewareStore.ImportPptxAsync(src, "整课课件", CurrentTags());
                    if (ok)
                    {
                        converted.Add(path);
                        if (warnings.Count > 0)
                            problems.Add($"{System.IO.Path.GetFileNameWithoutExtension(path)}：{warnings[0]}（共 {slides} 页）");
                    }
                    else problems.Add(System.IO.Path.GetFileName(src) + "：" + error);
                    continue;
                }
                if (ext is ".docx" or ".pdf" or ".doc")
                {
                    if (ext == ".doc")
                    {
                        problems.Add(System.IO.Path.GetFileName(src) + "：旧版 .doc 请先在 Word 里另存为 .docx");
                        continue;
                    }
                    if (docKind.Length == 0) continue;   // 老师取消了「教案 / 练习单」选择
                    StatusText.Text = $"正在把 {System.IO.Path.GetFileName(src)} 转成{docKind}…";
                    var (ok, error, path, pages, warnings) =
                        await CoursewareStore.ImportDocAsync(src, docKind, CurrentTags());
                    if (ok)
                    {
                        docs.Add(path);
                        if (warnings.Count > 0)
                            problems.Add($"{System.IO.Path.GetFileNameWithoutExtension(path)}：{warnings[0]}");
                    }
                    else problems.Add(System.IO.Path.GetFileName(src) + "：" + error);
                    continue;
                }
                if (ext != ".html" && ext != ".htm")
                {
                    problems.Add(System.IO.Path.GetFileName(src) +
                        "：不支持的类型（旧版 PPT 请先在 PowerPoint 里另存为 .pptx）");
                    continue;
                }
                try
                {
                    var name = System.IO.Path.GetFileName(src);
                    var dst = System.IO.Path.Combine(folder, name);
                    for (var i = 2; File.Exists(dst); i++)
                        dst = System.IO.Path.Combine(folder,
                            $"{System.IO.Path.GetFileNameWithoutExtension(name)} ({i}).html");
                    File.Copy(src, dst);
                    htmlCount++;
                }
                catch (Exception ex)
                {
                    problems.Add(System.IO.Path.GetFileName(src) + "：" + ex.GetBaseException().Message);
                }
            }
        }
        finally { SetBusy(false, null); }

        LoadLibrary();
        var parts = new List<string>();
        if (converted.Count > 0) parts.Add($"已转换 {converted.Count} 份 PowerPoint（课件库 → 整课课件）");
        if (docs.Count > 0) parts.Add($"已转成 {docs.Count} 份{docKind}（课件库 → {docKind}）");
        if (htmlCount > 0) parts.Add($"导入 {htmlCount} 份 HTML");
        if (problems.Count > 0) parts.Add(problems[0] + (problems.Count > 1 ? $" 等 {problems.Count} 条" : ""));
        StatusText.Text = parts.Count > 0 ? string.Join("；", parts) : "没有导入任何文件";

        // 只转了一份就直接打开看效果，省得老师再去课件库找
        if (converted.Count == 1) OpenPlayer(converted[0]);
        else if (converted.Count == 0 && docs.Count == 1) OpenDocPreview(docs[0]);
    }

    private static bool IsDocFile(string path)
        => System.IO.Path.GetExtension(path).ToLowerInvariant() is ".docx" or ".pdf" or ".doc";

    /// <summary>教案 / 练习单在浏览器标签里打开（A4 打印版，不进课堂播放器）。</summary>
    private void OpenDocPreview(string path)
    {
        if (Owner is MainWindow main)
        {
            main.OpenUrlInNewTab(new Uri(path).AbsoluteUri);
            return;
        }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { /* 打不开就算了，课件库仍可打开 */ }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = AppSettings.GetLessonFolder(),
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法打开文件夹：" + ex.Message, "讲题课件",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => LoadLibrary();

    /// <summary>投影效果：课前预设默认字号 / 版式 / 分类字号（带示意图），保存后课堂播放直接生效。</summary>
    private void ProjectionSettings_Click(object sender, RoutedEventArgs e)
    {
        var w = new ProjectionSettingsWindow { Owner = this };
        if (w.ShowDialog() == true)
            StatusText.Text = "投影效果已保存：下次播放（含课堂）按新参数显示。";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
