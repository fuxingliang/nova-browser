using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Nova.Browser.Agent;

namespace Nova.Browser;

/// <summary>课件库左侧目录树的一个节点：全部 / 某个分类 / 某个自建文件夹。</summary>
public sealed class LibraryNode : INotifyPropertyChanged
{
    public string Title { get; init; } = "";
    public string Icon { get; init; } = "\uE8B7";
    /// <summary>相对根目录的文件夹；null 表示不限。</summary>
    public string? Rel { get; init; }
    /// <summary>资料类型（lesson/whole/...）；null 表示不限。</summary>
    public string? Kind { get; init; }
    /// <summary>只取根目录顶层的文件（「讲题课件」分类用）。</summary>
    public bool TopOnly { get; init; }
    public bool IsFolder { get; init; }
    public string CountText { get; set; } = "";
    public List<LibraryNode> Children { get; } = [];

    /// <summary>用于刷新后恢复选中：类型 + 目录。</summary>
    public string Key => (Kind ?? "") + "|" + (Rel ?? "*");

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 统一课件库：按「文件夹 / 分类」组织讲题课件、整课课件、课堂讲评、教案、练习单。
/// 左边目录树选位置，右边列表多选后批量共享、移动、归类、改名、删除；
/// 顶部显示教学工作台的教学上下文，一份资料从生成到共享都带着同一套标签。
/// </summary>
public partial class CoursewareLibraryWindow : Window, IAgentHost
{
    /// <summary>章节筛选下拉项（Id 为 * 表示不限，__none 表示未归类）。</summary>
    private sealed class ChapterChoice
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
    }

    private List<CoursewareItem> _all = [];
    private LibraryNode? _root;
    private LibraryNode? _selectedNode;
    private string _selectedKey = "|*";
    /// <summary>当前选中的课件路径：列表刷新 / 重扫后按路径恢复选中，避免 AI 助手上下文丢失。</summary>
    private string _selectedPath = "";
    private bool _suppressSelectionSync;
    private bool _filling;
    private bool _filtersInitialized;
    /// <summary>只有点过「按当前进度筛选」才用教学工作台的标签预置四个下拉；默认全部。</summary>
    private bool _filterUseContext;
    private bool _reloading;
    private string _sortKey = "time";
    private bool _sortAsc;
    private LessonPlayerWindow? _player;
    private CoursewareEditorWindow? _editor;

    public CoursewareLibraryWindow(Window owner)
    {
        InitializeComponent();
        try { _agentWidth = AgentUiPrefs.GetPanelWidth("library", 380); } catch { /* 用默认宽度 */ }
        AgentPanel.WidthRequested += AgentWidth_Requested;
        Owner = owner;
        TeachingCloud.StatusChanged += OnCloudStatus;
        Loaded += async (_, _) =>
        {
            AgentPanel.Attach(this);
            Reload();
            UpdateCloudChip();
            // 打开课件库先跟云端对一次：别的电脑 / 一体机刚保存的资料，几秒内就能在这里看到
            if (!CampusAuth.Shared.IsLoggedIn) return;
            try
            {
                var status = await TeachingCloud.SyncAsync(progress: s => Dispatcher.Invoke(() => Say(s)));
                Say(status);
                UpdateCloudChip(status);
                if (status.StartsWith("已同步", StringComparison.Ordinal)) Reload();
            }
            catch { /* 同步失败不影响本地浏览 */ }
        };
        Closed += (_, _) =>
        {
            TeachingCloud.StatusChanged -= OnCloudStatus;
            try { _player?.Close(); } catch { /* 已关闭 */ }
            try { _editor?.Close(); } catch { /* 已关闭 */ }
        };
    }

    /// <summary>标题栏小字：云端是唯一标准，本机只是缓存——一眼看出现在是否与云端一致。</summary>
    private void UpdateCloudChip(string? status = null)
    {
        if (CloudStateText is null) return;
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            CloudStateText.Text = "云端：未登录";
            return;
        }
        status ??= TeachingCloud.LastStatus;
        CloudStateText.Text = status.StartsWith("已同步", StringComparison.Ordinal)
                              || status.StartsWith("已是最新", StringComparison.Ordinal)
            ? "云端：已同步"
            : status.Contains("失败", StringComparison.Ordinal) || status.Contains("错误", StringComparison.Ordinal)
                ? "云端：待重试"
                : "云端：等待同步";
    }

    /// <summary>后台自动同步的状态变化（在后台线程触发，切回 UI 线程显示）。</summary>
    private void OnCloudStatus()
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() =>
        {
            var s = TeachingCloud.LastStatus;
            Say(s);
            UpdateCloudChip(s);
        });
    }

    // ══════════════════ 读取与刷新 ══════════════════

    private async void Reload()
    {
        if (_reloading) return;
        _reloading = true;
        try
        {
            // 上千份课件时扫描要读几万个文件属性，放到后台线程，窗口不卡
            _all = await Task.Run(CoursewareStore.Scan);
            _filling = true;
            try
            {
                BuildTree();
                FillFilters();
            }
            finally { _filling = false; }
            UpdateContextBar();
            UpdateSortHeaders();
            UpdateBreadcrumb();
            ApplyFilter();
        }
        finally { _reloading = false; }
    }

    private void BuildTree()
    {
        var root = new LibraryNode { Title = "全部课件", Icon = "\uE8B7" };
        var rootCount = UniqueCount(_ => true);
        root.CountText = rootCount > 0 ? rootCount.ToString() : "";
        foreach (var type in CoursewareStore.Types)
        {
            // 目录就是分类：按目录统计（不看 sidecar 的 kind），移动文件后数量才对得上
            var count = type.Dir.Length == 0
                ? UniqueCount(i => i.Folder.Length == 0)
                : UniqueCount(i => InFolder(i, type.Dir));
            root.Children.Add(new LibraryNode
            {
                Title = type.Dir.Length == 0 ? "讲题课件" : type.Dir,
                Icon = type.Slide ? "\uE768" : "\uE8A5",
                Rel = type.Dir,
                Kind = type.Kind,
                TopOnly = type.Dir.Length == 0,
                CountText = count > 0 ? count.ToString() : "",
            });
        }

        var folders = CoursewareStore.Folders();
        foreach (var rel in folders.Where(f => !f.Contains('/')))
            root.Children.Add(BuildFolderNode(rel, folders));

        // 刷新后恢复之前选中的位置；文件夹被删了就回到「全部课件」
        var target = FindNode(root, _selectedKey) ?? root;
        _selectedNode = target;
        _selectedKey = target.Key;
        if (ReferenceEquals(target, root)) root.IsSelected = true;
        else
        {
            // 树控件的选中事件里再同步；这里先标记模型
            target.IsSelected = true;
        }

        _root = root;
        FolderTree.ItemsSource = new List<LibraryNode> { root };
    }

    private LibraryNode BuildFolderNode(string rel, List<string> allFolders)
    {
        var node = new LibraryNode
        {
            Title = rel.Contains('/') ? rel[(rel.LastIndexOf('/') + 1)..] : rel,
            Rel = rel,
            IsFolder = true,
        };
        var count = UniqueCount(i => InFolder(i, rel));
        node.CountText = count > 0 ? count.ToString() : "";
        var prefix = rel + "/";
        foreach (var child in allFolders.Where(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                                                    && !f[prefix.Length..].Contains('/')))
            node.Children.Add(BuildFolderNode(child, allFolders));
        return node;
    }

    private static bool InFolder(CoursewareItem item, string rel)
        => item.Folder == rel || item.Folder.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>某个位置里「不同内容」的数量：同内容多份只算一份，和列表看到的条数一致。</summary>
    private int UniqueCount(Func<CoursewareItem, bool> match)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var n = 0;
        foreach (var it in _all.Where(match).OrderByDescending(i => i.Modified).ThenBy(i => i.Path))
            if (it.Sha256.Length == 0 || seen.Add(it.Sha256))
                n++;
        return n;
    }

    /// <summary>
    /// 同一段内容在当前位置只留一条：保留最近改的那份，其余标记成副本（列表不显示，可一键清理）。
    /// 只在当前位置去重，所以点进另一个文件夹仍能看到它自己的文件，不会出现「目录里有、列表里没有」。
    /// </summary>
    private void MarkDuplicates(List<CoursewareItem> scope)
    {
        foreach (var it in _all)
        {
            it.IsDuplicate = false;
            it.Duplicates = 0;
            it.DuplicatePaths.Clear();
        }
        foreach (var group in scope.Where(i => i.Sha256.Length > 0).GroupBy(i => i.Sha256))
        {
            var ordered = group.OrderByDescending(i => i.Modified).ThenBy(i => i.Path).ToList();
            for (var k = 1; k < ordered.Count; k++)
            {
                ordered[k].IsDuplicate = true;
                ordered[0].Duplicates++;
                ordered[0].DuplicatePaths.Add(ordered[k].Path);
            }
        }
    }

    private static LibraryNode? FindNode(LibraryNode node, string key)
    {
        if (node.Key == key) return node;
        foreach (var child in node.Children)
            if (FindNode(child, key) is { } hit) return hit;
        return null;
    }

    /// <summary>四个筛选默认是「全部」：点目录就先看到这个目录里的所有课件，搜索与筛选只做收窄。</summary>
    private void FillFilters()
    {
        _filling = true;
        try
        {
            var ctx = _filterUseContext ? CoursewareTags.FromContext() : new CoursewareTags();
            FillCombo(TermBox, "全部学期", _all.Select(i => i.Term), ctx.Term);
            FillCombo(SubjectBox, "全部学科", _all.Select(i => i.Subject), ctx.Subject);
            FillCombo(GradeBox, "全部年级", _all.Select(i => i.Grade), ctx.Grade);
            FillChapters(ctx);
        }
        finally { _filling = false; }
        _filtersInitialized = true;
    }

    /// <summary>
    /// 下拉项 = 全部 + 现有资料里出现过的值；第一次打开时默认选中教学工作台的值，
    /// 之后刷新保持老师手动选的值（「回到当前进度」可恢复默认）。
    /// </summary>
    private void FillCombo(ComboBox box, string allLabel, IEnumerable<string> values, string prefer)
    {
        var keep = box.SelectedItem as string;
        var list = new List<string> { allLabel };
        list.AddRange(values.Where(v => v.Length > 0 && v != allLabel).Distinct()
            .OrderBy(v => v, StringComparer.CurrentCulture));
        if (prefer.Length > 0 && !list.Contains(prefer)) list.Add(prefer);
        box.ItemsSource = list;
        var want = _filtersInitialized ? keep : prefer;
        box.SelectedItem = want is not null && list.Contains(want) ? want : allLabel;
    }

    private void FillChapters(CoursewareTags ctx)
    {
        var keep = (ChapterBox.SelectedItem as ChapterChoice)?.Id;
        var list = new List<ChapterChoice> { new() { Id = "*", Name = "全部章节" } };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in _all.Where(i => i.ChapterId.Length > 0).OrderBy(i => i.ChapterName))
            if (seen.Add(it.ChapterId))
                list.Add(new ChapterChoice { Id = it.ChapterId, Name = it.ChapterName });

        // 当前章节还没有任何资料时也列出来，默认筛选才能落在它上面
        if (ctx.ChapterId.Length > 0 && !seen.Contains(ctx.ChapterId))
        {
            var name = ctx.ChapterName.Length > 0
                ? ctx.ChapterName
                : TeachingCurriculum.Find(ctx.ChapterId)?.Name ?? "当前章节";
            list.Add(new ChapterChoice { Id = ctx.ChapterId, Name = name });
        }
        list.Add(new ChapterChoice { Id = "__none", Name = "未归类" });

        ChapterBox.ItemsSource = list;
        var want = _filtersInitialized ? keep : (ctx.ChapterId.Length > 0 ? ctx.ChapterId : "*");
        ChapterBox.SelectedItem = list.FirstOrDefault(c => c.Id == want) ?? list[0];
    }

    private void UpdateContextBar()
    {
        var ctx = CoursewareTags.FromContext();
        var text = string.Join(" · ", new[] { ctx.Term, ctx.Grade, ctx.Subject, ctx.ChapterName }
            .Where(x => x.Length > 0));
        ContextText.Text = text.Length > 0 ? text : "未设置";
        ContextHint.Text = ctx.IsEmpty
            ? "先去教学工作台选好年级和章节"
            : ctx.ChapterName.Length > 0
                ? "新做的课件、共享都会带上这个章节"
                : "新做的课件、共享都会带上年级和学科";
    }

    private void ApplyFilter()
    {
        var node = _selectedNode ?? _root ?? new LibraryNode { Title = "全部课件" };
        var query = (SearchBox.Text ?? "").Trim();
        var term = TermBox.SelectedItem as string ?? "全部学期";
        var subject = SubjectBox.SelectedItem as string ?? "全部学科";
        var grade = GradeBox.SelectedItem as string ?? "全部年级";
        var chapter = ChapterBox.SelectedItem as ChapterChoice;

        // 同内容只显示一份：在当前目录里保留最近改的那份，其余标记成副本（列表不显示，可一键清理）
        var scope = _all.Where(i => MatchNode(i, node)).ToList();
        MarkDuplicates(scope);

        var items = scope.Where(i =>
            !i.IsDuplicate &&
            (query.Length == 0 || i.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) &&
            Merge(i.Term, term, "全部学期") &&
            Merge(i.Subject, subject, "全部学科") &&
            Merge(i.Grade, grade, "全部年级") &&
            MatchChapter(i, chapter)).ToList();

        SortItems(items);
        var keepPath = (_selectedPath ?? "").Trim();
        if (keepPath.Length == 0)
        {
            var curSel = SelectedItems();
            if (curSel.Count > 0) keepPath = curSel[0].Path;
        }
        _suppressSelectionSync = true;
        try
        {
            ItemList.ItemsSource = items;
            if (keepPath.Length > 0)
            {
                var hit = items.FirstOrDefault(x => string.Equals(x.Path, keepPath, StringComparison.OrdinalIgnoreCase));
                if (hit is not null)
                {
                    ItemList.SelectedItem = hit;
                    try { ItemList.ScrollIntoView(hit); } catch { /* 列表未布局时忽略 */ }
                }
            }
        }
        finally { _suppressSelectionSync = false; }
        var unique = scope.Count(i => !i.IsDuplicate);
        CountText.Text = items.Count == unique ? $"{unique} 份" : $"{items.Count} / {unique} 份";
        EmptyHint.Text = _all.Count == 0
            ? "还没有资料。\n在「讲题课件」里生成；同一账号在别的电脑 / 手机上传的资料会自动同步到这里。"
            : "这个位置没有匹配的资料。\n换个目录、清空搜索，或点「显示全部」试试。";
        EmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelectionState();
    }

    /// <summary>选中了某一项就按它筛；选「全部」或资料本身没标这一项时不过滤（老资料不会凭空消失）。</summary>
    private static bool Merge(string itemValue, string chosen, string allLabel)
        => chosen == allLabel || itemValue.Length == 0
           || string.Equals(itemValue, chosen, StringComparison.Ordinal);

    // ══════════════════ 排序 / 面包屑 ══════════════════

    private void SortItems(List<CoursewareItem> items)
    {
        items.Sort((a, b) =>
        {
            var c = _sortKey switch
            {
                "name" => string.Compare(a.Title, b.Title, StringComparison.CurrentCulture),
                "chapter" => string.Compare(a.ChapterName.Length == 0 ? "\uffff" : a.ChapterName,
                    b.ChapterName.Length == 0 ? "\uffff" : b.ChapterName, StringComparison.CurrentCulture),
                "size" => a.Size.CompareTo(b.Size),
                _ => a.Modified.CompareTo(b.Modified),
            };
            return _sortAsc ? c : -c;
        });
    }

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string key) return;
        if (_sortKey == key) _sortAsc = !_sortAsc;
        else
        {
            _sortKey = key;
            // 名称 / 章节升序更自然；时间 / 大小默认大的在前
            _sortAsc = key is "name" or "chapter";
        }
        UpdateSortHeaders();
        ApplyFilter();
    }

    private void UpdateSortHeaders()
    {
        var arrow = _sortAsc ? " ↑" : " ↓";
        SortNameButton.Content = "课件名" + (_sortKey == "name" ? arrow : "");
        SortChapterButton.Content = "章节" + (_sortKey == "chapter" ? arrow : "");
        SortTimeButton.Content = "更新时间" + (_sortKey == "time" ? arrow : "");
        SortSizeButton.Content = "大小" + (_sortKey == "size" ? arrow : "");
    }

    /// <summary>「我的课件 › 整课课件 › 2024」：点任意一级回到那一层。</summary>
    private void UpdateBreadcrumb()
    {
        BreadcrumbBar.Children.Clear();
        var rel = _selectedNode?.Rel;
        AddCrumb("我的课件", null, isLast: rel is null);
        if (rel is null) return;

        // 根目录下的分类（讲题课件等）Rel 是空串，单独占一级
        if (rel.Length == 0)
        {
            AddSeparator();
            AddCrumb(_selectedNode!.Title, "", true);
            return;
        }

        var parts = rel.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            AddSeparator();
            var path = string.Join("/", parts.Take(i + 1));
            AddCrumb(parts[i], path, i == parts.Length - 1);
        }
    }

    private void AddCrumb(string text, string? rel, bool isLast)
    {
        if (isLast)
        {
            BreadcrumbBar.Children.Add(new TextBlock
            {
                Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("Theme.TextPrimary"),
            });
            return;
        }
        var btn = new Button
        {
            Content = text, FontSize = 13, Cursor = Cursors.Hand, Padding = new Thickness(0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Foreground = (Brush)FindResource("Theme.TextMuted"),
            Style = (Style)FindResource("SortBtn"),
        };
        btn.Click += (_, _) =>
        {
            var node = rel is null ? _root : FindByRel(_root, rel);
            if (node is not null) node.IsSelected = true;
        };
        BreadcrumbBar.Children.Add(btn);
    }

    private void AddSeparator()
        => BreadcrumbBar.Children.Add(new TextBlock
        {
            Text = "›", FontSize = 12, Margin = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("Theme.TextFaint"),
        });

    private static LibraryNode? FindByRel(LibraryNode? node, string rel)
    {
        if (node is null) return null;
        if (string.Equals(node.Rel, rel, StringComparison.OrdinalIgnoreCase)) return node;
        foreach (var child in node.Children)
            if (FindByRel(child, rel) is { } hit) return hit;
        return null;
    }

    private static bool MatchNode(CoursewareItem item, LibraryNode node)
    {
        if (node.Rel is null) return true;
        if (node.TopOnly) return item.Folder.Length == 0;
        return InFolder(item, node.Rel);
    }

    private static bool MatchChapter(CoursewareItem item, ChapterChoice? choice)
    {
        if (choice is null || choice.Id == "*") return true;
        if (choice.Id == "__none") return item.ChapterId.Length == 0;
        // 选章时把该章下各节的课件一起带出来
        return item.ChapterId == choice.Id
               || item.ChapterPath.Contains(choice.Id, StringComparer.OrdinalIgnoreCase);
    }

    private void FolderTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not LibraryNode node) return;
        _selectedNode = node;
        _selectedKey = node.Key;
        RenameFolderButton.IsEnabled = node.IsFolder;
        DeleteFolderButton.IsEnabled = node.IsFolder;
        UpdateBreadcrumb();
        if (!_filling) ApplyFilter();
    }

    // ══════════════════ 选择状态 ══════════════════

    private List<CoursewareItem> SelectedItems()
        => ItemList.SelectedItems.OfType<CoursewareItem>().ToList();

    private void ItemList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionSync) return;
        var selected = SelectedItems();
        _selectedPath = selected.Count > 0 ? selected[0].Path : "";
        UpdateSelectionState();
    }

    private void UpdateSelectionState()
    {
        var selected = SelectedItems();
        BatchBar.Visibility = selected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectionText.Text = selected.Count == 0
            ? ""
            : selected.Count == 1
                ? $"已选 1 份：{selected[0].Title}　（按住 Ctrl 再点可多选，或直接拖到左侧文件夹）"
                : $"已选 {selected.Count} 份　（可拖到左侧文件夹，或右键批量操作）";
        OpenButton.IsEnabled = selected.Count > 0;
        PlaySelectedButton.IsEnabled = selected.Any(x => x.IsSlide);
        ShareButton.IsEnabled = selected.Count > 0;
        TagSelectedButton.IsEnabled = selected.Count > 0;
        // 选中项变化 → 助手上下文跟着换（选中整课课件时按课件路径共享会话）
        try { AgentPanel?.RefreshContext(); } catch { /* 面板未就绪 */ }
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e) => ItemList.UnselectAll();

    /// <summary>右键点在未选中的行上时，先只选中它；点在已选中的行上保留多选。</summary>
    private void ItemList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dep = e.OriginalSource as DependencyObject;
        while (dep is not null and not ListBoxItem) dep = VisualTreeHelper.GetParent(dep);
        if (dep is not ListBoxItem item || item.IsSelected) return;
        ItemList.UnselectAll();
        item.IsSelected = true;
    }

    private void Say(string text) => StatusText.Text = text;

    // ══════════════════ 打开 / 连播 ══════════════════

    private void ItemList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => OpenSelected();

    private void OpenButton_Click(object sender, RoutedEventArgs e) => OpenSelected();
    private void MenuOpen_Click(object sender, RoutedEventArgs e) => OpenSelected();

    /// <summary>右键菜单按选中项调整：只有整课课件才给「重新生成本课件」（一次一份）；
    /// 「课件编辑」在有结构化数据（.json）的单份课件上出现。</summary>
    private void ItemList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var items = SelectedItems();
        var one = items.Count == 1 ? items[0] : null;
        ReviseWholeItem.Visibility = one is not null && one.Kind == "whole"
            ? Visibility.Visible : Visibility.Collapsed;
        RegenWholeItem.Visibility = one is not null && one.Kind == "whole"
            ? Visibility.Visible : Visibility.Collapsed;
        // 「课件编辑」按内容判断（head 里有 nova-whole-template），不再要求先有 .json：
        // 没有 .json 的整课课件也能进编辑器（内部从 HTML 内嵌数据还原，保存时补写 sidecar）
        EditWholeItem.Visibility = one is not null &&
            (IsWholeCourseware(one.Path) || (one.Kind == "whole" && HasSidecar(one.Path)))
            ? Visibility.Visible : Visibility.Collapsed;
        ExportSingleItem.Visibility = one is not null && IsWholeCourseware(one.Path)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>是不是整课课件（head 里有 nova-whole-template 标记）：只读文件头 8KB，不解析大文件。</summary>
    private static bool IsWholeCourseware(string path)
    {
        try
        {
            if (!path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return false;
            using var fs = File.OpenRead(path);
            var buf = new byte[8192];
            var n = fs.Read(buf, 0, buf.Length);
            return System.Text.Encoding.UTF8.GetString(buf, 0, n)
                .Contains("nova-whole-template", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    /// <summary>导出「单文件」课件：公式库整段内联，拿到任何地方双击都能离线打开（日常播放 / 存储仍用外置版）。</summary>
    private void MenuExportSingle_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItems().FirstOrDefault();
        if (item is null) return;
        var lesson = LoadLesson(item.Path);
        if (lesson is null)
        {
            Say("这份资料不是整课课件，不能导出单文件。");
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出单文件课件（含公式库）",
            Filter = "单文件课件 (*.html)|*.html",
            FileName = Path.GetFileNameWithoutExtension(item.Path) + "-单文件.html",
            InitialDirectory = Path.GetDirectoryName(item.Path) ?? "",
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var html = WholeLessonHtml.Build(lesson, inlineMathJax: true);
            File.WriteAllText(dlg.FileName, html, new System.Text.UTF8Encoding(false));
            var kb = new FileInfo(dlg.FileName).Length / 1024;
            Say($"已导出单文件课件：{Path.GetFileName(dlg.FileName)}（{kb} KB，公式库已内嵌，可离线分发）");
        }
        catch (Exception ex) { Say("导出失败：" + ex.Message); }
    }

    /// <summary>从 sidecar（优先）或内嵌数据里还原整课对象（导出单文件用）。</summary>
    internal static WholeLesson? LoadLesson(string htmlPath)
    {
        try
        {
            var sidecar = Path.ChangeExtension(htmlPath, ".json");
            if (File.Exists(sidecar))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(
                    File.ReadAllText(sidecar, System.Text.Encoding.UTF8));
                var raw = doc.RootElement.TryGetProperty("lesson", out var les) ? les : doc.RootElement;
                if (raw.ValueKind == System.Text.Json.JsonValueKind.Object)
                    return System.Text.Json.JsonSerializer.Deserialize<WholeLesson>(raw.GetRawText(),
                        new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            return WholeLessonHtml.LessonFromEmbeddedHtml(File.ReadAllText(htmlPath, System.Text.Encoding.UTF8));
        }
        catch { return null; }
    }

    private static bool HasSidecar(string htmlPath) =>
        htmlPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) &&
        File.Exists(Path.ChangeExtension(htmlPath, ".json"));

    /// <summary>课件编辑（右键菜单）：打开可视化课件编辑器，保存后在本窗口自动刷新。</summary>
    private void MenuEdit_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItems().FirstOrDefault();
        if (item is not null) OpenEditor(item.Path);
    }

    /// <summary>课件编辑（底部按钮）：编辑当前选中的那一份。</summary>
    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItems().FirstOrDefault();
        if (item is null)
        {
            Say("先在列表里选一份课件，再点「课件编辑」。");
            return;
        }
        OpenEditor(item.Path);
    }

    /// <summary>打开课件编辑器（课件库 / 播放器「回编辑」共用同一个入口）。</summary>
    private void OpenEditor(string htmlPath)
    {
        // 没有 .json 也能编辑：编辑器会退回读 HTML 里内嵌的 `const D = {...}`，保存时补写 sidecar。
        // 这里只在「既没有 sidecar、也不是整课课件」时才拒绝（教案 / 练习单 / 普通网页）。
        if (!HasSidecar(htmlPath) && !IsWholeCourseware(htmlPath))
        {
            Say("这份资料没有结构化数据（.json），不能可视化编辑；整课 / 讲评课件才支持。");
            return;
        }
        try { _editor?.Close(); } catch { /* 已关闭 */ }
        _editor = new CoursewareEditorWindow(htmlPath);
        _editor.Closed += (_, _) => { _editor = null; Reload(); };
        _editor.Show();
    }

    /// <summary>按原课件重新生成：课题 / 要求 / 开关 / 模型照 sidecar 回填，生成后覆盖同一个文件。</summary>
    private void MenuRegenWhole_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItems().FirstOrDefault(x => x.Kind == "whole");
        if (item is null) return;
        var win = new WholeLessonWindow(this);
        win.SeedRegenerate(item);
        win.Closed += (_, _) => Reload();
        win.Show();
    }

    /// <summary>课件库右键「模型修订…」：带原文件开整堂窗口，修订闭环直接以它为 grounding。</summary>
    private void MenuReviseWhole_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItems().FirstOrDefault(x => x.Kind == "whole");
        if (item is null) return;
        var win = new WholeLessonWindow(this);
        win.SeedRevision(item);
        win.Closed += (_, _) => Reload();
        win.Show();
    }

    private void OpenSelected()
    {
        var item = SelectedItems().FirstOrDefault();
        if (item is null)
        {
            Say("先在列表里选一份资料。");
            return;
        }
        try
        {
            if (item.IsSlide)
            {
                _player?.Close();
                _player = new LessonPlayerWindow(item.Path, onEdit: path => OpenEditor(path));
                _player.Show();
            }
            else if (Owner is MainWindow main)
            {
                main.OpenUrlInNewTab(new Uri(item.Path).AbsoluteUri);
            }
            else
            {
                Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true });
            }
            Say($"已打开：{item.Title}");
        }
        catch (Exception ex)
        {
            Say("打开失败：" + ex.GetBaseException().Message);
        }
    }

    private void PlaySelectedButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedItems();
        if (selected.Count == 0)
        {
            Say("先选中要连播的课件（Ctrl 可多选）。");
            return;
        }
        var paths = selected.Where(x => x.IsSlide).Select(x => x.Path).ToList();
        if (paths.Count == 0)
        {
            Say("连播只支持讲题 / 整课 / 讲评课件；教案与练习单请单独打开打印。");
            return;
        }
        var skipped = selected.Count - paths.Count;
        _player?.Close();
        _player = new LessonPlayerWindow(paths[0], new LessonPlaylist { Paths = paths }, path => OpenEditor(path));
        _player.Show();
        Say($"连播 {paths.Count} 份" + (skipped > 0 ? $"（已跳过 {skipped} 份文档）" : ""));
    }

    // ══════════════════ 共享 ══════════════════

    private void SharedLibraryButton_Click(object sender, RoutedEventArgs e)
        => new SharedLibraryWindow(this).ShowDialog();

    private void MenuSharedLibrary_Click(object sender, RoutedEventArgs e) => SharedLibraryButton_Click(sender, e);

    private void ShareMenu_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0)
        {
            Say("先在列表里选资料，再点「共享」。");
            return;
        }
        var ctx = CoursewareTags.FromContext();
        var menu = new ContextMenu { PlacementTarget = sender as UIElement ?? ShareButton };
        menu.SetResourceReference(BackgroundProperty, "Theme.Panel");
        menu.SetResourceReference(ForegroundProperty, "Theme.TextPrimary");
        menu.SetResourceReference(BorderBrushProperty, "Theme.Border");

        var hint = new MenuItem
        {
            Header = ctx.IsEmpty
                ? "提示：资料还没有年级/科目，先在教学工作台选好年级和科目"
                : $"标签：{ctx.Summary}（缺标签的资料会用它补上）",
            IsEnabled = false,
            FontSize = 10.5,
        };
        hint.SetResourceReference(ForegroundProperty, "Theme.TextMuted");
        menu.Items.Add(hint);
        menu.Items.Add(new Separator());
        menu.Items.Add(ShareItem($"共享到备课组（同年级同科目）· {items.Count} 份", items, "group"));
        menu.Items.Add(ShareItem($"共享到本年级 · {items.Count} 份", items, "grade"));
        menu.Items.Add(ShareItem($"共享到全校 · {items.Count} 份", items, "school"));
        var parentItem = new MenuItem { Header = $"分享给班级家长… · {items.Count} 份" };
        parentItem.Click += async (_, _) => await ShareToParentsAsync(items);
        menu.Items.Add(parentItem);
        menu.IsOpen = true;
    }

    private MenuItem ShareItem(string header, List<CoursewareItem> items, string scope)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += async (_, _) => await ShareAllAsync(items, scope);
        return mi;
    }

    private void MenuShareGroup_Click(object sender, RoutedEventArgs e) => _ = ShareAllAsync(SelectedItems(), "group");
    private void MenuShareGrade_Click(object sender, RoutedEventArgs e) => _ = ShareAllAsync(SelectedItems(), "grade");
    private void MenuShareSchool_Click(object sender, RoutedEventArgs e) => _ = ShareAllAsync(SelectedItems(), "school");

    // ══════════════════ 分享给班级家长 ══════════════════

    private void MenuParentShare_Click(object sender, RoutedEventArgs e) => _ = ShareToParentsAsync(SelectedItems());

    /// <summary>把选中的课件分享给指定班级的家长（取消勾选并确定 = 取消分享）。</summary>
    private async Task ShareToParentsAsync(List<CoursewareItem> items, bool prefill = true)
    {
        if (items.Count == 0)
        {
            Say("先在列表里选资料，再「分享给班级家长」。");
            return;
        }
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            Say("先登录校园账号，才能把课件分享给家长。");
            return;
        }
        // 单份直接回显；多份 / 整个文件夹取「已分享班级的并集」预勾选，避免默认把已有的分享冲掉
        List<string> pre = [];
        if (prefill)
        {
            if (items.Count == 1)
            {
                var (sok, _, classes) = await TeachingCloud.ParentShareStatusAsync(items[0].Path);
                if (sok) pre = classes;
            }
            else
            {
                var results = await Task.WhenAll(items.Take(100)
                    .Select(i => TeachingCloud.ParentShareStatusAsync(i.Path)));
                pre = results.Where(r => r.Ok).SelectMany(r => r.Classes)
                    .Distinct(StringComparer.Ordinal).ToList();
            }
        }

        var dlg = new ParentShareWindow(this, items.Select(x => x.Title).ToList(), pre);
        if (dlg.ShowDialog() != true || !dlg.Confirmed) return;
        var chosen = dlg.SelectedClasses;

        int ok = 0, fail = 0;
        var firstError = "";
        var ctx = CoursewareTags.FromContext();
        ShareButton.IsEnabled = false;
        try
        {
            foreach (var item in items)
            {
                var tags = item.Tags;
                if (!tags.HasGradeSubject && ctx.HasGradeSubject) tags = ctx;
                Say($"正在分享给家长（{ok + fail + 1}/{items.Count}）：{item.Title}");
                var (good, error, _) = await TeachingCloud.SetParentShareAsync(
                    item.Path, chosen, item.Kind, tags);
                if (good) ok++;
                else
                {
                    fail++;
                    if (firstError.Length == 0) firstError = error;
                }
            }
        }
        finally
        {
            ShareButton.IsEnabled = SelectedItems().Count > 0;
        }

        Say(chosen.Count == 0
            ? $"已取消这些课件的家长分享（{ok} 份）"
            : $"已分享 {ok} 份给 {chosen.Count} 个班的家长"
              + (fail > 0 ? $"，{fail} 份失败：{firstError}" : "（家长页「老师分享的课件」里可见）"));
    }

    private async Task ShareAllAsync(List<CoursewareItem> items, string scope)
    {
        if (items.Count == 0) return;
        var ctx = CoursewareTags.FromContext();
        int ok = 0, fail = 0;
        string firstError = "", scopeLabel = "";
        ShareButton.IsEnabled = false;
        try
        {
            foreach (var item in items)
            {
                var tags = item.Tags;
                // 资料自己没标签、但当前上下文有：先写回标签再共享，后续筛选/手机端也能看到
                if (!tags.HasGradeSubject && ctx.HasGradeSubject)
                {
                    CoursewareStore.ApplyTags(item.Path, ctx);
                    tags = ctx;
                }
                if (scope == "group" && !tags.HasGradeSubject)
                {
                    fail++;
                    firstError = "有资料还没有年级/科目：先点「归到当前进度」，或在教学工作台选好年级和科目";
                    continue;
                }
                if (scope == "grade" && tags.Grade.Length == 0)
                {
                    fail++;
                    firstError = "有资料还没有年级：先归类再共享到本年级";
                    continue;
                }

                Say($"正在共享（{ok + fail + 1}/{items.Count}）：{item.Title}");
                var (good, error, _, _, label) = await TeachingCloud.ShareAsync(item.Path, scope, tags);
                if (good)
                {
                    ok++;
                    scopeLabel = label;
                }
                else
                {
                    fail++;
                    if (firstError.Length == 0) firstError = error;
                }
            }
        }
        finally
        {
            ShareButton.IsEnabled = SelectedItems().Count > 0;
        }

        var text = ok > 0
            ? $"已共享 {ok} 份到{scopeLabel}" + (fail > 0 ? $"，{fail} 份失败：{firstError}" : "（同内容自动去重，不重复占空间）")
            : "共享失败：" + (firstError.Length > 0 ? firstError : "未知错误");
        Say(text);
    }

    // ══════════════════ 归类 / 移动 / 改名 / 删除 ══════════════════

    private async void TagSelected_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0)
        {
            Say("先在列表里选资料。");
            return;
        }
        var ctx = CoursewareTags.FromContext();
        if (ctx.IsEmpty)
        {
            Say("教学工作台还没选年级 / 章节：点右上角「调整年级/章节…」选好后回来。");
            return;
        }
        var (ok, failed) = await CoursewareStore.ApplyTagsAsync(items, ctx);
        Reload();
        Say($"已把 {ok} 份资料标成「{ctx.Summary}」" + (failed > 0 ? $"，{failed} 份失败" : "")
            + "；云端与手机端已同步");
    }

    private void MenuTag_Click(object sender, RoutedEventArgs e) => TagSelected_Click(sender, e);

    private void MoveMenu_Click(object sender, RoutedEventArgs e) => OpenMoveMenu();
    private void MenuMove_Click(object sender, RoutedEventArgs e) => OpenMoveMenu();

    private void OpenMoveMenu()
    {
        var items = SelectedItems();
        if (items.Count == 0)
        {
            Say("先在列表里选资料。");
            return;
        }
        var menu = new ContextMenu { PlacementTarget = ItemList, Placement = PlacementMode.MousePoint };
        menu.SetResourceReference(BackgroundProperty, "Theme.Panel");
        menu.SetResourceReference(ForegroundProperty, "Theme.TextPrimary");
        menu.SetResourceReference(BorderBrushProperty, "Theme.Border");

        menu.Items.Add(MoveItem("根目录", "", items));
        foreach (var type in CoursewareStore.Types.Where(t => t.Dir.Length > 0))
            menu.Items.Add(MoveItem(type.Dir, type.Dir, items));
        var folders = CoursewareStore.Folders();
        if (folders.Count > 0) menu.Items.Add(new Separator());
        foreach (var rel in folders)
            menu.Items.Add(MoveItem(rel.Replace("/", " / "), rel, items));
        menu.Items.Add(new Separator());
        var newFolder = new MenuItem { Header = "＋ 新建文件夹并移入…" };
        newFolder.Click += async (_, _) =>
        {
            var name = TextPromptWindow.Ask(this, "新建文件夹", "文件夹名称", "",
                $"移动 {items.Count} 份资料到新文件夹");
            if (name is null) return;
            var parent = _selectedNode is { IsFolder: true } n ? n.Rel! : "";
            var (ok, error, rel) = CoursewareStore.CreateFolder(parent, name);
            if (!ok)
            {
                Say("新建失败：" + error);
                return;
            }
            await MoveAllAsync(items, rel);
        };
        menu.Items.Add(newFolder);
        menu.IsOpen = true;
    }

    private MenuItem MoveItem(string header, string target, List<CoursewareItem> items)
    {
        var mi = new MenuItem { Header = header };
        var count = items.Count(x => x.Folder != target);
        mi.IsEnabled = count > 0;
        mi.Click += async (_, _) => await MoveAllAsync(items, target);
        return mi;
    }

    private async Task MoveAllAsync(List<CoursewareItem> items, string target)
    {
        int ok = 0, fail = 0;
        string firstError = "";
        foreach (var item in items)
        {
            if (item.Folder == target) continue;
            var (good, error, _) = await CoursewareStore.MoveAsync(item, target);
            if (good) ok++;
            else { fail++; if (firstError.Length == 0) firstError = error; }
        }
        var where = target.Length == 0 ? "根目录" : target;
        Reload();
        Say(ok > 0
            ? $"已移动 {ok} 份到「{where}」" + (fail > 0 ? $"，{fail} 份失败：{firstError}" : "")
            : "没有需要移动的资料" + (fail > 0 ? "：" + firstError : ""));
    }

    private async void RenameSelected_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count != 1)
        {
            Say("重命名一次只改一份；请只选一份。");
            return;
        }
        var item = items[0];
        var name = TextPromptWindow.Ask(this, "重命名资料", "新名称（不用写 .html）", item.Title,
            "改名会同步云端，避免下次同步又出现一份旧的");
        if (name is null) return;
        var (ok, error, path) = await CoursewareStore.RenameAsync(item, name);
        Reload();
        Say(ok ? $"已重命名为：{Path.GetFileNameWithoutExtension(path)}" : "重命名失败：" + error);
    }

    private void MenuRename_Click(object sender, RoutedEventArgs e) => RenameSelected_Click(sender, e);

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0) return;
        var what = items.Count == 1 ? $"「{items[0].Title}」" : $"选中的 {items.Count} 份资料";
        if (MessageBox.Show(this,
                $"把{what}移到回收站？\n\n资料会从列表和云端移除，需要时可以到「回收站」恢复。",
                "删除资料", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        int ok = 0, fail = 0;
        string firstError = "";
        foreach (var item in items)
        {
            var (good, error) = await CoursewareStore.TrashAsync(item);
            if (good) ok++;
            else { fail++; if (firstError.Length == 0) firstError = error; }
        }
        Reload();
        Say($"已移到回收站 {ok} 份" + (fail > 0 ? $"，{fail} 份失败：{firstError}" : ""));
    }

    private void MenuDelete_Click(object sender, RoutedEventArgs e) => DeleteSelected_Click(sender, e);

    private void MenuPurge_Click(object sender, RoutedEventArgs e) => PurgeSelected_Click(sender, e);

    /// <summary>彻底删除：不进回收站，本地和云端一起清掉，并且记删除墓碑，同步不会再拉回来。</summary>
    private async void PurgeSelected_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0) return;
        var what = items.Count == 1 ? $"「{items[0].Title}」" : $"选中的 {items.Count} 份资料";
        if (MessageBox.Show(this,
                $"彻底删除{what}？\n\n本地文件和云端一起清掉（云端的同内容副本也一并删），不能恢复。\n" +
                "只是暂时不用的话请用「删除」，它会先进回收站。",
                "彻底删除", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        int ok = 0, fail = 0;
        string firstError = "";
        foreach (var item in items)
        {
            var (good, error, _) = await CoursewareStore.HardDeleteAsync(item);
            if (good) ok++;
            else { fail++; if (firstError.Length == 0) firstError = error; }
        }
        Reload();
        Say($"已彻底删除 {ok} 份（本地 + 云端）" + (fail > 0 ? $"，{fail} 份失败：{firstError}" : ""));
    }

    private void MenuOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = SelectedItems().FirstOrDefault() is { } item
            ? Path.GetDirectoryName(item.Path) ?? CoursewareStore.Root
            : CoursewareStore.Root;
        try { Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true }); }
        catch (Exception ex) { Say("打开文件夹失败：" + ex.GetBaseException().Message); }
    }

    // ══════════════════ 文件夹 ══════════════════

    private void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        var parent = _selectedNode is { IsFolder: true } node ? node.Rel! : "";
        var name = TextPromptWindow.Ask(this, "新建文件夹", "文件夹名称", "",
            $"位置：{ (parent.Length == 0 ? "课件库根目录" : parent) } · 会随云盘自动同步");
        if (name is null) return;
        var (ok, error, rel) = CoursewareStore.CreateFolder(parent, name);
        if (!ok)
        {
            Say("新建失败：" + error);
            return;
        }
        _selectedKey = "|" + rel;
        Reload();
        Say($"已新建文件夹：{rel}");
    }

    private void RenameFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNode is not { IsFolder: true } node) return;
        var name = TextPromptWindow.Ask(this, "重命名文件夹", "新名称",
            node.Rel!.Contains('/') ? node.Rel![(node.Rel!.LastIndexOf('/') + 1)..] : node.Rel!,
            "文件夹内的资料会一起移动");
        if (name is null) return;
        _ = RenameFolderAsync(node.Rel!, name);
    }

    private async Task RenameFolderAsync(string rel, string name)
    {
        var (ok, error) = await CoursewareStore.RenameFolderAsync(rel, name);
        if (!ok)
        {
            Say("重命名失败：" + error);
            return;
        }
        var parent = rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "";
        _selectedKey = "|" + (parent.Length == 0 ? name : parent + "/" + name);
        Reload();
        Say($"文件夹已重命名为：{name}");
    }

    private async void DeleteFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedNode is not { IsFolder: true } node) return;
        var count = _all.Count(i => InFolder(i, node.Rel!));
        if (MessageBox.Show(this,
                $"删除文件夹「{node.Title}」？\n\n其中的 {count} 份资料会移到回收站（可恢复）。",
                "删除文件夹", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        var (ok, error, deleted) = await CoursewareStore.DeleteFolderAsync(node.Rel!);
        if (!ok)
        {
            Say("删除失败：" + error);
            return;
        }
        _selectedKey = "|*";
        Reload();
        Say($"文件夹「{node.Title}」已删除，{deleted} 份资料在回收站");
    }

    // ══════════════════ 拖拽移动（多选后可拖到左侧文件夹） ══════════════════

    private const string DragFormat = "NovaCourseware.Items";
    private Point _dragStart;
    private bool _dragArmed;
    private bool _dragEndedOutside;
    private ListBoxItem? _pendingClickItem;
    private List<CoursewareItem>? _dragItems;

    private void ItemList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(ItemList);
        var container = ItemContainerAt(_dragStart);
        _dragArmed = container is not null;
        _pendingClickItem = null;

        // 多选后按住其中一行准备拖动时，ListBox 默认会把选择收成这一行；
        // 先拦下来，等松开鼠标（没有拖动）再按普通点击处理。
        if (e.ClickCount == 1 && container is { IsSelected: true }
            && ItemList.SelectedItems.Count > 1 && Keyboard.Modifiers == ModifierKeys.None)
        {
            _pendingClickItem = container;
            e.Handled = true;
        }
    }

    private void ItemList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pendingClickItem is not { } item) return;
        _pendingClickItem = null;
        ItemList.UnselectAll();
        item.IsSelected = true;
    }

    private void ItemList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(ItemList);
        if (Math.Abs(pos.X - _dragStart.X) < 10 && Math.Abs(pos.Y - _dragStart.Y) < 10) return;
        _dragArmed = false;
        _pendingClickItem = null;

        var items = SelectedItems();
        if (items.Count == 0)
        {
            if (ItemAt(pos) is not { } hit) return;
            items = [hit];
        }
        _dragItems = items;
        _dragEndedOutside = false;

        var data = new DataObject();
        data.SetData(DragFormat, "1");
        try
        {
            DragDrop.DoDragDrop(ItemList, data, DragDropEffects.Move);
        }
        finally
        {
            _dragItems = null;
            HideDropHint();
            // 拖到课件库窗口外面松手：弹 Windows 保存对话框，由老师挑目录与文件名
            if (_dragEndedOutside) ExportItems(items);
        }
    }

    private ListBoxItem? ItemContainerAt(Point p)
    {
        var hit = ItemList.InputHitTest(p) as DependencyObject;
        while (hit is not null and not ListBoxItem) hit = VisualTreeHelper.GetParent(hit);
        return hit as ListBoxItem;
    }

    private CoursewareItem? ItemAt(Point p) => ItemContainerAt(p)?.DataContext as CoursewareItem;

    private void Window_PreviewDragOver(object sender, DragEventArgs e) => _dragEndedOutside = false;

    private void Window_PreviewDragLeave(object sender, DragEventArgs e) => _dragEndedOutside = true;

    /// <summary>按坐标找指针下的目录行，不依赖 DragEventArgs.OriginalSource（它常是 TreeView 本身）。</summary>
    private TreeViewItem? TreeItemAt(Point p)
    {
        var dep = FolderTree.InputHitTest(p) as DependencyObject;
        while (dep is not null and not TreeViewItem) dep = VisualTreeHelper.GetParent(dep);
        return dep as TreeViewItem;
    }

    private void FolderTree_DragOver(object sender, DragEventArgs e)
    {
        var item = TreeItemAt(e.GetPosition(FolderTree));
        if (_dragItems is null || _dragItems.Count == 0 || item?.DataContext is not LibraryNode)
        {
            e.Effects = DragDropEffects.None;
            HideDropHint();
            return;
        }
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
        ShowDropHint(item);
    }

    private void FolderTree_DragLeave(object sender, DragEventArgs e) => HideDropHint();

    private void FolderTree_Drop(object sender, DragEventArgs e)
    {
        HideDropHint();
        var items = _dragItems;
        if (items is null || items.Count == 0) return;
        var item = TreeItemAt(e.GetPosition(FolderTree));
        if (item?.DataContext is not LibraryNode node) return;
        e.Handled = true;
        _ = MoveToFolderAsync(items, node);
    }

    private async Task MoveToFolderAsync(List<CoursewareItem> items, LibraryNode node)
    {
        // 「全部课件」的 Rel 是 null → 根目录
        var target = node.Rel ?? "";
        var (ok, failed, error) = await CoursewareStore.MoveManyAsync(items, target);
        Reload();
        var where = target.Length == 0 ? "我的课件（根目录）" : target.Replace("/", " / ");
        if (ok == 0 && failed == 0) Say("这些课件已经在这个文件夹里了");
        else Say($"已移动 {ok} 份到「{where}」" + (failed > 0 ? $"，{failed} 份失败：{error}" : ""));
    }

    private void ShowDropHint(TreeViewItem item)
    {
        // 只框住这一行（TreeViewItem 的高度包含子项，直接用会把整棵树都罩住）
        var header = item.Template?.FindName("Bd", item) as FrameworkElement ?? item;
        try
        {
            var p = header.TranslatePoint(new Point(0, 0), TreeHost);
            DropHint.Margin = new Thickness(Math.Max(0, p.X), Math.Max(0, p.Y), 0, 0);
            DropHint.Width = Math.Max(0, header.ActualWidth);
            DropHint.Height = Math.Max(0, header.ActualHeight);
            DropHint.Visibility = Visibility.Visible;
        }
        catch { DropHint.Visibility = Visibility.Collapsed; }
    }

    private void HideDropHint() => DropHint.Visibility = Visibility.Collapsed;

    // ══════════════════ 文件夹：共享 / 导出 ══════════════════

    /// <summary>当前目录下的全部课件（含子文件夹）。</summary>
    private List<CoursewareItem> FolderItems()
    {
        var rel = _selectedNode?.Rel ?? "";
        return _all.Where(i => InFolder(i, rel)).ToList();
    }

    private void FolderMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        var item = TreeItemAt(Mouse.GetPosition(FolderTree));
        if (item?.DataContext is not LibraryNode node)
        {
            e.Handled = true;
            return;
        }
        if (!node.IsSelected) node.IsSelected = true;   // 右键先选中，跟资源管理器一致
        var count = _all.Count(i => InFolder(i, node.Rel ?? ""));
        ShareFolderMenuItem.Header = count > 0 ? $"共享本文件夹（{count} 份）" : "共享本文件夹（暂无课件）";
        ShareFolderMenuItem.IsEnabled = count > 0;
        ParentShareFolderMenuItem.IsEnabled = count > 0;
        ExportFolderMenuItem.IsEnabled = count > 0;
        RenameFolderMenuItem.IsEnabled = node.IsFolder;
        DeleteFolderMenuItem.IsEnabled = node.IsFolder;
    }

    private void MenuFolderShare_Click(object sender, RoutedEventArgs e)
    {
        var items = FolderItems();
        if (items.Count == 0)
        {
            Say("这个文件夹里还没有课件。");
            return;
        }
        var menu = new ContextMenu { PlacementTarget = FolderTree };
        menu.Items.Add(ShareItem($"共享到备课组（{items.Count} 份）", items, "group"));
        menu.Items.Add(ShareItem($"共享到本年级（{items.Count} 份）", items, "grade"));
        menu.Items.Add(ShareItem($"共享到全校（{items.Count} 份）", items, "school"));
        menu.IsOpen = true;
    }

    /// <summary>整个文件夹分享给班级家长（逐份设置所选班级；取消勾选即取消这些课件的家长分享）。</summary>
    private void MenuFolderParentShare_Click(object sender, RoutedEventArgs e)
    {
        var items = FolderItems();
        if (items.Count == 0)
        {
            Say("这个文件夹里还没有课件。");
            return;
        }
        _ = ShareToParentsAsync(items);
    }

    private void MenuFolderExport_Click(object sender, RoutedEventArgs e) => ExportItems(FolderItems());

    private void MenuFolderRename_Click(object sender, RoutedEventArgs e) => RenameFolder_Click(sender, e);

    private void MenuFolderDelete_Click(object sender, RoutedEventArgs e) => DeleteFolder_Click(sender, e);

    private void MenuFolderOpen_Click(object sender, RoutedEventArgs e)
    {
        var rel = _selectedNode?.Rel ?? "";
        var dir = rel.Length == 0
            ? CoursewareStore.Root
            : Path.Combine(CoursewareStore.Root, rel.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex) { Say("打不开文件夹：" + ex.Message); }
    }

    // ══════════════════ 导入 / 导出 ══════════════════

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0) items = FolderItems();
        if (items.Count == 0)
        {
            Say("没有可导出的课件：先选几份，或进入一个已有课件的文件夹。");
            return;
        }
        ExportItems(items);
    }

    private void ExportItems(List<CoursewareItem> items)
    {
        if (items.Count == 0)
        {
            Say("这个文件夹里还没有课件。");
            return;
        }
        var name = items.Count == 1
            ? CoursewareStore.SafeFileName(items[0].Title)
            : CoursewareStore.SafeFileName(_selectedNode?.Title ?? "我的课件");
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = $"导出 {items.Count} 份课件",
            FileName = name,
            DefaultExt = ".novacw",
            Filter = "Nova 课件包 (*.novacw)|*.novacw|压缩包 (*.zip)|*.zip",
        };
        if (dlg.ShowDialog(this) != true) return;
        var (ok, error) = CoursewareStore.Export(items, dlg.FileName);
        Say(ok
            ? $"已导出 {items.Count} 份到「{Path.GetFileName(dlg.FileName)}」，可以直接发给同事"
            : "导出失败：" + error);
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入文件（课件包 / PowerPoint / Word / PDF）",
            Filter = "可导入的文件 (*.novacw;*.zip;*.pptx;*.ppsx;*.pptm;*.docx;*.pdf)|" +
                     "*.novacw;*.zip;*.pptx;*.ppsx;*.pptm;*.docx;*.pdf|" +
                     "Nova 课件包 (*.novacw;*.zip)|*.novacw;*.zip|" +
                     "PowerPoint (*.pptx;*.ppsx;*.pptm)|*.pptx;*.ppsx;*.pptm|" +
                     "Word / PDF (*.docx;*.pdf)|*.docx;*.pdf|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        var target = _selectedNode?.Rel ?? "";

        var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
        if (ext is ".docx" or ".pdf" or ".doc")
        {
            if (ext == ".doc")
            {
                Say("旧版 .doc 不支持：请先在 Word 里另存为 .docx");
                return;
            }
            var kind = DocImportWindow.Ask(this, 1);
            if (kind is null)
            {
                Say("已取消导入。");
                return;
            }
            Say($"正在把 {Path.GetFileName(dlg.FileName)} 转成{kind}…");
            var (docOk, docError, docPath, docPages, docWarnings) =
                await CoursewareStore.ImportDocAsync(dlg.FileName, kind, CoursewareTags.FromContext());
            Reload();
            if (!docOk)
            {
                Say("转换失败：" + docError);
                return;
            }
            var note = docWarnings.Count > 0 ? "；" + string.Join("；", docWarnings.Take(2)) : "";
            Say($"已转成{kind}「{Path.GetFileNameWithoutExtension(docPath)}」" +
                (docPages > 0 ? $"（{docPages} 页）" : "") +
                $"放到「{kind}」并同步云端{note}");
            return;
        }
        if (ext is ".pptx" or ".ppsx" or ".pptm")
        {
            Say("正在把 PowerPoint 转成课件…");
            var (convOk, convError, convPath, convSlides, convWarnings) =
                await CoursewareStore.ImportPptxAsync(dlg.FileName, target, CoursewareTags.FromContext());
            Reload();
            var convWhere = target.Length == 0 ? "我的课件（根目录）" : target.Replace("/", " / ");
            if (!convOk)
            {
                Say("转换失败：" + convError);
                return;
            }
            var note = convWarnings.Count > 0 ? "；" + string.Join("；", convWarnings.Take(2)) : "";
            Say($"已转换「{Path.GetFileNameWithoutExtension(convPath)}」（{convSlides} 页，图片已内嵌）放到「{convWhere}」" +
                $"（已同步云端）{note}");
            return;
        }

        // 先看看包里有没有和现有同名的：一样的直接跳过，不一样的问一次
        var (total, same, conflicts) = CoursewareStore.InspectImport(dlg.FileName, target);
        if (total == 0)
        {
            Say("这个包里没有课件。");
            return;
        }
        var overwrite = false;
        if (conflicts.Count > 0)
        {
            var preview = string.Join("、", conflicts.Take(4)) + (conflicts.Count > 4 ? " 等" : "");
            var answer = MessageBox.Show(this,
                $"包里有 {conflicts.Count} 份课件与现有同名、内容不同：\n{preview}\n\n" +
                "「是」覆盖旧版（旧版移入回收站，可恢复）\n「否」两份都保留（自动改名）",
                "导入课件包", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel)
            {
                Say("已取消导入。");
                return;
            }
            overwrite = answer == MessageBoxResult.Yes;
        }
        else if (same == total)
        {
            Say("这些课件已经在当前文件夹里了，无需重复导入。");
            return;
        }

        Say("正在导入课件包…");
        var (ok, skipped, failed, error) = await CoursewareStore.ImportAsync(dlg.FileName, target, overwrite);
        Reload();
        var where = target.Length == 0 ? "我的课件（根目录）" : target.Replace("/", " / ");
        var parts = new List<string>();
        if (ok > 0) parts.Add($"导入 {ok} 份");
        if (skipped > 0) parts.Add($"跳过 {skipped} 份（已存在且内容相同）");
        if (failed > 0) parts.Add($"{failed} 份失败：{error}");
        Say(ok > 0
            ? $"「{where}」" + string.Join("，", parts) + "（已同步云端）"
            : "没有导入新课件：" + string.Join("，", parts));
    }

    // ══════════════════ 其它 ══════════════════

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || !IsLoaded) return;
        ApplyFilter();
    }

    /// <summary>把四个筛选设成教学工作台里的学期 / 学科 / 年级 / 章节。</summary>
    private void ResetFilters_Click(object sender, RoutedEventArgs e)
    {
        _filterUseContext = true;
        _filtersInitialized = false;
        FillFilters();
        ApplyFilter();
        Say("已按当前教学进度筛选");
    }

    /// <summary>清空筛选：回到"这个目录里的全部课件"。</summary>
    private void ClearFilters_Click(object sender, RoutedEventArgs e)
    {
        _filterUseContext = false;
        _filtersInitialized = false;
        FillFilters();
        ApplyFilter();
        Say("已显示当前目录的全部课件");
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (!IsLoaded) return;
        ApplyFilter();
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => Reload();

    /// <summary>课件库里的同步入口：云端为准，显示正在上传/下载哪个文件，结束后刷新列表。</summary>
    private async void SyncButton_Click(object sender, RoutedEventArgs e)
    {
        SyncButton.IsEnabled = false;
        try
        {
            Say("正在与云端同步…");
            var msg = await TeachingCloud.SyncAsync(progress: s => Dispatcher.Invoke(() => Say(s)));
            Say(msg);
            UpdateCloudChip(msg);
            Reload();
        }
        finally
        {
            SyncButton.IsEnabled = true;
        }
    }

    private void RecycleBin_Click(object sender, RoutedEventArgs e)
    {
        new RecycleBinWindow(this).ShowDialog();
        Reload();
    }

    private void OpenWorkbench_Click(object sender, RoutedEventArgs e)
    {
        new TeachingWorkbenchWindow(this).ShowDialog();
        Reload();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    // ==================== 课件助手（IAgentHost，课件库只读上下文） ====================

    private bool _agentCollapsed;

    public string Scope => "library";
    public string? CoursewarePath
    {
        get
        {
            var sel = SelectedWholeItem()?.Path;
            if (!string.IsNullOrWhiteSpace(sel)) return sel;
            // 列表刷新 / 筛选后选中项可能被清掉：用记住的路径兜底，保持 AI 上下文不丢
            var p = (_selectedPath ?? "").Trim();
            if (p.Length == 0 || !File.Exists(p)) return null;
            var item = _all.FirstOrDefault(x => string.Equals(x.Path, p, StringComparison.OrdinalIgnoreCase));
            if (item is not null)
                return item.Kind == "whole" || IsWholeCourseware(item.Path) ? item.Path : null;
            return IsWholeCourseware(p) ? p : null;
        }
    }
    public string CoursewareTitle
    {
        get
        {
            var sel = SelectedWholeItem();
            if (sel is not null && !string.IsNullOrWhiteSpace(sel.Title)) return sel.Title;
            var p = CoursewarePath;
            if (string.IsNullOrWhiteSpace(p)) return "课件库";
            var item = _all.FirstOrDefault(x => string.Equals(x.Path, p, StringComparison.OrdinalIgnoreCase));
            if (item is not null && !string.IsNullOrWhiteSpace(item.Title)) return item.Title;
            try { var title = LoadLesson(p)?.Title ?? ""; if (title.Length > 0) return title; } catch { /* 用文件名 */ }
            return Path.GetFileNameWithoutExtension(p);
        }
    }
    public string SelectedPage => "";

    public Task<string> GetCurrentYamlAsync(CancellationToken ct)
    {
        return OnUiAsync(() =>
        {
            var path = CoursewarePath;
            if (string.IsNullOrWhiteSpace(path)) return Task.FromResult("");
            var lesson = LoadLesson(path);
            return Task.FromResult(lesson is null ? "" : DeckYaml.Write(lesson));
        });
    }

    public async Task<AgentApplyOutcome> ApplyYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        var path = (CoursewarePath ?? "").Trim();
        if (path.Length == 0)
            return new AgentApplyOutcome { Ok = false, Error = "当前没有选中的课件；请先选中一份整课课件，或用 deck.draft + deck.save_draft 新建" };
        var outcome = await AgentDeckBridge.ApplyAsync(this, path, yaml, source, note, ct);
        if (outcome.Ok)
        {
            var saved = outcome.Path.Length > 0 ? outcome.Path : path;
            _selectedPath = saved;
            await AgentDeckBridge.BindSessionAsync(this, AgentPanel, saved, CoursewareTitle);
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                try { Reload(); AgentPanel.RefreshContext(); } catch { /* 列表刷新失败不影响保存 */ }
            }));
        }
        return outcome;
    }

    public Task<AgentApplyOutcome> OpenCoursewareAsync(string path, CancellationToken ct)
    {
        return OnUiAsync(() =>
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "找不到这份课件：" + path });
            if (!HasSidecar(path) && !IsWholeCourseware(path))
                return Task.FromResult(new AgentApplyOutcome { Ok = false, Error = "这份资料不是整课课件，不能可视化编辑" });
            var full = path;
            try { full = Path.GetFullPath(path); } catch { /* 非法路径按原样 */ }
            var item = _all.FirstOrDefault(x => string.Equals(x.Path, full, StringComparison.OrdinalIgnoreCase)
                                                || string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
            _selectedPath = item?.Path ?? full;
            if (item is not null)
            {
                _suppressSelectionSync = true;
                try
                {
                    ItemList.SelectedItems.Clear();
                    ItemList.SelectedItem = item;
                    ItemList.ScrollIntoView(item);
                }
                catch { /* 列表过滤后看不见也没关系 */ }
                finally { _suppressSelectionSync = false; }
            }
            OpenEditor(full);
            try { UpdateSelectionState(); AgentPanel.RefreshContext(); } catch { /* 面板未就绪 */ }
            return Task.FromResult(new AgentApplyOutcome { Ok = true, Path = full });
        });
    }

    public async Task<AgentApplyOutcome> GenerateYamlAsync(string yaml, string source, string note, CancellationToken ct)
    {
        var outcome = await AgentDeckBridge.GenerateAsync(this, yaml, source, note, ct);
        if (outcome.Ok)
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                try { Reload(); } catch { /* 列表刷新失败不影响保存 */ }
            }));
        }
        return outcome;
    }

    public async Task<AgentApplyOutcome> RevertAsync(string? checkpointId, CancellationToken ct)
    {
        var path = (CoursewarePath ?? "").Trim();
        if (path.Length == 0)
            return new AgentApplyOutcome { Ok = false, Error = "当前没有选中的课件，无法回退" };
        var outcome = await AgentDeckBridge.RevertAsync(this, path, checkpointId, ct);
        if (outcome.Ok)
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                try { Reload(); AgentPanel.RefreshContext(); } catch { /* 列表刷新失败不影响回退 */ }
            }));
        }
        return outcome;
    }

    public Task<string> ConfirmAsync(string tool, string action, string summary, string risk, CancellationToken ct)
        => OnUiAsync(() => AgentPanel.ConfirmAsync(tool, action, summary, risk, ct));

    public Task<string> PlayAsync(int page, CancellationToken ct)
    {
        return OnUiAsync(() =>
        {
            var item = SelectedWholeItem() ?? SelectedItems().FirstOrDefault(x => x.IsSlide);
            var playPath = item?.Path ?? CoursewarePath ?? "";
            if (playPath.Length == 0 || !File.Exists(playPath))
                return Task.FromResult("没有选中的可播放课件");
            try
            {
                try { _player?.Close(); } catch { /* 已关闭 */ }
                _player = new LessonPlayerWindow(playPath, onEdit: p => OpenEditor(p), startPage: page);
                _player.Closed += (_, _) => _player = null;
                _player.Show();
                return Task.FromResult("");
            }
            catch (Exception ex)
            {
                return Task.FromResult("打开播放器失败：" + ex.GetBaseException().Message);
            }
        });
    }

    private CoursewareItem? SelectedWholeItem()
    {
        var one = SelectedItems().FirstOrDefault();
        return one is not null && (one.Kind == "whole" || IsWholeCourseware(one.Path)) ? one : null;
    }

    private Task<T> OnUiAsync<T>(Func<Task<T>> fn)
    {
        if (Dispatcher.CheckAccess()) return fn();
        return Dispatcher.InvokeAsync(fn).Task.Unwrap();
    }

    private void AgentToggle_Click(object sender, RoutedEventArgs e)
    {
        _agentCollapsed = !_agentCollapsed;
        var w = Controls.AgentPanelLayout.ClampWidth(_agentWidth, ActualWidth > 0 ? ActualWidth : Width);
        AgentCol.Width = _agentCollapsed ? new GridLength(0) : new GridLength(w);
        AgentPanel.Visibility = _agentCollapsed ? Visibility.Collapsed : Visibility.Visible;
        AgentToggleButton.Content = _agentCollapsed ? "展开 AI 助手" : "AI 助手";
    }

    private double _agentWidth = 380;

    /// <summary>面板顶栏「⇔」预设宽度（一体机触屏不用拖分隔条）。</summary>
    private void AgentWidth_Requested(string action)
    {
        if (string.Equals(action, "collapse", StringComparison.OrdinalIgnoreCase))
        {
            if (!_agentCollapsed) AgentToggle_Click(this, new RoutedEventArgs());
            return;
        }
        var w = Controls.AgentPanelLayout.ResolveWidth(action, ActualWidth > 0 ? ActualWidth : Width);
        if (w <= 0) return;
        _agentWidth = w;
        if (_agentCollapsed)
        {
            _agentCollapsed = false;
            AgentPanel.Visibility = Visibility.Visible;
            AgentToggleButton.Content = "AI 助手";
        }
        AgentCol.Width = new GridLength(w);
        try { AgentUiPrefs.SetPanelWidth("library", w); } catch { /* 忽略 */ }
    }
}
