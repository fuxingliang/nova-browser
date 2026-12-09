using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>一次模型调用消耗的 token（端点返回 usage 时才有）。</summary>
public readonly record struct LlmUsage(int PromptTokens, int CompletionTokens, int TotalTokens);

/// <summary>
/// 本地大模型客户端（OpenAI 兼容 /v1/chat/completions）：网页整页翻译引擎。
/// 服务地址 / 模型名 / API Key 全部由 Nova 设置（本地 AI 页）配置，用户可随时更换：
/// - 显式填写模型名 → 配置地址 + 模型名直连（用户意图优先，不探测不重定向）
/// - 模型名留空 → 经 /v1/models 探测自动选（翻译专用模型优先，llama.cpp / vLLM 统一入口）
/// - API Key 非空 → 请求带 Bearer 鉴权（DPAPI 加密保存）
/// - 单条官方指令模板（腾讯混元 Hy-MT2 翻译模型：只输出译文，不加解释）
/// - 翻译缓存 %LocalAppData%\Nova\llm-translate-cache.json：同一文本只翻一次，跨标签共享，防抖写盘
/// - 每条翻译独立请求、独立回传，页面侧逐条上屏（渐进式，不等整批）
/// </summary>
public static class LlmClient
{
    /// <summary>
    /// 各服务/模型「能接受的最大 max_tokens」（键 = 服务地址|模型名）。
    /// 默认按 65536 给足；厂商报 400/422 时折半并记住，之后的请求直接从这里起步。
    /// </summary>
    private static readonly ConcurrentDictionary<string, int> TokenCeiling = new();

    /// <summary>预设下拉首项"自定义"的显示文案（本地化）。</summary>
    public static string LlmCustomLabel => Locale.Get("Str.LlmCustom");

    /// <summary>云端翻译服务预设（OpenAI 兼容接口）：设置页下拉一键填充"地址 + 模型名"，API Key 需用户自行填入。</summary>
    public sealed class LlmPreset
    {
        public string Id { get; }
        public string Name { get; }
        public string BaseUrl { get; }
        public string Model { get; }

        /// <summary>说明文字（tooltip / 界面提示用）。</summary>
        public string Note { get; set; } = "";

        public LlmPreset(string id, string name, string baseUrl, string model, string note)
        {
            Id = id; Name = name; BaseUrl = baseUrl; Model = model; Note = note;
        }

        public static readonly LlmPreset[] All =
        [
            new("local", "本地模型（llama.cpp / vLLM）", "http://127.0.0.1:8000/v1", "",
                "本机 llama.cpp 统一入口；模型名留空时自动探测翻译专用模型"),
            new("zhipu", "智谱 GLM-4-Flash（永久免费·直答快）",
                "https://open.bigmodel.cn/api/paas/v4", "glm-4-flash",
                "open.bigmodel.cn 免费注册；输入/输出均 Free，直出译文无思考开销。也可改成 glm-4.7-flash（也是免费，但属推理模型、每条先消耗数百思考 Token）"),
            new("siliconflow", "硅基流动 Hunyuan-MT（注册送 2000 万 Token）",
                "https://api.siliconflow.cn/v1", "tencent/Hunyuan-MT-7B",
                "cloud.siliconflow.cn 免费注册；Hunyuan-MT 为翻译专用模型"),
            new("gemini", "Google Gemini 2.5 Flash（免费额度大·需梯子）",
                "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.5-flash",
                "aistudio.google.com/api-keys 领取 Key；注意免费版数据可能被用于训练"),
            new("groq", "Groq Llama 3.3 70B（速度快·需梯子）",
                "https://api.groq.com/openai/v1", "llama-3.3-70b-versatile",
                "console.groq.com 一键注册；推理速度极快"),
        ];

        /// <summary>按当前地址匹配预设（忽略大小写与末尾斜杠）；不匹配返回 null → 界面显示"自定义"。</summary>
        public static LlmPreset? Match(string baseUrl)
        {
            var b = (baseUrl ?? "").Trim().TrimEnd('/').ToLowerInvariant();
            return All.FirstOrDefault(p => p.BaseUrl.TrimEnd('/').Equals(b, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>下拉框显示名（WPF 默认取 ToString）。</summary>
        public override string ToString() => Name;
    }

    /// <summary>
    /// 一轮对话：用户轮可带一张图片（识图判分），助手轮只有文本。
    /// </summary>
    public sealed class ChatTurn
    {
        /// <summary>"user" 或 "assistant"。</summary>
        public string Role { get; init; } = "user";
        public string Text { get; init; } = "";
        public string? ImageMime { get; init; }
        public string? ImageBase64 { get; init; }
    }

    /// <summary>把一轮对话转成 OpenAI 兼容的 message 对象（带图用 content 数组，纯文本用字符串）。</summary>
    private static object BuildMessage(ChatTurn turn)
    {
        if (turn.ImageBase64 is { Length: > 0 })
            return new
            {
                role = turn.Role,
                content = new object[]
                {
                    new { type = "text", text = turn.Text },
                    new { type = "image_url", image_url = new { url = $"data:{turn.ImageMime};base64,{turn.ImageBase64}" } },
                },
            };
        return new { role = turn.Role, content = turn.Text };
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    /// <summary>序列化请求体时丢掉 null 字段（thinking 只在需要时出现，避免老端点不认）。</summary>
    private static readonly JsonSerializerOptions NoNulls = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private static readonly string CachePath = Path.Combine(App.DataRoot, "llm-translate-cache.json");
    private static readonly object CacheLock = new();
    private static Dictionary<string, string>? _cache;
    private static readonly System.Threading.Timer? SaveTimer; // 防抖写盘

    static LlmClient()
    {
        SaveTimer = new System.Threading.Timer(_ => SaveCacheNow(), null, Timeout.Infinite, Timeout.Infinite);
    }

    private static Dictionary<string, string> GetCache()
    {
        lock (CacheLock)
        {
            if (_cache != null) return _cache;
            _cache = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (File.Exists(CachePath))
                {
                    var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(CachePath));
                    if (dict != null) _cache = dict;
                }
            }
            catch { /* 缓存损坏回退空 */ }
            return _cache;
        }
    }

    private static void SaveCacheNow()
    {
        try
        {
            lock (CacheLock)
            {
                if (_cache == null) return;
                var dir = Path.GetDirectoryName(CachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(CachePath, JsonSerializer.Serialize(_cache));
            }
        }
        catch { /* 写失败不影响翻译 */ }
    }

    private static void ScheduleCacheSave()
    {
        try { SaveTimer?.Change(1200, Timeout.Infinite); } catch { }
    }

    /// <summary>纯缓存查询：命中返回译文，未命中返回 null（页面首查秒出已翻过的）。</summary>
    public static string? Lookup(string text)
        => GetCache().TryGetValue(text, out var zh) ? zh : null;

    /// <summary>单条翻译（带缓存，Hy-MT2 官方单条指令模板）。命中缓存直接返回；失败返回原句。</summary>
    public static async Task<string> TranslateAsync(string text, CancellationToken ct)
        => (await CallOnceCachedAsync(text, ct)) ?? text;

    /// <summary>核心：查缓存 → 调 LLM（含一次重试与限流退避）→ 写回缓存。成功返回译文，失败返回 null。</summary>
    private static async Task<string?> CallOnceCachedAsync(string text, CancellationToken ct)
    {
        var cache = GetCache();
        if (cache.TryGetValue(text, out var cached)) return cached;

        var zh = await CallOnceResultAsync(text, ct);
        // 译文与原句相同（本身就是中文）不写缓存；失败不落缓存，允许下轮重试
        if (zh != null && zh != text)
        {
            lock (CacheLock) cache[text] = zh;
            ScheduleCacheSave();
        }
        return zh;
    }

    /// <summary>已解析的直连地址（实例 internal_url，如 http://127.0.0.1:8003/v1）；空 = 未解析。</summary>
    private static string _resolvedBase = "";
    /// <summary>已解析的模型 id。</summary>
    private static string _resolvedModel = "";
    /// <summary>解析时生效的 API Key 快照。</summary>
    private static string _resolvedKey = "";
    private static readonly object ResolveLock = new();

    /// <summary>设置变更后调用：清空端点解析缓存，下次翻译按新配置重新解析（无需重启浏览器）。</summary>
    public static void InvalidateResolution()
    {
        lock (ResolveLock)
        {
            _resolvedBase = "";
            _resolvedModel = "";
            _resolvedKey = "";
        }
    }

    /// <summary>Key 非空时挂 Bearer 鉴权（本地 llama.cpp 无需 key；需鉴权的网关/云服务填 key 即可接入）。</summary>
    private static void AttachAuth(HttpRequestMessage req, string apiKey)
    {
        if (apiKey.Length > 0)
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
    }

    /// <summary>
    /// 本机回环统一用 127.0.0.1：Windows 上 localhost 先解析成 ::1，而本地网关通常只监听 IPv4，
    /// 每次新建连接都要等约 2 秒才回退到 IPv4；整课生成的多轮串行调用会累计成「prefill 很慢」。
    /// </summary>
    private static string NormalizeLoopback(string baseUrl)
    {
        var b = (baseUrl ?? "").Trim().TrimEnd('/');
        if (b.Length == 0) return b;
        if (Uri.TryCreate(b, UriKind.Absolute, out var uri) &&
            uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            var ub = new UriBuilder(uri) { Host = "127.0.0.1" };
            return ub.Uri.ToString().TrimEnd('/');
        }
        return b;
    }

    /// <summary>获取该服务下的全部模型名（OpenAI 兼容 GET {base}/models）。失败/无数据返回空列表。</summary>
    public static async Task<List<string>> ListModelsAsync(string baseUrl, string apiKey)
    {
        var url = NormalizeLoopback(baseUrl);
        if (url.Length == 0) return [];
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url + "/models");
            AttachAuth(req, (apiKey ?? "").Trim());
            using var resp = await Http.SendAsync(req).WaitAsync(TimeSpan.FromSeconds(8));
            if (!resp.IsSuccessStatusCode) return [];
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data))
            {
                var ids = new List<string>();
                foreach (var m in data.EnumerateArray())
                    if (m.TryGetProperty("id", out var idEl) && idEl.GetString() is { Length: > 0 } id)
                        ids.Add(id);
                return ids;
            }
        }
        catch { /* 网络不可达/非兼容服务：返回空，界面提示 */ }
        return [];
    }

    /// <summary>
    /// 设置页"测试连接"：用给定地址/密钥探测 /models，返回可读结果；不改动解析缓存。
    /// </summary>
    public static async Task<(bool Ok, string Detail)> ProbeAsync(string baseUrl, string apiKey)
    {
        var url = NormalizeLoopback(baseUrl);
        if (url.Length == 0) return (false, "服务地址为空");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url + "/models");
            AttachAuth(req, (apiKey ?? "").Trim());
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead)
                .WaitAsync(TimeSpan.FromSeconds(8));
            if (!resp.IsSuccessStatusCode)
                return (false, $"连接失败：服务返回 {(int)resp.StatusCode}");
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var names = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var data))
                foreach (var m in data.EnumerateArray())
                    if (m.TryGetProperty("id", out var idEl) && idEl.GetString() is { Length: > 0 } id)
                        names.Add(id);
            return names.Count > 0
                ? (true, $"连接成功，{names.Count} 个模型：{string.Join("、", names.Take(3))}")
                : (true, "连接成功（服务未列出模型，可直接使用）");
        }
        catch (Exception ex)
        {
            return (false, "连接失败：" + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// 多模态单轮对话（OpenAI 兼容 content 数组，带一张图片）：用于本地视觉模型识图判分等场景。
    /// 端点优先用调用方传入的 endpoint（阅卷窗口里可选的云端/本地端点），为空则用 Nova 设置里的本地 AI 配置；
    /// 模型优先用调用方指定的模型名；留空则按服务地址探测一个（跳过 mock 与翻译专用模型）。
    /// Key 按服务地址取自 SecretStore。返回 (正文, 错误说明)：成功时错误为空串，失败时正文为 null。
    /// 每次调用都是全新对话（一份卷一次判断，不带前一份的上下文，避免串味）。
    /// 注意：不要把网页翻译的模型名（如 Hy-MT 系）用在这里——翻译模型不具备识图能力，网关会直接 404。
    /// </summary>
    public static async Task<(string? Text, string Error)> ChatWithImageAsync(
        string prompt, string imageMime, string imageBase64, string model, CancellationToken ct,
        LlmEndpoint? endpoint = null)
    {
        var configured = (endpoint?.BaseUrl ?? "").Trim();
        var baseUrl = NormalizeLoopback(configured.Length > 0 ? configured : AppSettings.LlmBaseUrl);
        if (baseUrl.Length == 0) baseUrl = "http://127.0.0.1:8000/v1";
        var apiKey = AppSettings.LlmKeyFor(baseUrl).Trim();

        var useModel = (model ?? "").Trim();
        if (useModel.Length == 0) useModel = DetectVisionModel(baseUrl, apiKey);
        // 显式选了端点时不借用 Nova 设置里的模型名（否则会把本地模型名发到云端，直接 404）
        if (useModel.Length == 0 && endpoint is null) useModel = AppSettings.LlmModel.Trim();
        if (useModel.Length == 0)
        {
            // 云端端点必须给模型名：探测不到就明确报错，免得发个占位名过去、换回一个看不懂的 404
            if (endpoint is not null && !IsLocalBase(baseUrl))
                return (null, $"该端点未填模型名，且 {baseUrl}/models 未列出可用模型——请在「管理模型…」里补上模型名。");
            useModel = "local";                                           // llama.cpp 单模型服务忽略 model 字段
        }

        var messages = new List<object>();
        messages.Add(BuildMessage(new ChatTurn { Role = "user", Text = prompt, ImageMime = imageMime, ImageBase64 = imageBase64 }));
        var body = new
        {
            model = useModel,
            stream = false,
            temperature = 0,
            max_tokens = 10000, // 识图模型多为带思考的推理模型，思考与正文共用此预算；给小了会出现空 content 或 JSON 被截断
            messages = messages.ToArray(),
        };
        var jsonBody = JsonSerializer.Serialize(body);
        var lastErr = "未收到模型响应";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions");
                AttachAuth(req, apiKey);
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                var resJson = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    lastErr = $"模型「{useModel}」返回 HTTP {(int)resp.StatusCode}：{Snippet(resJson)}";
                    if (attempt == 0) { await Task.Delay(400, ct); continue; }
                    return (null, lastErr);
                }
                using var doc = JsonDocument.Parse(resJson);
                if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                    choices.GetArrayLength() > 0 &&
                    choices[0].TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var content) &&
                    content.GetString() is { Length: > 0 } text)
                    return (text.Trim(), "");
                lastErr = $"模型「{useModel}」未返回 content：{Snippet(resJson)}";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                lastErr = $"调用模型「{useModel}」失败：{ex.GetBaseException().Message}";
                if (attempt == 0)
                    try { await Task.Delay(400, ct); } catch { /* 取消 */ }
            }
        }
        return (null, lastErr);
    }

    /// <summary>一张待识别的图片（MIME + 原始字节）。</summary>
    public readonly record struct ImageInput(string Mime, byte[] Bytes);

    /// <summary>
    /// 多图单轮对话：把一整页的截图一次发过去读成文字（希沃几何课件的题目全在图里）。
    /// 与 <see cref="ChatWithImageAsync"/> 的区别只是支持多张图，省调用次数。
    /// </summary>
    public static async Task<(string? Text, string Error)> ChatWithImagesAsync(
        string prompt, IReadOnlyList<ImageInput> images, string model, CancellationToken ct,
        LlmEndpoint? endpoint = null, string? system = null, int maxTokens = 8000, bool disableThinking = false)
    {
        var configured = (endpoint?.BaseUrl ?? "").Trim();
        var baseUrl = NormalizeLoopback(configured.Length > 0 ? configured : AppSettings.LlmBaseUrl);
        if (baseUrl.Length == 0) baseUrl = "http://127.0.0.1:8000/v1";
        var apiKey = AppSettings.LlmKeyFor(baseUrl).Trim();
        var useModel = (model ?? "").Trim();
        if (useModel.Length == 0 && endpoint is null) useModel = AppSettings.LlmModel.Trim();
        if (useModel.Length == 0) useModel = "local";

        var content = new List<object> { new { type = "text", text = prompt } };
        foreach (var img in images)
        {
            content.Add(new
            {
                type = "image_url",
                image_url = new { url = "data:" + img.Mime + ";base64," + Convert.ToBase64String(img.Bytes) },
            });
        }
        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(system))
            messages.Add(new { role = "system", content = system });
        messages.Add(new { role = "user", content = content.ToArray() });
        var isDeepSeek = baseUrl.Contains("deepseek", StringComparison.OrdinalIgnoreCase) ||
                         useModel.Contains("deepseek", StringComparison.OrdinalIgnoreCase);
        var effort = AppSettings.NormalizeReasoningEffort(AppSettings.LlmReasoningEffort);
        var wanted = effort switch
        {
            "none" => false,
            "low" or "high" or "max" => true,
            _ => !disableThinking,
        };
        bool? thinkingMode = isDeepSeek ? wanted : null;
        var lastErr = "未收到模型响应";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var jsonBody = JsonSerializer.Serialize(new
                {
                    model = useModel,
                    stream = false,
                    temperature = 0,
                    max_tokens = maxTokens,
                    messages = messages.ToArray(),
                    thinking = thinkingMode is null
                        ? null
                        : (thinkingMode.Value ? new { type = "enabled" } : new { type = "disabled" }),
                    reasoning_effort = thinkingMode == true && effort is "low" or "high" or "max" ? effort : null,
                }, NoNulls);
                using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions");
                AttachAuth(req, apiKey);
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                var resJson = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    lastErr = $"模型「{useModel}」返回 HTTP {(int)resp.StatusCode}：{Snippet(resJson)}";
                    if ((int)resp.StatusCode is 400 or 422 && thinkingMode is not null)
                    {
                        thinkingMode = null;
                        lastErr = $"模型「{useModel}」不接受 thinking 参数（HTTP {(int)resp.StatusCode}），已按默认模式重试";
                        continue;
                    }
                    if (attempt < 2) { await Task.Delay(400, ct); continue; }
                    return (null, lastErr);
                }
                using var doc = JsonDocument.Parse(resJson);
                if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                    choices.GetArrayLength() > 0 &&
                    choices[0].TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var reply) &&
                    reply.GetString() is { Length: > 0 } text)
                    return (text.Trim(), "");
                lastErr = $"模型「{useModel}」没有返回内容（可能不支持看图）：{Snippet(resJson)}";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                lastErr = $"调用模型「{useModel}」失败：{ex.GetBaseException().Message}";
            }
            if (attempt < 2)
                try { await Task.Delay(500, ct); } catch { /* 取消 */ }
        }
        return (null, lastErr);
    }

    /// <summary>
    /// 通用文本对话（OpenAI 兼容 /chat/completions）：整课课件、教案等纯文本生成使用。
    /// 端点为空时用 Nova 设置里的本地 AI；模型为空时优先用端点/设置记住的模型名。
    /// </summary>
    public static async Task<(string? Text, string Error)> ChatAsync(
        string prompt, string model, CancellationToken ct, LlmEndpoint? endpoint = null, string? system = null,
        int maxTokens = 65536, Action<LlmUsage>? onUsage = null, bool completeOutput = false,
        bool enableThinking = false, Action<int>? onProgress = null)
    {
        var configured = (endpoint?.BaseUrl ?? "").Trim();
        var baseUrl = NormalizeLoopback(configured.Length > 0 ? configured : AppSettings.LlmBaseUrl);
        if (baseUrl.Length == 0) baseUrl = "http://127.0.0.1:8000/v1";
        var apiKey = AppSettings.LlmKeyFor(baseUrl).Trim();

        var useModel = (model ?? "").Trim();
        if (useModel.Length == 0 && endpoint is null) useModel = AppSettings.LlmModel.Trim();
        if (useModel.Length == 0)
        {
            if (endpoint is not null && !IsLocalBase(baseUrl))
                return (null, $"该端点未填模型名——请在「管理模型…」里补上。");
            useModel = "local";
        }

        // 推理类模型的思考 token 与正文共用 max_tokens：预算被思考吃光时 content 是空的。
        // 除了加倍预算，还会在一轮「直接输出」的指令下重试一次（见下方 direct）。
        const string directRule = "直接输出最终结果，不要写思考过程、不要复述题目、不要解释，只输出要求的 JSON。";
        var systemText = system ?? "";
        #region debug-point llm-prefill
        var dbgId = Environment.GetEnvironmentVariable("NOVA_DEBUG_LOG") is { Length: > 0 } ? Guid.NewGuid().ToString("N")[..8] : "";
        var dbgSw = Stopwatch.StartNew();
        if (dbgId.Length > 0)
            DbgPrefill($"{{\"ev\":\"start\",\"id\":\"{dbgId}\",\"url\":\"{baseUrl}\",\"model\":\"{useModel}\",\"chars\":{prompt.Length},\"sysChars\":{systemText.Length},\"max\":{maxTokens},\"t\":\"{DateTime.Now:O}\"}}");
        #endregion
        List<object> Messages(bool direct)
        {
            var list = new List<object>();
            var sys = direct
                ? (systemText.Length > 0 ? systemText + "\n" + directRule : directRule)
                : systemText;
            if (sys.Length > 0) list.Add(new { role = "system", content = sys });
            list.Add(new { role = "user", content = prompt });
            return list;
        }
        // 推理类模型（deepseek-flash 等）的思考 token 与正文共用 max_tokens：
        // 预算被思考吃光时内容会是空的，且 finish_reason=length——这种情况自动加倍预算重试
        //
        // 预算策略：默认按模型上限给足（65536），不猜厂商留了多少。
        // 厂商嫌大（HTTP 400/422）就折半重试，并把「这家能接受多少」记下来，
        // 之后所有请求直接从这个值起步，不再每次都撞一遍。
        var cacheKey = baseUrl + "|" + useModel;
        var budget = Math.Max(1, maxTokens);
        var ceiling = 65536;
        if (TokenCeiling.TryGetValue(cacheKey, out var known))
        {
            budget = Math.Min(budget, known);
            ceiling = known;
        }
        var lastErr = "未收到模型响应";
        // 被截断但已有部分正文时的兜底：重试也失败的话至少把已写好的部分交回去（上层能救回 JSON）
        string? partial = null;
        var direct = false;   // 是否已经用过「直接输出、不许思考」这一轮
        var lastCompletion = 0;
        var lastReasoning = 0;
        var lastPromptTokens = 0;
        // 结构化输出（整课课件 JSON 等）默认关思考：DeepSeek V4 默认 thinking=enabled，
        // 思考与正文共用输出预算，8K 很容易被思考吃光。端点不认这个参数时下面会自动去掉。
        // 解析失败时上层会带 enableThinking:true 再试一次（质量兜底），见 WholeLessonWindow。
        //
        // DeepSeek 思考强度（官方 /guides/thinking_mode）：thinking = enabled/disabled，
        // reasoning_effort = low/high/max；默认 high。只对 DeepSeek 端点发送，避免别的厂商 400。
        var isDeepSeek = baseUrl.Contains("deepseek", StringComparison.OrdinalIgnoreCase) ||
                         useModel.Contains("deepseek", StringComparison.OrdinalIgnoreCase);
        var effort = AppSettings.NormalizeReasoningEffort(AppSettings.LlmReasoningEffort);
        var thinkingWanted = effort switch
        {
            "none" => false,
            "low" or "high" or "max" => true,
            _ => !(completeOutput && !enableThinking),
        };
        bool? thinkingMode = isDeepSeek ? thinkingWanted : null;   // null = 不发这个字段
        var streamMode = true;   // 老端点不认 stream / stream_options 时自动退回非流式

        for (var attempt = 0; attempt < 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var body = new
                {
                    model = useModel,
                    // 流式：网关/本地模型一边算一边把 token 交回来，界面能显示进度；
                    // 非流式时网关要等整份输出写完才收到第一个字节，悬浮窗会一直显示「处理 prompt…」。
                    stream = streamMode,
                    stream_options = streamMode ? new { include_usage = true } : null,
                    temperature = 0.3,
                    max_tokens = budget,
                    messages = Messages(direct).ToArray(),
                    // DeepSeek V4 系列默认开思考：提纲 / 页面这类「只要 JSON」的调用必须关掉，
                    // 否则思考会把 8K 输出预算吃光，正文为空、finish_reason=length。
                    thinking = thinkingMode is null
                        ? null
                        : (thinkingMode.Value ? new { type = "enabled" } : new { type = "disabled" }),
                    reasoning_effort = thinkingMode == true && effort is "low" or "high" or "max" ? effort : null,
                };
                var jsonBody = JsonSerializer.Serialize(body, NoNulls);

                using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions");
                AttachAuth(req, apiKey);
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var resJson = await resp.Content.ReadAsStringAsync(ct);
                    lastErr = $"模型「{useModel}」返回 HTTP {(int)resp.StatusCode}：{Snippet(resJson)}";
                    // 有端点不认 thinking 参数（老版本 / 代理）：去掉再来一次，不要因此折预算
                    if ((int)resp.StatusCode is 400 or 422 && thinkingMode is not null && attempt < 3)
                    {
                        thinkingMode = null;
                        lastErr = $"模型「{useModel}」不接受 thinking 参数（HTTP {(int)resp.StatusCode}），已按默认模式重试";
                        continue;
                    }
                    // 有的厂商把 max_tokens 限得低（常见 8K），给大了会直接 400：折半重试并记住上限
                    if ((int)resp.StatusCode is 400 or 422 && streamMode && attempt < 3)
                    {
                        streamMode = false;
                        lastErr = $"模型「{useModel}」不支持流式（HTTP {(int)resp.StatusCode}），已改为非流式重试";
                        continue;
                    }
                    if ((int)resp.StatusCode is 400 or 422 && budget > 2048 && attempt < 3)
                    {
                        var sent = budget;
                        budget = Math.Max(budget / 2, 2048);
                        ceiling = budget;
                        TokenCeiling[cacheKey] = budget;
                        lastErr = $"模型「{useModel}」不接受 max_tokens={sent}（HTTP {(int)resp.StatusCode}），已降到 {budget} 重试";
                        continue;
                    }
                    if (attempt < 3)
                    {
                        var wait = (int)resp.StatusCode == 429 ? 4000 * (attempt + 1) : 500;
                        await Task.Delay(wait, ct);
                        continue;
                    }
                    return (partial?.Trim(), lastErr);
                }
                var reply = await ReadChatResponseAsync(resp, ct, onProgress);
                lastPromptTokens = reply.PromptTokens;
                lastCompletion = reply.CompletionTokens;
                lastReasoning = reply.ReasoningTokens;
                if (onUsage is not null && (reply.PromptTokens > 0 || reply.CompletionTokens > 0))
                    onUsage(new LlmUsage(reply.PromptTokens, reply.CompletionTokens,
                        reply.PromptTokens + reply.CompletionTokens));
                if (reply.Text.Length > 0)
                {
                    if (reply.FinishReason == "length")
                    {
                        // 需要完整输出（整课课件这类 JSON）时，截断的结果不能直接交差：
                        // 先留作兜底，再加大预算重写一遍
                        partial ??= reply.Text;
                        // 本次只用了 lastCompletion 就停了（< budget），说明是厂商在偷偷限流，
                        // 再往上要也没用，直接用这份截断结果（上层能逐页补写）
                        var capped = lastCompletion > 0 && lastCompletion < budget;
                        if (completeOutput && !capped && budget < ceiling && attempt < 3)
                        {
                            var before = budget;
                            budget = Math.Min(budget * 2, ceiling);
                            lastErr = $"输出写到一半就被截断（上限 {before}），已加大到 {budget} 重写";
                            continue;
                        }
                    }
                    TokenCeiling.AddOrUpdate(cacheKey, budget, (_, old) => Math.Max(old, budget));
                    #region debug-point llm-prefill
                    if (dbgId.Length > 0)
                        DbgPrefill($"{{\"ev\":\"ok\",\"id\":\"{dbgId}\",\"attempt\":{attempt},\"totalMs\":{dbgSw.Elapsed.TotalMilliseconds:F0},\"ttftMs\":{reply.FirstTokenMs},\"promptTokens\":{lastPromptTokens},\"completionTokens\":{lastCompletion},\"outChars\":{reply.Text.Length}}}");
                    #endregion
                    return (reply.Text.Trim(), "");
                }
                // 推理类模型（deepseek-flash 等）思考 token 与正文共用 max_tokens：
                // 预算被思考吃光时 content 是空的、finish_reason=length——先加大预算，
                // 预算已经顶到这家上限时，再要求它「直接输出、不许写思考」重试一轮。
                // 用了不到我们给的预算就停了 → 厂商在偷偷限流，再加预算没用，直接换「直接输出」重试
                var providerCapped = lastCompletion > 0 && lastCompletion < budget;
                if (reply.FinishReason == "length" && !providerCapped && budget < ceiling && attempt < 3)
                {
                    var before = budget;
                    budget = Math.Min(budget * 2, ceiling);
                    lastErr = $"模型「{useModel}」把 {before} tokens 全用在思考上了（没有正文），已加大到 {budget} 重试";
                    continue;
                }
                if (reply.FinishReason == "length" && !direct && attempt < 3)
                {
                    if (providerCapped) ceiling = Math.Min(ceiling, lastCompletion);
                    direct = true;
                    lastErr = "模型的思考占满了输出预算（没有正文），已要求它直接输出结果重试";
                    continue;
                }
                LogLlmFailure(useModel, budget, lastCompletion, lastReasoning, reply.Raw);
                lastErr = "模型「" + useModel + "」没有返回正文" +
                          (lastReasoning > 0
                              ? $"：思考用了 {lastReasoning} tokens（本次输出 {lastCompletion}/{budget}）"
                              : $"（finish_reason={reply.FinishReason}，本次输出 {lastCompletion}/{budget}）") +
                          "。这多半是这个模型单次输出上限较小、被思考吃光了；请在「管理模型」里换一个直答模型（如 deepseek-chat / glm-4-flash）。原始响应已记录到 logs。";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                lastErr = $"调用模型「{useModel}」失败：{ex.GetBaseException().Message}";
            }
            if (attempt < 3)
                try { await Task.Delay(500, ct); } catch { /* 取消 */ }
        }
        // 重试都失败时，把截断前已写好的正文交回去（上层能救回 JSON、逐页补写）
        #region debug-point llm-prefill
        if (dbgId.Length > 0)
        {
            var safeErr = lastErr.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
            DbgPrefill($"{{\"ev\":\"fail\",\"id\":\"{dbgId}\",\"totalMs\":{dbgSw.Elapsed.TotalMilliseconds:F0},\"promptTokens\":{lastPromptTokens},\"completionTokens\":{lastCompletion},\"err\":\"{safeErr}\"}}");
        }
        #endregion
        return (partial?.Trim(), lastErr);
    }

    /// <summary>一次对话响应的统一结果（非流式 JSON 与 SSE 流式解析后形状一致）。</summary>
    private readonly record struct ChatReply(
        string Text, string FinishReason, int PromptTokens, int CompletionTokens,
        int ReasoningTokens, string Raw, int FirstTokenMs);

    /// <summary>
    /// 读取 /chat/completions 响应：SSE（stream=true）逐块拼接，非流式 JSON 一次性解析。
    /// onProgress 收到已累计的字符数（渲染进度用，内部按 200 字符节流）。
    /// </summary>
    private static async Task<ChatReply> ReadChatResponseAsync(
        HttpResponseMessage resp, CancellationToken ct, Action<int>? onProgress)
    {
        var media = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (media.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
        {
            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await ReadSseAsync(reader, ct, onProgress);
        }
        var json = await resp.Content.ReadAsStringAsync(ct);
        return ParseChatJson(json);
    }

    private static async Task<ChatReply> ReadSseAsync(
        TextReader reader, CancellationToken ct, Action<int>? onProgress)
    {
        var sb = new StringBuilder();
        var sw = Stopwatch.StartNew();
        var firstMs = 0;
        var reported = 0;
        string finish = "", raw = "";
        var promptTokens = 0;
        var completionTokens = 0;
        var reasoningTokens = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(ct);
            if (line is null) break;
            if (line.Length == 0 || !line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") break;
            raw = data;
            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    if (usage.TryGetProperty("prompt_tokens", out var pe) && pe.TryGetInt32(out var pv)) promptTokens = pv;
                    if (usage.TryGetProperty("completion_tokens", out var ce) && ce.TryGetInt32(out var cv)) completionTokens = cv;
                    if (usage.TryGetProperty("completion_tokens_details", out var cdet) &&
                        cdet.TryGetProperty("reasoning_tokens", out var rt) && rt.TryGetInt32(out var rv))
                        reasoningTokens = rv;
                }
                if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
                    choices.GetArrayLength() == 0) continue;
                var choice = choices[0];
                if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                    finish = fr.GetString() ?? finish;
                if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object &&
                    delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String &&
                    content.GetString() is { Length: > 0 } piece)
                {
                    if (firstMs == 0) firstMs = (int)sw.Elapsed.TotalMilliseconds;
                    sb.Append(piece);
                    if (onProgress is not null && sb.Length - reported >= 200)
                    {
                        reported = sb.Length;
                        onProgress(sb.Length);
                    }
                }
            }
            catch { /* 单个事件解析失败不影响整段 */ }
        }
        if (onProgress is not null && sb.Length > reported) onProgress(sb.Length);
        return new ChatReply(sb.ToString(), finish, promptTokens, completionTokens, reasoningTokens, raw, firstMs);
    }

    /// <summary>非流式 JSON 响应解析（老端点不支持 stream 时走这里）。</summary>
    private static ChatReply ParseChatJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var promptTokens = 0;
            var completionTokens = 0;
            var reasoningTokens = 0;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out var pe) && pe.TryGetInt32(out var pv)) promptTokens = pv;
                if (usage.TryGetProperty("completion_tokens", out var ce) && ce.TryGetInt32(out var cv)) completionTokens = cv;
                if (usage.TryGetProperty("completion_tokens_details", out var cdet) &&
                    cdet.TryGetProperty("reasoning_tokens", out var rt) && rt.TryGetInt32(out var rv))
                    reasoningTokens = rv;
            }
            var text = "";
            var finish = "";
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var choice = choices[0];
                if (choice.TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                    text = content.GetString() ?? "";
                if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                    finish = fr.GetString() ?? "";
            }
            return new ChatReply(text, finish, promptTokens, completionTokens, reasoningTokens, json, 0);
        }
        catch
        {
            return new ChatReply("", "", 0, 0, 0, json, 0);
        }
    }

    /// <summary>
    /// 探测一个具备识图能力的模型名：读 {base}/models，跳过 mock 实例与翻译专用模型（Hy-MT / translate），
    /// 名字含 vl / vision 的优先（真正的视觉模型）。探测失败返回空串。
    /// </summary>
    public static string DetectVisionModel(string baseUrl, string apiKey)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, NormalizeLoopback(baseUrl) + "/models");
            AttachAuth(req, apiKey);
            using var resp = Http.SendAsync(req).WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode) return "";
            var json = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data)) return "";
            string? firstReal = null;
            foreach (var m in data.EnumerateArray())
            {
                var id = m.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                if (string.IsNullOrEmpty(id)) continue;
                var internalUrl = m.TryGetProperty("internal_url", out var iuEl) ? iuEl.GetString() ?? "" : "";
                if (internalUrl.StartsWith("mock", StringComparison.OrdinalIgnoreCase)) continue;
                if (id.Contains("mock", StringComparison.OrdinalIgnoreCase)) continue;
                if (id.Contains("hy-mt", StringComparison.OrdinalIgnoreCase) ||
                    id.Contains("translate", StringComparison.OrdinalIgnoreCase)) continue; // 翻译模型不能识图
                firstReal ??= id;
                if (id.Contains("vl", StringComparison.OrdinalIgnoreCase) ||
                    id.Contains("vision", StringComparison.OrdinalIgnoreCase))
                    return id;
            }
            return firstReal ?? "";
        }
        catch { return ""; }
    }

    /// <summary>错误响应正文截断（拼进状态栏提示用）。</summary>
    private static string Snippet(string s)
    {
        var t = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return t.Length <= 300 ? t : t[..300];
    }

    /// <summary>模型返回空正文时把原始响应落盘：能看出是思考吃光预算、被网关改写，还是参数不被支持。</summary>
    private static void LogLlmFailure(string model, int budget, int completion, int reasoning, string resJson)
    {
        try
        {
            var dir = Path.Combine(App.DataRoot, "logs");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"llm-empty-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            var head = $"{{\"model\":\"{model}\",\"max_tokens\":{budget},\"completion\":{completion}," +
                       $"\"reasoning\":{reasoning},\"response\":";
            var body = (resJson ?? "").Length > 200_000 ? resJson![..200_000] : resJson ?? "";
            File.WriteAllText(path, head + body + "}", new UTF8Encoding(false));
        }
        catch { /* 记录失败不影响主流程 */ }
    }

    /// <summary>
    /// 解析翻译端点：
    /// - 用户显式填写模型名 → 配置地址 + 模型名直连（用户意图优先，不探测、不重定向）；
    /// - 模型名留空 → 经“发现地址”（网关 /v1/models）探测运行中的实例，
    ///   选择翻译专用模型（Hy-MT / translate）优先，然后直连实例内部端口（internal_url）——
    ///   绕开网关，避免网关注入 Trae/助手模板导致 content 为空、结果落进 reasoning 字段。
    /// </summary>
    private static void EnsureResolved()
    {
        if (_resolvedBase.Length > 0) return;
        lock (ResolveLock)
        {
            if (_resolvedBase.Length > 0) return;
            var baseUrl = NormalizeLoopback(AppSettings.LlmBaseUrl);
            if (baseUrl.Length == 0) baseUrl = "http://127.0.0.1:8000/v1";
            var wantModel = AppSettings.LlmModel.Trim();
            // Key 按服务地址独立保存：取当前地址对应的密钥（各厂商互不串扰）
            var apiKey = AppSettings.LlmKeyFor(baseUrl).Trim();

            // 显式指定模型：按配置直连（配置地址指向网关时走网关统一入口），换模型/换地址保存后立即生效
            if (wantModel.Length > 0)
            {
                _resolvedBase = baseUrl;
                _resolvedModel = wantModel;
                _resolvedKey = apiKey;
                return;
            }

            // 模型名留空：探测 /models 自动选（翻译专用优先）
            try
            {
                using var probe = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models");
                AttachAuth(probe, apiKey);
                using var resp = Http.SendAsync(probe).GetAwaiter().GetResult();
                if (resp.IsSuccessStatusCode)
                {
                    var json = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("data", out var data))
                    {
                        string? firstReal = null;
                        foreach (var m in data.EnumerateArray())
                        {
                            var id = m.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                            if (string.IsNullOrEmpty(id)) continue;
                            var internalUrl = m.TryGetProperty("internal_url", out var iuEl) ? iuEl.GetString() : "";
                            if (string.IsNullOrEmpty(internalUrl) ||
                                internalUrl.StartsWith("mock", StringComparison.OrdinalIgnoreCase)) continue; // mock 实例不可用
                            firstReal ??= id;
                            if (id.Contains("hy-mt", StringComparison.OrdinalIgnoreCase) ||
                                id.Contains("translate", StringComparison.OrdinalIgnoreCase))
                            {
                                _resolvedBase = internalUrl.TrimEnd('/');
                                _resolvedModel = id;
                                _resolvedKey = apiKey;
                                return;
                            }
                        }
                        // 无翻译专用：用第一个真实实例
                        if (firstReal != null)
                        {
                            foreach (var m in data.EnumerateArray())
                            {
                                var id = m.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                                var internalUrl = m.TryGetProperty("internal_url", out var iuEl) ? iuEl.GetString() : "";
                                if (id == firstReal && !string.IsNullOrEmpty(internalUrl) &&
                                    !internalUrl.StartsWith("mock", StringComparison.OrdinalIgnoreCase))
                                {
                                    _resolvedBase = internalUrl.TrimEnd('/');
                                    _resolvedModel = id;
                                    _resolvedKey = apiKey;
                                    return;
                                }
                            }
                        }
                    }
                }
            }
            catch { /* 探测失败走用户配置 */ }
            // 回退：用户配置地址 + 占位模型名（llama.cpp 单模型服务忽略 model 字段）
            _resolvedBase = baseUrl;
            _resolvedModel = "local";
            _resolvedKey = apiKey;
        }
    }

    /// <summary>单次调用（含一次重试 + 短退避）。成功返回译文；失败（超时/断连/限流）返回 null。</summary>
    private static async Task<string?> CallOnceResultAsync(string text, CancellationToken ct)
    {
        EnsureResolved();
        // 推理模型（GLM-4.7-Flash / R1 系等）先花大量思考 Token，固定 4096 会被思考耗尽导致 content 为空；
        // 按输入长度放宽预算。普通直答模型不受影响——max_tokens 只是上限。
        var maxTokens = Math.Clamp(4096 + text.Length * 3, 4096, 32768);
        var body = new
        {
            model = _resolvedModel,
            stream = false,
            temperature = 0.7,
            max_tokens = maxTokens,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = "将以下文本翻译为简体中文，注意只需要输出翻译后的结果，不要额外解释：" +
                              text.Replace("\r", " ").Replace("\n", " "),
                },
            },
        };
        var jsonBody = JsonSerializer.Serialize(body);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, _resolvedBase + "/chat/completions");
                AttachAuth(req, _resolvedKey);
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    // 4xx/5xx（含限流 429）：清解析缓存，短退避后重试一次，避免紧接着下一批继续撞墙
                    _resolvedBase = "";
                    if (attempt == 0) await Task.Delay(400, ct);
                    continue;
                }
                var resJson = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(resJson);
                if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                    choices.GetArrayLength() > 0 &&
                    choices[0].TryGetProperty("message", out var msg) &&
                    msg.TryGetProperty("content", out var content) &&
                    content.GetString() is { Length: > 0 } zh)
                    return zh.Trim();
                // 响应合法但无内容（网关注入思考模板把结果放 reasoning 等）：触发重新解析，按失败收尾
                _resolvedBase = "";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                // 网络层错误（服务重启/断连/超时）：清了解析缓存，下次 EnsureResolved 重新探测；短退避后重试一次
                _resolvedBase = "";
                if (attempt == 0)
                    try { await Task.Delay(400, ct); } catch { /* 取消 */ }
            }
        }
        return null;
    }

    /// <summary>批量翻译：逐条翻译，每条完成立即回调 onOne(idx, 译文, 是否成功)。
    /// 本地服务（localhost/127.0.0.1）并发 4；云端按 QPS 限流降为 2，降低撞免费额度限流的概率。
    /// 失败条目 ok=false、译文为空串——页面侧据此安排退避重试，而不是永久跳过。</summary>
    public static async Task TranslateBatchAsync(
        IReadOnlyList<string> texts,
        Action<int, string, bool> onOne,
        CancellationToken ct)
    {
        if (texts.Count == 0) return;
        var concurrency = IsLocalBase(_resolvedBase) ? 4 : 2;
        using var gate = new SemaphoreSlim(concurrency);
        var tasks = new Task[texts.Count];
        for (var i = 0; i < texts.Count; i++)
        {
            var idx = i;
            tasks[i] = Task.Run(async () =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var zh = await CallOnceCachedAsync(texts[idx], ct);
                    onOne(idx, zh ?? "", zh != null);
                }
                catch (OperationCanceledException) { /* 取消：不再回调，done 消息兜底 */ }
                catch { onOne(idx, "", false); } // 服务不可用：明确标记失败，页面退避重试
                finally { gate.Release(); }
            }, CancellationToken.None);
        }
        await Task.WhenAll(tasks);
    }

    /// <summary>是否本地服务地址（localhost / 127.0.0.1）——决定批量并发数。</summary>
    private static bool IsLocalBase(string baseAddr)
    {
        var b = (baseAddr ?? "").ToLowerInvariant();
        return b.Contains("localhost") || b.Contains("127.0.0.1");
    }

    #region debug-point llm-prefill
    private static readonly string? DbgPath = Environment.GetEnvironmentVariable("NOVA_DEBUG_LOG");
    private static readonly object DbgLock = new();
    private static void DbgPrefill(string line)
    {
        if (string.IsNullOrEmpty(DbgPath)) return;
        try
        {
            lock (DbgLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DbgPath)!);
                File.AppendAllText(DbgPath, line + "\n");
            }
        }
        catch { /* 调试日志失败不影响主流程 */ }
    }
    #endregion
}
