using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser.Agent;

/// <summary>
/// 上下文用量估算与窗口大小探测：
/// - 已用量优先用模型返回的 usage（prompt + completion tokens），没有时按字符粗略估算；
/// - 窗口大小优先从 Nova Studio 本地网关 /api/health 的 max_context 获取（127.0.0.1:8000 等），
///   取不到时按 1M 估算（现在的本地 / 云端大模型普遍支持 1M 上下文，不再人为卡小窗口）；
/// - 用量达到窗口的 80% 时由 AgentContextCompressor 触发 LLM 摘要压缩，让一次对话可以持续执行长任务。
/// </summary>
public static class AgentContextBudget
{
    public const int DefaultMaxTokens = 1_000_000;
    /// <summary>
    /// 本地 Basalt 引擎（mistral5-nano 等）的可用上下文预算。
    /// /api/health 报的 max_context=921600 只是配置上限，实测显卡 KV 在约 13 万 token 处就满了：
    /// 超过后前缀缓存不再复用（每轮整段重算 50–90 秒），冷启动 131k 直接报
    /// 「no room on the card for the prompt path」；126k 时仍能 99% 命中。
    /// 因此本地 Basalt 按 120k 作为窗口（80% = 96k 触发压缩），留出余量。
    /// </summary>
    public const int BasaltSafeMaxTokens = 120_000;
    /// <summary>用量达到窗口的该比例时自动压缩上下文。</summary>
    public const double CompressRatio = 0.80;
    private static readonly ConcurrentDictionary<string, ContextResolution> ResolvedCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2.5) };

    /// <summary>一次上下文窗口解析结果（窗口值 / 是否手动 / 是否探测到 / 来源）。</summary>
    public sealed class ContextResolution
    {
        public int MaxTokens { get; init; } = DefaultMaxTokens;
        public bool Manual { get; init; }
        public bool Detected { get; init; }
        /// <summary>manual / /api/health / /api/models / /models / default</summary>
        public string Source { get; init; } = "default";
        public string Service { get; init; } = "";
        public int AutoTokens { get; init; }
    }

    /// <summary>模型目录条目（网关 /v1/models 或 /api/models 解析结果）。</summary>
    public sealed record ModelCatalogEntry(string Id, string DisplayName, int MaxContext, string Service);

    internal static string Key(string baseUrl, string model)
        => ((baseUrl ?? "").TrimEnd('/').ToLowerInvariant()) + "|" + (model ?? "").Trim().ToLowerInvariant();

    /// <summary>手动指定的上下文长度（0 = 未设置，走自动探测）。</summary>
    public static int ManualLimit(string baseUrl, string model)
    {
        try
        {
            var prefs = AgentUiPrefs.Load();
            if (prefs.ContextLimits is not { Count: > 0 }) return 0;
            var key = Key(baseUrl, model);
            foreach (var kv in prefs.ContextLimits)
            {
                if (kv.Value > 0 && string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    return Math.Clamp(kv.Value, 4096, 4_000_000);
            }
        }
        catch { /* 偏好读不到就按自动 */ }
        return 0;
    }

    /// <summary>设置或清除手动上下文长度（tokens &lt;= 0 表示恢复自动探测）。</summary>
    public static void SetManualLimit(string baseUrl, string model, int tokens)
    {
        var prefs = AgentUiPrefs.Load();
        prefs.ContextLimits ??= new();
        var key = Key(baseUrl, model);
        foreach (var k in prefs.ContextLimits.Keys.Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)).ToList())
            prefs.ContextLimits.Remove(k);
        if (tokens > 0) prefs.ContextLimits[key] = Math.Clamp(tokens, 4096, 4_000_000);
        AgentUiPrefs.Save();
        ResolvedCache.TryRemove(key, out _);
    }

    /// <summary>清掉探测缓存（「重新探测」用），下次解析重新请求网关。</summary>
    public static void Forget(string baseUrl, string model)
        => ResolvedCache.TryRemove(Key(baseUrl, model), out _);

    public static int CachedMaxTokens(string baseUrl, string model)
    {
        var manual = ManualLimit(baseUrl, model);
        if (manual > 0) return manual;
        return ResolvedCache.TryGetValue(Key(baseUrl, model), out var r) && r.MaxTokens > 0 ? r.MaxTokens : DefaultMaxTokens;
    }

    /// <summary>当前已知的解析结果（含手动覆盖），给界面展示来源/是否探测到用。</summary>
    public static ContextResolution PeekResolution(string baseUrl, string model)
    {
        var manual = ManualLimit(baseUrl, model);
        ResolvedCache.TryGetValue(Key(baseUrl, model), out var cached);
        if (manual > 0)
        {
            return new ContextResolution
            {
                MaxTokens = manual,
                Manual = true,
                Detected = cached?.Detected ?? false,
                Source = "manual",
                Service = cached?.Service ?? "",
                AutoTokens = cached?.AutoTokens ?? 0,
            };
        }
        return cached ?? new ContextResolution();
    }

    /// <summary>当前会话估算已用 token 数（usage 优先，否则按摘要 + 未压缩消息估算）。</summary>
    public static int UsedTokens(AgentSession? session)
    {
        if (session is null) return 0;
        if (session.ContextUsedTokens > 0) return session.ContextUsedTokens;
        var tokens = ApproxTokens(session.ContextSummary ?? "");
        var start = Math.Max(0, Math.Min(session.ContextCompactedCount, session.Messages.Count));
        for (var i = start; i < session.Messages.Count; i++)
        {
            var m = session.Messages[i];
            if (m.Hidden) continue;
            tokens += MessageTokens(m);
        }
        // 系统提示 + 工具清单 + 任务清单的固定开销
        return tokens + 1500;
    }

    /// <summary>估算一次即将发给模型的请求大小（system + summary + messages + tools）。</summary>
    public static int EstimatePromptTokens(string systemPrompt, IEnumerable<AgentMessage> messages, JsonArray? tools = null)
    {
        var tokens = ApproxTokens(systemPrompt) + 300;
        foreach (var m in messages)
        {
            if (m.Hidden) continue;
            tokens += MessageTokens(m);
        }
        if (tools is not null) tokens += ApproxTokens(tools.ToJsonString());
        return tokens;
    }

    /// <summary>单条消息的 token 估算（图片按约 800 token/张、工具调用参数逐条计入）。</summary>
    internal static int MessageTokens(AgentMessage m)
    {
        var tokens = ApproxTokens(m.Content ?? "");
        if (m.Attachments is { Count: > 0 }) tokens += m.Attachments.Count * 800;
        if (m.ToolCalls is { Count: > 0 })
        {
            foreach (var tc in m.ToolCalls)
                tokens += ApproxTokens(tc.Name) + ApproxTokens(tc.Arguments) + 8;
        }
        return tokens;
    }

    /// <summary>是否达到自动压缩阈值（默认窗口的 80%）。</summary>
    public static bool ShouldCompress(int usedTokens, int maxTokens)
        => maxTokens > 0 && usedTokens >= (int)(maxTokens * CompressRatio);

    public static int ApproxTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var cjk = 0;
        var other = 0;
        foreach (var ch in text)
        {
            if (ch >= 0x2E80) cjk++;
            else other++;
        }
        return (int)Math.Ceiling(cjk / 1.5 + other / 4.0);
    }

    /// <summary>探测模型上下文窗口；失败返回默认值（1M）。结果按 baseUrl+model 缓存。</summary>
    public static async Task<int> ResolveMaxTokensAsync(string baseUrl, string model, CancellationToken ct = default)
        => (await ResolveContextAsync(baseUrl, model, false, ct)).MaxTokens;

    /// <summary>
    /// 解析当前模型的上下文窗口：
    /// 手动设置优先 → /api/health（老网关带 max_context/service）→ /api/models（新网关带 max_model_len）
    /// → {baseUrl}/models（OpenAI 列表，SGLang 会带 max_model_len）→ 默认 1M。
    /// </summary>
    public static async Task<ContextResolution> ResolveContextAsync(string baseUrl, string model, bool force = false, CancellationToken ct = default)
    {
        var key = Key(baseUrl, model);
        var manual = ManualLimit(baseUrl, model);
        if (manual > 0)
        {
            ResolvedCache.TryGetValue(key, out var prev);
            var resManual = new ContextResolution
            {
                MaxTokens = manual,
                Manual = true,
                Detected = prev?.Detected ?? false,
                Source = "manual",
                Service = prev?.Service ?? "",
                AutoTokens = prev?.AutoTokens ?? 0,
            };
            ResolvedCache[key] = resManual;
            return resManual;
        }
        if (!force && ResolvedCache.TryGetValue(key, out var cached) && cached.MaxTokens > 0 && cached.Source != "manual")
            return cached;

        var baseTrim = (baseUrl ?? "").Trim().TrimEnd('/');
        var root = baseTrim;
        if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) root = root[..^3];
        var auto = 0;
        var source = "default";
        var service = "";
        try
        {
            if (root.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                root.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                // 1) /api/health（老版 Nova Studio 网关：data.message 里 JSON 带 max_context/service）
                try
                {
                    using var resp = await Http.GetAsync(root + "/api/health", ct);
                    if (resp.IsSuccessStatusCode)
                    {
                        var raw = await resp.Content.ReadAsStringAsync(ct);
                        var limit = ParseMaxContext(raw);
                        if (limit is > 0)
                        {
                            service = ParseService(raw);
                            auto = ClampForService(limit.Value, service);
                            source = "/api/health";
                        }
                    }
                }
                catch { /* 继续尝试下一个探测入口 */ }

                // 2) /api/models（新版网关：data.payload.data[] 带 max_model_len / owned_by）
                if (auto <= 0)
                {
                    try
                    {
                        using var resp = await Http.GetAsync(root + "/api/models", ct);
                        if (resp.IsSuccessStatusCode)
                        {
                            var raw = await resp.Content.ReadAsStringAsync(ct);
                            var entry = PickCatalogEntry(ParseModelCatalog(raw), model);
                            if (entry is not null && entry.MaxContext > 0)
                            {
                                service = entry.Service;
                                auto = ClampForService(entry.MaxContext, service);
                                source = "/api/models";
                            }
                        }
                    }
                    catch { /* 继续 */ }
                }
            }

            // 3) {baseUrl}/models（OpenAI 兼容；SGLang 直连会带 max_model_len）
            if (auto <= 0 && baseTrim.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, baseTrim + "/models");
                    var apiKey = "";
                    try { apiKey = AppSettings.LlmKeyFor(baseTrim); } catch { /* 无密钥 */ }
                    if (!string.IsNullOrWhiteSpace(apiKey))
                        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                    using var resp = await Http.SendAsync(req, ct);
                    if (resp.IsSuccessStatusCode)
                    {
                        var raw = await resp.Content.ReadAsStringAsync(ct);
                        var entry = PickCatalogEntry(ParseModelCatalog(raw), model);
                        if (entry is not null && entry.MaxContext > 0)
                        {
                            service = entry.Service;
                            auto = ClampForService(entry.MaxContext, service);
                            source = "/models";
                        }
                    }
                }
                catch { /* 忽略 */ }
            }
        }
        catch { /* 探测异常按默认窗口 */ }

        var result = auto > 0
            ? new ContextResolution { MaxTokens = auto, Manual = false, Detected = true, Source = source, Service = service, AutoTokens = auto }
            : new ContextResolution { MaxTokens = DefaultMaxTokens, Manual = false, Detected = false, Source = "default" };
        // 只有探测到才缓存；网关刚启动时失败不把默认 1M 固化
        if (result.Detected) ResolvedCache[key] = result;
        return result;
    }

    private static ModelCatalogEntry? PickCatalogEntry(List<ModelCatalogEntry> entries, string model)
    {
        if (entries.Count == 0) return null;
        var want = (model ?? "").Trim();
        if (want.Length > 0)
        {
            var hit = entries.FirstOrDefault(e => string.Equals(e.Id, want, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        return entries.FirstOrDefault();
    }

    /// <summary>解析 /api/models 或 /v1/models 的模型列表（含 id / 显示名 / 上下文长度 / 引擎）。</summary>
    public static List<ModelCatalogEntry> ParseModelCatalog(string raw)
    {
        var list = new List<ModelCatalogEntry>();
        try
        {
            var root = JsonNode.Parse(raw);
            JsonArray? arr = null;
            if (root is JsonObject o)
            {
                if (o["data"] is JsonObject d)
                {
                    if (d["payload"] is JsonObject p && p["data"] is JsonArray pa) arr = pa;
                    else if (d["data"] is JsonArray da) arr = da;
                }
                else if (o["data"] is JsonArray a) arr = a;
                else if (o["models"] is JsonArray m) arr = m;
            }
            if (arr is null) return list;
            foreach (var n in arr)
            {
                if (n is not JsonObject mo) continue;
                var id = NodeStr(mo["id"]);
                if (id.Length == 0) id = NodeStr(mo["model"]);
                if (id.Length == 0) continue;
                var svc = NodeStr(mo["owned_by"]);
                if (svc.Length == 0) svc = NodeStr(mo["service"]);
                var maxLen = 0;
                foreach (var k in new[] { "max_model_len", "max_context_length", "context_length", "context_window", "max_context" })
                {
                    if (mo[k] is JsonValue v)
                    {
                        if (v.TryGetValue<int>(out var iv) && iv > 0) { maxLen = iv; break; }
                        if (v.TryGetValue<double>(out var dv) && dv > 0) { maxLen = (int)dv; break; }
                    }
                }
                var display = PickModelDisplay(id, mo["aliases"] as JsonArray);
                list.Add(new ModelCatalogEntry(id, display, maxLen, svc));
            }
        }
        catch { /* 非 JSON / 结构不同：返回空 */ }
        return list;
    }

    private static string PickModelDisplay(string id, JsonArray? aliases)
    {
        if (aliases is null) return id;
        foreach (var a in aliases)
        {
            var s = NodeStr(a).Trim();
            if (s.Length == 0 || s.StartsWith("/", StringComparison.Ordinal) || s.Contains('/')) continue;
            if (string.Equals(s, id, StringComparison.OrdinalIgnoreCase)) continue;
            if (s.Contains(' ') || s.Any(char.IsUpper))
                return System.Text.RegularExpressions.Regex.Replace(s, @"\s+\)", ")").Trim();
        }
        return id;
    }

    private static string NodeStr(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    /// <summary>按引擎类型钳制窗口：Basalt 配置值虚高（显卡 KV 实际约 13 万到顶），按实际可用预算算。</summary>
    internal static int ClampForService(int maxContext, string? service)
    {
        if (string.Equals(service, "basalt", StringComparison.OrdinalIgnoreCase) &&
            maxContext > BasaltSafeMaxTokens)
            return BasaltSafeMaxTokens;
        return maxContext;
    }

    private static string HealthMessageText(string raw)
    {
        var root = JsonNode.Parse(raw) as JsonObject;
        var msg = root?["data"]?["message"];
        if (msg is null) return "";
        return msg is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : msg.ToJsonString();
    }

    /// <summary>解析 /api/health 里的 service（如 basalt / vllm）；取不到返回空串。</summary>
    internal static string ParseService(string raw)
    {
        try
        {
            var text = HealthMessageText(raw);
            if (text.Length == 0) return "";
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("service", out var sv) && sv.ValueKind == JsonValueKind.String)
                return sv.GetString() ?? "";
        }
        catch { /* ignore */ }
        return "";
    }

    /// <summary>解析 /api/health：{ success, data: { message: "{\"max_context\":921600,...}" } }。</summary>
    public static int? ParseMaxContext(string raw)
    {
        try
        {
            var text = HealthMessageText(raw);
            if (text.Length == 0) return null;
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("max_context", out var mc) && mc.TryGetInt32(out var n) && n > 0)
                return n;
            if (doc.RootElement.TryGetProperty("max_context_length", out var mc2) && mc2.TryGetInt32(out var n2) && n2 > 0)
                return n2;
        }
        catch { /* ignore */ }
        return null;
    }
}
