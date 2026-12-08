using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 共享库：同校老师共享的课件 / 教案 / 习题。
/// 只读浏览 + 「存选中课件」/ 文件夹头「存整个文件夹」（拷副本，之后可独立修改）；
/// 列表支持 Ctrl / Shift 多选批量取用或取消共享；创建者和备课组长/年级干事/教务干事可以下架。
/// </summary>
public partial class SharedLibraryWindow : Window
{
    private const string AllGrade = "全部年级";
    private const string AllSubject = "全部科目";
    private const string AllKind = "全部类型";

    private readonly DispatcherTimer _searchTimer;
    private bool _filling;
    private List<TeachingCloud.SharedFile> _items = [];

    public SharedLibraryWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _searchTimer.Tick += async (_, _) =>
        {
            _searchTimer.Stop();
            await ReloadAsync();
        };
        Loaded += async (_, _) => await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        if (_filling) return;
        _filling = true;
        try
        {
            var grade = GradeBox.SelectedItem as string is { } g && g != AllGrade ? g : "";
            var subject = SubjectBox.SelectedItem as string is { } s && s != AllSubject ? s : "";
            var kind = KindBox.SelectedItem as string is { } k && k != AllKind ? k : "";
            StatusText.Text = "正在读取共享资源…";
            var (ok, error, items, grades, subjects, kinds) =
                await TeachingCloud.SharedListAsync(grade, subject, kind, SearchBox.Text.Trim());
            if (!ok)
            {
                StatusText.Text = "读取失败：" + error;
                return;
            }
            _items = items;
            // 按文件夹归组：整文件夹共享的课件先收成一叠，点开再展开
            var view = new System.Windows.Data.ListCollectionView(items);
            view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(
                nameof(TeachingCloud.SharedFile.FolderGroup)));
            ItemList.ItemsSource = view;
            FillCombo(GradeBox, AllGrade, grades);
            FillCombo(SubjectBox, AllSubject, subjects);
            FillCombo(KindBox, AllKind, kinds);
            var used = _items.Sum(x => x.Size);
            StatusText.Text = _items.Count == 0
                ? "还没有可见的共享资源：在「课件库」里选一份资料，点「共享 ▾」即可。"
                : $"共 {_items.Count} 份 · 占用 {FormatSize(used)} · 双击预览；选中一份点「存选中课件」，整个文件夹用头上的「存整个文件夹」";
            UpdateButtons();
        }
        finally
        {
            _filling = false;
        }
    }

    /// <summary>共享库里的同步入口：存完别人的课件、或换电脑后，不用回工作台也能立刻同步。</summary>
    private async void SyncButton_Click(object sender, RoutedEventArgs e)
    {
        SyncButton.IsEnabled = false;
        try
        {
            StatusText.Text = "正在与云端同步…";
            var msg = await TeachingCloud.SyncAsync(progress: s => Dispatcher.Invoke(() => StatusText.Text = s));
            await ReloadAsync();      // 先刷新列表（它会重写状态栏），再把同步结果放回去
            StatusText.Text = msg;
        }
        finally
        {
            SyncButton.IsEnabled = true;
        }
    }

    private void FillCombo(ComboBox box, string allLabel, List<string> values)
    {
        var keep = box.SelectedItem as string;
        var list = new List<string> { allLabel };
        list.AddRange(values.Where(x => x.Length > 0));
        box.ItemsSource = list;
        box.SelectedItem = keep is not null && list.Contains(keep) ? keep : allLabel;
    }

    private async void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_filling) return;
        await ReloadAsync();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_filling) return;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await ReloadAsync();

    private void ItemList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private List<TeachingCloud.SharedFile> SelectedFiles() =>
        ItemList.SelectedItems.OfType<TeachingCloud.SharedFile>().ToList();

    private void UpdateButtons()
    {
        var sel = SelectedFiles();
        var single = sel.Count == 1 ? sel[0] : null;
        var mine = sel.Count(x => x.Mine);
        PreviewButton.IsEnabled = single is { Viewable: true };
        SaveButton.IsEnabled = sel.Count > 0;
        SaveButton.Content = sel.Count > 1 ? $"存选中 {sel.Count} 份" : "存选中课件";
        HideButton.IsEnabled = single is { CanManage: true };
        HideButton.Content = single?.Status == "hidden" ? "恢复" : "下架";
        RevokeButton.IsEnabled = mine > 0;
        RevokeButton.Content = mine > 1 ? $"取消选中共享（{mine}）" : "取消我的共享";
    }

    /// <summary>文件夹分组头里的按钮：DataContext 是 CollectionViewGroup，Items 就是这一夹的课件。</summary>
    private static List<TeachingCloud.SharedFile> FilesInGroup(object? dataContext) =>
        dataContext is System.Windows.Data.CollectionViewGroup g
            ? g.Items.OfType<TeachingCloud.SharedFile>().ToList()
            : [];

    private static string GroupName(object? dataContext) =>
        dataContext is System.Windows.Data.CollectionViewGroup g ? g.Name?.ToString() ?? "" : "";

    private void ItemList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemList.SelectedItem is TeachingCloud.SharedFile { Viewable: false })
        {
            StatusText.Text = "这种格式不能直接预览，点「存到我的云端」后再用本机软件打开。";
            return;
        }
        OpenPreview();
    }

    private void PreviewButton_Click(object sender, RoutedEventArgs e) => OpenPreview();

    private void OpenPreview()
    {
        var sel = SelectedFiles();
        if (sel.Count != 1)
        {
            StatusText.Text = "请只选中一份资料再预览。";
            return;
        }
        var item = sel[0];
        if (!item.Viewable)
        {
            StatusText.Text = "这种格式不能直接预览，点「存到我的云端」后再用本机软件打开。";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(TeachingCloud.SharedUrl(item.SharedId)) { UseShellExecute = true });
            StatusText.Text = $"正在浏览器中打开：{item.Title}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "打开失败：" + ex.GetBaseException().Message;
        }
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedFiles();
        if (items.Count == 0) return;
        SaveButton.IsEnabled = false;
        var done = 0;
        var failed = 0;
        var singlePath = "";
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                StatusText.Text = items.Count == 1
                    ? $"正在存到我的云端：{item.Title}"
                    : $"正在存到我的云端 {i + 1}/{items.Count}：{item.Title}";
                var (ok, _, path) = await TeachingCloud.SaveSharedAsync(item.SharedId);
                if (ok) { done++; singlePath = path; } else { failed++; }
            }
            if (items.Count == 1 && failed == 0)
                StatusText.Text = $"已存到我的云端：{singlePath}（正在下载到这台电脑…）";
            var sync = await TeachingCloud.SyncAsync();
            StatusText.Text = failed == 0
                ? (items.Count == 1 ? $"已存到我的云端 · {sync}" : $"已存 {done} 份到我的云端 · {sync}")
                : $"已存 {done} 份到我的云端，{failed} 份失败（可重试）· {sync}";
        }
        finally
        {
            SaveButton.IsEnabled = true;
            UpdateButtons();
        }
    }

    /// <summary>文件夹头「存整个文件夹」：把这一夹里的每一份各存一份到我的云端。</summary>
    private async void FolderSave_Click(object sender, RoutedEventArgs e)
    {
        var files = FilesInGroup((sender as FrameworkElement)?.DataContext);
        if (files.Count == 0) return;
        var name = GroupName((sender as FrameworkElement)?.DataContext);
        var answer = MessageBox.Show(this,
            $"把「{name}」里的 {files.Count} 份资料各存一份到我的云端？\n\n已有相同内容的会直接复用；存好后可以独立修改，不影响别人的共享。",
            "存整个文件夹", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        var done = 0;
        var failed = 0;
        for (var i = 0; i < files.Count; i++)
        {
            StatusText.Text = $"正在存到我的云端 {i + 1}/{files.Count}：{files[i].Title}";
            var (ok, _, _) = await TeachingCloud.SaveSharedAsync(files[i].SharedId);
            if (ok) done++; else failed++;
        }
        var sync = await TeachingCloud.SyncAsync();
        StatusText.Text = failed == 0
            ? $"已把「{name}」的 {done} 份存到我的云端 · {sync}"
            : $"已存 {done} 份，{failed} 份失败（可重试）· {sync}";
    }

    /// <summary>文件夹头「取消本夹共享」：只撤这一夹里属于我的共享，别人的同内容共享不动。</summary>
    private async void FolderRevoke_Click(object sender, RoutedEventArgs e)
    {
        var data = (sender as FrameworkElement)?.DataContext;
        var mine = FilesInGroup(data).Where(x => x.Mine).ToList();
        var name = GroupName(data);
        if (mine.Count == 0)
        {
            StatusText.Text = $"「{name}」里没有你共享的内容。";
            return;
        }
        var answer = MessageBox.Show(this,
            $"取消你在「{name}」里 {mine.Count} 份资料的共享？\n\n只撤你自己的共享记录；别的老师若也共享了同一份内容，资源会继续保留，别人已存到各自库里的副本也不受影响。",
            "取消本文件夹共享", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        var (ok, error, removed, skipped) = await TeachingCloud.RevokeSharedBatchAsync(
            mine.Select(x => x.SharedId));
        if (!ok)
        {
            StatusText.Text = "取消失败：" + error;
            return;
        }
        await ReloadAsync();
        StatusText.Text = skipped > 0
            ? $"已取消 {removed} 份共享（{skipped} 份已不是你共享的，已跳过）。"
            : $"已取消 {removed} 份共享。";
    }

    private async void HideButton_Click(object sender, RoutedEventArgs e)
    {
        if (ItemList.SelectedItem is not TeachingCloud.SharedFile item) return;
        var action = item.Status == "hidden" ? "show" : "hide";
        if (action == "hide")
        {
            var answer = MessageBox.Show(this,
                $"下架「{item.Title}」？\n\n下架后老师们在共享库里看不到（已存到各自库里的副本不受影响），你随时可以恢复。",
                "下架共享资源", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }
        var (ok, error) = await TeachingCloud.ManageSharedAsync(item.SharedId, action);
        if (!ok)
        {
            StatusText.Text = "操作失败：" + error;
            return;
        }
        await ReloadAsync();
        StatusText.Text = action == "hide" ? "已下架，可随时恢复。" : "已恢复共享。";
    }

    private async void RevokeButton_Click(object sender, RoutedEventArgs e)
    {
        var mine = SelectedFiles().Where(x => x.Mine).ToList();
        if (mine.Count == 0)
        {
            StatusText.Text = "选中的资料里没有你共享的内容。";
            return;
        }
        var answer = MessageBox.Show(this,
            mine.Count == 1
                ? $"取消共享「{mine[0].Title}」？\n\n只会取消你自己的共享；如果还有别的老师共享着同一份内容，资源会继续保留。"
                : $"取消你在这 {mine.Count} 份资料上的共享？\n\n只撤你自己的共享记录；资源还有人共享就继续保留，别人已存的副本不受影响。",
            "取消共享", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        var (ok, error, removed, skipped) = await TeachingCloud.RevokeSharedBatchAsync(
            mine.Select(x => x.SharedId));
        if (!ok)
        {
            StatusText.Text = "取消失败：" + error;
            return;
        }
        await ReloadAsync();
        StatusText.Text = skipped > 0
            ? $"已取消 {removed} 份共享（{skipped} 份已不是你共享的，已跳过）。"
            : $"已取消 {removed} 份共享。";
    }

    private static string FormatSize(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1024.0 / 1024 / 1024:0.##} GB"
        : (bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024:0.#} MB"
            : (bytes >= 1024 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes} B"));

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
