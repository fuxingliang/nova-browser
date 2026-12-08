using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// 成绩上云 + 家长绑定：老师在这里把本场考试的<b>结构化成绩</b>传到云端，
/// 并给学生发「家长绑定码」（勾选后批量打印成 A4 条，或单个补发）。
/// <para>
/// 码是「一码一人」：一个学生同时只有一个有效码；重复打开/重复打印会<b>复用同一张码</b>，
/// 只有显式作废重发才会换码。
/// </para>
/// </summary>
public partial class ScoreCloudWindow : Window
{
    private const int CodeDays = 30;        // 绑定码有效期（天）
    private const double PageW = 793.7;     // A4 宽（96dpi）
    private const double PageH = 1122.5;    // A4 高
    private const double PageMargin = 22;
    private const double SlipW = 366;
    private const double SlipH = 148;
    private const int SlipCols = 2;

    private readonly SmallExamSession _session;
    private readonly string? _scopeClass;   // null = 整场；"" = 未分班；其它 = 只处理这个班
    private List<SmallExamCloud.StudentBinding> _items = [];
    private SmallExamCloud.CloudExam? _cloudExam;
    private bool _busy;

    public ScoreCloudWindow(SmallExamSession session, string? classFilter = null)
    {
        InitializeComponent();
        _session = session;
        _scopeClass = classFilter;
        var classes = session.ClassNames.Length > 0 ? session.ClassNames : "（未选班级）";
        var date = session.ExamDate?.ToString("yyyy-MM-dd") ?? "未填日期";
        SessionText.Text = $"{session.Name} · {classes} · {date} · 满分 {PlanFull(session)} 分"
                           + (_scopeClass is null ? "" : $" · 只处理「{ScopeLabel}」");
        if (_scopeClass is not null)
        {
            UploadButton.Content = $"上传「{ScopeLabel}」成绩";
            PrintButton.Content = $"打印「{ScopeLabel}」绑定条…";
        }
        PrivateCheck.IsChecked = session.ScoreVisibility == "self";
        ParentAnswersCheck.IsChecked = session.ParentShowAnswers;
        StudentList.SelectionChanged += (_, _) => UpdateButtons();
        Loaded += OnLoaded;
        Closed += (_, _) => ScoreAutoSync.Changed -= OnAutoSyncChanged;
        ScoreAutoSync.Changed += OnAutoSyncChanged;
    }

    /// <summary>选中的班名；null 表示全部班级，空串表示未分班。</summary>
    private string ScopeLabel => _scopeClass is null ? "全部班级" : (_scopeClass.Length > 0 ? _scopeClass : "未分班");

    private bool InScope(string className)
        => _scopeClass is null || (className ?? "") == _scopeClass;

    private void OnAutoSyncChanged(SmallExamSession session)
    {
        if (!ReferenceEquals(session, _session)) return;
        Dispatcher.Invoke(() =>
        {
            SyncText.Text = "自动同步：" + _session.CloudSyncText;
            UpdateButtons();
        });
    }

    /// <summary>家长端是否显示完整参考答案：记进本机场次，下次上传按这个来。</summary>
    private void ParentAnswersCheck_Click(object sender, RoutedEventArgs e)
    {
        _session.ParentShowAnswers = ParentAnswersCheck.IsChecked == true;
        try { SmallExamStore.Save(); } catch { /* 仅本地标记，保存失败下次还会按旧值 */ }
        StatusText.Text = _session.ParentShowAnswers
            ? "家长端将显示完整参考答案：重新上传后生效。"
            : "家长端不显示答案：重新上传后云端那份答案会被清空（只留分数和批改图）。";
    }

    private void PrivateCheck_Click(object sender, RoutedEventArgs e)
    {
        _session.ScoreVisibility = PrivateCheck.IsChecked == true ? "self" : "org";
        try { SmallExamStore.Save(); } catch { /* 仅本地标记，保存失败下次还会按旧值 */ }
        StatusText.Text = _session.ScoreVisibility == "self"
            ? "已设为「只给自己看」：重新上传后生效（同校老师看不到这场）。"
            : "已设为「同校可见」：重新上传后生效（按职务与任教范围可见）。";
    }

    private static int PlanFull(SmallExamSession s) => s.Plan.AllQuestions.Sum(q => q.MaxScore);
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        var rows = SmallExamScorePayload.Build(_session).Where(r => InScope(r.ClassName)).ToList();
        StatusText.Text = $"本机：已判分 {SmallExamScorePayload.CountGraded(_session)} 份，可上传 {rows.Count} 人"
            + $"（{rows.Sum(r => r.Detail.Count)} 条逐题记录）"
            + (_scopeClass is null ? "。" : $"，只上传「{ScopeLabel}」。");
        SyncText.Text = "自动同步：" + _session.CloudSyncText;
        await LoadCloudAsync();
    }

    /// <summary>查云端状态：本场次传过没有、多少人、版本几。</summary>
    private async Task LoadCloudAsync()
    {
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            _cloudExam = null;
            _items = [];
            StudentList.ItemsSource = null;
            CloudText.Text = "云端：未登录校园账号 —— 先在设置里登录，才能把成绩传到云端。";
            UploadButton.IsEnabled = false;
            UpdateButtons();
            return;
        }

        var (ok, error, exams) = await SmallExamCloud.ListScoresAsync();
        if (!ok)
        {
            _cloudExam = null;
            CloudText.Text = "云端：" + Hint(error);
            UploadButton.IsEnabled = !_busy;
            await LoadBindingsAsync();
            return;
        }
        _cloudExam = exams.FirstOrDefault(x => x.ExamId == _session.CloudExamKey)
                     ?? exams.FirstOrDefault(x => x.ExamId == _session.Id);
        // 以前归并过的场次：把云端 Id 记回本地，批改图/绑定码才找得到同一场
        if (_cloudExam is not null && _session.CloudExamId.Length == 0 && _cloudExam.ExamId != _session.Id)
        {
            _session.CloudExamId = _cloudExam.ExamId;
            try { SmallExamStore.SaveSession(_session); } catch { }
        }
        CloudText.Text = _cloudExam is null
            ? "云端：本次成绩尚未上传。"
            : $"云端：已上传 {_cloudExam.StudentCount} 人（版本 {_cloudExam.Version}，{SmallExamCloud.DateText(_cloudExam.UpdatedAt)}）。";
        UploadButton.IsEnabled = !_busy;
        await LoadBindingsAsync();
        await LoadArchiveAsync();
    }

    /// <summary>批改图存档状态（老师勾选了才会上传）。</summary>
    private async Task LoadArchiveAsync()
    {
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            ArchiveText.Text = "";
            return;
        }
        var a = await SmallExamCloud.ArchiveListAsync(_session.CloudExamKey);
        ArchiveText.Text = !a.Ok
            ? "批改图存档：读取失败（" + Hint(a.Error) + "）"
            : a.Count == 0
                ? "批改图存档：云端还没有（勾选「同时上传批改图」即可随成绩一起存）"
                : $"批改图存档：云端已有 {a.Count} 张，共 {a.Bytes / 1024.0 / 1024.0:0.0} MB";
    }

    /// <summary>把本场次已判分答卷的批改图逐页压缩后上传；返回（成功, 失败, 首个错误）。</summary>
    private async Task<(int Ok, int Fail, string FirstError)> UploadArchiveImagesAsync()
    {
        var papers = _session.Papers
            .Where(p => p.Stage == SmallExamScorePayload.StageGraded
                        && (p.StudentNo.Length > 0 || p.StudentName.Length > 0)
                        && InScope(ClassOf(p).Name))
            .ToList();
        var ok = 0;
        var fail = 0;
        var first = "";
        for (var i = 0; i < papers.Count; i++)
        {
            var p = papers[i];
            StatusText.Text = $"正在压缩并上传批改图…（{i + 1}/{papers.Count}）";
            try
            {
                var (data, w, h) = await Task.Run(() => SmallExamAnnotate.RenderCloudJpeg(_session, p));
                var (classId, className) = ClassOf(p);
                var (sent, err) = await SmallExamCloud.UploadArchiveImageAsync(
                    _session.CloudExamKey, classId, className, p.StudentNo, p.StudentName, p.PageNo,
                    Convert.ToBase64String(data), w, h, reset: i == 0, scopeClass: _scopeClass);
                if (sent) ok++;
                else { fail++; if (first.Length == 0) first = err; }
            }
            catch (Exception ex)
            {
                fail++;
                if (first.Length == 0) first = ex.GetBaseException().Message;
            }
        }
        return (ok, fail, first);
    }

    /// <summary>与成绩上云同一口径：优先答卷自带的班级，其次按班名反查班 Id。</summary>
    private (string Id, string Name) ClassOf(ReceivedPaper p)
    {
        var name = p.ClassName.Length > 0 ? p.ClassName : _session.ClassOf(p);
        var id = p.ClassId;
        if (id.Length == 0 && name.Length > 0)
            id = _session.Classes.FirstOrDefault(c => c.Name == name)?.ClassId ?? "";
        return (id, name);
    }

    private async Task LoadBindingsAsync()
    {
        var (ok, error, items) = await SmallExamCloud.BindingAsync(_session.CloudExamKey);
        _items = ok ? items.Where(x => InScope(x.ClassName)).ToList() : [];
        StudentList.ItemsSource = _items;
        if (!ok) CloudText.Text = "云端：" + Hint(error);
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        UploadButton.IsEnabled = !_busy && CampusAuth.Shared.IsLoggedIn;
        var has = _items.Count > 0 && !_busy;
        PrintButton.IsEnabled = has;
        CodeButton.IsEnabled = has && StudentList.SelectedItem is SmallExamCloud.StudentBinding;
    }

    private void SetBusy(bool busy, string? text = null)
    {
        _busy = busy;
        StudentList.IsEnabled = !busy;
        UpdateButtons();
        if (text is not null) StatusText.Text = text;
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

    // ──────────────────────────── 上传 ────────────────────────────

    private async void UploadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var rows = SmallExamScorePayload.Build(_session).Where(r => InScope(r.ClassName)).ToList();
        if (rows.Count == 0)
        {
            ConfirmDialog.Ask(this, "还不能上传",
                _scopeClass is null
                    ? "本场次还没有「已判分」的答卷。先判分，再上传。"
                    : $"「{ScopeLabel}」还没有「已判分」的答卷。先判分，再上传。",
                okText: "知道了", cancelText: "关闭");
            return;
        }
        if (_scopeClass is null && _session.Classes.Count == 0 &&
            !ConfirmDialog.Ask(this, "没有选班，仍要上传？",
                "本场次没有选班，学生会被归到「无班级」——家长照样能看到分数，但按班统计会不准。",
                okText: "仍要上传", cancelText: "先去选班",
                note: "建议先在主窗口的「班级」下拉里勾选参加考试的班级。"))
            return;
        if ((_session.Grade.Length == 0 || _session.Subject.Length == 0) &&
            !ConfirmDialog.Ask(this, "没有填年级/科目，仍要上传？",
                "同校老师是按「年级 + 科目」找成绩的：缺了这两项，别的老师（含备课组长、年级干事）就看不到这场。",
                okText: "仍要上传", cancelText: "先去补全",
                note: "在主窗口的「年级 / 科目」下拉里选一下即可，家长端不受影响。"))
            return;
        if (_cloudExam is not null)
        {
            var images = await SmallExamCloud.ArchiveListAsync(_session.CloudExamKey);
            var scopeTip = _scopeClass is null
                ? ""
                : $"\n\n本次只覆盖「{ScopeLabel}」这个班：其他班已经传好的成绩和批改图不会被改动。";
            var msg = $"云端已有这场考试（{_cloudExam.StudentCount} 人，版本 {_cloudExam.Version}）。"
                + (scopeTip.Length > 0 ? scopeTip
                    : "\n\n重新上传会用本机现在的成绩整体覆盖云端，版本号 +1，家长立刻看到最新分数。");
            var note = UploadImagesCheck.IsChecked == true
                ? (images.Ok && images.Count > 0
                    ? (_scopeClass is null
                        ? $"批改图也会被替换：云端现有 {images.Count} 张旧图会先清空，再按本机重新上传。"
                        : $"批改图只替换「{ScopeLabel}」的 {images.Count} 张旧图，其他班保留。")
                    : "批改图会按本机当前结果重新上传（本班旧图先清空）。")
                : (images.Ok && images.Count > 0
                    ? $"本次未勾选批改图：云端已有的 {images.Count} 张批改图会保留，不会被删除。"
                    : "本次未勾选批改图：只更新成绩，不涉及图片。");
            if (!ConfirmDialog.Ask(this, "覆盖云端成绩？", msg, okText: "覆盖上传", cancelText: "取消", note: note))
                return;
        }

        SetBusy(true, $"正在上传「{ScopeLabel}」{rows.Count} 人的成绩…");
        var res = await SmallExamCloud.UploadScoresAsync(_session, _scopeClass);
        if (!res.Ok)
        {
            SetBusy(false);
            StatusText.Text = "上传失败：" + Hint(res.Error);
            return;
        }
        var summary = $"上传成功：「{ScopeLabel}」{rows.Count} 人（云端这场共 {res.StudentCount} 人，版本 {res.Version}）。";
        if (res.ExamId.Length > 0 && res.ExamId != _session.Id)
        {
            // 服务端认出这是同一次考试（同名/同日期/同科目/同年级），已归并到云端那一场
            _session.CloudExamId = res.ExamId;
            summary += "已合并到云端同一场考试。";
        }
        _session.CloudVer = res.Version;
        _session.CloudSyncedAt = DateTime.Now;
        _session.CloudSyncError = "";
        try { SmallExamStore.Save(); } catch { /* 云端已成功，本地只影响状态显示 */ }
        if (UploadImagesCheck.IsChecked == true)
        {
            StatusText.Text = summary + " 正在压缩并上传批改图…";
            var (imgOk, imgFail, imgErr) = await UploadArchiveImagesAsync();
            summary += imgFail == 0
                ? $" 批改图已存 {imgOk} 张。"
                : $" 批改图成功 {imgOk} 张、失败 {imgFail} 张（{imgErr}）。";
        }
        SetBusy(false);
        await LoadCloudAsync();
        StatusText.Text = summary + "可以给学生发家长绑定码了。";
        if (res.NotInRosterCount > 0)
        {
            var sample = res.NotInRoster.Count > 0
                ? "（" + string.Join("、", res.NotInRoster.Take(5))
                  + (res.NotInRosterCount > res.NotInRoster.Count ? "…" : "") + "）"
                : "";
            StatusText.Text = summary
                + $"另有 {res.NotInRosterCount} 人不在全校名册里{sample}：成绩已存到云端，但不会生成家长身份，"
                + "家长暂时看不到。请先在「我的名册」把这些人补进该班（班主任确认后再上传名册），然后重新上传成绩。";
        }
    }

    // ──────────────────────── 单个学生发码 ────────────────────────

    private async void CodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (StudentList.SelectedItem is SmallExamCloud.StudentBinding it) await IssueCodeAsync(it);
    }

    private async void StudentList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (StudentList.SelectedItem is SmallExamCloud.StudentBinding it) await IssueCodeAsync(it);
    }

    private async Task IssueCodeAsync(SmallExamCloud.StudentBinding it)
    {
        if (_busy) return;
        SetBusy(true, $"正在读取 {it.Display} 的绑定码…");
        var bc = await SmallExamCloud.NewBindCodeAsync(it.StudentKey, CodeDays);
        SetBusy(false);
        if (!bc.Ok)
        {
            StatusText.Text = "生成失败：" + Hint(bc.Error);
            return;
        }
        StatusText.Text = bc.Reused
            ? $"已显示 {it.Display} 手上仍在用的绑定码（{SmallExamCloud.DateText(bc.ExpiresAt)} 前有效，未换码）。"
            : $"已为 {it.Display} 生成新的绑定码（{SmallExamCloud.DateText(bc.ExpiresAt)} 前有效）。";
        new ParentCodeWindow(
            bc.StudentName.Length > 0 ? bc.StudentName : it.Name,
            bc.StudentNo.Length > 0 ? bc.StudentNo : it.No,
            bc.ClassName.Length > 0 ? bc.ClassName : it.ClassName,
            bc.Code, SmallExamCloud.BuildParentUrl(bc.Code), bc.ExpiresAt)
        { Owner = this }.ShowDialog();
        await LoadBindingsAsync();
    }

    // ──────────────────────── 家长与家人共享 ────────────────────────

    private async void FamilyButton_Click(object sender, RoutedEventArgs e)
    {
        if (StudentList.SelectedItem is not SmallExamCloud.StudentBinding it)
        {
            StatusText.Text = "先在列表里选一个学生，再点「家长…」。";
            return;
        }
        var win = new FamilyWindow(it.StudentKey, it.Display, this);
        win.Changed += async () => await LoadBindingsAsync();
        win.ShowDialog();
        await LoadBindingsAsync();
    }

    // ──────────────────────── 批量打印绑定条 ────────────────────────

    private async void PrintButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _items.Count == 0) return;

        var chosen = _items.Where(i => i.Selected).ToList();
        if (chosen.Count == 0)
        {
            StatusText.Text = "先在左侧勾选要打印的学生（默认全选）。";
            return;
        }
        var pending = chosen.Count(i => i.HasPendingCode && i.PendingCode.Length > 0);
        var msg = $"将为勾选的 {chosen.Count} 名学生打印家长绑定条（A4，一人一条）。\n\n";
        if (pending > 0)
            msg += $"其中 {pending} 人手上已有待用码，会原样重打，不会换码。\n\n";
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
            if (byKey.TryGetValue(it.StudentKey, out var code) && !string.IsNullOrEmpty(code)) slips.Add((it, code));
            else missing.Add(it.Display);
        }
        SetBusy(false);
        await LoadBindingsAsync();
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
            dlg.PrintDocument(BuildSlips(slips).DocumentPaginator, $"{_session.Name} 家长绑定条");
            StatusText.Text = $"已打印 {slips.Count} 条绑定码" +
                (denied > 0 ? $"，另有 {denied} 人由班主任统一发" : "") +
                (missing.Count > 0 ? $"，{missing.Count} 人取码失败（{string.Join("、", missing.Take(3))}）" : "") +
                "（裁开一人一张发出去）。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"打印失败：{ex.Message}（码已生成，可重打）";
        }
    }

    private static FixedDocument BuildSlips(List<(SmallExamCloud.StudentBinding Stu, string Code)> slips)
    {
        var doc = new FixedDocument();
        var rowsPerPage = Math.Max(1, (int)((PageH - PageMargin * 2) / SlipH));
        var perPage = SlipCols * rowsPerPage;
        for (var i = 0; i < slips.Count; i += perPage)
        {
            var page = new FixedPage { Width = PageW, Height = PageH, Background = Brushes.White };
            for (var k = 0; k < perPage && i + k < slips.Count; k++)
            {
                var (stu, code) = slips[i + k];
                var box = BuildSlip(stu, code);
                FixedPage.SetLeft(box, PageMargin + (k % SlipCols) * (SlipW + 10));
                FixedPage.SetTop(box, PageMargin + (k / SlipCols) * SlipH);
                page.Children.Add(box);
            }
            var content = new PageContent();
            ((IAddChild)content).AddChild(page);
            doc.Pages.Add(content);
        }
        return doc;
    }

    /// <summary>一条绑定条：左边二维码，右边姓名/班级/短码/说明。印成黑字白底（省墨、好扫）。</summary>
    private static FrameworkElement BuildSlip(SmallExamCloud.StudentBinding stu, string code)
    {
        var url = SmallExamCloud.BuildParentUrl(code);

        var grid = new Grid { Width = SlipW - 16, Height = SlipH - 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var img = new Image
        {
            Width = 110, Height = 110, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        };
        var qr = QrCodeHelper.Create(url, 10);
        if (qr is not null) img.Source = qr;
        Grid.SetColumn(img, 0);
        grid.Children.Add(img);

        var sp = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        sp.Children.Add(new TextBlock
        {
            Text = stu.Name.Length > 0 ? stu.Name : stu.No,
            FontSize = 17, FontWeight = FontWeights.Bold, Foreground = Brushes.Black,
        });
        var sub = new List<string>();
        if (stu.ClassName.Length > 0) sub.Add(stu.ClassName);
        if (stu.No.Length > 0) sub.Add("学号 " + stu.No);
        if (sub.Count > 0)
            sp.Children.Add(new TextBlock { Text = string.Join(" · ", sub), FontSize = 10.5, Foreground = Brushes.DimGray });
        sp.Children.Add(new TextBlock
        {
            Text = code, FontFamily = new FontFamily("Consolas"), FontSize = 22,
            FontWeight = FontWeights.Bold, Foreground = Brushes.Black, Margin = new Thickness(0, 2, 0, 2),
        });
        sp.Children.Add(new TextBlock
        {
            Text = "手机扫码 → 填手机号与密码，即可查看孩子的历次考试成绩",
            FontSize = 10, Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap,
        });
        sp.Children.Add(new TextBlock
        {
            Text = "扫不了码：" + url, FontSize = 7.5, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap,
        });
        Grid.SetColumn(sp, 1);
        grid.Children.Add(sp);

        return new Border
        {
            Width = SlipW, Height = SlipH, Padding = new Thickness(8),
            Background = Brushes.White, BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1),
            Child = grid,
        };
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void AnalysisButton_Click(object sender, RoutedEventArgs e)
        => new CloudScoreBoardWindow(this) { Owner = this }.ShowDialog();
}
