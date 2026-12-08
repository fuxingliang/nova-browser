using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// 共享考试窗口：发起端显示共享码；接收端输入共享码或从「本校最近共享」里选择。
/// 共享内容只有题框坐标与评分标准，不含图片、学生信息和成绩。
/// </summary>
public partial class ShareExamWindow : Window
{
    private readonly SharedExamInfo? _created;
    private bool _loading;
    private bool _joining;
    private List<SharedExamInfo> _all = [];

    /// <summary>加入成功后由调用方读取：云端共享考试元信息 + 方案。</summary>
    public SharedExamInfo? JoinedInfo { get; private set; }
    public ExamPlan? JoinedPlan { get; private set; }

    public ShareExamWindow(Window owner, SharedExamInfo? created = null)
    {
        InitializeComponent();
        Owner = owner;
        _created = created;

        if (created is not null)
        {
            CreatedPanel.Visibility = Visibility.Visible;
            JoinPanel.Visibility = Visibility.Collapsed;
            ShareCodeText.Text = created.ShareCode;
            ShareSummaryText.Text =
                $"{created.Title} · {created.PageCount} 页 / {created.QuestionCount} 题";
            UpdateHint.Visibility = created.Updated ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            Loaded += async (_, _) => await LoadListAsync();
        }
    }

    /// <summary>发起共享成功后显示共享码。</summary>
    public static void ShowCreated(Window owner, SharedExamInfo info)
        => new ShareExamWindow(owner, info).ShowDialog();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
        if (e.ClickCount == 1 && e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private static bool IsInsideButton(DependencyObject? d)
    {
        while (d is not null)
        {
            if (d is Button) return true;
            try { d = VisualTreeHelper.GetParent(d); }
            catch { d = LogicalTreeHelper.GetParent(d); }
        }
        return false;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void CopyCode_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ShareCodeText.Text);
            CopyHint.Text = "共享码已复制，可直接粘贴到微信/QQ 发给同科老师。";
        }
        catch
        {
            CopyHint.Text = "复制失败，请手动选中共享码。";
        }
    }

    private void CopyText_Click(object sender, RoutedEventArgs e)
    {
        var title = _created?.Title ?? "共享考试";
        var text = $"【Nova 共享考试】{title}\n"
                   + $"共享码：{ShareCodeText.Text}\n"
                   + "使用方法：Nova 浏览器 → 小考线 → 共享 → 加入共享考试，粘贴共享码。\n"
                   + "说明：只共享题框坐标和评分标准，不含图片、学生信息和成绩。";
        try
        {
            Clipboard.SetText(text);
            CopyHint.Text = "分享说明已复制，可直接粘贴到聊天窗口。";
        }
        catch
        {
            CopyHint.Text = "复制失败，请手动选中共享码。";
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadListAsync();

    private void ShareList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        DeleteShareButton.IsEnabled = ShareList.SelectedItem is SharedExamInfo { Mine: true };
    }

    private async void DeleteShareButton_Click(object sender, RoutedEventArgs e)
    {
        if (ShareList.SelectedItem is not SharedExamInfo { Mine: true } info)
        {
            JoinStatus.Text = "只能删除自己发布的共享。";
            return;
        }
        var ask = $"删除共享「{info.Title}」？\n\n"
                  + "删除后其他老师不能再加入；已加入老师的本地场次不受影响。";
        if (MessageBox.Show(ask, "删除共享", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            != MessageBoxResult.Yes) return;

        DeleteShareButton.IsEnabled = false;
        JoinStatus.Text = "正在删除…";
        var (ok, error) = await SmallExamCloud.RevokeSharedAsync(info.Id);
        if (!ok)
        {
            JoinStatus.Text = "删除失败：" + CampusAuth.ErrorText(error);
            DeleteShareButton.IsEnabled = true;
            return;
        }
        JoinStatus.Text = "已删除共享。";
        await LoadListAsync();
    }

    private async Task LoadListAsync()
    {
        if (_loading) return;
        _loading = true;
        RefreshButton.IsEnabled = false;
        JoinStatus.Text = "正在读取本校共享考试…";
        try
        {
            var (ok, error, items) = await SmallExamCloud.ListSharedAsync();
            if (!ok)
            {
                JoinStatus.Text = "读取失败：" + CampusAuth.ErrorText(error);
                return;
            }
            _all = items;
            RebuildFilters();
            ApplyFilter();
        }
        finally
        {
            _loading = false;
            RefreshButton.IsEnabled = true;
        }
    }

    /// <summary>年级 / 科目下拉：选项来自本校已有共享，另加「全部」。</summary>
    private void RebuildFilters()
    {
        var grade = (GradeFilter.SelectedItem as string) ?? "全部年级";
        var subject = (SubjectFilter.SelectedItem as string) ?? "全部科目";
        var grades = _all.Select(x => x.GradeText).Distinct().OrderBy(x => x).ToList();
        var subjects = _all.Select(x => x.Subject).Where(x => x.Length > 0).Distinct().OrderBy(x => x).ToList();
        _loading = true;
        try
        {
            GradeFilter.ItemsSource = new[] { "全部年级" }.Concat(grades).ToList();
            SubjectFilter.ItemsSource = new[] { "全部科目" }.Concat(subjects).ToList();
            GradeFilter.SelectedItem = GradeFilter.Items.Contains(grade) ? grade : "全部年级";
            SubjectFilter.SelectedItem = SubjectFilter.Items.Contains(subject) ? subject : "全部科目";
        }
        finally
        {
            _loading = false;
        }
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        ApplyFilter();
    }

    private void Keyword_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var grade = (GradeFilter.SelectedItem as string) ?? "全部年级";
        var subject = (SubjectFilter.SelectedItem as string) ?? "全部科目";
        var kw = (KeywordBox.Text ?? "").Trim();
        var items = _all.Where(x =>
                (grade == "全部年级" || x.GradeText == grade)
                && (subject == "全部科目" || x.Subject == subject)
                && (kw.Length == 0 || (x.Name + x.OwnerName).Contains(kw, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        ShareList.ItemsSource = items;
        DeleteShareButton.IsEnabled = false;
        ListEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListEmpty.Text = _all.Count == 0
            ? "还没有同校老师共享的考试；可以输入共享码加入，或先由一位老师共享。"
            : "没有符合筛选条件的共享考试，换个年级/科目或清空关键字试试。";
        JoinStatus.Text = items.Count == 0
            ? "没有可加入的共享考试。"
            : $"共 {items.Count} 份共享考试，双击或选中后点「加入选中的考试」。";
    }

    private async void JoinCodeButton_Click(object sender, RoutedEventArgs e)
    {
        var code = (CodeBox.Text ?? "").Trim().ToUpperInvariant();
        if (code.Length < 6)
        {
            JoinStatus.Text = "请输入 8 位共享码。";
            CodeBox.Focus();
            return;
        }
        await JoinAsync(code, byId: false);
    }

    private async void JoinSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (ShareList.SelectedItem is not SharedExamInfo info)
        {
            JoinStatus.Text = "请先在列表里选中一场考试。";
            return;
        }
        await JoinAsync(info.Id, byId: true);
    }

    private async void ShareList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ShareList.SelectedItem is SharedExamInfo info) await JoinAsync(info.Id, byId: true);
    }

    private async Task JoinAsync(string codeOrId, bool byId)
    {
        if (_joining) return;
        _joining = true;
        JoinPanel.IsEnabled = false;
        JoinStatus.Text = "正在加入…";
        try
        {
            var (ok, error, info, plan) = await SmallExamCloud.JoinSharedAsync(codeOrId, byId);
            if (!ok || info is null || plan is null || !plan.IsReady)
            {
                JoinStatus.Text = "加入失败：" + CampusAuth.ErrorText(ok ? "share_corrupted" : error);
                return;
            }
            JoinedInfo = info;
            JoinedPlan = plan;
            DialogResult = true;
        }
        finally
        {
            _joining = false;
            JoinPanel.IsEnabled = true;
        }
    }
}
