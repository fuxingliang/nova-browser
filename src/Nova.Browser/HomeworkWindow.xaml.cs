using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Nova.Browser;

/// <summary>
/// 作业收发（本机台账）：记录作业名称、班级、截止日期、状态与附件，支持按状态筛选。
/// 学生端/服务端接入前，先把“布置 → 收回 → 批改”的流程跑起来。
/// </summary>
public partial class HomeworkWindow : Window
{
    private List<HomeworkItem> _all = [];
    private HomeworkItem? _current;
    private bool _loading;

    /// <summary>可带一份已生成的文件（练习单 / 课件）预填，用于从备课模块直接“布置为作业”。</summary>
    public HomeworkWindow(Window owner, string? attachment = null, string? title = null, string? subject = null)
    {
        InitializeComponent();
        Owner = owner;
        _all = HomeworkStore.Load();
        RefreshList();
        NewHomework();

        if (attachment is { Length: > 0 })
        {
            TitleBox.Text = title is { Length: > 0 } ? title : Path.GetFileNameWithoutExtension(attachment);
            SubjectBox.Text = subject is { Length: > 0 } ? subject : "数学";
            AttachmentBox.Text = attachment;
            StatusText.Text = "已带入附件，填好班级与截止日期后点“保存作业”。";
            ClassNameBox.Focus();
        }
    }

    private void RefreshList(string? selectId = null)
    {
        var status = (StatusFilterBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "全部状态";
        var query = SearchBox.Text.Trim();
        var items = _all.Where(x =>
                (status == "全部状态" || x.Status == status) &&
                (query.Length == 0 ||
                 x.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 x.ClassName.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(x => x.DueDate)
            .ThenByDescending(x => x.CreatedAt)
            .ToList();

        HomeworkList.ItemsSource = items;
        CountText.Text = items.Count == _all.Count
            ? $"{_all.Count} 份"
            : $"{items.Count} / {_all.Count} 份";

        if (selectId is { Length: > 0 })
        {
            var target = items.FirstOrDefault(x => x.Id == selectId);
            if (target is not null) HomeworkList.SelectedItem = target;
        }
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || HomeworkList is null) return;
        RefreshList();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (HomeworkList is null) return;
        RefreshList();
    }

    private void HomeworkList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || HomeworkList.SelectedItem is not HomeworkItem item) return;
        _current = item;
        LoadEditor(item);
        StatusText.Text = $"正在编辑：{item.Title}";
    }

    private void LoadEditor(HomeworkItem item)
    {
        _loading = true;
        TitleBox.Text = item.Title;
        ClassNameBox.Text = item.ClassName;
        SubjectBox.Text = item.Subject;
        DueDateBox.Text = item.DueDate.ToString("yyyy-MM-dd");
        SelectCombo(StatusBox, item.Status);
        AttachmentBox.Text = item.Attachment;
        NoteBox.Text = item.Note;
        _loading = false;
    }

    private void NewButton_Click(object sender, RoutedEventArgs e) => NewHomework();

    private void NewHomework()
    {
        _loading = true;
        _current = null;
        HomeworkList.SelectedItem = null;
        TitleBox.Text = "";
        ClassNameBox.Text = "";
        SubjectBox.Text = "数学";
        DueDateBox.Text = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd");
        StatusBox.SelectedIndex = 0;
        AttachmentBox.Text = "";
        NoteBox.Text = "";
        _loading = false;
        TitleBox.Focus();
        StatusText.Text = "新作业：填好名称与班级后点“保存作业”。";
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var title = TitleBox.Text.Trim();
        if (title.Length == 0)
        {
            StatusText.Text = "作业名称不能为空。";
            TitleBox.Focus();
            return;
        }

        var item = _current ?? new HomeworkItem();
        item.Title = title;
        item.ClassName = ClassNameBox.Text.Trim();
        item.Subject = SubjectBox.Text.Trim();
        item.DueDate = DateTime.TryParse(DueDateBox.Text.Trim(), out var due) ? due : DateTime.Today.AddDays(1);
        item.Status = (StatusBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "已布置";
        item.Attachment = AttachmentBox.Text.Trim();
        item.Note = NoteBox.Text.Trim();

        if (_current is null)
        {
            _all.Add(item);
            _current = item;
        }

        var ok = HomeworkStore.Save(_all);
        RefreshList(item.Id);
        StatusText.Text = ok
            ? $"已保存：{item.Title}（共 {_all.Count} 份）。"
            : "写入作业台账失败：请检查本机数据目录权限；本次修改只保留在窗口内。";
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            StatusText.Text = "先在左边选一份作业。";
            return;
        }
        if (MessageBox.Show(this, "删除这份作业记录？", "作业收发",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        _all.RemoveAll(x => x.Id == _current.Id);
        var ok = HomeworkStore.Save(_all);
        NewHomework();
        RefreshList();
        StatusText.Text = ok ? "已删除。" : "已从当前列表移除，但写回台账失败：请检查目录权限。";
    }

    private void PickAttachmentButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择作业附件",
            Filter = "练习单 / 课件 (*.html;*.pdf;*.png)|*.html;*.pdf;*.png|所有文件 (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) == true) AttachmentBox.Text = dialog.FileName;
    }

    private void OpenAttachmentButton_Click(object sender, RoutedEventArgs e)
    {
        var path = AttachmentBox.Text.Trim();
        if (path.Length == 0 || !File.Exists(path))
        {
            StatusText.Text = "附件不存在，请重新选择。";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "打开附件失败：" + ex.Message;
        }
    }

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
