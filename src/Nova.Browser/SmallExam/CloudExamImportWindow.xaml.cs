using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Nova.Browser;

/// <summary>
/// 云端成绩 → 小考线：把别的电脑 / 手机上传的成绩与批改图下载到本机场次。
/// <para>
/// 合并口径（老师拍板）：按 <b>班级 + 学号 + 姓名</b> 去重——本机已有的以本机为准，
/// 缺的学生补进来、缺的批改图从云端取。这样两台电脑各阅一部分班，也能合成同一张阅卷列表。
/// </para>
/// </summary>
public partial class CloudExamImportWindow : Window
{
    /// <summary>左侧「云端场次」列表的一行。</summary>
    private sealed class ExamRow
    {
        public SmallExamCloud.CloudExam Exam { get; init; } = new();
        public string Name => Exam.Name.Length > 0 ? Exam.Name : "未命名考试";
        public string Meta =>
            string.Join(" · ", new[] { Exam.Grade, Exam.Subject, Exam.Date }.Where(x => x.Length > 0))
            + $" · {Exam.StudentCount} 人";
        public string Sub => (Exam.ClassNames.Length > 0 ? Exam.ClassNames : "未登记班级")
                             + " · " + Exam.OwnerText
                             + (Exam.AccessText.Length > 0 ? " · " + Exam.AccessText : "");
    }

    /// <summary>右侧学生明细的一行。</summary>
    private sealed class StudentRow
    {
        public string ClassName { get; init; } = "";
        public string No { get; init; } = "";
        public string Name { get; init; } = "";
        public string ScoreText { get; init; } = "";
        public string PagesText { get; init; } = "";
    }

    private sealed record MergeStats(int Added, int Updated, int Images, int Failed);

    private readonly SmallExamWindow _host;
    private readonly SmallExamSession? _target;
    private List<ExamRow> _all = [];
    private SmallExamCloud.ExamDetail? _detail;
    private string _detailExamId = "";
    private bool _busy;

    public CloudExamImportWindow(SmallExamWindow host, SmallExamSession? target)
    {
        InitializeComponent();
        Owner = host;
        _host = host;
        _target = target;
        TargetText.Text = target is null
            ? "本机还没有打开场次：点「新建场次并下载」会自动建一场并导入。"
            : $"将合并到本机场次：{target.Name}"
              + (target.MetaText.Length > 0 ? $"（{target.MetaText}）" : "")
              + $" · 现有 {target.Papers.Count} 页";
        MergeButton.IsEnabled = target is not null;
        CreateButton.IsEnabled = false;
        Loaded += async (_, _) => await LoadAsync();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ExamsList is null || _all.Count == 0) return;
        ApplyFilter();
    }

    private async Task LoadAsync()
    {
        if (_busy) return;
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            StatusText.Text = "未登录校园账号：先在设置里登录，才能读取云端成绩。";
            return;
        }
        _busy = true;
        RefreshButton.IsEnabled = false;
        try
        {
            StatusText.Text = "正在读取云端场次…";
            var (ok, error, exams) = await SmallExamCloud.ListScoresAsync();
            if (!ok)
            {
                StatusText.Text = "读取失败：" + CampusAuth.ErrorText(error);
                return;
            }
            _all = exams
                .OrderByDescending(e => e.Date)
                .ThenBy(e => e.Grade)
                .ThenBy(e => e.Subject)
                .ThenBy(e => e.Name)
                .Select(e => new ExamRow { Exam = e })
                .ToList();
            ApplyFilter();
            StatusText.Text = _all.Count == 0
                ? "云端还没有成绩场次：电脑端判分完成后会自动上传（也可在「更多 ▾ → 成绩上云与家长绑定」手动上传）。"
                : "左侧选中一场可预览；确认无误后点「下载并合并到本场」。";
        }
        finally
        {
            _busy = false;
            RefreshButton.IsEnabled = true;
        }
    }

    /// <summary>按关键词过滤场次，并尽量保留当前选中项。</summary>
    private void ApplyFilter()
    {
        var q = (FilterBox.Text ?? "").Trim();
        IEnumerable<ExamRow> rows = _all;
        if (q.Length > 0)
            rows = rows.Where(r =>
                r.Exam.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Exam.Grade.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Exam.Subject.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Exam.ClassNames.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Exam.OwnerName.Contains(q, StringComparison.OrdinalIgnoreCase));
        var list = rows.ToList();
        var keep = (ExamsList.SelectedItem as ExamRow)?.Exam.ExamId ?? "";
        ExamsList.ItemsSource = list;
        ListHint.Text = q.Length > 0 ? $"筛出 {list.Count} / {_all.Count} 场" : $"共 {_all.Count} 场";
        if (list.Count > 0)
            ExamsList.SelectedItem = list.FirstOrDefault(x => x.Exam.ExamId == keep) ?? list[0];
        else
        {
            _detail = null;
            StudentsList.ItemsSource = null;
            SummaryTitle.Text = "没有匹配的场次";
            SummaryMeta.Text = "";
            SummaryLine.Text = "";
            CreateButton.IsEnabled = false;
        }
    }

    private async void ExamsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ExamsList.SelectedItem is not ExamRow row) return;
        var exam = row.Exam;
        // 过滤时列表重建会再次触发本事件：同一场就不重复读云端明细
        if (exam.ExamId == _detailExamId && _detail is not null) return;
        _detailExamId = exam.ExamId;
        _detail = null;
        CreateButton.IsEnabled = false;
        SummaryTitle.Text = row.Name;
        SummaryMeta.Text = row.Meta + " · " + row.Sub;
        SummaryLine.Text = "正在读取成绩明细…";
        StudentsList.ItemsSource = null;

        var d = await SmallExamCloud.ExamDetailAsync(exam.ExamId);
        if (_detailExamId != exam.ExamId) return;   // 选得快，丢弃过期结果
        if (!d.Ok)
        {
            _detailExamId = "";
            SummaryLine.Text = "读取失败：" + CampusAuth.ErrorText(d.Error);
            StatusText.Text = SummaryLine.Text;
            return;
        }
        _detail = d;
        CreateButton.IsEnabled = true;
        StudentsList.ItemsSource = d.Students
            .Select(s => new StudentRow
            {
                ClassName = s.ClassName,
                No = s.No,
                Name = s.Name.Length > 0 ? s.Name : "（未识别）",
                ScoreText = s.Full > 0 ? $"{s.Total:0.#} / {s.Full:0.#} · {s.Rate:0.#}%" : $"{s.Total:0.#}",
                PagesText = s.ArchivePages.Count > 0 ? $"{s.ArchivePages.Count} 张" : "无",
            })
            .ToList();
        SummaryLine.Text = $"{d.Students.Count} 人 · 均分 {d.OverallAvg:0.#} · 得分率 {d.OverallRate:0.#}%"
                           + (d.Merged > 1 ? $" · 已合并 {d.Merged} 场" : "")
                           + (d.ArchiveCount > 0 ? $" · 批改图 {d.ArchiveCount} 张" : " · 云端没有批改图")
                           + (d.DetailLimited ? " · 只能看本人班级明细" : "");
        StatusText.Text = d.DetailLimited
            ? "注意：你在本场只有任课老师权限，只能导入本人班级的学生。"
            : "确认后点「下载并合并到本场」。";
    }

    private async void MergeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_target is null)
        {
            StatusText.Text = "本机还没有打开场次：请用「新建场次并下载」。";
            return;
        }
        await ImportAsync(_target, created: false);
    }

    private async void CreateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_detail?.Exam is not { } exam) return;
        var name = exam.Name.Length > 0 ? exam.Name : "云端成绩";
        if (MessageBox.Show(this,
                $"新建一个本机场次「{name}」并下载？\n\n建好后会切到新场次；原有场次不受影响。",
                "新建场次并下载", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            != MessageBoxResult.OK) return;

        var session = SmallExamStore.Create(name);
        session.Grade = exam.Grade;
        session.Subject = exam.Subject;
        session.ExamDate = DateTime.TryParse(exam.Date, out var date) ? date : null;
        // 班级名册快照：按云端学生补齐，缺交核对才有依据
        foreach (var group in _detail!.Students.GroupBy(s => s.ClassName))
        {
            if (group.Key.Length == 0) continue;
            session.Classes.Add(new SessionClass
            {
                Name = group.Key,
                ClassId = group.First().ClassId,
                Students = group
                    .Select(s => new RosterStudent { No = s.No, Name = s.Name })
                    .Where(s => s.No.Length > 0 || s.Name.Length > 0)
                    .GroupBy(s => s.No + "\u0001" + s.Name)
                    .Select(g => g.First())
                    .ToList(),
            });
        }
        SmallExamStore.SaveSession(session);
        SmallExamStore.Save();   // 场次索引也要写上，重启后仍能看到
        await ImportAsync(session, created: true);
    }

    private async Task ImportAsync(SmallExamSession session, bool created)
    {
        if (_busy || _detail is not { Ok: true } detail) return;
        _busy = true;
        MergeButton.IsEnabled = false;
        CreateButton.IsEnabled = false;
        try
        {
            StatusText.Text = "正在合并成绩与批改图…";
            var stats = await MergeIntoAsync(session, detail);
            SmallExamStore.SaveSession(session);
            var msg = $"新增 {stats.Added} 人，补充 {stats.Updated} 人，下载批改图 {stats.Images} 张"
                      + (stats.Failed > 0 ? $"，{stats.Failed} 张没取到（可能未上传或没有权限）" : "")
                      + "。";
            StatusText.Text = msg;
            _host.ReloadFromCloudImport(session);
            MessageBox.Show(this, msg + "\n\n小考线的阅卷列表已刷新。",
                created ? "已新建场次并下载" : "已合并到本场",
                MessageBoxButton.OK, MessageBoxImage.Information);
            if (created) Close();
        }
        catch (Exception ex)
        {
            StatusText.Text = "导入失败：" + ex.GetBaseException().Message;
        }
        finally
        {
            _busy = false;
            MergeButton.IsEnabled = _target is not null;
            CreateButton.IsEnabled = _detail is { Ok: true };
        }
    }

    /// <summary>
    /// 把一场云端成绩合并进本地场次：按题号归页、按 班级+学号+姓名 找本机答卷，
    /// 本机已判分且有原始照片的不覆盖，其余补齐分数与批改图。
    /// </summary>
    private static async Task<MergeStats> MergeIntoAsync(
        SmallExamSession session, SmallExamCloud.ExamDetail detail)
    {
        // 新建场次还没有切割方案：先把云端逐题（题号 / 题型 / 满分）补进方案，
        // 否则成绩统计算不出满分（= 0），所有人都会落进「60 分以下」。
        EnsurePlanFromCloud(session, detail);

        // 题号 → 本机题目 / 页码（有切割方案时才能准确拆到每页）
        var qByNo = new Dictionary<string, ExamQuestion>(StringComparer.Ordinal);
        var pageOfNo = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var page in session.Plan.Pages)
            foreach (var q in page.Questions)
            {
                var no = (q.No ?? "").Trim();
                if (no.Length == 0 || qByNo.ContainsKey(no)) continue;
                qByNo[no] = q;
                pageOfNo[no] = page.Index;
            }
        var planPages = Math.Max(1, session.Plan.PageCount);
        var nextSeq = (session.Papers.Count == 0 ? 0 : session.Papers.Max(p => p.Seq)) + 1;

        var added = 0;
        var updated = 0;
        var images = 0;
        var failed = 0;

        foreach (var stu in detail.Students)
        {
            if (stu.No.Length == 0 && stu.Name.Length == 0) continue;

            var pageCount = planPages;
            if (stu.ArchivePages.Count > 0) pageCount = Math.Max(pageCount, stu.ArchivePages.Max());

            var pageScores = new Dictionary<int, int>();
            var pageGrades = new Dictionary<int, List<QuestionGrade>>();
            foreach (var item in stu.Detail)
            {
                var no = (item.No ?? "").Trim();
                var page = no.Length > 0 && pageOfNo.TryGetValue(no, out var p) ? p : 1;
                pageScores[page] = (pageScores.TryGetValue(page, out var cur) ? cur : 0) + Round(item.Score);
                if (!pageGrades.TryGetValue(page, out var list)) pageGrades[page] = list = [];
                qByNo.TryGetValue(no, out var q);
                list.Add(new QuestionGrade
                {
                    Qid = q?.Qid ?? "",
                    No = no,
                    MaxScore = Round(item.Max),
                    Score = Round(item.Score),
                });
            }
            // 云端没有逐题、或题号对不上本机方案：差额补到第 1 页，保证总分一致
            var total = Round(stu.Total);
            var sum = pageScores.Values.Sum();
            if (sum != total)
            {
                pageScores[1] = (pageScores.TryGetValue(1, out var first) ? first : 0) + (total - sum);
                if (!pageGrades.ContainsKey(1))
                    pageGrades[1] = [new QuestionGrade { No = "合计", MaxScore = Round(stu.Full), Score = total }];
            }

            var anyNew = false;
            var anyUpdated = false;
            for (var page = 1; page <= pageCount; page++)
            {
                var paper = session.Papers.FirstOrDefault(p => SameStudent(p, stu) && p.PageNo == page);
                if (paper is null)
                {
                    paper = new ReceivedPaper
                    {
                        Seq = nextSeq++,
                        ClassId = ClassIdOf(session, stu),
                        ClassName = stu.ClassName,
                        StudentNo = stu.No,
                        StudentName = stu.Name,
                        PageNo = page,
                        ReceivedAt = DateTime.Now,
                        InfoNote = "云端同步",
                        Stage = SmallExamScorePayload.StageGraded,
                    };
                    session.Papers.Add(paper);
                    ApplyCloudScore(paper, pageScores, pageGrades, page, detail);
                    anyNew = true;
                }
                else if (paper.Stage == SmallExamScorePayload.StageGraded && paper.ImageFile.Length > 0)
                {
                    // 本机已判分、且有原始照片：以本机为准，不覆盖
                }
                else
                {
                    ApplyCloudScore(paper, pageScores, pageGrades, page, detail);
                    anyUpdated = true;
                }
            }
            if (anyNew) added++;
            else if (anyUpdated) updated++;

            // 批改图：本机没有存档就下载（多页逐张取）
            if (stu.ArchivePages.Count == 0) continue;
            var examId = stu.ExamId.Length > 0 ? stu.ExamId : detail.Exam?.ExamId ?? "";
            var key = stu.ScoreKey.Length > 0 ? stu.ScoreKey : stu.StudentKey;
            foreach (var page in stu.ArchivePages)
            {
                var paper = session.Papers.FirstOrDefault(p => SameStudent(p, stu) && p.PageNo == page);
                if (paper is null) continue;
                var path = SmallExamAnnotate.FileFor(session.Id, paper);
                if (File.Exists(path)) continue;
                var bytes = await SmallExamCloud.ArchiveImageBytesAsync(examId, key, page);
                if (bytes is null)
                {
                    failed++;
                    continue;
                }
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await File.WriteAllBytesAsync(path, bytes);
                    images++;
                }
                catch
                {
                    failed++;
                }
            }
        }
        return new MergeStats(added, updated, images, failed);
    }

    /// <summary>
    /// 云端导入的场次本机可能还没有切割方案（新建的场次）：把云端逐题（题号 / 题型 / 满分）
    /// 补进方案，成绩统计才能算出满分、得分率与逐题得分率。已有方案不动，只补缺的题与缺的满分。
    /// </summary>
    private static void EnsurePlanFromCloud(SmallExamSession session, SmallExamCloud.ExamDetail detail)
    {
        var cloud = new List<(string No, string Label, double Max)>();
        foreach (var q in detail.Questions)
        {
            var no = (q.No ?? "").Trim();
            if (no.Length > 0) cloud.Add((no, (q.Label ?? "").Trim(), q.Max));
        }
        if (cloud.Count == 0)
        {
            // 云端没有题目汇总时，从任意一名学生的逐题明细里取题表
            var stu = detail.Students.FirstOrDefault(s => s.Detail.Count > 0);
            if (stu is not null)
                foreach (var q in stu.Detail)
                {
                    var no = (q.No ?? "").Trim();
                    if (no.Length > 0) cloud.Add((no, (q.Label ?? "").Trim(), q.Max));
                }
        }
        if (cloud.Count == 0) return;
        if (session.Plan.Pages.Count == 0)
            session.Plan.Pages.Add(new ExamPage { Index = 1, Name = "第1页" });
        var existing = new Dictionary<string, ExamQuestion>(StringComparer.Ordinal);
        foreach (var q in session.Plan.AllQuestions)
            if ((q.No ?? "").Trim().Length > 0) existing[q.No.Trim()] = q;
        var page1 = session.Plan.PageAt(1) ?? session.Plan.Pages[0];
        foreach (var (no, label, max) in cloud)
        {
            if (existing.TryGetValue(no, out var q))
            {
                if (q.MaxScore <= 0 && max > 0) q.MaxScore = (int)Math.Round(max);
                continue;
            }
            page1.Questions.Add(new ExamQuestion
            {
                No = no,
                Kind = QuestionKinds.All.Contains(label) ? label : QuestionKinds.Solve,
                MaxScore = (int)Math.Round(max),
            });
        }
    }

    /// <summary>把某一页的云端分数写进本地答卷（同时重算逐题得分索引，导出成绩表才对得上）。</summary>
    private static void ApplyCloudScore(ReceivedPaper paper, Dictionary<int, int> pageScores,
        Dictionary<int, List<QuestionGrade>> pageGrades, int page, SmallExamCloud.ExamDetail detail)
    {
        var grades = pageGrades.TryGetValue(page, out var gs) ? gs : new List<QuestionGrade>();
        paper.QuestionGrades = grades;
        paper.ScoresByQuestion.Clear();
        foreach (var g in grades)
            if (g.Qid.Length > 0 && g.Score is int score) paper.ScoresByQuestion[g.Qid] = score;
        paper.Score = pageScores.TryGetValue(page, out var s) ? s : 0;
        paper.ItemsText = string.Join(" · ", grades
            .Where(g => g.No.Length > 0 && g.No != "合计")
            .Select(g => $"{g.No} {g.ScoreText}"));
        paper.Reason = detail.Exam is { OwnerName.Length: > 0 } ex
            ? $"云端同步（{ex.OwnerName} 老师上传）"
            : "云端同步";
        paper.Stage = SmallExamScorePayload.StageGraded;
        paper.Error = "";
    }

    /// <summary>同一个学生：班级（两边都有时）+ 学号优先，其次姓名。</summary>
    private static bool SameStudent(ReceivedPaper paper, SmallExamCloud.ExamStudent stu)
    {
        if (stu.ClassName.Length > 0 && paper.ClassName.Length > 0
            && !string.Equals(paper.ClassName.Trim(), stu.ClassName.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (stu.No.Length > 0 && paper.StudentNo.Length > 0)
            return string.Equals(paper.StudentNo.Trim(), stu.No.Trim(), StringComparison.OrdinalIgnoreCase);
        if (stu.Name.Length > 0 && paper.StudentName.Length > 0)
            return string.Equals(paper.StudentName.Trim(), stu.Name.Trim(), StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private static string ClassIdOf(SmallExamSession session, SmallExamCloud.ExamStudent stu)
    {
        if (stu.ClassId.Length > 0 && session.Classes.Any(c => c.ClassId == stu.ClassId)) return stu.ClassId;
        return session.Classes.FirstOrDefault(c => c.Name == stu.ClassName)?.ClassId ?? stu.ClassId;
    }

    private static int Round(double value) => (int)Math.Round(value);
}
