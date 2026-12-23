using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

namespace Nova.Browser;

/// <summary>
/// 小考线的本地接收服务：手机 APK 通过局域网把「扫描件 + 学生信息」POST 到 <c>POST {base}/ingest</c>。
/// - 与网页翻译/电视服务不同，本服务必须<b>监听局域网网卡</b>（IPAddress.Any），否则手机连不上。
/// - 首选端口 8787（与 APK 约定一致）；被占用则随机端口，实际地址由二维码给出。
/// - 便捷页面 <c>GET /</c>：浏览器打开可确认「接收端在线」；<c>GET /ping</c> 供联调。
/// - 收到答卷后落盘到当前场次目录，并抛出 <see cref="PaperReceived"/> 通知窗口刷新列表。
/// </summary>
public sealed class SmallExamServer
{
    /// <summary>进程内唯一的接收服务实例。</summary>
    public static SmallExamServer Shared { get; } = new();

    /// <summary>首选端口（与 APK 契约一致）；被占用时回退随机端口。</summary>
    public const int PreferredPort = 8787;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    public int Port { get; private set; }
    /// <summary>局域网可达的基础地址（如 http://192.168.1.10:8787）。</summary>
    public string BaseUrl => $"http://{LanIp}:{Port}";
    /// <summary>本机局域网 IP（取不到则回退 127.0.0.1，此时手机连不上，需排查网络）。</summary>
    public string LanIp { get; private set; } = "127.0.0.1";

    /// <summary>
    /// 网络变化后重探播报地址。监听绑的是 <see cref="IPAddress.Any"/>，换 WiFi/插网线无需重启监听，
    /// 只要把二维码里播报的 IP 换掉即可。返回地址是否发生变化。
    /// </summary>
    public bool RefreshAddress()
    {
        if (_listener is null) return false;
        var ip = GetLanIp();
        if (string.Equals(ip, LanIp, StringComparison.Ordinal)) return false;
        Log($"局域网地址变化：{LanIp} → {ip}（端口 {Port}）");
        LanIp = ip;
        return true;
    }

    /// <summary>当前接收的场次（null = 未开启接收，收到上传会明确报错而非静默丢弃）。</summary>
    public SmallExamSession? Session { get; set; }

    /// <summary>收到一份答卷（在后台线程触发；订阅方需自行切到 UI 线程）。</summary>
    /// <remarks>
    /// 带上接收场次：界面可能因为「加入共享考试」等路径切了场次而服务器还停在旧对象上，
    /// 订阅方据此发现不一致并自动跟上，避免出现「手机提示上传成功、电脑列表里没有」。
    /// </remarks>
    public event Action<SmallExamSession, ReceivedPaper>? PaperReceived;

    /// <summary>课堂讲评的一次性口令（二维码窗口打开时生成；空 = 不校验）。</summary>
    public string ClassroomToken { get; set; } = "";

    /// <summary>课堂讲评收到一张学生解答照片（在后台线程触发；订阅方需自行切到 UI 线程）。</summary>
    public event Action<ClassroomPhoto>? ClassroomPhotoReceived;

    /// <summary>手机最近一次打开拍照页的时间（UTC）：电脑端据此收起二维码。</summary>
    public DateTime ClassroomPhoneSeenAt { get; private set; } = DateTime.MinValue;

    private int _classroomSeq;

    /// <summary>讲题拍题的临时口令（讲题窗口显示拍题码时生成；收起 / 关窗即清空）。</summary>
    public string LessonToken { get; set; } = "";

    /// <summary>讲题窗口收到一张题目照片（在后台线程触发；订阅方需自行切到 UI 线程）。</summary>
    public event Action<LessonPhoto>? LessonPhotoReceived;

    private int _lessonSeq;

    /// <summary>课件助手对话的拍照口令（输入框下方拍照二维码显示时生成；收起 / 关面板即清空）。</summary>
    public string AgentPhotoToken { get; set; } = "";

    /// <summary>课件助手对话收到一张手机照片（在后台线程触发；订阅方需自行切到 UI 线程）。</summary>
    public event Action<LessonPhoto>? AgentPhotoReceived;

    /// <summary>课件助手对话收到一条手机打字的文字（在后台线程触发；订阅方需自行切到 UI 线程）。</summary>
    public event Action<string>? AgentPhotoTextReceived;

    private int _agentPhotoSeq;

    /// <summary>手机端切换了「手动选人 / 全自动识别」方式（参数为 manual / auto）。</summary>
    public event Action<string>? InfoModeChanged;

    /// <summary>日志：%DataRoot%\small-exam.log（排查手机连不上的问题）。</summary>
    private static readonly string LogPath = Path.Combine(App.DataRoot, "small-exam.log");
    private static void Log(string msg)
    {
        try { File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\r\n"); } catch { }
    }

    /// <summary>界面侧的事件也写进同一个小考日志，方便排查「手机说传上来了、电脑没变化」。</summary>
    internal static void LogUi(string msg) => Log(msg);

    private const int MaxHeaderBytes = 64 * 1024;
    private const int MaxBodyBytes = 40 * 1024 * 1024;   // 40MB：A4/300dpi JPEG 通常 <5MB，留足余量

    /// <summary>启动监听（幂等）。返回是否成功。</summary>
    public bool EnsureStarted()
    {
        if (_listener != null) return true;
        lock (this)
        {
            if (_listener != null) return true;
            LanIp = GetLanIp();
            TcpListener? l = null;
            try { l = new TcpListener(IPAddress.Any, PreferredPort); l.Start(); }
            catch
            {
                try { l = new TcpListener(IPAddress.Any, 0); l.Start(); }
                catch (Exception ex) { Log("启动失败：" + ex.Message); return false; }
            }
            Port = ((IPEndPoint)l.LocalEndpoint).Port;
            _listener = l;
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => AcceptLoop(l, _cts.Token));
            Log($"接收服务已启动：{BaseUrl}（端口 {Port}）");
            return true;
        }
    }

    /// <summary>停止监听。</summary>
    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
    }

    private async Task AcceptLoop(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await l.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => HandleClient(client));
        }
    }

    // ==================== HTTP ====================

    private async Task HandleClient(TcpClient client)
    {
        try
        {
            using var ns = client.GetStream();

            // 先读到请求头结束（\r\n\r\n），再按 Content-Length 精确读 body
            var acc = new MemoryStream();
            var tmp = new byte[8192];
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                var n = await ns.ReadAsync(tmp);
                if (n <= 0) return;
                acc.Write(tmp, 0, n);
                if (acc.Length > MaxHeaderBytes) return;
                headerEnd = FindHeaderEnd(acc.GetBuffer(), (int)acc.Length);
            }
            var prefix = acc.GetBuffer();
            var headerText = Encoding.ASCII.GetString(prefix, 0, headerEnd);
            var lines = headerText.Replace("\r\n", "\n").Split('\n');
            var requestLine = lines[0].Split(' ');
            if (requestLine.Length < 2) return;

            var method = requestLine[0].ToUpperInvariant();
            var target = requestLine[1];
            var qIdx = target.IndexOf('?');
            var path = qIdx >= 0 ? target[..qIdx] : target;

            var headers = ParseHeaders(lines);
            var contentLength = headers.TryGetValue("content-length", out var cl) && int.TryParse(cl, out var clv) ? clv : 0;

            byte[] body;
            if (contentLength > 0)
            {
                if (contentLength > MaxBodyBytes) { await SendJson(ns, 413, "{\"ok\":false,\"error\":\"文件过大\"}"); return; }
                body = new byte[contentLength];
                var already = (int)acc.Length - (headerEnd + 4);
                if (already > 0) Array.Copy(prefix, headerEnd + 4, body, 0, Math.Min(already, contentLength));
                var got = Math.Max(0, already);
                while (got < contentLength)
                {
                    var n = await ns.ReadAsync(body.AsMemory(got));
                    if (n <= 0) break;
                    got += n;
                }
            }
            else body = [];

            switch (path)
            {
                case "/" or "/index.html":
                    await SendText(ns, "text/html; charset=utf-8", InfoPage());
                    break;
                case "/app" or "/app/":
                    // 网页版拍照上传（实验）：手机浏览器直接打开，不装 APK
                    await SendText(ns, "text/html; charset=utf-8", WebAppPage());
                    break;
                case "/classroom" or "/classroom/":
                    // 课堂讲评：手机拍照 → 电脑分析 → 投屏讲解（极简页，不依赖小考场次）
                    await SendText(ns, "text/html; charset=utf-8", ClassroomPage().Replace("__PHONE__", PhoneInputHub.Token));
                    break;
                case "/classroom/upload":
                    if (method != "POST")
                    {
                        await SendJson(ns, 405, "{\"ok\":false,\"error\":\"请使用 POST\"}");
                        break;
                    }
                    await HandleClassroomUpload(ns, headers, target, body);
                    break;
                case "/classroom/ping":
                    await HandleClassroomPing(ns, target);
                    break;
                case "/classroom/cmd":
                    if (method != "POST")
                    {
                        await SendJson(ns, 405, "{\"ok\":false,\"error\":\"请使用 POST\"}");
                        break;
                    }
                    await HandleClassroomCommand(ns, target);
                    break;
                case "/classroom/state":
                    await SendJson(ns, 200,
                        "{\"ok\":true,\"review\":" + (RemoteControlHub.ReviewOnTop ? "true" : "false") + "}");
                    break;
                case "/lesson" or "/lesson/":
                    // 讲题拍题：手机拍一张题目，电脑识别题干后回填讲题窗口
                    await SendText(ns, "text/html; charset=utf-8", LessonPage());
                    break;
                case "/lesson/upload":
                    if (method != "POST")
                    {
                        await SendJson(ns, 405, "{\"ok\":false,\"error\":\"请使用 POST\"}");
                        break;
                    }
                    await HandleLessonUpload(ns, headers, target, body);
                    break;
                case "/agentphoto" or "/agentphoto/":
                    // 课件助手：手机扫码拍照 → 照片直接加到对话输入框
                    await SendText(ns, "text/html; charset=utf-8", AgentPhotoPage());
                    break;
                case "/agentphoto/upload":
                    if (method != "POST")
                    {
                        await SendJson(ns, 405, "{\"ok\":false,\"error\":\"请使用 POST\"}");
                        break;
                    }
                    await HandleAgentPhotoUpload(ns, headers, target, body);
                    break;
                case "/agentphoto/text":
                    if (method != "POST")
                    {
                        await SendJson(ns, 405, "{\"ok\":false,\"error\":\"请使用 POST\"}");
                        break;
                    }
                    await HandleAgentPhotoText(ns, target, body);
                    break;
                case "/remote" or "/remote/":
                    await HandleRemotePage(ns, target);
                    break;
                case "/remote/cmd":
                    await HandleRemoteCommand(ns, target, method);
                    break;
                case "/type" or "/type/":
                    // 手机当键盘：手机浏览器打开输入页，发来的文字填入 Nova 当前输入框
                    await HandlePhoneInputPage(ns, target);
                    break;
                case "/type/send":
                    await HandlePhoneInputSend(ns, target, method, body);
                    break;
                case "/type/result":
                    await HandlePhoneInputResult(ns, target);
                    break;
                case "/hub" or "/hub/":
                    // 手机端总入口：所有课堂二维码都指向这里，扫任意一个即可看到全部模块
                    await HandleMobileHubPage(ns, target);
                    break;
                case "/hub/state":
                    await HandleMobileHubState(ns, target);
                    break;
                case "/hub/login":
                    await HandleMobileHubLogin(ns, target);
                    break;
                case "/hub/logout":
                    await HandleMobileHubLogout(ns, target);
                    break;
                case "/board" or "/board/":
                    await HandleWhiteboardPage(ns, target);
                    break;
                case "/board/state":
                    await HandleWhiteboardState(ns, target);
                    break;
                case "/board/cmd":
                    await HandleWhiteboardCommand(ns, target, method);
                    break;
                case "/ping":
                    await SendJson(ns, 200, "{\"ok\":true}");
                    break;
                case "/session":
                    await HandleSessionInfo(ns, headers);
                    break;
                case "/mode":
                    await HandleSetMode(ns, headers, target);
                    break;
                case "/progress":
                    await HandleProgress(ns, headers, target);
                    break;
                case "/stack":
                    await HandleStackInfo(ns, headers, target);
                    break;
                case "/paper":
                    await HandlePaper(ns, headers, target);
                    break;
                case "/review" or "/review/":
                    await HandleReviewPage(ns, headers, target);
                    break;
                case "/review/image":
                    await HandleReviewImage(ns, headers, target);
                    break;
                case "/ingest":
                    if (method != "POST") { await SendJson(ns, 405, "{\"ok\":false,\"error\":\"请使用 POST\"}"); break; }
                    await HandleIngest(ns, headers, body);
                    break;
                default:
                    await SendJson(ns, 404, "{\"ok\":false,\"error\":\"未知路径\"}");
                    break;
            }
        }
        catch (Exception ex) { Log("请求处理异常：" + ex.Message); }
        finally { client.Dispose(); }
    }

    // ==================== 课堂遥控 ====================

    private async Task HandleRemotePage(NetworkStream ns, string target)
    {
        var token = QueryParam(target, "t");
        if (!RemoteControlHub.IsActive(token))
        {
            await SendText(ns, "text/html; charset=utf-8", RemoteGonePage);
            return;
        }
        await SendText(ns, "text/html; charset=utf-8", RemotePage(token));
    }

    private async Task HandleRemoteCommand(NetworkStream ns, string target, string method)
    {
        if (method != "POST")
        {
            await SendJson(ns, 405, "{\"ok\":false,\"error\":\"请使用 POST\"}");
            return;
        }

        var token = QueryParam(target, "t");
        var command = QueryParam(target, "c");
        if (!RemoteControlHub.Accept(token, command))
        {
            await SendJson(ns, 403, "{\"ok\":false,\"error\":\"控制已失效，请重新扫码\"}");
            return;
        }
        await SendJson(ns, 200, "{\"ok\":true}");
    }

    private static string RemotePage(string token) =>
        RemotePageTemplate.Replace("__TOKEN__", token).Replace("__HUB__", MobileHub.Token);

    private const string RemotePageTemplate = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1,user-scalable=no">
        <title>Nova 课堂遥控</title>
        <style>
          :root{--bg:#0b1220;--panel:#151f31;--line:#27374f;--fg:#eaf1fb;--muted:#8ea3c2;
                --blue:#2563eb;--red:#dc2626;--green:#16a34a}
          *{box-sizing:border-box}
          body{margin:0;min-height:100vh;background:radial-gradient(900px 600px at 50% -10%,#17233a,#0b1220 60%);
               color:var(--fg);font-family:"Microsoft YaHei UI",system-ui,sans-serif;
               display:flex;flex-direction:column;padding:22px;touch-action:manipulation}
          h1{font-size:22px;margin:4px 0 4px}
          .sub{color:var(--muted);font-size:13px;margin:0 0 20px}
          .grid{display:grid;grid-template-columns:1fr 1fr;gap:12px}
          button{min-height:92px;border-radius:16px;border:1px solid var(--line);background:var(--panel);
                 color:var(--fg);font-size:19px;font-weight:700;font-family:inherit;cursor:pointer}
          button:active{filter:brightness(1.25)}
          button.primary{background:var(--blue);border-color:#3b82f6;color:#fff}
          button.board{background:#14532d;border-color:#22c55e;color:#dcfce7}
          button.danger{background:#3b1212;border-color:#7f1d1d;color:#fecaca}
          button.wide{grid-column:1/-1;min-height:74px}
          .lbl{display:block;font-size:12px;font-weight:500;color:var(--muted);margin-top:4px}
          button.primary .lbl,button.board .lbl,button.danger .lbl{color:rgba(255,255,255,.72)}
          .tip{margin-top:auto;padding-top:18px;color:var(--muted);font-size:13px;text-align:center}
          .dot{display:inline-block;width:8px;height:8px;border-radius:99px;background:var(--green);
               margin-right:6px;vertical-align:middle}
        </style>
        </head>
        <body>
          <h1>课堂遥控</h1>
          <p class="sub"><span class="dot"></span>已连接电脑端课件</p>
          <div class="grid">
            <button data-c="prev">◀ 上一步<span class="lbl">讲解步骤</span></button>
            <button class="primary" data-c="next">下一步 ▶<span class="lbl">讲解步骤</span></button>
            <button data-c="fileprev">◀ 上一份<span class="lbl">切换课件</span></button>
            <button data-c="filenext">下一份 ▶<span class="lbl">切换课件</span></button>
            <button class="wide" data-c="playpause">⏯ 播放 / 暂停<span class="lbl">课件里的音频 · 视频</span></button>
            <button class="board" data-c="board">白板<span class="lbl">打开批注白板</span></button>
            <button class="danger" data-c="exit">退出课堂<span class="lbl">结束播放</span></button>
            <button class="board wide" onclick="location.href='/board?t=__HUB__'">控制白板<span class="lbl">最大化 · 移动 · 新建板书 · 撤销 · 保存</span></button>
          </div>
          <p id="tip" class="tip">点击按钮控制投影；手机与电脑需在同一网络</p>
          <script>
            var T = "__TOKEN__";
            var tip = document.getElementById('tip');
            var timer = 0;
            function show(text) {
              tip.textContent = text;
              clearTimeout(timer);
              timer = setTimeout(function () { tip.textContent = '点击按钮控制投影；手机与电脑需在同一网络'; }, 1800);
            }
            async function send(c) {
              if (c === 'exit' && !confirm('退出课堂播放？')) return;
              try {
                var r = await fetch('/remote/cmd?t=' + encodeURIComponent(T) + '&c=' + c, { method: 'POST' });
                if (!r.ok) {
                  // 课堂已结束：回入口，避免老师对着失效按钮反复点
                  show('课堂已结束，正在返回入口…');
                  setTimeout(function () { location.href = '/hub?t=__HUB__'; }, 1200);
                  return;
                }
                show('已发送');
                if (c === 'exit') {
                  setTimeout(function () { location.href = '/hub?t=__HUB__'; }, 1400);
                }
              } catch (e) {
                show('网络断开，请检查 Wi-Fi');
              }
            }
            document.querySelectorAll('button[data-c]').forEach(function (b) {
              b.onclick = function () { send(b.dataset.c); };
            });
          </script>
        </body>
        </html>
        """;

    private const string RemoteGonePage = """
        <!doctype html>
        <html lang="zh-CN"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>遥控已失效</title>
        <style>body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;
        background:#0b1220;color:#eaf1fb;font-family:"Microsoft YaHei UI",system-ui,sans-serif;text-align:center;padding:24px}
        h1{font-size:20px;margin:0 0 10px}p{color:#8ea3c2;font-size:14px;line-height:1.7;margin:0}</style>
        </head><body><div><h1>遥控已失效</h1>
        <p>课堂播放可能已关闭，或已重新打开课件。<br>请在电脑上重新点「遥控」，再扫新的二维码。</p>
        </div></body></html>
        """;

    /// <summary>
    /// 顺序拍的某一摞当前身份（手机拍照页轮询）：电脑识别出姓名后，手机把“考生N”换成真实姓名。
    /// 只返回姓名/学号/班级，不涉及分数或其他学生。
    /// </summary>
    private async Task HandleStackInfo(NetworkStream ns, Dictionary<string, string> headers, string target)
    {
        var session = Session;
        if (session is null)
        {
            await SendJson(ns, 409, "{\"ok\":false,\"error\":\"Nova 未开启接收：请先在小考窗口新建/选择一个场次\"}");
            return;
        }
        if (session.Token.Length > 0 && !TokenOk(headers, session.Token))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"口令不正确\"}");
            return;
        }
        var stackId = QueryParam(target, "stack_id").Trim();
        if (stackId.Length == 0)
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"缺少 stack_id\"}");
            return;
        }

        ReceivedPaper? named;
        lock (session.Papers)
            named = session.Papers.FirstOrDefault(p => p.StackId == stackId && p.StudentName.Length > 0);

        var name = named?.StudentName ?? "";
        var recognized = name.Length > 0 && !name.StartsWith("考生", StringComparison.Ordinal);
        await SendJson(ns, 200, JsonSerializer.Serialize(new
        {
            ok = true,
            recognized,
            name = recognized ? name : "",
            no = named?.StudentNo ?? "",
            class_name = named?.ClassName ?? "",
        }));
    }

    /// <summary>
    /// 某个学生已上传的页（网页版“续拍”用）：关掉页面重新扫码后，手机据此恢复
    /// 「哪几页已上传、哪几页还没拍」，不必重拍已传的页。
    /// 只返回页码与序号，不暴露分数/其他学生。
    /// </summary>
    private async Task HandleProgress(NetworkStream ns, Dictionary<string, string> headers, string target)
    {
        var session = Session;
        if (session is null)
        {
            await SendJson(ns, 409, "{\"ok\":false,\"error\":\"Nova 未开启接收：请先在小考窗口新建/选择一个场次\"}");
            return;
        }
        if (session.Token.Length > 0 && !TokenOk(headers, session.Token))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"口令不正确\"}");
            return;
        }

        var classId = QueryParam(target, "class_id");
        // 也收班名：老数据/自动识别的答卷可能没有班 Id，只有班名，靠它才能避免跨班串号。
        var className = QueryParam(target, "class_name");
        var no = QueryParam(target, "no");
        var name = QueryParam(target, "name");
        List<object> pages;
        lock (session.Papers)
        {
            pages = session.Papers
                .Where(p => SameStudent(p, no, name) && SameClass(p, classId, className))
                .OrderBy(p => p.PageNo)
                .Select(p => (object)new
                {
                    page = p.PageNo,
                    seq = p.Seq,
                    time = p.ReceivedAt.ToString("HH:mm"),
                })
                .ToList();
        }
        await SendJson(ns, 200, JsonSerializer.Serialize(new { ok = true, pages }));
    }

    /// <summary>
    /// 取回已上传的原图（网页版“调整”用）：手机不必重拍，拉回原图重新拖四角后覆盖上传。
    /// 图片请求无法带 Authorization 头（&lt;img&gt; 直接用），因此也接受 <c>?t=口令</c>。
    /// </summary>
    private async Task HandlePaper(NetworkStream ns, Dictionary<string, string> headers, string target)
    {
        var session = Session;
        if (session is null)
        {
            await SendJson(ns, 409, "{\"ok\":false,\"error\":\"Nova 未开启接收：请先在小考窗口新建/选择一个场次\"}");
            return;
        }
        if (session.Token.Length > 0
            && !TokenOk(headers, session.Token)
            && !string.Equals(QueryParam(target, "t"), session.Token, StringComparison.Ordinal))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"口令不正确\"}");
            return;
        }
        if (!int.TryParse(QueryParam(target, "seq"), out var seq) || seq <= 0)
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"缺少 seq\"}");
            return;
        }

        ReceivedPaper? paper;
        lock (session.Papers) paper = session.Papers.FirstOrDefault(p => p.Seq == seq);
        if (paper is null || paper.ImageFile.Length == 0)
        {
            await SendJson(ns, 404, "{\"ok\":false,\"error\":\"找不到这份答卷\"}");
            return;
        }

        byte[] bytes;
        try { bytes = await File.ReadAllBytesAsync(SmallExamStore.ToAbsolute(session.Id, paper.ImageFile)); }
        catch
        {
            await SendJson(ns, 404, "{\"ok\":false,\"error\":\"原图已不存在\"}");
            return;
        }
        var ctype = Path.GetExtension(paper.ImageFile).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            _ => "image/jpeg",
        };
        await SendBytes(ns, 200, ctype, bytes);
    }

    // ==================== 手机看批改图 ====================

    /// <summary>
    /// 手机扫码看批改图：按学生分组的 HTML 页面（同一局域网访问）。
    /// 页面和图片都带场次口令 <c>?t=</c>，图片请求不能带 Authorization 头。
    /// </summary>
    private async Task HandleReviewPage(NetworkStream ns, Dictionary<string, string> headers, string target)
    {
        var session = Session;
        if (session is null)
        {
            await SendText(ns, "text/html; charset=utf-8",
                ReviewNoticePage("Nova 没有选中场次", "请先在电脑的小考窗口选择或新建一个场次，再扫码。"));
            return;
        }
        if (!ReviewTokenOk(session, headers, target))
        {
            await SendText(ns, "text/html; charset=utf-8",
                ReviewNoticePage("口令不正确", "请重新扫描电脑上「手机看批改图」窗口里的二维码。"));
            return;
        }
        var suffix = session.Token.Length > 0 ? "&t=" + Uri.EscapeDataString(session.Token) : "";
        await SendText(ns, "text/html; charset=utf-8", ReviewPage(session, suffix));
    }

    /// <summary>返回一张批改图；<c>?w=360</c> 时按宽度生成并缓存缩略图，避免手机一次拉几十张原图。</summary>
    private async Task HandleReviewImage(NetworkStream ns, Dictionary<string, string> headers, string target)
    {
        var session = Session;
        if (session is null)
        {
            await SendJson(ns, 409, "{\"ok\":false,\"error\":\"Nova 没有选中场次\"}");
            return;
        }
        if (!ReviewTokenOk(session, headers, target))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"口令不正确\"}");
            return;
        }
        if (!int.TryParse(QueryParam(target, "seq"), out var seq) || seq <= 0)
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"缺少 seq\"}");
            return;
        }

        ReceivedPaper? paper;
        lock (session.Papers) paper = session.Papers.FirstOrDefault(p => p.Seq == seq);
        if (paper is null)
        {
            await SendJson(ns, 404, "{\"ok\":false,\"error\":\"找不到这份答卷\"}");
            return;
        }

        var path = SmallExamAnnotate.FileFor(session.Id, paper);
        if (!File.Exists(path))
        {
            await SendJson(ns, 404, "{\"ok\":false,\"error\":\"这页还没有生成批改图\"}");
            return;
        }
        if (int.TryParse(QueryParam(target, "w"), out var width) && width > 0)
            path = await ReviewThumbAsync(path, Math.Clamp(width, 120, 1600));

        byte[] bytes;
        try { bytes = await File.ReadAllBytesAsync(path); }
        catch
        {
            await SendJson(ns, 404, "{\"ok\":false,\"error\":\"批改图已不存在\"}");
            return;
        }
        var ctype = Path.GetExtension(path).ToLowerInvariant() == ".png" ? "image/png" : "image/jpeg";
        await SendBytes(ns, 200, ctype, bytes);
    }

    private static bool ReviewTokenOk(SmallExamSession session, Dictionary<string, string> headers, string target)
        => session.Token.Length == 0
           || TokenOk(headers, session.Token)
           || string.Equals(QueryParam(target, "t"), session.Token, StringComparison.Ordinal);

    /// <summary>缩略图并发上限：同时生成太多会抢占老师电脑的 CPU。</summary>
    private static readonly SemaphoreSlim ThumbGate = new(2, 2);

    private static async Task<string> ReviewThumbAsync(string srcPath, int width)
    {
        var dir = Path.Combine(Path.GetDirectoryName(srcPath)!, ".thumbs");
        var outPath = Path.Combine(dir,
            Path.GetFileNameWithoutExtension(srcPath) + $"_w{width}.jpg");
        try
        {
            if (File.Exists(outPath) && File.GetLastWriteTimeUtc(outPath) >= File.GetLastWriteTimeUtc(srcPath))
                return outPath;
        }
        catch { /* 读时间失败就走生成 */ }

        await ThumbGate.WaitAsync();
        try
        {
            if (File.Exists(outPath) && File.GetLastWriteTimeUtc(outPath) >= File.GetLastWriteTimeUtc(srcPath))
                return outPath;
            Directory.CreateDirectory(dir);
            using var src = Cv2.ImRead(srcPath, ImreadModes.Color);
            if (src.Empty()) return srcPath;
            var tw = Math.Min(width, src.Width);
            var th = Math.Max(1, (int)Math.Round(src.Height * (double)tw / src.Width));
            using var resized = new Mat();
            Cv2.Resize(src, resized, new OpenCvSharp.Size(tw, th), 0, 0, InterpolationFlags.Area);
            Cv2.ImEncode(".jpg", resized, out var buf,
                new ImageEncodingParam(ImwriteFlags.JpegQuality, 78));
            await File.WriteAllBytesAsync(outPath, buf);
        }
        catch { return srcPath; }
        finally { ThumbGate.Release(); }
        return outPath;
    }

    /// <summary>按学生分组的批改图页面：每人一张卡片，每页一个缩略图，点开看大图。</summary>
    private static string ReviewPage(SmallExamSession session, string suffix)
    {
        ReceivedPaper[] papers;
        lock (session.Papers)
            papers = session.Papers.OrderBy(p => p.ClassName).ThenBy(p => p.StudentNo)
                .ThenBy(p => p.PageNo).ToArray();
        var ready = papers.Count(p => File.Exists(SmallExamAnnotate.FileFor(session.Id, p)));
        var groups = papers.GroupBy(p => SmallExamStudentRow.KeyOf(session, p));

        var sb = new StringBuilder(16 * 1024);
        sb.Append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">")
          .Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1,viewport-fit=cover\">")
          .Append("<meta name=\"theme-color\" content=\"#1d4ed8\"><title>")
          .Append(Html(session.Name.Length > 0 ? session.Name : "小考")).Append(" · 批改图</title><style>")
          .Append(":root{--bg:#f2f4f8;--card:#fff;--fg:#18202f;--muted:#6b7280;--line:#e5e8ef;--ok:#0b7a45;--soft:#eef2f9}")
          .Append("*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}")
          .Append("body{margin:0;background:var(--bg);color:var(--fg);")
          .Append("font:15px/1.55 -apple-system,BlinkMacSystemFont,\"PingFang SC\",\"Microsoft YaHei\",sans-serif}")
          .Append(".wrap{max-width:760px;margin:0 auto;padding:10px 12px calc(24px + env(safe-area-inset-bottom))}")
          .Append(".hd{padding:8px 4px 12px}.hd h1{font-size:18px;margin:0;font-weight:700}")
          .Append(".hd .sub{font-size:12.5px;color:var(--muted);margin-top:3px}")
          .Append(".stu{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:12px;")
          .Append("margin-bottom:10px;box-shadow:0 1px 2px rgba(16,24,40,.04)}")
          .Append(".who{display:flex;align-items:baseline;gap:8px}.who .nm{font-size:16px;font-weight:700}")
          .Append(".who .no{font-size:12px;color:var(--muted)}.who .score{margin-left:auto;font-size:13px;font-weight:700;color:var(--ok)}")
          .Append(".who .score.none{color:var(--muted);font-weight:500}")
          .Append(".pgs{display:grid;grid-template-columns:repeat(auto-fill,minmax(120px,1fr));gap:8px;margin-top:10px}")
          .Append("a.pg{display:block;border:1px solid var(--line);border-radius:10px;overflow:hidden;")
          .Append("background:var(--soft);text-decoration:none;color:inherit}")
          .Append("a.pg img{display:block;width:100%;height:150px;object-fit:cover;object-position:top;background:#fff}")
          .Append("a.pg .cap{display:flex;align-items:center;justify-content:space-between;gap:6px;")
          .Append("padding:6px 8px;font-size:11.5px;color:var(--muted)}")
          .Append("a.pg .cap b{color:var(--fg)}")
          .Append(".miss{display:flex;align-items:center;justify-content:center;height:150px;color:var(--muted);")
          .Append("font-size:12px;text-align:center;padding:8px;border:1px dashed var(--line);border-radius:10px}")
          .Append(".tip{background:#eef4ff;color:#1e40af;border-radius:10px;padding:10px 12px;font-size:12.5px;line-height:1.6;margin:4px 0 10px}")
          .Append(".foot{color:var(--muted);font-size:11.5px;text-align:center;padding:14px 6px;line-height:1.7}")
          .Append("</style></head><body><div class=\"wrap\"><div class=\"hd\"><h1>")
          .Append(Html(session.Name.Length > 0 ? session.Name : "小考批改图"))
          .Append("</h1><div class=\"sub\">").Append(papers.Length).Append(" 页答卷 · 已生成 ")
          .Append(ready).Append(" 张批改图 · 点开看大图</div></div>");

        if (ready == 0)
            sb.Append("<div class=\"tip\">还没有生成批改图：请在电脑的小考窗口点「更多 → 批改图…」，")
              .Append("生成后再刷新本页。</div>");

        foreach (var g in groups)
        {
            var list = SmallExamStudentRow.DedupeByPage(g).ToArray();
            // 姓名/学号/班级从整摞里取第一个非空值：第 2 页起常常只写了姓名
            var name = list.Select(p => p.StudentName).FirstOrDefault(x => x.Length > 0) ?? "";
            var no = list.Select(p => p.StudentNo).FirstOrDefault(x => x.Length > 0) ?? "";
            var cls = list.Select(p => p.ClassName.Length > 0 ? p.ClassName : session.ClassOf(p))
                          .FirstOrDefault(x => x.Length > 0) ?? "";
            var graded = list.Where(p => p.ScoresByQuestion.Count > 0).ToArray();
            var total = graded.Sum(p => p.Score);
            sb.Append("<div class=\"stu\"><div class=\"who\"><span class=\"nm\">")
              .Append(Html(name.Length > 0 ? name : "未命名")).Append("</span>");
            if (no.Length > 0)
                sb.Append("<span class=\"no\">").Append(Html(no)).Append("</span>");
            if (cls.Length > 0)
                sb.Append("<span class=\"no\">").Append(Html(cls)).Append("</span>");
            sb.Append(graded.Length > 0
                ? $"<span class=\"score\">总分 {total}</span>"
                : "<span class=\"score none\">未判分</span>");
            sb.Append("</div><div class=\"pgs\">");

            foreach (var p in list)
            {
                if (!File.Exists(SmallExamAnnotate.FileFor(session.Id, p)))
                {
                    sb.Append("<div class=\"miss\">第").Append(p.PageNo).Append("页<br>未生成批改图</div>");
                    continue;
                }
                var url = "/review/image?seq=" + p.Seq + suffix;
                sb.Append("<a class=\"pg\" href=\"").Append(url).Append("\" target=\"_blank\" rel=\"noopener\">")
                  .Append("<img loading=\"lazy\" src=\"").Append(url).Append("&w=360\" alt=\"第")
                  .Append(p.PageNo).Append("页\">")
                  .Append("<span class=\"cap\"><b>第").Append(p.PageNo).Append("页</b><span>")
                  .Append(p.ScoresByQuestion.Count > 0 ? p.Score + "分" : "未判分")
                  .Append("</span></span></a>");
            }
            sb.Append("</div></div>");
        }

        sb.Append("<div class=\"tip\">长按大图可保存到手机相册；保存后即使关闭页面也能在相册里离线查看。</div>")
          .Append("<div class=\"foot\">批改图保存在老师的电脑上，不经过云端。<br>")
          .Append("手机需与电脑连同一个 Wi-Fi，电脑上的 Nova 保持打开。</div></div></body></html>");
        return sb.ToString();
    }

    private static string Html(string s) => WebUtility.HtmlEncode(s ?? "");

    private static string ReviewNoticePage(string title, string text) =>
        "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">" +
        "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
        "<title>" + Html(title) + "</title></head>" +
        "<body style=\"margin:0;background:#f2f4f8;color:#18202f;" +
        "font:15px/1.7 -apple-system,BlinkMacSystemFont,'PingFang SC','Microsoft YaHei',sans-serif\">" +
        "<div style=\"max-width:560px;margin:15vh auto 0;padding:0 20px;text-align:center\">" +
        "<div style=\"background:#fff;border:1px solid #e5e8ef;border-radius:14px;padding:24px 20px\">" +
        "<h1 style=\"font-size:18px;margin:0 0 8px\">" + Html(title) + "</h1>" +
        "<p style=\"margin:0;color:#6b7280;font-size:13.5px\">" + Html(text) + "</p>" +
        "</div></div></body></html>";

    /// <summary>取 URL 查询参数（自动做 URL 解码）。</summary>
    private static string QueryParam(string target, string name)
    {
        var q = target.IndexOf('?');
        if (q < 0) return "";
        foreach (var kv in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = kv.IndexOf('=');
            var key = eq >= 0 ? kv[..eq] : kv;
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) continue;
            var value = eq >= 0 ? kv[(eq + 1)..] : "";
            try { return Uri.UnescapeDataString(value.Replace('+', ' ')); }
            catch { return value; }
        }
        return "";
    }

    /// <summary>
    /// 会话信息（手机连上后随时可再拉一次）：场次名、<b>每生页数与页名</b>、题目数、学生名册。
    /// 用途：①手机按名册选人（不再手输学号姓名）；②老师改完页数后手机不必重扫码也能拿到新页数；
    /// ③手机可据此提示"谁还没拍/谁没拍齐"。口令与 /ingest 同规则（设了口令就必须带对）。
    /// </summary>
    private async Task HandleSessionInfo(NetworkStream ns, Dictionary<string, string> headers)
    {
        var session = Session;
        if (session is null)
        {
            await SendJson(ns, 409, "{\"ok\":false,\"error\":\"Nova 未开启接收：请先在小考窗口新建/选择一个场次\"}");
            return;
        }
        if (session.Token.Length > 0 && !TokenOk(headers, session.Token))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"口令不正确\"}");
            return;
        }
        // 名册里直接带上「已拍哪几页 / 是否拍齐」，手机选人时能一眼区分已完成和未完成。
        List<ReceivedPaper> papers;
        lock (session.Papers) papers = session.Papers.ToList();
        var needPages = Math.Max(1, session.Plan.PageCount);
        (int[] Pages, bool Complete) ProgressOf(string classId, string className, string no, string name)
        {
            var pages = papers
                .Where(p => SameStudent(p, no, name) && SameClass(p, classId, className))
                .Select(p => p.PageNo)
                .Distinct()
                .OrderBy(n => n)
                .ToArray();
            return (pages, pages.Length >= needPages);
        }

        await SendJson(ns, 200, JsonSerializer.Serialize(new
        {
            ok = true,
            v = 1,
            app = "nova-small-exam",
            session = session.SessionKey,
            name = session.Name,
            infoMode = session.InfoMode,
            questions = session.Plan.AllQuestions.Count(),
            pages = session.Plan.PageCount,
            pageLabels = session.Plan.Pages.Select(p => p.Name).ToArray(),
            // 本次考试参加的班级（手机按班分组选人；旧客户端只读下面打平的 roster 也能用）
            classes = session.Classes.Select(c => new
            {
                id = c.ClassId,
                name = c.Name,
                students = c.Students.Select(r =>
                {
                    var up = ProgressOf(c.ClassId, c.Name, r.No, r.Name);
                    return new
                    {
                        no = r.No,
                        name = r.Name,
                        uploaded = up.Pages,
                        complete = up.Complete,
                    };
                }).ToArray(),
            }).ToArray(),
            roster = session.AllStudents.Select(r =>
            {
                var up = ProgressOf("", "", r.No, r.Name);
                return new
                {
                    no = r.No,
                    name = r.Name,
                    uploaded = up.Pages,
                    complete = up.Complete,
                };
            }).ToArray(),
        }));
    }

    /// <summary>
    /// 手机端选择考生信息方式：<c>?mode=manual</c>（手动选人，不调模型）或 <c>?mode=auto</c>（全自动识别）。
    /// 存在场次里，电脑端据此决定「切割完成后是否自动调视觉模型」。
    /// </summary>
    private async Task HandleSetMode(NetworkStream ns, Dictionary<string, string> headers, string target)
    {
        var session = Session;
        if (session is null)
        {
            await SendJson(ns, 409, "{\"ok\":false,\"error\":\"Nova 未开启接收：请先在小考窗口新建/选择一个场次\"}");
            return;
        }
        if (session.Token.Length > 0 && !TokenOk(headers, session.Token))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"口令不正确\"}");
            return;
        }

        var mode = QueryParam(target, "mode").Trim().ToLowerInvariant();
        if (mode is not ("manual" or "auto"))
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"mode 只能是 manual 或 auto\"}");
            return;
        }
        session.InfoMode = mode;
        SmallExamStore.SaveSession(session);
        Log($"手机端选择考生信息方式：{mode}");
        InfoModeChanged?.Invoke(mode);
        await SendJson(ns, 200, $"{{\"ok\":true,\"infoMode\":\"{mode}\"}}");
    }

    /// <summary>请求头里的口令是否与场次口令一致（Bearer）。</summary>
    private static bool TokenOk(Dictionary<string, string> headers, string expected)
    {
        headers.TryGetValue("authorization", out var auth);
        var token = (auth ?? "").StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? auth!["Bearer ".Length..].Trim() : "";
        return string.Equals(token, expected, StringComparison.Ordinal);
    }

    private async Task HandleIngest(NetworkStream ns, Dictionary<string, string> headers, byte[] body)
    {
        var session = Session;
        if (session is null)
        {
            await SendJson(ns, 409, "{\"ok\":false,\"error\":\"Nova 未开启接收：请先在小考窗口新建/选择一个场次\"}");
            return;
        }
        // 口令校验（场次设了口令就必须带对；不设则不校验）
        if (session.Token.Length > 0 && !TokenOk(headers, session.Token))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"口令不正确\"}");
            return;
        }

        if (!headers.TryGetValue("content-type", out var ctype) ||
            !ctype.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"需要 multipart/form-data\"}");
            return;
        }
        var boundary = ExtractParam(ctype, "boundary");
        if (string.IsNullOrEmpty(boundary))
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"缺少 boundary\"}");
            return;
        }

        var parts = ParseMultipart(body, boundary);
        var file = parts.FirstOrDefault(p => p.FileName.Length > 0) ?? parts.FirstOrDefault(p => p.Name == "file");
        if (file is null || file.Data.Length == 0)
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"缺少上传文件 file\"}");
            return;
        }
        var studentNo = (parts.FirstOrDefault(p => p.Name == "student_no")?.Data is { Length: > 0 } b1 ? Encoding.UTF8.GetString(b1) : "").Trim();
        var studentName = (parts.FirstOrDefault(p => p.Name == "student_name")?.Data is { Length: > 0 } b2 ? Encoding.UTF8.GetString(b2) : "").Trim();
        // 班级：多班同考时必带（各班学号都从 1 开始，只靠学号分不清是谁）；老客户端不带则为空，退回按学号/姓名找
        var classId = (parts.FirstOrDefault(p => p.Name == "class_id")?.Data is { Length: > 0 } b6 ? Encoding.UTF8.GetString(b6) : "").Trim();
        var className = (parts.FirstOrDefault(p => p.Name == "class_name")?.Data is { Length: > 0 } b7 ? Encoding.UTF8.GetString(b7) : "").Trim();
        var quad = (parts.FirstOrDefault(p => p.Name == "quad")?.Data is { Length: > 0 } b3 ? Encoding.UTF8.GetString(b3) : "").Trim();
        var clientId = (parts.FirstOrDefault(p => p.Name == "client_id")?.Data is { Length: > 0 } b4 ? Encoding.UTF8.GetString(b4) : "").Trim();
        var pageNoRaw = (parts.FirstOrDefault(p => p.Name == "page_no")?.Data is { Length: > 0 } b5 ? Encoding.UTF8.GetString(b5) : "").Trim();
        var pageNo = int.TryParse(pageNoRaw, out var pn) && pn > 0 ? pn : 1;
        // 一摞试卷的标识：同一位考生的多页共用（手机端按「当前学生」生成）；空 = 老客户端
        var stackId = (parts.FirstOrDefault(p => p.Name == "stack_id")?.Data is { Length: > 0 } b8 ? Encoding.UTF8.GetString(b8) : "").Trim();

        var ext = ExtFromMime(file.ContentType, file.FileName);
        // iPhone 若把「相机格式」设成高效（HEIC），上传的可能不是 JPEG；OpenCV 默认解不了，
        // 与其保存后在切题阶段报“无法解码扫描件”，不如上传时就说清楚怎么改。
        if (IsHeif(file.Data))
        {
            await SendJson(ns, 415, "{\"ok\":false,\"error\":\"手机上传的是 HEIC 格式，电脑无法解码。请把手机相机格式改为「兼容性最佳 / JPEG」，或在网页里直接拍照后再传。\"}");
            return;
        }
        ReceivedPaper? paper = null;
        string? early = null;
        var status = 200;
        lock (session.Papers)
        {
            // 顺序拍（不选人）：同一 stack_id 的所有页共用一份身份。
            // 这摞第 1 页识别出班级/学号/姓名后，后面再拍的第 2、3 页必须把整套身份继承下来——
            // 只继承姓名会让这些页在成绩汇总/导出里变成「未分班」。
            // N 按场次里已有的不同摞计数：页面刷新/换手机再拍也不会重号。
            var byStack = studentNo.Length == 0 && studentName.Length == 0 && stackId.Length > 0;
            if (byStack)
            {
                var named = session.Papers.FirstOrDefault(p => p.StackId == stackId && p.StudentName.Length > 0);
                if (named is not null)
                {
                    studentNo = named.StudentNo;
                    studentName = named.StudentName;
                    classId = named.ClassId;
                    className = named.ClassName;
                }
                else
                {
                    studentName = $"考生{session.Papers.Where(p => p.StackId.Length > 0).Select(p => p.StackId).Distinct().Count() + 1}";
                }
            }

            // 1) 幂等：同一 client_id 重复到达（断网补传）→ 返回原 seq，不落盘、不新增。
            //    必须同时是「同一班、同一学生、同一页」，而且图片字节完全一致才算重复：
            //    否则老师删卷后重拍（手机可能沿用同一个 client_id）会被这里静默吞掉。
            if (clientId.Length > 0)
            {
                var dup = session.Papers.FirstOrDefault(p => p.ClientId == clientId
                    && SameUploadSlot(p, classId, className, studentNo, studentName, stackId, pageNo, byStack));
                if (dup is not null && SameStoredImage(session, dup, file.Data))
                {
                    early = $"{{\"ok\":true,\"seq\":{dup.Seq},\"duplicate\":true}}";
                    Log($"忽略重复上传（client_id={clientId}）→ 仍为 #{dup.Seq}");
                }
            }

            if (early is null)
            {
                // 2) 覆盖：同一 (学号/姓名, 页号) 重拍重传 → 就地替换那一份（不新增）
                var exist = session.Papers.FirstOrDefault(p =>
                    SameUploadSlot(p, classId, className, studentNo, studentName, stackId, pageNo, byStack));
                // 新份的序号取「现有最大 + 1」而不是「份数 + 1」：端上删过某一份后再传，
                // 用份数会与仍存在的更大序号撞号（文件名/切图目录都是按 seq 命名的）。
                var seq = exist?.Seq ?? (session.Papers.Count > 0 ? session.Papers.Max(p => p.Seq) + 1 : 1);
                try
                {
                    var rel = SmallExamStore.SavePaperImage(session.Id, seq, studentNo, studentName, pageNo, file.Data, ext);
                    if (exist is not null && exist.ImageFile.Length > 0 &&
                        !string.Equals(exist.ImageFile, rel, StringComparison.OrdinalIgnoreCase))
                        SmallExamStore.DeleteFile(session.Id, exist.ImageFile);

                    paper = new ReceivedPaper
                    {
                        Seq = seq,
                        ClassId = classId,
                        ClassName = className,
                        StudentNo = studentNo,
                        StudentName = studentName,
                        PageNo = pageNo,
                        ClientId = clientId,
                        StackId = stackId.Length > 0 ? stackId : (exist?.StackId ?? ""),
                        Quad = quad,
                        ImageFile = rel,
                        ReceivedAt = DateTime.Now,
                    };
                    if (exist is not null)
                    {
                        // 重拍覆盖：旧切图/判分结果都作废，必须清掉，
                        // 否则「核对切图」仍是上一张照片切出来的图（看起来像图片没更新）。
                        SmallExamStore.ClearCrops(session.Id, seq);
                        SmallExamStore.ClearAligned(session.Id, seq);
                        session.Papers[session.Papers.IndexOf(exist)] = paper;
                    }
                    else
                    {
                        session.Papers.Add(paper);
                    }
                    SmallExamStore.SaveSession(session);   // 只落这一场次（一场次一文件）
                }
                catch (Exception ex)
                {
                    Log("保存图片失败：" + ex.Message);
                    early = "{\"ok\":false,\"error\":\"服务器保存失败\"}";
                    status = 500;
                }
            }
        }

        if (early is not null)
        {
            await SendJson(ns, status, early);
            return;
        }

        Log($"收到答卷 #{paper!.Seq} {studentNo}/{studentName} 第{pageNo}页：{file.Data.Length / 1024}KB → {paper.ImageFile}");
        PaperReceived?.Invoke(session, paper);
        await SendJson(ns, 200, $"{{\"ok\":true,\"seq\":{paper.Seq},\"student\":{JsonSerializer.Serialize(paper.StudentName)}}}");
    }

    /// <summary>判断一份已收答卷是不是同一个学生（学号优先，其次姓名；都为空则不可识别）。</summary>
    private static bool SameStudent(ReceivedPaper p, string no, string name) =>
        no.Length > 0 ? string.Equals(p.StudentNo, no, StringComparison.Ordinal)
                      : name.Length > 0 && string.Equals(p.StudentName, name, StringComparison.Ordinal);

    /// <summary>班级是否同一个（两边都有才比；老客户端不带班级时不算不同，仍按学号覆盖）。</summary>
    private static bool SameClass(ReceivedPaper p, string classId, string className)
    {
        if (classId.Length > 0 && p.ClassId.Length > 0)
            return string.Equals(p.ClassId, classId, StringComparison.Ordinal);
        if (className.Length > 0 && p.ClassName.Length > 0)
            return string.Equals(p.ClassName, className, StringComparison.Ordinal);
        return true;
    }

    /// <summary>
    /// 是否是同一个「上传位」：同一班 + 同一学生 + 同一页。
    /// 顺序拍（<paramref name="byStack"/>）时按 stack_id 比——身份是从这摞里继承来的，
    /// 不能拿它去比：老数据的后续页没有学号，重拍会误判成新的一份。
    /// 带学号/姓名时按学生比。
    /// </summary>
    private static bool SameUploadSlot(ReceivedPaper p, string classId, string className,
        string studentNo, string studentName, string stackId, int pageNo, bool byStack)
    {
        if (p.PageNo != pageNo || !SameClass(p, classId, className)) return false;
        if (byStack) return stackId.Length > 0 && string.Equals(p.StackId, stackId, StringComparison.Ordinal);
        if (studentNo.Length > 0 || studentName.Length > 0)
            return SameStudent(p, studentNo, studentName);
        return stackId.Length > 0 && string.Equals(p.StackId, stackId, StringComparison.Ordinal);
    }

    /// <summary>
    /// 上传的数据与已存图片是否逐字节相同：用来区分「断网重传同一张」和「删卷后重拍」。
    /// 后者手机端可能沿用同一个 client_id，不能当成重复丢掉。
    /// </summary>
    private static bool SameStoredImage(SmallExamSession session, ReceivedPaper p, byte[] data)
    {
        try
        {
            if (p.ImageFile.Length == 0) return false;
            var path = SmallExamStore.ToAbsolute(session.Id, p.ImageFile);
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length != data.Length) return false;
            return File.ReadAllBytes(path).AsSpan().SequenceEqual(data);
        }
        catch { return false; }
    }

    // ==================== 课堂讲评 ====================

    /// <summary>手机拍照页一打开就打个招呼：电脑端据此收起二维码（老师已经在拍了）。</summary>
    private async Task HandleClassroomPing(NetworkStream ns, string target)
    {
        var expected = ClassroomToken;
        if (expected.Length > 0 &&
            !string.Equals(QueryParam(target, "t").Trim(), expected, StringComparison.Ordinal))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"二维码已失效\"}");
            return;
        }
        ClassroomPhoneSeenAt = DateTime.UtcNow;
        await SendJson(ns, 200, "{\"ok\":true}");
    }

    /// <summary>手机遥控讲评页：上一页 / 下一页 / 退出（只在讲评正在播放时有效）。</summary>
    private async Task HandleClassroomCommand(NetworkStream ns, string target)
    {
        var expected = ClassroomToken;
        if (expected.Length > 0 &&
            !string.Equals(QueryParam(target, "t").Trim(), expected, StringComparison.Ordinal))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"二维码已失效，请在电脑上重新打开拍照\"}");
            return;
        }

        var cmd = QueryParam(target, "c").Trim();
        if (cmd is not ("next" or "prev" or "exit"))
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"未知操作\"}");
            return;
        }
        if (!RemoteControlHub.ReviewOnTop)
        {
            await SendJson(ns, 200, "{\"ok\":false,\"error\":\"电脑上还没有播放讲评\"}");
            return;
        }

        var active = RemoteControlHub.ActiveToken;
        var done = active.Length > 0 && RemoteControlHub.Accept(active, cmd);
        await SendJson(ns, 200, done
            ? "{\"ok\":true}"
            : "{\"ok\":false,\"error\":\"电脑没有响应，请稍后再试\"}");
    }

    /// <summary>
    /// 手机端拍照上传（课堂讲评）：只收一张图，落盘到本地临时目录并抛事件，不写小考场次。
    /// 用一次性口令校验，密钥在二维码窗口打开时生成，窗口关闭即失效。
    /// </summary>
    private async Task HandleClassroomUpload(NetworkStream ns, Dictionary<string, string> headers,
        string target, byte[] body)
    {
        var expected = ClassroomToken;
        if (expected.Length > 0 && !string.Equals(QueryParam(target, "t").Trim(), expected, StringComparison.Ordinal))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"二维码已失效，请在电脑上重新扫码\"}");
            return;
        }
        if (!headers.TryGetValue("content-type", out var ctype) ||
            !ctype.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"需要 multipart/form-data\"}");
            return;
        }
        var boundary = ExtractParam(ctype, "boundary");
        if (string.IsNullOrEmpty(boundary))
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"缺少 boundary\"}");
            return;
        }

        var parts = ParseMultipart(body, boundary);
        var file = parts.FirstOrDefault(p => p.FileName.Length > 0) ?? parts.FirstOrDefault(p => p.Name == "file");
        if (file is null || file.Data.Length == 0)
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"缺少上传文件 file\"}");
            return;
        }
        if (IsHeif(file.Data))
        {
            await SendJson(ns, 415, "{\"ok\":false,\"error\":\"HEIC 格式电脑无法解码，请把手机相机格式改为「兼容性最佳 / JPEG」\"}");
            return;
        }

        // 手机端在上传前就选好「匿名讲评 / 表扬展示」，电脑端直接照此生成，不用再点一次。
        var mode = (parts.FirstOrDefault(p => p.Name == "mode")?.Data is { Length: > 0 } mb
            ? Encoding.UTF8.GetString(mb) : "").Trim().ToLowerInvariant();
        if (mode is not ("praise" or "anonymous")) mode = "anonymous";
        var student = (parts.FirstOrDefault(p => p.Name == "student")?.Data is { Length: > 0 } sb
            ? Encoding.UTF8.GetString(sb) : "").Trim();
        if (student.Length > 20) student = student[..20];

        ClassroomPhoto photo;
        try
        {
            var ext = ExtFromMime(file.ContentType, file.FileName);
            var dir = Path.Combine(App.DataRoot, "classroom-review");
            Directory.CreateDirectory(dir);
            var seq = Interlocked.Increment(ref _classroomSeq);
            var path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{seq}{ext}");
            await File.WriteAllBytesAsync(path, file.Data);
            photo = new ClassroomPhoto
            {
                Seq = seq,
                Path = path,
                Mode = mode,
                Student = student,
                ReceivedAt = DateTime.Now,
            };
        }
        catch (Exception ex)
        {
            Log("[课堂讲评] 保存照片失败：" + ex.Message);
            await SendJson(ns, 500, "{\"ok\":false,\"error\":\"电脑保存照片失败\"}");
            return;
        }

        Log($"[课堂讲评] 收到照片 #{photo.Seq}：{file.Data.Length / 1024}KB → {photo.Path}");
        ClassroomPhotoReceived?.Invoke(photo);
        await SendJson(ns, 200, $"{{\"ok\":true,\"seq\":{photo.Seq}}}");
    }

    /// <summary>
    /// 课堂讲评手机页：一个「拍照上传」按钮 + 预览 + 状态。
    /// 页面由本机 http 提供（不是云端 https），避免向私网发请求时的混合内容拦截。
    /// </summary>
    private static string ClassroomPage() => """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
        <meta name="theme-color" content="#1d4ed8">
        <title>Nova 课堂讲评</title>
        <style>
        :root{--bg:#f2f4f8;--card:#fff;--fg:#18202f;--muted:#6b7280;--line:#e5e8ef;--pri:#1d4ed8;--pri2:#3b82f6;--ok:#0b7a45;--bad:#b91c1c;--soft:#eef2f9}
        *{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
        html,body{margin:0;padding:0}
        body{background:var(--bg);color:var(--fg);font:15px/1.55 -apple-system,BlinkMacSystemFont,"PingFang SC","Hiragino Sans GB","Microsoft YaHei",sans-serif}
        .wrap{max-width:680px;margin:0 auto;padding:14px 14px calc(24px + env(safe-area-inset-bottom))}
        .hd{padding:6px 4px 14px}
        .hd h1{font-size:20px;margin:0;font-weight:700;letter-spacing:.2px}
        .hd .sub{font-size:12.5px;color:var(--muted);margin-top:4px}
        .card{background:var(--card);border:1px solid var(--line);border-radius:16px;padding:16px;margin-bottom:12px;box-shadow:0 1px 3px rgba(16,24,40,.05)}
        .big{display:flex;align-items:center;justify-content:center;gap:10px;width:100%;padding:18px;border:0;border-radius:14px;background:var(--pri);color:#fff;font-size:19px;font-weight:700;font-family:inherit}
        .big:active{filter:brightness(.94)}
        .big.ghost{background:var(--soft);color:var(--pri);font-size:16px;padding:14px}
        .lbl{font-size:13.5px;font-weight:650;color:#334155}
        .seg{display:flex;gap:8px;margin-top:8px}
        .seg button{flex:1;padding:12px;border:1px solid var(--line);border-radius:11px;background:#fbfcfe;font-size:16px;font-weight:600;font-family:inherit;color:#334155}
        .seg button.on{border-color:var(--pri2);background:#eef4ff;color:var(--pri)}
        .stu{width:100%;margin-top:10px;padding:12px;border:1px solid var(--line);border-radius:11px;font-size:16px;font-family:inherit;background:#fbfcfe;color:var(--fg)}
        .txt{width:100%;min-height:88px;margin-top:10px;padding:12px;border:1px solid var(--line);border-radius:11px;font-size:16px;font-family:inherit;background:#fbfcfe;color:var(--fg);resize:vertical}
        .hint{font-size:12px;color:var(--muted);margin-top:8px;line-height:1.5}
        .tip{display:flex;gap:8px;align-items:flex-start;background:#eef4ff;color:#1e40af;font-size:12.5px;padding:11px 13px;border-radius:11px;line-height:1.6;margin-top:12px}
        .msg{font-size:13.5px;padding:11px 13px;border-radius:11px;margin-top:12px;line-height:1.55}
        .msg.err{background:#fdecec;color:var(--bad)}
        .msg.ok{background:#e9f7ef;color:var(--ok)}
        .msg.info{background:#eef4ff;color:#1e40af}
        .pv{margin-top:14px;border:1px solid var(--line);border-radius:12px;overflow:hidden;background:var(--soft)}
        .pv img{display:block;width:100%;max-height:52vh;object-fit:contain;background:#fff}
        .foot{color:var(--muted);font-size:11.5px;text-align:center;padding:10px 6px;line-height:1.7;word-break:break-all}
        /* 拍完先框选：框住要讲评的区域，顺手转正 */
        .crop{position:fixed;inset:0;z-index:200;background:#0b0f17;color:#e5e7eb;display:none;flex-direction:column}
        .crop.open{display:flex}
        .crop .ctop{display:flex;align-items:center;justify-content:space-between;padding:10px 14px;font-size:14px}
        .crop .ctop span{color:#cbd5e1}
        .crop .ctop button{border:0;background:transparent;color:#93c5fd;font-size:15px;font-family:inherit;padding:8px}
        .crop .cstage{flex:1;display:flex;align-items:center;justify-content:center;padding:4px 8px;overflow:hidden}
        .crop .cwrap{position:relative;display:inline-block;line-height:0}
        .crop .cwrap img{display:block;max-width:94vw;max-height:62vh;width:auto;height:auto;
          user-select:none;-webkit-user-drag:none;background:#000}
        .crop .cbox{position:absolute;border:2px solid #60a5fa;box-shadow:0 0 0 9999px rgba(0,0,0,.58);
          touch-action:none;box-sizing:border-box}
        .crop .cbox i{position:absolute;width:40px;height:40px;margin:-20px 0 0 -20px;border-radius:50%;
          background:rgba(96,165,250,.28);border:2px solid #93c5fd;box-sizing:border-box}
        .crop .cbtns{display:flex;gap:10px;padding:10px 14px calc(14px + env(safe-area-inset-bottom))}
        .crop .cbtns button{flex:1;border:0;border-radius:12px;padding:15px 8px;font-size:16px;font-weight:650;
          font-family:inherit;background:#1e293b;color:#e2e8f0}
        .crop .cbtns button.pri{background:var(--pri);color:#fff}
        .crop .tip{text-align:center;color:#94a3b8;font-size:12px;padding:0 14px 6px;line-height:1.6}
        </style>
        </head>
        <body>
        <div class="wrap">
          <div class="hd">
            <h1>Nova 课堂讲评</h1>
            <div class="sub">拍下学生的解答过程，电脑端自动分析并生成讲评</div>
          </div>
          <div class="card">
            <div class="lbl">这张照片用于</div>
            <div class="seg">
              <button type="button" id="mAnon" class="on">匿名讲评</button>
              <button type="button" id="mPraise">表扬展示</button>
            </div>
            <input id="stu" class="stu" maxlength="20" placeholder="学生姓名（表扬时填，可留空）" style="display:none">
            <div class="hint" id="modeHint">匿名讲评：讲评标题不出现姓名、学号。</div>
          </div>
          <div class="card">
            <button class="big" id="shoot">📷 拍照上传</button>
            <button class="big" id="again" style="display:none;margin-top:10px">📷 再拍一张</button>
            <div class="msg info" id="msg">点上面的按钮，对准学生的解答过程拍一张。</div>
            <div class="pv" id="pv" style="display:none"><img id="img" alt="预览"></div>
            <div class="tip">可以连续拍多张：拍完一张直接接着拍下一张，电脑会按顺序识别。只拍题目和解答过程，尽量避开姓名、人脸。</div>
          </div>
          <div class="card">
            <div class="lbl">手机打字 → 电脑对话框</div>
            <textarea id="txt" class="txt" placeholder="用手机输入法打字，点「发送到电脑」（电脑上打开 DeepSeek 等网页即可）"></textarea>
            <div class="seg" style="margin-top:10px">
              <button type="button" id="sendTxt" style="background:var(--pri);border-color:var(--pri);color:#fff">发送到电脑</button>
              <button type="button" id="clearTxt">清空</button>
            </div>
            <div class="msg info" id="txtMsg" style="display:none"></div>
          </div>
          <div class="card" id="ctrlCard" style="display:none">
            <div class="lbl">讲评正在电脑上播放</div>
            <div class="seg" style="margin-top:10px">
              <button type="button" id="cPrev">‹ 上一页</button>
              <button type="button" id="cNext">下一页 ›</button>
            </div>
            <button class="big ghost" id="cExit" style="margin-top:10px">退出讲评，回到课件</button>
            <div class="msg err" id="ctrlMsg" style="display:none"></div>
          </div>
          <div class="foot">Nova · 课堂讲评</div>
        </div>
        <div class="crop" id="crop">
          <div class="ctop"><span>框住要讲评的解答区域</span><button id="cropCancel">取消</button></div>
          <div class="cstage">
            <div class="cwrap" id="cwrap">
              <img id="cimg" alt="预览">
              <div class="cbox" id="cbox">
                <i data-c="0"></i><i data-c="1"></i><i data-c="2"></i><i data-c="3"></i>
              </div>
            </div>
          </div>
          <div class="tip">拖动四个角框住题目和解答；拍歪了点「旋转」转正</div>
          <div class="cbtns">
            <button id="cropRotate">↻ 旋转</button>
            <button id="cropAll">用整张</button>
            <button class="pri" id="cropOk">用这个区域</button>
          </div>
        </div>
        <input id="file" type="file" accept="image/*" capture="environment" style="display:none">
        <script>
        (function(){
          "use strict";
          var T=new URLSearchParams(location.search).get("t")||"";
          // 告诉电脑「手机已经进拍照页了」：电脑上的二维码自动收起
          try { fetch("/classroom/ping"+(T?("?t="+encodeURIComponent(T)):"")).catch(function(){}); } catch(e){}
          var fileEl=document.getElementById("file");
          var msg=document.getElementById("msg");
          var pv=document.getElementById("pv");
          var img=document.getElementById("img");
          var again=document.getElementById("again");
          var shootEl=document.getElementById("shoot");
          var mAnon=document.getElementById("mAnon");
          var mPraise=document.getElementById("mPraise");
          var stuEl=document.getElementById("stu");
          var modeHint=document.getElementById("modeHint");
          var mode="anonymous";
          var busy=false;
          function setMode(m){
            mode=m;
            mAnon.className=(m==="anonymous")?"on":"";
            mPraise.className=(m==="praise")?"on":"";
            stuEl.style.display=(m==="praise")?"block":"none";
            modeHint.textContent=(m==="praise")
              ? "表扬展示：讲评标题会显示学生姓名；不想显示就切回匿名。"
              : "匿名讲评：讲评标题不出现姓名、学号。";
          }
          mAnon.onclick=function(){ setMode("anonymous"); };
          mPraise.onclick=function(){ setMode("praise"); stuEl.focus(); };
          function say(t,k){ msg.textContent=t; msg.className="msg "+(k||"info"); }
          // 手机打字 → 电脑对话框（和拍照同一个页面；跨网时由云端中转）
          var PH="__PHONE__";
          var txtEl=document.getElementById("txt");
          var txtMsg=document.getElementById("txtMsg");
          var sendTxtBtn=document.getElementById("sendTxt");
          var txtBusy=false, txtId="";
          function sayTxt(t,k){
            txtMsg.textContent=t;
            txtMsg.className="msg "+(k||"info");
            txtMsg.style.display="block";
          }
          function pollTxt(){
            if(!txtId) return;
            fetch("/type/result?id="+encodeURIComponent(txtId))
              .then(function(r){ return r.json().catch(function(){ return {}; }); })
              .then(function(j){
                if(!j||!j.ok) return;
                if(j.status==="done"){ sayTxt("已填进电脑输入框，去电脑上点发送","ok"); txtId=""; }
                else if(j.status==="failed"){
                  sayTxt(j.detail==="没有可用输入框"
                    ? "电脑上没找到输入框：先在电脑上点一下对话框，再发一次。"
                    : ("发送失败："+(j.detail||"未知原因")),"err");
                  txtId="";
                } else { setTimeout(pollTxt,800); }
              })
              .catch(function(){ setTimeout(pollTxt,1200); });
          }
          function sendTxt(){
            var t=(txtEl.value||"").trim();
            if(!t){ sayTxt("先打几个字再发","err"); return; }
            if(txtBusy||!PH) { if(!PH) sayTxt("页面已过期：请在电脑上重新扫码","err"); return; }
            txtBusy=true; sendTxtBtn.disabled=true;
            sayTxt("正在发送…","info");
            fetch("/type/send?t="+encodeURIComponent(PH),{
              method:"POST",
              headers:{"Content-Type":"application/json"},
              body:JSON.stringify({text:t})
            }).then(function(r){ return r.json().catch(function(){ return {ok:false}; }); })
              .then(function(j){
                if(j&&j.ok){ txtId=String(j.id||""); txtEl.value=""; sayTxt("已发出，等电脑确认…","info"); pollTxt(); }
                else sayTxt("发送失败：请刷新页面后重试","err");
              })
              .catch(function(){ sayTxt("发送失败：网络不通","err"); })
              .then(function(){ txtBusy=false; sendTxtBtn.disabled=false; });
          }
          sendTxtBtn.onclick=sendTxt;
          document.getElementById("clearTxt").onclick=function(){ txtEl.value=""; txtEl.focus(); };
          document.getElementById("shoot").onclick=function(){ if(!busy) fileEl.click(); };
          again.onclick=function(){ if(!busy) fileEl.click(); };
          fileEl.onchange=function(){
            var f=fileEl.files&&fileEl.files[0];
            if(!f) return;
            fileEl.value="";
            openCrop(f);            // 先框选 / 转正，再上传
          };
          // 讲评正在电脑上播放时，手机可以翻页 / 退出（不用跑到一体机前）
          var ctrlCard=document.getElementById("ctrlCard");
          var ctrlMsg=document.getElementById("ctrlMsg");
          function reviewCmd(c){
            fetch("/classroom/cmd?c="+encodeURIComponent(c)+(T?("&t="+encodeURIComponent(T)):""),{method:"POST"})
              .then(function(r){ return r.json().catch(function(){ return {ok:false,error:"电脑返回异常"}; }); })
              .then(function(j){
                if(j&&j.ok){ ctrlMsg.style.display="none"; return; }
                ctrlMsg.style.display="block";
                ctrlMsg.textContent=(j&&j.error)||"操作失败";
              })
              .catch(function(e){
                ctrlMsg.style.display="block"; ctrlMsg.textContent="连不上电脑："+e.message;
              });
          }
          document.getElementById("cPrev").onclick=function(){ reviewCmd("prev"); };
          document.getElementById("cNext").onclick=function(){ reviewCmd("next"); };
          document.getElementById("cExit").onclick=function(){ reviewCmd("exit"); };
          function pollState(){
            fetch("/classroom/state"+(T?("?t="+encodeURIComponent(T)):""))
              .then(function(r){ return r.json().catch(function(){ return {}; }); })
              .then(function(j){ ctrlCard.style.display=(j&&j.review)?"block":"none"; })
              .catch(function(){});
          }
          setInterval(pollState, 2000);
          pollState();

          // ── 框选 / 转正（拍完先框住解答区域，拍歪了转正再传）──────────
          var cropEl=document.getElementById("crop");
          var cwrap=document.getElementById("cwrap");
          var cimg=document.getElementById("cimg");
          var cbox=document.getElementById("cbox");
          var C=null;

          function openCrop(file){
            if(/heic|heif/i.test(file.type||"")||/\.hei[cf]$/i.test(file.name||"")){
              say("HEIC 格式手机打不开，请把相机格式改为「兼容性最佳 / JPEG」","err");
              return;
            }
            var url=URL.createObjectURL(file), settled=false;
            function show(src){
              C={src:src,rot:0,rect:[0.05,0.08,0.95,0.92]};
              bake();
              cropEl.className="crop open";
              layoutBox();
            }
            function fallback(){
              var im=new Image();
              im.onload=function(){ if(settled) return; settled=true; show(im); };
              im.onerror=function(){
                if(settled) return; settled=true;
                try{ URL.revokeObjectURL(url); }catch(e){}
                upload(file);   // 浏览器解不开就按原图传，交给电脑端
              };
              im.src=url;
            }
            // 先让浏览器按 EXIF 摆正再进画布：竖拍 / 横拍出来的都是正向像素
            if(window.createImageBitmap){
              createImageBitmap(file,{imageOrientation:"from-image"}).then(function(bm){
                if(settled) return; settled=true;
                try{ URL.revokeObjectURL(url); }catch(e){}
                show(bm);
              }).catch(function(){ fallback(); });
            } else { fallback(); }
          }

          function bake(){
            var im=C.src, w=im.naturalWidth||im.width, h=im.naturalHeight||im.height;
            if(!w||!h) return;
            var k=Math.min(1, 1800/Math.max(w,h));
            var bw=Math.round(w*k), bh=Math.round(h*k);
            var swap=(C.rot%180)!==0;
            var cv=document.createElement("canvas");
            cv.width=swap?bh:bw; cv.height=swap?bw:bh;
            var cx=cv.getContext("2d");
            cx.save();
            if(C.rot===90){ cx.translate(cv.width,0); cx.rotate(Math.PI/2); }
            else if(C.rot===180){ cx.translate(cv.width,cv.height); cx.rotate(Math.PI); }
            else if(C.rot===270){ cx.translate(0,cv.height); cx.rotate(-Math.PI/2); }
            cx.drawImage(im,0,0,bw,bh);
            cx.restore();
            C.canvas=cv;
            cimg.src=cv.toDataURL("image/jpeg",0.9);
          }

          function layoutBox(){
            if(!C) return;
            var r=C.rect;
            cbox.style.left=(r[0]*100)+"%"; cbox.style.top=(r[1]*100)+"%";
            cbox.style.width=((r[2]-r[0])*100)+"%"; cbox.style.height=((r[3]-r[1])*100)+"%";
            var hs=cbox.querySelectorAll("i");
            for(var i=0;i<hs.length;i++){
              hs[i].style.left=(i===1||i===2)?"100%":"0%";
              hs[i].style.top=(i>=2)?"100%":"0%";
            }
          }

          (function bindCrop(){
            var drag=-1;
            cbox.addEventListener("pointerdown",function(ev){
              var h=ev.target.closest("i");
              if(!h) return;
              drag=+h.getAttribute("data-c");
              ev.preventDefault();
              try{ cbox.setPointerCapture(ev.pointerId); }catch(e){}
            });
            cbox.addEventListener("pointermove",function(ev){
              if(drag<0||!C) return;
              ev.preventDefault();
              var r=cwrap.getBoundingClientRect();
              if(!r.width||!r.height) return;
              var x=Math.max(0,Math.min(1,(ev.clientX-r.left)/r.width));
              var y=Math.max(0,Math.min(1,(ev.clientY-r.top)/r.height));
              var b=C.rect.slice();
              if(drag===0){ b[0]=Math.min(x,b[2]-0.08); b[1]=Math.min(y,b[3]-0.08); }
              else if(drag===1){ b[2]=Math.max(x,b[0]+0.08); b[1]=Math.min(y,b[3]-0.08); }
              else if(drag===2){ b[2]=Math.max(x,b[0]+0.08); b[3]=Math.max(y,b[1]+0.08); }
              else { b[0]=Math.min(x,b[2]-0.08); b[3]=Math.max(y,b[1]+0.08); }
              C.rect=b;
              layoutBox();
            });
            function stop(){ drag=-1; }
            cbox.addEventListener("pointerup",stop);
            cbox.addEventListener("pointercancel",stop);
          })();

          document.getElementById("cropCancel").onclick=function(){ closeCrop(); };
          document.getElementById("cropRotate").onclick=function(){
            if(!C) return;
            C.rot=(C.rot+90)%360;
            bake(); layoutBox();
          };
          document.getElementById("cropAll").onclick=function(){ exportCrop(true); };
          document.getElementById("cropOk").onclick=function(){ exportCrop(false); };

          function exportCrop(all){
            if(!C||!C.canvas) return;
            var cv=C.canvas, r=C.rect;
            var sx=0, sy=0, sw=cv.width, sh=cv.height;
            if(!all){
              sx=Math.round(r[0]*cv.width); sy=Math.round(r[1]*cv.height);
              sw=Math.max(1,Math.round((r[2]-r[0])*cv.width));
              sh=Math.max(1,Math.round((r[3]-r[1])*cv.height));
            }
            var out=document.createElement("canvas");
            out.width=sw; out.height=sh;
            out.getContext("2d").drawImage(cv,sx,sy,sw,sh,0,0,sw,sh);
            var finish=function(b){
              closeCrop();
              if(!b){ say("图片处理失败，请重拍","err"); return; }
              var f=null;
              try{ f=new File([b],"answer.jpg",{type:"image/jpeg"}); }catch(e){ f=b; }
              upload(f);
            };
            if(out.toBlob) out.toBlob(finish,"image/jpeg",0.9); else finish(null);
          }

          function closeCrop(){
            cropEl.className="crop";
            try{ cimg.removeAttribute("src"); }catch(e){}
            C=null;
          }

          function upload(f){
            try{
              img.src=URL.createObjectURL(f);
              pv.style.display="block";
              again.style.display="block";
              shootEl.style.display="none";
            }catch(e){}
            if(/heic|heif/i.test(f.type||"")||/\.hei[cf]$/i.test(f.name||"")){
              say("HEIC 格式电脑无法解码，请把手机相机格式改为「兼容性最佳 / JPEG」","err");
              busy=false; fileEl.value=""; return;
            }
            busy=true;
            say("正在上传到电脑…","info");
            var fd=new FormData();
            fd.append("file",f,f.name||"photo.jpg");
            fd.append("mode",mode);
            fd.append("student",stuEl.value.trim());
            var url="/classroom/upload"+(T?("?t="+encodeURIComponent(T)):"");
            fetch(url,{method:"POST",body:fd}).then(function(r){
              return r.json().catch(function(){ return {ok:false,error:"电脑返回异常（HTTP "+r.status+"）"}; });
            }).then(function(j){
              if(j&&j.ok){
                var who=(mode==="praise")
                  ? ("表扬"+(stuEl.value.trim()?(" · "+stuEl.value.trim()):""))
                  : "匿名讲评";
                var n=(j&&j.seq)||0;
                say((n?("已收到第 "+n+" 张（"+who+"）"):("已收到（"+who+"）"))+"，可以接着拍下一张。电脑会按顺序识别。","ok");
              }
              else { say("上传失败："+((j&&j.error)||"未知错误"),"err"); }
            }).catch(function(e){
              say("连不上电脑："+e.message+"。请确认手机和电脑在同一 Wi-Fi，且 Nova 保持打开。","err");
            }).then(function(){ busy=false; fileEl.value=""; });
          }
        })();
        </script>
        </body>
        </html>
        """;

    // ==================== 讲题拍题 ====================

    /// <summary>手机端拍题：只收一张题图，落盘后抛事件；识别由讲题窗口发起。</summary>
    private async Task HandleLessonUpload(NetworkStream ns, Dictionary<string, string> headers,
        string target, byte[] body)
    {
        var expected = LessonToken;
        if (expected.Length == 0 ||
            !string.Equals(QueryParam(target, "t").Trim(), expected, StringComparison.Ordinal))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"拍题码已失效，请在电脑上重新打开\"}");
            return;
        }
        if (!headers.TryGetValue("content-type", out var ctype) ||
            !ctype.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"需要 multipart/form-data\"}");
            return;
        }
        var boundary = ExtractParam(ctype, "boundary");
        if (string.IsNullOrEmpty(boundary))
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"缺少 boundary\"}");
            return;
        }

        var parts = ParseMultipart(body, boundary);
        var file = parts.FirstOrDefault(p => p.FileName.Length > 0) ?? parts.FirstOrDefault(p => p.Name == "file");
        if (file is null || file.Data.Length == 0)
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"缺少上传文件 file\"}");
            return;
        }
        if (IsHeif(file.Data))
        {
            await SendJson(ns, 415, "{\"ok\":false,\"error\":\"HEIC 格式电脑无法解码，请把手机相机格式改为「兼容性最佳 / JPEG」\"}");
            return;
        }

        LessonPhoto photo;
        try
        {
            photo = DeliverLessonPhoto(file.Data, ExtFromMime(file.ContentType, file.FileName));
        }
        catch (Exception ex)
        {
            Log("[讲题拍题] 保存照片失败：" + ex.Message);
            await SendJson(ns, 500, "{\"ok\":false,\"error\":\"电脑保存照片失败\"}");
            return;
        }

        await SendJson(ns, 200, $"{{\"ok\":true,\"seq\":{photo.Seq}}}");
    }

    /// <summary>落盘并通知讲题窗口；局域网直传与云中继共用同一条链路。</summary>
    internal LessonPhoto DeliverLessonPhoto(byte[] data, string ext)
    {
        var dir = Path.Combine(App.DataRoot, "lesson-import");
        Directory.CreateDirectory(dir);
        var seq = Interlocked.Increment(ref _lessonSeq);
        var path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{seq}{ext}");
        File.WriteAllBytes(path, data);
        var photo = new LessonPhoto { Seq = seq, Path = path, ReceivedAt = DateTime.Now };
        Log($"[讲题拍题] 收到照片 #{seq}：{data.Length / 1024}KB → {path}");
        LessonPhotoReceived?.Invoke(photo);
        return photo;
    }

    /// <summary>讲题拍题手机页：拍照或从相册选一张题图，上传后回电脑核对。</summary>
    private static string LessonPage() => """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
        <meta name="theme-color" content="#1d4ed8">
        <title>Nova 拍题</title>
        <style>
        :root{--bg:#f2f4f8;--card:#fff;--fg:#18202f;--muted:#6b7280;--line:#e5e8ef;--pri:#1d4ed8;--ok:#0b7a45;--bad:#b91c1c;--soft:#eef2f9}
        *{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
        html,body{margin:0;padding:0}
        body{background:var(--bg);color:var(--fg);font:15px/1.55 -apple-system,BlinkMacSystemFont,"PingFang SC","Hiragino Sans GB","Microsoft YaHei",sans-serif}
        .wrap{max-width:680px;margin:0 auto;padding:14px 14px calc(24px + env(safe-area-inset-bottom))}
        .hd{padding:6px 4px 14px}
        .hd h1{font-size:20px;margin:0;font-weight:700;letter-spacing:.2px}
        .hd .sub{font-size:12.5px;color:var(--muted);margin-top:4px}
        .card{background:var(--card);border:1px solid var(--line);border-radius:16px;padding:16px;margin-bottom:12px;box-shadow:0 1px 3px rgba(16,24,40,.05)}
        .big{display:flex;align-items:center;justify-content:center;gap:10px;width:100%;padding:18px;border:0;border-radius:14px;background:var(--pri);color:#fff;font-size:19px;font-weight:700;font-family:inherit}
        .big:active{filter:brightness(.94)}
        .big.ghost{background:var(--soft);color:var(--pri);font-size:16px;padding:14px;margin-top:10px}
        .tip{display:flex;gap:8px;align-items:flex-start;background:#eef4ff;color:#1e40af;font-size:12.5px;padding:11px 13px;border-radius:11px;line-height:1.6;margin-top:12px}
        .msg{font-size:13.5px;padding:11px 13px;border-radius:11px;margin-top:12px;line-height:1.55}
        .msg.err{background:#fdecec;color:var(--bad)}
        .msg.ok{background:#e9f7ef;color:var(--ok)}
        .msg.info{background:#eef4ff;color:#1e40af}
        .pv{margin-top:14px;border:1px solid var(--line);border-radius:12px;overflow:hidden;background:var(--soft)}
        .pv img{display:block;width:100%;max-height:52vh;object-fit:contain;background:#fff}
        .foot{color:var(--muted);font-size:11.5px;text-align:center;padding:10px 6px;line-height:1.7}
        </style>
        </head>
        <body>
        <div class="wrap">
          <div class="hd">
            <h1>Nova 拍题</h1>
            <div class="sub">拍下题目，电脑自动识别题干；核对后再生成讲课件</div>
          </div>
          <div class="card">
            <button class="big" id="shoot">📷 拍照或选图</button>
            <button class="big ghost" id="again" style="display:none">换一张</button>
            <div class="msg info" id="msg">点上面的按钮，只拍题目部分，尽量拍正、拍清楚。</div>
            <div class="pv" id="pv" style="display:none"><img id="img" alt="预览"></div>
            <div class="tip"><span>🔒</span><span>照片只传到这台电脑，不经过云端。识别结果需要老师在电脑上核对。</span></div>
          </div>
          <div class="foot">Nova · 讲题拍题</div>
        </div>
        <input id="file" type="file" accept="image/*" style="display:none">
        <script>
        (function(){
          "use strict";
          var T=new URLSearchParams(location.search).get("t")||"";
          var fileEl=document.getElementById("file");
          var msg=document.getElementById("msg");
          var pv=document.getElementById("pv");
          var img=document.getElementById("img");
          var again=document.getElementById("again");
          var busy=false;
          function say(t,k){ msg.textContent=t; msg.className="msg "+(k||"info"); }
          document.getElementById("shoot").onclick=function(){ if(!busy) fileEl.click(); };
          again.onclick=function(){ if(!busy) fileEl.click(); };
          fileEl.onchange=function(){
            var f=fileEl.files&&fileEl.files[0];
            if(!f) return;
            img.src=URL.createObjectURL(f);
            pv.style.display="block";
            again.style.display="block";
            upload(f);
          };
          function upload(f){
            busy=true;
            say("正在上传到电脑…","info");
            var fd=new FormData();
            fd.append("file",f,f.name||"question.jpg");
            var url="/lesson/upload"+(T?("?t="+encodeURIComponent(T)):"");
            fetch(url,{method:"POST",body:fd}).then(function(r){
              return r.json().catch(function(){ return {ok:false,error:"电脑返回异常（HTTP "+r.status+"）"}; });
            }).then(function(j){
              if(j&&j.ok){ say("已传到电脑，请回到电脑上核对题干。","ok"); }
              else { say("上传失败："+((j&&j.error)||"未知错误"),"err"); }
            }).catch(function(e){
              say("连不上电脑："+e.message+"。请确认手机和电脑在同一 Wi-Fi，且 Nova 保持打开。","err");
            }).then(function(){ busy=false; fileEl.value=""; });
          }
        })();
        </script>
        </body>
        </html>
        """;

    // ==================== 课件助手拍照（对话输入框） ====================

    /// <summary>手机端「拍给助手」：拍一张 / 选一张 → 上传 → 直接加到对话输入框，可连续拍多张。</summary>
    private async Task HandleAgentPhotoUpload(NetworkStream ns, Dictionary<string, string> headers,
        string target, byte[] body)
    {
        var expected = AgentPhotoToken;
        if (expected.Length == 0 ||
            !string.Equals(QueryParam(target, "t").Trim(), expected, StringComparison.Ordinal))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"拍照码已失效，请在电脑上重新点一次拍照\"}");
            return;
        }
        if (!headers.TryGetValue("content-type", out var ctype) ||
            !ctype.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"需要 multipart/form-data\"}");
            return;
        }
        var boundary = ExtractParam(ctype, "boundary");
        if (string.IsNullOrEmpty(boundary))
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"缺少 boundary\"}");
            return;
        }
        var parts = ParseMultipart(body, boundary);
        var file = parts.FirstOrDefault(p => p.FileName.Length > 0) ?? parts.FirstOrDefault(p => p.Name == "file");
        if (file is null || file.Data.Length == 0)
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"缺少上传文件 file\"}");
            return;
        }
        if (IsHeif(file.Data))
        {
            await SendJson(ns, 415, "{\"ok\":false,\"error\":\"HEIC 格式电脑无法解码，请把手机相机格式改为「兼容性最佳 / JPEG」\"}");
            return;
        }
        LessonPhoto photo;
        try
        {
            photo = DeliverAgentPhoto(file.Data, ExtFromMime(file.ContentType, file.FileName));
        }
        catch (Exception ex)
        {
            Log("[助手拍照] 保存照片失败：" + ex.Message);
            await SendJson(ns, 500, "{\"ok\":false,\"error\":\"电脑保存照片失败\"}");
            return;
        }
        await SendJson(ns, 200, $"{{\"ok\":true,\"seq\":{photo.Seq}}}");
    }

    /// <summary>手机端「打字发给助手」：校验本次拍照口令后，把文字直接填进打开二维码的助手输入框。</summary>
    private async Task HandleAgentPhotoText(NetworkStream ns, string target, byte[] body)
    {
        var expected = AgentPhotoToken;
        if (expected.Length == 0 ||
            !string.Equals(QueryParam(target, "t").Trim(), expected, StringComparison.Ordinal))
        {
            await SendJson(ns, 401, "{\"ok\":false,\"error\":\"拍照码已失效，请在电脑上重新点一次拍照\"}");
            return;
        }
        var text = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("text", out var t)) text = t.GetString() ?? "";
        }
        catch { /* 非法 JSON 当作空内容 */ }
        text = text.Replace("\r\n", "\n").Trim();
        if (text.Length == 0)
        {
            await SendJson(ns, 400, "{\"ok\":false,\"error\":\"没有输入内容\"}");
            return;
        }
        if (text.Length > 4000) text = text[..4000];
        var handler = AgentPhotoTextReceived;
        if (handler is null)
        {
            await SendJson(ns, 503, "{\"ok\":false,\"error\":\"电脑上没有正在接收的助手窗口\"}");
            return;
        }
        handler(text);
        await SendJson(ns, 200, "{\"ok\":true}");
    }

    /// <summary>手机打字填进助手输入框；局域网直传与拍题中继共用同一条链路。</summary>
    internal void DeliverAgentPhotoText(string text)
    {
        var t = (text ?? "").Replace("\r\n", "\n").Trim();
        if (t.Length == 0) return;
        if (t.Length > 4000) t = t[..4000];
        Log("[助手拍照] 收到手机文字：" + t.Length + " 字");
        AgentPhotoTextReceived?.Invoke(t);
    }

    /// <summary>落盘并通知助手面板；局域网直传与拍题中继共用同一条链路。</summary>
    internal LessonPhoto DeliverAgentPhoto(byte[] data, string ext)
    {
        var dir = Path.Combine(App.DataRoot, "agent-photos");
        Directory.CreateDirectory(dir);
        var seq = Interlocked.Increment(ref _agentPhotoSeq);
        var path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{seq}{ext}");
        File.WriteAllBytes(path, data);
        var photo = new LessonPhoto { Seq = seq, Path = path, ReceivedAt = DateTime.Now };
        Log($"[助手拍照] 收到照片 #{seq}：{data.Length / 1024}KB → {path}");
        AgentPhotoReceived?.Invoke(photo);
        return photo;
    }

    private static string AgentPhotoPage() => """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
        <meta name="theme-color" content="#1d4ed8">
        <title>Nova 助手拍照</title>
        <style>
        :root{--bg:#f2f4f8;--card:#fff;--fg:#18202f;--muted:#6b7280;--line:#e5e8ef;--pri:#1d4ed8;--ok:#0b7a45;--bad:#b91c1c;--soft:#eef2f9}
        *{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
        html,body{margin:0;padding:0}
        body{background:var(--bg);color:var(--fg);font:15px/1.55 -apple-system,BlinkMacSystemFont,"PingFang SC","Hiragino Sans GB","Microsoft YaHei",sans-serif}
        .wrap{max-width:680px;margin:0 auto;padding:14px 14px calc(24px + env(safe-area-inset-bottom))}
        .hd{padding:6px 4px 14px}
        .hd h1{font-size:20px;margin:0;font-weight:700}
        .hd .sub{font-size:12.5px;color:var(--muted);margin-top:4px}
        .card{background:var(--card);border:1px solid var(--line);border-radius:16px;padding:16px;margin-bottom:12px}
        .big{display:flex;align-items:center;justify-content:center;gap:10px;width:100%;padding:18px;border:0;border-radius:14px;background:var(--pri);color:#fff;font-size:19px;font-weight:700;font-family:inherit}
        .big:active{filter:brightness(.94)}
        .big.ghost{background:var(--soft);color:var(--pri);font-size:16px;padding:14px;margin-top:10px}
        .msg{font-size:13.5px;padding:11px 13px;border-radius:11px;margin-top:12px;line-height:1.55}
        .msg.err{background:#fdecec;color:var(--bad)}
        .msg.ok{background:#e9f7ef;color:var(--ok)}
        .msg.info{background:#eef4ff;color:#1e40af}
        .pv{margin-top:14px;border:1px solid var(--line);border-radius:12px;overflow:hidden;background:var(--soft)}
        .pv img{display:block;width:100%;max-height:52vh;object-fit:contain;background:#fff}
        .tip{display:flex;gap:8px;align-items:flex-start;background:#eef4ff;color:#1e40af;font-size:12.5px;padding:11px 13px;border-radius:11px;line-height:1.6;margin-top:12px}
        .foot{color:var(--muted);font-size:11.5px;text-align:center;padding:10px 6px;line-height:1.7}
        .lbl{font-size:13.5px;font-weight:650;color:#334155}
        .seg{display:flex;gap:8px;margin-top:8px}
        .seg button{flex:1;padding:12px;border:1px solid var(--line);border-radius:11px;background:#fbfcfe;font-size:16px;font-weight:600;font-family:inherit;color:#334155}
        .txt{width:100%;min-height:88px;margin-top:10px;padding:12px;border:1px solid var(--line);border-radius:11px;font-size:16px;font-family:inherit;background:#fbfcfe;color:var(--fg);resize:vertical}
        /* 拍完先框选：框住要传给助手的区域，顺手转正 */
        .crop{position:fixed;inset:0;z-index:200;background:#0b0f17;color:#e5e7eb;display:none;flex-direction:column}
        .crop.open{display:flex}
        .crop .ctop{display:flex;align-items:center;justify-content:space-between;padding:10px 14px;font-size:14px}
        .crop .ctop span{color:#cbd5e1}
        .crop .ctop button{border:0;background:transparent;color:#93c5fd;font-size:15px;font-family:inherit;padding:8px}
        .crop .cstage{flex:1;display:flex;align-items:center;justify-content:center;padding:4px 8px;overflow:hidden}
        .crop .cwrap{position:relative;display:inline-block;line-height:0}
        .crop .cwrap img{display:block;max-width:94vw;max-height:62vh;width:auto;height:auto;
          user-select:none;-webkit-user-drag:none;background:#000}
        .crop .cbox{position:absolute;border:2px solid #60a5fa;box-shadow:0 0 0 9999px rgba(0,0,0,.58);
          touch-action:none;box-sizing:border-box}
        .crop .cbox i{position:absolute;width:40px;height:40px;margin:-20px 0 0 -20px;border-radius:50%;
          background:rgba(96,165,250,.28);border:2px solid #93c5fd;box-sizing:border-box}
        .crop .cbtns{display:flex;gap:10px;padding:10px 14px calc(14px + env(safe-area-inset-bottom))}
        .crop .cbtns button{flex:1;border:0;border-radius:12px;padding:15px 8px;font-size:16px;font-weight:650;
          font-family:inherit;background:#1e293b;color:#e2e8f0}
        .crop .cbtns button.pri{background:var(--pri);color:#fff}
        .crop .tip{text-align:center;color:#94a3b8;font-size:12px;padding:0 14px 6px;line-height:1.6}
        </style>
        </head>
        <body>
        <div class="wrap">
          <div class="hd">
            <h1>Nova 助手拍照</h1>
            <div class="sub">拍下题目或学生作答，传回电脑后自动加到对话输入框（可连续拍多张）</div>
          </div>
          <div class="card">
            <button class="big" id="shoot">📷 拍照</button>
            <button class="big ghost" id="pick">🖼 从相册选</button>
            <div class="msg info" id="msg">点「拍照」即可；拍完先传回电脑，再回到电脑上继续发消息。</div>
            <div class="pv" id="pv" style="display:none"><img id="img" alt="预览"></div>
            <div class="tip"><span>🔒</span><span>照片只传给这台电脑；跨网中继取回后云端立即删除，不在云端保存。</span></div>
          </div>
          <div class="card">
            <div class="lbl">手机打字 → 电脑输入框</div>
            <textarea id="txt" class="txt" placeholder="用手机输入法打字，点「发送到电脑」；文字会直接填进助手输入框"></textarea>
            <div class="seg" style="margin-top:10px">
              <button type="button" id="sendTxt" style="background:var(--pri);border-color:var(--pri);color:#fff">发送到电脑</button>
              <button type="button" id="clearTxt">清空</button>
            </div>
            <div class="msg info" id="txtMsg" style="display:none"></div>
          </div>
          <div class="foot">Nova · 助手拍照</div>
        </div>
        <div class="crop" id="crop">
          <div class="ctop"><span>框住要传给助手的区域</span><button id="cropCancel">取消</button></div>
          <div class="cstage">
            <div class="cwrap" id="cwrap">
              <img id="cimg" alt="预览">
              <div class="cbox" id="cbox">
                <i data-c="0"></i><i data-c="1"></i><i data-c="2"></i><i data-c="3"></i>
              </div>
            </div>
          </div>
          <div class="tip">拖动四个角框住题目和解答；拍歪了点「旋转」转正</div>
          <div class="cbtns">
            <button id="cropRotate">↻ 旋转</button>
            <button id="cropAll">用整张</button>
            <button class="pri" id="cropOk">用这个区域</button>
          </div>
        </div>
        <input id="cam" type="file" accept="image/*" capture="environment" style="display:none">
        <input id="pickIn" type="file" accept="image/*" style="display:none">
        <script>
        (function(){
          "use strict";
          var T=new URLSearchParams(location.search).get("t")||"";
          var cam=document.getElementById("cam"), pick=document.getElementById("pickIn");
          var msg=document.getElementById("msg"), pv=document.getElementById("pv"), img=document.getElementById("img");
          var busy=false;
          function say(t,k){ msg.textContent=t; msg.className="msg "+(k||"info"); }
          if(!T){ say("链接不完整：请回到电脑上重新点「拍照」再扫码。","err"); return; }
          document.getElementById("shoot").onclick=function(){ if(!busy) cam.click(); };
          document.getElementById("pick").onclick=function(){ if(!busy) pick.click(); };
          function onPick(el){
            return function(){
              var f=el.files&&el.files[0];
              if(!f) return;
              el.value="";
              busy=true;
              openCrop(f);
            };
          }
          cam.onchange=onPick(cam);
          pick.onchange=onPick(pick);

          // ── 手机打字 → 电脑助手输入框（和拍照同一个口令）──
          var txtEl=document.getElementById("txt");
          var txtMsg=document.getElementById("txtMsg");
          var sendTxtBtn=document.getElementById("sendTxt");
          var txtBusy=false;
          function sayTxt(t,k){
            txtMsg.textContent=t;
            txtMsg.className="msg "+(k||"info");
            txtMsg.style.display="block";
          }
          sendTxtBtn.onclick=function(){
            var t=(txtEl.value||"").trim();
            if(!t){ sayTxt("先打几个字再发","err"); return; }
            if(txtBusy) return;
            txtBusy=true; sendTxtBtn.disabled=true;
            sayTxt("正在发送…","info");
            fetch("/agentphoto/text?t="+encodeURIComponent(T),{
              method:"POST",
              headers:{"Content-Type":"application/json"},
              body:JSON.stringify({text:t})
            }).then(function(r){ return r.json().catch(function(){ return {ok:false,error:"电脑返回异常"}; }); })
              .then(function(j){
                if(j&&j.ok){ txtEl.value=""; sayTxt("已填进电脑上的助手输入框，去电脑上点发送","ok"); }
                else { sayTxt("发送失败："+((j&&j.error)||"未知错误"),"err"); }
              }).catch(function(e){ sayTxt("发送失败："+e.message,"err"); })
              .then(function(){ txtBusy=false; sendTxtBtn.disabled=false; });
          };
          document.getElementById("clearTxt").onclick=function(){ txtEl.value=""; txtEl.focus(); };

          // ── 框选 / 转正（和板书拍照同一套：拍完先框住要传的区域，拍歪了转正）──
          var cropEl=document.getElementById("crop");
          var cwrap=document.getElementById("cwrap");
          var cimg=document.getElementById("cimg");
          var cbox=document.getElementById("cbox");
          var C=null;

          function openCrop(file){
            if(/heic|heif/i.test(file.type||"")||/\.hei[cf]$/i.test(file.name||"")){
              say("HEIC 格式电脑无法解码，请把手机相机格式改成「兼容性最佳 / JPEG」。","err");
              busy=false; return;
            }
            var url=URL.createObjectURL(file), settled=false;
            function show(src){
              C={src:src,rot:0,rect:[0.05,0.08,0.95,0.92]};
              bake();
              cropEl.className="crop open";
              layoutBox();
            }
            function fallback(){
              var im=new Image();
              im.onload=function(){ if(settled) return; settled=true; show(im); };
              im.onerror=function(){
                if(settled) return; settled=true;
                try{ URL.revokeObjectURL(url); }catch(e){}
                upload(file);   // 浏览器解不开就按原图传，交给电脑端
              };
              im.src=url;
            }
            if(window.createImageBitmap){
              createImageBitmap(file,{imageOrientation:"from-image"}).then(function(bm){
                if(settled) return; settled=true;
                try{ URL.revokeObjectURL(url); }catch(e){}
                show(bm);
              }).catch(function(){ fallback(); });
            } else { fallback(); }
          }

          function bake(){
            var im=C.src, w=im.naturalWidth||im.width, h=im.naturalHeight||im.height;
            if(!w||!h) return;
            var k=Math.min(1, 1800/Math.max(w,h));
            var bw=Math.round(w*k), bh=Math.round(h*k);
            var swap=(C.rot%180)!==0;
            var cv=document.createElement("canvas");
            cv.width=swap?bh:bw; cv.height=swap?bw:bh;
            var cx=cv.getContext("2d");
            cx.save();
            if(C.rot===90){ cx.translate(cv.width,0); cx.rotate(Math.PI/2); }
            else if(C.rot===180){ cx.translate(cv.width,cv.height); cx.rotate(Math.PI); }
            else if(C.rot===270){ cx.translate(0,cv.height); cx.rotate(-Math.PI/2); }
            cx.drawImage(im,0,0,bw,bh);
            cx.restore();
            C.canvas=cv;
            cimg.src=cv.toDataURL("image/jpeg",0.9);
          }

          function layoutBox(){
            if(!C) return;
            var r=C.rect;
            cbox.style.left=(r[0]*100)+"%"; cbox.style.top=(r[1]*100)+"%";
            cbox.style.width=((r[2]-r[0])*100)+"%"; cbox.style.height=((r[3]-r[1])*100)+"%";
            var hs=cbox.querySelectorAll("i");
            for(var i=0;i<hs.length;i++){
              hs[i].style.left=(i===1||i===2)?"100%":"0%";
              hs[i].style.top=(i>=2)?"100%":"0%";
            }
          }

          (function bindCrop(){
            var drag=-1;
            cbox.addEventListener("pointerdown",function(ev){
              var h=ev.target.closest("i");
              if(!h) return;
              drag=+h.getAttribute("data-c");
              ev.preventDefault();
              try{ cbox.setPointerCapture(ev.pointerId); }catch(e){}
            });
            cbox.addEventListener("pointermove",function(ev){
              if(drag<0||!C) return;
              ev.preventDefault();
              var r=cwrap.getBoundingClientRect();
              if(!r.width||!r.height) return;
              var x=Math.max(0,Math.min(1,(ev.clientX-r.left)/r.width));
              var y=Math.max(0,Math.min(1,(ev.clientY-r.top)/r.height));
              var b=C.rect.slice();
              if(drag===0){ b[0]=Math.min(x,b[2]-0.08); b[1]=Math.min(y,b[3]-0.08); }
              else if(drag===1){ b[2]=Math.max(x,b[0]+0.08); b[1]=Math.min(y,b[3]-0.08); }
              else if(drag===2){ b[2]=Math.max(x,b[0]+0.08); b[3]=Math.max(y,b[1]+0.08); }
              else { b[0]=Math.min(x,b[2]-0.08); b[3]=Math.max(y,b[1]+0.08); }
              C.rect=b;
              layoutBox();
            });
            function stop(){ drag=-1; }
            cbox.addEventListener("pointerup",stop);
            cbox.addEventListener("pointercancel",stop);
          })();

          document.getElementById("cropCancel").onclick=function(){
            closeCrop(); busy=false; say("已取消，可以重新拍照或选图。","info");
          };
          document.getElementById("cropRotate").onclick=function(){
            if(!C) return;
            C.rot=(C.rot+90)%360;
            bake(); layoutBox();
          };
          document.getElementById("cropAll").onclick=function(){ exportCrop(true); };
          document.getElementById("cropOk").onclick=function(){ exportCrop(false); };

          function exportCrop(all){
            if(!C||!C.canvas) return;
            var cv=C.canvas, r=C.rect;
            var sx=0, sy=0, sw=cv.width, sh=cv.height;
            if(!all){
              sx=Math.round(r[0]*cv.width); sy=Math.round(r[1]*cv.height);
              sw=Math.max(1,Math.round((r[2]-r[0])*cv.width));
              sh=Math.max(1,Math.round((r[3]-r[1])*cv.height));
            }
            var out=document.createElement("canvas");
            out.width=sw; out.height=sh;
            out.getContext("2d").drawImage(cv,sx,sy,sw,sh,0,0,sw,sh);
            var finish=function(b){
              closeCrop();
              if(!b){ say("图片处理失败，请重拍","err"); busy=false; return; }
              var f=null;
              try{ f=new File([b],"photo.jpg",{type:"image/jpeg"}); }catch(e){ f=b; }
              upload(f);
            };
            if(out.toBlob) out.toBlob(finish,"image/jpeg",0.9); else finish(null);
          }

          function closeCrop(){
            cropEl.className="crop";
            try{ cimg.removeAttribute("src"); }catch(e){}
            C=null;
          }

          function upload(f){
            try{
              img.src=URL.createObjectURL(f);
              pv.style.display="block";
            }catch(e){}
            if(/heic|heif/i.test(f.type||"")||/\.hei[cf]$/i.test(f.name||"")){
              say("HEIC 格式电脑无法解码，请把手机相机格式改成「兼容性最佳 / JPEG」。","err");
              busy=false; return;
            }
            busy=true;
            say("正在上传到电脑…","info");
            var fd=new FormData();
            fd.append("file", f, f.name||"photo.jpg");
            var url="/agentphoto/upload?t="+encodeURIComponent(T);
            fetch(url,{method:"POST",body:fd}).then(function(r){
              return r.json().catch(function(){ return {ok:false,error:"电脑返回异常（HTTP "+r.status+"）"}; });
            }).then(function(j){
              if(j&&j.ok){ say("已传到电脑，已加入对话输入框；可以接着拍下一张。","ok"); }
              else { say("上传失败："+((j&&j.error)||"未知错误"),"err"); }
            }).catch(function(e){
              say("连不上电脑："+e.message+"。请确认手机和电脑在同一 Wi-Fi，且 Nova 保持打开。","err");
            }).then(function(){ busy=false; });
          }
        })();
        </script>
        </body>
        </html>
        """;

    // ==================== 手机端总入口 ====================

    private async Task HandleMobileHubPage(NetworkStream ns, string target)
    {
        var token = QueryParam(target, "t");
        if (!MobileHub.IsValid(token))
        {
            await SendText(ns, "text/html; charset=utf-8", MobileHubGonePage);
            return;
        }
        // 手机页会用 /hub/login 现场申请一次性登录链接；二维码本身指向云端 /t/（扫码即登录/切换）
        var page = MobileHubPage.Replace("__HUB__", token);
        await SendText(ns, "text/html; charset=utf-8", page);
    }

    /// <summary>手机页点「切换账号」：现场生成一个新的云端登录链接，并让主程序在后台等到确认。</summary>
    private async Task HandleMobileHubLogin(NetworkStream ns, string target)
    {
        var token = QueryParam(target, "t");
        if (!MobileHub.IsValid(token))
        {
            await SendJson(ns, 403, "{\"ok\":false,\"error\":\"链接已失效\"}");
            return;
        }

        var back = QueryParam(target, "back");
        if (!(back.StartsWith("http://") || back.StartsWith("https://"))) back = "";

        string url = "";
        try
        {
            var app = System.Windows.Application.Current;
            url = app is null
                ? await HubLoginService.CreateUrlAsync(back)
                : await app.Dispatcher.InvokeAsync(() => HubLoginService.CreateUrlAsync(back)).Task.Unwrap();
        }
        catch
        {
            url = "";
        }

        if (url.Length == 0)
        {
            await SendJson(ns, 200, "{\"ok\":false,\"error\":\"qr_unavailable\"}");
            return;
        }
        await SendJson(ns, 200, JsonSerializer.Serialize(new { ok = true, url }));
    }

    /// <summary>手机端点「让这台电脑下线」：由主窗口执行真正的退出（不再弹电脑端确认框）。</summary>
    private async Task HandleMobileHubLogout(NetworkStream ns, string target)
    {
        var token = QueryParam(target, "t");
        if (!MobileHub.IsValid(token))
        {
            await SendJson(ns, 403, "{\"ok\":false,\"error\":\"链接已失效\"}");
            return;
        }
        MobileHub.RequestLogout();
        await SendJson(ns, 200, "{\"ok\":true}");
    }

    private async Task HandleMobileHubState(NetworkStream ns, string target)
    {
        var token = QueryParam(target, "t");
        if (!MobileHub.IsValid(token))
        {
            await SendJson(ns, 403, "{\"ok\":false,\"error\":\"链接已失效\"}");
            return;
        }

        var modules = MobileHub.Modules().Select(m => new
        {
            key = m.Key,
            name = m.Name,
            desc = m.Desc,
            url = m.Url,
            enabled = m.Enabled,
            hint = m.Hint,
        });
        await SendJson(ns, 200, JsonSerializer.Serialize(new
        {
            ok = true,
            modules,
            account = MobileHub.AccountName,
            logged_in = MobileHub.LoggedIn,
        }));
    }

    private const string MobileHubGonePage = """
        <!doctype html>
        <html lang="zh-CN"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>链接已失效</title></head>
        <body style="margin:0;padding:40px 24px;background:#0b1220;color:#eaf1fb;
                     font-family:'Microsoft YaHei UI',system-ui,sans-serif">
          <h2 style="font-size:19px">链接已失效</h2>
          <p style="color:#8ea3c2;font-size:14px;line-height:1.6">
            手机保存的地址打不开了（电脑换了网络，或 IP 变了）。请在电脑上点工具栏的「手机连接」重新扫码；
            之后在同一 WiFi 下，手机里保存的这个页面可以一直用。
          </p>
        </body></html>
        """;

    private const string MobileHubPage = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover">
        <meta name="theme-color" content="#0b1220">
        <meta name="apple-mobile-web-app-capable" content="yes">
        <meta name="apple-mobile-web-app-status-bar-style" content="black-translucent">
        <title>Nova 课堂</title>
        <style>
        :root{--bg:#0b1220;--panel:#151f31;--line:#27374f;--fg:#eaf1fb;--muted:#8ea3c2;
              --blue:#2563eb;--green:#16a34a;--bad:#ef4444}
        *{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
        html,body{margin:0;min-height:100%;overscroll-behavior-y:contain}
        body{background:radial-gradient(900px 600px at 50% -10%,#17233a,#0b1220 60%);color:var(--fg);
             font-family:"Microsoft YaHei UI",-apple-system,"PingFang SC",system-ui,sans-serif;
             padding:calc(16px + env(safe-area-inset-top)) 14px calc(18px + env(safe-area-inset-bottom))}
        .hd{display:flex;align-items:flex-start;justify-content:space-between;gap:10px;margin-bottom:16px}
        h1{font-size:22px;margin:0 0 6px;letter-spacing:.5px}
        .sub{display:flex;align-items:center;gap:7px;margin:0;color:var(--muted);font-size:13px}
        .dot{width:9px;height:9px;border-radius:99px;background:var(--green);flex:none}
        .dot.bad{background:var(--bad)}
        .hd button{border:1px solid var(--line);background:#111a29;color:var(--muted);border-radius:10px;
                   height:36px;padding:0 14px;font-size:13px;font-family:inherit}
        .mods{display:flex;flex-direction:column;gap:12px}
        .login{margin-bottom:14px;border:1px solid var(--line);border-radius:16px;padding:14px;
               background:linear-gradient(160deg,#17304f,#12203a)}
        .login .lname{font-size:13px;color:var(--muted);margin-bottom:10px}
        .login .lname b{color:var(--fg);font-size:15px;font-weight:700}
        .lrow{display:flex;gap:10px}
        .lmini{flex:1;height:38px;border-radius:10px;border:0;background:var(--blue);color:#fff;
               font-size:14px;font-weight:700;font-family:inherit}
        .lmini:disabled{opacity:.5}
        .ldesc{margin-top:9px;font-size:12px;color:var(--muted);line-height:1.5}
        .lout{flex:1;height:38px;border-radius:10px;border:1px solid var(--line);
              background:transparent;color:#f08a8a;font-size:13px;font-family:inherit}
        .card{display:flex;align-items:center;gap:12px;width:100%;text-align:left;border-radius:16px;
              border:1px solid var(--line);background:linear-gradient(160deg,#1a2740,#141d2c);
              color:var(--fg);padding:16px;font-family:inherit;min-height:92px}
        .card:active{filter:brightness(1.2)}
        .card.off{opacity:.48}
        .body{flex:1;min-width:0}
        .name{font-size:18px;font-weight:700;margin-bottom:4px}
        .desc{font-size:13px;color:var(--muted);line-height:1.45}
        .hint{margin-top:7px;font-size:12px;color:#f7b267;line-height:1.4}
        .arrow{font-size:24px;color:var(--muted);flex:none}
        .tipcard{margin-top:18px;border:1px dashed var(--line);border-radius:14px;padding:14px;
                 color:var(--muted);font-size:12.5px;line-height:1.7}
        .tipcard b{color:#cfe0f7;font-size:13px}
        .tipcard p{margin:6px 0 0}
        .toast{position:fixed;left:50%;bottom:calc(28px + env(safe-area-inset-bottom));transform:translateX(-50%);
               background:rgba(8,14,24,.94);border:1px solid var(--line);color:#dbe7f7;border-radius:12px;
               padding:10px 16px;font-size:13px;opacity:0;pointer-events:none;transition:opacity .2s;max-width:86vw}
        .toast.on{opacity:1}
        </style>
        </head>
        <body>
        <div class="hd">
          <div>
            <h1>Nova 课堂</h1>
            <p class="sub"><span id="dot" class="dot"></span><span id="conn">正在连接电脑…</span></p>
          </div>
          <button id="reload">刷新</button>
        </div>

        <div id="loginCard" class="login" style="display:none">
          <div class="lname">这台电脑当前账号：<b id="acctName">未登录</b></div>
          <div class="lrow">
            <button id="switchBtn" class="lmini">切换账号</button>
            <button id="logoutBtn" class="lout">让电脑下线</button>
          </div>
          <div class="ldesc">换老师上课：直接扫电脑上的二维码，确认后电脑就切换为扫码人的账号（原账号自动下线）。</div>
        </div>

        <div id="mods" class="mods"></div>

        <div class="tipcard">
          <b>常驻使用</b>
          <p>本页已拦截返回键，误触不会退出；要结束请直接关闭页面。</p>
          <p>微信里点右上角「…」→「在浏览器打开」，再「添加到主屏幕」，下次从桌面一键进入。</p>
          <p>手机与电脑需在同一 Wi-Fi；换网或重启 Nova 后请重新扫码。</p>
        </div>

        <div id="toast" class="toast"></div>

        <script>
        (function () {
          var TOKEN = '__HUB__';
          var autoLogin = /[?&]login=1\b/.test(location.search);
          var lastSig = '';

          function flash(text) {
            var t = document.getElementById('toast');
            t.textContent = text;
            t.className = 'toast on';
            clearTimeout(flash._t);
            flash._t = setTimeout(function () { t.className = 'toast'; }, 1800);
          }

          function setConn(ok) {
            document.getElementById('dot').className = 'dot' + (ok ? '' : ' bad');
            document.getElementById('conn').textContent = ok ? '已连接电脑' : '连接中断，正在重试…';
          }

          function render(mods) {
            var sig = JSON.stringify(mods);
            if (sig === lastSig) return;
            lastSig = sig;
            var box = document.getElementById('mods');
            box.innerHTML = '';
            mods.forEach(function (m) {
              var card = document.createElement('button');
              card.className = 'card' + (m.enabled ? '' : ' off');
              if (m.enabled) card.onclick = function () { location.href = m.url; };

              var body = document.createElement('div');
              body.className = 'body';
              var name = document.createElement('div');
              name.className = 'name';
              name.textContent = m.name;
              var desc = document.createElement('div');
              desc.className = 'desc';
              desc.textContent = m.desc;
              body.appendChild(name);
              body.appendChild(desc);
              if (!m.enabled && m.hint) {
                var hint = document.createElement('div');
                hint.className = 'hint';
                hint.textContent = m.hint;
                body.appendChild(hint);
              }
              card.appendChild(body);

              var arrow = document.createElement('div');
              arrow.className = 'arrow';
              arrow.textContent = m.enabled ? '›' : '—';
              card.appendChild(arrow);

              box.appendChild(card);
            });
          }

          function doSwitch() {
            var btn = document.getElementById('switchBtn');
            if (btn) { btn.disabled = true; btn.textContent = '正在获取登录码…'; }
            fetch('/hub/login?t=' + encodeURIComponent(TOKEN) +
                  '&back=' + encodeURIComponent(location.href), { method: 'POST' })
              .then(function (r) { return r.json(); })
              .then(function (r) {
                if (r && r.ok && r.url) { location.href = r.url; return; }
                throw new Error('no url');
              })
              .catch(function () {
                if (btn) { btn.disabled = false; btn.textContent = '切换账号'; }
                flash('获取登录码失败，请重试');
              });
          }

          function renderLogin(j) {
            var card = document.getElementById('loginCard');
            card.style.display = '';
            var name = (j && j.logged_in && j.account) ? j.account : '未登录';
            document.getElementById('acctName').textContent = name;
            document.getElementById('switchBtn').onclick = doSwitch;
            document.getElementById('logoutBtn').onclick = function () {
              if (!confirm('让这台电脑退出登录？退出后需要重新扫码才能使用。')) return;
              fetch('/hub/logout?t=' + encodeURIComponent(TOKEN), { method: 'POST' })
                .then(function (r) { return r.json(); })
                .then(function (r) { flash(r && r.ok ? '已让电脑下线' : '下线失败，请重试'); load(); })
                .catch(function () { flash('网络异常，请稍后重试'); });
            };
            if (autoLogin) { autoLogin = false; doSwitch(); }
          }

          function load() {
            fetch('/hub/state?t=' + encodeURIComponent(TOKEN)).then(function (r) {
              return r.json();
            }).then(function (j) {
              if (!j || !j.ok) throw new Error('bad');
              setConn(true);
              render(j.modules || []);
              renderLogin(j);
            }).catch(function () {
              setConn(false);
            });
          }

          document.getElementById('reload').onclick = load;
          load();
          setInterval(load, 2000);
          window.addEventListener('pageshow', load);
          document.addEventListener('visibilitychange', function () {
            if (!document.hidden) load();
          });

          // 常驻：拦截返回键（安卓返回 / 微信左上角返回都走 history）
          try { history.pushState({ novaHub: 1 }, '', location.href); } catch (e) { }
          window.addEventListener('popstate', function () {
            try { history.pushState({ novaHub: 1 }, '', location.href); } catch (e) { }
            flash('已拦截返回：本页常驻，关闭页面才算退出');
          });

          // 防下拉刷新（页面在顶部时的手指下拉不再触发刷新）
          var startY = 0;
          document.addEventListener('touchstart', function (e) {
            if (e.touches.length === 1) startY = e.touches[0].clientY;
          }, { passive: true });
          document.addEventListener('touchmove', function (e) {
            if (e.touches.length !== 1) return;
            var dy = e.touches[0].clientY - startY;
            if (window.scrollY <= 0 && dy > 0 && e.cancelable) e.preventDefault();
          }, { passive: false });
        })();
        </script>
        </body>
        </html>
        """;

    // ==================== 手机端白板控制 ====================

    private async Task HandleWhiteboardPage(NetworkStream ns, string target)
    {
        var token = QueryParam(target, "t");
        if (!MobileHub.IsValid(token))
        {
            await SendText(ns, "text/html; charset=utf-8", MobileHubGonePage);
            return;
        }
        await SendText(ns, "text/html; charset=utf-8", WhiteboardPage.Replace("__HUB__", token));
    }

    private async Task HandleWhiteboardState(NetworkStream ns, string target)
    {
        if (!MobileHub.IsValid(QueryParam(target, "t")))
        {
            await SendJson(ns, 403, "{\"ok\":false,\"error\":\"链接已失效\"}");
            return;
        }

        var s = WhiteboardRemoteHub.State;
        await SendJson(ns, 200, JsonSerializer.Serialize(new
        {
            ok = true,
            open = s.Open,
            page = s.PageIndex,
            pageCount = s.PageCount,
            tool = s.Tool,
            zoom = s.Zoom,
            fullscreen = s.Fullscreen,
            maximized = s.Maximized,
            background = s.Background,
        }));
    }

    private async Task HandleWhiteboardCommand(NetworkStream ns, string target, string method)
    {
        if (method != "POST")
        {
            await SendJson(ns, 405, "{\"ok\":false,\"error\":\"请使用 POST\"}");
            return;
        }
        if (!MobileHub.IsValid(QueryParam(target, "t")))
        {
            await SendJson(ns, 403, "{\"ok\":false,\"error\":\"链接已失效\"}");
            return;
        }

        var command = QueryParam(target, "c");
        if (!WhiteboardRemoteHub.Accept(command))
        {
            await SendJson(ns, 409, "{\"ok\":false,\"error\":\"白板未打开或命令无效\"}");
            return;
        }
        await SendJson(ns, 200, "{\"ok\":true}");
    }

    private const string WhiteboardPage = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover">
        <meta name="theme-color" content="#0b1220">
        <title>白板控制</title>
        <style>
        :root{--panel:#151f31;--line:#27374f;--fg:#eaf1fb;--muted:#8ea3c2;--blue:#2563eb;--bad:#ef4444}
        *{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
        html,body{margin:0;min-height:100%;overscroll-behavior-y:contain}
        body{background:radial-gradient(900px 600px at 50% -10%,#17233a,#0b1220 60%);color:var(--fg);
             font-family:"Microsoft YaHei UI",-apple-system,"PingFang SC",system-ui,sans-serif;
             padding:calc(14px + env(safe-area-inset-top)) 12px calc(18px + env(safe-area-inset-bottom))}
        .hd{display:flex;align-items:flex-start;justify-content:space-between;gap:10px;margin-bottom:12px}
        h1{font-size:20px;margin:0 0 5px}
        .sub{display:flex;align-items:center;gap:7px;margin:0;color:var(--muted);font-size:12.5px}
        .dot{width:9px;height:9px;border-radius:99px;background:#16a34a;flex:none}
        .dot.bad{background:var(--bad)}
        .hd button{border:1px solid var(--line);background:#111a29;color:var(--muted);border-radius:10px;
                   height:34px;padding:0 12px;font-size:13px;font-family:inherit}
        h2{font-size:12px;color:var(--muted);font-weight:600;margin:14px 2px 7px;letter-spacing:.5px}
        .grid{display:grid;gap:8px}
        .g2{grid-template-columns:1fr 1fr}
        .g3{grid-template-columns:1fr 1fr 1fr}
        .g4{grid-template-columns:1fr 1fr 1fr 1fr}
        .cmd{min-height:56px;border-radius:12px;border:1px solid var(--line);background:var(--panel);
             color:var(--fg);font-size:15px;font-weight:600;font-family:inherit;padding:6px 4px}
        .cmd:active{filter:brightness(1.25)}
        .cmd.primary{background:var(--blue);border-color:#3b82f6;color:#fff}
        .cmd.danger{background:#3b1212;border-color:#7f1d1d;color:#fecaca}
        .cmd.on{outline:2px solid #60a5fa;outline-offset:-2px}
        .closed{display:none;margin:0 0 10px;padding:11px 14px;border-radius:12px;background:#3b1212;
                border:1px solid #7f1d1d;color:#fecaca;font-size:13px;line-height:1.5}
        body.isclosed .cmd{opacity:.4;pointer-events:none}
        .toast{position:fixed;left:50%;bottom:calc(24px + env(safe-area-inset-bottom));transform:translateX(-50%);
               background:rgba(8,14,24,.94);border:1px solid var(--line);color:#dbe7f7;border-radius:12px;
               padding:9px 15px;font-size:13px;opacity:0;pointer-events:none;transition:opacity .2s;max-width:86vw}
        .toast.on{opacity:1}
        </style>
        </head>
        <body>
        <div class="hd">
          <div>
            <h1>白板控制</h1>
            <p class="sub"><span id="dot" class="dot"></span><span id="st">正在连接电脑…</span></p>
          </div>
          <button id="back">返回入口</button>
        </div>

        <div id="closed" class="closed">白板已关闭。回到入口重新打开白板即可继续。</div>

        <h2>窗口</h2>
        <div class="grid g2">
          <button class="cmd" data-c="max">最大化 / 还原</button>
          <button class="cmd" data-c="full">全屏 / 退出</button>
          <button class="cmd" data-c="center">居中显示</button>
          <button class="cmd danger" data-c="close" data-ask="关闭白板？">关闭白板</button>
        </div>
        <div class="grid g3" style="margin-top:8px">
          <button class="cmd" data-c="up">↑ 上移</button>
          <button class="cmd" data-c="left">← 左移</button>
          <button class="cmd" data-c="right">右移 →</button>
          <button class="cmd" data-c="down" style="grid-column:2">↓ 下移</button>
        </div>

        <h2>板书</h2>
        <div class="grid g3">
          <button class="cmd" data-c="prevpage">◀ 上一块</button>
          <button class="cmd primary" data-c="newpage">＋ 新建</button>
          <button class="cmd" data-c="nextpage">下一块 ▶</button>
          <button class="cmd" data-c="undo">撤销</button>
          <button class="cmd" data-c="redo">重做</button>
          <button class="cmd" data-c="clear" data-ask="清空当前这一块板书？可以用撤销恢复。">清空本页</button>
          <button class="cmd" data-c="save">保存 PNG</button>
          <button class="cmd" data-c="fit">适应屏幕</button>
          <button class="cmd" data-c="zoom100">100%</button>
        </div>

        <h2>工具</h2>
        <div class="grid g3">
          <button class="cmd" data-c="pen">笔</button>
          <button class="cmd" data-c="highlighter">荧光笔</button>
          <button class="cmd" data-c="eraser">整笔擦</button>
          <button class="cmd" data-c="palmeraser">手掌擦</button>
          <button class="cmd" data-c="hand">抓手</button>
        </div>

        <h2>背景</h2>
        <div class="grid g4">
          <button class="cmd" data-c="bgwhite">白</button>
          <button class="cmd" data-c="bgcream">米黄</button>
          <button class="cmd" data-c="bggreen">黑板绿</button>
          <button class="cmd" data-c="bgblack">黑板黑</button>
          <button class="cmd" data-c="bggrid" style="grid-column:1/-1">方格 / 无</button>
        </div>

        <div id="toast" class="toast"></div>

        <script>
        (function () {
          var T = '__HUB__';
          var closed = false;

          function say(text) {
            var t = document.getElementById('toast');
            t.textContent = text;
            t.className = 'toast on';
            clearTimeout(say._t);
            say._t = setTimeout(function () { t.className = 'toast'; }, 1700);
          }

          function load() {
            fetch('/board/state?t=' + encodeURIComponent(T)).then(function (r) { return r.json(); }).then(function (j) {
              if (!j || !j.ok) throw new Error('bad');
              closed = !j.open;
              document.getElementById('closed').style.display = j.open ? 'none' : 'block';
              document.body.classList.toggle('isclosed', !j.open);
              document.getElementById('dot').className = 'dot' + (j.open ? '' : ' bad');
              document.getElementById('st').textContent = j.open
                ? '第 ' + (j.page + 1) + '/' + j.pageCount + ' 块 · ' + j.tool +
                  ' · 缩放 ' + Math.round(j.zoom * 100) + '% · ' +
                  (j.fullscreen ? '全屏' : (j.maximized ? '最大化' : '窗口'))
                : '白板未打开';
              markTool(j.tool);
            }).catch(function () {
              document.getElementById('dot').className = 'dot bad';
              document.getElementById('st').textContent = '连接中断，正在重试…';
            });
          }

          function markTool(tool) {
            var map = { '笔': 'pen', '荧光笔': 'highlighter', '整笔擦': 'eraser', '手掌擦': 'palmeraser', '抓手': 'hand' };
            document.querySelectorAll('.cmd[data-c]').forEach(function (b) {
              b.classList.toggle('on', map[tool] === b.getAttribute('data-c'));
            });
          }

          function send(button) {
            var c = button.getAttribute('data-c');
            var ask = button.getAttribute('data-ask');
            if (ask && !confirm(ask)) return;
            fetch('/board/cmd?t=' + encodeURIComponent(T) + '&c=' + encodeURIComponent(c), { method: 'POST' })
              .then(function (r) { return r.json().catch(function () { return { ok: false, error: '电脑返回异常' }; }); })
              .then(function (j) {
                if (j && j.ok) {
                  if (c === 'close') {
                    say('白板已关闭');
                    setTimeout(function () { location.href = '/hub?t=' + encodeURIComponent(T); }, 700);
                  } else {
                    setTimeout(load, 220);
                  }
                } else {
                  say((j && j.error) || '未送达');
                  load();
                }
              }).catch(function () { say('连不上电脑，请检查 Wi-Fi'); });
          }

          document.querySelectorAll('.cmd[data-c]').forEach(function (b) {
            b.addEventListener('click', function () { send(b); });
          });
          document.getElementById('back').onclick = function () {
            location.href = '/hub?t=' + encodeURIComponent(T);
          };

          load();
          setInterval(function () { if (!document.hidden) load(); }, 1000);
          window.addEventListener('pageshow', load);
        })();
        </script>
        </body>
        </html>
        """;

    // ==================== 手机当键盘 ====================

    private async Task HandlePhoneInputPage(NetworkStream ns, string target)
    {
        var token = QueryParam(target, "t");
        if (!PhoneInputHub.IsValid(token))
        {
            await SendText(ns, "text/html; charset=utf-8", PhoneInputGonePage);
            return;
        }
        await SendText(ns, "text/html; charset=utf-8", PhoneInputPage.Replace("__TOKEN__", token));
    }

    private async Task HandlePhoneInputSend(NetworkStream ns, string target, string method, byte[] body)
    {
        if (method != "POST")
        {
            await SendJson(ns, 405, "{\"ok\":false,\"error\":\"请使用 POST\"}");
            return;
        }

        var token = QueryParam(target, "t");
        var text = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("text", out var t)) text = t.GetString() ?? "";
        }
        catch { /* 非法 JSON 当作空内容 */ }

        var id = PhoneInputHub.Accept(token, text);
        if (id == 0)
        {
            await SendJson(ns, 403, "{\"ok\":false,\"error\":\"链接已失效，或没有输入内容\"}");
            return;
        }
        await SendJson(ns, 200, "{\"ok\":true,\"id\":" + id + "}");
    }

    /// <summary>手机页轮询投递结果：pending / done / failed，用于确认文字真的进了输入框。</summary>
    private async Task HandlePhoneInputResult(NetworkStream ns, string target)
    {
        _ = long.TryParse(QueryParam(target, "id"), out var id);
        var status = PhoneInputHub.Status(id);
        var bar = status.IndexOf('|');
        var state = bar >= 0 ? status[..bar] : status;
        var detail = bar >= 0 ? status[(bar + 1)..] : "";
        await SendJson(ns, 200,
            "{\"ok\":true,\"status\":\"" + state + "\",\"detail\":" +
            JsonSerializer.Serialize(detail) + "}");
    }

    private const string PhoneInputGonePage = """
        <!doctype html>
        <html lang="zh-CN"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>链接已失效</title></head>
        <body style="margin:0;padding:40px 24px;background:#0b1220;color:#eaf1fb;
                     font-family:'Microsoft YaHei UI',system-ui,sans-serif">
          <h2 style="font-size:19px">链接已失效</h2>
          <p style="color:#8ea3c2;font-size:14px;line-height:1.6">
            请在电脑上重新打开「手机输入」（工具栏手机图标，或按 Ctrl+Alt+K），再扫新的二维码。
          </p>
        </body></html>
        """;

    private const string PhoneInputPage = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover">
        <meta name="theme-color" content="#0b1220">
        <title>Nova 手机输入</title>
        <style>
        :root{--panel:#151f31;--line:#27374f;--fg:#eaf1fb;--muted:#8ea3c2;--blue:#2563eb;--bad:#fca5a5}
        *{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
        html,body{margin:0;height:100%}
        body{background:radial-gradient(900px 600px at 50% -10%,#17233a,#0b1220 60%);color:var(--fg);
             font-family:"Microsoft YaHei UI",-apple-system,"PingFang SC",system-ui,sans-serif;
             display:flex;flex-direction:column;padding:12px 12px calc(10px + env(safe-area-inset-bottom));
             height:100vh;height:100dvh}
        .hd{display:flex;align-items:center;justify-content:space-between;padding:2px 4px 10px}
        .hd b{font-size:17px}
        .dot{display:inline-block;width:8px;height:8px;border-radius:99px;background:#16a34a;
             margin-right:7px;vertical-align:middle}
        .hd button{border:1px solid var(--line);background:#111a29;color:var(--muted);border-radius:9px;
                   height:32px;padding:0 12px;font-size:12px;font-family:inherit}
        textarea{flex:1;min-height:34vh;width:100%;resize:none;border-radius:14px;border:1px solid var(--line);
                 background:var(--panel);color:var(--fg);font-size:19px;line-height:1.55;padding:14px;
                 font-family:inherit}
        textarea:focus{outline:none;border-color:#3b82f6}
        textarea::placeholder{color:#6d819f}
        .sym{display:flex;gap:6px;overflow-x:auto;padding:9px 0 2px;scrollbar-width:none}
        .sym::-webkit-scrollbar{display:none}
        .sym button{flex:0 0 auto;min-width:44px;height:40px;border-radius:10px;border:1px solid var(--line);
                    background:#111a29;color:var(--fg);font-size:17px;font-family:inherit}
        .send{width:100%;height:56px;margin-top:6px;border:0;border-radius:14px;background:var(--blue);
              color:#fff;font-size:19px;font-weight:700;font-family:inherit}
        .send:active{filter:brightness(1.18)}
        .send:disabled{opacity:.55}
        .st{min-height:20px;margin-top:8px;font-size:13px;color:var(--muted);text-align:center}
        .tip{margin:4px 0 0;font-size:12px;line-height:1.5;color:#6d819f;text-align:center}
        </style>
        </head>
        <body>
        <div class="hd">
          <b><span class="dot"></span>手机输入</b>
          <button id="clear">清空</button>
        </div>
        <textarea id="t" autofocus autocapitalize="off" autocomplete="off" spellcheck="false"
          placeholder="用手机输入法打字，然后点「发送到电脑」"></textarea>
        <div class="sym">
          <button data-s="√">√</button><button data-s="π">π</button><button data-s="∠">∠</button>
          <button data-s="△">△</button><button data-s="⊥">⊥</button><button data-s="∥">∥</button>
          <button data-s="°">°</button><button data-s="′">′</button><button data-s="″">″</button>
          <button data-s="×">×</button><button data-s="÷">÷</button><button data-s="≤">≤</button>
          <button data-s="≥">≥</button><button data-s="≈">≈</button><button data-s="≠">≠</button>
          <button data-s="∞">∞</button><button data-s="Δ">Δ</button><button data-s="θ">θ</button>
          <button data-s="α">α</button><button data-s="β">β</button>
        </div>
        <button class="send" id="send">发送到电脑</button>
        <div class="st" id="st">电脑上先点一下要填写的输入框</div>
        <p class="tip">手机与电脑需在同一 Wi-Fi。发送后文字会插入电脑光标处，本页可以一直开着。</p>
        <script>
        (function () {
          var TOKEN = '__TOKEN__';
          var ta = document.getElementById('t');
          var sendBtn = document.getElementById('send');
          var st = document.getElementById('st');
          var sent = 0;

          function say(text, cls) {
            st.textContent = text;
            st.style.color = cls === 'bad' ? 'var(--bad)' : cls === 'ok' ? '#86efac' : 'var(--muted)';
          }
          function focusEnd() {
            try { ta.focus(); ta.setSelectionRange(ta.value.length, ta.value.length); } catch (e) { }
          }
          function send() {
            var text = ta.value;
            if (!text.trim()) { say('先输入文字', 'bad'); focusEnd(); return; }
            sendBtn.disabled = true;
            say('发送中…', '');
            fetch('/type/send?t=' + encodeURIComponent(TOKEN), {
              method: 'POST',
              headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({ text: text })
            }).then(function (r) {
              return r.json().catch(function () {
                return { ok: false, error: '电脑返回异常（HTTP ' + r.status + '）' };
              });
            }).then(function (j) {
              if (!j || !j.ok) { say((j && j.error) || '发送失败', 'bad'); sendBtn.disabled = false; return; }
              waitResult(j.id);
            }).catch(function (e) {
              say('连不上电脑：' + e.message, 'bad');
              sendBtn.disabled = false;
            });
          }
          // 等电脑确认真的填进了输入框：成功才清空，失败保留文字让老师重发
          function waitResult(id) {
            var tries = 0;
            function tick() {
              fetch('/type/result?id=' + encodeURIComponent(id)).then(function (r) {
                return r.json();
              }).then(function (j) {
                if (j && j.status === 'done') {
                  sent++;
                  say('已填入电脑：' + (j.detail || '输入框') + ' ✓', 'ok');
                  ta.value = '';
                  focusEnd();
                  sendBtn.disabled = false;
                } else if (j && j.status === 'failed') {
                  say('电脑上没有可用的输入框。请先在电脑上点一下要填写的位置，再发一次（文字已保留）。', 'bad');
                  sendBtn.disabled = false;
                } else if (++tries < 12) {
                  setTimeout(tick, 200);
                } else {
                  say('已发送，但电脑暂未确认（文字已保留，可再发一次）', 'bad');
                  sendBtn.disabled = false;
                }
              }).catch(function () {
                if (++tries < 12) setTimeout(tick, 250);
                else { say('已发送，但未收到电脑确认（文字已保留）', 'bad'); sendBtn.disabled = false; }
              });
            }
            setTimeout(tick, 150);
          }

          sendBtn.addEventListener('click', send);
          ta.addEventListener('keydown', function (e) {
            if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); send(); }
          });
          document.getElementById('clear').addEventListener('click', function () {
            ta.value = ''; focusEnd();
          });
          Array.prototype.forEach.call(document.querySelectorAll('.sym button'), function (b) {
            b.addEventListener('click', function () {
              var s = b.getAttribute('data-s');
              var a = ta.selectionStart == null ? ta.value.length : ta.selectionStart;
              var z = ta.selectionEnd == null ? a : ta.selectionEnd;
              ta.value = ta.value.slice(0, a) + s + ta.value.slice(z);
              ta.selectionStart = ta.selectionEnd = a + s.length;
              focusEnd();
            });
          });
          setTimeout(focusEnd, 300);
        })();
        </script>
        </body>
        </html>
        """;

    // ==================== 响应 ====================

    private static async Task SendText(NetworkStream ns, string contentType, string body)
        => await SendBytes(ns, 200, contentType, Encoding.UTF8.GetBytes(body));

    private static async Task SendJson(NetworkStream ns, int status, string json)
        => await SendBytes(ns, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));

    private static async Task SendBytes(NetworkStream ns, int status, string contentType, byte[] body)
    {
        var reason = status switch
        {
            200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 404 => "Not Found",
            405 => "Method Not Allowed", 409 => "Conflict", 413 => "Payload Too Large",
            _ => "Internal Server Error",
        };
        var head = $"HTTP/1.1 {status} {reason}\r\n" +
                   $"Content-Type: {contentType}\r\n" +
                   $"Content-Length: {body.Length}\r\n" +
                   "Cache-Control: no-store\r\n" +
                   "Connection: close\r\n\r\n";
        await ns.WriteAsync(Encoding.ASCII.GetBytes(head));
        await ns.WriteAsync(body);
        await ns.FlushAsync();
    }

    /// <summary>
    /// 网页版拍照上传（实验）：手机浏览器直接打开 <c>GET /app</c>，不装 APK。
    /// 场次设了口令时用 <c>?t=口令</c>，或在页面上输入。
    ///
    /// 为什么要由本机服务提供这个页面：页面若放云端 <c>https</c>，再向局域网 http 发请求
    /// 会被浏览器按"混合内容"直接拦死。放在本机 http 上就没有这个问题。
    /// 拍照用 <c>&lt;input capture&gt;</c>（唤起系统相机，不要求 HTTPS），不用 getUserMedia。
    /// </summary>
    private static string WebAppPage() => """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
        <meta name="theme-color" content="#1d4ed8">
        <title>Nova 拍照上传</title>
        <style>
        :root{--bg:#f2f4f8;--card:#fff;--fg:#18202f;--muted:#6b7280;--line:#e5e8ef;--pri:#1d4ed8;--pri2:#3b82f6;--ok:#0b7a45;--bad:#b91c1c;--soft:#eef2f9}
        *{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
        html,body{margin:0;padding:0}
        html{-webkit-text-size-adjust:100%;text-size-adjust:100%}
        body{background:var(--bg);color:var(--fg);font:15px/1.55 -apple-system,BlinkMacSystemFont,"PingFang SC","Hiragino Sans GB","Microsoft YaHei",sans-serif;overscroll-behavior-y:contain}
        button{touch-action:manipulation}
        .wrap{max-width:680px;margin:0 auto;padding:10px 12px calc(20px + env(safe-area-inset-bottom))}
        .hd{display:flex;align-items:flex-start;justify-content:space-between;gap:10px;padding:6px 4px 10px}
        .hd h1{font-size:17px;margin:0;font-weight:650;letter-spacing:.2px}
        .hd .sub{font-size:12.5px;color:var(--muted);margin-top:2px}
        .card{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:13px;margin-bottom:10px;box-shadow:0 1px 2px rgba(16,24,40,.04)}
        .card h2{font-size:13.5px;margin:0 0 10px;font-weight:650;color:#334155}
        .tabs{display:flex;gap:6px;flex-wrap:wrap;margin-bottom:9px}
        .tabs button{border:1px solid var(--line);background:#fbfcfe;padding:6px 12px;border-radius:999px;font-size:13px;font-weight:600;font-family:inherit;color:#334155}
        .tabs button.on{border-color:var(--pri2);background:#eef4ff;color:var(--pri)}
        input.search{width:100%;padding:10px 12px;border:1px solid var(--line);border-radius:10px;font-size:16px;font-family:inherit;background:#fbfcfe;margin-bottom:9px}
        input.search:focus{outline:none;border-color:var(--pri2);background:#fff}
        .stu{display:grid;grid-template-columns:repeat(3,1fr);gap:7px}
        .stu button{border:1px solid var(--line);background:#fbfcfe;padding:8px 10px;border-radius:10px;font-size:13px;font-weight:600;font-family:inherit;color:#334155;overflow:hidden;display:flex;flex-direction:column;align-items:flex-start;gap:3px;text-align:left}
        .stu button .line1{display:flex;align-items:center;gap:4px;max-width:100%}
        .stu button .no{color:var(--muted);font-weight:500;font-size:12px;font-variant-numeric:tabular-nums;flex:none}
        .stu button .nm{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
        .stu button .tag{font-size:10px;font-weight:700;padding:2px 6px;border-radius:999px;white-space:nowrap;background:#f1f3f7;color:#8a93a3}
        .stu button.done{border-color:#bfe3cd;background:#f1faf5}
        .stu button.done .nm{color:var(--ok)}
        .stu button.done .tag{background:#dcf5e7;color:var(--ok)}
        .stu button.part{border-color:#f0c27a;background:#fff8eb}
        .stu button.part .tag{background:#fdecc8;color:#9a5b00}
        .sumline{font-size:12.5px;color:var(--muted);margin:-2px 0 10px;line-height:1.6}
        .sumline b{color:var(--fg)}
        .sec{display:flex;align-items:center;gap:6px;font-size:12px;font-weight:700;color:#9a5b00;margin:12px 2px 6px}
        .sec:before{content:"";width:3px;height:12px;border-radius:2px;background:#e0913a}
        .sec.done{color:var(--ok)}
        .sec.done:before{background:#2fa96f}
        .none{color:var(--muted);font-size:13px;padding:6px 2px}
        .who{display:flex;align-items:center;gap:10px;margin-bottom:4px}
        .who .nm{flex:1;min-width:0;font-size:17px;font-weight:700;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
        .who .cls{font-size:12px;color:var(--muted);font-weight:500}
        .who button{border:1px solid var(--line);background:var(--soft);color:var(--pri);border-radius:999px;padding:6px 12px;font-size:13px;font-weight:600;font-family:inherit;flex:none}
        .bar{height:5px;border-radius:999px;background:var(--soft);overflow:hidden;margin:9px 0 11px}
        .bar i{display:block;height:100%;background:var(--pri2);border-radius:999px;transition:width .2s}
        .btn{display:block;width:100%;padding:12px;border:0;border-radius:11px;background:var(--pri);color:#fff;font-size:16px;font-weight:650;font-family:inherit;margin:2px 0 10px}
        .btn:active{filter:brightness(.95)}
        .btn[disabled]{opacity:.5}
        .pg{display:flex;align-items:center;gap:10px;padding:9px 0;border-bottom:1px dashed var(--line)}
        .pg:last-child{border-bottom:0}
        .pg .t{flex:1;min-width:0}
        .pg .nm{font-size:14px;font-weight:600}
        .pg .st{font-size:12.5px;color:var(--muted);margin-top:1px}
        .pg .st.ok{color:var(--ok)}
        .pg .st.bad{color:var(--bad)}
        .pg .ops{display:flex;flex-direction:column;gap:5px;align-items:stretch;flex:none}
        .pg .ops button{border:0;border-radius:9px;background:var(--pri);color:#fff;font-size:13.5px;font-weight:600;font-family:inherit;padding:8px 13px;white-space:nowrap}
        .pg .ops button.ghost{background:var(--soft);color:var(--pri);padding:6px 13px;font-size:12.5px;font-weight:500}
        .pg .ops button:disabled{opacity:.5}
        .thumb{width:52px;height:52px;border-radius:9px;object-fit:cover;background:var(--soft);flex:none}
        .tip{display:flex;gap:8px;align-items:flex-start;background:#eef4ff;color:#1e40af;font-size:12.5px;padding:10px 12px;border-radius:10px;line-height:1.5}
        .msg{font-size:13.5px;padding:10px 12px;border-radius:10px;margin-bottom:10px}
        .msg.err{background:#fdecec;color:var(--bad)}
        .msg.ok{background:#e9f7ef;color:var(--ok)}
        .msg.info{background:#eef4ff;color:#1e40af}
        .foot{color:var(--muted);font-size:11.5px;text-align:center;padding:8px 6px;line-height:1.7;word-break:break-all}
        /* 裁剪浮层 */
        .crop{position:fixed;inset:0;background:#0b0f17;color:#e5e7eb;z-index:100;display:flex;flex-direction:column}
        .crop[hidden]{display:none}
        .crop .top{display:flex;align-items:center;justify-content:space-between;padding:12px 14px;font-size:14px}
        .crop .top button{border:0;background:transparent;color:#cbd5e1;font-size:14px;font-family:inherit;padding:6px 8px}
        .crop .stage{flex:1;position:relative;overflow:hidden}
        .crop .wrap2{position:absolute;left:50%;top:50%;transform:translate(-50%,-50%);touch-action:none}
        .crop .wrap2 img{display:block;width:100%;height:100%;user-select:none;-webkit-user-drag:none}
        .crop .wrap2 svg{position:absolute;inset:0;width:100%;height:100%;pointer-events:none}
        .crop .h{position:absolute;width:30px;height:30px;margin:-15px 0 0 -15px;border-radius:50%;background:rgba(59,130,246,.25);border:2px solid #60a5fa;box-shadow:0 0 0 4px rgba(15,23,42,.25)}
        .crop .h:after{content:"";position:absolute;inset:9px;border-radius:50%;background:#dbeafe}
        .crop .bottom{padding:12px 14px calc(14px + env(safe-area-inset-bottom));display:flex;gap:10px}
        .crop .bottom button{flex:1;border:0;border-radius:11px;padding:13px;font-size:15px;font-weight:650;font-family:inherit;background:#1e293b;color:#e2e8f0}
        .crop .bottom button.pri{background:var(--pri);color:#fff}
        .crop .hint{text-align:center;color:#94a3b8;font-size:12px;padding:0 14px 4px;line-height:1.6}
        </style>
        </head>
        <body>
        <div class="wrap" id="app"></div>
        <div id="crop" class="crop" hidden></div>
        <input id="file" type="file" accept="image/*" capture="environment" style="display:none">
        <script>
        (function(){
        "use strict";
        var qs=new URLSearchParams(location.search);
        var TOKEN_KEY="nova-photo-token";
        function storedToken(){ try{ return localStorage.getItem(TOKEN_KEY)||""; }catch(e){ return ""; } }
        function persistToken(){ try{ localStorage.setItem(TOKEN_KEY,TOKEN); }catch(e){} }
        var TOKEN=qs.get("t")||storedToken();
        var S={info:null,err:"",cls:0,stuIdx:-1,q:"",slots:{},msg:"",msgKind:"",
               mode:"",seqMode:false,stack:null,stackSeq:0};
        var fileEl=document.getElementById("file");
        var app=document.getElementById("app");
        var cropEl=document.getElementById("crop");
        var pending=0;

        function auth(extra){
          var h={};
          if(TOKEN) h.Authorization="Bearer "+TOKEN;
          if(extra) for(var k in extra) h[k]=extra[k];
          return h;
        }
        function esc(s){ return String(s==null?"":s).replace(/[&<>"']/g,function(c){
          return {"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"}[c]; }); }
        // 页行里的体积：压缩过就同时给出原图和压缩后的体积，方便老师判断是不是网络慢
        function sizeTxt(sl){
          if(!sl||!sl.size) return "";
          var now=Math.round(sl.size/1024);
          if(sl.compressed&&sl.origSize) return " · "+now+"KB（原 "+(Math.round(sl.origSize/1024/10)/100)+"MB）";
          return " · "+now+"KB";
        }
        function classes(){
          var j=S.info; if(!j) return [];
          var cs=j.classes||[];
          if(cs.length) return cs;
          return [{id:"",name:"（未分班）",students:j.roster||[]}];
        }
        function curClass(){ var cs=classes(); return cs[S.cls]||cs[0]||{id:"",name:"",students:[]}; }
        function curStu(){ var ss=curClass().students||[]; return ss[S.stuIdx]||null; }
        function stuKey(){ var st=curStu(); return st?(curClass().id+"|"+st.no+"|"+st.name):""; }
        function slot(p){ return S.slots[stuKey()+"|"+p]; }
        function setSlot(p,v){ S.slots[stuKey()+"|"+p]=v; }

        // ── 顺序拍（不选人）：一摞 = 一位考生的全部页，按顺序连拍 ──
        function seqSlot(p){ return S.stack?(S.stack.slots[p]||null):null; }
        function seqSet(p,v){ if(S.stack) S.stack.slots[p]=v; }
        function seqNext(){
          var n=needPages();
          for(var p=1;p<=n;p++){ var s=seqSlot(p); if(!s||s.status!=="done") return p; }
          return n;
        }
        function newStack(no){
          return {id:"st"+Date.now().toString(36)+Math.random().toString(36).slice(2,7),
                  no:no,label:"",slots:{}};
        }

        // ── 续拍：记住上次选的人；已拍页从电脑端取回（关页/换手机都不丢） ──
        function prefKey(){ return "nova-photo-pref-"+(S.info&&S.info.session?S.info.session:"default"); }
        function savePref(){
          try{
            var st=curStu(), c=curClass();
            localStorage.setItem(prefKey(),JSON.stringify({
              cls:c.id||"",no:st?(st.no||""):"",name:st?(st.name||""):""
            }));
          }catch(e){}
        }
        function loadPref(){
          try{ var raw=localStorage.getItem(prefKey()); return raw?JSON.parse(raw):null; }catch(e){ return null; }
        }
        function restorePref(p){
          if(!p) return;
          var cs=classes(), ci=-1;
          for(var i=0;i<cs.length;i++){ if((cs[i].id||"")===(p.cls||"")){ ci=i; break; } }
          if(ci<0) ci=0;
          S.cls=ci;
          var ss=(cs[ci]&&cs[ci].students)||[];
          for(var j=0;j<ss.length;j++){
            if(String(ss[j].no||"")===String(p.no||"")&&String(ss[j].name||"")===String(p.name||"")){ S.stuIdx=j; break; }
          }
        }
        function imgUrl(seq){ return "/paper?seq="+seq+(TOKEN?("&t="+encodeURIComponent(TOKEN)):""); }
        function loadProgress(done){
          var st=curStu();
          if(!st){ if(done) done(); return; }
          var c=curClass();
          var url="/progress?class_id="+encodeURIComponent(c.id||"")+
                  "&class_name="+encodeURIComponent(c.name||"")+
                  "&no="+encodeURIComponent(st.no||"")+"&name="+encodeURIComponent(st.name||"");
          fetch(url,{headers:auth()}).then(function(r){ return r.json().catch(function(){return null;}); }).then(function(j){
            if(j&&j.ok&&j.pages){
              var seen=[];
              for(var i=0;i<j.pages.length;i++){
                var it=j.pages[i], p=parseInt(it.page,10);
                if(!p) continue;
                var cur=slot(p);
                if(cur&&cur.status==="uploading"){ seen.push(p); continue; }
                seen.push(p);
                setSlot(p,{status:"done",seq:it.seq,size:0,url:imgUrl(it.seq),err:"",
                           quad:"",file:null,restored:true,time:it.time||""});
              }
              // 电脑端可能刚把这位学生的某页删掉了：清掉手机里遗留的「已上传」占位。
              // 否则「拍下一张」会以为都拍完了、点拍照也没反应，看起来像"传不上去"。
              var prefix=stuKey()+"|";
              Object.keys(S.slots).forEach(function(k){
                if(k.indexOf(prefix)!==0) return;
                var pp=parseInt(k.slice(prefix.length),10);
                var cur=S.slots[k];
                if(cur&&cur.status==="uploading") return;
                if(seen.indexOf(pp)<0) delete S.slots[k];
              });
              if(st){
                st.uploaded=seen.sort(function(a,b){ return a-b; });
                st.complete=st.uploaded.length>=needPages();
              }
            }
            if(done) done();
          }).catch(function(){ if(done) done(); });
        }
        // 重新拉一次场次信息（名册里带每生的已拍页）：电脑端删过卷后，返回选人页能立刻看到最新状态
        function refreshRoster(){
          fetch("/session",{headers:auth()}).then(function(r){ return r.json().catch(function(){return null;}); }).then(function(j){
            if(j&&j.ok) S.info=j;
            render();
          }).catch(function(){ render(); });
        }
        function msg(t,k){ S.msg=t||""; S.msgKind=k||"info"; render(); }

        function filtered(){
          var ss=curClass().students||[];
          var q=(S.q||"").trim();
          if(!q) return ss;
          return ss.filter(function(s){
            return String(s.no||"").indexOf(q)>=0 || String(s.name||"").indexOf(q)>=0;
          });
        }

        function needPages(){ return Math.max(1, parseInt((S.info&&S.info.pages)||1,10)); }
        function upCount(s){ return ((s&&s.uploaded)||[]).length; }
        function isComplete(s){ return upCount(s)>=needPages(); }
        function markUploaded(st,p){
          if(!st) return;
          var arr=(st.uploaded||[]).slice();
          if(arr.indexOf(p)<0) arr.push(p);
          arr.sort(function(a,b){ return a-b; });
          st.uploaded=arr;
          st.complete=arr.length>=needPages();
        }

        function gridHtml(){
          var need=needPages();
          var list=filtered();
          if(!list.length) return '<div class="none">没有匹配的学生</div>';
          var todo=[], done=[];
          list.forEach(function(s){ (isComplete(s)?done:todo).push(s); });
          function gridOf(arr){
            return '<div class="stu">'+arr.map(function(s){
              var up=upCount(s), complete=up>=need;
              var cls=complete?'done':(up>0?'part':'todo');
              var tag=complete?'✓ 已完成':(up>0?('已拍 '+up+'/'+need):'未拍');
              return '<button class="'+cls+'" onclick="__h5.pickStu('+curClass().students.indexOf(s)+')">'+
                '<span class="line1">'+(s.no?('<span class="no">'+esc(s.no)+'</span>'):'')+
                '<span class="nm">'+esc(s.name||"")+'</span></span>'+
                '<span class="tag">'+tag+'</span></button>';
            }).join("")+'</div>';
          }
          var html='';
          if(todo.length) html+='<div class="sec">未完成 · '+todo.length+' 人</div>'+gridOf(todo);
          if(done.length) html+='<div class="sec done">已完成 · '+done.length+' 人</div>'+gridOf(done);
          return html;
        }

        function chooserHtml(){
          var n=needPages(), cs=classes(), rosterN=0;
          for(var i=0;i<cs.length;i++) rosterN+=((cs[i].students||[]).length);
          var canManual=rosterN>0;
          return '<div class="card"><h2>选人方式</h2>'+
            '<div class="sumline">每生 '+n+' 页，随时可切换。</div>'+
            (canManual
              ? '<button class="btn" style="margin:10px 0 8px" onclick="__h5.chooseMode(\'manual\')">手动选人 · 不花 token</button>'
              : '<button class="btn" disabled style="margin:10px 0 8px">手动选人（本场没有名册）</button>')+
            '<button class="btn" style="margin-bottom:0" onclick="__h5.chooseMode(\'auto\')">全自动识别 · 费 token</button>'+
            '<div class="sumline" style="margin:8px 0 0">'+
            (canManual?'手动：按名单点考生，电脑直接用，不调模型。':'名册为空，只能全自动，或先在电脑补名册。')+
            '<br>全自动：连拍后电脑识别第 1 页的班级/姓名/学号，识别不准可在电脑上改。</div></div>';
        }

        function autoIntroHtml(){
          var n=needPages();
          return '<div class="card"><h2>全自动识别</h2>'+
            '<div class="sumline">一位考生连拍 '+n+' 页，拍完点「下一位」。</div>'+
            '<button class="btn" style="margin:10px 0" onclick="__h5.startStack()">开始第 1 位考生</button>'+
            '<button class="btn" style="background:var(--soft);color:var(--pri);margin-bottom:0" onclick="__h5.switchMode()">切换方式</button></div>';
        }

        function seqHtml(){
          var j=S.info, n=needPages(), stk=S.stack, labels=j.pageLabels||[];
          var done=0;
          for(var p=1;p<=n;p++){ var s0=seqSlot(p); if(s0&&s0.status==="done") done++; }
          var pct=n?Math.round(done*100/n):0;
          var rows='';
          for(var q=1;q<=n;q++){
            var sl=seqSlot(q)||{status:"idle"};
            var lbl=labels[q-1]||("第"+q+"页");
            var stTxt=sl.status==="done"?("已上传 #"+sl.seq+(sl.time?(" · "+sl.time):"")):(sl.status==="uploading"?(sl.note||("上传中"+(sl.pct?(" "+sl.pct+"%"):"…"))):(sl.status==="error"?"失败："+(sl.err||""):"未拍"));
            var stCls=sl.status==="done"?"ok":(sl.status==="error"?"bad":"");
            var thumb=sl.url?'<img class="thumb" src="'+sl.url+'">':'<div class="thumb"></div>';
            var ops='';
            if(sl.status==="uploading"){ ops='<button disabled>上传中</button>'; }
            else if(sl.status==="error"){ ops='<button onclick="__h5.seqRetry('+q+')">重试</button>'; }
            else if(sl.status==="done"){ ops='<button class="ghost" onclick="__h5.seqShoot('+q+')">重拍</button>'; }
            else{ ops='<button onclick="__h5.seqShoot('+q+')">拍照</button>'; }
            rows+='<div class="pg">'+thumb+'<div class="t"><div class="nm">'+esc(lbl)+'</div>'+
              '<div class="st '+stCls+'">'+esc(stTxt)+sizeTxt(sl)+'</div></div>'+
              '<div class="ops">'+ops+'</div></div>';
          }
          var label=stk.label||("考生 "+stk.no);
          return '<div class="card">'+
            '<div class="who"><div class="nm">'+esc(label)+'</div>'+
            '<div class="cls">第 '+stk.no+' 位 · 按顺序拍</div>'+
            '<button onclick="__h5.stopStack()">结束</button></div>'+
            '<div class="bar"><i style="width:'+pct+'%"></i></div>'+
            (done>=n
              ? '<button class="btn" onclick="__h5.nextStack()">下一位考生（第 '+(stk.no+1)+' 位）</button>'
              : '<button class="btn" onclick="__h5.seqShootNext()">拍第 '+seqNext()+' 页</button>')+
            rows+'</div>'+
            '<div class="tip"><span>💡</span><span>一位考生连拍 '+n+' 页，识别不准在电脑上点「待确认」。</span></div>';
        }

        // ── 顺序拍的姓名回填：上传时电脑往往还没识别完，隔几秒问一次，拿到后把“考生N”换成姓名 ──
        var stackPollTimer=0;
        function stopStackPoll(){ if(stackPollTimer){ clearInterval(stackPollTimer); stackPollTimer=0; } }
        function startStackPoll(){
          stopStackPoll();
          var stk=S.stack;
          if(!stk) return;
          if(stk.label&&stk.label.indexOf("考生")!==0) return;
          var tries=0;
          stackPollTimer=setInterval(function(){
            if(!S.stack||S.stack!==stk){ stopStackPoll(); return; }
            if(stk.label&&stk.label.indexOf("考生")!==0){ stopStackPoll(); return; }
            if(++tries>36){ stopStackPoll(); return; }   // 最多等 3 分钟
            fetch("/stack?stack_id="+encodeURIComponent(stk.id),{headers:auth()})
              .then(function(r){ return r.json().catch(function(){return null;}); })
              .then(function(j){
                if(!j||!j.ok||!j.name) return;
                if(j.name.indexOf("考生")===0) return;
                if(S.stack!==stk) return;
                stk.label=j.name;
                render();
                stopStackPoll();
              }).catch(function(){});
          },5000);
        }

        function render(){
          if(S.err){
            var ask=(S.err.indexOf("口令")>=0||S.err.indexOf("401")>=0);
            app.innerHTML='<div class="hd"><div><h1>Nova 拍照上传</h1><div class="sub">网页版</div></div></div>'+
              '<div class="msg err">'+esc(S.err)+'</div>'+
              (ask?'<div class="card"><h2>场次口令</h2><input id="tk" type="password" class="search" placeholder="输入场次口令">'+
                '<button class="btn" onclick="__h5.saveToken()">确定</button></div>':'')+
              '<div class="foot">'+footHtml()+'</div>';
            return;
          }
          if(!S.info){
            app.innerHTML='<div class="hd"><div><h1>Nova 拍照上传</h1></div></div><div class="card"><div class="msg info" style="margin:0">正在读取场次…</div></div>';
            return;
          }

          var j=S.info, cs=classes(), cls=curClass(), st=curStu(), n=Math.max(1,parseInt(j.pages||1,10));
          var body='';

          if(!S.mode){
            // 扫码后的第一步：选「手动确定」还是「全自动识别」
            body=chooserHtml();
          }else if(S.mode==="auto"){
            // —— 顺序拍：一位考生一摞，连拍 N 页，拍完下一位 ——
            body=S.stack?seqHtml():autoIntroHtml();
          }else if(!st){
            // —— 选人：独立一屏，选完立刻换成拍照界面（避免上下滚动）——
            var tabs = cs.length>1 ? '<div class="tabs">'+cs.map(function(c,i){
                return '<button class="'+(i===S.cls?"on":"")+'" onclick="__h5.pickClass('+i+')">'+esc(c.name)+'</button>';
              }).join("")+'</div>' : '';
            var allStu=cls.students||[];
            var doneN=allStu.filter(isComplete).length;
            var leftN=allStu.length-doneN;
            body='<div class="card"><h2>选择学生（'+esc(cls.name)+' · '+allStu.length+' 人）</h2>'+
              '<div class="sumline">已完成 <b>'+doneN+'</b> · 未完成 <b>'+leftN+'</b></div>'+
              tabs+
              '<input class="search" id="q" placeholder="搜学号或姓名" value="'+esc(S.q)+'" oninput="__h5.search(this.value)">'+
              '<div id="grid">'+gridHtml()+'</div>'+
              '<button class="btn" style="background:var(--soft);color:var(--pri);margin:10px 0 0" onclick="__h5.switchMode()">切换方式</button></div>';
          }else{
            // —— 已选学生：人 + 页 + 拍照 全在一个卡片里，一屏可见 ——
            var done=0;
            for(var p=1;p<=n;p++){ var s0=slot(p); if(s0&&s0.status==="done") done++; }
            var pct=n?Math.round(done*100/n):0;
            var rows='';
            var labels=j.pageLabels||[];
            for(var q2=1;q2<=n;q2++){
              var sl=slot(q2)||{status:"idle"};
              var lbl=labels[q2-1]||("第"+q2+"页");
              var stTxt=sl.status==="done"?("已上传 #"+sl.seq+(sl.time?(" · "+sl.time):"")):(sl.status==="uploading"?(sl.note||("上传中"+(sl.pct?(" "+sl.pct+"%"):"…"))):(sl.status==="error"?"失败："+(sl.err||""):"未拍"));
              var stCls=sl.status==="done"?"ok":(sl.status==="error"?"bad":"");
              var thumb=sl.url?'<img class="thumb" src="'+sl.url+'">':'<div class="thumb"></div>';
              var ops='';
              if(sl.status==="uploading"){ ops='<button disabled>上传中</button>'; }
              else if(sl.status==="error"){ ops='<button onclick="__h5.retry('+q2+')">重试</button>'; }
              else if(sl.status==="done"){
                ops='<button class="ghost" onclick="__h5.shoot('+q2+')">重拍</button>'+
                    '<button class="ghost" onclick="__h5.crop('+q2+')">调整</button>';
              }else{
                ops='<button onclick="__h5.shoot('+q2+')">拍照</button>';
              }
              rows+='<div class="pg">'+thumb+'<div class="t"><div class="nm">'+esc(lbl)+'</div>'+
                '<div class="st '+stCls+'">'+esc(stTxt)+sizeTxt(sl)+'</div></div>'+
                '<div class="ops">'+ops+'</div></div>';
            }
            body='<div class="card">'+
              '<div class="who"><div class="nm">'+ (st.no?('<span style="color:var(--muted);font-weight:500;font-size:14px;margin-right:6px">'+esc(st.no)+'</span>'):'') + esc(st.name||"") +'</div>'+
              '<div class="cls">'+esc(cls.name)+'</div>'+
              '<button onclick="__h5.refreshStudent()" title="电脑端删过卷时，点这里同步最新进度">刷新</button>'+
              '<button onclick="__h5.switchMode()" title="切换手动 / 全自动">方式</button>'+
              '<button onclick="__h5.back()">换人</button></div>'+
              '<div class="bar"><i style="width:'+pct+'%"></i></div>'+
              '<button class="btn" onclick="__h5.shootNext()">拍下一张（自动跳到未拍的页）</button>'+
              rows+'</div>'+
              '<div class="tip"><span>💡</span><span>试卷四边完整入镜、与纸面平行；拍歪了点「调整」拖四角。</span></div>';
          }

          app.innerHTML='<div class="hd"><div><h1>Nova 拍照上传</h1>'+
            '<div class="sub">'+esc(j.name||"")+' · 每生 '+esc(String(j.pages||1))+' 页 · '+
            (S.mode==="auto"?"全自动识别":(S.mode==="manual"?"手动选人":"选择方式"))+'</div></div></div>'+
            (S.msg?('<div class="msg '+S.msgKind+'">'+esc(S.msg)+'</div>'):"")+
            body+
            '<div class="foot">'+footHtml()+'</div>';
        }
        function footHtml(){
          var ua=navigator.userAgent||"";
          var wx=ua.indexOf("MicroMessenger")>=0;
          return '网页版 · 照片只传到本机'+
            (wx?'<br>拍照没反应时点右上角 ··· 用浏览器打开':'');
        }

        window.__h5={
          reload:function(){ load(); },
          saveToken:function(){ var el=document.getElementById("tk"); TOKEN=(el&&el.value||"").trim(); persistToken(); load(); },
          pickClass:function(i){ S.cls=i; S.stuIdx=-1; S.q=""; S.msg=""; savePref(); render(); },
          search:function(v){ S.q=v; var g=document.getElementById("grid"); if(g) g.innerHTML=gridHtml(); },
          pickStu:function(i){ S.stuIdx=i; S.msg=""; savePref(); render(); window.scrollTo(0,0); loadProgress(function(){ render(); }); },
          back:function(){ S.stuIdx=-1; S.msg=""; savePref(); render(); window.scrollTo(0,0); refreshRoster(); },
          refreshStudent:function(){
            S.msg="正在同步电脑端进度…"; S.msgKind="info"; render();
            loadProgress(function(){ S.msg="已同步电脑端的最新进度"; S.msgKind="ok"; render(); });
          },
          // —— 考生信息方式：手动选人（省 token）/ 全自动识别（省时间）——
          chooseMode:function(m){
            fetch("/mode?mode="+encodeURIComponent(m),{headers:auth()}).then(function(r){
              return r.json().catch(function(){return null;});
            }).then(function(j){
              if(!j||!j.ok){ msg((j&&j.error)||("保存失败 HTTP"),"err"); return; }
              S.mode=m; S.seqMode=(m==="auto"); S.stack=null; S.stuIdx=-1; S.msg="";
              render(); window.scrollTo(0,0);
            }).catch(function(e){ msg("网络失败，请重试："+((e&&e.message)||""),"err"); });
          },
          switchMode:function(){
            stopStackPoll();
            S.mode=""; S.seqMode=false; S.stack=null; S.stuIdx=-1; S.msg="";
            render(); window.scrollTo(0,0);
          },
          // —— 顺序拍（不选人）：一摞 = 一位考生的全部页 ——
          startStack:function(){
            S.seqMode=true; S.stackSeq=1; S.stack=newStack(1); S.msg="";
            render(); window.scrollTo(0,0);
          },
          nextStack:function(){
            stopStackPoll();
            S.stackSeq=(S.stack?S.stack.no:0)+1;
            S.stack=newStack(S.stackSeq); S.msg="";
            render(); window.scrollTo(0,0);
          },
          stopStack:function(){
            stopStackPoll();
            S.stack=null; S.msg="";
            render(); window.scrollTo(0,0);
          },
          seqShoot:function(p){
            if(!S.stack) return;
            pending=p; fileEl.value=""; fileEl.click();
          },
          seqShootNext:function(){
            if(!S.stack) return;
            window.__h5.seqShoot(seqNext());
          },
          seqRetry:function(p){
            var s=seqSlot(p);
            if(!s||!s.file){ msg("图已不在内存里，请重新拍","err"); return; }
            upload(s.file,p,s,s.quad||"");
          },
          shoot:function(p){ if(!curStu()) return; pending=p; fileEl.value=""; fileEl.click(); },
          shootNext:function(){
            if(!curStu()) return;
            var n=Math.max(1,parseInt(S.info.pages||1,10));
            for(var p=1;p<=n;p++){ var s=slot(p); if(s&&s.status==="uploading") continue; if(!s||s.status!=="done"){ window.__h5.shoot(p); return; } }
            msg("这个学生 "+n+" 页都拍完了（如果电脑端刚删过卷，请点「刷新」同步进度）","ok");
          },
          retry:function(p){
            var s=slot(p);
            if(!s||!s.file){ msg("图已不在内存里，请重新拍","err"); return; }
            upload(s.file,p,s,s.quad||"");
          },
          crop:function(p){
            var s=slot(p);
            if(!s) return;
            if(s.file){ openCrop(s,p); return; }
            // 续拍恢复的页：原图在电脑端，先取回再让老师重框（不必重拍）
            if(!s.seq){ msg("这页还没有上传记录，请重新拍","err"); return; }
            msg("正在取回已上传的原图…","info");
            fetch("/paper?seq="+s.seq,{headers:auth()}).then(function(r){
              if(!r.ok) throw new Error("HTTP "+r.status);
              return r.blob();
            }).then(function(b){
              var f=new File([b],"page"+p+".jpg",{type:b.type||"image/jpeg"});
              s.file=f; s.size=f.size; s.url=s.url||URL.createObjectURL(f);
              S.msg=""; render();
              openCrop(s,p);
            }).catch(function(e){ msg("取回原图失败："+((e&&e.message)||""),"err"); });
          }
        };

        // ── 拍照 / 上传 ─────────────────────────────────────────
        fileEl.onchange=function(){
          var f=fileEl.files&&fileEl.files[0];
          var p=pending; pending=0;
          if(!f||!p) return;
          if(S.seqMode&&S.stack){
            var sq=seqSlot(p)||{status:"idle",file:null,cid:"",seq:0,size:0,url:"",err:"",quad:""};
            seqSet(p,sq);
            upload(f,p,sq,"");
            return;
          }
          if(!curStu()) return;
          var s={status:"idle",file:null,cid:"",seq:0,size:0,url:"",err:"",quad:""};
          setSlot(p,s);
          upload(f,p,s,"");
        };

        // ── 上传：压缩 → 进度 → 自动重试 ─────────────────────────
        // 手机直出照片常常 4~8MB，先缩到长边 2000 / JPEG 0.85，弱网下快 3~5 倍；
        // 网络抖动自动重试 3 次（沿用同一个 client_id 和同一份字节，服务端按重复幂等处理）。
        function sleep(ms){ return new Promise(function(r){ setTimeout(r,ms); }); }

        function compressImage(file){
          return new Promise(function(resolve){
            try{
              if(!file||!/^image\//i.test(file.type||"image/")){ resolve(file); return; }
              if(file.size<900*1024){ resolve(file); return; }            // 小图不动
              var url=URL.createObjectURL(file), img=new Image(), settled=false;
              function done(f){
                if(settled) return;
                settled=true;
                try{ URL.revokeObjectURL(url); }catch(e){}
                resolve(f||file);
              }
              img.onload=function(){
                try{
                  var nw=img.naturalWidth||img.width||0, nh=img.naturalHeight||img.height||0;
                  if(!nw||!nh){ done(file); return; }
                  // 现代浏览器（iOS 13.4+ / Chrome 81+）对 <img> 已按 EXIF 方向显示，
                  // 这里画进 canvas 得到的也是正向像素，不会把竖拍照片转倒。
                  var k=Math.min(1, 2000/Math.max(nw,nh));
                  if(k>0.98 && file.size<2.2*1024*1024){ done(file); return; }
                  var w=Math.max(1,Math.round(nw*k)), h=Math.max(1,Math.round(nh*k));
                  var cv=document.createElement("canvas"); cv.width=w; cv.height=h;
                  var cx=cv.getContext("2d");
                  cx.fillStyle="#fff"; cx.fillRect(0,0,w,h);              // 透明 PNG 转 JPEG 不变黑
                  cx.drawImage(img,0,0,w,h);
                  if(!cv.toBlob){ done(file); return; }
                  cv.toBlob(function(b){
                    if(!b||b.size>=file.size){ done(file); return; }
                    try{ done(new File([b],"page.jpg",{type:"image/jpeg"})); }catch(e){ done(file); }
                  },"image/jpeg",0.85);
                }catch(e){ done(file); }
              };
              img.onerror=function(){ done(file); };
              setTimeout(function(){ done(file); },10000);                // 解码卡住就放弃压缩、传原图
              img.src=url;
            }catch(e){ resolve(file); }
          });
        }

        // 用 XHR 而不是 fetch：只有 XHR 能拿到上传进度
        function postIngest(fd,onPct){
          return new Promise(function(resolve,reject){
            var xhr=new XMLHttpRequest();
            xhr.open("POST","/ingest",true);
            var h=auth(); for(var k in h) xhr.setRequestHeader(k,h[k]);
            xhr.timeout=180000;
            if(onPct) xhr.upload.onprogress=function(e){ if(e.lengthComputable) onPct(e.loaded/(e.total||1)); };
            xhr.onload=function(){
              var j=null;
              try{ j=JSON.parse(xhr.responseText); }catch(e){}
              if(xhr.status>=200&&xhr.status<300&&j&&j.ok) resolve(j);
              else reject({status:xhr.status||0,body:j});
            };
            xhr.onerror=function(){ reject({status:0,body:null}); };
            xhr.ontimeout=function(){ reject({status:0,body:null}); };
            xhr.onabort=function(){ reject({status:0,body:null}); };
            xhr.send(fd);
          });
        }

        function upload(file,p,s,quad){
          var seqMode=!!(S.seqMode&&S.stack);
          var stk=seqMode?S.stack:null;
          var isNew=s.file!==file;                                  // 重拍：换图后重置体积/压缩标记
          s.file=file; s.quad=quad||"";
          s.status="uploading"; s.err=""; s.pct=0; s.note="";
          if(isNew){
            s.origSize=file.size; s.compressed=false;
            try{ if(s.url) URL.revokeObjectURL(s.url); }catch(e){}
            s.url=URL.createObjectURL(file);
          }else{
            s.url=s.url||URL.createObjectURL(file);
          }
          s.size=file.size;
          s.cid=s.cid||("w"+Date.now().toString(36)+Math.random().toString(36).slice(2,8));
          render();

          // 已经压过（重试/改框后重传）就不再压第二遍
          var prep=s.compressed?Promise.resolve(file):compressImage(file);
          prep.then(function(f){
            if(f!==file){
              s.compressed=true;
              try{ if(s.url) URL.revokeObjectURL(s.url); }catch(e){}
              s.url=URL.createObjectURL(f);
            }
            s.file=f; s.size=f.size; s.note="";
            render();

            var fd=new FormData();
            fd.append("file",f,f.name||("page"+p+".jpg"));
            fd.append("student_no",seqMode?"":((curStu()||{}).no||""));
            fd.append("student_name",seqMode?"":((curStu()||{}).name||""));
            fd.append("class_id",seqMode?"":(curClass().id||""));
            fd.append("class_name",seqMode?"":(curClass().name||""));
            fd.append("page_no",String(p));
            fd.append("client_id",s.cid);
            fd.append("stack_id",seqMode?stk.id:stuKey());
            if(quad) fd.append("quad",quad);

            var attempt=0, maxAttempts=3;
            function tryOnce(){
              attempt++;
              return postIngest(fd,function(r){
                var pct=Math.round(r*100);
                if(pct>=100||pct>=s.pct+5){ s.pct=pct; render(); }
                else s.pct=pct;
              }).then(function(j){
                s.status="done"; s.seq=j.seq; s.pct=100; s.note="";
                if(seqMode){
                  if(j.student&&stk){
                    stk.label=j.student;
                    // 只有占位名“考生N”才反推座号；真实姓名（可能含数字）不要拿来改编号
                    var mt=/^考生(\d+)$/.exec(String(j.student));
                    if(mt) stk.no=parseInt(mt[1],10);
                  }
                }
                else markUploaded(curStu(),p);
                render();
                if(seqMode) startStackPoll();   // 电脑识别完成后把“考生N”换成真实姓名
              }).catch(function(err){
                var st=(err&&err.status)||0, body=(err&&err.body)||null;
                if(st>=400&&st<500){                       // 口令/字段错误：重试没有意义
                  s.status="error"; s.err=(body&&body.error)||("HTTP "+st); s.pct=0; render(); return;
                }
                if(attempt>=maxAttempts){
                  s.status="error"; s.pct=0;
                  s.err="网络不通，已自动重试 "+maxAttempts+" 次。请确认手机与电脑在同一 WiFi（用流量或别的网络时暂时传不了）";
                  render(); return;
                }
                s.pct=0; s.note="网络不稳，重试 "+attempt+"/"+maxAttempts+"…"; render();
                return sleep(600*attempt).then(tryOnce);
              });
            }
            return tryOnce();
          }).catch(function(){
            s.status="error"; s.pct=0; s.err="图片处理失败，请重拍"; render();
          });
        }

        // ── 手动框选（四角）──────────────────────────────────────
        var C=null;   // {file,p,s,img,url,corners:[[x,y]..] 归一化}
        function openCrop(s,p){
          var url=s.url||URL.createObjectURL(s.file);
          var img=new Image();
          img.onload=function(){ C={file:s.file,p:p,s:s,img:img,url:url,
            corners:[[0.04,0.04],[0.96,0.04],[0.96,0.96],[0.04,0.96]]}; buildCrop(); };
          img.onerror=function(){ msg("图片读取失败","err"); };
          img.src=url;
        }
        function buildCrop(){
          var nw=C.img.naturalWidth||C.img.width, nh=C.img.naturalHeight||C.img.height;
          if(!nw||!nh){ msg("图片尺寸异常","err"); return; }
          var vw=window.innerWidth, vh=window.innerHeight;
          var maxW=vw-24, maxH=vh-170;
          var k=Math.min(maxW/nw, maxH/nh);
          var w=Math.round(nw*k), h=Math.round(nh*k);

          cropEl.innerHTML=
            '<div class="top"><span>调整第 '+C.p+' 页 · 拖动四角框住试卷</span>'+
              '<button onclick="__h5c.cancel()">取消</button></div>'+
            '<div class="stage"><div class="wrap2" id="cw" style="width:'+w+'px;height:'+h+'px">'+
              '<img src="'+C.url+'">'+
              '<svg viewBox="0 0 '+w+' '+h+'" preserveAspectRatio="none">'+
                '<polygon id="cpoly" points="" fill="rgba(59,130,246,.15)" stroke="#60a5fa" stroke-width="2"/>'+
              '</svg>'+
              '<div class="h" data-i="0"></div><div class="h" data-i="1"></div>'+
              '<div class="h" data-i="2"></div><div class="h" data-i="3"></div>'+
            '</div></div>'+
            '<div class="hint">框得越贴边，透视矫正越准；不确定就点「自动识别」交给电脑判断。电脑端还会用试卷印刷内容做二次对齐。</div>'+
            '<div class="bottom"><button onclick="__h5c.auto()">自动识别</button>'+
              '<button class="pri" onclick="__h5c.done()">用这个框</button></div>';
          cropEl.hidden=false;
          document.body.style.overflow="hidden";
          layoutCorners();
          bindCrop(w,h);
        }
        function layoutCorners(){
          var w=document.getElementById("cw").clientWidth, h=document.getElementById("cw").clientHeight;
          var pts=[];
          Array.prototype.forEach.call(cropEl.querySelectorAll(".h"),function(el){
            var i=+el.getAttribute("data-i"), c=C.corners[i];
            el.style.left=(c[0]*w)+"px"; el.style.top=(c[1]*h)+"px";
            pts.push((c[0]*w)+","+(c[1]*h));
          });
          var poly=document.getElementById("cpoly");
          if(poly) poly.setAttribute("points",pts.join(" "));
        }
        function bindCrop(w,h){
          var wrap=document.getElementById("cw");
          var dragging=-1;
          function pos(ev){
            var r=wrap.getBoundingClientRect();
            var x=(ev.clientX-r.left)/r.width, y=(ev.clientY-r.top)/r.height;
            return [Math.max(0,Math.min(1,x)),Math.max(0,Math.min(1,y))];
          }
          cropEl.querySelectorAll(".h").forEach(function(el){
            el.addEventListener("pointerdown",function(ev){
              ev.preventDefault(); ev.stopPropagation();
              dragging=+el.getAttribute("data-i");
              try{ el.setPointerCapture(ev.pointerId); }catch(e){}
            });
          });
          wrap.addEventListener("pointermove",function(ev){
            if(dragging<0) return;
            ev.preventDefault();
            C.corners[dragging]=pos(ev);
            layoutCorners();
          });
          function stop(){ dragging=-1; }
          wrap.addEventListener("pointerup",stop);
          wrap.addEventListener("pointercancel",stop);
        }
        window.__h5c={
          cancel:function(){ closeCrop(); },
          auto:function(){ var p=C.p,s=C.s; closeCrop(); upload(s.file,p,s,""); },
          done:function(){
            var p=C.p,s=C.s,c=C.corners;
            var quad=JSON.stringify(c.map(function(a){return [Math.round(a[0]*1e4)/1e4, Math.round(a[1]*1e4)/1e4];}));
            closeCrop();
            upload(s.file,p,s,quad);
          }
        };
        function closeCrop(){
          cropEl.hidden=true; cropEl.innerHTML=""; document.body.style.overflow=""; C=null;
        }

        // ── 加载 ────────────────────────────────────────────────
        function load(){
          S.err=""; S.info=null; render();
          fetch("/session",{headers:auth()}).then(function(r){
            return r.json().catch(function(){return null;}).then(function(j){
              if(!r.ok||!j||!j.ok){ S.err=(j&&j.error)||("HTTP "+r.status); render(); return; }
              S.info=j;
              S.mode=(j.infoMode==="auto"||j.infoMode==="manual")?j.infoMode:"";
              S.seqMode=(S.mode==="auto");
              // 续拍：恢复上次选的学生，并从电脑端取回“哪几页已经拍过”
              restorePref(loadPref());
              savePref();
              persistToken();
              render();
              if(S.mode!=="auto"&&curStu()) loadProgress(function(){ render(); });
            });
          }).catch(function(e){ S.err="网络连接失败："+(e&&e.message?e.message:""); render(); });
        }
        load();
        })();
        </script>
        </body>
        </html>
        """;

    private string InfoPage()
    {
        var s = Session;
        var active = s is null
            ? "<p style=\"color:#c0392b\">当前未开启接收：请在 Nova 小考窗口新建/选择一个场次。</p>"
            : $"<p style=\"color:#27ae60\">正在接收场次：<b>{WebUtility.HtmlEncode(s.Name)}</b>（已收 {s.Count} 份）</p>";
        return "<!doctype html><html lang=\"zh-CN\"><meta charset=\"utf-8\">" +
               "<title>Nova 小考接收端</title>" +
               "<body style=\"font-family:sans-serif;padding:24px;max-width:640px\">" +
               "<h2>Nova 小考接收端</h2>" + active +
               "<p>手机请打开 APK 扫小考窗口里的二维码连接，拍照后自动上传到本机。</p>" +
               "</body></html>";
    }

    // ==================== 解析辅助 ====================

    private static Dictionary<string, string> ParseHeaders(string[] lines)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0) break;
            var c = line.IndexOf(':');
            if (c <= 0) continue;
            d[line[..c].Trim()] = line[(c + 1)..].Trim();
        }
        return d;
    }

    private sealed class FormPart
    {
        public string Name = "";
        public string FileName = "";
        public string ContentType = "";
        public byte[] Data = [];
    }

    /// <summary>解析 multipart/form-data（APK 用标准表单格式）。</summary>
    private static List<FormPart> ParseMultipart(byte[] body, string boundary)
    {
        var parts = new List<FormPart>();
        var marker = Encoding.ASCII.GetBytes("--" + boundary);
        var idxs = FindAll(body, marker);
        for (var i = 0; i + 1 < idxs.Count; i++)
        {
            var p = idxs[i] + marker.Length;
            // 普通部件边界后紧跟 CRLF；最后一个边界后是 "--"
            if (p + 1 < body.Length && body[p] == (byte)'\r' && body[p + 1] == (byte)'\n') p += 2;
            else continue;
            var hEnd = IndexOfSeq(body, CrlfCrlf, p);
            if (hEnd < 0) continue;
            var headText = Encoding.UTF8.GetString(body, p, hEnd - p);
            var contentStart = hEnd + 4;
            var contentEnd = idxs[i + 1];
            if (contentEnd >= contentStart + 2 && body[contentEnd - 1] == (byte)'\n' && body[contentEnd - 2] == (byte)'\r')
                contentEnd -= 2;
            if (contentEnd < contentStart) contentEnd = contentStart;

            var part = new FormPart { Data = body[contentStart..contentEnd] };
            foreach (var hl in headText.Split("\r\n"))
            {
                var lower = hl.ToLowerInvariant();
                if (lower.StartsWith("content-disposition:"))
                {
                    part.Name = ExtractParam(hl, "name");
                    part.FileName = ExtractParam(hl, "filename");
                }
                else if (lower.StartsWith("content-type:"))
                {
                    part.ContentType = hl[(hl.IndexOf(':') + 1)..].Trim();
                }
            }
            parts.Add(part);
        }
        return parts;
    }

    private static readonly byte[] CrlfCrlf = "\r\n\r\n"u8.ToArray();

    private static int FindHeaderEnd(byte[] buf, int len)
    {
        var i = IndexOfSeq(buf, CrlfCrlf, 0);
        return i >= 0 && i < len ? i : -1;
    }

    private static int IndexOfSeq(byte[] haystack, byte[] needle, int from)
    {
        for (var i = from; i <= haystack.Length - needle.Length; i++)
        {
            var ok = true;
            for (var j = 0; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    private static List<int> FindAll(byte[] haystack, byte[] needle)
    {
        var list = new List<int>();
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var ok = true;
            for (var j = 0; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) { ok = false; break; }
            if (ok) { list.Add(i); i += needle.Length - 1; }
        }
        return list;
    }

    /// <summary>
    /// 从头部里取参数值。兼容两种写法：
    ///   - 带引号：key="v"（multipart 的 name / filename 通常是这种）；
    ///   - 不带引号：key=v（OkHttp 的 boundary 就是这种）。
    /// 早期只认带引号，导致 APK（OkHttp）上传时取不到 boundary，返回 400「缺少 boundary」。
    /// </summary>
    private static string ExtractParam(string header, string key)
    {
        var m = Regex.Match(header, key + "\\s*=\\s*(?:\"([^\"]*)\"|([^;\\s]+))", RegexOptions.IgnoreCase);
        if (!m.Success) return "";
        return m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
    }

    private static string ExtFromMime(string contentType, string fileName)
    {
        var ct = (contentType ?? "").ToLowerInvariant();
        if (ct.Contains("png")) return ".png";
        if (ct.Contains("webp")) return ".webp";
        if (ct.Contains("bmp")) return ".bmp";
        if (ct.Contains("jpeg") || ct.Contains("jpg")) return ".jpg";
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        return ext.Length is > 0 and <= 5 ? ext : ".jpg";
    }

    /// <summary>按文件头判断是否为 HEIF/HEIC（不依赖扩展名或 MIME，避免误伤其实是 JPEG 的上传）。</summary>
    private static bool IsHeif(byte[] data)
    {
        if (data.Length < 12) return false;
        if (data[4] != (byte)'f' || data[5] != (byte)'t' || data[6] != (byte)'y' || data[7] != (byte)'p') return false;
        var brand = Encoding.ASCII.GetString(data, 8, 4);
        return brand is "heic" or "heix" or "hevc" or "hevx" or "mif1" or "msf1";
    }

    // ==================== 网络 ====================

    /// <summary>取本机局域网 IPv4（优先私有网段），供二维码里的 base 使用。</summary>
    public static string GetLanIp()
    {
        try
        {
            var fallback = "";
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.")) continue;         // APIPA 自动地址不可用
                    if (IsPrivate(ip)) return ip;
                    if (fallback.Length == 0) fallback = ip;
                }
            }
            return fallback.Length > 0 ? fallback : "127.0.0.1";
        }
        catch { return "127.0.0.1"; }
    }

    private static bool IsPrivate(string ip)
    {
        var p = ip.Split('.');
        if (p.Length != 4) return false;
        if (p[0] == "10") return true;
        if (p[0] == "192" && p[1] == "168") return true;
        if (p[0] == "172" && int.TryParse(p[1], out var s) && s >= 16 && s <= 31) return true;
        return false;
    }

    /// <summary>
    /// 生成扫码连接 JSON（APK 按此解析）。字段只增不改，老 APK 读到多余字段会自动忽略。
    /// 契约见 docs/phone-marking-plan.zh-CN.md「扫码接口（二维码载荷）」。
    /// </summary>
    public string BuildQrPayload(SmallExamSession session) =>
        JsonSerializer.Serialize(new
        {
            v = 1,
            app = "nova-small-exam",
            @base = BaseUrl,
            port = Port,
            ingest = "/ingest",
            session = session.SessionKey,
            name = session.Name,
            token = session.Token,
            createdAt = session.CreatedAt.ToString("yyyy-MM-dd HH:mm"),
            server = Environment.MachineName,
            questions = session.Plan.AllQuestions.Count(),
            // 多页支持（P7）：每生页数 = 方案页数；页名下发给手机显示
            pages = session.Plan.PageCount,
            pageLabels = session.Plan.Pages.Select(p => p.Name).ToArray(),
        });
}

/// <summary>课堂讲评收到的一张学生解答照片（已落盘到本机临时目录）。</summary>
public sealed class ClassroomPhoto
{
    public int Seq { get; init; }
    public string Path { get; init; } = "";
    /// <summary>手机端选择的讲评方式：anonymous（默认）/ praise。</summary>
    public string Mode { get; init; } = "anonymous";
    /// <summary>表扬展示时的学生姓名（可为空）。</summary>
    public string Student { get; init; } = "";
    public DateTime ReceivedAt { get; init; }
}

/// <summary>讲题窗口收到的一张题目照片（已落盘到本机）。</summary>
public sealed class LessonPhoto
{
    public int Seq { get; init; }
    public string Path { get; init; } = "";
    public DateTime ReceivedAt { get; init; }
}
