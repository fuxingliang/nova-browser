using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace Nova.Browser;

/// <summary>历史记录窗口：按日期分组列出访问记录，支持搜索与清空，双击在浏览器打开。</summary>
public partial class HistoryWindow : Window
{
    private readonly MainWindow _main;
    private readonly CollectionViewSource _cvs;
    /// <summary>程序改 SearchBox（清空搜索）时抑制 TextChanged 的重复刷新。</summary>
    private bool _loading;

    public HistoryWindow(MainWindow main)
    {
        InitializeComponent();
        _main = main;
        _cvs = new CollectionViewSource();
        _cvs.GroupDescriptions.Add(new PropertyGroupDescription(nameof(HistoryItem.DayLabel)));
        Reload("");
        SearchBox.Focus();
    }

    /// <summary>按关键字重新取历史并刷新空状态提示（只查一次，不再重复 Search）。
    /// 注意：必须先设 Source 再取 View —— Source 为空时 View 是 null，提前绑到 ItemsSource 会导致列表一直空白。</summary>
    private void Reload(string keyword)
    {
        var items = HistoryStore.Search(keyword);
        _cvs.Source = items;
        var view = _cvs.View;
        if (!ReferenceEquals(HistoryList.ItemsSource, view))
            HistoryList.ItemsSource = view;
        EmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Ctrl+H 在历史窗口内也生效：再次按下关闭（开关行为）。
    /// 主窗口前台时该键由全局钩子走 ToggleHistoryWindow；本窗口激活后焦点离开主窗口，
    /// 钩子的前台判断失效，由这里自己兜底关闭。
    /// 长按产生的重复 keydown（IsRepeat）一律忽略——"按住算一次"，否则打开窗口后
    /// 还没松手，重复键落到本窗口会把自己立刻关掉。
    /// 关闭用 Hide 而不是 Close：窗口复用，下次 Ctrl+H 秒开（重建要重解析 XAML + 重绑数据，慢）。</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        if (ctrl && !shift && !alt && !e.IsRepeat && e.Key == Key.H)
        {
            Hide();
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    /// <summary>复用窗口重新显示时调用：清空搜索、刷新最新历史、聚焦搜索框。</summary>
    public void ResetView()
    {
        _loading = true;
        try { SearchBox.Text = ""; } finally { _loading = false; }
        Reload("");
        SearchBox.Focus();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        Reload(SearchBox.Text);
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "确定清空全部浏览历史？", "清空历史",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        HistoryStore.Clear();
        Reload(SearchBox.Text);
    }

    /// <summary>双击记录 → 浏览器打开该网址。</summary>
    private void HistoryList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (HistoryList.SelectedItem is HistoryItem item)
        {
            _main.OpenUrl(item.Url);
            Close();
        }
    }
}
