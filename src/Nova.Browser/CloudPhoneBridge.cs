using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 手机「云端兜底」：手机不在同一 WiFi 时，输入 / 遥控 / 小考拍照仍可用。
/// <para>
/// 电脑登录校园账号后向云端登记一个连接码，并每 2 秒取一次手机发来的命令，
/// 当前输入框/课件状态随轮询一起上报。局域网可用时一切照旧，这里只是兜底。
/// </para>
/// </summary>
public static class CloudPhoneBridge
{
    private static DispatcherTimer? _timer;
    private static string _key = "";
    private static bool _busy;
    private static DateTime _lastOpenTry = DateTime.MinValue;
    private static DateTime _lastPollOk = DateTime.MinValue;
    /// <summary>本地投递编号 → 云端命令（id + 收取时间），等 PhoneInputHub 给出结果后回报。</summary>
    private static readonly Dictionary<long, (string Id, DateTime At)> Pending = new();

    /// <summary>当前连接码（空 = 还没登记成功；扫码时回退到纯局域网地址）。</summary>
    public static string Key => _key;

    /// <summary>手机经云端传上来的照片：JPEG 字节 + 通道（board = 板书，review = 讲评）。在 UI 线程触发。</summary>
    public static event Action<byte[], string>? PhotoReceived;

    /// <summary>本机局域网拍照页（板书手机拍照）；手机与电脑同网时云端会直接把它跳过去，不经公网。</summary>
    public static string PhotoLanUrl { get; set; } = "";

    public static bool Online => (DateTime.UtcNow - _lastPollOk).TotalSeconds < 15;

    public static void Start()
    {
        if (_timer != null) return;
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _timer.Tick += async (_, _) => await TickAsync();
        _timer.Start();
    }

    /// <summary>扫码前确保连接码可用；失败时返回空串，调用方回退到局域网总入口。</summary>
    public static async Task<string> EnsureKeyAsync(int timeoutMs = 3000)
    {
        if (_key.Length > 0) return _key;
        var open = OpenAsync();
        var done = await Task.WhenAny(open, Task.Delay(Math.Max(500, timeoutMs)));
        if (ReferenceEquals(done, open))
        {
            try { await open; } catch { /* 网络异常：回退局域网 */ }
        }
        return _key;
    }

    private static async Task TickAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (!CampusAuth.Shared.IsLoggedIn) { Reset(); return; }
            if (_key.Length == 0)
            {
                // 未登录/断网时别把服务器打爆：最多 10 秒试一次
                if (DateTime.UtcNow - _lastOpenTry > TimeSpan.FromSeconds(10)) await OpenAsync();
                return;
            }
            await PollAsync();
            await FlushReportsAsync();
        }
        catch { /* 下个周期再试 */ }
        finally { _busy = false; }
    }

    private static async Task OpenAsync()
    {
        _lastOpenTry = DateTime.UtcNow;
        var campus = CampusAuth.Shared;
        if (!campus.IsLoggedIn || string.IsNullOrEmpty(campus.ServerBase)) return;
        var account = string.IsNullOrEmpty(campus.RealName) ? campus.Phone : campus.RealName;
        var (ok, _, data) = await campus.PostJsonAsync("/bridge/open", new
        {
            device_id = "nova-" + Environment.MachineName,
            name = Environment.MachineName,
            account,
            lan = LanUrl(),
        });
        if (!ok || !data.TryGetProperty("key", out var k)) return;
        var key = k.GetString() ?? "";
        if (key.Length == 0) return;
        _key = key;
        _lastPollOk = DateTime.UtcNow;
    }

    /// <summary>局域网总入口（手机端总入口已启动才有）；没有就留空，云端页只显示跨网功能。</summary>
    private static string LanUrl()
    {
        try
        {
            return SmallExamServer.Shared.Port > 0 ? MobileHub.Url : "";
        }
        catch { return ""; }
    }

    private static async Task PollAsync()
    {
        var campus = CampusAuth.Shared;
        var relay = SmallExamRelay.CurrentUrl;
        var remote = RemoteControlHub.ActiveToken.Length > 0 ? "1" : "0";
        var path = "/bridge/poll?k=" + Uri.EscapeDataString(_key)
                   + "&relay=" + Uri.EscapeDataString(relay)
                   + "&remote=" + remote
                   + "&photo_lan=" + Uri.EscapeDataString(PhotoLanUrl);
        var (ok, err, data) = await campus.GetJsonAsync(path);
        if (!ok)
        {
            if (err is "bridge_not_found" or "invalid_token" or "forbidden") _key = "";
            return;
        }
        _lastPollOk = DateTime.UtcNow;
        if (!data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return;
        foreach (var it in items.EnumerateArray())
        {
            var id = it.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
            var kind = it.TryGetProperty("kind", out var kindEl) ? (kindEl.GetString() ?? "") : "";
            if (id.Length == 0) continue;
            if (kind == "text")
            {
                var text = it.TryGetProperty("text", out var tEl) ? (tEl.GetString() ?? "") : "";
                var local = PhoneInputHub.Accept(PhoneInputHub.Token, text);
                if (local <= 0) QueueReport(id, false, "电脑端输入队列已满");
                else lock (Pending) Pending[local] = (id, DateTime.UtcNow);
            }
            else if (kind == "key")
            {
                var cmd = it.TryGetProperty("c", out var cEl) ? (cEl.GetString() ?? "") : "";
                var token = RemoteControlHub.ActiveToken;
                var done = token.Length > 0 && RemoteControlHub.Accept(token, cmd);
                QueueReport(id, done, done ? "已执行" : "电脑上没有正在播放的课件");
            }
            else if (kind == "photo")
            {
                // 手机跨网拍的照（板书 / 讲评）：交给窗口处理，窗口自己贴到黑板或加入讲评
                var ch = it.TryGetProperty("ch", out var chEl) ? (chEl.GetString() ?? "board") : "board";
                var b64 = it.TryGetProperty("data_b64", out var bEl) ? (bEl.GetString() ?? "") : "";
                var handler = PhotoReceived;
                if (handler is null)
                {
                    QueueReport(id, false, "电脑上没有正在接收照片的窗口");
                    continue;
                }
                try
                {
                    var bytes = Convert.FromBase64String(b64);
                    var app = System.Windows.Application.Current;
                    if (app is null) { QueueReport(id, false, "电脑端还没准备好"); continue; }
                    _ = app.Dispatcher.BeginInvoke(new Action(() => handler(bytes, ch)));
                    QueueReport(id, true, "已收到");
                }
                catch
                {
                    QueueReport(id, false, "照片解析失败");
                }
            }
        }
    }

    /// <summary>把 PhoneInputHub 的投递结果回报给云端，手机页据此显示「已填入 / 没找到输入框」。</summary>
    private static async Task FlushReportsAsync()
    {
        var done = new List<(string Id, bool Ok, string Msg)>();
        lock (Pending)
        {
            foreach (var kv in Pending.ToList())
            {
                var st = PhoneInputHub.Status(kv.Key);
                var bar = st.IndexOf('|');
                var code = bar > 0 ? st[..bar] : st;
                var msg = bar > 0 ? st[(bar + 1)..] : "";
                if (code is "done" or "failed")
                {
                    done.Add((kv.Value.Id, code == "done", msg));
                    Pending.Remove(kv.Key);
                }
                else if (DateTime.UtcNow - kv.Value.At > TimeSpan.FromSeconds(20))
                {
                    done.Add((kv.Value.Id, false, "电脑没有响应"));
                    Pending.Remove(kv.Key);
                }
            }
        }
        foreach (var d in done)
        {
            try { await CampusAuth.Shared.PostJsonAsync("/bridge/report", new { key = _key, id = d.Id, ok = d.Ok, msg = d.Msg }); }
            catch { }
        }
    }

    private static void QueueReport(string id, bool ok, string msg)
        => _ = ReportAsync(id, ok, msg);

    private static async Task ReportAsync(string id, bool ok, string msg)
    {
        try { await CampusAuth.Shared.PostJsonAsync("/bridge/report", new { key = _key, id, ok, msg }); }
        catch { }
    }

    private static void Reset()
    {
        _key = "";
        _lastPollOk = DateTime.MinValue;
        lock (Pending) Pending.Clear();
    }
}
