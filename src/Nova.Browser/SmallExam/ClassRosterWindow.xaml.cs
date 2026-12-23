using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Nova.Browser;

/// <summary>
/// 班级库维护：左边选一个班，右边改它的班名/学期/名册（加人、删人、从 Excel 粘）。
/// <para>
/// 这里<b>只</b>管班级库（长期共用）；「本次考试参加哪些班」是这一场的事，在主窗口的「班级」下拉里勾——
/// 两件事分开放，省得老师对着一个勾选框猜"我到底在改什么"。
/// </para>
/// </summary>
public partial class ClassRosterWindow : Window
{
    private readonly ObservableCollection<ClassRow> _rows = [];
    /// <summary>程序化改动列表/选中项时抑制 SelectionChanged 的重复处理。</summary>
    private bool _loading;
    /// <summary>当前选中班的全校名册（比对/采用/上传都用它）。</summary>
    private SmallExamCloud.CanonRoster? _canon;
    private ClassRow? _canonRow;

    /// <summary>班级列表的一行：包一层是为了班名/人数改了以后能就地重画（模型本身不发变更通知）。</summary>
    private sealed class ClassRow : INotifyPropertyChanged
    {
        public ClassRoster Class { get; init; } = new();

        public string Display => Class.Display;

        /// <summary>班名/人数变了之后让列表这一行重画。</summary>
        public void Refresh() => Notify(nameof(Display));

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public ClassRosterWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        SmallExamStore.LoadClasses();
        ClassList.ItemsSource = _rows;
        Reload();
        Loaded += OnLoaded;
    }

    /// <summary>把班级库铺到左边列表（尽量保持原来选中的那个班）。</summary>
    private void Reload()
    {
        var keepId = (ClassList.SelectedItem as ClassRow)?.Class.Id;
        _rows.Clear();
        foreach (var c in SmallExamStore.Classes) _rows.Add(new ClassRow { Class = c });
        var row = _rows.FirstOrDefault(r => r.Class.Id == keepId) ?? _rows.FirstOrDefault();
        _loading = true;
        ClassList.SelectedItem = row;
        _loading = false;
        LoadEditor(row);
    }

    private void ClassList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        LoadEditor(ClassList.SelectedItem as ClassRow);
    }

    /// <summary>把选中班填进右边的编辑器（null = 没有选中，清空并禁用）。</summary>
    private void LoadEditor(ClassRow? row)
    {
        if (row is null)
        {
            NameInput.Text = "";
            TermInput.Text = "";
            RosterInput.Text = "";
            RosterCount.Text = "";
            DeleteClassButton.IsEnabled = false;
            SaveClassButton.IsEnabled = false;
            ParentButton.IsEnabled = false;
            _canon = null;
            _canonRow = null;
            CanonText.Text = "全校名册：先在左边选一个班。";
            CanonAdoptButton.IsEnabled = false;
            CanonPushButton.IsEnabled = false;
        }
        else
        {
            NameInput.Text = row.Class.Name;
            TermInput.Text = row.Class.Term;
            RosterInput.Text = SmallExamRoster.Format(row.Class.Students);
            RosterCount.Text = $"{row.Class.Students.Count} 人";
            DeleteClassButton.IsEnabled = true;
            SaveClassButton.IsEnabled = true;
            ParentButton.IsEnabled = true;
            _ = LoadCanonAsync(row);
        }
    }

    /// <summary>按当前班的名册打开「班级家长管理」：缺考学生也能发码/解绑。</summary>
    private void ParentButton_Click(object sender, RoutedEventArgs e)
    {
        if (ClassList.SelectedItem is not ClassRow row)
        {
            StatusText.Text = "先在左边选一个班。";
            return;
        }
        var name = NameInput.Text.Trim();
        new ClassParentWindow(this, name.Length > 0 ? name : row.Class.Name).ShowDialog();
        _ = LoadCanonAsync(row);
    }

    private void NewClassButton_Click(object sender, RoutedEventArgs e)
    {
        var c = SmallExamStore.CreateClass("新班级");
        var row = new ClassRow { Class = c };
        _rows.Add(row);
        _loading = true;
        ClassList.SelectedItem = row;
        _loading = false;
        LoadEditor(row);
        NameInput.Focus();
        NameInput.SelectAll();
        StatusText.Text = "已新建班级：填好名称与名册后点「保存这个班」。";
    }

    private void DeleteClassButton_Click(object sender, RoutedEventArgs e)
    {
        if (ClassList.SelectedItem is not ClassRow row) return;
        var label = row.Class.Name.Length > 0 ? row.Class.Name : "（未命名）";
        if (MessageBox.Show(this,
                $"从班级库删除「{label}」？\n\n只删班级库里的这个班；已考过的场次留有当时的名单快照，成绩不受影响。",
                "班级与名册", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;

        SmallExamStore.DeleteClass(row.Class);
        _rows.Remove(row);
        _loading = true;
        ClassList.SelectedItem = _rows.FirstOrDefault();
        _loading = false;
        LoadEditor(ClassList.SelectedItem as ClassRow);
        StatusText.Text = $"已从班级库删除「{label}」（历史场次不受影响）。";
    }

    private void SaveClassButton_Click(object sender, RoutedEventArgs e)
    {
        if (ClassList.SelectedItem is not ClassRow row) return;
        var name = NameInput.Text.Trim();
        if (name.Length == 0)
        {
            StatusText.Text = "班级名称不能为空（如 2605 / 七(3)班）。";
            NameInput.Focus();
            return;
        }
        var students = SmallExamRoster.Parse(RosterInput.Text);
        SmallExamStore.UpdateClass(row.Class, name, TermInput.Text, students);
        // 列表不重排（改个名就跳行会让人找不到），只重画这一行；班级库下次打开时已是排好序的
        row.Refresh();
        RosterCount.Text = $"{students.Count} 人";
        StatusText.Text = (students.Count == 0
            ? $"已保存「{name}」，但名册是空的（空名册的班不参与缺交核对）。"
            : $"已保存「{name}」：{students.Count} 人。")
            + " 记得点右下「上传到云端」同步给手机。";
        _ = LoadCanonAsync(row);
    }

    // ==================== 全校名册：双向比对（本机 ⇄ 同校同班共用一份） ====================

    /// <summary>查一次全校名册，并和当前本机名单逐人比对，结果直接写在编辑器下方。</summary>
    private async Task LoadCanonAsync(ClassRow? row)
    {
        _canonRow = row;
        _canon = null;
        CanonAdoptButton.IsEnabled = false;
        CanonPushButton.IsEnabled = false;
        if (row is null) return;
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            CanonText.Text = "全校名册：未登录校园账号 —— 登录后可以和同校同班的其他老师共用一份名单。";
            return;
        }
        CanonText.Text = "全校名册：查询中…";
        var cur = await SmallExamCloud.GetCanonRosterAsync(row.Class.Id, row.Class.Name);
        if (!ReferenceEquals(_canonRow, row)) return;   // 期间已经切到别的班
        if (!cur.Ok)
        {
            CanonText.Text = "全校名册：读取失败（" + CampusAuth.ErrorText(cur.Error) + "）";
            return;
        }
        _canon = cur;
        CanonAdoptButton.IsEnabled = !cur.Empty;
        CanonPushButton.IsEnabled = cur.CanEdit;
        var local = row.Class.Students;
        if (cur.Empty)
        {
            CanonText.Text = $"全校名册：这个班还没有（本机 {local.Count} 人）。"
                + (cur.CanEdit
                    ? "点「上传我的名单」创建全校名册，同班各科老师就用同一份。"
                    : "你还不是这个班的班主任，等班主任建好后再采用。");
            return;
        }
        var (added, addedNames, missing, missingNames, changed) = CompareRoster(cur.Students, local);
        var head = $"全校名册 v{cur.Version} · {cur.Students.Count} 人（本机 {local.Count} 人）";
        if (added == 0 && missing == 0 && changed == 0)
        {
            CanonText.Text = head + " · 与本机一致。";
            return;
        }
        var parts = new List<string> { head };
        if (added > 0) parts.Add($"全校比本机多 {added} 人：{Sample(addedNames)}");
        if (missing > 0) parts.Add($"本机比全校多 {missing} 人：{Sample(missingNames)}");
        if (changed > 0) parts.Add($"{changed} 处姓名写法不一致");
        parts.Add(cur.CanEdit
            ? "可点「用全校名册覆盖本地」或「上传我的名单」。"
            : "你不是班主任：可以先用全校名册，本机改动要等班主任同步。");
        CanonText.Text = string.Join("；", parts) + "。";
    }

    private static string Sample(List<string> names) =>
        string.Join("、", names.Take(6)) + (names.Count > 6 ? "…" : "");

    private static string RosterKey(RosterStudent s) =>
        s.No.Length > 0 ? "no:" + s.No : "name:" + s.Name;

    private static string RosterLabel(RosterStudent s) =>
        (s.No.Length > 0 ? s.No + " " : "") + s.Name;

    /// <summary>全校名册 vs 本机名单：全校多出的 / 本机多出的 / 同人但姓名写法不同。</summary>
    private static (int Added, List<string> AddedNames, int Missing, List<string> MissingNames, int Changed)
        CompareRoster(IEnumerable<RosterStudent> school, IEnumerable<RosterStudent> local)
    {
        var a = new Dictionary<string, RosterStudent>(StringComparer.Ordinal);
        foreach (var s in school) a.TryAdd(RosterKey(s), s);
        var added = new List<string>();
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int changed = 0;
        foreach (var s in local)
        {
            var k = RosterKey(s);
            seen.Add(k);
            if (!a.TryGetValue(k, out var t)) missing.Add(RosterLabel(s));
            else if (!string.Equals(t.Name, s.Name, StringComparison.Ordinal)) changed++;
        }
        foreach (var kv in a)
            if (!seen.Contains(kv.Key)) added.Add(RosterLabel(kv.Value));
        return (added.Count, added, missing.Count, missing, changed);
    }

    /// <summary>把全校名册抄回本机这个班（以全校为准）。</summary>
    private void CanonAdoptButton_Click(object sender, RoutedEventArgs e)
    {
        if (ClassList.SelectedItem is not ClassRow row || _canon is null || _canon.Empty) return;
        var label = row.Class.Name.Length > 0 ? row.Class.Name : "（未命名）";
        if (MessageBox.Show(this,
                $"用全校名册覆盖本机「{label}」？\n\n本机这个班的名单会换成全校名册（{_canon.Students.Count} 人），"
                + "本机多出来的人会被去掉；已考过的场次留有名单快照，成绩不受影响。",
                "班级与名册", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        var students = _canon.Students.Select(x => new RosterStudent { No = x.No, Name = x.Name }).ToList();
        SmallExamStore.UpdateClass(row.Class, row.Class.Name, row.Class.Term, students);
        row.Refresh();
        LoadEditor(row);
        StatusText.Text = $"已用全校名册覆盖本机「{label}」：{students.Count} 人。";
    }

    /// <summary>把右边这份名单写进全校名册（带版本号，同事刚改过就只提示不覆盖）。</summary>
    private async void CanonPushButton_Click(object sender, RoutedEventArgs e)
    {
        if (ClassList.SelectedItem is not ClassRow row || _canon is null) return;
        var students = SmallExamRoster.Parse(RosterInput.Text);
        if (students.Count == 0)
        {
            StatusText.Text = "名册是空的：先在右边填好名单再上传全校名册。";
            return;
        }
        var label = row.Class.Name.Length > 0 ? row.Class.Name : "（未命名）";
        if (MessageBox.Show(this,
                $"把「{label}」的 {students.Count} 人写进全校名册？\n\n同班各科老师会立刻看到这份名单；"
                + "如果是新班，会自动建好校级名册。",
                "班级与名册", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        CanonPushButton.IsEnabled = false;
        var (ok, error, _, detail) = await SmallExamCloud.SaveCanonRosterAsync(
            row.Class.Id, row.Class.Name, "", _canon.Version, students);
        StatusText.Text = ok
            ? $"已写进全校名册：{students.Count} 人（新版本）。"
            : "上传全校名册失败：" + (detail.Length > 0 ? detail : CampusAuth.ErrorText(error));
        await LoadCanonAsync(row);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    // ==================== 云端同步（按校园账号隔离；只含班级与学号姓名，不含成绩） ====================

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        await RefreshCloudStateAsync();
    }

    /// <summary>查一次云端状态，显示「几个班 · 几人 · 什么时候传的」。</summary>
    private async Task RefreshCloudStateAsync()
    {
        // 两个按钮只跟"有没有登录"挂钩：**查询失败不该连上传都点不了**。
        // 班级名册本来就在本机，上传哪怕失败也会给出明确原因；把按钮焊死只会让人没法自救。
        var loggedIn = CampusAuth.Shared.IsLoggedIn;
        CloudUploadButton.IsEnabled = loggedIn;
        CloudDownloadButton.IsEnabled = loggedIn;
        if (!loggedIn)
        {
            CloudText.Text = "云端：未登录校园账号 —— 先在主窗口登录，才能把班级名册同步到云端。";
            return;
        }
        CloudText.Text = "云端：查询中…";
        var r = await SmallExamCloud.DownloadAsync();
        CloudText.Text = SmallExamCloud.Describe(r);
        if (r.Ok) CloudDownloadButton.IsEnabled = !r.Empty;   // 云端还没有东西就别点"恢复"
    }

    /// <summary>把本机班级库整体提交到云端（以电脑端为准）。</summary>
    private async void CloudUploadButton_Click(object sender, RoutedEventArgs e)
    {
        if (SmallExamStore.Classes.Count == 0)
        {
            StatusText.Text = "本机还没有班级，先在左边「新建班级」建好再上传。";
            return;
        }
        CloudUploadButton.IsEnabled = false;
        CloudDownloadButton.IsEnabled = false;
        CloudText.Text = "云端：正在上传…";
        try
        {
            var r = await SmallExamCloud.UploadAsync();
            if (r.Ok)
            {
                StatusText.Text = $"已上传到云端：{r.ClassCount} 个班 · {r.StudentCount} 人（版本 {r.Version}）。"
                    + "同一校园账号的手机与其它电脑都能用了。";
                StatusText.Text += await SyncCanonRostersAsync();
                if (ClassList.SelectedItem is ClassRow cr) await LoadCanonAsync(cr);
            }
            else
            {
                StatusText.Text = "上传失败：" + CampusAuth.ErrorText(r.Error);
            }
            CloudText.Text = SmallExamCloud.Describe(r);
        }
        finally
        {
            CloudUploadButton.IsEnabled = CampusAuth.Shared.IsLoggedIn;
            CloudDownloadButton.IsEnabled = CampusAuth.Shared.IsLoggedIn;
        }
    }

    /// <summary>
    /// 顺便把「我是班主任」的班写进全校名册（校里每个班只有一份，同班各科老师共用）。
    /// 任课老师只更新自己的本地备份；别人刚改过（版本冲突）也不覆盖，只提示。
    /// </summary>
    private async Task<string> SyncCanonRostersAsync()
    {
        int saved = 0, conflict = 0, readonlyN = 0, failed = 0;
        var notes = new List<string>();
        foreach (var c in SmallExamStore.Classes)
        {
            if (c.Students.Count == 0) continue;
            var cur = await SmallExamCloud.GetCanonRosterAsync(c.Id, c.Name);
            if (!cur.Ok)
            {
                failed++;
                continue;
            }
            if (!cur.CanEdit)
            {
                readonlyN++;
                continue;
            }
            var (ok, error, _, detail) = await SmallExamCloud.SaveCanonRosterAsync(
                c.Id, c.Name, "", cur.Version, c.Students);
            if (ok) saved++;
            else if (error == "roster_conflict")
            {
                conflict++;
                if (detail.Length > 0) notes.Add(c.Name + "：" + detail);
            }
            else failed++;
        }
        if (saved == 0 && conflict == 0 && readonlyN == 0 && failed == 0) return "";
        var parts = new List<string>();
        if (saved > 0) parts.Add($"{saved} 个班已同步到全校名册");
        if (conflict > 0) parts.Add($"{conflict} 个班的全校名册被同事刚改过，本次没有覆盖（先「从云端恢复」再改）");
        if (readonlyN > 0) parts.Add($"{readonlyN} 个班你不是班主任，只更新了本地备份");
        if (failed > 0) parts.Add($"{failed} 个班同步失败");
        var text = "\n全校名册：" + string.Join("；", parts) + "。";
        if (notes.Count > 0) text += "\n" + string.Join("\n", notes.Take(5));
        return text;
    }

    /// <summary>用云端那份班级名册替换本机班级库（换电脑 / 重装后恢复）。</summary>
    private async void CloudDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this,
                "用云端的班级名册替换本机班级库？\n\n本机的班级与名单会被云端那份覆盖"
                + "（已考过的场次留有当时的名单快照，成绩不受影响）。",
                "班级与名册", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;

        CloudUploadButton.IsEnabled = false;
        CloudDownloadButton.IsEnabled = false;
        CloudText.Text = "云端：正在下载…";
        try
        {
            var r = await SmallExamCloud.DownloadAsync();
            if (!r.Ok)
            {
                StatusText.Text = "下载失败：" + CampusAuth.ErrorText(r.Error);
                CloudText.Text = SmallExamCloud.Describe(r);
                return;
            }
            if (r.Empty)
            {
                StatusText.Text = "云端还没有班级名册，没什么可恢复的（在别的电脑上先「上传到云端」）。";
                CloudText.Text = SmallExamCloud.Describe(r);
                return;
            }
            SmallExamStore.ReplaceClasses(r.Classes);
            Reload();
            StatusText.Text = $"已从云端恢复：{r.Classes.Count} 个班 · {r.Classes.Sum(c => c.Students.Count)} 人。";
            CloudText.Text = SmallExamCloud.Describe(r);
        }
        finally
        {
            CloudUploadButton.IsEnabled = CampusAuth.Shared.IsLoggedIn;
            CloudDownloadButton.IsEnabled = CampusAuth.Shared.IsLoggedIn;
        }
    }
}
