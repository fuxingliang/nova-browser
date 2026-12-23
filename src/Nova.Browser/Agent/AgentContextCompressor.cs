using System.Text;
using System.Text.Json.Nodes;

namespace Nova.Browser.Agent;

/// <summary>
/// 长对话的上下文压缩（对标主流 Agent）：
/// 上下文接近模型窗口 80% 时，把较早的消息交给模型整理成事实摘要，存到
/// session.ContextSummary / ContextCompactedCount；完整消息仍保留在 session.Messages 供界面回看。
/// 之后每次请求 = 系统提示 + 摘要 + 最近一段原文，一次对话可以持续执行很长的任务。
/// </summary>
public static class AgentContextCompressor
{
    /// <summary>压缩后保留的最近原文预算（占窗口比例）。</summary>
    public const double DefaultKeepRatio = 0.15;
    private const int MinTailMessages = 4;
    // 摘要请求的分片大小：约 2–3 万 token/片；单片太大时摘要请求自己也会把显存/上下文顶满
    private const int TranscriptChunkChars = 40000;
    private const int ToolResultClip = 1500;
    private const int AssistantClip = 2000;
    private const int MaxSummaryChars = 6000;

    private const string SummarizerSystemPrompt =
        "你是 Nova 课件智能体的上下文压缩器。请把给到的对话记录压缩成供后续继续完成任务的事实摘要，用简洁中文要点列表（≤1000 字）。" +
        "必须保留：① 老师的目标、要求与已确认的决定；② 任务清单与各项完成情况；③ 已生成 / 修改 / 保存的课件标题、路径与草稿 id；" +
        "④ 关键校验 / 评审结论与已修问题；⑤ 遇到的问题、已尝试方案与结论；⑥ 尚未完成的步骤与下一步计划。" +
        "不要编造未出现的信息，不要遗漏未完成事项，不要输出寒暄或过程流水账。";

    public sealed class Outcome
    {
        public bool Compressed { get; init; }
        /// <summary>本次新压缩的消息条数。</summary>
        public int Removed { get; init; }
        /// <summary>累计已压缩的消息条数（Messages 前 N 条）。</summary>
        public int TotalCompacted { get; init; }
        /// <summary>保留原文的消息条数。</summary>
        public int Kept { get; init; }
        public string Summary { get; init; } = "";
        /// <summary>摘要走了降级 / 失败时的原因（压缩成功时为空）。</summary>
        public string Error { get; init; } = "";
    }

    /// <summary>
    /// 规划压缩切点：保留最近一段（预算 keepTokens，且至少 MinTailMessages 条）原文，
    /// 切点对齐到 user / assistant 消息，保证 tool 结果不会和它的 assistant(tool_calls) 拆散。
    /// 返回 -1 表示没有可压缩的内容。
    /// </summary>
    public static int PickCutIndex(AgentSession session, int keepTokens)
    {
        var msgs = session.Messages;
        var n = msgs.Count;
        var start = Math.Max(0, Math.Min(session.ContextCompactedCount, n));
        if (n - start <= MinTailMessages) return -1;

        var visible = new List<int>();
        for (var i = start; i < n; i++)
            if (!msgs[i].Hidden) visible.Add(i);
        if (visible.Count <= MinTailMessages) return -1;

        var keepFrom = visible[0];
        long acc = 0;
        for (var k = visible.Count - 1; k >= 0; k--)
        {
            var idx = visible[k];
            var cost = AgentContextBudget.MessageTokens(msgs[idx]);
            var kept = visible.Count - k;
            if (kept > MinTailMessages && acc + cost > keepTokens)
            {
                keepFrom = visible[k + 1];
                break;
            }
            acc += cost;
        }
        if (keepFrom <= start) return -1;

        // 往更新方向对齐到安全边界：跳过 tool 消息（其对应的 assistant(tool_calls) 已在被压缩区间内）
        var cut = keepFrom;
        while (cut < n && msgs[cut].Role != "user" && msgs[cut].Role != "assistant") cut++;
        if (cut >= n || cut <= start) return -1;
        return cut;
    }

    /// <summary>把待压缩的消息转成给摘要模型的文本记录。</summary>
    internal static string BuildTranscript(IEnumerable<AgentMessage> messages)
    {
        var sb = new StringBuilder();
        foreach (var m in messages)
        {
            if (m.Hidden) continue;
            switch (m.Role)
            {
                case "user":
                    sb.Append("【老师】").Append(Clip(m.Content, 4000));
                    if (m.Attachments is { Count: > 0 }) sb.Append($"（附图 {m.Attachments.Count} 张）");
                    sb.Append('\n');
                    break;
                case "assistant":
                    if (!string.IsNullOrWhiteSpace(m.Content))
                        sb.Append("【助手】").Append(Clip(m.Content, AssistantClip)).Append('\n');
                    if (m.ToolCalls is { Count: > 0 })
                    {
                        foreach (var tc in m.ToolCalls)
                            sb.Append("【调用工具 ").Append(tc.Name).Append("】").Append(Clip(tc.Arguments, 400)).Append('\n');
                    }
                    break;
                case "tool":
                    sb.Append("【工具 ").Append(m.Name).Append(" 返回】").Append(Clip(m.Content, ToolResultClip)).Append('\n');
                    break;
                case "system":
                    sb.Append("【系统】").Append(Clip(m.Content, 1000)).Append('\n');
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 执行一次压缩：把 [ContextCompactedCount, cut) 的消息（连同旧摘要）交给模型总结成新摘要。
    /// 摘要请求失败时退化为确定性摘录，不让任务卡死。
    /// </summary>
    public static async Task<Outcome> CompressAsync(
        AgentSession session, AgentModelConfig cfg, int keepTokens,
        Action<JsonObject>? emit = null, CancellationToken ct = default,
        Func<IReadOnlyList<AgentMessage>, CancellationToken, Task<AgentLlmClient.Result>>? complete = null)
    {
        var start = Math.Max(0, Math.Min(session.ContextCompactedCount, session.Messages.Count));
        var cut = PickCutIndex(session, keepTokens);
        if (cut <= start)
            return new Outcome { Compressed = false, Error = "当前对话较短，无需压缩" };

        var removedMessages = session.Messages.Skip(start).Take(cut - start).ToList();
        var previous = (session.ContextSummary ?? "").Trim();
        var transcript = BuildTranscript(removedMessages);
        if (transcript.Trim().Length == 0 && previous.Length == 0)
            return new Outcome { Compressed = false, Error = "没有可压缩的内容" };

        var summary = "";
        var err = "";
        try
        {
            Func<IReadOnlyList<AgentMessage>, CancellationToken, Task<AgentLlmClient.Result>> call =
                complete ?? ((msgs, c) => AgentLlmClient.CompleteAsync(cfg, msgs, null, null, null, c));
            var chunks = SplitChunks(transcript, TranscriptChunkChars);
            var parts = new List<string>();
            if (previous.Length > 0) parts.Add(previous);
            string? lastPartNote = null;
            foreach (var chunk in chunks)
            {
                var ask = new List<AgentMessage>
                {
                    new() { Role = "system", Content = SummarizerSystemPrompt },
                    new()
                    {
                        Role = "user",
                        Content = (lastPartNote is not null ? "已有摘要：\n" + lastPartNote + "\n\n" : "") + "需要压缩的对话记录：\n" + chunk,
                    },
                };
                var r = await call(ask, ct);
                if (!r.Ok || string.IsNullOrWhiteSpace(r.Text))
                {
                    err = r.Error.Length > 0 ? r.Error : "模型没有返回摘要";
                    break;
                }
                var piece = r.Text.Trim();
                parts.Add(piece);
                lastPartNote = piece;
            }
            if (err.Length == 0)
            {
                if (parts.Count == 1)
                {
                    summary = parts[0];
                }
                else
                {
                    // 多段 / 与旧摘要合并：再让模型合并出一份不遗漏的总摘要
                    var mergedAsk = new List<AgentMessage>
                    {
                        new() { Role = "system", Content = SummarizerSystemPrompt },
                        new()
                        {
                            Role = "user",
                            Content = "请把以下摘要合并成一份完整、不遗漏未完成事项的总摘要（≤1500 字）：\n\n" +
                                      string.Join("\n\n---\n\n", parts),
                        },
                    };
                    var mr = await call(mergedAsk, ct);
                    if (!mr.Ok || string.IsNullOrWhiteSpace(mr.Text))
                        err = mr.Error.Length > 0 ? mr.Error : "模型没有返回合并摘要";
                    else
                        summary = mr.Text.Trim();
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { err = ex.GetBaseException().Message; }

        var fallback = false;
        if (err.Length > 0 || string.IsNullOrWhiteSpace(summary))
        {
            // 摘要请求失败（模型 / 网络异常）也不能卡死任务：退化为确定性摘录
            summary = BuildFallbackSummary(previous, removedMessages);
            fallback = true;
        }
        summary = summary.Trim();
        if (summary.Length > MaxSummaryChars) summary = summary[..MaxSummaryChars];

        session.ContextSummary = summary;
        session.ContextCompactedCount = cut;
        session.ContextUsedTokens = 0;

        var kept = session.Messages.Count - cut;
        try
        {
            emit?.Invoke(AgentEvents.ContextCompressed(cut - start, cut, kept, summary.Length));
        }
        catch { /* 通知失败不影响压缩 */ }

        return new Outcome
        {
            Compressed = true,
            Removed = cut - start,
            TotalCompacted = cut,
            Kept = kept,
            Summary = summary,
            Error = fallback ? err : "",
        };
    }

    /// <summary>摘要请求失败时的确定性摘录（老师要求 + 工具调用结果 + 旧摘要），保证信息不至于全丢。</summary>
    internal static string BuildFallbackSummary(string previous, IReadOnlyList<AgentMessage> removed)
    {
        var sb = new StringBuilder();
        sb.AppendLine("（自动摘要请求失败，以下为确定性摘录）");
        if (previous.Length > 0) sb.AppendLine("之前摘要：").AppendLine(Clip(previous, 1500));
        var users = removed.Where(m => m.Role == "user" && !m.Hidden && !string.IsNullOrWhiteSpace(m.Content)).ToList();
        if (users.Count > 0)
        {
            sb.AppendLine("老师要求：");
            foreach (var u in users.TakeLast(8))
                sb.AppendLine("- " + Clip(u.Content.Replace("\r", " ").Replace("\n", " "), 300));
        }
        var tools = removed.Where(m => m.Role == "tool" && !m.Hidden && !string.IsNullOrWhiteSpace(m.Content)).ToList();
        if (tools.Count > 0)
        {
            sb.AppendLine("调用过的工具结果（节选）：");
            foreach (var t in tools.TakeLast(12))
                sb.AppendLine("- " + Clip(t.Content.Replace("\r", " ").Replace("\n", " "), 160));
        }
        return sb.ToString().Trim();
    }

    /// <summary>把文本按行切分成不超过 chunkChars 的分片，避免摘要请求本身超出窗口。</summary>
    internal static List<string> SplitChunks(string text, int chunkChars)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(text)) return list;
        if (text.Length <= chunkChars)
        {
            list.Add(text);
            return list;
        }
        var sb = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            if (sb.Length + line.Length + 1 > chunkChars && sb.Length > 0)
            {
                list.Add(sb.ToString());
                sb.Clear();
            }
            if (line.Length > chunkChars)
            {
                // 单行超长：硬切
                var offset = 0;
                while (offset < line.Length)
                {
                    var take = Math.Min(chunkChars - sb.Length, line.Length - offset);
                    if (take <= 0)
                    {
                        list.Add(sb.ToString());
                        sb.Clear();
                        take = Math.Min(chunkChars, line.Length - offset);
                    }
                    sb.Append(line, offset, take);
                    offset += take;
                }
                sb.Append('\n');
                continue;
            }
            sb.Append(line).Append('\n');
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }

    /// <summary>模型报「上下文超限」类错误（实际窗口比探测值小）时，触发压缩后重试本回合。</summary>
    public static bool IsOverflowError(string error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;
        var e = error.ToLowerInvariant();
        return e.Contains("context length") || e.Contains("context_length") || e.Contains("maximum context") ||
               e.Contains("max context") || e.Contains("too many tokens") || e.Contains("token limit") ||
               e.Contains("prompt is too long") || e.Contains("input is too long") ||
               e.Contains("no room on the card") || e.Contains("out of memory") || e.Contains("cuda oom") ||
               e.Contains("allocation failed") || e.Contains("显存") ||
               (e.Contains("内存") && (e.Contains("不足") || e.Contains("不够"))) ||
               (e.Contains("exceed") && (e.Contains("token") || e.Contains("context"))) ||
               (e.Contains("上下文") && (e.Contains("超过") || e.Contains("过长") || e.Contains("超限"))) ||
               (e.Contains("token") && (e.Contains("超过") || e.Contains("超限")));
    }

    private static string Clip(string? s, int max)
    {
        var t = s ?? "";
        return t.Length <= max ? t : t[..max] + "…";
    }
}
