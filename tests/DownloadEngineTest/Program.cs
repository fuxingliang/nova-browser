using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nova.Browser;

namespace DownloadEngineTest;

/// <summary>
/// 下载引擎集成测试：用本地 TcpListener 模拟 HTTP 服务器（支持/不支持 Range、
/// 可注入延迟与失败），验证：多线程分段下载正确性、断点续传（暂停/失败后继续）、
/// 数据完整性（SHA256 比对）、取消清理。
/// </summary>
internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main(string[] args)
    {
        // -big：只跑"大模型 HTTP vs Xet 测速"（联网、大流量，单独调用用）
        if (args.Length > 0 && args[0] == "-big")
        {
            Console.WriteLine("===== 大模型 普通HTTP vs Xet 测速 =====");
            try
            {
                await TestXetVsHttpSpeedLargeAsync();
                Console.WriteLine("  [通过] 测速完成");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [失败] {ex.Message}");
                return 1;
            }
        }

        Console.WriteLine("===== DownloadTask 引擎测试 =====");
        await RunTestAsync("多线程分段下载正确性", TestSegmentDownloadAsync);
        await RunTestAsync("服务器不支持 Range 降级单线程", TestNoRangeDownloadAsync);
        await RunTestAsync("小文件单段下载", TestSmallFileAsync);
        await RunTestAsync("暂停后继续（断点续传）", TestPauseResumeAsync);
        await RunTestAsync("暂停后取消清理", TestPauseThenCancelAsync);
        await RunTestAsync("段失败自动重试后完成", TestSegmentRetryAsync);
        await RunTestAsync("服务器故障失败后续传", TestFailThenResumeAsync);
        await RunTestAsync("取消后清理临时文件", TestCancelCleanupAsync);
        await RunTestAsync("元数据损坏可自愈重下", TestCorruptMetaAsync);

        Console.WriteLine("\n===== Xet 协议真实下载测试（联网） =====");
        await RunTestAsync("Xet 识别 + 重建 + 重组正确性", TestXetRealDownloadAsync);
        await RunTestAsync("DownloadTask 自动路由 Xet 完整下载", TestDownloadTaskXetRouteAsync);
        await RunTestAsync("普通 HTTP vs Xet 下载速度对比（256MB）", TestXetVsHttpSpeedAsync);

        Console.WriteLine($"\n===== 结果：通过 {_passed}，失败 {_failed} =====");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunTestAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine($"  [通过] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [失败] {name}：{ex.Message}");
            Console.WriteLine($"         {ex.StackTrace?.Split('\n')[0]}");
        }
    }

    // ==================== 测试服务器 ====================

    /// <summary>本地 HTTP 测试服务器：可配置是否支持 Range、每段是否注入失败。</summary>
    private sealed class TestServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        public readonly byte[] Data;
        public bool SupportRange = true;
        /// <summary>慢速写入（暂停/取消测试用，保证能命中"下载中"状态）。</summary>
        public bool SlowWrite = false;
        /// <summary>全局失败开关：为 true 时所有请求返回 500（模拟服务器故障，用于失败续传测试）。</summary>
        public volatile bool FailAll = false;
        /// <summary>记录"已注入失败"的段数（每段只失败一次）。</summary>
        public readonly HashSet<string> FailedRanges = new();
        public int InjectFailCount = 0;

        public int Port { get; }
        public string Url => $"http://127.0.0.1:{Port}/file.bin";

        public TestServer(int size, int injectFailCount = 0, bool slowWrite = false)
        {
            InjectFailCount = injectFailCount;
            SlowWrite = slowWrite;
            Data = new byte[size];
            new Random(42).NextBytes(Data);
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { return; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var ns = client.GetStream();
                    // 读请求头
                    var header = new StringBuilder();
                    var buf = new byte[1];
                    while (header.Length < 8192)
                    {
                        var n = await ns.ReadAsync(buf, 0, 1);
                        if (n == 0) return;
                        header.Append((char)buf[0]);
                        if (header.ToString().EndsWith("\r\n\r\n")) break;
                    }
                    var reqText = header.ToString();
                    if (reqText.Length == 0) return;
                    var lines = reqText.Split("\r\n");
                    var first = lines[0].Split(' ');
                    var method = first.Length > 0 ? first[0] : "";
                    var path = first.Length > 1 ? first[1] : "/";

                    if (method == "HEAD")
                    {
                        await WriteHeadAsync(ns, 200, "OK", "bytes");
                        return;
                    }

                    // 解析 Range: bytes=start-end
                    long start = 0, end = Data.Length - 1;
                    var hasRange = false;
                    foreach (var line in lines.Skip(1))
                    {
                        if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                        {
                            var range = line.Substring(6).Trim();
                            if (range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                            {
                                var parts = range.Substring(6).Split('-');
                                if (long.TryParse(parts[0], out start)) { hasRange = true; }
                                if (parts.Length > 1 && long.TryParse(parts[1], out var e2)) end = e2;
                                else end = Data.Length - 1;
                                if (end >= Data.Length) end = Data.Length - 1;
                            }
                        }
                    }

                    // 注入失败：全局故障（所有请求 500）或指定段首次请求返回 500
                    if (FailAll || (InjectFailCount > 0 && hasRange))
                    {
                        var key = $"{start}-{end}";
                        var inject = FailAll;
                        lock (FailedRanges)
                        {
                            if (!inject && !FailedRanges.Contains(key) && FailedRanges.Count < InjectFailCount)
                            {
                                FailedRanges.Add(key);
                                inject = true;
                            }
                        }
                        if (inject)
                        {
                            _ = WriteAsync(ns, Encoding.ASCII.GetBytes(
                                "HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                            return;
                        }
                    }

                    if (!SupportRange || !hasRange)
                    {
                        // 全量 200（即使请求了 Range 也忽略）
                        var resp = BuildResponse(200, "OK", Data, "bytes", 0, Data.Length - 1, full200: true);
                        if (SlowWrite) await WriteSlowAsync(ns, resp); else await WriteAsync(ns, resp);
                        return;
                    }

                    // 206 分段
                    var len = end - start + 1;
                    var resp2 = BuildResponse(206, "Partial Content", Data, "bytes", start, end, full200: false);
                    if (SlowWrite) await WriteSlowAsync(ns, resp2); else await WriteAsync(ns, resp2);
                }
                catch { /* 客户端断开 */ }
            }
        }

        private static async Task WriteHeadAsync(NetworkStream ns, int code, string reason, string acceptRanges)
        {
            var resp = $"HTTP/1.1 {code} {reason}\r\n" +
                       $"Content-Length: {0}\r\n" +
                       $"Accept-Ranges: {acceptRanges}\r\n" +
                       "Connection: close\r\n\r\n";
            await WriteAsync(ns, Encoding.ASCII.GetBytes(resp));
        }

        private static byte[] BuildResponse(int code, string reason, byte[] data, string acceptRanges,
            long start, long end, bool full200)
        {
            var bodyLen = full200 ? data.Length : end - start + 1;
            var sb = new StringBuilder();
            sb.Append($"HTTP/1.1 {code} {reason}\r\n");
            sb.Append($"Accept-Ranges: {acceptRanges}\r\n");
            sb.Append($"Content-Length: {bodyLen}\r\n");
            if (!full200)
            {
                sb.Append($"Content-Range: bytes {start}-{end}/{data.Length}\r\n");
            }
            sb.Append("Connection: close\r\n\r\n");
            var head = Encoding.ASCII.GetBytes(sb.ToString());
            var body = new byte[bodyLen];
            if (full200) Array.Copy(data, body, data.Length);
            else Array.Copy(data, start, body, 0, bodyLen);

            var full = new byte[head.Length + body.Length];
            Array.Copy(head, full, head.Length);
            Array.Copy(body, 0, full, head.Length, body.Length);
            return full;
        }

        private static async Task WriteAsync(NetworkStream ns, byte[] data)
        {
            await ns.WriteAsync(data, 0, data.Length);
            await ns.FlushAsync();
        }

        /// <summary>带延迟的写入：模拟慢速服务器，让暂停/取消测试能命中"下载中"状态。</summary>
        private static async Task WriteSlowAsync(NetworkStream ns, byte[] data)
        {
            const int chunk = 64 * 1024;
            for (var i = 0; i < data.Length; i += chunk)
            {
                var len = Math.Min(chunk, data.Length - i);
                await ns.WriteAsync(data, i, len);
                await Task.Delay(2); // 每 64KB 睡 2ms：48MB ≈ 1.5 秒，足够测试暂停/取消
            }
            await ns.FlushAsync();
        }

        public void Dispose() => _cts.Cancel();
    }

    private static string Sha256(byte[] data)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(data));
    }

    // ==================== 测试用例 ====================

    /// <summary>多线程分段下载：64MB 文件、4 段，校验 SHA256 与源一致。</summary>
    private static async Task TestSegmentDownloadAsync()
    {
        using var server = new TestServer(64 * 1024 * 1024);
        var dir = Path.Combine(Path.GetTempPath(), "nova_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var final = Path.Combine(dir, "seg.bin");

        try
        {
            var task = new DownloadTask(server.Url, final, maxSegments: 4);
            await task.RunAsync();
            Assert(task.State == "已完成", $"状态应为已完成，实际 {task.State}");
            Assert(task.SegmentCount > 1, $"应使用多段下载，实际 {task.SegmentCount} 段");
            var fileHash = Sha256(File.ReadAllBytes(final));
            Assert(fileHash == Sha256(server.Data), "下载文件内容与源不一致");
            Assert(!File.Exists(final + ".part"), ".part 应已清理");
            Assert(!File.Exists(final + ".part.json"), "元数据应已清理");
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>服务器不支持 Range：应单线程整段下载且内容正确。</summary>
    private static async Task TestNoRangeDownloadAsync()
    {
        using var server = new TestServer(8 * 1024 * 1024) { SupportRange = false };
        var dir = Path.Combine(Path.GetTempPath(), "nova_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var final = Path.Combine(dir, "norange.bin");

        try
        {
            var task = new DownloadTask(server.Url, final, maxSegments: 4);
            await task.RunAsync();
            Assert(task.State == "已完成", $"状态应为已完成，实际 {task.State}");
            Assert(task.SegmentCount == 1, $"不支持 Range 时应单段，实际 {task.SegmentCount} 段");
            Assert(Sha256(File.ReadAllBytes(final)) == Sha256(server.Data), "下载文件内容与源不一致");
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>暂停后继续：下载到一半暂停，再继续，最终文件与源一致（验证断点续传）。</summary>
    private static async Task TestPauseResumeAsync()
    {
        using var server = new TestServer(48 * 1024 * 1024, slowWrite: true);
        var dir = Path.Combine(Path.GetTempPath(), "nova_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var final = Path.Combine(dir, "pause.bin");

        try
        {
            var task = new DownloadTask(server.Url, final, maxSegments: 4);
            var run = task.RunAsync();

            // 等待下载开始并推进一部分后暂停
            await WaitUntilAsync(() => task.ReceivedBytes > 1024 * 1024, TimeSpan.FromSeconds(10));
            var pausedAt = task.ReceivedBytes;
            task.Pause();
            await run; // 暂停后 RunAsync 正常返回

            Assert(task.State == "暂停", $"暂停后状态应为暂停，实际 {task.State}");
            Assert(File.Exists(final + ".part"), "暂停后应保留 .part");
            Assert(File.Exists(final + ".part.json"), "暂停后应保留元数据");

            // 继续：复用同一任务续传
            var resumedAt = task.ReceivedBytes;
            Assert(resumedAt > 0 && resumedAt < server.Data.Length, "暂停点应位于文件中间");
            await task.RunAsync();

            Assert(task.State == "已完成", $"续传后状态应为已完成，实际 {task.State}");
            Assert(Sha256(File.ReadAllBytes(final)) == Sha256(server.Data), "续传后文件内容与源不一致");
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>段失败自动重试：服务器对 2 个 Range 首次返回 500，引擎应重试成功。</summary>
    private static async Task TestSegmentRetryAsync()
    {
        using var server = new TestServer(48 * 1024 * 1024, injectFailCount: 2);
        var dir = Path.Combine(Path.GetTempPath(), "nova_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var final = Path.Combine(dir, "retry.bin");

        try
        {
            var task = new DownloadTask(server.Url, final, maxSegments: 4);
            await task.RunAsync();
            Assert(task.State == "已完成", $"重试后状态应为已完成，实际 {task.State}");
            Assert(Sha256(File.ReadAllBytes(final)) == Sha256(server.Data), "重试后文件内容与源不一致");
            Assert(server.FailedRanges.Count >= 1, "测试服务器应至少注入了一次失败");
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>取消：.part 与元数据应被清理，最终文件不存在。</summary>
    private static async Task TestCancelCleanupAsync()
    {
        using var server = new TestServer(32 * 1024 * 1024, slowWrite: true);
        var dir = Path.Combine(Path.GetTempPath(), "nova_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var final = Path.Combine(dir, "cancel.bin");

        try
        {
            var task = new DownloadTask(server.Url, final, maxSegments: 4);
            var run = task.RunAsync();
            await WaitUntilAsync(() => task.ReceivedBytes > 1024 * 1024, TimeSpan.FromSeconds(10));
            task.Cancel();
            await run;

            Assert(task.State == "已取消", $"取消后状态应为已取消，实际 {task.State}");
            Assert(!File.Exists(final), "取消后不应有最终文件");
            Assert(!File.Exists(final + ".part"), "取消后 .part 应被删除");
            Assert(!File.Exists(final + ".part.json"), "取消后元数据应被删除");
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>元数据损坏：应能自愈（清理损坏元数据重新下载）。</summary>
    private static async Task TestCorruptMetaAsync()
    {
        using var server = new TestServer(16 * 1024 * 1024);
        var dir = Path.Combine(Path.GetTempPath(), "nova_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var final = Path.Combine(dir, "corrupt.bin");

        try
        {
            // 手工写一份损坏元数据
            File.WriteAllText(final + ".part.json", "{ not valid json !!");
            File.WriteAllBytes(final + ".part", new byte[10]);

            var task = new DownloadTask(server.Url, final, maxSegments: 4);
            await task.RunAsync();
            Assert(task.State == "已完成", $"自愈后状态应为已完成，实际 {task.State}");
            Assert(Sha256(File.ReadAllBytes(final)) == Sha256(server.Data), "自愈后文件内容与源不一致");
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>小文件（低于分段阈值）应单段下载且内容正确。</summary>
    private static async Task TestSmallFileAsync()
    {
        using var server = new TestServer(3 * 1024 * 1024); // 3MB < 16MB 阈值
        var dir = Path.Combine(Path.GetTempPath(), "nova_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var final = Path.Combine(dir, "small.bin");

        try
        {
            var task = new DownloadTask(server.Url, final, maxSegments: 4);
            await task.RunAsync();
            Assert(task.State == "已完成", $"状态应为已完成，实际 {task.State}");
            Assert(task.SegmentCount == 1, $"小文件应单段下载，实际 {task.SegmentCount} 段");
            Assert(Sha256(File.ReadAllBytes(final)) == Sha256(server.Data), "下载文件内容与源不一致");
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>暂停后再取消：应从暂停状态清理所有临时文件。</summary>
    private static async Task TestPauseThenCancelAsync()
    {
        using var server = new TestServer(32 * 1024 * 1024, slowWrite: true);
        var dir = Path.Combine(Path.GetTempPath(), "nova_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var final = Path.Combine(dir, "pausecancel.bin");

        try
        {
            var task = new DownloadTask(server.Url, final, maxSegments: 4);
            var run = task.RunAsync();
            await WaitUntilAsync(() => task.ReceivedBytes > 1024 * 1024, TimeSpan.FromSeconds(10));
            task.Pause();
            await run;
            Assert(task.State == "暂停", $"暂停后状态应为暂停，实际 {task.State}");

            // 暂停状态下取消：第二次 RunAsync 不应继续（取消优先）
            task.Cancel();
            Assert(task.State == "已取消", $"取消后状态应为已取消，实际 {task.State}");
            Assert(!File.Exists(final), "取消后不应有最终文件");
            Assert(!File.Exists(final + ".part"), "取消后 .part 应被删除");
            Assert(!File.Exists(final + ".part.json"), "取消后元数据应被删除");
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>服务器全程故障 → 任务失败且保留 .part；恢复后继续 → 断点续传成功。</summary>
    private static async Task TestFailThenResumeAsync()
    {
        using var server = new TestServer(24 * 1024 * 1024) { FailAll = true };
        var dir = Path.Combine(Path.GetTempPath(), "nova_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var final = Path.Combine(dir, "failresume.bin");

        try
        {
            var task = new DownloadTask(server.Url, final, maxSegments: 4);
            await task.RunAsync();
            Assert(task.State == "失败", $"故障时状态应为失败，实际 {task.State}");
            Assert(File.Exists(final + ".part.json"), "失败后应保留元数据（供续传）");

            // 服务器恢复，继续下载
            server.FailAll = false;
            await task.RunAsync();
            Assert(task.State == "已完成", $"恢复后状态应为已完成，实际 {task.State}");
            Assert(Sha256(File.ReadAllBytes(final)) == Sha256(server.Data), "失败续传后文件内容与源不一致");
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>
    /// Xet 协议端到端验证（真实联网）：
    /// 用 XetDownloader 下载 Qwen2.5-0.5B-Instruct model.safetensors 的前 32MB，
    /// 与普通 HTTP Range 下载同样的范围比对 SHA256（验证重建/解压/重组正确）。
    /// </summary>
    private static async Task TestXetRealDownloadAsync()
    {
        const string url = "https://huggingface.co/Qwen/Qwen2.5-0.5B-Instruct/resolve/main/model.safetensors";
        const long rangeEnd = 32 * 1024 * 1024 - 1; // 32MB

        var isXet = await XetDownloader.IsXetUrlAsync(url);
        Assert(isXet, "model.safetensors 应命中 Xet 存储");

        var dir = Path.Combine(Path.GetTempPath(), "nova_xet_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var xetPath = Path.Combine(dir, "xet.bin");
        var httpPath = Path.Combine(dir, "http.bin");

        try
        {
            // 1. Xet 协议下载前 32MB
            var xet = new XetDownloader(url);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await xet.DownloadAsync(xetPath, rangeStart: 0, rangeEnd: rangeEnd);
            sw.Stop();
            var xetBytes = File.ReadAllBytes(xetPath);
            Assert(xetBytes.Length == rangeEnd + 1,
                $"Xet 下载长度不符：期望 {rangeEnd + 1}，实际 {xetBytes.Length}");

            // 2. 普通 HTTP Range 下载同样的 32MB
            using var client = new HttpClient();
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, rangeEnd);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            using (var fs = File.Create(httpPath))
            {
                await resp.Content.CopyToAsync(fs);
            }
            var httpBytes = File.ReadAllBytes(httpPath);

            // 3. 比对哈希
            var hashXet = Sha256(xetBytes);
            var hashHttp = Sha256(httpBytes);
            Assert(hashXet == hashHttp, $"Xet 与 HTTP 下载内容不一致\n  Xet : {hashXet}\n  HTTP: {hashHttp}");
            Console.WriteLine($"        耗时 {sw.Elapsed.TotalSeconds:0.0}s，{xetBytes.Length / 1024 / 1024}MB 内容一致 ✓");
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>
    /// DownloadTask 自动路由 Xet：用 xet-spec-reference-files 仓库的 63MB CSV（Xet 存储）
    /// 验证 DownloadTask 完整流程（识别 → Xet 下载 → .part 合并 → 最终文件）。
    /// </summary>
    private static async Task TestDownloadTaskXetRouteAsync()
    {
        const string url = "https://huggingface.co/datasets/xet-team/xet-spec-reference-files/resolve/main/Electric_Vehicle_Population_Data_20250917.csv";

        var dir = Path.Combine(Path.GetTempPath(), "nova_xet_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var final = Path.Combine(dir, "ev_data.csv");

        try
        {
            var task = new DownloadTask(url, final, maxSegments: 4);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await task.RunAsync();
            sw.Stop();

            Assert(task.State == "已完成", $"状态应为已完成，实际 {task.State}");
            Assert(File.Exists(final), "最终文件应存在");
            Assert(!File.Exists(final + ".part"), ".part 应已清理");
            var size = new FileInfo(final).Length;
            Console.WriteLine($"        耗时 {sw.Elapsed.TotalSeconds:0.0}s，{size / 1024 / 1024}MB ✓");
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>
    /// 普通 HTTP 单连接 Range 下载 vs Xet 协议并行下载：同一真实模型文件（Qwen2.5-0.5B
    /// model.safetensors）下载同样的 256MB 字节范围，对比耗时与吞吐。
    /// </summary>
    private static async Task TestXetVsHttpSpeedAsync()
    {
        const string url = "https://huggingface.co/Qwen/Qwen2.5-0.5B-Instruct/resolve/main/model.safetensors";
        const long rangeEnd = 256L * 1024 * 1024 - 1; // 256MB

        var dir = Path.Combine(Path.GetTempPath(), "nova_xet_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var httpPath = Path.Combine(dir, "http.bin");
        var xetPath = Path.Combine(dir, "xet.bin");

        try
        {
            // 1. 普通 HTTP 单连接下载 256MB
            double httpSecs;
            using (var client = new HttpClient())
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, rangeEnd);
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                resp.EnsureSuccessStatusCode();
                using var fs = File.Create(httpPath);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await resp.Content.CopyToAsync(fs);
                sw.Stop();
                httpSecs = sw.Elapsed.TotalSeconds;
                var mbps = (rangeEnd + 1) / 1024.0 / 1024.0 / httpSecs;
                Console.WriteLine($"        普通 HTTP: {httpSecs:0.0}s  {mbps:0.0} MB/s");
            }

            // 2. Xet 协议下载同样的 256MB
            var xet = new XetDownloader(url);
            var sw2 = System.Diagnostics.Stopwatch.StartNew();
            await xet.DownloadAsync(xetPath, rangeStart: 0, rangeEnd: rangeEnd);
            sw2.Stop();
            var mbps2 = (rangeEnd + 1) / 1024.0 / 1024.0 / sw2.Elapsed.TotalSeconds;
            Console.WriteLine($"        Xet 协议: {sw2.Elapsed.TotalSeconds:0.0}s  {mbps2:0.0} MB/s");

            // 3. 校验一致性
            var hashXet = Sha256(File.ReadAllBytes(xetPath));
            var hashHttp = Sha256(File.ReadAllBytes(httpPath));
            Assert(hashXet == hashHttp, "Xet 与 HTTP 下载内容不一致");
            Console.WriteLine($"        加速比 {(sw2.Elapsed.TotalSeconds > 0 ? (httpSecs / sw2.Elapsed.TotalSeconds) : 0):0.0}x，内容一致 ✓");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    /// <summary>
    /// 大模型实测：Qwen2.5-7B-Instruct 单分片（约 4.8GB）前 1GB，
    /// 普通 HTTP 单连接 vs Xet 并行，带 HF token（从 Nova SecretStore 读取，公平对比登录态）。
    /// </summary>
    private static async Task TestXetVsHttpSpeedLargeAsync()
    {
        const string url = "https://huggingface.co/Qwen/Qwen2.5-7B-Instruct/resolve/main/model-00001-of-00004.safetensors";
        const long rangeEnd = 1024L * 1024 * 1024 - 1; // 1GB

        SecretStore.Load(); // 读 Nova 已保存的 HF token（%LocalAppData%\Nova\secrets.dat）
        var token = SecretStore.HfToken;
        if (string.IsNullOrEmpty(token))
            Console.WriteLine("        警告：未读到 HF token（Nova 设置里未填），按匿名下载测试");

        var dir = Path.Combine(Path.GetTempPath(), "nova_big_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var httpPath = Path.Combine(dir, "http.bin");
        var xetPath = Path.Combine(dir, "xet.bin");

        try
        {
            // 1. 普通 HTTP 单连接下载 1GB（带 Bearer token）
            double httpSecs;
            using (var client = new HttpClient())
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrEmpty(token))
                    req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, rangeEnd);
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                resp.EnsureSuccessStatusCode();
                using var fs = File.Create(httpPath);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await resp.Content.CopyToAsync(fs);
                sw.Stop();
                httpSecs = sw.Elapsed.TotalSeconds;
                var mbps = (rangeEnd + 1) / 1024.0 / 1024.0 / httpSecs;
                Console.WriteLine($"        普通 HTTP: {httpSecs:0.0}s  {mbps:0.0} MB/s");
            }

            // 2. Xet 协议下载同样的 1GB（带 token）
            var xet = new XetDownloader(url, hubToken: token);
            var sw2 = System.Diagnostics.Stopwatch.StartNew();
            await xet.DownloadAsync(xetPath, rangeStart: 0, rangeEnd: rangeEnd);
            sw2.Stop();
            var mbps2 = (rangeEnd + 1) / 1024.0 / 1024.0 / sw2.Elapsed.TotalSeconds;
            Console.WriteLine($"        Xet 协议: {sw2.Elapsed.TotalSeconds:0.0}s  {mbps2:0.0} MB/s");

            // 3. 校验一致性
            var hashXet = Sha256(File.ReadAllBytes(xetPath));
            var hashHttp = Sha256(File.ReadAllBytes(httpPath));
            Assert(hashXet == hashHttp, "Xet 与 HTTP 下载内容不一致");
            Console.WriteLine($"        加速比 {(sw2.Elapsed.TotalSeconds > 0 ? httpSecs / sw2.Elapsed.TotalSeconds : 0):0.00}x，内容一致 ✓");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task WaitUntilAsync(Func<bool> cond, TimeSpan timeout)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (cond()) return;
            await Task.Delay(50);
        }
        throw new Exception("等待条件超时");
    }
}
