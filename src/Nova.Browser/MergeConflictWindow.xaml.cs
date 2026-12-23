using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// yaml 更新与老师编辑冲突时的按页选择框：
/// 每个冲突页选「保留我的修改」或「用 yaml 更新」（只作用于真正冲突的字段，未冲突内容自动合并）。
/// 取消返回 null（调用方应避免覆盖原课件）。
/// </summary>
public partial class MergeConflictWindow : Window
{
    private sealed class Row
    {
        public string PageKey = "";
        public RadioButton Keep = null!;
        public RadioButton Yaml = null!;
    }

    private readonly List<Row> _rows = [];

    private MergeConflictWindow()
    {
        InitializeComponent();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; }
            else if (e.Key == Key.Enter) { ApplyChoice(); e.Handled = true; }
        };
    }

    /// <summary>用当前激活窗口当父窗口弹出冲突选择框；取消返回 null。</summary>
    public static MergeChoice? AskActive(IReadOnlyList<MergeConflict> conflicts)
    {
        var owner = System.Windows.Application.Current?.Windows
            .OfType<Window>().FirstOrDefault(w => w.IsVisible && w.IsActive);
        return Ask(owner, conflicts);
    }

    /// <summary>弹出冲突选择框；取消返回 null。</summary>
    public static MergeChoice? Ask(Window? owner, IReadOnlyList<MergeConflict> conflicts)
    {
        if (conflicts.Count == 0) return new MergeChoice();
        var dlg = new MergeConflictWindow();
        if (owner is not null && owner.IsVisible)
        {
            dlg.Owner = owner;
            if (owner.Topmost) dlg.Topmost = true;
        }
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.Build(conflicts);
        return dlg.ShowDialog() == true ? dlg.Result : null;
    }

    public MergeChoice? Result { get; private set; }

    private Brush Res(string key) => (Brush)FindResource(key);

    private void Build(IReadOnlyList<MergeConflict> conflicts)
    {
        var pages = conflicts.Select(c => c.PageKey).Distinct().Count();
        IntroText.Text =
            $"检测到 {conflicts.Count} 处冲突（涉及 {pages} 页）：这些字段 yaml 和你的编辑都改过。" +
            "未冲突的内容会自动合并（yaml 更新照常应用、你的其他修改保留）；冲突字段请按页选择以谁为准：";
        var idx = 0;
        foreach (var g in conflicts.GroupBy(c => c.PageKey))
        {
            idx++;
            var first = g.First();
            var card = new Border
            {
                Background = Res("Theme.PanelAlt"),
                BorderBrush = Res("Theme.Border"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 9, 12, 10),
                Margin = new Thickness(0, 0, 0, 8),
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = first.PageTitle,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Res("Theme.TextPrimary"),
                TextWrapping = TextWrapping.Wrap,
            });
            foreach (var c in g.Take(6))
            {
                sp.Children.Add(new TextBlock
                {
                    Text = $"· {c.Field}：我的修改「{c.OldPreview}」  /  yaml 修改「{c.NewPreview}」",
                    FontSize = 11.5,
                    Margin = new Thickness(0, 4, 0, 0),
                    Foreground = Res("Theme.TextMuted"),
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            if (g.Count() > 6)
            {
                sp.Children.Add(new TextBlock
                {
                    Text = $"……还有 {g.Count() - 6} 处冲突",
                    FontSize = 11.5,
                    Margin = new Thickness(0, 4, 0, 0),
                    Foreground = Res("Theme.TextMuted"),
                });
            }
            var rbPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var group = "merge_" + idx;
            var keep = new RadioButton
            {
                Content = "保留我的修改（默认）",
                GroupName = group,
                IsChecked = true,
                Foreground = Res("Theme.TextPrimary"),
                FontSize = 12.5,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            var yaml = new RadioButton
            {
                Content = "用 yaml 更新这一页的冲突字段",
                GroupName = group,
                Foreground = Res("Theme.TextPrimary"),
                FontSize = 12.5,
                Margin = new Thickness(18, 0, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            rbPanel.Children.Add(keep);
            rbPanel.Children.Add(yaml);
            sp.Children.Add(rbPanel);
            card.Child = sp;
            RowsHost.Children.Add(card);
            _rows.Add(new Row { PageKey = g.Key, Keep = keep, Yaml = yaml });
        }
    }

    private void AllYaml_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.Yaml.IsChecked = true;
    }

    private void AllKeep_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.Keep.IsChecked = true;
    }

    private void ApplyChoice()
    {
        var useYaml = _rows.Where(r => r.Yaml.IsChecked == true).Select(r => r.PageKey)
            .ToHashSet(StringComparer.Ordinal);
        Result = new MergeChoice
        {
            AllUseYaml = _rows.Count > 0 && useYaml.Count == _rows.Count,
            UseYamlPages = useYaml,
        };
        DialogResult = true;
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => ApplyChoice();

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
