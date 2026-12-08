using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 人工复阅：左边看这道题的切图（可缩放/拖动），右边改分与写批注。
/// 逐题保存后立即重算该页总分并落盘；改过的题标为「人工」，保留模型原始分与评语。
/// </summary>
public partial class ManualReviewWindow : Window
{
    private sealed class ReviewEntry
    {
        public required ReceivedPaper Paper { get; init; }
        public required ExamQuestion Question { get; init; }
        public required QuestionGrade Grade { get; init; }
        public required string CropPath { get; init; }
        public int PageNo => Paper.PageNo;
    }

    private readonly SmallExamSession _session;
    private readonly string _who;
    private readonly List<ReviewEntry> _entries = [];
    private readonly List<Button> _navChips = [];
    private static readonly Brush ManualBrush = CreateManualBrush();
    private int _index;

    private static Brush CreateManualBrush()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0x2F, 0xA9, 0x6F));
        brush.Freeze();
        return brush;
    }

    // 左侧图片缩放
    private double _scale = 1;
    private bool _fit = true;
    private bool _dragging;
    private Point _dragStart;
    private double _dragH;
    private double _dragV;

    public ManualReviewWindow(
        SmallExamSession session,
        IReadOnlyList<ReceivedPaper> papers,
        string who,
        ReceivedPaper? startPaper,
        string? startQid,
        Window? owner)
    {
        InitializeComponent();
        if (owner is not null) Owner = owner;
        _session = session;
        _who = who.Length > 0 ? who : "（未署名）";
        TitleText.Text = "人工复阅 · " + _who;
        Title = TitleText.Text;
        WhoText.Text = _who;

        foreach (var paper in papers.OrderBy(p => p.PageNo).ThenBy(p => p.Seq))
        {
            var page = session.Plan.PageAt(paper.PageNo);
            if (page is null || page.Questions.Count == 0) continue;
            SmallExamGrader.EnsureQuestionGrades(session, paper);

            var i = 1;
            foreach (var q in page.Questions)
            {
                var g = paper.QuestionGrades.FirstOrDefault(x => x.Qid == q.Qid);
                if (g is null)
                {
                    g = new QuestionGrade
                    {
                        Qid = q.Qid,
                        No = q.No.Length > 0 ? q.No : i.ToString(),
                        MaxScore = q.MaxScore,
                    };
                    paper.QuestionGrades.Add(g);
                }
                if (g.No.Length == 0) g.No = q.No.Length > 0 ? q.No : i.ToString();
                if (g.MaxScore <= 0) g.MaxScore = q.MaxScore;

                var crop = SmallExamStore.ToAbsolute(
                    session.Id, SmallExamStore.CropRel(session.Id, paper.Seq, g.No, q.Qid));
                _entries.Add(new ReviewEntry
                {
                    Paper = paper,
                    Question = q,
                    Grade = g,
                    CropPath = crop,
                });
                i++;
            }
        }

        // 起始题：抽屉里点「改分」时直接跳到那一题
        if (startPaper is not null && startQid is not null)
        {
            var idx = _entries.FindIndex(e => e.Paper.Seq == startPaper.Seq && e.Question.Qid == startQid);
            if (idx >= 0) _index = idx;
        }

        Loaded += (_, _) =>
        {
            if (_entries.Count == 0)
            {
                MessageBox.Show(this, "这个学生还没有可复阅的题目：请先制作切割方案并判分。",
                    "人工复阅", MessageBoxButton.OK, MessageBoxImage.Information);
                Close();
                return;
            }
            BuildNav();
            ShowEntry();
            Dispatcher.BeginInvoke(new Action(FitCrop), DispatcherPriority.Loaded);
        };
        StateChanged += (_, _) => UpdateMaxGlyph();
        UpdateMaxGlyph();
        CropScroll.SizeChanged += (_, _) => { if (_fit) FitCrop(); };
        PreviewKeyDown += OnPreviewKeyDown;
    }

    // ==================== 逐题展示 ====================

    private ReviewEntry? Current => _index >= 0 && _index < _entries.Count ? _entries[_index] : null;

    private void ShowEntry()
    {
        var e = Current;
        if (e is null) return;
        var g = e.Grade;

        ProgressText.Text = $"第{e.PageNo}页 · 第 {_index + 1} / {_entries.Count} 题";
        PageText.Text = $"第{e.PageNo}页 · {(e.Question.Kind.Length > 0 ? e.Question.Kind + "题" : "题目")}";
        QNoText.Text = $"第{g.No}题";
        MaxText.Text = $"/ {g.MaxScore} 分";
        MaxScoreText.Text = $"/ {g.MaxScore}";

        var modelScore = g.Manual ? g.OriginalScore : g.Score;
        ModelScoreText.Text = modelScore is int ms ? $"{ms} / {g.MaxScore}" : "未判成功";
        var modelComment = g.Manual ? g.ModelComment : g.Comment;
        ModelCommentText.Text = modelComment.Trim().Length > 0 ? modelComment : "（模型未给出评语）";

        ManualBadge.Visibility = g.Manual ? Visibility.Visible : Visibility.Collapsed;
        ManualInfoText.Visibility = g.Manual ? Visibility.Visible : Visibility.Collapsed;
        if (g.Manual)
        {
            var now = g.Score is int s ? $"{s}/{g.MaxScore}" : "未给分";
            var old = g.OriginalScore is int os ? $"{os}/{g.MaxScore}" : "未判";
            ManualInfoText.Text = $"人工后：{now}　·　模型原分：{old}";
        }

        ReferenceText.Text = BuildReference(e.Question);
        ScoreBox.Text = g.Score?.ToString() ?? "";
        NoteBox.Text = g.ManualNote;
        ErrorText.Visibility = Visibility.Collapsed;

        PrevButton.IsEnabled = _index > 0;
        NextButton.IsEnabled = _index < _entries.Count - 1;

        LoadCrop(e.CropPath);
        UpdateNav();

        ScoreBox.Focus();
        ScoreBox.SelectAll();
    }

    /// <summary>参考答案：客观题用方案里的答案；解答题取本题实际生效的评分标准（已按题号切好）。</summary>
    private string BuildReference(ExamQuestion q)
    {
        if (q.IsObjective)
            return q.Answer.Trim().Length > 0 ? q.Answer.Trim() : "（未填写参考答案）";

        var rubric = SmallExamGrader.EffectiveRubric(_session.Plan, q);
        if (rubric is null) return "（未关联评分标准）";

        var sb = new StringBuilder();
        if (rubric.Requirements.Trim().Length > 0)
            sb.AppendLine(rubric.Requirements.Trim());
        foreach (var it in rubric.Items)
            sb.AppendLine($"{it.Label}（{it.Max} 分）：{it.Points}");
        var text = sb.ToString().Trim();
        return text.Length > 0 ? text : "（评分标准为空）";
    }

    // ==================== 保存 / 导航 ====================

    private bool TryReadScore(out int? score)
    {
        score = null;
        var text = ScoreBox.Text.Trim();
        if (text.Length == 0) return true;    // 留空 = 未给分
        var max = Current?.Grade.MaxScore ?? 0;
        if (!int.TryParse(text, out var v) || v < 0 || v > max)
        {
            ShowError($"请输入 0–{max} 的整数，或留空表示未给分。");
            return false;
        }
        score = v;
        return true;
    }

    private bool IsDirty()
    {
        var e = Current;
        if (e is null) return false;
        if (!TryReadScore(out var score)) return true;
        return score != e.Grade.Score || NoteBox.Text.Trim() != e.Grade.ManualNote;
    }

    private bool SaveCurrent(bool advance)
    {
        var e = Current;
        if (e is null) return false;
        if (!TryReadScore(out var score)) return false;

        var g = e.Grade;
        var note = NoteBox.Text.Trim();
        if (score != g.Score || note != g.ManualNote)
        {
            if (!g.Manual)
            {
                g.OriginalScore = g.Score;
                g.ModelComment = g.Comment;
                g.Manual = true;
            }
            g.Score = score;
            g.ManualNote = note;
            g.Comment = note.Length > 0 ? note : g.ModelComment;
            e.Paper.RecomputeFromGrades();
            try
            {
                SmallExamStore.Save();
            }
            catch (Exception ex)
            {
                ShowError("保存失败：" + ex.GetBaseException().Message);
                return false;
            }
            // 改过分就重新同步到云端，家长/手机看到的立刻是最新分数
            ScoreAutoSync.NotifyChanged(_session);
        }

        ErrorText.Visibility = Visibility.Collapsed;
        if (advance) Move(1);
        else ShowEntry();
        return true;
    }

    private void Move(int delta) => GoTo(_index + delta);

    private void GoTo(int index)
    {
        if (index < 0 || index >= _entries.Count || index == _index) return;
        _index = index;
        _fit = true;
        ShowEntry();
        Dispatcher.BeginInvoke(new Action(FitCrop), DispatcherPriority.Loaded);
    }

    /// <summary>按页分组生成题目快捷跳转按钮。</summary>
    private void BuildNav()
    {
        NavPanel.Children.Clear();
        _navChips.Clear();
        var border = (Brush)FindResource("Theme.Border");
        var muted = (Brush)FindResource("Theme.TextMuted");

        var page = -1;
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (entry.PageNo != page)
            {
                page = entry.PageNo;
                if (NavPanel.Children.Count > 0)
                {
                    NavPanel.Children.Add(new Border
                    {
                        Width = 1, Height = 14, Background = border, Margin = new Thickness(3, 0, 8, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    });
                }
                NavPanel.Children.Add(new TextBlock
                {
                    Text = $"第{page}页", FontSize = 11, Foreground = muted,
                    Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
                });
            }

            var chip = new Button { Style = (Style)FindResource("NavChip") };
            var target = i;
            chip.Click += (_, _) => TryLeave(() => GoTo(target));
            NavPanel.Children.Add(chip);
            _navChips.Add(chip);
        }
    }

    /// <summary>刷新按钮上的得分/人工标记与当前题高亮。</summary>
    private void UpdateNav()
    {
        for (var i = 0; i < _navChips.Count; i++)
        {
            var g = _entries[i].Grade;
            var chip = _navChips[i];
            var score = g.Score is int s ? $"{s}/{g.MaxScore}" : $"?/{g.MaxScore}";
            chip.Content = $"{g.No}  {score}";
            chip.ToolTip = $"第{_entries[i].PageNo}页 · 第{g.No}题 · {score} 分"
                           + (g.Manual ? " · 已人工改分" : "");

            if (i == _index)
            {
                chip.Background = (Brush)FindResource("Theme.AccentStrong");
                chip.Foreground = Brushes.White;
                chip.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                chip.ClearValue(BackgroundProperty);
                chip.FontWeight = FontWeights.Normal;
                if (g.Manual)
                    chip.Foreground = ManualBrush;
                else
                    chip.ClearValue(ForegroundProperty);
            }
        }

        if (_index >= 0 && _index < _navChips.Count)
        {
            var current = _navChips[_index];
            Dispatcher.BeginInvoke(new Action(current.BringIntoView), DispatcherPriority.Loaded);
        }
    }

    /// <summary>翻页前若本题有未保存改动，先询问。</summary>
    private void TryLeave(Action move)
    {
        if (!IsDirty()) { move(); return; }
        var r = MessageBox.Show(this, "本题改动尚未保存，是否保存后继续？", "人工复阅",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return;
        if (r == MessageBoxResult.Yes && !SaveCurrent(false)) return;
        move();
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e) => SaveCurrent(false);

    private void SaveNextButton_Click(object sender, RoutedEventArgs e)
    {
        if (SaveCurrent(true) && _index == _entries.Count - 1)
            MessageBox.Show(this, "已保存，这是最后一题。", "人工复阅",
                MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void PrevButton_Click(object sender, RoutedEventArgs e) => TryLeave(() => Move(-1));

    private void NextButton_Click(object sender, RoutedEventArgs e) => TryLeave(() => Move(1));

    private void ZeroScore_Click(object sender, RoutedEventArgs e)
    {
        ScoreBox.Text = "0";
        ScoreBox.Focus();
    }

    private void FullScore_Click(object sender, RoutedEventArgs e)
    {
        ScoreBox.Text = (Current?.Grade.MaxScore ?? 0).ToString();
        ScoreBox.Focus();
    }

    private void ScoreBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = e.Text.Any(c => !char.IsDigit(c));
    }

    private void ScoreBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        SaveCurrent(true);
    }

    // ==================== 左侧图片缩放 ====================

    private void LoadCrop(string path)
    {
        CropImage.Source = null;
        CropEmpty.Visibility = Visibility.Collapsed;
        try
        {
            if (!File.Exists(path))
            {
                CropEmpty.Text = "这一题还没有切图，请先「重新切割试卷」。";
                CropEmpty.Visibility = Visibility.Visible;
                return;
            }
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            CropImage.Source = bmp;
            _fit = true;
            Dispatcher.BeginInvoke(new Action(FitCrop), DispatcherPriority.Loaded);
        }
        catch (Exception ex)
        {
            CropEmpty.Text = "切图打不开：" + ex.GetBaseException().Message;
            CropEmpty.Visibility = Visibility.Visible;
        }
    }

    private void FitCrop()
    {
        if (CropImage.Source is not BitmapSource b || b.PixelWidth == 0 || b.PixelHeight == 0) return;
        var vw = CropScroll.ViewportWidth;
        var vh = CropScroll.ViewportHeight;
        if (vw < 10 || vh < 10)
        {
            Dispatcher.BeginInvoke(new Action(FitCrop), DispatcherPriority.Loaded);
            return;
        }
        SetScale(Math.Min(vw / b.PixelWidth, vh / b.PixelHeight), fit: true);
        CropScroll.ScrollToHome();
    }

    private void SetScale(double scale, bool fit)
    {
        _fit = fit;
        _scale = Math.Clamp(scale, 0.05, 10);
        CropZoom.ScaleX = _scale;
        CropZoom.ScaleY = _scale;
        PercentText.Text = $"{_scale * 100:0}%";
    }

    private void ZoomBy(double factor)
    {
        if (CropImage.Source is null) return;
        var cx = (CropScroll.HorizontalOffset + CropScroll.ViewportWidth / 2) / _scale;
        var cy = (CropScroll.VerticalOffset + CropScroll.ViewportHeight / 2) / _scale;
        SetScale(_scale * factor, fit: false);
        CropScroll.UpdateLayout();
        CropScroll.ScrollToHorizontalOffset(cx * _scale - CropScroll.ViewportWidth / 2);
        CropScroll.ScrollToVerticalOffset(cy * _scale - CropScroll.ViewportHeight / 2);
    }

    private void FitButton_Click(object sender, RoutedEventArgs e) => FitCrop();

    private void ActualSizeButton_Click(object sender, RoutedEventArgs e)
    {
        SetScale(1, fit: false);
        CropScroll.UpdateLayout();
        CropScroll.ScrollToHorizontalOffset(Math.Max(0, (CropScroll.ExtentWidth - CropScroll.ViewportWidth) / 2));
        CropScroll.ScrollToVerticalOffset(Math.Max(0, (CropScroll.ExtentHeight - CropScroll.ViewportHeight) / 2));
    }

    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => ZoomBy(1.25);

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => ZoomBy(1 / 1.25);

    private void Crop_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (CropImage.Source is null) return;
        var old = _scale;
        var next = Math.Clamp(old * (e.Delta > 0 ? 1.15 : 1 / 1.15), 0.05, 10);
        if (Math.Abs(next - old) < 0.0001) return;
        var p = e.GetPosition(CropHost);
        var v = e.GetPosition(CropScroll);
        SetScale(next, fit: false);
        CropScroll.UpdateLayout();
        CropScroll.ScrollToHorizontalOffset(p.X * next / old - v.X);
        CropScroll.ScrollToVerticalOffset(p.Y * next / old - v.Y);
        e.Handled = true;
    }

    private void Crop_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (CropImage.Source is null) return;
        if (e.ClickCount == 2)
        {
            _dragging = false;
            if (_fit) SetScale(1, fit: false);
            else FitCrop();
            e.Handled = true;
            return;
        }
        _dragging = true;
        _dragStart = e.GetPosition(CropScroll);
        _dragH = CropScroll.HorizontalOffset;
        _dragV = CropScroll.VerticalOffset;
        CropScroll.CaptureMouse();
        CropScroll.Cursor = Cursors.SizeAll;
    }

    private void Crop_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        CropScroll.ReleaseMouseCapture();
        CropScroll.Cursor = Cursors.Hand;
    }

    private void Crop_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetPosition(CropScroll);
        CropScroll.ScrollToHorizontalOffset(_dragH - (p.X - _dragStart.X));
        CropScroll.ScrollToVerticalOffset(_dragV - (p.Y - _dragStart.Y));
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 交给 OnClosing 统一做未保存确认
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
    }

    // ==================== 窗口按钮 / 关闭确认 ====================

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_entries.Count > 0 && IsDirty())
        {
            var r = MessageBox.Show(this, "本题改动尚未保存，关闭前要保存吗？", "人工复阅",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) { e.Cancel = true; return; }
            if (r == MessageBoxResult.Yes && !SaveCurrent(false)) { e.Cancel = true; return; }
        }
        base.OnClosing(e);
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateMaxGlyph() =>
        MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
}
