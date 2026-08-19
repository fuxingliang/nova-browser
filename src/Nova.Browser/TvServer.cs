using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 在线电视的本地 HTTP 服务（127.0.0.1 随机端口）：
/// 为电视页提供页面资源 / 频道列表，并代理直播流（m3u8/ts）。
/// 直播源服务器不带 CORS 头，网页直接拉流会被浏览器跨域拦截，统一走本服务代理后全部同源。
/// 频道数据移植自安卓版 Tv_Watch（CdnUrls.kt）。
/// </summary>
public static class TvServer
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private const string ChromeUa =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    /// <summary>调试日志（%LocalAppData%\Nova\tvserver.log），排查播放链路用。</summary>
    private static readonly string LogPath =
        Path.Combine(Path.GetDirectoryName(App.UserDataFolder) ?? App.UserDataFolder, "tvserver.log");

    private static void Log(string msg)
    {
        try { File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\r\n"); } catch { }
    }

    private static TcpListener? _listener;
    private static CancellationTokenSource? _cts;

    /// <summary>首选固定端口：会话恢复的电视页 URL（http://127.0.0.1:58765/）重启后保持有效；被占用才随机。</summary>
    private const int PreferredPort = 58765;

    public static int Port { get; private set; }
    public static string BaseUrl => $"http://127.0.0.1:{Port}";

    /// <summary>启动本地服务（幂等，可重复调用）。</summary>
    public static void EnsureStarted()
    {
        if (_listener != null) return;
        lock (typeof(TvServer))
        {
            if (_listener != null) return;
            TcpListener? l = null;
            try { l = new TcpListener(IPAddress.Loopback, PreferredPort); l.Start(); }
            catch { l = new TcpListener(IPAddress.Loopback, 0); l.Start(); }
            Port = ((IPEndPoint)l.LocalEndpoint).Port;
            _listener = l;
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => AcceptLoop(l, _cts.Token));
            _ = Task.Run(RefreshRemoteChannelsAsync); // 后台拉取国内高清源，不阻塞启动
        }
    }

    private static async Task AcceptLoop(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await l.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => HandleClient(client));
        }
    }

    // ==================== HTTP 处理 ====================

    private static async Task HandleClient(TcpClient client)
    {
        try
        {
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 8192, leaveOpen: true);

            var requestLine = await reader.ReadLineAsync();
            if (string.IsNullOrEmpty(requestLine)) return;
            var parts = requestLine.Split(' ');
            if (parts.Length < 2 || parts[0] != "GET") { await SendBytes(stream, "text/plain", "405"u8.ToArray(), 405); return; }

            // 读到空行即可（GET 无 body）
            while (true)
            {
                var line = await reader.ReadLineAsync();
                if (line == null || line.Length == 0) break;
            }

            var target = parts[1];
            var qIdx = target.IndexOf('?');
            var path = qIdx >= 0 ? target[..qIdx] : target;
            var query = qIdx >= 0 ? target[(qIdx + 1)..] : "";

            switch (path)
            {
                case "/" or "/tv.html":
                    await SendText(stream, "text/html; charset=utf-8", LoadAsset("tv.html"));
                    break;
                case "/hls.js":
                    await SendText(stream, "text/javascript; charset=utf-8", LoadAsset("hls.min.js"));
                    break;
                case "/channels":
                    await SendText(stream, "application/json; charset=utf-8", BuildChannelsJson());
                    break;
                case "/proxy":
                    await HandleProxy(stream, query);
                    break;
                default:
                    await SendBytes(stream, "text/plain", "404"u8.ToArray(), 404);
                    break;
            }
        }
        catch { /* 单次请求失败不影响服务 */ }
        finally { client.Dispose(); }
    }

    /// <summary>从发布目录读 Content 资源（tv.html / hls.min.js）。
    /// Content 文件发布时保留 Assets\ 相对路径（与 ntp.html/reader.html 同一约定）。</summary>
    private static string LoadAsset(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", name);
        return File.Exists(path) ? File.ReadAllText(path) : "<!-- asset missing -->";
    }

    private static async Task SendText(NetworkStream stream, string contentType, string body, int status = 200)
        => await SendBytes(stream, contentType, Encoding.UTF8.GetBytes(body), status);

    private static async Task SendBytes(NetworkStream stream, string contentType, byte[] body, int status = 200)
    {
        var reason = status == 200 ? "OK" : status == 404 ? "Not Found" : "Method Not Allowed";
        var head = $"HTTP/1.1 {status} {reason}\r\n" +
                   $"Content-Type: {contentType}\r\n" +
                   $"Content-Length: {body.Length}\r\n" +
                   "Cache-Control: no-store\r\n" +
                   "Connection: close\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes);
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    // ==================== 直播流代理 ====================

    private static async Task HandleProxy(NetworkStream stream, string query)
    {
        var q = ParseQuery(query);
        if (!q.TryGetValue("u", out var u64))
        {
            await SendBytes(stream, "text/plain", "bad u"u8.ToArray(), 400);
            return;
        }
        string url;
        try { url = Encoding.UTF8.GetString(Convert.FromBase64String(Uri.UnescapeDataString(u64))); }
        catch { await SendBytes(stream, "text/plain", "bad u"u8.ToArray(), 400); return; }

        string? referer = null;
        if (q.TryGetValue("r", out var r64))
        {
            try { referer = Encoding.UTF8.GetString(Convert.FromBase64String(Uri.UnescapeDataString(r64))); }
            catch { /* 忽略非法 referer */ }
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", ChromeUa);
            if (!string.IsNullOrEmpty(referer)) req.Headers.TryAddWithoutValidation("Referer", referer);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode)
            {
                Log($"proxy FAIL {(int)resp.StatusCode} <= {url}");
                await SendBytes(stream, "text/plain", "upstream error"u8.ToArray(), 502);
                return;
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync();
            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";

            // 注意：m3u8 常被 302 到真实 CDN（如 107.150.60.122 → 142.54.189.162:82）。
            // 分片相对路径必须相对"重定向后的最终 URL"解析，否则指向无分片的重定向入口 → 404。
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? url;
            Log($"proxy {(bytes.Length > 0 && bytes[0] == (byte)'#' ? "M3U8" : "FRAG")} {(int)resp.StatusCode} {bytes.Length}B <= {finalUrl}");

            // m3u8（以 #EXTM3U 开头）：改写分片为代理 URL，保证浏览器全程同源
            if (bytes.Length > 0 && bytes[0] == (byte)'#')
            {
                var rewritten = RewriteM3u8(Encoding.UTF8.GetString(bytes), finalUrl, referer);
                await SendBytes(stream, "application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(rewritten));
            }
            else
            {
                var mime = mediaType.Contains("mp2t", StringComparison.OrdinalIgnoreCase) ? "video/mp2t"
                    : string.IsNullOrEmpty(mediaType) ? "application/octet-stream" : mediaType;
                await SendBytes(stream, mime, bytes);
            }
        }
        catch (Exception ex)
        {
            Log($"proxy EX {ex.GetType().Name} {ex.Message} <= {url}");
            await SendBytes(stream, "text/plain", "proxy error"u8.ToArray(), 502);
        }
    }

    /// <summary>改写 m3u8：URI 属性与分片 URL 全部换成 /proxy?u=...（相对路径按 baseUrl 解析成绝对）。</summary>
    private static string RewriteM3u8(string body, string baseUrl, string? referer)
    {
        var sb = new StringBuilder(body.Length + 256);
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.StartsWith("#"))
            {
                // 属性行（#EXT-X-KEY:URI="..." 等）：改写引号内的相对/绝对地址
                line = Regex.Replace(line, "URI=\"([^\"]+)\"", m =>
                    $"URI=\"{MakeProxy(Resolve(baseUrl, m.Groups[1].Value), referer)}\"");
                sb.AppendLine(line);
                continue;
            }
            if (trimmed.Length == 0) { sb.AppendLine(); continue; }
            // 纯 URL 行：分片（ts）或子播放列表，统一走代理
            sb.AppendLine(MakeProxy(Resolve(baseUrl, trimmed), referer));
        }
        return sb.ToString();
    }

    private static string Resolve(string baseUrl, string u)
    {
        if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return u;
        try { return new Uri(new Uri(baseUrl), u).ToString(); } catch { return u; }
    }

    private static string MakeProxy(string url, string? referer)
    {
        var u = Convert.ToBase64String(Encoding.UTF8.GetBytes(url));
        var q = "u=" + Uri.EscapeDataString(u);
        if (!string.IsNullOrEmpty(referer))
            q += "&r=" + Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(referer)));
        return "/proxy?" + q;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = kv.IndexOf('=');
            if (i <= 0) continue;
            var k = Uri.UnescapeDataString(kv[..i]);
            var v = Uri.UnescapeDataString(kv[(i + 1)..]);
            d[k] = v;
        }
        return d;
    }

    // ==================== 频道数据（移植自安卓版 CdnUrls.kt） ====================

    // 央视：主/备两个国际 CDN（主在部分网络不稳定，备用于自动切换）
    private const string CctvPrimary = "http://107.150.60.122/live/";
    private const string CctvFallback = "http://198.204.228.26/live/";
    private const string WsServer = "http://198.204.240.250:82/live/";

    private static readonly Dictionary<string, string> CctvCode = new()
    {
        ["cctv-1"] = "cctv1hd", ["cctv-2"] = "cctv2hd", ["cctv-3"] = "cctv3hd",
        ["cctv-4"] = "cctv4hd", ["cctv-5"] = "cctv5hd", ["cctv-6"] = "cctv6hd",
        ["cctv-7"] = "cctv7hd", ["cctv-8"] = "cctv8hd", ["cctv-9"] = "cctv9hd",
        ["cctv-10"] = "cctv10hd", ["cctv-11"] = "cctv11hd", ["cctv-12"] = "cctv12hd",
        ["cctv-13"] = "cctv13hd", ["cctv-14"] = "cctv14hd", ["cctv-15"] = "cctv15hd",
        ["cctv-16"] = "cctv16hd", ["cctv-17"] = "cctv17hd",
    };

    private static readonly (string Id, string Name)[] CctvChannels =
    [
        ("cctv-1", "CCTV-1 综合"), ("cctv-2", "CCTV-2 财经"), ("cctv-3", "CCTV-3 综艺"),
        ("cctv-4", "CCTV-4 中文国际"), ("cctv-5", "CCTV-5 体育"), ("cctv-6", "CCTV-6 电影"),
        ("cctv-7", "CCTV-7 国防军事"), ("cctv-8", "CCTV-8 电视剧"), ("cctv-9", "CCTV-9 纪录"),
        ("cctv-10", "CCTV-10 科教"), ("cctv-11", "CCTV-11 戏曲"), ("cctv-12", "CCTV-12 社会与法"),
        ("cctv-13", "CCTV-13 新闻"), ("cctv-14", "CCTV-14 少儿"), ("cctv-15", "CCTV-15 音乐"),
        ("cctv-16", "CCTV-16 奥林匹克"), ("cctv-17", "CCTV-17 农业农村"),
    ];

    private static readonly (string Id, string Name, string[] Urls)[] CgtnChannels =
    [
        ("cgtn", "CGTN 英语", ["https://amg00405-rakutentv-cgtn-rakuten-i9tar.amagi.tv/master.m3u8", "https://news.cgtn.com/resource/live/english/cgtn-news.m3u8"]),
        ("cgtn-documentary", "CGTN 纪录", ["https://amg00405-rakutentv-cgtndocumentary-rakuten-0ql8j.amagi.tv/master.m3u8", "https://news.cgtn.com/resource/live/document/cgtn-doc.m3u8"]),
        ("cgtn-french", "CGTN Français", ["https://francais-livews.cgtn.com/hls/LSvev95OuFZtKLc6CeKEFYXj220802LSTeV6PO0Ut9r71Uq3k5goCA220802cd/playlist.m3u8", "https://news.cgtn.com/resource/live/french/cgtn-f.m3u8"]),
        ("cgtn-spanish", "CGTN Español", ["https://espanol-livews.cgtn.com/hls/LSveOGBaBw41Ea7ukkVAUdKQ220802LSTexu6xAuFH8VZNBLE1ZNEa220802cd/playlist.m3u8", "https://news.cgtn.com/resource/live/espanol/cgtn-e.m3u8"]),
        ("cgtn-russian", "CGTN Русский", ["https://russian-livews.cgtn.com/hls/LSvexABhNipibK5KRuUkvHZ7220802LSTeze9o8tdFXMHsb1VosgoT220802cd/playlist.m3u8", "https://news.cgtn.com/resource/live/russian/cgtn-r.m3u8"]),
        ("cgtn-arabic", "CGTN العربية", ["https://arabic-livews.cgtn.com/hls/LSveq57bErWLinBnxosqjisZ220802LSTefTAS9zc9mpU08y3np9TH220802cd/playlist.m3u8", "https://news.cgtn.com/resource/live/arabic/cgtn-a.m3u8"]),
    ];

    private static readonly Dictionary<string, string> WsCode = new()
    {
        ["hunan-tv"] = "hnws", ["beijing-tv"] = "bjws", ["dongfang-tv"] = "dw",
        ["zhejiang-tv"] = "zjws", ["jiangsu-tv"] = "jsws", ["shandong-tv"] = "sdws",
        ["guangdong-tv"] = "gdws", ["liaoning-tv"] = "lnws", ["tianjin-tv"] = "tjws",
        ["anhui-tv"] = "ahws", ["henan-tv"] = "hnws2", ["sichuan-tv"] = "scws",
        ["hubei-tv"] = "hbtv", ["shaanxi-tv"] = "sxs", ["guangxi-tv"] = "gxws",
        ["guizhou-tv"] = "gzws", ["yunnan-tv"] = "ynws", ["fujian-tv"] = "dongnan",
        ["shanxi-tv"] = "sxws", ["hebei-tv"] = "hebs", ["jiangxi-tv"] = "jxws",
        ["hainan-tv"] = "hinws", ["qinghai-tv"] = "qhws", ["neimenggu-tv"] = "nmws",
        ["xinjiang-tv"] = "xjws", ["ningxia-tv"] = "nxws", ["gansu-tv"] = "gsws",
        ["tibet-tv"] = "tibet", ["jilin-tv"] = "jls", ["heilongjiang-tv"] = "hlj",
        ["chongqing-tv"] = "cqws", ["shenzhen-tv"] = "szws",
    };

    private static readonly (string Id, string Name)[] WsChannels =
    [
        ("hunan-tv", "湖南卫视"), ("beijing-tv", "北京卫视"), ("dongfang-tv", "东方卫视"),
        ("zhejiang-tv", "浙江卫视"), ("jiangsu-tv", "江苏卫视"), ("shandong-tv", "山东卫视"),
        ("guangdong-tv", "广东卫视"), ("liaoning-tv", "辽宁卫视"), ("tianjin-tv", "天津卫视"),
        ("anhui-tv", "安徽卫视"), ("henan-tv", "河南卫视"), ("sichuan-tv", "四川卫视"),
        ("hubei-tv", "湖北卫视"), ("shaanxi-tv", "陕西卫视"), ("guangxi-tv", "广西卫视"),
        ("guizhou-tv", "贵州卫视"), ("yunnan-tv", "云南卫视"), ("fujian-tv", "东南卫视"),
        ("shanxi-tv", "山西卫视"), ("hebei-tv", "河北卫视"), ("jiangxi-tv", "江西卫视"),
        ("hainan-tv", "海南卫视"), ("qinghai-tv", "青海卫视"), ("neimenggu-tv", "内蒙古卫视"),
        ("xinjiang-tv", "新疆卫视"), ("ningxia-tv", "宁夏卫视"), ("gansu-tv", "甘肃卫视"),
        ("tibet-tv", "西藏卫视"), ("jilin-tv", "吉林卫视"), ("heilongjiang-tv", "黑龙江卫视"),
        ("chongqing-tv", "重庆卫视"), ("shenzhen-tv", "深圳卫视"),
    ];

    /// <summary>湖南地方台（IPTV CDN 直连；原芒果 TV API 已失效，2026-08 返回 2040363）。</summary>
    private static readonly Dictionary<string, string> HunanCode = new()
    {
        ["hunan-jingshi"] = "hnjs", ["hunan-dushi"] = "hnds", ["hunan-gonggong"] = "hngg",
        ["hunan-dianying"] = "hndy", ["hunan-guoji"] = "hngj", ["hunan-yule"] = "hnyl",
        ["hunan-wenyi"] = "hunanwenyi",
    };

    private static readonly (string Id, string Name)[] HunanChannels =
    [
        ("hunan-jingshi", "湖南经视"), ("hunan-dushi", "湖南都市"), ("hunan-gonggong", "湖南公共"),
        ("hunan-dianying", "湖南电影"), ("hunan-guoji", "湖南国际"), ("hunan-yule", "湖南娱乐"),
        ("hunan-wenyi", "湖南文艺"),
    ];

    // ==================== 远程源：多源合并（国内 IPTV，速度快、部分官方高清线路、多线路自动切换） ====================

    /// <summary>远程 m3u 源列表（当前置空：只用内置官方源，最稳定；想恢复多源时把地址加回即可）。</summary>
    private static readonly string[] RemoteM3uUrls = [];

    /// <summary>解析结果缓存（拉取失败时回退，保证离线也能看）。</summary>
    private static readonly string RemoteCachePath =
        Path.Combine(Path.GetDirectoryName(App.UserDataFolder) ?? App.UserDataFolder, "tv-channels.json");

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>远程解析后的频道数据（null = 未就绪，用内置源兜底）。</summary>
    private static List<GroupDto>? _remoteGroups;

    /// <summary>每个频道最多保留的线路数（多线路自动切换，太多切换反而慢）。</summary>
    private const int MaxLinesPerChannel = 8;

    private sealed class ChannelDto
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public List<string> Urls { get; set; } = [];
    }

    private sealed class GroupDto
    {
        public string Group { get; set; } = "";
        public List<ChannelDto> Channels { get; set; } = [];
    }

    private static async Task RefreshRemoteChannelsAsync()
    {
        var parsed = new List<List<GroupDto>>();
        try
        {
            foreach (var url in RemoteM3uUrls)
            {
                try
                {
                    // 强制 UTF-8 解码（raw.githubusercontent 无 charset 头时 HttpClient 默认按 ISO-8859-1，中文会乱码）
                    var bytes = await Http.GetByteArrayAsync(url);
                    var groups = ParseM3u(Encoding.UTF8.GetString(bytes));
                    if (groups.Count > 0)
                    {
                        parsed.Add(groups);
                        Log($"remote source ok: {url} ({groups.Count} groups)");
                    }
                }
                catch (Exception ex)
                {
                    Log($"remote source fail: {url} => {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Log($"remote fetch fail: {ex.Message}");
        }

        var merged = MergeSources(parsed);               // 多源按组/频道合并，高清线路优先
        if (merged.Count > 0)
        {
            AddBuiltinCctv(merged);                      // 官方央视 CDN（1080p）并入央视组——远程源大多是 tsfile 480P
            AddBuiltinHunan(merged);                     // 远程源缺湖南地方台，用内置 7 台补齐

            var firstRun = !File.Exists(RemoteCachePath);   // 写缓存前记录：首次拉取才做分辨率探测
            _remoteGroups = merged;
            try { File.WriteAllText(RemoteCachePath, JsonSerializer.Serialize(merged, JsonOpts)); } catch { }
            Log($"remote channels updated: {merged.Count} groups (firstRun={firstRun})");

            // 首次拉取：后台探测各线路实际分辨率，把高清线路排到前面（480P 的沉底）
            if (firstRun)
                _ = Task.Run(async () =>
                {
                    await ProbeAndRankAsync(merged);
                    try { File.WriteAllText(RemoteCachePath, JsonSerializer.Serialize(merged, JsonOpts)); } catch { }
                    Log($"probe done, channels re-ranked");
                });
            return;
        }
        // 全部拉取失败 → 读缓存
        try
        {
            if (File.Exists(RemoteCachePath))
            {
                var cached = JsonSerializer.Deserialize<List<GroupDto>>(File.ReadAllText(RemoteCachePath), JsonOpts);
                if (cached is { Count: > 0 }) { _remoteGroups = cached; Log("remote channels: from cache"); }
            }
        }
        catch { }
    }

    /// <summary>线路分辨率探测专用 HttpClient（短超时，探测不拖慢主流程）。</summary>
    private static readonly HttpClient ProbeHttp = new() { Timeout = TimeSpan.FromSeconds(4) };

    /// <summary>后台探测央视/卫视/湖南组的线路实际分辨率，按高度降序重排（无标注的线路沉底，保持原相对顺序）。</summary>
    private static async Task ProbeAndRankAsync(List<GroupDto> groups)
    {
        var sem = new SemaphoreSlim(3);                  // 并发 3，避免压垮源站
        var tasks = new List<Task>();
        foreach (var g in groups.Where(x => x.Group is "央视" or "卫视" or "湖南"))
        {
            foreach (var ch in g.Channels)
            {
                if (ch.Urls.Count < 2) continue;
                var snapshot = ch.Urls.ToList();
                var channel = ch;
                tasks.Add(Task.Run(async () =>
                {
                    var scored = new List<(int H, int I, string U)>();
                    for (var idx = 0; idx < snapshot.Count; idx++)
                    {
                        var u = snapshot[idx];
                        await sem.WaitAsync();
                        int h;
                        try { h = await ProbeResolutionAsync(u); }
                        catch { h = 0; }
                        finally { sem.Release(); }
                        scored.Add((h, idx, u));
                        if (h > 0) Log($"probe {channel.Name} => {h}p");
                    }
                    channel.Urls = scored
                        .OrderByDescending(x => x.H).ThenBy(x => x.I)
                        .Select(x => x.U).ToList();
                }));
            }
        }
        try { await Task.WhenAll(tasks); } catch { /* 个别探测失败不影响 */ }
    }

    /// <summary>探测单个 m3u8 的分辨率：master playlist 取最高 RESOLUTION；
    /// 单层播放列表则拉第一个分片的码率估算（HEAD 轻量），码率 → 等效分辨率。</summary>
    private static async Task<int> ProbeResolutionAsync(string url)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", ChromeUa);
        using var resp = await ProbeHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        if (!resp.IsSuccessStatusCode) return 0;
        var text = await resp.Content.ReadAsStringAsync();

        var ms = Regex.Matches(text, "RESOLUTION=\\d+x(\\d+)");
        if (ms.Count > 0) return ms.Cast<Match>().Max(m => int.Parse(m.Groups[1].Value));

        // 单层播放列表：分片码率估算分辨率（分片字节 ÷ 时长秒 = 比特率）
        var seg = Regex.Match(text, "\\n([^\\n#][^\\n]*\\.ts[^\\n]*)\\n");
        var dur = Regex.Match(text, "#EXTINF:([\\d.]+)");
        if (!seg.Success || !dur.Success) return 0;
        using var hreq = new HttpRequestMessage(HttpMethod.Head, Resolve(url, seg.Groups[1].Value.Trim()));
        hreq.Headers.TryAddWithoutValidation("User-Agent", ChromeUa);
        using var hresp = await ProbeHttp.SendAsync(hreq);
        var len = hresp.Content.Headers.ContentLength ?? 0;
        if (len <= 0) return 0;
        var mbit = len * 8.0 / (double.Parse(dur.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * 1_000_000);
        if (mbit >= 8) return 2160;
        if (mbit >= 4) return 1080;
        if (mbit >= 2) return 720;
        return 480;
    }

    /// <summary>多源合并：组名/频道名归一化后合并线路，去重并按清晰度排序（官方高清线路优先）。</summary>
    private static List<GroupDto> MergeSources(List<List<GroupDto>> sources)
    {
        var groups = new List<GroupDto>();
        foreach (var src in sources)
        {
            foreach (var g in src)
            {
                var mg = groups.FirstOrDefault(x => x.Group == g.Group);
                if (mg == null)
                {
                    mg = new GroupDto { Group = g.Group };
                    groups.Add(mg);
                }
                foreach (var ch in g.Channels)
                {
                    var key = NormalizeName(ch.Name);
                    var mc = mg.Channels.FirstOrDefault(c => NormalizeName(c.Name) == key);
                    if (mc == null)
                    {
                        mc = new ChannelDto { Id = ch.Id, Name = ch.Name, Urls = [] };
                        mg.Channels.Add(mc);
                    }
                    foreach (var u in ch.Urls)
                        if (!mc.Urls.Contains(u)) mc.Urls.Add(u);
                }
            }
        }
        foreach (var g in groups)
        {
            foreach (var ch in g.Channels)
            {
                ch.Urls = ch.Urls
                    .OrderByDescending(IsHd)               // 官方高清线路排前面
                    .Take(MaxLinesPerChannel)
                    .ToList();
            }
        }
        return groups;
    }

    /// <summary>URL 是否像高清线路（官方域名 / 分辨率标注）。</summary>
    private static bool IsHd(string url) =>
        url.Contains("1080", StringComparison.OrdinalIgnoreCase)
        || url.Contains("720", StringComparison.OrdinalIgnoreCase)
        || url.Contains("4k", StringComparison.OrdinalIgnoreCase)
        || url.Contains("fhd", StringComparison.OrdinalIgnoreCase)
        || url.Contains("uhd", StringComparison.OrdinalIgnoreCase)
        || url.Contains("hd", StringComparison.OrdinalIgnoreCase)
        || url.Contains("cztv", StringComparison.OrdinalIgnoreCase)          // 浙江广电官方
        || url.Contains("wasu", StringComparison.OrdinalIgnoreCase);        // 华数官方

    /// <summary>内置湖南地方台合并进远程分组（远程源只有央视/卫视/广东等，无湖南本地台）。</summary>
    private static void AddBuiltinHunan(List<GroupDto> groups)
    {
        var hunan = groups.FirstOrDefault(g => g.Group == "湖南");
        if (hunan == null)
        {
            hunan = new GroupDto { Group = "湖南" };
            groups.Add(hunan);
        }
        foreach (var (id, name) in HunanChannels)
        {
            if (!HunanCode.TryGetValue(id, out var code)) continue;
            if (hunan.Channels.Any(c => NormalizeName(c.Name) == NormalizeName(name))) continue; // 已有同台不重复
            hunan.Channels.Add(new ChannelDto
            {
                Id = id, Name = name,
                Urls = [ $"{WsServer}{code}.m3u8", $"{CctvPrimary}{code}.m3u8" ],
            });
        }
    }

    /// <summary>内置央视官方 CDN（1080p 高清）并入远程央视组：远程源大多是 tsfile 480P，
    /// 官方 CDN 线路探测高分后会排到最前，解决"一打开 CCTV 就是 480P"。</summary>
    private static void AddBuiltinCctv(List<GroupDto> groups)
    {
        var cctv = groups.FirstOrDefault(g => g.Group == "央视");
        if (cctv == null)
        {
            cctv = new GroupDto { Group = "央视" };
            groups.Insert(0, cctv);
        }
        foreach (var (id, name) in CctvChannels)
        {
            if (!CctvCode.TryGetValue(id, out var code)) continue;
            var key = CctvKey(name);                  // "CCTV-1 综合" → "1"；精确匹配避免 CCTV13 撞上 CCTV1
            // 跳过 5+ 特例（单独处理，避免 cctv5 主线路误并进去）
            var ch = cctv.Channels.FirstOrDefault(c =>
                !NormalizeName(c.Name).Contains("5+") && CctvKey(c.Name) == key);
            if (ch == null)
            {
                ch = new ChannelDto { Id = id, Name = name };
                cctv.Channels.Add(ch);
            }
            AddLines(ch, $"{CctvPrimary}{code}.m3u8", $"{CctvFallback}{code}.m3u8");
        }

        // CCTV-5+ 特例（卫视 CDN 上的独立流）
        var plus = cctv.Channels.FirstOrDefault(c => NormalizeName(c.Name).Contains("5+"));
        if (plus == null)
        {
            plus = new ChannelDto { Id = "cctv-5plus", Name = "CCTV-5+ 体育赛事" };
            cctv.Channels.Add(plus);
        }
        AddLines(plus, $"{WsServer}cctv5p.m3u8", $"{CctvPrimary}cctv5p.m3u8");
    }

    /// <summary>给频道追加两条官方线路，总数控制在 MaxLinesPerChannel（先丢远端旧线路，保住官方高清）。</summary>
    private static void AddLines(ChannelDto ch, string a, string b)
    {
        if (!ch.Urls.Contains(a)) ch.Urls.Add(a);
        if (!ch.Urls.Contains(b)) ch.Urls.Add(b);
        if (ch.Urls.Count > MaxLinesPerChannel)
            ch.Urls = [.. ch.Urls.Take(MaxLinesPerChannel - 2), a, b];
    }

    /// <summary>组名归一化（不同源的"央视/央视频道"合并到同一组）。</summary>
    private static string NormalizeGroup(string g)
    {
        if (g.Contains("央视")) return "央视";
        if (g.Contains("卫视")) return "卫视";
        if (g.Contains("湖南")) return "湖南";
        return g;
    }

    /// <summary>频道名归一化（CCTV-1 / CCTV 1 / CCTV1 视为同一频道）。</summary>
    private static string NormalizeName(string n) =>
        n.Replace("-", "").Replace(" ", "").ToLowerInvariant();

    /// <summary>提取央视频道号（"CCTV-1 综合"/"CCTV13" → "1"/"13"），精确匹配防 CCTV13 撞上 CCTV1。</summary>
    private static string CctvKey(string n) =>
        Regex.Match(n.ToLowerInvariant(), "cctv[- ]?(\\d+)").Groups[1].Value;

    /// <summary>解析 m3u：按 #EXTINF 块切分（该源格式是"URL行 + $LR-线路描述?#EXTINF"黏在同一物理行，
    /// 必须块级解析）；同一频道的多线路合并为一个频道，最多保留 MaxLinesPerChannel 条。</summary>
    private static List<GroupDto> ParseM3u(string text)
    {
        var groupMap = new Dictionary<string, List<(string Key, string Name, List<string> Urls)>>();
        var order = new List<string>();

        void AddChannel(string group, string name, List<string> urls)
        {
            if (name.Length == 0 || urls.Count == 0) return;
            var key = NormalizeName(name);
            if (!groupMap.TryGetValue(group, out var list))
            {
                list = new List<(string, string, List<string>)>();
                groupMap[group] = list;
                order.Add(group);
            }
            var found = list.FindIndex(x => x.Key == key);
            if (found >= 0) list[found].Urls.AddRange(urls);            // 同频道多线路合并
            else list.Add((key, name, urls));
            var idx = found >= 0 ? found : list.Count - 1;
            if (list[idx].Urls.Count > MaxLinesPerChannel)
                list[idx].Urls.RemoveRange(MaxLinesPerChannel, list[idx].Urls.Count - MaxLinesPerChannel);
        }

        foreach (var block in Regex.Split(text, "(?=#EXTINF)"))
        {
            var nm = Regex.Match(block, "tvg-name=\"([^\"]*)\"");
            var gp = Regex.Match(block, "group-title=\"([^\"]*)\"");
            var name = nm.Success ? nm.Groups[1].Value : "";
            if (name.Length == 0) continue;                              // 跳过 #EXTM3U 头部块等
            var group = gp.Success && gp.Groups[1].Value.Length > 0 ? gp.Groups[1].Value : "其他";
            if (group == "公告" || group.Contains("广告") || group.Contains("更新时间")) continue; // 广告/说明组
            group = NormalizeGroup(group);
            // 先摘掉 tvg-logo 属性里的图片 URL，避免被误当成播放源
            var clean = Regex.Replace(block, "tvg-logo=\"[^\"]*\"", "");
            var urls = Regex.Matches(clean, "https?://[^\\s$\"']+").Select(m => m.Value).ToList();
            AddChannel(group, name, urls);
        }

        var groups = new List<GroupDto>();
        foreach (var g in order)
        {
            if (!groupMap.TryGetValue(g, out var list) || list.Count == 0) continue;
            var channels = list
                .Where(c => c.Name.Length > 0 && c.Urls.Count > 0)
                .Select(c => new ChannelDto { Id = c.Name, Name = c.Name, Urls = c.Urls })
                .ToList();
            if (channels.Count == 0) continue;
            groups.Add(new GroupDto { Group = g, Channels = channels });
        }
        return groups;
    }

    private static string BuildChannelsJson()
    {
        // 远程源就绪 → 用国内 IPTV 高清源（多线路）；否则用内置源兜底（离线可用）
        if (_remoteGroups is { Count: > 0 })
            return JsonSerializer.Serialize(_remoteGroups, JsonOpts);

        var groups = new List<object>();

        var cctv = new List<object>();
        foreach (var (id, name) in CctvChannels)
        {
            if (CctvCode.TryGetValue(id, out var code))
                cctv.Add(new { id, name, urls = new[] { $"{CctvPrimary}{code}.m3u8", $"{CctvFallback}{code}.m3u8" } });
        }
        // CCTV-5+ 特例（卫视 CDN 上的独立流）
        cctv.Add(new { id = "cctv-5plus", name = "CCTV-5+ 体育赛事", urls = new[] { $"{WsServer}cctv5p.m3u8", $"{CctvPrimary}cctv5p.m3u8" } });
        groups.Add(new { group = "央视", channels = cctv });

        var cgtn = new List<object>();
        foreach (var (id, name, urls) in CgtnChannels)
            cgtn.Add(new { id, name, urls });
        groups.Add(new { group = "国际 CGTN", channels = cgtn });

        var ws = new List<object>();
        foreach (var (id, name) in WsChannels)
        {
            if (WsCode.TryGetValue(id, out var code))
                ws.Add(new { id, name, urls = new[] { $"{WsServer}{code}.m3u8" } });
        }
        groups.Add(new { group = "卫视", channels = ws });

        // 湖南地方台：卫视 CDN 直连，主备双源（芒果 TV API 已失效）
        var hunan = new List<object>();
        foreach (var (id, name) in HunanChannels)
        {
            if (HunanCode.TryGetValue(id, out var code))
                hunan.Add(new { id, name, urls = new[] { $"{WsServer}{code}.m3u8", $"{CctvPrimary}{code}.m3u8" } });
        }
        groups.Add(new { group = "湖南", channels = hunan });

        return JsonSerializer.Serialize(groups);
    }
}
