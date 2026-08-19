using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 本地大模型客户端（OpenAI 兼容 /v1/chat/completions）：网页整页翻译引擎。
/// 调用 Nova 设置里配置的本地服务（llama.cpp / vLLM 统一入口，默认 http://localhost:8000/v1）。
/// - 单条官方指令模板（腾讯混元 Hy-MT2 翻译模型：只输出译文，不加解释）
/// - 翻译缓存 %LocalAppData%\Nova\llm-translate-cache.json：同一文本只翻一次，跨标签共享，防抖写盘
/// - 每条翻译独立请求、独立回传，页面侧逐条上屏（渐进式，不等整批）
/// </summary>
public static class LlmClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private static readonly string CachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nova", "llm-translate-cache.json");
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

    /// <summary>翻译一条文本（Hy-MT2 官方单条指令模板，只输出译文）。命中缓存直接返回。</summary>
    public static async Task<string> TranslateAsync(string text, CancellationToken ct)
    {
        var cache = GetCache();
        if (cache.TryGetValue(text, out var cached)) return cached;

        var zh = await CallOnceAsync(text, ct);
        if (string.IsNullOrWhiteSpace(zh)) return text;
        if (zh != text)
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
    private static readonly object ResolveLock = new();

    /// <summary>
    /// 解析翻译端点：经用户配置的"发现地址"（网关 /v1/models）探测运行中的实例，
    /// 选择翻译专用模型（Hy-MT / translate）优先，然后**直连实例内部端口**（internal_url）——
    /// 绕开网关，避免网关注入 Trae/助手模板导致 content 为空、结果落进 reasoning 字段。
    /// 模型名留空自动选；显式指定则按 id/别名包含匹配。
    /// </summary>
    private static void EnsureResolved()
    {
        if (_resolvedBase.Length > 0) return;
        lock (ResolveLock)
        {
            if (_resolvedBase.Length > 0) return;
            var baseUrl = AppSettings.LlmBaseUrl.Trim().TrimEnd('/');
            if (baseUrl.Length == 0) baseUrl = "http://localhost:8000/v1";
            var wantModel = AppSettings.LlmModel.Trim();
            try
            {
                using var resp = Http.GetAsync(baseUrl + "/models").GetAwaiter().GetResult();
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
                            if (firstReal == null) firstReal = id;
                            // 用户显式指定模型名：按 id/别名包含匹配
                            if (wantModel.Length > 0)
                            {
                                var hit = id.Contains(wantModel, StringComparison.OrdinalIgnoreCase);
                                if (!hit && m.TryGetProperty("aliases", out var als))
                                    foreach (var a in als.EnumerateArray())
                                        if (a.GetString()?.Contains(wantModel, StringComparison.OrdinalIgnoreCase) == true) { hit = true; break; }
                                if (hit)
                                {
                                    _resolvedBase = internalUrl.TrimEnd('/');
                                    _resolvedModel = id;
                                    return;
                                }
                            }
                            // 未指定模型名：翻译专用模型优先
                            if (id.Contains("hy-mt", StringComparison.OrdinalIgnoreCase) ||
                                id.Contains("translate", StringComparison.OrdinalIgnoreCase))
                            {
                                _resolvedBase = internalUrl.TrimEnd('/');
                                _resolvedModel = id;
                                return;
                            }
                        }
                        // 未指定模型名且无翻译专用：用第一个真实实例
                        if (wantModel.Length == 0 && firstReal != null)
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
                                    return;
                                }
                            }
                        }
                    }
                }
            }
            catch { /* 探测失败走用户配置 */ }
            // 回退：用户配置地址 + 用户模型名（或 local）
            _resolvedBase = baseUrl;
            _resolvedModel = wantModel.Length > 0 ? wantModel : "local";
        }
    }

    private static async Task<string> CallOnceAsync(string text, CancellationToken ct)
    {
        EnsureResolved();
        var body = new
        {
            model = _resolvedModel,
            stream = false,
            temperature = 0.7,
            max_tokens = 4096,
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
        using var req = new HttpRequestMessage(HttpMethod.Post, _resolvedBase + "/chat/completions");
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        try
        {
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _resolvedBase = ""; // 实例可能已重启换端口：下次重新探测
                return text;
            }
            var resJson = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(resJson);
            if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var content) &&
                content.GetString() is { Length: > 0 } zh)
                return zh.Trim();
            // content 为空（网关注入思考模板把结果放 reasoning 等）：触发重新探测后按原文收尾
            _resolvedBase = "";
        }
        catch { _resolvedBase = ""; /* 服务不可用：保留原文，下次重新探测 */ }
        return text;
    }

    /// <summary>批量翻译：小并发（2）逐条翻译，每条完成立即回调（渐进上屏，不等整批）。</summary>
    public static async Task TranslateBatchAsync(
        IReadOnlyList<string> texts,
        Action<int, string> onOne,
        CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(2); // 本地 GPU 不宜过高并发
        var tasks = new Task[texts.Count];
        for (var i = 0; i < texts.Count; i++)
        {
            var idx = i;
            tasks[i] = Task.Run(async () =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var zh = await TranslateAsync(texts[idx], ct);
                    onOne(idx, zh);
                }
                catch { onOne(idx, texts[idx]); }
                finally { gate.Release(); }
            }, CancellationToken.None);
        }
        await Task.WhenAll(tasks);
    }
}
