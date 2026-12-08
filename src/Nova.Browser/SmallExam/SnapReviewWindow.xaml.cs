using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 「存疑题确认/微调」窗口：左边整页校正图 + 全部题框，右边题目列表与当前切图。
/// 老师可确认自动框，或拖动/缩放后只重切这一题；所有人工结果写入 session.json。
/// </summary>
public partial class SnapReviewWindow : Window
{
    private readonly SmallExamSession _session;
    private ReceivedPaper _paper = null!;
    private ExamPage _page = null!;
    private BitmapImage? _bitmap;
    private bool _canRecut;
    private readonly List<SnapQuestionItem> _items = [];
    private readonly Dictionary<string, double[]> _boxes = new(StringComparer.Ordinal);
    /// <summary>每题未保存的编辑草稿：切换题目时不丢改动，保存后才写回 _boxes。</summary>
    private readonly Dictionary<string, double[]> _drafts = new(StringComparer.Ordinal);

    /// <summary>可跳转的「存疑答卷」队列：同一场次里仍有低置信度题框的页。</summary>
    private List<ReceivedPaper> _queue = [];
    private int _queueIndex = -1;

    private ExamQuestion? _selected;
    private double[] _working = [];
    private double[] _dragOrig = [];
    private double _viewScale = 1;
    private double _dispW, _dispH;
    private bool _fitMode = true;

    private int _dragMode;       // 1 = 移动，2 = 缩放
    private int _resizeKind;     // 0..7 = TL,T,TR,R,BR,B,BL,L
    private Point _dragStart;
    private readonly List<(Rect Rect, int Kind)> _handles = [];
    private bool _busy;

    private static readonly Brush NormalStroke = Frozen(Color.FromRgb(0x7F, 0x8E, 0xA3));
    private static readonly Brush LowStroke = Frozen(Color.FromRgb(0xE0, 0x91, 0x3A));
    private static readonly Brush ManualStroke = Frozen(Color.FromRgb(0x2F, 0xA9, 0x6F));
    private static readonly Brush SelStroke = Frozen(Color.FromRgb(0x4C, 0x8D, 0xFF));
    private static readonly Brush SelFill = Frozen(Color.FromArgb(0x26, 0x4C, 0x8D, 0xFF));

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <param name="session">当前场次。</param>
    /// <param name="paper">先打开哪一份答卷。</param>
    /// <param name="focusQid">先选中哪一题（可为空：优先选存疑题）。</param>
    /// <param name="owner">父窗口。</param>
    /// <param name="peers">「上一名/下一名存疑」用的候选答卷；为空时用整场答卷。</param>
    public SnapReviewWindow(SmallExamSession session, ReceivedPaper paper, string? focusQid, Window owner,
        IReadOnlyList<ReceivedPaper>? peers = null)
    {
        InitializeComponent();
        Owner = owner;
        _session = session;

        // 队列：场次里仍有存疑题框的答卷，按班级/学号/页码排好。
        // 老师改完一份直接点「下一名存疑」，不用关窗再去列表里找下一行。
        _queue = (peers ?? session.Papers)
            .Where(p => p.LowSnapCount > 0 || p.Seq == paper.Seq)
            .GroupBy(p => p.Seq).Select(g => g.First())
            .OrderBy(p => p.ClassName, StringComparer.CurrentCulture)
            .ThenBy(p => StudentNoValue(p.StudentNo))
            .ThenBy(p => p.StudentName, StringComparer.CurrentCulture)
            .ThenBy(p => p.PageNo)
            .ToList();
        _queueIndex = _queue.FindIndex(p => p.Seq == paper.Seq);

        LoadPaper(paper, focusQid);

        Loaded += (_, _) =>
        {
            if (_bitmap is not null)
                Dispatcher.BeginInvoke(new Action(FitToView), DispatcherPriority.Loaded);
        };
        SizeChanged += (_, _) =>
        {
            if (_fitMode && _bitmap is not null)
                Dispatcher.BeginInvoke(new Action(FitToView), DispatcherPriority.Loaded);
        };
    }

    private static int StudentNoValue(string no) =>
        int.TryParse(no, out var n) ? n : int.MaxValue;

    /// <summary>把窗口切到另一份答卷（同一页/可不同页），保留窗口本身不关。</summary>
    private void LoadPaper(ReceivedPaper paper, string? focusQid)
    {
        _paper = paper;
        _page = _session.Plan.PageAt(paper.PageNo)
            ?? throw new InvalidOperationException($"方案里没有第 {paper.PageNo} 页。");

        _items.Clear();
        _boxes.Clear();
        _drafts.Clear();
        _selected = null;
        _working = [];
        _dragOrig = [];
        _dragMode = 0;
        _bitmap = null;
        _fitMode = true;

        // 先清空画面：否则没有选中行时会残留上一份答卷的整页图
        PageImage.Source = null;
        BoxLayer.Children.Clear();
        _handles.Clear();
        PreviewImage.Source = null;
        Host.Width = 0;
        Host.Height = 0;
        BoxInfo.Text = "";

        TitleText.Text = $"题框确认与微调 · {paper.WhoText} · 第{paper.PageNo}页";

        var alignedPath = SmallExamStore.AlignedPath(_session.Id, paper.Seq);
        _canRecut = File.Exists(alignedPath);
        HintText.Text = _canRecut
            ? "橙色 = 自动切框存疑；确认无误或微调后，警告会立即消失。"
            : "校正图不存在：只能确认，不能重切。请关窗后先对这一页执行「重新切割」。";
        if (_canRecut)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(alignedPath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                _bitmap = bmp;
            }
            catch (Exception ex)
            {
                _canRecut = false;
                HintText.Text = "校正图读取失败：" + ex.Message;
            }
        }

        foreach (var q in _page.Questions)
        {
            var snap = paper.QuestionSnaps.FirstOrDefault(s => s.Qid == q.Qid);
            var box = snap is { Box.Length: 4 }
                ? (double[])snap.Box.Clone()
                : (q.Bbox.Length == 4 ? (double[])q.Bbox.Clone() : [0, 0, 1, 1]);
            _boxes[q.Qid] = box;
            _drafts[q.Qid] = (double[])box.Clone();
            _items.Add(new SnapQuestionItem
            {
                Q = q,
                Snap = snap,
                Box = box,
                IsLow = snap?.Low ?? false,
                IsManual = snap?.Manual ?? false,
            });
        }
        QuestionList.ItemsSource = null;
        QuestionList.ItemsSource = _items;

        var pick = _items.FirstOrDefault(i => i.Q.Qid == focusQid)
                   ?? _items.FirstOrDefault(i => i.IsLow)
                   ?? _items.FirstOrDefault();
        if (pick is not null) QuestionList.SelectedItem = pick;

        SaveButton.IsEnabled = _canRecut;
        UpdateNav();
        UpdateBatchConfirm();

        if (IsLoaded)
            Dispatcher.BeginInvoke(new Action(FitToView), DispatcherPriority.Loaded);
    }

    // ── 存疑队列 ──

    private void UpdateNav()
    {
        var n = _queue.Count;
        var show = n > 1;
        PrevSuspectButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        NextSuspectButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        NavText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PrevSuspectButton.IsEnabled = show && !_busy && _queueIndex > 0;
        NextSuspectButton.IsEnabled = show && !_busy && _queueIndex >= 0 && _queueIndex < n - 1;
        NavText.Text = show ? $"{Math.Max(0, _queueIndex) + 1} / {n}" : "";
    }

    private void PrevSuspect_Click(object sender, RoutedEventArgs e) => MoveSuspect(-1);
    private void NextSuspect_Click(object sender, RoutedEventArgs e) => MoveSuspect(1);

    private void MoveSuspect(int delta)
    {
        if (_busy || _queue.Count < 2) return;
        var j = Math.Clamp(_queueIndex + delta, 0, _queue.Count - 1);
        if (j == _queueIndex) return;
        var saved = SaveDirtyDrafts();
        _queueIndex = j;
        LoadPaper(_queue[j], null);
        StatusText.Text = saved > 0
            ? $"上一份的 {saved} 处改动已自动保存；当前第 {_queueIndex + 1} / {_queue.Count} 份存疑答卷。"
            : $"当前第 {_queueIndex + 1} / {_queue.Count} 份存疑答卷。";
    }

    private void UpdateBatchConfirm()
    {
        var low = _items.Count(i => i.IsLow && !i.IsManual);
        ConfirmAllButton.Visibility = low > 0 ? Visibility.Visible : Visibility.Collapsed;
        ConfirmAllButton.Content = $"全部确认本页存疑（{low} 题）";
        ConfirmAllButton.IsEnabled = low > 0 && !_busy;
    }

    /// <summary>把所有未保存的改动一次写回（切换答卷/关窗前调用）。</summary>
    private int SaveDirtyDrafts()
    {
        var n = 0;
        foreach (var item in _items)
        {
            if (!_drafts.TryGetValue(item.Q.Qid, out var draft)) continue;
            if (!_boxes.TryGetValue(item.Q.Qid, out var saved) || BoxEquals(draft, saved)) continue;
            if (CommitBox(item.Q, draft, "人工调整", out _)) n++;
        }
        if (n > 0) SmallExamStore.SaveSession(_session);
        return n;
    }

    // ── 视图 ──

    private void FitToView()
    {
        if (_bitmap is null) return;
        PageScroll.UpdateLayout();
        var vw = PageScroll.ViewportWidth;
        var vh = PageScroll.ViewportHeight;
        if (vw <= 1) vw = Math.Max(320, ActualWidth - 380);
        if (vh <= 1) vh = Math.Max(320, ActualHeight - 120);
        var s = Math.Min(vw / _bitmap.PixelWidth, vh / _bitmap.PixelHeight) * 0.98;
        _viewScale = Math.Clamp(s, 0.05, 8.0);
        _fitMode = true;
        ApplyDisplay();
    }

    private void ApplyDisplay()
    {
        if (_bitmap is null) return;
        _dispW = Math.Max(80, _bitmap.PixelWidth * _viewScale);
        _dispH = Math.Max(80, _bitmap.PixelHeight * _viewScale);
        Host.Width = _dispW;
        Host.Height = _dispH;
        PageImage.Width = _dispW;
        PageImage.Height = _dispH;
        PageImage.Source = _bitmap;
        Redraw();
    }

    private void SetZoom(double scale)
    {
        if (_bitmap is null) return;
        _viewScale = Math.Clamp(scale, 0.05, 8.0);
        _fitMode = false;
        ApplyDisplay();
    }

    private void PageScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_bitmap is null) return;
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
        var ns = Math.Clamp(old * factor, 0.05, 8.0);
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

    // ── 画框 ──

    private void Redraw()
    {
        BoxLayer.Children.Clear();
        _handles.Clear();
        if (_bitmap is null) return;

        foreach (var item in _items)
        {
            var isSel = ReferenceEquals(item.Q, _selected);
            var box = _drafts.TryGetValue(item.Q.Qid, out var draft) ? draft : item.Box;
            var brush = isSel ? SelStroke
                : item.IsManual ? ManualStroke
                : item.IsLow ? LowStroke
                : NormalStroke;
            var rect = new Rectangle
            {
                Stroke = brush,
                StrokeThickness = isSel ? 3 : item.IsLow ? 2.5 : 1.5,
                Fill = isSel ? SelFill : Brushes.Transparent,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(rect, box[0] * _dispW);
            Canvas.SetTop(rect, box[1] * _dispH);
            rect.Width = Math.Max(1, (box[2] - box[0]) * _dispW);
            rect.Height = Math.Max(1, (box[3] - box[1]) * _dispH);
            BoxLayer.Children.Add(rect);

            var label = new TextBlock
            {
                Text = item.Q.No,
                FontSize = 10,
                Foreground = brush,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(label, box[0] * _dispW + 2);
            Canvas.SetTop(label, Math.Max(0, box[1] * _dispH - 13));
            BoxLayer.Children.Add(label);
        }

        if (_selected is not null) DrawHandles(_working);
    }

    private void DrawHandles(double[] b)
    {
        var x1 = b[0] * _dispW;
        var y1 = b[1] * _dispH;
        var x2 = b[2] * _dispW;
        var y2 = b[3] * _dispH;
        var cx = (x1 + x2) / 2;
        var cy = (y1 + y2) / 2;
        var pts = new (double X, double Y, int Kind)[]
        {
            (x1, y1, 0), (cx, y1, 1), (x2, y1, 2), (x2, cy, 3),
            (x2, y2, 4), (cx, y2, 5), (x1, y2, 6), (x1, cy, 7),
        };
        foreach (var (x, y, kind) in pts)
        {
            const double size = 7;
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

    // ── 鼠标 ──

    private void Host_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_bitmap is null || _busy) return;
        Host.Focus();
        var p = e.GetPosition(Host);

        if (_selected is not null)
        {
            foreach (var (rect, kind) in _handles)
            {
                if (!Hit(rect, p)) continue;
                _dragMode = 2;
                _resizeKind = kind;
                _dragOrig = (double[])_working.Clone();
                Host.CaptureMouse();
                return;
            }
            if (InsideBox(_working, p, _dispW, _dispH))
            {
                _dragMode = 1;
                _dragStart = p;
                _dragOrig = (double[])_working.Clone();
                Host.CaptureMouse();
                return;
            }
        }

        var hit = _items.LastOrDefault(i =>
            InsideBox(ReferenceEquals(i.Q, _selected) ? _working : i.Box, p, _dispW, _dispH));
        if (hit is null) return;
        if (!ReferenceEquals(hit.Q, _selected)) QuestionList.SelectedItem = hit;
        _dragMode = 1;
        _dragStart = p;
        _dragOrig = (double[])_working.Clone();
        Host.CaptureMouse();
    }

    private void Host_MouseMove(object sender, MouseEventArgs e)
    {
        if (_bitmap is null) return;
        var p = e.GetPosition(Host);
        if (_dragMode == 1)
        {
            _working = MoveBox(_dragOrig, (p.X - _dragStart.X) / _dispW, (p.Y - _dragStart.Y) / _dispH);
            if (_selected is not null) _drafts[_selected.Qid] = _working;
            Redraw();
            UpdatePreview();
            UpdateInfo();
            return;
        }
        if (_dragMode == 2)
        {
            _working = ResizeBox(_dragOrig, _resizeKind, Clamp01(p.X / _dispW), Clamp01(p.Y / _dispH));
            if (_selected is not null) _drafts[_selected.Qid] = _working;
            Redraw();
            UpdatePreview();
            UpdateInfo();
            return;
        }

        var cursor = Cursors.Arrow;
        foreach (var (rect, kind) in _handles)
        {
            if (!Hit(rect, p)) continue;
            cursor = CursorFor(kind);
            break;
        }
        if (cursor == Cursors.Arrow && _selected is not null &&
            InsideBox(_working, p, _dispW, _dispH))
            cursor = Cursors.SizeAll;
        Host.Cursor = cursor;
    }

    private void Host_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == 0) return;
        _dragMode = 0;
        Host.ReleaseMouseCapture();
    }

    private void Host_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_bitmap is null) return;
        var p = e.GetPosition(Host);
        var hit = _items.LastOrDefault(i =>
            InsideBox(ReferenceEquals(i.Q, _selected) ? _working : i.Box, p, _dispW, _dispH));
        if (hit is not null) QuestionList.SelectedItem = hit;
    }

    private bool InsideBox(double[] b, Point p, double w, double h) =>
        b.Length == 4 &&
        p.X >= b[0] * w && p.X <= b[2] * w && p.Y >= b[1] * h && p.Y <= b[3] * h;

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

    // ── 键盘 ──

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_busy || _bitmap is null || _selected is null || !Host.IsKeyboardFocusWithin) return;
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
        _working = MoveBox(_working, dx / _bitmap.PixelWidth, dy / _bitmap.PixelHeight);
        _drafts[_selected.Qid] = _working;
        Redraw();
        UpdatePreview();
        UpdateInfo();
        e.Handled = true;
    }

    // ── 选择与预览 ──

    private void QuestionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QuestionList.SelectedItem is not SnapQuestionItem item) return;
        if (_selected is not null && _selected != item.Q)
            _drafts[_selected.Qid] = _working;      // 切换题目时保留未保存的草稿
        _selected = item.Q;
        _working = (_drafts.TryGetValue(item.Q.Qid, out var draft)
            ? (double[])draft.Clone()
            : (double[])_boxes[item.Q.Qid].Clone());
        _dragOrig = (double[])_working.Clone();
        Redraw();
        UpdatePreview();
        UpdateInfo();
        StatusText.Text = $"已选 {item.Q.No} 题；改动后点「保存并重切该题」。";
    }

    private void UpdatePreview()
    {
        if (_bitmap is null || _selected is null) { PreviewImage.Source = null; return; }
        var b = ClampBox(_working);
        var x = (int)Math.Floor(b[0] * _bitmap.PixelWidth);
        var y = (int)Math.Floor(b[1] * _bitmap.PixelHeight);
        var w = (int)Math.Ceiling((b[2] - b[0]) * _bitmap.PixelWidth);
        var h = (int)Math.Ceiling((b[3] - b[1]) * _bitmap.PixelHeight);
        x = Math.Clamp(x, 0, _bitmap.PixelWidth - 1);
        y = Math.Clamp(y, 0, _bitmap.PixelHeight - 1);
        w = Math.Clamp(w, 1, _bitmap.PixelWidth - x);
        h = Math.Clamp(h, 1, _bitmap.PixelHeight - y);
        var cropped = new CroppedBitmap(_bitmap, new Int32Rect(x, y, w, h));
        cropped.Freeze();
        PreviewImage.Source = cropped;
    }

    private void UpdateInfo()
    {
        if (_selected is null || !_boxes.TryGetValue(_selected.Qid, out var saved)) return;
        var item = _items.FirstOrDefault(i => i.Q.Qid == _selected.Qid);
        var conf = item?.Snap is null ? "—" : item.IsManual ? "人工确认" : $"{item.Snap.Confidence * 100:0}%";
        var changed = !BoxEquals(_working, saved);
        BoxInfo.Text = $"题号 {_selected.No} · 原置信度 {conf}" +
                       (changed ? " · 已改动（未保存）" : "") +
                       $"\n当前框 x {_working[0]:0.000}–{_working[2]:0.000}，y {_working[1]:0.000}–{_working[3]:0.000}";
    }

    // ── 保存 / 确认 / 重判 ──

    private void ConfirmButton_Click(object sender, RoutedEventArgs e) => Persist("人工确认");

    private void SaveButton_Click(object sender, RoutedEventArgs e) => Persist("人工调整");

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || !_boxes.TryGetValue(_selected.Qid, out var saved)) return;
        _working = (double[])saved.Clone();
        _drafts[_selected.Qid] = _working;
        Redraw();
        UpdatePreview();
        UpdateInfo();
        StatusText.Text = "已撤销未保存的改动。";
    }

    private bool Persist(string note)
    {
        if (_selected is null || _busy) return false;
        var q = _selected;
        var changed = !_boxes.TryGetValue(q.Qid, out var saved) || !BoxEquals(_working, saved);
        if (!CommitBox(q, _working, note, out var error))
        {
            MessageBox.Show(this, error, "无法保存", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        SmallExamStore.SaveSession(_session);
        UpdateInfo();
        UpdateBatchConfirm();
        StatusText.Text = changed
            ? $"{q.No} 题已{note}，切图已更新。"
            : $"{q.No} 题已{note}。";
        return true;
    }

    /// <summary>把一道题的框写回答卷：框变了才重切；同时记为人工确认（置信度 100%）。</summary>
    private bool CommitBox(ExamQuestion q, double[] box, string note, out string error)
    {
        error = "";
        var changed = !_boxes.TryGetValue(q.Qid, out var saved) || !BoxEquals(box, saved);
        if (changed && !_canRecut)
        {
            error = "校正图不存在，无法按新框重切。\n请先关窗，对整页执行「重新切割」，再回来微调。";
            return false;
        }
        if (changed)
        {
            try
            {
                SmallExamProcessor.RecutQuestion(_session, _paper, q, (double[])box.Clone());
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        var snap = EnsureSnap(q);
        snap.Box = (double[])box.Clone();
        snap.Applied = true;
        snap.Manual = true;
        snap.Confidence = 1.0;
        snap.Note = note;
        OrderSnaps();

        _boxes[q.Qid] = (double[])box.Clone();
        _drafts[q.Qid] = (double[])box.Clone();
        var item = _items.FirstOrDefault(i => i.Q.Qid == q.Qid);
        if (item is not null)
        {
            item.Snap = snap;
            item.Box = snap.Box;
            item.IsLow = false;
            item.IsManual = true;
            item.Refresh();
        }
        return true;
    }

    /// <summary>一键确认本页全部存疑题（不重切，只去掉「存疑」标记）。</summary>
    private void ConfirmAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var lows = _items.Where(i => i.IsLow && !i.IsManual).ToList();
        if (lows.Count == 0) return;
        if (MessageBox.Show(this,
                $"把本页 {lows.Count} 个存疑题框都标记为「确认无误」？\n\n"
                + "只做确认、不移动框；如果某道题明显切歪了，先选中它拖好再回来确认其余的。",
                "全部确认存疑题", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        var ok = 0;
        var failed = new List<string>();
        foreach (var item in lows)
        {
            // 有未保存的改动就按改动后的框确认（必要时重切）
            var box = _drafts.TryGetValue(item.Q.Qid, out var draft) ? draft : item.Box;
            if (CommitBox(item.Q, box, "批量确认", out var error)) ok++;
            else failed.Add($"{item.Q.No} 题：{error}");
        }
        if (ok > 0) SmallExamStore.SaveSession(_session);
        UpdateInfo();
        UpdateBatchConfirm();
        StatusText.Text = $"已确认本页 {ok} 个存疑题框"
                          + (failed.Count > 0 ? $"；{failed.Count} 个失败：{failed[0]}" : "。");
    }

    private async void RegradeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _busy) return;
        var changed = !_boxes.TryGetValue(_selected.Qid, out var saved) || !BoxEquals(_working, saved);
        if (changed && !Persist("人工调整")) return;

        var endpoint = AppSettings.LlmEndpoints.FirstOrDefault(x => x.Id == AppSettings.LlmMarkingEndpointId);
        var model = (endpoint?.Model ?? "").Trim();
        if (model.Length == 0) model = AppSettings.LlmMarkingModel.Trim();
        if (model.Length == 0)
        {
            StatusText.Text = "未配置阅卷模型：请先在「设置 → 本地 AI」里选择识图模型。";
            return;
        }

        var q = _selected;
        SetBusy(true);
        try
        {
            StatusText.Text = $"正在重阅 {q.No} 题…";
            var (ok, message) = await SmallExamGrader.RegradeQuestionAsync(
                _session, _paper, q, endpoint, model, CancellationToken.None);
            StatusText.Text = message;
            if (ok) SmallExamStore.SaveSession(_session);
        }
        catch (Exception ex)
        {
            StatusText.Text = "重阅失败：" + ex.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ConfirmButton.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy && _canRecut;
        RegradeButton.IsEnabled = !busy;
        ResetButton.IsEnabled = !busy;
        QuestionList.IsEnabled = !busy;
        UpdateNav();
        UpdateBatchConfirm();
    }

    private QuestionSnapResult EnsureSnap(ExamQuestion q)
    {
        var snap = _paper.QuestionSnaps.FirstOrDefault(s => s.Qid == q.Qid);
        if (snap is not null) return snap;
        snap = new QuestionSnapResult
        {
            Qid = q.Qid,
            No = q.No,
            Box = q.Bbox.Length == 4 ? (double[])q.Bbox.Clone() : [0, 0, 1, 1],
        };
        _paper.QuestionSnaps.Add(snap);
        return snap;
    }

    private void OrderSnaps()
    {
        var order = _page.Questions.Select(q => q.Qid).ToList();
        _paper.QuestionSnaps = _paper.QuestionSnaps
            .OrderBy(s => { var i = order.IndexOf(s.Qid); return i < 0 ? int.MaxValue : i; })
            .ToList();
    }

    // ── 几何 ──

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

    // ── 窗口按钮 ──

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>关窗前把没点保存的改动写回，避免白拖一通。</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_busy) SaveDirtyDrafts();
        base.OnClosing(e);
    }
}

/// <summary>右侧题目列表的一行。</summary>
public sealed class SnapQuestionItem : INotifyPropertyChanged
{
    public required ExamQuestion Q { get; init; }
    public QuestionSnapResult? Snap { get; set; }
    public double[] Box { get; set; } = [];
    public bool IsLow { get; set; }
    public bool IsManual { get; set; }

    public string NoText => $"{Q.No} 题";
    public string StatusText => IsManual ? "已人工确认" : IsLow ? "题框存疑" : Snap?.Applied == true ? "已吸附" : "自动框";
    public string NoteText => IsManual ? "人工确认/调整" : Snap?.Note ?? "";
    public string ConfText => IsManual ? "100%" : Snap is null ? "—" : $"{Snap.Confidence * 100:0}%";
    public string Kind => IsManual ? "ok" : IsLow ? "warn" : "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NoteText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ConfText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Kind)));
    }
}
