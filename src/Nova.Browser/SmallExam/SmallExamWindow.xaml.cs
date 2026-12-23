using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 小考线主窗口：左侧流程栏 + 统计卡 + 扫码收卷 + 答卷表（按学生聚合 / 按图片）+ 右侧详情抽屉。
/// </summary>
public partial class SmallExamWindow : Window
{
    /// <summary>当前打开的小考窗口（进程内单例）：再次点「小考线阅卷」时聚焦/闪烁它，而不是弹提示框。</summary>
    public static SmallExamWindow? Current { get; private set; }

    private readonly SmallExamServer _server = SmallExamServer.Shared;
    private readonly SmallExamRelay _relay;
    private readonly CampusAuth _auth;
    private readonly ObservableCollection<ReceivedPaper> _papers = [];
    private readonly ObservableCollection<SmallExamStudentRow> _students = [];
    private readonly ObservableCollection<ModelChoice> _modelChoices = [];
    private readonly ListCollectionView _studentView;
    private readonly ListCollectionView _paperView;

    // 阅卷过程中的实时进度（底部状态条显示平均耗时与预计剩余）
    private DispatcherTimer? _gradeTick;
    private int _gradeTotal;
    private int _gradeDone;
    private int _gradeOk;
    private double _gradeElapsedSum;
    private Stopwatch? _gradeCurrent;
    private string _gradeVerb = "阅卷";
    /// <summary>上一次写进底部状态条的文字：内容没变就不重复赋值，避免无谓的界面重排。</summary>
    private string _gradeFooterText = "";
    // 暂停/继续：暂停后不再发出新的判分请求，已发出的会做完；继续时按原进度接着判。
    private volatile bool _gradePaused;
    private readonly object _gradePauseLock = new();
    private TaskCompletionSource<bool>? _gradePauseGate;
    /// <summary>「阅卷直播」窗口（判分时自动弹出；关闭后置空，可再从菜单打开）。</summary>
    private GradeLiveWindow? _live;
    private SmallExamSession? _session;
    /// <summary>程序化改动下拉/列表时抑制 SelectionChanged 的重复处理。</summary>
    private bool _loading;
    /// <summary>切割串行化：自动切割与手动「配准并切割」共用，避免同一份被并发切两次。</summary>
    private readonly SemaphoreSlim _cutLock = new(1, 1);
    /// <summary>老师手动收起/展开过扫码区；一旦手动过，就不再按阶段/窗口宽度自动切换。</summary>
    private bool _scanToggled;
    /// <summary>扫码区当前展示哪种码：false = 手机 App（JSON 载荷），true = 网页版（URL 载荷）。默认网页版。</summary>
    private bool _webQr = true;
    /// <summary>批改图是否正在后台生成（防止重复点击排队多轮渲染）。</summary>
    private bool _annotating;

    // ── 排序 ──
    private string _studentSortKey = "no";
    private int _studentSortDir = 1;
    private string _paperSortKey = "no";
    private int _paperSortDir = 1;
    private Dictionary<string, TextBlock> _studentArrows = null!;
    private Dictionary<string, TextBlock> _paperArrows = null!;

    // ── 班级页签 ──
    /// <summary>当前班级页签：null = 全部；"" = 未分班；其它 = 班名。</summary>
    private string? _classFilter;
    /// <summary>页签内容指纹：班名/人数没变就不重建，避免列表刷新时闪烁。</summary>
    private string _classTabStamp = "";
    /// <summary>正在程序化重建页签（抑制 Checked 事件）。</summary>
    private bool _rebuildingClassTabs;
    private const string ClassTagAll = "\u0001all";
    private const string ClassTagNone = "\u0001none";

    // ── 批量选择 ──
    /// <summary>批量模式：列表进入多选，可一次删除多名学生 / 多页答卷。</summary>
    private bool _batchMode;

    // ── 右侧抽屉 ──
    private string? _drawerKey;
    private int _drawerPageNo;
    private string _drawerTab = "crops";
    /// <summary>「按题号」页签当前选中的题目（Qid）；切换页/学生后仍尽量保留。</summary>
    private string _drawerQid = "";
    /// <summary>抽屉内容的指纹：没变就不重载图片，避免判分进度刷新时反复读盘。</summary>
    private string _drawerStamp = "";
    /// <summary>已建好内容的页签：切换页签时即使数据没变也要重建。</summary>
    private string _drawerTabDrawn = "";

    /// <summary>「判分模型」下拉项（Endpoint 为 null = 用 Nova 设置里的模型）。</summary>
    private sealed class ModelChoice
    {
        public LlmEndpoint? Endpoint { get; init; }
        public string Display { get; init; } = "";
    }

    public SmallExamWindow(Window owner, CampusAuth auth)
    {
        InitializeComponent();
        Owner = owner;
        _auth = auth;
        _relay = new SmallExamRelay(_server);

        _studentView = new ListCollectionView(_students)
        {
            CustomSort = new SmallExamStudentComparer(_studentSortKey, _studentSortDir),
        };
        _paperView = new ListCollectionView(_papers)
        {
            CustomSort = new SmallExamPaperComparer(_paperSortKey, _paperSortDir),
        };
        _studentView.Filter = StudentSnapFilter;
        _paperView.Filter = PaperSnapFilter;
        StudentList.ItemsSource = _studentView;
        PaperList.ItemsSource = _paperView;
        // 批量模式下统计「已选 N 人 / M 页」；单选时这个事件不做任何事
        StudentList.SelectionChanged += (_, _) => UpdateBatchHint();
        PaperList.SelectionChanged += (_, _) => UpdateBatchHint();
        ModelBox.ItemsSource = _modelChoices;

        _studentArrows = new(StringComparer.Ordinal)
        {
            ["no"] = ArrNo, ["name"] = ArrName, ["class"] = ArrClass,
            ["status"] = ArrStatus, ["score"] = ArrScore, ["seconds"] = ArrSeconds,
            ["detail"] = ArrDetail,
        };
        _paperArrows = new(StringComparer.Ordinal)
        {
            ["no"] = ArrPNo, ["name"] = ArrPName, ["class"] = ArrPClass, ["page"] = ArrPPage,
            ["status"] = ArrPStatus, ["score"] = ArrPScore, ["time"] = ArrPTime,
            ["seconds"] = ArrPSeconds, ["detail"] = ArrPDetail,
        };
        UpdateSortArrows();

        _server.PaperReceived += OnPaperReceived;
        _server.InfoModeChanged += OnInfoModeChanged;
        LlmProfileCloud.Applied += OnLlmProfileApplied;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        StateChanged += (_, _) => UpdateMaxGlyph();
        SizeChanged += (_, _) => { if (!_scanToggled) ApplyAutoScanPanel(); };
        Closed += (_, _) =>
        {
            _server.PaperReceived -= OnPaperReceived;
            _server.InfoModeChanged -= OnInfoModeChanged;
            LlmProfileCloud.Applied -= OnLlmProfileApplied;
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _relay.Stop();
            // 窗口关闭后不再接收：把接收场次置空，避免手机仍往"无人看的窗口"上传
            if (ReferenceEquals(_server.Session, _session)) _server.Session = null;
            _live?.ForceClose();   // 隐藏中的直播窗也要销毁，否则会留住进程
            if (ReferenceEquals(Current, this)) Current = null;
        };
        SmallExamStore.Load();
        ReloadSessions();
        ReloadMetaChoices();
        ReloadModelChoices();
        StartServer();
        Current = this;
        Loaded += OnLoadedMaybeTour;

        // 新电脑（本机没有任何场次）登录后，明确告诉老师云端数据可以恢复：
        // 成绩与批改图都在账号下，点右上「云端成绩」即可下载；不自动弹窗，避免打扰。
        if (SmallExamStore.Sessions.Count == 0)
        {
            StatusText.Text = _auth.IsLoggedIn && _auth.HasFeature("score_cloud")
                ? "这台电脑还没有成绩。云端已有成绩时，点右上「云端成绩」→ 选中场次 →「新建场次并下载」，成绩和批改图就会恢复到本机。"
                : "这台电脑还没有成绩。登录校园账号后，可在右上「云端成绩」里把云端成绩与批改图恢复到本机。";
        }
    }

    /// <summary>第一次打开时问一句要不要看引导；看过（或选了「不用」）就不再问。</summary>
    private void OnLoadedMaybeTour(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoadedMaybeTour;
        if (GuidedTour.IsRunning(this)) return;
        if (TourStore.HasSeen(ToolTours.SmallExamKey)) return;
        var r = MessageBox.Show(this,
            "第一次用小考线？\n\n"
            + "花 2 分钟带你按顺序走一遍：建场次 → 定切割方案 → 手机拍照 → 判分 → 导出 / 上云。\n"
            + "中途随时可以「跳过」，以后也能点左侧「2 分钟上手引导」重看。",
            "上手引导", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r == MessageBoxResult.Yes) StartTour();
        else TourStore.MarkSeen(ToolTours.SmallExamKey);
    }

    /// <summary>在窗口上盖一层分步引导；教程页的「打开并开始引导」也走这里。</summary>
    public void StartTour() => GuidedTour.Start(this, ToolTours.SmallExamKey,
        ToolTours.SmallExamSteps(TourPrepareExamInfo));

    /// <summary>引导准备：已有场次就展开考试信息卡；还没有场次就先展开「新建场次」，让老师直接填名字。</summary>
    private void TourPrepareExamInfo()
    {
        if (_session is not null) { SetMetaPanel(true); return; }
        if (NewSessionPanel.Visibility != Visibility.Visible) ShowNewSession_Click(this, new RoutedEventArgs());
    }

    private void TourButton_Click(object sender, RoutedEventArgs e) => StartTour();

    /// <summary>
    /// 从浏览器「小考线阅卷」快捷按钮再次唤起：
    /// 最小化 → 直接恢复显示；已在屏幕上 → 置前并闪烁标题栏/任务栏几下，不再弹提示框。
    /// </summary>
    public void BringToFrontOrFlash()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        Focus();
        ShowAttention();
        FlashTaskbar();
    }

    /// <summary>
    /// 窗口内醒目提醒：橙色边框脉冲 3 次 + 顶部提示条滑入停留后淡出。
    /// 系统任务栏闪烁在已置前时几乎看不出来，所以再加一层自己的高亮。
    /// </summary>
    private void ShowAttention()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var pulse = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(1800) };
        for (var i = 0; i < 3; i++)
        {
            var at = TimeSpan.FromMilliseconds(i * 600);
            pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0, at));
            pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1, at + TimeSpan.FromMilliseconds(110), ease));
            pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0.9, at + TimeSpan.FromMilliseconds(300)));
            pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0, at + TimeSpan.FromMilliseconds(560)));
        }
        AttentionFrame.BeginAnimation(OpacityProperty, pulse);

        // 提示条：上方滑入 → 停留 1.6s → 上移淡出，总共约 2.6s
        var slide = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(2600) };
        slide.KeyFrames.Add(new EasingDoubleKeyFrame(-18, TimeSpan.Zero));
        slide.KeyFrames.Add(new EasingDoubleKeyFrame(0, TimeSpan.FromMilliseconds(220), ease));
        slide.KeyFrames.Add(new EasingDoubleKeyFrame(0, TimeSpan.FromMilliseconds(2000)));
        slide.KeyFrames.Add(new EasingDoubleKeyFrame(-12, TimeSpan.FromMilliseconds(2400), new CubicEase { EasingMode = EasingMode.EaseIn }));
        AttentionToast.RenderTransform.BeginAnimation(TranslateTransform.YProperty, slide);

        var fade = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(2600) };
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, TimeSpan.Zero));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(1, TimeSpan.FromMilliseconds(200)));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(1, TimeSpan.FromMilliseconds(2000)));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, TimeSpan.FromMilliseconds(2400)));
        AttentionToast.BeginAnimation(OpacityProperty, fade);
    }

    private void FlashTaskbar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var info = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
            hwnd = hwnd,
            dwFlags = FLASHW_ALL,
            uCount = 4,
            dwTimeout = 0,
        };
        FlashWindowEx(ref info);
    }

    private const uint FLASHW_ALL = 0x3;

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    // ==================== 判分模型 ====================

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
        _loading = true;
        ModelBox.SelectedIndex = idx;
        _loading = false;
    }

    private void ModelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ModelBox.SelectedItem is not ModelChoice c) return;
        AppSettings.LlmMarkingEndpointId = c.Endpoint?.Id ?? "";
        AppSettings.Save();
        LlmProfileCloud.NotifyChanged();
    }

    /// <summary>云端模型配置取回后，刷新小考线的判分模型下拉。</summary>
    private void OnLlmProfileApplied() => ReloadModelChoices();

    private void ManageModelButton_Click(object sender, RoutedEventArgs e)
    {
        new MarkingModelWindow(this).ShowDialog();
        ReloadModelChoices();
    }

    // ==================== 服务器 ====================

    private void StartServer()
    {
        if (_server.EnsureStarted())
        {
            ServerStatus.Text = $"接收服务已启动 · {_server.BaseUrl}";
            ServerStatus.Foreground = (Brush)FindResource("Theme.TextMuted");
        }
        else
        {
            ServerStatus.Text = "接收服务启动失败：端口被占用或被安全软件拦截，请检查后重开窗口。";
        }
        RefreshQr();
    }

    /// <summary>网络变化（换 WiFi / 插网线）时重探局域网地址；变了就刷新二维码，避免手机拿到旧地址。</summary>
    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        try
        {
            Dispatcher.Invoke(() =>
            {
                if (!_server.RefreshAddress()) return;   // 地址没变就不打扰
                StartServer();                            // 重算并刷新「接收服务」状态与二维码
                StatusText.Text = "检测到网络变化，二维码地址已更新，请让手机重新扫码。";
            });
        }
        catch { /* 窗口已关闭 */ }
    }

    private void OpenInfoPageButton_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(_server.BaseUrl) { UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = "打开失败：" + ex.Message; }
    }

    /// <summary>网页版拍照上传（实验）：不装 APK，手机浏览器打开本机地址的 /app。</summary>
    private void OpenWebAppButton_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(_server.BaseUrl + "/app") { UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = "打开失败：" + ex.Message; }
    }

    /// <summary>
    /// 「一张码」：与其他课堂二维码完全相同（课堂总入口），扫码后在手机上选「小考拍照上传」。
    /// 仍然会先把云端中继开起来，保证用流量时也能传；不点不产生云端数据。
    /// </summary>
    private async void OpenRelayQrButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) { StatusText.Text = "请先新建或选择一个场次。"; return; }
        StatusText.Text = "正在生成课堂总入口码…";
        var url = "";
        try { url = await _relay.EnsureStartedAsync(_session, MobileHub.Url); }
        catch (Exception ex) { StatusText.Text = "外网中继开启失败：" + ex.Message; }

        if (url.Length == 0)
        {
            var msg = _relay.Status.Length > 0 ? _relay.Status : "外网中继未开启。";
            StatusText.Text = msg;
            MessageBox.Show(msg, "小考拍照", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try { await CloudPhoneBridge.EnsureKeyAsync(1500); } catch { }
        StatusText.Text = "课堂总入口码已生成：同一 WiFi 直连电脑，跨网络自动走中继。";
        ShowRelayQr(MobileHub.EntryUrl);
    }

    private void ShowRelayQr(string url)
    {
        var stack = new StackPanel { Margin = new Thickness(18) };
        stack.Children.Add(new TextBlock
        {
            Text = "课堂总入口 · 一张码",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
        });
        stack.Children.Add(new TextBlock
        {
            Text = "手机扫这一个码就行：\n"
                   + "· 扫码后在手机上选「小考拍照上传」；\n"
                   + "· 在教室 WiFi 里 → 直接连电脑，最快，照片不经过云端；\n"
                   + "· 用流量 / 别的网络 → 自动改走中继，照片经校园服务器转交，电脑接收后立即删除；\n"
                   + "· 电脑需保持 Nova 打开；同一 WiFi 下一直打不开时，页面里有「改用外网传输」的链接。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 12),
            Opacity = 0.75,
        });
        var border = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        border.Child = new Image
        {
            Source = QrCodeHelper.Create(url, 6),
            Width = 240,
            Height = 240,
            Stretch = Stretch.Uniform,
            SnapsToDevicePixels = true,
        };
        stack.Children.Add(border);
        stack.Children.Add(new TextBox
        {
            Text = url,
            IsReadOnly = true,
            Margin = new Thickness(0, 12, 0, 8),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
        });
        stack.Children.Add(new TextBlock
        {
            Text = "这张码和手机连接、课堂遥控、讲评、看批改图是同一张；换场次或关闭小考窗口后，「小考拍照」会暂时不可用。",
            FontSize = 11.5,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });
        var win = new Window
        {
            Title = "外网中继二维码",
            Content = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            Owner = this,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 720,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
        };
        win.ShowDialog();
    }

    // ==================== 场次 ====================

    private void ReloadSessions()
    {
        _loading = true;
        SessionPicker.ItemsSource = null;
        SessionPicker.ItemsSource = SmallExamStore.Sessions;
        if (SmallExamStore.Sessions.Count > 0)
        {
            var idx = _session is null ? 0 : Math.Max(0, SmallExamStore.Sessions.IndexOf(_session));
            SessionPicker.SelectedIndex = Math.Min(idx, SmallExamStore.Sessions.Count - 1);
        }
        _loading = false;

        // 列表重建后必须显式 ApplySession：如果选中项恰好没变（例如「加入共享考试」把新场次插到
        // 原来的第 0 位），SelectionChanged 不会触发，服务器/答卷列表就会停在旧场次上。
        if (SmallExamStore.Sessions.Count == 0) ApplySession(null);
        else ApplySession(SessionPicker.SelectedItem as SmallExamSession);
    }

    private void SessionPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        ApplySession(SessionPicker.SelectedItem as SmallExamSession);
    }

    private void ApplySession(SmallExamSession? session)
    {
        if (_session?.Id != session?.Id) _relay.Stop();   // 换场次：旧的中继立即作废
        _session = session;
        _classFilter = null;          // 换场次回到「全部」页签
        _classTabStamp = "";
        _server.Session = session;          // 服务器据此接收并落盘
        if (!ReferenceEquals(SessionPicker.SelectedItem, session))
        {
            _loading = true;                // 同步下拉选中项，但不触发重复 ApplySession
            SessionPicker.SelectedItem = session;
            _loading = false;
        }
        _papers.Clear();
        if (session is not null)
            foreach (var p in session.Papers) _papers.Add(p);
        // 旧场次导入参考答案时可能把选择题答案串到解答题（如 18 题显示 B、实际应为 6）；
        // 标准里同题号有正常答案时自动改回来，批改图才不会继续印错。
        var repaired = new List<string>();
        if (session is not null) repaired = SmallExamGrader.RepairAnswerMismatches(session.Plan);
        if (session is not null && repaired.Count > 0) SmallExamStore.SaveSession(session);
        SmallExamServer.LogUi($"[UI] 应用场次 {session?.Id ?? "(空)"}，答卷 {session?.Papers.Count ?? 0}");
        CloseDrawer();
        LoadMetaToUi(session);
        ReloadClassPick();
        RefreshNameSuggestion();
        // 考试信息"该出现时就出现"：切到还没填基本信息的场次自动展开；已经填过就尊重老师上次的收起状态。
        // 班级是可选项（只影响缺交核对），不再因为它为空就每次强制展开整张卡片。
        SetMetaPanel(session is not null && session.MetaText.Length == 0);
        RefreshQr();
        UpdateStatus();
        if (repaired.Count > 0)
            StatusText.Text = $"已自动修正 {string.Join("、", repaired)} 题的参考答案"
                              + "（原先是选择题选项字母，与实际题型不符），请核对后重新生成批改图。";
    }

    private void ShowNewSession_Click(object sender, RoutedEventArgs e)
    {
        var show = NewSessionPanel.Visibility != Visibility.Visible;
        NewSessionPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        RefreshNameSuggestion();
        Dispatcher.BeginInvoke(new Action(() => { NameBox.Focus(); NameBox.SelectAll(); }),
            System.Windows.Threading.DispatcherPriority.Input);
    }

    // ==================== 云端成绩导入 ====================

    /// <summary>
    /// 把别的电脑 / 手机上传到云端的成绩与批改图下载到本场（按 班级+学号+姓名 去重）。
    /// 两台电脑各阅一部分班时，用它可以合成同一张阅卷列表。
    /// </summary>
    private void CloudImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_auth.IsLoggedIn)
        {
            MessageBox.Show(this,
                "还没登录校园账号。\n\n请先到「设置 → 校园账号」登录，才能读取云端成绩。",
                "云端成绩", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        new CloudExamImportWindow(this, _session) { Owner = this }.ShowDialog();
    }

    /// <summary>云端导入完成后刷新阅卷列表；新建的场次会直接切过去。</summary>
    internal void ReloadFromCloudImport(SmallExamSession session)
    {
        if (!SmallExamStore.Sessions.Contains(session))
        {
            SmallExamStore.Sessions.Insert(0, session);
            ReloadSessions();
        }
        else if (!ReferenceEquals(_session, session))
        {
            ApplySession(session);
        }
        ReloadPaperList();
        StatusText.Text = $"已从云端合并：{_students.Count} 人 · {_papers.Count} 页。";
    }

    // ==================== 共享考试 ====================

    private void ShareMenuButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = MakeMenu(ShareMenuButton);
        AddMenuItem(menu, "共享本次考试…", (_, _) => ShareCurrentExam_Click());
        AddMenuItem(menu, "加入共享考试…", (_, _) => JoinSharedExam_Click());
        menu.PlacementTarget = ShareMenuButton;
        menu.IsOpen = true;
    }

    /// <summary>把当前场次的题框坐标 + 评分标准共享到云端（不上传图片/学生/成绩）。</summary>
    private async void ShareCurrentExam_Click()
    {
        if (_session is null) { StatusText.Text = "请先新建或选择一个场次。"; return; }
        var plan = _session.Plan;
        if (!plan.IsReady)
        {
            MessageBox.Show("当前场次还没有切割方案，无法共享。\n请先「制作切割方案」。",
                "共享考试", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!await EnsureMarkingAllowedAsync()) return;

        var subject = _session.Subject.Length > 0 ? _session.Subject : "未填科目";
        var term = _session.Term.Length > 0 ? _session.Term : "未填学期";
        var isOwner = _session.SharedFromId.Length > 0
                      && _session.SharedOwnerUserNo != 0
                      && _session.SharedOwnerUserNo == CampusAuth.Shared.UserNo;
        var msg = (isOwner ? "将更新已发布的共享考试：\n\n" : "将共享本次考试：\n\n")
                  + $"名称：{_session.Name}\n"
                  + $"科目 / 学期：{subject} / {term}\n"
                  + $"共 {plan.PageCount} 页 / {plan.AllQuestions.Count()} 题\n\n"
                  + "只上传题框坐标、题号/题型/满分/参考答案/评分标准；\n"
                  + "不上传答卷图片、学生姓名/学号、班级名册和成绩。\n"
                  + (isOwner
                      ? "共享码保持不变；已加入的老师需要重新加入才能拿到新方案。"
                      : "同校老师可凭共享码加入；如果这场考试之前已共享过，云端会覆盖同名同科目的旧记录（共享码不变）。");
        if (MessageBox.Show(msg, isOwner ? "更新共享考试" : "共享考试",
                MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;

        StatusText.Text = isOwner ? "正在更新共享方案…" : "正在上传共享方案…";
        var (ok, error, info) = await SmallExamCloud.SharePlanAsync(_session);
        if (!ok || info is null)
        {
            StatusText.Text = "共享失败：" + CampusAuth.ErrorText(error);
            MessageBox.Show(CampusAuth.ErrorText(error), "共享考试",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 记住云端共享记录：发布者再次共享时原地覆盖，不产生重复条目
        _session.SharedFromId = info.Id;
        _session.SharedFromName = info.OwnerName.Length > 0 ? info.OwnerName : CampusAuth.Shared.RealName;
        _session.SharedOwnerUserNo = info.OwnerUserNo != 0 ? info.OwnerUserNo : CampusAuth.Shared.UserNo;
        _session.SharedUpdatedAt = info.UpdatedAt;
        SmallExamStore.SaveSession(_session);

        var action = info.Updated ? "已更新共享" : "共享成功";
        StatusText.Text = $"{action}：{info.ShareCode}（{info.PageCount} 页 / {info.QuestionCount} 题）";
        ShareExamWindow.ShowCreated(this, info);
    }

    /// <summary>加入同校老师共享的考试：输入共享码或从本校列表选择。</summary>
    private async void JoinSharedExam_Click()
    {
        if (!await EnsureMarkingAllowedAsync()) return;

        var dlg = new ShareExamWindow(this);
        if (dlg.ShowDialog() != true) return;
        if (dlg.JoinedInfo is not { } info || dlg.JoinedPlan is not { } plan || !plan.IsReady)
        {
            StatusText.Text = "加入失败：共享方案不完整。";
            return;
        }

        var owner = info.OwnerName.Length > 0 ? info.OwnerName + " 老师" : "同事";
        var ask = $"将从 {owner} 共享的考试创建本场次：\n\n"
                  + $"{info.Name}\n"
                  + $"{plan.PageCount} 页 / {plan.AllQuestions.Count()} 题\n\n"
                  + "班级需要你自己选择。是否继续？";
        if (MessageBox.Show(ask, "加入共享考试", MessageBoxButton.OKCancel, MessageBoxImage.Information)
            != MessageBoxResult.OK) return;

        var imported = SmallExamStore.ImportShared(info, plan);
        _session = imported;
        ReloadSessions();
        SetMetaPanel(true);
        StatusText.Text = $"已加入共享考试：{imported.Name}"
                          + $"（{plan.PageCount} 页 / {plan.AllQuestions.Count()} 题）。请选择本次考试的班级。";
        MessageBox.Show("已创建共享场次。\n\n"
                        + "1. 点右上「考试信息」勾选你教的班级；\n"
                        + "2. 共享方案可像自建方案一样调整：建议先「调整切割方案」用一张空白卷或学生照片设置底图，"
                        + "再按本班拍照情况微调题框；调整只影响本机。",
            "加入共享考试", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// 手工把界面列表重新对一遍场次数据。手机提示上传成功但列表没变化时，先点这里——
    /// 不读盘、不重切，只把 <see cref="_papers"/> 与场次里的答卷重新对齐并重算学生行。
    /// </summary>
    private void ReloadPaperList()
    {
        if (_session is null) { UpdateStatus(); return; }
        _papers.Clear();
        foreach (var p in _session.Papers) _papers.Add(p);
        _drawerStamp = "";
        UpdateStatus();
        StatusText.Text = $"列表已刷新：{_students.Count} 人 · {_papers.Count} 页。";
    }

    /// <summary>场次卡右上角的「⋯」：编辑归档信息 / 班级与名册 / 删除整个场次。</summary>
    private void SessionMenuButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = MakeMenu(SessionMenuButton);
        AddMenuItem(menu, "编辑考试信息…", (_, _) =>
        {
            SetMetaPanel(true);
            GradeCombo.Focus();
        }, enabled: _session is not null);
        AddMenuItem(menu, "班级与名册…", ClassRosterButton_Click);
        AddMenuItem(menu, "刷新列表（重新汇总答卷）", (_, _) => ReloadPaperList(), enabled: _session is not null);
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "清空本场全部答卷…", ClearSessionPapers_Click,
            enabled: _session is { Papers.Count: > 0 }, danger: true);
        AddMenuItem(menu, "删除整个场次…", DeleteSessionButton_Click,
            enabled: _session is not null, danger: true);
        menu.IsOpen = true;
    }

    // ==================== 考试信息（年级/科目/学期/班级/日期） ====================

    /// <summary>常用科目（下拉候选；老师也能直接敲别的）。</summary>
    private static readonly string[] CommonSubjects =
        ["数学", "物理", "化学", "语文", "英语", "生物", "历史", "地理", "政治", "科学", "道德与法治"];

    /// <summary>常用年级（下拉候选；老师也能直接敲别的，如「七年级」）。</summary>
    private static readonly string[] CommonGrades =
        ["一年级", "二年级", "三年级", "四年级", "五年级", "六年级",
         "七年级", "八年级", "九年级", "高一", "高二", "高三"];

    /// <summary>填好年级/科目/学期的候选：历史场次里用过的排在前面（老师多半还是教同一科、同一学期）。</summary>
    private void ReloadMetaChoices()
    {
        var grades = HistoryOf(s => s.Grade).Concat(CommonGrades).Distinct().ToList();
        var subjects = HistoryOf(s => s.Subject).Concat(CommonSubjects).Distinct().ToList();
        var terms = HistoryOf(s => s.Term).Concat(RecentTerms()).Distinct().ToList();
        GradeCombo.ItemsSource = grades;
        SubjectCombo.ItemsSource = subjects;
        TermCombo.ItemsSource = terms;
    }

    private static IEnumerable<string> HistoryOf(Func<SmallExamSession, string> pick) =>
        SmallExamStore.Sessions.Select(pick).Select(x => (x ?? "").Trim())
            .Where(x => x.Length > 0).Distinct().Take(8);

    /// <summary>按当天推算最近 4 个学期（9 月–次年 1 月为第 1 学期，2–8 月为第 2 学期），最新的在前。</summary>
    private static List<string> RecentTerms()
    {
        var now = DateTime.Now;
        var year = now.Month >= 9 ? now.Year : now.Year - 1;
        var half = now.Month is >= 9 or <= 1 ? 1 : 2;
        var list = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            list.Add($"{year}-{year + 1}-{half}");
            if (half == 1) { year -= 1; half = 2; } else { half = 1; }
        }
        return list;
    }

    /// <summary>把场次的考试信息回填到界面（不回写、不触发保存）。</summary>
    private void LoadMetaToUi(SmallExamSession? s)
    {
        NameMetaBox.Text = s?.Name ?? "";
        GradeCombo.Text = s?.Grade ?? "";
        SubjectCombo.Text = s?.Subject ?? "";
        TermCombo.Text = s?.Term ?? "";
        ExamDateBox.Text = s?.ExamDate?.ToString("yyyy-MM-dd") ?? "";
        ClassDropText.Text = ClassDropLabel();
        ClassDrop.IsEnabled = s is not null;
    }

    /// <summary>「班级」下拉按钮上的文字。</summary>
    private string ClassDropLabel()
    {
        var names = _session?.ClassNames ?? "";
        return names.Length > 0 ? names : "（未选班级）";
    }

    /// <summary>输入框失焦即写回当前场次并落盘（不需要额外的"保存"按钮）。</summary>
    private void MetaBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        var name = (NameMetaBox.Text ?? "").Trim();
        if (name.Length == 0) name = _session.Name;   // 名称不允许清空
        if (name.Length > 80) name = name[..80];
        _session.Name = name;
        NameMetaBox.Text = name;
        _session.Grade = (GradeCombo.Text ?? "").Trim();
        _session.Subject = (SubjectCombo.Text ?? "").Trim();
        _session.Term = (TermCombo.Text ?? "").Trim();
        _session.ExamDate = DateTime.TryParse(ExamDateBox.Text.Trim(), out var d) ? d.Date : null;
        SmallExamStore.SaveSession(_session);
        SessionPicker.Items.Refresh();     // 列表里显示的分类标签跟着更新
        RefreshNameSuggestion();
        UpdateStatus();
        StatusText.Text = _session.MetaText.Length > 0
            ? $"已保存场次信息：{_session.Name}（{_session.MetaText}）"
            : $"已保存场次名称：{_session.Name}";
    }

    /// <summary>归档信息里按 Enter 直接提交（不按 Enter 时，失焦也会保存）。</summary>
    private void MetaBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Keyboard.ClearFocus();
    }

    /// <summary>展开/收起考试信息（名称 / 年级 / 科目 / 学期 / 日期 / 班级 / 试卷结构）。</summary>
    private void SetMetaPanel(bool show)
    {
        MetaPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        MetaEditButton.Content = show ? "收起考试信息" : "考试信息";
    }

    // ==================== 班级（多选下拉） ====================

    /// <summary>
    /// 点「班级」下拉：Popup 用的是 StaysOpen=False，点外面/点这个按钮都会让它先关一次；
    /// 若这次按下正好把它关掉，同一次点击的 Click 又会把它打开（表现为"关不掉"）。
    /// 用刚关闭的时间窗把这种重复打开挡掉。
    /// </summary>
    private DateTime _classPopClosedAt = DateTime.MinValue;

    private void ClassDrop_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) { StatusText.Text = "请先新建或选择一个场次。"; return; }
        if ((DateTime.Now - _classPopClosedAt).TotalMilliseconds < 400) return;   // 这次按下只是"收起"
        ClassPopup.IsOpen = true;
    }

    private void ClassPopup_Opened(object? sender, EventArgs e) => ReloadClassPick();

    private void ClassPopup_Closed(object? sender, EventArgs e) => _classPopClosedAt = DateTime.Now;

    /// <summary>把班级库铺进下拉，并按本场次已有快照回填勾选。</summary>
    private void ReloadClassPick()
    {
        var ids = (_session?.Classes ?? []).Select(c => c.ClassId)
            .Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
        var items = SmallExamStore.Classes;
        _loading = true;
        ClassPickList.ItemsSource = null;
        ClassPickList.ItemsSource = items;
        ClassPickList.SelectedItems.Clear();
        foreach (var c in items)
            if (ids.Contains(c.Id)) ClassPickList.SelectedItems.Add(c);
        _loading = false;
        ClassPickEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClassPickList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _session is null) return;
        ApplyClassesToSession(ClassPickList.SelectedItems.Cast<ClassRoster>().ToList());
    }

    /// <summary>从「班级」下拉里打开「班级与名册」窗口（建班、改名单都在这里）。</summary>
    private void ManageClassesButton_Click(object sender, RoutedEventArgs e)
    {
        ClassPopup.IsOpen = false;          // 先把下拉收起，免得两个浮层打架
        ClassRosterButton_Click(sender, e); // 里面会刷新下拉里的班级列表
    }

    /// <summary>把「本次考试参加的班级」写进当前场次（<b>存一份名册快照</b>）并刷新界面。</summary>
    private void ApplyClassesToSession(List<ClassRoster> picked)
    {
        if (_session is null) return;
        _session.Classes = picked.Select(SmallExamRoster.Snapshot).ToList();
        // 归档信息里的「班级」跟着勾选结果走（成绩表/归档名都用它）；没勾选就保留老师手填的值
        if (_session.Classes.Count > 0) _session.ClassName = _session.ClassNames;
        SmallExamStore.SaveSession(_session);
        ClassDropText.Text = ClassDropLabel();
        SessionPicker.Items.Refresh();
        UpdateStatus();

        if (_session.Classes.Count == 0)
        {
            StatusText.Text = "本场次未选班级（不再做缺交核对）。";
            return;
        }
        var rep = SmallExamRoster.Check(_session);
        var detail = rep.Detail();
        StatusText.Text = $"本场次已选 {_session.Classes.Count} 个班（共 {rep.Expected} 人），{rep.Summary}"
            + (detail.Length > 0 ? "；" + detail.Replace("\n", " ") : "");
    }

    // ==================== 场次名称（留空自动给建议名） ====================

    /// <summary>我们最后一次替老师填进去的建议名（老师一自己打字就不再覆盖）。</summary>
    private string _suggestedName = "";

    /// <summary>建议名 = 年级 + 科目 + 今天（如「七年级数学 1017」）；名称留空时用它，省一次输入。</summary>
    private string SuggestName()
    {
        var what = ((GradeCombo.Text ?? "").Trim() + (SubjectCombo.Text ?? "").Trim());
        return $"{(what.Length > 0 ? what : "小考")} {DateTime.Now:MMdd}";
    }

    /// <summary>名称框空着（或还停在我们填的建议名上）就顺手填一个建议名。</summary>
    private void RefreshNameSuggestion()
    {
        if (NameBox.Text.Trim().Length > 0 && NameBox.Text != _suggestedName) return;
        _suggestedName = SuggestName();
        NameBox.Text = _suggestedName;
    }

    private void NewSessionButton_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0) name = SuggestName();     // 留空也能建，不卡新手
        // 沿用上一场次的年级/科目/学期（多数老师连续几次都是同一科、同一学期）；考试日期默认今天。
        // 班级**不继承**：每次考试的参加班级要重新勾，免得把上一场的名单误当成这一场。
        var grade = (GradeCombo.Text ?? "").Trim();
        var subject = (SubjectCombo.Text ?? "").Trim();
        var term = (TermCombo.Text ?? "").Trim();
        var s = SmallExamStore.Create(name, TokenBox.Text.Trim());
        s.Grade = grade;
        s.Subject = subject;
        s.Term = term;
        s.ExamDate = DateTime.Today;
        SmallExamStore.SaveSession(s);
        NameBox.Clear();
        TokenBox.Clear();
        NewSessionPanel.Visibility = Visibility.Collapsed;
        _loading = true;
        SessionPicker.ItemsSource = null;
        SessionPicker.ItemsSource = SmallExamStore.Sessions;
        _loading = false;
        SessionPicker.SelectedItem = s;    // 触发 ApplySession
        StatusText.Text = $"已新建场次「{s.Name}」，请在「考试信息」里勾选本次参加的班级，然后让手机扫码上传。";
    }

    private void DeleteSessionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null)
        {
            StatusText.Text = "当前没有可删除的场次。";
            return;
        }
        if (MessageBox.Show(this, $"删除场次「{_session.Name}」？\n该场次已接收的答卷与方案都会一并删除，且不可恢复。",
                "小考线", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var removed = _session;
        _session = null;
        SmallExamStore.Delete(removed);
        ReloadSessions();
        StatusText.Text = "已删除场次。";
    }

    // ==================== 二维码 ====================

    /// <summary>切换「手机 App / 网页版」二维码。初始化期间的选中不算用户操作。</summary>
    private void ScanMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || QrImage is null) return;
        _webQr = ReferenceEquals(sender, WebQrRadio);
        RefreshQr();
    }

    /// <summary>已为哪个场次尝试过生成一张码（避免每次刷新都重开中继）。</summary>
    private string _smartFor = "";

    /// <summary>
    /// 后台生成「一张码」：同 WiFi 直连电脑、跨网络自动走中继。
    /// 只在已登录校园账号、且这场考试有切割方案时尝试；失败就保留局域网二维码，不影响同 WiFi 使用。
    /// </summary>
    private async Task TrySmartQrAsync(SmallExamSession? session)
    {
        if (session is null) return;
        if (!CampusAuth.Shared.IsLoggedIn) return;
        if (session.Plan.PageCount <= 0) return;
        if (_smartFor == session.Id && _relay.Url.Length > 0) return;
        _smartFor = session.Id;
        // 先确保云端连接码就绪：总入口码要能跨网（同一 WiFi 由云端自动转回局域网）
        try { await CloudPhoneBridge.EnsureKeyAsync(1500); } catch { }
        var url = "";
        try { url = await _relay.EnsureStartedAsync(session, MobileHub.Url); }
        catch { }
        if (url.Length == 0) { _smartFor = ""; return; }
        if (ReferenceEquals(_session, session)) RefreshQr();
    }

    private void RefreshQr()
    {
        if (_session is null)
        {
            QrImage.Source = null;
            AddrText.Text = "（未选择场次）";
            HintText.Text = "请先新建或选择一个场次。";
            return;
        }

        if (_webQr)
        {
            // 课堂总入口：和其他课堂二维码是同一张码；扫码后在手机上选「小考拍照上传」。
            // 同一 WiFi 由云端按出口 IP 自动转回局域网；用流量时落到云端总入口，走中继上传。
            var entry = MobileHub.EntryUrl;
            QrImage.Source = QrCodeHelper.Create(entry, 8);
            AddrText.Text = entry;
            HintText.Text = $"场次：{_session.Name} · 网页版（免安装）\n"
                          + "扫这张课堂总入口码，在手机上选「小考拍照上传」\n"
                          + (CampusAuth.Shared.IsLoggedIn
                                ? "同一 WiFi → 直连电脑，照片不上云；用流量 / 别的网络 → 自动走云端中转"
                                : "未登录校园账号：当前只支持同一 WiFi（登录后可跨网络）")
                          + "\n" + ModeText() + "\n"
                          + $"打不开时先确认电脑防火墙放行端口 {_server.Port}。";
            if (_relay.Url.Length == 0) _ = TrySmartQrAsync(_session);
            return;
        }

        var payload = _server.BuildQrPayload(_session);
        QrImage.Source = QrCodeHelper.Create(payload);
        AddrText.Text = _server.BaseUrl;
        // 把「每人需拍几张」显式写出来：老师据此确认二维码确实带上了方案页数（0 页 = 手机不限张数）
        var need = _session.Plan.PageCount;
        var needText = need > 0
            ? $"每人需拍 {need} 张（方案 {need} 页）"
            : "尚未制作切割方案，手机暂不限张数";
        HintText.Text = $"场次：{_session.Name} · {needText}\n{ModeText()}\n"
                      + $"手机与电脑需在同一 WiFi；若连不上，请确认电脑防火墙放行端口 {_server.Port}。";
    }

    /// <summary>电脑端显示的「手机选择了哪种考生信息方式」。</summary>
    private string ModeText() => _session?.InfoMode switch
    {
        "auto" => "手机端已选：全自动 AI 识别（第1页调模型，费 token）",
        "manual" => "手机端已选：手动确定考生（不调模型，省 token）",
        _ => "手机端尚未选择：默认手动确定（不调模型）",
    };

    /// <summary>手机端切换了模式：刷新扫码提示，并告知老师电脑端的后续行为。</summary>
    private void OnInfoModeChanged(string mode)
    {
        Dispatcher.Invoke(() =>
        {
            RefreshQr();
            StatusText.Text = mode == "auto"
                ? "手机端已选「全自动 AI 识别」：第 1 页切割后自动识别班级/姓名/学号（费 token）。"
                : "手机端已选「手动确定考生」：不调用大模型（0 token）；有疑问的行可右键单独识别。";
        });
    }

    // ==================== 接收 ====================

    private void OnPaperReceived(SmallExamSession session, ReceivedPaper paper)
    {
        Dispatcher.Invoke(() =>
        {
            // 接收场次与界面场次不一致（例如刚「加入共享考试」还没走 ApplySession）：
            // 以服务器正在接收的场次为准，否则会出现「手机说传上来了、电脑列表里没有」。
            if (!ReferenceEquals(_session, session))
            {
                SmallExamServer.LogUi($"[UI] 接收场次与界面不一致：界面={_session?.Id ?? "(空)"}，接收={session.Id}；已自动切到接收场次");
                ApplySession(session);
            }
            if (_session is null) { UpdateStatus(); return; }
            var existing = _papers.FirstOrDefault(p => p.Seq == paper.Seq);
            if (existing is not null)
            {
                _papers[_papers.IndexOf(existing)] = paper;   // 覆盖（重拍同页/补传）：替换该行
                StatusText.Text = $"已更新：#{paper.Seq} {paper.WhoText} {paper.PageText}（{paper.ReceivedAt:HH:mm:ss}）";
            }
            else
            {
                _papers.Add(paper);
                StatusText.Text = $"收到答卷：#{paper.Seq} {paper.WhoText} {paper.PageText}（{paper.ReceivedAt:HH:mm:ss}）";
            }
            // 第 2 页起可能比第 1 页识别更晚到达：从同一摞已认出身份的页补齐，
            // 否则「按图片」视图会一直显示“考生N”。
            if (SmallExamInfoReader.InheritFromStack(session, paper))
                SmallExamStore.SaveSession(session);
            UpdateStatus();
            SmallExamServer.LogUi($"[UI] 收到 #{paper.Seq} {paper.StudentNo}/{paper.StudentName} 第{paper.PageNo}页"
                                  + $" → 场次 {_session.Id}，场次答卷 {_session.Papers.Count}，界面答卷 {_papers.Count}，学生行 {_students.Count}");
            // 方案已就绪时，收到即自动切割（省去手动点「配准并切割」）
            if (_session is not null && _session.Plan.IsReady)
                _ = CutPapersAsync([paper]);
            // 还没做题框（方案未就绪）时，全自动模式也要能识别考生信息：只做配准，不切题。
            else if (_session is not null && _session.InfoMode == "auto" && SmallExamInfoReader.ShouldRead(paper))
                _ = RecognizeInfoOnlyAsync(paper);
        });
    }

    /// <summary>
    /// 全自动模式、但还没做题框时：先只做「配准」，再识别第 1 页的班级/姓名/学号。
    /// 这样老师可以先拍照、后补题框；正式切割后再识别时（若这次没认出来）会自动重试。
    /// </summary>
    private async Task RecognizeInfoOnlyAsync(ReceivedPaper paper)
    {
        var session = _session;
        if (session is null) return;
        await _cutLock.WaitAsync();
        try
        {
            var aligned = false;
            try { aligned = await Task.Run(() => SmallExamProcessor.AlignInfoPage(session, paper)); }
            catch (Exception ex) { SmallExamServer.LogUi("[UI] 识别前配准失败：" + ex.Message); }

            var (endpoint, model) = MarkingLlm();
            Dispatcher.Invoke(() => StatusText.Text = $"正在识别 #{paper.Seq} 第 1 页的班级/姓名/学号…");
            var note = await SmallExamInfoReader.ReadAsync(session, paper, endpoint, model, CancellationToken.None);
            SmallExamStore.SaveSession(session);
            SmallExamServer.LogUi($"[UI] 识别考生信息 #{paper.Seq}（{(aligned ? "已配准" : "退回原图")}）→ {note}");

            Dispatcher.Invoke(() =>
            {
                UpdateStatus(keepStatusText: true);
                StatusText.Text = note;
            });
        }
        catch (Exception ex)
        {
            paper.InfoNote = "识别失败：" + ex.Message;
            SmallExamServer.LogUi($"[UI] 识别考生信息 #{paper.Seq} 失败：{ex.Message}");
            Dispatcher.Invoke(() => UpdateStatus(keepStatusText: true));
        }
        finally { _cutLock.Release(); }
    }

    /// <param name="keepStatusText">true = 不动状态栏文字（判分等流程刚写完自己的结果，别被这里覆盖）。</param>
    private void UpdateStatus(bool keepStatusText = false)
    {
        var plan = _session?.Plan;
        var planReady = plan is { IsReady: true };
        // 统计用“有效答卷”：同一位学生被重拍成两摞时，每页只保留最新那份，避免人数/页数/待判数虚高。
        var effective = EffectivePapers();
        var paperCount = effective.Count;
        var gradedCount = effective.Count(p => p.Stage == StageGraded);

        // ── 底部的两个固定动作：方案与判分互不依赖（拍照/切割/判分的先后可以打乱），
        //    这里只按"能不能做"启用，不再猜一个"下一步"。 ──
        var pendingPages = paperCount - gradedCount;
        PlanActionButton.IsEnabled = _session is not null;
        PlanActionButton.ToolTip = planReady
            ? $"当前方案：{plan!.PageCount} 页 / {plan.AllQuestions.Count()} 题。点开可调整页数（每生拍几张）、题目与答案"
            : "还没有切割方案：先设定每生拍几张（页数）、每页题目与答案";
        GradeActionButton.Content = pendingPages > 0 ? $"开始判分（{pendingPages}）" : "开始判分";
        GradeActionButton.IsEnabled = planReady && pendingPages > 0;
        GradeActionButton.ToolTip = !planReady
            ? "先完成切割方案（设定页数与题目）再判分"
            : paperCount == 0 ? "还没有收到答卷：先让手机扫码上传"
            : pendingPages == 0 ? "本场都已判分；要重新判请用「更多 ▾ → AI 复阅全部」"
            : $"只判还没判过的 {pendingPages} 页";
        UpdateChecklist();
        MoreButton.IsEnabled = _session is not null;
        MoreButtonBottom.IsEnabled = _session is not null;
        BatchToggle.IsEnabled = paperCount > 0;
        ClassMenuButton.IsEnabled = _session is not null && paperCount > 0;
        if (paperCount == 0 && _batchMode) SetBatchMode(false);

        // 数据先聚合，再刷统计/表头/底部（顺序不能反）
        RebuildStudentRows();
        RefreshClassTabs();
        UpdateHeader();
        RefreshExamInfoSummary();
        UpdateStats();
        UpdateFooter();
        UpdateListCount();

        // 判分之后扫码区用不上了，自动收起把宽度让给答卷列表；老师手动切换过就以手动为准
        if (!_scanToggled) ApplyAutoScanPanel();

        // 名册对账（谁没交/谁多交/谁张冠李戴/谁页数不齐）：一眼看得见，不用逐个点
        if (_session is null)
        {
            RosterHint.Text = "未设名册";
            RosterHint.Foreground = (Brush)FindResource("Theme.TextMuted");
            RosterHint.ToolTip = null;
        }
        else
        {
            var rep = SmallExamRoster.Check(_session);
            RosterHint.Text = rep.Summary;
            RosterHint.Foreground = rep.Expected == 0
                ? (Brush)FindResource("Theme.TextMuted")
                : rep.Ok ? Brushes.SeaGreen : Brushes.OrangeRed;
            // 鼠标停一下就能看到"到底是谁"（摘要只给数量，明细给学号姓名）
            // 限宽 + 自动换行，避免缺交名单很长时 ToolTip 撑出屏幕
            var detail = rep.Detail();
            RosterHint.ToolTip = detail.Length > 0
                ? new TextBlock { Text = detail, MaxWidth = 460, TextWrapping = TextWrapping.Wrap }
                : null;
            QrStat.Text = $"本次已收 {rep.Received} 人 · {paperCount} 页";
        }

        // 判分进度：一眼看出还有多少份没判（「开始判分」只会判这些）
        if (_session is not null && !keepStatusText)
        {
            // 一摞（StackId）= 一个人：第 2 页起常常没有学号，只按「学号+姓名」会多数人
            var students = _session.Papers
                .Select(p => SmallExamStudentRow.KeyOf(_session, p)).Distinct().Count();
            StatusText.Text = $"场次「{_session.Name}」：已接收 {paperCount} 页 / {students} 人"
                + (gradedCount > 0 ? $"，已判分 {gradedCount} 份（待判 {paperCount - gradedCount} 份）" : "")
                + (planReady
                    ? $"，切割方案 {plan!.PageCount} 页 / {plan.AllQuestions.Count()} 题"
                    : "，尚未制作切割方案");
        }

        if (DrawerPanel.Visibility == Visibility.Visible) RefreshDrawer();
    }

    /// <summary>把场次答卷重建为「一个学生一行」的聚合视图（保留展开状态）。</summary>
    private void RebuildStudentRows()
    {
        var expanded = _students.Where(r => r.IsExpanded).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        var selected = (StudentList.SelectedItem as SmallExamStudentRow)?.Key;
        _students.Clear();
        if (_session is not null)
        {
            foreach (var row in SmallExamStudentRow.Build(_session))
            {
                row.IsExpanded = expanded.Contains(row.Key);
                _students.Add(row);
            }
        }
        if (selected is not null)
            StudentList.SelectedItem = _students.FirstOrDefault(r => r.Key == selected);
        _studentView.Refresh();
    }

    // ==================== 班级页签 ====================

    /// <summary>一份答卷实际属于哪个班（APK 上报的班名优先，老数据按名册反查）。</summary>
    private string EffectiveClassOf(ReceivedPaper paper) =>
        paper.ClassName.Length > 0 ? paper.ClassName : (_session?.ClassOf(paper) ?? "");

    /// <summary>当前页签是否包含这个班（null = 全部）。</summary>
    private bool InCurrentClass(string className) =>
        _classFilter is null || string.Equals(className, _classFilter, StringComparison.Ordinal);

    /// <summary>当前页签下的答卷（全部 / 某班 / 未分班）。</summary>
    private List<ReceivedPaper> PapersInCurrentClass() =>
        _session is null
            ? []
            : _session.Papers.Where(p => InCurrentClass(EffectiveClassOf(p))).ToList();

    /// <summary>页签上显示的班级名。</summary>
    private string CurrentClassLabel =>
        _classFilter is null ? "全部班级" : (_classFilter.Length == 0 ? "未分班" : _classFilter);

    /// <summary>
    /// 重建班级页签：全部 + 本场各班（含还没交卷的名册班级）+ 未分班。
    /// 只有一个班时不显示页签，保持原来的单班界面。
    /// </summary>
    private void RefreshClassTabs()
    {
        if (ClassTabBar is null || ClassTabsPanel is null) return;

        var names = new List<string>();
        if (_session is not null)
            foreach (var c in _session.Classes)
                if (c.Name.Trim().Length > 0 && !names.Contains(c.Name)) names.Add(c.Name);
        foreach (var row in _students)
            if (row.ClassName.Length > 0 && !names.Contains(row.ClassName)) names.Add(row.ClassName);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in _students)
            counts[row.ClassName] = (counts.TryGetValue(row.ClassName, out var n) ? n : 0) + 1;
        var hasUnassigned = counts.ContainsKey("");

        // 选中的班已经不在这批数据里（换场次 / 合并云端成绩后班名变了）：回到全部
        if (_classFilter is { Length: > 0 } f && !names.Contains(f)) _classFilter = null;
        if (_classFilter is { Length: 0 } && !hasUnassigned) _classFilter = null;

        var multi = names.Count + (hasUnassigned ? 1 : 0) > 1;
        if (!multi) _classFilter = null;
        ClassTabBar.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;

        var stamp = string.Join("\u0001", names)
                    + "|" + (hasUnassigned ? "1" : "0")
                    + "|" + _students.Count
                    + "|" + (_session?.Papers.Count ?? 0)
                    + "|" + string.Join(",", names.Select(x => counts.TryGetValue(x, out var c) ? c : 0));
        if (stamp == _classTabStamp)
        {
            SelectClassTab();
            return;
        }
        _classTabStamp = stamp;

        _rebuildingClassTabs = true;
        try
        {
            ClassTabsPanel.Children.Clear();
            AddClassTab("全部", ClassTagAll, _students.Count,
                $"全部班级合并显示：{_students.Count} 人 / {_papers.Count} 页");
            foreach (var name in names)
            {
                var count = counts.TryGetValue(name, out var c) ? c : 0;
                var pages = _papers.Count(x => EffectiveClassOf(x) == name);
                AddClassTab(name, name, count, $"{name}：已收 {count} 人 / {pages} 页");
            }
            if (hasUnassigned)
            {
                var none = counts[""];
                var nonePages = _papers.Count(x => EffectiveClassOf(x).Length == 0);
                AddClassTab("未分班", ClassTagNone, none, $"没有班级信息的答卷：{none} 人 / {nonePages} 页");
            }
        }
        finally
        {
            _rebuildingClassTabs = false;
        }
        SelectClassTab();
    }

    private void AddClassTab(string label, string tag, int count, string tip)
    {
        var tab = new RadioButton
        {
            Style = (Style)FindResource("ClassTabRadio"),
            GroupName = "SmallExamClassTab",
            Tag = tag,
            Content = $"{label} {count}",
            ToolTip = tip,
        };
        tab.Checked += ClassTab_Checked;
        ClassTabsPanel.Children.Add(tab);
    }

    /// <summary>把当前 _classFilter 反映到页签选中状态（程序化设置，不触发筛选）。</summary>
    private void SelectClassTab()
    {
        _rebuildingClassTabs = true;
        try
        {
            foreach (var child in ClassTabsPanel.Children.OfType<RadioButton>())
            {
                var tag = child.Tag as string ?? ClassTagAll;
                child.IsChecked = _classFilter is null
                    ? tag == ClassTagAll
                    : tag == (_classFilter.Length == 0 ? ClassTagNone : _classFilter);
            }
        }
        finally
        {
            _rebuildingClassTabs = false;
        }
        ClassMenuButton.Content = _classFilter is null ? "全部操作 ▾" : "本班操作 ▾";
    }

    private void ClassTab_Checked(object sender, RoutedEventArgs e)
    {
        if (_rebuildingClassTabs || !IsLoaded) return;
        if (sender is not RadioButton { Tag: string tag }) return;
        var next = tag == ClassTagAll ? null : tag == ClassTagNone ? "" : tag;
        if (next == _classFilter) return;
        _classFilter = next;
        _studentView.Refresh();
        _paperView.Refresh();
        UpdateListCount();
        if (_batchMode)
        {
            StudentList.SelectedItems.Clear();
            PaperList.SelectedItems.Clear();
            UpdateBatchHint();
        }
        if (DrawerPanel.Visibility == Visibility.Visible) RefreshDrawer();
        StatusText.Text = _classFilter is null
            ? $"已切换为全部班级：{_students.Count} 人 / {_papers.Count} 页。"
            : $"{CurrentClassLabel}：{_students.Count(r => InCurrentClass(r.ClassName))} 人 / "
              + $"{_papers.Count(p => InCurrentClass(EffectiveClassOf(p)))} 页。"
              + "「本班操作 ▾」里的判分、重切、导出只作用于这个班。";
    }

    /// <summary>「本班操作 ▾」：只对当前页签的班级执行，各班互不影响。</summary>
    private void ClassMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        var papers = PapersInCurrentClass();
        var people = _students.Count(r => InCurrentClass(r.ClassName));
        var label = CurrentClassLabel;
        var pending = papers.Where(p => p.Stage != StageGraded).ToList();

        var menu = MakeMenu(ClassMenuButton);
        var title = new MenuItem
        {
            Header = $"{label}：{people} 人 / {papers.Count} 页",
            IsEnabled = false,
            FontSize = 10.5,
        };
        title.SetResourceReference(ForegroundProperty, "Theme.TextMuted");
        menu.Items.Add(title);
        menu.Items.Add(new Separator());

        AddMenuItem(menu, $"AI 复阅{label}未判分…", async (_, _) => await RegradeClassAsync(pending, label),
            enabled: pending.Count > 0);
        AddMenuItem(menu, $"AI 复阅{label}全部…", async (_, _) => await RegradeClassAsync(papers, label, force: true),
            enabled: papers.Count > 0);
        AddMenuItem(menu, $"重新切割{label}…",
            async (_, _) => await RecutAsync(papers.ToList(), $"{label} 全部 {papers.Count} 页"),
            enabled: papers.Count > 0);
        AddMenuItem(menu, $"导出{label}成绩表…", (_, _) => ExportGrades(papers, label),
            enabled: papers.Count > 0);
        menu.Items.Add(new Separator());
        AddMenuItem(menu, $"删除{label}答卷…", (_, _) => DeleteClassPapers(papers, label),
            enabled: papers.Count > 0, danger: true);
        menu.IsOpen = true;
    }

    private async Task RegradeClassAsync(List<ReceivedPaper> papers, string label, bool force = false)
    {
        if (!CanGrade()) return;
        if (papers.Count == 0) { StatusText.Text = $"{label}没有需要判分的答卷。"; return; }
        if (force && MessageBox.Show(this,
                $"确定把{label}的全部 {papers.Count} 份答卷重新判一遍？\n\n已判过的分数会被覆盖（会重新消耗模型额度）。",
                "小考重阅", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (!await EnsureMarkingAllowedAsync()) return;
        await GradePapersAsync(papers, $"{label} · {(force ? "全部重阅" : "判分")}");
    }

    private void DeleteClassPapers(List<ReceivedPaper> papers, string label)
    {
        if (_session is null || papers.Count == 0) return;
        if (MessageBox.Show(this,
                $"删除{label}的全部 {papers.Count} 份答卷？\n\n这些学生的上传图片、切图与判分结果都会一并删除；"
                + "其他班级不受影响，删除后手机可以重新上传。",
                "小考线", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;

        foreach (var p in papers.ToList()) RemovePaperCore(_session, p);
        SmallExamStore.SaveSession(_session);
        _drawerStamp = "";
        if (!PapersInCurrentClass().Any() && _classFilter is not null)
            _classFilter = null;
        UpdateStatus();
        StatusText.Text = $"已删除{label}的 {papers.Count} 份答卷。";
    }

    // ==================== 批量删除 ====================

    private void BatchToggle_Click(object sender, RoutedEventArgs e) =>
        SetBatchMode(BatchToggle.IsChecked == true);

    private void BatchExit_Click(object sender, RoutedEventArgs e)
    {
        BatchToggle.IsChecked = false;
        SetBatchMode(false);
    }

    /// <summary>进入/退出批量模式：开启后两个列表都支持 Ctrl / Shift 多选。</summary>
    private void SetBatchMode(bool on)
    {
        _batchMode = on;
        if (BatchToggle.IsChecked != on) BatchToggle.IsChecked = on;
        BatchToggle.Content = on ? "批量选择中" : "批量选择";
        StudentList.SelectionMode = on ? SelectionMode.Extended : SelectionMode.Single;
        PaperList.SelectionMode = on ? SelectionMode.Extended : SelectionMode.Single;
        BatchBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on)
        {
            StudentList.SelectedItems.Clear();
            PaperList.SelectedItems.Clear();
        }
        UpdateBatchHint();
    }

    private void UpdateBatchHint()
    {
        if (BatchBar is null) return;
        if (!_batchMode)
        {
            BatchHint.Text = "";
            BatchDeleteButton.IsEnabled = false;
            return;
        }

        var people = StudentList.SelectedItems.Count;
        var pages = _showByImage
            ? PaperList.SelectedItems.Count
            : StudentList.SelectedItems.Cast<SmallExamStudentRow>().Sum(r => r.Pages.Count);
        BatchHint.Text = _showByImage
            ? $"已选 {pages} 页：Ctrl 多选 / Shift 连选，点「删除选中」一次删除。"
            : $"已选 {people} 人 · {pages} 页：Ctrl 多选 / Shift 连选；删除会移除该生本场全部页。";
        BatchDeleteButton.Content = _showByImage
            ? $"删除选中（{pages} 页）"
            : $"删除选中（{people} 人）";
        BatchDeleteButton.IsEnabled = pages > 0;
    }

    private void BatchSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_showByImage)
        {
            PaperList.SelectedItems.Clear();
            foreach (var item in PaperList.Items) PaperList.SelectedItems.Add(item);
        }
        else
        {
            StudentList.SelectedItems.Clear();
            foreach (var item in StudentList.Items) StudentList.SelectedItems.Add(item);
        }
        UpdateBatchHint();
    }

    private void BatchClear_Click(object sender, RoutedEventArgs e)
    {
        StudentList.SelectedItems.Clear();
        PaperList.SelectedItems.Clear();
        UpdateBatchHint();
    }

    private void BatchDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!_batchMode || _session is null) return;

        if (_showByImage)
        {
            var pages = PaperList.SelectedItems.Cast<ReceivedPaper>().ToList();
            if (pages.Count == 0) { StatusText.Text = "还没有选中要删除的答卷页。"; return; }
            if (MessageBox.Show(this,
                    $"删除选中的 {pages.Count} 页答卷？\n\n只删除这些页的上传原图、切图与判分结果；"
                    + "同一学生的其他页、其他学生和班级名册都不受影响。",
                    "批量删除", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            DeletePapersCore(pages);
            StatusText.Text = $"已批量删除 {pages.Count} 页答卷。";
            return;
        }

        var rows = StudentList.SelectedItems.Cast<SmallExamStudentRow>().ToList();
        var papers = rows.SelectMany(r => r.Pages).Distinct().ToList();
        if (papers.Count == 0) { StatusText.Text = "还没有选中要删除的学生。"; return; }
        if (MessageBox.Show(this,
                $"删除选中的 {rows.Count} 名学生（共 {papers.Count} 页）？\n\n"
                + "会删除他们在本场的上传原图、切图与判分结果，并从本场列表中移除。\n"
                + "只影响本场答卷，班级名册不受影响；删除后手机可以重新上传。",
                "批量删除", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;

        DeletePapersCore(papers);
        StatusText.Text = $"已批量删除 {rows.Count} 名学生（{papers.Count} 页）。";
    }

    /// <summary>批量删除的公共部分：删文件、落盘、刷新列表与页签。</summary>
    private void DeletePapersCore(IEnumerable<ReceivedPaper> papers)
    {
        if (_session is null) return;
        foreach (var p in papers.ToList())
        {
            if (!_session.Papers.Contains(p)) continue;
            RemovePaperCore(_session, p);
        }
        SmallExamStore.SaveSession(_session);
        _drawerStamp = "";
        if (_classFilter is not null && !PapersInCurrentClass().Any()) _classFilter = null;
        UpdateStatus();
        UpdateBatchHint();
    }

    /// <summary>清空本场全部答卷（保留切割方案、考试信息与班级名册；首次试用后清理实验数据用）。</summary>
    private void ClearSessionPapers_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || _session.Papers.Count == 0) return;
        var count = _session.Papers.Count;
        var people = _students.Count;
        if (MessageBox.Show(this,
                $"清空本场「{_session.Name}」的全部 {count} 页答卷（{people} 人）？\n\n"
                + "上传原图、切图与判分结果都会删除，且不可恢复；切割方案、考试信息和班级名册会保留。\n"
                + "如果只想删一部分，请用「批量选择」。",
                "清空本场答卷", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;

        DeletePapersCore(_session.Papers.ToList());
        StatusText.Text = $"已清空本场答卷（{count} 页）。切割方案与班级名册保留。";
    }

    private void UpdateHeader()
    {
        if (_session is null)
        {
            HeaderTitle.Text = "未选择场次";
            HeaderSub.Text = "新建或选择一个场次开始；也可以先用「新建场次」建一场。";
            SessionMeta.Text = "未填考试信息";
            SessionCountText.Text = "未收答卷";
            return;
        }
        HeaderTitle.Text = _session.Name;
        var meta = _session.MetaText;
        var plan = _session.Plan;
        var shared = _session.SharedFromId.Length > 0
            ? $" · 共享自 {(_session.SharedFromName.Length > 0 ? _session.SharedFromName : "同事")}"
            : "";
        HeaderSub.Text = (meta.Length > 0 ? meta : "未填考试信息")
            + (plan.IsReady ? $" · {plan.PageCount} 页 / {plan.AllQuestions.Count()} 题" : " · 尚未制作切割方案")
            + shared;
        SessionMeta.Text = (meta.Length > 0 ? meta : "未填考试信息 —— 点右上「考试信息」补全") + shared;
        var rep = SmallExamRoster.Check(_session);
        var students = _students.Count;
        SessionCountText.Text = rep.Expected > 0
            ? $"{rep.Received} / {rep.Expected} 人已交"
            : $"{students} 人已交 · {_session.Papers.Count} 页";
    }

    /// <summary>
    /// 「考试信息」卡里的一行摘要：把一场考试最容易搞混的三件事放在一起——
    /// 拍照张数（= 切割页数）、题目数、答案套用情况，以及班级/人数。
    /// </summary>
    private void RefreshExamInfoSummary()
    {
        if (ExamInfoSummary is null) return;   // 初始化早期可能还没挂上
        if (_session is null)
        {
            ExamInfoSummary.Text = "先新建或选择一个场次；名称、年级、科目、学期、班级与试卷结构都会记在这一场里。";
            PageCountText.Text = "0";
            PageMinusButton.IsEnabled = false;
            PagePlusButton.IsEnabled = false;
            return;
        }

        var s = _session;
        var plan = s.Plan;
        var questions = plan.AllQuestions.ToList();
        var answered = questions.Count(q => q.Answer.Trim().Length > 0 || q.RubricId.Trim().Length > 0);
        var keyItems = plan.Rubrics.SelectMany(r => r.Items).Count(i => i.Label.Trim().Length > 0);
        var people = s.AllStudents.Count;

        PageCountText.Text = plan.PageCount.ToString();
        PageMinusButton.IsEnabled = plan.PageCount > 0;
        PagePlusButton.IsEnabled = plan.PageCount < MaxPlanPages;

        var pageText = plan.PageCount == 0
            ? "还没有拍页（点右侧 + 增加）"
            : $"每生拍 {plan.PageCount} 张（= 切割 {plan.PageCount} 页）";
        var questionText = questions.Count == 0
            ? "0 题"
            : $"{questions.Count} 题 · 答案已套用 {answered}/{questions.Count}"
              + (keyItems > 0 ? $" · 参考答案 {keyItems} 条" : " · 还没有参考答案");
        var classText = s.Classes.Count == 0
            ? "未选班级"
            : $"{s.Classes.Count} 个班 / {people} 人";

        ExamInfoSummary.Text = $"试卷：{pageText} · {questionText}    |    名册：{classText}";
    }

    /// <summary>页数上限：防止误连点把方案撑出几十页（正常小考不会超过 20 页）。</summary>
    private const int MaxPlanPages = 20;

    /// <summary>「＋」：每生多拍一张（= 多切一页）。底图与题目仍到「切割方案」里设置。</summary>
    private void PagePlus_Click(object sender, RoutedEventArgs e)
    {
        var session = _session;
        if (session is null) { StatusText.Text = "请先新建或选择一个场次。"; return; }
        var plan = session.Plan;
        plan.NormalizePages();
        if (plan.Pages.Count >= MaxPlanPages)
        {
            StatusText.Text = $"最多 {MaxPlanPages} 页；确实更多请分两场。";
            return;
        }

        plan.Pages.Add(new ExamPage { Index = plan.Pages.Count + 1, Name = "" });
        plan.Renumber();
        SmallExamStore.SaveSession(session);
        RefreshQr();           // 二维码里的张数限制跟着变
        UpdateStatus();
        StatusText.Text = $"已设为每生拍 {plan.PageCount} 张（= 切割 {plan.PageCount} 页）。"
                          + $"请到「切割方案」给第 {plan.PageCount} 页选底图并框题。"
                          + (session.Papers.Count > 0 ? " 已收答卷仍按旧页数切，改完请「更多 ▾ → 重新切割试卷」。" : "");
    }

    /// <summary>「−」：少拍一张（删除最后一页）。该页已有底图/题目时先确认。</summary>
    private void PageMinus_Click(object sender, RoutedEventArgs e)
    {
        var session = _session;
        if (session is null) { StatusText.Text = "请先新建或选择一个场次。"; return; }
        var plan = session.Plan;
        plan.NormalizePages();
        if (plan.Pages.Count == 0) { StatusText.Text = "当前还没有拍照页。"; return; }

        var last = plan.Pages[^1];
        var hasContent = last.Questions.Count > 0 || last.TemplateImage.Trim().Length > 0;
        if (hasContent &&
            MessageBox.Show(this,
                $"删除第 {last.Index} 页？\n该页的底图与 {last.Questions.Count} 道题会一并删除（不影响其他页）。",
                "拍照张数", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        plan.Pages.RemoveAt(plan.Pages.Count - 1);
        plan.Renumber();
        SmallExamStore.SaveSession(session);
        RefreshQr();
        UpdateStatus();
        StatusText.Text = plan.PageCount == 0
            ? "已设为 0 张：还没有切割方案，手机扫码暂不限张数。"
            : $"已改为每生拍 {plan.PageCount} 张（= 切割 {plan.PageCount} 页）。"
              + (session.Papers.Count > 0 ? " 已收答卷请「重新切割试卷」后再判分。" : "");
    }

    /// <summary>「答案…」：直接维护本卷参考答案/评分标准（可粘贴或导入命题 Word），关闭后可按题号套到题目。</summary>
    private void AnswerKeyButton_Click(object sender, RoutedEventArgs e)
    {
        var session = _session;
        if (session is null) { StatusText.Text = "请先新建或选择一个场次。"; return; }

        // 本卷还没有任何参考答案时先建一条空的，否则编辑窗口里没有可编辑对象（容易以为坏了）。
        if (session.Plan.Rubrics.Count == 0)
        {
            session.Plan.Rubrics.Add(new MarkingRubric
            {
                Name = "本卷参考答案",
                Requirements = RubricFormat.DefaultRequirements,
            });
            SmallExamStore.SaveSession(session);
        }

        new RubricWindow(this, session.Plan.Rubrics,
            () => SmallExamStore.SaveSession(session), "本卷答案与评分标准").ShowDialog();
        SmallExamStore.SaveSession(session);

        var keyItems = session.Plan.Rubrics.SelectMany(r => r.Items).Count(i => i.Label.Trim().Length > 0);
        var questions = session.Plan.AllQuestions.ToList();
        if (keyItems == 0 || questions.Count == 0)
        {
            UpdateStatus();
            StatusText.Text = keyItems == 0
                ? "还没有答案条目：可在「答案…」里粘贴，或导入命题的 Word 参考答案（.docx）。"
                : "参考答案已保存；当前还没有题框，先到「切割方案」框题，之后可按题号套用。";
            return;
        }

        if (MessageBox.Show(this,
                $"参考答案已保存（{keyItems} 条）。\n\n要按题号把满分 / 答案 / 评分标准套用到本卷 {questions.Count} 道题吗？\n（会更新题目里已有的满分与答案）",
                "答案与评分标准", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            UpdateStatus();
            return;
        }

        var ok = ApplyAnswerKeyToQuestions(session.Plan);
        SmallExamStore.SaveSession(session);
        UpdateStatus();
        if (ok == 0)
        {
            StatusText.Text = "没有匹配上：请确认题框的题号与参考答案的题号数字一致（如 18 与 18(1) 视为不同）。";
            return;
        }
        var bad = session.Plan.AllQuestions
            .Where(q => QuestionKinds.IsAnswerKindMismatch(q.Kind, q.Answer))
            .Select(q => q.No)
            .ToList();
        StatusText.Text = $"已按参考答案更新 {ok} 题（满分 / 答案 / 评分标准）。"
                          + (bad.Count > 0
                              ? $" 注意：{string.Join("、", bad)} 题的参考答案只有一个选项字母，与题型不符（疑似串题），请核对后重新生成批改图。"
                              : "");
    }

    /// <summary>按题号把参考答案套到本卷所有题目（与「切割方案」里的「按参考答案补全」同一规则）。</summary>
    private static int ApplyAnswerKeyToQuestions(ExamPlan plan)
    {
        var items = plan.Rubrics.SelectMany(r => r.Items.Select(it => (Owner: r, Item: it))).ToList();
        var ok = 0;
        foreach (var q in plan.AllQuestions)
        {
            var key = DigitsOf(q.No);
            if (key.Length == 0) continue;
            // 同一题号在多套标准里都有时：优先题型一致、答案不像串题的，避免旧标准盖住新答案
            var hit = items
                .Where(x => DigitsOf(x.Item.Label) == key)
                .OrderBy(x => x.Item.Kind == q.Kind ? 0 : 1)
                .ThenBy(x => QuestionKinds.IsAnswerKindMismatch(q.Kind, x.Item.Points) ? 1 : 0)
                .FirstOrDefault();
            if (hit.Item is null) continue;
            if (hit.Item.Max > 0) q.MaxScore = hit.Item.Max;
            if (hit.Item.Kind.Length > 0 && QuestionKinds.All.Contains(hit.Item.Kind)) q.Kind = hit.Item.Kind;
            if (hit.Item.Points.Trim().Length > 0) q.Answer = hit.Item.Points.Trim();
            q.RubricId = hit.Owner.Id;
            ok++;
        }
        return ok;
    }

    private static string DigitsOf(string s) => new((s ?? "").Where(char.IsDigit).ToArray());


    /// <summary>本场“有效答卷”：同一位学生被重拍成两摞时，每页只保留最新那份（按 Seq）。</summary>
    private List<ReceivedPaper> EffectivePapers()
    {
        var s = _session;
        if (s is null) return [];
        return s.Papers
            .GroupBy(p => SmallExamStudentRow.KeyOf(s, p))
            .SelectMany(g => SmallExamStudentRow.DedupeByPage(g))
            .ToList();
    }

    private void UpdateStats()
    {
        var rep = _session is null ? null : SmallExamRoster.Check(_session);
        var expected = rep?.Expected ?? 0;
        var receivedStudents = _students.Count;
        var effective = EffectivePapers();
        var pages = effective.Count;
        var planPages = _session?.Plan.PageCount ?? 0;
        var gradedPages = effective.Count(p => p.Stage == StageGraded);
        var gradedStudents = _students.Count(r => r.Pages.Count > 0 && r.Pages.All(p => p.Stage == StageGraded));
        var avg = AverageGradeSeconds();

        StatExpectedValue.Text = expected > 0 ? expected.ToString() : "—";
        StatExpectedNote.Text = expected > 0
            ? (planPages > 0 ? $"共 {expected * planPages} 页（每生 {planPages} 页）" : "尚未制作切割方案")
            : "未设名册（只统计已收）";
        StatExpectedBar.Value = expected > 0 ? 100 : 0;

        StatReceivedValue.Text = receivedStudents.ToString();
        var last = _session?.Papers.Select(p => p.ReceivedAt).DefaultIfEmpty(DateTime.MinValue).Max() ?? DateTime.MinValue;
        StatReceivedNote.Text = pages > 0 ? $"{pages} 页 · 最近 {last:HH:mm}" : "还没有收到";
        StatReceivedBar.Value = expected > 0
            ? Math.Min(100, receivedStudents * 100.0 / expected)
            : (pages > 0 ? 100 : 0);

        var missing = rep?.Missing.Count ?? 0;
        StatMissingValue.Text = expected > 0 ? missing.ToString() : "—";
        StatMissingNote.Text = expected > 0
            ? (rep!.Partial.Count > 0 ? $"其中 {rep.Partial.Count} 人缺页" : (missing > 0 ? "还没有交" : "都齐了"))
            : "未设名册（不做缺交核对）";
        StatMissingBar.Value = expected > 0 ? Math.Min(100, missing * 100.0 / expected) : 0;

        StatGradedValue.Text = gradedStudents.ToString();
        StatGradedNote.Text = gradedPages > 0
            ? $"{gradedPages} 页" + (avg > 0 ? $" · 平均 {avg:0.0} 秒 / 页" : "")
            : "还没有判分";
        StatGradedBar.Value = expected > 0
            ? Math.Min(100, gradedStudents * 100.0 / expected)
            : (pages > 0 ? Math.Min(100, gradedPages * 100.0 / pages) : 0);
    }

    private double AverageGradeSeconds()
    {
        var times = _session?.Papers.Where(p => p.GradeSeconds > 0).Select(p => p.GradeSeconds).ToList() ?? [];
        return times.Count > 0 ? times.Average() : 0;
    }

    /// <summary>底部动作条：收卷进度 + 已判页数 / 平均耗时 / 全部收齐后的预计总时长。</summary>
    private void UpdateFooter()
    {
        var rep = _session is null ? null : SmallExamRoster.Check(_session);
        var expected = rep?.Expected ?? 0;
        var received = _students.Count;
        var effective = EffectivePapers();
        var pages = effective.Count;
        var gradedPages = effective.Count(p => p.Stage == StageGraded);

        FooterCount.Text = expected > 0
            ? $"已收 {received} / {expected} 人（{pages} 页）"
            : $"已收 {received} 人（{pages} 页）";
        FooterBar.Value = expected > 0
            ? Math.Min(100, received * 100.0 / expected)
            : (pages > 0 ? 100 : 0);

        if (gradedPages == 0)
        {
            FooterGradeInfo.Text = "尚未判分";
            return;
        }
        var avg = AverageGradeSeconds();
        var text = $"已判 {gradedPages} 页";
        if (avg > 0) text += $" · 平均 {avg:0.0} 秒/页";

        var planPages = _session?.Plan.PageCount ?? 0;
        if (avg > 0 && expected > 0 && planPages > 0)
        {
            var minutes = avg * expected * planPages / 60.0;
            text += minutes >= 1
                ? $" · 全部收齐后预计阅卷 ≈ {minutes:0} 分钟"
                : $" · 全部收齐后预计阅卷 ≈ {minutes * 60:0} 秒";
        }
        FooterGradeInfo.Text = text;
    }

    private void UpdateListCount()
    {
        // 统计跟着当前班级页签走：切到某个班时只报这个班的人/页，避免和「全部」混在一起。
        var classStudents = _students.Where(r => InCurrentClass(r.ClassName)).ToList();
        var classPapers = _papers.Where(p => InCurrentClass(EffectiveClassOf(p))).ToList();
        var issuePeople = classStudents.Count(r => r.HasSnapIssue);
        var issuePages = classPapers.Count(p => p.LowSnapCount > 0);

        // 存疑从「有」变成「没有」：自动退出筛选，回到正常学生列表。
        // 若本来就是 0，老师仍可手动勾选，此时保留筛选并显示空状态说明。
        if (_onlySnapIssues && issuePeople == 0 && _lastSnapIssuePeople > 0)
        {
            _onlySnapIssues = false;
            if (OnlySnapToggle.IsChecked == true) OnlySnapToggle.IsChecked = false;
            _studentView.Refresh();
            _paperView.Refresh();
        }
        _lastSnapIssuePeople = issuePeople;

        SnapEmptyState.Visibility = _onlySnapIssues && issuePeople == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (issuePeople > 0)
        {
            OnlySnapToggle.Content = $"⚠ 只看存疑  {issuePeople} 人 / {issuePages} 页";
            OnlySnapToggle.Tag = "hot";
            OnlySnapToggle.ToolTip = $"只显示有题框置信度偏低的答卷（{issuePeople} 人 / {issuePages} 页）；进入后可逐题确认或微调";
        }
        else
        {
            OnlySnapToggle.Content = "✓ 没有存疑切题";
            OnlySnapToggle.Tag = "zero";
            OnlySnapToggle.ToolTip = "当前班级所有题框置信度都正常；点一下可查看空列表说明";
        }

        if (_onlySnapIssues)
        {
            ListCountText.Text = $"只看存疑：{issuePeople} 人 · {issuePages} 页";
            return;
        }
        ListCountText.Text = _classFilter is not null
            ? $"{CurrentClassLabel}：{classStudents.Count} 人 · {classPapers.Count} 页"
            : _showByImage
                ? $"{_papers.Count} 页"
                : $"{_students.Count} 人 · {_papers.Count} 页";
    }

    private bool _showByImage;
    /// <summary>「只看存疑题」：只显示有题框置信度偏低的答卷。</summary>
    private bool _onlySnapIssues;
    /// <summary>上一次统计到的存疑人数：用于判断「刚修完最后一条」并自动退出筛选。</summary>
    private int _lastSnapIssuePeople;

    private bool StudentSnapFilter(object o) =>
        o is SmallExamStudentRow r
        && InCurrentClass(r.ClassName)
        && (!_onlySnapIssues || r.HasSnapIssue);

    private bool PaperSnapFilter(object o) =>
        o is ReceivedPaper p
        && InCurrentClass(EffectiveClassOf(p))
        && (!_onlySnapIssues || p.LowSnapCount > 0);

    private void OnlySnap_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || StudentList is null) return;
        _onlySnapIssues = OnlySnapToggle.IsChecked == true;
        if (_onlySnapIssues)
        {
            // 筛选后直接展开存疑学生的逐页明细，省得老师再点开找。
            foreach (var row in _students.Where(r => r.HasSnapIssue)) row.IsExpanded = true;
        }
        _studentView.Refresh();
        _paperView.Refresh();
        UpdateListCount();
    }

    private void SnapEmptyBack_Click(object sender, RoutedEventArgs e)
    {
        OnlySnapToggle.IsChecked = false;
    }

    private void ViewMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || StudentList is null) return;
        _showByImage = ByImageRadio.IsChecked == true;
        ApplyViewMode();
        UpdateSortArrows();
        UpdateListCount();
        if (_batchMode)
        {
            StudentList.SelectedItems.Clear();
            PaperList.SelectedItems.Clear();
            UpdateBatchHint();
        }
    }

    private void ApplyViewMode()
    {
        StudentList.Visibility = _showByImage ? Visibility.Collapsed : Visibility.Visible;
        PaperList.Visibility = _showByImage ? Visibility.Visible : Visibility.Collapsed;
        StudentHeader.Visibility = _showByImage ? Visibility.Collapsed : Visibility.Visible;
        PaperHeader.Visibility = _showByImage ? Visibility.Visible : Visibility.Collapsed;
    }

    // ==================== 排序 / 展开 / 行菜单 ====================

    private void SortHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string key) return;
        if (_showByImage)
        {
            if (_paperSortKey == key) _paperSortDir = -_paperSortDir;
            else { _paperSortKey = key; _paperSortDir = 1; }
            _paperView.CustomSort = new SmallExamPaperComparer(_paperSortKey, _paperSortDir);
        }
        else
        {
            if (_studentSortKey == key) _studentSortDir = -_studentSortDir;
            else { _studentSortKey = key; _studentSortDir = 1; }
            _studentView.CustomSort = new SmallExamStudentComparer(_studentSortKey, _studentSortDir);
        }
        UpdateSortArrows();
    }

    private void UpdateSortArrows()
    {
        foreach (var a in _studentArrows.Values) a.Text = "";
        foreach (var a in _paperArrows.Values) a.Text = "";
        var map = _showByImage ? _paperArrows : _studentArrows;
        var key = _showByImage ? _paperSortKey : _studentSortKey;
        var dir = _showByImage ? _paperSortDir : _studentSortDir;
        if (map.TryGetValue(key, out var arrow))
            arrow.Text = dir > 0 ? "\uE70E" : "\uE70D";   // ChevronUp / ChevronDown
    }

    private void ExpandRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SmallExamStudentRow row) return;
        row.IsExpanded = !row.IsExpanded;
    }

    private void StudentList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_batchMode) return;   // 批量选择时双击只是多选，不弹详情
        if (StudentList.SelectedItem is SmallExamStudentRow row) OpenDrawer(row);
    }

    private void PaperList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_batchMode) return;
        if (PaperList.SelectedItem is ReceivedPaper p) OpenDrawerForPaper(p);
    }

    private void DetailOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is SmallExamStudentRow row)
            OpenDrawer(row, tab: "detail");
    }

    private void PaperDetailOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ReceivedPaper p)
            OpenDrawerForPaper(p, tab: "detail");
    }

    private void RowMenu_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SmallExamStudentRow row) return;
        ShowStudentRowMenu(sender as UIElement, row);
    }

    /// <summary>在整行上点右键：与学生行尾 ⋯ 相同的菜单（菜单出现在鼠标位置）。</summary>
    private void StudentRow_RightClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SmallExamStudentRow row) return;
        e.Handled = true;
        StudentList.SelectedItem = row;
        ShowStudentRowMenu(sender as UIElement, row, atMouse: true);
    }

    private void ShowStudentRowMenu(UIElement? target, SmallExamStudentRow row, bool atMouse = false)
    {
        var menu = MakeMenu(target, atMouse);
        if (row.NeedsStudentConfirm)
            AddMenuItem(menu, "⚠ 确认考生信息（待确认）…", (_, _) => ConfirmStudent(row));
        else
            AddMenuItem(menu, "选择正确考生…", (_, _) => ConfirmStudent(row));
        AddMenuItem(menu,
            _session?.InfoMode == "auto" ? "重新识别第1页考生信息…" : "识别第1页考生信息（调用模型）…",
            async (_, _) => await RecognizeStudentInfoAsync(row));
        AddMenuItem(menu, "查看详情", (_, _) => OpenDrawer(row));
        AddMenuItem(menu, row.IsExpanded ? "收起逐页" : "展开逐页", (_, _) => row.IsExpanded = !row.IsExpanded);
        AddMenuItem(menu, "查看切图（大图）…", (_, _) => ShowCropsForStudent(row));
        var snapPages = row.Pages.OrderBy(p => p.PageNo).ToList();
        if (snapPages.Count <= 1)
        {
            var only = snapPages.FirstOrDefault();
            if (only is not null)
                AddMenuItem(menu, $"确认/微调题框（第{only.PageNo}页）…", (_, _) => OpenSnapReview(only, null));
        }
        else
        {
            // 一个学生有多页时，按页列出子菜单，存疑页带上数量标记，避免只默认打开第 1 页。
            var pageRoot = new MenuItem { Header = $"确认/微调题框…（共 {snapPages.Count} 页）" };
            foreach (var p in snapPages)
            {
                var page = p;
                var mi = new MenuItem
                {
                    Header = page.LowSnapCount > 0
                        ? $"第{page.PageNo}页 · {page.LowSnapCount} 处存疑"
                        : $"第{page.PageNo}页",
                };
                mi.Click += (_, _) => OpenSnapReview(page, null);
                pageRoot.Items.Add(mi);
            }
            menu.Items.Add(pageRoot);
        }
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "人工复阅该生…", (_, _) => OpenManualReviewForStudent(row));
        AddMenuItem(menu, "AI 复阅该生全部页…", async (_, _) => await RegradeStudentAsync(row));
        AddMenuItem(menu, "查看原图", (_, _) => OpenDrawer(row, tab: "original"));
        AddMenuItem(menu, "查看无背景图", (_, _) => OpenDrawer(row, tab: "nobg"));
        AddMenuItem(menu, "重新切割该生全部页…",
            async (_, _) => await RecutAsync(row.Pages.ToList(), $"{row.DisplayName} 全部 {row.Pages.Count} 页"));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "删除该学生全部页…", (_, _) => DeleteStudentWithConfirm(row), danger: true);
        menu.IsOpen = true;
    }

    // ==================== 考生信息（考试信息区） ====================

    private void StudentConfirm_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is SmallExamStudentRow row)
            ConfirmStudent(row);
    }

    /// <summary>打开名册选择器，把这一行的全部页统一改成选中的考生（不重拍、不重切）。</summary>
    private void ConfirmStudent(SmallExamStudentRow row)
    {
        if (_session is null) return;
        var dlg = new StudentPickWindow(_session, row) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Picked is null) return;

        var picked = dlg.Picked;
        var cls = dlg.PickedClass;
        foreach (var p in row.Pages)
        {
            p.StudentNo = picked.No;
            p.StudentName = picked.Name;
            if (cls is not null)
            {
                p.ClassId = cls.ClassId;
                p.ClassName = cls.Name;
            }
            // 改判后同步「一摞」的身份：否则这摞的旧 StackId 还指向原学生，
            // 两边都有卷时会并成一行、把原学号从列表里挤掉。
            if (p.StackId.IndexOf('|') >= 0)
                p.StackId = $"{p.ClassId}|{picked.No}|{picked.Name}";
            p.InfoConfidence = 1;
            p.InfoNote = "已人工确认";
        }
        SmallExamStore.SaveSession(_session);
        UpdateStatus(keepStatusText: true);
        StatusText.Text = $"已把 {row.Pages.Count} 页改为「{picked}」"
            + (cls is null ? "。" : $"（{cls.Name}）。")
            + "如需按新身份重判，请用「AI 复阅该生全部页」。";
    }

    /// <summary>手动重读第 1 页的考试信息区（改了信息区框选、或上次模型失败时用）。</summary>
    private async Task RecognizeStudentInfoAsync(SmallExamStudentRow row)
    {
        if (_session is null) return;
        var page1 = row.Pages.FirstOrDefault(p => p.PageNo == 1);
        if (page1 is null)
        {
            StatusText.Text = "这一行没有第 1 页，无法识别考生信息。";
            return;
        }

        var (endpoint, model) = MarkingLlm();
        SetBusy(true);
        try
        {
            page1.InfoConfidence = 0;
            StatusText.Text = "正在识别第 1 页的班级/学号/姓名…";
            // 还没切过（没有校正图）时先只做配准：否则考试信息区会按原图裁，位置对不上。
            var alignedPath = SmallExamStore.AlignedPath(_session.Id, page1.Seq);
            if (!File.Exists(alignedPath))
            {
                try { await Task.Run(() => SmallExamProcessor.AlignInfoPage(_session, page1)); }
                catch { /* 配准失败就按原图识别 */ }
            }
            var note = await SmallExamInfoReader.ReadAsync(_session, page1, endpoint, model, CancellationToken.None);
            SmallExamServer.LogUi($"[UI] 手动识别考生信息 #{page1.Seq} → {note}");
            SmallExamStore.SaveSession(_session);
            UpdateStatus(keepStatusText: true);
            StatusText.Text = note;
        }
        catch (Exception ex)
        {
            StatusText.Text = "识别失败：" + ex.Message;
        }
        finally { SetBusy(false); }
    }

    /// <summary>判分/识别共用的端点与模型（与「开始判分」保持同一套配置）。</summary>
    private static (LlmEndpoint? Endpoint, string Model) MarkingLlm()
    {
        var endpoint = AppSettings.LlmEndpoints.FirstOrDefault(x => x.Id == AppSettings.LlmMarkingEndpointId);
        var model = (endpoint?.Model ?? "").Trim();
        if (model.Length == 0) model = AppSettings.LlmMarkingModel.Trim();
        return (endpoint, model);
    }

    private void PaperRowMenu_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ReceivedPaper p) return;
        ShowPaperRowMenu(sender as UIElement, p);
    }

    /// <summary>「按图片」视图里在整行上点右键。</summary>
    private void PaperRow_RightClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ReceivedPaper p) return;
        e.Handled = true;
        PaperList.SelectedItem = p;
        ShowPaperRowMenu(sender as UIElement, p, atMouse: true);
    }

    private void ShowPaperRowMenu(UIElement? target, ReceivedPaper p, bool atMouse = false)
    {
        var menu = MakeMenu(target, atMouse);
        AddMenuItem(menu, "查看详情", (_, _) => OpenDrawerForPaper(p));
        AddMenuItem(menu, "查看切图（大图）…", (_, _) => ShowCrops(p));
        AddMenuItem(menu, "确认/微调题框…", (_, _) => OpenSnapReview(p, null));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "人工复阅这一页…", (_, _) => OpenManualReviewForPaper(p));
        AddMenuItem(menu, "AI 复阅这一页…", async (_, _) => await RegradePaperAsync(p));
        AddMenuItem(menu, "查看原图", (_, _) => OpenDrawerForPaper(p, tab: "original"));
        AddMenuItem(menu, "查看无背景图", (_, _) => OpenDrawerForPaper(p, tab: "nobg"));
        AddMenuItem(menu, "重新切割这一页…",
            async (_, _) => await RecutAsync([p], $"{p.WhoText} {p.PageText}"));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "删除这一页…", (_, _) => DeletePaperWithConfirm(p), danger: true);
        menu.IsOpen = true;
    }

    /// <summary>「查看原图」：打开抽屉并定位到「原图」页。</summary>
    private void PageOriginal_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SmallExamPageItem item) return;
        OpenDrawerForPaper(item.Paper, tab: "original");
    }

    /// <summary>「无背景图」：打开抽屉并定位到电脑校正后的整页图。</summary>
    private void PageNoBg_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SmallExamPageItem item) return;
        OpenDrawerForPaper(item.Paper, tab: "nobg");
    }

    /// <summary>「重新切割」：重新配准并切这一页（重拍会自动切；失败或改过方案时手动重试）。</summary>
    private async void PageRecut_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SmallExamPageItem item) return;
        await RecutAsync([item.Paper], $"{item.Paper.WhoText} {item.Paper.PageText}");
    }

    private void PageRegrade_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SmallExamPageItem item) return;
        _ = RegradePaperAsync(item.Paper);
    }

    private void PageDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SmallExamPageItem item) return;
        DeletePaperWithConfirm(item.Paper);
    }

    // ==================== 人工复阅 ====================

    private void PageReview_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SmallExamPageItem item) return;
        OpenManualReviewForPaper(item.Paper);
    }

    /// <summary>抽屉「逐题明细」行尾的「改分」：直接定位到这道题。</summary>
    private void DetailReview_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SmallExamDetailItem item) return;
        if (item.Paper is null || _session is null) return;
        if (item.QuestionIndex < 0 || item.QuestionIndex >= item.Paper.QuestionGrades.Count) return;
        var qid = item.Paper.QuestionGrades[item.QuestionIndex].Qid;

        var row = _students.FirstOrDefault(r => r.Key == SmallExamStudentRow.KeyOf(_session, item.Paper));
        var pages = row?.Pages.ToList() ?? new List<ReceivedPaper> { item.Paper };
        OpenManualReview(pages, row is null ? item.Paper.WhoText : RowWho(row), item.Paper, qid);
    }

    private void DrawerReview_Click(object sender, RoutedEventArgs e)
    {
        if (DrawerRow is not { } row) return;
        OpenManualReview(row.Pages.ToList(), RowWho(row), DrawerPaper, null);
    }

    // ==================== 存疑题框确认 / 微调 ====================

    private void PageSnapReview_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SmallExamPageItem item) return;
        OpenSnapReview(item.Paper, null);
    }

    /// <summary>逐页「题框 x/y」徽章：任何页面都能点开逐题确认/微调。</summary>
    private void SnapBadge_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SmallExamPageItem item) return;
        e.Handled = true;
        OpenSnapReview(item.Paper, null);
    }

    /// <summary>抽屉逐题明细行尾的「微调」：打开窗口并定位到这道题。</summary>
    private void DetailSnapReview_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SmallExamDetailItem item) return;
        OpenSnapReview(item.Paper, item.Qid);
    }

    private void OpenSnapReview(ReceivedPaper? paper, string? qid)
    {
        if (_session is null || paper is null) return;
        try
        {
            // 把场次里所有存疑答卷交给窗口：老师可以一路「下一名存疑」改下去，不用反复开关窗口。
            var win = new SnapReviewWindow(_session, paper, qid, this, _papers);
            win.ShowDialog();

            // 窗口里可能改过题框/重切：回到主界面统一刷新一次（不再每次确认都刷）
            _drawerStamp = "";
            UpdateStatus();
            StatusText.Text = paper.LowSnapCount > 0
                ? $"{paper.WhoText} 第{paper.PageNo}页还有 {paper.LowSnapCount} 个题框存疑。"
                : $"{paper.WhoText} 第{paper.PageNo}页题框已全部确认。";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "题框确认与微调", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenManualReviewForStudent(SmallExamStudentRow row)
    {
        OpenManualReview(row.Pages.ToList(), RowWho(row), row.Pages.FirstOrDefault(), null);
    }

    private void OpenManualReviewForPaper(ReceivedPaper paper)
    {
        if (_session is null) return;
        var row = _students.FirstOrDefault(r => r.Key == SmallExamStudentRow.KeyOf(_session, paper));
        var pages = row?.Pages.ToList() ?? new List<ReceivedPaper> { paper };
        OpenManualReview(pages, row is null ? paper.WhoText : RowWho(row), paper, null);
    }

    /// <summary>复阅窗口标题用：班级 + 姓名（学号 x），与列表里的展示口径一致。</summary>
    private static string RowWho(SmallExamStudentRow row)
    {
        var who = row.StudentName.Length > 0
            ? (row.StudentNo.Length > 0 ? $"{row.StudentName}（学号 {row.StudentNo}）" : row.StudentName)
            : row.StudentNo;
        return row.ClassName.Length > 0 ? $"{row.ClassName} {who}" : who;
    }

    private void OpenManualReview(
        IReadOnlyList<ReceivedPaper> papers, string who, ReceivedPaper? startPaper, string? startQid)
    {
        if (_session is null || papers.Count == 0) return;
        new ManualReviewWindow(_session, papers, who, startPaper, startQid, this).ShowDialog();

        // 人工改分改了总分/逐题结果，回来后整个工作台与抽屉都要重算
        UpdateStatus();
        if (DrawerPanel.Visibility == Visibility.Visible)
        {
            _drawerStamp = "";
            RefreshDrawer();
        }
    }

    // ==================== 右侧抽屉 ====================

    private SmallExamStudentRow? DrawerRow =>
        _drawerKey is null ? null : _students.FirstOrDefault(r => r.Key == _drawerKey);

    private ReceivedPaper? DrawerPaper =>
        DrawerRow?.Pages.FirstOrDefault(p => p.PageNo == _drawerPageNo)
        ?? DrawerRow?.Pages.FirstOrDefault();

    private void OpenDrawer(SmallExamStudentRow row, int? pageNo = null, string? tab = null)
    {
        _drawerKey = row.Key;
        _drawerPageNo = pageNo
            ?? row.Pages.FirstOrDefault(p => p.Stage == StageGraded)?.PageNo
            ?? row.Pages.FirstOrDefault()?.PageNo
            ?? 1;
        if (tab is not null) _drawerTab = tab;
        _drawerStamp = "";
        DrawerPanel.Visibility = Visibility.Visible;
        ApplyDrawerTab();
        RefreshDrawer();
        StudentList.SelectedItem = row;
    }

    private void OpenDrawerForPaper(ReceivedPaper paper, string? tab = null)
    {
        if (_session is null) return;
        var row = _students.FirstOrDefault(r => r.Key == SmallExamStudentRow.KeyOf(_session, paper));
        if (row is null) return;
        OpenDrawer(row, paper.PageNo, tab);
    }

    private void CloseDrawer()
    {
        DrawerPanel.Visibility = Visibility.Collapsed;
        _drawerKey = null;
        _drawerStamp = "";
    }

    private void DrawerClose_Click(object sender, RoutedEventArgs e) => CloseDrawer();

    private void DrawerTab_Changed(object sender, RoutedEventArgs e)
    {
        // 初始化时 XAML 里的 IsChecked="True" 会先于下方控件创建触发，必须挡住
        if (!IsLoaded || DetailScroll is null) return;
        if (_loading) return;
        var tag = (sender as FrameworkElement)?.Tag as string;
        if (tag is not null) _drawerTab = tag;
        ApplyDrawerVisibility();
        // 只解码当前页签的图片：切到哪一页就建哪一页（大图/整页缩略图很贵）
        RefreshDrawer();
    }

    private void ApplyDrawerTab()
    {
        _loading = true;
        CropsTabRadio.IsChecked = _drawerTab == "crops";
        QuestionTabRadio.IsChecked = _drawerTab == "question";
        DetailTabRadio.IsChecked = _drawerTab == "detail";
        OriginalTabRadio.IsChecked = _drawerTab == "original";
        NoBgTabRadio.IsChecked = _drawerTab == "nobg";
        _loading = false;
        ApplyDrawerVisibility();
    }

    private void ApplyDrawerVisibility()
    {
        CropScroll.Visibility = _drawerTab == "crops" ? Visibility.Visible : Visibility.Collapsed;
        QuestionScroll.Visibility = _drawerTab == "question" ? Visibility.Visible : Visibility.Collapsed;
        DetailScroll.Visibility = _drawerTab == "detail" ? Visibility.Visible : Visibility.Collapsed;
        OriginalScroll.Visibility = _drawerTab == "original" ? Visibility.Visible : Visibility.Collapsed;
        NoBgScroll.Visibility = _drawerTab == "nobg" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DrawerPages_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (DrawerPages.SelectedItem is not SmallExamPageChip chip) return;
        if (chip.PageNo == _drawerPageNo) return;
        _drawerPageNo = chip.PageNo;
        _drawerStamp = "";
        RefreshDrawer();
    }

    private void RefreshDrawer()
    {
        var row = DrawerRow;
        if (row is null) { CloseDrawer(); return; }
        if (!row.Pages.Any(p => p.PageNo == _drawerPageNo))
            _drawerPageNo = row.Pages.FirstOrDefault()?.PageNo ?? 0;
        var paper = row.Pages.FirstOrDefault(p => p.PageNo == _drawerPageNo);

        var stamp = $"{row.Key}|{_drawerPageNo}|{paper?.Seq}|{paper?.Stage}|{paper?.Score}|{paper?.GradeSeconds:0.0}";
        // 重新切割会覆盖「无背景图」，把它也纳入指纹，抽屉打开时才能看到新结果
        if (paper is not null)
        {
            try
            {
                var ap = SmallExamStore.AlignedPath(_session!.Id, paper.Seq);
                if (File.Exists(ap)) stamp += "|" + File.GetLastWriteTimeUtc(ap).Ticks;
            }
            catch { /* 忽略 */ }
        }
        if (stamp == _drawerStamp && _drawerTab == _drawerTabDrawn) return;
        _drawerStamp = stamp;
        _drawerTabDrawn = _drawerTab;

        DrawerTitle.Text = row.DisplayName;
        DrawerMeta.Text = row.MetaLine;

        _loading = true;
        DrawerPages.ItemsSource = row.Chips;
        DrawerPages.SelectedItem = row.Chips.FirstOrDefault(c => c.PageNo == _drawerPageNo);
        _loading = false;

        var hasPaper = paper is not null;
        DrawerOriginalBtn.IsEnabled = hasPaper;
        DrawerNoBgBtn.IsEnabled = hasPaper;
        DrawerRecutBtn.IsEnabled = hasPaper;
        DrawerFolderBtn.IsEnabled = hasPaper;
        DrawerRegradeBtn.IsEnabled = hasPaper;
        DrawerRegradeStudentBtn.IsEnabled = row.Pages.Count > 0;
        DrawerDeletePageBtn.IsEnabled = hasPaper;
        DrawerDeleteStudentBtn.IsEnabled = row.Pages.Count > 0;

        // 只建当前页签：其余页签的图片（整页原图 1000px、几十张缩略图）等到切过去再解码，
        // 否则每次刷新抽屉都要同步解几十张图，关掉微调窗口回到主界面会明显卡一下。
        switch (_drawerTab)
        {
            case "crops": LoadCrops(paper); break;
            case "question": LoadByQuestion(); break;
            case "detail": BuildDetail(paper); break;
            case "original": LoadOriginal(paper); break;
            default: LoadAligned(paper); break;
        }
    }

    private void LoadCrops(ReceivedPaper? paper)
    {
        CropGrid.Children.Clear();
        var any = false;
        var page = paper is null ? null : _session?.Plan.PageAt(paper.PageNo);
        if (paper is not null && page is not null)
        {
            var i = 1;
            foreach (var q in page.Questions)
            {
                var no = q.No.Length > 0 ? q.No : i.ToString();
                var abs = SmallExamStore.ToAbsolute(_session!.Id,
                    SmallExamStore.CropRel(_session.Id, paper.Seq, no, q.Qid));
                var bmp = TryLoadImage(abs, 460);
                any = true;
                var question = q;
                // 与「按题号」一致：点切图不是只看大图，而是直接打开整页微调（可拖框、保存重切、换题/换人接着改）
                CropGrid.Children.Add(MakeCropTile(bmp, $"{no}题 · {q.MaxScore}分",
                    () => OpenSnapReview(paper, question.Qid)));
                i++;
            }
        }
        CropEmpty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        CropEmpty.Text = paper is null
            ? "这一页还没有上传。"
            : "还没有切图：请先「重新切割试卷」（左栏「设置与更多」里）。";
    }

    /// <summary>单个切图磁贴：点整张打开整页微调；没有切图（bmp 为 null）时也能点开补切这一题。</summary>
    private static Border MakeCropTile(BitmapSource? bmp, string caption, Action? onOpen)
    {
        var grid = new Grid();
        if (bmp is not null)
        {
            var img = new Image { Source = bmp, Stretch = Stretch.UniformToFill, Height = 84 };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            grid.Children.Add(img);
        }
        else
        {
            grid.Children.Add(new TextBlock
            {
                Text = "未切",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(0x7F, 0x8E, 0xA3)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        grid.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)),
            VerticalAlignment = VerticalAlignment.Bottom,
            Padding = new Thickness(4, 1, 4, 1),
            Child = new TextBlock { Text = caption, Foreground = Brushes.White, FontSize = 10 },
        });
        var tile = new Border
        {
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromRgb(0, 0, 0)),
            Margin = new Thickness(0, 0, 5, 5),
            Cursor = Cursors.Hand,
            ToolTip = bmp is null
                ? "这一题还没有切图；点开可在整页图上拖框后补切"
                : "点开整页微调：拖动题框、保存重切；也可在窗口里换题/换学生继续改",
            Child = grid,
        };
        if (onOpen is not null)
            tile.MouseLeftButtonUp += (_, _) => onOpen();
        return tile;
    }

    // ==================== 抽屉：按题号（跨学生） ====================

    /// <summary>当前页的题目（没有方案页时为空）。</summary>
    private List<ExamQuestion> DrawerQuestions =>
        _session?.Plan.PageAt(_drawerPageNo)?.Questions ?? [];

    private ExamQuestion? DrawerQuestion
    {
        get
        {
            var qs = DrawerQuestions;
            if (qs.Count == 0) return null;
            var hit = qs.FirstOrDefault(q => q.Qid == _drawerQid);
            if (hit is not null) return hit;
            _drawerQid = qs[0].Qid;
            return qs[0];
        }
    }

    /// <summary>当前页、当前题号在各学生身上的切图缩略图。</summary>
    private void LoadByQuestion()
    {
        // 只在「按题号」页签可见时解码缩略图：判分过程中抽屉会频繁刷新，避免无谓读盘
        if (_drawerTab != "question") return;

        QuestionChips.Children.Clear();
        QuestionChipsBottom.Children.Clear();
        QuestionGrid.Children.Clear();

        var page = _session?.Plan.PageAt(_drawerPageNo);
        var qs = page?.Questions ?? [];
        var q = DrawerQuestion;
        if (page is null || q is null)
        {
            QuestionEmpty.Visibility = Visibility.Visible;
            QuestionEmpty.Text = _session is null || page is null
                ? $"方案里没有第 {_drawerPageNo} 页。"
                : "这一页还没有框选题目。";
            QuestionBatchBtn.IsEnabled = false;
            QuestionEditBtn.IsEnabled = false;
            QuestionChipsBottomHint.Visibility = Visibility.Collapsed;
            return;
        }

        // 题号芯片（顶部 + 底部各一排，滚到底部也能直接换题）
        QuestionChipsBottomHint.Visibility = qs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        for (var i = 0; i < qs.Count; i++)
        {
            QuestionChips.Children.Add(MakeQuestionChip(qs[i], i, q));
            QuestionChipsBottom.Children.Add(MakeQuestionChip(qs[i], i, q));
        }

        // 学生缩略图（跟着班级页签走：看某班时只铺这个班的学生）
        var papers = new List<(SmallExamStudentRow Row, ReceivedPaper Paper)>();
        foreach (var row in _students.Where(r => InCurrentClass(r.ClassName))
                     .OrderBy(r => r.NoValue).ThenBy(r => r.DisplayName, StringComparer.CurrentCulture))
        {
            var paper = row.Pages.FirstOrDefault(p => p.PageNo == _drawerPageNo);
            if (paper is not null) papers.Add((row, paper));
        }

        var withCrops = 0;
        foreach (var (row, paper) in papers)
        {
            var abs = QuestionCropPath(paper, q);
            var thumb = TryLoadImage(abs, 260);
            if (thumb is not null) withCrops++;
            QuestionGrid.Children.Add(MakeQuestionTile(row, q, thumb));
        }

        QuestionEmpty.Visibility = papers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        QuestionEmpty.Text = $"第{_drawerPageNo}页还没有收到任何学生的答卷。";
        QuestionHint.Text = withCrops == 0 && papers.Count > 0
            ? "还没有切图：请先「重新切割这一页」，或打开微调直接改框后重切。"
            : $"第{_drawerPageNo}页 · {q.No} 题 · {papers.Count} 名学生（已切 {withCrops} 张）。点任意缩略图可改这一题的切割坐标。";
        QuestionBatchBtn.IsEnabled = papers.Count > 0;
        QuestionEditBtn.IsEnabled = papers.Count > 0;
    }

    private Button MakeQuestionChip(ExamQuestion item, int index, ExamQuestion current)
    {
        var selected = item.Qid == current.Qid;
        var chip = new Button
        {
            Content = item.No.Length > 0 ? item.No : (index + 1).ToString(),
            Style = (Style)FindResource("ActBtn"),
            FontSize = 11.5,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 4, 4),
            BorderThickness = new Thickness(0),
            Background = selected
                ? (Brush)FindResource("Theme.AccentStrong")
                : (Brush)FindResource("Theme.PanelDark"),
            Foreground = selected ? Brushes.White : (Brush)FindResource("Theme.TextSecondary"),
            ToolTip = $"{item.No} 题 · {item.MaxScore} 分",
        };
        chip.Click += (_, _) =>
        {
            if (_drawerQid == item.Qid) return;
            _drawerQid = item.Qid;
            _drawerStamp = "";   // 强制重建（题号切换本身不在指纹里）
            RefreshDrawer();
        };
        return chip;
    }

    private string QuestionCropPath(ReceivedPaper paper, ExamQuestion q)
    {
        if (_session is null) return "";
        var page = _session.Plan.PageAt(paper.PageNo);
        var index = page?.Questions.IndexOf(q) + 1 ?? 1;
        var no = q.No.Length > 0 ? q.No : Math.Max(1, index).ToString();
        var rel = SmallExamStore.CropRel(_session.Id, paper.Seq, no, q.Qid);
        return SmallExamStore.ToAbsolute(_session.Id, rel);
    }

    /// <summary>「按题号」里的一张学生缩略图：点一下就打开整页微调。</summary>
    private Border MakeQuestionTile(SmallExamStudentRow row, ExamQuestion q, BitmapSource? thumb)
    {
        var grid = new Grid { Height = 78 };
        if (thumb is not null)
        {
            var img = new Image
            {
                Source = thumb,
                Stretch = Stretch.Uniform,
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            grid.Children.Add(img);
        }
        else
        {
            grid.Children.Add(new TextBlock
            {
                Text = "未切",
                FontSize = 11,
                Foreground = (Brush)FindResource("Theme.TextMuted"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        grid.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)),
            VerticalAlignment = VerticalAlignment.Bottom,
            Padding = new Thickness(4, 1, 4, 1),
            Child = new TextBlock
            {
                Text = row.DisplayName,
                Foreground = Brushes.White,
                FontSize = 10,
                TextTrimming = TextTrimming.CharacterEllipsis,
            },
        });

        var tile = new Border
        {
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromRgb(0, 0, 0)),
            Margin = new Thickness(0, 0, 5, 5),
            Cursor = Cursors.Hand,
            ToolTip = $"{row.DisplayName} · {q.No} 题\n点击打开整页微调（可改框并重切）",
            Child = grid,
        };
        tile.MouseLeftButtonUp += (_, _) => OpenQuestionEditor(row.Key);
        return tile;
    }

    private void QuestionEdit_Click(object sender, RoutedEventArgs e)
        => OpenQuestionEditor(DrawerRow?.Key);

    private void QuestionBatch_Click(object sender, RoutedEventArgs e)
        => OpenQuestionEditor(DrawerRow?.Key);

    /// <summary>按题号打开「整页微调」窗口（可单生重切，也可批量平移/统一框）。</summary>
    private void OpenQuestionEditor(string? focusKey)
    {
        if (_session is null) return;
        var q = DrawerQuestion;
        if (q is null) { StatusText.Text = "这一页还没有题目框。"; return; }

        var win = new QuestionCropWindow(_session, _students.ToList(), _drawerPageNo, q, focusKey, this);
        win.ShowDialog();

        // 切图可能被改过：整个工作台和抽屉都要重算。
        // UpdateStatus 末尾已经会刷新抽屉，这里只把指纹清掉，避免连刷两遍（关窗后卡顿的主因）。
        _drawerStamp = "";
        UpdateStatus();
    }

    private void BuildDetail(ReceivedPaper? paper)
    {
        var items = new List<SmallExamDetailItem>();
        if (paper is not null)
        {
            if (_session is not null) SmallExamGrader.EnsureQuestionGrades(_session, paper);
            if (paper.QuestionGrades.Count > 0)
            {
                for (var i = 0; i < paper.QuestionGrades.Count; i++)
                {
                    var g = paper.QuestionGrades[i];
                    var snap = paper.QuestionSnaps.FirstOrDefault(s => s.No.Length > 0 && s.No == g.No);
                    items.Add(new SmallExamDetailItem
                    {
                        No = (g.No.Length > 0 ? g.No : (i + 1).ToString()) + " 题",
                        ScoreText = g.ScoreText,
                        Kind = g.Score is null ? "bad"
                             : g.Score >= g.MaxScore ? "ok"
                             : g.Score == 0 ? "bad" : "warn",
                        Comment = g.Comment,
                        Paper = paper,
                        Qid = g.Qid,
                        QuestionIndex = i,
                        Manual = g.Manual,
                        SnapText = snap is null ? "" : $"框 {snap.Confidence * 100:0}%",
                        SnapKind = snap is null ? "" : snap.Low ? "warn" : "ok",
                        SnapTip = snap?.Text ?? "",
                    });
                }
            }
            else if (paper.ItemsText.Length > 0 || paper.Reason.Length > 0)
            {
                // 老数据：ItemsText 形如「1 3/3 · 2 ?/4」，Reason 形如「1：…；2：…」
                var reasons = paper.Reason.Split('；', StringSplitOptions.RemoveEmptyEntries);
                foreach (var raw in paper.ItemsText.Split('·', StringSplitOptions.RemoveEmptyEntries))
                {
                    var token = raw.Trim();
                    if (token.Length == 0) continue;
                    var sp = token.LastIndexOf(' ');
                    var no = sp > 0 ? token[..sp].Trim() : token;
                    var score = sp > 0 ? token[(sp + 1)..].Trim() : "";
                    var comment = reasons.FirstOrDefault(r => r.TrimStart().StartsWith(no + "：", StringComparison.Ordinal))?.Trim() ?? "";
                    var kind = "warn";
                    if (score.Contains('?')) kind = "bad";
                    else
                    {
                        var slash = score.IndexOf('/');
                        if (slash > 0
                            && int.TryParse(score[..slash], out var got)
                            && int.TryParse(score[(slash + 1)..], out var mx))
                            kind = got >= mx ? "ok" : got == 0 ? "bad" : "warn";
                    }
                    items.Add(new SmallExamDetailItem { No = no + " 题", ScoreText = score, Kind = kind, Comment = comment });
                }
            }
        }

        DetailList.ItemsSource = items;
        DetailEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var page = paper is null ? null : _session?.Plan.PageAt(paper.PageNo);
        var max = page?.Questions.Sum(q => q.MaxScore) ?? 0;
        var scored = items.Count;
        var full = 0;
        var zero = 0;
        foreach (var it in items)
        {
            var slash = it.ScoreText.IndexOf('/');
            if (slash <= 0) continue;
            if (int.TryParse(it.ScoreText[..slash], out var got)
                && int.TryParse(it.ScoreText[(slash + 1)..], out var mx))
            {
                if (got >= mx) full++;
                if (got == 0) zero++;
            }
        }
        DrawerDetailSum.Text = paper is null
            ? "这一页还没有上传。"
            : $"第{paper.PageNo}页 · {scored} 题 / 得分 {paper.Score}/{max} · 满分 {full} 题 · 零分 {zero} 题";
    }

    private void LoadOriginal(ReceivedPaper? paper)
    {
        OriginalImage.Source = null;
        var bmp = paper is null
            ? null
            : TryLoadImage(SmallExamStore.ToAbsolute(_session!.Id, paper.ImageFile), 1000);
        OriginalImage.Source = bmp;
        OriginalEmpty.Visibility = bmp is null ? Visibility.Visible : Visibility.Collapsed;
        OriginalEmpty.Text = paper is null ? "这一页还没有上传。" : "原图文件缺失。";
    }

    /// <summary>「无背景图」：电脑去背景、拉正后真正用于切题的整页图。</summary>
    private void LoadAligned(ReceivedPaper? paper)
    {
        NoBgImage.Source = null;
        var path = paper is null || _session is null
            ? ""
            : SmallExamStore.AlignedPath(_session.Id, paper.Seq);
        var bmp = path.Length > 0 ? TryLoadImage(path, 1000) : null;
        NoBgImage.Source = bmp;
        NoBgEmpty.Visibility = bmp is null ? Visibility.Visible : Visibility.Collapsed;
        NoBgEmpty.Text = paper is null
            ? "这一页还没有上传。"
            : "还没有校正图：点「重新切割」后生成（旧数据需要重切一次）。";
    }

    /// <summary>按需解码图片（OnLoad + 限制宽度，避免大图占内存）；按 EXIF 方向显示，失败返回 null。</summary>
    private static BitmapSource? TryLoadImage(string path, int decodeWidth)
        => SmallExamImage.LoadOriented(path, decodeWidth);

    private void DrawerPrev_Click(object sender, RoutedEventArgs e) => MoveDrawer(-1);

    private void DrawerNext_Click(object sender, RoutedEventArgs e) => MoveDrawer(1);

    private void MoveDrawer(int delta)
    {
        var row = DrawerRow;
        if (row is null) return;
        var i = _students.IndexOf(row);
        var j = i + delta;
        if (j < 0 || j >= _students.Count) return;
        OpenDrawer(_students[j]);
        StudentList.ScrollIntoView(_students[j]);
    }

    private void DrawerOriginal_Click(object sender, RoutedEventArgs e)
    {
        _drawerTab = "original";
        ApplyDrawerTab();
    }

    /// <summary>点抽屉里的原图 → 单图查看器（滚轮缩放 / 拖动平移）。</summary>
    private void DrawerOriginalImage_Click(object sender, MouseButtonEventArgs e)
    {
        var paper = DrawerPaper;
        if (_session is null || paper is null) return;
        var abs = SmallExamStore.ToAbsolute(_session.Id, paper.ImageFile);
        var title = $"{(DrawerRow?.DisplayName ?? "")} · {paper.PageText} · 原图";
        new ImageZoomWindow(title, abs, this).ShowDialog();
    }

    /// <summary>抽屉里切到「无背景图」页。</summary>
    private void DrawerNoBg_Click(object sender, RoutedEventArgs e)
    {
        _drawerTab = "nobg";
        ApplyDrawerTab();
    }

    /// <summary>抽屉里重新切这一页。</summary>
    private void DrawerRecut_Click(object sender, RoutedEventArgs e)
    {
        var paper = DrawerPaper;
        if (paper is null) return;
        _ = RecutAsync([paper], $"{DrawerRow?.DisplayName} {paper.PageText}");
    }

    /// <summary>点抽屉里的「无背景图」→ 单图查看器（滚轮缩放 / 拖动平移）。</summary>
    private void DrawerNoBgImage_Click(object sender, MouseButtonEventArgs e)
    {
        var paper = DrawerPaper;
        if (_session is null || paper is null) return;
        var abs = SmallExamStore.AlignedPath(_session.Id, paper.Seq);
        if (!File.Exists(abs))
        {
            StatusText.Text = "还没有校正图：请先「重新切割」。";
            return;
        }
        var title = $"{(DrawerRow?.DisplayName ?? "")} · {paper.PageText} · 无背景图";
        new ImageZoomWindow(title, abs, this).ShowDialog();
    }

    private void DrawerFolder_Click(object sender, RoutedEventArgs e)
    {
        var paper = DrawerPaper;
        if (_session is null || paper is null) return;
        try
        {
            var abs = SmallExamStore.ToAbsolute(_session.Id, paper.ImageFile);
            var args = File.Exists(abs) ? $"/select,\"{abs}\"" : $"\"{SmallExamStore.SessionDir(_session.Id)}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch (Exception ex) { StatusText.Text = "打开文件夹失败：" + ex.Message; }
    }

    private void DrawerRegrade_Click(object sender, RoutedEventArgs e)
    {
        if (DrawerPaper is { } paper) _ = RegradePaperAsync(paper);
    }

    private void DrawerRegradeStudent_Click(object sender, RoutedEventArgs e)
    {
        if (DrawerRow is { } row) _ = RegradeStudentAsync(row);
    }

    private void DrawerDeletePage_Click(object sender, RoutedEventArgs e)
    {
        if (DrawerPaper is { } paper) DeletePaperWithConfirm(paper);
    }

    private void DrawerDeleteStudent_Click(object sender, RoutedEventArgs e)
    {
        if (DrawerRow is { } row) DeleteStudentWithConfirm(row);
    }

    // ==================== 环节清单 / 主按钮 / 更多菜单 ====================

    /// <summary>
    /// 环节清单：每项独立显示「已完成 / 待做」，不再假设一条固定流程。
    /// 拍照、切割、判分的顺序本来就可以打乱（例如先拍再补方案），所以只报状态、不指定"当前第几步"。
    /// </summary>
    private void UpdateChecklist()
    {
        if (_session is null)
        {
            SetChecklistRow(StepInfo, false, "考试信息", "先新建或选择一个场次");
            SetChecklistRow(StepPlan, false, "切割方案", "—");
            SetChecklistRow(StepReceive, false, "手机收卷", "—");
            SetChecklistRow(StepGrade, false, "判分", "—");
            SetChecklistRow(StepExport, false, "成绩归档", "—");
            StepHint.Text = "点任一环节直接进入，不必按顺序。";
            return;
        }

        var s = _session;
        var plan = s.Plan;
        var questionCount = plan.AllQuestions.Count();
        var answered = plan.AllQuestions.Count(q => q.Answer.Trim().Length > 0 || q.RubricId.Trim().Length > 0);
        var infoDone = s.MetaText.Length > 0;
        var planDone = plan.IsReady;
        var graded = s.Papers.Count(p => p.Stage == StageGraded);
        var pending = s.Papers.Count - graded;

        SetChecklistRow(StepInfo, infoDone, "考试信息",
            infoDone ? s.MetaText + (s.Classes.Count == 0 ? " · 未选班级（可选）" : "")
                     : "补全 年级 / 科目 / 学期 / 班级");
        SetChecklistRow(StepPlan, planDone, "切割方案",
            planDone ? $"{plan.PageCount} 页（每生 {plan.PageCount} 张） · {questionCount} 题 · 答案 {answered}/{questionCount}"
                     : "未设置页数与题目");
        SetChecklistRow(StepReceive, s.Papers.Count > 0, "手机收卷",
            s.Papers.Count > 0 ? $"已收 {_students.Count} 人 / {s.Papers.Count} 页" : "扫码上传");
        SetChecklistRow(StepGrade, s.Papers.Count > 0 && pending == 0, "判分",
            s.Papers.Count == 0 ? "等待答卷" : pending == 0 ? $"已判 {graded} 页" : $"待判 {pending} 页");
        SetChecklistRow(StepExport, false, "成绩归档", "导出成绩表 / 归档包");
        StepHint.Text = "点任一环节直接进入，不必按顺序。";
    }

    /// <summary>一行清单：✓/○ + 名称 + 一行说明。已完成用绿色，待做用次要色。</summary>
    private void SetChecklistRow(Button row, bool done, string label, string detail)
    {
        var title = new TextBlock
        {
            Text = $"{(done ? "✓" : "○")}  {label}",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = done ? Brushes.SeaGreen : (Brush)FindResource("Theme.TextSecondary"),
        };
        var sub = new TextBlock
        {
            Text = detail,
            FontSize = 10.5,
            Margin = new Thickness(16, 1, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("Theme.TextMuted"),
        };
        row.Content = new StackPanel { Children = { title, sub } };
        row.ToolTip = detail;
    }

    /// <summary>环节「考试信息」：展开/收起信息卡。</summary>
    private void StepInfo_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) { StatusText.Text = "请先新建或选择一个场次。"; return; }
        SetMetaPanel(MetaPanel.Visibility != Visibility.Visible);
    }

    /// <summary>环节「手机收卷」：展开扫码区（并收起信息卡，把高度让出来）。</summary>
    private void StepReceive_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) { StatusText.Text = "请先新建或选择一个场次。"; return; }
        SetMetaPanel(false);
        _scanToggled = true;
        ApplyScanPanel(true);
    }

    /// <summary>
    /// 「更多 ▾」：按「方案 / 判分 / 输出 / 设置」分组。
    /// 删除类操作不在这里——它们属于"某个学生/某一页"，请用行尾 ⋯ 或右键。
    /// </summary>
    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        var hasPapers = (_session?.Papers.Count ?? 0) > 0;
        var selected = SelectedPaper();
        var menu = MakeMenu(sender as UIElement ?? MoreButton);

        AddSection(menu, "方案");
        AddMenuItem(menu, "切割方案…", PlanButton_Click);
        AddMenuItem(menu, "重新切割试卷", ProcessButton_Click, enabled: hasPapers);

        AddSection(menu, "判分");
        AddMenuItem(menu, "阅卷直播…", (_, _) => ShowGradeLive()).ToolTip =
            "打开/收起「阅卷直播」小窗口：逐题点亮、激光扫描、最近完成的得分";
        AddMenuItem(menu, "AI 复阅这一份…", RegradeButton_Click, enabled: selected is not null).ToolTip =
            selected is null ? "先在列表里选一行" : null;
        AddMenuItem(menu, "AI 复阅全部…", RegradeAllButton_Click, enabled: hasPapers);

        AddSection(menu, "输出");
        AddMenuItem(menu, "导出成绩表…", ExportButton_Click, enabled: hasPapers);
        AddMenuItem(menu, "导出归档…", ExportArchiveButton_Click, enabled: hasPapers);
        // 答案长了会遮住学生笔迹：这里可以彻底隐藏，只保留每题得分
        var showAnswers = new MenuItem
        {
            // 不用 IsCheckable：默认勾选标记在深色菜单里几乎看不见，直接用文字标记
            Header = (AppSettings.AnnotateShowAnswers ? "✓  " : "○  ") + "批改图上印参考答案",
            ToolTip = "勾选：每题框旁印参考答案；取消：只印「题号 得分/满分」，答案不再遮住学生手写内容。"
                      + "切换后重新「生成批改图」生效。",
        };
        showAnswers.Click += (_, _) =>
        {
            AppSettings.AnnotateShowAnswers = !AppSettings.AnnotateShowAnswers;
            AppSettings.Save();
            StatusText.Text = (AppSettings.AnnotateShowAnswers
                                  ? "批改图将印参考答案" : "批改图只印每题得分，不再印参考答案")
                              + "；重新「生成批改图」后生效。";
        };
        menu.Items.Add(showAnswers);
        AddMenuItem(menu, "生成批改图…", AnnotateButton_Click, enabled: hasPapers).ToolTip =
            "在后台生成每题得分与参考答案标注图，完成后打开输出文件夹";
        AddMenuItem(menu, "查看批改图…", ViewAnnotateButton_Click, enabled: hasPapers);
        AddMenuItem(menu, "手机看批改图…", PhoneReview_Click, enabled: hasPapers);
        // 多端同步：判分完成后自动把本场成绩传到云端，手机/别的电脑才看得到
        var autoSync = new MenuItem
        {
            Header = (AppSettings.ScoreAutoUpload ? "✓  " : "○  ") + "判分后自动同步成绩到云端",
            ToolTip = "勾选：判分完成或人工改分后，自动把本场成绩传到云端，手机与别的电脑立即可见；"
                      + "取消：成绩只留在本机，需要时到「成绩上云与家长绑定…」手动上传。",
        };
        autoSync.Click += (_, _) =>
        {
            AppSettings.ScoreAutoUpload = !AppSettings.ScoreAutoUpload;
            AppSettings.Save();
            if (AppSettings.ScoreAutoUpload)
            {
                if (_session is { } s) ScoreAutoSync.NotifyChanged(s);
                StatusText.Text = "已开启自动同步：判分完成后会自动上传成绩，手机与别的电脑即可看到。";
            }
            else
            {
                StatusText.Text = "已关闭自动同步：成绩只留本机，手机/别的电脑看不到；"
                                  + "可到「成绩上云与家长绑定…」手动上传。";
            }
        };
        menu.Items.Add(autoSync);
        AddMenuItem(menu, "成绩上云与家长绑定…", ScoreCloudButton_Click, enabled: hasPapers);
        AddMenuItem(menu, "从云端导入成绩…", CloudImportButton_Click);
        AddMenuItem(menu, "成绩看板…", ScoreAnalysisButton_Click);

        AddSection(menu, "设置");
        AddMenuItem(menu, "班级与名册…", ClassRosterButton_Click);
        AddMenuItem(menu, "管理模型…", ManageModelButton_Click);

        menu.IsOpen = true;
    }

    private static ContextMenu MakeMenu(UIElement? target, bool atMouse = false)
    {
        var menu = new ContextMenu();
        if (atMouse)
        {
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        }
        else
        {
            menu.PlacementTarget = target;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        }
        menu.SetResourceReference(BackgroundProperty, "Theme.Panel");
        menu.SetResourceReference(ForegroundProperty, "Theme.TextPrimary");
        menu.SetResourceReference(BorderBrushProperty, "Theme.Border");
        return menu;
    }

    private static void AddSection(ContextMenu menu, string title)
    {
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        var item = new MenuItem { Header = title, IsEnabled = false, FontSize = 10.5 };
        item.SetResourceReference(ForegroundProperty, "Theme.TextMuted");
        menu.Items.Add(item);
    }

    private static MenuItem AddMenuItem(ContextMenu menu, string header, RoutedEventHandler handler,
        bool enabled = true, bool danger = false)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.SetResourceReference(ForegroundProperty, danger ? "Theme.CloseHover" : "Theme.TextPrimary");
        item.Click += handler;
        menu.Items.Add(item);
        return item;
    }

    /// <summary>显示/收起左侧扫码区（收起后宽度让给答卷列表）。</summary>
    private void ApplyScanPanel(bool show)
    {
        ScanPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ScanCollapsedBar.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        ScanColumn.Width = new GridLength(show ? 290 : 44);
    }

    /// <summary>窗口窄或已经判完时自动收起扫码区，把宽度让给答卷表。</summary>
    private void ApplyAutoScanPanel()
    {
        var paperCount = _session?.Papers.Count ?? 0;
        var graded = _session?.Papers.Count(p => p.Stage == StageGraded) ?? 0;
        var show = ActualWidth >= 1300 && !(paperCount > 0 && graded > 0);
        ApplyScanPanel(show);
    }

    private void ToggleScanButton_Click(object sender, RoutedEventArgs e)
    {
        _scanToggled = true;                     // 手动之后就听老师的，不再自动切换
        ApplyScanPanel(ScanPanel.Visibility != Visibility.Visible);
    }

    /// <summary>展开/收起「考试信息」（名称/年级/科目/学期/日期/班级/试卷结构）。</summary>
    private void ToggleMetaButton_Click(object sender, RoutedEventArgs e)
    {
        var show = MetaPanel.Visibility != Visibility.Visible;
        SetMetaPanel(show);
        if (!show && _session is not null) SmallExamStore.SaveSession(_session);
        if (show) GradeCombo.Focus();
    }

    // ==================== 后续阶段（P3–P5 占位） ====================

    private void PlanButton_Click(object sender, RoutedEventArgs e)
    {
        var session = _session;
        if (session is null) { StatusText.Text = "请先新建或选择一个场次。"; return; }
        // 页数一变就让 RefreshQr 跟着跑：二维码里的 pages 实时反映方案页数，手机扫码即受张数限制
        var win = new ExamPlanWindow(session, this, RefreshQr);
        var saved = win.ShowDialog() == true;
        // 方案在窗口内是就地修改的：无论是否点了「保存方案」，关闭后都刷新二维码，
        // 否则二维码里 pages 还是旧值(0)，手机端会一直不限制张数。
        RefreshQr();
        UpdateStatus();
        if (saved)
        {
            // 底图方向改过（转正了角度不对的照片）：已切的答卷必须按新方向重切，
            // 否则「无背景图」和题框会转不过来。
            if (win.FrameRotationChanged && session.Papers.Count > 0)
            {
                var all = session.Papers.ToList();
                StatusText.Text = $"方案已保存：底图方向已更新，正在按正确方向重切全部 {all.Count} 页…";
                _ = CutPapersAsync(all);
                return;
            }
            // 顺序不限：先拍照、后补方案时，方案一保存就把已收但还没切的答卷补切，
            // 体验与"先方案后拍照"一致，老师不必再手动点一次「重新切割试卷」。
            var pending = session.Papers.Where(p => p.Stage is "已接收" or "失败").ToList();
            if (pending.Count > 0)
            {
                StatusText.Text = $"方案已保存：{session.Plan.PageCount} 页，共 {session.Plan.AllQuestions.Count()} 题。正在切割已收的 {pending.Count} 页…";
                _ = CutPapersAsync(pending);
                return;
            }
        }
        StatusText.Text = saved
            ? $"切割方案已保存：{session.Plan.PageCount} 页，共 {session.Plan.AllQuestions.Count()} 题。请让手机重新扫码。"
            : "切割方案未保存（改动仅在本次窗口内）；二维码已按当前方案刷新，请让手机重新扫码。";
    }

    /// <summary>并发配准+切割指定答卷（4 路）；自动切割与手动「配准并切割」共用，内部串行化避免重叠。</summary>
    private async Task CutPapersAsync(IReadOnlyList<ReceivedPaper> papers)
    {
        var session = _session;
        if (session is null || papers.Count == 0) return;
        await _cutLock.WaitAsync();
        try
        {
            var total = papers.Count;
            var done = 0;
            var ok = 0;
            var fail = 0;
            using var gate = new SemaphoreSlim(4);
            var tasks = new List<Task>(total);
            foreach (var p in papers)
            {
                var paper = p;
                tasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        Dispatcher.Invoke(() => paper.Stage = "切割中");
                        await Task.Run(() => SmallExamProcessor.ProcessPaper(session, paper));
                        Dispatcher.Invoke(() => { paper.Stage = "已切割"; paper.Error = ""; });
                        Interlocked.Increment(ref ok);
                    }
                    catch (Exception ex)
                    {
                        Dispatcher.Invoke(() => { paper.Stage = "失败"; paper.Error = ex.Message; });
                        Interlocked.Increment(ref fail);
                    }
                    finally
                    {
                        gate.Release();
                        var d = Interlocked.Increment(ref done);
                        Dispatcher.Invoke(() => StatusText.Text = $"配准切割中… {d}/{total}（并行 4 路）");
                    }
                }));
            }
            await Task.WhenAll(tasks);
            // 切割会更新「已切割」状态、对齐方式与定位告警，落一次盘（内部有锁，重复写无副作用）
            SmallExamStore.SaveSession(session);

            // 第 1 页自动识别「考试信息区」：把姓名/学号补上，或标出与所选不一致的冲突。
            // 只在手机端选了「全自动识别（auto）」时才调用大模型——手动选人模式 0 token、不花钱。
            var infoPapers = session.InfoMode == "auto"
                ? papers.Where(SmallExamInfoReader.ShouldRead).ToList()
                : [];
            var infoPending = 0;
            if (infoPapers.Count > 0)
            {
                var (endpoint, model) = MarkingLlm();
                var infoDone = 0;
                using var infoGate = new SemaphoreSlim(4);
                var infoTasks = infoPapers.Select(async p =>
                {
                    await infoGate.WaitAsync();
                    try
                    {
                        try
                        {
                            await SmallExamInfoReader.ReadAsync(session, p, endpoint, model, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            p.InfoNote = "识别失败：" + ex.Message;
                        }
                        if (p.NeedsStudentConfirm) Interlocked.Increment(ref infoPending);
                    }
                    finally
                    {
                        infoGate.Release();
                        var d = Interlocked.Increment(ref infoDone);
                        Dispatcher.Invoke(() => StatusText.Text = $"识别考生信息… {d}/{infoPapers.Count}");
                    }
                }).ToList();
                await Task.WhenAll(infoTasks);
                SmallExamStore.SaveSession(session);
                // 列表里的「待确认」标记要立刻出现（重建一行也不丢展开状态）
                Dispatcher.Invoke(() => UpdateStatus(keepStatusText: true));
            }

            Dispatcher.Invoke(() =>
                StatusText.Text = $"切割完成：成功 {ok} 份，失败 {fail} 份。"
                    + (infoPapers.Count > 0 ? $"考生信息待确认 {infoPending} 份。" : "")
                    + "双击答卷行可核对切图。");
        }
        finally { _cutLock.Release(); }
    }

    /// <summary>手动重新切割指定答卷（一页或整生全部页），完成后刷新列表与抽屉。</summary>
    private async Task RecutAsync(IReadOnlyList<ReceivedPaper> papers, string what)
    {
        if (_session is null || papers.Count == 0) return;
        SetBusy(true);
        try
        {
            await CutPapersAsync(papers);
            _drawerStamp = "";
            UpdateStatus(keepStatusText: true);
            if (DrawerPanel.Visibility == Visibility.Visible) RefreshDrawer();
            var ok = papers.Count(p => p.Stage != "失败");
            StatusText.Text = ok == papers.Count
                ? $"已重新切割：{what}。"
                : $"重新切割完成 {ok}/{papers.Count}：{what}（失败的看「状态」列的原因）。";
        }
        finally { SetBusy(false); }
    }

    private async void ProcessButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || !_session.Plan.IsReady)
        {
            StatusText.Text = "请先制作切割方案。";
            return;
        }
        if (_session.Papers.Count == 0)
        {
            StatusText.Text = "还没有可处理的答卷。";
            return;
        }
        SetBusy(true);
        try
        {
            await CutPapersAsync(_session.Papers.ToList());
        }
        finally
        {
            UpdateStatus(keepStatusText: true);   // 统一恢复主按钮/更多菜单的可用性
            SetBusy(false);
        }
        ShowCrops(SelectedPaper() ?? _session.Papers.FirstOrDefault(p => p.Stage == "已切割"));
    }

    /// <summary>当前选中的一份答卷（按学生视图取该生当前页；按图片视图取选中行）。</summary>
    private ReceivedPaper? SelectedPaper()
    {
        if (_showByImage) return PaperList.SelectedItem as ReceivedPaper;
        if (StudentList.SelectedItem is SmallExamStudentRow row)
            return row.Pages.FirstOrDefault(p => p.PageNo == _drawerPageNo) ?? row.Pages.FirstOrDefault();
        return null;
    }

    /// <summary>删除选中的那一份答卷（一个学生的某一页）：图片、切图、判分结果一并清掉。</summary>
    private void DeletePaperButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) { StatusText.Text = "请先新建或选择一个场次。"; return; }
        if (SelectedPaper() is not { } p)
        {
            StatusText.Text = "请先在列表里选中要删除的那一份（一行 = 一个学生的一页）。";
            return;
        }
        DeletePaperWithConfirm(p);
    }

    private void DeletePaperWithConfirm(ReceivedPaper p)
    {
        if (_session is null) return;
        if (MessageBox.Show(this,
                $"删除 #{p.Seq} {p.WhoText} {p.PageText}？\n\n该份的上传图片、切图与判分结果都会一并删除；删除后手机可以重新上传这一页。",
                "小考线", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;

        var who = $"{p.WhoText} {p.PageText}";
        RemovePaperCore(_session, p);
        SmallExamStore.SaveSession(_session);
        if (p.PageNo == _drawerPageNo) _drawerStamp = "";
        UpdateStatus();
        StatusText.Text = $"已删除 #{p.Seq} {who}，手机可以重新上传这一页了。";
    }

    private void DeleteStudentWithConfirm(SmallExamStudentRow row)
    {
        if (_session is null) return;
        var pages = row.Pages.ToList();
        if (pages.Count == 0) return;
        if (MessageBox.Show(this,
                $"删除 {row.DisplayName} 的全部 {pages.Count} 页？\n\n原图、切图与判分结果都会一并删除；删除后手机可以重新上传。",
                "小考线", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;

        foreach (var p in pages) RemovePaperCore(_session, p);
        SmallExamStore.SaveSession(_session);
        CloseDrawer();
        UpdateStatus();
        StatusText.Text = $"已删除 {row.DisplayName} 的 {pages.Count} 页。";
    }

    /// <summary>删除一份答卷及其磁盘文件（不落盘、不刷界面；批量删除后统一收尾）。</summary>
    private void RemovePaperCore(SmallExamSession session, ReceivedPaper paper)
    {
        SmallExamStore.DeleteFile(session.Id, paper.ImageFile);   // 原图
        SmallExamStore.ClearCrops(session.Id, paper.Seq);         // 逐题切片
        SmallExamStore.ClearAligned(session.Id, paper.Seq);       // 校正整页图
        session.Papers.Remove(paper);
        _papers.Remove(paper);                                    // 列表即时刷新
    }

    /// <summary>
    /// 打开「班级与名册」维护班级库（建班、改名单）。这里**不选**"本次参加哪些班"——
    /// 那是这一场的事，回到「班级」下拉里勾。关窗后刷新下拉里的班级列表。
    /// </summary>
    private void ClassRosterButton_Click(object sender, RoutedEventArgs e)
    {
        new ClassRosterWindow(this).ShowDialog();
        ReloadClassPick();
    }

    /// <summary>把整场次打包归档（成绩表 + 方案 + 原图 + 底图 + 切图）。</summary>
    private void ExportArchiveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || _session.Papers.Count == 0)
        {
            StatusText.Text = "还没有可归档的数据。";
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "归档包 (*.zip)|*.zip",
            FileName = $"小考归档_{_session.ArchiveName}_{DateTime.Now:yyyyMMdd_HHmmss}.zip",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var (files, bytes) = SmallExamExport.ExportArchive(_session, dlg.FileName);
            StatusText.Text = $"已归档 {files} 个文件（图片 {bytes / 1024.0 / 1024.0:0.0} MB）：{dlg.FileName}";
        }
        catch (Exception ex) { StatusText.Text = "归档失败：" + ex.Message; }
    }

    /// <summary>成绩上云与家长绑定：把本场次的结构化成绩传到云端，并给家长发绑定码。</summary>
    private void ScoreCloudButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) { StatusText.Text = "请先选择或新建一个场次。"; return; }
        if (_session.Papers.Count == 0) { StatusText.Text = "本场次还没有答卷，没什么可上传的。"; return; }
        new ScoreCloudWindow(_session, _classFilter) { Owner = this }.ShowDialog();
        UpdateStatus(keepStatusText: true);
    }

    /// <summary>成绩看板：按 年级/科目/班级 看云端成绩与历次对比（不依赖当前场次）。</summary>
    private void ScoreAnalysisButton_Click(object sender, RoutedEventArgs e)
        => new CloudScoreBoardWindow(this) { Owner = this }.ShowDialog();

    /// <summary>给整场次生成批改图（每题框上标得分与参考答案），完成后打开输出文件夹。</summary>
    private async void AnnotateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || _session.Papers.Count == 0) { StatusText.Text = "还没有可批改的答卷。"; return; }
        if (!_session.Plan.IsReady) { StatusText.Text = "尚未制作切割方案，无法生成批改图。"; return; }
        if (_annotating) { StatusText.Text = "批改图正在后台生成，请稍候…"; return; }

        var session = _session;
        // 生成前再兜底修一次：防止本窗口打开后又在别处改过标准，答案仍是串题的
        var repaired = SmallExamGrader.RepairAnswerMismatches(session.Plan);
        if (repaired.Count > 0) SmallExamStore.SaveSession(session);
        _annotating = true;
        StatusText.Text = "正在后台生成批改图…（窗口可以继续操作）";
        AnnotateProgressBar.Value = 0;
        AnnotateProgressText.Text = "正在准备…";
        AnnotateProgressPanel.Visibility = Visibility.Visible;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var prog = new Progress<SmallExamAnnotate.AnnotateProgress>(p =>
        {
            AnnotateProgressBar.Maximum = Math.Max(1, p.Total);
            AnnotateProgressBar.Value = p.Index;
            var who = p.Who.Length > 0 ? " · " + p.Who : "";
            var eta = p.Eta is TimeSpan e && p.Index < p.Total
                ? $" · 预计还需 {Mmss(e)}"
                : (p.Index >= p.Total ? " · 即将完成" : " · 正在估算剩余时间");
            var fail = p.Failed ? $" · 上一张失败：{p.Error}" : "";
            AnnotateProgressText.Text = $"正在生成批改图 {p.Index}/{p.Total}{who} · 已用 {Mmss(p.Elapsed)}{eta}{fail}";
            StatusText.Text = $"正在后台生成批改图…（{p.Index}/{p.Total}）";
        });
        try
        {
            var (ok, failed) = await SmallExamAnnotate.RenderAllAsync(session, prog, AppSettings.AnnotateShowAnswers);
            var dir = SmallExamAnnotate.Dir(session.Id);
            StatusText.Text = $"已生成 {ok} 张批改图（用时 {Mmss(sw.Elapsed)}）"
                + (failed.Count > 0 ? $"（{failed.Count} 张失败：{string.Join("；", failed.Take(2))}）" : "")
                + (AppSettings.AnnotateShowAnswers ? "" : "（按设置未印参考答案）")
                + (repaired.Count > 0 ? $"；已修正 {string.Join("、", repaired)} 题的参考答案" : "")
                + $"：{dir}";
            if (ok > 0)
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { StatusText.Text = "生成批改图失败：" + ex.Message; }
        finally
        {
            _annotating = false;
            AnnotateProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>把时长显示成 1分05秒 / 12秒，便于老师判断还要等多久。</summary>
    private static string Mmss(TimeSpan t)
        => t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}分{t.Seconds:00}秒" : $"{Math.Max(0, (int)t.TotalSeconds)}秒";

    /// <summary>
    /// 在电脑上查看已生成的批改图：按学生/页铺开，点击可放大；
    /// 只读已有文件，不会触发重新生成。
    /// </summary>
    private void ViewAnnotateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;

        ReceivedPaper[] papers;
        lock (_session.Papers)
            papers = _session.Papers.OrderBy(p => p.ClassName).ThenBy(p => p.StudentNo)
                .ThenBy(p => p.PageNo).ToArray();

        var items = new List<(string Label, string AbsPath)>();
        foreach (var p in papers)
        {
            var path = SmallExamAnnotate.FileFor(_session.Id, p);
            if (!File.Exists(path)) continue;
            var who = p.StudentName.Length > 0 ? p.StudentName : "学号" + p.StudentNo;
            if (p.StudentName.Length > 0 && p.StudentNo.Length > 0) who += $"({p.StudentNo})";
            var score = p.Stage == StageGraded ? $" · {p.Score}分" : " · 未判分";
            items.Add(($"{who} 第{p.PageNo}页{score}", path));
        }
        if (items.Count == 0)
        {
            StatusText.Text = "还没有批改图：请先点「更多 → 生成批改图…」。";
            return;
        }
        new CropPreviewWindow(items, _session.Name, this, "批改图", decodeWidth: 600).ShowDialog();
    }

    /// <summary>
    /// 手机看批改图：用与其他课堂功能同一张总入口码，扫码后选「看批改图」。
    /// 批改图只从本机读取、不上传云端；手机必须与电脑在同一个 Wi-Fi，且电脑上的 Nova 保持打开。
    /// </summary>
    private void PhoneReview_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) { StatusText.Text = "请先选择或新建一个场次。"; return; }
        if (_session.Papers.Count == 0) { StatusText.Text = "还没有答卷，无法查看批改图。"; return; }
        if (!_server.EnsureStarted())
        {
            StatusText.Text = "接收服务启动失败：端口被占用或被安全软件拦截。";
            return;
        }

        int ready, total;
        lock (_session.Papers)
        {
            total = _session.Papers.Count;
            ready = _session.Papers.Count(p => File.Exists(SmallExamAnnotate.FileFor(_session.Id, p)));
        }
        // 统一入口：和其他课堂二维码是同一张码，扫码后在手机上选「看批改图」
        var url = MobileHub.EntryUrl;
        new ReviewQrWindow(_session.Name, url, ready, total) { Owner = this }.ShowDialog();
    }

    /// <summary>打开某份卷的切图核对窗口（大图）。</summary>
    private void ShowCrops(ReceivedPaper? paper)
    {
        if (_session is null || paper is null) return;
        if (!SmallExamProcessor.HasCrops(_session, paper))
        {
            StatusText.Text = "该份还没有切图：请先「重新切割试卷」。";
            return;
        }
        var items = new List<(string Label, string AbsPath)>();
        AppendCrops(items, paper, "");
        if (items.Count == 0) { StatusText.Text = "切片文件缺失，请重新配准切割。"; return; }
        new CropPreviewWindow(items, $"{paper.WhoText} · {paper.PageText}", this).ShowDialog();
    }

    /// <summary>打开一个学生**所有页**的切图（学生行 ⋯ / 右键 →「查看切图（大图）」）。</summary>
    private void ShowCropsForStudent(SmallExamStudentRow row)
    {
        if (_session is null || row.Pages.Count == 0) return;
        var items = new List<(string Label, string AbsPath)>();
        foreach (var p in row.Pages)
        {
            if (!SmallExamProcessor.HasCrops(_session, p)) continue;
            AppendCrops(items, p, row.Pages.Count > 1 ? $"第{p.PageNo}页 · " : "");
        }
        if (items.Count == 0)
        {
            StatusText.Text = "该生还没有切图：请先「重新切割试卷」。";
            return;
        }
        var who = row.Pages.Count > 1
            ? $"{row.DisplayName} · {row.Pages.Count} 页"
            : $"{row.DisplayName} · {row.Pages[0].PageText}";
        new CropPreviewWindow(items, who, this).ShowDialog();
    }

    /// <summary>把某一页的逐题切片追加到列表（<paramref name="prefix"/> 用于多页时标注页号）。</summary>
    private void AppendCrops(List<(string Label, string AbsPath)> items, ReceivedPaper paper, string prefix)
    {
        if (_session is null) return;
        var page = _session.Plan.PageAt(paper.PageNo) ?? _session.Plan.Pages.FirstOrDefault();
        var i = 1;
        foreach (var q in page?.Questions ?? [])
        {
            var no = q.No.Length > 0 ? q.No : i.ToString();
            var abs = SmallExamStore.ToAbsolute(_session.Id,
                SmallExamStore.CropRel(_session.Id, paper.Seq, no, q.Qid));
            if (File.Exists(abs)) items.Add(($"{prefix}{no}题 · {q.MaxScore}分", abs));
            i++;
        }
    }

    /// <summary>判分完成的阶段名（用来判断"这份还需不需要判"）。</summary>
    private const string StageGraded = "已判分";

    /// <summary>判分前的公共校验：场次 / 方案 / 有答卷。</summary>
    private bool CanGrade()
    {
        if (_session is null || !_session.Plan.IsReady) { StatusText.Text = "请先制作切割方案。"; return false; }
        if (_session.Papers.Count == 0) { StatusText.Text = "还没有可判分的答卷。"; return false; }
        return true;
    }

    /// <summary>
    /// 「开始判分」：**只判还没判过的**（已接收/已切割/失败/跳过都会判，失败与跳过的等于自动重试），
    /// 已判分的不再重复消耗模型；若全部都已判分，问一句是否要全部重阅。
    /// </summary>
    private async void GradeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanGrade()) return;
        // 校园门禁复核（与小考线入口同策略，尽量以服务端为准）
        if (!await EnsureMarkingAllowedAsync()) return;

        var all = EffectivePapers();
        var pending = all.Where(p => p.Stage != StageGraded).ToList();
        var note = "";
        if (pending.Count == 0)
        {
            var r = MessageBox.Show(this,
                $"本场 {all.Count} 份答卷都已判分完毕，本次没有需要判的。\n\n" +
                "要「全部重阅」一遍吗？（改了切割方案或满分后建议重阅，否则保留的是按旧方案判出的分数）",
                "小考判分", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes)
            {
                StatusText.Text = $"全部 {all.Count} 份已判分，本次未做处理（要复阅请用行尾 ⋯ →「AI 复阅该生全部页」）。";
                return;
            }
            pending = all;
        }
        else
        {
            var graded = all.Count - pending.Count;
            if (graded > 0) note = $"，另有 {graded} 份已判分未重复判";
        }
        await GradePapersAsync(pending, "判分", note);
    }

    /// <summary>「重阅该份」：把当前选中的那一份强制重判（覆盖原分数）。</summary>
    private async void RegradeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanGrade()) return;
        if (SelectedPaper() is not { } p)
        {
            StatusText.Text = "请先在列表里选中要重阅的那一份（一行 = 一个学生的一页）。";
            return;
        }
        await RegradePaperAsync(p);
    }

    private async Task RegradePaperAsync(ReceivedPaper p)
    {
        if (!CanGrade()) return;
        if (!await EnsureMarkingAllowedAsync()) return;
        await GradePapersAsync([p], $"重阅 #{p.Seq} {p.WhoText}");
    }

    private async Task RegradeStudentAsync(SmallExamStudentRow row)
    {
        if (!CanGrade()) return;
        if (row.Pages.Count == 0) return;
        if (!await EnsureMarkingAllowedAsync()) return;
        await GradePapersAsync(row.Pages.ToList(), $"重阅 {row.DisplayName}");
    }

    /// <summary>「全部重阅」：把本场所有答卷强制重判（覆盖原分数）。</summary>
    private async void RegradeAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanGrade()) return;
        var all = EffectivePapers();
        if (MessageBox.Show(this,
                $"确定把本场全部 {all.Count} 份答卷都重新判一遍？\n\n已判过的分数会被覆盖（会重新消耗模型额度）。",
                "小考重阅", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (!await EnsureMarkingAllowedAsync()) return;
        await GradePapersAsync(all, "全部重阅");
    }

    /// <summary>
    /// 对指定份数执行判分（判分前自动补切）。<paramref name="verb"/> 只用于状态栏措辞；
    /// <paramref name="note"/> 是结束时附在末尾的补充说明（如"另有 N 份已判分未重复判"）。
    /// </summary>
    private async Task GradePapersAsync(IReadOnlyList<ReceivedPaper> papers, string verb, string note = "")
    {
        var session = _session;
        if (session is null || papers.Count == 0) return;

        var endpoint = AppSettings.LlmEndpoints.FirstOrDefault(x => x.Id == AppSettings.LlmMarkingEndpointId);
        var model = (endpoint?.Model ?? "").Trim();
        if (model.Length == 0) model = AppSettings.LlmMarkingModel.Trim();

        SetBusy(true);
        StartGradeProgress(papers, verb);
        try
        {
            // 判分前自动补切：尚未切割的答卷先补齐（切不了的会在循环里被跳过并标原因）
            var missing = papers.Where(p => !SmallExamProcessor.HasCrops(session, p)).ToList();
            if (missing.Count > 0)
            {
                StatusText.Text = $"有 {missing.Count} 份尚未切割，先自动切割…";
                await CutPapersAsync(missing);
            }
            foreach (var p in papers)
            {
                if (!SmallExamProcessor.HasCrops(session, p))
                {
                    p.Stage = "跳过";
                    RefreshPaperRow(p);
                    continue;
                }
                await WaitWhileGradePausedAsync();   // 暂停时停在这里，不再开新的一份
                _live?.BeginPaper(p, session.Plan.PageAt(p.PageNo)?.Questions ?? [],
                    SmallExamStore.AlignedPath(session.Id, p.Seq));
                p.Stage = "判分中";
                RefreshPaperRow(p);   // 列表里立刻显示「正在阅卷」，老师可继续翻看，不会被重建打断
                var sw = Stopwatch.StartNew();
                _gradeCurrent = sw;
                try
                {
                    var allOk = await SmallExamGrader.GradePaperAsync(
                        session, p, endpoint, model,
                        s => Dispatcher.Invoke(() =>
                        {
                            if (!_gradePaused) StatusText.Text = s;
                        }), CancellationToken.None,
                        concurrency: Math.Clamp(AppSettings.LlmMarkingConcurrency, 1, 20),
                        waitWhilePaused: WaitWhileGradePausedAsync,
                        questionStarted: idx => Dispatcher.Invoke(() => _live?.QuestionStarted(idx)),
                        questionDone: (idx, sc, mx) => Dispatcher.Invoke(() => _live?.QuestionDone(idx, sc, mx)));
                    p.GradeSeconds = sw.Elapsed.TotalSeconds;
                    p.Stage = StageGraded;
                    p.Error = allOk ? "" : "部分题目未判成功，请核对";
                    _gradeOk++;
                }
                catch (Exception ex)
                {
                    p.Stage = "失败";
                    p.Error = ex.Message;
                }
                sw.Stop();
                if (_live is { IsLoaded: true })
                {
                    // 流水按“学生”累计：判完第 2 页时把同一人的两页分数加起来，只保留一行。
                    var key = SmallExamStudentRow.KeyOf(session, p);
                    var pages = SmallExamStudentRow.DedupeByPage(
                        session.Papers.Where(x => SmallExamStudentRow.KeyOf(session, x) == key));
                    var donePages = pages.Count(x => x.Stage == StageGraded);
                    var expectedPages = Math.Max(1, session.Plan.PageCount);
                    var totalMax = session.Plan.AllQuestions.Sum(q => (double)q.MaxScore);
                    var totalScore = pages.Sum(x => (double)x.Score);
                    _live.EndPaper(p, sw.Elapsed.TotalSeconds, p.Stage == StageGraded,
                        key, totalScore, totalMax, donePages >= expectedPages, donePages, expectedPages);
                }
                _gradeCurrent = null;
                _gradeDone++;
                _gradeElapsedSum += sw.Elapsed.TotalSeconds;
                RefreshPaperRow(p);   // 分数/状态/耗时就地刷新
                UpdateStats();        // 顶部「已判分 N 人」随每份完成即时累加，不等全部结束
                RenderGradeProgress();
                // 暂停期间保留「已暂停」提示，不被这一份的完成消息覆盖
                if (!_gradePaused)
                    StatusText.Text = $"{verb}中… {_gradeDone}/{_gradeTotal}（成功 {_gradeOk}）";
                SmallExamStore.Save();
            }
            var skipped = papers.Count(p => p.Stage == "跳过");
            StatusText.Text = $"{verb}完成：成功 {_gradeOk}/{_gradeTotal} 份"
                + (skipped > 0 ? $"，{skipped} 份因未能切割被跳过" : "")
                + note + "。可导出成绩表。";
        }
        finally
        {
            StopGradeProgress();
            UpdateStatus(keepStatusText: true);   // 恢复按钮可用性，但保留上面刚写的判分结果
            SetBusy(false);
            // 判分完自动同步到云端：B 机、手机端、家长端立刻能看到（设置里可关）
            ScoreAutoSync.NotifyChanged(session);
        }
    }

    // ==================== 阅卷实时进度（底部状态条） ====================

    private void StartGradeProgress(IReadOnlyList<ReceivedPaper> papers, string verb)
    {
        _gradeVerb = verb;
        _gradeTotal = papers.Count;
        _gradeDone = 0;
        _gradeOk = 0;
        _gradeElapsedSum = 0;
        _gradeCurrent = null;
        _gradeFooterText = "";
        ResetGradePause();
        GradePauseButton.Content = "暂停";
        GradePauseButton.ToolTip = "暂停后不再发新的判分请求，已发出的会做完；点「继续」接着判";
        GradePauseButton.Visibility = Visibility.Visible;
        // 1 秒一次足够（显示精度就是秒），比 500ms 少一半空转；每次只改一个短文本，开销可忽略
        _gradeTick ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _gradeTick.Tick -= GradeTick_Tick;
        _gradeTick.Tick += GradeTick_Tick;
        _gradeTick.Start();
        var live = EnsureGradeLive();
        live.Show();   // 先显示再喂数据：控件已完成布局，页面/激光能按实际大小排版
        live.BeginRun(_gradeTotal);
        GradeLiveButton.Visibility = Visibility.Visible;
        RenderGradeProgress();
    }

    /// <summary>打开/聚焦「阅卷直播」窗口；老师关掉后再次需要时重新创建。</summary>
    private GradeLiveWindow EnsureGradeLive()
    {
        if (_live is { IsLoaded: true })
        {
            if (_live.WindowState == WindowState.Minimized) _live.WindowState = WindowState.Normal;
            return _live;
        }
        var w = new GradeLiveWindow { Owner = this };
        w.Closed += (_, _) => { if (ReferenceEquals(_live, w)) _live = null; };
        w.HiddenByUser += () =>
            StatusText.Text = "直播窗口已收起：点底部「直播」或「更多 ▾ → 阅卷直播…」可重新打开。";
        _live = w;
        w.PlaceNearOwner();
        GradeLiveButton.Visibility = Visibility.Visible;   // 打开过就保留入口，关了也能一键再开
        return w;
    }

    /// <summary>「直播」按钮 / 「更多 ▾ → 阅卷直播…」：显示（或重新显示）直播窗口，不清空已有进度。</summary>
    private void ShowGradeLive()
    {
        var w = EnsureGradeLive();
        w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
    }

    private void GradeLive_Click(object sender, RoutedEventArgs e) => ShowGradeLive();

    private void StopGradeProgress()
    {
        _gradeTick?.Stop();
        _gradeCurrent = null;
        ResetGradePause();
        GradePauseButton.Visibility = Visibility.Collapsed;
        GradePauseButton.Content = "暂停";
        // 「直播」按钮保留：判完后关掉直播窗，还能一键再打开看结果。
        _live?.FinishRun(_gradeOk, _gradeTotal);
    }

    /// <summary>暂停/继续：暂停后不再发出新的判分请求，已发出的会做完。</summary>
    private void GradePause_Click(object sender, RoutedEventArgs e)
    {
        if (GradePauseButton.Visibility != Visibility.Visible) return;
        if (!_gradePaused)
        {
            lock (_gradePauseLock)
            {
                _gradePaused = true;
                _gradePauseGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            _gradeCurrent?.Stop();   // 暂停时间不计入本份耗时
            GradePauseButton.Content = "继续";
            GradePauseButton.ToolTip = "继续阅卷：按原进度接着判";
            StatusText.Text = "阅卷已暂停：已发出的请求会做完，点「继续」接着判。";
        }
        else
        {
            TaskCompletionSource<bool>? gate;
            lock (_gradePauseLock)
            {
                _gradePaused = false;
                gate = _gradePauseGate;
                _gradePauseGate = null;
            }
            gate?.TrySetResult(true);
            _gradeCurrent?.Start();
            GradePauseButton.Content = "暂停";
            GradePauseButton.ToolTip = "暂停后不再发新的判分请求，已发出的会做完；点「继续」接着判";
            StatusText.Text = "继续阅卷…";
        }
        _gradeFooterText = "";
        RenderGradeProgress();
    }

    /// <summary>判分流程里每份/每题开始前调用；暂停时挂在这里，继续后自动放行。</summary>
    private Task WaitWhileGradePausedAsync()
    {
        lock (_gradePauseLock)
            return _gradePaused && _gradePauseGate is not null ? _gradePauseGate.Task : Task.CompletedTask;
    }

    /// <summary>强制回到「未暂停」并放行所有等待者（开始/结束/重开时调用，避免留下挂起的任务）。</summary>
    private void ResetGradePause()
    {
        TaskCompletionSource<bool>? gate;
        lock (_gradePauseLock)
        {
            _gradePaused = false;
            gate = _gradePauseGate;
            _gradePauseGate = null;
        }
        gate?.TrySetResult(true);
    }

    private void GradeTick_Tick(object? sender, EventArgs e) => RenderGradeProgress();

    /// <summary>
    /// 底部状态条：已判份数 + 平均每份耗时 + 按平均值估算的剩余时间（阅卷过程中每 1 秒刷新）。
    /// 还没判完第一份时先显示本份已用时间；暂停时显示「已暂停 + 还剩几份」。
    /// </summary>
    private void RenderGradeProgress()
    {
        if (_gradeTotal <= 0) return;
        var sb = new StringBuilder();
        sb.Append(_gradePaused
            ? $"{_gradeVerb}已暂停 {_gradeDone}/{_gradeTotal}"
            : $"{_gradeVerb}中 {_gradeDone}/{_gradeTotal}");
        if (_gradeOk > 0) sb.Append($"（成功 {_gradeOk}）");

        var avg = _gradeDone > 0 ? _gradeElapsedSum / _gradeDone : 0;
        if (avg > 0) sb.Append($" · 平均 {avg:0.0} 秒/份");

        var remainCount = _gradeTotal - _gradeDone;
        if (_gradePaused)
        {
            sb.Append(remainCount > 0
                ? $" · 还剩 {remainCount} 份，点「继续」接着判"
                : " · 即将完成");
        }
        else if (avg > 0 && remainCount > 0)
        {
            sb.Append($" · 预计剩余 {FormatDuration(TimeSpan.FromSeconds(avg * remainCount))}");
        }
        else if (remainCount == 0)
        {
            sb.Append(" · 即将完成");
        }
        else if (_gradeCurrent is { IsRunning: true })
        {
            sb.Append($" · 本份已用 {_gradeCurrent.Elapsed.TotalSeconds:0.0} 秒");
        }
        var text = sb.ToString();
        if (text == _gradeFooterText) return;
        _gradeFooterText = text;
        FooterGradeInfo.Text = text;

        var remainSeconds = !_gradePaused && avg > 0 && remainCount > 0
            ? (int)Math.Round(avg * remainCount)
            : 0;
        _live?.UpdateRun(_gradeDone, _gradeTotal, _gradeOk, _gradePaused, avg, remainSeconds);
    }

    private static string FormatDuration(TimeSpan t) =>
        t.TotalSeconds < 60 ? $"{Math.Max(1, t.TotalSeconds):0} 秒"
        : t.TotalMinutes < 60 ? $"{t.TotalMinutes:0.0} 分钟"
        : $"{(int)t.TotalHours} 小时 {t.Minutes} 分";

    /// <summary>
    /// 就地刷新某份答卷对应的学生行（含页签芯片与展开子表），不重建列表，
    /// 这样老师正在查看/展开/选中时不会被打断，滚动位置也不会跳。
    /// </summary>
    private void RefreshPaperRow(ReceivedPaper paper)
    {
        if (_session is null) return;
        var key = SmallExamStudentRow.KeyOf(_session, paper);
        var row = _students.FirstOrDefault(r => r.Key == key);
        if (row is null) return;
        row.Refresh();
        foreach (var chip in row.Chips)
            if (ReferenceEquals(chip.Paper, paper)) chip.Refresh();
        foreach (var item in row.PageItems)
            if (ReferenceEquals(item.Paper, paper)) item.Refresh();
    }

    private void SetBusy(bool busy)
    {
        PlanActionButton.IsEnabled = !busy && _session is not null;
        GradeActionButton.IsEnabled = !busy && _session is not null
                                      && _session.Plan.IsReady
                                      && _session.Papers.Any(p => p.Stage != StageGraded);
        MoreButton.IsEnabled = !busy && _session is not null;
        MoreButtonBottom.IsEnabled = !busy && _session is not null;
    }

    /// <summary>判分前的校园门禁：已登录 + 授权未过期 + 单位已开放「AI 阅卷」。</summary>
    private async Task<bool> EnsureMarkingAllowedAsync()
    {
        if (!_auth.IsLoggedIn)
        {
            if (new LoginWindow(_auth) { Owner = this }.ShowDialog() != true) return false;
        }
        var (ok, err) = await _auth.RefreshAsync();
        if (!ok)
        {
            MessageBox.Show(CampusAuth.ErrorText(err), "小考阅卷", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (!_auth.IsActive)
        {
            if (new LicenseRenewWindow(_auth) { Owner = this }.ShowDialog() != true) return false;
        }
        if (!_auth.HasFeature("marking"))
        {
            MessageBox.Show($"「小考阅卷」未对「{_auth.OrgName}」开放，请联系学校管理员。",
                "小考阅卷", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        return true;
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || _session.Papers.Count == 0)
        {
            StatusText.Text = "还没有可导出的成绩。";
            return;
        }
        ExportGrades(_session.Papers.ToList(), null);
    }

    /// <summary>导出成绩表；<paramref name="label"/> 非空时只导出该班（文件也带班名）。</summary>
    private void ExportGrades(IReadOnlyList<ReceivedPaper> papers, string? label)
    {
        if (_session is null || papers.Count == 0)
        {
            StatusText.Text = "还没有可导出的成绩。";
            return;
        }
        var safe = "";
        if (label is { Length: > 0 })
        {
            safe = "_" + label;
            foreach (var c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV 文件|*.csv",
            FileName = $"成绩表_{_session.ArchiveName}{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            // 与「导出归档」共用同一套生成逻辑，保证两边内容一致
            File.WriteAllText(dlg.FileName,
                SmallExamExport.BuildGradesCsv(_session, papers.ToList()),
                new UTF8Encoding(true)); // 带 BOM，Excel 打开不乱码
            var people = papers.Select(p => SmallExamStudentRow.KeyOf(_session, p))
                .Distinct().Count();
            StatusText.Text = $"已导出{(label is { Length: > 0 } ? label + " " : "")}{people} 名学生"
                              + $"（{papers.Count} 页）：" + dlg.FileName;
        }
        catch (Exception ex) { StatusText.Text = "导出失败：" + ex.Message; }
    }

    // ==================== 窗口按钮 ====================

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void UpdateMaxGlyph() =>
        MaxGlyph.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
