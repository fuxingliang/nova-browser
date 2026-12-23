using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Nova.Browser;

/// <summary>
/// 「按学生」视图的一行：一个学生 = 一行，他的多页答卷折叠在行内（页签芯片 + 展开子表）。
/// 由 <see cref="Build"/> 从场次数据即时算出，只在界面层使用，不落盘。
/// </summary>
public sealed class SmallExamStudentRow : INotifyPropertyChanged
{
    public string Key { get; init; } = "";
    public string ClassName { get; init; } = "";
    public string StudentNo { get; init; } = "";
    public string StudentName { get; init; } = "";
    /// <summary>学号的数字形式（排序用；无学号排最后）。</summary>
    public int NoValue { get; init; } = int.MaxValue;
    /// <summary>本场方案要求拍几页（0 = 未做方案，按实际收到算）。</summary>
    public int ExpectedPages { get; init; }
    public List<ReceivedPaper> Pages { get; init; } = [];
    public List<SmallExamPageChip> Chips { get; init; } = [];
    public List<SmallExamPageItem> PageItems { get; init; } = [];
    /// <summary>已收到的各页满分之和（缺页不计）。</summary>
    public int MaxTotal { get; init; }

    public string DisplayName => StudentName.Length > 0 ? StudentName : (StudentNo.Length > 0 ? $"学号 {StudentNo}" : "（未署名）");

    /// <summary>这一行是否需要老师确认考生信息（任一一页存疑就提示）。</summary>
    public bool NeedsStudentConfirm => Pages.Any(p => p.NeedsStudentConfirm);

    /// <summary>第 1 页的识别说明（列表里悬停「待确认」看原因）。</summary>
    public string InfoNote =>
        Pages.OrderBy(p => p.PageNo).Select(p => p.InfoNote).FirstOrDefault(x => x.Length > 0) ?? "";

    /// <summary>识别说明 + 置信度 + 操作提示，作为行内「待确认」的悬停文字。</summary>
    public string InfoTip
    {
        get
        {
            var lines = new List<string>();
            if (InfoNote.Length > 0) lines.Add(InfoNote);
            var conf = Pages.Select(p => p.InfoConfidence).DefaultIfEmpty(0).Max();
            if (conf > 0) lines.Add($"识别置信度 {conf:0%}");
            if (NeedsStudentConfirm) lines.Add("点击姓名旁的「待确认」选择正确考生");
            return string.Join("\n", lines);
        }
    }

    public int ReceivedPages => Pages.Count;
    public int MissingPages => Math.Max(0, ExpectedPages - Pages.Count);
    public int TotalScore => Pages.Sum(p => p.Score);
    public bool HasGraded => Pages.Any(p => p.Stage == "已判分");
    public double TotalSeconds => Pages.Sum(p => p.GradeSeconds);

    public string ScoreText => HasGraded ? $"{TotalScore}/{MaxTotal}" : "—";
    public string SecondsText => TotalSeconds > 0 ? $"{TotalSeconds:0.0}s" : "—";

    /// <summary>状态徽章的种类：ok / warn / bad / info / idle（XAML 按它上色）。</summary>
    public string StatusKind
    {
        get
        {
            if (Pages.Any(p => p.Stage == "失败" || p.Error.Length > 0)) return "bad";
            if (MissingPages > 0) return "warn";
            if (Pages.Count > 0 && Pages.All(p => p.Stage == "已判分")) return "ok";
            if (Pages.Any(p => p.Stage is "判分中" or "切割中")) return "info";
            return "idle";
        }
    }

    public string StatusText => StatusKind switch
    {
        "bad" => "有失败",
        "warn" => "缺页",
        "ok" => "已判分",
        "info" => Pages.Any(p => p.Stage == "判分中") ? "正在阅卷" : "切割中",
        _ => "待判分",
    };

    public int StatusRank => StatusKind switch { "bad" => 0, "warn" => 1, "info" => 2, "idle" => 3, _ => 4 };

    public int GradedCount => Pages.Count(p => p.Stage == "已判分");

    /// <summary>这个学生有没有题框置信度偏低的页（「只看存疑题」筛选用）。</summary>
    public bool HasSnapIssue => Pages.Any(p => p.LowSnapCount > 0);

    /// <summary>表格「判分明细」列的紧凑摘要（完整明细放 ToolTip，抽屉里可逐题看）。</summary>
    public string DetailSummary
    {
        get
        {
            var summary = SmallExamScoreSummary.Build(Pages);
            if (summary.Length > 0) return summary;
            var reason = string.Join(" ", Pages.Select(p => p.Reason).Where(x => x.Length > 0));
            return reason.Length > 0 ? Clip(reason, 46) : "—";
        }
    }

    /// <summary>逐题明细（悬停表格里的「判分明细」即可看全）。</summary>
    public string DetailTip
    {
        get
        {
            var sb = new StringBuilder();
            foreach (var p in Pages)
            {
                if (Pages.Count > 1) sb.AppendLine($"【第{p.PageNo}页】");
                if (p.QuestionGrades.Count == 0)
                {
                    if (p.Reason.Length > 0) sb.AppendLine(p.Reason);
                    continue;
                }
                foreach (var g in p.QuestionGrades)
                    sb.AppendLine($"{g.No}题  {g.ScoreText}" + (g.Comment.Length > 0 ? $"  {g.Comment}" : ""));
            }
            return sb.ToString().TrimEnd();
        }
    }

    public string MetaLine =>
        $"{(ClassName.Length > 0 ? ClassName + " · " : "")}学号 {(StudentNo.Length > 0 ? StudentNo : "—")}"
        + $" · {ReceivedPages}/{Math.Max(ExpectedPages, ReceivedPages)} 页 · 总分 {ScoreText}";

    // ── 展开状态 ──
    private bool _expanded;
    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value) return;
            _expanded = value;
            Notify(nameof(IsExpanded));
            Notify(nameof(ExpandGlyph));
        }
    }

    public string ExpandGlyph => _expanded ? "\uE70D" : "\uE76C";   // Segoe MDL2：下箭头 / 右箭头

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>
    /// 阅卷过程中就地刷新这一行（不重建列表，避免老师正在查看时选中/滚动位置丢失）。
    /// 只通知由 <see cref="Pages"/> 即时计算出来的展示属性。
    /// </summary>
    public void Refresh()
    {
        Notify(nameof(DisplayName));
        Notify(nameof(NeedsStudentConfirm));
        Notify(nameof(InfoNote));
        Notify(nameof(InfoTip));
        Notify(nameof(ReceivedPages));
        Notify(nameof(MissingPages));
        Notify(nameof(TotalScore));
        Notify(nameof(HasGraded));
        Notify(nameof(TotalSeconds));
        Notify(nameof(ScoreText));
        Notify(nameof(SecondsText));
        Notify(nameof(StatusKind));
        Notify(nameof(StatusText));
        Notify(nameof(StatusRank));
        Notify(nameof(GradedCount));
        Notify(nameof(HasSnapIssue));
        Notify(nameof(DetailSummary));
        Notify(nameof(DetailTip));
        Notify(nameof(MetaLine));
    }

    private static string Clip(string s, int max)
    {
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>
    /// 分组键：一摞（StackId）优先；老数据退回 班级 + 学号 + 姓名。
    /// <para>
    /// 但「一摞」只在它和当前考生信息一致时才算数：手动选人时 StackId 就是
    /// <c>班级|学号|姓名</c>，老师在「待确认」里把某摞改成别的学生后 StackId 不会跟着变，
    /// 若仍按旧 StackId 归组，两名学生会并成一行、其中一名（学号）直接从列表里消失。
    /// </para>
    /// </summary>
    public static string KeyOf(SmallExamSession session, ReceivedPaper p)
    {
        if (p.StackId.Length > 0 && StackMatchesIdentity(p))
            return "stack:" + p.StackId;
        var cls = p.ClassName.Length > 0 ? p.ClassName : session.ClassOf(p);
        return cls + "\u0001" + p.StudentNo + "\u0001" + p.StudentName;
    }

    /// <summary>
    /// StackId 是否与当前考生信息一致。顺序拍（st...）的摞在识别出身份后按身份归组
    /// （同一位考生被重拍成两摞时会合并，不再多出一行）；还没认出身份时才按摞归组。
    /// 手动选人（班级|学号|姓名）时以学号为准，学号为空才比姓名。
    /// </summary>
    private static bool StackMatchesIdentity(ReceivedPaper p)
    {
        var parts = p.StackId.Split('|');
        // 顺序拍的 st*：没有可解析的身份；一旦识别出学号/姓名，就改用身份键，
        // 否则重拍会产生两摞同一考生：已收人数偏大，缺交人数却按名册算，数字对不上。
        if (parts.Length < 3) return p.StudentNo.Length == 0 && p.StudentName.Length == 0;
        var stackNo = parts[1];
        var stackName = string.Join("|", parts.Skip(2));
        if (p.StudentNo.Length > 0) return string.Equals(p.StudentNo, stackNo, StringComparison.Ordinal);
        return p.StudentName.Length == 0 || string.Equals(p.StudentName, stackName, StringComparison.Ordinal);
    }

    /// <summary>
    /// 同一学生可能被重拍成两摞：每页只保留最后一次上传的那份（按 Seq 取最新），
    /// 避免列表显示 4 页、总分翻倍。正常多页（页号互不相同）不受影响。
    /// </summary>
    public static List<ReceivedPaper> DedupeByPage(IEnumerable<ReceivedPaper> papers) =>
        papers.GroupBy(p => p.PageNo)
              .Select(g => g.OrderBy(p => p.Seq).Last())
              .OrderBy(p => p.PageNo)
              .ToList();

    /// <summary>把一个场次的答卷按学生聚合成行。</summary>
    public static List<SmallExamStudentRow> Build(SmallExamSession session)
    {
        var expected = session.Plan.PageCount;
        var rows = new List<SmallExamStudentRow>();
        foreach (var group in session.Papers.GroupBy(p => KeyOf(session, p)))
        {
            var pages = DedupeByPage(group);
            var first = pages[0];
            var cls = first.ClassName.Length > 0 ? first.ClassName : session.ClassOf(first);

            var chips = new List<SmallExamPageChip>();
            var pageItems = new List<SmallExamPageItem>();
            var maxPage = Math.Max(expected, pages.Count == 0 ? 0 : pages.Max(p => p.PageNo));
            var maxTotal = 0;
            for (var n = 1; n <= maxPage; n++)
            {
                var paper = pages.FirstOrDefault(p => p.PageNo == n);
                var pageMax = session.Plan.PageAt(n)?.Questions.Sum(q => q.MaxScore) ?? 0;
                if (paper is null)
                {
                    chips.Add(new SmallExamPageChip { PageNo = n });
                    continue;
                }
                maxTotal += pageMax;
                chips.Add(new SmallExamPageChip { PageNo = n, Paper = paper });
                pageItems.Add(new SmallExamPageItem { Paper = paper, MaxScore = pageMax });
            }

            var no = pages.Select(p => p.StudentNo).FirstOrDefault(x => x.Length > 0) ?? "";
            rows.Add(new SmallExamStudentRow
            {
                Key = group.Key,
                ClassName = cls,
                StudentNo = no,
                StudentName = pages.Select(p => p.StudentName).FirstOrDefault(x => x.Length > 0) ?? "",
                NoValue = int.TryParse(no, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv) ? iv : int.MaxValue,
                ExpectedPages = Math.Max(expected, pages.Count == 0 ? 0 : pages.Max(p => p.PageNo)),
                Pages = pages,
                Chips = chips,
                PageItems = pageItems,
                MaxTotal = maxTotal,
            });
        }
        return rows;
    }
}

/// <summary>
/// 把若干份答卷的逐题结果压成一句话（如「2 页 · 44 题 · 满分 15 · 零分 20」）。
/// 新数据读 <see cref="ReceivedPaper.QuestionGrades"/>；老数据回退解析 <see cref="ReceivedPaper.ItemsText"/>。
/// </summary>
public static class SmallExamScoreSummary
{
    public static string Build(IReadOnlyList<ReceivedPaper> papers)
    {
        var total = 0;
        var full = 0;
        var zero = 0;
        var failed = 0;

        foreach (var p in papers)
        {
            if (p.QuestionGrades.Count > 0)
            {
                foreach (var g in p.QuestionGrades)
                {
                    total++;
                    if (g.Score is null) failed++;
                    else if (g.Score >= g.MaxScore) full++;
                    else if (g.Score == 0) zero++;
                }
                continue;
            }

            // 老数据：ItemsText 形如「1 3/3 · 2 ?/4」
            foreach (var raw in p.ItemsText.Split('·', StringSplitOptions.RemoveEmptyEntries))
            {
                var token = raw.Trim();
                var sp = token.LastIndexOf(' ');
                if (sp <= 0) continue;
                var score = token[(sp + 1)..].Trim();
                var slash = score.IndexOf('/');
                if (slash <= 0) continue;
                total++;
                if (!int.TryParse(score[..slash], out var got)
                    || !int.TryParse(score[(slash + 1)..], out var mx))
                {
                    failed++;
                    continue;
                }
                if (got >= mx) full++;
                else if (got == 0) zero++;
            }
        }

        if (total == 0) return "";
        var sb = new StringBuilder();
        if (papers.Count > 1) sb.Append(papers.Count).Append(" 页 · ");
        sb.Append(total).Append(" 题 · 满分 ").Append(full).Append(" · 零分 ").Append(zero);
        if (failed > 0) sb.Append(" · 未判 ").Append(failed);
        return sb.ToString();
    }
}

/// <summary>一行里的一个页签芯片（第几页 + 得分 / 缺）。</summary>
public sealed class SmallExamPageChip : INotifyPropertyChanged
{
    public int PageNo { get; init; }
    /// <summary>这一页对应的答卷；null = 缺页。</summary>
    public ReceivedPaper? Paper { get; init; }

    public string Text =>
        Paper is null ? $"第{PageNo}页 缺"
        : Paper.Stage == "已判分" ? $"第{PageNo}页 {Paper.Score}"
        : Paper.Stage == "判分中" ? $"第{PageNo}页 阅卷中"
        : Paper.Stage == "切割中" ? $"第{PageNo}页 切割中"
        : $"第{PageNo}页 —";

    /// <summary>ok = 已判分；info = 阅卷中；warn = 已收未判；miss = 缺页。</summary>
    public string Kind =>
        Paper is null ? "miss"
        : Paper.Stage == "已判分" ? "ok"
        : Paper.Stage is "判分中" or "切割中" ? "info"
        : "warn";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Kind)));
    }
}

/// <summary>展开子表的一页（一行 = 一个学生的一页）。</summary>
public sealed class SmallExamPageItem : INotifyPropertyChanged
{
    public ReceivedPaper Paper { get; init; } = null!;
    public int MaxScore { get; init; }

    public string PageText => Paper.PageText;
    public string ScoreText => Paper.Stage == "已判分" ? $"{Paper.Score}/{MaxScore}" : "—";
    public string StatusText => Paper.Stage == "判分中" ? "正在阅卷" : Paper.StatusText;
    public string TimeText => Paper.TimeText;
    public string SecondsText => Paper.SecondsText;

    /// <summary>定位告警（空 = 正常）。</summary>
    public string AlignMark => Paper.AlignMark;
    public string AlignTip => Paper.AlignTip;

    /// <summary>有没有可展示的题框置信度（老数据或关闭局部吸附时没有）。</summary>
    public bool HasSnapBadge => Paper.QuestionSnaps.Count > 0 || Paper.AlignMark.Length > 0;

    /// <summary>这一页有没有题框存疑（逐页「确认题框」入口显隐）。</summary>
    public bool HasSnapIssue => Paper.LowSnapCount > 0;

    /// <summary>题框徽章文案：正常显示「题框 14/14」，有存疑题时显示「⚠ 题框 12/14」。</summary>
    public string SnapText
    {
        get
        {
            var total = Paper.QuestionSnaps.Count;
            if (total == 0) return Paper.AlignMark;
            var low = Paper.LowSnapCount;
            return low > 0 ? $"⚠ 题框 {total - low}/{total}" : $"题框 {total}/{total}";
        }
    }

    /// <summary>ok / warn（XAML 按它上色）。老数据只有整页定位告警时也标橙。</summary>
    public string SnapKind =>
        Paper.LowSnapCount > 0 || (Paper.QuestionSnaps.Count == 0 && Paper.AlignMark.Length > 0)
            ? "warn" : "ok";

    /// <summary>徽章悬停：整页定位结论 + 每题置信度。</summary>
    public string SnapTip => Paper.QuestionSnaps.Count == 0
        ? Paper.AlignTip
        : Paper.AlignTip + "\n\n" + string.Join("\n", Paper.QuestionSnaps.Select(s => s.Text));

    public string StatusKind =>
        Paper.Stage == "失败" || Paper.Error.Length > 0 ? "bad"
        : Paper.Stage == "已判分" ? "ok"
        : Paper.Stage is "判分中" or "切割中" ? "info"
        : "idle";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PageText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ScoreText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SecondsText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AlignMark)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AlignTip)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasSnapBadge)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasSnapIssue)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SnapText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SnapKind)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SnapTip)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusKind)));
    }
}

/// <summary>抽屉「逐题明细」里的一行。</summary>
public sealed class SmallExamDetailItem
{
    public string No { get; init; } = "";
    public string ScoreText { get; init; } = "";
    /// <summary>ok / warn / bad / idle。</summary>
    public string Kind { get; init; } = "idle";
    public string Comment { get; init; } = "";

    /// <summary>所属答卷（人工复阅用；老数据没有逐题结果时为 null）。</summary>
    public ReceivedPaper? Paper { get; init; }
    /// <summary>题目标识（题框微调用）。</summary>
    public string Qid { get; init; } = "";
    /// <summary>在 <see cref="ReceivedPaper.QuestionGrades"/> 里的下标。</summary>
    public int QuestionIndex { get; init; } = -1;
    /// <summary>是否被老师人工改过分。</summary>
    public bool Manual { get; init; }

    /// <summary>能否直接打开人工复阅（有逐题结果、能定位到具体题）。</summary>
    public bool CanEdit => Paper is not null && QuestionIndex >= 0;

    /// <summary>这一题的题框置信度（无局部吸附数据时为空）。</summary>
    public string SnapText { get; init; } = "";
    /// <summary>ok / warn；用于徽章上色。</summary>
    public string SnapKind { get; init; } = "";
    public string SnapTip { get; init; } = "";
    public bool HasSnap => SnapText.Length > 0;
}

/// <summary>「按学生」排序比较器（学号按数字比；姓名/班级按中文排序）。</summary>
public sealed class SmallExamStudentComparer(string key, int dir) : IComparer
{
    private static readonly StringComparer Zh = StringComparer.Create(new CultureInfo("zh-Hans-CN"), true);

    public int Compare(object? a, object? b)
    {
        if (a is not SmallExamStudentRow x || b is not SmallExamStudentRow y) return 0;
        var c = key switch
        {
            "class" => Zh.Compare(x.ClassName, y.ClassName),
            "name" => Zh.Compare(x.StudentName, y.StudentName),
            "score" => x.TotalScore.CompareTo(y.TotalScore),
            "status" => x.StatusRank.CompareTo(y.StatusRank),
            "seconds" => x.TotalSeconds.CompareTo(y.TotalSeconds),
            "detail" => x.GradedCount.CompareTo(y.GradedCount),
            _ => x.NoValue.CompareTo(y.NoValue),
        };
        if (c == 0) c = x.NoValue.CompareTo(y.NoValue);
        return c * dir;
    }
}

/// <summary>「按图片」排序比较器。</summary>
public sealed class SmallExamPaperComparer(string key, int dir) : IComparer
{
    private static readonly StringComparer Zh = StringComparer.Create(new CultureInfo("zh-Hans-CN"), true);

    private static int Rank(string stage) => stage switch
    {
        "失败" => 0, "判分中" => 1, "切割中" => 2, "已判分" => 4, _ => 3,
    };

    public int Compare(object? a, object? b)
    {
        if (a is not ReceivedPaper x || b is not ReceivedPaper y) return 0;
        var c = key switch
        {
            "name" => Zh.Compare(x.StudentName, y.StudentName),
            "class" => Zh.Compare(x.ClassName, y.ClassName),
            "page" => x.PageNo.CompareTo(y.PageNo),
            "score" => x.Score.CompareTo(y.Score),
            "status" => Rank(x.StatusText).CompareTo(Rank(y.StatusText)),
            "time" => x.ReceivedAt.CompareTo(y.ReceivedAt),
            "seconds" => x.GradeSeconds.CompareTo(y.GradeSeconds),
            "detail" => (x.QuestionGrades.Count == 0 ? 0 : 1).CompareTo(y.QuestionGrades.Count == 0 ? 0 : 1),
            _ => NoOf(x).CompareTo(NoOf(y)),
        };
        if (c == 0) c = NoOf(x).CompareTo(NoOf(y));
        if (c == 0) c = x.PageNo.CompareTo(y.PageNo);   // 同一个学生的多页按页序排
        if (c == 0) c = x.Seq.CompareTo(y.Seq);
        return c * dir;
    }

    private static int NoOf(ReceivedPaper p) =>
        int.TryParse(p.StudentNo, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;
}
