using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Nova.Browser;

/// <summary>
/// 「选择正确的考生」：上方显示第 1 页考试信息区的原图，下面按班级 tab 切换，
/// 学生以卡片多列排布；选中后由调用方把这一行的所有页统一改成该考生（不重拍、不重新切割）。
/// </summary>
public partial class StudentPickWindow : Window
{
    /// <summary>名册里的一行候选（带上所属班级，选中后能同时修正班级）。</summary>
    public sealed class Candidate
    {
        public SessionClass Class { get; init; } = null!;
        public RosterStudent Student { get; init; } = null!;
        public string No => Student.No;
        public string Name => Student.Name;
        public string ClassName => Class.Name.Length > 0 ? Class.Name : "（未分班）";
        /// <summary>卡片第二行：班级 · 学号（在「全部」tab 里也能看出是哪个班）。</summary>
        public string SubText => No.Length > 0 ? $"{ClassName} · {No}" : ClassName;
    }

    /// <summary>班级 tab：Class 为 null 表示「全部」。</summary>
    public sealed class ClassTab
    {
        public SessionClass? Class { get; init; }
        public string Label { get; init; } = "";
    }

    private readonly List<Candidate> _all = [];
    private readonly List<ClassTab> _tabs = [];
    private readonly ObservableCollection<Candidate> _view = [];

    /// <summary>选中的学生（取消时为 null）。</summary>
    public RosterStudent? Picked { get; private set; }
    /// <summary>选中学生所在班级（用于同时修正班级）。</summary>
    public SessionClass? PickedClass { get; private set; }

    public StudentPickWindow(SmallExamSession session, SmallExamStudentRow row)
    {
        InitializeComponent();
        CandidateList.ItemsSource = _view;

        var classes = session.Classes.Where(c => c.Students.Count > 0).ToList();
        foreach (var cls in classes)
            foreach (var s in cls.Students)
                _all.Add(new Candidate { Class = cls, Student = s });

        // 班级 tab：全部 + 本场每个有学生的班（顺序沿用场次里的班级顺序）
        _tabs.Add(new ClassTab { Label = $"全部（{_all.Count}）" });
        foreach (var cls in classes)
            _tabs.Add(new ClassTab
            {
                Class = cls,
                Label = $"{DisplayClass(cls.Name)}（{cls.Students.Count}）",
            });
        ClassTabs.ItemsSource = _tabs;

        var page1 = row.Pages.OrderBy(p => p.PageNo).FirstOrDefault(p => p.PageNo == 1)
                    ?? row.Pages.FirstOrDefault();
        if (page1 is not null)
        {
            var crop = SmallExamInfoReader.LoadInfoCrop(session, page1);
            if (crop is not null)
            {
                PreviewImage.Source = crop;
                PreviewBox.Visibility = Visibility.Visible;
            }
        }

        var current = row.ClassName.Length > 0 ? $"{row.ClassName} · " : "";
        current += row.StudentNo.Length > 0 ? $"{row.StudentNo} " : "";
        current += row.DisplayName;
        GuessText.Text = $"当前：{current}（{row.Pages.Count} 页）"
            + (row.InfoNote.Length > 0 ? $"\n识别：{row.InfoNote}" : "");

        if (_all.Count == 0)
        {
            HintText.Text = "本场没有名册，无法选择。请先在主窗口的「班级与名册…」里录入这个班的学生。";
            OkButton.IsEnabled = false;
            SearchBox.IsEnabled = false;
            ClassTabs.IsEnabled = false;
            StatusText.Text = "名册为空";
            return;
        }

        // 默认选中当前这个人（学号+姓名都对上优先）
        var preset = _all.FirstOrDefault(c =>
                         c.Student.Name == row.StudentName &&
                         (row.StudentNo.Length == 0 || c.Student.No == row.StudentNo))
                     ?? _all.FirstOrDefault(c => c.Student.Name == row.StudentName);

        // 默认 tab：优先当前行所在班级；不知道班级就停在「全部」
        var presetTab = _tabs.FirstOrDefault(t => t.Class is not null && SameClass(t.Class.Name, row.ClassName))
                        ?? (preset is not null
                            ? _tabs.FirstOrDefault(t => ReferenceEquals(t.Class, preset.Class))
                            : null)
                        ?? _tabs[0];
        ClassTabs.SelectedItem = presetTab;
        Filter(preset);
        SearchBox.Focus();
    }

    private static string DisplayClass(string name) => name.Length > 0 ? name : "（未分班）";

    private static bool SameClass(string a, string b) =>
        a.Trim() == b.Trim();

    /// <summary>按当前班级 tab + 搜索词刷新学生卡片；preset 用于定位当前考生。</summary>
    private void Filter(Candidate? preset = null)
    {
        var tab = ClassTabs.SelectedItem as ClassTab;
        var q = SearchBox.Text.Trim();
        _view.Clear();
        foreach (var c in _all)
        {
            if (tab?.Class is not null && !ReferenceEquals(c.Class, tab.Class)) continue;
            if (q.Length > 0 &&
                !c.No.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !c.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !c.ClassName.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            _view.Add(c);
        }

        if (preset is not null && _view.Contains(preset))
            CandidateList.SelectedItem = preset;
        else if (_view.Count > 0)
            CandidateList.SelectedIndex = 0;

        StatusText.Text = _view.Count > 0
            ? $"{_view.Count} 人"
            : q.Length > 0 && tab?.Class is not null
                ? "本班没有匹配；可切到「全部」再搜。"
                : "没有匹配的考生。";
    }

    private void ClassTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_all.Count == 0) return;
        Filter();
    }

    private void Choose()
    {
        if (CandidateList.SelectedItem is not Candidate c)
        {
            StatusText.Text = "请先选中一个考生。";
            return;
        }
        Picked = c.Student;
        PickedClass = c.Class;
        DialogResult = true;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => Filter();

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && _view.Count > 0)
        {
            CandidateList.SelectedIndex = 0;
            CandidateList.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _view.Count == 1)
        {
            Choose();
            e.Handled = true;
        }
    }

    private void CandidateList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Choose();

    private void CandidateList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Choose();
            e.Handled = true;
        }
    }

    private void OkButton_Click(object sender, RoutedEventArgs e) => Choose();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
