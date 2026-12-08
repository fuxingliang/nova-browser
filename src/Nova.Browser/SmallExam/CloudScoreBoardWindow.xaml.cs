using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Nova.Browser;

/// <summary>
/// 成绩看板：老师按「学校（登录单位）/ 年级 / 科目 / 老师 / 班级」查看云端成绩。
/// 宏观到班级整体与逐题得分率，微观到每名学生的每一题；双击学生看历次对比与建议。
/// 能看到哪些场次由服务端按职务（备课组长 / 年级教学干事 / 教务干事）与任教范围决定。
/// </summary>
public partial class CloudScoreBoardWindow : Window
{
    private const string AllGrade = "全部年级";
    private const string AllSubject = "全部科目";
    private const string AllTeacher = "全部老师";
    private const string AllClass = "全部班级";

    private sealed record TeacherItem(int UserNo, string Name)
    {
        public override string ToString() => UserNo == 0 ? Name : Name;
    }

    private sealed record ClassItem(string ClassId, string ClassName)
    {
        public override string ToString() => ClassId.Length == 0 ? ClassName : ClassName;
    }

    /// <summary>班级整体列表的一行；ClassName 为空 = 全部班级。</summary>
    private sealed record ClassRow(string ClassName, string Display);

    private List<SmallExamCloud.CloudExam> _all = [];
    private SmallExamCloud.ScoreScope? _scope;
    private SmallExamCloud.ExamDetail? _detail;
    private bool _loading;
    /// <summary>程序化设置班级列表（考试切换时）抑制筛选事件。</summary>
    private bool _settingClassList;

    public CloudScoreBoardWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        var org = CampusAuth.Shared.OrgName;
        HeaderText.Text = org.Length > 0
            ? $"成绩看板 · {org} · 按 年级 / 科目 / 老师 / 班级"
            : "成绩看板 · 按 学校 / 年级 / 科目 / 老师 / 班级";
        Loaded += async (_, _) => await LoadAllAsync();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAllAsync();

    private async void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        ApplyFilter();
        await LoadOverviewAsync();
    }

    private async Task LoadAllAsync()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            ListStatus.Text = "正在读取云端成绩…";
            if (!CampusAuth.Shared.IsLoggedIn)
            {
                ListStatus.Text = "未登录校园账号：先在设置里登录，才能查看云端成绩。";
                return;
            }

            var scope = await SmallExamCloud.ScopeAsync();
            if (scope.Ok) _scope = scope;

            var (ok, error, exams) = await SmallExamCloud.ListScoresAsync();
            if (!ok)
            {
                ListStatus.Text = "读取失败：" + CampusAuth.ErrorText(error);
                return;
            }
            _all = exams;
            RebuildFilters();
            ApplyFilter();
            await LoadOverviewAsync();
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>年级 / 科目 / 老师 / 班级下拉：数据来自已上传场次与本校班级目录。</summary>
    private void RebuildFilters()
    {
        var grade = (GradeBox.SelectedItem as string) ?? AllGrade;
        var subject = (SubjectBox.SelectedItem as string) ?? AllSubject;
        var teacher = (TeacherBox.SelectedItem as TeacherItem)?.UserNo ?? 0;
        var classId = (ClassBox.SelectedItem as ClassItem)?.ClassId ?? "";

        var grades = _all.Select(x => x.Grade).Where(x => x.Length > 0).Distinct().OrderBy(x => x).ToList();
        var subjects = _all.Select(x => x.Subject).Where(x => x.Length > 0).Distinct().OrderBy(x => x).ToList();

        var teachers = _all
            .Select(x => new TeacherItem(x.OwnerUserNo, x.OwnerName.Length > 0 ? x.OwnerName : $"账号 {x.OwnerUserNo}"))
            .GroupBy(x => x.UserNo).Select(g => g.First())
            .OrderBy(x => x.Name)
            .ToList();
        if (teachers.Count <= 1 && _scope is not null)
            teachers = _scope.Teachers.Select(t => new TeacherItem(t.UserNo,
                t.Name.Length > 0 ? t.Name : $"账号 {t.UserNo}")).ToList();

        var classes = new List<ClassItem> { new("", AllClass) };
        if (_scope is not null)
            classes.AddRange(_scope.AllClasses
                .Where(c => c.ClassName.Length > 0)
                .Select(c => new ClassItem(c.ClassId, c.ClassName))
                .Distinct());
        else
            classes.AddRange(_all
                .SelectMany(x => x.ClassIds)
                .Where(x => x.Length > 0)
                .Distinct()
                .Select(x => new ClassItem(x, x)));

        _loading = true;
        GradeBox.ItemsSource = new[] { AllGrade }.Concat(grades).ToList();
        SubjectBox.ItemsSource = new[] { AllSubject }.Concat(subjects).ToList();
        TeacherBox.ItemsSource = new[] { new TeacherItem(0, AllTeacher) }.Concat(teachers).ToList();
        ClassBox.ItemsSource = classes;
        GradeBox.SelectedItem = GradeBox.Items.Contains(grade) ? grade : AllGrade;
        SubjectBox.SelectedItem = SubjectBox.Items.Contains(subject) ? subject : AllSubject;
        TeacherBox.SelectedItem = TeacherBox.Items.Cast<TeacherItem>().FirstOrDefault(t => t.UserNo == teacher)
                                 ?? TeacherBox.Items[0];
        ClassBox.SelectedItem = classes.FirstOrDefault(c => c.ClassId == classId) ?? classes[0];
        _loading = false;

        if (_scope is not null)
        {
            var org = _scope.OrgName.Length > 0 ? _scope.OrgName : "本校";
            HeaderText.Text = $"成绩看板 · {org} · {_scope.AccessSummary}";
        }
    }

    private void ApplyFilter()
    {
        var grade = (GradeBox.SelectedItem as string) ?? AllGrade;
        var subject = (SubjectBox.SelectedItem as string) ?? AllSubject;
        var teacher = (TeacherBox.SelectedItem as TeacherItem)?.UserNo ?? 0;
        var classId = (ClassBox.SelectedItem as ClassItem)?.ClassId ?? "";
        var kw = (KeywordBox.Text ?? "").Trim();
        var items = _all.Where(x =>
                (grade == AllGrade || x.Grade == grade)
                && (subject == AllSubject || x.Subject == subject)
                && (teacher == 0 || x.OwnerUserNo == teacher)
                && (classId.Length == 0 || x.ClassIds.Contains(classId))
                && (kw.Length == 0 || (x.Name + x.ClassNames + x.Subject + x.OwnerName)
                    .Contains(kw, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        ExamList.ItemsSource = items;
        ListStatus.Text = items.Count == 0 ? "没有符合条件的场次。" : $"共 {items.Count} 场（云端可见）";
        if (items.Count > 0 && ExamList.SelectedItem is null) ExamList.SelectedIndex = 0;
    }

    /// <summary>本校总览：年级/科目/班级/老师 的场次与人次、均分与得分率。</summary>
    private async Task LoadOverviewAsync()
    {
        if (!CampusAuth.Shared.IsLoggedIn) return;
        var grade = GradeBox.SelectedItem as string ?? AllGrade;
        var subject = SubjectBox.SelectedItem as string ?? AllSubject;
        var ov = await SmallExamCloud.OverviewAsync(
            grade == AllGrade ? "" : grade, subject == AllSubject ? "" : subject);
        if (!ov.Ok)
        {
            OverviewSummary.Text = "";
            return;
        }
        var classCount = ov.Classes.Count;
        var best = ov.Classes.OrderByDescending(c => c.Rate).FirstOrDefault();
        OverviewSummary.Text =
            $"本校总览：{ov.TotalExams} 场 · {ov.TotalStudents} 人次 · {classCount} 个班"
            + (best is not null ? $" · 最高得分率 {best.Label}（{best.Rate:0.#}%）" : "")
            + (ov.AccessSummary.Length > 0 ? "\n" + ov.AccessSummary : "");
    }

    private async void ExamList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ExamList.SelectedItem is not SmallExamCloud.CloudExam exam) return;
        ExamTitle.Text = exam.Display;
        OverviewText.Text = "正在读取明细…";
        ClassList.ItemsSource = null;
        QuestionList.ItemsSource = null;
        StudentList.ItemsSource = null;
        SuggestionText.Text = "";
        StudentQuestionsText.Text = "";
        ImageButton.IsEnabled = false;
        HistoryList.Visibility = Visibility.Collapsed;
        HistorySuggest.Text = "";
        HistoryHint.Text = "选中一名学生后双击，可看他的历次考试与趋势建议。";

        var d = await SmallExamCloud.ExamDetailAsync(exam.ExamId);
        if (!d.Ok)
        {
            OverviewText.Text = "读取失败：" + CampusAuth.ErrorText(d.Error);
            return;
        }
        _detail = d;
        var info = d.Exam;
        var accessNote = d.Access switch
        {
            "owner" => "我上传的（可改）",
            "school" => "教务干事视角 · 全校可见",
            "grade" => "年级干事视角 · 本年级可见",
            "lead" => "备课组长视角 · 本年级本科目可见",
            "subject" => "任课老师视角 · 同年级汇总 + 本人班级明细",
            _ => "",
        };
        OverviewText.Text =
            $"{(info is null ? "" : (info.Grade.Length > 0 ? info.Grade + " · " : ""))}"
            + $"{(info is null || info.Subject.Length == 0 ? "未填科目" : info.Subject)}"
            + $" · {(info is null || info.Date.Length == 0 ? "未填日期" : info.Date)}"
            + $" · {(info is null ? "" : info.ClassNames)}"
            + $"\n{(info is null || info.OwnerName.Length == 0 ? "" : info.OwnerName + " 老师上传 · ")}"
            + $"{accessNote}"
            + $"\n全卷均分 {d.OverallAvg:0.#}/{d.OverallFull:0.#}（得分率 {d.OverallRate:0.#}%）· {d.Students.Count} 人"
            + (d.DetailLimited ? "（每生明细仅显示本人任教的班级）" : "");
        PopulateClassList(d);
        QuestionList.ItemsSource = d.Questions;
        SuggestionText.Text = d.Suggestions.Count > 0 ? "教学建议：" + string.Join(" ", d.Suggestions) : "";
    }

    /// <summary>
    /// 班级整体列表：第一行「全部班级」，其余每班一行。
    /// 点某个班只显示这个班的学生，再点「全部班级」恢复。
    /// </summary>
    private void PopulateClassList(SmallExamCloud.ExamDetail d)
    {
        var rows = new List<ClassRow>
        {
            new("", $"全部班级 · {d.Students.Count} 人 · 均分 {d.OverallAvg:0.#} · 得分率 {d.OverallRate:0.#}%"),
        };
        rows.AddRange(d.Classes.Select(c => new ClassRow(c.ClassName, c.Display)));

        _settingClassList = true;
        try
        {
            ClassList.ItemsSource = rows;
            ClassList.SelectedIndex = 0;
        }
        finally
        {
            _settingClassList = false;
        }
        ApplyClassFilter("");
    }

    private void ClassList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingClassList || _detail is null) return;
        if (ClassList.SelectedItem is not ClassRow row) return;
        ApplyClassFilter(row.ClassName);
    }

    /// <summary>按班级筛选下方学生列表；className 为空 = 全部班级。</summary>
    private void ApplyClassFilter(string className)
    {
        if (_detail is not { } d) return;
        var all = d.Students.OrderBy(x => x.ClassName).ThenBy(x => x.Rank).ToList();
        var shown = className.Length == 0
            ? all
            : all.Where(x => string.Equals(x.ClassName, className, StringComparison.Ordinal)).ToList();

        StudentList.ItemsSource = shown;
        StudentList.SelectedItem = null;
        StudentQuestionsText.Text = "";
        ImageButton.IsEnabled = false;
        HistoryList.Visibility = Visibility.Collapsed;
        HistorySuggest.Text = "";
        HistoryHint.Text = className.Length == 0
            ? "选中一名学生后双击，可看他的历次考试与趋势建议。"
            : $"{className}：{shown.Count} 人。选中学生后双击看历次对比。";
        StudentSectionTitle.Text = className.Length == 0
            ? "学生（双击看历次对比）"
            : $"学生 · {className}（{shown.Count} 人，双击看历次对比）";
    }

    /// <summary>选中学生：在下方列出本次考试的逐题得分（微观到每一题）。</summary>
    private void StudentList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StudentList.SelectedItem is not SmallExamCloud.ExamStudent stu)
        {
            StudentQuestionsText.Text = "";
            ImageButton.IsEnabled = false;
            return;
        }
        var parts = stu.Detail.Select(d => $"{d.No}题 {d.Score:0.#}/{d.Max:0.#}（{d.Rate:0.#}%）");
        StudentQuestionsText.Text = "本次逐题：" + string.Join(" · ", parts);

        var hasKey = stu.ScoreKey.Length > 0 || stu.StudentKey.Length > 0;
        var hasCloud = hasKey && stu.ArchivePages.Count > 0;
        var hasLocal = _detail?.Exam is { } ex && LocalArchiveFiles(stu, ex).Count > 0;
        ImageButton.IsEnabled = hasLocal || (hasCloud && CampusAuth.Shared.IsLoggedIn);
        ImageButton.ToolTip = hasLocal
            ? "查看本机已生成的批改图（在应用内打开）"
            : hasCloud
                ? "从云端取这张批改图并在应用内打开（不会再跳浏览器）"
                : "这场考试没有存档批改图：上传成绩时未勾选「同时把批改图存到云端」";
    }

    /// <summary>本机已生成的这名学生的批改图（多页按页序）。</summary>
    private List<(string Label, string Path)> LocalArchiveFiles(
        SmallExamCloud.ExamStudent stu, SmallExamCloud.CloudExam exam)
    {
        var files = new List<(string Label, string Path)>();
        try
        {
            var session = SmallExamStore.Sessions.FirstOrDefault(s => s.CloudExamId == exam.ExamId || s.Id == exam.ExamId);
            if (session is null) return files;
            var papers = session.Papers
                .Where(p => (stu.ClassName.Length == 0 || p.ClassName.Length == 0 || p.ClassName == stu.ClassName)
                            && ((stu.No.Length > 0 && p.StudentNo == stu.No)
                                || (stu.Name.Length > 0 && p.StudentName == stu.Name)))
                .OrderBy(p => p.PageNo)
                .ToList();
            foreach (var p in papers)
            {
                var path = SmallExamAnnotate.FileFor(session.Id, p);
                if (File.Exists(path)) files.Add(($"{p.WhoText} · {p.PageText}", path));
            }
        }
        catch
        {
            // 本机目录读不到就只走云端
        }
        return files;
    }

    /// <summary>
    /// 看批改图：本机优先；本机没有就从云端逐页取到临时目录，
    /// 用项目内的 CropPreviewWindow 直接显示（不再把 URL 交给浏览器）。
    /// </summary>
    private async void ImageButton_Click(object sender, RoutedEventArgs e)
    {
        if (StudentList.SelectedItem is not SmallExamCloud.ExamStudent stu) return;
        if (_detail?.Exam is not { } exam) return;

        // ① 本机优先：同一场次在本机有答卷、且已生成批改图 → 直接看本地图
        var local = LocalArchiveFiles(stu, exam);
        if (local.Count > 0)
        {
            new CropPreviewWindow(local, $"{stu.Display} · 批改图", this, "批改图", decodeWidth: 600)
                .ShowDialog();
            return;
        }

        // ② 本机没有 → 云端逐页取到临时目录，应用内翻页查看
        var key = stu.ScoreKey.Length > 0 ? stu.ScoreKey : stu.StudentKey;
        if (key.Length == 0)
        {
            HistoryHint.Text = "这名学生没有可用于取图的成绩标识。";
            return;
        }
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            HistoryHint.Text = "未登录校园账号：只能看本机批改图。";
            return;
        }

        var examId = stu.ExamId.Length > 0 ? stu.ExamId : exam.ExamId;
        var pages = stu.ArchivePages.Count > 0
            ? stu.ArchivePages.Distinct().OrderBy(x => x).ToList()
            : [1];
        HistoryHint.Text = pages.Count > 1
            ? $"正在从云端取 {pages.Count} 页批改图…"
            : "正在从云端取批改图…";

        var dir = Path.Combine(Path.GetTempPath(), "NovaArchive", SafeName(examId), SafeName(key));
        var files = new List<(string Label, string Path)>();
        var missing = 0;
        foreach (var page in pages)
        {
            var path = Path.Combine(dir, $"p{page}.jpg");
            if (!File.Exists(path))
            {
                var bytes = await SmallExamCloud.ArchiveImageBytesAsync(examId, key, page);
                if (bytes is null) { missing++; continue; }
                try
                {
                    Directory.CreateDirectory(dir);
                    await File.WriteAllBytesAsync(path, bytes);
                }
                catch
                {
                    missing++;
                    continue;
                }
            }
            files.Add(($"第 {page} 页", path));
        }

        if (files.Count > 0)
        {
            try
            {
                new CropPreviewWindow(files, $"{stu.Display} · 批改图", this, "批改图", decodeWidth: 600)
                    .ShowDialog();
                HistoryHint.Text = missing > 0
                    ? $"已打开 {files.Count} 页批改图；另有 {missing} 页没取到。"
                    : $"已从云端打开 {files.Count} 页批改图。";
            }
            catch (Exception ex)
            {
                HistoryHint.Text = "打开批改图失败：" + ex.GetBaseException().Message;
            }
            return;
        }

        HistoryHint.Text = stu.ArchivePages.Count == 0
            ? "这场考试没有批改图：上传成绩时未勾选「同时把批改图存到云端」。"
            : "批改图没取到：可能未上传或没有查看权限。";
    }

    /// <summary>把场次 Id / key 变成安全的目录名。</summary>
    private static string SafeName(string text)
    {
        var s = (text ?? "").Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Length > 0 ? s : "x";
    }

    private async void StudentList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (StudentList.SelectedItem is not SmallExamCloud.ExamStudent stu) return;
        HistoryHint.Text = $"正在读取 {stu.Display} 的历次成绩…";
        var h = await SmallExamCloud.StudentHistoryAsync(stu.StudentKey);
        if (!h.Ok)
        {
            HistoryHint.Text = "读取失败：" + CampusAuth.ErrorText(h.Error);
            return;
        }
        HistoryList.ItemsSource = h.Exams;
        HistoryList.Visibility = h.Exams.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryHint.Text = h.Exams.Count == 0
            ? "这个学生还没有历次记录（只有最近一场上过云）。"
            : $"{stu.Display} 的历次考试（共 {h.Exams.Count} 次，旧 → 新）：";
        var trend = h.Trend is double t ? $"最近一次比上次 {t:+0.#;-0.#;0} 个百分点。" : "";
        HistorySuggest.Text = (trend + " " + string.Join(" ", h.Suggestions)).Trim();
    }
}
