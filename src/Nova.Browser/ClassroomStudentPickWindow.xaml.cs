using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 一体机友好的"选学生记课堂表现"：点一个学生就弹出类型 + 标签面板，
/// 点标签即记录并自动关窗 —— 和随机点名后的表扬/违纪是一模一样的操作节奏。
/// 不占用随机点名池，任何学生都能随手表扬或批评。
/// </summary>
public partial class ClassroomStudentPickWindow : Window
{
    public sealed class StudentItem
    {
        public string No { get; init; } = "";
        public string Name { get; init; } = "";
    }

    private readonly List<StudentItem> _all = [];
    private readonly ObservableCollection<StudentItem> _shown = [];
    private readonly ClassRoster? _roster;
    private bool _picking;

    /// <summary>本次窗口里记录了几条；调用方据此决定要不要刷新统计。</summary>
    public int RecordedCount { get; private set; }

    public ClassroomStudentPickWindow(Window owner, ClassRoster? roster)
    {
        InitializeComponent();
        Owner = owner;
        if (owner.Topmost) Topmost = true;
        _roster = roster;

        foreach (var s in roster?.Students ?? [])
        {
            var name = (s.Name ?? "").Trim();
            var no = (s.No ?? "").Trim();
            if (name.Length == 0 && no.Length == 0) continue;
            _all.Add(new StudentItem { No = no, Name = name.Length > 0 ? name : no });
        }
        StudentList.ItemsSource = _shown;
        Filter("");
        LoadRankings();
        if (_all.Count == 0) StatusText.Text = "这个班还没有学生，先在班级名单里添加。";
    }

    /// <summary>本周榜单：左边表扬最多（越夸越好），右边最需要多鼓励 —— 方便快速找到人记一笔。</summary>
    private void LoadRankings()
    {
        var week = ClassroomObservationStore.ThisWeek();
        var tallies = ClassroomObservationStore.Tally(week.From, week.To, _roster?.Id ?? "");
        FillRank(PraiseRank, PraiseRankHint,
            tallies.Where(t => t.Praise > 0).OrderByDescending(t => t.Praise).Take(10),
            t => t.Praise, "本周还没有表扬记录");
        FillRank(ImproveRank, ImproveRankHint,
            tallies.Where(t => t.Improve + t.Violation > 0)
                   .OrderByDescending(t => t.Improve + t.Violation).Take(10),
            t => t.Improve + t.Violation, "本周还没有待改进 / 违纪记录");
    }

    private void FillRank(WrapPanel panel, System.Windows.Controls.TextBlock hint,
        IEnumerable<ObservationTally> items, Func<ObservationTally, int> count, string empty)
    {
        panel.Children.Clear();
        var any = false;
        foreach (var t in items)
        {
            any = true;
            var chip = new Button
            {
                Content = $"{t.Name} ×{count(t)}",
                Tag = t.Name,
                Style = (Style)FindResource("RankChip"),
                ToolTip = "点一下给这位同学记一笔",
            };
            chip.Click += RankChip_Click;
            panel.Children.Add(chip);
        }
        hint.Text = any ? "点名字直接记一笔" : empty;
    }

    private void RankChip_Click(object sender, RoutedEventArgs e)
    {
        if (_picking) return;
        if (sender is not Button { Tag: string name }) return;
        if (_roster is not { } roster) return;
        var student = _all.FirstOrDefault(s => s.Name == name) ?? new StudentItem { Name = name };
        _picking = true;
        try { PickAndRecord(student, roster); }
        finally { _picking = false; }
    }

    private void Filter(string keyword)
    {
        var key = keyword.Trim();
        _shown.Clear();
        foreach (var s in _all)
        {
            if (key.Length > 0 &&
                !s.Name.Contains(key, StringComparison.Ordinal) &&
                !s.No.Contains(key, StringComparison.Ordinal)) continue;
            _shown.Add(s);
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => Filter(SearchBox.Text);

    /// <summary>点学生 → 弹出类型/标签大按钮面板 → 点标签即记录并关窗（与随机点名后的流程一致）。</summary>
    private void StudentList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_picking) return;
        if (StudentList.SelectedItem is not StudentItem student) return;
        if (_roster is not { } roster)
        {
            StatusText.Text = "没有班级名单";
            return;
        }

        // 等列表把选中状态处理完再弹窗，避免在 SelectionChanged 里重入
        _picking = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { PickAndRecord(student, roster); }
            finally { _picking = false; }
        }), DispatcherPriority.Background);
    }

    private void PickAndRecord(StudentItem student, ClassRoster roster)
    {
        var win = new ClassroomTagPickerWindow(this, student.Name, "praise") { Topmost = Topmost };
        if (win.ShowDialog() == true && win.TagKey.Length > 0)
        {
            ClassroomObservationStore.Add(new ClassroomObservation
            {
                At = DateTime.Now,
                ClassId = roster.Id,
                ClassName = roster.Name,
                StudentNo = student.No,
                StudentName = student.Name,
                Kind = win.Kind,
                Tag = win.TagKey,
            });
            RecordedCount++;
            _ = ClassroomObservationStore.UploadPendingAsync();
            Close();   // 记完就回课堂，不用再点「完成」
            return;
        }

        // 取消：清掉选中，方便再点同一个学生
        StudentList.SelectedItem = null;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
