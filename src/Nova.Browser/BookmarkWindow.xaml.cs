using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>书签管理器：文件夹分类，增删改查，双击/按钮在浏览器打开。</summary>
public partial class BookmarkWindow : Window
{
    private readonly List<BookmarkFolder> _folders;
    private BookmarkItem? _editing;

    public BookmarkWindow()
    {
        InitializeComponent();
        _folders = Bookmarks.Clone();
        FolderList.ItemsSource = _folders.Select(f => f.Name).ToList();
        if (_folders.Count > 0) FolderList.SelectedIndex = 0;
    }

    /// <summary>切换数据档案后，让所有已打开的书签窗口改用新档案的数据（避免把旧档案的数据写回新档案）。</summary>
    public static void ReloadAll()
    {
        foreach (var w in Application.Current.Windows.OfType<BookmarkWindow>().ToList())
            w.ReloadFromStore();
    }

    /// <summary>重新读取当前档案的书签。</summary>
    private void ReloadFromStore()
    {
        var keep = FolderList.SelectedIndex;
        _folders.Clear();
        _folders.AddRange(Bookmarks.Clone());
        CloseEdit();
        RefreshFolders();
        FolderList.SelectedIndex = _folders.Count > 0
            ? System.Math.Clamp(keep < 0 ? 0 : keep, 0, _folders.Count - 1)
            : -1;
        ItemList.ItemsSource = CurrentFolder?.Items ?? new List<BookmarkItem>();
    }

    private BookmarkFolder? CurrentFolder
        => FolderList.SelectedIndex >= 0 && FolderList.SelectedIndex < _folders.Count
            ? _folders[FolderList.SelectedIndex] : null;

    private void FolderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ItemList.ItemsSource = CurrentFolder?.Items ?? new List<BookmarkItem>();
        CloseEdit();
    }

    private void RefreshFolders()
    {
        var sel = FolderList.SelectedIndex;
        FolderList.ItemsSource = null;
        FolderList.ItemsSource = _folders.Select(f => f.Name).ToList();
        if (sel >= 0 && sel < _folders.Count) FolderList.SelectedIndex = sel;
    }

    private void AddFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var name = PromptDialog.Ask(this, "新建文件夹", "文件夹名称", "新文件夹");
        if (string.IsNullOrWhiteSpace(name)) return;
        _folders.Add(new BookmarkFolder { Name = name.Trim() });
        Bookmarks.Save(_folders);
        RefreshFolders();
        FolderList.SelectedIndex = _folders.Count - 1;
    }

    /// <summary>自绘标题栏关闭按钮。</summary>
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void RenameFolder_Click(object sender, RoutedEventArgs e)
    {
        var f = CurrentFolder;
        if (f == null) return;
        var name = PromptDialog.Ask(this, "重命名文件夹", "文件夹名称", f.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        f.Name = name.Trim();
        Bookmarks.Save(_folders);
        RefreshFolders();
    }

    private void DeleteFolder_Click(object sender, RoutedEventArgs e)
    {
        var f = CurrentFolder;
        if (f == null) return;
        if (MessageBox.Show($"删除文件夹「{f.Name}」及其全部书签？", "删除文件夹",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        _folders.Remove(f);
        Bookmarks.Save(_folders);
        RefreshFolders();
        if (_folders.Count > 0) FolderList.SelectedIndex = 0;
    }

    // ===== 书签项 =====

    private BookmarkItem? SelectedItem
        => ItemList.SelectedItem as BookmarkItem;

    private void AddItem_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentFolder == null) return;
        _editing = null;
        EditNameBox.Text = "";
        EditUrlBox.Text = "";
        EditBar.Visibility = Visibility.Visible;
        EditNameBox.Focus();
    }

    private void EditItem_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is not { } item) return;
        _editing = item;
        EditNameBox.Text = item.Name;
        EditUrlBox.Text = item.Url;
        EditBar.Visibility = Visibility.Visible;
        EditNameBox.Focus();
    }

    private void SaveEdit_Click(object sender, RoutedEventArgs e)
    {
        var f = CurrentFolder;
        if (f == null) return;
        var url = EditUrlBox.Text.Trim();
        if (string.IsNullOrEmpty(url)) return;
        if (!url.StartsWith("http://") && !url.StartsWith("https://")) url = "https://" + url;
        var name = EditNameBox.Text.Trim();
        if (string.IsNullOrEmpty(name))
            name = url.Replace("https://", "").Replace("http://", "").Split('/')[0];
        if (_editing != null)
        {
            _editing.Name = name;
            _editing.Url = url;
        }
        else
        {
            f.Items.Add(new BookmarkItem { Name = name, Url = url });
        }
        Bookmarks.Save(_folders);
        ItemList.ItemsSource = null;
        ItemList.ItemsSource = f.Items;
        CloseEdit();
    }

    private void CancelEdit_Click(object sender, RoutedEventArgs e) => CloseEdit();

    private void CloseEdit()
    {
        _editing = null;
        EditBar.Visibility = Visibility.Collapsed;
    }

    private void DeleteItem_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is not { } item || CurrentFolder is not { } f) return;
        f.Items.Remove(item);
        Bookmarks.Save(_folders);
        ItemList.ItemsSource = null;
        ItemList.ItemsSource = f.Items;
    }

    private void OpenItem_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is { } item) OpenInBrowser(item.Url);
    }

    private void ItemList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (SelectedItem is { } item) OpenInBrowser(item.Url);
    }

    private void AddCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentFolder == null) return;
        var (url, title) = MainWindow.ActiveCurrentPage;
        if (string.IsNullOrEmpty(url) || url == "about:blank") return;
        _editing = null;
        EditNameBox.Text = title;
        EditUrlBox.Text = url;
        EditBar.Visibility = Visibility.Visible;
        EditNameBox.Focus();
    }

    private static void OpenInBrowser(string url)
    {
        if (string.IsNullOrEmpty(url)) return;
        var win = MainWindow.AllWindows.FirstOrDefault(w => w.IsActive)
                  ?? MainWindow.AllWindows.FirstOrDefault(w => !w.IsPrivate)
                  ?? MainWindow.AllWindows.FirstOrDefault();
        win?.OpenUrl(url);
    }
}

/// <summary>轻量输入对话框（书签改名等用），跟随主题。</summary>
internal static class PromptDialog
{
    public static string? Ask(Window owner, string title, string prompt, string initial)
    {
        string? tag = null;
        var box = new TextBox
        {
            Text = initial,
            FontSize = 13,
            Padding = new Thickness(8, 5, 8, 5),
            Background = ThemeManager.Brush("Bg"),
            Foreground = ThemeManager.Brush("TextPrimary"),
            BorderBrush = ThemeManager.Brush("Border"),
            CaretBrush = ThemeManager.Brush("Link"),
            Margin = new Thickness(0, 6, 0, 0),
        };
        var label = new TextBlock
        {
            Text = prompt,
            FontSize = 12,
            Foreground = ThemeManager.Brush("TextMuted"),
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(label);
        panel.Children.Add(box);
        var btns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };
        btns.Children.Add(MakeButton("确定", true));
        btns.Children.Add(MakeButton("取消", false));
        panel.Children.Add(btns);
        var win = new Window
        {
            Title = title,
            Content = panel,
            Width = 320,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = ThemeManager.Brush("PanelAlt"),
            FontFamily = new FontFamily("Segoe UI"),
        };
        var ok = (Button)btns.Children[0];
        var cancel = (Button)btns.Children[1];
        ok.Click += (_, _) => { tag = "ok"; win.Close(); };
        cancel.Click += (_, _) => { tag = "cancel"; win.Close(); };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter) { tag = "ok"; win.Close(); }
            if (e.Key == System.Windows.Input.Key.Escape) { tag = "cancel"; win.Close(); }
        };
        win.ShowDialog();
        return tag == "ok" ? box.Text : null;
    }

    private static Button MakeButton(string text, bool primary)
        => new()
        {
            Content = text,
            Width = 76,
            Height = 30,
            Margin = new Thickness(8, 0, 0, 0),
            Background = primary ? ThemeManager.Brush("AccentStrong") : ThemeManager.Brush("PanelDark"),
            Foreground = primary ? Brushes.White : ThemeManager.Brush("TextSecondary"),
            BorderThickness = new Thickness(0),
            FontSize = 13,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
}
