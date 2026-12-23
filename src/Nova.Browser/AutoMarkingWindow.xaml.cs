using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nova.Browser.Controls;

namespace Nova.Browser;

/// <summary>
/// 自动阅卷窗口：对当前阅卷页（智学网 / 好阅卷）循环调用本地大模型判分并（可选）提交。
/// 顶部可从已保存的多套评分标准里选用一套（也可直接改文本框，点「开始」即保存回该套），
/// 默认「逐份确认」模式，核对后再提交。
/// </summary>
public partial class AutoMarkingWindow : Window
{
    private readonly AutoMarkingService _service;
    private readonly CampusAuth _auth;
    private readonly BrowserTab _tab;

    /// <summary>账号颜色板：按手机号稳定取色，保证同一账号在每个窗口/每次都同色。</summary>
    private static readonly Brush[] AccountPalette =
    {
        Frozen(0x4C, 0x9A, 0xFF), Frozen(0x3D, 0xBE, 0x6A), Frozen(0xE0, 0xA0, 0x30), Frozen(0xC0, 0x6C, 0xE0),
        Frozen(0xE0, 0x6C, 0x6C), Frozen(0x2F, 0xB6, 0xB6), Frozen(0xD4, 0xB0, 0x4A), Frozen(0x8A, 0x8A, 0x8A),
    };
    private static Brush Frozen(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    /// <summary>收缩条前缀（账号标识），与进度文字一起显示。</summary>
    private string _identityPrefix = "";
    /// <summary>最近一次状态文字（不含账号前缀），收缩条与详情区共用。</summary>
    private string _statusLine = "";
    private readonly ObservableCollection<MarkingRecord> _rows = [];
    /// <summary>「判分模型」下拉项（Endpoint 为 null = 用 Nova 设置里的模型）。</summary>
    private readonly ObservableCollection<ModelChoice> _modelChoices = [];
    /// <summary>当前选中的评分标准（对应下拉选择）。</summary>
    private MarkingRubric? _rubric;
    /// <summary>是否已收缩为一行状态条。</summary>
    private bool _compact;
    /// <summary>收缩前的窗口尺寸（展开时还原）。</summary>
    private double _fullWidth, _fullHeight, _fullMinWidth, _fullMinHeight;
    /// <summary>运行统计（本份 / 均值 / 预计剩余），拼在状态文字后面；无数据时为空串。</summary>
    private string _stats = "";
    private long _totalMs;      // 本轮已计时的耗时合计
    private int _timedCount;    // 已计时的份数

    private sealed class ModelChoice
    {
        public LlmEndpoint? Endpoint { get; init; }
        public string Display { get; init; } = "";
    }

    /// <summary>「送图长边」下拉项：Edge = 长边像素上限，0 = 原图。</summary>
    private sealed class ImageSizeChoice
    {
        public int Edge { get; init; }
        public string Display { get; init; } = "";
    }
    private readonly ObservableCollection<ImageSizeChoice> _imageSizes = [];

    public AutoMarkingWindow(MainWindow owner, BrowserTab tab)
    {
        InitializeComponent();
        Owner = owner;
        _auth = owner.Campus; // 用所属窗口的校园账号会话：私密窗口各自独立，可并行跑多路阅卷
        _tab = tab;
        _service = new AutoMarkingService(tab);
        _service.Recorded += r => Dispatcher.Invoke(() =>
        {
            _rows.Add(r);
            if (r.ElapsedMs > 0) { _totalMs += r.ElapsedMs; _timedCount++; }
            _stats = BuildStats(r);
        });
        _service.StatusChanged += s => Dispatcher.Invoke(() => SetStatus(s));
        _service.RunningChanged += running => Dispatcher.Invoke(() => ApplyRunning(running));
        RecordList.ItemsSource = _rows;
        ModelBox.ItemsSource = _modelChoices;
        ReloadModelChoices();
        ReloadRubricChoices();
        ImageSizeBox.ItemsSource = _imageSizes;
        ReloadImageSizes();
        _tab.TitleChanged += OnTabTitleChanged; // 阅卷页标题变化 → 同步窗口标题
        _auth.Changed += OnAuthChanged;         // 该窗口账号变化（登录/退出/续期）→ 同步账号标识与颜色
        Closed += (_, _) =>
        {
            _tab.TitleChanged -= OnTabTitleChanged;
            _auth.Changed -= OnAuthChanged;
            _service.Stop();
            ReturnFocusToBrowser(_tab);
        };
        Closing += (_, _) =>
        {
            _service.Stop();
            AutoSaveRecordsOnClose();   // 关闭前自动把阅卷记录存到安装目录，免得老师忘了点导出
        };
        UpdateWindowIdentity(); // 标题 / 账号颜色点 / 收缩条前缀
        Loaded += OnLoadedMaybeTour;
    }

    /// <summary>第一次打开时问一句要不要看引导；看过（或选了「不用」）就不再问。</summary>
    private void OnLoadedMaybeTour(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoadedMaybeTour;
        if (GuidedTour.IsRunning(this)) return;
        if (TourStore.HasSeen(ToolTours.AutoMarkKey)) return;
        var r = MessageBox.Show(this,
            "第一次用自动阅卷？\n\n"
            + "花 2 分钟带你按顺序走一遍：登录智学网 / 好阅卷 → 配判分模型 → 选评分标准 → 开始 → 导出对账。\n"
            + "中途随时可以「跳过」，以后也能点上面的「上手引导」重看。",
            "上手引导", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r == MessageBoxResult.Yes) StartTour();
        else TourStore.MarkSeen(ToolTours.AutoMarkKey);
    }

    /// <summary>在窗口上盖一层分步引导；教程页的「打开并开始引导」也走这里。</summary>
    public void StartTour() => GuidedTour.Start(this, ToolTours.AutoMarkKey,
        ToolTours.AutoMarkSteps(() => { if (_compact) SetCompact(false); }));

    private void TourButton_Click(object sender, RoutedEventArgs e) => StartTour();

    /// <summary>把「账号 + 阅卷页标题」写进窗口标题、标题栏与收缩条前缀，并给账号分配固定颜色。
    /// 多个账号各开一个阅卷窗口时，任务栏 / Alt+Tab / 收缩条都能一眼区分是谁、在阅哪一页。</summary>
    private void UpdateWindowIdentity()
    {
        var tag = AccountTag();
        _identityPrefix = "[" + tag + "]";
        AccountDot.Fill = ColorForAccount(_auth.Phone);

        var page = (_tab.Title ?? "").Trim();
        if (page.Length > 26) page = page[..26] + "…";
        var head = "自动阅卷 · " + tag;
        Title = page.Length > 0 ? $"{head} · {page}" : head; // 任务栏 / Alt+Tab 也可见
        TitleText.Text = Title;
        UpdateCompactText();
    }

    private void OnTabTitleChanged(object? sender, string title) => UpdateWindowIdentity();

    private void OnAuthChanged() => UpdateWindowIdentity();

    /// <summary>账号标识：优先「姓名·手机号后 4 位」（实名更直观，尾号防重名）；无姓名回退尾号/状态。</summary>
    private string AccountTag()
    {
        var name = (_auth.RealName ?? "").Trim();
        var phone = (_auth.Phone ?? "").Trim();
        var tail = phone.Length >= 4 ? phone[^4..] : "";
        if (name.Length > 0) return tail.Length > 0 ? $"{name}·{tail}" : name;
        if (tail.Length > 0) return "尾号" + tail;
        return _auth.IsLoggedIn ? "已登录" : "未登录";
    }

    /// <summary>按手机号稳定取色：同一账号在每个窗口都是同一种颜色（未登录用灰色）。</summary>
    private static Brush ColorForAccount(string? phone)
    {
        var key = (phone ?? "").Trim();
        if (key.Length == 0) return AccountPalette[^1];
        var h = 0;
        foreach (var ch in key) h = unchecked(h * 31 + ch) & 0x7fffffff;
        return AccountPalette[h % AccountPalette.Length];
    }

    /// <summary>收缩条文字 = 账号前缀 + 进度（收缩时只看得见这一行）。</summary>
    private void UpdateCompactText()
    {
        var line = _statusLine.Length > 0 ? $"{_identityPrefix} {_statusLine}" : _identityPrefix;
        CompactText.Text = line;
        CompactText.ToolTip = line;
    }

    /// <summary>关闭本窗口后把焦点交还 Nova：激活主窗并让当前标签页重新拿到键盘焦点。
    /// 不做的话，关窗瞬间系统会把焦点交给别的程序，用户还得再点一次浏览器。</summary>
    private void ReturnFocusToBrowser(BrowserTab tab)
    {
        if (Owner is Window owner)
        {
            if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
            owner.Activate();
        }
        tab.FocusPageForKeys();
    }

    /// <summary>按已保存的标准列表重建「评分标准」下拉并恢复上次选择（失效则回落到第一套）。</summary>
    private void ReloadRubricChoices()
    {
        var wantId = AppSettings.RubricId;
        RubricPicker.ItemsSource = null;
        RubricPicker.ItemsSource = AppSettings.Rubrics;
        var idx = 0;
        for (var i = 0; i < AppSettings.Rubrics.Count; i++)
            if (AppSettings.Rubrics[i].Id == wantId) { idx = i; break; }
        RubricPicker.SelectedIndex = idx;   // 触发 SelectionChanged → 渲染到文本框并记住选择
    }

    private void RubricPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RubricPicker.SelectedItem is not MarkingRubric r) return;
        _rubric = r;
        AppSettings.RubricId = r.Id;
        AppSettings.Save();
        RubricBox.Text = RubricFormat.Render(r);
    }

    private void ManageRubricsButton_Click(object sender, RoutedEventArgs e)
    {
        new RubricWindow(this).ShowDialog();
        ReloadRubricChoices();
    }

    /// <summary>按已保存的端点列表重建下拉项，并恢复上次选中的端点（端点被删则回落到"默认"）。</summary>
    private void ReloadModelChoices()
    {
        var wantId = AppSettings.LlmMarkingEndpointId;
        _modelChoices.Clear();
        _modelChoices.Add(new ModelChoice { Display = "Nova 设置里的模型（默认）" });
        foreach (var ep in AppSettings.LlmEndpoints)
            _modelChoices.Add(new ModelChoice { Endpoint = ep, Display = ep.Display });

        var idx = 0;
        if (wantId.Length > 0)
            for (var i = 1; i < _modelChoices.Count; i++)
                if (_modelChoices[i].Endpoint?.Id == wantId) { idx = i; break; }
        ModelBox.SelectedIndex = idx;   // 触发 SelectionChanged → 同步到服务并记住选择
    }

    private void ModelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModelBox.SelectedItem is not ModelChoice c) return;
        _service.Endpoint = c.Endpoint;
        AppSettings.LlmMarkingEndpointId = c.Endpoint?.Id ?? "";
        AppSettings.Save();
    }

    private void ManageModelsButton_Click(object sender, RoutedEventArgs e)
    {
        new MarkingModelWindow(this).ShowDialog();
        ReloadModelChoices();
    }

    /// <summary>重建「送图长边」下拉并恢复上次选择（无记录或值不在列表时回落到"原始"）。</summary>
    private void ReloadImageSizes()
    {
        _imageSizes.Clear();
        _imageSizes.Add(new ImageSizeChoice { Edge = 0, Display = "原始（不缩放）" });
        foreach (var edge in new[] { 1600, 1200, 1000, 800, 600 })
            _imageSizes.Add(new ImageSizeChoice { Edge = edge, Display = $"{edge}px" });

        var want = AppSettings.MarkingImageMaxEdge;
        var idx = 0;
        for (var i = 1; i < _imageSizes.Count; i++)
            if (_imageSizes[i].Edge == want) { idx = i; break; }
        ImageSizeBox.SelectedIndex = idx;   // 触发 SelectionChanged → 同步到服务并记住选择
    }

    private void ImageSizeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ImageSizeBox.SelectedItem is not ImageSizeChoice c) return;
        _service.ImageMaxEdge = c.Edge;
        AppSettings.MarkingImageMaxEdge = c.Edge;
        AppSettings.Save();
    }

    private void ApplyRunning(bool running)
    {
        StartButton.IsEnabled = !running;
        StopButton.IsEnabled = running;
        ContinueButton.IsEnabled = running && AutoSubmitCheck.IsChecked != true;
    }

    /// <summary>更新状态：窄条与详情区共用同一份文字（收缩时只看得见窄条），并拼上耗时统计。</summary>
    private void SetStatus(string text)
    {
        _statusLine = _stats.Length > 0 ? $"{text}　|　{_stats}" : text;
        StatusText.Text = _statusLine;
        UpdateCompactText(); // 收缩条要带账号前缀，统一由此拼装
    }

    /// <summary>拼出「本份耗时 · 均值 · 预计剩余」统计串；剩余份数取自本份提交后的「已阅量/任务量」。</summary>
    private string BuildStats(MarkingRecord r)
    {
        if (_timedCount == 0) return "";
        var avg = _totalMs / (double)_timedCount;
        var s = $"本份 {MarkingRecord.Fmt(r.ElapsedMs)} · 均值 {MarkingRecord.Fmt((int)avg)}";
        var remain = RemainingAfter(r.PaperSeq);
        if (remain > 0)
            s += $" · 剩余 {remain} 份 ≈ {MarkingRecord.Fmt((int)(avg * remain))}";
        return s;
    }

    /// <summary>由「已阅量/任务量」（提交后口径，如 199/323）算还剩多少份；解析不了返回 0。</summary>
    private static int RemainingAfter(string seq)
    {
        var parts = (seq ?? "").Split('/');
        if (parts.Length != 2) return 0;
        if (!int.TryParse(parts[0], out var graded) || !int.TryParse(parts[1], out var total)) return 0;
        return Math.Max(0, total - graded);
    }

    private void CompactButton_Click(object sender, RoutedEventArgs e) => SetCompact(!_compact);

    /// <summary>收缩为一行状态条（只留标题栏，方便边浏览网页边盯着进度），再点恢复原尺寸；位置不变。</summary>
    private void SetCompact(bool compact)
    {
        if (compact == _compact) return;
        _compact = compact;
        if (compact)
        {
            _fullWidth = Width;
            _fullHeight = Height;
            _fullMinWidth = MinWidth;
            _fullMinHeight = MinHeight;
            ContentRoot.Visibility = Visibility.Collapsed;
            TitleText.Visibility = Visibility.Collapsed;
            CompactText.Visibility = Visibility.Visible;
            ResizeMode = ResizeMode.NoResize;
            MinWidth = 0; MinHeight = 0;         // 先放开最小尺寸限制，才能收缩
            Width = 560;
            Height = 40;
            // 收缩后避免跑到屏幕外（原来靠右放的窗口尤其要注意）
            var area = SystemParameters.WorkArea;
            Left = Math.Min(Left, area.Right - Width);
            Top = Math.Min(Top, area.Bottom - Height);
            CompactButton.Content = "\uE922";     // ChromeMaximize：展开
            CompactButton.ToolTip = "展开";
        }
        else
        {
            ContentRoot.Visibility = Visibility.Visible;
            TitleText.Visibility = Visibility.Visible;
            CompactText.Visibility = Visibility.Collapsed;
            MinWidth = _fullMinWidth; MinHeight = _fullMinHeight;
            Width = _fullWidth;
            Height = _fullHeight;
            ResizeMode = ResizeMode.CanResize;
            CompactButton.Content = "\uE921";     // ChromeMinimize
            CompactButton.ToolTip = "最小化为一行";
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        // 校园版门禁：开始前再次向服务端确认授权（防止窗口开着时授权到期或被停用）
        if (!await EnsureMarkingAllowedAsync()) return;
        // 文本框里可能被直接改过：点「开始」时解析回当前标准并落盘（老师怎么顺手怎么来）
        if (_rubric is not null)
        {
            RubricFormat.Apply(RubricBox.Text, _rubric);
            AppSettings.Save();
        }
        _service.RubricSet = _rubric;
        _service.Rubric = RubricBox.Text;
        _service.AutoSubmit = AutoSubmitCheck.IsChecked == true;
        _service.MaxPapers = int.TryParse(MaxBox.Text, out var m) && m > 0 ? m : 0;
        _service.DelaySeconds = double.TryParse(DelayBox.Text, NumberStyles.Float,
            CultureInfo.InvariantCulture, out var d) && d >= 0 ? d : 1.5;
        _rows.Clear();
        _totalMs = 0;
        _timedCount = 0;
        _stats = "";
        _service.Start();
    }

    private void StopButton_Click(object sender, RoutedEventArgs e) => _service.Stop();

    /// <summary>开始阅卷前的校园门禁：已登录 + 授权未过期 + 单位已开放「AI 阅卷」。
    /// 以服务端返回为准（前端只是提前拦，避免产生任何模型请求）。</summary>
    private async Task<bool> EnsureMarkingAllowedAsync()
    {
        if (!_auth.IsLoggedIn)
        {
            if (new LoginWindow(_auth) { Owner = this }.ShowDialog() != true) return false;
        }
        var (ok, err) = await _auth.RefreshAsync();
        if (!ok)
        {
            MessageBox.Show(CampusAuth.ErrorText(err), "AI 阅卷", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (!_auth.IsActive)
        {
            if (new LicenseRenewWindow(_auth) { Owner = this }.ShowDialog() != true) return false;
        }
        if (!_auth.HasFeature("marking"))
        {
            MessageBox.Show($"「AI 阅卷」未对「{_auth.OrgName}」开放，请联系学校管理员。",
                "AI 阅卷", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        return true;
    }

    private void ContinueButton_Click(object sender, RoutedEventArgs e) => _service.ConfirmContinue();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>把当前记录导出成 CSV（含平台序号、得分点、失败原因、图片指纹），便于事后核对与统计。</summary>
    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0)
        {
            StatusText.Text = "还没有记录可导出。";
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV 文件|*.csv",
            FileName = $"阅卷记录_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            SaveRecordsCsv(dlg.FileName);
            StatusText.Text = $"已导出 {_rows.Count} 条：" + dlg.FileName;
        }
        catch (Exception ex)
        {
            StatusText.Text = "导出失败：" + ex.Message;
        }
    }

    /// <summary>把当前阅卷记录写成 CSV（带 BOM，Excel 打开不乱码）。</summary>
    private void SaveRecordsCsv(string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("序号,已阅量(抓图时),本份序号,分数,得分点,已提交,时间,耗时,判分依据,失败原因,图片指纹");
        foreach (var r in _rows)
            sb.AppendLine(string.Join(",",
                Csv(r.Index.ToString()), Csv(r.PaperNo), Csv(r.PaperSeq), Csv(r.Score.ToString()), Csv(r.ItemsText),
                Csv(r.SubmitText), Csv(r.TimeText), Csv(r.ElapsedText), Csv(r.Reason), Csv(r.Error), Csv(r.PaperId)));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    private bool _closeSaved;

    /// <summary>窗口关闭时自动把本次阅卷记录另存到安装目录下的「阅卷记录」文件夹，并弹窗告知保存位置（可一键打开文件夹）。
    /// 安装目录不可写时退到数据目录，保证记录不丢。</summary>
    private void AutoSaveRecordsOnClose()
    {
        if (_closeSaved || _rows.Count == 0) return;
        _closeSaved = true;
        var savedPath = "";
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

        bool TrySaveTo(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"阅卷记录_{stamp}.csv");
                for (var k = 2; File.Exists(path); k++)
                    path = Path.Combine(dir, $"阅卷记录_{stamp}_{k}.csv");
                SaveRecordsCsv(path);
                savedPath = path;
                return true;
            }
            catch { return false; }
        }

        var installDir = Path.Combine(AppContext.BaseDirectory, "阅卷记录");
        if (!TrySaveTo(installDir) && !TrySaveTo(Path.Combine(App.DataRoot, "阅卷记录")))
        {
            MessageBox.Show(this,
                "关闭时自动保存阅卷记录失败（安装目录和数据目录都不可写）。\n如需留存，请重新打开后点「导出CSV」备份。",
                "自动阅卷", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var open = MessageBox.Show(this,
            $"本次阅卷的 {_rows.Count} 条记录已自动保存到：\n{savedPath}\n\n是否打开所在文件夹？",
            "阅卷记录已自动保存", MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (open == MessageBoxResult.Yes)
        {
            try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{savedPath}\""); }
            catch { /* 打开资源管理器失败不影响关闭 */ }
        }
    }

    /// <summary>CSV 字段转义：含逗号/引号/换行时加引号。</summary>
    private static string Csv(string? s)
    {
        s ??= "";
        return s.Contains(',') || s.Contains('"') || s.Contains('\n') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}
