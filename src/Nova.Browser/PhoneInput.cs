using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Nova.Browser.Controls;

namespace Nova.Browser;

/// <summary>手机端发来的一条文字（电脑端 300 ms 内取走并填入焦点输入框）。</summary>
public sealed record PhoneInputItem(long Id, string Text);

/// <summary>
/// 手机当键盘：手机页把文字投进队列，电脑端取走填入当前输入框。
/// 口令固定在整个 Nova 进程生命周期内，扫码一次即可一直用；窗口关闭不影响接收。
/// </summary>
public static class PhoneInputHub
{
    private static readonly object Gate = new();
    private static readonly Queue<PhoneInputItem> Queue = new();
    private static readonly Dictionary<long, string> Results = new(); // id → "done|目标" / "failed|原因"
    private static readonly Queue<long> ResultOrder = new();
    private static readonly string TokenValue = Guid.NewGuid().ToString("N")[..10];
    private static string _lastText = "";
    private static string _lastTarget = "";
    private static DateTime _lastAt;
    private static int _sentCount;
    private static long _seq;

    public static string Token => TokenValue;

    public static bool IsValid(string token) =>
        token.Length > 0 && string.Equals(token, TokenValue, StringComparison.Ordinal);

    public static int SentCount
    {
        get { lock (Gate) return _sentCount; }
    }

    public static (string Text, string Target, DateTime At) Last
    {
        get { lock (Gate) return (_lastText, _lastTarget, _lastAt); }
    }

    /// <summary>手机端提交文字；返回 0 表示口令失效或内容为空，否则返回本次投递编号。</summary>
    public static long Accept(string token, string text)
    {
        if (!IsValid(token)) return 0;
        text = (text ?? "").Replace("\r\n", "\n");
        if (text.Trim().Length == 0) return 0;
        if (text.Length > 4000) text = text[..4000];
        lock (Gate)
        {
            if (Queue.Count >= 32) return 0;
            var id = ++_seq;
            Queue.Enqueue(new PhoneInputItem(id, text));
            Results[id] = "pending|正在查找输入框";
            ResultOrder.Enqueue(id);
            while (ResultOrder.Count > 32) Results.Remove(ResultOrder.Dequeue());
            return id;
        }
    }

    public static PhoneInputItem? Take()
    {
        lock (Gate) return Queue.Count > 0 ? Queue.Dequeue() : null;
    }

    /// <summary>投递状态："pending|…" / "done|已填入的位置" / "failed|原因"。</summary>
    public static string Status(long id)
    {
        lock (Gate) return Results.TryGetValue(id, out var s) ? s : "unknown|";
    }

    /// <summary>电脑端填入完成后回报，供二维码窗口与手机页显示状态。</summary>
    public static void Report(long id, string text, string target, bool ok)
    {
        lock (Gate)
        {
            _lastText = text;
            _lastTarget = target;
            _lastAt = DateTime.Now;
            if (ok) _sentCount++;
            if (ResultOrder.Contains(id))
                Results[id] = ok ? "done|" + target : "failed|" + target;
        }
    }
}

/// <summary>
/// 接收手机文字并填入"Nova 当前焦点输入框"。
/// - 记录最近获得焦点的 WPF 输入框（TextBox / RichTextBox）；
/// - 记录最近获得焦点的网页输入框（由 <see cref="BrowserTab"/> 的 focusin 脚本上报）；
/// - 两者取更近的一个；网页失败再退回 WPF，反之亦然。
/// </summary>
public static class PhoneInputService
{
    private static bool _initialized;
    private static WeakReference<TextBoxBase>? _wpf;
    private static string _wpfName = "";
    private static DateTime _wpfAt = DateTime.MinValue;
    private static WeakReference<BrowserTab>? _web;
    private static DateTime _webAt = DateTime.MinValue;

    /// <summary>没有网页焦点记录时的兜底（主窗口当前标签）。</summary>
    public static Func<BrowserTab?>? WebFallback { get; set; }

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        EventManager.RegisterClassHandler(typeof(TextBox), Keyboard.GotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler(OnTextFocus), true);
        EventManager.RegisterClassHandler(typeof(RichTextBox), Keyboard.GotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler(OnTextFocus), true);

        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300),
        };
        timer.Tick += (_, _) => Pump();
        timer.Start();
    }

    private static void OnTextFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBoxBase box) return;
        if (!box.IsVisible || !box.IsEnabled || box.IsReadOnly) return;
        _wpf = new WeakReference<TextBoxBase>(box);
        _wpfAt = DateTime.UtcNow;
        var title = Window.GetWindow(box)?.Title ?? "";
        _wpfName = string.IsNullOrWhiteSpace(title) ? "Nova 输入框" : $"Nova 输入框（{title}）";
    }

    /// <summary>网页里点进输入框时由 BrowserTab 上报。</summary>
    public static void NoteWebInputFocused(BrowserTab tab)
    {
        _web = new WeakReference<BrowserTab>(tab);
        _webAt = DateTime.UtcNow;
    }

    private static async void Pump()
    {
        while (PhoneInputHub.Take() is { } item)
        {
            var (ok, target) = await DeliverAsync(item.Text);
            PhoneInputHub.Report(item.Id, item.Text, target, ok);
            if (!ok)
                Recording.RecordingToastWindow.ShowInfo("手机输入未送达",
                    "请先在网页或 Nova 窗口里点一下要填写的输入框，再从手机发送。");
        }
    }

    private static async Task<(bool Ok, string Target)> DeliverAsync(string text)
    {
        var box = CurrentWpfBox();
        var tab = CurrentWebTab();
        var preferWeb = _webAt > _wpfAt;

        if (preferWeb && tab != null && await TryWebAsync(tab, text)) return (true, "网页输入框");
        if (box != null && TryWpf(box, text)) return (true, _wpfName);
        if (tab != null && await TryWebAsync(tab, text)) return (true, "网页输入框");
        return (false, "没有可用输入框");
    }

    private static TextBoxBase? CurrentWpfBox()
    {
        if (_wpf is null || !_wpf.TryGetTarget(out var box)) return null;
        if (!box.IsLoaded || !box.IsVisible || !box.IsEnabled || box.IsReadOnly) return null;
        return Window.GetWindow(box) == null ? null : box;
    }

    private static BrowserTab? CurrentWebTab()
    {
        if (_web is not null && _web.TryGetTarget(out var tab) && tab.IsLoaded) return tab;
        return WebFallback?.Invoke();
    }

    private static bool TryWpf(TextBoxBase box, string text)
    {
        try
        {
            Window.GetWindow(box)?.Activate();
            box.Focus();

            if (box is TextBox tb)
            {
                var start = tb.SelectionStart;
                tb.SelectedText = text;
                tb.Select(start + text.Length, 0);
                return true;
            }

            if (box is RichTextBox rtb)
            {
                rtb.Selection.Text = text;
                rtb.CaretPosition = rtb.Selection.End;
                return true;
            }
        }
        catch { /* 输入框已销毁等情况：交给下一目标 */ }
        return false;
    }

    private static async Task<bool> TryWebAsync(BrowserTab tab, string text)
    {
        try { return await tab.InsertTextAtFocusAsync(text); }
        catch { return false; }
    }
}
