using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace Nova.Browser;

/// <summary>题型常量与可选列表。</summary>
public static class QuestionKinds
{
    public const string Choice = "选择";
    public const string Fill = "填空";
    public const string Judge = "判断";
    public const string Solve = "解答";

    /// <summary>下拉可选项（顺序即展示顺序）。</summary>
    public static readonly string[] All = [Choice, Fill, Judge, Solve];

    /// <summary>是否客观题（选择/填空/判断）：只需参考答案，答对满分、答错 0 分。</summary>
    public static bool IsObjective(string kind) => kind is Choice or Fill or Judge;

    /// <summary>答案是不是只有选择题选项（如 B / AC / BD）。</summary>
    public static bool IsChoiceLetterAnswer(string? answer)
    {
        var s = (answer ?? "").Replace("【答案】", "").Trim();
        return s.Length is >= 1 and <= 4 && s.All(c => (c is >= 'A' and <= 'H') || (c is >= 'a' and <= 'h'));
    }

    /// <summary>
    /// 解答/计算题却只存了一个选项字母：多半是导入参考答案时把选择题答案串到了这道题，
    /// 批改图上要标出来提醒老师核对，不能当成正确答案给家长看。
    /// </summary>
    public static bool IsAnswerKindMismatch(string kind, string? answer) =>
        kind == Solve && IsChoiceLetterAnswer(answer);
}

/// <summary>
/// 小考线：切割方案里的一道题（一题一框）。
/// bbox 一律归一化存储（[0,1]，原点左上），与图像分辨率解耦。
/// 支持属性通知：题型切换时可即时隐藏/显示「答案/评分标准」输入项。
/// </summary>
public sealed class ExamQuestion : System.ComponentModel.INotifyPropertyChanged
{
    /// <summary>稳定标识（判分/导出按它对齐）。</summary>
    public string Qid { get; set; } = Guid.NewGuid().ToString("N")[..8];

    private string _no = "";
    /// <summary>题号（展示用，如 "19"）。</summary>
    public string No { get => _no; set { if (_no == value) return; _no = value; Notify(nameof(No)); } }

    private string _kind = QuestionKinds.Solve;
    /// <summary>题型：选择/填空/判断/解答（客观题只填参考答案，解答题用评分标准）。</summary>
    public string Kind { get => _kind; set { if (_kind == value) return; _kind = value; Notify(nameof(Kind)); Notify(nameof(IsObjective)); Notify(nameof(IsSolve)); } }

    private string _answer = "";
    /// <summary>客观题（选择/填空/判断）的参考答案；解答题忽略。填空若多空可用「；」分隔。</summary>
    public string Answer { get => _answer; set { if (_answer == value) return; _answer = value; Notify(nameof(Answer)); } }

    private int _maxScore;
    /// <summary>本题满分。</summary>
    public int MaxScore { get => _maxScore; set { if (_maxScore == value) return; _maxScore = value; Notify(nameof(MaxScore)); } }

    private string _rubricId = "";
    /// <summary>指向本卷评分标准（<see cref="ExamPlan.Rubrics"/>）里某套标准的 Id（解答题用）。</summary>
    public string RubricId { get => _rubricId; set { if (_rubricId == value) return; _rubricId = value; Notify(nameof(RubricId)); } }

    /// <summary>归一化矩形 [x1,y1,x2,y2]，原点左上。</summary>
    public double[] Bbox { get; set; } = [0, 0, 1, 1];

    /// <summary>是否客观题（选择/填空/判断）。</summary>
    [JsonIgnore]
    public bool IsObjective => QuestionKinds.IsObjective(Kind);

    /// <summary>是否解答题（用评分标准逐得分点判分）。</summary>
    [JsonIgnore]
    public bool IsSolve => !IsObjective;

    public override string ToString() =>
        $"{(No.Length > 0 ? No : "?")}题 {MaxScore}分";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string name) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
}

/// <summary>
/// 切割方案的一页（多页支持）：一张底图 + 该页的逐题框选。
/// 底图可用空白卷电子档，也可直接用某份已上传的学生真实照片（透视/光照与实拍一致，切割误差更小）。
/// 一个学生按「拍摄顺序 = 页序」上传多张，第 p 张照片用 <see cref="Index"/> == p 的页来切题。
/// </summary>
public sealed class ExamPage
{
    /// <summary>页序号（1 起；= 手机拍摄顺序）。</summary>
    public int Index { get; set; } = 1;
    /// <summary>页名（下发给手机显示，如「试卷1正面」）。</summary>
    public string Name { get; set; } = "";
    /// <summary>该页底图（相对场次目录；空 = 该页尚未选图）。可为空白卷电子档或某份学生真实照片。</summary>
    public string TemplateImage { get; set; } = "";
    /// <summary>该页底图文件的像素尺寸（未做视角旋转）。</summary>
    public int BaseWidth { get; set; } = 2480;
    public int BaseHeight { get; set; } = 3508;
    /// <summary>
    /// 底图相对「正确方向」的旋转角（0/90/180/270，顺时针为正）。
    /// <para>
    /// 题框 <see cref="ExamQuestion.Bbox"/> 与共享出去的位置信息都只按<b>正确方向</b>（卷面文字朝上）记录，
    /// 老师为了看清角度不对的照片而在制作界面里转图，只改这个字段，<b>不改题框</b>。
    /// 切题时再把底图和答卷一起转回正确方向，所以共享给其他老师的位置始终对得上。
    /// </para>
    /// </summary>
    public int FrameRotation { get; set; }
    /// <summary>该页的题目清单。</summary>
    public List<ExamQuestion> Questions { get; set; } = [];

    /// <summary>按 <see cref="FrameRotation"/> 换算后的正确方向尺寸（切题/共享都以它为准）。</summary>
    [JsonIgnore]
    public int FrameWidth => FrameRotation is 90 or 270 ? BaseHeight : BaseWidth;
    [JsonIgnore]
    public int FrameHeight => FrameRotation is 90 or 270 ? BaseWidth : BaseHeight;

    /// <summary>
    /// 「考试信息区」归一化坐标 [x1,y1,x2,y2]（班级/学号/姓名所在区域）。
    /// 空 = 未框选，识别时回退到页面顶部 2%~24% 的默认区域。
    /// 只对第 1 页有意义；其余页可留空。
    /// </summary>
    public double[] InfoBox { get; set; } = [];

    /// <summary>是否已框选考试信息区。</summary>
    [JsonIgnore]
    public bool HasInfoBox => InfoBox is { Length: 4 };

    /// <summary>页下拉里显示的文本。</summary>
    [JsonIgnore]
    public string Display => $"第{Index}页 · {(Name.Trim().Length > 0 ? Name : "未命名")}";
}

/// <summary>
/// 一场小考的切割方案：<b>多页</b>（每页独立模板 + 题框），照片按页对齐后切题。
/// 旧方案（单页，题框直接挂在 ExamPlan 上）在加载时由 <see cref="NormalizePages"/> 折叠成第 1 页，保证不作废。
/// </summary>
public sealed class ExamPlan
{
    /// <summary>各页（本轮起为唯一数据源；按 Index 升序使用）。</summary>
    public List<ExamPage> Pages { get; set; } = [];

    /// <summary>
    /// 本卷（本场考试这张试卷）自己的评分标准集，随场次一起落盘；
    /// 与全局 <see cref="AppSettings.Rubrics"/> 解耦——80 题也可以各有一套标准，互不干扰。多页共用。
    /// </summary>
    public List<MarkingRubric> Rubrics { get; set; } = [];

    // ── 兼容旧方案（单页）的读入字段：仅用于反序列化，迁移后清空 ──
    public string TemplateImage { get; set; } = "";
    public int BaseWidth { get; set; } = 2480;
    public int BaseHeight { get; set; } = 3508;
    public List<ExamQuestion> Questions { get; set; } = [];

    /// <summary>把旧的「单页」方案折叠成第 1 页（幂等；无旧数据则不动）。</summary>
    public void NormalizePages()
    {
        if (Pages.Count == 0 && (TemplateImage.Length > 0 || Questions.Count > 0))
        {
            Pages.Add(new ExamPage
            {
                Index = 1,
                Name = "第1页",
                TemplateImage = TemplateImage,
                BaseWidth = BaseWidth,
                BaseHeight = BaseHeight,
                Questions = Questions,
            });
        }
        // 迁移后清掉旧字段，避免下次再写出两份
        TemplateImage = "";
        Questions = [];
        Renumber();
        NormalizeQuestionNumbers();
    }

    /// <summary>
    /// 题号在整份试卷里必须<b>全局唯一且连续</b>：第 2 页接着第 1 页的最大题号往下排。
    /// 旧版按「本页最大 + 1」编号，每页都从 1 开始，导致第 2 页出现 1、2、3… 的重复题号。
    /// <para>
    /// 只改「与前面页重叠」的那一页，按页内顺序续编；已经是全局编号的页保持原样，
    /// 有非数字题号（如 18(1)）的页也不动，避免破坏手工编号。
    /// </para>
    /// </summary>
    public void NormalizeQuestionNumbers()
    {
        var max = 0;
        foreach (var page in Pages)
        {
            var qs = page.Questions;
            if (qs.Count == 0) continue;

            var nums = new List<int>(qs.Count);
            var numeric = true;
            foreach (var q in qs)
            {
                if (int.TryParse((q.No ?? "").Trim(), out var n) && n > 0) nums.Add(n);
                else { numeric = false; break; }
            }

            if (!numeric)
            {
                // 有非数字题号：本页不重排，只让后面的页从它的数字之后继续
                foreach (var q in qs)
                    if (int.TryParse((q.No ?? "").Trim(), out var n) && n > max) max = n;
                continue;
            }

            if (nums.Min() > max)
            {
                max = nums.Max();
                continue;
            }

            // 与前面页重叠（例如第 2 页又从 1 开始）：按页内顺序接着编
            foreach (var q in qs)
            {
                q.No = (++max).ToString();
                if (!Renumbered.Contains(q)) Renumbered.Add(q);
            }
        }
    }

    /// <summary>
    /// 本轮内存里被续编过题号的题（不落盘）。界面可用它按新题号重套参考答案——
    /// 旧题号多半把前一页的答案套到了这一页上。
    /// </summary>
    [JsonIgnore]
    public List<ExamQuestion> Renumbered { get; } = [];

    /// <summary>按当前顺序重排页序号（1 起）并补默认页名。</summary>
    public void Renumber()
    {
        for (var i = 0; i < Pages.Count; i++)
        {
            Pages[i].Index = i + 1;
            if (Pages[i].Name.Trim().Length == 0) Pages[i].Name = $"第{i + 1}页";
        }
    }

    /// <summary>跨页展开的全部题目（按页序、页内顺序）。</summary>
    [JsonIgnore]
    public IEnumerable<ExamQuestion> AllQuestions => Pages.SelectMany(p => p.Questions);

    /// <summary>页数。</summary>
    [JsonIgnore]
    public int PageCount => Pages.Count;

    /// <summary>取某页（1 起）；越界返回 null。</summary>
    public ExamPage? PageAt(int index) => Pages.FirstOrDefault(p => p.Index == index);

    /// <summary>是否已可切题（至少一页有题目）。</summary>
    [JsonIgnore]
    public bool IsReady => Pages.Any(p => p.Questions.Count > 0);
}

/// <summary>
/// 收到的一份答卷（手机上传）。判分结果（Score/ItemsText/Reason）在 P4 填充。
/// 实现 INotifyPropertyChanged：窗口可在判分过程中实时刷新列表。
/// </summary>
public sealed class ReceivedPaper : INotifyPropertyChanged
{
    /// <summary>该场次内已接收份数（从 1 开始）。</summary>
    public int Seq { get; set; }
    /// <summary>所属班级的库 Id（APK 选班后带上；空 = 老客户端没报，或单班考试未选）。</summary>
    public string ClassId { get; set; } = "";
    /// <summary>所属班级名（APK 选班后带上；库 Id 变了也能靠班名兜底）。</summary>
    public string ClassName { get; set; } = "";
    public string StudentNo { get; set; } = "";
    public string StudentName { get; set; } = "";
    /// <summary>扫描件相对场次目录的路径（如 papers/1_20230101_张三.jpg）。</summary>
    public string ImageFile { get; set; } = "";
    /// <summary>APK 上报的四角归一化坐标 JSON（参考，配准时可用）。</summary>
    public string Quad { get; set; } = "";
    /// <summary>第几页（1 起）：对到方案里 <see cref="ExamPage.Index"/> == 本值的页来切题。</summary>
    public int PageNo { get; set; } = 1;
    /// <summary>APK 的幂等键（同一张图重传时不变）；空 = 不做幂等判定。</summary>
    public string ClientId { get; set; } = "";

    /// <summary>
    /// 一摞试卷的标识：从「开始拍这位考生」到「该生所有页拍完」共用同一个值。
    /// 有值时按它分组（即使姓名尚未识别出来，也不会把不同考生的页混在一起）。
    /// </summary>
    public string StackId { get; set; } = "";

    /// <summary>第 1 页考试信息识别的置信度（0~1；0 = 未识别/失败）。</summary>
    public double InfoConfidence { get; set; }
    /// <summary>识别说明：低置信原因、姓名/学号冲突、缺页等，界面直接展示。</summary>
    public string InfoNote { get; set; } = "";

    /// <summary>考生信息是否需要老师确认（姓名为空、置信度低、名册没找到或存在冲突）。</summary>
    [JsonIgnore]
    public bool NeedsStudentConfirm =>
        StudentName.Length == 0 ||
        StudentName.StartsWith("考生", StringComparison.Ordinal) ||
        (InfoConfidence > 0 && InfoConfidence < 0.75) ||
        InfoNote.Contains("冲突", StringComparison.Ordinal) ||
        InfoNote.Contains("未找到", StringComparison.Ordinal);

    public DateTime ReceivedAt { get; set; } = DateTime.Now;

    /// <summary>内容配准方式：content = 已用印刷内容校准；none = 仅纸张四角定位。</summary>
    public string AlignMethod { get; set; } = "";
    /// <summary>内容配准的内点比例（0~1）；0 = 未做或失败。</summary>
    public double AlignScore { get; set; }
    /// <summary>定位告警：非空表示切割前校验发现疑点（如手写大量落在题框外）。</summary>
    public string AlignIssue { get; set; } = "";

    /// <summary>
    /// 逐题局部吸附结果（每次切割重建；关闭局部吸附时为空）。
    /// 记录每题吸附前后的分数、位移与置信度，供界面提示与回归分析。
    /// </summary>
    public List<QuestionSnapResult> QuestionSnaps { get; set; } = [];

    /// <summary>置信度偏低、建议老师复核的题数。</summary>
    [JsonIgnore]
    public int LowSnapCount => QuestionSnaps.Count(s => s.Low);

    /// <summary>题框存疑摘要（由 QuestionSnaps 实时计算：人工确认后立即消失）。</summary>
    [JsonIgnore]
    public string SnapIssue
    {
        get
        {
            var low = QuestionSnaps.Where(s => s.Low).ToList();
            if (low.Count == 0) return "";
            var nos = string.Join("、", low.Select(s => s.No).Where(n => n.Length > 0).Take(8));
            return $"有 {low.Count} 个题框置信度偏低" + (nos.Length > 0 ? $"（{nos}）" : "") + "，建议复核";
        }
    }

    /// <summary>题框置信度摘要（正常 / 总数，偏低时附题号）。</summary>
    [JsonIgnore]
    public string SnapSummary
    {
        get
        {
            if (QuestionSnaps.Count == 0) return "";
            var ok = QuestionSnaps.Count(s => !s.Low);
            var text = $"题框置信度 {ok}/{QuestionSnaps.Count} 正常";
            var low = QuestionSnaps.Where(s => s.Low).Select(s => s.No).Where(n => n.Length > 0).Take(8).ToList();
            return low.Count > 0 ? text + $"，偏低：{string.Join("、", low)}" : text;
        }
    }

    /// <summary>列表「定位」标记：整页定位或任一题框存疑才显示。</summary>
    [JsonIgnore]
    public string AlignMark => AlignIssueCore.Length > 0 || LowSnapCount > 0 ? "⚠ 定位存疑" : "";

    /// <summary>
    /// 旧版本曾把「题框置信度偏低」拼进 AlignIssue；现在该信息由 QuestionSnaps 实时计算。
    /// 显示前剥掉旧后缀，避免人工确认后警告仍然挂着。
    /// </summary>
    [JsonIgnore]
    private string AlignIssueCore
    {
        get
        {
            var s = AlignIssue;
            var idx = s.IndexOf("有 ", StringComparison.Ordinal);
            while (idx >= 0)
            {
                if (s[idx..].Contains("个题框置信度偏低", StringComparison.Ordinal))
                {
                    s = s[..idx].TrimEnd('；', ' ', '\t', '\r', '\n');
                    break;
                }
                idx = s.IndexOf("有 ", idx + 2, StringComparison.Ordinal);
            }
            return s;
        }
    }

    /// <summary>定位列的悬停说明。</summary>
    [JsonIgnore]
    public string AlignTip =>
        (AlignIssueCore.Length > 0 ? AlignIssueCore : SnapIssue.Length > 0 ? SnapIssue : "定位正常")
        + (AlignMethod switch
        {
            "content-raw" => $"（按印刷内容直接配准，内点 {AlignScore * 100:0}%）",
            "content" or "content+ecc" => $"（内容校准，内点 {AlignScore * 100:0}%）",
            "ecc" => "（ECC 微调）",
            _ => "（仅四角定位）",
        })
        + (SnapSummary.Length > 0 ? "；" + SnapSummary : "");

    /// <summary>列表「页」列。</summary>
    [JsonIgnore]
    public string PageText => $"第{PageNo}页";

    // ── 判分结果（P4/P5）──
    private int _score;
    /// <summary>总分。带通知：判分过程中逐题累加，列表「得分」列要跟着刷新。</summary>
    public int Score
    {
        get => _score;
        set { if (_score == value) return; _score = value; Notify(nameof(Score)); }
    }

    public string ItemsText { get; set; } = "";

    private string _reason = "";
    /// <summary>判分依据。带通知（并联动 <see cref="DetailText"/>）。</summary>
    public string Reason
    {
        get => _reason;
        set { if (_reason == value) return; _reason = value; Notify(nameof(Reason)); Notify(nameof(DetailText)); }
    }

    /// <summary>逐题得分（key = ExamQuestion.Qid；缺题的卷不含该键），供导出成绩表按题分列。</summary>
    public Dictionary<string, int> ScoresByQuestion { get; set; } = new();

    /// <summary>
    /// 逐题判分结果（含题号、得分、评语），供右侧「逐题明细」直接展示。
    /// 老数据没有该字段时为空，界面回退解析 <see cref="ItemsText"/>/<see cref="Reason"/>。
    /// </summary>
    public List<QuestionGrade> QuestionGrades { get; set; } = [];

    private double _gradeSeconds;
    /// <summary>本份大模型阅卷实际耗时（秒）；0 = 未知（老数据 / 未判分）。</summary>
    public double GradeSeconds
    {
        get => _gradeSeconds;
        set { if (Math.Abs(_gradeSeconds - value) < 0.001) return; _gradeSeconds = value; Notify(nameof(GradeSeconds)); Notify(nameof(SecondsText)); }
    }

    /// <summary>列表「耗时」列。</summary>
    [JsonIgnore]
    public string SecondsText => _gradeSeconds > 0 ? $"{_gradeSeconds:0.0}s" : "—";

    private string _error = "";
    /// <summary>本份的问题（上传后处理/判分失败）；空 = 正常。</summary>
    public string Error
    {
        get => _error;
        set { if (_error == value) return; _error = value; Notify(nameof(Error)); Notify(nameof(StatusText)); Notify(nameof(StatusKind)); Notify(nameof(DetailText)); }
    }

    private string _stage = "已接收";
    /// <summary>处理阶段（已接收 / 已切割 / 判分中 / 已判分 / 失败），供列表状态列显示。</summary>
    public string Stage
    {
        get => _stage;
        set { if (_stage == value) return; _stage = value; Notify(nameof(Stage)); Notify(nameof(StatusText)); Notify(nameof(StatusKind)); }
    }

    [JsonIgnore]
    public string TimeText => ReceivedAt.ToString("HH:mm:ss");

    /// <summary>列表状态列：出错优先显示失败。</summary>
    [JsonIgnore]
    public string StatusText => _error.Length > 0 ? "失败" : _stage;

    /// <summary>状态徽章种类：ok / warn / bad / info / idle（XAML 按它上色）。</summary>
    [JsonIgnore]
    public string StatusKind =>
        _error.Length > 0 || _stage == "失败" ? "bad"
        : _stage == "已判分" ? "ok"
        : _stage is "判分中" or "切割中" ? "info"
        : "idle";

    /// <summary>列表明细列：正常显示判分依据，出错显示失败原因。</summary>
    [JsonIgnore]
    public string DetailText => _error.Length > 0 ? _error : Reason;

    /// <summary>「按图片」视图的判分明细摘要（如「22 题 · 满分 15 · 零分 4」；老数据自动解析 ItemsText）。</summary>
    [JsonIgnore]
    public string SummaryText
    {
        get
        {
            var s = SmallExamScoreSummary.Build([this]);
            if (s.Length > 0) return s;
            var text = DetailText.Replace("\r", " ").Replace("\n", " ").Trim();
            return text.Length <= 40 ? text : text[..40] + "…";
        }
    }

    /// <summary>
    /// 人工改分后按逐题结果重算整份卷：总分、按题得分、逐题文本与判分依据。
    /// 导出成绩表、列表摘要、抽屉都读这些字段，改完必须调用一次。
    /// </summary>
    public void RecomputeFromGrades()
    {
        var total = 0;
        var items = new List<string>();
        var reasons = new List<string>();
        ScoresByQuestion.Clear();
        foreach (var g in QuestionGrades)
        {
            if (g.Score is int s)
            {
                total += s;
                ScoresByQuestion[g.Qid] = s;
                items.Add($"{g.No} {s}/{g.MaxScore}");
            }
            else
            {
                items.Add($"{g.No} ?/{g.MaxScore}");
            }
            if (g.Comment.Length > 0 || g.Manual)
            {
                reasons.Add($"{g.No}：{g.Comment}{(g.Manual ? "（人工改分）" : "")}");
            }
        }
        Score = total;
        ItemsText = string.Join(" · ", items);
        Reason = string.Join("；", reasons);
        Stage = "已判分";
        Error = "";
    }

    /// <summary>展示名：姓名（学号 x），带班级时前缀班名。写明"学号"二字，免得把括号里的数字当成序号/页数。</summary>
    [JsonIgnore]
    public string WhoText
    {
        get
        {
            var who = StudentName.Length > 0
                ? (StudentNo.Length > 0 ? $"{StudentName}（学号 {StudentNo}）" : StudentName)
                : StudentNo;
            return ClassName.Length > 0 ? $"{ClassName} {who}" : who;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 一道题的判分结果（展示用）。分数为 null 表示该题未判成功。
/// </summary>
public sealed class QuestionGrade
{
    public string Qid { get; set; } = "";
    public string No { get; set; } = "";
    public int MaxScore { get; set; }
    /// <summary>实得分；null = 本题未判成功。</summary>
    public int? Score { get; set; }
    /// <summary>当前评语（人工改分后为老师填写的批注；未填则保留模型评语）。</summary>
    public string Comment { get; set; } = "";

    /// <summary>是否被老师人工改过分。</summary>
    public bool Manual { get; set; }
    /// <summary>人工改分前的模型得分（用于追溯）。</summary>
    public int? OriginalScore { get; set; }
    /// <summary>人工改分前模型给出的评语（用于追溯）。</summary>
    public string ModelComment { get; set; } = "";
    /// <summary>老师填写的改分说明（可空）。</summary>
    public string ManualNote { get; set; } = "";

    [JsonIgnore]
    public string ScoreText => Score is int s ? $"{s}/{MaxScore}" : $"?/{MaxScore}";
}

/// <summary>
/// 云端「共享考试」的元信息：只含方案（题框坐标 + 评分标准），不含图片、学生和成绩。
/// </summary>
public sealed class SharedExamInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Grade { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Term { get; set; } = "";
    public string ExamDate { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public int OwnerUserNo { get; set; }
    public string ShareCode { get; set; } = "";
    public int PageCount { get; set; }
    public int QuestionCount { get; set; }
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public bool Mine { get; set; }
    /// <summary>没有绑定单位（管理员发布）的全局共享。</summary>
    public bool Global { get; set; }
    /// <summary>发布者所属单位代码（按学校归档用）。</summary>
    public string OrgCode { get; set; } = "";
    /// <summary>本次操作是否更新了已有共享（客户端提示用）。</summary>
    public bool Updated { get; set; }

    [JsonIgnore]
    public string Title =>
        (Name.Length > 0 ? Name : "未命名考试")
        + (Grade.Length > 0 ? $" · {Grade}" : "")
        + (Subject.Length > 0 ? $" · {Subject}" : "")
        + (Term.Length > 0 ? $" · {Term}" : "");

    /// <summary>筛选用的年级（空 = 未填）。</summary>
    [JsonIgnore]
    public string GradeText => Grade.Length > 0 ? Grade : "未填年级";

    [JsonIgnore]
    public string Detail
    {
        get
        {
            var published = ShortTime(CreatedAt);
            var updated = UpdatedAt.Length > 0 && UpdatedAt != CreatedAt ? ShortTime(UpdatedAt) : "";
            return $"{(OwnerName.Length > 0 ? OwnerName + " 老师" : "同事")} · {PageCount} 页 / {QuestionCount} 题"
                   + (ExamDate.Length > 0 ? $" · 考试 {ExamDate}" : "")
                   + (published.Length > 0 ? $" · 发布于 {published}" : "")
                   + (updated.Length > 0 ? $" · 更新于 {updated}" : "")
                   + (Global ? " · 全校共享" : "")
                   + (Mine ? " · 我共享的" : "");
        }
    }

    private static string ShortTime(string iso) =>
        iso.Length >= 16 ? iso[5..16].Replace('T', ' ') : iso;
}

/// <summary>
/// 一场小考：名称 + 切割方案 + 已接收答卷。
/// </summary>
public sealed class SmallExamSession
{
    public string Id { get; set; } = DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N")[..4];
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    /// <summary>可选临时口令（空 = 本场次不校验）。</summary>
    public string Token { get; set; } = "";

    /// <summary>
    /// 手机端选择的考生信息方式：
    /// <c>manual</c> = 手动确定（按名单点人，不调模型，省 token/省钱）；
    /// <c>auto</c> = 全自动 AI 识别（按顺序拍，第 1 页调视觉模型，省时间但费 token）；
    /// 空 = 尚未选择（电脑端不做自动识别，等价于手动）。
    /// </summary>
    public string InfoMode { get; set; } = "";

    /// <summary>共享来源的云端方案 Id（空 = 本场次自建）。</summary>
    public string SharedFromId { get; set; } = "";
    /// <summary>共享来源的老师姓名（用于界面提示）。</summary>
    public string SharedFromName { get; set; } = "";
    /// <summary>共享来源的老师账号 user_no；只有发布者本人再次共享时才覆盖云端原记录。</summary>
    public int SharedOwnerUserNo { get; set; }
    /// <summary>共享方案的云端更新时间（仅展示）。</summary>
    public string SharedUpdatedAt { get; set; } = "";
    /// <summary>旧版共享方案只读标记（1.5.3 及以前）；新版本共享方案与自建方案权限一致，保留字段仅兼容旧数据。</summary>
    public bool PlanReadOnly { get; set; }

    // ── 归档用元数据（便于日后按科目/班级/学期检索与统计；不参与判分）──
    /// <summary>年级（如 七年级；空 = 未填）。年级与科目分开记，统计/检索时不必再从科目里拆。</summary>
    public string Grade { get; set; } = "";
    /// <summary>科目（数学/物理/化学…）。</summary>
    public string Subject { get; set; } = "";
    /// <summary>班级（如 七(3)班）。</summary>
    public string ClassName { get; set; } = "";
    /// <summary>学期（如 2026-2027-1）。</summary>
    public string Term { get; set; } = "";
    /// <summary>考试日期（可空）。</summary>
    public DateTime? ExamDate { get; set; }

    // ── 成绩上云（多端同步）──
    /// <summary>成绩可见范围：org = 同校按职务/任教范围可见（默认）；self = 只给自己看。</summary>
    public string ScoreVisibility { get; set; } = "org";
    /// <summary>
    /// 家长端是否显示完整参考答案（含解答题演算过程）。题目本身有答案才有效；
    /// 关掉后重新上传会清空云端那份答案，家长只看到分数和批改图。
    /// </summary>
    public bool ParentShowAnswers { get; set; } = true;
    /// <summary>最近一次成功上云的时间（空 = 还没传过）。</summary>
    public DateTime? CloudSyncedAt { get; set; }
    /// <summary>云端版本号（0 = 还没传过）。</summary>
    public int CloudVer { get; set; }
    /// <summary>
    /// 云端场次 Id：同一次考试换了本机场次再传时，服务端会归并到已有场次，
    /// 这里记住归并后的 Id，批改图、绑定码等云端操作都沿用它。
    /// </summary>
    public string CloudExamId { get; set; } = "";
    /// <summary>云端操作使用的场次 Id（优先归并后的云端 Id，没归并过就是本机场次 Id）。</summary>
    [JsonIgnore]
    public string CloudExamKey => CloudExamId.Length > 0 ? CloudExamId : Id;
    /// <summary>最近一次上云失败的原因（空 = 正常）；界面用来提示"待重试"。</summary>
    public string CloudSyncError { get; set; } = "";
    /// <summary>挂到哪个考试批次（月考/统考）；空 = 上传时按 同校+同年级+同日期 自动认领。</summary>
    public string GroupId { get; set; } = "";
    /// <summary>同步状态一句话（界面展示）。</summary>
    [JsonIgnore]
    public string CloudSyncText =>
        CloudSyncError.Length > 0 ? "待重试：" + CloudSyncError
        : CloudSyncedAt is { } t ? $"已同步（版本 {CloudVer}，{t:MM-dd HH:mm}）"
        : "未同步";
    /// <summary>
    /// 本次考试所选的班级（**名册快照**）：建场次/改选班级时从班级库（<see cref="ClassRoster"/>）拷一份过来。
    /// 之后老师再改班级库，不会动到已考过的场次——历史成绩永远对得上。
    /// </summary>
    public List<SessionClass> Classes { get; set; } = [];

    /// <summary>旧版扁平名册（仅供读取老场次并自动迁进 <see cref="Classes"/>；迁移后置空）。</summary>
    public List<RosterStudent> Roster { get; set; } = [];

    /// <summary>本次考试的全部学生（各班合并）——对账、切题、判分都看这一份。</summary>
    [JsonIgnore]
    public List<RosterStudent> AllStudents => Classes.SelectMany(c => c.Students).ToList();

    /// <summary>本次考试涉及的班名（用于成绩表"班级"列与按班筛选）。</summary>
    [JsonIgnore]
    public string ClassNames => string.Join("、", Classes.Select(c => c.Name).Where(n => n.Length > 0));

    /// <summary>某个学生属于哪个班（先按班 Id/班名精确匹配；老数据没带班级就按学号/姓名找；找不到返回空串）。</summary>
    public string ClassOf(ReceivedPaper p) =>
        Classes.FirstOrDefault(c => SmallExamRoster.InClass(p, c))?.Name ?? "";

    public ExamPlan Plan { get; set; } = new();
    public List<ReceivedPaper> Papers { get; set; } = [];

    /// <summary>归档标签（有则显示在列表里，方便一眼区分同名场次）。</summary>
    [JsonIgnore]
    public string MetaText
    {
        get
        {
            var parts = new List<string>();
            if (Term.Trim().Length > 0) parts.Add(Term.Trim());
            if (Grade.Trim().Length > 0) parts.Add(Grade.Trim());
            if (Subject.Trim().Length > 0) parts.Add(Subject.Trim());
            if (ClassName.Trim().Length > 0) parts.Add(ClassName.Trim());
            if (ExamDate is { } d) parts.Add(d.ToString("yyyy-MM-dd"));
            return string.Join(" · ", parts);
        }
    }

    /// <summary>归档用的文件夹名安全形式（科目_班级_日期_名称）。</summary>
    [JsonIgnore]
    public string ArchiveName
    {
        get
        {
            var parts = new[] { Subject, ClassName, ExamDate?.ToString("yyyy-MM-dd") ?? "", Name }
                .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim());
            var s = string.Join("_", parts);
            foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s.Length > 0 ? s : Id;
        }
    }

    /// <summary>扫码连接用的场次标识（名称 + 时间戳，保证唯一）。</summary>
    [JsonIgnore]
    public string SessionKey => $"{Name}-{CreatedAt:yyyyMMdd_HHmm}";

    /// <summary>已接收份数（= 下一份的 Seq 起点）。</summary>
    [JsonIgnore]
    public int Count => Papers.Count;

    public override string ToString()
    {
        if (Name.Length == 0) return Id;
        var meta = MetaText;
        return meta.Length > 0
            ? $"{Name}［{meta}］（{CreatedAt:MM-dd HH:mm}，{Count} 份）"   // 同名场次靠分类标签区分
            : $"{Name}（{CreatedAt:MM-dd HH:mm}，{Count} 份）";
    }
}
