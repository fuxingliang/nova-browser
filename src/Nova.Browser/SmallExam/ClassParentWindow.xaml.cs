using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Nova.Browser;

/// <summary>
/// 班级家长管理：按「班级名册」而不是某一场考试来管理家长绑定。
/// <para>
/// 缺考 / 请假 / 新转来的学生在名册里，也照样能发码、看绑定、复制未绑定名单、导出表格。
/// 10 个班时靠「班级下拉 + 搜索 + 筛选 + 勾选批量」操作，不必逐个班翻考试。
/// </para>
/// </summary>
public partial class ClassParentWindow : Window
{
    private const int CodeDays = 30;        // 绑定码有效期（天）

    private List<SmallExamCloud.ParentClass> _classes = [];
    private List<SmallExamCloud.ParentClassStudent> _view = [];
    private SmallExamCloud.ParentClass? _class;
    private readonly string _preferClass;
    private string _sortKey = "no";
    private bool _sortAsc = true;
    private bool _busy;
    private bool _loading;

    public ClassParentWindow(Window owner, string? preferClass = null)
    {
        InitializeComponent();
        Owner = owner;
        _preferClass = preferClass ?? "";
        StudentList.SelectionChanged += (_, _) => UpdateButtons();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        await ReloadAsync();
    }

    // ──────────────────────── 读取 ────────────────────────

    private async Task ReloadAsync()
    {
        if (_busy) return;
        SetBusy(true, "正在读取班级名单与家长绑定…");
        var ov = await SmallExamCloud.ParentOverviewAsync();
        SetBusy(false);

        if (!ov.Ok)
        {
            _classes = [];
            _class = null;
            _loading = true;
            ClassBox.ItemsSource = null;
            _loading = false;
            ApplyView();
            GlobalText.Text = "";
            StatText.Text = "读取失败：" + Hint(ov.Error);
            return;
        }

        var keep = (_class?.ClassName ?? _preferClass).Trim();
        _classes = ov.Classes;
        _loading = true;
        ClassBox.ItemsSource = null;
        ClassBox.ItemsSource = _classes;
        var pick = _classes.FirstOrDefault(c => c.ClassName == keep) ?? _classes.FirstOrDefault();
        ClassBox.SelectedItem = pick;
        _loading = false;
        _class = pick;

        GlobalText.Text = $"全部班级：{ov.TotalStudents} 人 · 已绑定家长 {ov.Bound} 人 · 未绑定 {ov.Unbound} 人"
                          + $" · 待用绑定码 {ov.Pending} 个";
        StatusText.Text = ov.FromRoster
            ? "名单来自你上传的班级名册（缺考学生也在内）。"
            : "云端还没有班级名册，暂用最近一场考试的学生兜底：缺考学生可能不在列表里，建议先到「班级与名册」补全并上传。";
        UpdateStat();
        ApplyView();
    }

    private void UpdateStat()
    {
        if (_class is null)
        {
            StatText.Text = _classes.Count == 0
                ? "云端还没有可管理的班级名单：先到「班级与名册」点「上传到云端」。"
                : "";
            return;
        }
        var viewed = _class.Students.Count(x => x.Viewed);
        StatText.Text = $"当前班级：{_class.Total} 人 · 已绑定家长 {_class.Bound} 人"
                        + $" · 未绑定 {_class.Unbound} 人 · 待用码 {_class.Pending} 个 · 家长已查看过 {viewed} 人";
    }

    // ──────────────────────── 搜索 / 筛选 / 排序 ────────────────────────

    private static int NoNum(string no) => int.TryParse(no, out var n) ? n : int.MaxValue;

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyView();

    private void FilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyView();

    private void ClassBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _class = ClassBox.SelectedItem as SmallExamCloud.ParentClass;
        UpdateStat();
        ApplyView();
    }

    private void Header_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not GridViewColumnHeader h) return;
        var key = (h.Content as string) switch
        {
            "学号" => "no",
            "姓名" => "name",
            "班级" => "class",
            "家长绑定" => "parents",
            "家长查看" => "view",
            "绑定码" => "code",
            _ => "",
        };
        if (key.Length == 0) return;
        if (_sortKey == key) _sortAsc = !_sortAsc;
        else { _sortKey = key; _sortAsc = true; }
        ApplyView();
    }

    private void ApplyView()
    {
        if (StudentList is null) return;   // InitializeComponent 期间会先触发一次
        IEnumerable<SmallExamCloud.ParentClassStudent> q =
            _class?.Students ?? new List<SmallExamCloud.ParentClassStudent>();

        var kw = SearchBox?.Text?.Trim() ?? "";
        if (kw.Length > 0)
        {
            q = q.Where(x => x.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                          || x.No.Contains(kw, StringComparison.OrdinalIgnoreCase)
                          || x.PendingCode.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }
        switch (FilterBox?.SelectedIndex ?? 0)
        {
            case 1: q = q.Where(x => x.Parents <= 0); break;
            case 2: q = q.Where(x => x.Parents <= 0 && x.PendingCode.Length > 0); break;
            case 3: q = q.Where(x => x.Parents > 0); break;
            case 4: q = q.Where(x => !x.Viewed); break;
            case 5: q = q.Where(x => x.Viewed); break;
        }
        var list = _sortKey switch
        {
            "name" => q.OrderBy(x => x.Name, StringComparer.CurrentCulture).ToList(),
            "class" => q.OrderBy(x => x.ClassName).ThenBy(x => NoNum(x.No)).ToList(),
            "parents" => q.OrderBy(x => x.Parents).ThenBy(x => NoNum(x.No)).ToList(),
            "view" => q.OrderBy(x => x.Viewed).ThenBy(x => x.LastViewAt).ToList(),
            "code" => q.OrderBy(x => x.PendingCode).ToList(),
            _ => q.OrderBy(x => NoNum(x.No)).ThenBy(x => x.Name).ToList(),
        };
        if (!_sortAsc) list.Reverse();
        _view = list;

        StudentList.ItemsSource = null;
        StudentList.ItemsSource = _view;
        var total = _class?.Students.Count ?? 0;
        if (CountText is not null)
            CountText.Text = _view.Count == total ? $"共 {total} 人" : $"{_view.Count} / {total} 人";
        UpdateButtons();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => SetSelected(_view, true);

    private void SelectNone_Click(object sender, RoutedEventArgs e) => SetSelected(_view, false);

    private void InvertSelect_Click(object sender, RoutedEventArgs e)
    {
        foreach (var x in _view) x.Selected = !x.Selected;
        RefreshRows();
    }

    private void SetSelected(IEnumerable<SmallExamCloud.ParentClassStudent> rows, bool value)
    {
        foreach (var x in rows) x.Selected = value;
        RefreshRows();
    }

    private void RefreshRows()
    {
        StudentList.ItemsSource = null;
        StudentList.ItemsSource = _view;
    }

    // ──────────────────────── 发码 / 家长 ────────────────────────

    private SmallExamCloud.ParentClassStudent? Pick()
    {
        if (StudentList.SelectedItem is SmallExamCloud.ParentClassStudent p) return p;
        StatusText.Text = "先在列表里选一个学生。";
        return null;
    }

    private async void CodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (Pick() is { } p) await IssueCodeAsync(p, forceNew: false);
    }

    private async void RegenButton_Click(object sender, RoutedEventArgs e)
    {
        if (Pick() is { } p) await IssueCodeAsync(p, forceNew: true);
    }

    private async void StudentList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (StudentList.SelectedItem is SmallExamCloud.ParentClassStudent p) await IssueCodeAsync(p, forceNew: false);
    }

    private async Task IssueCodeAsync(SmallExamCloud.ParentClassStudent p, bool forceNew)
    {
        if (_busy) return;
        if (forceNew && !ConfirmDialog.Ask(this, "重新生成绑定码？",
                $"将为「{p.Display}」生成一张新的家长绑定码。\n\n"
                + "这个学生手上还没用过的旧码会立即作废。",
                okText: "生成新码", cancelText: "取消",
                note: "已绑定的家长不受影响。若有家长绑错了孩子，请先点「家长…」移除，再把新码发给对的人。"))
            return;

        SetBusy(true, forceNew ? $"正在为 {p.Display} 生成新的绑定码…" : $"正在读取 {p.Display} 的绑定码…");
        var bc = await SmallExamCloud.NewBindCodeAsync(p.StudentKey, CodeDays, forceNew: forceNew);
        SetBusy(false);
        if (!bc.Ok)
        {
            StatusText.Text = "生成失败：" + Hint(bc.Error);
            return;
        }
        StatusText.Text = forceNew
            ? $"已为 {p.Display} 重新生成绑定码（{SmallExamCloud.DateText(bc.ExpiresAt)} 前有效），旧码已作废。"
            : bc.Reused
                ? $"已显示 {p.Display} 手上仍在用的绑定码（{SmallExamCloud.DateText(bc.ExpiresAt)} 前有效，未换码）。"
                : $"已为 {p.Display} 生成新的绑定码（{SmallExamCloud.DateText(bc.ExpiresAt)} 前有效）。";
        new ParentCodeWindow(
            bc.StudentName.Length > 0 ? bc.StudentName : p.Name,
            bc.StudentNo.Length > 0 ? bc.StudentNo : p.No,
            bc.ClassName.Length > 0 ? bc.ClassName : p.ClassName,
            bc.Code, SmallExamCloud.BuildParentUrl(bc.Code), bc.ExpiresAt)
        { Owner = this }.ShowDialog();
        await ReloadAsync();
    }

    private async void FamilyButton_Click(object sender, RoutedEventArgs e)
    {
        if (Pick() is not { } p) return;
        var win = new FamilyWindow(p.StudentKey, p.Display, this);
        win.Changed += async () => await ReloadAsync();
        win.ShowDialog();
        await ReloadAsync();
    }

    // ──────────────────────── 批量：打印 / 复制 / 导出 ────────────────────────

    private async void PrintButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var chosen = _view.Where(x => x.Selected).ToList();
        if (chosen.Count == 0)
        {
            StatusText.Text = "先在列表里勾选要打印的学生（可先「全选」）。";
            return;
        }
        var pending = chosen.Count(x => x.PendingCode.Length > 0);
        var msg = $"将为勾选的 {chosen.Count} 名学生打印家长绑定条（A4，一人一条）。\n\n";
        if (pending > 0) msg += $"其中 {pending} 人手上已有待用码，会原样重打，不会换码。\n\n";
        msg += "打印后请裁开，一人一张交到对应家长手里；整张纸不要外传或拍照发群。";
        if (MessageBox.Show(this, msg, "打印绑定条", MessageBoxButton.OKCancel, MessageBoxImage.Information)
            != MessageBoxResult.OK) return;

        SetBusy(true, "正在获取绑定码…");
        var (ok, err, got) = await SmallExamCloud.NewBindCodesAsync(chosen.Select(c => c.StudentKey), CodeDays);
        if (!ok)
        {
            SetBusy(false);
            StatusText.Text = "获取绑定码失败：" + Hint(err);
            return;
        }
        var byKey = got.Where(g => g.Ok)
            .GroupBy(g => g.StudentKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Code, StringComparer.Ordinal);
        var slips = new List<(SmallExamCloud.StudentBinding Stu, string Code)>();
        var missing = new List<string>();
        foreach (var it in chosen)
        {
            if (byKey.TryGetValue(it.StudentKey, out var code) && !string.IsNullOrEmpty(code))
            {
                slips.Add((new SmallExamCloud.StudentBinding
                {
                    StudentKey = it.StudentKey, No = it.No, Name = it.Name, ClassName = it.ClassName,
                }, code));
            }
            else missing.Add(it.Display);
        }
        SetBusy(false);
        await ReloadAsync();

        var denied = got.Count(g => !g.Ok && g.Error == "need_head_teacher");
        if (slips.Count == 0)
        {
            StatusText.Text = denied > 0
                ? "这个班已设班主任，家长码由班主任统一发放；任课老师只能点「发码」给单个学生补一张。"
                : "没有拿到可打印的绑定码" + (missing.Count > 0 ? "：" + string.Join("、", missing.Take(5)) : "。");
            return;
        }
        if (denied > 0)
        {
            StatusText.Text = $"这个班已设班主任：{denied} 名学生的家长码需要班主任统一发；"
                              + $"本次只打印了你负责的 {slips.Count} 人。";
        }

        var dlg = new PrintDialog();
        if (dlg.ShowDialog() != true)
        {
            StatusText.Text = $"已取到 {slips.Count} 个绑定码，但放弃了打印。需要时可再点「打印绑定条」。";
            return;
        }
        try
        {
            var title = _class is null ? "家长绑定条" : _class.ClassName + " 家长绑定条";
            dlg.PrintDocument(ScoreCloudWindow.BuildSlips(slips).DocumentPaginator, title);
            StatusText.Text = $"已打印 {slips.Count} 条绑定码"
                              + (missing.Count > 0 ? $"，{missing.Count} 人取码失败" : "")
                              + "（裁开一人一张发出去）。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"打印失败：{ex.Message}（码已生成，可重打）";
        }
    }

    private void CopyUnbound_Click(object sender, RoutedEventArgs e)
    {
        if (_class is null) return;
        var unbound = _class.Students
            .Where(x => x.Parents <= 0)
            .OrderBy(x => NoNum(x.No)).ThenBy(x => x.Name).ToList();
        if (unbound.Count == 0)
        {
            StatusText.Text = $"{_class.ClassName} 所有学生都已有家长绑定。";
            return;
        }
        var sb = new StringBuilder();
        sb.AppendLine($"{_class.ClassName} 还没有家长绑定 {unbound.Count} 人（{DateTime.Now:MM-dd HH:mm}）：");
        foreach (var x in unbound)
            sb.AppendLine($"{x.ClassName} {x.No} {x.Name}".Trim());
        try
        {
            Clipboard.SetText(sb.ToString().TrimEnd());
            StatusText.Text = $"已复制 {_class.ClassName} 未绑定名单（{unbound.Count} 人）。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "复制失败：" + ex.Message;
        }
    }

    /// <summary>把当前列表（含搜索/筛选/排序结果）导出成 CSV，Excel 可直接打开。</summary>
    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_view.Count == 0)
        {
            StatusText.Text = "当前列表是空的，没有可导出的学生。";
            return;
        }
        var name = _class?.ClassName ?? "班级";
        var dlg = new SaveFileDialog
        {
            Title = "导出家长绑定表格",
            Filter = "CSV 表格（Excel 可打开）|*.csv",
            FileName = $"{name}_家长绑定_{DateTime.Now:yyyyMMdd}.csv",
            AddExtension = true,
            DefaultExt = ".csv",
        };
        if (dlg.ShowDialog(this) != true) return;

        var sb = new StringBuilder();
        sb.AppendLine("班级,学号,姓名,已绑定家长,绑定码,家长查看");
        foreach (var x in _view)
        {
            sb.AppendLine(string.Join(",", new[]
            {
                Csv(x.ClassName), Csv(x.No), Csv(x.Name),
                x.Parents.ToString(),
                Csv(x.PendingCode),
                Csv(x.Viewed && x.ParsedView is { } dt ? "已看 " + dt.ToString("yyyy-MM-dd HH:mm") : "从未查看"),
            }));
        }
        try
        {
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            StatusText.Text = $"已导出 {_view.Count} 人到 {dlg.FileName}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "导出失败：" + ex.Message;
        }
    }

    private static string Csv(string s)
    {
        s ??= "";
        return s.Contains(',') || s.Contains('"') || s.Contains('\n')
            ? "\"" + s.Replace("\"", "\"\"") + "\""
            : s;
    }

    // ──────────────────────── 状态 ────────────────────────

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = ReloadAsync();

    private void SetBusy(bool busy, string? text = null)
    {
        _busy = busy;
        if (StudentList is not null) StudentList.IsEnabled = !busy;
        if (ClassBox is not null) ClassBox.IsEnabled = !busy;
        if (text is not null) StatusText.Text = text;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var has = _class is not null && !_busy;
        var picked = has && StudentList?.SelectedItem is SmallExamCloud.ParentClassStudent;
        if (CodeButton is not null)
        {
            CodeButton.IsEnabled = picked;
            RegenButton.IsEnabled = picked;
            FamilyButton.IsEnabled = picked;
            PrintButton.IsEnabled = has;
        }
    }

    private static string Hint(string error) => error switch
    {
        "feature_denied" => "本单位还没开通「成绩上云」功能，请联系管理员开通。",
        "license_expired" => "账号授权已过期，续期后再试。",
        "invalid_token" => "登录已失效，请重新登录。",
        "no_server" => "还没有设置校园服务器地址。",
        "student_full" => "这个学生已经绑定了 3 个账号（老师发码 + 家长邀请合计）。要换人，请先点「家长…」移除一位。",
        "unknown_student" => "这个学生不在你的名下（可能已被删除或换了班级）。",
        "not_bound" => "这位家长已经不在绑定里了。",
        "need_head_teacher" => "这个班已设班主任，家长码由班主任统一发放；任课老师可点「发码」给单个学生补一张。",
        _ => "读取失败（" + CampusAuth.ErrorText(error) + "）。",
    };

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
