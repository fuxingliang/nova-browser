using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Nova.Browser;

/// <summary>
/// 回收站：课件库里「删除」的资料先放这里，可以恢复到原来的文件夹，也可以彻底删除。
/// 云端副本在移入回收站时已经删掉，恢复后会自动重新上传。
/// </summary>
public partial class RecycleBinWindow : Window
{
    public RecycleBinWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        Loaded += (_, _) => Reload();
    }

    private void Reload()
    {
        var items = CoursewareStore.TrashList();
        ItemList.ItemsSource = items;
        var size = items.Sum(x => x.Size);
        CountText.Text = items.Count == 0 ? "" : $"{items.Count} 份 · {FormatSize(size)}";
        EmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
    }

    private static string FormatSize(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1024.0 / 1024 / 1024:0.##} GB"
        : (bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024:0.#} MB"
            : (bytes >= 1024 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes} B"));

    private void ItemList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        var count = ItemList.SelectedItems.Count;
        RestoreButton.IsEnabled = count > 0;
        PurgeButton.IsEnabled = count > 0;
        PurgeAllButton.IsEnabled = ItemList.Items.Count > 0;
    }

    private List<CoursewareStore.TrashEntry> Selected()
        => ItemList.SelectedItems.OfType<CoursewareStore.TrashEntry>().ToList();

    private void ItemList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => RestoreSelected();

    private void RestoreButton_Click(object sender, RoutedEventArgs e) => RestoreSelected();

    private async void RestoreSelected()
    {
        var items = Selected();
        if (items.Count == 0) return;
        int ok = 0;
        string firstError = "", lastPath = "";
        foreach (var entry in items)
        {
            var (good, error, path) = await CoursewareStore.RestoreAsync(entry);
            if (good) { ok++; lastPath = path; }
            else if (firstError.Length == 0) firstError = error;
        }
        Reload();
        StatusText.Text = ok > 0
            ? $"已恢复 {ok} 份" + (items.Count == 1 ? $"：{System.IO.Path.GetFileName(lastPath)}" : "")
              + (firstError.Length > 0 ? $"，{items.Count - ok} 份失败：{firstError}" : "")
            : "恢复失败：" + (firstError.Length > 0 ? firstError : "未知错误");
    }

    private async void PurgeButton_Click(object sender, RoutedEventArgs e)
    {
        var items = Selected();
        if (items.Count == 0) return;
        if (MessageBox.Show(this,
                $"彻底删除选中的 {items.Count} 份资料？\n\n只清理本机回收站里的文件，删除后无法恢复；不影响课件库里的正常课件。",
                "彻底删除", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        StatusText.Text = "正在彻底删除…";
        var (ok, failed) = await CoursewareStore.PurgeAsync(items);
        Reload();
        StatusText.Text = $"已彻底删除 {ok} 份" + (failed > 0 ? $"，{failed} 份失败（文件可能被占用）" : "");
    }

    private async void PurgeAllButton_Click(object sender, RoutedEventArgs e)
    {
        var count = ItemList.Items.Count;
        if (count == 0) return;
        if (MessageBox.Show(this,
                $"清空回收站？\n\n{count} 份资料会被彻底删除，无法恢复；不影响课件库里的正常课件。",
                "清空回收站", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        StatusText.Text = "正在清空回收站…";
        var (ok, failed) = await CoursewareStore.PurgeAllAsync();
        Reload();
        StatusText.Text = $"已清空回收站（{ok} 份）" + (failed > 0 ? $"，{failed} 份失败" : "");
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
