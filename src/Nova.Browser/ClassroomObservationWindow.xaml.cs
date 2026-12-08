using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Nova.Browser;

/// <summary>
/// 课堂表现记录管理：按今日 / 本周 / 本月 / 全部列出，可改类型、标签、备注，也可删除。
/// 修改后标记为待同步，下次上课自动补传云端。
/// </summary>
public partial class ClassroomObservationWindow : Window
{
    private sealed class Row : INotifyPropertyChanged
    {
        public ClassroomObservation Model { get; init; } = new();
        public string Time => Model.At.ToString("MM-dd HH:mm");
        public string Student => Model.StudentName.Length > 0 ? Model.StudentName : Model.StudentNo;
        public string KindText => ObservationTags.KindLabel(Model.Kind);
        public string TagText => ObservationTags.Label(Model.Kind, Model.Tag);
        public string Note => Model.Note;

        public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>下拉项用真实属性（ValueTuple 的 Key/Label 只是编译期名字，WPF 绑定拿不到）。</summary>
    private sealed record KindOption(string Key, string Label);

    private sealed record TagOption(string Key, string Label);

    private static readonly KindOption[] Kinds =
    [
        new("praise", "表扬"), new("improve", "待改进"), new("violation", "违纪"),
    ];

    private readonly ObservableCollection<Row> _rows = [];
    private readonly string _classId;
    private readonly string _className;
    private string _range = "week";

    public ClassroomObservationWindow(Window owner, string classId, string className)
    {
        InitializeComponent();
        Owner = owner;
        if (owner.Topmost) Topmost = true;
        _classId = classId;
        _className = className;

        KindBox.ItemsSource = Kinds;
        KindBox.DisplayMemberPath = "Label";
        KindBox.SelectedValuePath = "Key";
        RecordList.ItemsSource = _rows;
        Reload();
    }

    private void Reload()
    {
        var (from, to, label) = RangeWindow();
        _rows.Clear();
        var records = ClassroomObservationStore.LoadAll()
            .Where(r => r.At >= from && r.At < to)
            .Where(r => _classId.Length == 0 || r.ClassId.Length == 0 || r.ClassId == _classId)
            .OrderByDescending(r => r.At)
            .ToList();
        foreach (var r in records) _rows.Add(new Row { Model = r });

        var praise = records.Count(r => r.Kind == "praise");
        var improve = records.Count(r => r.Kind == "improve");
        var violate = records.Count(r => r.Kind == "violation");
        var scope = _className.Length > 0 ? _className + "　" : "";
        SummaryText.Text = $"{scope}{label}：表扬 {praise} · 待改进 {improve} · 违纪 {violate}（共 {records.Count} 条）";
        ClearEditor();
    }

    private (DateTime From, DateTime To, string Label) RangeWindow()
    {
        var today = DateTime.Today;
        return _range switch
        {
            "today" => (today, today.AddDays(1), "今日"),
            "month" => (new DateTime(today.Year, today.Month, 1),
                        new DateTime(today.Year, today.Month, 1).AddMonths(1), "本月"),
            "all" => (DateTime.MinValue, DateTime.MaxValue, "全部"),
            _ => WeekRange(),
        };
    }

    private static (DateTime, DateTime, string) WeekRange()
    {
        var (from, to) = ClassroomObservationStore.ThisWeek();
        return (from, to, "本周");
    }

    private void Range_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) _range = tag;
        Reload();
    }

    private static List<TagOption> TagOptions(string kind) =>
        ObservationTags.For(kind).Select(t => new TagOption(t.Key, t.Label)).ToList();

    private Row? Current => RecordList.SelectedItem as Row;

    private void RecordList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var row = Current;
        if (row is null)
        {
            ClearEditor();
            return;
        }
        EditorStudent.Text = row.Student + "　" + row.Time;
        KindBox.SelectedValue = row.Model.Kind;
        TagBox.ItemsSource = TagOptions(row.Model.Kind);
        TagBox.SelectedValue = row.Model.Tag;
        NoteBox.Text = row.Model.Note;
        SaveButton.IsEnabled = true;
        DeleteButton.IsEnabled = true;
        StatusText.Text = "";
    }

    private void KindBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KindBox.SelectedValue is not string kind) return;
        TagBox.ItemsSource = TagOptions(kind);
        TagBox.SelectedValue = null;
    }

    private void ClearEditor()
    {
        EditorStudent.Text = "未选中";
        KindBox.SelectedValue = null;
        TagBox.ItemsSource = null;
        NoteBox.Text = "";
        SaveButton.IsEnabled = false;
        DeleteButton.IsEnabled = false;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var row = Current;
        if (row is null) return;
        var kind = KindBox.SelectedValue as string;
        if (string.IsNullOrEmpty(kind)) kind = row.Model.Kind;
        var tag = TagBox.SelectedValue as string;
        if (string.IsNullOrEmpty(tag))
        {
            StatusText.Text = "请先给这个类型选一个标签";
            return;
        }

        var model = row.Model;
        model.Kind = kind;
        model.Tag = tag;
        model.Note = NoteBox.Text.Trim();
        if (!ClassroomObservationStore.Update(model))
        {
            StatusText.Text = "保存失败：文件被占用";
            return;
        }
        row.Refresh();
        StatusText.Text = "已保存（待同步）";
        var counts = RangeWindow();
        var praise = _rows.Count(r => r.Model.Kind == "praise");
        var improve = _rows.Count(r => r.Model.Kind == "improve");
        var violate = _rows.Count(r => r.Model.Kind == "violation");
        var scope = _className.Length > 0 ? _className + "　" : "";
        SummaryText.Text = $"{scope}{counts.Label}：表扬 {praise} · 待改进 {improve} · 违纪 {violate}（共 {_rows.Count} 条）";
        _ = ClassroomObservationStore.UploadPendingAsync();
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var row = Current;
        if (row is null) return;
        var ok = MessageBox.Show(this,
            $"删除 {row.Student} 在 {row.Time} 的「{row.KindText}·{row.TagText}」记录？",
            "删除记录", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ok != MessageBoxResult.Yes) return;
        ClassroomObservationStore.Delete(row.Model.Id);
        Reload();
        StatusText.Text = "已删除";
    }

    private void RecordList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Current is not null) NoteBox.Focus();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
