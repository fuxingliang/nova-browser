using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Controls.Primitives;
using Nova.Browser.Agent;
using Nova.Browser.Controls;
using Nova.Browser.Models;
using Nova.Browser.Recording;

namespace Nova.Browser;

/// <summary>
/// 主窗口：标签栏 + 工具栏 + 内容区。
/// 内容区用叠放 Grid 托管所有标签页的 WebView，通过 Visibility 切换显示哪个标签
/// （隐藏时 WebView 进程仍在，保留页面状态）。
/// 标签栏绑定的是 TabModel 集合（纯数据），WebView 视图只在内容区，两者绝不混用。
/// </summary>
public partial class MainWindow : Window, IAgentHost
{
    /// <summary>所有已打开的主窗口。多窗口共用同一 UserDataFolder（Cookie / 登录态互通）。</summary>
    public static readonly List<MainWindow> AllWindows = new();

    /// <summary>主窗口 = 第一个打开的窗口。会话文件记录全部正常窗口的标签，任一非私密窗口都可写全量快照。</summary>
    public static MainWindow? Primary => AllWindows.Count > 0 ? AllWindows[0] : null;

    /// <summary>Show() 前设置：新窗口要打开的第一个标签地址（null = 新标签页 / 恢复会话）。</summary>
    public string? InitialUrl { get; set; }

    /// <summary>Show() 前设置（多窗口崩溃恢复用）：本窗启动后要恢复的整组标签 + 选中索引，优先于 NTP。</summary>
    public IReadOnlyList<SessionTab>? StartupTabs { get; set; }
    public int? StartupTabIndex { get; set; }

    /// <summary>私密窗口：独立临时 UserDataFolder（Cookie/历史与正常窗口完全隔离），
    /// 关闭后目录整体删除，不参与会话保存/恢复。</summary>
    public bool IsPrivate { get; private set; }

    /// <summary>本窗口的校园账号会话：普通窗口共享全局会话（持久化）；
    /// 私密窗口各自独立（临时、不落盘），因此一台电脑可开多个私密窗口分别登录不同校园账号。
    /// 私密窗口由 <see cref="NewPrivateWindow"/> 在构造后注入独立实例。</summary>
    public CampusAuth Campus { get; private set; } = CampusAuth.Shared;

    private readonly ObservableCollection<TabModel> _tabs = new();
    private string _userDataFolder; // 私密窗口由工厂替换为独立临时目录
    private TabModel? _selected;
    private bool _agentOpen;
    private double _agentWidth = 380;
    private bool _agentAttached;
    private int _tabSeq;
    private IntPtr _windowIcon;
    private KeyboardHook? _keyboardHook; // 全局低级键盘钩子：F1 截图 / 悬停贴图 Esc 即删
    private ResizeMouseHook? _resizeHook; // 全局低级鼠标钩子：去框后四边缩放补偿
    private bool _captureOpen;           // 截图覆盖窗口是否已打开（防 F1 连按嵌套）
    private bool _recordingOpen;         // 录屏选区覆盖窗口是否已打开（防 F2 连按嵌套）
    private ScreenRecorder? _recorder;   // 正在进行的录屏（null = 当前没有录制任务）
    private RecordingControlBarWindow? _recControlBar; // 录制中悬浮控制条
    private RecordingFrameWindow? _recFrame;           // 录制中区域红框（点击穿透）
    private readonly System.Windows.Threading.DispatcherTimer _recTimer; // 录制中按钮计时（1s 刷新已录时长）
    private readonly System.Windows.Threading.DispatcherTimer? _sessionCheckTimer; // 会话心跳：被手机端强制下线后 1 分钟内自动退出
    // 最近一次全屏抓屏的物理像素矩形：录屏选区（屏幕 DIP）→ 抓屏物理像素换算的基准
    private int _capPxX, _capPxY, _capPxW, _capPxH;
    private System.Windows.Threading.DispatcherTimer? _sessionSaveTimer; // 会话保存防抖
    private TabModel? _dragTab;            // 正在拖拽换位的标签
    private bool _tabDragActive;           // 标签拖拽是否已越过阈值
    private DateTime _lastDragEndTime;     // 拖拽结束时刻：抑制松手瞬间冒泡到“被盖住”卡片的 Click 选中（Maxthon 语义：被拖标签保持焦点）
    private readonly Dictionary<TabModel, TranslateTransform> _dragChips = new(); // 卡片 → 拖拽平移变换
    private readonly List<(Point Pos, DateTime T)> _dragVelHistory = new(); // 甩动（"扔"标签）检测：拖拽中最近几帧鼠标位置+时间
    private const double FlickSpeedThreshold = 1.2; // 甩动判定：最近 120ms 平均速度（DIP/ms）超过即视为"扔"
    private TabDragGhostWindow? _ghostWindow; // 跨窗口幽灵卡片窗口（系统级，可跟出窗口边界）
    private MainWindow? _otherDragTarget;    // 拖拽中鼠标当前悬停的"其他窗口"（标签栏上）
    private int _dragBaseIdx;              // 拖拽开始时标签在 _dragTargetGroup 中的索引
    private int _dragSlotIdx;              // 拖拽中当前空槽索引（松手后落在哪）
    private ObservableCollection<TabModel>? _dragSourceGroup; // 拖拽启动时标签所属组
    // 拖拽中鼠标所在组（决定让位范围）：必须指向真实组引用而非副本——
    // CommitDrag 直接对它 Move/Insert，UI 才能同步；拖拽期间集合不会变更，持有引用安全
    private ObservableCollection<TabModel> _dragTargetGroup = new();
    private bool _splitActive;                                  // 是否处于分屏模式
    private TabModel? _splitLeft;                               // 左窗格当前显示标签
    private TabModel? _splitRight;                              // 右窗格当前显示标签
    private readonly ObservableCollection<TabModel> _splitLeftGroup = new();  // 左窗格标签组（"其余"标签）
    private readonly ObservableCollection<TabModel> _splitRightGroup = new(); // 右窗格标签组（焦点+右邻）
    private double _splitLeftWeight = 1, _splitRightWeight = 1; // 当前左右窗格宽度比例（菜单预设 / 拖拽后）
    private const double SplitDividerWidth = 14;                // 分隔条列宽（加宽方便手指按）
    private const double SplitMinPane = 180;                    // 单个窗格最小宽度
    private bool _splitDragging;                                // 正在拖分隔条（拖拽中只画预览线）
    private double _splitDragX;                                 // 预览线位置（ContentHost 坐标）
    private bool _splitTouchActive;                             // 拖拽由触摸驱动（抬起走 TouchUp）
    private readonly List<TabModel> _recentActivation = new();  // 激活历史（最新在前，分屏左窗格默认取最近激活）
    /// <summary>一条已关闭标签记录：含完整后退历史（恢复时重建历史栈，后退按钮可用）。</summary>
    private sealed class ClosedTabRecord
    {
        public required string Url { get; init; }
        public required string Title { get; init; }
        /// <summary>浏览历史（最旧→最新，含当前页）。</summary>
        public required List<string> History { get; init; }
    }

    private readonly List<ClosedTabRecord> _closedTabs = new(); // 已关闭标签（Ctrl+Shift+T 恢复，最多记 10 个）
    private readonly System.Windows.Threading.DispatcherTimer _findDebounce; // 查找栏输入防抖（200ms 合并快速打字）
    private readonly System.Windows.Threading.DispatcherTimer _hoverPollTimer; // 200ms 轮询悬停
    private DateTime _lastMouseActivity;   // 最近一次鼠标移动时间（静止 4s 才算悬停）
    private DateTime _lastHoverSwitch;     // 上次悬停切换时间（冷却防布局抖动连环切）
    private readonly System.Windows.Threading.DispatcherTimer _throttleTimer; // 后台标签节流：3s 轮询挂起/唤醒
    private bool _isFullScreen;                 // F11 全屏：隐藏标签栏/工具栏，最大化覆盖整个显示器（含任务栏）
    private WindowState _fullScreenPrevState;   // 进入全屏前的窗口状态（退出时恢复）
    private readonly System.Windows.Threading.DispatcherTimer _fullScreenHintTimer; // 全屏提示条自动淡出
    private readonly System.Windows.Threading.DispatcherTimer _statusBarHideTimer; // 状态栏文本超时自动隐藏

    public MainWindow()
    {
        InitializeComponent();
        try { _agentWidth = AgentUiPrefs.GetPanelWidth("browser", 380); } catch { /* 用默认宽度 */ }
        AgentPanel.WidthRequested += AgentWidth_Requested;
        // 无边框窗口没有标题栏，图标用于任务栏 / Alt+Tab 显示
        Icon = new System.Windows.Media.Imaging.BitmapImage(
            new Uri("pack://application:,,,/Assets/Nova.png"));
        SourceInitialized += OnSourceInitialized;
        _userDataFolder = App.UserDataFolder;
        // 浏览器主题切换：阅读配色为"跟随主题"的打开中的阅读页同步换色（显式选色的不受影响）
        ThemeManager.Changed += () =>
        {
            if (!string.IsNullOrEmpty(AppSettings.ReaderThemeId)) return;
            foreach (var m in _tabs) m.View.ApplyReaderPrefs();
        };
        AllWindows.Add(this); // 登记到窗口表（第一个 = 主窗口，负责写会话文件）
        // 手机输入：网页没有焦点记录时的兜底目标 = 主窗口当前标签（私密窗口不覆盖）
        if (Primary == this) PhoneInputService.WebFallback = () =>
        {
            // 手机输入：电脑上没有明确点过网页输入框时，优先送进旁边开着的 AI 网页（DeepSeek 等）；
            // 点过别的输入框仍以那次点击为准（PhoneInputService 内部记录了最近焦点）。
            var ai = FindAiTab();
            return ai?.View ?? _selected?.View;
        };
        // 校园账号状态变化（登录/登出/续期/刷新）→ 刷新工具栏账号按钮提示。
        // 订阅放在 Loaded：私密窗口的独立会话由工厂在构造后注入，此刻 Campus 才确定。
        var accountHooked = false;
        Loaded += (_, _) =>
        {
            if (accountHooked) return; // Loaded 可能多次触发，避免重复订阅
            accountHooked = true;
            Campus.Changed += UpdateAccountButton;
            UpdateAccountButton();
            if (Primary == this) MobileHub.LogoutRequested += OnHubLogoutRequested;
        };
        Closed += (_, _) =>
        {
            Campus.Changed -= UpdateAccountButton;
            if (Primary == this) MobileHub.LogoutRequested -= OnHubLogoutRequested;
            _sessionCheckTimer?.Stop();
        };
        TabStrip.ItemsSource = _tabs;
        SizeChanged += (_, _) => { UpdateTabWidths(); SyncSplitTabBarLayout(); }; // 窗口拉伸时标签宽度跟着收缩、分屏段宽跟着窗格走
        Loaded += (_, _) => OnWindowLoaded(); // 首个窗口恢复上次会话；新窗口开 NTP / 指定页
        // 悬停 4 秒自动聚焦：200ms 轮询检测"鼠标静止 4 秒且停在标签上"。
        // 不依赖 MouseEnter/MouseLeave（标签间隙/WindowChrome 命中区会让它们漏触发），
        // 轮询 + HitTest 最可靠。
        _hoverPollTimer = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromMilliseconds(200) };
        _hoverPollTimer.Tick += OnHoverPoll;
        _hoverPollTimer.Start();

        // 后台标签节流：定期把不可见标签挂起（省 CPU/内存），可见标签唤醒
        _throttleTimer = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromSeconds(3) };
        _throttleTimer.Tick += (_, _) => ThrottleBackgroundTabs();
        _throttleTimer.Start();

        // 全屏提示条：显示 3.2s 后自动淡出隐藏
        _fullScreenHintTimer = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromSeconds(3.2) };
        _fullScreenHintTimer.Tick += (_, _) => HideFullScreenHint();

        // 状态栏文本超时自动隐藏：3 秒内无新文本则清空，防止 B 站等页面通过 window.status 持续推送 URL
        _statusBarHideTimer = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromSeconds(3) };
        _statusBarHideTimer.Tick += (_, _) =>
        {
            _statusBarHideTimer.Stop();
            StatusBarText.Text = "";
            // #region debug-point D:timer-clear
            DebugReport.Post("D:timer-clear", "PT3 3s 定时器触发，状态栏文本已清空");
            // #endregion
        };

        // 录制中按钮计时：每秒把已录时长刷到工具栏录屏按钮上
        _recTimer = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromSeconds(1) };
        _recTimer.Tick += (_, _) => UpdateRecordButton();

        // 会话心跳：手机端「让这台电脑下线」后，本机最多 1 分钟内自动退出账号
        _sessionCheckTimer = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromSeconds(60) };
        _sessionCheckTimer.Tick += async (_, _) => await CheckSessionAliveAsync();
        _sessionCheckTimer.Start();

        // 查找栏输入防抖：连续打字只触发一次查找（200ms 合并）
        _findDebounce = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromMilliseconds(200) };
        _findDebounce.Tick += (_, _) =>
        {
            _findDebounce.Stop();
            var text = FindBox.Text;
            if (string.IsNullOrEmpty(text))
            {
                FindCount.Text = "";
                _selected?.View.FindStop(); // 清空输入即结束查找并清除高亮
                return;
            }
            _ = _selected?.View.FindStartAsync(text);
        };

        // FindBar / 全屏提示条以 Popup 承载（避开 WebView2(WinForms 版) 的空域空洞——
        // WindowsFormsHost 会把主窗口叠在它上方的 WPF 浮条挖掉不可见，Popup 是独立 HWND 不受影响）。
        // 位置：FindBar = 内容区右上角（右缘留 16px、下移 8px）；提示条 = 内容区顶部正中。
        FindPopup.CustomPopupPlacementCallback = (popupSize, targetSize, _) =>
            new[] { new CustomPopupPlacement(
                new Point(targetSize.Width - popupSize.Width - 16, 8), PopupPrimaryAxis.Horizontal) };
        FullScreenHint.CustomPopupPlacementCallback = (popupSize, targetSize, _) =>
            new[] { new CustomPopupPlacement(
                new Point((targetSize.Width - popupSize.Width) / 2, 12), PopupPrimaryAxis.Horizontal) };
    }

    // ==================== 标签生命周期 ====================

    /// <summary>
    /// 新标签页地址：本地 NTP 页面，附带当前默认搜索引擎 Id（?se=），
    /// 这样 NTP 里的搜索框与地址栏走同一个搜索引擎。
    /// 私密窗口附加 ?private=1，NTP 页面据此显示私密提示条。
    /// </summary>
    private string GetNtpUrl()
    {
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "ntp.html").Replace('\\', '/');
        var q = "?se=" + Uri.EscapeDataString(AppSettings.SearchEngineId)
              + "&theme=" + ThemeManager.Id
              + "&lang=" + LocaleManager.Code;
        if (IsPrivate) q += "&private=1";
        return "file:///" + path + q;
    }

    /// <summary>
    /// 新建标签页。activate=false 时后台打开（不抢焦点，网页 target=_blank 请求用）。
    /// lazyTitle 非空 → 懒加载标签：只显示会话里保存的标题占位、不加载网页，
    /// 点击该标签时才真正导航（恢复大量标签时不抢网络/CPU）。
    /// splitPaneLeft 指定分屏中新标签进哪一侧窗格（两侧标签栏的 "+" 按钮用）。
    /// </summary>
    private TabModel NewTab(string? url = null, bool activate = true, string? lazyTitle = null, bool? splitPaneLeft = null)
    {
        var tab = new BrowserTab { TabId = ++_tabSeq };
        tab.TitleChanged += OnTabTitleChanged;
        tab.UrlChanged += OnTabUrlChanged;
        tab.LoadingChanged += OnTabLoadingChanged;
        tab.NavigationStateChanged += OnTabNavigationStateChanged;
        tab.NewWindowRequested += OnTabNewWindowRequested;
        tab.GestureCommand += OnTabGestureCommand;
        tab.RenderProcessCrashed += OnTabRenderProcessCrashed;
        tab.FindStateChanged += OnTabFindStateChanged;
        tab.StatusChanged += OnTabStatusChanged;
        tab.PageVisited += OnTabPageVisited;
        tab.AudioStateChanged += OnTabAudioStateChanged;
        tab.ZoomChanged += OnTabZoomChanged;

        var model = new TabModel(tab);
        _tabs.Add(model);
        ContentHost.Children.Add(tab);
        if (_splitActive)
        {
            // 分屏中：新标签加入"焦点窗格"组或指定窗格（两侧的 + 按钮），并成为该窗格当前标签
            var toLeft = splitPaneLeft ?? (_selected != null && _splitLeftGroup.Contains(_selected));
            if (toLeft) _splitLeftGroup.Add(model);
            else _splitRightGroup.Add(model);
            if (activate)
            {
                if (toLeft) _splitLeft = model; else _splitRight = model;
                _selected = model;
                _recentActivation.Remove(model);
                _recentActivation.Insert(0, model);
                UpdateSplitViews();
                UpdateSplitTabBar();
                UpdateWindowTitle();
                UpdateAddressBar();
                UpdateToolbar();
            }
            else
            {
                tab.Visibility = Visibility.Collapsed; // 后台打开：不切换当前窗格
            }
        }
        else if (activate)
        {
            SelectTab(model);
        }
        else
        {
            tab.Visibility = Visibility.Collapsed; // 后台打开：不切换当前标签
        }
        // 懒加载标签：占位标题 + 待导航地址，初始化时不加载网页
        if (lazyTitle != null)
        {
            model.Title = lazyTitle;
            tab.PendingUrl = url;
            url = ""; // 不导航，等点击消费 PendingUrl
        }
        // 新增标签后滚动到最右，保证新标签与后面的 + 号在可视范围内
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(() => TabScroller.ScrollToRightEnd()));
        if (tab.PendingUrl == null)
            _ = tab.InitializeAsync(url ?? GetNtpUrl(), _userDataFolder);
        // 懒标签此处不启动内核：点击/切到该标签时经 EnsureInitialized 才初始化并导航（会话恢复 N 个标签不再并发拉起 N 份 CoreWebView2）
        ScheduleSessionSave();
        UpdateTabWidths();
        return model;
    }

    private void CloseTab(TabModel model)
    {
        // 统一守卫（纵深防御）：固定标签任何入口都关不掉——双击/中键/菜单/Ctrl+W/手势
        // /"关闭其它·右侧"/拖拽误操作，全部在这一处被拦下。要关必须先取消固定。
        if (model.IsPinned) return;

        // 关掉板书时，如果课件被它藏起来了，先把课件放回来，别让老师找不到
        if (BrowserTab.IsBoardPage(model.View.Url) && LessonPlayerWindow.Current is { IsVisible: false })
            ReturnToLesson();

        // 多窗口：关掉最后一个标签 → 整个窗口关闭（标准浏览器行为）；
        // 唯一窗口：自动补一个新 NTP，浏览器保持存活
        if (_tabs.Count == 1 && AllWindows.Count > 1)
        {
            Close();
            return;
        }
        if (_tabs.Count == 1)
            NewTab(); // 关掉最后一个标签时自动开一个新的，行为和 Chrome/Maxthon 一致

        var tab = model.View;
        // 记录已关闭标签（Ctrl+Shift+T 重新打开）；懒标签还没导航时存待导航地址。
        // 连同完整后退历史一起缓存，恢复后重建历史栈（后退按钮可用）。
        var closedUrl = tab.PendingUrl ?? tab.Url;
        if (!string.IsNullOrEmpty(closedUrl))
        {
            _closedTabs.Insert(0, new ClosedTabRecord
            {
                Url = closedUrl,
                Title = model.Title,
                History = tab.HistoryUrls.ToList(),
            });
            if (_closedTabs.Count > 10) _closedTabs.RemoveAt(_closedTabs.Count - 1);
        }
        tab.TitleChanged -= OnTabTitleChanged;
        tab.UrlChanged -= OnTabUrlChanged;
        tab.LoadingChanged -= OnTabLoadingChanged;
        tab.NavigationStateChanged -= OnTabNavigationStateChanged;
        tab.NewWindowRequested -= OnTabNewWindowRequested;
        tab.GestureCommand -= OnTabGestureCommand;
        tab.RenderProcessCrashed -= OnTabRenderProcessCrashed;
        tab.FindStateChanged -= OnTabFindStateChanged;
        tab.StatusChanged -= OnTabStatusChanged;
        tab.PageVisited -= OnTabPageVisited;

        var wasSelected = ReferenceEquals(_selected, model);
        var index = _tabs.IndexOf(model);

        // 清理拖拽引用，避免指向已关闭的标签
        if (ReferenceEquals(_dragTab, model)) _dragTab = null;

        _tabs.Remove(model);
        ContentHost.Children.Remove(tab);
        tab.Dispose();
        _recentActivation.Remove(model);

        // 分屏中关闭标签：从所属组移除；窗格当前标签切到组内最近激活的；组空了 → 退出分屏
        if (_splitActive)
        {
            _splitLeftGroup.Remove(model);
            _splitRightGroup.Remove(model);
            if (ReferenceEquals(model, _splitLeft))
                _splitLeft = _recentActivation.FirstOrDefault(m => _splitLeftGroup.Contains(m))
                             ?? _splitLeftGroup.FirstOrDefault();
            if (ReferenceEquals(model, _splitRight))
                _splitRight = _recentActivation.FirstOrDefault(m => _splitRightGroup.Contains(m))
                              ?? _splitRightGroup.FirstOrDefault();
            if (ReferenceEquals(model, _selected))
                _selected = _splitLeft ?? _splitRight ?? _tabs.FirstOrDefault();
            if (_splitLeftGroup.Count == 0 || _splitRightGroup.Count == 0 || _splitLeft == null || _splitRight == null)
            {
                ExitSplit(); // 某窗格没标签了 → 退出分屏，单页显示 _selected
            }
            else
            {
                UpdateSplitViews();
                UpdateSplitTabBar();
                UpdateWindowTitle();
                UpdateAddressBar();
                UpdateToolbar();
            }
            ScheduleSessionSave();
            UpdateTabWidths();
            return; // 分屏分支已处理，跳过下方单页逻辑
        }

        if (wasSelected)
        {
            var next = index < _tabs.Count ? _tabs[index] : _tabs.LastOrDefault();
            if (next != null) SelectTab(next);
        }
        ScheduleSessionSave();
        UpdateTabWidths();
    }

    /// <summary>
    /// 标签宽度策略（无滚动条方案）：非焦点标签使劲压缩（最低 48px），
    /// 焦点标签宽一点（约 1.6 倍），所以开再多标签也放得下、焦点始终醒目。
    /// 放不下的部分由 ScrollViewer 承载，配合 ScrollSelectedIntoView 让焦点可见。
    /// </summary>
    private void UpdateTabWidths()
    {
        // 等布局完成再取可视宽度，否则 ViewportWidth 还是旧值
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            // 拖拽进行中禁止改宽度：否则卡片位置在手指底下"自己动"，拖拽视觉会抖
            if (_dragTab != null || _tabDragActive) return;
            if (_splitActive)
            {
                // 分屏：两段各自独立滚动区，宽度预算用各自视口
                ApplyGroupWidths(_splitLeftGroup, TabScrollerLeft.ViewportWidth - 44);
                ApplyGroupWidths(_splitRightGroup, TabScrollerRight.ViewportWidth - 44);
                return;
            }
            var available = TabScroller.ViewportWidth - 56; // 减去 "+" 按钮(36)与余量(20)
            var pinned = _tabs.Where(m => m.IsPinned).ToList();
            var unpinned = _tabs.Where(m => !m.IsPinned).ToList();
            var n = _tabs.Count;
            if (n <= 0) return;
            foreach (var m in pinned) m.Width = 54; // 固定标签固定窄宽（置左、只留标题）
            if (unpinned.Count == 0) return;
            if (available <= 0)
            {
                foreach (var m in unpinned) m.Width = 120;
                return;
            }
            var sel = _selected != null && !_selected.IsPinned ? _selected : null;
            var others = sel == null ? unpinned.Count : unpinned.Count - 1;
            var unit = available / (others + 1.6); // 焦点占 1.6 份
            foreach (var m in unpinned)
            {
                var isSel = ReferenceEquals(m, sel);
                m.Width = isSel
                    ? Math.Clamp(unit * 1.6, 96, 240)
                    : Math.Clamp(unit, 48, 200);
            }
        }));
    }

    /// <summary>分屏的标签宽度分配：窗格显示的标签（IsPaneActive）宽一点，其余压缩；固定标签固定窄宽。</summary>
    private static void ApplyGroupWidths(ObservableCollection<TabModel> group, double available)
    {
        var n = group.Count;
        if (n <= 0) return;
        foreach (var m in group.Where(m => m.IsPinned)) m.Width = 54;
        var unpinned = group.Where(m => !m.IsPinned).ToList();
        if (unpinned.Count == 0) return;
        if (available <= 0)
        {
            foreach (var m in unpinned) m.Width = 120;
            return;
        }
        var active = unpinned.Count(m => m.IsPaneActive);
        if (active == 0) active = 1;
        var unit = available / (unpinned.Count - active + 1.6 * active); // 显示的占 1.6 份
        foreach (var m in unpinned)
            m.Width = m.IsPaneActive
                ? Math.Clamp(unit * 1.6, 96, 240)
                : Math.Clamp(unit, 48, 200);
    }

    /// <summary>把焦点标签滚到可视区中央（无滚动条也能看到当前标签）。</summary>
    private void ScrollSelectedIntoView()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (_selected != null) ScrollModelIntoView(_selected);
        }));
    }

    /// <summary>把指定标签在其所属滚动区（单页 / 分屏左 / 分屏右）滚到可视区中央。</summary>
    private void ScrollModelIntoView(TabModel model)
    {
        ScrollViewer sc;
        IList<TabModel> seq;
        if (_splitActive && _splitLeftGroup.Contains(model))
        { sc = TabScrollerLeft; seq = _splitLeftGroup; }
        else if (_splitActive)
        { sc = TabScrollerRight; seq = _splitRightGroup; }
        else
        { sc = TabScroller; seq = _tabs; }
        var idx = seq.IndexOf(model);
        if (idx < 0) return;
        double x = 0;
        for (var i = 0; i < idx; i++) x += TabWidth(seq[i]) + 4;
        var w = TabWidth(model);
        var viewport = sc.ViewportWidth;
        var max = Math.Max(0, sc.ExtentWidth - viewport);
        var target = Math.Clamp(x - (viewport - w) / 2, 0, max);
        sc.ScrollToHorizontalOffset(target);
    }

    /// <summary>标签当前渲染宽度（NaN 时回退 120）。</summary>
    private static double TabWidth(TabModel m) => double.IsNaN(m.Width) ? 120 : m.Width;

    private void SelectTab(TabModel model)
    {
        // 激活历史（最新在前）：分屏左窗格默认显示"最近激活的"标签
        _recentActivation.Remove(model);
        _recentActivation.Insert(0, model);

        // 分屏中：点击标签只切换它所属窗格的显示，不退出分屏
        if (_splitActive)
        {
            if (!ReferenceEquals(model, _splitLeft) && !ReferenceEquals(model, _splitRight))
            {
                if (_splitLeftGroup.Contains(model)) _splitLeft = model;
                else if (_splitRightGroup.Contains(model)) _splitRight = model;
                UpdateSplitViews();
            }
            _selected = model; // 焦点（标题/地址栏/新标签归属）跟随最近点击的标签
            UpdateSplitTabBar();
            UpdateWindowTitle();
            UpdateAddressBar();
            UpdateToolbar();
            SyncLoadingProgress();
            RestartFindOnSelectedTab(); // 查找栏开着 → 新标签上继续查找
            UpdateStatusTextForSelectedTab();
            if (_agentOpen) AgentPanel.RefreshContext();
            return;
        }

        foreach (var m in _tabs)
        {
            m.IsSelected = ReferenceEquals(m, model);
            m.IsPaneActive = ReferenceEquals(m, model); // 高亮由 IsPaneActive 统一驱动
            m.View.Visibility = ReferenceEquals(m, model) ? Visibility.Visible : Visibility.Collapsed;
        }
        _selected = model;
        model.View.Resume(); // 挂起的标签立即唤醒（页面状态原样恢复）
        if (model.View.PendingUrl != null)
            model.View.EnsureInitialized(_userDataFolder); // 懒加载标签：选中才创建内核并导航待加载地址
        else
            model.View.NavigatePending(); // 普通新标签由 NewTab 自己带正确 URL 初始化，此处不可抢先（会抢先以空地址初始化成空白页）
        UpdateTabWidths();       // 焦点标签加宽、其余压缩
        ScrollSelectedIntoView(); // 保证焦点标签始终可见
        UpdateWindowTitle();
        UpdateAddressBar();
        UpdateToolbar();
        SyncLoadingProgress(); // 切到加载中的标签 → 进度条恢复推进；否则隐藏
        RestartFindOnSelectedTab(); // 查找栏开着 → 新标签上继续查找
        UpdateStatusTextForSelectedTab(); // 状态栏跟随新标签的加载状态
        if (_agentOpen) AgentPanel.RefreshContext();
    }

    private TabModel? ModelOf(BrowserTab view) => _tabs.FirstOrDefault(m => ReferenceEquals(m.View, view));

    /// <summary>所有标签（供全局功能遍历，如导入备份后广播设置）。</summary>
    public IReadOnlyList<TabModel> AllTabs() => _tabs;

    /// <summary>打开地址（书签 / 历史条目：当前标签跳转，无标签则新建）——与 Chrome 点书签一致。</summary>
    public void OpenUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return;
        if (_selected != null) _selected.View.Navigate(url);
        else NewTab(url);
    }

    /// <summary>在**新标签**里打开地址并切过去（密码库等"目标是别处"的调用：
    /// 不能顶掉用户当前正在看 / 正在填的页面）。</summary>
    public void OpenUrlInNewTab(string url)
    {
        if (string.IsNullOrEmpty(url)) return;
        NewTab(url);
    }

    /// <summary>当前活动窗口的页面地址与标题（书签"添加当前页"用）。</summary>
    public static (string Url, string Title) ActiveCurrentPage
    {
        get
        {
            var win = AllWindows.FirstOrDefault(w => w.IsActive) ?? AllWindows.FirstOrDefault();
            return win?._selected == null ? ("", "") : (win._selected.View.Url, win._selected.View.Title);
        }
    }

    /// <summary>当前选中标签的浏览器视图（供 Cookie 导入等取 CookieManager）。</summary>
    public BrowserTab? ActiveTab => _selected?.View;

    // ==================== 后台标签节流 ====================

    /// <summary>定期轮询：不可见标签挂起（省 CPU/内存，音频等无法挂起的自动退避），
    /// 可见标签唤醒。设置关闭时全部唤醒（保证不残留挂起状态）。</summary>
    private void ThrottleBackgroundTabs()
    {
        foreach (var m in _tabs)
        {
            var v = m.View;
            // 有跨形态后台任务在跑时一律不挂起（M6）：挂起会冻住渲染量测 / 轮询，任务会卡住
            if (!AppSettings.BackgroundThrottleEnabled || v.Visibility == Visibility.Visible || Nova.Browser.Shell.TaskRunner.HasActive)
                v.Resume();
            else
                _ = v.SuspendAsync(); // 内部有失败退避，无需 await
        }
    }

    // ==================== 一键清理（隐私） ====================

    /// <summary>确认后清除全部浏览数据（设置面板按钮 / Ctrl+Shift+Delete 共用）。
    /// 删除 Cookie、缓存、网站数据与浏览历史；当前打开的标签页不受影响。</summary>
    public static async Task RequestClearBrowsingDataAsync()
    {
        var msg = Locale.Get("Str.ClearDataMsg");
        if (MessageBox.Show(msg, Locale.Get("Str.ClearDataTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning)
            != MessageBoxResult.Yes) return;
        await ClearAllBrowsingDataAsync();
        HistoryStore.Clear(); // 一并清空浏览历史记录
        SitePermissions.Clear(); // 站点权限记忆属"站点数据"，一并清除
        PasswordStore.Clear(); // 密码库属"站点数据"，一并清除
        MessageBox.Show(Locale.Get("Str.DataCleared"), "Nova", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>清除所有窗口所有标签的 Cookie / 缓存 / 存储 / 历史等浏览数据。</summary>
    private static async Task ClearAllBrowsingDataAsync()
    {
        foreach (var w in AllWindows)
            foreach (var m in w._tabs)
                await m.View.ClearBrowsingDataAsync();
    }

    // ==================== 标签事件 → 刷新界面 ====================

    private void OnTabTitleChanged(object? sender, string title)
    {
        if (sender is not BrowserTab view) return;
        var model = ModelOf(view);
        if (model == null) return;
        model.Title = title;
        if (_splitActive && (ReferenceEquals(model, _splitLeft) || ReferenceEquals(model, _splitRight)))
            UpdatePaneTitles(); // 窗格标题栏跟着各自窗格的页面标题走
        if (ReferenceEquals(model, _selected)) UpdateWindowTitle();
    }

    private void OnTabUrlChanged(object? sender, string url)
    {
        if (ReferenceEquals(sender, _selected?.View)) UpdateAddressBar();
        ScheduleSessionSave(); // 导航变化 → 防抖保存会话（崩溃最多丢最后一次导航）
    }

    private void OnTabLoadingChanged(object? sender, bool loading)
    {
        if (!ReferenceEquals(sender, _selected?.View)) return;
        UpdateToolbar();
        if (loading)
        {
            ShowLoadingProgress();
            if (StatusBarBorder.Visibility == Visibility.Visible)
                StatusBarText.Text = Locale.Get("Str.Loading"); // 加载中：状态栏显示加载文案（悬停预览会覆盖）
        }
        else
        {
            CompleteLoadingProgress();
            if (StatusBarText.Text == Locale.Get("Str.Loading")) StatusBarText.Text = "";
        }
    }

    // ==================== 地址栏加载进度条 ====================

    /// <summary>页面开始加载：进度条从 0 缓慢逼近 90%（真实进度不可知，用时间推进给"在动"反馈）。</summary>
    private void ShowLoadingProgress()
    {
        LoadingProgressBar.Visibility = Visibility.Visible;
        LoadingProgressBar.Opacity = 1;
        // 阴影同色晕光：颜色跟随当前主题 Accent，避免黑影在浅色背景下显得脏
        var shadow = (DropShadowEffect?)LoadingProgressBar.Effect;
        if (shadow != null) { shadow.Color = ((System.Windows.Media.SolidColorBrush)ThemeManager.Brush("Accent")).Color; }
        LoadingProgressBar.BeginAnimation(OpacityProperty, null);
        LoadingProgressBar.BeginAnimation(FrameworkElement.WidthProperty, null);
        LoadingProgressBar.Width = 0;
        var target = Math.Max(20, ToolbarBorder.ActualWidth - 20);
        var anim = new DoubleAnimation(0, target * 0.9, TimeSpan.FromSeconds(8))
        { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        LoadingProgressBar.BeginAnimation(FrameworkElement.WidthProperty, anim);
    }

    /// <summary>页面加载完成：进度条冲到 100% 后淡出隐藏。</summary>
    private void CompleteLoadingProgress()
    {
        LoadingProgressBar.BeginAnimation(FrameworkElement.WidthProperty, null);
        var target = Math.Max(20, ToolbarBorder.ActualWidth - 20);
        var fill = new DoubleAnimation(LoadingProgressBar.Width, target, TimeSpan.FromMilliseconds(250));
        fill.Completed += (_, _) =>
        {
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(350));
            fade.Completed += (_, _) =>
            {
                LoadingProgressBar.Visibility = Visibility.Collapsed;
                LoadingProgressBar.Width = 0;
                LoadingProgressBar.Opacity = 1;
            };
            LoadingProgressBar.BeginAnimation(OpacityProperty, fade);
        };
        LoadingProgressBar.BeginAnimation(FrameworkElement.WidthProperty, fill);
    }

    /// <summary>切到非加载中的标签：进度条直接隐藏（不播完成动画，避免误导）。</summary>
    private void HideLoadingProgress()
    {
        LoadingProgressBar.BeginAnimation(FrameworkElement.WidthProperty, null);
        LoadingProgressBar.BeginAnimation(OpacityProperty, null);
        LoadingProgressBar.Visibility = Visibility.Collapsed;
        LoadingProgressBar.Width = 0;
        LoadingProgressBar.Opacity = 1;
    }

    /// <summary>切换标签后按当前标签的加载状态同步进度条。</summary>
    private void SyncLoadingProgress()
    {
        if (_selected?.View.IsLoading == true) ShowLoadingProgress();
        else HideLoadingProgress();
    }

    // ==================== 页面内查找栏（Ctrl+F） ====================

    /// <summary>Ctrl+F 开关：查找栏开着 → 关闭；关着 → 打开（用户要求"一次开、一次关"）。</summary>
    private void ShowFindBar()
    {
        if (FindPopup.IsOpen)
        {
            HideFindBar();
            return;
        }
        FindPopup.IsOpen = true;
        FindCount.Text = "";
        // Popup 打开后等一帧再聚焦：Popup 窗口就绪前 Focus 无效
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            FindBox.Focus();
            FindBox.SelectAll();
        });
        RunFind(); // 立即查找当前输入（通常为空 → 停旧会话）
    }

    /// <summary>关闭查找栏并停止查找（清除页面高亮）。</summary>
    private void HideFindBar()
    {
        FindPopup.IsOpen = false;
        _findDebounce.Stop();
        _selected?.View.FindStop();
    }

    /// <summary>防抖后执行查找（连续打字合并为一次）。</summary>
    private void RunFind()
    {
        _findDebounce.Stop();
        _findDebounce.Start();
    }

    /// <summary>切换标签后：查找栏仍开着时，在新标签上重新查找（保持高亮跟随当前页）。</summary>
    private void RestartFindOnSelectedTab()
    {
        if (!FindPopup.IsOpen) return;
        if (string.IsNullOrEmpty(FindBox.Text))
        {
            _selected?.View.FindStop();
            return;
        }
        _ = _selected?.View.FindStartAsync(FindBox.Text);
    }

    /// <summary>查找会话状态变化（匹配数/当前序号）→ 更新计数文案。</summary>
    private void OnTabFindStateChanged(object? sender, (int Count, int Index) e)
    {
        if (!ReferenceEquals(sender, _selected?.View)) return;
        FindCount.Text = e.Count <= 0 ? "0/0" : $"{Math.Max(e.Index, 1)}/{e.Count}";
    }

    private void FindBox_TextChanged(object sender, TextChangedEventArgs e) => RunFind();

    private void FindBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) _selected?.View.FindPrevious();
            else _selected?.View.FindNext();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            HideFindBar();
            e.Handled = true;
        }
    }

    private void FindPrevButton_Click(object sender, RoutedEventArgs e) => _selected?.View.FindPrevious();
    private void FindNextButton_Click(object sender, RoutedEventArgs e) => _selected?.View.FindNext();
    private void FindCloseButton_Click(object sender, RoutedEventArgs e) => HideFindBar();

    // ==================== 底部状态栏 ====================

    /// <summary>按设置与全屏状态刷新状态栏显隐（设置"外观"切换 / 全屏进出时调用）。</summary>
    private void UpdateStatusBarVisibility()
    {
        StatusBarBorder.Visibility = AppSettings.ShowStatusBar && !_isFullScreen
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>页面状态栏文本变化（链接悬停预览 URL / 等待资源等）：选中标签的文本才显示。</summary>
    private void OnTabStatusChanged(object? sender, string text)
    {
        // #region debug-point A:shell-decision
        if (!ReferenceEquals(sender, _selected?.View))
        {
            DebugReport.Post("A:shell-decision", "PT2 忽略：非选中标签", $"text=[{text}]", $"selectedUrl=[{_selected?.View?.Url}]");
            return;
        }
        if (StatusBarBorder.Visibility != Visibility.Visible)
        {
            DebugReport.Post("A:shell-decision", "PT2 忽略：状态栏隐藏", $"text=[{text}]", $"ShowStatusBar={AppSettings.ShowStatusBar}, isFullScreen={_isFullScreen}");
            return;
        }
        var display = string.IsNullOrEmpty(text) ? LoadingStatusText() : text;
        // B 站等页面会通过 window.status 反复推送同一条 URL（鼠标进出视频区域时内核还会重报）。
        // 若每次事件都无条件 Stop/Start，3 秒倒计时会被无限重置导致 URL 永不自动消失，
        // 因此仅当文本真正变化时才更新并重启超时计时。
        if (display == StatusBarText.Text)
        {
            DebugReport.Post("A:shell-decision", "PT2 跳过：文本未变（去重）", $"text=[{text}]");
            return;
        }
        StatusBarText.Text = display;
        if (!string.IsNullOrEmpty(display))
        {
            // 悬停 URL 自动消失（修复“卡住不消失”）：
            // 原实现每次事件都 Stop/Start，会把 3s 截止点无限顺延 —— 页面反复推送、
            // 或鼠标在相邻链接间快速轮换时，倒计时被不停重置，URL 永远到不了 3s 而卡住。
            // 现改为“锚定首次出现”：仅在定时器未在倒计时时才启动；同一批悬停 URL 从
            // 首次显示起 3s 后必然被 Tick 清空，重报/轮换不再顺延截止点。
            if (!_statusBarHideTimer.IsEnabled)
                _statusBarHideTimer.Start();
            DebugReport.Post("A:shell-decision", "PT2 更新显示；定时器仅空闲时启动(锚定首次出现)", $"text=[{text}]");
        }
        else
        {
            _statusBarHideTimer.Stop(); // 引擎已清空（鼠标移出）→ 停表
            DebugReport.Post("A:shell-decision", "PT2 清空文本并停止定时器", $"text=[{text}]");
        }
        // #endregion
    }

    /// <summary>加载中的状态文案（加载中 → "正在加载…"，否则空）。</summary>
    private string LoadingStatusText()
        => _selected?.View.IsLoading == true ? "正在加载…" : "";

    /// <summary>切换标签后同步状态栏（显示新标签的加载状态；悬停文本等再次悬停时更新）。</summary>
    private void UpdateStatusTextForSelectedTab()
    {
        if (StatusBarBorder.Visibility != Visibility.Visible) return;
        StatusBarText.Text = LoadingStatusText();
        // #region debug-point E:tab-switch
        DebugReport.Post("E:tab-switch", "PT4 切标签同步状态栏文本", $"text=[{StatusBarText.Text}]");
        // #endregion
    }

    private void OnTabNavigationStateChanged(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _selected?.View)) UpdateToolbar();
    }

    /// <summary>
    /// 页面渲染进程 / 浏览器进程崩溃：地址栏边框短暂变红提示 + 稍后自动刷新恢复。
    /// 浏览器进程崩溃时内核已不可用，Reload() 经 TryCore() 安全变为无操作（程序不跟着死），
    /// 新标签 / 新窗口会拉起新内核；渲染进程崩溃则页面自动恢复，几乎无感。
    /// </summary>
    private async void OnTabRenderProcessCrashed(object? sender, EventArgs e)
    {
        var old = AddressBarBorder.Background;
        AddressBarBorder.Background = ThemeManager.Brush("Danger");
        await Task.Delay(700);
        if (IsLoaded) AddressBarBorder.Background = old;
        // 稍等片刻再刷新：给崩溃页缓冲，避免连崩死循环
        await Task.Delay(500);
        (sender as BrowserTab)?.Reload();
    }

    private void UpdateWindowTitle()
    {
        var t = string.IsNullOrWhiteSpace(_selected?.Title) ? "Nova" : $"{_selected.Title} — Nova";
        Title = IsPrivate ? $"{t} · 私密" : t;
    }

    private void UpdateAddressBar()
    {
        if (_selected == null) return;
        if (!AddressBar.IsKeyboardFocusWithin)
        {
            // NTP 新标签页不显示内部 file:// 地址（Chrome/Maxthon 同款：空白 + 占位提示）
            var url = _selected.View.Url;
            AddressBar.Text = IsNtpUrl(url) ? "" : url;
        }
    }

    private void UpdateToolbar()
    {
        if (_selected == null)
        {
            BackButton.IsEnabled = ForwardButton.IsEnabled = false;
            RefreshButton.Content = "\uE72C";
            RefreshButton.ToolTip = Locale.Get("Str.Refresh");
            ReaderButton.Background = Brushes.Transparent;
            return;
        }
        var view = _selected.View;
        BackButton.IsEnabled = view.CanGoBack;
        ForwardButton.IsEnabled = view.CanGoForward;
        // 加载中显示"停止"，空闲显示"刷新"
        RefreshButton.Content = view.IsLoading ? "\uE711" : "\uE72C";
        RefreshButton.ToolTip = view.IsLoading ? Locale.Get("Str.Stop") : Locale.Get("Str.Refresh");
        // 阅读模式：当前标签在阅读模式时按钮点亮（高亮底）
        ReaderButton.Background = view.IsReaderMode
            ? ThemeManager.Brush("AccentSoft")
            : Brushes.Transparent;
        UpdateZoomLabel();
    }

    /// <summary>更新地址栏缩放百分比显示（当前标签的缩放比例；非 100% 时变主题色提示"被缩放过"）。</summary>
    private void UpdateZoomLabel()
    {
        var z = _selected?.View.ZoomFactor ?? 1.0;
        var pct = (int)Math.Round(z * 100);
        ZoomLabelText.Text = $"{pct}%";
        ZoomLabelText.Foreground = ThemeManager.Brush(pct == 100 ? "TextSecondary" : "Accent");
    }

    /// <summary>缩放变化：刷新百分比显示 + 记忆站点缩放（用户操作 / 站点套用都会走到这里）。</summary>
    private void OnTabZoomChanged(object? sender, double zoom)
    {
        if (sender is not BrowserTab tab) return;
        if (ReferenceEquals(tab, _selected?.View)) UpdateZoomLabel();
        var host = HostOf(tab.Url);
        if (host == null) return; // 非 http/https 不记忆
        if (Math.Abs(zoom - 1.0) < 0.001) AppSettings.SiteZooms.Remove(host);
        else AppSettings.SiteZooms[host] = zoom;
        AppSettings.Save(); // 缩放是低频操作，直接落盘
    }

    /// <summary>当前标签按系数缩放（Ctrl++ / Ctrl+- 用；1.0 表示重置）。</summary>
    private void ZoomCurrentTab(double factor)
    {
        if (_selected is not { } tab) return;
        if (Math.Abs(factor - 1.0) < 0.001) tab.View.ResetZoom();
        else tab.View.SetZoom(tab.View.ZoomFactor * factor);
    }

    /// <summary>地址栏缩放百分比点击：重置当前标签为 100%。</summary>
    private void ZoomLabel_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is { } tab) tab.View.ResetZoom();
    }

    /// <summary>工具栏缩放 + / −（与 Ctrl+加号 / Ctrl+减号 同一逻辑）。</summary>
    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => ZoomCurrentTab(1.1);
    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => ZoomCurrentTab(1 / 1.1);

    /// <summary>站点缩放记忆用的 host 键：http/https 返回域名；
    /// 本地 NTP 新标签页用固定键 "nova-ntp"；其余协议返回 null 不记忆。</summary>
    private static string? HostOf(string url)
    {
        try
        {
            var u = new Uri(url);
            if (u.Scheme is "http" or "https") return u.Host;
            if (u.Scheme == "file" && string.Equals(
                    Path.GetFileName(u.LocalPath), "ntp.html", StringComparison.OrdinalIgnoreCase))
                return "nova-ntp";
            return null;
        }
        catch { return null; }
    }

    /// <summary>阅读模式开关（工具栏按钮 / F9 共用）：阅读模式 ⇄ 原文。</summary>
    private async void ToggleReaderMode()
    {
        if (_selected is not { } tab) return;
        var view = tab.View;
        if (view.IsReaderMode)
        {
            view.ExitReaderMode();
        }
        else if (!await view.EnterReaderModeAsync())
        {
            // 提取失败（页面无可读正文）：按钮短暂变红提示，页面不动
            var old = ReaderButton.Background;
            ReaderButton.Background = ThemeManager.Brush("Danger");
            await Task.Delay(600);
            if (IsLoaded) ReaderButton.Background = old;
        }
    }

    // ==================== 多窗口 ====================

    /// <summary>新建一个主窗口（Ctrl+N / 标签移到新窗口共用）。</summary>
    public static MainWindow NewWindow()
    {
        var win = new MainWindow();
        win.Show();
        return win;
    }

    /// <summary>新建私密窗口（Ctrl+Shift+N）：独立临时数据目录，关闭即整体删除。
    /// 每个私密窗口持有独立的临时校园账号会话（可分别登录不同老师账号）。</summary>
    public static MainWindow NewPrivateWindow(string? initialUrl = null)
    {
        var win = new MainWindow { IsPrivate = true, InitialUrl = initialUrl };
        win._userDataFolder = CreatePrivateFolder();
        win.Campus = CampusAuth.CreateEphemeral(); // 独立校园会话：token 只存内存，关闭窗口即失效
        return win;
    }

    /// <summary>私密窗口专用数据目录：&lt;数据根目录&gt;\Private\&lt;随机&gt;（关闭窗口即清理）。</summary>
    private static string CreatePrivateFolder()
    {
        var dir = Path.Combine(App.DataRoot, "Private", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// 窗口内容加载完成（每个窗口只触发一次）：决定窗口的第一个标签。
    /// 首个窗口且未指定初始地址 → 恢复上次会话（崩溃 / 重启恢复全部标签）；
    /// 其余窗口 / 指定了地址（移动来的标签）→ 打开 NTP 或该地址。
    /// </summary>
    private void OnWindowLoaded()
    {
        // 私密窗口标识：工具栏徽标（IsPrivate 由工厂在构造后设置，需到 Loaded 再读）
        PrivateBadge.Visibility = IsPrivate ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatusBarVisibility(); // 按设置显示底部状态栏
        var url = InitialUrl;
        InitialUrl = null;
        // 私密窗口不恢复会话（不留浏览痕迹）；正常窗口按启动角色分流：
        if (!IsPrivate)
        {
            if (MainWindow.AllWindows.Count == 1)
            {
                // 首个窗口：本窗恢复第一个窗口的标签，其余窗口逐一重建。
                // url 非空 = 冷启动时被外部链接唤起 → 会话照常恢复，链接在其上再额外开一个标签。
                // （若此时跳过恢复只开这一个标签，600ms 后的全量会话落盘会把用户此前
                //   所有窗口的标签整体覆盖掉——点一个外部链接就把会话丢光。）
                OpenStartupSession(url);
                return;
            }
            if (StartupTabs != null && StartupTabs.Count > 0)
            {
                RestoreTabs(StartupTabs, StartupTabIndex ?? 0); // 第二、三个…窗口：恢复各自的标签组
                StartupTabs = null;
                return;
            }
        }
        NewTab(url);
    }

    /// <summary>
    /// 把标签移到新窗口：本窗口摘除（窗口没标签了整个关闭），新窗口打开同一地址。
    /// 跨窗口搬移 WebView2 实例不可靠（原生渲染 HWND 与宿主窗口绑定），
    /// 采用"重开"方案：新窗口新建标签导航到原地址——共享 UserDataFolder 所以
    /// Cookie / 登录态不丢，页面重新加载（滚动位置不保留，与主流浏览器拖出行为相当）。
    /// 拖出新建的窗口是非全屏、比源窗口小一点、位置错开（Ctrl+N 新窗口保持最大化）。
    /// </summary>
    private void MoveTabToNewWindow(TabModel model)
    {
        var url = model.View.PendingUrl ?? model.View.Url; // 懒标签用待导航地址
        if (string.IsNullOrEmpty(url)) url = null;
        // 先建新窗口再摘除源标签：若源窗口是唯一窗口，关闭时应用不会因"零窗口"而退出
        // 私密窗口拖出的新窗口也是私密（不把私密标签漏进正常窗口）
        var win = IsPrivate ? NewPrivateWindow(url) : new MainWindow { InitialUrl = url };
        win.WindowState = WindowState.Normal;                    // 拖出新建：非全屏
        win.WindowStartupLocation = WindowStartupLocation.Manual; // 用下面错开的位置
        win.Width = Math.Clamp(ActualWidth * 0.82, 800, 1280);
        win.Height = Math.Clamp(ActualHeight * 0.82, 520, 860);
        win.Left = Left + 56; // 与源窗口错开，避免完全重叠
        win.Top = Top + 56;
        win.Show();
        DetachTab(model);
    }

    /// <summary>摘除标签（不自动补 NTP）：窗口内没有标签了就关闭窗口。供"移动到新窗口"用。</summary>
    private void DetachTab(TabModel model)
    {
        if (ReferenceEquals(_dragTab, model)) _dragTab = null;
        var tab = model.View;
        tab.TitleChanged -= OnTabTitleChanged;
        tab.UrlChanged -= OnTabUrlChanged;
        tab.LoadingChanged -= OnTabLoadingChanged;
        tab.NavigationStateChanged -= OnTabNavigationStateChanged;
        tab.NewWindowRequested -= OnTabNewWindowRequested;
        tab.GestureCommand -= OnTabGestureCommand;
        tab.RenderProcessCrashed -= OnTabRenderProcessCrashed;
        tab.FindStateChanged -= OnTabFindStateChanged;
        tab.StatusChanged -= OnTabStatusChanged;
        tab.PageVisited -= OnTabPageVisited;

        var wasSelected = ReferenceEquals(_selected, model);
        var index = _tabs.IndexOf(model);
        _tabs.Remove(model);
        ContentHost.Children.Remove(tab);
        tab.Dispose();
        _recentActivation.Remove(model);

        // 分屏中摘除：从所属组移除；窗格当前标签换组内最近激活的；组空了 → 退出分屏
        if (_splitActive)
        {
            _splitLeftGroup.Remove(model);
            _splitRightGroup.Remove(model);
            if (ReferenceEquals(model, _splitLeft))
                _splitLeft = _recentActivation.FirstOrDefault(m => _splitLeftGroup.Contains(m))
                             ?? _splitLeftGroup.FirstOrDefault();
            if (ReferenceEquals(model, _splitRight))
                _splitRight = _recentActivation.FirstOrDefault(m => _splitRightGroup.Contains(m))
                              ?? _splitRightGroup.FirstOrDefault();
            if (ReferenceEquals(model, _selected))
                _selected = _splitLeft ?? _splitRight ?? _tabs.FirstOrDefault();
            if (_splitLeftGroup.Count == 0 || _splitRightGroup.Count == 0 || _splitLeft == null || _splitRight == null)
                ExitSplit();
            else
            {
                UpdateSplitViews();
                UpdateSplitTabBar();
                UpdateWindowTitle();
                UpdateAddressBar();
                UpdateToolbar();
            }
        }
        else if (wasSelected)
        {
            var next = index < _tabs.Count ? _tabs[index] : _tabs.LastOrDefault();
            if (next != null) SelectTab(next);
        }

        if (_tabs.Count == 0)
        {
            Close(); // 标签已随新窗口走，窗口没标签 → 整个窗口关闭
            return;
        }
        ScheduleSessionSave();
        UpdateTabWidths();
    }

    // ==================== 会话恢复（崩溃 / 重启后自动恢复全部标签） ====================

    /// <summary>
    /// 启动时自动恢复上次会话的全部窗口，无任何弹窗 / 提示条：
    /// 本窗恢复第一个窗口的标签，第二、三个…窗口逐一重建（各自的标签 + 固定状态）。
    /// 每个窗口里只有焦点标签真正加载网页，其余只显示保存的标题占位（懒加载），
    /// 点击才加载——冷启动不抢网络/CPU，大量标签也秒开。
    /// 无会话 / 仅剩单个 NTP（上次啥也没看）→ 打开空白 NTP。
    /// </summary>
    /// <param name="extraUrl">恢复之外还要额外打开的地址（冷启动被外部链接唤起时传入），
    /// 它会成为恢复完成后的当前标签。</param>
    private void OpenStartupSession(string? extraUrl = null)
    {
        var snap = SessionManager.Load();
        var wins = (snap?.Windows ?? new List<SessionWindow>())
            .Where(w => w.Tabs.Count > 0).ToList();
        if (wins.Count == 0)
        {
            NewTab(extraUrl); // 冷启动打开自己的新标签页（NTP），不是 Bing/Edge 页
            return;
        }

        var first = wins[0];
        // 上次所有窗口合起来只剩一个 NTP → 直接开空白页，不重建多窗
        if (wins.Count == 1 && first.Tabs.Count == 1 && IsNtpUrl(first.Tabs[0].Url))
        {
            NewTab(extraUrl);
            return;
        }

        RestoreTabs(first.Tabs, first.SelectedIndex); // 本窗恢复第一个窗口的标签
        for (var i = 1; i < wins.Count; i++)
            SpawnRestoredWindow(wins[i], i);         // 其余窗口逐一重建
        if (extraUrl != null) NewTab(extraUrl);      // 恢复完再开外部链接 → 它成为当前标签
    }

    /// <summary>在本窗恢复一组会话标签：只有焦点标签真正加载，其余懒加载占位；固定标签依次置最左。</summary>
    private void RestoreTabs(IReadOnlyList<SessionTab> tabs, int selectedIndex)
    {
        var focus = selectedIndex >= 0 && selectedIndex < tabs.Count ? selectedIndex : 0;
        TabModel? focusModel = null;
        var pinnedCount = 0; // 固定标签恢复时依次置到最左
        for (var i = 0; i < tabs.Count; i++)
        {
            var t = tabs[i];
            TabModel model;
            if (i == focus)
            {
                model = NewTab(t.Url, activate: false); // 焦点标签：真正加载
                focusModel = model;
            }
            else
                model = NewTab(t.Url, activate: false, lazyTitle: t.Title); // 其余：标题占位，点击才加载
            if (t.IsPinned)
            {
                model.IsPinned = true;
                var cur = _tabs.IndexOf(model);
                if (cur != pinnedCount) _tabs.Move(cur, pinnedCount);
                pinnedCount++;
            }
        }
        SelectTab(focusModel ?? _tabs[0]); // 激活焦点标签
    }

    /// <summary>重建会话中第 N 个（非首个）窗口：带上它自己的整组标签，尺寸/位置与主窗错开级联。</summary>
    private void SpawnRestoredWindow(SessionWindow w, int index)
    {
        var win = new MainWindow
        {
            StartupTabs = w.Tabs,
            StartupTabIndex = w.SelectedIndex
        };
        win.WindowState = WindowState.Normal;                    // 重建窗口：非全屏
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        win.Width = Math.Clamp(ActualWidth * 0.82, 800, 1280);
        win.Height = Math.Clamp(ActualHeight * 0.82, 520, 860);
        // 依次错位，避免与主窗 / 其它重建窗口完全重叠
        win.Left = Math.Max(0, Left) + 56 * (index + 1);
        win.Top = Math.Max(0, Top) + 56 * index;
        win.Show();
    }

    /// <summary>标签增删 / 导航变化时防抖保存会话（600ms 内合并多次变化）。每次触发的是全量快照（所有正常窗口）。</summary>
    private void ScheduleSessionSave()
    {
        if (IsPrivate) return; // 私密窗口不参与会话落盘
        _sessionSaveTimer ??= CreateSessionSaveTimer();
        _sessionSaveTimer.Stop();
        _sessionSaveTimer.Start();
    }

    private System.Windows.Threading.DispatcherTimer CreateSessionSaveTimer()
    {
        var timer = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromMilliseconds(600) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            // 会话保存绝不能把程序拖死（磁盘异常 / 内核崩溃后的属性访问等）
            try { SaveSessionNow(); }
            catch { /* 保存失败下次再保存 */ }
        };
        return timer;
    }

    /// <summary>取本窗口要写进会话的标签（分屏时左组在前、右组在后，顺序与用户所见一致）+ 选中索引。</summary>
    public (List<(string Url, string Title, bool IsPinned)> Tabs, int SelectedIndex) GetSessionTabs()
    {
        IEnumerable<TabModel> order = _splitActive
            ? _splitLeftGroup.Concat(_splitRightGroup)
            : _tabs;
        var tabs = new List<(string Url, string Title, bool IsPinned)>(_tabs.Count);
        var selIdx = 0;
        var i = 0;
        foreach (var m in order)
        {
            // 懒标签未加载时 View.Url 还是空，用待导航地址；阅读模式保存原网址（重启才能还原正文页）
            var u = m.View.SessionUrl;
            // NTP 地址含安装路径，保存时标准化为当前 NTP——exe 迁移/目录改名后仍能恢复
            u = IsNtpUrl(u) ? GetNtpUrl() : u;
            tabs.Add((u, m.Title, m.IsPinned));
            if (ReferenceEquals(m, _selected)) selIdx = i;
            i++;
        }
        return (tabs, selIdx);
    }

    /// <summary>
    /// 把"全部非私密窗口"的标签写进会话文件（全量快照，原子替换）。
    /// 任一窗口的变化都会触发——因此不管哪个窗口崩溃/被杀，session.json 里
    /// 都有所有窗口当时的完整标签（含固定状态），重启逐一重建。
    /// </summary>
    private void SaveSessionNow()
    {
        if (IsPrivate) return; // 私密浏览永不写入会话文件（不留痕迹）
        var data = AllWindows.Where(w => !w.IsPrivate)
                             .Select(w => w.GetSessionTabs()).ToList();
        SessionManager.Save(data);
    }

    // ==================== 界面事件 ====================

    // 分屏时标签栏右侧 "+" 在右窗格开新标签；单页模式正常新开
    private void AddTabButton_Click(object sender, RoutedEventArgs e)
    {
        if (_splitActive) NewTab(splitPaneLeft: false);
        else NewTab();
    }

    // 左窗格 "+"（仅分屏时显示）：在左窗格开新标签
    private void AddTabLeftButton_Click(object sender, RoutedEventArgs e) => NewTab(splitPaneLeft: true);

    private void TabChip_Click(object sender, MouseButtonEventArgs e)
    {
        // 拖拽中/刚结束拖拽：MouseUp 可能落在鼠标下方“被盖住”的卡片上触发选中，
        // 抢走被拖标签的焦点（Maxthon 语义：被拖卡片始终保持页面焦点）→ 屏蔽
        if (_dragTab != null || _tabDragActive) return;
        if ((DateTime.Now - _lastDragEndTime).TotalMilliseconds < 300) return;
        if (sender is Border { DataContext: TabModel model })
            SelectTab(model);
    }

    private void TabChip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { DataContext: TabModel model }) return;

        // 左键双击关闭标签（Maxthon 习惯）；固定标签不允许双击误关（只能中键/菜单/Ctrl+W 主动关）
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2)
        {
            if (!model.IsPinned) CloseTab(model);
            e.Handled = true;
            return;
        }

        // 左键单击：先选中，并进入拖拽候选（按住移动超过阈值 → 与相邻标签换位）。
        // 注意：拖拽起点必须挂在标签自身的 MouseDown 上，不能挂在外层 Border——
        // 模板内点击的鼠标事件不会可靠冒泡到 ItemsControl 外层（实测 Down 从未到达外层处理器）。
        if (e.ChangedButton == MouseButton.Left)
        {
            SelectTab(model);
            _dragStart = e.GetPosition(TabBarGrid);
            _dragTab = model;
            _tabDragActive = false;
            _dragCandidate = false;
            // 进入拖拽候选即与悬停轮询互斥：整个按住期间（含未越过阈值阶段）
            // 轮询彻底停转，避免拖到一半鼠标短暂停留时焦点被 2s 轮询抢走
            _hoverPollTimer.Stop();

            // 分屏时：鼠标捕获在 TabBarGrid（覆盖左右两段），否则捕获在 TabStrip
            if (_splitActive)
                TabBarGrid.CaptureMouse();
            else
                TabStrip.CaptureMouse();

            return; // 不吞事件，让点击/双击链路继续（TabChip_Click 仍会选中）
        }

        // 中键关闭标签（固定标签锁定：中键不可关，只能先取消固定）
        if (e.ChangedButton == MouseButton.Middle)
        {
            if (!model.IsPinned) CloseTab(model);
            e.Handled = true;
        }
    }

    private void TabCloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TabModel model })
            CloseTab(model);
    }

    private void BackButton_Click(object sender, RoutedEventArgs e) => _selected?.View.GoBack();
    private void ForwardButton_Click(object sender, RoutedEventArgs e) => _selected?.View.GoForward();

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        var view = _selected.View;
        if (view.IsLoading) view.Stop();
        else view.Reload();
    }

    private void HomeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        // 固定标签锁定：主页按钮不得把它的页面冲掉——改为开一个普通标签显示 NTP（与"关闭/手势拦 IsPinned"同一防线）
        if (_selected.IsPinned)
            NewTab(); // 新普通标签 = NTP
        else
            _selected.View.Navigate(GetNtpUrl()); // 主页 = NTP（新标签页），而非外部网站
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        // 模态打开：设置期间浏览器被压暗且不可点击（与登录/续期等对话框一致，避免"聚焦不回来"的层级问题）。
        // 保存后不自动关闭：用户可连续调整多项设置（如逐个配置多家厂商 Key），手动点标题栏 × 关闭。
        var win = new SettingsWindow { Owner = this, Campus = Campus };
        // 每次保存（窗口内即时应用）后刷新浏览器侧生效项
        win.SettingsApplied += OnSettingsWindowApplied;
        win.ShowDialog();
    }

    /// <summary>设置窗口"保存"成功回调：把变更实时应用到所有标签，无需重启。</summary>
    private void OnSettingsWindowApplied()
    {
        if (_selected != null && IsNtpUrl(_selected.View.Url))
            _selected.View.Navigate(GetNtpUrl()); // 主页 / 搜索引擎变化 → NTP 立即用新配置
        foreach (var m in _tabs)
        {
            _ = m.View.ApplyAdBlockSettingAsync();
            _ = m.View.ApplyPagePrefsAsync(); // 列宽 / 字号 / 字体 / 背景色调偏好实时生效
            m.View.ApplyPasswordAutosave();   // 密码自动保存开关实时生效
            m.View.ApplyReaderPrefs();        // 阅读模式配色 / 栏宽 / 字号偏好实时生效（非阅读页内部直接返回）
        }
        UpdateStatusBarVisibility(); // 设置"外观"的状态栏开关实时生效
    }

    private static bool IsNtpUrl(string? url)
        => url != null && url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)
           && url.Contains("ntp.html", StringComparison.OrdinalIgnoreCase);

    // ==================== 窗口控制（自定义标题栏） ====================

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowMinimizeMemory.Remember(this);
        WindowState = WindowState.Minimized;
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
        UpdateWindowButtons();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState != WindowState.Minimized) WindowMinimizeMemory.Forget(this);
        UpdateWindowButtons();
        // 渲染级优化：窗口最小化时没有渲染需求，暂停悬停轮询省 CPU；还原时恢复
        if (WindowState == WindowState.Minimized)
            _hoverPollTimer.Stop();
        else if (!_hoverPollTimer.IsEnabled)
            _hoverPollTimer.Start();
    }

    /// <summary>
    /// 同步最大化/还原按钮图标：除了点按钮，双击标题栏 / 贴边吸附最大化时也要跟着变。
    /// </summary>
    private void UpdateWindowButtons()
    {
        var maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? Locale.Get("Str.Restore") : Locale.Get("Str.Maximize");
    }

    // ==================== 任务栏图标（无边框窗口专用） ====================

    /// <summary>
    /// WindowStyle=None 时 WPF 不会把 Window.Icon 应用到窗口句柄（无标题栏），
    /// 任务栏 / Alt+Tab 因此显示空白或默认图标——这就是"看不到图标"的原因。
    /// 这里在窗口句柄创建后，用 WM_SETICON 把 exe 里嵌的 Nova 图标强制挂到窗口上。
    /// </summary>
    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;

        // 挂接窗口消息处理（最大化不遮任务栏）
        var source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);

        // 无边框窗口首次最大化（XAML WindowState=Maximized）时 WM_GETMINMAXINFO 可能
        // 未及拦截，窗口超出工作区、底部露出背景色（黑色条）。挂接后再触发一次
        // "Normal→Maximized"，确保最大化矩形 = 工作区（任务栏可见）。
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
        }

        // Win11 无边框窗口默认画 accent 蓝色边框，且本机实测 DWMWA_BORDER_COLOR（染色/隐框）完全无效。
        // 终极方案：WM_NCCALCSIZE 返回 0 让客户区覆盖整个窗口，系统边框根本不绘制
        // （蓝框消失；最大化时边框不再占空间，与任务栏的间隙也消失）；
        // 去框代价是左右下边缘被 WebView2 子窗口吃掉无法缩放 →
        // ResizeMouseHook 用全局鼠标钩子在边缘发 WM_NCLBUTTONDOWN+HT* 找回四边缩放。
        var cornerPref = 2; // DWMWCP_ROUND：Win11 圆角
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
        _resizeHook = new ResizeMouseHook(this);

        // 全局键盘钩子：截图热键（默认 F1）全局生效——Nova 运行中任意软件前台都唤起选区截图
        // （Snipaste 式，Nova 最小化/后台也能用）；悬停贴图按 Esc 即删。其余热键仅 Nova 前台响应。
        // 必须在图标提取之前创建——图标那段有多个 return 早退，会跳过钩子安装。
        // 仅在钩子回调里判断前台/光标归属，其他按键一律放行，不干扰别的软件。
        _keyboardHook = new KeyboardHook(hwnd)
        {
            CaptureHotkey = () =>
            {
                // 全局独占该键：前台窗 / 主窗(Primary) 始终吞掉它 → 聚焦的 WebView2 与其他软件
                // 都收不到该键（按 F1 不会再跳到内核帮助/Microsoft 首页）。主窗恒为兜底，
                // 保证任意时刻（含首次按下）至少有一个窗口可靠吞键，不会出现"第1次按无效"。
                // 只弹一个截图窗：主窗兜底（多窗口防重，首个返回 true 的窗口生效）。
                bool swallow = IsActive || Primary == this;
                if (swallow && !_captureOpen && _selected != null) StartRegionCapture();
                return swallow;
            },
            RecordingHotkey = () =>
            {
                // 与截图热键同为全局独占键（Nova 在后台也吞掉，防止 F2 漏给其他软件）
                bool swallow = IsActive || Primary == this;
                if (!swallow) return false;
                // 录制中再按 F2 = 结束并保存（工业标准的"开关式"录屏热键；控制条上也有按钮）
                if (_recorder != null) { StopRecording(); return true; }
                if (!_recordingOpen && !_captureOpen && _selected != null) StartRegionRecording();
                return true;
            },
            SplitHotkey = () =>
            {
                if (!IsActive && Primary != this) return false;
                ToggleSplit();
                return true; // 吞掉 F10（分屏开关），网页收不到
            },
            ReaderHotkey = () =>
            {
                if (!IsActive && Primary != this) return false;
                ToggleReaderMode();
                return true; // 吞掉 F9（阅读模式开关），网页收不到
            },
            AgentHotkey = () =>
            {
                if (!IsActive) return false;
                Dispatcher.BeginInvoke(() => SetAgentPanel(!_agentOpen));
                return true; // 吞掉 Ctrl+Shift+A（AI 助手侧栏），网页收不到
            },
            FullScreenHotkey = () =>
            {
                if (!IsActive && Primary != this) return false;
                ToggleFullScreen();
                return true; // 吞掉 F11（全屏开关），网页收不到（WebView2 聚焦时 WPF 路由收不到，走全局钩子）
            },
            ReopenTabHotkey = () =>
            {
                if (!IsActive && Primary != this) return false;
                ReopenClosedTab();
                return true; // 吞掉 Ctrl+Shift+T（重新打开已关闭标签），网页收不到（WebView2 聚焦时也可靠）
            },
            FindHotkey = () =>
            {
                if (!IsActive && Primary != this) return false;
                ShowFindBar();
                return true; // 吞掉 Ctrl+F（页面内查找），网页收不到（WebView2 聚焦时也可靠）
            },
            HistoryHotkey = () =>
            {
                if (!IsActive && Primary != this) return false;
                // 延迟到消息循环再开/关：钩子回调里直接 Show 带 WindowChrome 的历史窗口，
                // 会触发 WindowChromeWorker._ExtendGlassFrame 的 NullReferenceException（WPF 时序 bug）。
                Dispatcher.BeginInvoke(() => ToggleHistoryWindow()); // Ctrl+H：开→关、关→开
                return true; // 吞掉 Ctrl+H（打开/关闭历史记录），网页收不到（WebView2 聚焦时也可靠）
            },
            ZoomInHotkey = () =>
            {
                if (!IsActive && Primary != this) return false;
                ZoomCurrentTab(1.1); // Ctrl++：页面放大
                return true;
            },
            ZoomOutHotkey = () =>
            {
                if (!IsActive && Primary != this) return false;
                ZoomCurrentTab(1.0 / 1.1); // Ctrl+-：页面缩小
                return true;
            },
            ZoomResetHotkey = () =>
            {
                if (!IsActive && Primary != this) return false;
                ZoomCurrentTab(1.0); // Ctrl+0：缩放重置 100%
                return true;
            },
            PrintHotkey = () =>
            {
                if (!IsActive && Primary != this) return false;
                if (_selected is { } t) t.View.Print(); // Ctrl+P：打印当前页面
                return true;
            },
            PhoneInputHotkey = () =>
            {
                // 教案/练习单/讲评等 Nova 子窗口在前台时也能唤起；
                // 以"当前激活的 Nova 窗口"为 Owner，二维码才不会被该模块窗口盖住。
                if (!IsActive && Primary != this) return false;
                var active = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
                PhoneInputWindow.ShowOrActivate(active ?? Primary ?? this);
                return true; // 吞掉 Ctrl+Alt+K，网页收不到
            },
            DevToolsHotkey = () =>
            {
                if (!IsActive && Primary != this) return false;
                if (_selected is { } t) t.View.OpenDevTools(); // F12：开发者工具
                return true;
            },
            // Esc：查找栏开着先关查找栏；悬停贴图光标下再删贴图；全屏时退出全屏。
            // 都不命中则放行给网页（如视频退出全屏等网页自带 Esc 行为）。
            EscapePressed = () =>
            {
                if (FindPopup.IsOpen) { HideFindBar(); return true; } // 查找栏优先关（Chrome 习惯）
                if (TryDeletePostitUnderCursor()) return true;
                if (_isFullScreen) { ToggleFullScreen(); return true; }
                return false;
            }
        };

        // 任务栏图标
        try
        {
            var exe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
            if (exe == null) return;
            var handles = new IntPtr[1];
            var ids = new uint[1];
            if (PrivateExtractIcons(exe, 0, 32, 32, handles, ids, 1, 0) != 1 || handles[0] == IntPtr.Zero)
                return;
            _windowIcon = handles[0];
            _ = SendMessage(hwnd, WM_SETICON, ICON_SMALL, _windowIcon);
            _ = SendMessage(hwnd, WM_SETICON, ICON_BIG, _windowIcon);
        }
        catch
        {
            // 图标设置失败不影响浏览器使用
        }
    }

    /// <summary>
    /// 无边框窗口最大化时默认覆盖全屏（含任务栏），这里拦截 WM_GETMINMAXINFO
    /// 把最大化区域限制为当前显示器的工作区（屏幕 - 任务栏）。
    /// </summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_NCCALCSIZE && wParam == (IntPtr)1)
        {
            // 客户区 = 整个窗口矩形：系统边框（含 Win11 accent 蓝框）完全不绘制，
            // 最大化时边框也不再占空间（与任务栏零间隙）。四边缩放由 ResizeMouseHook 补偿。
            handled = true;
            return IntPtr.Zero;
        }
        else if (msg == WM_NCACTIVATE)
        {
            // 无边框窗口不需要 DWM 更新非客户区激活状态。
            // 不处理会导致子窗口（如 HistoryWindow）弹出时 DWM 绘制默认边框（白边），
            // 切换最大化/还原才会触发完整重绘消除白边。
            handled = true;
            return new IntPtr(1); // TRUE = 非客户区无需更新
        }
        if (msg == WM_GETMINMAXINFO)
        {
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            // 限制最小窗口尺寸，防止把窗口拖成一个点（handled=true 会绕过 WPF 自身的
            // MinWidth/MinHeight 应用，必须在这里显式设置；DIP→物理像素按当前 DPI 缩放）
            var dpi = VisualTreeHelper.GetDpi(this);
            mmi.ptMinTrackSize.X = (int)(MinWidthDip * dpi.DpiScaleX);
            mmi.ptMinTrackSize.Y = (int)(MinHeightDip * dpi.DpiScaleY);
            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(monitor, ref mi))
                {
                    // 全屏：最大化区域 = 整个显示器（覆盖任务栏）；否则 = 工作区（任务栏可见）
                    var r = _isFullScreen ? mi.rcMonitor : mi.rcWork;
                    mmi.ptMaxSize.X = r.Width;
                    mmi.ptMaxSize.Y = r.Height;
                    mmi.ptMaxPosition.X = r.Left;
                    mmi.ptMaxPosition.Y = r.Top;
                }
            }
            Marshal.StructureToPtr(mmi, lParam, true);
            handled = true;
        }
        else if (msg == WM_NCHITTEST)
        {
            // WindowChrome 的 ResizeBorderThickness 在部分环境（Win11/DPI）不生效，
            // 手动处理命中测试：窗口非最大化时，四边 10px / 四角作为缩放热区，其余交给 WindowChrome。
            if (WindowState == WindowState.Normal)
            {
                var lp = lParam.ToInt64();
                var sx = (short)(lp & 0xFFFF);
                var sy = (short)((lp >> 16) & 0xFFFF);
                if (GetWindowRect(hwnd, out var rc))
                {
                    var x = sx - rc.Left;
                    var y = sy - rc.Top;
                    var w = rc.Right - rc.Left;
                    var h = rc.Bottom - rc.Top;
                    const int edge = 10; // 缩放热区宽度（物理像素）
                    const int corner = 16; // 角区边长：角比对角线拖拽的入口，比边带大方才好抓（与 ResizeMouseHook 的下两角一致）
                    var l = x <= edge;
                    var t = y <= edge;
                    var r = x >= w - edge;
                    var b = y >= h - edge;
                    var lCorner = x <= corner;
                    var tCorner = y <= corner;
                    var rCorner = x >= w - corner;
                    var bCorner = y >= h - corner;
                    if (lCorner && tCorner) { handled = true; return new IntPtr(HTTOPLEFT); }
                    if (rCorner && tCorner) { handled = true; return new IntPtr(HTTOPRIGHT); }
                    if (lCorner && bCorner) { handled = true; return new IntPtr(HTBOTTOMLEFT); }
                    if (rCorner && bCorner) { handled = true; return new IntPtr(HTBOTTOMRIGHT); }
                    if (l) { handled = true; return new IntPtr(HTLEFT); }
                    if (r) { handled = true; return new IntPtr(HTRIGHT); }
                    if (t) { handled = true; return new IntPtr(HTTOP); }
                    if (b) { handled = true; return new IntPtr(HTBOTTOM); }
                }
            }
        }
        else if (msg == WM_NCLBUTTONDOWN && wParam == HTCAPTION)
        {
            // 最大化时按住标题栏拖动会被 Windows“还原并跟随”，破坏全屏；
            // 这里吞掉 WM_NCLBUTTONDOWN：全屏下标题栏拖动无反应，保持最大化。
            if (WindowState == WindowState.Maximized)
            {
                handled = true;
                return IntPtr.Zero;
            }
        }
        else if (msg == WM_NCLBUTTONDBLCLK && wParam == HTCAPTION)
        {
            // 标题栏右侧空白区双击：最大化/还原（标准 Windows 行为）
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            UpdateWindowButtons();
            handled = true;
        }
        else if (msg == WM_COPYDATA)
        {
            // 设为默认浏览器后，外部 http/https 链接由"第二个实例"经 WM_COPYDATA 转交到这里：
            // 立刻同步拷贝出 URL（lpData 仅在消息处理期间有效），并同步完成置前。
            if (Marshal.PtrToStructure<COPYDATASTRUCT>(lParam) is { } cds
                && cds.cbData > 0 && cds.lpData != IntPtr.Zero)
            {
                var url = Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2)?.TrimEnd('\0');
                if (!string.IsNullOrWhiteSpace(url))
                {
                    // 置前必须在本条消息的处理过程中同步做完：此刻发送方（持有前台权限的
                    // 那个进程）还被 SendMessage 阻塞着，它刚授予的权限仍然有效。
                    // 若挪进 BeginInvoke，等回到消息队列时对方已退出、授权失效，
                    // Activate() 就会被系统静默拒绝——表现就是任务栏闪一下、窗口不前置。
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    if (!IsVisible) Show();
                    Activate();

                    // 双击桌面图标（没有 URL）时，第二个实例只发「激活」指令：
                    // 把已有窗口叫到前台即可，不再新建标签。
                    if (url == "nova:activate") { handled = true; return IntPtr.Zero; }

                    // 建标签本身较重，仍回队列执行（置前已完成，不受影响）。
                    // 外部链接必须新开标签：OpenUrl 的语义是「当前标签跳转」，用在这里会顶掉用户当前页面。
                    Dispatcher.BeginInvoke(new Action(() => NewTab(url)));
                }
            }
            handled = true;
            return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    /// <summary>WM_COPYDATA 数据块（与 App.xaml.cs 发送端一致）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    private const int WM_SETICON = 0x0080;
    private const int WM_COPYDATA = 0x004A;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_NCACTIVATE = 0x0086;
    private const int WM_NCCALCSIZE = 0x0083;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_NCLBUTTONDBLCLK = 0x00A3;
    // WM_NCHITTEST 命中代码：四边/四角缩放热区
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;
    /// <summary>标签栏高度（XAML 中 DockPanel Height=38），双击处理的作用范围。</summary>
    private const int TabBarHeight = 40;

    /// <summary>窗口最小尺寸（DIP）：保证标签栏+工具栏+至少一条网页内容可显示，防拖成一个点。</summary>
    private const double MinWidthDip = 480;
    private const double MinHeightDip = 320;
    private static readonly IntPtr ICON_SMALL = new(0);
    private static readonly IntPtr ICON_BIG = new(1);
    private static readonly IntPtr HTCAPTION = new(2);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PrivateExtractIcons(string lpszFile, int nIconIndex, int cxIcon, int cyIcon,
        [Out] IntPtr[] phicon, [Out] uint[] piconid, uint nIcons, uint nicolors);

    // ---- WM_GETMINMAXINFO：无边框窗口最大化时不遮盖任务栏 ----

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // 虚拟屏幕物理矩形（多显示器：坐标可含负值），全屏截图用
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;

    

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    private void AddressBar_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) NavigateFromAddressBar();
    }

    private void AddressBar_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
        => AddressBar.SelectAll();

    private void NavigateFromAddressBar()
    {
        var text = AddressBar.Text.Trim();
        if (_selected == null || text.Length == 0) return;
        _selected.View.Navigate(text);
    }

    // ==================== 新窗口请求 → 新标签页 ====================

    private void OnTabNewWindowRequested(object? sender, (string Url, bool Activate) e) => NewTab(e.Url, e.Activate);

    // ==================== 鼠标手势（按住右键画线） ====================

    /// <summary>
    /// 手势动作：←后退 →前进 ↓刷新 ↑停止 ↓→关闭标签 ↑↓新建标签。
    /// 动作是手势所在的标签页发起的，先选中它再执行，保证"在哪个页画手势就作用哪个页"。
    /// </summary>
    private void OnTabGestureCommand(object? sender, string action)
    {
        if (sender is not BrowserTab view) return;
        var model = ModelOf(view);
        if (model == null) return;

        switch (action)
        {
            case "back":
                SelectTab(model);
                view.GoBack();
                break;
            case "forward":
                SelectTab(model);
                view.GoForward();
                break;
            case "reload":
                SelectTab(model);
                view.Reload();
                break;
            case "stop":
                SelectTab(model);
                view.Stop();
                break;
            case "close":
                if (!model.IsPinned) CloseTab(model); // 固定标签锁定：手势不能关
                break;
            case "newtab":
                NewTab();
                break;
            case "logout":
                SelectTab(model);
                _ = QuickLogoutAsync();
                break;
            case "nova-board-split":
                // 板书底部「分栏」＝ F10：板书留在右边，左边回到教材 / 上一页
                SelectTab(model);
                ToggleSplit();
                break;
            case "nova-board-shot":
                // 板书底部「截图」＝ F1 框选截图；截完回板书点「粘贴」就能铺上黑板
                SelectTab(model);
                if (!_captureOpen) StartRegionCapture();
                break;
            case "nova-board-fullscreen":
                // 板书里的「全屏」＝ F11：整个 Nova 窗口全屏 / 退出全屏
                SelectTab(model);
                ToggleFullScreen();
                break;
            case "nova-board-lesson":
                // 板书底部「回课件」：回到刚才藏起来的全屏课件播放页
                ReturnToLesson();
                break;
            case "nova-tour:small-exam":
                // 教程页 →「打开小考线，开始界面引导」
                SelectTab(model);
                _ = StartSmallExamTourAsync();
                break;
            case "nova-tour:auto-mark":
                // 教程页 →「打开自动阅卷，开始界面引导」
                SelectTab(model);
                _ = StartAutoMarkTourAsync();
                break;
        }
    }

    /// <summary>工具栏手机图标：打开手机端入口二维码（关掉窗口也能继续使用）。</summary>
    private void PhoneInputButton_Click(object sender, RoutedEventArgs e)
        => PhoneInputWindow.ShowOrActivate(this);

    /// <summary>画圈快速退出登录（电脑右键画圈 / 一体机单指画圈）：不弹确认框，直接退出。</summary>
    private async Task QuickLogoutAsync()
    {
        if (!Campus.IsLoggedIn)
        {
            RecordingToastWindow.ShowInfo(Locale.Get("Str.QuickLogoutNone"), "");
            return;
        }

        var who = string.IsNullOrEmpty(Campus.RealName) ? Campus.Phone : Campus.RealName;
        await Campus.LogoutAsync();          // Campus.Changed 会刷新人头按钮
        RecordingToastWindow.ShowInfo(Locale.Get("Str.QuickLogoutDone"), who);
    }

    // ==================== 资源嗅探 ====================

    /// <summary>「教学 ▾」下拉：教学工作台 + 按“备课 / 上课 / 作业与考试 / 资源”分组的入口。
    /// 低频入口从工具栏收进菜单，既省出地址栏宽度，也避免与截图/下载等常用图标混淆。</summary>
    private void TeachingButton_Click(object sender, RoutedEventArgs e)
    {
        // 教学平台整体纳入校园账号门禁：未登录先弹登录，取消则不展开菜单
        if (!TeachingPopup.IsOpen && !TeachingGate.EnsureLogin(this, Campus)) return;
        TeachingPopup.IsOpen = !TeachingPopup.IsOpen;
    }

    private void TeachingMenuWorkbench_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        new TeachingWorkbenchWindow(this).Show();
    }

    private void TeachingMenuLesson_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        new LessonStudioWindow(this).Show();
    }

    private void TeachingMenuWholeLesson_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        new WholeLessonWindow(this).Show();
    }

    private void TeachingMenuPlan_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        new TeachingDocWindow(this, TeachingDocKind.LessonPlan).Show();
    }

    private void TeachingMenuSheet_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        new TeachingDocWindow(this, TeachingDocKind.Worksheet).Show();
    }

    private void TeachingMenuTools_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        ClassroomToolsWindow.ShowOrActivate(this);
    }

    /// <summary>「教学 ▾ → 板书」：在标签里打开独立黑板，可单独用，也可再手动分屏。</summary>
    private void TeachingMenuBoard_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        OpenBlackboardTab(split: false);
    }

    /// <summary>「教学 ▾ → 教材 + 板书」：左边教材 PDF、右边板书，一键左右分屏。</summary>
    private void TeachingMenuBoardSplit_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        OpenBlackboardTab(split: true);
    }

    /// <summary>
    /// 打开独立板书标签。split=true 时先保证左边是教材 PDF（当前页不是 PDF 就自动打开最近改过的那本），
    /// 再让板书占右半屏；教材在左、板书在右，和纸质课本 + 黑板的上课方式一致。
    /// </summary>
    private void OpenBlackboardTab(bool split)
    {
        if (split)
        {
            if (_splitActive) ExitSplit();
            if (!IsPdfUrl(_selected?.View.Url ?? ""))
            {
                var pdf = NewestTextbookPdf();
                if (pdf.Length > 0) NewTab(new Uri(pdf).AbsoluteUri, activate: true);
            }
        }
        var path = WholeLessonHtml.SaveBlackboardPage();
        var board = NewTab(new Uri(path).AbsoluteUri, activate: true);
        if (!split) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(() => EnterSplit(board)));
    }

    private static bool IsPdfUrl(string url)
        => url.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
           || url.Contains(".pdf?", StringComparison.OrdinalIgnoreCase);

    /// <summary>教材目录里最近改过的那本 PDF：一键「教材 + 板书」时默认打开它。</summary>
    private static string NewestTextbookPdf()
    {
        try
        {
            var root = TextbookDownloader.TextbooksRoot();
            if (!Directory.Exists(root)) return "";
            return Directory.EnumerateFiles(root, "*.pdf", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault() ?? "";
        }
        catch { return ""; }
    }

    // ==================== 整课播放 ↔ 板书 ====================

    /// <summary>
    /// 取（或新建）板书标签：整课播放里的「拍照 / 板书」用它。
    /// activate=false 时在后台准备，不打断正在投屏的播放页。
    /// </summary>
    public BrowserTab? EnsureBoardTab(bool activate)
    {
        var existing = _tabs.FirstOrDefault(t => BrowserTab.IsBoardPage(t.View.Url));
        if (existing is not null)
        {
            if (activate) SelectTab(existing);
            return existing.View;
        }
        var path = WholeLessonHtml.SaveBlackboardPage();
        var model = NewTab(new Uri(path).AbsoluteUri, activate);
        return model.View;
    }

    /// <summary>整课播放点侧边「板书」：切到板书标签，先把全屏播放器藏起来（回来还是那一页）。</summary>
    public void ShowBoardForPlayback()
    {
        EnsureBoardTab(activate: true);
        LessonPlayerWindow.Current?.HideForBoard();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        // 课件库 / 备课包这些窗口是主窗的从属窗口：WPF 里从属窗口永远压在宿主之上，
        // 光给主窗置顶挡不住它们 → 板书期间先收起来，回课件时原样放回。
        HideTeachingWindowsForBoard();
        Topmost = true;
        Activate();
    }

    /// <summary>板书期间被收起来的窗口（回课件时原样放回）。</summary>
    private readonly List<Window> _boardHidden = new();

    private void HideTeachingWindowsForBoard()
    {
        if (_boardHidden.Count > 0) return;
        foreach (Window w in Application.Current.Windows)
        {
            if (ReferenceEquals(w, this) || w is LessonPlayerWindow || w is MainWindow) continue;
            if (!w.IsVisible || w.Topmost) continue;   // 课堂工具 / 钉图这些本来就该浮在上面
            // 只收「主窗的从属窗口」和几个没有归属的备课 / 课件窗口，别误伤别的应用窗口
            var teaching = w is CoursewareLibraryWindow or LessonPackWindow or LessonStudioWindow
                or WholeLessonWindow or ClassroomReviewWindow
                or ExamGroupWindow or QuestionBankWindow or SharedLibraryWindow;
            if (!teaching && !ReferenceEquals(w.Owner, this)) continue;
            try
            {
                w.Hide();
                _boardHidden.Add(w);
            }
            catch { /* 正在关闭的窗口忽略 */ }
        }
    }

    private void RestoreTeachingWindowsAfterBoard()
    {
        foreach (var w in _boardHidden)
        {
            try { w.Show(); } catch { /* 已关闭 */ }
        }
        _boardHidden.Clear();
    }

    /// <summary>板书里点「回课件」：把刚才藏起来的全屏播放器重新显示出来。</summary>
    private void ReturnToLesson()
    {
        Topmost = false;
        RestoreTeachingWindowsAfterBoard();
        var player = LessonPlayerWindow.Current;
        if (player is null || !player.IsLoaded)
        {
            MessageBox.Show(this,
                "现在没有正在播放的课件。\n\n从课件库或讲评里点播放后，板书里的「回课件」就能回到那一页。",
                "回课件", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        player.ReturnFromBoard();
    }

    private void TeachingMenuLibrary_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        new CoursewareLibraryWindow(this).Show();
    }

    private void TeachingMenuReview_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        new ClassroomReviewWindow(this).Show();
    }

    private void TeachingMenuAutoMark_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        AutoMarkButton_Click(sender, e);
    }

    private void TeachingMenuSmallExam_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        SmallExamButton_Click(sender, e);
    }

    /// <summary>「教学 ▾ → 班级管理和名册」：班级库、名册与家长绑定（缺考也能发码）。</summary>
    private void TeachingMenuRoster_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        new ClassRosterWindow(this).Show();
    }

    private void TeachingMenuSniffer_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        SnifferButton_Click(sender, e);
    }

    /// <summary>「教学 ▾ → 下载本页教材」：电子课本页面一键换明文 PDF。</summary>
    private void TeachingMenuTextbook_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        if (_selected == null) return;
        new TextbookDownloadWindow(this, _selected.View).Show();
    }

    private void SnifferButton_Click(object sender, RoutedEventArgs e) => OpenSniffer();

    /// <summary>打开资源嗅探窗口：列出当前页面的图片/视频/音频，可带 Cookie/Referer 一键下载。</summary>
    public void OpenSniffer()
    {
        if (_selected == null) return;
        new ResourceSnifferWindow(this, _selected.View, _selected.View.Url).Show();
    }

    // ==================== 校园账号 ====================

    // 状态点/文字颜色：已登录绿、管理员橙、未登录灰
    private static readonly Brush AccountActiveBrush = new SolidColorBrush(Color.FromRgb(0x3D, 0xBE, 0x6A));
    private static readonly Brush AccountAdminBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0xA0, 0x30));

    /// <summary>刷新工具栏账号按钮：图标 + 状态文字 + 颜色状态点，一眼看出是否登录、登录的是谁。</summary>
    private void UpdateAccountButton()
    {
        try
        {
            string label;
            Brush color;
            if (!Campus.IsLoggedIn)
            {
                label = Locale.Get("Str.NotLoggedIn");
                color = (Brush)FindResource("Theme.TextFaint");
                if (TeachingPopup.IsOpen) TeachingPopup.IsOpen = false; // 退出登录后教学入口立即关闭
            }
            else if (Campus.IsAdminAccount)
            {
                label = string.IsNullOrEmpty(Campus.RealName)
                    ? (string.IsNullOrEmpty(Campus.Phone) ? Locale.Get("Str.AdminRole") : Campus.Phone)
                    : Campus.RealName;
                color = AccountAdminBrush;
            }
            else
            {
                label = string.IsNullOrEmpty(Campus.RealName)
                    ? (string.IsNullOrEmpty(Campus.OrgName) ? Campus.Phone : Campus.OrgName)
                    : Campus.RealName;
                color = AccountActiveBrush;
            }
            AccountLabel.Text = label;
            AccountButton.Foreground = color;   // 图标与文字随状态变色
            AccountDot.Fill = color;
            AccountButton.ToolTip = string.Format(Locale.Get("Str.AccountTooltip"), Campus.StatusText());
            // 手机端总入口页显示的「这台电脑当前账号」（只有主窗口代表整台机器）
            if (Primary == this)
            {
                MobileHub.AccountName = Campus.IsLoggedIn
                    ? (string.IsNullOrEmpty(Campus.RealName) ? Campus.Phone : Campus.RealName)
                    : "";
                MobileHub.LoggedIn = Campus.IsLoggedIn;
            }
        }
        catch { }
    }

    private void AccountButton_Click(object sender, RoutedEventArgs e) => ShowAccountMenu();

    /// <summary>
    /// 校园门禁统一入口：确保已登录 + 授权未过期 + 单位已开放指定功能。
    /// 返回 true 放行；否则弹出对应窗口（登录 / 续期）或给出提示，并返回 false。
    /// 注意：前端只是提前拦，真正的判定以服务端返回为准。
    /// </summary>
    private async Task<bool> EnsureCampusAsync(string feature, string featureName)
    {
        if (!Campus.IsLoggedIn)
        {
            var lw = new LoginWindow(Campus) { Owner = this };
            if (lw.ShowDialog() != true) return false;
        }
        var (ok, err) = await Campus.RefreshAsync();
        if (!ok)
        {
            MessageBox.Show(CampusAuth.ErrorText(err), featureName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (!Campus.IsActive)
        {
            var rw = new LicenseRenewWindow(Campus) { Owner = this };
            if (rw.ShowDialog() != true) return false;
        }
        if (!Campus.HasFeature(feature))
        {
            MessageBox.Show($"「{featureName}」未对「{Campus.OrgName}」开放，请联系学校管理员。",
                featureName, MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        return true;
    }

    /// <summary>人头按钮的账号操作菜单：未登录→登录/激活 + 忘记密码；已登录→账号信息 + 续期/改密/忘记密码/退出。
    /// 与「设置 → 校园账号」页提供完全相同的操作入口。</summary>
    private void ShowAccountMenu()
    {
        _ = Campus.RefreshAsync(); // 后台刷新授权状态（Changed 事件会更新按钮显示）
        var menu = new ContextMenu { PlacementTarget = AccountButton, Placement = PlacementMode.Bottom };

        MenuItem Make(string header, Action act)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) => act();
            return mi;
        }

        if (!Campus.IsLoggedIn)
        {
            menu.Items.Add(new MenuItem
            {
                Header = IsPrivate ? "当前未登录（本私密窗口独立账号）" : "当前未登录",
                IsEnabled = false,
            });
            menu.Items.Add(new Separator());
            menu.Items.Add(Make("登录 / 激活账号…", OpenCampusLogin));
            menu.Items.Add(Make("忘记密码（凭重置码）…",
                () => new PasswordWindow(PasswordMode.Reset, Campus) { Owner = this }.ShowDialog()));
        }
        else
        {
            menu.Items.Add(new MenuItem { Header = Campus.StatusText(), IsEnabled = false });
            var teach = Campus.TeachingSummary();
            if (teach.Length > 0)
                menu.Items.Add(new MenuItem { Header = $"任教：{teach}", IsEnabled = false });
            menu.Items.Add(new Separator());
            menu.Items.Add(Make("基本信息…",
                () => new ProfileWindow(Campus) { Owner = this }.ShowDialog()));
            if (!Campus.IsAdminAccount)
                menu.Items.Add(Make("授权续期…", () => new LicenseRenewWindow(Campus) { Owner = this }.ShowDialog()));
            menu.Items.Add(Make("修改密码…",
                () => new PasswordWindow(PasswordMode.Change, Campus) { Owner = this }.ShowDialog()));
            menu.Items.Add(Make("忘记密码（凭重置码）…",
                () => new PasswordWindow(PasswordMode.Reset, Campus) { Owner = this }.ShowDialog()));
            menu.Items.Add(new Separator());
            menu.Items.Add(Make("切换账号（扫码登录）…", OpenCampusSwitchAccount));
            menu.Items.Add(Make("退出登录", () => _ = LogoutCampusAsync()));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(Make("打开设置 · 校园账号…", OpenCampusSettings));
        menu.IsOpen = true;
    }

    /// <summary>打开登录/激活窗口；未配置服务器地址时先引导去设置填写。</summary>
    private void OpenCampusLogin()
    {
        if (string.IsNullOrEmpty(Campus.ServerBase))
        {
            MessageBox.Show("尚未配置校园服务器地址。\n请先打开「设置 → 校园账号」填写服务器地址，再登录。",
                "校园账号", MessageBoxButton.OK, MessageBoxImage.Information);
            OpenCampusSettings();
            return;
        }
        new LoginWindow(Campus) { Owner = this }.ShowDialog();
    }

    /// <summary>已登录时切换账号：参考微信/企业微信的做法，直接打开扫码登录，不必先退出当前账号。</summary>
    private void OpenCampusSwitchAccount()
    {
        if (string.IsNullOrEmpty(Campus.ServerBase))
        {
            MessageBox.Show("尚未配置校园服务器地址。\n请先打开「设置 → 校园账号」填写服务器地址，再切换账号。",
                "切换账号", MessageBoxButton.OK, MessageBoxImage.Information);
            OpenCampusSettings();
            return;
        }
        new LoginWindow(Campus, switchAccount: true) { Owner = this }.ShowDialog();
    }

    /// <summary>打开设置窗口并直接停在「校园账号」页（作用于本窗口的账号会话）。</summary>
    private void OpenCampusSettings()
    {
        var win = new SettingsWindow { Owner = this, InitialTab = SettingsWindow.Tab.Campus, Campus = Campus };
        win.SettingsApplied += OnSettingsWindowApplied;
        win.ShowDialog();
    }

    /// <summary>手机端点「让这台电脑下线」：不再弹电脑端确认框，直接退出并提示。</summary>
    private void OnHubLogoutRequested()
        => Dispatcher.BeginInvoke(new Action(() => _ = LogoutFromPhoneAsync()));

    private async Task LogoutFromPhoneAsync()
    {
        if (!Campus.IsLoggedIn) return;
        var who = string.IsNullOrEmpty(Campus.RealName) ? Campus.Phone : Campus.RealName;
        await Campus.LogoutAsync();
        RecordingToastWindow.ShowInfo("手机已让本机下线", who);
    }

    /// <summary>会话心跳：手机端「让这台电脑下线」后，本机在 1 分钟内退出账号并提示。</summary>
    private async Task CheckSessionAliveAsync()
    {
        if (!Campus.IsLoggedIn) return;
        try
        {
            var (ok, err) = await Campus.RefreshAsync();
            if (!ok && err == "invalid_token")
                RecordingToastWindow.ShowInfo("本机已被下线", "账号已在手机端退出，请重新扫码登录");
        }
        catch { /* 网络抖动：下个周期再试 */ }
    }

    /// <summary>退出校园账号（人头菜单）。</summary>
    private async Task LogoutCampusAsync()
    {
        if (MessageBox.Show("确定退出校园账号？退出后需重新登录才能使用阅卷与云端收藏。", "退出登录",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await Campus.LogoutAsync();
    }

    // ==================== 使用教程 ====================

    private void TeachingMenuTutorial_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        OpenTutorialTab();
    }

    private void TeachingMenuContract_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        new ContractWindow { Owner = this }.Show();
    }

    private void TeachingMenuAssist_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        if (RemoteAssistWindow.Current is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }
        new RemoteAssistWindow { Owner = this }.Show();
    }

    /// <summary>「教学 ▾ → 桌面引导（实验）」：P1 引导模式（只标出目标，不发送任何键鼠输入）。</summary>
    private void TeachingMenuDesktopGuide_Click(object sender, RoutedEventArgs e)
    {
        TeachingPopup.IsOpen = false;
        Desktop.DesktopGuide.ShowGuide();
    }

    /// <summary>
    /// 「教学 ▾ → 使用教程」：在标签里打开内置教程页。页面是本地 HTML（离线可用），
    /// 顶部会显示「校园账号 / 判分模型」是否就绪，按钮可直接打开对应工具并开始界面引导。
    /// </summary>
    public void OpenTutorialTab(string focus = "")
    {
        var modelReady = AppSettings.LlmEndpoints.Count > 0 || !string.IsNullOrWhiteSpace(AppSettings.LlmModel);
        NewTab(TutorialHtml.Url(Campus.IsLoggedIn, modelReady, focus), activate: true);
    }

    /// <summary>教程页点「打开小考线，开始界面引导」：先开窗口，等它加载完再盖引导层。</summary>
    private async Task StartSmallExamTourAsync()
    {
        await OpenSmallExamAsync();
        if (SmallExamWindow.Current is { } win)
            _ = win.Dispatcher.BeginInvoke(new Action(() => win.StartTour()), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>教程页点「打开自动阅卷，开始界面引导」：同小考线，每次开一个新窗口。</summary>
    private async Task StartAutoMarkTourAsync()
    {
        if (_selected == null) return;
        if (!await EnsureCampusAsync("marking", "AI 阅卷")) return;
        var win = new AutoMarkingWindow(this, _selected.View);
        win.Show();
        _ = win.Dispatcher.BeginInvoke(new Action(() => win.StartTour()), System.Windows.Threading.DispatcherPriority.Background);
    }

    // ==================== 自动阅卷 ====================

    private void AutoMarkButton_Click(object sender, RoutedEventArgs e) => _ = OpenAutoMarkAsync();

    /// <summary>打开自动阅卷窗口：对当前阅卷页（智学网 / 好阅卷）循环调用大模型判分并（可选）提交。
    /// 校园版门禁：需登录 + 授权未过期 + 单位已开放「AI 阅卷」。</summary>
    public async Task OpenAutoMarkAsync()
    {
        if (_selected == null) return;
        if (!await EnsureCampusAsync("marking", "AI 阅卷")) return;
        new AutoMarkingWindow(this, _selected.View).Show();
    }

    private void SmallExamButton_Click(object sender, RoutedEventArgs e) => _ = OpenSmallExamAsync();

    /// <summary>打开小考线窗口：老师用手机拍纸质答卷 → Nova 配准切割 → 逐题判分 → 导出成绩。
    /// 与 AI 阅卷同一门禁（登录 + 授权未过期 + 单位已开放「marking」）。</summary>
    public async Task OpenSmallExamAsync()
    {
        if (!await EnsureCampusAsync("marking", "小考阅卷")) return;
        // 接收服务是进程内单例，只支持一个窗口在接收。
        // 已开着就不再弹提示框：最小化时恢复显示，已显示时闪烁几下提醒位置。
        if (SmallExamWindow.Current is { } existing)
        {
            existing.BringToFrontOrFlash();
            return;
        }
        new SmallExamWindow(this, Campus).Show();
    }

    // ==================== 网页截图（选区 / 整页） ====================

    /// <summary>
    /// 左键：全屏 Snipaste 式截图。先抓整个 Windows 虚拟屏幕（含浏览器 UI / 任务栏 / 其他窗口）
    /// 作"屏幕暂停"背景 → 全屏覆盖窗口，完整流程：框选 → 工具条浮现 → 可继续编辑选区
    /// （拖拽/缩放/右键重选/Esc 取消）→ 选工具执行。所见即所截。
    /// 右键"网页整页截图"保留（截完整网页长图，与此互补）。
    /// </summary>
    private void CaptureButton_Click(object sender, RoutedEventArgs e) => StartRegionCapture();

    /// <summary>录屏按钮：与全局 F2 完全等价（选区录屏）。</summary>
    private void RecordButton_Click(object sender, RoutedEventArgs e) => StartRegionRecording();

    /// <summary>选区截图统一入口（截图按钮 / 全局截图热键共用），带防重入。</summary>
    internal void StartRegionCapture()
    {
        // 录制中也放行：老师要把「截图动作 + 截图内容」录进视频，所以不再因正在录屏而拦下截图
        if (_captureOpen || _recordingOpen) return;
        _captureOpen = true;      // 同步置位：钩子回调长按重复时不会重复排队
        var wasActive = IsActive; // 截图前 Nova 是否在前台（决定结束后是否把前台还给 Nova）

        // 必须延迟到消息循环再弹覆盖窗，绝不能在键盘钩子回调里同步 ShowDialog：
        // 若同步，用户松开 F1 的 keyup 会在模态框的嵌套消息泵里被处理，早于
        // KeyboardHook 的 _fired.Add(F1)，导致 _fired 残留 → 下一次按 F1 被误判为
        // "本周期已触发过"，既不弹截图也不吞键 → F1 漏给 Windows 打开
        // "如何获取 Windows 帮助"（Edge）。先返回、后弹窗，keyup 必然在 Add 之后
        // 才清除 _fired，本周期状态永远自洽。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                var overlay = new CaptureOverlayWindow(CaptureFullScreen(), ExecuteOverlayResult);
                overlay.ShowDialog();

                // 截图流程结束（覆盖窗口已关，贴图/工具已执行完）：只在前台触发截图时把前台还给主窗口。
                // 否则模态覆盖窗关闭后 Windows 会把前台交给贴图等顶层窗口，导致
                // 连续截图时按热键判定"非 Nova 前台"而失效，还得先点一下浏览器。
                // 全局热键（Nova 后台触发）时不抢焦点——用户截图完应该留在原软件，别把 Nova 拉到前台。
                if (wasActive && !IsActive) Activate();
            }
            finally
            {
                _captureOpen = false;
            }
        }));
    }

    /// <summary>
    /// 抓整个 Windows 虚拟屏幕（多显示器全含）为截图背景。
    /// 用 GetSystemMetrics 拿物理像素矩形（坐标可含负值），CopyFromScreen 抓屏；
    /// 显示尺寸用 SystemParameters 的 DIP 值（覆盖窗口坐标系），裁剪换算由覆盖窗口按
    /// "物理像素 ÷ DIP" 缩放比完成。
    /// </summary>
    private CaptureBackground CaptureFullScreen()
    {
        var vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        var vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        // 记下物理像素矩形：录屏选区（屏幕 DIP）换算成抓屏坐标要用它（高 DPI 下 1 DIP ≠ 1 像素）
        _capPxX = vx;
        _capPxY = vy;
        _capPxW = vw;
        _capPxH = vh;
        using var bmp = new System.Drawing.Bitmap(vw, vh, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(vx, vy, 0, 0, new System.Drawing.Size(vw, vh));
        }
        // 直接从 GDI 内存拿像素（省掉 GetHbitmap + CreateBitmapSourceFromHBitmap 的两次整屏拷贝）
        var lockData = bmp.LockBits(new System.Drawing.Rectangle(0, 0, vw, vh),
            System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        byte[] pixels;
        int stride;
        try
        {
            stride = lockData.Stride;
            pixels = GC.AllocateUninitializedArray<byte>(stride * vh);
            Marshal.Copy(lockData.Scan0, pixels, 0, pixels.Length);
        }
        finally
        {
            bmp.UnlockBits(lockData);
        }
        var src = BitmapFromBgr(vw, vh, pixels, stride);
        // 暗化版底图：把 35% 遮罩烘焙进像素，覆盖窗口拖动选框时不再每帧整屏半透明混合
        var dim = BitmapFromBgr(vw, vh, DimBgr(pixels, 0.65), stride);
        return new CaptureBackground(src, dim, 0, 0,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
    }

    private static System.Windows.Media.Imaging.BitmapSource BitmapFromBgr(int w, int h, byte[] pixels, int stride)
    {
        var source = System.Windows.Media.Imaging.BitmapSource.Create(
            w, h, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, pixels, stride);
        source.Freeze();
        return source;
    }

    /// <summary>把 BGRX 像素每个颜色通道乘以系数（约 0.65 = 压暗 35%），返回新数组。</summary>
    private static byte[] DimBgr(byte[] src, double keep)
    {
        var dst = GC.AllocateUninitializedArray<byte>(src.Length);
        var srcSpan = MemoryMarshal.Cast<byte, uint>(src.AsSpan());
        var dstSpan = MemoryMarshal.Cast<byte, uint>(dst.AsSpan());
        var k = (uint)Math.Round(keep * 256);
        for (var i = 0; i < srcSpan.Length; i++)
        {
            var c = srcSpan[i];
            var b = (c & 0xFF) * k >> 8;
            var g = ((c >> 8) & 0xFF) * k >> 8;
            var r = ((c >> 16) & 0xFF) * k >> 8;
            dstSpan[i] = (c & 0xFF000000) | (r << 16) | (g << 8) | b;
        }
        return dst;
    }

    /// <summary>右键：整页截图（一步到位），结果以贴图形式钉在屏幕最上层。</summary>
    private async void CaptureButton_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (_selected == null) return;
        var png = await _selected.View.CaptureFullPageAsync();
        ShowPostit(png, null);
    }

    /// <summary>
    /// Snipaste 式截图工具执行：直接用覆盖窗口裁剪好的内存图（免 CDP 二次抓图 + PNG
    /// 编解码往返，点击工具即秒出）。贴图 1:1 的硬依据 = 选区 DIP 尺寸（result.Width/Height，
    /// 与覆盖窗口铺图同一套坐标），钉回原位置与网页精确重合。
    /// </summary>
    private void ExecuteOverlayResult(CaptureOverlayWindow.Result result)
    {
        if (result.Tool == CaptureOverlayWindow.ToolCancel) return;
        switch (result.Tool)
        {
            case CaptureOverlayWindow.ToolPin:
                ShowPostit(result.Image, new Point(result.X, result.Y),
                    result.Width, result.Height); // 贴图（默认）
                break;
            case CaptureOverlayWindow.ToolSave:
                SavePng(result.Image);
                break;
            case CaptureOverlayWindow.ToolCopy:
                CopyPng(result.Image);
                break;
            case CaptureOverlayWindow.ToolOcr:
                _ = OcrAndCopyAsync(result.Image); // 文字识别：Windows OCR → 复制剪贴板
                break;
            case CaptureOverlayWindow.ToolAi:
                _ = SendCaptureToAiAsync(result.Image); // 送 AI：贴进已打开的 AI 网页输入框
                break;
            case CaptureOverlayWindow.ToolDraw:
                ShowPostit(result.Image, new Point(result.X, result.Y),
                    result.Width, result.Height, enterDraw: true); // 贴图并进入写字标注
                break;
            case CaptureOverlayWindow.ToolRecord:
                StartRecording(result); // 录屏：确认选区 → 起录
                break;
        }
    }

    /// <summary>悬停贴图按 Esc：光标下的贴图直接关闭（不点击、不抢焦点）。</summary>
    private static bool TryDeletePostitUnderCursor()
    {
        var pin = PostitWindow.FindAtCursor();
        if (pin == null) return false;
        pin.Close();
        return true;
    }

    /// <summary>
    /// 截图默认保存目录：&lt;数据根&gt;\截图（便携版就是 exe 旁的 data\截图，可写）。
    /// 一体机上把图存到这里，网页上传时浏览到这个文件夹就能选到，不用键盘。
    /// </summary>
    private static string ScreenshotDir
    {
        get
        {
            var dir = Path.Combine(App.DataRoot, "截图");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    private static void SavePng(BitmapSource image)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Locale.Get("Str.SaveScreenshot"),
            Filter = Locale.Get("Str.PngFilter"),
            InitialDirectory = ScreenshotDir,
            FileName = Locale.Get("Str.ScreenshotPrefix") + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
            using var fs = System.IO.File.Create(dlg.FileName);
            encoder.Save(fs);
            // 记进 Windows「最近使用」：网页上传的文件选择器里「最近」也能看到，少翻一层目录
            try { SHAddToRecentDocs(ShardPathW, dlg.FileName); } catch { }
            RecordingToastWindow.ShowInfo("截图已保存",
                Path.GetFileName(dlg.FileName) + "\n" + ScreenshotDir);
        }
        catch { /* 写盘失败（占用等）静默处理 */ }
    }

    private const uint ShardPathW = 0x0003;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHAddToRecentDocs(uint uFlags, string pszPath);


    // ==================== 屏幕录制（F2 / 录屏按钮） ====================

    /// <summary>
    /// 选区录屏统一入口（录屏按钮 / 全局 F2 共用），带防重入。
    /// 与截图完全同款：全屏"暂停画面"覆盖窗框选 → 松手工具条浮现 → 点「开始录制」。
    /// 同理必须延迟到消息循环再弹窗（同步 ShowDialog 会打乱键盘钩子的按下/抬起周期）。
    /// </summary>
    internal void StartRegionRecording()
    {
        if (_recordingOpen || _captureOpen || _recorder != null) return;
        _recordingOpen = true;
        var wasActive = IsActive;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                var overlay = new CaptureOverlayWindow(CaptureFullScreen(), ExecuteOverlayResult, recording: true);
                overlay.ShowDialog();
                if (wasActive && !IsActive) Activate(); // 同截图：只在前台发起时把前台还给主窗
            }
            finally
            {
                _recordingOpen = false;
            }
        }));
    }

    /// <summary>
    /// 起录：创建抓屏编码引擎（后台线程）→ 等到选区覆盖窗彻底消失后再开拍 → 挂出红框与控制条。
    /// 录像先写临时文件，结束后再按设置（默认目录 / 首次询问）移动到最终位置。
    /// </summary>
    private async void StartRecording(CaptureOverlayWindow.Result area)
    {
        if (_recorder != null) return;
        var (px, py, pw, ph) = ToPhysicalRect(area);
        if (pw < 16 || ph < 16) return; // 选区过小（高 DPI 换算后可能缩水），放弃

        string tempPath;
        try
        {
            var tempDir = App.TempDir; // 跟随数据目录，避免占用 C 盘
            Directory.CreateDirectory(tempDir);
            tempPath = Path.Combine(tempDir, $"nova-rec-{DateTime.Now:yyyyMMdd-HHmmss-fff}.mp4");
        }
        catch
        {
            RecordingToastWindow.ShowError(Locale.Get("Str.RecordFailed"), Locale.Get("Str.RecordTempFailed"));
            return;
        }

        var rec = new ScreenRecorder(px, py, pw, ph, AppSettings.RecordingFps, tempPath,
            withAudio: AppSettings.RecordingAudioEnabled,
            withMic: AppSettings.RecordingMicEnabled,
            micDeviceId: AppSettings.RecordingMicDeviceId,
            micNoiseReduction: AppSettings.RecordingMicNoiseReduction);
        rec.Stopped += OnRecordingStopped;
        _recorder = rec;

        // 覆盖窗刚 Close，屏幕还没重绘完；立刻抓屏会把遮罩残影录进首帧。等两帧时间再开拍。
        await Task.Delay(180);
        if (!ReferenceEquals(_recorder, rec)) return; // 等待期间已被取消

        rec.Start();
        UpdateRecordButton();
        _recTimer.Start();
        _recFrame = new RecordingFrameWindow(area.X, area.Y, area.Width, area.Height);
        _recFrame.Show();
        _recControlBar = new RecordingControlBarWindow(rec, area.X, area.Y, area.Width, area.Height);
        _recControlBar.Show();
    }

    /// <summary>结束当前录制并保存（F2 再按一次 / 控制条"停止"）。</summary>
    private void StopRecording() => _recControlBar?.Finish(save: true);

    /// <summary>录屏按钮状态反馈：空闲为单图标；录制中变红并显示已录时长（点击即结束并保存），
    /// 这样不用盯着悬浮控制条也知道正在录、录了多久。</summary>
    private void UpdateRecordButton()
    {
        if (_recorder is null)
        {
            RecordButton.Content = "\uE714";
            RecordButton.Width = 36; // 恢复样式默认宽度
            RecordButton.ToolTip = Locale.Get("Str.Record");
            return;
        }

        var t = _recorder.Elapsed;
        var text = t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";
        var red = ThemeManager.Brush("Danger");
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock
        {
            Text = "\uE714",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 16,
            Foreground = red,
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = red,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        RecordButton.Content = panel;
        RecordButton.Width = double.NaN; // 宽度随"图标 + 时长"自适应
        RecordButton.ToolTip = string.Format(Locale.Get("Str.RecordStatus"), text);
    }

    /// <summary>录制结束（采集线程 Finalize 完成后投递回 UI 线程）：收窗 → 落盘 → 提示。</summary>
    private void OnRecordingStopped(ScreenRecorder.Result result)
    {
        _recorder = null;
        _recTimer.Stop();
        UpdateRecordButton();
        _recControlBar?.CloseSafe();
        _recControlBar = null;
        try { _recFrame?.Close(); } catch { /* 已关闭 */ }
        _recFrame = null;

        if (result.Cancelled)
        {
            RecordingToastWindow.ShowInfo(Locale.Get("Str.RecordDiscarded"), Locale.Get("Str.RecordDiscardedDetail"));
            return;
        }
        if (!result.Ok)
        {
            RecordingToastWindow.ShowError(Locale.Get("Str.RecordFailed"),
                string.Format(Locale.Get("Str.RecordFailedDetail"), result.Error ?? ""));
            return;
        }
        SaveRecording(result);
    }

    /// <summary>
    /// 保存录像：已设置默认目录 → 静默移动过去并提示；未设置（首次）→ 弹窗问位置，
    /// 选定后把该目录记为默认，此后再录即自动保存（用户可随时在设置里改/清空）。
    /// </summary>
    private void SaveRecording(ScreenRecorder.Result result)
    {
        var name = Locale.Get("Str.RecordFilePrefix") + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".mp4";
        var folder = AppSettings.RecordingFolder.Trim();
        if (folder.Length > 0 && Directory.Exists(folder))
        {
            var target = UniquePath(Path.Combine(folder, name));
            if (TryMoveFile(result.Path, target, out var err))
                RecordingToastWindow.ShowSaved(target, result.Duration, result.Width, result.Height, result.Bytes,
                    autoSaved: true, hasAudio: result.HasAudio, hasMic: result.HasMic, notice: MicNotice(result));
            else
                RecordingToastWindow.ShowError(Locale.Get("Str.RecordFailed"), err ?? "");
            return;
        }

        // 首次录制（或默认目录已失效）：让用户选一次保存位置
        var owner = Primary;
        if (owner != null) // 从别的软件按 F2 起录时 Nova 可能最小化/在后台，先把窗口带出来再弹对话框
        {
            if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
            owner.Activate();
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Locale.Get("Str.RecordSaveTitle"),
            Filter = Locale.Get("Str.Mp4Filter"),
            FileName = name,
            DefaultExt = ".mp4",
            InitialDirectory = DefaultRecordFolder()
        };
        if (dlg.ShowDialog(owner) != true)
        {
            // 用户放弃选择：不悄悄删掉录像，保留临时文件并明确告知位置
            RecordingToastWindow.ShowInfo(Locale.Get("Str.RecordNotSaved"),
                string.Format(Locale.Get("Str.RecordNotSavedDetail"), result.Path));
            return;
        }

        var dir = Path.GetDirectoryName(dlg.FileName);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            AppSettings.RecordingFolder = dir; // 记住目录：下次自动保存（设置里可改）
            AppSettings.Save();
        }
        if (TryMoveFile(result.Path, dlg.FileName, out var moveErr))
            RecordingToastWindow.ShowSaved(dlg.FileName, result.Duration, result.Width, result.Height, result.Bytes,
                autoSaved: false, hasAudio: result.HasAudio, hasMic: result.HasMic, notice: MicNotice(result));
        else
            RecordingToastWindow.ShowError(Locale.Get("Str.RecordFailed"), moveErr ?? "");
    }

    /// <summary>设置了录麦克风但本次没有录入时，给一句明确原因（多数是系统隐私权限）。</summary>
    private static string? MicNotice(ScreenRecorder.Result result)
    {
        if (!AppSettings.RecordingMicEnabled || result.HasMic) return null;
        var reason = string.IsNullOrWhiteSpace(result.MicError) ? "" : "：" + result.MicError;
        return Locale.Get("Str.RecordMicMissing") + reason;
    }

    /// <summary>
    /// 录屏选区（屏幕 DIP）→ GDI 抓屏用的物理像素矩形。
    /// 换算比取"虚拟屏物理宽 ÷ 虚拟屏 DIP 宽"（与截图背景图同一套坐标），
    /// 并对 4:2:0 色度采样要求把宽高收敛到偶数。
    /// </summary>
    private (int X, int Y, int W, int H) ToPhysicalRect(CaptureOverlayWindow.Result area)
    {
        var scaleX = _capPxW > 0 ? _capPxW / SystemParameters.VirtualScreenWidth : 1.0;
        var scaleY = _capPxH > 0 ? _capPxH / SystemParameters.VirtualScreenHeight : 1.0;
        var x = _capPxX + (int)Math.Round((area.X - SystemParameters.VirtualScreenLeft) * scaleX);
        var y = _capPxY + (int)Math.Round((area.Y - SystemParameters.VirtualScreenTop) * scaleY);
        var w = (int)Math.Round(area.Width * scaleX);
        var h = (int)Math.Round(area.Height * scaleY);
        x = Math.Max(_capPxX, Math.Min(x, _capPxX + Math.Max(0, _capPxW - 16)));
        y = Math.Max(_capPxY, Math.Min(y, _capPxY + Math.Max(0, _capPxH - 16)));
        w = Math.Min(w, _capPxX + _capPxW - x);
        h = Math.Min(h, _capPxY + _capPxH - y);
        w -= w % 2; // H.264 4:2:0 要求偶数宽高（奇数会被编码器拒绝或裁切）
        h -= h % 2;
        return (x, y, w, h);
    }

    /// <summary>默认录屏保存目录（首次弹窗的起始位置）：系统"视频"文件夹，取不到则用桌面。</summary>
    private static string DefaultRecordFolder()
    {
        var dir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(dir)) dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        try { Directory.CreateDirectory(dir); } catch { /* 目录不可用交由对话框处理 */ }
        return dir;
    }

    /// <summary>同名文件自动加序号，绝不覆盖用户已有的录像。</summary>
    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return path;
    }

    /// <summary>移动临时录像到最终位置（跨盘由 File.Move 自动走复制+删除）。</summary>
    private static bool TryMoveFile(string src, string dst, out string? error)
    {
        try
        {
            var dir = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.Move(src, dst, overwrite: false);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void CopyPng(BitmapSource image)
    {
        try { Clipboard.SetImage(image); }
        catch { /* 剪贴板被占用等 */ }
    }

    // ==================== 截图「送 AI」：没有键盘也能把板书贴进 AI 输入框 ====================

    /// <summary>常见 AI 网页的域名（送 AI 时按它找目标标签）。</summary>
    private static readonly string[] AiHosts =
    {
        "deepseek.com", "chatgpt.com", "chat.openai.com", "openai.com",
        "kimi.com", "moonshot.cn", "tongyi.aliyun.com", "qianwen.com",
        "doubao.com", "claude.ai", "gemini.google.com", "yuanbao.tencent.com",
        "chatglm.cn", "poe.com", "perplexity.ai",
    };

    private static bool IsAiHost(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        var h = u.Host.ToLowerInvariant();
        foreach (var d in AiHosts)
            if (h == d || h.EndsWith("." + d, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>找一块 AI 网页标签：优先当前标签 / 分屏两块，再按最近使用顺序。</summary>
    private TabModel? FindAiTab()
    {
        if (_selected is { } cur && IsAiHost(cur.View.Url)) return cur;
        if (_splitActive)
        {
            if (_splitLeft is { } l && IsAiHost(l.View.Url)) return l;
            if (_splitRight is { } r && IsAiHost(r.View.Url)) return r;
        }
        foreach (var m in _recentActivation)
            if (IsAiHost(m.View.Url)) return m;
        return _tabs.FirstOrDefault(m => IsAiHost(m.View.Url));
    }

    /// <summary>
    /// 截图工具条「送 AI」：截图放剪贴板 → 聚焦已打开的 AI 网页输入框 → Nova 代按 Ctrl+V。
    /// 一体机没有键盘鼠标，老师框选完点一下，图就直接进 DeepSeek / 通义等的对话框。
    /// 分屏时保持分屏不动，只把键盘焦点交给旁边的 AI 窗格。
    /// </summary>
    private async Task SendCaptureToAiAsync(BitmapSource image)
    {
        var target = FindAiTab();
        if (target is null)
        {
            CopyPng(image);
            RecordingToastWindow.ShowInfo("没有找到 AI 网页",
                "先在 Nova 里打开 DeepSeek / 通义 / Kimi 等 AI 网页（可分屏）；截图已复制到剪贴板。");
            return;
        }

        CopyPng(image);
        try
        {
            var inPane = _splitActive &&
                (ReferenceEquals(target, _splitLeft) || ReferenceEquals(target, _splitRight));
            if (!inPane) SelectTab(target);
            Activate();
            await Task.Delay(150);
            target.View.FocusPage();
            await Task.Delay(120);
            if (!await target.View.FocusComposerAsync())
            {
                await Task.Delay(300);          // 切换过来的标签可能还在加载
                await target.View.FocusComposerAsync();
            }
            await Task.Delay(150);
            SendCtrlV();
            RecordingToastWindow.ShowInfo("已送到「" + target.Title + "」",
                "图片已贴进输入框；老师在屏幕上确认后点发送即可。");
        }
        catch (Exception ex)
        {
            RecordingToastWindow.ShowError("送 AI 失败",
                "图片已复制到剪贴板，可手动粘贴：" + ex.Message);
        }
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private const byte VkControl = 0x11;
    private const byte VkV = 0x56;
    private const uint KeyeventfKeyup = 0x0002;

    /// <summary>代老师按一次 Ctrl+V（一体机没有键盘）。</summary>
    private static void SendCtrlV()
    {
        keybd_event(VkControl, 0, 0, UIntPtr.Zero);
        keybd_event(VkV, 0, 0, UIntPtr.Zero);
        keybd_event(VkV, 0, KeyeventfKeyup, UIntPtr.Zero);
        keybd_event(VkControl, 0, KeyeventfKeyup, UIntPtr.Zero);
    }


    /// <summary>截图文字识别（增强版）：Windows OCR → 布局渲染 + 颜色感知 + 坐标明细，
    /// 生成给纯文本大模型"看"的报告并复制到剪贴板。</summary>
    private static async Task OcrAndCopyAsync(BitmapSource image)
    {
        string report;
        int lineCount, charCount;
        try
        {
            (report, lineCount, charCount) = await OcrHelper.BuildReportAsync(image);
        }
        catch (Exception ex)
        {
            MessageBox.Show("识别失败：" + ex.Message, "文字识别",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(report))
        {
            MessageBox.Show(Locale.Get("Str.OcrEmpty"), Locale.Get("Str.OcrTitle"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try { Clipboard.SetText(report); }
        catch { /* 剪贴板被占用 */ }
        MessageBox.Show(Locale.Format("Str.OcrDone", lineCount, charCount),
            Locale.Get("Str.OcrTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// 把截图钉到屏幕最上层（Snipaste 式贴图），由用户右键/工具条决定保存/复制/关闭。
    /// screenPos 为 null 时贴到鼠标附近（右键整页截图）。
    /// dipWidth/dipHeight 非空时作为贴图显示尺寸的硬依据（WPF DIP，已含网页缩放换算）。
    /// </summary>
    private static void ShowPostit(byte[]? png, System.Windows.Point? screenPos,
        double? dipWidth = null, double? dipHeight = null, bool enterDraw = false)
    {
        if (png == null) return;
        try
        {
            using var stream = new System.IO.MemoryStream(png);
            var decoder = new System.Windows.Media.Imaging.PngBitmapDecoder(
                stream,
                System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            ShowPostit(decoder.Frames[0], screenPos, dipWidth, dipHeight, enterDraw);
        }
        catch
        {
            // 解码失败静默处理
        }
    }

    /// <summary>直接接收内存图（选区截图裁剪结果，免 PNG 编解码往返，秒出）。</summary>
    private static void ShowPostit(BitmapSource? image, System.Windows.Point? screenPos,
        double? dipWidth = null, double? dipHeight = null, bool enterDraw = false)
    {
        if (image == null) return;
        try
        {
            var win = new PostitWindow(image, dipWidth, dipHeight);
            if (screenPos is { } pos)
                win.PositionAt(pos.X, pos.Y); // 钉到截图位置
            if (enterDraw)
                win.EnterDrawMode(); // "写字"工具：贴图后直接进入标注模式
            win.Show();
        }
        catch
        {
            // 显示失败静默处理
        }
    }

    // ==================== 标签右键菜单 ====================

    /// <summary>标签右键菜单打开时：按目标标签状态更新"固定/取消固定""静音/取消静音"文案
    /// （模板内 MenuItem 的 Header 绑定不可靠，这里用 PlacementTarget 兜底设置）。</summary>
    private void TabContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        var model = (menu.PlacementTarget as FrameworkElement)?.DataContext as TabModel;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Tag as string)
            {
                case "Pin":
                    item.Header = model?.IsPinned == true ? Locale.Get("Str.UnpinTab") : Locale.Get("Str.PinTab");
                    break;
                case "Mute":
                    item.Header = model?.IsMuted == true ? Locale.Get("Str.UnmuteTab") : Locale.Get("Str.MuteTab");
                    break;
            }
        }
    }

    /// <summary>标签音频状态变化：更新对应标签模型的喇叭状态（标题栏喇叭图标跟随）。</summary>
    private void OnTabAudioStateChanged(object? sender, (bool Playing, bool Muted) st)
    {
        if (sender is not BrowserTab tab) return;
        var model = _tabs.FirstOrDefault(m => ReferenceEquals(m.View, tab));
        if (model == null) return;
        model.IsAudioPlaying = st.Playing;
        model.IsMuted = st.Muted;
    }

    /// <summary>标签栏喇叭图标点击：切换该标签静音（点击不选中/不关闭标签）。</summary>
    private void TabMuteButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TabModel model)
            model.View.ToggleMute();
        e.Handled = true; // 阻止冒泡到标签的选中/关闭逻辑
    }

    /// <summary>标签右键菜单"静音标签页/取消静音标签页"。</summary>
    private void TabMenuMute_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TabModel model })
            model.View.ToggleMute();
    }

    /// <summary>标签右键菜单"打印…"（Ctrl+P 同款）：调出打印 UI。</summary>
    private void TabMenuPrint_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TabModel model })
            model.View.Print();
    }

    /// <summary>标签右键菜单"开发者工具"（F12 同款）：打开 DevTools 窗口。</summary>
    private void TabMenuDevTools_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TabModel model })
            model.View.OpenDevTools();
    }

    /// <summary>
    /// 标签右键菜单"下载本页教材"：把当前电子课本页面（地址带 contentId）换成一份明文 PDF，
    /// 落到 文档\Nova讲题课件\.nova\textbooks\&lt;书名&gt;\source.pdf，供教材索引用。
    /// </summary>
    private void TabMenuTextbookDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TabModel model })
            new TextbookDownloadWindow(this, model.View).Show();
    }

    private void TabMenuNew_Click(object sender, RoutedEventArgs e) => NewTab();

    private void TabMenuRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TabModel model })
            model.View.Reload();
    }

    private void TabMenuCopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TabModel model } && !string.IsNullOrEmpty(model.View.Url))
            Clipboard.SetText(model.View.Url);
    }

    /// <summary>复制标签页：以当前标签的地址开一个新标签（懒标签复制其待导航地址）。</summary>
    private void TabMenuDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: TabModel model }) return;
        var url = model.View.PendingUrl ?? model.View.Url;
        if (!string.IsNullOrEmpty(url))
            NewTab(url);
    }

    private void TabMenuMoveToNewWindow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TabModel model })
            MoveTabToNewWindow(model);
    }

    private void TabMenuClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TabModel model } && !model.IsPinned)
            CloseTab(model); // 固定标签锁定：菜单关闭无效（菜单项本身也禁用了）
    }

    private void TabMenuCloseOthers_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: TabModel model }) return;
        foreach (var m in _tabs.Where(m => !ReferenceEquals(m, model) && !m.IsPinned).ToList())
            CloseTab(m);
    }

    private void TabMenuCloseRight_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: TabModel model }) return;
        foreach (var m in _tabs.Skip(_tabs.IndexOf(model) + 1).Where(m => !m.IsPinned).ToList())
            CloseTab(m);
    }

    /// <summary>重新打开最近关闭的标签（点箭头 / Ctrl+Shift+T / 标签右键菜单）：恢复最近一个。</summary>
    private void ReopenClosedTab() => ReopenClosedTabAt(0);

    /// <summary>恢复指定位置的已关闭标签（下拉菜单任选），作为新标签打开；注入浏览历史使后退可用。</summary>
    private void ReopenClosedTabAt(int index)
    {
        if (index < 0 || index >= _closedTabs.Count) return;
        var rec = _closedTabs[index];
        _closedTabs.RemoveAt(index);
        var model = NewTab(rec.Url); // 立即加载当前页；标题由 OnTabTitleChanged 自动更新
        if (rec.History.Count > 1)
            model.View.RestoreHistory(rec.History); // 注入完整历史：后退 = 换 URL 重新加载，内容完整
    }

    /// <summary>小三角下拉：列出最近关闭的标签，任选一个恢复（Maxthon 式）。</summary>
    private void ReopenMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || _closedTabs.Count == 0) return;
        var menu = new ContextMenu();
        foreach (var rec in _closedTabs)
        {
            var u = rec.Url;
            var t = string.IsNullOrWhiteSpace(rec.Title) ? rec.Url : rec.Title;
            if (t.Length > 40) t = t[..40] + "…";
            var item = new MenuItem { Header = t, ToolTip = u };
            item.Click += (_, _) => ReopenClosedTabAt(_closedTabs.FindIndex(x => x.Url == u));
            menu.Items.Add(item);
        }
        btn.ContextMenu = menu;
        menu.PlacementTarget = btn;
        menu.IsOpen = true;
    }

    private void TabMenuReopenClosed_Click(object sender, RoutedEventArgs e) => ReopenClosedTab();

    /// <summary>工具栏"重新打开已关闭标签"按钮（Ctrl+Shift+T 同款，主页旁）。</summary>
    private void ReopenButton_Click(object sender, RoutedEventArgs e) => ReopenClosedTab();

    // ==================== 固定标签 ====================

    private void TabMenuPin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TabModel model })
            TogglePinTab(model);
    }

    /// <summary>固定/取消固定当前标签（标签右键菜单）。</summary>
    private void TogglePinTab(TabModel model)
    {
        if (model.IsPinned) UnpinTab(model);
        else PinTab(model);
    }

    /// <summary>固定标签：置左（紧跟最后一个固定标签）、缩窄、隐藏关闭按钮。分屏时在其所属窗格内重排。</summary>
    private void PinTab(TabModel model)
    {
        model.IsPinned = true;
        if (_splitActive && (_splitLeftGroup.Contains(model) || _splitRightGroup.Contains(model)))
        {
            var group = _splitLeftGroup.Contains(model) ? _splitLeftGroup : _splitRightGroup;
            var pinnedCount = group.Count(m => m.IsPinned);
            var cur = group.IndexOf(model);
            if (cur != pinnedCount - 1) group.Move(cur, pinnedCount - 1);
        }
        else
        {
            var pinnedCount = _tabs.Count(m => m.IsPinned);
            var cur = _tabs.IndexOf(model);
            if (cur != pinnedCount - 1) _tabs.Move(cur, pinnedCount - 1);
        }
        SaveSessionNow(); // 立即落盘（不走 600ms 防抖）：刚固定就断电/崩溃，重启后仍是固定的
        UpdateTabWidths();
        ScrollModelIntoView(model);
    }

    /// <summary>取消固定：移到固定区右侧第一位（紧跟固定标签）。</summary>
    private void UnpinTab(TabModel model)
    {
        model.IsPinned = false;
        if (_splitActive && (_splitLeftGroup.Contains(model) || _splitRightGroup.Contains(model)))
        {
            var group = _splitLeftGroup.Contains(model) ? _splitLeftGroup : _splitRightGroup;
            var pinnedCount = group.Count(m => m.IsPinned); // 不含自己
            var cur = group.IndexOf(model);
            if (cur != pinnedCount) group.Move(cur, pinnedCount);
        }
        else
        {
            var pinnedCount = _tabs.Count(m => m.IsPinned);
            var cur = _tabs.IndexOf(model);
            if (cur != pinnedCount) _tabs.Move(cur, pinnedCount);
        }
        SaveSessionNow(); // 立即落盘（不走防抖），与固定动作对称
        UpdateTabWidths();
        ScrollModelIntoView(model);
    }

    /// <summary>页面导航完成：记录浏览历史（只记 http/https 网页；NTP/阅读页等本地页跳过）。</summary>
    private void OnTabPageVisited(object? sender, (string Url, string Title) e)
    {
        var url = e.Url;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        HistoryStore.Add(url, e.Title);
    }

    private HistoryWindow? _historyWindow; // 历史窗口单实例：Ctrl+H 开关 / 设置按钮激活

    /// <summary>Ctrl+H：历史窗口开关——开着就关，关着就开（用户要求"一次开、一次关"）。
    /// 关闭用 Hide 而不是 Close：窗口实例复用，下次打开秒显（重建窗口要重新解析 XAML + 重绑数据，慢）。
    /// 判断依据是"可见性"而非引用非空——隐藏后引用仍在，否则再次 Ctrl+H 会对着已隐藏窗口再 Hide，永远不显示。</summary>
    public void ToggleHistoryWindow()
    {
        if (_historyWindow != null && _historyWindow.IsVisible)
        {
            _historyWindow.Hide();
            return;
        }
        OpenHistoryWindow();
    }

    /// <summary>打开历史记录窗口（入口：设置"常规" / Ctrl+H）；已开则激活。</summary>
    public void OpenHistoryWindow()
    {
        if (_historyWindow != null)
        {
            _historyWindow.Show();
            _historyWindow.Activate();
            _historyWindow.ResetView(); // 复用窗口：清空搜索并刷新最新历史
            return;
        }
        _historyWindow = new HistoryWindow(this);
        _historyWindow.Owner = this; // Owner 链：键盘钩子据其判断"Nova 子窗口也算前台"，长按 Ctrl+H 的重复键才能在钩子层吞掉
        _historyWindow.Closed += (_, _) => _historyWindow = null; // 仅用户点 X 关闭才销毁
        _historyWindow.Show();
    }

    private PasswordManagerWindow? _passwordManagerWindow; // 密码管理器单实例（设置"隐私"入口）

    /// <summary>打开密码管理器窗口（已开则激活）。</summary>
    public void OpenPasswordManager()
    {
        if (_passwordManagerWindow != null)
        {
            _passwordManagerWindow.Activate();
            return;
        }
        _passwordManagerWindow = new PasswordManagerWindow(this);
        _passwordManagerWindow.Closed += (_, _) => _passwordManagerWindow = null;
        _passwordManagerWindow.Show();
    }

    // ==================== 标签栏：双击操作 / 按住拖动窗口 ====================

    private Point _dragStart;
    private bool _dragCandidate;

    /// <summary>
    /// 标签栏按下：标签自身的按下由 TabChip_MouseDown 处理（模板内事件不会可靠
    /// 冒泡到这一层），这里只兜底"标签栏空白处"→ 进入窗口拖动候选。
    /// </summary>
    private void TabStrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || e.ChangedButton != MouseButton.Left) return;

        // 点按落在按钮上：交给它们自己处理
        if (e.OriginalSource is DependencyObject src && FindAncestor<Button>(src) != null)
            return;

        // 空白处 → 窗口拖动候选
        _dragStart = e.GetPosition(TabScroller);
        _dragTab = null;
        _tabDragActive = false;
        _dragCandidate = true;
        e.Handled = true;
    }

    /// <summary>
    /// 窗口级按下（隧道，最先到达）：标签栏空白处 → 窗口拖动候选。
    /// 移除 WindowChrome 后标签栏空白拖动改由 WPF 接管，这里兜底保证任何空白处都能拖。
    /// 标签自身的按下（TabChip_MouseDown）会随后把 _dragCandidate 覆盖为标签拖拽，互不冲突。
    /// </summary>
    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var p = e.GetPosition(this);
        if (p.Y < 0 || p.Y >= TabBarHeight) return; // 仅标签栏区域

        if (e.OriginalSource is DependencyObject src &&
            (FindAncestor<Button>(src) != null || FindAncestor<ScrollBar>(src) != null))
            return; // 按钮/滚动条不拖窗口

        _dragStart = p;
        _dragCandidate = true;
    }

    /// <summary>
    /// WPF 双击事件：处理标签和空白处的双击。
    /// IsHitTestVisibleInChrome 区域（标签/按钮）的双击走 WPF 事件而非 WM_NCLBUTTONDBLCLK，
    /// 所以在这里统一处理：标签→关闭，空白→新建。
    /// </summary>
    private void TabStrip_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        // 按钮或滚动条上：忽略
        if (e.OriginalSource is DependencyObject src &&
            (FindAncestor<Button>(src) != null || FindAncestor<ScrollBar>(src) != null))
            return;

        var tab = FindTabModel(e.OriginalSource as DependencyObject);
        if (tab != null) CloseTab(tab);
        else NewTab();

        e.Handled = true;
    }

    /// <summary>
    /// 窗口级双击：仅在标签栏区域（Y < 40px）处理，标签→关闭，空白→最大化/还原。
    /// </summary>
    private void Window_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        if (p.Y < 0 || p.Y >= TabBarHeight) return;

        if (e.ChangedButton != MouseButton.Left) return;

        // 按钮或滚动条上：忽略
        if (e.OriginalSource is DependencyObject src &&
            (FindAncestor<Button>(src) != null || FindAncestor<ScrollBar>(src) != null))
            return;

        var tab = FindTabModel(e.OriginalSource as DependencyObject);
        if (tab != null) CloseTab(tab);
        else ToggleMaximize(); // 空白处双击：最大化 / 还原

        e.Handled = true;
    }

    /// <summary>最大化 ↔ 还原切换（图标同步）。</summary>
    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateWindowButtons();
    }

    /// <summary>窗口级跟踪：标签拖拽换位 / 标签栏空白处拖动窗口。</summary>
    private void Window_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            // 自愈：若拖拽异常结束（捕获丢失等）导致轮询未恢复，保证悬停聚焦功能不会永久失效；
            // 拖拽中（左键按住）不走这里，轮询保持停转
            if (!_hoverPollTimer.IsEnabled) _hoverPollTimer.Start();
            return;
        }
        _lastMouseActivity = DateTime.Now; // 悬停判定：只要有移动就刷新计时

        // 标签拖拽换位：越过阈值后，鼠标移到哪个标签中心就实时交换位置
        if (_dragTab != null)
        {
            // 阈值判定放最前：按住标签往任意方向拖（含向下拖出标签栏 → 新建窗口）都启动拖拽
            if (!_tabDragActive)
            {
                var gp = e.GetPosition(TabBarGrid);
                if (Math.Abs(gp.X - _dragStart.X) < 4 && Math.Abs(gp.Y - _dragStart.Y) < 4) return;
                _tabDragActive = true;
                BeginTabDrag(_dragTab); // 越过阈值：卡片平移动画准备 + 系统级幽灵卡片浮现
            }

            var sc = _splitActive
                ? (IsOverLeftPane(e.GetPosition(TabBarGrid).X) ? TabScrollerLeft : TabScrollerRight)
                : TabScroller;
            var p = e.GetPosition(sc);
            if (p.Y < 0 || p.Y > sc.ActualHeight) return; // 不在本段标签卡片上：边缘自动滚动暂停（视觉交给帧循环）

            // 拖到左右边缘：自动滚动本段标签栏，让更多标签进入视野
            var vp = sc.ViewportWidth;
            if (p.X < 36)
                sc.ScrollToHorizontalOffset(Math.Max(0, sc.HorizontalOffset - 14));
            else if (p.X > vp - 36)
                sc.ScrollToHorizontalOffset(
                    Math.Min(Math.Max(0, sc.ExtentWidth - vp), sc.HorizontalOffset + 14));
            // 视觉推进全部交给帧循环（OnDragFrame）：每帧只推进一次，快甩鼠标不产生事件风暴
            return;
        }

        if (!_dragCandidate) return;
        if (WindowState == WindowState.Maximized)
        {
            // 全屏下拖动会被系统"还原并跟随"，破坏全屏效果：直接放弃拖动
            _dragCandidate = false;
            return;
        }
        var pp = e.GetPosition(this);
        if (Math.Abs(pp.X - _dragStart.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(pp.Y - _dragStart.Y) >= SystemParameters.MinimumVerticalDragDistance)
        {
            _dragCandidate = false;
            // 系统标题栏拖动：必须先 ReleaseCapture，否则系统收不到拖动消息
            _ = ReleaseCapture();
            _ = SendMessage(new WindowInteropHelper(this).Handle, WM_NCLBUTTONDOWN, HTCAPTION, IntPtr.Zero);
        }
    }

    private void Window_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        var wasDrag = _dragTab != null || _tabDragActive;
        var dragTab = _dragTab;
        var dragActive = _tabDragActive;
        // 分屏时鼠标捕获在 TabBarGrid，否则在 TabStrip
        if (_dragTab != null || _tabDragActive)
        {
            if (_splitActive) TabBarGrid.ReleaseMouseCapture();
            else TabStrip.ReleaseMouseCapture();
        }

        // 拖拽去向分派（在清空拖拽状态前，按松手位置决定）：
        // 源窗口标签栏 → 同窗口换位；其他窗口标签栏 → 合并过去；其余 → 新建非全屏窗口
        if (dragActive && dragTab != null)
        {
            var ownRel = Mouse.GetPosition(this);
            if (IsOverOwnTabBar(ownRel))
            {
                CommitDrag(); // 同窗口排序（内部处理卡片恢复 + 幽灵飞回）
            }
            else
            {
                var phys = PointToScreen(ownRel);
                var (other, index, _) = FindOtherTabTarget(phys);
                if (other != null)
                {
                    // 拖到另一个 Nova 窗口的标签栏 → 合并进该窗口
                    EndGhost();
                    ResetChipTransforms();
                    _otherDragTarget?.HideCrossInsertLine();
                    _otherDragTarget = null;
                    var url = dragTab.View.PendingUrl ?? dragTab.View.Url;
                    if (string.IsNullOrEmpty(url)) url = null;
                    DetachTab(dragTab);
                    other.InsertTabFromWindow(url, index);
                }
                else if (IsFlickThrow(ownRel))
                {
                    // 甩动（快速松手于标签栏外）→ "扔"：自动找最近的 Nova 窗口飞过去落地。
                    // 幽灵卡片不淡出，交给 FlyToAndLand 飞向目标槽位（落地回调里再搬移）。
                    _otherDragTarget?.HideCrossInsertLine();
                    _otherDragTarget = null;
                    ResetChipTransforms();
                    StopDragFrameLoop();
                    var target = FindNearestWindow(phys);
                    if (target != null) ThrowTabToWindow(dragTab, target);
                    else { EndGhost(); MoveTabToNewWindow(dragTab); } // 没有其他窗口 → 维持原"新建窗口"
                }
                else
                {
                    // 慢速拖出标签栏到内容区 / 窗口外 → 新建非全屏窗口（原行为）
                    EndGhost();
                    ResetChipTransforms();
                    _otherDragTarget?.HideCrossInsertLine();
                    _otherDragTarget = null;
                    MoveTabToNewWindow(dragTab);
                }
            }
        }
        else
        {
            ResetChipTransforms();
        }

        // 焦点回授兜底：若拖拽期间焦点被任何途径抢走，松手时一次性夺回被拖标签
        // （标签仍在本窗口时才夺回；已合并/移走的标签不操作）
        if (dragTab != null && dragActive && !ReferenceEquals(_selected, dragTab) && _tabs.Contains(dragTab))
            SelectTab(dragTab);

        // 记录拖拽结束时刻：接下来冒泡的 MouseLeftButtonUp 若落到“被盖住”的卡片，
        // TabChip_Click 会因处于宽限期而忽略，不会抢走被拖标签的焦点
        if (wasDrag) _lastDragEndTime = DateTime.Now;

        _dragTab = null;
        _tabDragActive = false;
        _dragCandidate = false;
        _dragSourceGroup = null;
        _dragVelHistory.Clear(); // 甩动检测采样作废，避免污染下一次拖拽
        // 注意：_dragTargetGroup 现在持有真实组引用，绝不能 Clear（会清空真实标签组）
        // 恢复悬停 2s 自动聚焦轮询（Start 对运行中的计时器只重置间隔，无副作用）；
        // 鼠标刚动过，_lastMouseActivity 会让 2s 计时自然重新开始，不会立即误触发
        _hoverPollTimer.Start();
    }

    // ==================== 标签拖拽的卡牌效果（幽灵卡片跟随鼠标） ====================

    /// <summary>
    /// 拖拽开始：给所有真实标签卡片挂上平移变换（初始 0），并浮现幽灵卡片。
    /// 分屏时：目标段初始 = 源段，鼠标跨段时在 OnDragFrame 里切换目标段。
    /// 之后拖动期间集合完全不动，卡片位移每帧直接计算设置 —— 零重布局、零容器重建、零动画时钟。
    /// </summary>
    private void BeginTabDrag(TabModel model)
    {
        _hoverPollTimer.Stop(); // 双保险：悬停轮询已在 TabChip_MouseDown 按下时停掉
        // 分屏时确定拖拽源段；目标段直接指向真实组引用（不是副本，Commit 才生效）
        if (_splitActive)
        {
            _dragSourceGroup = _splitLeftGroup.Contains(model) ? _splitLeftGroup : _splitRightGroup;
            _dragTargetGroup = _dragSourceGroup;
            _dragBaseIdx = _dragSourceGroup.IndexOf(model);
            _dragSlotIdx = _dragBaseIdx;
        }
        else
        {
            _dragSourceGroup = null;
            _dragTargetGroup = _tabs;
            _dragBaseIdx = _tabs.IndexOf(model);
            _dragSlotIdx = _dragBaseIdx;
        }

        // 只给目标段中的卡片挂变换
        _dragChips.Clear();
        foreach (var m in _dragTargetGroup)
        {
            if (FindChipBorder(m) is not { } chip) continue;
            var tt = new TranslateTransform(0, 0);
            chip.RenderTransform = tt;
            _dragChips[m] = tt;
        }
        StartTabDrag(model);  // 幽灵卡片浮现 + 原卡片隐藏
        BeginDragFrameLoop(); // 帧循环接管视觉：每帧向目标追一步，与鼠标事件频率解耦
    }

    /// <summary>目标位移：空槽已越过的卡片让位一格（右→左让位 -gap，左→右让位 +gap）。</summary>
    private double ChipGoal(int i, int slot, double gap)
    {
        if (i < _dragBaseIdx && i >= slot) return +gap; // 空槽左侧且已被空槽越过 → 向右让位
        if (i > _dragBaseIdx && i <= slot) return -gap; // 空槽右侧且已被空槽越过 → 向左让位
        return 0;
    }

    /// <summary>
    /// 每帧（约 60fps）推进一次拖拽视觉：每张卡片的位移向目标"追"一步，幽灵卡片精确跟鼠标。
    /// 不用动画时钟 —— 旧版每帧新建 DoubleAnimation + BeginAnimation，反复快速甩动时
    /// 时钟不断重启、旧时钟堆积，拖久了就卡顿。这里纯渲染层直写，零分配、零时钟。
    /// 同时与鼠标事件频率解耦：鼠标哪怕每秒几百次移动，也只合成为 60 帧更新。
    /// 分屏时：检测鼠标是否跨段（左/右），跨段时切换目标段并重建变换。
    /// 跨窗口（Maxthon 式）：鼠标离开源窗口标签栏后按屏幕坐标找"悬停的 Nova 窗口"——
    /// 在其他窗口标签栏上 → 该窗口显示插入线（松手合并）；其余区域 → 幽灵卡片浮现"新建窗口"徽标。
    /// </summary>
    private void OnDragFrame(object? sender, EventArgs e)
    {
        if (_dragTab == null || !_tabDragActive) { StopDragFrameLoop(); return; }

        var ownRel = Mouse.GetPosition(this);
        // 甩动（"扔"标签）检测采样：每帧记录位置+时间，只留最近 150ms
        _dragVelHistory.Add((ownRel, DateTime.UtcNow));
        var velCutoff = DateTime.UtcNow - TimeSpan.FromMilliseconds(150);
        _dragVelHistory.RemoveAll(s => s.T < velCutoff);

        if (IsOverOwnTabBar(ownRel))
        {
            // ===== 在源窗口标签栏内：同窗口换位 =====
            MoveGhostTo(ownRel);
            SetNewWindowBadge(false);
            HideOtherInsertLine();

            // 分屏时左右两段各有独立滚动区，按鼠标所在段取（支持跨段）；单页用整体滚动区
            var overLeft = _splitActive && IsOverLeftPane(Mouse.GetPosition(TabBarGrid).X);
            var sc = _splitActive ? (overLeft ? TabScrollerLeft : TabScrollerRight) : TabScroller;
            var p = Mouse.GetPosition(sc);
            if (p.Y < 0 || p.Y > sc.ActualHeight) return; // 在标签栏但不在这两段卡片高度内（logo/按钮区等）：暂停换位

            // 分屏时：检测鼠标是否跨段 → 切换目标段（_dragTargetGroup 始终指向真实组）
            if (_splitActive && _dragSourceGroup != null)
            {
                var newGroup = overLeft ? _splitLeftGroup : _splitRightGroup;
                if (!ReferenceEquals(newGroup, _dragTargetGroup))
                {
                    // 跨段了：旧段卡片归位，给新段卡片重新挂变换（拖拽中集合不变更，源段里被拖标签仍占隐藏布局位）
                    foreach (var tt in _dragChips.Values) tt.X = 0;
                    _dragChips.Clear();
                    _dragTargetGroup = newGroup;
                    foreach (var m in _dragTargetGroup)
                    {
                        if (ReferenceEquals(m, _dragTab)) continue;
                        if (FindChipBorder(m) is not { } chip) continue;
                        var tt = new TranslateTransform(0, 0);
                        chip.RenderTransform = tt;
                        _dragChips[m] = tt;
                    }
                    // 跨段插入：基础索引 = 目标段末尾；拖回源段：恢复真实索引（同段排序语义）
                    _dragBaseIdx = _dragTargetGroup.IndexOf(_dragTab);
                    if (_dragBaseIdx < 0) _dragBaseIdx = _dragTargetGroup.Count;
                    _dragSlotIdx = _dragBaseIdx;
                }
            }

            // 分屏：按目标段组内宽度累计算槽位（本段滚动区局部坐标）；单页：整体标签顺序
            _dragSlotIdx = _splitActive && _dragSourceGroup != null
                ? Math.Clamp(SlotIndexInGroup(_dragTargetGroup, sc, p.X), 0, _dragTargetGroup.Count)
                : Math.Clamp(IndexAtContentX(p.X), 0, _dragTargetGroup.Count - 1);
            var gap = TabWidth(_dragTab) + 4;
            for (var i = 0; i < _dragTargetGroup.Count; i++)
            {
                var m = _dragTargetGroup[i];
                if (ReferenceEquals(m, _dragTab) || !_dragChips.TryGetValue(m, out var tt)) continue;
                var goal = ChipGoal(i, _dragSlotIdx, gap);
                // 每帧向目标追一步（指数衰减，慢拖滑、快甩不跳变、不积累）
                tt.X += (goal - tt.X) * 0.45;
            }
            return;
        }

        // ===== 鼠标已离开源窗口标签栏（内容区 / 其他窗口 / 窗口外） =====
        // 本窗口的让位是拖拽过程的临时位移：离开后卡片全部归位
        foreach (var tt in _dragChips.Values) tt.X = 0;

        var phys = PointToScreen(ownRel);
        var (other, _, boundaryX) = FindOtherTabTarget(phys);
        if (other != null)
        {
            // 悬停在另一个 Nova 窗口的标签栏：插入线画在槽位左边界，幽灵卡片贴线右侧同一行
            // （线左卡右，不再把卡片抬到线上方），松手合并过去
            SetNewWindowBadge(false);
            if (!ReferenceEquals(_otherDragTarget, other))
            {
                _otherDragTarget?.HideCrossInsertLine();
                _otherDragTarget = other;
            }
            if (boundaryX >= 0)
            {
                other.ShowCrossInsertLine(boundaryX);
                PositionGhostAfterLine(other, boundaryX);
            }
            else
            {
                MoveGhostTo(ownRel); // 目标窗口分屏中：无插入线，卡片继续跟鼠标
            }
        }
        else
        {
            // 其他区域（内容区 / 桌面 / 别的软件）：提示松手新建窗口
            MoveGhostTo(ownRel);
            HideOtherInsertLine();
            SetNewWindowBadge(true);
        }
    }

    private void BeginDragFrameLoop() => CompositionTarget.Rendering += OnDragFrame;
    private void StopDragFrameLoop() => CompositionTarget.Rendering -= OnDragFrame;

    /// <summary>鼠标是否在左段区域（x 为 TabBarGrid 坐标；左段宽 = 左滚动区实际宽，与下方窗格对齐）。</summary>
    private bool IsOverLeftPane(double x) => x < TabScrollerLeft.ActualWidth;

    /// <summary>
    /// 分屏时把段内局部 x 换算成目标组内的空槽索引：加上本段滚动偏移后按组内标签宽度累计（中心点判定）。
    /// 被拖标签虽然隐藏但仍占布局位，宽度不能跳过（与单页 IndexAtContentX 语义一致）。
    /// </summary>
    private int SlotIndexInGroup(ObservableCollection<TabModel> group, ScrollViewer sc, double localX)
    {
        var x = localX + sc.HorizontalOffset;
        double acc = 0;
        for (var i = 0; i < group.Count; i++)
        {
            var w = TabWidth(group[i]);
            if (x < acc + w / 2) return i;
            acc += w + 4;
        }
        // 越过最后一个标签：同段拖拽（dragTab 占一个索引）→ 末尾槽；跨段插入 → 追加
        return _dragTab != null && group.Contains(_dragTab) ? group.Count - 1 : group.Count;
    }

    /// <summary>
    /// 标签栏左段右缘对齐下方窗格分隔线：ContentHost 横跨整窗，分隔线 x = 左列实际宽；
    /// 标签栏区从 logo 右侧开始，左段宽 = 分隔线 x - 标签栏区左缘。
    /// 拖动分隔条（DragDelta）/ 窗口尺寸变化 / 进入分屏时调用。
    /// </summary>
    private void SyncSplitTabBarLayout()
    {
        if (!_splitActive || ContentHost.ColumnDefinitions.Count < 3) return;
        var dividerX = ContentHost.ColumnDefinitions[0].ActualWidth;
        var gridLeft = TabBarGrid.TranslatePoint(new Point(0, 0), this).X;
        TabColLeft.Width = new GridLength(Math.Max(120, dividerX - gridLeft), GridUnitType.Pixel);
        TabColRight.Width = new GridLength(1, GridUnitType.Star);
    }

    // ── 分隔条拖拽：一体机上改窗格宽度会带动两个 WebView 重排（很慢），
    //    所以拖拽中只在顶层 Popup 画一条预览线，松手才真正改列宽（一发落定）。 ──
    private void SplitDivider_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_splitActive) return;
        _splitTouchActive = false;
        SplitDivider.CaptureMouse();
        BeginSplitDrag(e.GetPosition(ContentHost).X);
        e.Handled = true;
    }

    private void SplitDivider_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_splitDragging || _splitTouchActive) return;
        UpdateSplitDrag(e.GetPosition(ContentHost).X);
        e.Handled = true;
    }

    private void SplitDivider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_splitDragging || _splitTouchActive) return;
        CommitSplitDrag(e.GetPosition(ContentHost).X);
        SplitDivider.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void SplitDivider_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_splitDragging && !_splitTouchActive) CommitSplitDrag(_splitDragX);
    }

    private void SplitDivider_TouchDown(object sender, TouchEventArgs e)
    {
        if (!_splitActive) return;
        _splitTouchActive = true;
        SplitDivider.CaptureTouch(e.TouchDevice);
        BeginSplitDrag(e.GetTouchPoint(ContentHost).Position.X);
        e.Handled = true;
    }

    private void SplitDivider_TouchMove(object sender, TouchEventArgs e)
    {
        if (!_splitDragging || !_splitTouchActive) return;
        UpdateSplitDrag(e.GetTouchPoint(ContentHost).Position.X);
        e.Handled = true;
    }

    private void SplitDivider_TouchUp(object sender, TouchEventArgs e)
    {
        if (!_splitDragging || !_splitTouchActive) return;
        CommitSplitDrag(e.GetTouchPoint(ContentHost).Position.X);
        SplitDivider.ReleaseTouchCapture(e.TouchDevice);
        e.Handled = true;
    }

    private void SplitDivider_LostTouchCapture(object sender, TouchEventArgs e)
    {
        if (_splitDragging && _splitTouchActive) CommitSplitDrag(_splitDragX);
    }

    private void BeginSplitDrag(double x)
    {
        if (!_splitActive || ContentHost.ColumnDefinitions.Count < 3) return;
        _splitDragging = true;
        SplitDividerBar.SetResourceReference(Border.BackgroundProperty, "Theme.Accent");
        if (SplitDragPreview.Child is FrameworkElement line)
            line.Height = Math.Max(1, ContentHost.ActualHeight);
        SplitDragPreview.IsOpen = true;
        UpdateSplitDrag(x);
    }

    private void UpdateSplitDrag(double x)
    {
        if (!_splitDragging) return;
        var w = ContentHost.ActualWidth;
        _splitDragX = Math.Max(SplitMinPane, Math.Min(x, w - SplitDividerWidth - SplitMinPane));
        SplitDragPreview.HorizontalOffset = _splitDragX - 1.5;
        SplitDragPreview.VerticalOffset = 0;
    }

    private void CommitSplitDrag(double x)
    {
        if (!_splitDragging) return;
        UpdateSplitDrag(x);
        _splitDragging = false;
        SplitDragPreview.IsOpen = false;
        _splitTouchActive = false;
        SplitDividerBar.SetResourceReference(Border.BackgroundProperty, "Theme.Border");
        if (!_splitActive || ContentHost.ColumnDefinitions.Count < 3) return;
        var w = ContentHost.ActualWidth - SplitDividerWidth;
        var left = Math.Max(SplitMinPane, Math.Min(_splitDragX, w - SplitMinPane));
        var right = Math.Max(SplitMinPane, w - left);
        ApplySplitWeights(left, right);
    }

    /// <summary>按给定比例设置左右窗格宽度（1:1 / 2:1 / 3:1 / 4:1 …）。</summary>
    private void ApplySplitWeights(double leftWeight, double rightWeight)
    {
        if (leftWeight <= 0 || rightWeight <= 0) return;
        _splitLeftWeight = leftWeight;
        _splitRightWeight = rightWeight;
        if (!_splitActive)
        {
            if (_selected is null) return;
            EnterSplit(_selected);
            return;
        }
        if (ContentHost.ColumnDefinitions.Count < 3) return;
        ContentHost.ColumnDefinitions[0].Width = new GridLength(leftWeight, GridUnitType.Star);
        ContentHost.ColumnDefinitions[2].Width = new GridLength(rightWeight, GridUnitType.Star);
        SyncSplitTabBarLayout();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(UpdateTabWidths));
    }

    /// <summary>分栏预设：1:1、2:1、3:1、4:1（以及反向），分了屏就立刻调比例，没分屏就按该比例进入分屏。</summary>
    private void ApplySplitRatio(double l, double r) => ApplySplitWeights(l, r);

    /// <summary>
    /// 松手提交：把集合真正移动到空槽位置（视觉上卡片已经在位），
    /// 随后瞬间清掉全部平移（布局与视觉一致，无跳变），再回收幽灵卡片。
    /// 分屏时支持跨段：从源段移除 → 插入目标段的槽位。
    /// </summary>
    private void CommitDrag()
    {
        StopDragFrameLoop();
        if (_dragTab != null)
        {
            // 只有真正拖过（越过阈值）才移动标签；单纯点击不触发排序
            if (_tabDragActive)
            {
                var gap = TabWidth(_dragTab) + 4;
                // 先把每张卡片瞬移到最终目标（与 Move 后的布局一致），避免半程松手时跳变
                for (var i = 0; i < _dragTargetGroup.Count; i++)
                    if (_dragChips.TryGetValue(_dragTargetGroup[i], out var tt))
                        tt.X = ChipGoal(i, _dragSlotIdx, gap);

                if (_splitActive && _dragSourceGroup != null)
                {
                    // 分屏跨段拖拽：从源段移除 → 插入目标段
                    if (!ReferenceEquals(_dragTargetGroup, _dragSourceGroup))
                    {
                        _dragSourceGroup.Remove(_dragTab);
                        _dragTargetGroup.Insert(_dragSlotIdx, _dragTab);
                        // 如果源段空了 → 退出分屏（刚拖的标签就是留下的唯一焦点）
                        if (_splitLeftGroup.Count == 0 || _splitRightGroup.Count == 0)
                        {
                            _selected = _dragTab;
                            ExitSplit();
                        }
                        else
                        {
                            // 窗格当前标签：拖动的标签是源窗格当前 → 显示跟随它进目标窗格，
                            // 源窗格换组内最近激活的；其余情况只需校正不再属于自己组的窗格标签
                            if (ReferenceEquals(_dragTab, _splitLeft))
                            {
                                _splitRight = _dragTab;
                                _splitLeft = _recentActivation.FirstOrDefault(m => _splitLeftGroup.Contains(m))
                                             ?? _splitLeftGroup.First();
                            }
                            else if (ReferenceEquals(_dragTab, _splitRight))
                            {
                                _splitLeft = _dragTab;
                                _splitRight = _recentActivation.FirstOrDefault(m => _splitRightGroup.Contains(m))
                                              ?? _splitRightGroup.First();
                            }
                            else
                            {
                                if (_splitLeft != null && !_splitLeftGroup.Contains(_splitLeft))
                                    _splitLeft = _splitLeftGroup.First();
                                if (_splitRight != null && !_splitRightGroup.Contains(_splitRight))
                                    _splitRight = _splitRightGroup.First();
                            }
                            _selected = _dragTab; // 拖到另一侧 → 焦点跟过去
                            UpdateSplitViews();
                            UpdateSplitTabBar();
                            UpdateWindowTitle();
                            UpdateAddressBar();
                            UpdateToolbar();
                            UpdateTabWidths();            // 宽度按段视口预算：换组后按新段重算
                            ScrollModelIntoView(_dragTab); // 保证换组后的标签在目标段可见
                        }
                    }
                    else
                    {
                        // 同段内排序（_tabs 整体顺序在退出分屏时按左右组重组，这里不必同步）
                        var cur = _dragTargetGroup.IndexOf(_dragTab);
                        if (_dragSlotIdx >= 0 && _dragSlotIdx < _dragTargetGroup.Count && _dragSlotIdx != cur)
                            _dragTargetGroup.Move(cur, _dragSlotIdx);
                    }
                }
                else
                {
                    // 单页模式：在 _tabs 中排序
                    var cur = _tabs.IndexOf(_dragTab);
                    if (_dragSlotIdx >= 0 && _dragSlotIdx < _tabs.Count && _dragSlotIdx != cur)
                        _tabs.Move(cur, _dragSlotIdx);
                }
            }
            RestoreDraggedChip(_dragTab); // 真卡片恢复不透明
            DropGhostToChip(_dragTab);    // 幽灵卡片飞回槽位并淡出
        }
        // 布局已与拖拽视觉一致：清掉所有平移变换
        ResetChipTransforms();
    }

    /// <summary>拖拽开始时浮现幽灵卡片（系统级窗口，仿真实标签外观，跟随鼠标跨越窗口边界）。</summary>
    private void StartTabDrag(TabModel model)
    {
        var w = TabWidth(model);
        // 伪阴影：垫底的深色卡片（偏移 2px）。不用 DropShadowEffect —— 它是 WPF 性能杀手：
        // 强制软件渲染 + 每帧重绘模糊位图（实测 GPU 25%~60%），幽灵卡片每帧移动会卡成幻灯片。
        // 纯几何两层叠放，硬件渲染零开销，视觉效果接近。
        var shadow = new Border
        {
            Width = w, Height = 30,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.FromArgb(0x5F, 0x00, 0x00, 0x00)),
            Margin = new Thickness(0, 2, 0, 0)
        };
        // 真卡片：选中底色 + 细边框，仿真实标签外观
        var card = new Border
        {
            Width = w, Height = 30,
            CornerRadius = new CornerRadius(6),
            Background = ThemeManager.Brush("AccentSoft2"),
            BorderBrush = ThemeManager.Brush("BorderStrong"),
            BorderThickness = new Thickness(1),
            Opacity = 0.96
        };
        var dock = new DockPanel { Margin = new Thickness(10, 0, 8, 0) };
        dock.Children.Add(new TextBlock
        {
            Text = "\uE711", FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 9, Foreground = ThemeManager.Brush("TextMuted"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0)
        });
        DockPanel.SetDock(dock.Children[0], Dock.Right);
        dock.Children.Add(new TextBlock
        {
            Text = model.Title, Foreground = ThemeManager.Brush("TextPrimary"),
            FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        card.Child = dock;

        // 幽灵整体：卡片 + 阴影叠进一个 Grid，交给跨窗口顶层小窗口渲染
        var ghost = new Grid { Width = w, Height = 32 };
        ghost.Children.Add(shadow);
        ghost.Children.Add(card);
        _ghostWindow = new TabDragGhostWindow(ghost);
        _ghostWindow.ShowGhost();

        HideDraggedChip(model);
        MoveGhostTo(Mouse.GetPosition(this));
    }

    /// <summary>幽灵卡片跟随鼠标：把相对本窗口的坐标换算成屏幕 DIP 交给幽灵窗口定位。</summary>
    private void MoveGhostTo(Point relToThis)
    {
        if (_ghostWindow == null) return;
        var phys = PointToScreen(relToThis);
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        _ghostWindow.MoveTo(phys.X / dpi, phys.Y / dpi);
    }

    /// <summary>
    /// 悬停其他窗口标签栏时，把幽灵卡片定位到插入线右侧（线左卡右，同一行）：
    /// 卡片左缘 = 线右缘 + 8，垂直居中于目标标签栏。不再把卡片抬到线上方。
    /// </summary>
    private void PositionGhostAfterLine(MainWindow target, double boundaryX)
    {
        if (_ghostWindow is not { } ghost || _dragTab == null) return;
        var dpi = VisualTreeHelper.GetDpi(target).DpiScaleX;
        var lineLeftDip = target.TabBarGrid.PointToScreen(new Point(boundaryX, 0)).X / dpi;
        var barTopDip = target.TabBarGrid.PointToScreen(new Point(0, 0)).Y / dpi;
        ghost.MoveTo(lineLeftDip + TabWidth(_dragTab) / 2 + 8, barTopDip + TabBarHeight / 2);
    }

    /// <summary>
    /// 甩动（"扔"标签）判定：松手点已在标签栏外（调用方保证），
    /// 若最近 120ms 内鼠标平均速度超过阈值 → 视为"扔"，而不是慢速拖出新建窗口。
    /// 位置用窗口相对 DIP 坐标（与采样一致），不受 DPI 影响。
    /// </summary>
    private bool IsFlickThrow(Point relToThis)
    {
        if (_dragVelHistory.Count < 2) return false;
        var now = DateTime.UtcNow;
        var start = now - TimeSpan.FromMilliseconds(120);
        Point? oldPos = null;
        DateTime oldT = default;
        foreach (var s in _dragVelHistory)
        {
            if (s.T < start) continue;
            oldPos = s.Pos;
            oldT = s.T;
            break;
        }
        if (oldPos is not { } op) return false;
        var dt = (now - oldT).TotalMilliseconds;
        if (dt < 8) return false;
        var dx = relToThis.X - op.X;
        var dy = relToThis.Y - op.Y;
        return Math.Sqrt(dx * dx + dy * dy) / dt >= FlickSpeedThreshold;
    }

    /// <summary>按物理屏幕坐标找距松手点最近的 Nova 窗口（落点在某窗口内则距离为 0，直接命中）。</summary>
    private MainWindow? FindNearestWindow(Point releasePhys)
    {
        MainWindow? best = null;
        var bestDist = double.MaxValue;
        foreach (var w in AllWindows)
        {
            if (ReferenceEquals(w, this) || !w.IsVisible || w.WindowState == WindowState.Minimized) continue;
            var dpi = VisualTreeHelper.GetDpi(w).DpiScaleX;
            var left = w.Left * dpi;
            var top = w.Top * dpi;
            var right = (w.Left + w.ActualWidth) * dpi;
            var bottom = (w.Top + w.ActualHeight) * dpi;
            var cx = Math.Clamp(releasePhys.X, left, right);
            var cy = Math.Clamp(releasePhys.Y, top, bottom);
            var dx = releasePhys.X - cx;
            var dy = releasePhys.Y - cy;
            var dist = dx * dx + dy * dy;
            if (dist < bestDist) { bestDist = dist; best = w; }
        }
        return best;
    }

    /// <summary>
    /// "扔"标签：幽灵卡片从当前位置飞向目标窗口标签栏末尾槽位（自动找位置落地），
    /// 落地淡出后在回调里搬移（重开方案：DetachTab + InsertTabFromWindow）。
    /// 源窗口真卡片保持隐藏直到搬移（视觉 = 卡片飞出窗口），搬移后随标签一起消失。
    /// </summary>
    private void ThrowTabToWindow(TabModel model, MainWindow target)
    {
        var url = model.View.PendingUrl ?? model.View.Url;
        if (string.IsNullOrEmpty(url)) url = null;
        if (_ghostWindow is not { } ghost)
        {
            DetachTab(model);
            target.InsertTabFromWindow(url, target._tabs.Count);
            return;
        }
        ghost.ShowBadge(false); // 飞向既有窗口：藏掉"新建窗口"徽标（其显隐也影响窗口高度）
        // 落地位置：目标标签栏末尾槽位边界 +8（与"线左卡右"同款），垂直居中于标签栏。
        // 高度用固定卡片视觉高 32（卡片30 + 阴影2），不依赖幽灵窗口实时 ActualHeight（徽标刚隐藏，布局未刷新）
        var dpi = VisualTreeHelper.GetDpi(target).DpiScaleX;
        var barTopLeft = target.TabBarGrid.PointToScreen(new Point(0, 0));
        var endDipX = target.TabBarGrid.PointToScreen(new Point(target.TabBarEndBoundaryX(), 0)).X / dpi;
        var barTopDipY = barTopLeft.Y / dpi;
        var landLeft = endDipX + 8;
        var landTop = barTopDipY + TabBarHeight / 2 - 16 - 2;
        _ghostWindow = null; // 幽灵交给飞行动画闭包持有，此后与拖拽状态无关
        ghost.FlyToAndLand(landLeft, landTop, () =>
        {
            // 飞行期间标签可能被关闭（如 Ctrl+W）→ 不再搬移；目标窗口被关 → 回退新建窗口，别丢标签
            if (!_tabs.Contains(model)) return;
            if (!AllWindows.Contains(target) || !target.IsVisible) { MoveTabToNewWindow(model); return; }
            DetachTab(model);
            target.InsertTabFromWindow(url, target._tabs.Count);
        });
    }

    /// <summary>
    /// 松手（同窗口换位）：幽灵卡片原地淡出（不再飞回槽位——飞行动画会把卡片"飘"到标签栏顶部，
    /// 且与刚恢复的真卡片叠成两个卡片，观感很怪，已删除）。
    /// </summary>
    private void DropGhostToChip(TabModel model)
    {
        if (_ghostWindow is not { } ghost) return;
        ghost.FadeAndClose();
        _ghostWindow = null;
    }

    /// <summary>松手（跨窗口去向：合并 / 新建窗口）：幽灵卡片直接淡出。</summary>
    private void EndGhost()
    {
        _ghostWindow?.FadeAndClose();
        _ghostWindow = null;
    }

    /// <summary>拖拽结束：清掉所有卡片的平移变换（布局与视觉一致）。</summary>
    private void ResetChipTransforms()
    {
        foreach (var m in _tabs)
        {
            if (FindChipBorder(m) is { } chip) chip.RenderTransform = null;
        }
        _dragChips.Clear();
    }

    // ==================== 跨窗口拖拽（Maxthon 式：拖出新建窗口 / 拖回合并） ====================

    /// <summary>鼠标是否在本窗口的标签栏区域内（Y 在标签栏高度内且 X 在窗口内）。</summary>
    private bool IsOverOwnTabBar(Point relToThis)
        => relToThis.Y >= 0 && relToThis.Y < TabBarHeight
           && relToThis.X >= 0 && relToThis.X < ActualWidth;

    /// <summary>
    /// 按物理屏幕坐标找鼠标悬停的"其他 Nova 窗口"（只认标签栏区域）。
    /// 返回 (目标窗口, 插入槽位索引, 槽位左边界 TabBarGrid 相对 X)；没有则 (null, 0, 0)。
    /// </summary>
    private (MainWindow? Other, int Index, double BoundaryX) FindOtherTabTarget(Point phys)
    {
        foreach (var w in AllWindows)
        {
            if (ReferenceEquals(w, this) || !w.IsVisible || w.WindowState == WindowState.Minimized) continue;
            var rel = w.TabBarRelPoint(phys);
            if (rel.Y >= 0 && rel.Y < TabBarHeight && rel.X >= 0 && rel.X < w.TabBarGrid.ActualWidth)
            {
                var (idx, bx) = w.CrossInsertSlotAt(rel.X);
                return (w, idx, bx);
            }
        }
        return (null, 0, 0);
    }

    /// <summary>隐藏其他窗口上的插入线（拖拽离开其标签栏 / 回到本窗口时）。</summary>
    private void HideOtherInsertLine()
    {
        _otherDragTarget?.HideCrossInsertLine();
        _otherDragTarget = null;
    }

    /// <summary>幽灵卡片"新建窗口"徽标显隐（离开所有窗口标签栏时提示松手新建）。</summary>
    private void SetNewWindowBadge(bool show) => _ghostWindow?.ShowBadge(show);

    // ---- 以下方法是"目标窗口"侧：供其他窗口拖拽本窗口时调用 ----

    /// <summary>把物理屏幕坐标换算成相对本窗口标签栏的坐标（外部拖拽悬停检测用）。</summary>
    public Point TabBarRelPoint(Point phys) => TabBarGrid.PointFromScreen(phys);

    /// <summary>标签栏末尾槽位的左边界 X（TabBarGrid 相对坐标），供"扔标签"自动落地定位用。</summary>
    public double TabBarEndBoundaryX()
    {
        double acc = 0;
        for (var i = 0; i < _tabs.Count; i++) acc += TabWidth(_tabs[i]) + 4;
        return TabScroller.Margin.Left + acc - TabScroller.HorizontalOffset;
    }

    /// <summary>
    /// 跨窗口插入槽位：返回 (索引, 槽位左边界 X)。槽位左边界 = 第 idx 个标签的左缘
    /// （TabBarGrid 相对坐标，插入线就画在这里）。分屏中合并 → 追加末尾，返回 (-1, -1) 不显示插入线。
    /// </summary>
    public (int Index, double BoundaryX) CrossInsertSlotAt(double relX)
    {
        if (_splitActive) return (-1, -1); // 分屏中合并走 InsertTabFromWindow 的先退分屏逻辑
        var x = relX - TabScroller.Margin.Left + TabScroller.HorizontalOffset;
        double acc = 0;
        for (var i = 0; i < _tabs.Count; i++)
        {
            var w = TabWidth(_tabs[i]);
            if (x < acc + w / 2)
                return (i, TabScroller.Margin.Left + acc - TabScroller.HorizontalOffset);
            acc += w + 4;
        }
        return (_tabs.Count, TabScroller.Margin.Left + acc - TabScroller.HorizontalOffset);
    }

    /// <summary>外部拖拽悬停本窗口标签栏：在槽位左边界显示蓝色竖线（分屏中不显示，合并走追加）。</summary>
    public void ShowCrossInsertLine(double boundaryX)
    {
        if (_splitActive) return;
        Canvas.SetLeft(CrossDragLine, Math.Clamp(boundaryX, 0, TabBarGrid.ActualWidth) - 1);
        CrossDragLayer.Visibility = Visibility.Visible;
    }

    public void HideCrossInsertLine() => CrossDragLayer.Visibility = Visibility.Collapsed;

    /// <summary>
    /// 跨窗口合并：把外部窗口拖来的标签以指定索引插入本窗口。
    /// 目标窗口处于分屏时先退出分屏（插入语义简单可预测），随后"重开"标签导航到该地址。
    /// </summary>
    public void InsertTabFromWindow(string? url, int index)
    {
        if (_splitActive) ExitSplit();
        var model = NewTab(url);
        if (index >= 0 && index < _tabs.Count)
        {
            var cur = _tabs.IndexOf(model);
            if (cur != index && cur >= 0) _tabs.Move(cur, index);
        }
        SelectTab(model);
        UpdateTabWidths();
        ScrollModelIntoView(model);
        ScheduleSessionSave();
    }

    /// <summary>拖拽期间把被拖标签完全隐藏（空槽感），可见卡片由幽灵卡片代劳。</summary>
    private void HideDraggedChip(TabModel model)
    {
        if (FindChipBorder(model) is { } chip) chip.Opacity = 0;
    }

    private void RestoreDraggedChip(TabModel model)
    {
        if (FindChipBorder(model) is { } chip) chip.Opacity = 1.0;
    }

    /// <summary>通过 ItemsControl 容器定位真实标签卡片（DataTemplate 根 Border）。</summary>
    private Border? FindChipBorder(TabModel model)
    {
        // 单页段
        if (TabStrip.ItemContainerGenerator.ContainerFromItem(model) is ContentPresenter cp)
            return FindVisualChild<Border>(cp);
        // 分屏右段
        if (TabStripRight.ItemContainerGenerator.ContainerFromItem(model) is ContentPresenter cpRight)
            return FindVisualChild<Border>(cpRight);
        // 分屏左段
        if (TabStripLeft.ItemContainerGenerator.ContainerFromItem(model) is ContentPresenter cpLeft)
            return FindVisualChild<Border>(cpLeft);
        return null;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) return t;
            if (FindVisualChild<T>(child) is { } r) return r;
        }
        return null;
    }

    /// <summary>把鼠标在标签栏内的 x 换算成目标标签索引（按标签实际渲染宽度累计，中心点判定）。</summary>
    private int IndexAtContentX(double x)
    {
        var contentX = x + TabScroller.HorizontalOffset;
        double acc = 0;
        for (var i = 0; i < _tabs.Count; i++)
        {
            var w = TabWidth(_tabs[i]);
            if (contentX < acc + w / 2) return i;
            acc += w + 4;
        }
        return _tabs.Count - 1;
    }

    // ==================== 分屏（F10 / 工具栏按钮，分隔条可拖宽） ====================
    // Maxthon 语义：一分为二同时浏览两个网页；两侧各可开多个标签，标签可在两侧间拖动；
    // 某侧标签拖空/关空 → 自动退出分屏；再按 F10 / 按钮也退出。
    // 分组：焦点卡片 + 焦点右侧所有标签 → 右窗格组；焦点左侧（不含焦点）→ 左窗格组；
    // 标签栏左右两段与下方窗格联动对齐（左段右缘 = 窗格分隔线）。

    /// <summary>
    /// 分屏开关：未分屏 → 按 Maxthon 语义分组进入分屏；已分屏 → 退出。
    /// 布局方案：ContentHost 是单 Grid，分屏时动态切成 3 列（左 / 分隔条 / 右），
    /// 左右窗格当前标签视图只改 Grid.Column 和 Visibility，不搬移父级 —— WebView 实例保持，
    /// 页面状态 / 历史 / Cookie 全部不丢。标签栏同步切成两段（左组 / 右组）。
    /// </summary>
    private void ToggleSplit()
    {
        if (_splitActive) { ExitSplit(); return; }
        if (_selected == null) return;
        EnterSplit(_selected);
    }

    /// <summary>
    /// 按 Maxthon 语义分组：焦点卡片及其右侧所有标签 → 右组；焦点左侧（不含焦点）→ 左组。
    /// 分屏总是可行：焦点在最左导致左组为空时，左窗格补一个新 NTP。
    /// </summary>
    private void EnterSplit(TabModel focus)
    {
        var i = _tabs.IndexOf(focus);
        _splitLeftGroup.Clear();
        _splitRightGroup.Clear();
        for (var k = 0; k < i; k++) _splitLeftGroup.Add(_tabs[k]);
        for (var k = i; k < _tabs.Count; k++) _splitRightGroup.Add(_tabs[k]);

        _splitRight = focus;
        // 左窗格默认显示左组中最近激活过的标签（无则取第一个）
        _splitLeft = _recentActivation.FirstOrDefault(m => _splitLeftGroup.Contains(m))
                     ?? _splitLeftGroup.FirstOrDefault();
        if (_splitLeft == null)
        {
            // 焦点是最左标签：左窗格空 → 补一个新 NTP，保证两侧都有页
            var fresh = NewTab(activate: false);
            _splitLeftGroup.Add(fresh);
            _splitLeft = fresh;
        }

        _splitActive = true;

        // 内容区：切成 3 列 2 行（行0=窗格标题栏，行1=内容），左右窗格各自显示
        ContentHost.ColumnDefinitions.Clear();
        ContentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_splitLeftWeight, GridUnitType.Star) });
        ContentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SplitDividerWidth) });
        ContentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_splitRightWeight, GridUnitType.Star) });
        ContentHost.RowDefinitions.Clear();
        ContentHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
        ContentHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        SplitDivider.Visibility = Visibility.Visible;
        PaneTitleLeft.Visibility = Visibility.Visible;
        PaneTitleRight.Visibility = Visibility.Visible;

        // 标签栏：左右两个独立滚动区，左段右缘与下方窗格分隔线对齐。
        // 单页段必须卸载绑定：折叠的 ItemsControl 仍会生成容器，
        // 不卸载的话 FindChipBorder 会找到隐藏卡片，拖拽变换全作用在看不见的副本上
        TabScroller.Visibility = Visibility.Collapsed;
        TabStrip.ItemsSource = null;
        TabScrollerLeft.Visibility = Visibility.Visible;
        TabScrollerRight.Visibility = Visibility.Visible;
        TabStripLeft.ItemsSource = _splitLeftGroup;
        TabStripRight.ItemsSource = _splitRightGroup;

        UpdateSplitViews();
        UpdateSplitTabBar();
        UpdateSplitButton();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            SyncSplitTabBarLayout(); // 左段右缘对齐窗格分隔线
            UpdateTabWidths();       // 两段标签宽度按各自视口分配
        }));
    }

    private void ExitSplit()
    {
        if (!_splitActive) return;
        _splitActive = false;
        foreach (var m in _tabs) m.IsPaneActive = false;

        // 标签总顺序按"左组在前、右组在后"重组：退出后顺序与分屏时两侧所见一致
        var merged = new List<TabModel>(_splitLeftGroup.Count + _splitRightGroup.Count);
        merged.AddRange(_splitLeftGroup);
        merged.AddRange(_splitRightGroup);
        if (merged.Count == _tabs.Count)
        {
            for (var idx = 0; idx < merged.Count; idx++)
            {
                var cur = _tabs.IndexOf(merged[idx]);
                if (cur != idx) _tabs.Move(cur, idx);
            }
        }

        // 内容区还原单列单行，只显示当前选中标签
        _splitDragging = false;
        SplitDragPreview.IsOpen = false;
        ContentHost.ColumnDefinitions.Clear();
        ContentHost.RowDefinitions.Clear();
        SplitDivider.Visibility = Visibility.Collapsed;
        PaneTitleLeft.Visibility = Visibility.Collapsed;
        PaneTitleRight.Visibility = Visibility.Collapsed;
        foreach (var m in _tabs)
        {
            Grid.SetColumn(m.View, 0);
            Grid.SetRow(m.View, 0);
            m.View.Visibility = ReferenceEquals(m, _selected) ? Visibility.Visible : Visibility.Collapsed;
        }

        // 标签栏还原单段全量
        TabScroller.Visibility = Visibility.Visible;
        TabScrollerLeft.Visibility = Visibility.Collapsed;
        TabScrollerRight.Visibility = Visibility.Collapsed;
        TabColLeft.Width = new GridLength(1, GridUnitType.Star);
        TabStripLeft.ItemsSource = null;
        TabStripRight.ItemsSource = null;
        TabStrip.ItemsSource = _tabs;
        _splitLeftGroup.Clear();
        _splitRightGroup.Clear();
        _splitLeft = _splitRight = null;
        UpdateSplitButton();
        UpdateWindowTitle();
        ScrollSelectedIntoView();
        UpdateTabWidths(); // 分屏时宽度固定，退出后重新按焦点收缩
        ScheduleSessionSave(); // 标签顺序变了 → 落盘
    }

    /// <summary>把左右窗格的当前标签显示到内容区两列（视图不搬移，只改行列与可见性）。</summary>
    private void UpdateSplitViews()
    {
        if (!_splitActive || _splitLeft == null || _splitRight == null) return;
        foreach (var m in _tabs)
        {
            var isLeft = ReferenceEquals(m, _splitLeft);
            var isRight = ReferenceEquals(m, _splitRight);
            m.View.Visibility = isLeft || isRight ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumn(m.View, isLeft ? 0 : isRight ? 2 : 0);
            Grid.SetRow(m.View, 1); // 内容在窗格标题栏下方那一行
        }
        _splitLeft.View.Resume();
        _splitRight.View.Resume(); // 窗格显示出来的标签立即唤醒
        if (_splitLeft.View.PendingUrl != null) _splitLeft.View.EnsureInitialized(_userDataFolder);
        else _splitLeft.View.NavigatePending(); // 懒加载标签显示出来才创建内核并加载；普通标签由 NewTab 初始化，不可抢先
        if (_splitRight.View.PendingUrl != null) _splitRight.View.EnsureInitialized(_userDataFolder);
        else _splitRight.View.NavigatePending();
        UpdatePaneTitles();
    }

    /// <summary>刷新左右窗格标题栏（只显示各自当前标签的标题）。</summary>
    private void UpdatePaneTitles()
    {
        PaneTitleLeftText.Text = _splitLeft?.Title ?? "";
        PaneTitleRightText.Text = _splitRight?.Title ?? "";
    }

    /// <summary>标签栏高亮：左右窗格当前显示标签各自高亮（IsPaneActive）。</summary>
    private void UpdateSplitTabBar()
    {
        foreach (var m in _tabs)
            m.IsPaneActive = ReferenceEquals(m, _splitLeft) || ReferenceEquals(m, _splitRight);
    }

    private void SplitButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SplitButton, Placement = PlacementMode.Bottom };
        menu.Items.Add(new MenuItem
        {
            Header = _splitActive ? $"分栏比例（左右）  {FormatSplitRatio()}" : "分栏（左右比例）",
            IsEnabled = false,
        });
        menu.Items.Add(new Separator());
        foreach (var (label, l, r) in new (string, double, double)[]
                 {
                     ("1 : 1　左右平分", 1, 1),
                     ("2 : 1　左宽右窄", 2, 1),
                     ("3 : 1　左宽右窄", 3, 1),
                     ("4 : 1　左宽右窄", 4, 1),
                     ("1 : 2　左窄右宽", 1, 2),
                     ("1 : 3　左窄右宽", 1, 3),
                     ("1 : 4　左窄右宽", 1, 4),
                 })
        {
            var mi = new MenuItem
            {
                Header = label,
                IsChecked = _splitActive && Math.Abs(_splitLeftWeight / _splitRightWeight - l / r) < 0.005,
            };
            var wl = l; var wr = r;
            mi.Click += (_, _) => ApplySplitWeights(wl, wr);
            menu.Items.Add(mi);
        }
        if (_splitActive)
        {
            menu.Items.Add(new Separator());
            var exit = new MenuItem { Header = "退出分栏（F10）" };
            exit.Click += (_, _) => ExitSplit();
            menu.Items.Add(exit);
        }
        menu.IsOpen = true;
    }

    private string FormatSplitRatio()
    {
        if (_splitLeftWeight <= 0 || _splitRightWeight <= 0) return "1 : 1";
        var l = _splitLeftWeight; var r = _splitRightWeight;
        foreach (var (a, b) in new (int, int)[] { (1, 1), (2, 1), (3, 1), (4, 1), (1, 2), (1, 3), (1,4) })
            if (Math.Abs(l / r - (double)a / b) < 0.005) return $"{a} : {b}";
        var ratio = r > 0 ? l / r : 1;
        return $"{ratio:0.##} : 1";
    }

    private void PrivateButton_Click(object sender, RoutedEventArgs e) => NewPrivateWindow().Show();

    private void DownloadButton_Click(object sender, RoutedEventArgs e) => DownloadManager.OpenWindow(this);

    private BookmarkWindow? _bookmarkWindow;
    private void BookmarkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_bookmarkWindow is { IsVisible: true }) _bookmarkWindow.Activate();
        else { _bookmarkWindow = new BookmarkWindow { Owner = this }; _bookmarkWindow.Show(); }
    }

    private void ReaderButton_Click(object sender, RoutedEventArgs e) => ToggleReaderMode();

    /// <summary>在线电视：确保本地代理服务已启动，新标签打开电视页（央视/卫视/国际直播）。</summary>
    private void TvButton_Click(object sender, RoutedEventArgs e)
    {
        TvServer.EnsureStarted();
        NewTab(TvServer.BaseUrl + "/");
    }

    /// <summary>点窗格标题栏 → 聚焦该窗格（地址栏/前进后退/刷新随之切换到该窗格的页面）。</summary>
    private void PaneTitleLeft_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_splitLeft != null) SelectTab(_splitLeft);
    }

    private void PaneTitleRight_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_splitRight != null) SelectTab(_splitRight);
    }

    private void UpdateSplitButton()
    {
        SplitButton.Background = _splitActive
            ? ThemeManager.Brush("Pressed")
            : Brushes.Transparent;
        SplitButton.ToolTip = _splitActive
            ? Locale.Get("Str.SplitExit")
            : Locale.Get("Str.SplitTip");
    }

    // ==================== 标签悬停 2 秒自动聚焦（轮询检测，最可靠） ====================

    /// <summary>
    /// 每 200ms 检查：鼠标已静止 4 秒、且光标恰好停在某个非焦点标签上 → 聚焦它。
    /// 鼠标一动就重置计时（_lastMouseActivity），切换后留 1.5s 冷却防止布局抖动连环切。
    /// 拖拽期间计时器已在按下时停转，这里再叠加软守卫作双保险。
    /// </summary>
    private void OnHoverPoll(object? sender, EventArgs e)
    {
        if (_dragTab != null || _tabDragActive || _dragCandidate || _splitActive) return;      // 拖拽/拖动窗口/分屏中
        if ((DateTime.Now - _lastMouseActivity).TotalMilliseconds < 4000) return; // 鼠标近 4s 内动过
        if ((DateTime.Now - _lastHoverSwitch).TotalSeconds < 1.5) return;        // 切换后冷却
        var m = TabAtPoint(Mouse.GetPosition(TabStrip));
        if (m != null && !ReferenceEquals(m, _selected))
        {
            SelectTab(m);
            _lastHoverSwitch = DateTime.Now;
        }
    }

    /// <summary>命中测试：返回鼠标坐标下的标签（不在标签上返回 null）。</summary>
    private TabModel? TabAtPoint(Point p)
    {
        var hit = VisualTreeHelper.HitTest(TabStrip, p);
        if (hit?.VisualHit is not DependencyObject d) return null;
        return FindTabModel(d);
    }

    /// <summary>向上查找点按是否落在某个标签页上。</summary>
    private static TabModel? FindTabModel(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is Border { DataContext: TabModel m }) return m;
            d = VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null)
        {
            if (d is T t) return t;
            d = VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    // ==================== 后退 / 前进历史菜单 ====================

    private void NavButton_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button btn || _selected == null) return;
        var entries = ReferenceEquals(btn, BackButton)
            ? _selected.View.BackHistory
            : _selected.View.ForwardHistory;

        var menu = btn.ContextMenu;
        if (menu == null)
        {
            menu = new ContextMenu();
            btn.ContextMenu = menu;
        }
        menu.Items.Clear();
        if (entries.Count == 0) return;
        foreach (var (url, title) in entries)
        {
            var item = new MenuItem
            {
                Header = string.IsNullOrWhiteSpace(title) ? url : title,
                ToolTip = url
            };
            item.Click += (_, _) => _selected?.View.Navigate(url);
            menu.Items.Add(item);
        }
    }

    // ==================== 全局快捷键 ====================

    // ==================== 全屏（F11） ====================

    /// <summary>
    /// F11 全屏开关：隐藏标签栏/工具栏，窗口最大化覆盖整个显示器（含任务栏）。
    /// 退出时恢复进入前的窗口状态（最大化/普通）。全屏下按 Esc 同样退出。
    /// </summary>
    private void ToggleFullScreen()
    {
        if (!_isFullScreen)
        {
            _fullScreenPrevState = WindowState;      // 记住进入前的状态，退出时还原
            TabStripBorder.Visibility = Visibility.Collapsed; // 隐藏标签栏
            ToolbarBorder.Visibility = Visibility.Collapsed;  // 隐藏工具栏
            _isFullScreen = true;                    // 先置标志：WM_GETMINMAXINFO 据此返回全屏显示器矩形
            // 若窗口本来就是最大化，直接赋 Maximized 是 no-op，不会重新查询 WM_GETMINMAXINFO，
            // 窗口仍停在"工作区大小"（任务栏上方）。必须先回 Normal 再最大化，才能拿到覆盖任务栏的全屏矩形。
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            ShowFullScreenHint();
            UpdateStatusBarVisibility(); // 全屏隐藏底部状态栏
        }
        else
        {
            _isFullScreen = false;                   // 先清标志：恢复最大化时回到工作区（任务栏可见）
            TabStripBorder.Visibility = Visibility.Visible;
            ToolbarBorder.Visibility = Visibility.Visible;
            // 当前必为 Maximized；若目标也是 Maximized，直接赋值是 no-op，窗口会卡在覆盖任务栏的全屏矩形。
            // 必须先回 Normal 再恢复目标状态（同帧连续赋值，ShowWindowAsync 消息串行处理，不会闪屏）。
            WindowState = WindowState.Normal;
            if (_fullScreenPrevState == WindowState.Maximized)
                WindowState = WindowState.Maximized;
            HideFullScreenHint();
            UpdateStatusBarVisibility(); // 退出全屏恢复状态栏
        }
    }

    /// <summary>显示"按 Esc 或 F11 退出全屏"提示条，3.2s 后自动淡出。</summary>
    private void ShowFullScreenHint()
    {
        FullScreenHint.IsOpen = true;
        FullScreenHint.Opacity = 1;
        _fullScreenHintTimer.Stop();
        _fullScreenHintTimer.Start();
    }

    /// <summary>淡出并隐藏全屏提示条（定时器触发 / 退出全屏时调用）。</summary>
    private void HideFullScreenHint()
    {
        _fullScreenHintTimer.Stop();
        if (!FullScreenHint.IsOpen) return;
        var fade = new DoubleAnimation(FullScreenHint.Opacity, 0, TimeSpan.FromMilliseconds(400));
        fade.Completed += (_, _) => FullScreenHint.IsOpen = false;
        FullScreenHint.BeginAnimation(OpacityProperty, fade);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        if (e.Key == Key.F11 && !ctrl && !alt && !shift) { ToggleFullScreen(); e.Handled = true; return; } // 全屏开关
        if (ctrl && shift && e.Key == Key.A) { SetAgentPanel(!_agentOpen); e.Handled = true; return; } // AI 助手侧栏
        if (ctrl && shift && e.Key == Key.E) { Nova.Browser.Shell.ShellHost.EnterTeach(); e.Handled = true; return; } // 进入教学形态（返回：Ctrl+Shift+B）
#if DEBUG
        if (ctrl && shift && e.Key == Key.F12) { _ = Nova.Browser.Shell.TaskRunner.RunFakeAsync("一键备课（自测）", "deck.pipeline", 12); e.Handled = true; return; } // 开发自测：跑一个假任务看跨形态进度指示
#endif
        if (ctrl && shift && e.Key == Key.T) { ReopenClosedTab(); e.Handled = true; return; } // 重新打开已关闭标签
        if (ctrl && !shift && e.Key == Key.T) { NewTab(); e.Handled = true; return; }
        if (ctrl && !shift && !alt && !e.IsRepeat && e.Key == Key.F) { ShowFindBar(); e.Handled = true; return; } // 页面内查找（全局钩子优先，此处兜底；长按重复键由钩子吞掉，这里防漏）
        if (ctrl && !shift && !alt && !e.IsRepeat && e.Key == Key.H) { ToggleHistoryWindow(); e.Handled = true; return; } // Ctrl+H：历史窗口开关（全局钩子优先，此处兜底；长按重复键由钩子吞掉，这里防漏）
        if (ctrl && !shift && e.Key == Key.N) { NewWindow(); e.Handled = true; return; } // 新建窗口
        if (ctrl && shift && e.Key == Key.N) { NewPrivateWindow().Show(); e.Handled = true; return; } // 新建私密窗口
        if (ctrl && shift && e.Key == Key.Delete)
        { _ = RequestClearBrowsingDataAsync(); e.Handled = true; return; } // 一键清理（与设置面板按钮共用）
        if (ctrl && e.Key == Key.W) { if (_selected != null && !_selected.IsPinned) CloseTab(_selected); e.Handled = true; return; } // 固定标签锁定：Ctrl+W 不可关
        if (ctrl && e.Key == Key.L) { AddressBar.Focus(); AddressBar.SelectAll(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Tab)
        {
            if (_selected != null && _tabs.Count > 1)
            {
                var i = _tabs.IndexOf(_selected);
                var next = shift ? (i - 1 + _tabs.Count) % _tabs.Count : (i + 1) % _tabs.Count;
                SelectTab(_tabs[next]);
            }
            e.Handled = true; return;
        }
        if (e.Key == Key.F5) { _selected?.View.Reload(); e.Handled = true; return; }
        if (e.Key == KeyInterop.KeyFromVirtualKey(AppSettings.ReaderHotkey)) { ToggleReaderMode(); e.Handled = true; return; } // 阅读模式开关
        if (e.Key == KeyInterop.KeyFromVirtualKey(AppSettings.SplitHotkey)) { ToggleSplit(); e.Handled = true; return; } // 兜底（全局钩子已处理网页聚焦场景）
        if (e.Key == Key.Escape)
        {
            if (_isFullScreen) { ToggleFullScreen(); e.Handled = true; return; } // 全屏时 Esc 优先退出（Chrome 习惯）
            _selected?.View.Stop(); e.Handled = true; return;
        }
        if (alt && e.Key == Key.Left) { _selected?.View.GoBack(); e.Handled = true; return; }
        if (alt && e.Key == Key.Right) { _selected?.View.GoForward(); e.Handled = true; return; }

        base.OnPreviewKeyDown(e);
    }

    // ==================== 全局 AI 助手侧栏（IAgentHost，scope=global） ====================

    private string _agentCoursewarePath = "";
    private string _agentCoursewareTitle = "";

    public string Scope => "global";
    public string? CoursewarePath => _agentCoursewarePath.Length > 0 ? _agentCoursewarePath : null;
    public string CoursewareTitle
    {
        get
        {
            if (_agentCoursewarePath.Length > 0 && _agentCoursewareTitle.Length > 0)
                return _agentCoursewareTitle;
            if (_agentCoursewarePath.Length > 0)
                return Path.GetFileNameWithoutExtension(_agentCoursewarePath);
            var title = _selected?.View?.Title;
            return !string.IsNullOrWhiteSpace(title) ? title! : "浏览器助手";
        }
    }
    public string SelectedPage => "";

    private void SetAgentCourseware(string? path)
    {
        var full = "";
        try { full = string.IsNullOrWhiteSpace(path) ? "" : Path.GetFullPath(path); }
        catch { full = (path ?? "").Trim(); }
        _agentCoursewarePath = full;
        _agentCoursewareTitle = "";
        if (full.Length > 0 && File.Exists(full))
        {
            try { _agentCoursewareTitle = CoursewareLibraryWindow.LoadLesson(full)?.Title ?? ""; } catch { /* 用文件名 */ }
            if (_agentCoursewareTitle.Length == 0) _agentCoursewareTitle = Path.GetFileNameWithoutExtension(full);
        }
    }

    public Task<string> GetCurrentYamlAsync(CancellationToken ct)
        => AgentDeckBridge.GetYamlAsync(this, _agentCoursewarePath, ct);

    public async Task<AgentApplyOutcome> ApplyYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.ApplyAsync(this, _agentCoursewarePath, yaml, source, note, ct);
        if (outcome.Ok)
        {
            SetAgentCourseware(outcome.Path);
            await AgentDeckBridge.BindSessionAsync(this, AgentPanel, _agentCoursewarePath, _agentCoursewareTitle);
        }
        return outcome;
    }

    public async Task<AgentApplyOutcome> GenerateYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.GenerateAsync(this, yaml, source, note, ct);
        if (outcome.Ok)
        {
            SetAgentCourseware(outcome.Path);
            await AgentDeckBridge.BindSessionAsync(this, AgentPanel, _agentCoursewarePath, _agentCoursewareTitle);
        }
        return outcome;
    }

    public async Task<AgentApplyOutcome> RevertAsync(string? checkpointId, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.RevertAsync(this, _agentCoursewarePath, checkpointId, ct);
        if (outcome.Ok) SetAgentCourseware(outcome.Path.Length > 0 ? outcome.Path : _agentCoursewarePath);
        return outcome;
    }

    public async Task<AgentApplyOutcome> OpenCoursewareAsync(string path, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.OpenAsync(this, path, ct);
        if (outcome.Ok)
        {
            SetAgentCourseware(outcome.Path.Length > 0 ? outcome.Path : path);
            await AgentDeckBridge.BindSessionAsync(this, AgentPanel, _agentCoursewarePath, _agentCoursewareTitle);
        }
        return outcome;
    }

    public Task<string> ConfirmAsync(string tool, string action, string summary, string risk, CancellationToken ct)
        => AgentPanel.ConfirmAsync(tool, action, summary, risk, ct);

    public Task<string> PlayAsync(int page, CancellationToken ct)
        => AgentDeckBridge.PlayAsync(this, _agentCoursewarePath, page, ct);

    private void AgentToggle_Click(object sender, RoutedEventArgs e) => SetAgentPanel(!_agentOpen);

    private void SetAgentPanel(bool open)
    {
        _agentOpen = open;
        var w = AgentPanelLayout.ClampWidth(_agentWidth, ActualWidth > 0 ? ActualWidth : Width);
        AgentSplitCol.Width = open ? new GridLength(12) : new GridLength(0);
        AgentCol.Width = open ? new GridLength(w) : new GridLength(0);
        AgentSplitter.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        AgentPanelBorder.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (!open) return;
        if (!_agentAttached)
        {
            _agentAttached = true;
            AgentPanel.Attach(this);
        }
        AgentPanel.RefreshContext();
    }

    /// <summary>面板顶栏「⇔」预设宽度：narrow / normal / wide / half / collapse（一体机触屏不用拖分隔条）。</summary>
    private void AgentWidth_Requested(string action)
    {
        if (string.Equals(action, "collapse", StringComparison.OrdinalIgnoreCase))
        {
            if (_agentOpen) SetAgentPanel(false);
            return;
        }
        var w = AgentPanelLayout.ResolveWidth(action, ActualWidth > 0 ? ActualWidth : Width);
        if (w <= 0) return;
        _agentWidth = w;
        if (!_agentOpen) SetAgentPanel(true);
        else AgentCol.Width = new GridLength(w);
        try { AgentUiPrefs.SetPanelWidth("browser", w); } catch { /* 忽略 */ }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _sessionSaveTimer?.Stop();
        _fullScreenHintTimer.Stop(); // 全屏提示条定时器：窗口关闭时一并停掉
        SaveSessionNow(); // 全量快照（含本窗）：退出前把所有窗口的标签写进会话文件
        // 关窗时若正在录屏：收掉控制条/红框并放弃该次录制（临时文件一并清理）。
        // 保存流程依赖 UI 线程的消息循环与提示窗，关窗阶段继续走会留下"半保存"的孤儿文件。
        _recControlBar?.CloseSafe();
        _recControlBar = null;
        try { _recFrame?.Close(); } catch { /* 已关闭 */ }
        _recFrame = null;
        _recorder?.Cancel();
        _recorder = null;
        _keyboardHook?.Dispose(); // 卸载全局键盘钩子
        foreach (var m in _tabs) m.View.Dispose();
        AllWindows.Remove(this);
        // 最后一个浏览器窗口关闭时一并关掉所有截图贴图：它们是独立顶层窗口，
        // 不关的话 WPF 会认为还有窗口、进程留在后台占着单实例互斥体，
        // 老师重新打开 Nova 就会弹「已在运行但没有窗口」，只能去任务管理器强杀。
        if (AllWindows.Count == 0) PostitWindow.CloseAll();
        // 移除后再存一次 → 会话文件与"存活窗口"完全一致（重启不会复活已关窗口的标签）。
        // 若本窗是最后一个正常窗口：上面那次写入保留着它的标签，重启照常恢复。
        if (MainWindow.AllWindows.FirstOrDefault(w => !w.IsPrivate) is { } next)
            next.SaveSessionNow();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _resizeHook?.Dispose(); // 卸载边缘缩放钩子
        base.OnClosed(e);
        // 私密窗口：延迟删除临时数据目录（等浏览器进程释放文件后再清，确保痕迹不留）
        if (IsPrivate)
        {
            var dir = _userDataFolder;
            _ = Task.Delay(3000).ContinueWith(_ =>
            {
                try { Directory.Delete(dir, recursive: true); }
                catch { /* 进程仍占用则留待下次系统清理 */ }
            }, TaskScheduler.Default);
        }
    }
}
