using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Nova.Browser;

/// <summary>
/// 课堂讲评：二维码收手机照片 → 视觉模型分析解答过程 → 生成单文件讲评 HTML → 全屏投屏。
/// 第一版只走同一 Wi-Fi（复用 <see cref="SmallExamServer"/> 的局域网监听），跨网络走云端中转。
/// </summary>
public partial class ClassroomReviewWindow : Window
{
    private sealed class ModelChoice
    {
        public string Label { get; init; } = "";
        public string BaseUrl { get; init; } = "";
        public string Model { get; init; } = "";
        public override string ToString() => Label;
    }

    private sealed class ReviewStep
    {
        public int No { get; set; }
        public string Title { get; set; } = "";
        public string Detail { get; set; } = "";
        public double[]? Box { get; set; }
    }

    private sealed class ReviewResult
    {
        public string Subject { get; set; } = "";
        public string Title { get; set; } = "";
        public string Question { get; set; } = "";
        public string Summary { get; set; } = "";
        public List<ReviewStep> Steps { get; set; } = [];
        public bool ErrorFound { get; set; }
        public int ErrorStep { get; set; }
        public string ErrorTitle { get; set; } = "";
        public string ErrorWhy { get; set; } = "";
        public double[]? ErrorBox { get; set; }
        public List<string> Correct { get; set; } = [];
        /// <summary>本题涉及的知识点（用于备课包的学情汇总）。</summary>
        public List<string> Knowledge { get; set; } = [];
        public string Answer { get; set; } = "";
        public string VariantQuestion { get; set; } = "";
        public string VariantHint { get; set; } = "";
        public double Confidence { get; set; }
    }

    private sealed class BatchItem
    {
        public string PhotoPath { get; init; } = "";
        public ReviewResult Result { get; set; } = new();
        public string Mode { get; set; } = "anonymous";
        public string Student { get; set; } = "";
        public string ImageBase64 { get; init; } = "";
        public string ImageMime { get; init; } = "image/jpeg";

        public string Head =>
            (Mode == "praise" ? "表扬 · " + (Student.Length > 0 ? Student : "同学") : "匿名讲评")
            + " · " + (Result.Title.Length > 0 ? Result.Title : "未命名");

        public string Meta => $"{Result.Steps.Count} 步 · 置信度 {Math.Round(Result.Confidence * 100)}%";
    }

    private sealed class PendingPhoto
    {
        public string Path { get; init; } = "";
        public string Mode { get; init; } = "anonymous";
        public string Student { get; init; } = "";
    }

    private sealed class HistoryItem
    {
        public string Path { get; init; } = "";
        public string Title { get; init; } = "";
        public string Meta { get; init; } = "";
    }

    /// <summary>视觉模型的结构化输出契约（只输出 JSON，避免 Markdown 包裹）。</summary>
    private const string Prompt = """
        你是{grade}{subject}老师的课堂讲评助手。图片是学生手写的解答过程，可能包含题目。
        请完成三件事：
        1) 认出题目和学生写的每一步；
        2) 判断每一步是否正确，找出第一处错误（全对则 found=false）；
        3) 给出讲评方案（正确思路 + 一道同类变式）。
        只输出一个 JSON 对象，不要 Markdown 代码块，不要前后解释。格式：
        {
         "subject": "数学",
         "title": "题目或讲解的短标题（不超过 18 字）",
         "question": "题目内容（图片里没有就写：图片未包含题目）",
         "summary": "对学生解答的整体评价（60 字以内）",
         "steps": [
           {"no": 1, "title": "这一步在做什么（不超过 14 字）", "detail": "具体算式或说明", "box": [x, y, w, h]}
         ],
         "firstError": {"found": true, "step": 2, "title": "错因短标题", "why": "为什么错、正确应该怎样", "box": [x, y, w, h]},
         "correct": ["正确思路第 1 步", "第 2 步", "..."],
         "answer": "最终答案",
         "knowledge": ["本题涉及的知识点，1-3 个，用于课后学情汇总"],
         "variant": {"question": "同类变式题", "hint": "解题提示"},
         "confidence": 0.85
        }
        要求：
        - box 是 [左, 上, 宽, 高]，相对整张图片的百分比（0-100），圈出对应书写区域；不确定就省略 box 字段。
        - 步骤 2-6 个，按学生书写顺序。
        - 数学式子用普通文本（如 x^2、(x+1)/2、√3），不要用 LaTeX。
        - 看不清的地方不要编造，在 detail 里注明“看不清”。
        - 只评价学生的解答过程，不要评价笔迹好坏。
        - 不要输出学生姓名、学号或任何身份信息；讲评默认匿名。
        """;

    private readonly SmallExamServer _server = SmallExamServer.Shared;
    private readonly List<BatchItem> _batch = [];
    private readonly Queue<PendingPhoto> _pending = new();
    private LessonPlayerWindow? _player;
    private BatchItem? _selected;
    private string? _photoPath;
    private string? _reviewHtmlPath;
    private ReviewResult? _result;
    private string _token = "";
    private bool _busy;
    private bool _closed;
    private bool _syncing;
    private double _confidence = 1;
    /// <summary>是否已订阅手机的讲评照片事件（只有开始接收后订阅，避免多个窗口重复收图）。</summary>
    private bool _receiving;

    /// <summary>讲评挂到哪个备课包；为空时按教学进度自动匹配。</summary>
    private LessonPack? _linkedPack;
    private bool _packPicking;

    private sealed class PackChoice
    {
        public string Label { get; init; } = "";
        public LessonPack? Pack { get; init; }
    }

    public ClassroomReviewWindow(Window owner, LessonPack? pack = null)
    {
        InitializeComponent();
        Owner = owner;
        _linkedPack = pack;
        // 播放页会在后台（窗口不显示）直接收图分析：模型选择和讲评对象都要在构造时定好
        BuildModelChoices();
        ReloadPackPicker();
        Loaded += (_, _) =>
        {
            LoadHistory();
            RefreshBatch();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            StopCaptureSession();
        };
    }

    /// <summary>是否已配置可用的识图模型（没有就不必开拍照通道）。</summary>
    public bool HasModel => ModelBox.SelectedItem is ModelChoice;

    /// <summary>本次讲评已收到的份数（含正在识别和排队中的）。</summary>
    public int ReceivedCount => _batch.Count + (_busy ? 1 : 0) + _pending.Count;

    /// <summary>已经识别完成的份数（可以直接投屏）。</summary>
    public int ReadyCount => _batch.Count;

    /// <summary>是否还有照片在识别或排队。</summary>
    public bool IsAnalyzing => _busy || _pending.Count > 0;

    /// <summary>把当前已识别的解答生成讲评 HTML，返回文件路径（还没有可用解答时返回 null）。</summary>
    public string? BuildReviewHtml()
    {
        if (_batch.Count == 0) return null;
        try { _reviewHtmlPath = WriteReviewHtml(_batch, _reviewHtmlPath); }
        catch { return null; }
        return _reviewHtmlPath;
    }

    /// <summary>
    /// 开始接收手机照片，返回手机可直接打开的拍照页地址；失败返回空串。
    /// 播放页在后台调用它，窗口不显示也能收图、分析。
    /// </summary>
    public string StartCaptureSession()
    {
        if (_closed || !_server.EnsureStarted()) return "";
        if (_token.Length == 0) _token = Guid.NewGuid().ToString("N")[..12];
        _server.ClassroomToken = _token;
        if (!_receiving)
        {
            _server.ClassroomPhotoReceived += OnPhotoReceived;
            _receiving = true;
        }
        if (_server.LanIp == "127.0.0.1") return "";
        return _server.BaseUrl + "/classroom?t=" + _token;
    }

    /// <summary>结束接收：退订事件并释放口令（只清自己的口令，不影响其它窗口）。</summary>
    public void StopCaptureSession()
    {
        if (_receiving)
        {
            _server.ClassroomPhotoReceived -= OnPhotoReceived;
            _receiving = false;
        }
        if (_token.Length > 0 && _server.ClassroomToken == _token) _server.ClassroomToken = "";
    }

    private void BuildModelChoices()
    {
        var choices = new List<ModelChoice>
        {
            new()
            {
                Label = AppSettings.LlmModel.Length > 0
                    ? $"Nova 默认模型（{AppSettings.LlmModel}）"
                    : "Nova 默认模型（自动探测）",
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
        // 默认端点若是 localhost 的 mock/未启动服务，优先用已经配置好的云端端点
        var pick = AppSettings.LlmBaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase)
                   && choices.Count > 1 ? 1 : 0;
        ModelBox.SelectedIndex = pick;
        SyncVisionModel();
        ModelBox.SelectionChanged += (_, _) => SyncVisionModel();
    }

    /// <summary>切换端点时带出该端点记住的模型名；智谱默认用识图模型。</summary>
    private void SyncVisionModel()
    {
        if (ModelBox.SelectedItem is not ModelChoice choice) return;
        var model = choice.Model;
        if (model.Length == 0 &&
            choice.BaseUrl.Contains("bigmodel.cn", StringComparison.OrdinalIgnoreCase))
            model = "glm-4.5v";
        VisionModelBox.Text = model;
    }

    // ==================== 讲评对象（同课备课包 / 时机） ====================

    /// <summary>刷新「讲评对象」下拉：默认按教学上下文自动匹配同课备课包。</summary>
    private void ReloadPackPicker()
    {
        if (PackPickerBox is null) return;
        var ctx = TeachingContext.Current;
        if (_linkedPack is null)
            _linkedPack = LessonPack.FindForContext(ctx.Grade, ctx.Subject, ctx.ChapterId);
        var packs = LessonPack.ListAll();
        var items = new List<PackChoice> { new() { Label = "（不指定，独立讲评）", Pack = null } };
        items.AddRange(packs.Select(p => new PackChoice
        {
            Label = p.Title + (p.ChapterName.Length > 0 ? " · " + p.ChapterName : ""),
            Pack = p,
        }));
        var id = _linkedPack?.Id;
        _packPicking = true;
        try
        {
            PackPickerBox.ItemsSource = items;
            PackPickerBox.SelectedItem = items.FirstOrDefault(i => i.Pack?.Id == id) ?? items[0];
        }
        finally { _packPicking = false; }
        UpdatePackHint();
    }

    private void PackPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_packPicking) return;
        if (PackPickerBox.SelectedItem is not PackChoice choice) return;
        _linkedPack = choice.Pack;
        UpdatePackHint();
    }

    private void UpdatePackHint()
    {
        if (PackHint is null) return;
        if (_linkedPack is null)
        {
            PackHint.Text = "没有指定讲评对象：只按题目本身判断，不涉及本课的标准与难度。";
            UpdateAdvancedSummary();
            return;
        }
        var hasStandard = _linkedPack.HasPlan || _linkedPack.HasWhole;
        PackHint.Text = hasStandard
            ? $"将按《{_linkedPack.Title}》的标准讲评：错因用本课术语，正确思路只用本课讲过的方法，变式对齐本课挑战题。"
            : $"已挂到《{_linkedPack.Title}》，但这一课还没有教案 / 整堂课件：本次按题目独立判断，讲评仍会记入这一课。";
        UpdateAdvancedSummary();
    }

    /// <summary>高级设置折叠时的一行摘要：一眼看清这次按什么标准、什么时机讲评。</summary>
    private void UpdateAdvancedSummary()
    {
        if (AdvancedSummary is null) return;
        var target = _linkedPack is null ? "未指定讲评对象" : "《" + _linkedPack.Title + "》";
        AdvancedSummary.Text = $"当前：{TimingKey()} · {target}";
    }

    private void TimingBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAdvancedSummary();

    /// <summary>讲评时机：影响提示词的侧重，不改变输出结构。</summary>
    private string TimingKey()
        => (TimingBox?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "随堂检测";

    private string TimingRule() => TimingKey() switch
    {
        "板演" => "本次是「板演练评」：重点讲书写规范与推理链，说明哪一步必须写、哪一步可以省；对比不同解法的简繁。",
        "作业讲评" => "本次是「作业讲评」：重点是错因归类与共性错误，给出这一类题的通用检查方法。",
        "复习纠错" => "本次是「复习纠错」：把错误与已学知识点关联，指出这是哪一类常见陷阱，并给一道跨知识点的变式。",
        _ => "本次是「随堂检测」：聚焦刚学的知识点，变式难度与本课例题相当，不要引入新方法。",
    };

    // ==================== 汇总错误辨析（课前播放） ====================

    private void ClinicButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = sender as UIElement };
        foreach (var (label, wholeTerm) in new[] { ("汇总本章错误辨析", false), ("汇总本学期错误辨析", true) })
        {
            var item = new MenuItem { Header = label };
            var term = wholeTerm;
            item.Click += async (_, _) => await BuildClinicAsync(term);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    /// <summary>把一段时间的讲评学情归纳成一份课前可播放的课件（不改动已有课件）。</summary>
    private async Task BuildClinicAsync(bool wholeTerm)
    {
        if (_busy)
        {
            StatusText.Text = "上一份还在分析，等它完成再汇总。";
            return;
        }
        if (ModelBox.SelectedItem is not ModelChoice choice)
        {
            StatusText.Text = "没有可用模型：请先在设置里添加模型端点。";
            return;
        }

        var ctx = TeachingContext.Current;
        var grade = _linkedPack is { Grade.Length: > 0 } gp ? gp.Grade : ctx.Grade;
        var subject = _linkedPack is { Subject.Length: > 0 } sp ? sp.Subject : ctx.Subject;
        var chapterId = _linkedPack?.ChapterId ?? ctx.ChapterId;
        var chapterName = _linkedPack?.ChapterName ?? ctx.ChapterName;
        if (chapterId.Length == 0) wholeTerm = true; // 没选章节只能按学期汇总

        var stats = ErrorClinic.Collect(grade, subject, chapterId, chapterName, wholeTerm);
        if (stats.Reviews == 0)
        {
            StatusText.Text = $"{stats.ScopeLabel}还没有可汇总的讲评：先给学生拍照讲评几份，再回来。";
            return;
        }

        var model = VisionModelBox.Text.Trim();
        SetBusy(true, $"正在汇总{stats.ScopeLabel}学情（{stats.Reviews} 次讲评 / {stats.Cases} 份解答）…");
        try
        {
            var endpoint = new LlmEndpoint { Name = choice.Label, BaseUrl = choice.BaseUrl, Model = model };
            var (path, error) = await ErrorClinic.GenerateAsync(
                stats, grade, subject, chapterName, endpoint, model, CancellationToken.None);
            if (path.Length == 0)
            {
                StatusText.Text = "汇总失败：" + error;
                return;
            }
            LoadHistory();
            StatusText.Text = $"已生成{stats.ScopeLabel}错误辨析：{Path.GetFileName(path)}（课件库「讲评」里可播放）";
            OpenPlayer(path);
        }
        catch (Exception ex)
        {
            StatusText.Text = "汇总失败：" + ex.GetBaseException().Message;
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    /// <summary>拼讲评提示词：学科跟随备课包 / 教学上下文，带上本课标准与讲评时机。</summary>
    private string BuildPrompt(bool praise)
    {
        var ctx = TeachingContext.Current;
        var grade = _linkedPack is { Grade.Length: > 0 } p ? p.Grade : ctx.Grade;
        var subject = _linkedPack is { Subject.Length: > 0 } p2 ? p2.Subject : ctx.Subject;
        if (grade.Length == 0) grade = "初中";
        if (subject.Length == 0) subject = "数学";

        var prompt = Prompt.Replace("{grade}", grade).Replace("{subject}", subject);
        prompt += "\n" + TimingRule();

        if (_linkedPack is not null)
        {
            var planBrief = LessonPack.PlanBrief(_linkedPack.Id);
            var wholeBrief = LessonPack.WholeBrief(_linkedPack.Id);
            if (planBrief.Length + wholeBrief.Length > 0)
                prompt += "\n\n【本课标准（以教案为准；冲突时以教案为准）】\n" +
                          (planBrief.Length > 0 ? "教案：\n" + planBrief + "\n" : "") +
                          (wholeBrief.Length > 0 ? "整堂课件：\n" + wholeBrief + "\n" : "") +
                          "\n要求：错因命名用本课术语；正确思路只用本课讲过的方法；变式难度不高于本课课堂挑战。\n只输出 JSON。";
        }

        if (praise)
            prompt += "\n本次老师选择了“表扬展示”：请重点说明这份解答好在哪里、值得全班学习；" +
                      "如果发现错误，仍然如实指出，不要为了表扬而忽略错误。";
        return prompt;
    }

    private void LanButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_server.EnsureStarted())
        {
            StatusText.Text = "无法启动局域网接收服务：请检查防火墙，或换个网络后重试。";
            return;
        }
        // 优先给「手机直达拍照页」的地址（扫码一次就进拍照模式），取不到局域网地址时退回统一入口
        var url = StartCaptureSession();
        var warn = _server.LanIp == "127.0.0.1";
        if (url.Length == 0) url = MobileHub.EntryUrl;
        QrUrlText.Text = url;
        QrImage.Source = QrCodeHelper.Create(url, 9);
        QrPanel.Visibility = Visibility.Visible;

        ModeHint.Text = warn
            ? "没有取到局域网地址：请先让电脑连上 Wi-Fi 或网线，再重新点一次。"
            : "手机扫码后直接进入拍照页；一张传完会自动分析，可以接着拍下一张。照片只走教室局域网。";
        StatusText.Text = warn ? "局域网地址不可用" : $"已开启接收：{_server.BaseUrl}";
    }

    /// <summary>把一批图片放进队列，空闲时立刻开始分析第一张。</summary>
    private void QueuePhotos(IEnumerable<string> paths, string? mode = null, string? student = null)
    {
        var photos = paths
            .Where(p => p.Length > 0 && File.Exists(p))
            .Where(p => IsImageFile(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (photos.Count == 0)
        {
            StatusText.Text = "没有找到可用的图片（支持 jpg / png / webp / bmp）。";
            return;
        }

        var m = mode ?? (PraiseRadio.IsChecked == true ? "praise" : "anonymous");
        var s = student ?? StudentNameBox.Text.Trim();
        foreach (var path in photos)
            _pending.Enqueue(new PendingPhoto { Path = path, Mode = m, Student = s });

        if (_busy)
        {
            StatusText.Text = $"上一张还在分析，已排入 {_pending.Count} 张，会按顺序处理。";
            return;
        }
        StatusText.Text = photos.Count == 1
            ? "正在分析这张解答…"
            : $"已加入 {photos.Count} 张，正在按顺序分析（第一张）…";
        StartNextPending();
    }

    private void StartNextPending()
    {
        if (_closed || _busy || _pending.Count == 0) return;
        var next = _pending.Dequeue();
        _ = AnalyzeAsync(next.Path, next.Mode, next.Student);
    }

    private static bool IsImageFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp";

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        QueuePhotos(files);
        e.Handled = true;
    }

    /// <summary>Ctrl+V 直接粘贴截图 / 复制的图片文件；在输入框里则保持文本粘贴。</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || (Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control) return;
        if (Keyboard.FocusedElement is TextBox) return;
        if (!TryPasteImage()) return;
        e.Handled = true;
    }

    private bool TryPasteImage()
    {
        try
        {
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image)
            {
                var dir = Path.Combine(Path.GetTempPath(), "NovaReview");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"paste-{DateTime.Now:yyyyMMdd-HHmmssfff}.png");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using (var fs = File.Create(path)) encoder.Save(fs);
                QueuePhotos([path]);
                return true;
            }
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList().Cast<string>().ToArray();
                if (files.Any(IsImageFile))
                {
                    QueuePhotos(files);
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "粘贴失败：" + ex.Message;
        }
        return false;
    }

    private void OnPhotoReceived(ClassroomPhoto photo)
    {
        if (_closed) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closed) return;
            QueuePhotos([photo.Path], photo.Mode, photo.Student);
        }));
    }

    private async Task AnalyzeAsync(string path, string? mode = null, string? student = null,
        BatchItem? replace = null)
    {
        if (_busy || _closed) return;
        if (ModelBox.SelectedItem is not ModelChoice choice)
        {
            _pending.Clear();
            StatusText.Text = "没有可用模型：请先在「模型设置（高级）」里选一个识图模型，再重新选图。";
            return;
        }

        _busy = true;
        _photoPath = path;
        _result = null;
        _confidence = 1;

        // 手机端已选好讲评方式：同步到电脑端控件；电脑端仍可临时改。
        if (mode is "praise" or "anonymous")
        {
            _syncing = true;
            if (mode == "praise") PraiseRadio.IsChecked = true;
            else AnonymousRadio.IsChecked = true;
            StudentNameBox.Text = student ?? "";
            _syncing = false;
        }
        var praiseNow = PraiseRadio.IsChecked == true;
        var nameNow = StudentNameBox.Text.Trim();
        var modeText = praiseNow
            ? "表扬 · " + (nameNow.Length > 0 ? nameNow : "同学")
            : "匿名讲评";

        ResultPanel.Visibility = Visibility.Visible;
        ResultTitle.Text = replace is null ? "正在识别…" : "正在重新分析…";
        ResultMeta.Text = Path.GetFileName(path);
        ResultSummary.Text = replace?.Result.Summary ?? "";
        PhotoPreview.Source = LoadThumb(path);
        StatusText.Foreground = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0x93, 0xA1, 0xB8));
        SetBusy(true, $"已选：{modeText}。正在识别题目和学生步骤…（首次可能要 10–30 秒）");

        try
        {
            var (base64, mime) = EncodeForModel(path);
            var model = VisionModelBox.Text.Trim();
            var (text, error) = await AskAsync(base64, mime, choice, model, praiseNow);
            if (text is null)
            {
                ResultTitle.Text = "分析失败";
                ResultSummary.Text = error;
                StatusText.Text = "分析失败：可以换一个识图模型再试。";
                return;
            }

            var result = ParseResult(text);
            if (result is null)
            {
                ResultTitle.Text = "分析结果无法解析";
                ResultSummary.Text = text.Length > 300 ? text[..300] : text;
                StatusText.Text = "模型没有按 JSON 返回，可点“重新分析”重试。";
                return;
            }

            var item = replace ?? new BatchItem
            {
                PhotoPath = path,
                ImageBase64 = base64,
                ImageMime = mime,
            };
            item.Result = result;
            item.Mode = praiseNow ? "praise" : "anonymous";
            item.Student = praiseNow ? nameNow : "";
            if (replace is null) _batch.Add(item);

            _selected = item;
            RefreshBatch();
            BatchList.SelectedItem = item;
            ShowItem(item);
            ResetConfirmGate();
            if (_batch.Count == 1) ResultPanel.BringIntoView();

            if (praiseNow && result.ErrorFound)
            {
                StatusText.Text =
                    $"手机上选了表扬，但模型发现第 {result.ErrorStep} 步有错误：{result.ErrorTitle}。" +
                    "请核对，必要时改选匿名讲评。";
                StatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xE0, 0xA0, 0x30));
            }
            else
            {
                StatusText.Text = _batch.Any(b => b.Result.Confidence < 0.6)
                    ? "已加入本次讲评；有解答识别置信度偏低，请核对后勾选确认。"
                    : _batch.Count > 1
                        ? $"已加入本次讲评（共 {_batch.Count} 份）。继续拍照，或点“投屏讲评”对比。"
                        : "分析完成。先核对左边原图，再点“投屏讲评”。";
            }
        }
        catch (Exception ex)
        {
            ResultTitle.Text = "分析失败";
            ResultSummary.Text = ex.GetBaseException().Message;
            StatusText.Text = "分析失败。";
        }
        finally
        {
            _busy = false;
            SetBusy(false, null);
            StartNextPending();
        }
    }

    /// <summary>调用视觉模型；429 限流按 4/8/12 秒退避重试。</summary>
    private async Task<(string? Text, string Error)> AskAsync(
        string base64, string mime, ModelChoice choice, string model, bool praise)
    {
        var endpoint = new LlmEndpoint
        {
            Name = choice.Label,
            BaseUrl = choice.BaseUrl,
            Model = model,
        };
        var prompt = BuildPrompt(praise);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var (text, error) = await LlmClient.ChatWithImageAsync(
                prompt, mime, base64, model, CancellationToken.None, endpoint);
            if (text is not null) return (text, "");
            if (!IsRateLimited(error) || attempt == 3) return (null, error);

            var wait = TimeSpan.FromSeconds(4 * (attempt + 1));
            StatusText.Text = $"识别服务限流，{wait.TotalSeconds:0} 秒后重试（{attempt + 1}/3）…";
            await Task.Delay(wait);
        }
        return (null, "识别服务持续限流，请稍后再试或换一个识图模型。");
    }

    private static bool IsRateLimited(string error) =>
        error.Contains("429", StringComparison.Ordinal) ||
        error.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("限流", StringComparison.Ordinal);

    /// <summary>长边压到 1600px 再发，减少 Token 与传输时间；失败则原图直发。</summary>
    private static (string Base64, string Mime) EncodeForModel(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();

            // 手机竖拍 / 横拍靠 EXIF 标记方向：先按方向转正，模型和讲评页看到的都是正的
            BitmapSource source = ApplyOrientation(bmp, ReadJpegOrientation(path));
            const int maxEdge = 1600;
            var edge = Math.Max(source.PixelWidth, source.PixelHeight);
            if (edge > maxEdge)
            {
                var scale = maxEdge / (double)edge;
                source = new TransformedBitmap(source, new System.Windows.Media.ScaleTransform(scale, scale));
            }
            var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return (Convert.ToBase64String(ms.ToArray()), "image/jpeg");
        }
        catch
        {
            var mime = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                _ => "image/jpeg",
            };
            return (Convert.ToBase64String(File.ReadAllBytes(path)), mime);
        }
    }

    /// <summary>读 JPEG 的 EXIF 方向（1–8）；读不到按 1（正常方向）处理。</summary>
    private static int ReadJpegOrientation(string path)
    {
        try
        {
            using var img = System.Drawing.Image.FromFile(path);
            if (!img.PropertyIdList.Contains(0x0112)) return 1;
            var p = img.GetPropertyItem(0x0112);
            if (p?.Value is not { Length: >= 2 } value) return 1;
            var o = BitConverter.ToInt16(value, 0);
            return o is >= 1 and <= 8 ? o : 1;
        }
        catch { return 1; }
    }

    /// <summary>按 EXIF 方向把照片转正（手机竖拍 / 横拍都能正着显示）。</summary>
    private static BitmapSource ApplyOrientation(BitmapSource src, int orientation)
    {
        var angle = orientation switch
        {
            3 => 180,
            5 or 6 => 90,
            7 or 8 => 270,
            _ => 0,
        };
        if (angle == 0)
        {
            if (src.CanFreeze) src.Freeze();
            return src;
        }
        var rotated = new TransformedBitmap(src, new System.Windows.Media.RotateTransform(angle));
        rotated.Freeze();
        return rotated;
    }

    private static BitmapSource? LoadThumb(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 360;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            return ApplyOrientation(bmp, ReadJpegOrientation(path));
        }
        catch { return null; }
    }

    // ==================== JSON 解析 ====================

    private static ReviewResult? ParseResult(string raw)
    {
        var json = ExtractJson(raw);
        if (json is null) return null;
        // 模型偶尔把 LaTeX 写成单反斜杠，先修补转义再解析
        json = JsonRepair.Repair(json);
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var r = new ReviewResult
            {
                Subject = Str(root, "subject"),
                Title = Str(root, "title"),
                Question = Str(root, "question"),
                Summary = Str(root, "summary"),
                Answer = Str(root, "answer"),
            };

            if (root.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
            {
                var n = 0;
                foreach (var s in steps.EnumerateArray())
                {
                    if (s.ValueKind != JsonValueKind.Object) continue;
                    n++;
                    r.Steps.Add(new ReviewStep
                    {
                        No = Int(s, "no") ?? n,
                        Title = Str(s, "title"),
                        Detail = Str(s, "detail"),
                        Box = Box(s, "box"),
                    });
                }
            }
            if (r.Steps.Count == 0)
                r.Steps.Add(new ReviewStep { No = 1, Title = "学生解答", Detail = r.Summary });

            if (root.TryGetProperty("firstError", out var fe) && fe.ValueKind == JsonValueKind.Object)
            {
                r.ErrorFound = Bool(fe, "found");
                r.ErrorStep = Int(fe, "step") ?? 0;
                r.ErrorTitle = Str(fe, "title");
                r.ErrorWhy = Str(fe, "why");
                r.ErrorBox = Box(fe, "box");
            }

            if (root.TryGetProperty("correct", out var correct) && correct.ValueKind == JsonValueKind.Array)
                foreach (var c in correct.EnumerateArray())
                    if (c.ValueKind == JsonValueKind.String && c.GetString() is { Length: > 0 } line)
                        r.Correct.Add(line);

            if (root.TryGetProperty("variant", out var variant) && variant.ValueKind == JsonValueKind.Object)
            {
                r.VariantQuestion = Str(variant, "question");
                r.VariantHint = Str(variant, "hint");
            }

            if (root.TryGetProperty("knowledge", out var kn) && kn.ValueKind == JsonValueKind.Array)
                foreach (var k in kn.EnumerateArray())
                    if (k.ValueKind == JsonValueKind.String && k.GetString() is { Length: > 0 } item)
                        r.Knowledge.Add(item.Trim());

            if (root.TryGetProperty("confidence", out var conf) && conf.TryGetDouble(out var d))
                r.Confidence = d > 1 ? Math.Clamp(d / 100.0, 0, 1) : Math.Clamp(d, 0, 1);
            return r;
        }
        catch { return null; }
    }

    private static string? ExtractJson(string raw)
    {
        var text = (raw ?? "").Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var nl = text.IndexOf('\n');
            if (nl >= 0) text = text[(nl + 1)..];
            var end = text.LastIndexOf("```", StringComparison.Ordinal);
            if (end >= 0) text = text[..end];
        }
        var start = text.IndexOf('{');
        var last = text.LastIndexOf('}');
        return start >= 0 && last > start ? text[start..(last + 1)] : null;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "").Trim() : "";

    private static int? Int(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return null;
    }

    private static bool Bool(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) && b,
            _ => false,
        };
    }

    private static double[]? Box(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        var list = new List<double>();
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number) list.Add(item.GetDouble());
            else if (item.ValueKind == JsonValueKind.String &&
                     double.TryParse(item.GetString(), out var d)) list.Add(d);
        }
        if (list.Count != 4) return null;
        return list.Select(x => Math.Clamp(x, 0, 100)).ToArray();
    }

    // ==================== 讲评 HTML ====================

    private string WriteReviewHtml(List<BatchItem> items, string? reusePath = null)
    {
        var folder = Path.Combine(AppSettings.GetLessonFolder(), "课堂讲评");
        Directory.CreateDirectory(folder);
        // 同一次讲评内切换匿名/表扬或增删照片时复用同一个文件，避免历史列表重复。
        var path = reusePath is { Length: > 0 } && File.Exists(reusePath)
            ? reusePath
            : Path.Combine(folder, $"课堂讲评-{DateTime.Now:yyyyMMdd-HHmmss}.html");

        var cases = items.Select(b => new
        {
            title = b.Result.Title.Length > 0 ? b.Result.Title : "课堂讲评",
            mode = b.Mode,
            student = b.Student,
            subject = b.Result.Subject,
            question = b.Result.Question,
            summary = b.Result.Summary,
            steps = b.Result.Steps.Select(s => new
            {
                no = s.No, title = s.Title, detail = s.Detail, box = s.Box,
            }),
            firstError = new
            {
                found = b.Result.ErrorFound,
                step = b.Result.ErrorStep,
                title = b.Result.ErrorTitle,
                why = b.Result.ErrorWhy,
                box = b.Result.ErrorBox,
            },
            correct = b.Result.Correct,
            answer = b.Result.Answer,
            variant = new { question = b.Result.VariantQuestion, hint = b.Result.VariantHint },
            image = $"data:{b.ImageMime};base64,{b.ImageBase64}",
        }).ToList();

        var title = items.Count > 1
            ? $"课堂讲评 · {items.Count} 份解答"
            : cases[0].title;
        var data = new { title, cases };
        var json = JsonSerializer.Serialize(data).Replace("</", "<\\/");

        var sb = new StringBuilder(32 * 1024);
        sb.Append("""
            <!doctype html>
            <html lang="zh-CN">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
            <title>NOVA · 课堂讲评</title>
            <style>
            :root{--bg:#0b0f17;--card:#141b27;--line:rgba(255,255,255,.11);--fg:#e8edf6;--muted:#93a1b8;--pri:#2563eb;--bad:#ef4444;--ok:#22c55e}
            *{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
            html,body{margin:0;height:100%}
            body{background:radial-gradient(1200px 700px at 20% 0%,#16233a 0%,var(--bg) 55%);color:var(--fg);
              font-family:"Microsoft YaHei UI","PingFang SC",system-ui,sans-serif;display:flex;flex-direction:column;
              overflow:hidden;touch-action:manipulation}
            header{display:flex;align-items:baseline;gap:14px;padding:12px 26px 10px;border-bottom:1px solid var(--line);flex:none}
            header h1{margin:0;font-size:clamp(20px,2.2vmin + 10px,32px);font-weight:700;letter-spacing:.3px}
            header .sub{font-size:clamp(12px,1.2vmin + 7px,16px);color:var(--muted)}
            header .hint{margin-left:auto;font-size:clamp(11px,1vmin + 6px,14px);color:#5f6e85}
            header #btnExit{margin-left:14px;align-self:center;flex:none;min-height:46px;padding:0 22px;
              border-radius:11px;border:1px solid rgba(255,255,255,.24);background:rgba(255,255,255,.08);
              color:#e8edf6;font-family:inherit;font-weight:650;font-size:clamp(13px,1.1vmin + 8px,17px);
              cursor:pointer;touch-action:manipulation}
            header #btnExit:hover{background:rgba(255,255,255,.16)}
            header #btnExit:active{filter:brightness(.9)}
            header #btnRotate{margin-left:10px;align-self:center;flex:none;min-height:46px;padding:0 16px;
              border-radius:11px;border:1px solid rgba(255,255,255,.18);background:rgba(255,255,255,.05);
              color:#c9d6ea;font-family:inherit;font-weight:650;font-size:clamp(12px,1vmin + 7px,15px);
              cursor:pointer;touch-action:manipulation}
            header #btnRotate:hover{background:rgba(255,255,255,.12)}
            .casebar{display:flex;gap:8px;padding:10px 22px 0;overflow-x:auto;flex:none}
            .casebar[hidden]{display:none}
            .casebar button{flex:none;min-height:48px;padding:0 16px;border-radius:10px;border:1px solid var(--line);
              background:#131a26;color:#b9c6db;font-family:inherit;font-size:clamp(13px,1.1vmin + 8px,16px);
              font-weight:650;white-space:nowrap;cursor:pointer}
            .casebar button.on{border-color:#3b82f6;background:#17233a;color:#dbeafe}
            main{flex:1;display:grid;grid-template-columns:44% 56%;gap:18px;padding:14px 22px;min-height:0}
            .left{display:flex;flex-direction:column;gap:10px;min-height:0}
            .stage{flex:1;display:flex;align-items:center;justify-content:center;min-height:0;overflow:hidden}
            .shot{position:relative;display:inline-block;max-width:100%}
            .shot img{display:block;max-width:100%;max-height:calc(100vh - 290px);width:auto;height:auto;
              border-radius:10px;box-shadow:0 12px 36px rgba(0,0,0,.55);background:#fff}
            .box{position:absolute;border:2.5px solid rgba(96,165,250,.85);border-radius:7px;pointer-events:none;
              transition:opacity .15s, border-color .15s;opacity:.5}
            .box.on{opacity:1;border-color:#60a5fa;box-shadow:0 0 0 3px rgba(96,165,250,.18) inset}
            .box.bad{border-color:var(--bad);opacity:1;box-shadow:0 0 0 3px rgba(239,68,68,.15) inset}
            .box i{position:absolute;left:-13px;top:-13px;width:26px;height:26px;border-radius:50%;
              background:#2563eb;color:#fff;font-style:normal;font-size:13px;font-weight:700;
              display:flex;align-items:center;justify-content:center;box-shadow:0 2px 8px rgba(0,0,0,.5)}
            .box.bad i{background:var(--bad);width:30px;height:30px;left:-15px;top:-15px}
            .legend{display:flex;gap:8px;flex-wrap:wrap;flex:none;max-height:74px;overflow:auto}
            .chip{border:1px solid var(--line);background:#131a26;color:#b9c6db;border-radius:999px;
              padding:6px 12px;font-size:13px;font-family:inherit}
            .chip.on{border-color:#3b82f6;background:#17233a;color:#dbeafe}
            .right{min-height:0;overflow:auto;padding-right:6px}
            .card{background:linear-gradient(180deg,#151d2a,#121924);border:1px solid var(--line);
              border-radius:16px;padding:22px 24px;margin-bottom:12px;box-shadow:0 10px 30px rgba(0,0,0,.28)}
            .card .idx{font-size:clamp(12px,1.1vmin + 7px,15px);color:#7f93b3;letter-spacing:1px;margin-bottom:8px}
            .card h2{margin:0 0 12px;font-size:clamp(19px,2.1vmin + 10px,30px);line-height:1.35}
            .card p{margin:0;font-size:clamp(15px,1.5vmin + 9px,23px);line-height:1.75;color:#d3dceb;white-space:pre-wrap}
            .errband{display:flex;gap:10px;align-items:flex-start;margin-top:16px;padding:13px 15px;border-radius:12px;
              background:rgba(239,68,68,.12);border:1px solid rgba(239,68,68,.4);color:#fecaca;font-size:clamp(14px,1.3vmin + 9px,20px);line-height:1.7}
            .errband b{color:#fff}
            .qbox{margin-top:14px;padding:12px 14px;border-radius:11px;background:rgba(37,99,235,.1);
              border:1px solid rgba(59,130,246,.3);color:#c7d7f5;font-size:clamp(13px,1.2vmin + 8px,18px);line-height:1.7;white-space:pre-wrap}
            .okband{margin-top:14px;padding:13px 15px;border-radius:12px;background:rgba(34,197,94,.12);
              border:1px solid rgba(34,197,94,.4);color:#bbf7d0;font-size:clamp(14px,1.3vmin + 9px,20px)}
            ol.correct{margin:0;padding-left:24px}
            ol.correct li{font-size:clamp(15px,1.5vmin + 9px,22px);line-height:1.8;margin-bottom:10px;color:#d3dceb}
            .answer{margin-top:14px;padding:12px 14px;border-radius:11px;background:rgba(34,197,94,.12);
              border:1px solid rgba(34,197,94,.35);font-size:clamp(15px,1.5vmin + 9px,22px);color:#bef0cf}
            .muted{color:var(--muted)}
            footer{flex:none;display:flex;gap:10px;padding:12px 22px calc(14px + env(safe-area-inset-bottom));
              border-top:1px solid var(--line);background:rgba(8,11,17,.92)}
            footer button{flex:1;min-height:56px;border-radius:12px;border:1px solid rgba(255,255,255,.14);
              background:#1a2230;color:#dbe5f5;font-family:inherit;font-weight:650;
              font-size:clamp(15px,1.4vmin + 10px,20px);cursor:pointer}
            footer button:active{filter:brightness(.92)}
            footer button.pri{background:var(--pri);border-color:var(--pri);color:#fff}
            footer button[hidden]{display:none}
            </style>
            </head>
            <body>
            <header>
              <h1 id="hTitle"></h1>
              <div class="sub" id="hSub"></div>
              <div class="hint">← → 翻步 · [ ] 换份</div>
              <button id="btnRotate" title="照片方向不对时转正（只影响投屏显示）">↻ 转正</button>
              <button id="btnExit" title="退出讲评，回到课件">退出讲评</button>
            </header>
            <div class="casebar" id="casebar" hidden></div>
            <main>
              <section class="left">
                <div class="stage"><div class="shot"><img id="shot" alt="学生解答">
                  <div id="boxes"></div></div></div>
                <div class="legend" id="legend"></div>
              </section>
              <section class="right" id="rightPane">
                <div class="card" id="cardStep">
                  <div class="idx" id="idx"></div>
                  <h2 id="sTitle"></h2>
                  <p id="sDetail"></p>
                  <div class="errband" id="err" hidden></div>
                  <div class="qbox" id="qbox" hidden></div>
                </div>
                <div class="card" id="cardCorrect" hidden>
                  <div class="idx">正确解法</div>
                  <ol class="correct" id="correctList"></ol>
                  <div class="answer" id="answerBox" hidden></div>
                </div>
                <div class="card" id="cardVariant" hidden>
                  <div class="idx">同类变式</div>
                  <h2 id="vTitle"></h2>
                  <p id="vQuestion"></p>
                  <div class="qbox" id="vHint" hidden></div>
                </div>
              </section>
            </main>
            <footer>
              <button id="prev">上一步</button>
              <button id="next" class="pri">下一步</button>
              <button id="btnCorrect">看正确解法</button>
              <button id="btnVariant">同类变式</button>
              <button id="btnBack" hidden>回到步骤</button>
            </footer>
            <script>
            const D = 
            """);
        sb.Append(json).Append(";\n");
        sb.Append("""
            (function(){
              "use strict";
              const $ = function(id){ return document.getElementById(id); };
              let ci = 0, cur = 0, sub = "steps";
              function C(){ return D.cases[ci] || {steps:[], correct:[], firstError:{}, variant:{}}; }
              // 照片方向：每份可单独转正；图片和圈注一起转，标注不会错位
              const rotMap = {};
              function applyRot(){
                const shot = document.querySelector(".shot");
                const img = $("shot");
                if (!shot || !img) return;
                shot.style.transform = "";
                const r = rotMap[ci] || 0;
                if (!r) return;
                const rw = shot.offsetWidth, rh = shot.offsetHeight;
                if (!rw || !rh) return;
                const stage = shot.parentElement;
                const W = stage.clientWidth, H = stage.clientHeight;
                const swap = r % 180 !== 0;
                const vw = swap ? rh : rw, vh = swap ? rw : rh;
                const s = Math.min(W / Math.max(1, vw), H / Math.max(1, vh), 1);
                shot.style.transformOrigin = "center center";
                shot.style.transform = "rotate(" + r + "deg) scale(" + s + ")";
              }
              function whoOf(c){ return c.mode === "praise" ? ("表扬 · " + (c.student || "同学")) : "匿名讲评"; }
              function hasBox(b){ return b && b.length === 4; }
              function addBox(b, cls, label){
                const d = document.createElement("div");
                d.className = "box " + cls;
                d.style.left = b[0] + "%"; d.style.top = b[1] + "%";
                d.style.width = b[2] + "%"; d.style.height = b[3] + "%";
                const i = document.createElement("i"); i.textContent = label; d.appendChild(i);
                $("boxes").appendChild(d);
              }
              function renderCaseBar(){
                const bar = $("casebar");
                bar.innerHTML = "";
                if (D.cases.length < 2){ bar.hidden = true; return; }
                bar.hidden = false;
                D.cases.forEach(function(c, i){
                  const b = document.createElement("button");
                  b.className = i === ci ? "on" : "";
                  b.textContent = (i + 1) + " · " + whoOf(c);
                  b.onclick = function(){ goCase(i); };
                  bar.appendChild(b);
                });
              }
              function renderBoxes(){
                const c = C();
                $("boxes").innerHTML = "";
                c.steps.forEach(function(s, i){
                  if (!hasBox(s.box)) return;
                  addBox(s.box, (sub === "steps" && i === cur) ? "on" : "", String(i + 1));
                });
                if (c.firstError && c.firstError.found && hasBox(c.firstError.box) && sub !== "variant")
                  addBox(c.firstError.box, "bad", "✗");
              }
              function renderLegend(){
                const c = C();
                $("legend").innerHTML = "";
                c.steps.forEach(function(s, i){
                  const b = document.createElement("button");
                  b.className = "chip" + (sub === "steps" && i === cur ? " on" : "");
                  b.textContent = (i + 1) + "· " + (s.title || "步骤");
                  b.onclick = function(){ cur = i; sub = "steps"; render(); };
                  $("legend").appendChild(b);
                });
              }
              function goCase(i){
                if (i < 0 || i >= D.cases.length) return;
                ci = i; cur = 0; sub = "steps";
                $("rightPane").scrollTop = 0;
                render();
              }
              function render(){
                const c = C();
                const stepMode = sub === "steps";
                $("hTitle").textContent = D.cases.length > 1 ? D.title : (c.title || "课堂讲评");
                const prefix = D.cases.length > 1 ? ("第 " + (ci + 1) + "/" + D.cases.length + " 份 · ") : "";
                $("hSub").textContent = prefix +
                  [whoOf(c), c.subject, c.steps.length + " 步"].filter(Boolean).join(" · ");
                $("shot").src = c.image || "";
                $("qbox").textContent = c.question ? ("题目：" + c.question) : "";
                $("qbox").hidden = !c.question;

                $("cardStep").hidden = !stepMode;
                $("cardCorrect").hidden = sub !== "correct";
                $("cardVariant").hidden = sub !== "variant";
                $("prev").hidden = !stepMode;
                $("next").hidden = !stepMode;
                $("btnCorrect").hidden = sub === "correct";
                $("btnVariant").hidden = sub === "variant";
                $("btnBack").hidden = stepMode;
                $("prev").disabled = cur <= 0;
                $("next").disabled = cur >= c.steps.length - 1;

                if (stepMode) {
                  const s = c.steps[cur] || { title: "", detail: "" };
                  $("idx").textContent = "第 " + (cur + 1) + " / " + c.steps.length + " 步";
                  $("sTitle").textContent = s.title || "";
                  $("sDetail").textContent = s.detail || "";
                  const e = c.firstError || {};
                  if (e.found && (e.step === (s.no || cur + 1) || e.step === cur + 1)) {
                    $("err").hidden = false;
                    $("err").innerHTML = "";
                    const b = document.createElement("b");
                    b.textContent = "第一处错误：" + (e.title || "这里出错");
                    const span = document.createElement("span");
                    span.textContent = e.why || "";
                    $("err").appendChild(b); $("err").appendChild(span);
                  } else {
                    $("err").hidden = true;
                  }
                } else if (sub === "correct") {
                  $("correctList").innerHTML = "";
                  (c.correct && c.correct.length ? c.correct : ["（模型未给出分步思路）"]).forEach(function(t){
                    const li = document.createElement("li"); li.textContent = t;
                    $("correctList").appendChild(li);
                  });
                  $("answerBox").hidden = !c.answer;
                  $("answerBox").textContent = c.answer ? ("答案：" + c.answer) : "";
                } else {
                  const v = c.variant || {};
                  $("vTitle").textContent = "同类变式";
                  $("vQuestion").textContent = v.question || "（模型未给出变式题）";
                  $("vHint").hidden = !v.hint;
                  $("vHint").textContent = v.hint ? ("提示：" + v.hint) : "";
                }
                renderCaseBar();
                renderBoxes();
                renderLegend();
                applyRot();
              }
              $("prev").onclick = function(){ if (cur > 0) { cur--; render(); } };
              $("next").onclick = function(){ if (cur < C().steps.length - 1) { cur++; render(); } };
              $("btnCorrect").onclick = function(){ sub = "correct"; render(); };
              $("btnVariant").onclick = function(){ sub = "variant"; render(); };
              $("btnBack").onclick = function(){ sub = "steps"; render(); };
              $("btnExit").onclick = function(){
                try { window.chrome.webview.postMessage("exit"); }
                catch (err) { try { window.close(); } catch (e2) { } }
              };
              $("btnRotate").onclick = function(){
                rotMap[ci] = ((rotMap[ci] || 0) + 90) % 360;
                applyRot();
              };
              $("shot").onload = function(){ applyRot(); };
              window.addEventListener("resize", function(){ applyRot(); });
              document.addEventListener("keydown", function(e){
                if (e.key === "ArrowLeft" && sub === "steps" && cur > 0) { cur--; render(); }
                else if ((e.key === "ArrowRight" || e.key === " ") && sub === "steps" &&
                         cur < C().steps.length - 1) { cur++; render(); }
                else if (e.key === "[" || e.key === "PageUp") { goCase(ci - 1); }
                else if (e.key === "]" || e.key === "PageDown") { goCase(ci + 1); }
                else if (e.key === "Escape") { try { window.chrome.webview.postMessage("exit"); } catch (err) {} }
              });
              render();
            })();
            </script>
            </body>
            </html>
            """);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        try
        {
            // 学情摘要：份数 / 有错比例 / 主要错误类型 / 涉及知识点，供备课包与后续课时使用
            var wrong = items.Count(b => b.Result.ErrorFound);
            var errorRate = items.Count > 0 ? (double)wrong / items.Count : 0;
            var topErrors = items
                .Where(b => b.Result.ErrorFound && b.Result.ErrorTitle.Trim().Length > 0)
                .GroupBy(b => b.Result.ErrorTitle.Trim())
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .Take(5)
                .ToList();
            var knowledge = items
                .SelectMany(b => b.Result.Knowledge)
                .Where(x => x.Length > 0)
                .Distinct()
                .Take(8)
                .ToList();

            var sidecar = new
            {
                title,
                mode = items.Count > 1 ? "mixed" : items[0].Mode,
                student = items.Count == 1 ? items[0].Student : "",
                count = items.Count,
                confidence = items.Min(b => b.Result.Confidence),
                steps = items.Sum(b => b.Result.Steps.Count),
                errorFound = items.Any(b => b.Result.ErrorFound),
                createdAt = DateTime.Now.ToString("o"),
                html = Path.GetFileName(path),
                // 挂到同课备课包：与教案 / 整课 / 练习共享同一 pack_id
                pack_id = _linkedPack?.Id ?? "",
                pack_role = "review",
                pack_title = _linkedPack?.Title ?? "",
                review = new
                {
                    count = items.Count,
                    errorRate,
                    topErrors,
                    knowledge,
                },
            };
            TeachingContext.WriteSidecar(path, sidecar, "review");
        }
        catch { /* 元数据写入失败不影响讲评 */ }
        return path;
    }

    // ==================== 界面动作 ====================

    private void SetBusy(bool busy, string? status)
    {
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UpdateScreenButton();
        ReanalyzeButton.IsEnabled = !busy && _selected is not null;
        if (status is not null)
        {
            StatusText.Text = status;
            StatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x93, 0xA1, 0xB8));
        }
    }

    /// <summary>本次讲评里只要有一份置信度低于 60%，就必须勾选“已核对”才允许投屏。</summary>
    private void UpdateScreenButton()
    {
        var needConfirm = _batch.Any(b => b.Result.Confidence < 0.6);
        ScreenButton.IsEnabled = !_busy && _batch.Count > 0
                                 && (!needConfirm || ConfirmCheck.IsChecked == true);
        ScreenButton.Content = _batch.Count > 1 ? $"投屏讲评（{_batch.Count} 份）" : "投屏讲评";
        ScreenButton.ToolTip = needConfirm && ConfirmCheck.IsChecked != true
            ? "有识别置信度偏低的解答：请逐份核对后勾选确认"
            : null;
    }

    private void ConfirmCheck_Changed(object sender, RoutedEventArgs e) => UpdateScreenButton();

    /// <summary>把当前选中项同步到预览区，不重新调用模型。</summary>
    private void ShowItem(BatchItem item)
    {
        _selected = item;
        _result = item.Result;
        _confidence = item.Result.Confidence;
        _photoPath = item.PhotoPath;
        PhotoPreview.Source = LoadThumb(item.PhotoPath);
        ResultPanel.Visibility = Visibility.Visible;
        ResultTitle.Text = item.Result.Title.Length > 0 ? item.Result.Title : "课堂讲评";
        ResultSummary.Text = item.Result.Summary.Length > 0
            ? item.Result.Summary
            : item.Result.Question;
        UpdateResultMeta();
        UpdateScreenButton();
    }

    private void SelectItem(BatchItem item)
    {
        _syncing = true;
        if (item.Mode == "praise") PraiseRadio.IsChecked = true;
        else AnonymousRadio.IsChecked = true;
        StudentNameBox.Text = item.Student;
        _syncing = false;
        PraisePanel.Visibility = item.Mode == "praise" ? Visibility.Visible : Visibility.Collapsed;
        PrivacyHint.Text = item.Mode == "praise"
            ? "表扬模式：讲评标题会显示学生姓名。请确认已取得学生同意；拍照时可让学生举姓名牌。"
            : "匿名讲评：标题和页面不出现姓名、学号；拍照时只拍题目和解答过程，尽量避开姓名和人脸。";
        ShowItem(item);
    }

    private void RefreshBatch()
    {
        if (BatchList is null) return;
        var keep = _selected;
        _syncing = true;
        BatchList.ItemsSource = null;
        BatchList.ItemsSource = _batch;
        if (keep is not null && _batch.Contains(keep)) BatchList.SelectedItem = keep;
        _syncing = false;
        BatchCountText.Text = $"{_batch.Count} 份";
        BatchPanel.Visibility = _batch.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReanalyzeButton.IsEnabled = !_busy && _selected is not null;
        UpdateScreenButton();
    }

    /// <summary>本次讲评里出现低置信度项时，重置“已核对”并给出说明。</summary>
    private void ResetConfirmGate()
    {
        var low = _batch.Where(b => b.Result.Confidence < 0.6).ToList();
        LowConfidencePanel.Visibility = low.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ConfirmCheck.IsChecked = false;
        if (low.Count == 0) return;
        var min = low.Min(b => b.Result.Confidence);
        LowConfidenceText.Text = low.Count == 1
            ? $"有 1 份解答识别置信度只有 {Math.Round(min * 100)}%，可能有步骤或公式没看清。" +
              "请对照原图核对，确认后再勾选下方选项。"
            : $"有 {low.Count} 份解答识别置信度低于 60%（最低 {Math.Round(min * 100)}%）。" +
              "请逐份核对原图，确认后再勾选下方选项。";
    }

    private void ReviewMode_Changed(object sender, RoutedEventArgs e)
    {
        if (PraisePanel is null || _syncing) return;
        var praise = PraiseRadio.IsChecked == true;
        PraisePanel.Visibility = praise ? Visibility.Visible : Visibility.Collapsed;
        PrivacyHint.Text = praise
            ? "表扬模式：讲评标题会显示学生姓名。请确认已取得学生同意；拍照时可让学生举姓名牌。"
            : "匿名讲评：标题和页面不出现姓名、学号；拍照时只拍题目和解答过程，尽量避开姓名和人脸。";
        if (_selected is { } item)
        {
            item.Mode = praise ? "praise" : "anonymous";
            item.Student = praise ? StudentNameBox.Text.Trim() : "";
            UpdateResultMeta();
            RefreshBatch();
        }
    }

    private void StudentNameBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_syncing || _selected is not { } item || PraiseRadio.IsChecked != true) return;
        item.Student = StudentNameBox.Text.Trim();
        UpdateResultMeta();
        RefreshBatch();
    }

    private void UpdateResultMeta()
    {
        if (_selected is not { } item) return;
        var r = item.Result;
        var who = item.Mode == "praise"
            ? "表扬 · " + (item.Student.Length > 0 ? item.Student : "同学")
            : "匿名讲评";
        ResultMeta.Text = $"{who} · {r.Steps.Count} 个步骤" +
                          (r.ErrorFound ? $" · 第一处错误在第 {r.ErrorStep} 步" : " · 解答正确") +
                          $" · 置信度 {Math.Round(r.Confidence * 100)}%";
    }

    private void ReanalyzeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is { } item)
            _ = AnalyzeAsync(item.PhotoPath, item.Mode, item.Student, item);
    }

    /// <summary>把本次讲评里发现错误的解答记入错题本（同一天同一题同一学生自动去重）。</summary>
    private void SaveMistakesButton_Click(object sender, RoutedEventArgs e)
    {
        var items = _batch.Where(b => b.Result.ErrorFound || b.Result.ErrorTitle.Length > 0).ToList();
        if (items.Count == 0)
        {
            StatusText.Text = "本次讲评没有发现错误的解答，不需要记错题。";
            return;
        }

        var store = MistakeBookStore.Load();
        var added = 0;
        foreach (var item in items)
        {
            var question = item.Result.Question.Length > 0 ? item.Result.Question : item.Result.Title;
            var student = item.Mode == "praise" ? item.Student : "";
            if (store.Any(x => x.Date.Date == DateTime.Today && x.Q == question && x.Student == student))
                continue;

            store.Add(new MistakeEntry
            {
                Date = DateTime.Now,
                Subject = item.Result.Subject,
                Student = student,
                Topic = item.Result.Title,
                ErrorType = MapErrorType(item.Result.ErrorTitle),
                Q = question,
                Answer = string.Join("\n", item.Result.Correct),
                Note = string.Join("；", new[] { item.Result.ErrorTitle, item.Result.ErrorWhy }
                    .Where(s => s.Length > 0)),
            });
            added++;
        }

        var ok = MistakeBookStore.Save(store);
        StatusText.Text = ok
            ? $"已记入错题本 {added} 条" + (added < items.Count ? $"（{items.Count - added} 条重复已跳过）" : "") + "。"
            : "写入错题本失败：请检查本机数据目录权限。";
    }

    private static string MapErrorType(string title)
    {
        if (title.Contains("计算", StringComparison.Ordinal)) return "计算错误";
        if (title.Contains("审题", StringComparison.Ordinal) ||
            title.Contains("看错", StringComparison.Ordinal)) return "审题错误";
        if (title.Contains("概念", StringComparison.Ordinal) ||
            title.Contains("定义", StringComparison.Ordinal)) return "概念不清";
        if (title.Contains("步骤", StringComparison.Ordinal) ||
            title.Contains("跳步", StringComparison.Ordinal)) return "步骤缺失";
        if (title.Contains("方法", StringComparison.Ordinal)) return "方法不会";
        return "其他";
    }

    private void ScreenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_batch.Count == 0) return;

        if (_batch.Any(b => b.Result.Confidence < 0.6) && ConfirmCheck.IsChecked != true)
        {
            MessageBox.Show(this, "本次讲评里有识别置信度偏低的解答。请先逐份对照原图核对，勾选“我已核对”后再投屏。",
                "课堂讲评", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 每次投屏都按当前“本次讲评”重新生成；同一会话复用同一个 HTML 文件。
        _reviewHtmlPath = WriteReviewHtml(_batch, _reviewHtmlPath);
        OpenPlayer(_reviewHtmlPath);
        LoadHistory();
    }

    /// <summary>同一时间只保留一个课堂播放窗口，避免多个 WebView2 抢同一个用户数据目录。</summary>
    private void OpenPlayer(string path)
    {
        try { _player?.Close(); } catch { /* 已关闭 */ }
        // 上课中从播放页叫出讲评：讲评窗口压在课件之上，关掉讲评后课件回到原来的页
        var stack = LessonPlayerWindow.Current is { IsLoaded: true };
        _player = new LessonPlayerWindow(path, null, null, stack);
        if (stack) _player.Topmost = true;
        _player.Closed += (_, _) => _player = null;
        _player.Show();
    }

    private static string ReviewFolder()
    {
        var dir = Path.Combine(AppSettings.GetLessonFolder(), "课堂讲评");
        try { Directory.CreateDirectory(dir); } catch { /* 目录不可用时由保存/读取提示 */ }
        return dir;
    }

    private void LoadHistory()
    {
        if (HistoryList is null) return;
        var folder = ReviewFolder();
        var items = new List<HistoryItem>();
        try
        {
            foreach (var html in Directory.EnumerateFiles(folder, "*.html"))
            {
                var title = Path.GetFileNameWithoutExtension(html);
                var modeText = "匿名讲评";
                var confText = "";
                var count = 1;
                var sidecar = Path.ChangeExtension(html, ".json");
                if (File.Exists(sidecar))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(sidecar));
                        var root = doc.RootElement;
                        if (root.TryGetProperty("title", out var t) && t.GetString() is { Length: > 0 } st)
                            title = st;
                        if (root.TryGetProperty("count", out var cn) && cn.TryGetInt32(out var cv))
                            count = Math.Max(1, cv);
                        var mode = root.TryGetProperty("mode", out var m) ? m.GetString() ?? "" : "";
                        if (mode == "mixed" || count > 1)
                        {
                            modeText = $"多份对比 · {count} 份";
                        }
                        else if (mode == "praise")
                        {
                            var name = root.TryGetProperty("student", out var s) ? s.GetString() ?? "" : "";
                            modeText = "表扬 · " + (name.Length > 0 ? name : "同学");
                        }
                        if (root.TryGetProperty("confidence", out var c) && c.TryGetDouble(out var d))
                            confText = $" · 置信度 {Math.Round(d * 100)}%";
                    }
                    catch { /* sidecar 损坏时用文件名 */ }
                }
                items.Add(new HistoryItem
                {
                    Path = html,
                    Title = title,
                    Meta = $"{modeText}{confText} · {File.GetLastWriteTime(html):MM-dd HH:mm}",
                });
            }
        }
        catch { /* 目录不可读时显示空列表 */ }

        items.Sort((a, b) =>
            File.GetLastWriteTime(b.Path).CompareTo(File.GetLastWriteTime(a.Path)));
        HistoryList.ItemsSource = items.Take(20).ToList();
    }

    private void HistoryList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (HistoryList.SelectedItem is HistoryItem item)
            OpenPlayer(item.Path);
    }

    private void PlayHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is HistoryItem item)
            OpenPlayer(item.Path);
        else
            StatusText.Text = "先在列表里选一条讲评。";
    }

    private void BatchList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (BatchList.SelectedItem is BatchItem item) SelectItem(item);
    }

    private void RemoveBatchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } item) return;
        var index = _batch.IndexOf(item);
        _batch.Remove(item);
        _selected = _batch.Count == 0 ? null : _batch[Math.Min(Math.Max(index, 0), _batch.Count - 1)];
        if (_selected is null)
        {
            _result = null;
            _photoPath = null;
            _reviewHtmlPath = null;
            _confidence = 1;
            ResultPanel.Visibility = Visibility.Collapsed;
        }
        RefreshBatch();
        if (_selected is not null)
        {
            BatchList.SelectedItem = _selected;
            SelectItem(_selected);
        }
        ResetConfirmGate();
        StatusText.Text = _batch.Count == 0 ? "本次讲评已清空。" : $"已移除，还剩 {_batch.Count} 份。";
    }

    private void ClearBatchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_batch.Count == 0) return;
        _batch.Clear();
        _pending.Clear();
        _selected = null;
        _result = null;
        _photoPath = null;
        _reviewHtmlPath = null;
        _confidence = 1;
        RefreshBatch();
        ResultPanel.Visibility = Visibility.Collapsed;
        ResetConfirmGate();
        StatusText.Text = "本次讲评已清空。";
    }

    private void PickFileButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择学生解答照片（可多选）",
            Multiselect = true,
            Filter = "图片 (*.jpg;*.jpeg;*.png;*.webp;*.bmp)|*.jpg;*.jpeg;*.png;*.webp;*.bmp|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        QueuePhotos(dlg.FileNames);
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = ReviewFolder(), UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "无法打开文件夹：" + ex.Message;
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
