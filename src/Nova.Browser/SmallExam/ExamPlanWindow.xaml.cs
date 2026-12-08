using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace Nova.Browser;

/// <summary>
/// 切割方案制作（P2）：在底图（空白卷电子档，或某份已上传的学生真实照片）上图解式框选每道题 → 形成「题号 + 满分 + 评分标准 + bbox」清单。
/// bbox 以归一化坐标（[0,1]，原点左上）保存，与分辨率解耦；底图同时记录基准分辨率。
/// 支持底图缩放/90°旋转；评分标准为「本卷专属」（随场次落盘），并可对账「每题满分 = 标准得分点合计」。
/// </summary>
public partial class ExamPlanWindow : Window
{
    private readonly SmallExamSession _session;
    private readonly ObservableCollection<ExamQuestion> _questions = [];
    /// <summary>本卷评分标准（绑定下拉；保存方案时写回 Plan.Rubrics）。</summary>
    private readonly ObservableCollection<MarkingRubric> _paperRubrics = [];

    /// <summary>方案页数等变化时回调（小考窗口据此实时刷新二维码里的 pages）。</summary>
    private readonly Action? _onPlanChanged;

    /// <summary>当前编辑的页（页序 = 学生拍摄顺序）。</summary>
    private ExamPage? _page;
    /// <summary>程序化切换页/回填页名时抑制回写。</summary>
    private bool _loadingPage;

    /// <summary>原始底图（未旋转）；显示与保存时按其 + <see cref="_rotDeg"/> 生成。</summary>
    private BitmapSource? _srcBitmap;
    /// <summary>当前底图（已应用旋转），显示用。</summary>
    private BitmapSource? _bitmap;
    /// <summary>当前旋转角度（0/90/180/270，顺时针）。</summary>
    private int _rotDeg;
    /// <summary>适应窗口的缩放比。</summary>
    private double _fitScale = 1.0;
    /// <summary>当前视图缩放比（像素/图像像素）。</summary>
    private double _viewScale = 1.0;
    private double _dispW, _dispH;

    /// <summary>拖拽模式：0 无，1 画新框，2 移动选中框，3 缩放选中框。</summary>
    private int _dragMode;
    private Point _dragStartPt;
    /// <summary>按下时的原始 bbox（移动/缩放用，避免累积误差）。</summary>
    private double[] _dragOrig = [];
    private int _resizeKind;
    private Rectangle? _temp;
    /// <summary>当前选中的题框（显示手柄）。</summary>
    private ExamQuestion? _selected;
    private readonly List<(Rectangle Rect, int Kind)> _handles = [];

    // 平移（中键 / 空格+左键拖动）
    private bool _panning;
    private Point _panStart;
    private double _panOffX, _panOffY;
    /// <summary>空格键是否按住（按住时左键拖动 = 平移画面，与 PS/Figma 一致）。</summary>
    private bool _spaceDown;
    /// <summary>是否处于「裁剪底图」模式（下一次拖框 = 裁掉框外）。</summary>
    private bool _cropMode;
    /// <summary>是否处于「框选考试信息区」模式（下一次拖框 = 设置第1页页眉区域）。</summary>
    private bool _infoMode;

    private const double HandleSize = 10;
    private const double MinBoxNorm = 0.004;
    /// <summary>方案基准分辨率（A4 @300dpi）；空白卷与学生照片都矫正到这个尺寸。</summary>
    private const int PlanBaseW = 2480;
    private const int PlanBaseH = 3508;

    private static readonly Brush BoxStroke = MakeFrozen(Color.FromRgb(0x3D, 0xBE, 0x6A));
    private static readonly Brush SelStroke = MakeFrozen(Color.FromRgb(0x4C, 0x9A, 0xFF));
    private static readonly Brush TempStroke = MakeFrozen(Color.FromRgb(0xE0, 0xA0, 0x30));
    private static readonly Brush BoxFill = MakeFrozen(Color.FromArgb(0x22, 0x3D, 0xBE, 0x6A));
    private static readonly Brush CropStroke = MakeFrozen(Color.FromRgb(0xE0, 0x50, 0x50));
    private static readonly Brush CropFill = MakeFrozen(Color.FromArgb(0x22, 0xE0, 0x50, 0x50));
    private static readonly Brush InfoStroke = MakeFrozen(Color.FromRgb(0xE0, 0x7A, 0x30));
    private static readonly Brush InfoFill = MakeFrozen(Color.FromArgb(0x20, 0xE0, 0x7A, 0x30));

    private static Brush MakeFrozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>本次是否改过底图方向（改过就需要按新方向把已收答卷重新切一遍）。</summary>
    public bool FrameRotationChanged { get; private set; }

    /// <summary>供下拉绑定：本卷标准集。</summary>
    public ObservableCollection<MarkingRubric> PaperRubrics => _paperRubrics;

    /// <summary>供下拉绑定：题型可选项。</summary>
    public string[] KindOptions => QuestionKinds.All;

    public ExamPlanWindow(SmallExamSession session, Window owner, Action? onPlanChanged = null)
    {
        InitializeComponent();
        Owner = owner;
        _session = session;
        _onPlanChanged = onPlanChanged;
        QuestionList.ItemsSource = _questions;

        // 多页：旧单页方案折叠为第 1 页（幂等），并保证至少有一页。
        // 题号先按全局连续修一遍：旧版每页都从 1 开始，第 2 页会出现重复题号。
        session.Plan.NormalizeQuestionNumbers();
        session.Plan.NormalizePages();
        if (session.Plan.Pages.Count == 0) session.Plan.Pages.Add(new ExamPage { Index = 1, Name = "第1页" });
        session.Plan.Renumber();

        // 本卷标准集：旧方案（标准在全局）自动迁移一份进来
        MigrateRubrics(session.Plan);
        foreach (var r in session.Plan.Rubrics) _paperRubrics.Add(r);
        // 题号续编过的题，按新题号重新对一遍参考答案（旧题号多半套到了前一页的答案上）
        var renumbered = session.Plan.Renumbered.Count;
        foreach (var q in session.Plan.Renumbered) FillFromKey(q);
        session.Plan.Renumbered.Clear();

        ReloadPages(session.Plan.Pages[0]);   // 触发 LoadPage
        UpdateSummary();
        if (renumbered > 0)
        {
            StatusText.Text = $"已把重复的题号改成全局连续编号：后面的页接着前一页继续排"
                              + $"（本次调整 {renumbered} 题，可点「保存方案」落盘）。";
        }
    }

    // ==================== 多页 ====================

    /// <summary>刷新页下拉并切到指定页（null = 第一页）。</summary>
    private void ReloadPages(ExamPage? select)
    {
        _loadingPage = true;
        PageCombo.ItemsSource = null;
        PageCombo.ItemsSource = _session.Plan.Pages;
        _loadingPage = false;

        var target = select ?? _session.Plan.Pages.FirstOrDefault();
        var idx = target is null ? -1 : _session.Plan.Pages.IndexOf(target);
        if (idx < 0 && _session.Plan.Pages.Count > 0) idx = 0;
        PageCombo.SelectedIndex = idx;   // 触发 PageCombo_SelectionChanged → LoadPage
        if (idx < 0) { _page = null; _questions.Clear(); }
    }

    private void PageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingPage) return;
        if (PageCombo.SelectedItem is not ExamPage page) return;
        CommitPage();          // 先把当前页的题框写回
        LoadPage(page);
    }

    /// <summary>把当前工作集写回当前页。</summary>
    private void CommitPage()
    {
        if (_page is null) return;
        _page.Questions = _questions.ToList();
    }

    /// <summary>载入一页：题框、页名、底图。</summary>
    private void LoadPage(ExamPage page)
    {
        _page = page;
        _selected = null;
        _cropMode = false;
        _infoMode = false;
        _questions.Clear();
        foreach (var q in page.Questions)
        {
            if (q.Bbox.Length != 4) q.Bbox = [0, 0, 1, 1];
            _questions.Add(q);
        }

        _loadingPage = true;
        PageNameBox.Text = page.Name;
        _loadingPage = false;

        // 底图
        _srcBitmap = null;
        _bitmap = null;
        _rotDeg = 0;
        PaperImage.Source = null;
        Host.Width = 0;
        Host.Height = 0;
        PaperInfo.Text = "";
        if (page.TemplateImage.Length > 0)
        {
            var full = SmallExamStore.ToAbsolute(_session.Id, page.TemplateImage);
            if (File.Exists(full)) LoadImage(full);
        }
        // 恢复上次的视角方向：题框始终按「正确方向」记录，这里只是把底图转正方便看
        ApplyFrameRotation();

        RedrawBoxes();
        UpdateSummary();
        if (_bitmap is null)
            StatusText.Text = $"第{page.Index}页还没有底图：请用「选择空白卷…」选一张空白卷，或「从学生照片…」选一张已上传答卷作底图；已有题框会保留。";
    }

    private void AddPageButton_Click(object sender, RoutedEventArgs e)
    {
        CommitPage();
        var p = new ExamPage { Index = _session.Plan.Pages.Count + 1, Name = "" };
        _session.Plan.Pages.Add(p);
        _session.Plan.Renumber();
        _onPlanChanged?.Invoke();   // 页数变了：二维码里的 pages 立即跟着变（不必等保存）
        ReloadPages(p);
        StatusText.Text = $"已新增「{p.Display}」：请用「选择空白卷…」或「从学生照片…」选一张底图，并框选本页题目。";
    }

    private void DeletePageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_page is null) return;
        if (_session.Plan.Pages.Count <= 1)
        {
            StatusText.Text = "至少保留一页。";
            return;
        }
        if (MessageBox.Show(this, $"删除「{_page.Display}」？\n该页的底图与题框都会移除（不影响其他页）。",
                "切割方案", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var victim = _page;
        _page = null;
        _session.Plan.Pages.Remove(victim);
        _session.Plan.Renumber();
        _onPlanChanged?.Invoke();   // 页数变了：二维码里的 pages 立即跟着变（不必等保存）
        ReloadPages(null);
        StatusText.Text = "已删除该页。";
    }

    private void PageNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingPage || _page is null) return;
        _page.Name = PageNameBox.Text.Trim();
    }

    /// <summary>离开页名输入框时刷新下拉显示（避免每敲一个字就刷新导致选中跳动）。</summary>
    private void PageNameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_page is null) return;
        _loadingPage = true;
        PageCombo.Items.Refresh();
        _loadingPage = false;
    }

    // ==================== 评分标准（本卷） ====================

    /// <summary>旧方案兼容：把题目引用的全局标准复制成本卷标准（连 Id 一起搬，绑定不丢）；全无引用则内置一套。</summary>
    private static void MigrateRubrics(ExamPlan plan)
    {
        if (plan.Rubrics.Count > 0) return;
        var ids = plan.AllQuestions.Select(q => q.RubricId).Where(s => s.Length > 0).Distinct().ToList();
        foreach (var id in ids)
        {
            var r = AppSettings.Rubrics.FirstOrDefault(x => x.Id == id);
            if (r != null && plan.Rubrics.All(x => x.Id != r.Id)) plan.Rubrics.Add(Clone(r, r.Id));
        }
        if (plan.Rubrics.Count == 0)
        {
            var seed = AppSettings.Rubrics.FirstOrDefault(r => r.Id == AppSettings.RubricId)
                       ?? AppSettings.Rubrics.FirstOrDefault();
            if (seed != null) plan.Rubrics.Add(Clone(seed, seed.Id));
        }
    }

    /// <summary>复制一套标准（id 为空则新生成，避免与本卷已有/全局 Id 冲突）。</summary>
    private static MarkingRubric Clone(MarkingRubric r, string? id = null) => new()
    {
        Id = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N")[..8] : id,
        Name = r.Name,
        Requirements = r.Requirements,
        Items = r.Items.Select(i => new RubricItem { Label = i.Label, Max = i.Max, Points = i.Points, Kind = i.Kind }).ToList(),
    };

    private void SyncPlanRubrics() => _session.Plan.Rubrics = _paperRubrics.ToList();

    private void PersistPlanRubrics()
    {
        SyncPlanRubrics();
        SmallExamStore.Save();
    }

    private void ManageRubricsButton_Click(object sender, RoutedEventArgs e)
    {
        new RubricWindow(this, _paperRubrics, PersistPlanRubrics, "本卷评分标准").ShowDialog();
        QuestionList.Items.Refresh();   // 名称等改动刷新到下拉
        UpdateSummary();
    }

    private void ImportGlobalRubricButton_Click(object sender, RoutedEventArgs e)
    {
        if (AppSettings.Rubrics.Count == 0)
        {
            StatusText.Text = "全局没有可导入的标准（先在「设置 → 评分标准管理」建一套）。";
            return;
        }
        var menu = new ContextMenu();
        foreach (var r in AppSettings.Rubrics)
        {
            var src = r;
            var mi = new MenuItem { Header = src.Name.Length > 0 ? src.Name : "(未命名)" };
            mi.Click += (_, _) =>
            {
                var copy = Clone(src);
                _paperRubrics.Add(copy);
                PersistPlanRubrics();
                QuestionList.Items.Refresh();
                StatusText.Text = $"已导入到本卷：{copy.Name}（{copy.Items.Count} 个得分点）。";
            };
            menu.Items.Add(mi);
        }
        menu.PlacementTarget = sender as UIElement;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // ==================== 参考答案（按题号套用） ====================

    /// <summary>数字部分（用于题号比对）。</summary>
    private static string Digits(string s) => new((s ?? "").Where(char.IsDigit).ToArray());

    /// <summary>
    /// 按题号从「本卷标准」里找参考答案条目：题号数字完全一致才算命中
    /// （这样 "18" 不会被 "18(1)" 命中），避免张冠李戴。
    /// <para>
    /// 同一题号在多套标准里都有时（导入过旧卷标准很常见），优先挑题型一致、答案不像串题的，
    /// 免得旧标准里的选择题答案盖住正确答案。
    /// </para>
    /// </summary>
    private RubricItem? KeyItemFor(ExamQuestion q, out MarkingRubric? owner)
    {
        owner = null;
        var key = Digits(q.No);
        if (key.Length == 0) return null;
        var hits = new List<(MarkingRubric Rubric, RubricItem Item)>();
        foreach (var r in _paperRubrics)
            foreach (var it in r.Items)
                if (Digits(it.Label) == key) hits.Add((r, it));
        if (hits.Count == 0) return null;

        var best = hits
            .OrderBy(h => h.Item.Kind == q.Kind ? 0 : 1)
            .ThenBy(h => QuestionKinds.IsAnswerKindMismatch(q.Kind, h.Item.Points) ? 1 : 0)
            .First();
        owner = best.Rubric;
        return best.Item;
    }

    /// <summary>
    /// 按题号从参考答案补全一题：满分 / 题型 / 答案 / 评分标准。
    /// 题号在参考答案里对不上就原样不动（返回 false），不会误改。
    /// </summary>
    private bool FillFromKey(ExamQuestion q)
    {
        var item = KeyItemFor(q, out var owner);
        if (item is null) return false;
        if (item.Max > 0) q.MaxScore = item.Max;
        if (item.Kind.Length > 0 && QuestionKinds.All.Contains(item.Kind)) q.Kind = item.Kind;
        if (item.Points.Trim().Length > 0) q.Answer = item.Points.Trim();
        if (owner is not null) q.RubricId = owner.Id;
        return true;
    }

    /// <summary>「按参考答案补全」：把本页题框按题号从导入的参考答案套上满分/题型/答案/评分标准。</summary>
    private void ApplyAnswerKeyButton_Click(object sender, RoutedEventArgs e)
    {
        SyncPlanRubrics();
        if (_questions.Count == 0) { StatusText.Text = "本页还没有题框，先框选题目。"; return; }
        var ok = 0;
        foreach (var q in _questions) if (FillFromKey(q)) ok++;
        if (ok == 0)
        {
            StatusText.Text = "没匹配上：本卷还没有参考答案，或题号对不上。"
                              + "可先「管理本卷标准…」→「导入…」选命题的 Word 参考答案（.docx）。";
            return;
        }
        QuestionList.Items.Refresh();
        RedrawBoxes();
        UpdateSummary();
        var bad = _questions
            .Where(x => QuestionKinds.IsAnswerKindMismatch(x.Kind, x.Answer))
            .Select(x => x.No)
            .ToList();
        StatusText.Text = $"已按参考答案补全 {ok} 题的满分/题型/答案/评分标准"
                          + (ok < _questions.Count ? $"（{_questions.Count - ok} 题题号未对上，未改动）" : "。")
                          + (bad.Count > 0
                              ? $" 注意：{string.Join("、", bad)} 题的参考答案只有一个选项字母，与题型不符（疑似串题），请核对后重新生成批改图。"
                              : "");
    }

    // ==================== 底图：载入 / 缩放 / 旋转 ====================

    /// <summary>「从学生照片…」：用本场次已上传的真实答卷照片作底图（推荐——真实照片的透视/光照与实拍一致，切割误差更小）。</summary>
    private void PickStudentPhotoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_page is null) return;

        var avail = _session.Papers
            .Select(p => (Paper: p, Abs: SmallExamStore.ToAbsolute(_session.Id, p.ImageFile)))
            .Where(x => File.Exists(x.Abs))
            .ToList();
        if (avail.Count == 0)
        {
            StatusText.Text = "本场次还没有已上传的学生照片。请先在手机上拍照上传，或改用「选择空白卷…」。";
            return;
        }

        // 当前页的照片排最前（页号一致 = 直接用这张切题最准），其余按页序、序号
        var ordered = avail
            .OrderBy(x => x.Paper.PageNo == _page.Index ? 0 : 1)
            .ThenBy(x => x.Paper.PageNo)
            .ThenBy(x => x.Paper.Seq)
            .ToList();

        var menu = new ContextMenu { MaxHeight = 420 };
        foreach (var (paper, abs) in ordered)
        {
            var target = paper;
            var path = abs;
            var who = target.WhoText.Length > 0 ? target.WhoText : $"第{target.Seq}份";
            var mi = new MenuItem
            {
                Header = $"{target.PageText} · {who}" + (target.PageNo == _page.Index ? "（本页）" : ""),
                ToolTip = target.ImageFile,
            };
            mi.Click += (_, _) => UseStudentPhoto(target, path);
            menu.Items.Add(mi);
        }
        menu.PlacementTarget = sender as UIElement;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>选用某份学生照片当底图；页号与当前编辑页不一致时先确认（拿错页的框切题会整体错位）。</summary>
    private void UseStudentPhoto(ReceivedPaper paper, string absPath)
    {
        if (_page is null) return;
        if (paper.PageNo != _page.Index &&
            MessageBox.Show(this,
                $"这张照片是「第{paper.PageNo}页」，当前正在编辑「第{_page.Index}页」。\n" +
                "用不同页的照片当底图会导致切题错位，仍要继续吗？",
                "切割方案", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        SetTemplateFromFile(absPath, paper.Quad);
    }

    private void PickImageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_page is null) return;
        var dlg = new OpenFileDialog
        {
            Filter = "图片|*.jpg;*.jpeg;*.png;*.bmp;*.webp|所有文件|*.*",
            InitialDirectory = SmallExamStore.PapersDir(_session.Id),   // 默认落在本场次答卷目录，便于顺手挑一张
        };
        if (dlg.ShowDialog(this) != true) return;
        SetTemplateFromFile(dlg.FileName);
    }

    /// <summary>
    /// 把一张图片文件设为当前页底图：先走「同一套纸张检测 + 摆正到 A4 基准」——
    /// 必须和学生照片同一坐标系，否则两套坐标错开题框必然切偏。
    /// 本身已是 A4 的图（手机 App 上传件 / A4 扫描件）直接使用；
    /// <b>带背景的原始照片若识别不到纸张，绝不静默采用</b>（否则切题会整体偏移并把桌面背景切进来）。
    /// </summary>
    /// <param name="userQuad">手机网页版手动框选的四角（格式与 /ingest 的 quad 相同），为空则自动检测。</param>
    private void SetTemplateFromFile(string sourcePath, string userQuad = "")
    {
        if (_page is null) return;
        string dest;
        var rectified = false;
        var alreadyA4 = false;
        try
        {
            var dir = Path.Combine(SmallExamStore.SessionDir(_session.Id), "plan");
            Directory.CreateDirectory(dir);
            var oldRel = _page.TemplateImage;

            string newRel;
            OpenCvSharp.Mat? src = null;
            OpenCvSharp.Mat? rect = null;
            try
            {
                try { src = OpenCvSharp.Cv2.ImRead(sourcePath, OpenCvSharp.ImreadModes.Color); }
                catch { /* 读不了就当未识别 */ }

                if (src is not null && !src.Empty())
                {
                    rect = SmallExamPaperDetect.Rectify(src, PlanBaseW, PlanBaseH, out var reason, userQuad);
                    alreadyA4 = rect is null && SmallExamPaperDetect.IsA4Layout(src);
                    if (rect is null && !alreadyA4)
                    {
                        var why = reason.Length > 0 ? reason : "未能识别试卷纸张";
                        var go = MessageBox.Show(this,
                            $"这张图片没能自动摆正到 A4：{why}\n\n" +
                            "直接拿它当底图会让切题坐标系错开 —— 题框会整体偏移，甚至把桌面背景切进去。\n" +
                            "建议换一张纸张四边完整、光线均匀的照片；手机网页版可以先点「调整」框好四角。\n\n" +
                            "仍要用它当底图吗？",
                            "切割方案", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK;
                        if (!go) { StatusText.Text = "已取消：底图未更换。"; return; }
                    }
                }

                if (rect is not null)
                {
                    dest = Path.Combine(dir, $"p{_page.Index}.jpg");
                    File.WriteAllBytes(dest, rect.ImEncode(".jpg",
                        new OpenCvSharp.ImageEncodingParam(OpenCvSharp.ImwriteFlags.JpegQuality, 92)));
                    newRel = $"plan/p{_page.Index}.jpg";
                    rectified = true;
                }
                else
                {
                    // 没识别出纸张、但 OpenCV 能解码：按解码后的方向（EXIF 已应用）另存一份规范化 JPEG。
                    // 不能直接 File.Copy 原图 —— WPF 预览不认 EXIF，会和切题时的像素方向差 90°/180°。
                    if (src is not null && !src.Empty())
                    {
                        dest = Path.Combine(dir, $"p{_page.Index}.jpg");
                        File.WriteAllBytes(dest, src.ImEncode(".jpg",
                            new OpenCvSharp.ImageEncodingParam(OpenCvSharp.ImwriteFlags.JpegQuality, 92)));
                        newRel = $"plan/p{_page.Index}.jpg";
                    }
                    else
                    {
                        var ext = Path.GetExtension(sourcePath);
                        if (ext.Length == 0) ext = ".jpg";
                        dest = Path.Combine(dir, $"p{_page.Index}{ext}");
                        File.Copy(sourcePath, dest, overwrite: true);
                        newRel = $"plan/p{_page.Index}{ext}";
                    }
                }
            }
            finally
            {
                rect?.Dispose();
                src?.Dispose();
            }

            if (oldRel.Length > 0 && !string.Equals(oldRel, newRel, StringComparison.OrdinalIgnoreCase))
                SmallExamStore.DeleteFile(_session.Id, oldRel);
            _page.TemplateImage = newRel;
            _page.FrameRotation = 0;   // 新底图当作「正确方向」，题框沿用原有归一化坐标
        }
        catch (Exception ex) { StatusText.Text = "载入底图失败：" + ex.Message; return; }

        LoadImage(dest);
        if (_bitmap is not null)
        {
            _page.BaseWidth = _bitmap.PixelWidth;
            _page.BaseHeight = _bitmap.PixelHeight;
            StatusText.Text = $"第{_page.Index}页底图已载入（{_bitmap.PixelWidth}×{_bitmap.PixelHeight}）"
                              + (rectified ? "，已自动摆正到 A4。"
                                  : alreadyA4 ? "，本身已是 A4 版式。"
                                  : "（非 A4，切题可能偏移）。")
                              + "拖拽画框即可逐题框选。";
        }
    }

    private void LoadImage(string path)
    {
        _cropMode = false;
        try
        {
            using var fs = File.OpenRead(path);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            _srcBitmap = bmp;
        }
        catch (Exception ex) { StatusText.Text = "读图失败：" + ex.Message; return; }

        _rotDeg = 0;
        RebuildDisplayBitmap();
        ComputeFit();
        _viewScale = _fitScale;
        ApplyDisplay();
    }

    /// <summary>按 _srcBitmap + _rotDeg 生成显示位图。</summary>
    private void RebuildDisplayBitmap()
    {
        if (_srcBitmap is null) { _bitmap = null; return; }
        if (_rotDeg % 360 == 0) { _bitmap = _srcBitmap; return; }
        var t = new TransformedBitmap(_srcBitmap, new RotateTransform(_rotDeg));
        t.Freeze();
        _bitmap = t;
    }

    private void ComputeFit()
    {
        if (_bitmap is null) { _fitScale = 1.0; return; }
        const double maxEdge = 640;
        var s = Math.Min(maxEdge / _bitmap.PixelWidth, maxEdge / _bitmap.PixelHeight);
        _fitScale = (s <= 0 || double.IsNaN(s) || double.IsInfinity(s)) ? 1.0 : s;
    }

    /// <summary>把当前缩放应用到画布尺寸并重画题框（归一化坐标不受影响）。</summary>
    private void ApplyDisplay()
    {
        if (_bitmap is null) return;
        _dispW = Math.Max(80, _bitmap.PixelWidth * _viewScale);
        _dispH = Math.Max(80, _bitmap.PixelHeight * _viewScale);
        Host.Width = _dispW;
        Host.Height = _dispH;
        PaperImage.Width = _dispW;
        PaperImage.Height = _dispH;
        PaperImage.Source = _bitmap;
        PaperInfo.Text = $"{_bitmap.PixelWidth}×{_bitmap.PixelHeight} · {_viewScale * 100:0}%";
        RedrawBoxes();
    }

    private void ZoomFitButton_Click(object sender, RoutedEventArgs e) => SetZoom(_fitScale);
    private void ZoomActualButton_Click(object sender, RoutedEventArgs e) => SetZoom(1.0);
    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => SetZoom(_viewScale * 1.25);
    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => SetZoom(_viewScale / 1.25);

    private void SetZoom(double scale)
    {
        if (_bitmap is null) { StatusText.Text = "请先选底图（推荐「从学生照片…」）。"; return; }
        if (scale < 0.05) scale = 0.05;
        if (scale > 8.0) scale = 8.0;
        _viewScale = scale;
        ApplyDisplay();
    }

    /// <summary>
    /// 滚轮（对齐主流图像软件）：普通滚轮 = 上下平移（交给 ScrollViewer）；
    /// Shift+滚轮 = 左右平移；Ctrl+滚轮 = 以光标为中心缩放（保持光标下的图像点不动）。
    /// </summary>
    private void PaperScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_bitmap is null) return;
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (shift && !ctrl)
        {
            e.Handled = true;
            PaperScroll.ScrollToHorizontalOffset(PaperScroll.HorizontalOffset - e.Delta);
            return;
        }
        if (!ctrl) return;   // 普通滚轮：不处理，交给 ScrollViewer 上下滚动

        e.Handled = true;
        var pos = e.GetPosition(PaperScroll);
        var old = _viewScale;
        var factor = e.Delta > 0 ? 1.15 : 1 / 1.15;
        var ns = Math.Clamp(old * factor, 0.05, 8.0);
        if (Math.Abs(ns - old) < 1e-9) return;

        var imgX = (PaperScroll.HorizontalOffset + pos.X) / old;   // 光标下的图像坐标
        var imgY = (PaperScroll.VerticalOffset + pos.Y) / old;
        _viewScale = ns;
        ApplyDisplay();
        PaperScroll.UpdateLayout();
        PaperScroll.ScrollToHorizontalOffset(imgX * ns - pos.X);
        PaperScroll.ScrollToVerticalOffset(imgY * ns - pos.Y);
    }

    /// <summary>开始平移（中键 / 空格+左键共用）。</summary>
    private void StartPan(Point posInScroll)
    {
        _panning = true;
        _panStart = posInScroll;
        _panOffX = PaperScroll.HorizontalOffset;
        _panOffY = PaperScroll.VerticalOffset;
        PaperScroll.CaptureMouse();
        Host.Cursor = Cursors.Hand;
    }

    /// <summary>按住鼠标中键拖动画面（平移）。</summary>
    private void PaperScroll_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        StartPan(e.GetPosition(PaperScroll));
        e.Handled = true;
    }

    private void PaperScroll_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning) return;
        var p = e.GetPosition(PaperScroll);
        PaperScroll.ScrollToHorizontalOffset(_panOffX - (p.X - _panStart.X));
        PaperScroll.ScrollToVerticalOffset(_panOffY - (p.Y - _panStart.Y));
        e.Handled = true;
    }

    private void PaperScroll_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_panning) return;
        _panning = false;
        PaperScroll.ReleaseMouseCapture();
        Host.Cursor = _spaceDown ? Cursors.Hand : Cursors.Cross;
        e.Handled = true;
    }

    private void RotateLeftButton_Click(object sender, RoutedEventArgs e) => Rotate(-90);
    private void RotateRightButton_Click(object sender, RoutedEventArgs e) => Rotate(90);

    /// <summary>
    /// 把视角转回底图记录的「正确方向」：只影响显示，不改底图文件、不改题框。
    /// 这样老师即便拿到的是一张角度不对的照片，转正后题框（以及从共享方案继承的位置）也原地不动。
    /// </summary>
    private void ApplyFrameRotation()
    {
        if (_page is null) return;
        _rotDeg = Norm(-_page.FrameRotation);
        if (_srcBitmap is null) return;
        RebuildDisplayBitmap();
        ComputeFit();
        _viewScale = _fitScale;
        ApplyDisplay();
    }

    private static int Norm(int deg) => ((deg % 360) + 360) % 360;

    /// <summary>
    /// 旋转<b>视角</b>（不旋转题框，也不改写底图文件）：
    /// 题框坐标永远按卷面文字朝上的正确方向保存，共享出去的位置因此不会跟着转。
    /// 切题时会按 <see cref="ExamPage.FrameRotation"/> 把底图与答卷一起转回正确方向。
    /// </summary>
    private void Rotate(int delta)
    {
        if (_srcBitmap is null) { StatusText.Text = "请先选底图（推荐「从学生照片…」）。"; return; }
        if (_page is null) return;
        _cropMode = false;
        _rotDeg = Norm(_rotDeg + delta);          // 显示旋转
        _page.FrameRotation = Norm(-_rotDeg);     // 底图相对正确方向的角度
        FrameRotationChanged = true;
        RebuildDisplayBitmap();
        ComputeFit();
        _viewScale = _fitScale;
        ApplyDisplay();
        UpdateSummary();
        StatusText.Text = $"视角已旋转 90°（{(delta > 0 ? "顺时针" : "逆时针")}）。"
                          + "题框位置不变、共享出去的位置也不受影响；保存方案后会把已收答卷按正确方向自动重切。";
    }

    /// <summary>把当前显示的画面（裁剪后的底图）写回该页的模板文件；扩展名不变（webp 等 WPF 不能编码则转 png）。</summary>
    private void SaveTemplate()
    {
        if (_bitmap is null || _page is null) return;
        try
        {
            var dir = Path.Combine(SmallExamStore.SessionDir(_session.Id), "plan");
            Directory.CreateDirectory(dir);
            var oldRel = _page.TemplateImage;
            var baseName = oldRel.Length > 0 ? Path.GetFileNameWithoutExtension(oldRel) : $"p{_page.Index}";
            var lc = Path.GetExtension(oldRel).ToLowerInvariant();
            if (lc is not (".jpg" or ".jpeg" or ".png" or ".bmp")) lc = ".png";
            if (lc == ".jpeg") lc = ".jpg";
            var fileName = baseName + lc;
            var abs = Path.Combine(dir, fileName);

            BitmapEncoder enc = lc switch
            {
                ".png" => new PngBitmapEncoder(),
                ".bmp" => new BmpBitmapEncoder(),
                _ => new JpegBitmapEncoder { QualityLevel = 92 },
            };
            enc.Frames.Add(BitmapFrame.Create(_bitmap));
            using (var fs = File.Create(abs)) enc.Save(fs);

            var newRel = "plan/" + fileName;
            if (oldRel.Length > 0 && !string.Equals(oldRel, newRel, StringComparison.OrdinalIgnoreCase))
                SmallExamStore.DeleteFile(_session.Id, oldRel);
            _page.TemplateImage = newRel;
        }
        catch (Exception ex) { StatusText.Text = "保存底图失败：" + ex.Message; }
    }

    // ==================== 框选 ====================

    private void Host_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_bitmap is null) { StatusText.Text = "请先选底图（推荐「从学生照片…」）。"; return; }
        Host.Focus();
        var p = e.GetPosition(Host);

        // 0) 空格按住 → 平移画面（PS/Figma 惯例）
        if (_spaceDown) { StartPan(e.GetPosition(PaperScroll)); e.Handled = true; return; }

        // 裁剪模式：拖出「要保留」的矩形区域
        if (_cropMode)
        {
            _dragMode = 4;
            _dragStartPt = p;
            _temp = new Rectangle
            {
                Stroke = CropStroke,
                StrokeThickness = 2,
                StrokeDashArray = [4, 3],
                Fill = CropFill,
            };
            Canvas.SetLeft(_temp, p.X);
            Canvas.SetTop(_temp, p.Y);
            _temp.Width = 0;
            _temp.Height = 0;
            Host.Children.Add(_temp);
            Host.CaptureMouse();
            return;
        }

        // 考试信息区：拖出一个页眉区域（只对第1页生效）
        if (_infoMode)
        {
            _dragMode = 5;
            _dragStartPt = p;
            _temp = new Rectangle
            {
                Stroke = InfoStroke,
                StrokeThickness = 2,
                StrokeDashArray = [4, 3],
                Fill = InfoFill,
            };
            Canvas.SetLeft(_temp, p.X);
            Canvas.SetTop(_temp, p.Y);
            _temp.Width = 0;
            _temp.Height = 0;
            Host.Children.Add(_temp);
            Host.CaptureMouse();
            return;
        }

        // 双击空白 → 适应窗口 / 100% 切换
        if (e.ClickCount == 2 && HitBox(p) is null)
        {
            SetZoom(_viewScale > _fitScale * 1.001 ? _fitScale : 1.0);
            return;
        }

        // 1) 命中手柄 → 缩放选中框
        foreach (var (rect, kind) in _handles)
            if (HitRect(rect, p))
            {
                _dragMode = 3;
                _resizeKind = kind;
                _dragOrig = _selected is null ? new double[0] : (double[])_selected.Bbox.Clone();
                Host.CaptureMouse();
                return;
            }

        // 2) 命中已有框 → 选中并拖动移动
        var hit = HitBox(p);
        if (hit is not null)
        {
            _selected = hit;
            _dragMode = 2;
            _dragOrig = (double[])hit.Bbox.Clone();
            _dragStartPt = p;
            RedrawBoxes();
            UpdateSummary();
            Host.CaptureMouse();
            return;
        }

        // 3) 空白处 → 新建框（并取消选中）
        _selected = null;
        _dragMode = 1;
        _dragStartPt = p;
        _temp = new Rectangle
        {
            Stroke = TempStroke,
            StrokeThickness = 2,
            StrokeDashArray = [4, 3],
            Fill = BoxFill,
        };
        Canvas.SetLeft(_temp, p.X);
        Canvas.SetTop(_temp, p.Y);
        _temp.Width = 0;
        _temp.Height = 0;
        Host.Children.Add(_temp);
        Host.CaptureMouse();
    }

    private void Host_MouseMove(object sender, MouseEventArgs e)
    {
        if (_panning) return;
        var p = e.GetPosition(Host);

        if ((_dragMode == 1 || _dragMode == 4 || _dragMode == 5) && _temp is not null)
        {
            var x = Math.Min(_dragStartPt.X, p.X);
            var y = Math.Min(_dragStartPt.Y, p.Y);
            Canvas.SetLeft(_temp, x);
            Canvas.SetTop(_temp, y);
            _temp.Width = Math.Abs(p.X - _dragStartPt.X);
            _temp.Height = Math.Abs(p.Y - _dragStartPt.Y);
            return;
        }
        if (_dragMode == 2 && _selected is not null)
        {
            var dx = (p.X - _dragStartPt.X) / _dispW;
            var dy = (p.Y - _dragStartPt.Y) / _dispH;
            _selected.Bbox = MoveBbox(_dragOrig, dx, dy);
            RedrawBoxes();
            return;
        }
        if (_dragMode == 3 && _selected is not null)
        {
            _selected.Bbox = ResizeBbox(_dragOrig, _resizeKind, Clamp01(p.X / _dispW), Clamp01(p.Y / _dispH));
            RedrawBoxes();
            return;
        }
        UpdateCursor(p);
    }

    private void Host_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var mode = _dragMode;
        _dragMode = 0;
        Host.ReleaseMouseCapture();
        if (mode == 4)
        {
            // 裁剪：把框内区域保留下来
            if (_temp is null) return;
            var cx = Canvas.GetLeft(_temp);
            var cy = Canvas.GetTop(_temp);
            var cw = _temp.Width;
            var ch = _temp.Height;
            Host.Children.Remove(_temp);
            _temp = null;
            _cropMode = false;
            Host.Cursor = Cursors.Cross;
            if (cw < 10 || ch < 10) { StatusText.Text = "裁剪区域太小，已取消。"; return; }
            CropToRect(Clamp01(cx / _dispW), Clamp01(cy / _dispH),
                       Clamp01((cx + cw) / _dispW), Clamp01((cy + ch) / _dispH));
            return;
        }
        if (mode == 5)
        {
            if (_temp is null || _page is null) return;
            var ix = Canvas.GetLeft(_temp);
            var iy = Canvas.GetTop(_temp);
            var iw = _temp.Width;
            var ih = _temp.Height;
            Host.Children.Remove(_temp);
            _temp = null;
            _infoMode = false;
            Host.Cursor = Cursors.Arrow;
            if (iw < 10 || ih < 10) { StatusText.Text = "信息区太小，已取消。"; return; }
            _page.InfoBox =
            [
                Clamp01(ix / _dispW), Clamp01(iy / _dispH),
                Clamp01((ix + iw) / _dispW), Clamp01((iy + ih) / _dispH),
            ];
            RedrawBoxes();
            SmallExamStore.Save();
            StatusText.Text = $"已设置「考试信息区」（第{_page.Index}页）：上传第1页后会自动识别班级/姓名/学号。";
            return;
        }
        if (mode == 1)
        {
            if (_temp is null) return;
            var x = Canvas.GetLeft(_temp);
            var y = Canvas.GetTop(_temp);
            var w = _temp.Width;
            var h = _temp.Height;
            Host.Children.Remove(_temp);
            _temp = null;
            if (w < 10 || h < 10) return;   // 太小的框视为误触
            // 新框继承上一题的题型/满分（连续同类题时不必反复设置）
            var last = _questions.LastOrDefault();
            var q = new ExamQuestion
            {
                No = NextQuestionNo(),
                Kind = last?.Kind ?? QuestionKinds.Solve,
                MaxScore = last?.MaxScore ?? 0,
                Bbox =
                [
                    Clamp01(x / _dispW), Clamp01(y / _dispH),
                    Clamp01((x + w) / _dispW), Clamp01((y + h) / _dispH),
                ],
            };
            _questions.Add(q);
            FillFromKey(q);   // 有参考答案就按题号自动带出满分/题型/答案/评分标准
            _selected = q;
            RedrawBoxes();
            UpdateSummary();
            return;
        }
        if (mode is 2 or 3)
        {
            RedrawBoxes();
            UpdateSummary();
        }
    }

    private void Host_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _cropMode)
        {
            _cropMode = false;
            if (_temp is not null) { Host.Children.Remove(_temp); _temp = null; }
            Host.Cursor = Cursors.Cross;
            StatusText.Text = "已取消裁剪。";
            e.Handled = true;
            return;
        }
        if (_selected is null) return;
        if (e.Key == Key.Delete)
        {
            _questions.Remove(_selected);
            _selected = null;
            RedrawBoxes();
            UpdateSummary();
            e.Handled = true;
            return;
        }
        var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
        var dx = step / _dispW;
        var dy = step / _dispH;
        double[] b;
        switch (e.Key)
        {
            case Key.Left: b = MoveBbox(_selected.Bbox, -dx, 0); break;
            case Key.Right: b = MoveBbox(_selected.Bbox, dx, 0); break;
            case Key.Up: b = MoveBbox(_selected.Bbox, 0, -dy); break;
            case Key.Down: b = MoveBbox(_selected.Bbox, 0, dy); break;
            default: return;
        }
        _selected.Bbox = b;
        RedrawBoxes();
        e.Handled = true;
    }

    /// <summary>整体平移（dx/dy 为归一化增量），保持尺寸并在边界内截停。</summary>
    private static double[] MoveBbox(double[] src, double dx, double dy)
    {
        var w = src[2] - src[0];
        var h = src[3] - src[1];
        var x1 = Math.Clamp(src[0] + dx, 0, 1 - w);
        var y1 = Math.Clamp(src[1] + dy, 0, 1 - h);
        return [x1, y1, x1 + w, y1 + h];
    }

    /// <summary>按手柄（0=NW,1=N,2=NE,3=E,4=SE,5=S,6=SW,7=W）调整矩形边。</summary>
    private static double[] ResizeBbox(double[] src, int kind, double nx, double ny)
    {
        var b = (double[])src.Clone();
        const double min = MinBoxNorm;
        switch (kind)
        {
            case 0: b[0] = Math.Min(nx, b[2] - min); b[1] = Math.Min(ny, b[3] - min); break;
            case 1: b[1] = Math.Min(ny, b[3] - min); break;
            case 2: b[2] = Math.Max(nx, b[0] + min); b[1] = Math.Min(ny, b[3] - min); break;
            case 3: b[2] = Math.Max(nx, b[0] + min); break;
            case 4: b[2] = Math.Max(nx, b[0] + min); b[3] = Math.Max(ny, b[1] + min); break;
            case 5: b[3] = Math.Max(ny, b[1] + min); break;
            case 6: b[0] = Math.Min(nx, b[2] - min); b[3] = Math.Max(ny, b[1] + min); break;
            case 7: b[0] = Math.Min(nx, b[2] - min); break;
        }
        return [Clamp01(b[0]), Clamp01(b[1]), Clamp01(b[2]), Clamp01(b[3])];
    }

    /// <summary>
    /// 新题号：按<b>整份试卷</b>已有题号递增（所有页的最大题号 + 1），保证全局唯一且连续。
    /// 以前只用本页最大 + 1，第 2 页会从 1 重新开始、与第 1 页重复；题号可随时在右侧列表里手改。
    /// </summary>
    private string NextQuestionNo()
    {
        var max = 0;
        foreach (var page in _session.Plan.Pages)
        {
            // 当前页以编辑中的工作集为准（页对象里可能还是切换页之前的旧列表）
            IEnumerable<ExamQuestion> qs = ReferenceEquals(page, _page) ? _questions : page.Questions;
            foreach (var q in qs)
                if (int.TryParse(q.No.Trim(), out var n) && n > max) max = n;
        }
        return (max + 1).ToString();
    }

    /// <summary>画布坐标命中的题框（后画在上层，倒序优先）。</summary>
    private ExamQuestion? HitBox(Point p)
    {
        for (var i = _questions.Count - 1; i >= 0; i--)
        {
            var b = _questions[i].Bbox;
            if (p.X >= b[0] * _dispW && p.X <= b[2] * _dispW &&
                p.Y >= b[1] * _dispH && p.Y <= b[3] * _dispH) return _questions[i];
        }
        return null;
    }

    private static bool HitRect(Rectangle r, Point p)
    {
        var x = Canvas.GetLeft(r);
        var y = Canvas.GetTop(r);
        var slop = 4.0;   // 放大命中热区，手柄/边框更好点
        return p.X >= x - slop && p.X <= x + r.Width + slop &&
               p.Y >= y - slop && p.Y <= y + r.Height + slop;
    }

    private void UpdateCursor(Point p)
    {
        if (_spaceDown) { Host.Cursor = Cursors.Hand; return; }
        if (_cropMode) { Host.Cursor = Cursors.Cross; return; }
        foreach (var (rect, kind) in _handles)
            if (HitRect(rect, p)) { Host.Cursor = CursorFor(kind); return; }
        Host.Cursor = HitBox(p) is not null ? Cursors.SizeAll : Cursors.Cross;
    }

    private static Cursor CursorFor(int kind) => kind switch
    {
        0 or 4 => Cursors.SizeNWSE,
        2 or 6 => Cursors.SizeNESW,
        1 or 5 => Cursors.SizeNS,
        _ => Cursors.SizeWE,
    };

    private void Host_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition(Host);
        // 命中已画的框（后画的在上层，倒序命中优先）
        var hit = Host.Children.OfType<Rectangle>()
            .Where(r => r.Tag is ExamQuestion)
            .Reverse()
            .FirstOrDefault(r =>
                p.X >= Canvas.GetLeft(r) && p.X <= Canvas.GetLeft(r) + r.Width &&
                p.Y >= Canvas.GetTop(r) && p.Y <= Canvas.GetTop(r) + r.Height);
        if (hit?.Tag is ExamQuestion q)
        {
            _questions.Remove(q);
            if (ReferenceEquals(_selected, q)) _selected = null;
            RedrawBoxes();
            UpdateSummary();
        }
    }

    private void RemoveQuestion_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ExamQuestion q)
        {
            _questions.Remove(q);
            if (ReferenceEquals(_selected, q)) _selected = null;
            RedrawBoxes();
            UpdateSummary();
        }
    }

    private void UndoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_questions.Count == 0) return;
        _questions.RemoveAt(_questions.Count - 1);
        RedrawBoxes();
        UpdateSummary();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_questions.Count == 0) return;
        if (MessageBox.Show(this, "清空全部题目框？", "切割方案", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _questions.Clear();
        RedrawBoxes();
        UpdateSummary();
    }

    private void InfoBoxButton_Click(object sender, RoutedEventArgs e)
    {
        if (_page is null) return;
        if (_page.Index != 1)
        {
            StatusText.Text = "考试信息区只对第 1 页生效：请先切到第 1 页再框选。";
            return;
        }
        _infoMode = true;
        Host.Cursor = Cursors.Cross;
        StatusText.Text = "请在第 1 页页眉拖出一个矩形，框住「班级 / 姓名 / 学号」所在区域。";
    }

    private void ClearInfoBoxButton_Click(object sender, RoutedEventArgs e)
    {
        if (_page is null) return;
        _page.InfoBox = [];
        RedrawBoxes();
        SmallExamStore.Save();
        StatusText.Text = "已清除本页的考试信息区。";
    }

    /// <summary>重画所有题目框（保留底图，移除旧的框再按归一化坐标重建）；选中框高亮并画手柄。</summary>
    private void RedrawBoxes()
    {
        foreach (var r in Host.Children.OfType<Rectangle>().ToList())
            Host.Children.Remove(r);
        foreach (var t in Host.Children.OfType<TextBlock>().ToList())
            Host.Children.Remove(t);
        _handles.Clear();
        if (_bitmap is null) return;
        var i = 1;
        foreach (var q in _questions)
        {
            var b = q.Bbox;
            var sel = ReferenceEquals(q, _selected);
            var rect = new Rectangle
            {
                Stroke = sel ? SelStroke : BoxStroke,
                StrokeThickness = sel ? 2.5 : 2,
                Fill = BoxFill,
                Tag = q,
            };
            Canvas.SetLeft(rect, b[0] * _dispW);
            Canvas.SetTop(rect, b[1] * _dispH);
            rect.Width = Math.Max(1, (b[2] - b[0]) * _dispW);
            rect.Height = Math.Max(1, (b[3] - b[1]) * _dispH);
            Host.Children.Add(rect);

            var tb = new TextBlock
            {
                Text = $"{(q.No.Length > 0 ? q.No : i.ToString())}",
                Foreground = Brushes.White,
                Background = sel ? SelStroke : BoxStroke,
                FontSize = 11,
                Padding = new Thickness(3, 0, 3, 0),
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(tb, b[0] * _dispW);
            Canvas.SetTop(tb, Math.Max(0, b[1] * _dispH - 15));
            tb.Tag = q;
            Host.Children.Add(tb);
            i++;
        }
        // 考试信息区：橙色虚线框 + 标签，只画不响应鼠标（避免挡住题框操作）
        if (_page is { HasInfoBox: true } && _page.Index == 1)
        {
            var b = _page.InfoBox;
            var info = new Rectangle
            {
                Stroke = InfoStroke,
                StrokeThickness = 2,
                StrokeDashArray = [5, 3],
                Fill = InfoFill,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(info, b[0] * _dispW);
            Canvas.SetTop(info, b[1] * _dispH);
            info.Width = Math.Max(1, (b[2] - b[0]) * _dispW);
            info.Height = Math.Max(1, (b[3] - b[1]) * _dispH);
            Host.Children.Add(info);

            var label = new TextBlock
            {
                Text = "考试信息",
                Foreground = Brushes.White,
                Background = InfoStroke,
                FontSize = 11,
                Padding = new Thickness(4, 0, 4, 0),
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(label, b[0] * _dispW);
            Canvas.SetTop(label, Math.Max(0, b[1] * _dispH - 16));
            Host.Children.Add(label);
        }

        if (_selected is not null) DrawHandles(_selected.Bbox);
    }

    /// <summary>为选中框画 8 个缩放手柄（角 4 + 边中 4）。</summary>
    private void DrawHandles(double[] b)
    {
        var x1 = b[0] * _dispW; var y1 = b[1] * _dispH;
        var x2 = b[2] * _dispW; var y2 = b[3] * _dispH;
        var cx = (x1 + x2) / 2; var cy = (y1 + y2) / 2;
        (int Kind, double X, double Y)[] pts =
        [
            (0, x1, y1), (1, cx, y1), (2, x2, y1), (3, x2, cy),
            (4, x2, y2), (5, cx, y2), (6, x1, y2), (7, x1, cy),
        ];
        foreach (var (kind, x, y) in pts)
        {
            var h = new Rectangle
            {
                Width = HandleSize, Height = HandleSize,
                Fill = Brushes.White, Stroke = SelStroke, StrokeThickness = 1,
                Cursor = CursorFor(kind), Tag = kind,
            };
            Canvas.SetLeft(h, x - HandleSize / 2);
            Canvas.SetTop(h, y - HandleSize / 2);
            Host.Children.Add(h);
            _handles.Add((h, kind));
        }
    }

    // ==================== 裁剪底图 ====================

    private void CropButton_Click(object sender, RoutedEventArgs e)
    {
        if (_bitmap is null) { StatusText.Text = "请先选底图（推荐「从学生照片…」）。"; return; }
        _cropMode = true;
        _selected = null;
        RedrawBoxes();
        Host.Focus();
        Host.Cursor = Cursors.Cross;
        StatusText.Text = "裁剪：在图上拖出要【保留】的区域（Esc 取消）。";
    }

    /// <summary>把底图裁到给定归一化区域（n = 要保留的范围），并同步换算已有题框的归一化坐标。</summary>
    private void CropToRect(double nx1, double ny1, double nx2, double ny2)
    {
        if (_bitmap is null || _page is null) return;
        var pw = _bitmap.PixelWidth;
        var ph = _bitmap.PixelHeight;
        var x = Math.Clamp((int)Math.Round(nx1 * pw), 0, pw - 1);
        var y = Math.Clamp((int)Math.Round(ny1 * ph), 0, ph - 1);
        var w = Math.Clamp((int)Math.Round((nx2 - nx1) * pw), 1, pw - x);
        var h = Math.Clamp((int)Math.Round((ny2 - ny1) * ph), 1, ph - y);
        if (w < 20 || h < 20) { StatusText.Text = "裁剪区域太小，已取消。"; return; }

        var cropped = new CroppedBitmap(_bitmap, new Int32Rect(x, y, w, h));
        cropped.Freeze();

        // 题框坐标换算：老图归一化 → 裁剪区内的新归一化（不做这一步题框会整体错位）
        foreach (var q in _questions) q.Bbox = RemapBox(q.Bbox, nx1, ny1, nx2, ny2);

        _srcBitmap = cropped;
        _rotDeg = 0;
        _bitmap = cropped;
        SaveTemplate();

        _page.FrameRotation = 0;   // 裁剪后写回的就是当前（正确方向）画面
        _page.BaseWidth = cropped.PixelWidth;
        _page.BaseHeight = cropped.PixelHeight;
        ComputeFit();
        _viewScale = _fitScale;
        ApplyDisplay();
        RedrawBoxes();
        UpdateSummary();
        StatusText.Text = $"已裁剪底图 → {cropped.PixelWidth}×{cropped.PixelHeight}，题框坐标已同步换算。";
    }

    /// <summary>把归一化矩形从「原图」换算到裁剪区（x1,y1,x2,y2 为保留区，归一化）。</summary>
    private static double[] RemapBox(double[] b, double x1, double y1, double x2, double y2)
    {
        var sx = x2 - x1 <= 1e-6 ? 1 : x2 - x1;
        var sy = y2 - y1 <= 1e-6 ? 1 : y2 - y1;
        return
        [
            Clamp01((b[0] - x1) / sx), Clamp01((b[1] - y1) / sy),
            Clamp01((b[2] - x1) / sx), Clamp01((b[3] - y1) / sy),
        ];
    }

    // ==================== 分值模板 ====================

    private void ToggleTemplateButton_Click(object sender, RoutedEventArgs e)
        => TemplatePanel.Visibility = TemplatePanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>按模板（题型:满分x题数，逗号分隔）顺序套用到本页题框。</summary>
    private void ApplyTemplateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_questions.Count == 0) { StatusText.Text = "本页还没有题框，先框选题目。"; return; }
        if (!TryParseScoreTemplate(TemplateBox.Text, out var segs, out var err)) { StatusText.Text = err; return; }
        var idx = 0;
        var applied = 0;
        foreach (var (kind, max, count) in segs)
            for (var i = 0; i < count && idx < _questions.Count; i++, idx++)
            {
                _questions[idx].Kind = kind;
                _questions[idx].MaxScore = max;
                applied++;
            }
        QuestionList.Items.Refresh();
        RedrawBoxes();
        UpdateSummary();
        StatusText.Text = $"已按模板设置 {applied} 题"
                          + (idx < _questions.Count ? $"（余 {_questions.Count - idx} 题未动）" : "。");
    }

    /// <summary>解析「题型:满分x题数」模板（逗号/分号分隔；题数省略按 1 计）。</summary>
    private static bool TryParseScoreTemplate(string spec, out List<(string Kind, int Max, int Count)> segs, out string error)
    {
        segs = [];
        error = "";
        if (string.IsNullOrWhiteSpace(spec)) { error = "请填模板，如：选择:3x10, 填空:2x5, 解答:6x5"; return false; }
        foreach (var raw in spec.Split([',', '，', ';', '；', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var s = raw.Trim();
            if (s.Length == 0) continue;
            var m = Regex.Match(s, @"^(?<kind>[^:：]+)[:：]\s*(?<max>\d+)\s*(?:[x×*]\s*(?<n>\d+))?$");
            if (!m.Success) { error = $"看不懂这一段：{s}（应形如 选择:3x10）"; return false; }
            var kind = m.Groups["kind"].Value.Trim();
            if (!QuestionKinds.All.Contains(kind)) { error = $"未知题型「{kind}」，可用：{string.Join("/", QuestionKinds.All)}"; return false; }
            var max = int.Parse(m.Groups["max"].Value);
            var n = m.Groups["n"].Success ? int.Parse(m.Groups["n"].Value) : 1;
            if (n <= 0) n = 1;
            segs.Add((kind, max, n));
        }
        if (segs.Count == 0) { error = "模板为空。"; return false; }
        return true;
    }

    // ==================== 键盘（空格平移 / Ctrl+0·1） ====================

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (ctrl && e.Key is Key.D0 or Key.NumPad0) { SetZoom(_fitScale); e.Handled = true; return; }
        if (ctrl && e.Key is Key.D1 or Key.NumPad1) { SetZoom(1.0); e.Handled = true; return; }
        if (e.Key == Key.Space && !IsTypingTarget())
        {
            _spaceDown = true;
            if (!_panning) Host.Cursor = Cursors.Hand;
            e.Handled = true;   // 阻止空格滚动页面/触发按钮
        }
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space) return;
        _spaceDown = false;
        if (!_panning) Host.Cursor = Cursors.Cross;
        e.Handled = true;
    }

    /// <summary>焦点是否在会「吃掉」空格的控件里（此时空格应正常输入/触发，不做平移）。</summary>
    private static bool IsTypingTarget()
    {
        var f = Keyboard.FocusedElement;
        return f is System.Windows.Controls.Primitives.TextBoxBase
            or ComboBox
            or System.Windows.Controls.Primitives.ButtonBase;
    }

    // ==================== 汇总 / 对账 ====================

    private void UpdateSummary()
    {
        CommitPage();
        var pageTotal = _questions.Sum(q => q.MaxScore);
        var all = _session.Plan.AllQuestions.ToList();
        var allScore = all.Sum(q => q.MaxScore);
        var mismatch = CountMismatches();
        ReconcileButton.IsEnabled = mismatch > 0;
        Summary.Text = $"本页 {_questions.Count} 题（{pageTotal} 分） · 合计 {all.Count} 题（{allScore} 分） / {_session.Plan.PageCount} 页"
                       + (mismatch > 0 ? $"（本页 {mismatch} 题满分与标准不一致）" : "");
    }

    /// <summary>统计"满分与所绑标准（按题号切片）得分点合计不一致"的题数。</summary>
    private int CountMismatches()
    {
        SyncPlanRubrics();
        var n = 0;
        foreach (var q in _questions)
        {
            if (q.IsObjective) continue;   // 客观题不挂标准，满分自定
            var eff = SmallExamGrader.EffectiveRubric(_session.Plan, q);
            if (eff is null || eff.Items.Count == 0) continue;
            var sum = eff.Items.Sum(i => i.Max);
            if (sum > 0 && q.MaxScore != sum) n++;
        }
        return n;
    }

    private void ReconcileButton_Click(object sender, RoutedEventArgs e)
    {
        SyncPlanRubrics();
        var changed = 0;
        foreach (var q in _questions)
        {
            if (q.IsObjective) continue;
            var eff = SmallExamGrader.EffectiveRubric(_session.Plan, q);
            if (eff is null || eff.Items.Count == 0) continue;
            var sum = eff.Items.Sum(i => i.Max);
            if (sum > 0 && q.MaxScore != sum) { q.MaxScore = sum; changed++; }
        }
        QuestionList.Items.Refresh();
        UpdateSummary();
        StatusText.Text = changed > 0 ? $"已按标准对齐 {changed} 题的满分。" : "所有题满分已与标准一致。";
    }

    // ==================== 保存 / 窗口 ====================

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        CommitPage();
        _session.Plan.Renumber();
        if (_session.Plan.AllQuestions.ToList().Count == 0)
        {
            StatusText.Text = "请至少在一页上框选一道题。";
            return;
        }
        var noImg = _session.Plan.Pages.Where(p => p.TemplateImage.Length == 0).ToList();
        if (noImg.Count > 0 &&
            MessageBox.Show(this,
                $"有 {noImg.Count} 页还没选底图（{string.Join("、", noImg.Select(p => p.Display))}）。\n" +
                "这些页收到照片时无法切题，仍要保存吗？",
                "切割方案", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;

        SyncPlanRubrics();
        SmallExamStore.Save();
        DialogResult = true;
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxRestoreButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>同步最大化/还原按钮图标：点按钮、双击标题栏、贴边吸附最大化都会走到这里。</summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (MaxRestoreButton is null) return;   // 构造早期可能尚未初始化
        var max = WindowState == WindowState.Maximized;
        MaxRestoreButton.Content = max ? "\uE923" : "\uE922";
        MaxRestoreButton.ToolTip = max ? "还原" : "最大化";
    }

    private static double Clamp01(double v) => v < 0 ? 0 : v > 1 ? 1 : v;
}
