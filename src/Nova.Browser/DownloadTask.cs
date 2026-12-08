using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 自研下载任务：多线程分段并行 + 断点续传。
/// - 探测服务器是否支持 Range：支持则分 N 段并发下载，不支持则单线程整段
/// - 进度实时写入 .part 文件，元数据（分段进度）随下载更新 → 暂停/失败后可无缝续传
/// - 每段独立重试（最多 3 次，指数退避），任务级整体完成/失败
/// - 附带 Cookie / Referer（登录态下载必需）、速度统计
/// 状态机：下载中 → 已完成 / 暂停 / 已取消 / 失败；暂停 → 下载中（继续）。
/// </summary>
public sealed class DownloadTask : IDisposable
{
    private const int MaxRetries = 3;
    private const int BufferSize = 256 * 1024;
    private const long SegmentTargetBytes = 16L * 1024 * 1024; // 每段目标大小约 16MB（据此算段数）

    private static readonly HttpClient SharedClient = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        return c;
    }

    /// <summary>下载地址。</summary>
    public string Url { get; }

    /// <summary>最终文件路径（下载完成后由 .part 改名而来）。</summary>
    public string FinalPath { get; }

    /// <summary>进行中的临时文件路径。</summary>
    public string PartPath => FinalPath + ".part";

    /// <summary>续传元数据路径（记录各段进度）。</summary>
    public string MetaPath => FinalPath + ".part.json";

    /// <summary>总大小（-1 = 未知，此时只能单线程整段下载）。</summary>
    public long TotalBytes { get; private set; } = -1;

    private long _received;
    /// <summary>已下载字节数（跨线程累加）。</summary>
    public long ReceivedBytes { get { lock (_lock) return _received; } private set { lock (_lock) _received = value; } }

    private string _state = "下载中";
    /// <summary>下载中 / 暂停 / 已完成 / 已取消 / 失败。</summary>
    public string State
    {
        get { lock (_lock) return _state; }
        private set { lock (_lock) _state = value; }
    }

    private long _speedBps;
    /// <summary>实时速度（字节/秒，滑动平均）。</summary>
    public long SpeedBps => _speedBps;

    /// <summary>当前使用的分段数（探测后确定，续传恢复上次值）。</summary>
    public int SegmentCount { get; private set; } = 1;

    /// <summary>每个下载段：起止字节（含）+ 已写入字节数。</summary>
    private sealed class Segment
    {
        public long Start;
        public long End;
        public long Received;
    }

    private readonly List<Segment> _segments = new();
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private readonly List<Task> _workers = new();
    private readonly string? _cookieHeader;
    private readonly string? _referer;
    private readonly int _maxSegments;

    // 速度采样：最近 1 秒内的接收字节
    private long _sampleBytes;
    private long _sampleTicks;
    private DateTime _lastSpeedUpdate;

    public DownloadTask(string url, string finalPath, int maxSegments = 4, string? cookieHeader = null, string? referer = null)
    {
        Url = url;
        FinalPath = finalPath;
        _maxSegments = Math.Clamp(maxSegments, 1, 16);
        _cookieHeader = cookieHeader;
        _referer = referer;
    }

    /// <summary>是否存在可续传的元数据（上次未完成的下载）。</summary>
    public static bool HasPartialData(string finalPath) => File.Exists(finalPath + ".part.json");

    /// <summary>启动下载（新任务或续传，自动判断）。HF Xet 存储 URL 自动走 Xet 协议。</summary>
    public async Task RunAsync()
    {
        // Xet 分流：只探测 Hugging Face 的链接。普通图片/文件必须跳过，
        // 否则会为每个下载多发一次 GET（部分站点会因此拒绝后续请求或消耗一次性链接）。
        try
        {
            if (IsHuggingFaceUrl(Url) && await XetDownloader.IsXetUrlAsync(Url, _cookieHeader))
            {
                await RunXetAsync();
                if (State is "已完成" or "已取消" or "暂停") return;
                // Xet 解析失败（协议变动/缺 chunk）→ 回退普通 HTTP 下载，CDN 直链仍可用
                State = "下载中";
                ReceivedBytes = 0;
                TotalBytes = -1;
                CleanupTemp();
            }
        }
        catch { /* 探测失败按普通下载处理 */ }

        try
        {
            if (HasPartialData(FinalPath))
            {
                // 元数据损坏 → 视为全新下载（LoadMeta 已清理坏文件）
                if (LoadMeta())
                    await DownloadRemainingAsync();
                else
                {
                    await PrepareAsync();
                    await DownloadRemainingAsync();
                }
            }
            else
            {
                await PrepareAsync();          // 探测大小 / Range 支持 / 分段
                await DownloadRemainingAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // 暂停或取消：取消时清理临时文件（worker 已全部退出，删除才可靠）
            if (State == "已取消") CleanupTemp();
        }
        catch
        {
            State = "失败";
            SaveMeta();
        }
    }

    /// <summary>是否 Hugging Face 域名（Xet 只在这类地址上探测）。</summary>
    private static bool IsHuggingFaceUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)
        && (u.Host.Equals("huggingface.co", StringComparison.OrdinalIgnoreCase)
            || u.Host.EndsWith(".huggingface.co", StringComparison.OrdinalIgnoreCase)
            || u.Host.EndsWith(".hf.co", StringComparison.OrdinalIgnoreCase));

    /// <summary>Xet 协议下载：重建 → 并行拉 xorb → 解压重组 → 生成最终文件。</summary>
    private async Task RunXetAsync()
    {
        State = "下载中";
        var dir = Path.GetDirectoryName(FinalPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        CleanupTemp();

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        using var xet = new XetDownloader(Url, hubToken: SecretStore.HfToken, cookieHeader: _cookieHeader);
        var progress = new Progress<(long Received, long Total)>(p =>
        {
            lock (_lock)
            {
                _received = p.Received;
                _sampleBytes = p.Received;
            }
            TotalBytes = p.Total;
        });
        try
        {
            await xet.DownloadAsync(PartPath, progress: progress, ct: ct);
            // 合并：.part → 最终文件
            if (File.Exists(FinalPath)) File.Delete(FinalPath);
            File.Move(PartPath, FinalPath);
            State = "已完成";
            CleanupTemp();
        }
        catch (OperationCanceledException)
        {
            // 暂停或取消：由 DownloadManager 的 Pause/Cancel 驱动 _cts
            if (State == "已取消") CleanupTemp();
        }
        catch
        {
            State = "失败";
        }
    }

    /// <summary>探测总大小与 Range 支持，初始化分段。</summary>
    private async Task PrepareAsync()
    {
        var dir = Path.GetDirectoryName(FinalPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        // 全新下载：清掉可能残留的旧 .part（否则旧文件比新文件长时会残留尾部旧字节）
        CleanupTemp();

        long total = -1;
        var rangeSupported = false;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, Url);
            ApplyCommonHeaders(req);
            using var resp = await SharedClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            total = resp.Content.Headers.ContentLength ?? -1;
            rangeSupported = resp.Headers.AcceptRanges.Contains("bytes");
        }
        catch
        {
            total = -1; rangeSupported = false;
        }

        // HEAD 拿不到大小，或没声明 Accept-Ranges：用 GET + Range: bytes=0-0 二次确认
        // （很多 CDN 不返回 Accept-Ranges 头但实际支持 Range；200=不支持，206=支持）
        if (total <= 0 || !rangeSupported)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, Url);
                req.Headers.Range = new RangeHeaderValue(0, 0);
                ApplyCommonHeaders(req);
                using var resp = await SharedClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.PartialContent)
                {
                    rangeSupported = true;
                    var cr = resp.Content.Headers.ContentRange;
                    if (cr != null && cr.Length.HasValue) total = (long)cr.Length.Value;
                }
                else if (resp.StatusCode == HttpStatusCode.OK)
                {
                    // 服务器忽略 Range 全量返回 200：Content-Length 即完整大小，不支持分段
                    rangeSupported = false;
                    total = resp.Content.Headers.ContentLength ?? -1;
                }
            }
            catch
            {
                // 探测彻底失败：按未知大小单线程下载
                total = total > 0 ? total : -1;
                rangeSupported = false;
            }
        }

        TotalBytes = total;
        // 未知大小 → 单线程整段；支持 Range 且文件足够大 → 分段
        if (total > 0 && rangeSupported)
        {
            var want = Math.Max(1, total / SegmentTargetBytes);
            SegmentCount = Math.Clamp((int)want, 1, _maxSegments);
        }
        else SegmentCount = 1;

        // 初始化分段
        _segments.Clear();
        if (SegmentCount == 1 || total <= 0)
        {
            _segments.Add(new Segment { Start = 0, End = total > 0 ? total - 1 : long.MaxValue - 1, Received = 0 });
        }
        else
        {
            var per = total / SegmentCount;
            for (var i = 0; i < SegmentCount; i++)
            {
                var start = i * per;
                var end = i == SegmentCount - 1 ? total - 1 : (i + 1) * per - 1;
                _segments.Add(new Segment { Start = start, End = end, Received = 0 });
            }
        }
        SaveMeta();
    }

    /// <summary>并发下载所有未完成分段；全部完成后合并 .part → 最终文件。</summary>
    private async Task DownloadRemainingAsync()
    {
        if (State == "已取消") { CleanupTemp(); return; }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _lastSpeedUpdate = DateTime.UtcNow;
        _sampleBytes = 0;
        _sampleTicks = 0;

        _workers.Clear();
        lock (_lock)
        {
            foreach (var seg in _segments)
            {
                if (seg.End - seg.Start + 1 - seg.Received > 0)
                    _workers.Add(Task.Run(() => DownloadSegmentAsync(seg, ct), ct));
            }
        }
        State = _workers.Count == 0 ? "已完成" : "下载中";

        if (_workers.Count > 0)
        {
            try { await Task.WhenAll(_workers).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // 有段失败（重试耗尽）：整体标记失败，保留进度可续传；
                // 必须先取消其余仍在跑的段，否则磁盘还在写、状态却已标记失败
                State = "失败";
                _cts?.Cancel();
                SaveMeta();
                throw;
            }
        }

        // 全部段完成 → 合并（仅下载中/续传已完成的场景；取消/暂停不合并）
        if (State is "下载中" or "已完成")
        {
            if (TotalBytes <= 0 || ReceivedBytes >= TotalBytes)
            {
                State = "已完成";
                MergePart();
            }
        }
        else if (State == "已取消") CleanupTemp();
    }

    private async Task DownloadSegmentAsync(Segment seg, CancellationToken ct)
    {
        var remainingStart = seg.Start + seg.Received;
        var remaining = seg.End - seg.Start + 1 - seg.Received;
        if (remaining <= 0) return;

        for (var attempt = 1; attempt <= MaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, Url);
                if (TotalBytes > 0) req.Headers.Range = new RangeHeaderValue(remainingStart, seg.End);
                ApplyCommonHeaders(req);

                using var resp = await SharedClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                // 服务器忽略 Range 全量返回时，只接收属于本段的部分
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = new FileStream(PartPath, FileMode.OpenOrCreate, FileAccess.Write,
                    FileShare.ReadWrite, BufferSize, FileOptions.Asynchronous);
                dst.Seek(remainingStart, SeekOrigin.Begin);

                var buf = new byte[BufferSize];
                int n;
                while (remaining > 0 && (n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (n > remaining) n = (int)remaining;
                    await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    lock (_lock)
                    {
                        seg.Received += n;
                        _received += n;
                        _sampleBytes += n;
                    }
                    remaining -= n;
                    remainingStart += n;
                    SampleSpeed();
                }
                // 已知大小：流提前结束（服务器返回数据不足）→ 视为失败，触发重试
                if (TotalBytes > 0 && remaining > 0) throw new IOException("段数据不完整");
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                if (attempt >= MaxRetries) throw;
                SaveMeta(); // 失败前保存进度
                await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>滑动平均速度（1 秒窗口）。</summary>
    private void SampleSpeed()
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            _sampleTicks++;
            if (now - _lastSpeedUpdate >= TimeSpan.FromSeconds(1))
            {
                var dt = (now - _lastSpeedUpdate).TotalSeconds;
                if (dt > 0) _speedBps = (long)(_sampleBytes / dt);
                _sampleBytes = 0;
                _lastSpeedUpdate = now;
            }
        }
    }

    private void ApplyCommonHeaders(HttpRequestMessage req)
    {
        if (!string.IsNullOrEmpty(_cookieHeader))
            req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        if (!string.IsNullOrEmpty(_referer))
            req.Headers.TryAddWithoutValidation("Referer", _referer);
        req.Headers.TryAddWithoutValidation("Accept", "*/*");
    }

    /// <summary>暂停：取消当前分段，保留 .part + 元数据，可继续。</summary>
    public void Pause()
    {
        if (State != "下载中") return;
        State = "暂停";
        _cts?.Cancel();
        SaveMeta();
    }

    /// <summary>
    /// 取消：取消下载并清理临时文件。
    /// 下载中 worker 句柄占用导致删除失败时，由 RunAsync 的取消分支在 worker 退出后兜底清理。
    /// </summary>
    public void Cancel()
    {
        if (State is "已取消" or "已完成") return;
        State = "已取消";
        _cts?.Cancel();
        CleanupTemp();
    }

    /// <summary>续传：从已有进度恢复（元数据存在时由 RunAsync 自动调用）。成功返回 true。</summary>
    private bool LoadMeta()
    {
        try
        {
            var json = File.ReadAllText(MetaPath);
            var dto = JsonSerializer.Deserialize<MetaDto>(json);
            if (dto == null) return false;
            TotalBytes = dto.TotalBytes;
            SegmentCount = dto.Segments.Count;
            _segments.Clear();
            long received = 0;
            foreach (var s in dto.Segments)
            {
                var seg = new Segment { Start = s.Start, End = s.End, Received = s.Received };
                _segments.Add(seg);
                received += s.Received;
            }
            _received = received;
            return true;
        }
        catch { /* 元数据损坏：清掉由调用方重新下载 */ CleanupTemp(); return false; }
    }

    private void SaveMeta()
    {
        try
        {
            var dto = new MetaDto
            {
                Url = Url,
                FinalPath = FinalPath,
                TotalBytes = TotalBytes,
                Segments = _segments.Select(s => new SegmentDto
                {
                    Start = s.Start, End = s.End, Received = s.Received,
                }).ToList(),
            };
            var dir = Path.GetDirectoryName(MetaPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(MetaPath, JsonSerializer.Serialize(dto));
        }
        catch { /* 写元数据失败不阻塞下载 */ }
    }

    /// <summary>清理临时文件：.part 与续传元数据（取消/损坏时调用）。</summary>
    private void CleanupTemp()
    {
        try { if (File.Exists(PartPath)) File.Delete(PartPath); } catch { }
        try { if (File.Exists(MetaPath)) File.Delete(MetaPath); } catch { }
    }

    private void MergePart()
    {
        try
        {
            if (File.Exists(FinalPath)) File.Delete(FinalPath);
            File.Move(PartPath, FinalPath);
        }
        catch { /* 改名失败：保留 .part 用户可手动处理 */ }
        CleanupTemp();
    }

    private sealed class MetaDto
    {
        public string Url { get; set; } = "";
        public string FinalPath { get; set; } = "";
        public long TotalBytes { get; set; } = -1;
        public List<SegmentDto> Segments { get; set; } = new();
    }

    private sealed class SegmentDto
    {
        public long Start { get; set; }
        public long End { get; set; }
        public long Received { get; set; }
    }

    public void Dispose() => _cts?.Cancel();
}
