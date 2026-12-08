using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Media;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>课堂小工具：倒计时、随机点名（同轮不重复）、小组计分。纯本地，不依赖模型与网络。</summary>
public partial class ClassroomToolsWindow : Window
{
    public sealed class GroupScore : INotifyPropertyChanged
    {
        private int _score;
        public string Name { get; init; } = "";
        public int Score
        {
            get => _score;
            set
            {
                if (_score == value) return;
                _score = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Score)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>推给板书的同学信息（学号 + 姓名）。</summary>
    public sealed class RoundStudent
    {
        public string No { get; init; } = "";
        public string Name { get; init; } = "";
    }

    /// <summary>本轮上台的一位同学：顺序对应板书上的「解1 / 解2 / 解3 / 解4」。</summary>
    public sealed class RoundPick : INotifyPropertyChanged
    {
        private bool _selected;
        private string _mark = "";
        private int _slot;
        public string Name { get; init; } = "";
        public string No { get; init; } = "";
        public int Slot
        {
            get => _slot;
            set
            {
                if (_slot == value) return;
                _slot = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Slot)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SlotText)));
            }
        }
        public string SlotText => Slot + ".";
        public bool IsSelected
        {
            get => _selected;
            set { if (_selected == value) return; _selected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected))); }
        }
        /// <summary>已经评过什么：👍 / 💡 / ⚠，空 = 还没评。</summary>
        public string MarkText
        {
            get => _mark;
            set
            {
                if (_mark == value) return;
                _mark = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MarkText)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>迷你条尺寸：一条低矮横条，贴在屏幕顶部正中。</summary>
    private const double MiniWidth = 890;
    private const double MiniHeight = 76;

    /// <summary>全应用只有一个课堂工具窗口（菜单反复点击只唤回，不重复开窗）。</summary>
    private static ClassroomToolsWindow? _current;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _rollTimer = new() { Interval = TimeSpan.FromMilliseconds(45) };
    private readonly ObservableCollection<GroupScore> _groups = [];
    private readonly Random _rng = new();

    private TimeSpan _total = TimeSpan.FromMinutes(5);
    private TimeSpan _remaining = TimeSpan.FromMinutes(5);
    private DateTime _deadline;
    private bool _running;

    private readonly List<string> _pool = [];
    private List<string> _allNames = [];
    private ClassRoster? _poolClass;

    /// <summary>本轮已经抽到、依次上台的同学（按抽到的顺序，不限人数；板书上每块新页各占一位）。</summary>
    private readonly ObservableCollection<RoundPick> _round = [];

    /// <summary>本轮请假没来的同学：抽到就移除，且后面不会再抽到；「重置本轮」恢复。</summary>
    private readonly HashSet<string> _absent = [];

    /// <summary>正弹着菜单的那位同学（点名单里的名字 / 板书上的名字）。</summary>
    private RoundPick? _menuPick;

    // ── 点名公平性：记下每个人被抽到过几次、最近一次是什么时候 ──
    // 纯随机会出现「有人连着几天被抽到，有人一次都没有」，学生一眼就看出来了；
    // 这里先抽「被抽次数最少」的那一档，同档里避开今天已经抽过的、再按上次时间排，长期每人次数几乎相同。

    private sealed class PickStat
    {
        public int Count { get; set; }
        public string Last { get; set; } = "";
    }

    private static readonly object PickGate = new();
    private static Dictionary<string, Dictionary<string, PickStat>>? _pickHistory;

    private static string PickHistoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nova", "classroom-pick-history.json");

    private static Dictionary<string, Dictionary<string, PickStat>> PickHistory()
    {
        lock (PickGate)
        {
            if (_pickHistory is not null) return _pickHistory;
            _pickHistory = new Dictionary<string, Dictionary<string, PickStat>>(StringComparer.Ordinal);
            try
            {
                if (File.Exists(PickHistoryPath))
                {
                    var map = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, PickStat>>>(
                        File.ReadAllText(PickHistoryPath));
                    if (map is not null)
                        foreach (var kv in map) _pickHistory[kv.Key] = kv.Value;
                }
            }
            catch { /* 历史坏了就当没有，最多重新开始均衡 */ }
            return _pickHistory;
        }
    }

    private static void SavePickHistory()
    {
        lock (PickGate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PickHistoryPath)!);
                File.WriteAllText(PickHistoryPath, JsonSerializer.Serialize(_pickHistory));
            }
            catch { /* 写不了不影响上课 */ }
        }
    }

    /// <summary>记谁都被抽过：按学号存（没学号就用姓名），姓名改了也不丢历史。</summary>
    private string PickKey(string name)
    {
        var (no, real) = StudentInfo(name);
        return no.Length > 0 ? no : real;
    }

    private void RecordPick(string name)
    {
        var cls = _poolClass?.Id ?? "";
        if (cls.Length == 0 || name.Length == 0) return;
        lock (PickGate)
        {
            var h = PickHistory();
            if (!h.TryGetValue(cls, out var map))
                h[cls] = map = new Dictionary<string, PickStat>(StringComparer.Ordinal);
            var key = PickKey(name);
            if (!map.TryGetValue(key, out var st)) map[key] = st = new PickStat();
            st.Count++;
            st.Last = DateTime.Now.ToString("s");
        }
        SavePickHistory();
    }

    /// <summary>
    /// 公平挑一个：次数最少的一档里随机；这一档里优先「今天还没被抽到」和「上次被抽得最早」的。
    /// 这样一轮里没人会被漏下，也不会出现连着几天都是同一个人。
    /// </summary>
    private int FairIndex(List<string> pool)
    {
        if (pool.Count <= 1) return 0;
        var cls = _poolClass?.Id ?? "";
        Dictionary<string, PickStat>? map = null;
        lock (PickGate)
        {
            if (cls.Length > 0) PickHistory().TryGetValue(cls, out map);
        }
        var today = DateTime.Today;

        int CountOf(string n) => map is not null && map.TryGetValue(PickKey(n), out var st) ? st.Count : 0;
        DateTime LastOf(string n) => map is not null && map.TryGetValue(PickKey(n), out var st)
                                     && DateTime.TryParse(st.Last, out var t) ? t : DateTime.MinValue;

        var min = pool.Min(CountOf);
        var tier = pool.Where(n => CountOf(n) == min).ToList();
        var fresh = tier.Where(n => LastOf(n) < today).ToList();
        if (fresh.Count > 0) tier = fresh;
        var oldest = tier.Min(LastOf);
        var sameAge = tier.Where(n => LastOf(n) == oldest).ToList();
        return pool.IndexOf(sameAge[_rng.Next(sameAge.Count)]);
    }

    /// <summary>本轮名单变了：播放器据此把姓名显示到板书上。</summary>
    public static event Action<RoundStudent[]>? RoundChanged;
    public static RoundStudent[] CurrentRound { get; private set; } = [];

    private bool _mini;
    private Rect _restoreRect;
    private bool _restoreTopmost;

    private bool _rolling;
    private int _rollStep;
    private string? _finalPick;
    private bool _soundOn = true;

    public ClassroomToolsWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        _current = this;

        SmallExamStore.LoadClasses();
        ClassBox.ItemsSource = SmallExamStore.Classes;
        GroupList.ItemsSource = _groups;
        RoundList.ItemsSource = _round;
        foreach (var name in DefaultGroupNames())
            _groups.Add(new GroupScore { Name = name });

        _timer.Tick += Timer_Tick;
        _rollTimer.Tick += RollTimer_Tick;
        Closed += (_, _) =>
        {
            _timer.Stop();
            _rollTimer.Stop();
            if (ReferenceEquals(_current, this)) _current = null;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.M && Keyboard.Modifiers == ModifierKeys.Alt)
            {
                ToggleMini(!_mini);
                e.Handled = true;
            }
        };
        UpdateClock();
        RefreshTally();
        _ = ClassroomObservationStore.UploadPendingAsync();   // 上次没传上去的记录，开机补传
    }

    /// <summary>默认小组数：多数学校按 7 组编排座位与计分。</summary>
    private const int DefaultGroupCount = 7;

    private static string[] DefaultGroupNames()
    {
        var chinese = new[] { "一", "二", "三", "四", "五", "六", "七", "八", "九", "十" };
        var names = new string[DefaultGroupCount];
        for (var i = 0; i < DefaultGroupCount; i++)
            names[i] = "第" + (i < chinese.Length ? chinese[i] : (i + 1).ToString()) + "组";
        return names;
    }

    /// <summary>打开课堂工具；已经开着（含缩成迷你条）就唤回到前台，避免开出一堆重复窗口。</summary>
    public static ClassroomToolsWindow ShowOrActivate(Window owner)
    {
        if (_current is { } existing)
        {
            existing.BringToFront();
            return existing;
        }
        var window = new ClassroomToolsWindow(owner);
        window.Show();
        return window;
    }

    private void BringToFront()
    {
        if (_mini) ToggleMini(false);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        // 被别的置顶窗口压住时，借 Topmost 闪一下把窗口提到最前
        if (!Topmost)
        {
            Topmost = true;
            Topmost = false;
        }
        Focus();
    }

    // ==================== 迷你条 ====================

    private void MiniButton_Click(object sender, RoutedEventArgs e) => ToggleMini(true);

    private void ExpandButton_Click(object sender, RoutedEventArgs e) => ToggleMini(false);

    private void ToggleMini(bool mini)
    {
        if (_mini == mini) return;
        _mini = mini;

        if (mini)
        {
            _restoreRect = WindowState == WindowState.Normal
                ? new Rect(Left, Top, ActualWidth, ActualHeight)
                : RestoreBounds;   // 双击标题栏被最大化时，按恢复尺寸还原
            _restoreTopmost = Topmost;
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;

            // 迷你条不要标题栏：整条只有 76 高，贴在屏幕顶部正中，不压正文
            TitleBarRow.Visibility = Visibility.Collapsed;
            RootGrid.RowDefinitions[0].Height = new GridLength(0);
            Chrome.CaptionHeight = 0;   // 整条都能点，不被当成拖动标题栏
            MainPanel.Visibility = Visibility.Collapsed;
            MiniPanel.Visibility = Visibility.Visible;

            MinWidth = 0;
            MinHeight = 0;
            Width = MiniWidth;
            Height = MiniHeight;
            var area = SystemParameters.WorkArea;
            Left = Math.Max(area.Left + 8, area.Left + (area.Width - MiniWidth) / 2);
            Top = area.Top + 6;
            Topmost = true;   // 切到课件、网页、批改图时仍浮在最上面
            UpdateClock();
            return;
        }

        Topmost = _restoreTopmost;
        MinWidth = 980;
        MinHeight = 560;
        MiniPanel.Visibility = Visibility.Collapsed;
        MainPanel.Visibility = Visibility.Visible;
        TitleBarRow.Visibility = Visibility.Visible;
        RootGrid.RowDefinitions[0].Height = new GridLength(40);
        Chrome.CaptionHeight = 40;
        SubtitleText.Visibility = Visibility.Visible;
        MiniButton.Visibility = Visibility.Visible;
        ExpandButton.Visibility = Visibility.Collapsed;
        if (_restoreRect.Width >= MinWidth && _restoreRect.Height >= MinHeight)
        {
            Width = _restoreRect.Width;
            Height = _restoreRect.Height;
            Left = _restoreRect.Left;
            Top = _restoreRect.Top;
        }
        Activate();
    }


    // ==================== 计时 ====================

    private void PresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out var minutes)) return;
        _timer.Stop();
        _running = false;
        _total = TimeSpan.FromMinutes(minutes);
        _remaining = _total;
        StartPauseButton.Content = "开始";
        ClockHint.Text = $"{minutes} 分钟";
        SetClockAlert(false);
        UpdateClock();
    }

    private void StartPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            _remaining = _deadline - DateTime.Now;
            if (_remaining < TimeSpan.Zero) _remaining = TimeSpan.Zero;
            _timer.Stop();
            _running = false;
            StartPauseButton.Content = "继续";
            ClockHint.Text = "已暂停";
            UpdateClock();
            return;
        }

        if (_remaining <= TimeSpan.Zero) _remaining = _total;
        _deadline = DateTime.Now + _remaining;
        _timer.Start();
        _running = true;
        StartPauseButton.Content = "暂停";
        ClockHint.Text = "计时中…";
        SetClockAlert(false);
    }

    private void ResetClockButton_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        _running = false;
        _remaining = _total;
        StartPauseButton.Content = "开始";
        ClockHint.Text = "已重置";
        SetClockAlert(false);
        UpdateClock();
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        var left = _deadline - DateTime.Now;
        if (left <= TimeSpan.Zero)
        {
            left = TimeSpan.Zero;
            _timer.Stop();
            _running = false;
            StartPauseButton.Content = "开始";
            ClockHint.Text = "时间到";
            SetClockAlert(true);
            SystemSounds.Exclamation.Play();
        }
        _remaining = left;
        UpdateClock();
    }

    private void UpdateClock()
    {
        var seconds = Math.Max(0, (int)Math.Ceiling(_remaining.TotalSeconds));
        var text = $"{seconds / 60:00}:{seconds % 60:00}";
        ClockText.Text = text;
        MiniClockText.Text = text;
        // 迷你条上的计时按钮：图标跟着「计时中 / 停着」走（▶ / ⏸）
        MiniClockButton.Content = _running ? "\uE769" : "\uE768";
        ClockBar.Value = _total.TotalSeconds <= 0
            ? 0
            : Math.Clamp(_remaining.TotalSeconds / _total.TotalSeconds, 0, 1);
    }

    /// <summary>迷你条上的计时按钮：与完整面板的开始/暂停是同一个动作，缩着也能掐时间。</summary>
    private void MiniClockButton_Click(object sender, RoutedEventArgs e) => StartPauseButton_Click(sender, e);

    private static readonly SolidColorBrush AlertBrush = new(Color.FromRgb(0xEF, 0x44, 0x44));

    /// <summary>完整窗口和迷你条的时间颜色要一致（时间到变红）。</summary>
    private void SetClockAlert(bool alert)
    {
        if (alert)
        {
            ClockText.Foreground = AlertBrush;
            MiniClockText.Foreground = AlertBrush;
            return;
        }
        ClockText.SetResourceReference(TextBlock.ForegroundProperty, "Theme.TextPrimary");
        MiniClockText.SetResourceReference(TextBlock.ForegroundProperty, "Theme.TextPrimary");
    }

    // ==================== 随机点名 ====================

    private void ClassBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _absent.Clear();   // 换班级 = 新的一轮，请假名单重来
        BuildPool();
    }

    private void BuildPool()
    {
        StopRoll();
        _pool.Clear();
        _poolClass = ClassBox.SelectedItem as ClassRoster;
        _allNames = StudentNames(_poolClass);
        _pool.AddRange(_allNames.Where(n => !_absent.Contains(n)));   // 请假的同学不再进抽签池
        Shuffle(_pool);
        _round.Clear();          // 换班 / 重置本轮：上台名单一起清空，板书上的姓名跟着撤掉
        _finalPick = null;
        NameText.Text = "—";
        MiniNameText.Text = "—";
        SetPickHint(_pool.Count > 0 ? $"本轮 {_pool.Count} 人" : "这个班还没有学生");
        SetFeedbackEnabled(false);
        NotifyRound();
        RefreshTally();
    }

    private static List<string> StudentNames(ClassRoster? roster) =>
        roster?.Students
            .Select(s => s.Name.Trim().Length > 0 ? s.Name.Trim() : s.No.Trim())
            .Where(n => n.Length > 0)
            .ToList() ?? [];

    private static void Shuffle(List<string> list)
    {
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    private void SetPickHint(string text)
    {
        PickHint.Text = text;
    }

    // ==================== 本轮上台名单（依次板书 · 依次评价） ====================

    /// <summary>把刚抽到的同学追加到本轮名单，并选中他（板书上的 解k 就是这个顺序）。</summary>
    private void AddRoundPick(string name)
    {
        var exist = _round.FirstOrDefault(r => r.Name == name);
        if (exist is not null) { SelectPick(exist); return; }
        var (no, real) = StudentInfo(name);
        var pick = new RoundPick { Name = real, No = no, Slot = _round.Count + 1 };
        _round.Add(pick);
        SelectPick(pick);
        NotifyRound();
    }

    /// <summary>按姓名找学号（花名册里没有就用姓名顶上）。</summary>
    private (string No, string Name) StudentInfo(string name)
    {
        var s = _poolClass?.Students.FirstOrDefault(x =>
        {
            var n = string.IsNullOrWhiteSpace(x.Name) ? x.No : x.Name;
            return string.Equals((n ?? "").Trim(), name, StringComparison.Ordinal);
        });
        return ((s?.No ?? "").Trim(), string.IsNullOrWhiteSpace(s?.Name) ? name : s!.Name.Trim());
    }

    /// <summary>切换评价对象：谁被选中，「表扬 / 待改进 / 违纪」就记在谁头上。</summary>
    private void SelectPick(RoundPick? pick)
    {
        foreach (var r in _round) r.IsSelected = ReferenceEquals(r, pick);
        _finalPick = pick?.Name;
        NameText.Text = pick?.Name ?? "—";
        MiniNameText.Text = NameText.Text;
        SetFeedbackEnabled(pick is not null);
    }

    /// <summary>点名单里的名字：选中他，并在名字下面弹出评价 / 请假 / 换人。</summary>
    private void RoundChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RoundPick pick } btn) return;
        SelectPick(pick);
        _menuPick = pick;
        ChipMenu.PlacementTarget = btn;
        ChipMenu.IsOpen = true;
    }

    private void ChipMenu_Click(object sender, RoutedEventArgs e)
    {
        var action = (sender as Button)?.Tag as string ?? "";
        ChipMenu.IsOpen = false;
        if (_menuPick is null) return;
        ActOnSlotCore(_menuPick.Slot, action);
        _menuPick = null;
    }

    private void NotifyRound()
    {
        CurrentRound = _round.OrderBy(r => r.Slot)
            .Select(r => new RoundStudent { No = r.No, Name = r.Name })
            .ToArray();
        try { RoundChanged?.Invoke(CurrentRound); } catch { }
        var leave = _absent.Count > 0 ? " · 请假 " + _absent.Count : "";
        RoundHint.Text = _round.Count == 0
            ? "抽到的同学会排在这里，写完一个评一个" + leave
            : $"本轮 {_round.Count} 人 · 点名字切换评价对象" + leave;
    }

    /// <summary>板书上点了同学的名字：表扬 / 待改进 / 违纪 / 请假 / 换人。</summary>
    public static void ActOnSlot(int slot, string action)
    {
        _current?.ActOnSlotCore(slot, action);
    }

    private void ActOnSlotCore(int slot, string action)
    {
        var pick = _round.FirstOrDefault(r => r.Slot == slot);
        if (pick is null) return;
        SelectPick(pick);
        switch (action)
        {
            case "praise": ShowTagPicker("praise"); break;
            case "improve": ShowTagPicker("improve"); break;
            case "violation": ShowTagPicker("violation"); break;
            case "absent": AbsentSelected(); break;
            case "swap": SwapSelected(); break;
        }
    }

    /// <summary>抽到的同学请假了：从本轮名单移除、后面不再抽到，板书上的「解k」顺延一位。</summary>
    private void AbsentButton_Click(object sender, RoutedEventArgs e) => AbsentSelected();

    private void AbsentSelected()
    {
        var pick = _round.FirstOrDefault(r => r.IsSelected);
        if (pick is null) return;
        _absent.Add(pick.Name);
        _pool.Remove(pick.Name);
        _round.Remove(pick);
        for (var k = 0; k < _round.Count; k++) _round[k].Slot = k + 1;   // 编号顺延，解k 才不会错位
        SelectPick(_round.FirstOrDefault(r => r.MarkText.Length == 0) ?? _round.LastOrDefault());
        NotifyRound();
        SetPickHint($"{pick.Name} 记为请假 · 后面不会再抽到（重置本轮恢复）");
    }

    /// <summary>换人：把这一位换成本轮还没上台的另一位同学，位置（解k）不变。</summary>
    private void SwapSelected()
    {
        var pick = _round.FirstOrDefault(r => r.IsSelected);
        if (pick is null) return;
        var used = new HashSet<string>(_round.Select(r => r.Name), StringComparer.Ordinal);
        var candidates = StudentNames(_poolClass)
            .Where(n => !_absent.Contains(n) && !used.Contains(n)).ToList();
        if (candidates.Count == 0) { SetPickHint("全班都在这轮名单里了（重置本轮重新抽）"); return; }
        var name = candidates[_rng.Next(candidates.Count)];
        RecordPick(name);
        var slot = pick.Slot;
        var mark = pick.MarkText;
        var (no, real) = StudentInfo(name);
        _pool.Remove(name);                                  // 换上来的人不会再被抽到
        _pool.Remove(pick.Name);
        _pool.Add(pick.Name);                                // 被换下的回抽签池，后面还可能被抽到
        _round.Remove(pick);
        var np = new RoundPick { Name = real, No = no, Slot = slot, MarkText = mark };
        _round.Insert(Math.Min(slot - 1, _round.Count), np);
        for (var k = 0; k < _round.Count; k++) _round[k].Slot = k + 1;
        SelectPick(np);
        NotifyRound();
        SetPickHint($"{pick.Name} → {real}（点名字还能再换）");
    }

    private void PickButton_Click(object sender, RoutedEventArgs e)
    {
        if (_rolling) return;

        // 迷你条上没有班级下拉框：还没选班就默认用第一个班，方便随手点一个
        if (_poolClass is null && ClassBox.Items.Count > 0) ClassBox.SelectedIndex = 0;

        if (_poolClass is null)
        {
            SetPickHint("请先在班级名单里添加班级和学生");
            return;
        }

        if (_pool.Count == 0)
        {
            var students = StudentNames(_poolClass).Where(n => !_absent.Contains(n)).ToList();
            if (students.Count == 0)
            {
                SetPickHint(_absent.Count > 0 ? "这个班本轮都请假了（重置本轮恢复）" : "这个班还没有学生");
                return;
            }
            _pool.AddRange(students);
            Shuffle(_pool);
        }

        var index = FairIndex(_pool);   // 公平抽签：长期每人被抽到的次数几乎相同
        _finalPick = _pool[index];
        _pool.RemoveAt(index);
        StartRoll();
    }

    /// <summary>点名先滚一段再减速停下：有过程、有悬念，落定后响一声提示音。</summary>
    private void StartRoll()
    {
        _rolling = true;
        _rollStep = 0;
        PickButton.IsEnabled = false;
        MiniPickButton.IsEnabled = false;
        SetPickHint("正在抽…");
        _rollTimer.Interval = TimeSpan.FromMilliseconds(45);
        _rollTimer.Start();
    }

    private void RollTimer_Tick(object? sender, EventArgs e)
    {
        _rollStep++;
        var name = _allNames.Count > 0 ? _allNames[_rng.Next(_allNames.Count)] : (_finalPick ?? "—");
        NameText.Text = name;
        MiniNameText.Text = name;
        if (_soundOn) TickSound.Play();

        // 前 8 步快速滚动，之后逐步放慢，最后停在中签的人
        _rollTimer.Interval = _rollStep switch
        {
            < 9 => TimeSpan.FromMilliseconds(45),
            9 => TimeSpan.FromMilliseconds(90),
            10 => TimeSpan.FromMilliseconds(140),
            11 => TimeSpan.FromMilliseconds(200),
            12 => TimeSpan.FromMilliseconds(280),
            _ => TimeSpan.FromMilliseconds(340),
        };
        if (_rollStep >= 13) FinishRoll();
    }

    private void FinishRoll()
    {
        _rollTimer.Stop();
        _rolling = false;
        PickButton.IsEnabled = true;
        MiniPickButton.IsEnabled = true;
        NameText.Text = _finalPick ?? "—";
        MiniNameText.Text = NameText.Text;
        SetPickHint($"本轮还剩 {_pool.Count} 人");
        if (_finalPick is { Length: > 0 }) { AddRoundPick(_finalPick); RecordPick(_finalPick); }   // 进本轮名单，等着评价
        else SetFeedbackEnabled(false);
        if (_soundOn) LandSound.Play();
    }

    // ==================== 课堂反馈：表扬 / 待改进 / 违纪 ====================

    private void SetFeedbackEnabled(bool on)
    {
        PraiseButton.IsEnabled = on;
        ImproveButton.IsEnabled = on;
        ViolationButton.IsEnabled = on;
        AbsentButton.IsEnabled = on;
        // 迷你条上的三个按钮同步可用性：抽到人就能直接记，不必展开
        MiniPraiseButton.IsEnabled = on;
        MiniImproveButton.IsEnabled = on;
        MiniViolationButton.IsEnabled = on;
    }

    /// <summary>没被抽到的学生：打开点名册窗口，选人 → 选类型 → 点标签即记录。</summary>
    private void PickStudentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_poolClass is null && ClassBox.Items.Count > 0) ClassBox.SelectedIndex = 0;
        var win = new ClassroomStudentPickWindow(this, _poolClass) { Owner = this, Topmost = Topmost };
        win.ShowDialog();
        if (win.RecordedCount > 0) RefreshTally();
    }

    private void PraiseButton_Click(object sender, RoutedEventArgs e) => ShowTagPicker("praise");

    private void ImproveButton_Click(object sender, RoutedEventArgs e) => ShowTagPicker("improve");

    /// <summary>违纪要选一个具体标签：家长端看到的是"上课说话"，不是笼统的"表现不好"。</summary>
    private void ViolationButton_Click(object sender, RoutedEventArgs e) => ShowTagPicker("violation");

    /// <summary>
    /// 用大按钮面板选标签：普通下拉菜单在一体机上既难点，又容易被窗口边缘压掉半截。
    /// </summary>
    private void ShowTagPicker(string kind)
    {
        if (_finalPick is not { Length: > 0 }) return;
        // 迷你条是置顶的（全屏课件也是置顶窗口），弹窗跟着置顶才不会被课件压住
        var win = new ClassroomTagPickerWindow(this, _finalPick, kind) { Topmost = Topmost };
        if (win.ShowDialog() == true && win.TagKey.Length > 0) Record(win.Kind, win.TagKey);
    }

    private void Record(string kind, string tag, string note = "")
    {
        if (_poolClass is null || _finalPick is not { Length: > 0 }) return;
        var picked = _finalPick;
        var student = _poolClass.Students.FirstOrDefault(s =>
            (s.Name.Trim().Length > 0 ? s.Name.Trim() : s.No.Trim()) == picked);

        ClassroomObservationStore.Add(new ClassroomObservation
        {
            At = DateTime.Now,
            ClassId = _poolClass.Id,
            ClassName = _poolClass.Name,
            StudentNo = student?.No.Trim() ?? "",
            StudentName = student?.Name.Trim() ?? picked,
            Kind = kind,
            Tag = tag,
            Note = note,
        });
        RefreshTally();
        // 评完自动跳到下一个还没评的同学：老师连着点「表扬」就能一口气评完
        var pick = _round.FirstOrDefault(r => r.Name == picked);
        if (pick is not null)
        {
            pick.MarkText = kind switch
            {
                "praise" => "👍",
                "improve" => "💡",
                "violation" => "⚠",
                _ => "",
            };
            var next = _round.FirstOrDefault(r => r.MarkText.Length == 0);
            if (next is not null) SelectPick(next);
        }
        // 登录后自动同步到云端；没网/没登录时静默失败，记录留在本地
        _ = ClassroomObservationStore.UploadPendingAsync();
    }

    private string CurrentClassId => _poolClass?.Id ?? "";

    private void RefreshTally()
    {
        var today = DateTime.Today;
        var (tp, ti, tv) = ClassroomObservationStore.Counts(today, today.AddDays(1), CurrentClassId);
        var week = ClassroomObservationStore.ThisWeek();
        var (wp, wi, wv) = ClassroomObservationStore.Counts(week.From, week.To, CurrentClassId);
        TallyHint.Text = tp + ti + tv == 0
            ? "今日：还没有记录"
            : $"今日 表扬 {tp} · 待改进 {ti} · 违纪 {tv}　｜　本周 {wp}/{wi}/{wv}";
    }

    private void WeeklySummaryButton_Click(object sender, RoutedEventArgs e)
    {
        new ClassroomObservationWindow(this, CurrentClassId, _poolClass?.Name ?? "").ShowDialog();
        RefreshTally();
    }

    private void BoardButton_Click(object sender, RoutedEventArgs e)
    {
        new ClassroomBoardWindow(this, CurrentClassId, _poolClass?.Name ?? "").ShowDialog();
    }

    private void StopRoll()
    {
        if (!_rolling) return;
        _rollTimer.Stop();
        _rolling = false;
        PickButton.IsEnabled = true;
        MiniPickButton.IsEnabled = true;
    }

    private void ResetPickButton_Click(object sender, RoutedEventArgs e)
    {
        _absent.Clear();   // 重置本轮：请假名单也一起恢复
        BuildPool();
    }

    private void SoundButton_Click(object sender, RoutedEventArgs e)
    {
        _soundOn = !_soundOn;
        SoundButton.Content = _soundOn ? "\uE767" : "\uE74F";
        SoundButton.ToolTip = _soundOn ? "点名音效：开" : "点名音效：关";
    }

    // ==================== 小组计分 ====================

    private void PlusButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: GroupScore group }) group.Score++;
    }

    private void MinusButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: GroupScore group } && group.Score > 0) group.Score--;
    }

    private void AddGroupButton_Click(object sender, RoutedEventArgs e)
    {
        var name = NewGroupBox.Text.Trim();
        if (name.Length == 0) name = $"第{_groups.Count + 1}组";
        if (_groups.Any(g => g.Name == name))
        {
            NewGroupBox.Text = "";
            return;
        }
        _groups.Add(new GroupScore { Name = name });
        NewGroupBox.Text = "";
    }

    private void ResetScoresButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var group in _groups) group.Score = 0;
    }

    // ==================== 音效 ====================

    /// <summary>滚动时的「嗒」声：短促高音、音量很轻，不盖过老师讲话。</summary>
    private static readonly SoundPlayer TickSound = CreateTone([(1500, 22, 0.16)]);

    /// <summary>落定的提示音：上行三个音，全班都能听清「就是 TA」。</summary>
    private static readonly SoundPlayer LandSound = CreateTone([(784, 90, 0.45), (988, 90, 0.45), (1319, 220, 0.55)]);

    /// <summary>现场合成 PCM，不依赖任何音频文件，避免安装包体积和丢失资源。</summary>
    private static SoundPlayer CreateTone((int Hz, int Ms, double Volume)[] notes)
    {
        const int rate = 22050;
        var samples = new List<short>();
        foreach (var (hz, ms, volume) in notes)
        {
            var count = rate * ms / 1000;
            for (var i = 0; i < count; i++)
            {
                var t = (double)i / rate;
                var fadeIn = Math.Min(1.0, i / (rate * 0.005));
                var fadeOut = Math.Min(1.0, (count - i) / (rate * 0.02));
                var v = Math.Sin(2 * Math.PI * hz * t) * volume * fadeIn * fadeOut;
                samples.Add((short)(v * short.MaxValue));
            }
        }

        var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream, Encoding.ASCII, true))
        {
            var bytes = samples.Count * 2;
            w.Write("RIFF"u8);
            w.Write(36 + bytes);
            w.Write("WAVE"u8);
            w.Write("fmt "u8);
            w.Write(16);
            w.Write((short)1);
            w.Write((short)1);
            w.Write(rate);
            w.Write(rate * 2);
            w.Write((short)2);
            w.Write((short)16);
            w.Write("data"u8);
            w.Write(bytes);
            foreach (var s in samples) w.Write(s);
        }
        stream.Position = 0;
        return new SoundPlayer(stream);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
