using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 讲题拍题的「云中继」：手机不在同一 WiFi 时，照片先传到校园服务器暂存，
/// 电脑每 2 秒拉回本机，落到 lesson-import 后交给讲题窗口识别。
/// <para>
/// 只在老师点「手机拍题」且已登录校园账号时开启；不点就不产生云端数据。
/// 同网时二维码会先分流到局域网 /lesson，照片不经过云端。
/// </para>
/// </summary>
internal sealed class LessonRelay
{
    private readonly SmallExamServer _server;
    private readonly Func<byte[], string, LessonPhoto> _deliver;
    private readonly Action<string>? _deliverText;
    private readonly string _snapshotKind;
    private CancellationTokenSource? _cts;
    private string _key = "";
    private readonly object _gate = new();

    public string Url { get; private set; } = "";
    public string Status { get; private set; } = "";

    public LessonRelay(SmallExamServer server, Func<byte[], string, LessonPhoto>? deliver = null,
        Action<string>? deliverText = null, string snapshotKind = "lesson")
    {
        _server = server;
        _deliver = deliver ?? server.DeliverLessonPhoto;
        _deliverText = deliverText;
        _snapshotKind = string.IsNullOrWhiteSpace(snapshotKind) ? "lesson" : snapshotKind.Trim();
    }

    /// <summary>开启（或复用）拍题中继；失败时返回空串并写 <see cref="Status"/>。</summary>
    public async Task<string> EnsureStartedAsync(string lanUrl, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_key.Length > 0 && Url.Length > 0) return Url;
        }
        Stop();
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            Status = "未登录校园账号，只能同一 Wi-Fi 拍题";
            return "";
        }

        try
        {
            var (ok, err, data) = await CampusAuth.Shared.PostJsonAsync(
                "/relay/open",
                new { snapshot = new { kind = _snapshotKind }, lan = lanUrl ?? "" },
                ct);
            if (!ok || !data.TryGetProperty("key", out var kEl))
            {
                Status = "外网中继开启失败：" + (err.Length > 0 ? CampusAuth.ErrorText(err) : "服务器没有返回 key");
                return "";
            }
            var key = kEl.GetString() ?? "";
            if (key.Length == 0)
            {
                Status = "外网中继开启失败：服务器没有返回 key";
                return "";
            }

            var cts = new CancellationTokenSource();
            var link = data.TryGetProperty("link", out var lEl) ? (lEl.GetString() ?? "") : "";
            lock (_gate)
            {
                _key = key;
                _cts = cts;
                Url = CampusAuth.Shared.ServerBase + (link.Length > 0 ? link : "/api/r/" + key);
                Status = "外网中继已开启";
            }
            SmallExamServer.LogUi("[拍题中继] 已开启：" + Url);
            _ = Task.Run(() => PullLoopAsync(key, cts.Token));
            return Url;
        }
        catch (Exception ex)
        {
            Status = "外网中继开启失败：" + ex.Message;
            SmallExamServer.LogUi("[拍题中继] 开启失败：" + ex.Message);
            return "";
        }
    }

    /// <summary>停止拉取并通知服务器删除暂存（尽力而为，不阻塞界面）。</summary>
    public void Stop()
    {
        string key;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            key = _key;
            cts = _cts;
            _key = "";
            _cts = null;
            Url = "";
            Status = "";
        }
        try { cts?.Cancel(); } catch { }
        if (key.Length > 0)
            _ = Task.Run(async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await CampusAuth.Shared.PostJsonAsync($"/relay/{key}/close", new { }, timeout.Token);
                }
                catch { }
            });
    }

    private bool Active(string key)
    {
        lock (_gate) return _key == key;
    }

    private async Task PullLoopAsync(string key, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && Active(key))
            {
                await Task.Delay(2000, ct);
                if (!Active(key)) return;
                await PullOnceAsync(key, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SmallExamServer.LogUi("[拍题中继] 拉取异常：" + ex.Message);
        }
    }

    private async Task PullOnceAsync(string key, CancellationToken ct)
    {
        var (ok, _err, data) = await CampusAuth.Shared.GetJsonAsync($"/relay/{key}/pull", ct);
        if (!ok || !data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return;

        var results = new List<object>();
        foreach (var it in items.EnumerateArray())
        {
            var id = it.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
            if (id.Length == 0) continue;
            try
            {
                var b64 = it.TryGetProperty("data_b64", out var bEl) ? (bEl.GetString() ?? "") : "";
                var bytes = Convert.FromBase64String(b64);
                var kind = it.TryGetProperty("kind", out var kEl) ? (kEl.GetString() ?? "") : "";
                if (string.Equals(kind, "text", StringComparison.OrdinalIgnoreCase))
                {
                    if (_deliverText is null)
                    {
                        results.Add(new { id, seq = 0, error = "当前窗口不支持手机打字" });
                        continue;
                    }
                    var text = Encoding.UTF8.GetString(bytes);
                    _deliverText(text);
                    results.Add(new { id, seq = 1 });
                    SmallExamServer.LogUi($"[拍题中继] 收到手机文字（{text.Length} 字）");
                    continue;
                }
                var photo = _deliver(bytes, ".jpg");
                results.Add(new { id, seq = photo.Seq });
                SmallExamServer.LogUi($"[拍题中继] 收到照片 #{photo.Seq}（{bytes.Length / 1024}KB）");
            }
            catch (Exception ex)
            {
                results.Add(new { id, seq = 0, error = ex.Message });
                SmallExamServer.LogUi("[拍题中继] 入库失败：" + ex.Message);
            }
        }
        if (results.Count > 0)
            await CampusAuth.Shared.PostJsonAsync($"/relay/{key}/ack", new { results }, ct);
    }
}
