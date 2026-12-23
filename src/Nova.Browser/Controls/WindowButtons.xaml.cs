using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shell;

namespace Nova.Browser.Controls;

/// <summary>
/// 自绘标题栏的最小化 / 最大化（还原）按钮，供各无边框窗口统一复用。
/// 要点：
/// 1. 标题栏处在 WindowChrome 的 Caption 区域，按钮必须带 IsHitTestVisibleInChrome=True 才收得到点击；
///    这里在样式和 Loaded 里各声明一次，避免某些窗口模板/样式覆盖导致失效。
/// 2. 直接操作 WindowState（最小化 / Normal↔Maximized），不依赖系统标题栏。
/// 3. ResizeMode=NoResize 的固定弹窗自动隐藏最大化，只保留最小化。
/// 4. 最小化前记住原窗口状态（Normal/Maximized），任务通知点击还原时能回到原来的大小。
/// </summary>
public partial class WindowButtons : UserControl
{
    private Window? _window;

    public static readonly DependencyProperty ButtonWidthProperty = DependencyProperty.Register(
        nameof(ButtonWidth), typeof(double), typeof(WindowButtons),
        new PropertyMetadata(46.0, (d, _) => ((WindowButtons)d).ApplyButtonWidth()));

    /// <summary>单个按钮宽度（与标题栏关闭按钮同宽，默认 46）。</summary>
    public double ButtonWidth
    {
        get => (double)GetValue(ButtonWidthProperty);
        set => SetValue(ButtonWidthProperty, value);
    }

    public WindowButtons()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyButtonWidth();
        // 双保险：即使 Style 被覆盖，也保证按钮能收到点击而不是被 caption 吃掉
        WindowChrome.SetIsHitTestVisibleInChrome(this, true);
        WindowChrome.SetIsHitTestVisibleInChrome(MinButton, true);
        WindowChrome.SetIsHitTestVisibleInChrome(MaxButton, true);

        if (_window is not null) _window.StateChanged -= OnWindowStateChanged;
        _window = Window.GetWindow(this);
        if (_window is null) return;
        _window.StateChanged += OnWindowStateChanged;

        var canMaximize = _window.ResizeMode != ResizeMode.NoResize;
        MaxButton.Visibility = canMaximize ? Visibility.Visible : Visibility.Collapsed;
        UpdateMaxGlyph();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_window is not null)
        {
            _window.StateChanged -= OnWindowStateChanged;
            _window = null;
        }
    }

    private void ApplyButtonWidth()
    {
        if (MinButton is null || MaxButton is null) return;
        MinButton.Width = ButtonWidth;
        MaxButton.Width = ButtonWidth;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (_window is not null && _window.WindowState != WindowState.Minimized)
            WindowMinimizeMemory.Forget(_window);
        UpdateMaxGlyph();
    }

    private void UpdateMaxGlyph()
    {
        var win = _window;
        if (win is null) return;
        var maximized = win.WindowState == WindowState.Maximized;
        MaxButton.Content = maximized ? "\uE923" : "\uE922";
        MaxButton.ToolTip = maximized ? "还原" : "最大化";
    }

    private void MinButton_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not { } win) return;
        WindowMinimizeMemory.Remember(win);
        win.WindowState = WindowState.Minimized;
    }

    private void MaxButton_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not { } win) return;
        if (win.ResizeMode == ResizeMode.NoResize) return;
        win.WindowState = win.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
        UpdateMaxGlyph();
    }
}

/// <summary>
/// 最小化前的窗口状态记忆：点击任务通知还原窗口时，最大化过的窗口仍回到最大化。
/// </summary>
public static class WindowMinimizeMemory
{
    private sealed class StateBox
    {
        public WindowState State = WindowState.Normal;
    }

    private static readonly ConditionalWeakTable<Window, StateBox> Map = new();

    public static void Remember(Window win)
    {
        if (win.WindowState is WindowState.Minimized) return;
        Map.Remove(win);
        Map.Add(win, new StateBox { State = win.WindowState });
    }

    public static WindowState Recall(Window win)
        => Map.TryGetValue(win, out var box) && box.State == WindowState.Maximized
            ? WindowState.Maximized
            : WindowState.Normal;

    public static void Forget(Window win) => Map.Remove(win);
}
