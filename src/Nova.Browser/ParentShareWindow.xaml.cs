using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Nova.Browser;

/// <summary>
/// 把课件分享给班级家长：勾选班级 → 家长在「老师分享的课件」里查看/下载。
/// 取消勾选并确定 = 取消对这些班的分享。
/// </summary>
public partial class ParentShareWindow : Window
{
    public sealed class ClassChoice : INotifyPropertyChanged
    {
        public ClassRoster Class { get; init; } = new();
        private bool _checked;
        public bool Checked
        {
            get => _checked;
            set
            {
                if (_checked == value) return;
                _checked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Checked)));
            }
        }
        public string Display => $"{(Class.Name.Length > 0 ? Class.Name : "（未命名）")}（{Class.Students.Count} 人）";
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly ObservableCollection<ClassChoice> _items = [];

    /// <summary>确定后要分享的班级；取消时为空。</summary>
    public List<(string Id, string Name)> SelectedClasses { get; private set; } = [];
    public bool Confirmed { get; private set; }

    public ParentShareWindow(Window owner, IReadOnlyList<string> fileTitles, IEnumerable<string>? checkedNames = null)
    {
        InitializeComponent();
        Owner = owner;
        SmallExamStore.LoadClasses();
        var pre = new HashSet<string>((checkedNames ?? Array.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
        foreach (var c in SmallExamStore.Classes)
            _items.Add(new ClassChoice { Class = c, Checked = pre.Contains(c.Name) });
        ClassList.ItemsSource = _items;

        var titles = (fileTitles ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        FilesText.Text = titles.Count <= 1
            ? "课件：" + (titles.FirstOrDefault() ?? "（未命名）")
            : $"要把 {titles.Count} 份课件分享给家长："
              + string.Join("、", titles.Take(5)) + (titles.Count > 5 ? "…" : "");
        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        OkButton.IsEnabled = _items.Count > 0;
        StatusText.Text = _items.Count == 0
            ? ""
            : (pre.Count > 0
                ? $"已勾选 {pre.Count} 个班（取消勾选就取消分享）。"
                : "还没勾选班级：确定后不会分享给任何家长。");
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in _items) i.Checked = true;
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in _items) i.Checked = false;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        SelectedClasses = _items.Where(x => x.Checked)
            .Select(x => (x.Class.Id, x.Class.Name)).ToList();
        Confirmed = true;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Confirmed = false;
        DialogResult = false;
    }
}
