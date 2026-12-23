using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser.Agent;

/// <summary>
/// Agent 专用的 OpenAI 兼容客户端：支持完整消息栈、原生 tools（流式 tool_calls 按 index 归位）、
/// 以及本地模型不支持 tools 时自动降级（去掉 tools 重试，由上层走文本工具协议）。
/// 不复用 LlmClient.ChatAsync 是因为它只发「system + 单条 user」，不适合多轮工具循环。
/// </summary>
public static class AgentLlmClient
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly ConcurrentDictionary<string, bool> ToolsUnsupported = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>各端点/模型实际能接受的最大 max_tokens（键 = 地址|模型）；厂商报 400/422 时折半并记住。</summary>
    private static readonly ConcurrentDictionary<string, int> TokenCeiling = new(StringComparer.OrdinalIgnoreCase);

    public sealed class Result
    {
        public string Text { get; set; } = "";
        public string Reasoning { get; set; } = "";
        public List<AgentToolCall> ToolCalls { get; set; } = [];
        public string FinishReason { get; set; } = "";
        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
        public string Error { get; set; } = "";
        public bool Ok => Error.Length == 0;
    }

    private static string Key(string baseUrl, string model) => baseUrl.TrimEnd('/') + "|" + model;

    /// <summary>
    /// OpenAI 兼容接口的 function.name 只允许 [A-Za-z0-9_-]（DeepSeek 等严格校验，带点的工具名会被整包 400 拒掉，
    /// 导致被迫降级成文本工具协议）；下发原生 tools 时把 '.' 编成 '__'，解析响应 / 回灌历史时再还原。
    /// </summary>
    public static string EncodeToolName(string name) => (name ?? "").Replace(".", "__");

    public static string DecodeToolName(string name) => (name ?? "").Replace("__", ".");

    public static bool ToolsSupported(string baseUrl, string model)
        => !ToolsUnsupported.TryGetValue(Key(baseUrl, model), out var unsupported) || !unsupported;

    public static void MarkToolsUnsupported(string baseUrl, string model)
        => ToolsUnsupported[Key(baseUrl, model)] = true;

    private static void AttachAuth(HttpRequestMessage req, string apiKey)
    {
        if (apiKey.Length > 0)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    internal static JsonArray BuildMessages(IReadOnlyList<AgentMessage> messages, bool textMode)
    {
        var arr = new JsonArray();
        foreach (var m in messages)
        {
            if (m.Hidden) continue;
            var role = m.Role;
            var content = m.Content ?? "";
            if (role == "system")
            {
                arr.Add(new JsonObject { ["role"] = role, ["content"] = content });
            }
            else if (role == "user")
            {
                // 带图片的用户消息：按 OpenAI 多模态格式发 content 数组（text + image_url data URL）；
                // 原图从附件文件读取，会话 JSON 里不存 base64。
                JsonArray? parts = null;
                if (m.Attachments is { Count: > 0 })
                {
                    parts = new JsonArray();
                    if (content.Length > 0) parts.Add(new JsonObject { ["type"] = "text", ["text"] = content });
                    foreach (var a in m.Attachments)
                    {
                        if (a is null || !string.Equals(a.Kind ?? "image", "image", StringComparison.OrdinalIgnoreCase)) continue;
                        var bytes = AgentAttachmentStore.ReadBytes(a);
                        if (bytes is null || bytes.Length == 0) continue;
                        var mime = string.IsNullOrWhiteSpace(a.Mime) ? "image/png" : a.Mime;
                        parts.Add(new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject
                            {
                                ["url"] = "data:" + mime + ";base64," + Convert.ToBase64String(bytes),
                            },
                        });
                    }
                    if (parts.Count == 0) parts = null;
                }
                if (parts is not null)
                    arr.Add(new JsonObject { ["role"] = "user", ["content"] = parts });
                else
                    arr.Add(new JsonObject { ["role"] = "user", ["content"] = content });
            }
            else if (role == "assistant")
            {
                // 历史里残留的残缺工具调用片段（旧版本存下来的，如只剩 </parameter></function></tool_call>）
                // 不要再喂回模型，否则容易诱发同样的畸形输出
                if (m.ToolCalls is not { Count: > 0 } && AgentLoop.LooksLikeMalformedToolText(content)) continue;
                var o = new JsonObject { ["role"] = "assistant", ["content"] = content };
                if (textMode)
                {
                    // 文本协议：把工具调用原样留在正文里，供模型看到自己上一轮要调什么
                    if (m.ToolCalls is { Count: > 0 } && content.IndexOf("tool_call", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        var sb = new StringBuilder(content);
                        if (sb.Length > 0) sb.Append('\n');
                        foreach (var tc in m.ToolCalls)
                            sb.Append("```tool_call\n{\"name\":\"").Append(tc.Name).Append("\",\"arguments\":")
                              .Append(tc.Arguments.Length > 0 ? tc.Arguments : "{}").Append("}\n```\n");
                        o["content"] = sb.ToString();
                    }
                }
                else if (m.ToolCalls is { Count: > 0 })
                {
                    var calls = new JsonArray();
                    foreach (var tc in m.ToolCalls)
                    {
                        calls.Add(new JsonObject
                        {
                            ["id"] = tc.Id,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = EncodeToolName(tc.Name),
                                ["arguments"] = tc.Arguments.Length > 0 ? tc.Arguments : "{}",
                            },
                        });
                    }
                    o["tool_calls"] = calls;
                }
                arr.Add(o);
            }
            else if (role == "tool")
            {
                if (textMode)
                {
                    var tag = m.Name.Length > 0 ? m.Name : "tool";
                    arr.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = $"【工具 {tag} 返回】\n{content}",
                    });
                }
                else
                {
                    arr.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = m.ToolCallId,
                        ["content"] = content,
                    });
                }
            }
        }
        return arr;
    }

    public static async Task<Result> CompleteAsync(
        AgentModelConfig cfg,
        IReadOnlyList<AgentMessage> messages,
        JsonArray? tools,
        Action<string>? onDelta,
        Action<string>? onReasoning,
        CancellationToken ct,
        int maxTokensOverride = 0)
    {
        var baseUrl = (cfg.BaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0) baseUrl = "http://127.0.0.1:8000/v1";
        var model = (cfg.Model ?? "").Trim();
        if (model.Length == 0) model = "local";
        var apiKey = "";
        try { apiKey = AppSettings.LlmKeyFor(baseUrl); } catch { /* 无密钥也行 */ }

        var nativeTools = tools is { Count: > 0 } && ToolsSupported(baseUrl, model);
        var textMode = !nativeTools;
        var bodyMessages = BuildMessages(messages, textMode);
        var cacheKey = Key(baseUrl, model);
        // 默认不发送 max_tokens，完全跟随模型 / 厂商默认输出上限；只有用户在设置里明确填了值才发送。
        // 用户填的值若被厂商 400/422 拒绝，自动折半重试并记住该模型实际能接受的上限。
        var budget = maxTokensOverride > 0
            ? Math.Clamp(maxTokensOverride, 512, 4_000_000)
            : AppSettings.LlmMaxOutputTokensConfigured
                ? AppSettings.NormalizeMaxOutputTokens(AppSettings.LlmMaxOutputTokens)
                : 0;
        if (maxTokensOverride <= 0 && budget > 0 && TokenCeiling.TryGetValue(cacheKey, out var knownCeiling) && knownCeiling > 0)
        {
            budget = Math.Min(budget, Math.Max(1024, knownCeiling));
        }
        var isDeepSeek = baseUrl.Contains("deepseek", StringComparison.OrdinalIgnoreCase) ||
                         model.Contains("deepseek", StringComparison.OrdinalIgnoreCase);
        var effort = AppSettings.NormalizeReasoningEffort(AppSettings.LlmReasoningEffort);
        var thinkingDisabled = isDeepSeek && effort == "none";
        var thinkingParamRejected = false;
        var toolsFallbackDone = false;
        var nudgeText = "";
        void RebuildMessages()
        {
            bodyMessages = BuildMessages(messages, textMode);
            if (nudgeText.Length > 0)
                bodyMessages.Add(new JsonObject { ["role"] = "user", ["content"] = nudgeText });
        }

        const int maxAttempts = 8;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var body = new JsonObject
                {
                    ["model"] = model,
                    ["stream"] = true,
                    ["temperature"] = 0.3,
                    ["messages"] = bodyMessages.DeepClone(),
                };
                if (budget > 0) body["max_tokens"] = budget;
                if (nativeTools && tools is not null) body["tools"] = tools.DeepClone();
                if (thinkingDisabled) body["thinking"] = new JsonObject { ["type"] = "disabled" };

                using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions");
                AttachAuth(req, apiKey);
                req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

                if (!resp.IsSuccessStatusCode)
                {
                    var errBody = await resp.Content.ReadAsStringAsync(ct);
                    var code = (int)resp.StatusCode;
                    // 端点不认 thinking 参数（老版本 / 代理）：去掉再来一次
                    if (thinkingDisabled && code is 400 or 422 && attempt < maxAttempts - 1 &&
                        LooksLikeThinkingError(errBody))
                    {
                        thinkingDisabled = false;
                        thinkingParamRejected = true;
                        nudgeText = "【系统提醒】上一轮思考耗尽输出上限，请精简思考，直接调用工具或给出简洁正文完成当前步骤。";
                        RebuildMessages();
                        continue;
                    }
                    if (nativeTools && !toolsFallbackDone && code is 400 or 422 or 404 or 501 &&
                        !LooksLikeMaxTokensError(errBody) && attempt < maxAttempts - 1)
                    {
                        // 端点不认 tools / role=tool：记下来，降级成文本工具协议重试
                        MarkToolsUnsupported(baseUrl, model);
                        nativeTools = false;
                        textMode = true;
                        toolsFallbackDone = true;
                        RebuildMessages();
                        continue;
                    }
                    // 用户手填的 max_tokens 被厂商拒绝（常见 8K / 32K 上限）：折半并记住该模型上限
                    if (budget > 0 && code is 400 or 422 && budget > 2048 && attempt < maxAttempts - 1 &&
                        (LooksLikeMaxTokensError(errBody) || budget > 16000))
                    {
                        budget = Math.Max(budget / 2, 2048);
                        TokenCeiling[cacheKey] = budget;
                        continue;
                    }
                    return new Result
                    {
                        Error = $"模型「{model}」返回 HTTP {code}：{Clip(errBody, 300)}",
                    };
                }

                var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
                var result = mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase)
                    ? await ReadSseAsync(resp, onDelta, onReasoning, ct)
                    : await ReadJsonAsync(resp, ct);
                if (result.Error.Length == 0 && result.Text.Trim().Length == 0 && result.ToolCalls.Count == 0)
                {
                    result.Error = result.FinishReason.Length > 0
                        ? $"模型没有返回内容（finish_reason={result.FinishReason}）"
                        : "模型没有返回内容";
                }
                if (result.Ok)
                {
                    if (budget > 0) TokenCeiling.AddOrUpdate(cacheKey, budget, (_, old) => Math.Max(old, budget));
                    return result;
                }
                // 输出达到长度上限且没有正文（常见于推理模型的思考占满厂商默认输出上限）：
                // 不擅自给模型加人为上限；DeepSeek 系列关掉思考再试，其他模型要求精简思考直接输出
                if (IsLengthLimitError(result.Error) && attempt < maxAttempts - 1)
                {
                    if (isDeepSeek && !thinkingDisabled && !thinkingParamRejected)
                    {
                        thinkingDisabled = true;
                        continue;
                    }
                    if (nudgeText.Length == 0)
                    {
                        nudgeText = "【系统提醒】上一轮输出达到长度上限且没有正文（通常是思考占满了输出上限）。请精简思考，直接完成当前步骤：直接输出工具调用或简洁正文；写外部教具 HTML 时控制篇幅，先保证核心交互与规范达标。";
                        RebuildMessages();
                        continue;
                    }
                }
                return result;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new Result { Error = "模型调用失败：" + ex.GetBaseException().Message };
            }
        }
        return new Result { Error = "模型调用失败：重试后仍不可用" };
    }

    public static bool IsLengthLimitError(string error)
        => !string.IsNullOrEmpty(error) &&
           error.Contains("finish_reason=length", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeMaxTokensError(string body)
    {
        var s = (body ?? "").ToLowerInvariant();
        return s.Contains("max_tokens") || s.Contains("max_completion_tokens") || s.Contains("max_output_tokens") ||
               s.Contains("maximum tokens") || s.Contains("too many tokens") || s.Contains("max token");
    }

    private static bool LooksLikeThinkingError(string body)
    {
        var s = (body ?? "").ToLowerInvariant();
        return (s.Contains("thinking") || s.Contains("reasoning")) &&
               (s.Contains("unknown") || s.Contains("invalid") || s.Contains("unrecognized") ||
                s.Contains("unsupported") || s.Contains("not support") || s.Contains("extra"));
    }

    private static async Task<Result> ReadJsonAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var raw = await resp.Content.ReadAsStringAsync(ct);
        var result = new Result();
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                result.Error = "模型返回错误：" + Clip(err.GetRawText(), 300);
                return result;
            }
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            {
                result.Error = "模型返回里没有 choices";
                return result;
            }
            var ch = choices[0];
            if (ch.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                result.FinishReason = fr.GetString() ?? "";
            if (ch.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
            {
                result.Text = Str(msg, "content");
                result.Reasoning = Str(msg, "reasoning_content");
                if (result.Reasoning.Length == 0) result.Reasoning = Str(msg, "reasoning");
                if (msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in tcs.EnumerateArray())
                    {
                        var fn = tc.TryGetProperty("function", out var f) ? f : default;
                        result.ToolCalls.Add(new AgentToolCall
                        {
                            Id = Str(tc, "id", "call_" + Guid.NewGuid().ToString("N")[..8]),
                            Name = fn.ValueKind == JsonValueKind.Object ? DecodeToolName(Str(fn, "name")) : "",
                            Arguments = AgentToolCall.NormalizeArguments(fn.ValueKind == JsonValueKind.Object ? Str(fn, "arguments") : "{}"),
                        });
                    }
                }
            }
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out var p)) result.PromptTokens = p;
                if (usage.TryGetProperty("completion_tokens", out var ctok) && ctok.TryGetInt32(out var c)) result.CompletionTokens = c;
            }
            return result;
        }
        catch (Exception ex)
        {
            result.Error = "解析模型响应失败：" + ex.Message;
            return result;
        }
    }

    private static async Task<Result> ReadSseAsync(HttpResponseMessage resp, Action<string>? onDelta,
        Action<string>? onReasoning, CancellationToken ct)
    {
        var result = new Result();
        var calls = new SortedDictionary<int, AgentToolCall>();
        try
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var payload = line[5..].Trim();
                if (payload.Length == 0) continue;
                if (payload == "[DONE]") break;
                JsonDocument doc;
                try { doc = JsonDocument.Parse(payload); }
                catch { continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                    {
                        result.Error = "模型返回错误：" + Clip(err.GetRawText(), 300);
                        break;
                    }
                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        if (usage.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out var p)) result.PromptTokens = p;
                        if (usage.TryGetProperty("completion_tokens", out var ck) && ck.TryGetInt32(out var c)) result.CompletionTokens = c;
                    }
                    if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                        continue;
                    var ch = choices[0];
                    if (ch.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(fr.GetString()))
                        result.FinishReason = fr.GetString() ?? "";
                    if (!ch.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object) continue;

                    var content = Str(delta, "content");
                    if (content.Length > 0)
                    {
                        result.Text += content;
                        onDelta?.Invoke(content);
                    }
                    var reasoning = Str(delta, "reasoning_content");
                    if (reasoning.Length == 0) reasoning = Str(delta, "reasoning");
                    if (reasoning.Length > 0)
                    {
                        result.Reasoning += reasoning;
                        onReasoning?.Invoke(reasoning);
                    }
                    if (delta.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tc in tcs.EnumerateArray())
                        {
                            var idx = tc.TryGetProperty("index", out var iv) && iv.TryGetInt32(out var i) ? i : 0;
                            if (!calls.TryGetValue(idx, out var cur))
                            {
                                cur = new AgentToolCall();
                                calls[idx] = cur;
                            }
                            var id = Str(tc, "id");
                            if (id.Length > 0) cur.Id = id;
                            if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                            {
                                var name = Str(fn, "name");
                                if (name.Length > 0) cur.Name = name;
                                var args = Str(fn, "arguments");
                                if (args.Length > 0) cur.Arguments += args;
                            }
                        }
                    }
                }
            }
            result.ToolCalls = calls.Values.Where(c => c.Name.Length > 0).ToList();
            foreach (var tc in result.ToolCalls)
            {
                if (tc.Id.Length == 0) tc.Id = "call_" + Guid.NewGuid().ToString("N")[..8];
                tc.Name = DecodeToolName(tc.Name);
                tc.Arguments = AgentToolCall.NormalizeArguments(tc.Arguments);
                if (tc.Arguments.Length == 0) tc.Arguments = "{}";
            }
            if (result.Text.Trim().Length == 0 && result.ToolCalls.Count == 0 && result.Error.Length == 0)
                result.Error = result.FinishReason.Length > 0
                    ? $"模型没有返回内容（finish_reason={result.FinishReason}）"
                    : "模型没有返回内容";
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Error = "读取模型流失败：" + ex.GetBaseException().Message;
            return result;
        }
    }

    private static string Str(JsonElement obj, string name, string fallback = "")
    {
        if (obj.ValueKind != JsonValueKind.Object) return fallback;
        if (!obj.TryGetProperty(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? fallback,
            JsonValueKind.Number => v.ToString(),
            _ => fallback,
        };
    }

    private static string Clip(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";
}
