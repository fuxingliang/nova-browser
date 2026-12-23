using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Nova.Browser.Agent;
using Nova.Browser.Controls;

namespace Nova.Browser.Shell;

/// <summary>
/// 教学形态主窗口（P1.1 骨架）：顶栏工作区 + 左导航 + 视图区（标签）+ 右 AI 助手栏 + 状态栏。
/// 视图全部经 <see cref="ViewHost"/> 打开；AI 栏与浏览器全局侧栏等其他 6 个入口共享同一个 AgentRuntime。
/// </summary>
public partial class TeachShellWindow : Window, IAgentHost
{
    private TeachShellPresenter? _presenter;
    private string _workspace = WorkspaceIds.Prep;
    private bool _forceClose;
    private bool _aiOpen = true;
    private double _aiWidth = 400;
    private string _agentCoursewarePath = "";
    private string _agentCoursewareTitle = "";

    public TeachShellWindow()
    {
        InitializeComponent();
        AgentPanel.WidthRequested += AgentWidth_Requested;
        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _presenter = new TeachShellPresenter(ViewTabs);
        ViewHost.SetPresenter(_presenter);

        _workspace = string.IsNullOrWhiteSpace(ShellPrefs.Data.LastWorkspace)
            ? WorkspaceIds.Prep
            : ShellPrefs.Data.LastWorkspace;
        ApplyWorkspace(_workspace);
        RefreshDensityText();
        RefreshStatus();
        if (_aiOpen) AgentPanel.Attach(this);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        try { _presenter?.SaveAllStates(); } catch { /* 存状态失败不影响关闭 */ }
        try { _presenter?.CancelAllRunning(); } catch { /* 已确认或已退出，任务收尾 */ }
        _presenter = null;
        ViewHost.ClearPresenter();
    }

    /// <summary>形态切换隐藏前调用：把各视图状态存下来（任务不动，继续跑）。</summary>
    public void SaveViewStates()
    {
        try { _presenter?.SaveAllStates(); } catch { /* 存状态失败不影响切换 */ }
    }

    /// <summary>退出程序时强制关闭（跳过"还有任务在跑"的确认）。</summary>
    public void ForceClose()
    {
        _forceClose = true;
        try { Close(); } catch { /* 已关闭就忽略 */ }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_forceClose) return;
        try
        {
            if (_presenter is null || !_presenter.HasRunningWork()) return;
            if (!ConfirmDialog.Ask(this, "还有任务在跑",
                    "有课件生成任务还在进行，关闭窗口会中止它。",
                    "中止并关闭", "继续等待"))
                e.Cancel = true;
        }
        catch { /* 确认框异常不阻塞关闭 */ }
    }

    private void Workspace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string ws }) ApplyWorkspace(ws);
    }

    private void ApplyWorkspace(string ws)
    {
        _workspace = ws;
        ShellPrefs.Data.LastWorkspace = ws;
        ShellPrefs.Save();
        NavTitle.Text = "视图 · " + ViewRegistry.TitleOf(ws);
        NavList.ItemsSource = ViewRegistry.ForWorkspace(ws);
        NavList.SelectedItem = null;
        UpdateEmptyHint();
    }

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NavList.SelectedItem is not IViewDescriptor d) return;
        ViewHost.Open(d.Id);
        NavList.SelectedItem = null;
    }

    private void UpdateEmptyHint()
    {
        var hasViews = ViewRegistry.ForWorkspace(_workspace).Count > 0;
        EmptyHint.Visibility = hasViews ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DensityToggle_Click(object sender, RoutedEventArgs e)
    {
        DensityManager.Apply(DensityManager.Current == UiDensity.Compact ? UiDensity.Touch : UiDensity.Compact);
        RefreshDensityText();
    }

    private void RefreshDensityText()
        => DensityToggle.Content = DensityManager.Current == UiDensity.Touch ? "大按钮：开" : "大按钮：关";

    private void BackToBrowse_Click(object sender, RoutedEventArgs e) => ShellHost.ExitToBrowse();

    private void AiToggle_Click(object sender, RoutedEventArgs e) => SetAiPanel(!_aiOpen);

    private void SetAiPanel(bool open)
    {
        _aiOpen = open;
        AiSplitterCol.Width = open ? new GridLength(6) : new GridLength(0);
        AiCol.Width = open ? new GridLength(_aiWidth) : new GridLength(0);
        AiSplitter.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        AgentPanelBorder.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (!open) return;
        AgentPanel.Attach(this);
        AgentPanel.RefreshContext();
    }

    private void AgentWidth_Requested(string action)
    {
        if (string.Equals(action, "collapse", StringComparison.OrdinalIgnoreCase))
        {
            if (_aiOpen) SetAiPanel(false);
            return;
        }
        var w = AgentPanelLayout.ResolveWidth(action, ActualWidth > 0 ? ActualWidth : Width);
        if (w <= 0) return;
        _aiWidth = w;
        if (!_aiOpen) SetAiPanel(true);
        else AiCol.Width = new GridLength(w);
    }

    // ── IAgentHost：教学 Shell 的 AI 上下文与课件产出（走 AgentDeckBridge，与共享运行时同一任务） ──

    public string Scope => "teach";
    public string? CoursewarePath => _agentCoursewarePath.Length > 0 ? _agentCoursewarePath : null;
    public string CoursewareTitle
    {
        get
        {
            if (_agentCoursewareTitle.Length > 0) return _agentCoursewareTitle;
            if (_agentCoursewarePath.Length > 0) return Path.GetFileNameWithoutExtension(_agentCoursewarePath);
            return "教学 Shell";
        }
    }
    public string SelectedPage => "";

    private void TrackAgentCourseware(string? path)
    {
        var full = (path ?? "").Trim();
        if (full.Length == 0) return;
        _agentCoursewarePath = full;
        try { _agentCoursewareTitle = CoursewareLibraryWindow.LoadLesson(full)?.Title ?? ""; } catch { _agentCoursewareTitle = ""; }
        if (_agentCoursewareTitle.Length == 0) _agentCoursewareTitle = Path.GetFileNameWithoutExtension(full);
    }

    public Task<string> GetCurrentYamlAsync(CancellationToken ct)
        => AgentDeckBridge.GetYamlAsync(this, _agentCoursewarePath, ct);

    public async Task<AgentApplyOutcome> ApplyYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.ApplyAsync(this, _agentCoursewarePath, yaml, source, note, ct);
        if (outcome.Ok)
        {
            TrackAgentCourseware(outcome.Path);
            await AgentDeckBridge.BindSessionAsync(this, AgentPanel, _agentCoursewarePath, _agentCoursewareTitle);
        }
        return outcome;
    }

    public async Task<AgentApplyOutcome> GenerateYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.GenerateAsync(this, yaml, source, note, ct);
        if (outcome.Ok)
        {
            TrackAgentCourseware(outcome.Path);
            await AgentDeckBridge.BindSessionAsync(this, AgentPanel, _agentCoursewarePath, _agentCoursewareTitle);
        }
        return outcome;
    }

    public async Task<AgentApplyOutcome> RevertAsync(string? checkpointId, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.RevertAsync(this, _agentCoursewarePath, checkpointId, ct);
        if (outcome.Ok) TrackAgentCourseware(outcome.Path.Length > 0 ? outcome.Path : _agentCoursewarePath);
        return outcome;
    }

    public async Task<AgentApplyOutcome> OpenCoursewareAsync(string path, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.OpenAsync(this, path, ct);
        if (outcome.Ok)
        {
            TrackAgentCourseware(outcome.Path.Length > 0 ? outcome.Path : path);
            await AgentDeckBridge.BindSessionAsync(this, AgentPanel, _agentCoursewarePath, _agentCoursewareTitle);
        }
        return outcome;
    }

    public Task<string> ConfirmAsync(string tool, string action, string summary, string risk, CancellationToken ct)
        => AgentPanel.ConfirmAsync(tool, action, summary, risk, ct);

    public Task<string> PlayAsync(int page, CancellationToken ct)
        => AgentDeckBridge.PlayAsync(this, _agentCoursewarePath, page, ct);

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (ctrl && shift && e.Key == Key.B)
        {
            ShellHost.ExitToBrowse();
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void RefreshStatus()
    {
        try
        {
            var tc = TeachingContext.Current;
            var parts = new[] { tc.Term, tc.Grade, tc.Subject, tc.Textbook, tc.ChapterName }
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToList();
            StatusText.Text = "教学上下文：" + (parts.Count > 0 ? string.Join(" · ", parts) : "（未设置）");
        }
        catch
        {
            StatusText.Text = "教学上下文：（读取失败）";
        }
    }
}
