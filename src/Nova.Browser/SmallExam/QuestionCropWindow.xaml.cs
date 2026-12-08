using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 按题号修改切割：把同一道题在所有学生身上的切图并排放在一起，
/// 选中某名学生后可直接在整页校正图上拖动/缩放题框，保存即重切该题；
/// 还可以把这一次的位移（或整个框）一键套用到所有学生，用来纠正整页级别的系统性偏移。
/// <para>
/// 坐标系与切题一致：整页校正图已经按「正确方向」保存，题框也是正确方向的归一化坐标，
/// 因此这里改完的框可以直接交给 <see cref="SmallExamProcessor.RecutQuestion"/>。
/// </para>
/// </summary>
public partial class QuestionCropWindow : Window
{
    private readonly SmallExamSession _session;
    private readonly ExamPage _page;
    private readonly ExamQuestion _q;
    private readonly List<StudentCropItem> _items = [];
    /// <summary>每名学生未保存的框（key = paper.Seq）；切换学生不丢改动。</summary>
    private readonly Dictionary<int, double[]> _drafts = [];

    private StudentCropItem? _current;
    private BitmapImage? _pageBitmap;
    private double[] _working = [];
    private double[] _orig = [];
    private double _viewScale = 1;
    private double _dispW, _dispH;
    private bool _fitMode = true;
    private int _dragMode;       // 1 = 移动，2 = 缩放
    private int _resizeKind;
    private Point _dragStart;
    private readonly List<(Rect Rect, int Kind)> _handles = [];
    private bool _busy;

    private static readonly Brush SelStroke = Frozen(Color.FromRgb(0x4C, 0x8D, 0xFF));
    private static readonly Brush SelFill = Frozen(Color.FromArgb(0x26, 0x4C, 0x8D, 0xFF));
    private static readonly Brush OrigStroke = Frozen(Color.FromRgb(0x7F, 0x8E, 0xA3));

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <param name="rows">当前学生列表（通常就是小考窗口里的 _students）。</param>
    /// <param name="pageNo">页码（第几页）。</param>
    /// <param name="question">要调整的题目（属于该页）。</param>
    /// <param name="focusKey">默认选中的学生 Key。</param>
    public QuestionCropWindow(SmallExamSession session, IReadOnlyList<SmallExamStudentRow> rows,
        int pageNo, ExamQuestion question, string? focusKey, Window owner)
    {
        InitializeComponent();
        Owner = owner;
        _session = session;
        _q = question;
        _page = session.Plan.PageAt(pageNo)
            ?? throw new InvalidOperationException($"方案里没有第 {pageNo} 页。");

        TitleText.Text = $"按题号修改切割 · {(_q.No.Length > 0 ? _q.No : "?")} 题 · {_page.Display}";

        foreach (var row in rows.OrderBy(r => r.NoValue).ThenBy(r => r.DisplayName, StringComparer.CurrentCulture))
        {
            var paper = row.Pages.FirstOrDefault(p => p.PageNo == pageNo);
            if (paper is null) continue;
            var item = new StudentCropItem
            {
                Key = row.Key,
                Row = row,
                Paper = paper,
                Qid = _q.Qid,
                Name = row.DisplayName,
                AlignedPath = SmallExamStore.AlignedPath(session.Id, paper.Seq),
            };
            item.Box = BoxOf(paper);
            _drafts[paper.Seq] = (double[])item.Box.Clone();
            item.Thumb = LoadImage(CropPath(item), 160);
            item.Status = !item.HasAligned ? "没有校正图（未切割成功）" : DescribeSnap(paper);
            _items.Add(item);
        }
        StudentList.ItemsSource = _items;

        var pick = _items.FirstOrDefault(i => i.Key == focusKey)
                   ?? _items.FirstOrDefault(i => i.HasAligned)
                   ?? _items.FirstOrDefault();
        if (pick is not null) StudentList.SelectedItem = pick;

        Loaded += (_, _) =>
        {
            if (_pageBitmap is not null)
                Dispatcher.BeginInvoke(new Action(FitToView), DispatcherPriority.Loaded);
        };
        SizeChanged += (_, _) =>
        {
            if (_fitMode && _pageBitmap is not null)
                Dispatcher.BeginInvoke(new Action(FitToView), DispatcherPriority.Loaded);
        };

        UpdateBatchButtons();
        if (_items.Count == 0)
            StatusText.Text = "这一页还没有收到任何学生的答卷。";
    }

    private string CropPath(StudentCropItem it)
    {
        var index = _page.Questions.IndexOf(_q) + 1;
        var no = _q.No.Length > 0 ? _q.No : Math.Max(1, index).ToString();
        var rel = SmallExamStore.CropRel(_session.Id, it.Paper.Seq, no, _q.Qid);
        return SmallExamStore.ToAbsolute(_session.Id, rel);
    }

    /// <summary>某份答卷当前生效的题框（人工/吸附结果优先，否则用方案框）。</summary>
    private double[] BoxOf(ReceivedPaper paper)
    {
        var snap = paper.QuestionSnaps.FirstOrDefault(s => s.Qid == _q.Qid && s.Box.Length == 4);
        if (snap is not null) return (double[])snap.Box.Clone();
        return _q.Bbox.Length == 4 ? (double[])_q.Bbox.Clone() : [0, 0, 1, 1];
    }

    private string DescribeSnap(ReceivedPaper paper)
    {
        var snap = paper.QuestionSnaps.FirstOrDefault(s => s.Qid == _q.Qid);
        if (snap is null) return "自动切割";
        if (snap.Manual) return $"人工调整（{snap.Note}）";
        return snap.Low ? $"题框存疑 {snap.Confidence * 100:0}%" : $"已切割 {snap.Confidence * 100:0}%";
    }

    private static BitmapImage? LoadImage(string path, int decodeWidth)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    // ==================== 学生切换 ====================

    private void StudentList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_busy) return;
        if (StudentList.SelectedItem is not StudentCropItem item) return;

        // 切换学生时保留未保存的草稿
        if (_current is not null && _working.Length == 4) _drafts[_current.Paper.Seq] = (double[])_working.Clone();
        _current = item;
        _working = _drafts.TryGetValue(item.Paper.Seq, out var draft)
            ? (double[])draft.Clone()
            : (double[])item.Box.Clone();
        _orig = (double[])item.Box.Clone();
        _dragMode = 0;

        PreviewTitle.Text = $"当前切图 · {item.Name}";
        LoadPageFor(item);
        UpdateBoxInfo();
        UpdateBatchButtons();
        StatusText.Text = item.HasAligned
            ? $"{item.Name}：拖动框内移动、拖角改大小；改好后点「保存并重切」。"
            : $"{item.Name}：没有校正图，无法重切。请先对这一页执行「重新切割」。";
    }

    private void PrevStudent_Click(object sender, RoutedEventArgs e) => MoveStudent(-1);

    private void NextStudent_Click(object sender, RoutedEventArgs e) => MoveStudent(1);

    private void MoveStudent(int delta)
    {
        if (_items.Count == 0) return;
        var i = _current is null ? 0 : _items.IndexOf(_current);
        var j = Math.Clamp(i + delta, 0, _items.Count - 1);
        if (j == i) return;
        StudentList.SelectedItem = _items[j];
        StudentList.ScrollIntoView(_items[j]);
    }

    // ==================== 整页图 ====================

    private void LoadPageFor(StudentCropItem item)
    {
        _pageBitmap = null;
        PageImage.Source = null;
        BoxLayer.Children.Clear();
        _handles.Clear();
        PreviewImage.Source = null;
        Host.Width = 0;
        Host.Height = 0;

        if (!item.HasAligned)
        {
            _fitMode = true;
            return;
        }
        _pageBitmap = LoadImage(item.AlignedPath, 0);
        if (_pageBitmap is null) return;
        _fitMode = true;
        FitToView();
        UpdatePreview();
    }

    private void FitToView()
    {
        if (_pageBitmap is null) return;
        PageScroll.UpdateLayout();
        var vw = PageScroll.ViewportWidth;
        var vh = PageScroll.ViewportHeight;
        if (vw <= 1) vw = Math.Max(320, ActualWidth - 218 - 316 - 40);
        if (vh <= 1) vh = Math.Max(320, ActualHeight - 130);
        var s = Math.Min(vw / _pageBitmap.PixelWidth, vh / _pageBitmap.PixelHeight) * 0.98;
        _viewScale = Math.Clamp(s, 0.02, 8.0);
        _fitMode = true;
        ApplyDisplay();
    }

    private void ApplyDisplay()
    {
        if (_pageBitmap is null) return;
        _dispW = Math.Max(80, _pageBitmap.PixelWidth * _viewScale);
        _dispH = Math.Max(80, _pageBitmap.PixelHeight * _viewScale);
        Host.Width = _dispW;
        Host.Height = _dispH;
        PageImage.Width = _dispW;
        PageImage.Height = _dispH;
        PageImage.Source = _pageBitmap;
        Redraw();
    }

    private void PageScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_pageBitmap is null) return;
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (shift && !ctrl)
        {
            e.Handled = true;
            PageScroll.ScrollToHorizontalOffset(PageScroll.HorizontalOffset - e.Delta);
            return;
        }
        if (!ctrl) return;

        e.Handled = true;
        var pos = e.GetPosition(PageScroll);
        var old = _viewScale;
        var factor = e.Delta > 0 ? 1.15 : 1 / 1.15;
        var ns = Math.Clamp(old * factor, 0.02, 8.0);
        if (Math.Abs(ns - old) < 1e-9) return;

        var imgX = (PageScroll.HorizontalOffset + pos.X) / old;
        var imgY = (PageScroll.VerticalOffset + pos.Y) / old;
        _viewScale = ns;
        _fitMode = false;
        ApplyDisplay();
        PageScroll.UpdateLayout();
        PageScroll.ScrollToHorizontalOffset(imgX * ns - pos.X);
        PageScroll.ScrollToVerticalOffset(imgY * ns - pos.Y);
    }

    // ==================== 画框 ====================

    private void Redraw()
    {
        BoxLayer.Children.Clear();
        _handles.Clear();
        if (_pageBitmap is null || _working.Length != 4) return;

        // 原框：灰色细线，方便看出这次移动了多少
        var orig = new Rectangle
        {
            Stroke = OrigStroke,
            StrokeThickness = 1,
            StrokeDashArray = [3, 3],
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(orig, _orig[0] * _dispW);
        Canvas.SetTop(orig, _orig[1] * _dispH);
        orig.Width = Math.Max(1, (_orig[2] - _orig[0]) * _dispW);
        orig.Height = Math.Max(1, (_orig[3] - _orig[1]) * _dispH);
        BoxLayer.Children.Add(orig);

        var rect = new Rectangle
        {
            Stroke = SelStroke,
            StrokeThickness = 3,
            Fill = SelFill,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(rect, _working[0] * _dispW);
        Canvas.SetTop(rect, _working[1] * _dispH);
        rect.Width = Math.Max(1, (_working[2] - _working[0]) * _dispW);
        rect.Height = Math.Max(1, (_working[3] - _working[1]) * _dispH);
        BoxLayer.Children.Add(rect);

        DrawHandles(_working);
    }

    private void DrawHandles(double[] b)
    {
        var x1 = b[0] * _dispW;
        var y1 = b[1] * _dispH;
        var x2 = b[2] * _dispW;
        var y2 = b[3] * _dispH;
        var cx = (x1 + x2) / 2;
        var cy = (y1 + y2) / 2;
        (double X, double Y, int Kind)[] pts =
        [
            (x1, y1, 0), (cx, y1, 1), (x2, y1, 2), (x2, cy, 3),
            (x2, y2, 4), (cx, y2, 5), (x1, y2, 6), (x1, cy, 7),
        ];
        foreach (var (x, y, kind) in pts)
        {
            const double size = 8;
            var h = new Rectangle
            {
                Width = size,
                Height = size,
                Fill = Brushes.White,
                Stroke = SelStroke,
                StrokeThickness = 1.5,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(h, x - size / 2);
            Canvas.SetTop(h, y - size / 2);
            BoxLayer.Children.Add(h);
            _handles.Add((new Rect(x - size / 2, y - size / 2, size, size), kind));
        }
    }

    private void Host_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_pageBitmap is null || _working.Length != 4 || _busy) return;
        Host.Focus();
        var p = e.GetPosition(Host);

        foreach (var (rect, kind) in _handles)
        {
            if (!Hit(rect, p)) continue;
            _dragMode = 2;
            _resizeKind = kind;
            _dragStart = p;
            Host.CaptureMouse();
            return;
        }
        if (InsideBox(_working, p))
        {
            _dragMode = 1;
            _dragStart = p;
            Host.CaptureMouse();
        }
    }

    private void Host_MouseMove(object sender, MouseEventArgs e)
    {
        if (_pageBitmap is null || _working.Length != 4) return;
        var p = e.GetPosition(Host);

        if (_dragMode == 1)
        {
            _working = MoveBox(_working, (p.X - _dragStart.X) / _dispW, (p.Y - _dragStart.Y) / _dispH);
            _dragStart = p;
            if (_current is not null) _drafts[_current.Paper.Seq] = (double[])_working.Clone();
            Redraw();
            UpdatePreview();
            UpdateBoxInfo();
            UpdateBatchButtons();
            return;
        }
        if (_dragMode == 2)
        {
            _working = ResizeBox(_working, _resizeKind, Clamp01(p.X / _dispW), Clamp01(p.Y / _dispH));
            if (_current is not null) _drafts[_current.Paper.Seq] = (double[])_working.Clone();
            Redraw();
            UpdatePreview();
            UpdateBoxInfo();
            UpdateBatchButtons();
            return;
        }

        var cursor = Cursors.Arrow;
        foreach (var (rect, kind) in _handles)
        {
            if (!Hit(rect, p)) continue;
            cursor = CursorFor(kind);
            break;
        }
        if (cursor == Cursors.Arrow && InsideBox(_working, p)) cursor = Cursors.SizeAll;
        Host.Cursor = cursor;
    }

    private void Host_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == 0) return;
        _dragMode = 0;
        Host.ReleaseMouseCapture();
    }

    private bool InsideBox(double[] b, Point p) =>
        b.Length == 4 &&
        p.X >= b[0] * _dispW && p.X <= b[2] * _dispW &&
        p.Y >= b[1] * _dispH && p.Y <= b[3] * _dispH;

    private static bool Hit(Rect r, Point p)
    {
        const double slop = 5;
        return p.X >= r.X - slop && p.X <= r.X + r.Width + slop &&
               p.Y >= r.Y - slop && p.Y <= r.Y + r.Height + slop;
    }

    private static Cursor CursorFor(int kind) => kind switch
    {
        0 or 4 => Cursors.SizeNWSE,
        2 or 6 => Cursors.SizeNESW,
        1 or 5 => Cursors.SizeNS,
        _ => Cursors.SizeWE,
    };

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_busy || _pageBitmap is null || _current is null || _working.Length != 4) return;
        if (!Host.IsKeyboardFocusWithin) return;   // 左侧列表里按方向键时不要挪框
        var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10.0 : 1.0;
        double dx = 0, dy = 0;
        switch (e.Key)
        {
            case Key.Left: dx = -step; break;
            case Key.Right: dx = step; break;
            case Key.Up: dy = -step; break;
            case Key.Down: dy = step; break;
            default: return;
        }
        _working = MoveBox(_working, dx / _pageBitmap.PixelWidth, dy / _pageBitmap.PixelHeight);
        _drafts[_current.Paper.Seq] = (double[]) _working.Clone();
        Redraw();
        UpdatePreview();
        UpdateBoxInfo();
        UpdateBatchButtons();
        e.Handled = true;
    }

    // ==================== 预览 / 信息 ====================

    private void UpdatePreview()
    {
        if (_pageBitmap is null || _working.Length != 4) { PreviewImage.Source = null; return; }
        var b = ClampBox(_working);
        var x = (int)Math.Floor(b[0] * _pageBitmap.PixelWidth);
        var y = (int)Math.Floor(b[1] * _pageBitmap.PixelHeight);
        var w = (int)Math.Ceiling((b[2] - b[0]) * _pageBitmap.PixelWidth);
        var h = (int)Math.Ceiling((b[3] - b[1]) * _pageBitmap.PixelHeight);
        x = Math.Clamp(x, 0, _pageBitmap.PixelWidth - 1);
        y = Math.Clamp(y, 0, _pageBitmap.PixelHeight - 1);
        w = Math.Clamp(w, 1, _pageBitmap.PixelWidth - x);
        h = Math.Clamp(h, 1, _pageBitmap.PixelHeight - y);
        var cropped = new CroppedBitmap(_pageBitmap, new Int32Rect(x, y, w, h));
        cropped.Freeze();
        PreviewImage.Source = cropped;
    }

    private void UpdateBoxInfo()
    {
        if (_current is null || _working.Length != 4) { BoxInfo.Text = ""; return; }
        var w = _pageBitmap?.PixelWidth ?? _page.FrameWidth;
        var h = _pageBitmap?.PixelHeight ?? _page.FrameHeight;
        var dx = (_working[0] - _orig[0]) * w;
        var dy = (_working[1] - _orig[1]) * h;
        var dw = ((_working[2] - _working[0]) - (_orig[2] - _orig[0])) * w;
        var dh = ((_working[3] - _working[1]) - (_orig[3] - _orig[1])) * h;
        var changed = Math.Abs(dx) > 0.5 || Math.Abs(dy) > 0.5 || Math.Abs(dw) > 0.5 || Math.Abs(dh) > 0.5;
        BoxInfo.Text = $"{_current.Name} · {(_q.No.Length > 0 ? _q.No : "?")} 题\n"
                       + $"框 x {_working[0]:0.000}–{_working[2]:0.000}，y {_working[1]:0.000}–{_working[3]:0.000}\n"
                       + (changed
                           ? $"相对原框：Δx {dx:+0;-0;0}px，Δy {dy:+0;-0;0}px，宽 {dw:+0;-0;0}px，高 {dh:+0;-0;0}px（未保存）"
                           : "与当前生效的框一致。");
    }

    private void UpdateBatchButtons()
    {
        var usable = _items.Count(i => i.HasAligned);
        var changed = _current is not null && _working.Length == 4 && !BoxEquals(_working, _orig);
        SameBoxAllButton.IsEnabled = !_busy && usable > 0;
        ShiftAllButton.IsEnabled = !_busy && usable > 1 && changed;
        ResetButton.IsEnabled = !_busy && _current is not null;
        SaveButton.IsEnabled = !_busy && _current is { HasAligned: true };

        SameBoxAllButton.Content = $"统一用此框（全部 {usable} 名学生）";
        if (_pageBitmap is not null && changed)
        {
            var w = _pageBitmap.PixelWidth;
            var h = _pageBitmap.PixelHeight;
            var dx = (_working[0] - _orig[0]) * w;
            var dy = (_working[1] - _orig[1]) * h;
            ShiftAllButton.Content = $"按本次位移平移全部（Δx {dx:+0;-0;0}，Δy {dy:+0;-0;0}px）";
        }
        else
        {
            ShiftAllButton.Content = "按本次位移平移全部学生";
        }
    }

    // ==================== 保存 / 批量 ====================

    private void SaveButton_Click(object sender, RoutedEventArgs e) => SaveCurrent(thenRefresh: true);

    private bool SaveCurrent(bool thenRefresh)
    {
        if (_current is null || _working.Length != 4) return false;
        if (!_current.HasAligned)
        {
            StatusText.Text = "这名学生没有校正图：请先对整页执行「重新切割」。";
            return false;
        }
        var box = ClampBox(_working);
        if (!RecutAndRemember(_current, box, out var error))
        {
            StatusText.Text = error;
            return false;
        }
        _working = (double[])box.Clone();
        _orig = (double[])box.Clone();
        _drafts[_current.Paper.Seq] = (double[])box.Clone();
        Redraw();
        UpdatePreview();
        UpdateBoxInfo();
        UpdateBatchButtons();
        StatusText.Text = $"{_current.Name} 的 {_q.No} 题已按新框重切。";
        if (thenRefresh) _current.RefreshStatus();
        return true;
    }

    private void SameBoxAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null || _working.Length != 4) return;
        var targets = _items.Where(i => i.HasAligned).ToList();
        if (targets.Count == 0) return;
        var box = ClampBox(_working);
        if (MessageBox.Show(this,
                $"把当前框（{_q.No} 题）原样套用到这一页全部 {targets.Count} 名学生？\n\n"
                + "适合整页都系统性偏移的情况；每名学生会按同一个坐标重新切这一题。\n"
                + "其他题目不受影响。",
                "统一题框", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        ApplyToMany(targets, _ => (double[])box.Clone(), "统一题框");
    }

    private void ShiftAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null || _working.Length != 4) return;
        var targets = _items.Where(i => i.HasAligned).ToList();
        if (targets.Count == 0) return;

        var dx = _working[0] - _orig[0];
        var dy = _working[1] - _orig[1];
        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6)
        {
            StatusText.Text = "当前框没有移动：先在整页图上拖动一下，再套用位移。";
            return;
        }
        var w = _pageBitmap?.PixelWidth ?? _page.FrameWidth;
        var h = _pageBitmap?.PixelHeight ?? _page.FrameHeight;
        if (MessageBox.Show(this,
                $"把本次位移（Δx {dx * w:+0;-0;0}px，Δy {dy * h:+0;-0;0}px）套用到这一页全部 {targets.Count} 名学生？\n\n"
                + "每名学生会在自己当前的框上平移相同距离，保留各人的细微差异。\n"
                + "其他题目不受影响。",
                "批量平移这一题", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        // 以「当前学生保存的框」为基准算位移；其他人各自平移同样的距离
        ApplyToMany(targets, paper =>
        {
            var b = BoxOf(paper);
            return MoveBox(b, dx, dy);
        }, "批量平移");
    }

    private void ApplyToMany(List<StudentCropItem> targets, Func<ReceivedPaper, double[]> boxFor, string what)
    {
        SetBusy(true);
        var ok = 0;
        var failed = new List<string>();
        try
        {
            StatusText.Text = $"正在{what}…";
            foreach (var item in targets)
            {
                var box = ClampBox(boxFor(item.Paper));
                if (RecutAndRemember(item, box, out var error))
                {
                    ok++;
                    item.RefreshStatus();
                }
                else
                {
                    failed.Add($"{item.Name}：{error}");
                }
            }
        }
        finally
        {
            SetBusy(false);
        }

        if (_current is not null)
        {
            _drafts[_current.Paper.Seq] = BoxOf(_current.Paper);
            _working = (double[])BoxOf(_current.Paper).Clone();
            _orig = (double[])BoxOf(_current.Paper).Clone();
            Redraw();
            UpdatePreview();
            UpdateBoxInfo();
            UpdateBatchButtons();
        }
        StatusText.Text = $"{what}完成：{ok} 名学生已重切"
                          + (failed.Count > 0 ? $"；{failed.Count} 名失败（{failed[0]}）" : "。");
    }

    /// <summary>重切一名学生并写入人工题框；成功返回 true。</summary>
    private bool RecutAndRemember(StudentCropItem item, double[] box, out string error)
    {
        error = "";
        try
        {
            SmallExamProcessor.RecutQuestion(_session, item.Paper, _q, box);
            var snap = item.Paper.QuestionSnaps.FirstOrDefault(s => s.Qid == _q.Qid);
            if (snap is null)
            {
                snap = new QuestionSnapResult { Qid = _q.Qid, No = _q.No, Box = (double[])box.Clone() };
                item.Paper.QuestionSnaps.Add(snap);
            }
            snap.Box = (double[])box.Clone();
            snap.Applied = true;
            snap.Manual = true;
            snap.Confidence = 1.0;
            snap.Note = "按题号微调";
            item.Box = (double[])box.Clone();
            item.Thumb = LoadImage(CropPath(item), 160);
            SmallExamStore.SaveSession(_session);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null || _q.Bbox.Length != 4) return;
        _working = (double[])_q.Bbox.Clone();
        _drafts[_current.Paper.Seq] = (double[])_working.Clone();
        Redraw();
        UpdatePreview();
        UpdateBoxInfo();
        UpdateBatchButtons();
        StatusText.Text = "已恢复为方案里的原始题框；点「保存并重切」才会真正裁切。";
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        StudentList.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy;
        SameBoxAllButton.IsEnabled = !busy;
        ShiftAllButton.IsEnabled = !busy;
        ResetButton.IsEnabled = !busy;
    }

    // ==================== 几何 ====================

    private static double[] MoveBox(double[] src, double dx, double dy)
    {
        var w = src[2] - src[0];
        var h = src[3] - src[1];
        var x1 = Math.Clamp(src[0] + dx, 0, Math.Max(0, 1 - w));
        var y1 = Math.Clamp(src[1] + dy, 0, Math.Max(0, 1 - h));
        return [x1, y1, x1 + w, y1 + h];
    }

    private static double[] ResizeBox(double[] src, int kind, double nx, double ny)
    {
        var x1 = src[0];
        var y1 = src[1];
        var x2 = src[2];
        var y2 = src[3];
        switch (kind)
        {
            case 0: x1 = nx; y1 = ny; break;
            case 1: y1 = ny; break;
            case 2: x2 = nx; y1 = ny; break;
            case 3: x2 = nx; break;
            case 4: x2 = nx; y2 = ny; break;
            case 5: y2 = ny; break;
            case 6: x1 = nx; y2 = ny; break;
            case 7: x1 = nx; break;
        }
        x1 = Clamp01(x1);
        y1 = Clamp01(y1);
        x2 = Clamp01(x2);
        y2 = Clamp01(y2);
        if (x2 - x1 < 0.004)
        {
            if (kind is 0 or 6 or 7) x1 = Math.Max(0, x2 - 0.004);
            else x2 = Math.Min(1, x1 + 0.004);
        }
        if (y2 - y1 < 0.004)
        {
            if (kind is 0 or 1 or 2) y1 = Math.Max(0, y2 - 0.004);
            else y2 = Math.Min(1, y1 + 0.004);
        }
        return [x1, y1, x2, y2];
    }

    private static double[] ClampBox(double[] b) =>
        [Clamp01(b[0]), Clamp01(b[1]), Math.Max(Clamp01(b[0]) + 0.002, Clamp01(b[2])),
         Math.Max(Clamp01(b[1]) + 0.002, Clamp01(b[3]))];

    private static bool BoxEquals(double[] a, double[] b) =>
        a.Length == 4 && b.Length == 4 &&
        Math.Abs(a[0] - b[0]) < 1e-6 && Math.Abs(a[1] - b[1]) < 1e-6 &&
        Math.Abs(a[2] - b[2]) < 1e-6 && Math.Abs(a[3] - b[3]) < 1e-6;

    private static double Clamp01(double v) => Math.Clamp(v, 0, 1);

    // ==================== 窗口按钮 ====================

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>左侧列表的一行：一名学生 + 这道题的切图缩略图。</summary>
    public sealed class StudentCropItem : INotifyPropertyChanged
    {
        public required string Key { get; init; }
        public required SmallExamStudentRow Row { get; init; }
        public required ReceivedPaper Paper { get; init; }
        public required string Qid { get; init; }
        public required string Name { get; init; }
        public required string AlignedPath { get; init; }
        public double[] Box { get; set; } = [];

        public bool HasAligned => AlignedPath.Length > 0 && File.Exists(AlignedPath);

        private BitmapSource? _thumb;
        public BitmapSource? Thumb
        {
            get => _thumb;
            set { _thumb = value; Notify(nameof(Thumb)); }
        }

        private string _status = "";
        public string Status
        {
            get => _status;
            set { _status = value; Notify(nameof(Status)); }
        }

        /// <summary>人工调整过的标记。</summary>
        public string Mark => Paper.QuestionSnaps.Any(s => s.Qid == Qid && s.Manual) ? "人工" : "";

        public void RefreshStatus()
        {
            Notify(nameof(Status));
            Notify(nameof(Mark));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
