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
using System.Windows.Media.Imaging;
using System.Windows.Controls.Primitives;
using Nova.Browser.Controls;
using Nova.Browser.Models;

namespace Nova.Browser;

/// <summary>
/// 主窗口：标签栏 + 工具栏 + 内容区。
/// 内容区用叠放 Grid 托管所有标签页的 WebView，通过 Visibility 切换显示哪个标签
/// （隐藏时 WebView 进程仍在，保留页面状态）。
/// 标签栏绑定的是 TabModel 集合（纯数据），WebView 视图只在内容区，两者绝不混用。
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>所有已打开的主窗口。多窗口共用同一 UserDataFolder（Cookie / 登录态互通）。</summary>
    public static readonly List<MainWindow> AllWindows = new();

    /// <summary>主窗口 = 第一个打开的窗口：会话文件（崩溃恢复）只由它写，关闭时移交给剩余窗口。</summary>
    public static MainWindow? Primary => AllWindows.Count > 0 ? AllWindows[0] : null;

    /// <summary>Show() 前设置：新窗口要打开的第一个标签地址（null = 新标签页 / 恢复会话）。</summary>
    public string? InitialUrl { get; set; }

    /// <summary>私密窗口：独立临时 UserDataFolder（Cookie/历史与正常窗口完全隔离），
    /// 关闭后目录整体删除，不参与会话保存/恢复。</summary>
    public bool IsPrivate { get; private set; }

    private readonly ObservableCollection<TabModel> _tabs = new();
    private string _userDataFolder; // 私密窗口由工厂替换为独立临时目录
    private TabModel? _selected;
    private int _tabSeq;
    private IntPtr _windowIcon;
    private KeyboardHook? _keyboardHook; // 全局低级键盘钩子：F1 截图 / 悬停贴图 Esc 即删
    private ResizeMouseHook? _resizeHook; // 全局低级鼠标钩子：去框后四边缩放补偿
    private bool _captureOpen;           // 截图覆盖窗口是否已打开（防 F1 连按嵌套）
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
        // 无边框窗口没有标题栏，图标用于任务栏 / Alt+Tab 显示
        Icon = new System.Windows.Media.Imaging.BitmapImage(
            new Uri("pack://application:,,,/Assets/Nova.png"));
        SourceInitialized += OnSourceInitialized;
        _userDataFolder = App.UserDataFolder;
        AllWindows.Add(this); // 登记到窗口表（第一个 = 主窗口，负责写会话文件）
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
        };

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
        _ = tab.InitializeAsync(url ?? GetNtpUrl(), _userDataFolder);
        ScheduleSessionSave();
        UpdateTabWidths();
        return model;
    }

    private void CloseTab(TabModel model)
    {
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
        model.View.NavigatePending(); // 懒加载标签被选中 → 立即加载真正的网页
        UpdateTabWidths();       // 焦点标签加宽、其余压缩
        ScrollSelectedIntoView(); // 保证焦点标签始终可见
        UpdateWindowTitle();
        UpdateAddressBar();
        UpdateToolbar();
        SyncLoadingProgress(); // 切到加载中的标签 → 进度条恢复推进；否则隐藏
        RestartFindOnSelectedTab(); // 查找栏开着 → 新标签上继续查找
        UpdateStatusTextForSelectedTab(); // 状态栏跟随新标签的加载状态
    }

    private TabModel? ModelOf(BrowserTab view) => _tabs.FirstOrDefault(m => ReferenceEquals(m.View, view));

    /// <summary>所有标签（供全局功能遍历，如导入备份后广播设置）。</summary>
    public IReadOnlyList<TabModel> AllTabs() => _tabs;

    /// <summary>打开地址（书签等外部调用：当前标签跳转，无标签则新建）。</summary>
    public void OpenUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return;
        if (_selected != null) _selected.View.Navigate(url);
        else NewTab(url);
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
            if (!AppSettings.BackgroundThrottleEnabled || v.Visibility == Visibility.Visible)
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
        if (!ReferenceEquals(sender, _selected?.View)) return;
        if (StatusBarBorder.Visibility != Visibility.Visible) return;
        var display = string.IsNullOrEmpty(text) ? LoadingStatusText() : text;
        StatusBarText.Text = display;
        // 每次更新都重启 3 秒超时隐藏，防止 B 站等页面通过 window.status 持续推送 URL
        _statusBarHideTimer.Stop();
        if (!string.IsNullOrEmpty(display))
            _statusBarHideTimer.Start();
    }

    /// <summary>加载中的状态文案（加载中 → "正在加载…"，否则空）。</summary>
    private string LoadingStatusText()
        => _selected?.View.IsLoading == true ? "正在加载…" : "";

    /// <summary>切换标签后同步状态栏（显示新标签的加载状态；悬停文本等再次悬停时更新）。</summary>
    private void UpdateStatusTextForSelectedTab()
    {
        if (StatusBarBorder.Visibility != Visibility.Visible) return;
        StatusBarText.Text = LoadingStatusText();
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

    /// <summary>更新地址栏缩放百分比显示（当前标签的缩放比例）。</summary>
    private void UpdateZoomLabel()
    {
        var z = _selected?.View.ZoomFactor ?? 1.0;
        ZoomLabelText.Text = $"{(int)Math.Round(z * 100)}%";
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

    /// <summary>新建私密窗口（Ctrl+Shift+N）：独立临时数据目录，关闭即整体删除。</summary>
    public static MainWindow NewPrivateWindow(string? initialUrl = null)
    {
        var win = new MainWindow { IsPrivate = true, InitialUrl = initialUrl };
        win._userDataFolder = CreatePrivateFolder();
        return win;
    }

    /// <summary>私密窗口专用数据目录：%LocalAppData%\Nova\Private\&lt;随机&gt;。</summary>
    private static string CreatePrivateFolder()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Nova", "Private", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>会话文件只由"最老的正常（非私密）窗口"写；私密窗口永远不写也不恢复会话。</summary>
    private bool IsSessionOwner => !IsPrivate && AllWindows.FirstOrDefault(w => !w.IsPrivate) == this;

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
        // 私密窗口不恢复会话（不留浏览痕迹）；正常窗口仅在"首个窗口"时恢复
        if (!IsPrivate && url == null && AllWindows.Count == 1)
        {
            OpenStartupSession();
            return;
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
    /// 启动时自动恢复上次会话，无任何弹窗 / 提示条：
    /// 只有上次的焦点标签真正加载网页，其余标签只显示保存的标题占位（懒加载），
    /// 点击标签时才加载——冷启动不抢网络/CPU，大量标签也秒开。
    /// 无会话 / 仅剩单个 NTP（上次啥也没看）→ 打开空白 NTP。
    /// 恢复走 NewTab(url) 让 InitializeAsync 内部完成"初始化 → 导航"的顺序，
    /// 不存在"WebView 还没就绪就导航"的竞态。
    /// </summary>
    private void OpenStartupSession()
    {
        var snap = SessionManager.Load();
        if (snap == null || (snap.Tabs.Count == 1 && IsNtpUrl(snap.Tabs[0].Url)))
        {
            NewTab(); // 冷启动打开自己的新标签页（NTP），不是 Bing/Edge 页
            return;
        }

        var focus = snap.SelectedIndex >= 0 && snap.SelectedIndex < snap.Tabs.Count
            ? snap.SelectedIndex : 0;
        TabModel? focusModel = null;
        var pinnedCount = 0; // 固定标签恢复时依次置到最左
        for (var i = 0; i < snap.Tabs.Count; i++)
        {
            var t = snap.Tabs[i];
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

    /// <summary>标签增删 / 导航变化时防抖保存会话（600ms 内合并多次变化）。</summary>
    private void ScheduleSessionSave()
    {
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

    /// <summary>把当前全部标签（URL + 标题 + 选中索引）写入会话文件。</summary>
    private void SaveSessionNow()
    {
        // 只有"最老的正常窗口"写会话文件；私密窗口不参与，避免把私密浏览写进恢复记录
        if (!IsSessionOwner) return;
        // 分屏中按"左组在前、右组在后"保存，恢复后的顺序与用户分屏所见一致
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
        SessionManager.Save(tabs, selIdx);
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
        => _selected?.View.Navigate(AppSettings.HomePage);

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow { Owner = this };
        win.ShowDialog();
        // 设置变化（主页 / 搜索引擎 / 广告猎手）立即生效：
        // - 重新加载 NTP 让搜索框用新引擎
        // - 广播广告猎手开关到所有标签（元素隐藏实时切换，请求拦截本身每次请求实时读开关）
        if (_selected != null && IsNtpUrl(_selected.View.Url))
            _selected.View.Navigate(GetNtpUrl());
        foreach (var m in _tabs)
        {
            _ = m.View.ApplyAdBlockSettingAsync();
            _ = m.View.ApplyPagePrefsAsync(); // 列宽 / 字号 / 字体偏好实时生效
            m.View.ApplyPasswordAutosave();   // 密码自动保存开关实时生效
        }
        UpdateStatusBarVisibility(); // 设置"外观"的状态栏开关实时生效
    }

    private static bool IsNtpUrl(string? url)
        => url != null && url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)
           && url.Contains("ntp.html", StringComparison.OrdinalIgnoreCase);

    // ==================== 窗口控制（自定义标题栏） ====================

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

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
                if (_captureOpen || _selected == null) return false;
                // 全局热键的多窗口防重：截图按键会广播到每个窗口的钩子，
                // 非激活窗口一律让给 Primary（Primary 失焦时由它响应，保证只弹一个截图窗）
                if (!IsActive && Primary != this) return false;
                StartRegionCapture();
                return true; // 吞掉热键（全局抢占，其他软件收不到；可在设置里改键/禁用）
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
            // 立刻同步拷贝出 URL（lpData 仅在消息处理期间有效），再回 UI 线程前台打开新标签。
            if (Marshal.PtrToStructure<COPYDATASTRUCT>(lParam) is { } cds
                && cds.cbData > 0 && cds.lpData != IntPtr.Zero)
            {
                var url = Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2);
                if (!string.IsNullOrWhiteSpace(url))
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                        Activate(); // 外部链接点击时把 Nova 拉到前台
                        OpenUrl(url.TrimEnd('\0')); // 新标签打开
                    });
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
        }
    }

    // ==================== 资源嗅探 ====================

    /// <summary>打开资源嗅探窗口：列出当前页面的图片/视频/音频，可带 Cookie/Referer 一键下载。</summary>
    private void SnifferButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        new ResourceSnifferWindow(this, _selected.View, _selected.View.Url).Show();
    }

    // ==================== 网页截图（选区 / 整页） ====================

    /// <summary>
    /// 左键：全屏 Snipaste 式截图。先抓整个 Windows 虚拟屏幕（含浏览器 UI / 任务栏 / 其他窗口）
    /// 作"屏幕暂停"背景 → 全屏覆盖窗口，完整流程：框选 → 工具条浮现 → 可继续编辑选区
    /// （拖拽/缩放/右键重选/Esc 取消）→ 选工具执行。所见即所截。
    /// 右键"网页整页截图"保留（截完整网页长图，与此互补）。
    /// </summary>
    private void CaptureButton_Click(object sender, RoutedEventArgs e) => StartRegionCapture();

    /// <summary>选区截图统一入口（截图按钮 / 全局截图热键共用），带防重入。</summary>
    private void StartRegionCapture()
    {
        if (_captureOpen) return; // 全屏截图与当前标签无关
        _captureOpen = true;
        var wasActive = IsActive; // 截图前 Nova 是否在前台（决定结束后是否把前台还给 Nova）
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
    }

    /// <summary>
    /// 抓整个 Windows 虚拟屏幕（多显示器全含）为截图背景。
    /// 用 GetSystemMetrics 拿物理像素矩形（坐标可含负值），CopyFromScreen 抓屏；
    /// 显示尺寸用 SystemParameters 的 DIP 值（覆盖窗口坐标系），裁剪换算由覆盖窗口按
    /// "物理像素 ÷ DIP" 缩放比完成。
    /// </summary>
    private static CaptureBackground CaptureFullScreen()
    {
        var vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        var vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        using var bmp = new System.Drawing.Bitmap(vw, vh);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(vx, vy, 0, 0, new System.Drawing.Size(vw, vh));
        }
        var hbmp = bmp.GetHbitmap();
        try
        {
            var src = Imaging.CreateBitmapSourceFromHBitmap(
                hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return new CaptureBackground(src, 0, 0,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        }
        finally
        {
            DeleteObject(hbmp);
        }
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
            case CaptureOverlayWindow.ToolDraw:
                ShowPostit(result.Image, new Point(result.X, result.Y),
                    result.Width, result.Height, enterDraw: true); // 贴图并进入写字标注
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

    private static void SavePng(BitmapSource image)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Locale.Get("Str.SaveScreenshot"),
            Filter = Locale.Get("Str.PngFilter"),
            FileName = Locale.Get("Str.ScreenshotPrefix") + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
            using var fs = System.IO.File.Create(dlg.FileName);
            encoder.Save(fs);
        }
        catch { /* 写盘失败（占用等）静默处理 */ }
    }

    private static void CopyPng(BitmapSource image)
    {
        try { Clipboard.SetImage(image); }
        catch { /* 剪贴板被占用等 */ }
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
        ScheduleSessionSave();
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
        ScheduleSessionSave();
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

    private void SplitDivider_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
        => SyncSplitTabBarLayout();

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
        ContentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ContentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        ContentHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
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
        _splitLeft.View.NavigatePending();
        _splitRight.View.NavigatePending(); // 懒加载标签既然显示出来了就真正加载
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

    private void SplitButton_Click(object sender, RoutedEventArgs e) => ToggleSplit();

    private void PrivateButton_Click(object sender, RoutedEventArgs e) => NewPrivateWindow().Show();

    private void DownloadButton_Click(object sender, RoutedEventArgs e) => DownloadManager.OpenWindow();

    private BookmarkWindow? _bookmarkWindow;
    private void BookmarkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_bookmarkWindow is { IsVisible: true }) _bookmarkWindow.Activate();
        else { _bookmarkWindow = new BookmarkWindow(); _bookmarkWindow.Show(); }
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

    protected override void OnClosing(CancelEventArgs e)
    {
        _sessionSaveTimer?.Stop();
        _fullScreenHintTimer.Stop(); // 全屏提示条定时器：窗口关闭时一并停掉
        var wasOwner = IsSessionOwner;
        SaveSessionNow(); // 会话所有者：退出前把当前窗口的标签写进会话文件
        _keyboardHook?.Dispose(); // 卸载全局键盘钩子
        foreach (var m in _tabs) m.View.Dispose();
        AllWindows.Remove(this);
        // 会话所有者关闭后：移交剩余最老的正常窗口（落盘它的标签，重启可恢复）
        if (wasOwner && AllWindows.FirstOrDefault(w => !w.IsPrivate) is { } next)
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
