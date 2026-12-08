using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Nova.Browser.Controls;

namespace Nova.Browser;

/// <summary>一份试卷的判分记录。</summary>
public sealed class MarkingRecord : System.ComponentModel.INotifyPropertyChanged
{
    public int Index { get; init; }
    /// <summary>抓图时页面上显示的「已阅量/任务量」原值（如 198/323），不做任何换算。</summary>
    public string PaperNo { get; init; } = "";
    /// <summary>本份的序号 = 已阅量 + 1（如 199/323）——提交后页面头部会显示这个数，回评定位用它。</summary>
    public string PaperSeq { get; init; } = "";
    /// <summary>答题卡图片指纹（图片地址长度_末30字符），兜底定位同一份卷用。</summary>
    public string PaperId { get; init; } = "";
    public int Score { get; init; }
    /// <summary>逐得分点分数（如「18(1) 4/4 · 18(2) 2/4 · …」）；模型未按格式返回时为空串。</summary>
    public string ItemsText { get; init; } = "";
    public string Reason { get; init; } = "";
    public DateTime Time { get; init; } = DateTime.Now;

    public string TimeText => Time.ToString("HH:mm:ss");

    /// <summary>本份耗时（抓图 + 大模型判分，含失败重试）；不含人工核对、提交与份间间隔。0 = 未计时。</summary>
    public int ElapsedMs { get; init; }

    public string ElapsedText => ElapsedMs <= 0 ? "" : Fmt(ElapsedMs);

    /// <summary>时长显示：不足 1 分钟用秒（一位小数），不足 1 小时用「N分N秒」，更长用「N小时N分」。</summary>
    public static string Fmt(int ms) => ms switch
    {
        < 60_000 => $"{ms / 1000.0:0.0}s",
        < 3_600_000 => $"{ms / 60_000}分{ms % 60_000 / 1000}秒",
        _ => $"{ms / 3_600_000}小时{ms % 3_600_000 / 60_000}分",
    };

    /// <summary>本份的问题：判分失败、提交失败等；空 = 正常。</summary>
    private string _error = "";
    public string Error
    {
        get => _error;
        set
        {
            if (_error == value) return;
            _error = value;
            PropertyChanged?.Invoke(this, new(nameof(Error)));
            PropertyChanged?.Invoke(this, new(nameof(SubmitText)));
            PropertyChanged?.Invoke(this, new(nameof(DetailText)));
        }
    }

    private bool _submitted;
    public bool Submitted
    {
        get => _submitted;
        set
        {
            if (_submitted == value) return;
            _submitted = value;
            PropertyChanged?.Invoke(this, new(nameof(Submitted)));
            PropertyChanged?.Invoke(this, new(nameof(SubmitText)));
        }
    }

    /// <summary>提交状态：失败 > 已提交=是 / 未提交=否（提交失败不再谎报“是”）。</summary>
    public string SubmitText => _error.Length > 0 ? "失败" : _submitted ? "是" : "否";

    /// <summary>列表最后一列显示的内容：正常显示判分依据，出问题则显示失败原因。</summary>
    public string DetailText => _error.Length > 0 ? _error : Reason;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 自动阅卷服务：对当前标签页的智学网阅卷页循环「抓答题卡图片 → 调本地大模型判分 → 填分 → 提交」。
/// - 图片优先取 img 的 data URI；是 http 链接则带 Cookie/Referer 下载；再不行则截屏裁剪兜底。
/// - 复用 Nova 设置里的 LLM 端点 / 模型 / Key。
/// - 支持「逐份确认」（判分后等用户点“提交并继续”）与「自动提交」两种模式。
/// - 判分按「评分标准」逐得分点进行，不绑定学科：理科看步骤与结果，文科按要点覆盖 / 表达 / 档次给分。
/// </summary>
public sealed class AutoMarkingService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private const string UA =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private readonly BrowserTab _tab;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _confirmGate = new(0, 1);

    public event Action<MarkingRecord>? Recorded;
    public event Action<string>? StatusChanged;
    public event Action<bool>? RunningChanged;

    /// <summary>true = 判分后自动提交；false = 逐份确认。</summary>
    public bool AutoSubmit { get; set; }
    /// <summary>最多处理份数（0 = 不限）。</summary>
    public int MaxPapers { get; set; }
    /// <summary>两份之间的间隔秒数（温和操作，降低风控）。</summary>
    public double DelaySeconds { get; set; } = 1.5;
    /// <summary>送给模型的答题卡图按长边缩放到该像素数（0 = 原图直发）。
    /// 视觉 token 数随像素数增长，缩小能成倍缩短判分耗时并降低显存占用。</summary>
    public int ImageMaxEdge { get; set; }
    /// <summary>评分标准 / 提示词（当 RubricSet 为空时作为纯文本兜底）。</summary>
    public string Rubric { get; set; } = "";
    /// <summary>结构化评分标准（有得分点时优先按它逐项下发并校验模型回分）。</summary>
    public MarkingRubric? RubricSet { get; set; }
    /// <summary>识图判分模型名（留空 = 自动探测本地识图模型）。</summary>
    public string VisionModel { get; set; } = "";
    /// <summary>本次阅卷使用的模型端点（null = 用 Nova 设置里的本地 AI 配置）。</summary>
    public LlmEndpoint? Endpoint { get; set; }
    /// <summary>最近一次失败原因（模型调用失败 / 输出无法解析），用于状态栏提示与排查。</summary>
    public string LastError { get; private set; } = "";

    public AutoMarkingService(BrowserTab tab) => _tab = tab;

    public bool IsRunning => _cts is { IsCancellationRequested: false };

    public void Start()
    {
        Stop();
        _cts = new CancellationTokenSource();
        _ = RunAsync(_cts.Token);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _confirmGate.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>逐份确认模式下：确认本份，提交并继续下一份。</summary>
    public void ConfirmContinue()
    {
        try { _confirmGate.Release(); } catch (SemaphoreFullException) { }
    }

    private sealed class Paper
    {
        public string Id = "";
        public string Key = "";
        /// <summary>抓图时页面上的「已阅量/任务量」原值，如 198/323。</summary>
        public string No = "";
        /// <summary>本份序号（已阅量 + 1），如 199/323。</summary>
        public string Seq = "";
        public string Mime = "image/png";
        public string Base64 = "";
    }

    private async Task RunAsync(CancellationToken ct)
    {
        RunningChanged?.Invoke(true);
        var done = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var sw = Stopwatch.StartNew();   // 本份耗时 = 抓图 + 判分（含重试）
                var paper = await GrabPaperAsync(ct);
                if (paper is null)
                {
                    var why = _lastProbe.Length > 0 ? "（" + _lastProbe + "）" : "";
                    StatusChanged?.Invoke($"未找到答题卡图片{why}：请确认已打开智学网阅卷页，并把答题卡滚到屏幕中间，已停止。");
                    break;
                }

                StatusChanged?.Invoke($"第 {done + 1} 份：正在调用大模型判分…");
                var scored = await GradeAsync(paper, ct);
                var elapsedMs = (int)sw.ElapsedMilliseconds;
                if (scored is null)
                {
                    // 失败也要落一条，便于事后知道卡在哪一份、为什么
                    Recorded?.Invoke(new MarkingRecord
                    {
                        Index = done + 1, PaperNo = paper.No, PaperSeq = paper.Seq, PaperId = paper.Id,
                        Error = LastError, ElapsedMs = elapsedMs,
                    });
                    StatusChanged?.Invoke($"第 {done + 1} 份：大模型未返回结果（{LastError}），已记录并停止。");
                    break;
                }

                var rec = new MarkingRecord
                {
                    Index = done + 1,
                    PaperNo = paper.No,
                    PaperSeq = paper.Seq,
                    PaperId = paper.Id,
                    Score = scored.Value.Total,
                    ItemsText = scored.Value.Items,
                    Reason = scored.Value.Reason,
                    ElapsedMs = elapsedMs,
                };
                Recorded?.Invoke(rec);

                if (!AutoSubmit)
                {
                    StatusChanged?.Invoke($"第 {done + 1} 份：建议 {scored.Value.Total} 分。核对后点「提交并继续」…");
                    // 先清掉可能多点的许可（手快连点、或上一轮 Start/Stop 残留的），
                    // 保证每一份都必须重新点确认，否则下一份会在没人核对时被自动提交。
                    while (_confirmGate.Wait(0)) { }
                    await _confirmGate.WaitAsync(ct);
                }

                var submit = await SubmitAsync(scored.Value.Total, ct);
                if (submit != "OK")
                {
                    rec.Error = "提交失败：" + submit;
                    StatusChanged?.Invoke($"第 {done + 1} 份：提交未成功（{submit}），已停止，请手动处理这一份。");
                    break;
                }
                rec.Submitted = true;
                StatusChanged?.Invoke($"第 {done + 1} 份：已提交 {scored.Value.Total} 分，等待下一份…");

                done++;
                if (MaxPapers > 0 && done >= MaxPapers)
                {
                    StatusChanged?.Invoke($"已完成设定的 {MaxPapers} 份，停止。");
                    break;
                }

                if (!await WaitNextAsync(paper.Key, paper.No, ct))
                {
                    StatusChanged?.Invoke("未检测到下一份答题卡，可能已全部批阅完，已停止。");
                    break;
                }

                if (DelaySeconds > 0) await Task.Delay(TimeSpan.FromSeconds(DelaySeconds), ct);
            }
        }
        catch (OperationCanceledException) { StatusChanged?.Invoke("已停止。"); }
        catch (Exception ex) { StatusChanged?.Invoke("出错停止：" + ex.Message); }
        finally { RunningChanged?.Invoke(false); }
    }

    // ==================== 抓图 ====================

    /// <summary>
    /// 在页面里找「答题卡」：按优先级取最大的可见候选——
    /// ① &lt;img&gt;（同域 iframe 也进去找）② &lt;canvas&gt; ③ CSS 背景图 / 跨域 iframe ④ 视口中心那块最大容器。
    /// 不依赖具体站点的 DOM：智学网改版后答题卡可能不是「高度 &gt; 1000 的 img」，
    /// 而是低分辨率图、canvas 或背景图，旧规则会直接报「找不到答题卡图片」。
    /// 返回 {ok,src,key,no,ready,rect,dpr,tag,dbg}。
    /// </summary>
    private const string ProbeJs =
        "(function(){" +
        "var vw=innerWidth,vh=innerHeight,imgN=0,maxW=0,maxH=0,cvN=0,bgN=0,ifN=0,t1=[],t2=[],t3=[];" +
        "function cs(el){try{return (el.ownerDocument&&el.ownerDocument.defaultView||window).getComputedStyle(el);}catch(e){return null;}}" +
        "function vr(el,ox,oy){var s=cs(el);if(!s)return null;if(s.display==='none'||s.visibility==='hidden'||parseFloat(s.opacity||'1')<0.05)return null;" +
        "var r=el.getBoundingClientRect();if(r.width<160||r.height<220)return null;var x=r.left+ox,y=r.top+oy;" +
        "if(x+r.width<=0||y+r.height<=0||x>=vw||y>=vh)return null;" +
        "return {x:x,y:y,w:r.width,h:r.height,cw:Math.min(x+r.width,vw)-Math.max(0,x),ch:Math.min(y+r.height,vh)-Math.max(0,y)};}" +
        "function ar(r){return Math.max(0,r.cw)*Math.max(0,r.ch);}" +
        "function best(list){var b=null;for(var i=0;i<list.length;i++){if(!b||ar(list[i].r)>ar(b.r))b=list[i];}return b;}" +
        "function scan(d,ox,oy){" +
        "var i,im=null;try{im=d.querySelectorAll('img');}catch(e){im=[];}" +
        "for(i=0;i<im.length;i++){var e=im[i];if(!e.naturalWidth||e.naturalWidth<120)continue;imgN++;" +
        "var r=vr(e,ox,oy);if(!r)continue;if(r.w>maxW){maxW=Math.round(r.w);maxH=Math.round(r.h);}" +
        "t1.push({r:r,src:e.currentSrc||e.src||'',ready:!!(e.complete&&e.naturalWidth>0),tag:'img'});}" +
        "var cv=[];try{cv=d.querySelectorAll('canvas');}catch(e){}" +
        "for(i=0;i<cv.length;i++){var c=cv[i];cvN++;var rc=vr(c,ox,oy);if(!rc)continue;t2.push({r:rc,src:'',ready:true,tag:'canvas'});}" +
        "var els=[];try{els=d.querySelectorAll('div,section,article,a,span');}catch(e){}" +
        "for(i=0;i<els.length;i++){var el=els[i];var s=cs(el);if(!s)continue;var bg=s.backgroundImage||'';" +
        "if(bg.indexOf('url(')!==0)continue;var m=bg.match(/url\\(\\s*[\"']?([^\"')]+)[\"']?\\s*\\)/);if(!m)continue;bgN++;" +
        "var rb=vr(el,ox,oy);if(!rb)continue;t3.push({r:rb,src:m[1],ready:true,tag:'bg'});}" +
        "var fr=[];try{fr=d.querySelectorAll('iframe,frame');}catch(e){}" +
        "for(i=0;i<fr.length;i++){var f=fr[i],cd=null;try{cd=f.contentDocument;}catch(e){}" +
        "if(cd){var rf=f.getBoundingClientRect();if(stack.length<12)stack.push({d:cd,ox:ox+rf.left,oy:oy+rf.top});}" +
        "else{ifN++;var ri=vr(f,ox,oy);if(ri)t3.push({r:ri,src:'',ready:true,tag:'iframe'});}}" +
        "}" +
        "var stack=[{d:document,ox:0,oy:0}];while(stack.length){var it=stack.shift();try{scan(it.d,it.ox,it.oy);}catch(e){}}" +
        "var hit=best(t1)||best(t2)||best(t3);" +
        "if(!hit){var el2=document.elementFromPoint(vw*0.5,vh*0.45),best2=null,n=0;" +
        "for(;el2&&el2!==document.body&&n<12;n++,el2=el2.parentElement){var r2=vr(el2,0,0);if(!r2)continue;" +
        "if(!best2||ar(r2)>ar(best2.r))best2={r:r2,src:'',ready:false,tag:'box'};" +
        "if(r2.w>=vw*0.5&&r2.h>=vh*0.4&&r2.w<=vw*0.99&&r2.h<=vh*0.99)break;}" +
        "hit=best2;}" +
        "var m2=document.body.innerText.match(/量[：:\\s]*(\\d+)\\s*\\/\\s*(\\d+)/);var no=m2?(m2[1]+'/'+m2[2]):'';" +
        "var dbg='imgs='+imgN+',max='+maxW+'x'+maxH+',canvas='+cvN+',bg='+bgN+',iframe='+ifN;" +
        "if(!hit)return {ok:false,no:no,dbg:dbg};" +
        "var src=hit.src||'';if(src&&src.indexOf('data:')!==0&&src.indexOf('blob:')!==0){try{src=new URL(src,location.href).href;}catch(e){}}" +
        "return {ok:true,src:src,key:(src.length>0?(src.length+'_'+src.slice(-30)):''),no:no," +
        "ready:hit.ready,rect:{x:hit.r.x,y:hit.r.y,w:hit.r.w,h:hit.r.h},dpr:(devicePixelRatio||1),tag:hit.tag,dbg:dbg};" +
        "})()";

    /// <summary>由页面「已阅量/任务量」推导本份序号（已阅量 + 1），如 198/323 → 199/323。</summary>
    private static string FormatNo(string raw)
    {
        var parts = (raw ?? "").Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var graded) || !int.TryParse(parts[1], out var total))
            return raw ?? "";
        return $"{graded + 1}/{total}";
    }

    /// <summary>最近一次找图探针的识别结果（页面里有多少图 / 最大图多大），抓不到图时显示在状态栏，便于排查。</summary>
    private string _lastProbe = "";

    private async Task<Paper?> GrabPaperAsync(CancellationToken ct)
    {
        var core = _tab.CurrentCore;
        if (core is null) return null;
        var json = await core.ExecuteScriptAsync(ProbeJs);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.GetProperty("ok").GetBoolean())
        {
            _lastProbe = root.TryGetProperty("dbg", out var dbgEl) ? dbgEl.GetString() ?? "" : "";
            Log("找不到答题卡图片：" + _lastProbe);
            return null;
        }
        var src = root.GetProperty("src").GetString() ?? "";
        var key = root.GetProperty("key").GetString() ?? "";
        var no = root.TryGetProperty("no", out var noEl) ? noEl.GetString() ?? "" : "";
        var tag = root.TryGetProperty("tag", out var tagEl) ? tagEl.GetString() ?? "" : "";
        _lastProbe = root.TryGetProperty("dbg", out var dbgOk) ? dbgOk.GetString() ?? "" : "";
        Log($"抓图：候选 {tag}，图源 {(src.Length == 0 ? "（无，改用截屏裁剪）" : src.Length + " 字符")}，已阅量 {no}，{_lastProbe}");
        var paper = new Paper { Id = key, Key = key, No = no, Seq = FormatNo(no) };

        // 1) data URI 直接解码
        if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = src.IndexOf(',');
            var header = src.Substring(5, Math.Max(0, comma - 5)); // image/png;base64
            var b64 = comma >= 0 ? src[(comma + 1)..] : "";
            var mime = header.Split(';')[0];
            if (b64.Length > 0) { paper.Mime = mime; paper.Base64 = b64; return ShrinkPaper(paper); }
        }

        // 2) http 链接：带 Cookie/Referer 下载
        if (src.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var dl = await DownloadAsync(src, ct);
            if (dl is not null) { paper.Mime = dl.Value.Mime; paper.Base64 = dl.Value.B64; return ShrinkPaper(paper); }
        }

        // 3) 兜底：截屏裁剪
        var crop = await CaptureCropAsync(core, root, ct);
        if (crop is not null) { paper.Mime = crop.Value.Mime; paper.Base64 = crop.Value.B64; return ShrinkPaper(paper); }
        return null;
    }

    /// <summary>按「送图长边」等比缩小答题卡图（0 = 原图直发）。答题卡没有透明信息，
    /// 统一转 JPEG 再发，体积与视觉 token 数都随之下降；任何异常都退回原图，不影响阅卷。</summary>
    private Paper ShrinkPaper(Paper paper)
    {
        if (ImageMaxEdge <= 0) return paper;
        try
        {
            using var ms = new MemoryStream(Convert.FromBase64String(paper.Base64));
            var frame = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var w = frame.PixelWidth;
            var h = frame.PixelHeight;
            var longEdge = Math.Max(w, h);
            if (longEdge <= ImageMaxEdge) return paper;   // 本来就够小，不折腾

            var scale = (double)ImageMaxEdge / longEdge;
            BitmapSource bmp = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
            // JPEG 不支持透明通道，先统一成 Bgr24，免得编码出错或出现黑底
            if (bmp.Format != PixelFormats.Bgr24)
                bmp = new FormatConvertedBitmap(bmp, PixelFormats.Bgr24, null, 0);
            var enc = new JpegBitmapEncoder { QualityLevel = 85 };
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var outMs = new MemoryStream();
            enc.Save(outMs);
            paper.Mime = "image/jpeg";
            paper.Base64 = Convert.ToBase64String(outMs.ToArray());
        }
        catch { /* 缩放失败就按原图发 */ }
        return paper;
    }

    private async Task<(string Mime, string B64)?> DownloadAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UA);
            req.Headers.TryAddWithoutValidation("Referer", _tab.Url);
            var cookie = await _tab.GetCookieHeaderAsync(url);
            if (cookie.Length > 0) req.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length == 0) return null;
            var mime = resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
            return (mime, Convert.ToBase64String(bytes));
        }
        catch { return null; }
    }

    private static async Task<(string Mime, string B64)?> CaptureCropAsync(
        CoreWebView2 core, JsonElement info, CancellationToken ct)
    {
        try
        {
            var r = info.GetProperty("rect");
            var dpr = info.TryGetProperty("dpr", out var d) ? d.GetDouble() : 1.0;
            var x = r.GetProperty("x").GetDouble();
            var y = r.GetProperty("y").GetDouble();
            var w = r.GetProperty("w").GetDouble();
            var h = r.GetProperty("h").GetDouble();

            using var ms = new MemoryStream();
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
            ct.ThrowIfCancellationRequested();
            ms.Position = 0;
            var frame = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var rx = Math.Max(0, (int)(x * dpr));
            var ry = Math.Max(0, (int)(y * dpr));
            var rw = Math.Min(frame.PixelWidth - rx, (int)(w * dpr));
            var rh = Math.Min(frame.PixelHeight - ry, (int)(h * dpr));
            if (rw <= 0 || rh <= 0) return null;
            var cb = new CroppedBitmap(frame, new Int32Rect(rx, ry, rw, rh));
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(cb));
            using var outMs = new MemoryStream();
            enc.Save(outMs);
            return ("image/png", Convert.ToBase64String(outMs.ToArray()));
        }
        catch { return null; }
    }

    // ==================== 判分 ====================

    private async Task<(int Total, string Items, string Reason)?> GradeAsync(
        Paper paper, CancellationToken ct)
    {
        var prompt = BuildPrompt();
        var model = (Endpoint?.Model ?? "").Trim();
        if (model.Length == 0) model = VisionModel.Trim();
        var endpointName = Endpoint is { Name.Length: > 0 } ep ? ep.Name : (Endpoint is null ? "Nova 设置" : Endpoint.BaseUrl);
        Log($"试卷 已阅量 {paper.No}（本份 {paper.Seq}，图 {paper.Id}）：送图 {paper.Base64.Length / 1024} KB(base64)，" +
            $"{(ImageMaxEdge > 0 ? $"长边≤{ImageMaxEdge}px，" : "原图，")}端点「{endpointName}」模型「{(model.Length == 0 ? "自动探测" : model)}」");
        for (var attempt = 0; ; attempt++)
        {
            var (text, err) = await LlmClient.ChatWithImageAsync(prompt, paper.Mime, paper.Base64, model, ct, Endpoint);
            if (string.IsNullOrWhiteSpace(text))
            {
                LastError = err.Length > 0 ? err : "模型返回为空";
                Log("调用失败：" + LastError);
            }
            else
            {
                Log("模型输出：" + text);
                var scored = ParseScore(text);
                if (scored is not null)
                {
                    ApplyRubric(scored, RubricSet);
                    return (scored.Total, scored.Items, scored.Reason);
                }
                LastError = "模型输出无法解析为分数：" + text;
                Log("解析失败：" + text);
            }
            if (attempt >= MaxGradeRetries) return null;
            StatusChanged?.Invoke($"本份未成功（{LastError}），正在重试 {attempt + 1}/{MaxGradeRetries}…");
            await Task.Delay(1500, ct);
        }
    }

    /// <summary>判分失败（模型无返回 / 输出无法解析）时自动重试的次数。</summary>
    private const int MaxGradeRetries = 2;

    /// <summary>排查日志：%LocalAppData%\Nova\automark.log（记录送图大小、模型输出、失败原因）。</summary>
    private static readonly string LogPath = Path.Combine(App.DataRoot, "automark.log");

    private static void Log(string msg)
    {
        try
        {
            var dir = Path.GetDirectoryName(LogPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss} {msg}\r\n");
        }
        catch { /* 日志失败不影响阅卷 */ }
    }

    /// <summary>拼判分提示词：优先按结构化得分点逐项下发；无结构化标准时退回纯文本 Rubric。</summary>
    private string BuildPrompt()
    {
        var sb = new StringBuilder();
        var set = RubricSet is { Items.Count: > 0 } s ? s : null;
        if (set is not null)
        {
            sb.AppendLine("评分标准（请严格按下列得分点逐项判分，不要遗漏、不要合并、不要新增得分点）：");
            if (set.Requirements.Trim().Length > 0) sb.AppendLine("【阅卷要求】" + set.Requirements.Trim());
            sb.AppendLine("【得分点】");
            foreach (var it in set.Items)
                sb.AppendLine($"- {it.Label}（满分 {it.Max} 分）：{it.Points}");
        }
        else if (!string.IsNullOrWhiteSpace(Rubric))
        {
            sb.AppendLine(Rubric.Trim());
        }
        sb.AppendLine();
        sb.AppendLine("请看这张答题卡图片，按上面的得分点逐项判分（各学科通用）：");
        sb.AppendLine("· 与参考答案 / 评分要点一致的给满分；要点不全但方向上对的，按该点分值酌情给分，宁可给分不要太苛。");
        sb.AppendLine("· 理科（数学 / 物理 / 化学 / 生物）：看关键步骤与最终结果，过程对结果错给步骤分，结果对过程简略适当给分。");
        sb.AppendLine("· 文科（语文 / 英语 / 政治 / 历史 / 地理）：简答、论述、材料分析按要点覆盖给分；作文、书面表达按内容 / 表达 / 结构分档给分，标准里写了档次就按档次取分。");
        sb.AppendLine("· 填空、选择、判断：只看答案是否正确（字母不分大小写），不看过程。");
        sb.AppendLine("· 看不清、写法不规范但意思明确的，按最有利于学生的合理判断给分，并在 reason 里写明。");
        sb.Append("只输出一个 JSON，不要多余文字，格式：{\"items\":[");
        if (set is not null)
        {
            var ex = set.Items.Take(2).Select(i => $"{{\"label\":\"{i.Label}\",\"score\":{i.Max},\"max\":{i.Max}}}");
            sb.Append(string.Join(",", ex));
        }
        else
        {
            sb.Append("{\"label\":\"18(1)\",\"score\":4,\"max\":4},{\"label\":\"18(2)\",\"score\":2,\"max\":4}");
        }
        sb.AppendLine("],\"total\":n,\"reason\":\"简述得分/扣分依据\"}。");
        sb.AppendLine("items 必须按上面的得分点逐个列出（label 与标准里的标签完全一致，score 为整数得分，max 为该得分点满分），total 为总分（整数）。");
        sb.Append("注意：JSON 里的引号、冒号、逗号一律用英文半角（\" : ,），不要用中文全角标点，也不要给数字或键名多余加引号。");
        return sb.ToString();
    }

    /// <summary>一次判分的结果（含逐得分点原始分，供按标准校验）。</summary>
    internal sealed class Score
    {
        public int Total;
        public string Items = "";
        public string Reason = "";
        /// <summary>模型返回的逐得分点原始分：标签 → (得分, 满分)。</summary>
        public readonly List<(string Label, double? Score, double? Max)> Raw = [];
    }

    /// <summary>按结构化标准校验模型回分：以用户填写的满分为准重排得分点文本，缺项/超满分给出提示。</summary>
    internal static void ApplyRubric(Score s, MarkingRubric? set)
    {
        if (set is not { Items.Count: > 0 }) return;
        var got = new Dictionary<string, double>();
        foreach (var (label, score, _) in s.Raw)
        {
            var key = Key(label);
            if (key.Length > 0 && score is not null && !got.ContainsKey(key)) got[key] = score.Value;
        }
        var parts = new List<string>();
        var warns = new List<string>();
        foreach (var it in set.Items)
        {
            var has = got.TryGetValue(Key(it.Label), out var sc);
            parts.Add(has ? $"{it.Label} {Fmt(sc)}/{it.Max}" : $"{it.Label} ?/{it.Max}");
            if (!has) warns.Add("漏判 " + it.Label);
            else if (sc > it.Max + 0.001) warns.Add($"{it.Label} 超满分（{Fmt(sc)}>{it.Max}）");
        }
        s.Items = string.Join(" · ", parts);
        if (warns.Count > 0)
            s.Reason = (s.Reason.Length > 0 ? s.Reason + " " : "") + "⚠ " + string.Join("；", warns);
    }

    /// <summary>标签归一（去空白/括号/分隔符、全角转半角），用于把模型回分与标准里的得分点对齐：
    /// 18(1) / 18-1 / 18.1 / 18（1） 都归一成 181，模型写法略有出入也能对上。</summary>
    private static string Key(string label)
    {
        var t = (label ?? "").Replace("（", "(").Replace("）", ")");
        return Regex.Replace(t, @"[\s\(\)\-–—．.、:：]", "");
    }

    internal static Score? ParseScore(string text)
    {
        var s = text.IndexOf('{');
        var e = text.LastIndexOf('}');
        if (s < 0 || e <= s) return null;
        var json = NormalizePunct(text[s..(e + 1)]);

        var parsed = ParseJson(json);                      // 1) 直接解析
        parsed ??= ParseJson(RepairQuotes(json));          // 2) 修一次常见的引号写错再解析
        if (parsed is not null) return parsed;

        // 3) JSON 彻底坏了：正则抠出总分（得分点拿不到就留空），能救一份是一份，不必整份重跑
        var m = Regex.Match(json, "[\"“]?(?:total|score|总分|分数)[\"”]?\\s*[:：]\\s*(-?\\d+)");
        if (!m.Success) return null;
        var r = Regex.Match(json, "[\"“]?reason[\"”]?\\s*[:：]\\s*[\"“]([^\"”]*)");
        return new Score { Total = int.Parse(m.Groups[1].Value), Reason = r.Success ? r.Groups[1].Value : "" };
    }

    /// <summary>按约定结构解析模型输出；结构不对时返回 null。</summary>
    private static Score? ParseJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var res = new Score();
            foreach (var name in new[] { "total", "score", "总分", "分数" })
            {
                if (root.TryGetProperty(name, out var v))
                {
                    if (v.ValueKind == JsonValueKind.Number) { res.Total = (int)Math.Round(v.GetDouble()); break; }
                    if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var iv)) { res.Total = iv; break; }
                }
            }
            res.Reason = root.TryGetProperty("reason", out var rv) && rv.ValueKind == JsonValueKind.String
                ? rv.GetString() ?? "" : "";
            res.Items = FormatItems(root);
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var it in items.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.Object) continue;
                    var label = it.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "" : "";
                    res.Raw.Add((label, Num(it, "score"), Num(it, "max")));
                }
            return res;
        }
        catch { return null; }
    }

    /// <summary>把模型爱写的全角标点归一成 JSON 合法字符（全角冒号是实测最常见的破坏源）。</summary>
    private static string NormalizePunct(string json) => json.Replace('：', ':').Replace('，', ',');

    /// <summary>
    /// 修复另一种实测坏法：模型把「键+值」整段包进一个字符串，如 "max：4"（引号位置错），应写作 "max":4；
    /// 归一化后被识别成 "max:4"，这里把它改回合法键值对。正常 JSON 不会被改动。
    /// </summary>
    private static string RepairQuotes(string json) =>
        Regex.Replace(json, "\"([A-Za-z_]+)\\s*:\\s*(-?\\d+(?:\\.\\d+)?)\"", "\"$1\":$2");

    /// <summary>把模型返回的逐得分点分数拼成一行可读文本：如「18(1) 4/4 · 18(2) 2/4 · …」。无 items 时返回空串。</summary>
    private static string FormatItems(JsonElement root)
    {
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return "";
        var parts = new List<string>();
        foreach (var it in items.EnumerateArray())
        {
            if (it.ValueKind != JsonValueKind.Object) continue;
            var label = it.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "" : "";
            var score = Num(it, "score");
            var max = Num(it, "max");
            if (label.Length == 0 && score is null) continue;
            var sc = Fmt(score);
            var mx = Fmt(max);
            parts.Add(mx.Length == 0 ? $"{label} {sc}".Trim() : $"{label} {sc}/{mx}");
        }
        return string.Join(" · ", parts);
    }

    private static double? Num(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), out var d)) return d;
        return null;
    }

    private static string Fmt(double? v) => v is null
        ? ""
        : Math.Abs(v.Value % 1) < 0.001 ? ((int)Math.Round(v.Value)).ToString() : v.Value.ToString("0.##");

    // ==================== 提交 / 等待 ====================

    /// <summary>填分并点提交，返回页面回执：OK / NO_INPUT（找不到分数框）/ NO_BTN（找不到提交按钮）/ NO_CORE。</summary>
    private async Task<string> SubmitAsync(int score, CancellationToken ct)
    {
        var core = _tab.CurrentCore;
        if (core is null) return "NO_CORE";
        var js =
            "(function(){var i=document.querySelector('input.topictxt_input')||document.querySelector('input.scores');" +
            "if(!i)return 'NO_INPUT';var set=Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype,'value').set;" +
            "set.call(i,'" + score + "');i.dispatchEvent(new Event('input',{bubbles:true}));" +
            "i.dispatchEvent(new Event('change',{bubbles:true}));" +
            "var b=document.querySelector('#bnt_save');if(!b)return 'NO_BTN';b.click();return 'OK';})()";
        var r = await core.ExecuteScriptAsync(js);
        ct.ThrowIfCancellationRequested();
        return (r ?? "").Trim('"');
    }

    /// <summary>轻量探针：只看最大的可见 img + 「已阅量」；没有 img 时用已阅量变化判断换卷（截屏裁剪模式）。</summary>
    private const string WaitNextJs =
        "(function(){var im=[...document.querySelectorAll('img')].filter(function(x){" +
        "if(!x.naturalWidth||x.naturalWidth<120)return false;var r=x.getBoundingClientRect();return r.height>220;}),b=null;" +
        "for(var i=0;i<im.length;i++){var r=im[i].getBoundingClientRect(),a=r.width*r.height;" +
        "if(!b||a>b.a)b={a:a,src:im[i].currentSrc||im[i].src||'',ready:!!(im[i].complete&&im[i].naturalWidth>0)};}" +
        "var m=document.body.innerText.match(/量[：:\\s]*(\\d+)\\s*\\/\\s*(\\d+)/);var no=m?(m[1]+'/'+m[2]):'';" +
        "return {ok:true,key:(b&&b.src?(b.src.length+'_'+b.src.slice(-30)):''),ready:(b?b.ready:true),no:no};})()";

    private async Task<bool> WaitNextAsync(string prevKey, string prevNo, CancellationToken ct)
    {
        var core = _tab.CurrentCore;
        if (core is null) return false;
        for (var i = 0; i < 60; i++)
        {
            await Task.Delay(400, ct);
            try
            {
                var json = await core.ExecuteScriptAsync(WaitNextJs);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.GetProperty("ok").GetBoolean()) continue;
                var ready = root.GetProperty("ready").GetBoolean();
                var key = root.TryGetProperty("key", out var k) ? k.GetString() ?? "" : "";
                var no = root.TryGetProperty("no", out var n) ? n.GetString() ?? "" : "";
                var keyChanged = key.Length > 0 && key != prevKey;
                var noChanged = no.Length > 0 && prevNo.Length > 0 && no != prevNo;
                if (ready && (keyChanged || noChanged))
                {
                    // 截屏裁剪 / canvas 模式没有图片地址可比：只能靠已阅量变化，等图重绘完再抓
                    if (!keyChanged) await Task.Delay(700, ct);
                    return true;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
        return false;
    }
}
