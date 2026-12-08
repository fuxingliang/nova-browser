using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Nova.Browser;

/// <summary>
/// 统考总分表：把同一次月考/统考的各科场次合成一张表。
/// 由教务干事 / 年级教学干事建批次，各科老师上传成绩时认领本科目；
/// 排序在服务端做（总分 / 单科 / 学号 / 姓名 / 班级 + 同分按指定科目），保证电脑和手机看到的顺序一致。
/// </summary>
public partial class ExamGroupWindow : Window
{
    private sealed record SortOption(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly List<(string Id, string Label)> _myExams;
    private List<SmallExamCloud.ExamGroup> _groups = [];
    private SmallExamCloud.ExamGroupTable? _table;
    private bool _loading;
    private bool _canCreate;
    private string _sortKey = "total";
    private bool _sortDesc = true;
    private string _tieKey = "";

    public ExamGroupWindow(Window owner, IReadOnlyList<(string Id, string Label)>? myExams = null)
    {
        InitializeComponent();
        Owner = owner;
        _myExams = myExams?.Where(x => x.Id.Length > 0).ToList() ?? [];
        Loaded += async (_, _) => await ReloadAsync();
    }

    // ==================== 读取 ====================

    private async Task ReloadAsync()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            StatusText.Text = "正在读取考试批次…";
            var (ok, error, groups, grades, canCreate) = await SmallExamCloud.GroupsAsync();
            if (!ok)
            {
                StatusText.Text = "读取批次失败：" + CampusAuth.ErrorText(error);
                return;
            }
            _groups = groups;
            _canCreate = canCreate;

            var keepId = (GroupList.SelectedItem as SmallExamCloud.ExamGroup)?.GroupId;
            GroupList.ItemsSource = null;
            GroupList.ItemsSource = _groups;
            if (_groups.Count > 0)
            {
                var pick = _groups.FirstOrDefault(g => g.GroupId == keepId) ?? _groups[0];
                GroupList.SelectedItem = pick;
            }

            GradeCombo.ItemsSource = grades;
            if (grades.Count > 0 && GradeCombo.SelectedItem is null) GradeCombo.SelectedIndex = 0;

            CreateHint.Text = canCreate
                ? "由教务干事 / 年级教学干事创建；各科老师上传成绩时认领本科目。"
                : "只有教务干事 / 年级教学干事能新建批次；你可以查看自己年级的批次与本人班级的明细。";
            NameBox.IsEnabled = canCreate;
            GradeCombo.IsEnabled = canCreate;
            DateBox.IsEnabled = canCreate;
            if (DateBox.Text.Trim().Length == 0) DateBox.Text = DateTime.Now.ToString("yyyy-MM-dd");

            ExamCombo.ItemsSource = _myExams.Select(x => new ExamOption(x.Id, x.Label)).ToList();
            if (_myExams.Count > 0) ExamCombo.SelectedIndex = 0;

            if (_groups.Count == 0)
            {
                Table.ItemsSource = null;
                Groupsummary.Text = "";
                SummaryText.Text = "";
                StatusText.Text = canCreate
                    ? "还没有批次：在左边填名称和年级，点「创建批次」开始。"
                    : "还没有批次；等教务干事建好「十月月考」这类批次后，各科老师上传成绩时认领即可。";
            }
        }
        finally
        {
            _loading = false;
        }
        await LoadTableAsync();
    }

    private sealed record ExamOption(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private async void GroupList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        await LoadTableAsync();
    }

    private async void Sort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _sortKey = (SortBox.SelectedItem as SortOption)?.Key ?? "total";
        _tieKey = (TieBox.SelectedItem as SortOption)?.Key ?? "";
        await LoadTableAsync();
    }

    private async void OrderButton_Click(object sender, RoutedEventArgs e)
    {
        _sortDesc = !_sortDesc;
        OrderButton.Content = _sortDesc ? "高→低" : "低→高";
        await LoadTableAsync();
    }

    private async Task LoadTableAsync()
    {
        if (_loading) return;
        if (GroupList.SelectedItem is not SmallExamCloud.ExamGroup group)
        {
            Table.ItemsSource = null;
            return;
        }
        _loading = true;
        try
        {
            StatusText.Text = "正在读取总分表…";
            var table = await SmallExamCloud.GroupTableAsync(
                group.GroupId, _sortKey, _sortDesc ? "desc" : "asc", _tieKey);
            if (!table.Ok)
            {
                Table.ItemsSource = null;
                Groupsummary.Text = "";
                SummaryText.Text = "";
                StatusText.Text = "打不开这个批次：" + CampusAuth.ErrorText(table.Error);
                return;
            }
            _table = table;
            BuildColumns(table);
            Table.ItemsSource = table.Students;
            RebuildSortOptions(table);

            var g = table.Group ?? group;
            Groupsummary.Text = $"{g.Name} · {g.Grade}" + (g.Date.Length > 0 ? " · " + g.Date : "")
                                + $" · {table.Subjects.Count} 科 · 参考 {table.Count} 人"
                                + (table.CompleteCount != table.Count ? $"（完整 {table.CompleteCount} 人）" : "");
            SummaryText.Text = $"均分 {table.Avg:0.#}" + (table.Full > 0 ? $"/{table.Full:0.#}" : "")
                               + $" · 得分率 {table.Rate:0.#}%"
                               + (table.FullRows ? " · 可见全年级" : " · 只显示本人班级")
                               + (table.Classes.Count > 1 ? $" · {table.Classes.Count} 个班" : "");

            var note = "";
            if (table.HiddenSubjects.Count > 0)
                note = "；另有 " + string.Join("、", table.HiddenSubjects) + " 没有查看权限，总分按可见科目合计";
            if (table.Students.Count == 0)
                note += "；还没有可显示的学生（等各科老师上传成绩后自动出现）";
            StatusText.Text = $"排序：{SortLabel(_sortKey)} {(_sortDesc ? "从高到低" : "从低到高")}"
                              + (_tieKey.Length > 0 ? "，同分按" + SortLabel(_tieKey) : "")
                              + note;
        }
        finally
        {
            _loading = false;
        }
    }

    private void RebuildSortOptions(SmallExamCloud.ExamGroupTable table)
    {
        var sortOptions = new List<SortOption>
        {
            new("total", "总分"), new("no", "学号"), new("name", "姓名"), new("class", "班级"),
        };
        sortOptions.AddRange(table.SubjectNames.Select(s => new SortOption("subject:" + s, s)));

        var tieOptions = new List<SortOption> { new("", "不设") };
        tieOptions.AddRange(table.SubjectNames.Select(s => new SortOption("subject:" + s, s)));
        tieOptions.AddRange([new("no", "学号"), new("name", "姓名"), new("class", "班级")]);

        _loading = true;
        SortBox.ItemsSource = sortOptions;
        SortBox.SelectedItem = sortOptions.FirstOrDefault(x => x.Key == _sortKey) ?? sortOptions[0];
        TieBox.ItemsSource = tieOptions;
        TieBox.SelectedItem = tieOptions.FirstOrDefault(x => x.Key == _tieKey) ?? tieOptions[0];
    }

    private string SortLabel(string key) =>
        key.StartsWith("subject:") ? key["subject:".Length..]
        : key switch { "no" => "学号", "name" => "姓名", "class" => "班级", "rate" => "得分率", _ => "总分" };

    private void BuildColumns(SmallExamCloud.ExamGroupTable table)
    {
        Table.Columns.Clear();
        Table.Columns.Add(new DataGridTextColumn
        {
            Header = "班级", Binding = new Binding(nameof(SmallExamCloud.GroupStudent.ClassName)), Width = 96,
        });
        Table.Columns.Add(new DataGridTextColumn
        {
            Header = "学号", Binding = new Binding(nameof(SmallExamCloud.GroupStudent.No)), Width = 58,
        });
        Table.Columns.Add(new DataGridTextColumn
        {
            Header = "姓名", Binding = new Binding(nameof(SmallExamCloud.GroupStudent.Name)), Width = 84,
        });
        foreach (var subject in table.SubjectNames)
        {
            Table.Columns.Add(new DataGridTextColumn
            {
                Header = subject,
                Binding = new Binding($"[{subject}]") { StringFormat = "0.#" },
                Width = 66,
            });
        }
        Table.Columns.Add(new DataGridTextColumn
        {
            Header = "总分", Binding = new Binding(nameof(SmallExamCloud.GroupStudent.TotalText)), Width = 66,
        });
        Table.Columns.Add(new DataGridTextColumn
        {
            Header = "得分率", Binding = new Binding(nameof(SmallExamCloud.GroupStudent.RateText)), Width = 62,
        });
        Table.Columns.Add(new DataGridTextColumn
        {
            Header = "名次", Binding = new Binding(nameof(SmallExamCloud.GroupStudent.RankText)), Width = 190,
        });
    }

    // ==================== 建批次 / 删除 / 认领 ====================

    private async void CreateGroup_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var grade = GradeCombo.SelectedItem as string ?? "";
        var date = DateBox.Text.Trim();
        if (name.Length == 0 || grade.Length == 0)
        {
            StatusText.Text = "请先填批次名称（如「十月月考」）并选年级。";
            return;
        }
        StatusText.Text = "正在创建批次…";
        var (ok, error, group) = await SmallExamCloud.CreateGroupAsync(name, grade, "", date, "");
        if (!ok || group is null)
        {
            StatusText.Text = "创建失败：" + CampusAuth.ErrorText(error);
            return;
        }
        NameBox.Text = "";
        await ReloadAsync();
        var target = _groups.FirstOrDefault(g => g.GroupId == group.GroupId);
        if (target is not null) GroupList.SelectedItem = target;
        StatusText.Text = group.Existed
            ? $"已存在同名批次：{group.Name}（{group.Grade} {group.Date}）"
            : $"已创建：{group.Name}（{group.Grade} {group.Date}）。各科老师上传成绩时选这个批次即可。";
    }

    private async void DeleteGroup_Click(object sender, RoutedEventArgs e)
    {
        if (GroupList.SelectedItem is not SmallExamCloud.ExamGroup group)
        {
            StatusText.Text = "先选中一个批次。";
            return;
        }
        if (!group.CanManage)
        {
            StatusText.Text = "这个批次由别的老师创建，你没有删除权限。";
            return;
        }
        var answer = MessageBox.Show(this,
            $"删除批次「{group.Name}」？\n\n只会解除批次关系，各科成绩本身不会删除。",
            "删除考试批次", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        var (ok, error) = await SmallExamCloud.DeleteGroupAsync(group.GroupId);
        if (!ok)
        {
            StatusText.Text = "删除失败：" + CampusAuth.ErrorText(error);
            return;
        }
        await ReloadAsync();
        StatusText.Text = "已删除批次（成绩仍在，可重新建批次再挂进来）。";
    }

    private async void JoinExam_Click(object sender, RoutedEventArgs e)
    {
        if (GroupList.SelectedItem is not SmallExamCloud.ExamGroup group)
        {
            StatusText.Text = "先选中一个批次。";
            return;
        }
        if (ExamCombo.SelectedItem is not ExamOption exam)
        {
            StatusText.Text = "没有可挂的场次：先到「小考线」判分。";
            return;
        }
        var (ok, error) = await SmallExamCloud.JoinGroupAsync(group.GroupId, exam.Id);
        if (!ok)
        {
            StatusText.Text = "挂不进去：" + CampusAuth.ErrorText(error);
            return;
        }
        await ReloadAsync();
        StatusText.Text = $"已把「{exam.Label}」挂到「{group.Name}」。";
    }

    // ==================== 导出 ====================

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_table is not { Ok: true } table || table.Students.Count == 0)
        {
            StatusText.Text = "没有可导出的总分表。";
            return;
        }
        var folder = Path.Combine(AppSettings.GetLessonFolder(), "成绩");
        var name = (table.Group?.Name ?? "统考").Replace('/', '_');
        var path = Path.Combine(folder, $"总分表-{name}-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        try
        {
            Directory.CreateDirectory(folder);
            var sb = new StringBuilder();
            var head = new List<string> { "班级", "学号", "姓名" };
            head.AddRange(table.SubjectNames);
            head.AddRange(["总分", "满分", "得分率", "班内名次", "年级名次", "缺科"]);
            sb.AppendLine(string.Join(",", head.Select(Csv)));
            foreach (var r in table.Students)
            {
                var cells = new List<string> { r.ClassName, r.No, r.Name };
                foreach (var subject in table.SubjectNames)
                {
                    var value = r.ScoreOf(subject);
                    cells.Add(double.IsNaN(value) ? "" : value.ToString("0.#"));
                }
                cells.Add(r.Total.ToString("0.#"));
                cells.Add(r.Full.ToString("0.#"));
                cells.Add(r.RateText);
                cells.Add($"{r.ClassRank}/{r.ClassCount}");
                cells.Add($"{r.GradeRank}/{r.GradeCount}");
                cells.Add(string.Join("、", r.Missing));
                sb.AppendLine(string.Join(",", cells.Select(Csv)));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            StatusText.Text = $"已导出 {table.Students.Count} 人：{Path.GetFileName(path)}";
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "导出失败：" + ex.GetBaseException().Message;
        }
    }

    private static string Csv(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
