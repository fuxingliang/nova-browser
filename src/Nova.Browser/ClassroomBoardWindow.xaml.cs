using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Nova.Browser;

/// <summary>
/// 课堂表现榜单：一节课结束给全班看，分「加分榜」和「扣分榜」，各支持日 / 周 / 月。
/// 加分榜按表扬次数排名，前三名上领奖台；扣分榜按违纪次数排名，只做老师的课堂情况表，不设领奖台。
/// 名次表里每行都能展开，看到每一次的标签和时间。
/// </summary>
public partial class ClassroomBoardWindow : Window
{
    public sealed class DetailLine
    {
        public string Time { get; init; } = "";
        public string Tag { get; init; } = "";
        public string Note { get; init; } = "";
    }

    public sealed class Row : INotifyPropertyChanged
    {
        public string Rank { get; init; } = "";
        public string Display { get; init; } = "";
        /// <summary>标签汇总，例如「回答到位×2 · 板演规范×1」。</summary>
        public string Summary { get; init; } = "";
        public string ScoreText { get; init; } = "";
        public double Bar { get; init; }
        public string Tip { get; init; } = "";
        public Brush Accent { get; init; } = Brushes.Gray;
        public IReadOnlyList<DetailLine> Details { get; init; } = Array.Empty<DetailLine>();

        private bool _expanded;
        public bool IsExpanded
        {
            get => _expanded;
            set
            {
                if (_expanded == value) return;
                _expanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class Entry
    {
        public string Name { get; init; } = "";
        public string No { get; init; } = "";
        public int Praise { get; set; }
        public int Improve { get; set; }
        public int Violation { get; set; }
        public List<ClassroomObservation> Items { get; } = [];
        public string Display => Name.Length > 0 ? (No.Length > 0 ? $"{No}　{Name}" : Name) : No;
    }

    private static readonly Color Gold = Color.FromRgb(0xF2, 0xB0, 0x1E);
    private static readonly Color Silver = Color.FromRgb(0x9A, 0xA7, 0xB4);
    private static readonly Color Bronze = Color.FromRgb(0xC7, 0x7B, 0x4A);

    private readonly string _classId;
    private readonly string _className;
    private string _range = "today";
    /// <summary>plus = 加分榜（表扬），minus = 扣分榜（违纪）。</summary>
    private string _mode = "plus";

    public ClassroomBoardWindow(Window? owner, string classId = "", string className = "")
    {
        InitializeComponent();
        if (owner is not null)
        {
            Owner = owner;
            if (owner.Topmost) Topmost = true;
        }
        _classId = classId;
        _className = className;
        Loaded += (_, _) =>
        {
            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260));
            Root.BeginAnimation(OpacityProperty, fade);
        };
        Reload();
    }

    private void Reload()
    {
        var (from, to, label) = RangeWindow();
        var records = ClassroomObservationStore.Load(from, to)
            .Where(r => _classId.Length == 0 || r.ClassId.Length == 0 || r.ClassId == _classId)
            .ToList();

        var map = new Dictionary<string, Entry>();
        foreach (var r in records)
        {
            var key = r.StudentNo.Length > 0 ? r.StudentNo : r.StudentName;
            if (key.Length == 0) continue;
            if (!map.TryGetValue(key, out var e))
            {
                e = new Entry { Name = r.StudentName, No = r.StudentNo };
                map[key] = e;
            }
            e.Items.Add(r);
            switch (r.Kind)
            {
                case "violation": e.Violation++; break;
                case "improve": e.Improve++; break;
                default: e.Praise++; break;
            }
        }

        var minus = _mode == "minus";
        var kind = minus ? "violation" : "praise";
        var ranked = minus
            ? map.Values
                .Where(e => e.Violation > 0)
                .OrderByDescending(e => e.Violation)
                .ThenByDescending(e => e.Improve)
                .ThenBy(e => e.Name, StringComparer.Ordinal)
                .ToList()
            : map.Values
                .Where(e => e.Praise > 0)
                .OrderByDescending(e => e.Praise)
                .ThenByDescending(e => e.Improve == 0 ? 1 : 0)
                .ThenBy(e => e.Name, StringComparer.Ordinal)
                .ToList();

        var heading = minus ? "课堂扣分榜" : "课堂加分榜";
        TitleText.Text = _className.Length > 0 ? _className + " · " + heading : heading;
        SubtitleText.Text = minus
            ? label + " · 按违纪次数排序 · 供老师掌握课堂情况"
            : label + " · 按表扬次数排序 · 多夸就上榜";

        var accent = (Brush)FindResource(minus ? "Theme.Danger" : "Theme.AccentStrong");
        PodiumHost.Children.Clear();

        if (ranked.Count == 0)
        {
            RankList.ItemsSource = null;
            PodiumHost.Children.Add(new TextBlock
            {
                Text = minus ? "这段时间没有违纪记录，很好！" : "还没有表扬记录，先点几个学生试试吧～",
                FontSize = 18,
                Margin = new Thickness(0, 50, 0, 40),
                Foreground = (Brush)FindResource("Theme.TextMuted"),
            });
            FooterText.Text = $"{label}：暂无记录";
            UpdateTabs();
            return;
        }

        var max = Math.Max(1, minus ? ranked[0].Violation : ranked[0].Praise);
        var rows = new ObservableCollection<Row>();

        // 扣分榜不设领奖台：这是给老师看的情况表，不是给学生喝倒彩的舞台
        if (!minus) PaintPodium(ranked.Take(3).ToList());

        for (var i = 0; i < ranked.Count; i++)
        {
            var e = ranked[i];
            var mine = e.Items.Where(r => r.Kind == kind).OrderByDescending(r => r.At).ToList();
            var count = minus ? e.Violation : e.Praise;
            rows.Add(new Row
            {
                Rank = (i + 1).ToString(),
                Display = e.Display,
                Summary = TagSummary(mine, kind),
                ScoreText = count + " 次",
                Bar = count * 100.0 / max,
                Accent = accent,
                Tip = $"表扬 {e.Praise} · 待改进 {e.Improve} · 违纪 {e.Violation}　（点一下看每次明细）",
                Details = mine.Select(r => new DetailLine
                {
                    Time = r.At.ToString(label == "今日" ? "HH:mm" : "MM-dd HH:mm"),
                    Tag = r.Tag.Length == 0 ? "未分类" : ObservationTags.Label(kind, r.Tag),
                    Note = r.Note,
                }).ToList(),
            });
        }
        RankList.ItemsSource = rows;

        var praise = records.Count(r => r.Kind == "praise");
        var improve = records.Count(r => r.Kind == "improve");
        var violate = records.Count(r => r.Kind == "violation");
        FooterText.Text = minus
            ? $"{label}：{ranked.Count} 人有违纪 · 共 {violate} 次 · 待改进 {improve} 次　（点名字展开每次明细）"
            : $"{label}：{ranked.Count} 人上榜 · 表扬 {praise} 次 · 待改进 {improve} 次　（点名字展开每次明细）";
        UpdateTabs();
    }

    /// <summary>把某类记录按标签归类，例如「回答到位×2 · 板演规范×1」。</summary>
    private static string TagSummary(IEnumerable<ClassroomObservation> items, string kind)
    {
        var parts = items
            .GroupBy(r => r.Tag.Length == 0 ? "" : ObservationTags.Label(kind, r.Tag))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key.Length == 0 ? "未分类" : g.Key) + "×" + g.Count());
        return string.Join(" · ", parts);
    }

    /// <summary>当前档位的按钮高亮，点击生效才看得见。</summary>
    private void UpdateTabs()
    {
        var active = new SolidColorBrush(Colors.White);
        var idle = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        var activeText = new SolidColorBrush(Color.FromRgb(0x1F, 0x4E, 0x79));
        foreach (var (btn, on) in new[]
                 {
                     (PlusTab, _mode == "plus"), (MinusTab, _mode == "minus"),
                     (TodayTab, _range == "today"), (WeekTab, _range == "week"), (MonthTab, _range == "month"),
                 })
        {
            btn.Background = on ? active : idle;
            btn.Foreground = on ? activeText : Brushes.White;
            btn.FontWeight = on ? FontWeights.Bold : FontWeights.Normal;
        }
    }

    private void PaintPodium(List<Entry> top)
    {
        // 领奖台顺序：第二名、第一名、第三名
        foreach (var index in new[] { 1, 0, 2 })
        {
            if (index >= top.Count) continue;
            PodiumHost.Children.Add(BuildPodiumCell(top[index], index + 1));
        }
    }

    private FrameworkElement BuildPodiumCell(Entry entry, int rank)
    {
        var color = rank switch { 1 => Gold, 2 => Silver, _ => Bronze };
        var avatarSize = rank == 1 ? 76 : 64;
        var pedestal = rank switch { 1 => 168.0, 2 => 132.0, _ => 108.0 };
        var cellWidth = rank == 1 ? 240.0 : 210.0;

        var cell = new StackPanel
        {
            Width = cellWidth,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(10, 0, 10, 0),
            Opacity = 0,
        };

        var avatar = new Border
        {
            Width = avatarSize,
            Height = avatarSize,
            CornerRadius = new CornerRadius(avatarSize / 2),
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = new LinearGradientBrush(Lighten(color, 40), color, 90),
            BorderBrush = new SolidColorBrush(color),
            BorderThickness = new Thickness(3),
            Child = new TextBlock
            {
                Text = FirstChar(entry.Name),
                FontSize = rank == 1 ? 34 : 28,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        cell.Children.Add(avatar);

        cell.Children.Add(new TextBlock
        {
            Text = entry.Name.Length > 0 ? entry.Name : entry.No,
            FontSize = rank == 1 ? 20 : 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Theme.TextPrimary"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 2),
            MaxWidth = cellWidth - 20,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        cell.Children.Add(new TextBlock
        {
            Text = entry.Praise + " 次",
            FontSize = 17,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(color),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 2),
        });
        cell.Children.Add(new TextBlock
        {
            Text = TagSummary(entry.Items.Where(r => r.Kind == "praise"), "praise"),
            FontSize = 13,
            Foreground = (Brush)FindResource("Theme.TextMuted"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10),
            MaxWidth = cellWidth - 24,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });

        var stand = new Border
        {
            Height = pedestal,
            CornerRadius = new CornerRadius(10, 10, 0, 0),
            Background = new LinearGradientBrush(color, Color.FromArgb(0x55, color.R, color.G, color.B), 90),
            Child = new TextBlock
            {
                Text = rank.ToString(),
                FontSize = rank == 1 ? 52 : 40,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 12, 0, 0),
            },
        };
        cell.Children.Add(stand);

        // 逐个弹入：轻微上移 + 淡入
        var transform = new TranslateTransform(0, 18);
        cell.RenderTransform = transform;
        var delay = TimeSpan.FromMilliseconds(rank == 1 ? 80 : 160);
        var duration = TimeSpan.FromMilliseconds(320);
        cell.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { BeginTime = delay });
        transform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(18, 0, duration) { BeginTime = delay, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        return cell;
    }

    private static string FirstChar(string name)
    {
        var s = name.Trim();
        return s.Length == 0 ? "★" : s[..1];
    }

    private static Color Lighten(Color c, int delta) => Color.FromRgb(
        (byte)Math.Min(255, c.R + delta),
        (byte)Math.Min(255, c.G + delta),
        (byte)Math.Min(255, c.B + delta));

    private (DateTime From, DateTime To, string Label) RangeWindow()
    {
        var today = DateTime.Today;
        return _range switch
        {
            "month" => (new DateTime(today.Year, today.Month, 1),
                        new DateTime(today.Year, today.Month, 1).AddMonths(1), "本月"),
            "week" => WeekRange(),
            _ => (today, today.AddDays(1), "今日"),
        };
    }

    private static (DateTime, DateTime, string) WeekRange()
    {
        var (from, to) = ClassroomObservationStore.ThisWeek();
        return (from, to, "本周");
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) _mode = tag;
        Reload();
    }

    private void Range_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) _range = tag;
        Reload();
    }

    private void Row_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Row row }) row.IsExpanded = !row.IsExpanded;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
