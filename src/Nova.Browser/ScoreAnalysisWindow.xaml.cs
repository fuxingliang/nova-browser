using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Nova.Browser;

/// <summary>
/// 成绩与学情：本机已判分场次 + 云端（本账号可见的全部场次）。
/// 按 年级 / 科目 / 老师 / 班级 筛选，统计平均分、及格率、分数段、题目得分率与学生成绩。
/// 只读展示，不改动任何场次数据；「立即同步」把本机场次推到云端。
/// </summary>
public partial class ScoreAnalysisWindow : Window
{
    private const string AllGrade = "全部年级";
    private const string AllSubject = "全部科目";
    private const string AllTeacher = "全部老师";
    private const string AllClass = "全部班级";
    private const string NoneClass = "未分班";

    private sealed class SessionItem
    {
        public SmallExamSession? Local { get; init; }
        public SmallExamCloud.CloudExam? Cloud { get; set; }
        public string Grade { get; init; } = "";
        public string Subject { get; init; } = "";
        public int TeacherNo { get; init; }
        public string TeacherName { get; init; } = "";
        public string Display { get; init; } = "";
        public string SyncText { get; set; } = "";
        public override string ToString() => Display;
    }

    private sealed record TeacherItem(int UserNo, string Name)
    {
        public override string ToString() => UserNo == 0 ? Name : $"{Name}（{UserNo}）";
    }

    private sealed class BucketRow
    {
        public string Label { get; init; } = "";
        public double Percent { get; init; }
        public string CountText { get; init; } = "";
    }

    private sealed class QuestionRow
    {
        public string Title { get; init; } = "";
        public double Rate { get; init; }
        public string RateText { get; init; } = "";
        public bool Low { get; init; }
    }

    private sealed class StudentRow
    {
        public string Name { get; init; } = "";
        public string ClassName { get; init; } = "";
        public string No { get; init; } = "";
        public string ScoreText { get; init; } = "";
        public string RateText { get; init; } = "";
        public string RankText { get; init; } = "";
        public bool HasArchive { get; init; }
        public string ExamId { get; init; } = "";
        public string ArchiveKey { get; init; } = "";
        /// <summary>云端已存档的批改图页码（空 = 没有）。</summary>
        public IReadOnlyList<int> ArchivePages { get; init; } = [];
        public int ArchivePageCount => ArchivePages.Count;
        public double Total { get; init; }
        public double Full { get; init; }
    }

    private sealed record SortOption(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record RankInfo(int ClassRank, int ClassCount, int GradeRank, int GradeCount);

    private static readonly SortOption[] SortOptions =
    [
        new("total", "总分"), new("rate", "得分率"), new("no", "学号"),
        new("name", "姓名"), new("class", "班级"),
    ];

    private static readonly SortOption[] TieOptions =
    [
        new("", "不设"), new("no", "学号"), new("name", "姓名"), new("class", "班级"),
    ];

    private List<SessionItem> _allItems = [];
    private List<SmallExamScorePayload.StudentScore> _rows = [];
    /// <summary>本场全部学生（未按班级下拉过滤），名次按它算。</summary>
    private List<SmallExamScorePayload.StudentScore> _allStudents = [];
    private Dictionary<string, RankInfo> _rankMap = new();
    /// <summary>云端批改图：RowKey → (所属场次, 取图 key, 页码列表)。</summary>
    private Dictionary<string, (string ExamId, string Key, IReadOnlyList<int> Pages)> _cloudArchive = new();
    /// <summary>本机已生成批改图的学生（RowKey）。</summary>
    private HashSet<string> _localArchive = new();
    private string _sortKey = "total";
    private bool _sortDesc = true;
    private string _tieKey = "";
    private bool _loading;
    private int _recomputeVersion;

    // ── 班级页签 ──
    private string _classFilter = AllClass;
    private string _classTabStamp = "";
    private bool _rebuildingClassTabs;

    public ScoreAnalysisWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        SortBox.ItemsSource = SortOptions;
        SortBox.SelectedIndex = 0;
        TieBox.ItemsSource = TieOptions;
        TieBox.SelectedIndex = 0;
        Loaded += async (_, _) => await ReloadAsync();
    }

    // ==================== 读取：本机 + 云端 ====================

    private async Task ReloadAsync()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            StatusText.Text = "正在读取本机与云端成绩…";
            SmallExamStore.Load();
            var me = CampusAuth.Shared;
            var items = SmallExamStore.Sessions
                .Where(s => SmallExamScorePayload.CountGraded(s) > 0)
                .Select(s => new SessionItem
                {
                    Local = s,
                    Grade = s.Grade,
                    Subject = s.Subject,
                    TeacherNo = me.UserNo,
                    TeacherName = me.RealName.Length > 0 ? me.RealName : "我",
                    Display = BuildLocalLabel(s),
                    SyncText = "本机 · " + s.CloudSyncText,
                })
                .ToList();

            ScopeText.Text = me.IsLoggedIn ? "云端：读取中…" : "未登录校园账号：只显示本机场次。";
            if (me.IsLoggedIn)
            {
                var scope = await SmallExamCloud.ScopeAsync();
                if (scope.Ok)
                {
                    ScopeText.Text = (scope.OrgName.Length > 0 ? scope.OrgName : "本校") + " · " + scope.AccessSummary;
                }
                var (ok, error, exams) = await SmallExamCloud.ListScoresAsync();
                if (!ok)
                {
                    ScopeText.Text = "云端读取失败：" + CampusAuth.ErrorText(error);
                }
                else
                {
                    foreach (var e in exams)
                    {
                        var mine = items.FirstOrDefault(x => x.Local is { } s && (s.CloudExamId == e.ExamId || s.Id == e.ExamId));
                        if (mine is not null)
                        {
                            mine.Cloud = e;
                            mine.SyncText = "本机 · 云端版本 " + e.Version;
                            continue;
                        }
                        items.Add(new SessionItem
                        {
                            Cloud = e,
                            Grade = e.Grade,
                            Subject = e.Subject,
                            TeacherNo = e.OwnerUserNo,
                            TeacherName = e.OwnerName,
                            Display = BuildCloudLabel(e),
                            SyncText = "云端 · " + e.OwnerText + " · " + e.AccessText,
                        });
                    }
                }
            }

            _allItems = items
                .OrderByDescending(x => x.Local is { } s ? (s.ExamDate ?? s.CreatedAt) : DateTime.MinValue)
                .ThenByDescending(x => x.Cloud?.UpdatedAt ?? "")
                .ToList();
            RebuildFilters();
            await ApplyFilterAsync();
        }
        finally
        {
            _loading = false;
        }
    }

    private static string BuildLocalLabel(SmallExamSession s)
    {
        var parts = new List<string> { "【本机】" + (s.Name.Length > 0 ? s.Name : "未命名场次") };
        if (s.Grade.Length > 0) parts.Add(s.Grade);
        if (s.Subject.Length > 0) parts.Add(s.Subject);
        if (s.ClassName.Length > 0) parts.Add(s.ClassName);
        parts.Add((s.ExamDate ?? s.CreatedAt).ToString("MM-dd"));
        parts.Add($"{SmallExamScorePayload.CountGraded(s)} 份");
        return string.Join(" · ", parts);
    }

    private static string BuildCloudLabel(SmallExamCloud.CloudExam e)
    {
        var parts = new List<string> { "【云端】" + (e.Name.Length > 0 ? e.Name : "未命名考试") };
        if (e.Grade.Length > 0) parts.Add(e.Grade);
        if (e.Subject.Length > 0) parts.Add(e.Subject);
        if (e.Date.Length > 0) parts.Add(e.Date);
        if (e.OwnerName.Length > 0) parts.Add(e.OwnerName);
        parts.Add($"{e.StudentCount} 人");
        return string.Join(" · ", parts);
    }

    // ==================== 筛选 ====================

    private void RebuildFilters()
    {
        var grade = GradeBox.SelectedItem as string ?? AllGrade;
        var subject = SubjectBox.SelectedItem as string ?? AllSubject;
        var teacher = TeacherBox.SelectedItem as TeacherItem;

        var grades = _allItems.Select(x => x.Grade).Where(x => x.Length > 0).Distinct().OrderBy(x => x).ToList();
        var subjects = _allItems.Select(x => x.Subject).Where(x => x.Length > 0).Distinct().OrderBy(x => x).ToList();
        var teachers = _allItems.Select(x => new TeacherItem(x.TeacherNo, x.TeacherName.Length > 0 ? x.TeacherName : $"账号 {x.TeacherNo}"))
            .GroupBy(x => x.UserNo).Select(g => g.First())
            .OrderBy(x => x.Name).ToList();

        _loading = true;
        GradeBox.ItemsSource = new[] { AllGrade }.Concat(grades).ToList();
        SubjectBox.ItemsSource = new[] { AllSubject }.Concat(subjects).ToList();
        TeacherBox.ItemsSource = new[] { new TeacherItem(0, AllTeacher) }.Concat(teachers).ToList();
        GradeBox.SelectedItem = GradeBox.Items.Contains(grade) ? grade : AllGrade;
        SubjectBox.SelectedItem = SubjectBox.Items.Contains(subject) ? subject : AllSubject;
        TeacherBox.SelectedItem = teacher is not null && teachers.Any(t => t.UserNo == teacher.UserNo)
            ? TeacherBox.Items.Cast<TeacherItem>().First(t => t.UserNo == teacher.UserNo)
            : TeacherBox.Items[0];
        _loading = false;
    }

    private async void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _loading = true;
        try
        {
            await ApplyFilterAsync();
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task ApplyFilterAsync()
    {
        var grade = GradeBox.SelectedItem as string ?? AllGrade;
        var subject = SubjectBox.SelectedItem as string ?? AllSubject;
        var teacher = (TeacherBox.SelectedItem as TeacherItem)?.UserNo ?? 0;
        var list = _allItems.Where(x =>
                (grade == AllGrade || x.Grade == grade)
                && (subject == AllSubject || x.Subject == subject)
                && (teacher == 0 || x.TeacherNo == teacher))
            .ToList();

        var keep = SessionBox.SelectedItem as SessionItem;
        _loading = true;
        SessionBox.ItemsSource = list;
        var same = keep is null ? null : list.FirstOrDefault(x => ReferenceEquals(x.Local, keep.Local)
                                                                 || (x.Cloud is not null && x.Cloud.ExamId == keep.Cloud?.ExamId));
        SessionBox.SelectedItem = same ?? (list.Count > 0 ? list[0] : null);
        _loading = false;

        if (list.Count == 0)
        {
            ClearAll();
            StatusText.Text = _allItems.Count == 0
                ? "还没有成绩：先到「小考线」判分，判完会自动同步到云端。"
                : "没有符合筛选条件的场次。";
            return;
        }
        await RecomputeAsync();
    }

    private async void SessionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        await RecomputeAsync();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await ReloadAsync();

    private async void SyncButton_Click(object sender, RoutedEventArgs e)
    {
        if (SessionBox.SelectedItem is not SessionItem { Local: { } session })
        {
            StatusText.Text = "只有本机场次需要同步；云端场次已经是同步过的。";
            return;
        }
        StatusText.Text = "正在同步到云端…";
        var (ok, error) = await ScoreAutoSync.SyncNowAsync(session);
        StatusText.Text = ok
            ? $"已同步：{session.Name}（云端版本 {session.CloudVer}）"
            : "同步失败：" + CampusAuth.ErrorText(error);
        await ReloadAsync();
    }

    // ==================== 统计 ====================

    private async Task RecomputeAsync()
    {
        var item = SessionBox.SelectedItem as SessionItem;
        if (item is null)
        {
            ClearAll();
            return;
        }
        var version = ++_recomputeVersion;

        List<SmallExamScorePayload.StudentScore> all;
        List<QuestionRow> questions;
        var note = "";
        if (item.Local is { } local)
        {
            all = SmallExamScorePayload.Build(local);
            questions = BuildLocalQuestions(local, all);
            _rankMap = BuildLocalRanks(all);
            _cloudArchive = new();
            _localArchive = new HashSet<string>();
            try
            {
                foreach (var p in local.Papers)
                {
                    if (p.StudentName.Length == 0 && p.StudentNo.Length == 0) continue;
                    if (!File.Exists(SmallExamAnnotate.FileFor(local.Id, p))) continue;
                    _localArchive.Add(RowKey(p.ClassName, p.StudentNo, p.StudentName));
                }
            }
            catch
            {
                // 本机批改图目录读不到就只显示云端图
            }
        }
        else
        {
            var detail = await SmallExamCloud.ExamDetailAsync(item.Cloud!.ExamId);
            if (version != _recomputeVersion) return;
            if (!detail.Ok)
            {
                ClearAll();
                StatusText.Text = "读取云端明细失败：" + CampusAuth.ErrorText(detail.Error);
                return;
            }
            all = detail.Students
                .Select(s => new SmallExamScorePayload.StudentScore(
                    s.ClassId, s.ClassName, s.No, s.Name, s.Total, s.Full,
                    s.Detail.Select(d => new SmallExamScorePayload.QuestionScore(d.No, d.Label, d.Score, d.Max)).ToList()))
                .ToList();
            // 云端名次由服务端按本场全部参考学生算好（含我看不到明细的班）
            _rankMap = detail.Students
                .GroupBy(s => RowKey(s.ClassName, s.No, s.Name))
                .ToDictionary(g => g.Key,
                    g => new RankInfo(g.First().Rank, g.First().ClassCount,
                                      g.First().GradeRank, g.First().GradeCount));
            _cloudArchive = detail.Students
                .Where(s => s.ArchivePages.Count > 0)
                .GroupBy(s => RowKey(s.ClassName, s.No, s.Name))
                .ToDictionary(g => g.Key,
                    g => (g.First().ExamId,
                          g.First().ScoreKey.Length > 0 ? g.First().ScoreKey : g.First().StudentKey,
                          (IReadOnlyList<int>)g.First().ArchivePages));
            _localArchive = new HashSet<string>();
            questions = detail.Questions
                .Select(q => new QuestionRow
                {
                    Title = $"第 {q.No} 题 · {q.Label}" + (q.Max > 0 ? $"（{q.Max:0.#} 分）" : ""),
                    Rate = Math.Clamp(q.Rate, 0, 100),
                    RateText = $"{q.Rate:0}%",
                    Low = q.Rate < 60,
                })
                .OrderBy(r => r.Rate)
                .ToList();
            if (detail.DetailLimited)
                note = "（你只能看同年级本科目的整体汇总；每生明细仅限本人任教的班级）";
            if (detail.Exam is { OwnerName.Length: > 0 } ei && !detail.CanEdit)
                note += $"（{ei.OwnerName} 老师上传，只读）";
        }

        if (version != _recomputeVersion) return;

        _allStudents = all;
        BuildClassFilter(all);
        var className = _classFilter;
        _rows = className == AllClass ? all : all.Where(r => ClassMatches(r.ClassName, className)).ToList();
        if (_rows.Count == 0)
        {
            ClearAll();
            StatusText.Text = (className == AllClass ? "这场考试" : className) + "还没有成绩。" + note;
            return;
        }

        // 云端导入新建的场次可能个别学生缺满分：取有效满分的最大值，别拿 0 当满分把所有人算成不及格
        var full = _rows.Select(r => r.Full).Where(f => f > 0).DefaultIfEmpty(0).Max();
        var average = _rows.Average(r => r.Total);
        var pass = _rows.Count(r => full > 0 && r.Total / full >= 0.6) * 100.0 / _rows.Count;
        var excellent = _rows.Count(r => full > 0 && r.Total / full >= 0.85) * 100.0 / _rows.Count;

        CountValue.Text = _rows.Count.ToString();
        AvgValue.Text = average.ToString("0.#");
        MaxValue.Text = _rows.Max(r => r.Total).ToString("0.#");
        MinValue.Text = _rows.Min(r => r.Total).ToString("0.#");
        PassValue.Text = $"{pass:0}%";
        ExcellentValue.Text = $"{excellent:0}%";

        BucketList.ItemsSource = BuildBuckets(_rows, full);
        QuestionList.ItemsSource = questions;
        RenderStudents();

        var title = item.Local is { } s2 ? s2.Name : (item.Cloud?.Name ?? "");
        StatusText.Text = $"{title} · 满分 {full:0.#} · 参考 {_rows.Count} 人"
                          + (className == AllClass ? "" : $" · {className}")
                          + " · " + item.SyncText + note;
    }

    /// <summary>班级页签：全部 + 本场各班（+ 未分班）；只有一个班时不显示，保持单班界面。</summary>
    private void BuildClassFilter(List<SmallExamScorePayload.StudentScore> all)
    {
        var names = all.Select(r => r.ClassName).Where(n => n.Length > 0)
            .Distinct()
            .OrderBy(n => n, StringComparer.CurrentCulture)
            .ToList();
        var hasNone = all.Any(r => r.ClassName.Length == 0);
        if (_classFilter != AllClass && !ClassMatchesAny(names, hasNone, _classFilter))
            _classFilter = AllClass;

        var multi = names.Count + (hasNone ? 1 : 0) > 1;
        if (!multi) _classFilter = AllClass;
        ClassTabBar.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;

        var stamp = string.Join("\u0001", names)
                    + "|" + (hasNone ? "1" : "0")
                    + "|" + all.Count
                    + "|" + string.Join(",", names.Select(n => all.Count(r => r.ClassName == n)));
        if (stamp != _classTabStamp)
        {
            _classTabStamp = stamp;
            _rebuildingClassTabs = true;
            try
            {
                ClassTabsPanel.Children.Clear();
                AddClassTab(AllClass, AllClass, all.Count, "全部班级合并显示");
                foreach (var name in names)
                    AddClassTab(name, name, all.Count(r => r.ClassName == name), $"{name}：{all.Count(r => r.ClassName == name)} 人");
                if (hasNone)
                {
                    var none = all.Count(r => r.ClassName.Length == 0);
                    AddClassTab(NoneClass, NoneClass, none, $"没有班级信息的学生：{none} 人");
                }
            }
            finally
            {
                _rebuildingClassTabs = false;
            }
        }
        SelectClassTab();
    }

    private void AddClassTab(string label, string tag, int count, string tip)
    {
        var tab = new RadioButton
        {
            Style = (Style)FindResource("ClassTabRadio"),
            GroupName = "ScoreClassTab",
            Tag = tag,
            Content = $"{label} {count}",
            ToolTip = tip,
        };
        tab.Checked += ClassTab_Checked;
        ClassTabsPanel.Children.Add(tab);
    }

    private void SelectClassTab()
    {
        _rebuildingClassTabs = true;
        try
        {
            foreach (var child in ClassTabsPanel.Children.OfType<RadioButton>())
                child.IsChecked = (child.Tag as string ?? AllClass) == _classFilter;
        }
        finally
        {
            _rebuildingClassTabs = false;
        }
    }

    private async void ClassTab_Checked(object sender, RoutedEventArgs e)
    {
        if (_rebuildingClassTabs || _loading || !IsLoaded) return;
        if (sender is not RadioButton { Tag: string name }) return;
        if (_classFilter == name) return;
        _classFilter = name;
        await RecomputeAsync();
    }

    private static bool ClassMatches(string className, string filter) =>
        filter == NoneClass ? className.Length == 0 : className == filter;

    private static bool ClassMatchesAny(List<string> names, bool hasNone, string filter) =>
        filter == NoneClass ? hasNone : names.Contains(filter);

    private static List<BucketRow> BuildBuckets(
        List<SmallExamScorePayload.StudentScore> rows, double full)
    {
        var edges = new[]
        {
            ("60 分以下", 0.0, 0.6),
            ("60–69", 0.6, 0.7),
            ("70–79", 0.7, 0.8),
            ("80–89", 0.8, 0.9),
            ("90–100", 0.9, 1.01),
        };
        return edges.Select(e =>
        {
            var count = rows.Count(r =>
            {
                var rate = full > 0 ? r.Total / full : 0;
                return rate >= e.Item2 && rate < e.Item3;
            });
            return new BucketRow
            {
                Label = e.Item1,
                CountText = $"{count} 人",
                Percent = rows.Count > 0 ? count * 100.0 / rows.Count : 0,
            };
        }).ToList();
    }

    private static List<QuestionRow> BuildLocalQuestions(
        SmallExamSession session, List<SmallExamScorePayload.StudentScore> rows)
    {
        var questions = session.Plan.AllQuestions.ToList();
        if (questions.Count == 0)
        {
            // 云端导入新建的场次没有切割方案：按逐题明细还原题目（题号 / 满分），逐题得分率才画得出来
            var sample = rows.FirstOrDefault(r => r.Detail.Count > 0);
            if (sample is null) return [];
            questions = sample.Detail
                .Select(d => new ExamQuestion { No = d.No, Kind = d.Kind, MaxScore = (int)Math.Round(d.Max) })
                .ToList();
        }
        var result = new List<QuestionRow>();
        for (var i = 0; i < questions.Count; i++)
        {
            var q = questions[i];
            if (q.MaxScore <= 0) continue;

            var total = 0.0;
            var counted = 0;
            foreach (var row in rows)
            {
                if (i < row.Detail.Count)
                {
                    total += row.Detail[i].Score;
                    counted++;
                }
            }
            if (counted == 0) continue;

            var rate = total / (q.MaxScore * (double)counted) * 100;
            result.Add(new QuestionRow
            {
                Title = $"第 {q.No} 题 · {q.Kind}" + (q.MaxScore > 0 ? $"（{q.MaxScore} 分）" : ""),
                Rate = Math.Clamp(rate, 0, 100),
                RateText = $"{rate:0}%",
                Low = rate < 60,
            });
        }
        return result.OrderBy(r => r.Rate).ToList();
    }

    // ==================== 排序 ====================

    private void Sort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _sortKey = (SortBox.SelectedItem as SortOption)?.Key ?? "total";
        _tieKey = (TieBox.SelectedItem as SortOption)?.Key ?? "";
        RenderStudents();
    }

    private void OrderButton_Click(object sender, RoutedEventArgs e)
    {
        _sortDesc = !_sortDesc;
        OrderButton.Content = _sortDesc ? "高→低" : "低→高";
        RenderStudents();
    }

    private void GroupButton_Click(object sender, RoutedEventArgs e)
    {
        var mine = _allItems
            .Where(x => x.Local is not null || x.Cloud?.Mine == true)
            .Select(x => (x.Local?.Id ?? x.Cloud?.ExamId ?? "", x.Display))
            .Where(x => x.Item1.Length > 0)
            .ToList();
        new ExamGroupWindow(this, mine).ShowDialog();
    }

    private void RenderStudents()
    {
        var full = _rows.Count > 0 ? _rows[0].Full : 0;
        StudentList.ItemsSource = SortRows(_rows)
            .Select(r =>
            {
                var rank = "";
                var key = RowKey(r.ClassName, r.No, r.Name);
                if (_rankMap.TryGetValue(key, out var info))
                {
                    if (info.ClassRank > 0) rank = $"班内 {info.ClassRank}/{info.ClassCount}";
                    if (info.GradeRank > 0)
                        rank += (rank.Length > 0 ? " · " : "") + $"本场 {info.GradeRank}/{info.GradeCount}";
                }
                var hasLocal = _localArchive.Contains(key);
                var cloud = _cloudArchive.TryGetValue(key, out var ca) ? ca : default;
                return new StudentRow
                {
                    Name = r.Name.Length > 0 ? r.Name : $"学号 {r.No}",
                    ClassName = r.ClassName,
                    No = r.No,
                    Total = r.Total,
                    Full = r.Full,
                    ScoreText = $"{r.Total:0.#} / {full:0.#}",
                    RateText = full > 0 ? $"{r.Total / full * 100:0}%" : "—",
                    RankText = rank,
                    HasArchive = hasLocal || cloud.Pages is { Count: > 0 },
                    ExamId = cloud.ExamId ?? "",
                    ArchiveKey = cloud.Key ?? "",
                    ArchivePages = cloud.Pages ?? [],
                };
            })
            .ToList();
    }

    /// <summary>多键排序：先按「同分按」排一遍，再按主键稳定排序（主键优先）。</summary>
    private List<SmallExamScorePayload.StudentScore> SortRows(List<SmallExamScorePayload.StudentScore> rows)
    {
        var list = rows;
        if (_tieKey.Length > 0)
        {
            var tieDesc = _tieKey is not ("no" or "name" or "class");
            list = StableSort(list, _tieKey, tieDesc);
        }
        return StableSort(list, _sortKey, _sortDesc);
    }

    private static List<SmallExamScorePayload.StudentScore> StableSort(
        List<SmallExamScorePayload.StudentScore> rows, string key, bool desc)
    {
        Comparison<SmallExamScorePayload.StudentScore> cmp = key switch
        {
            "rate" => (a, b) => RateOf(a).CompareTo(RateOf(b)),
            "no" => (a, b) => NaturalCompare(a.No, b.No),
            "name" => (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCulture),
            "class" => (a, b) =>
            {
                var c = string.Compare(a.ClassName, b.ClassName, StringComparison.CurrentCulture);
                return c != 0 ? c : NaturalCompare(a.No, b.No);
            },
            _ => (a, b) => a.Total.CompareTo(b.Total),
        };
        return rows
            .OrderBy(r => r, Comparer<SmallExamScorePayload.StudentScore>.Create(
                (a, b) => desc ? cmp(b, a) : cmp(a, b)))
            .ToList();
    }

    private static double RateOf(SmallExamScorePayload.StudentScore r) =>
        r.Full > 0 ? r.Total / r.Full : 0;

    /// <summary>学号自然序：1,2,10 而不是 1,10,2。</summary>
    private static int NaturalCompare(string? a, string? b)
    {
        a ??= "";
        b ??= "";
        var i = 0;
        var j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                var si = i;
                var sj = j;
                while (i < a.Length && char.IsDigit(a[i])) i++;
                while (j < b.Length && char.IsDigit(b[j])) j++;
                var na = a[si..i].TrimStart('0');
                var nb = b[sj..j].TrimStart('0');
                var len = na.Length.CompareTo(nb.Length);
                if (len != 0) return len;
                var ord = string.CompareOrdinal(na, nb);
                if (ord != 0) return ord;
            }
            else
            {
                var c = a[i].CompareTo(b[j]);
                if (c != 0) return c;
                i++;
                j++;
            }
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }

    private static string RowKey(string className, string no, string name) =>
        className + "\u0001" + no + "\u0001" + name;

    /// <summary>本机场次：班内名次 + 本场名次（并列同名次）。</summary>
    private static Dictionary<string, RankInfo> BuildLocalRanks(
        List<SmallExamScorePayload.StudentScore> rows)
    {
        var map = new Dictionary<string, RankInfo>();
        foreach (var group in rows.GroupBy(r => r.ClassName))
        {
            var ordered = group.OrderByDescending(r => r.Total).ToList();
            var ranks = CompeteRanks(ordered.Select(r => r.Total).ToList());
            for (var i = 0; i < ordered.Count; i++)
            {
                var r = ordered[i];
                map[RowKey(r.ClassName, r.No, r.Name)] =
                    new RankInfo(ranks[i], ordered.Count, 0, 0);
            }
        }
        var all = rows.OrderByDescending(r => r.Total).ToList();
        var allRanks = CompeteRanks(all.Select(r => r.Total).ToList());
        for (var i = 0; i < all.Count; i++)
        {
            var r = all[i];
            var key = RowKey(r.ClassName, r.No, r.Name);
            var cur = map.TryGetValue(key, out var v) ? v : new RankInfo(0, 0, 0, 0);
            map[key] = cur with { GradeRank = allRanks[i], GradeCount = all.Count };
        }
        return map;
    }

    /// <summary>并列名次：1,1,3。</summary>
    private static List<int> CompeteRanks(List<double> values)
    {
        var result = new List<int>(values.Count);
        double? prev = null;
        var rank = 0;
        for (var i = 0; i < values.Count; i++)
        {
            if (prev is null || Math.Abs(values[i] - prev.Value) > 1e-9)
            {
                rank = i + 1;
                prev = values[i];
            }
            result.Add(rank);
        }
        return result;
    }

    private void ClearAll()
    {
        _rows = [];
        CountValue.Text = "—";
        AvgValue.Text = "—";
        MaxValue.Text = "—";
        MinValue.Text = "—";
        PassValue.Text = "—";
        ExcellentValue.Text = "—";
        BucketList.ItemsSource = null;
        QuestionList.ItemsSource = null;
        StudentList.ItemsSource = null;
    }

    /// <summary>大屏表彰：用当前筛选（场次 / 班级）的成绩开整屏展示窗口；先选展示模式，窗口里也能随时切换。</summary>
    private void ShowcaseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0)
        {
            StatusText.Text = "这场考试还没有成绩：先判分 / 同步后再看大屏表彰。";
            return;
        }
        var menu = new ContextMenu
        {
            PlacementTarget = sender as UIElement ?? this,
            Placement = PlacementMode.Bottom,
        };
        if (sender is FrameworkElement anchor)
            menu.PlacementTarget = anchor;
        foreach (var (mode, label) in new[]
                 {
                     (ScoreShowcaseMode.Classic, "群雄争霸（总览 + 分层榜单）"),
                     (ScoreShowcaseMode.Runway, "王者归来（一位一位登台）"),
                     (ScoreShowcaseMode.Credits, "群星璀璨（片尾字幕向上滚动）"),
                     (ScoreShowcaseMode.Podium, "金榜题名（状元 / 榜眼 / 探花领奖台）"),
                     (ScoreShowcaseMode.Fireworks, "捷报频传（烟花夜空 + 逐位喜报）"),
                 })
        {
            var mi = new MenuItem { Header = label };
            var m = mode;
            mi.Click += (_, _) => OpenShowcase(m);
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    private void OpenShowcase(ScoreShowcaseMode mode)
    {
        var item = SessionBox.SelectedItem as SessionItem;
        var full = _rows.Select(r => r.Full).Where(f => f > 0).DefaultIfEmpty(0).Max();
        var title = item?.Local?.Name ?? item?.Cloud?.Name ?? "成绩表彰";
        var cls = _classFilter == AllClass ? "" : _classFilter;
        var sub = string.Join(" · ", new[]
        {
            item?.Grade ?? "", item?.Subject ?? "", cls, $"{_rows.Count} 人",
        }.Where(x => x.Length > 0));
        new ScoreShowcaseWindow(title, sub, _rows, full, mode) { Owner = this }.ShowDialog();
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0)
        {
            StatusText.Text = "没有可导出的成绩。";
            return;
        }

        var folder = Path.Combine(AppSettings.GetLessonFolder(), "成绩");
        var scope = _classFilter == AllClass ? "" : "_" + _classFilter;
        foreach (var c in Path.GetInvalidFileNameChars()) scope = scope.Replace(c, '_');
        var path = Path.Combine(folder, $"成绩{scope}-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        try
        {
            Directory.CreateDirectory(folder);
            var sb = new StringBuilder();
            sb.AppendLine("学号,姓名,班级,总分,满分,得分率,班内名次,本场名次");
            foreach (var r in SortRows(_rows))
            {
                var rate = r.Full > 0 ? $"{r.Total / r.Full * 100:0.#}%" : "";
                _rankMap.TryGetValue(RowKey(r.ClassName, r.No, r.Name), out var info);
                var classRank = info is { ClassRank: > 0 } ? $"{info.ClassRank}/{info.ClassCount}" : "";
                var gradeRank = info is { GradeRank: > 0 } ? $"{info.GradeRank}/{info.GradeCount}" : "";
                sb.AppendLine(string.Join(",", Csv(r.No), Csv(r.Name), Csv(r.ClassName),
                    Csv(r.Total.ToString("0.#")), Csv(r.Full.ToString("0.#")), Csv(rate),
                    Csv(classRank), Csv(gradeRank)));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            StatusText.Text = $"已导出{(_classFilter == AllClass ? "" : " " + _classFilter)} {_rows.Count} 人：{Path.GetFileName(path)}";
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "导出失败：" + ex.GetBaseException().Message;
        }
    }

    private static string Csv(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";

    /// <summary>看这名学生的批改图：本机优先，本机没有再从云端取（多页会一次打开）。</summary>
    private async void StudentImage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: StudentRow row }) return;

        // ① 本机已生成的批改图（多页会一次打开，左右键翻页）
        if (SessionBox.SelectedItem is SessionItem { Local: { } local })
        {
            try
            {
                var papers = local.Papers
                    .Where(p => (row.ClassName.Length == 0 || p.ClassName.Length == 0 || p.ClassName == row.ClassName)
                                && ((row.No.Length > 0 && p.StudentNo == row.No)
                                    || (row.Name.Length > 0 && p.StudentName == row.Name)))
                    .OrderBy(p => p.PageNo)
                    .ToList();
                var files = papers
                    .Select(p => (Label: $"{p.WhoText} · {p.PageText}",
                                  Path: SmallExamAnnotate.FileFor(local.Id, p)))
                    .Where(x => File.Exists(x.Path))
                    .ToList();
                if (files.Count > 0)
                {
                    new CropPreviewWindow(files, $"{row.Name} · 批改图", this, "批改图", decodeWidth: 600)
                        .ShowDialog();
                    return;
                }
            }
            catch
            {
                // 本地目录读不到就继续走云端
            }
        }

        // ② 云端：多页逐张取到临时目录，像本机一样一次打开、左右键翻页
        if (row.ExamId.Length == 0 || row.ArchiveKey.Length == 0)
        {
            StatusText.Text = "这名学生没有可看的批改图（上传成绩时未勾选「同时把批改图存到云端」）。";
            return;
        }
        var pages = row.ArchivePages.Count > 0
            ? row.ArchivePages.ToList()
            : Enumerable.Range(1, Math.Max(1, row.ArchivePageCount)).ToList();
        StatusText.Text = pages.Count > 1 ? $"正在从云端取 {pages.Count} 页批改图…" : "正在从云端取批改图…";
        var dir = Path.Combine(Path.GetTempPath(), "NovaArchive", SafeName(row.ExamId), SafeName(row.ArchiveKey));
        var cloudFiles = new List<(string Label, string Path)>();
        foreach (var page in pages)
        {
            var path = Path.Combine(dir, $"p{page}.jpg");
            if (!File.Exists(path))
            {
                var bytes = await SmallExamCloud.ArchiveImageBytesAsync(row.ExamId, row.ArchiveKey, page);
                if (bytes is null) continue;
                try
                {
                    Directory.CreateDirectory(dir);
                    await File.WriteAllBytesAsync(path, bytes);
                }
                catch
                {
                    continue;
                }
            }
            cloudFiles.Add(($"第 {page} 页", path));
        }
        if (cloudFiles.Count > 0)
        {
            try
            {
                new CropPreviewWindow(cloudFiles, $"{row.Name} · 批改图", this, "批改图", decodeWidth: 600)
                    .ShowDialog();
                StatusText.Text = $"已从云端打开 {cloudFiles.Count} 页批改图。";
            }
            catch (Exception ex)
            {
                StatusText.Text = "打开批改图失败：" + ex.GetBaseException().Message;
            }
            return;
        }

        // ③ 逐页下载都失败：退回浏览器打开第 1 页（至少让老师能看一眼）
        var url = CampusAuth.Shared.ServerBase.TrimEnd('/')
                  + "/api/nova/exam/archive/image?exam_id=" + Uri.EscapeDataString(row.ExamId)
                  + "&student_key=" + Uri.EscapeDataString(row.ArchiveKey)
                  + "&page=1&token=" + Uri.EscapeDataString(CampusAuth.Shared.Token);
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            StatusText.Text = row.ArchivePageCount > 1
                ? $"已从云端打开第 1 页（共 {row.ArchivePageCount} 页）；其余页没取到，可在手机端逐页翻看。"
                : "已从云端打开批改图。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "打开批改图失败：" + ex.GetBaseException().Message;
        }
    }

    /// <summary>把场次 Id / key 变成安全的目录名。</summary>
    private static string SafeName(string text)
    {
        var s = (text ?? "").Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Length > 0 ? s : "x";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
