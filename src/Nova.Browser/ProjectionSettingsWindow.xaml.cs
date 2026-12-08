using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Nova.Browser;

/// <summary>
/// 投影效果默认值：整份字号 / 整页缩放 + 七类文字字号 + 版式预设，带按模板真实比例的示意图。
/// 保存后写进 AppSettings，课堂播放直接按这套参数显示；不改课件文件。
/// </summary>
public partial class ProjectionSettingsWindow : Window
{
    /// <summary>一个可调项：加减 ±Step，也能直接输入数字，超出范围自动夹紧。</summary>
    private sealed class Knob
    {
        public string Key { get; init; } = "";
        public string Label { get; init; } = "";
        public int Value { get; set; }
        public int Min { get; init; } = 60;
        public int Max { get; init; } = 180;
        public int Step { get; init; } = 2;
        public int Default { get; init; } = 100;
        public TextBox Box { get; set; } = null!;
    }

    private readonly List<Knob> _knobs = [];
    private readonly List<(string Key, ToggleButton Chip)> _layoutChips = [];
    private string _layout = "standard";

    private static readonly (string Key, string Label, string Hint)[] Layouts =
    [
        ("standard", "标准", "图形在左、板书在右（默认）"),
        ("board", "板书优先", "板书栏加宽：纯推理 / 计算题"),
        ("figure", "图文对照", "图形区加宽：几何 / 函数图像题"),
    ];

    public ProjectionSettingsWindow()
    {
        InitializeComponent();

        GlobalRows.Children.Add(BuildRow(new Knob
        {
            Key = "font", Label = "总字号", Value = AppSettings.LessonFontScalePct,
            Min = 80, Max = 140, Step = 1, Default = 115,
        }));
        GlobalRows.Children.Add(BuildRow(new Knob
        {
            Key = "zoom", Label = "整页缩放", Value = AppSettings.LessonZoomPct,
            Min = 80, Max = 200, Step = 5, Default = 100,
        }));

        foreach (var (key, label, value) in new (string, string, int)[]
                 {
                     ("title", "标题 / 导语", AppSettings.LessonFontTitlePct),
                     ("stem", "题面", AppSettings.LessonFontStemPct),
                     ("board", "板书 / 正文", AppSettings.LessonFontBoardPct),
                     ("answer", "答案结论", AppSettings.LessonFontAnswerPct),
                     ("figure", "图形标注", AppSettings.LessonFontFigurePct),
                     ("callout", "提示卡", AppSettings.LessonFontCalloutPct),
                     ("caption", "字幕 / 口诀", AppSettings.LessonFontCaptionPct),
                 })
        {
            CategoryRows.Children.Add(BuildRow(new Knob
            {
                Key = key, Label = label, Value = value, Min = 60, Max = 180, Step = 2, Default = 100,
            }));
        }

        BuildLayoutChips();
        Render();
    }

    // ══════════════════ 参数行 ══════════════════

    private FrameworkElement BuildRow(Knob knob)
    {
        _knobs.Add(knob);
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var width in new[] { 92.0, 34.0, 74.0, 34.0 })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var label = new TextBlock
        {
            Text = knob.Label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Theme.TextSecondary");
        Grid.SetColumn(label, 0);
        grid.Children.Add(label);

        var minus = new Button
        {
            Content = "−", Tag = $"{knob.Key}|-{knob.Step}",
            Style = (Style)FindResource("StepBtn"),
        };
        minus.Click += Step_Click;
        Grid.SetColumn(minus, 1);
        grid.Children.Add(minus);

        var box = new TextBox { Tag = knob.Key, Style = (Style)FindResource("ValueInput") };
        box.KeyDown += ValueBox_KeyDown;
        box.LostFocus += ValueBox_LostFocus;
        knob.Box = box;
        Grid.SetColumn(box, 2);
        grid.Children.Add(box);

        var plus = new Button
        {
            Content = "+", Tag = $"{knob.Key}|{knob.Step}",
            Style = (Style)FindResource("StepBtn"),
        };
        plus.Click += Step_Click;
        Grid.SetColumn(plus, 3);
        grid.Children.Add(plus);

        var reset = new Button
        {
            Content = "恢复默认", Tag = knob.Key, Style = (Style)FindResource("ActBtn"),
            Padding = new Thickness(8, 3, 8, 3), FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        reset.Click += ResetOne_Click;
        Grid.SetColumn(reset, 4);
        grid.Children.Add(reset);

        return grid;
    }

    private void BuildLayoutChips()
    {
        _layout = AppSettings.LessonLayoutPreset;
        foreach (var (key, label, hint) in Layouts)
        {
            var chip = new ToggleButton
            {
                Content = label, Tag = key, ToolTip = hint,
                Style = (Style)FindResource("Chip"),
                IsChecked = key == _layout,
            };
            chip.Click += (_, _) =>
            {
                _layout = key;
                foreach (var (chipKey, other) in _layoutChips) other.IsChecked = chipKey == key;
                Render();
            };
            LayoutChoices.Children.Add(chip);
            _layoutChips.Add((key, chip));
        }
    }

    // ══════════════════ 交互 ══════════════════

    private Knob? Find(string key) => _knobs.FirstOrDefault(k => k.Key == key);

    private int ValueOf(string key) => Find(key)?.Value ?? 100;

    private void Render()
    {
        foreach (var knob in _knobs) knob.Box.Text = $"{knob.Value}%";

        // 预览按模板真实字号 ×2（画布 1920×1080 缩到窗口里仍看得清，相对比例不变）
        var font = ValueOf("font") / 100.0;
        PvTitle.FontSize = 30 * 2 * font * (ValueOf("title") / 100.0);
        PvStem.FontSize = 34 * 2 * font * (ValueOf("stem") / 100.0);
        PvRow1.FontSize = 31 * 2 * font * (ValueOf("board") / 100.0);
        PvRow2.FontSize = PvRow1.FontSize;
        PvAnswer.FontSize = 38 * 2 * font * (ValueOf("answer") / 100.0);
        PvFigureText.FontSize = 30 * 2 * font * (ValueOf("figure") / 100.0);
        PvCalloutText.FontSize = 60 * 2 * font * (ValueOf("callout") / 100.0);
        PvCaption.FontSize = 30 * 2 * font * (ValueOf("caption") / 100.0);

        var zoom = ValueOf("zoom") / 100.0;
        PreviewZoom.ScaleX = zoom;
        PreviewZoom.ScaleY = zoom;

        ApplyLayoutToPreview();
    }

    /// <summary>预览里同步演示版式预设：图形区 / 板书栏的宽度与真实播放时一致。</summary>
    private void ApplyLayoutToPreview()
    {
        var (figureLeft, figureWidth, boardLeft, boardWidth) = _layout switch
        {
            "board" => (36.0, 640.0, 700.0, 1160.0),
            "figure" => (36.0, 1020.0, 1080.0, 780.0),
            _ => (46.0, 840.0, 932.0, 928.0),
        };
        Canvas.SetLeft(PvFigure, figureLeft);
        PvFigure.Width = figureWidth;
        Canvas.SetLeft(PvCallout, figureLeft);
        PvCallout.Width = figureWidth;
        Canvas.SetLeft(PvBoard, boardLeft);
        PvBoard.Width = boardWidth;
    }

    private void Step_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        var parts = tag.Split('|');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var delta)) return;
        if (Find(parts[0]) is { } knob)
            knob.Value = Math.Clamp(knob.Value + delta, knob.Min, knob.Max);
        Render();
    }

    private void ValueBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        e.Handled = true;
        CommitBox(box);
        box.SelectAll();
    }

    private void ValueBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box) CommitBox(box);
    }

    /// <summary>输入框只取数字部分（允许带 %），超出范围夹紧，再统一刷新显示。</summary>
    private void CommitBox(TextBox box)
    {
        if (box.Tag is not string key || Find(key) is not { } knob)
        {
            Render();
            return;
        }
        var digits = new string((box.Text ?? "").Where(char.IsDigit).ToArray());
        if (int.TryParse(digits, out var value))
            knob.Value = Math.Clamp(value, knob.Min, knob.Max);
        Render();
    }

    private void ResetOne_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key } || Find(key) is not { } knob) return;
        knob.Value = knob.Default;
        Render();
    }

    private void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var knob in _knobs) knob.Value = knob.Default;
        _layout = "standard";
        foreach (var (key, chip) in _layoutChips) chip.IsChecked = key == "standard";
        Render();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.LessonFontScalePct = ValueOf("font");
        AppSettings.LessonZoomPct = ValueOf("zoom");
        AppSettings.LessonFontTitlePct = ValueOf("title");
        AppSettings.LessonFontStemPct = ValueOf("stem");
        AppSettings.LessonFontBoardPct = ValueOf("board");
        AppSettings.LessonFontAnswerPct = ValueOf("answer");
        AppSettings.LessonFontFigurePct = ValueOf("figure");
        AppSettings.LessonFontCalloutPct = ValueOf("callout");
        AppSettings.LessonFontCaptionPct = ValueOf("caption");
        AppSettings.LessonLayoutPreset = _layout;
        try { AppSettings.Save(); } catch { /* 写配置失败不影响本次课堂 */ }
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
