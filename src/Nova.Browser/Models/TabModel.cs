using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nova.Browser.Controls;

namespace Nova.Browser.Models;

/// <summary>
/// 标签页的"数据模型"：只承载标签栏需要的展示数据（标题、选中态）。
/// 它持有对应的视图（BrowserTab），但绝不把自己塞进 ItemsControl 的可视树——
/// WPF 会把 UIElement 条目直接挂为 ItemsControl 的子级，导致同一个视图被两个父级托管而崩溃。
/// </summary>
public class TabModel : INotifyPropertyChanged
{
    private string _title = "新标签页";
    private bool _isSelected;
    private bool _isPaneActive;
    private bool _isPinned;
    private double _width = double.NaN; // NaN = 自动宽度（MinWidth/MaxWidth 生效）

    public event PropertyChangedEventHandler? PropertyChanged;

    public int TabId { get; init; }

    /// <summary>对应的浏览器视图（WebView 宿主），只存在于内容区。</summary>
    public BrowserTab View { get; }

    public TabModel(BrowserTab view)
    {
        View = view;
    }

    /// <summary>
    /// 标签宽度：标签数量多 / 窗口窄时由主窗口收缩到 88~220px，
    /// NaN 表示自动宽度（由内容决定，受 XAML 的 MinWidth/MaxWidth 约束）。
    /// </summary>
    public double Width
    {
        get => _width;
        set
        {
            if (!Equals(_width, value))
            {
                _width = value;
                OnPropertyChanged();
            }
        }
    }

    public string Title
    {
        get => _title;
        set
        {
            if (_title != value)
            {
                _title = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>是否当前窗格正在显示的标签（分屏时左右各有一个为 true；单页时全为 false）。</summary>
    public bool IsPaneActive
    {
        get => _isPaneActive;
        set
        {
            if (_isPaneActive != value)
            {
                _isPaneActive = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>是否固定标签（固定后置左、缩窄、隐藏关闭按钮，可右键取消固定）。</summary>
    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (_isPinned != value)
            {
                _isPinned = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PinMenuHeader)); // 右键菜单"固定/取消固定"文案随状态切换
                OnPropertyChanged(nameof(CanClose));     // 固定标签锁定：关闭菜单项禁用
            }
        }
    }

    /// <summary>标签右键菜单"固定标签页"项的文案（随固定状态切换）。</summary>
    public string PinMenuHeader => _isPinned ? "取消固定标签页" : "固定标签页";

    /// <summary>是否允许关闭（固定标签锁定：所有关闭入口全部失效，只能先取消固定）。</summary>
    public bool CanClose => !_isPinned;

    private bool _isAudioPlaying;
    private bool _isMuted;

    /// <summary>页面是否正在播放音频（页面 JS 事件上报）。</summary>
    public bool IsAudioPlaying
    {
        get => _isAudioPlaying;
        set
        {
            if (_isAudioPlaying != value)
            {
                _isAudioPlaying = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowMuteIcon));
            }
        }
    }

    /// <summary>是否已静音（CoreWebView2.IsMuted）。</summary>
    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (_isMuted != value)
            {
                _isMuted = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowMuteIcon));
                OnPropertyChanged(nameof(MuteMenuHeader));
            }
        }
    }

    /// <summary>播放音频或被静音时才显示喇叭图标（Chrome 行为）。</summary>
    public bool ShowMuteIcon => _isAudioPlaying || _isMuted;

    /// <summary>标签右键菜单"静音标签页/取消静音标签页"的文案（随静音状态切换）。</summary>
    public string MuteMenuHeader => _isMuted ? "取消静音标签页" : "静音标签页";

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
