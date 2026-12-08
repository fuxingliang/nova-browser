using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace Nova.Browser;

/// <summary>
/// 错题本：按班级 / 学生 / 知识点记录错题与错因，支持筛选、高频知识点统计与 CSV 导出。
/// 数据存 文档\Nova讲题课件\错题本.json，不依赖服务端。
/// </summary>
public partial class MistakeBookWindow : Window
{
    private List<MistakeEntry> _all = [];
    private MistakeEntry? _current;
    private bool _loading;

    public MistakeBookWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        _all = MistakeBookStore.Load();
        RebuildClassFilter();
        RefreshList();
        NewEntry();
    }

    private void RebuildClassFilter()
    {
        var keep = ClassFilterBox.SelectedItem as string;
        var classes = _all.Select(e => e.ClassName).Where(n => n.Length > 0)
            .Distinct().OrderBy(n => n).ToList();
        classes.Insert(0, "全部班级");
        _loading = true;
        ClassFilterBox.ItemsSource = classes;
        ClassFilterBox.SelectedItem = keep is { Length: > 0 } && classes.Contains(keep)
            ? keep
            : "全部班级";
        _loading = false;
    }

    private List<MistakeEntry> Filtered()
    {
        var className = ClassFilterBox.SelectedItem as string ?? "全部班级";
        var query = SearchBox.Text.Trim();
        return _all.Where(e =>
                (className == "全部班级" || e.ClassName == className) &&
                (query.Length == 0 ||
                 e.Q.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 e.Student.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 e.Topic.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(e => e.Date)
            .ToList();
    }

    private void RefreshList(string? selectId = null)
    {
        var items = Filtered();
        EntryList.ItemsSource = items;
        CountText.Text = items.Count == _all.Count
            ? $"{_all.Count} 条"
            : $"{items.Count} / {_all.Count} 条";

        var top = items.Where(e => e.Topic.Length > 0)
            .GroupBy(e => e.Topic)
            .OrderByDescending(g => g.Count())
            .Take(3)
            .Select(g => $"{g.Key}（{g.Count()}）")
            .ToList();
        TopicStatText.Text = top.Count > 0
            ? "高频知识点：" + string.Join(" · ", top)
            : "高频知识点：暂无";

        if (selectId is { Length: > 0 })
        {
            var target = items.FirstOrDefault(e => e.Id == selectId);
            if (target is not null) EntryList.SelectedItem = target;
        }
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || EntryList is null) return;
        RefreshList();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (EntryList is null) return;
        RefreshList();
    }

    private void EntryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || EntryList.SelectedItem is not MistakeEntry entry) return;
        _current = entry;
        LoadEditor(entry);
        StatusText.Text = $"正在编辑：{entry.Student} · {entry.Topic}";
    }

    private void LoadEditor(MistakeEntry entry)
    {
        _loading = true;
        DateBox.Text = entry.Date.ToString("yyyy-MM-dd");
        GradeBox.Text = entry.Grade;
        ClassNameBox.Text = entry.ClassName;
        StudentBox.Text = entry.Student;
        TopicBox.Text = entry.Topic;
        SelectCombo(ErrorTypeBox, entry.ErrorType);
        QuestionTextBox.Text = entry.Q;
        AnswerBox.Text = entry.Answer;
        NoteBox.Text = entry.Note;
        _loading = false;
    }

    private void NewButton_Click(object sender, RoutedEventArgs e) => NewEntry();

    private void NewEntry()
    {
        _loading = true;
        _current = null;
        EntryList.SelectedItem = null;
        DateBox.Text = DateTime.Now.ToString("yyyy-MM-dd");
        var cls = ClassFilterBox.SelectedItem as string;
        ClassNameBox.Text = cls is null or "全部班级" ? "" : cls;
        StudentBox.Text = "";
        TopicBox.Text = "";
        QuestionTextBox.Text = "";
        AnswerBox.Text = "";
        NoteBox.Text = "";
        _loading = false;
        QuestionTextBox.Focus();
        StatusText.Text = "新记录：填好题目、知识点和错因后点“保存记录”。";
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var text = QuestionTextBox.Text.Trim();
        if (text.Length == 0)
        {
            StatusText.Text = "题目不能为空。";
            QuestionTextBox.Focus();
            return;
        }

        var entry = _current ?? new MistakeEntry();
        entry.Date = DateTime.TryParse(DateBox.Text.Trim(), out var date) ? date : DateTime.Now;
        entry.Grade = GradeBox.Text.Trim();
        entry.ClassName = ClassNameBox.Text.Trim();
        entry.Student = StudentBox.Text.Trim();
        entry.Topic = TopicBox.Text.Trim();
        entry.ErrorType = ComboText(ErrorTypeBox);
        entry.Q = text;
        entry.Answer = AnswerBox.Text.Trim();
        entry.Note = NoteBox.Text.Trim();

        if (_current is null)
        {
            _all.Add(entry);
            _current = entry;
        }

        var ok = MistakeBookStore.Save(_all);
        RebuildClassFilter();
        RefreshList(entry.Id);
        StatusText.Text = ok
            ? $"已保存：{entry.Student} · {entry.Topic}（共 {_all.Count} 条）。"
            : "写入错题本失败：请检查本机数据目录权限；本次修改只保留在窗口内。";
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            StatusText.Text = "先在左边选一条记录。";
            return;
        }
        if (MessageBox.Show(this, "删除这条错题记录？", "错题本",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        _all.RemoveAll(x => x.Id == _current.Id);
        var ok = MistakeBookStore.Save(_all);
        RebuildClassFilter();
        NewEntry();
        RefreshList();
        StatusText.Text = ok ? "已删除。" : "已从当前列表移除，但写回错题本失败：请检查目录权限。";
    }

    private void MakeWorksheetButton_Click(object sender, RoutedEventArgs e)
    {
        var items = Filtered();
        if (items.Count == 0)
        {
            StatusText.Text = "当前筛选没有错题，先换筛选条件或录入错题。";
            return;
        }

        var className = ClassFilterBox.SelectedItem as string ?? "全部班级";
        var sheet = new Worksheet
        {
            Title = $"错题重练 · {(className == "全部班级" ? "全部班级" : className)} · {DateTime.Now:MM-dd}",
            Grade = TopValue(items.Select(x => x.Grade)),
            Subject = TopValue(items.Select(x => x.Subject)),
            Topic = TopValue(items.Select(x => x.Topic)),
            Instructions = "先独立重做，再对照正确答案与订正说明；仍不会的题标出来，下节课集中讲。",
            Basic = items.Select(x => new WorksheetQuestion
            {
                Q = x.Q,
                Answer = x.Answer,
                Analysis = string.Join("；", new[] { x.ErrorType, x.Note }.Where(s => s.Length > 0)),
            }).ToList(),
            WithAnswers = true,
            WithAnalysis = true,
        };

        var folder = Path.Combine(AppSettings.GetLessonFolder(), "练习单");
        var path = Path.Combine(folder, $"错题重练-{DateTime.Now:yyyyMMdd-HHmmss}.html");
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(path, TeachingDocHtml.BuildWorksheet(sheet), new UTF8Encoding(false));
            TeachingContext.WriteSidecar(path, new
            {
                kind = "worksheet", title = sheet.Title, grade = sheet.Grade, subject = sheet.Subject,
                basic = sheet.Basic.Count, improve = 0, challenge = 0,
                withAnswers = true, withAnalysis = true,
                createdAt = DateTime.Now.ToString("o"), html = Path.GetFileName(path),
            }, "worksheet");

            StatusText.Text = $"已生成 {items.Count} 题重练单：{Path.GetFileName(path)}";
            if (Owner is MainWindow main) main.OpenUrlInNewTab(new Uri(path).AbsoluteUri);
            else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "生成失败：" + ex.GetBaseException().Message;
        }
    }

    private static string TopValue(IEnumerable<string> values) =>
        values.Where(v => v.Length > 0)
            .GroupBy(v => v)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault() ?? "";

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var items = Filtered();
        if (items.Count == 0)
        {
            StatusText.Text = "当前筛选没有记录。";
            return;
        }

        var folder = Path.Combine(AppSettings.GetLessonFolder(), "错题本");
        var path = Path.Combine(folder, $"错题-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        try
        {
            Directory.CreateDirectory(folder);
            var sb = new StringBuilder();
            sb.AppendLine("日期,年级,班级,学生,知识点,错因,题目,正确答案,订正说明");
            foreach (var x in items)
            {
                sb.AppendLine(string.Join(",",
                    Csv(x.Date.ToString("yyyy-MM-dd")), Csv(x.Grade), Csv(x.ClassName),
                    Csv(x.Student), Csv(x.Topic), Csv(x.ErrorType), Csv(x.Q),
                    Csv(x.Answer), Csv(x.Note)));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            StatusText.Text = $"已导出 {items.Count} 条：{Path.GetFileName(path)}";
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "导出失败：" + ex.GetBaseException().Message;
        }
    }

    private static string Csv(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";

    private static string ComboText(ComboBox box) =>
        box.SelectedItem is ComboBoxItem item ? item.Content?.ToString() ?? "" : "";

    private static void SelectCombo(ComboBox box, string text)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            if ((item.Content?.ToString() ?? "") == text)
            {
                box.SelectedItem = item;
                return;
            }
        }
        box.SelectedIndex = 0;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
