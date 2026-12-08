using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 小考「云中继」：手机不在教室 WiFi（用流量 / 别的网络）时，照片先传到校园服务器暂存，
/// 再由电脑端每 3 秒拉回归档——走的是本机原有的 <c>/ingest</c>，切题、判分、列表更新完全一致。
/// <para>
/// 只在老师点「外网二维码」时才开启：不点就不上传名册、不产生任何云端数据。
/// 未登录校园账号、没有切割方案、或手机与电脑本就在同一 WiFi 时都不需要它。
/// </para>
/// </summary>
internal sealed class SmallExamRelay
{
    private readonly SmallExamServer _server;
    private CancellationTokenSource? _cts;
    private string _sessionId = "";
    private string _key = "";
    private readonly object _gate = new();

    public string Url { get; private set; } = "";
    public string Status { get; private set; } = "";

    /// <summary>最近一个仍在使用的外网中继地址（空 = 当前没有小考在中继）；手机云端兜底页据此给拍照入口。</summary>
    public static string CurrentUrl { get; private set; } = "";

    public SmallExamRelay(SmallExamServer server) => _server = server;

    /// <summary>开启（或复用）当前场次的中继，返回手机可扫码的地址；失败时返回空串并写 <see cref="Status"/>。</summary>
    /// <param name="lanUrl">本机局域网上传地址；传入后服务器会生成「一张码」，同网直连、跨网自动走中继。</param>
    public async Task<string> EnsureStartedAsync(SmallExamSession session, string lanUrl = "", CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_sessionId == session.Id && Url.Length > 0) return Url;
        }
        Stop();
        if (session.Plan.PageCount <= 0)
        {
            Status = "这场考试还没有切割方案，外网中继用不了。";
            return "";
        }
        if (!CampusAuth.Shared.IsLoggedIn)
        {
            Status = "未登录校园账号，无法使用外网中继。";
            return "";
        }

        try
        {
            var (ok, err, data) = await CampusAuth.Shared.PostJsonAsync(
                "/relay/open",
                new { snapshot = BuildSnapshot(session), lan = lanUrl ?? "" },
                ct);
            if (!ok || !data.TryGetProperty("key", out var kEl))
            {
                Status = "开启失败：" + (err.Length > 0 ? CampusAuth.ErrorText(err) : "服务器没有返回 key");
                return "";
            }
            var key = kEl.GetString() ?? "";
            if (key.Length == 0)
            {
                Status = "开启失败：服务器没有返回 key";
                return "";
            }

            var cts = new CancellationTokenSource();
            var link = data.TryGetProperty("link", out var lEl) ? (lEl.GetString() ?? "") : "";
            lock (_gate)
            {
                _sessionId = session.Id;
                _key = key;
                _cts = cts;
                Url = CampusAuth.Shared.ServerBase + (link.Length > 0 ? link : "/api/r/" + key);
                Status = "已开启";
                CurrentUrl = Url;
            }
            SmallExamServer.LogUi($"[中继] 已开启：{Url}");
            _ = Task.Run(() => PullLoopAsync(session, key, cts.Token));
            return Url;
        }
        catch (Exception ex)
        {
            Status = "开启失败：" + ex.Message;
            SmallExamServer.LogUi("[中继] 开启失败：" + ex.Message);
            return "";
        }
    }

    /// <summary>停止拉取并通知服务器删除暂存（尽力而为，不阻塞界面）。</summary>
    public void Stop()
    {
        string key;
        string ownUrl;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            key = _key;
            ownUrl = Url;
            cts = _cts;
            _key = "";
            _cts = null;
            _sessionId = "";
            Url = "";
            Status = "";
        }
        if (ownUrl.Length > 0 && string.Equals(CurrentUrl, ownUrl, StringComparison.Ordinal)) CurrentUrl = "";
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

    private async Task PullLoopAsync(SmallExamSession session, string key, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(3000, ct);
                if (!ReferenceEquals(_server.Session, session)) return;   // 场次已切换
                await PullOnceAsync(session, key, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SmallExamServer.LogUi("[中继] 拉取异常：" + ex.Message);
        }
    }

    private async Task PullOnceAsync(SmallExamSession session, string key, CancellationToken ct)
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
                var seq = await IngestLocalAsync(session, it, bytes, ct);
                results.Add(new { id, seq });
                var no = it.TryGetProperty("student_no", out var n1) ? (n1.GetString() ?? "") : "";
                var name = it.TryGetProperty("student_name", out var n2) ? (n2.GetString() ?? "") : "";
                var page = it.TryGetProperty("page_no", out var n3) ? n3.GetInt32() : 1;
                SmallExamServer.LogUi($"[中继] 收到 {no}/{name} 第{page}页 → #{seq}");
            }
            catch (Exception ex)
            {
                results.Add(new { id, seq = 0, error = ex.Message });
                SmallExamServer.LogUi("[中继] 入库失败：" + ex.Message);
            }
        }
        if (results.Count > 0)
            await CampusAuth.Shared.PostJsonAsync($"/relay/{key}/ack", new { results }, ct);
    }

    /// <summary>
    /// 把中继取回的一份答卷交回本机原有的 /ingest：
    /// 这样幂等判定、覆盖、切图、界面刷新全部复用同一条链路，不另写一套。
    /// </summary>
    private async Task<int> IngestLocalAsync(SmallExamSession session, JsonElement it, byte[] bytes, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "page.jpg");
        form.Add(new StringContent(Str(it, "student_no")), "student_no");
        form.Add(new StringContent(Str(it, "student_name")), "student_name");
        form.Add(new StringContent(Str(it, "class_id")), "class_id");
        form.Add(new StringContent(Str(it, "class_name")), "class_name");
        form.Add(new StringContent(Str(it, "client_id")), "client_id");
        form.Add(new StringContent(Str(it, "stack_id")), "stack_id");
        form.Add(new StringContent(Str(it, "quad")), "quad");
        form.Add(new StringContent(it.TryGetProperty("page_no", out var p) ? p.GetInt32().ToString() : "1"), "page_no");

        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_server.Port}/ingest")
        {
            Content = form,
        };
        if (session.Token.Length > 0)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);

        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (!resp.IsSuccessStatusCode ||
            !root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
        {
            var msg = root.TryGetProperty("error", out var eEl) ? (eEl.GetString() ?? "") : "";
            throw new InvalidOperationException(msg.Length > 0 ? msg : "电脑端入库失败");
        }
        return root.TryGetProperty("seq", out var sEl) ? sEl.GetInt32() : 0;
    }

    private static string Str(JsonElement it, string name) =>
        it.TryGetProperty(name, out var v) ? (v.GetString() ?? "") : "";

    private static object BuildSnapshot(SmallExamSession s) => new
    {
        name = s.Name,
        pages = s.Plan.PageCount,
        labels = s.Plan.Pages.Select(p => p.Name).ToArray(),
        classes = s.Classes.Select(c => new
        {
            id = c.ClassId,
            name = c.Name,
            students = c.Students.Select(st => new { no = st.No, name = st.Name }).ToArray(),
        }).ToArray(),
    };
}
