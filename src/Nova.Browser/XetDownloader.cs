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
using K4os.Compression.LZ4;
using K4os.Compression.LZ4.Streams;

namespace Nova.Browser;

/// <summary>
/// Hugging Face Xet 协议下载器（.NET 原生实现，基于公开协议规范 + 实测抓包验证）。
///
/// 下载流程（官方 Download Protocol）：
/// 1. resolve URL（不跟随重定向）→ 从 X-Xet-Hash 头拿文件 Xet ID
/// 2. 取 xet-read-token（公开仓库匿名即可，huggingface.co/api/.../xet-read-token/main）
/// 3. 调 CAS 重建 API：GET {casUrl}/v1/reconstructions/{file_id}
///    → 返回 terms（xorb hash + chunk 范围 + 解压后长度）与 fetch_info（CDN 直链 + 字节范围）
/// 4. 并行下载各 xorb 的字节段（带 Range 头，签名 URL 限定了精确范围）
/// 5. 解析 xorb：8 字节 chunk 头（version + 3B 压缩大小 + 1B 压缩类型 + 3B 未压缩大小）
///    压缩类型：0=None / 1=LZ4 / 2=ByteGrouping4LZ4
/// 6. 按 terms 顺序拼接 chunks（跳过 offset_into_first_range）写出最终文件
///
/// 该实现只做下载侧，天然支持公开/私有模型；认证用 Hub 用户 token（可选）。
/// </summary>
public sealed class XetDownloader : IDisposable
{
    private const int MaxConcurrency = 12;     // 并行 xorb 下载数（CDN 直链多连接拉满带宽）
    private const int MaxRetries = 4;          // 每段重试
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        // 必须禁用自动重定向：Xet 文件 ID 在 resolve URL 的 302 响应头 X-Xet-Hash 里，
        // 跟随重定向会直接下载内容而丢失该头
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        var c = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36 NovaXet/1.0");
        return c;
    }

    private readonly string _resolveUrl;       // huggingface.co/.../resolve/... 
    private readonly string? _hubToken;        // 可选 Hub token（私有仓库需要）
    private readonly string? _cookieHeader;

    /// <summary>总字节数（重建前未知，下载过程中由 fetch_info 累计）。</summary>
    public long TotalBytes { get; private set; } = -1;

    public XetDownloader(string resolveUrl, string? hubToken = null, string? cookieHeader = null)
    {
        _resolveUrl = resolveUrl;
        _hubToken = hubToken;
        _cookieHeader = cookieHeader;
    }

    public void Dispose() { }

    /// <summary>
    /// 判断 URL 是否命中 Xet 存储：GET resolve URL（不跟重定向），有 X-Xet-Hash 头即 Xet。
    /// 非 Xet（普通 LFS/直链）返回 false。
    /// </summary>
    public static async Task<bool> IsXetUrlAsync(string url, string? cookieHeader = null, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader ?? "");
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.Redirect && resp.StatusCode != HttpStatusCode.Found &&
                resp.StatusCode != HttpStatusCode.TemporaryRedirect)
                return false; // 直接 200 = 非 Xet（或文件不存在）
            return resp.Headers.TryGetValues("X-Xet-Hash", out _);
        }
        catch { return false; }
    }

    /// <summary>
    /// 下载 Xet 文件到 targetPath（.part 由调用方处理）。
    /// rangeStart/rangeEnd（含，字节）可选：只下载文件的一部分（协议推荐大文件分批，如每次 10GB）。
    /// </summary>
    public async Task DownloadAsync(string targetPath,
        long? rangeStart = null, long? rangeEnd = null,
        IProgress<(long Received, long Total)>? progress = null,
        CancellationToken ct = default)
    {
        // 1. resolve → Xet file id
        var fileId = await ResolveFileIdAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(fileId)) throw new IOException("该文件不是 Xet 存储（无 X-Xet-Hash 头）");

        // 2. 取 CAS token
        var (casUrl, accessToken) = await GetCasTokenAsync(ct).ConfigureAwait(false);

        // 3. 重建查询（可选 Range → 只返回该范围的 terms/fetch）
        var (offsetIntoFirst, terms, fetchInfos) = await FetchReconstructionAsync(
            casUrl, fileId, accessToken, rangeStart, rangeEnd, ct).ConfigureAwait(false);

        // 4. 并行下载所有 xorb 段 → 收集解压后的 chunk
        var chunks = new Dictionary<string, byte[]>(); // "xorbHash:chunkIndex" → 解压后数据
        var totalBytes = terms.Sum(t => t.UnpackedLength); // 重组后的真实文件字节数
        TotalBytes = totalBytes;
        progress?.Report((0, totalBytes));

        using var sem = new SemaphoreSlim(MaxConcurrency);
        var tasks = fetchInfos.Select(async fi =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var xorbData = await DownloadXorbSegmentAsync(fi, ct).ConfigureAwait(false);
                var parsed = ParseXorbChunks(xorbData, fi.ChunkStart);
                lock (chunks)
                {
                    foreach (var (idx, data) in parsed)
                        chunks[$"{fi.XorbHash}:{idx}"] = data;
                }
            }
            finally { sem.Release(); }
        }).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);

        // 5. 按 terms 拼接（进度 = 已写入字节）；Range 模式按请求长度截断尾部（最后一个 chunk 可能跨出边界）
        var maxLength = rangeStart.HasValue && rangeEnd.HasValue ? rangeEnd.Value - rangeStart.Value + 1 : (long?)null;
        await AssembleFileAsync(targetPath, offsetIntoFirst, terms, chunks, totalBytes, maxLength, progress, ct).ConfigureAwait(false);
        progress?.Report((totalBytes, totalBytes));
    }

    /// <summary>GET resolve URL 不跟随重定向，取 X-Xet-Hash。</summary>
    private async Task<string> ResolveFileIdAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _resolveUrl);
        if (!string.IsNullOrEmpty(_hubToken)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _hubToken);
        if (!string.IsNullOrEmpty(_cookieHeader)) req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.Headers.TryGetValues("X-Xet-Hash", out var vals)) return "";
        return vals.FirstOrDefault()?.Trim() ?? "";
    }

    /// <summary>取 CAS 服务地址 + accessToken（公开仓库匿名可拿 read token）。</summary>
    private async Task<(string CasUrl, string Token)> GetCasTokenAsync(CancellationToken ct)
    {
        // 从 resolve URL 解析 repo 信息：https://huggingface.co/{ns}/{repo}/resolve/{rev}/{path}
        var uri = new Uri(_resolveUrl);
        var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string repoType = "models"; // default
        if (segs.Length > 0 && segs[0] is "datasets" or "spaces")
        {
            repoType = segs[0];
            segs = segs.Skip(1).ToArray();
        }
        if (segs.Length < 3) throw new IOException("无法解析 HF 仓库地址");
        var repoId = $"{segs[0]}/{segs[1]}";
        var revision = segs[2];

        var url = $"https://huggingface.co/api/{repoType}/{repoId}/xet-read-token/{revision}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(_hubToken)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _hubToken);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return (root.GetProperty("casUrl").GetString() ?? "",
                root.GetProperty("accessToken").GetString() ?? "");
    }

    /// <summary>调用重建 API，解析 terms 与 fetch_info。支持 Range 分批。</summary>
    private async Task<(long Offset, List<TermInfo> Terms, List<FetchInfo> Fetches)>
        FetchReconstructionAsync(string casUrl, string fileId, string accessToken,
            long? rangeStart, long? rangeEnd, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{casUrl}/v1/reconstructions/{fileId}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (rangeStart.HasValue && rangeEnd.HasValue)
            req.Headers.Range = new RangeHeaderValue(rangeStart.Value, rangeEnd.Value);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        var terms = new List<TermInfo>();
        var fetches = new List<FetchInfo>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        long offset = root.GetProperty("offset_into_first_range").GetInt64();

        foreach (var t in root.GetProperty("terms").EnumerateArray())
        {
            var r = t.GetProperty("range");
            terms.Add(new TermInfo
            {
                XorbHash = t.GetProperty("hash").GetString() ?? "",
                UnpackedLength = t.GetProperty("unpacked_length").GetInt64(),
                ChunkStart = r.GetProperty("start").GetInt64(),
                ChunkEnd = r.GetProperty("end").GetInt64(),
            });
        }

        // fetch_info: { xorbHash: [ {range, url, url_range} ] }
        if (root.TryGetProperty("fetch_info", out var fi))
        {
            foreach (var kv in fi.EnumerateObject())
            {
                var xorbHash = kv.Name;
                foreach (var entry in kv.Value.EnumerateArray())
                {
                    var rng = entry.GetProperty("range");
                    var ur = entry.GetProperty("url_range");
                    fetches.Add(new FetchInfo
                    {
                        XorbHash = xorbHash,
                        ChunkStart = rng.GetProperty("start").GetInt64(),
                        ChunkEnd = rng.GetProperty("end").GetInt64(),
                        Url = entry.GetProperty("url").GetString() ?? "",
                        UrlRangeStart = ur.GetProperty("start").GetInt64(),
                        UrlRangeEnd = ur.GetProperty("end").GetInt64(),
                    });
                }
            }
        }
        return (offset, terms, fetches);
    }

    /// <summary>下载一个 xorb 的字节段（签名 URL 精确限定了 Range）。</summary>
    private static async Task<byte[]> DownloadXorbSegmentAsync(FetchInfo fi, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, fi.Url);
                req.Headers.Range = new RangeHeaderValue(fi.UrlRangeStart, fi.UrlRangeEnd);
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var data = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (data.Length < fi.UrlRangeEnd - fi.UrlRangeStart + 1)
                    throw new IOException("xorb 段数据不完整");
                return data;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                if (attempt >= MaxRetries) throw;
                await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 解析 xorb 字节流：8 字节 chunk 头 + 压缩数据。
    /// 返回 (chunkIndex → 解压后字节)。chunkIndex 从传入的起始索引开始连续编号。
    /// </summary>
    private static List<(long Index, byte[] Data)> ParseXorbChunks(byte[] xorb, long firstChunkIndex)
    {
        var result = new List<(long, byte[])>();
        var off = 0;
        var idx = firstChunkIndex;
        while (off + 8 <= xorb.Length)
        {
            var version = xorb[off];
            if (version != 0) throw new IOException($"未知 xorb chunk 版本 {version}");
            var compSize = xorb[off + 1] | (xorb[off + 2] << 8) | (xorb[off + 3] << 16);
            var compType = xorb[off + 4];
            var uncompSize = xorb[off + 5] | (xorb[off + 6] << 8) | (xorb[off + 7] << 16);
            off += 8;
            if (off + compSize > xorb.Length) break; // 段内最后一个不完整 chunk（被签名范围截断）忽略

            var compressed = new byte[compSize];
            Array.Copy(xorb, off, compressed, 0, compSize);
            off += compSize;

            var data = DecompressChunk(compressed, compType, uncompSize);
            result.Add((idx, data));
            idx++;
        }
        return result;
    }

    private static byte[] DecompressChunk(byte[] compressed, byte compType, int uncompSize)
    {
        // xorb 的 LZ4 数据是 LZ4 Frame 格式（带帧头），必须用流式 Frame 解码器，
        // K4os.LZ4Codec.Decode 是 block 级 API，对 Frame 数据返回 -1
        byte[] Lz4FrameDecode()
        {
            using var src = new MemoryStream(compressed, false);
            using var decoder = LZ4Stream.Decode(src);
            var target = new byte[uncompSize];
            var read = 0;
            while (read < uncompSize)
            {
                var n = decoder.Read(target, read, uncompSize - read);
                if (n <= 0) break;
                read += n;
            }
            if (read != uncompSize)
                throw new IOException($"LZ4 解压长度不符：期望 {uncompSize}，实际 {read}");
            return target;
        }
        return compType switch
        {
            0 => compressed,                                                          // None
            1 => Lz4FrameDecode(),                                                    // LZ4 frame
            2 => UngroupByte4(Lz4FrameDecode()),                                      // BG4+LZ4 frame
            _ => throw new IOException($"未知压缩类型 {compType}"),
        };
    }

    /// <summary>
    /// ByteGrouping4 反变换：分组时把每 4 字节 (B1,B2,B3,B4) 的每个字节分别追加到 4 个 buffer
    /// （group0=所有第1字节, group1=所有第2字节…），拼接为 [g0][g1][g2][g3]。
    /// 反变换即把 4 个 buffer 重新交织回 (B1,B2,B3,B4) 顺序。
    /// 余数（n % 4）字节按 1..3 个分别属于前 1..3 组。
    /// </summary>
    private static byte[] UngroupByte4(byte[] grouped)
    {
        var n = grouped.Length;
        var q = n / 4;                       // 完整 4 字节组数
        var r = n % 4;                       // 余数字节数
        var gLen = new[]
        {
            q + (r >= 1 ? 1 : 0),
            q + (r >= 2 ? 1 : 0),
            q + (r >= 3 ? 1 : 0),
            q,
        };
        var gStart = new[]
        {
            0,
            gLen[0],
            gLen[0] + gLen[1],
            gLen[0] + gLen[1] + gLen[2],
        };
        var result = new byte[n];
        var outPos = 0;
        // 完整组：从 4 个 buffer 各取第 i 个字节
        for (var i = 0; i < q; i++)
        {
            for (var g = 0; g < 4; g++)
                result[outPos++] = grouped[gStart[g] + i];
        }
        // 余数：前 r 组的第 q 个字节
        for (var g = 0; g < r; g++)
            result[outPos++] = grouped[gStart[g] + q];
        return result;
    }

    /// <summary>按 terms 顺序拼接 chunks 写出文件（跳过 offset_into_first_range）。</summary>
    private async Task AssembleFileAsync(string targetPath, long offsetIntoFirst,
        List<TermInfo> terms, Dictionary<string, byte[]> chunks, long totalBytes, long? maxLength,
        IProgress<(long Received, long Total)>? progress, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await using var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read,
            256 * 1024, FileOptions.Asynchronous);

        var skip = offsetIntoFirst;
        var written = 0L;
        foreach (var term in terms)
        {
            for (var c = term.ChunkStart; c < term.ChunkEnd; c++)
            {
                ct.ThrowIfCancellationRequested();
                if (!chunks.TryGetValue($"{term.XorbHash}:{c}", out var data))
                    throw new IOException($"缺少 chunk {term.XorbHash}:{c}");

                if (skip > 0)
                {
                    if (skip >= data.Length) { skip -= data.Length; continue; }
                    data = data[(int)skip..];
                    skip = 0;
                }
                // Range 模式：最后一个 chunk 可能跨出请求边界，截断到 maxLength
                if (maxLength.HasValue && written + data.Length > maxLength.Value)
                {
                    data = data[..(int)(maxLength.Value - written)];
                    await fs.WriteAsync(data, ct).ConfigureAwait(false);
                    written += data.Length;
                    break;
                }
                await fs.WriteAsync(data, ct).ConfigureAwait(false);
                written += data.Length;
                if (written % (8 * 1024 * 1024) == 0) // 每 8MB 报一次进度，避免刷屏
                    progress?.Report((written, totalBytes));
            }
            if (maxLength.HasValue && written >= maxLength.Value) break;
        }
        progress?.Report((written, totalBytes));
    }

    private sealed class TermInfo
    {
        public string XorbHash = "";
        public long UnpackedLength;
        public long ChunkStart;
        public long ChunkEnd;
    }

    private sealed class FetchInfo
    {
        public string XorbHash = "";
        public long ChunkStart;
        public long ChunkEnd;
        public string Url = "";
        public long UrlRangeStart;
        public long UrlRangeEnd;
    }
}
