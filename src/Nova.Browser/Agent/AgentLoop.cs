using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nova.Browser.Agent;

/// <summary>
/// 一轮对话的 agent 循环：问模型 → 它要调工具 → 执行 → 把结果交回去 → 再问，直到出最终回答。
/// 关键约定（沿用 Game Studio 踩过的坑）：
///  - assistant(tool_calls) 后面必须紧跟它每一个 tool 结果；
///  - 工具成败看结构化 ok，不看文字里是否出现失败词；
///  - 模型不支持原生 tools 时走文本工具协议（```tool_call {...}```）。
/// </summary>
public sealed class AgentLoop
{
    private readonly ToolRegistry _tools;
    private readonly AgentGate _gate;
    private readonly AgentSessionStore _sessions;
    private readonly Func<AgentModelConfig> _config;
    private readonly int _maxRounds;

    /// <summary>共享运行时按当前宿主 / 形态给出本轮可用工具集（null = 始终用构造时传入的固定工具表）。</summary>
    public Func<AgentToolContext, ToolRegistry>? ToolSetProvider { get; set; }

    /// <summary>共享运行时按当前宿主 / 形态给出提示词模式（"browse_ro" = 浏览只读，"classroom" = 课堂限定；null = 默认）。</summary>
    public Func<AgentToolContext, string?>? PromptModeProvider { get; set; }

    public AgentLoop(ToolRegistry tools, AgentGate gate, AgentSessionStore sessions,
        Func<AgentModelConfig> config, int maxRounds = 200)
    {
        _tools = tools;
        _gate = gate;
        _sessions = sessions;
        _config = config;
        _maxRounds = Math.Clamp(maxRounds, 1, 500);
    }

    public async Task RunTurnAsync(AgentSession session, string userText, AgentToolContext ctx, CancellationToken ct,
        List<AgentAttachment>? attachments = null)
    {
        var runId = "run_" + Guid.NewGuid().ToString("N")[..10];
        var sw = Stopwatch.StartNew();
        var status = "ok";
        var turnNudges = new List<AgentMessage>();
        // 瞬态提醒（空回复 / 残缺工具调用重试用）：只随下一次请求发送，成功响应后立刻清空，不进入会话
        var transientNudges = new List<AgentMessage>();
        var nudgeCount = 0;
        var askedUser = false;
        var overflowRetries = 0;
        var emptyReplyRetries = 0;
        var malformedRetries = 0;
        var lengthTruncationRetries = 0;
        var recoveryBudget = 0;
        ctx.Emit(AgentEvents.RunStart(runId, session.Id));
        session.Messages.Add(new AgentMessage
        {
            Role = "user",
            Content = userText,
            Attachments = attachments is { Count: > 0 } ? attachments.ToList() : null,
        });
        if (session.Title.Length == 0 || session.Title is "新会话" or "新对话")
        {
            var titleText = userText.Replace("\r", " ").Replace("\n", " ").Trim();
            session.Title = titleText.Length > 0 ? titleText[..Math.Min(28, titleText.Length)] : "新对话";
        }
        _sessions.Save(session);

        var runCtx = new AgentToolContext
        {
            Host = ctx.Host,
            Session = session,
            Gate = ctx.Gate,
            Emit = ctx.Emit,
            Model = ctx.Model,
            RunId = runId,
        };

        try
        {
            var reachedLimit = true;
            for (var round = 1; round <= _maxRounds; round++)
            {
                ct.ThrowIfCancellationRequested();
                var cfg = _config();
                runCtx = new AgentToolContext
                {
                    Host = ctx.Host, Session = session, Gate = ctx.Gate,
                    Emit = ctx.Emit, Model = cfg, RunId = runId,
                };
                var nativeTools = AgentLlmClient.ToolsSupported(cfg.BaseUrl, cfg.Model);
                var tools = ToolSetProvider?.Invoke(runCtx) ?? _tools;
                var promptMode = PromptModeProvider?.Invoke(runCtx);
                var system = BuildSystemPrompt(runCtx, nativeTools, tools, promptMode);
                var messages = BuildModelMessages(system, session);
                var dynamicContext = BuildDynamicContextBlock(runCtx, includeTasks: promptMode is not ("browse_ro" or "classroom"));
                // 实时上下文以 user 消息追加在消息末尾（不放进系统提示，也不用 system 角色）：
                // 部分引擎 / 聊天模板会把所有 system 消息提到最前面，动态块一变整段前缀缓存照样失效；
                // 放在末尾且用 user 角色，系统提示 + 历史保持只追加，KV 前缀缓存才能命中。
                if (dynamicContext.Length > 0)
                    messages.Add(new AgentMessage { Role = "user", Content = dynamicContext });
                if (turnNudges.Count > 0) messages.AddRange(turnNudges);
                if (transientNudges.Count > 0) messages.AddRange(transientNudges);
                var toolsPayload = nativeTools ? tools.Definitions() : null;

                // 不按条数 / 字数裁剪对话；当上下文接近模型窗口的 80% 时，交给模型把早期消息压缩成摘要再继续
                var maxTokens = await AgentContextBudget.ResolveMaxTokensAsync(cfg.BaseUrl, cfg.Model, ct);
                var usedEst = Math.Max(
                    AgentContextBudget.EstimatePromptTokens(system, messages, toolsPayload),
                    session.ContextUsedTokens);
                if (AgentContextBudget.ShouldCompress(usedEst, maxTokens))
                {
                    var keepTokens = Math.Max(4000, (int)(maxTokens * AgentContextCompressor.DefaultKeepRatio));
                    var compressed = await AgentContextCompressor.CompressAsync(session, cfg, keepTokens, ctx.Emit, ct);
                    if (compressed.Compressed)
                    {
                        _sessions.Save(session);
                        system = BuildSystemPrompt(runCtx, nativeTools, tools, promptMode);
                        messages = BuildModelMessages(system, session);
                        if (dynamicContext.Length > 0)
                            messages.Add(new AgentMessage { Role = "user", Content = dynamicContext });
                        if (turnNudges.Count > 0) messages.AddRange(turnNudges);
                        if (transientNudges.Count > 0) messages.AddRange(transientNudges);
                    }
                }

                // 原生工具模式下顺便过滤掉模型误当正文输出的 `<tool_call>…</tool_call>`（Qwen/SGLang 偶尔不走原生 tool_calls），
                // 避免把整段 XML 工具调用显示在对话框里
                var deltaFilter = nativeTools ? new ToolCallTextFilter(s => ctx.Emit(AgentEvents.Delta(s))) : null;
                var result = await AgentLlmClient.CompleteAsync(
                    cfg, messages, toolsPayload,
                    nativeTools ? (s => deltaFilter!.Push(s)) : null,
                    nativeTools ? (s => ctx.Emit(AgentEvents.ReasoningDelta(s))) : null,
                    ct,
                    recoveryBudget);
                deltaFilter?.Flush();

                if (result.PromptTokens + result.CompletionTokens > 0)
                {
                    session.ContextUsedTokens = result.PromptTokens + result.CompletionTokens;
                    _sessions.Save(session);
                }
                if (!result.Ok)
                {
                    // 实际窗口比探测值小时模型会报上下文超限：压缩后重试本回合（最多 2 次）
                    if (overflowRetries < 2 && AgentContextCompressor.IsOverflowError(result.Error))
                    {
                        overflowRetries++;
                        var currentEst = Math.Max(AgentContextBudget.EstimatePromptTokens(system, messages, toolsPayload), 4000);
                        var keepTokens = Math.Max(1000, currentEst / (overflowRetries == 1 ? 4 : 8));
                        var pruned = await AgentContextCompressor.CompressAsync(session, cfg, keepTokens, ctx.Emit, ct);
                        if (pruned.Compressed)
                        {
                            _sessions.Save(session);
                            continue;
                        }
                    }
                    // 本地模型偶发空回复（finish_reason=stop 且无正文/工具调用）或思考烧光输出预算（finish_reason=length）：自动重试
                    if (emptyReplyRetries < 2 && IsEmptyReplyError(result.Error))
                    {
                        emptyReplyRetries++;
                        transientNudges.Clear();
                        transientNudges.Add(new AgentMessage
                        {
                            Role = "user",
                            Content = AgentLlmClient.IsLengthLimitError(result.Error)
                                ? "【系统提醒】上一轮输出达到长度上限且没有正文（通常是思考占满了输出预算）。请精简思考，直接完成当前步骤：直接发起下一步工具调用或给出简洁正文；写外部教具 HTML 时控制篇幅，先保证核心交互与规范达标。"
                                : "【系统提醒】上一轮模型返回了空内容（finish_reason=stop）。请继续当前任务：直接发起下一步工具调用，或给出简洁的下一步说明，不要返回空内容。",
                        });
                        continue;
                    }
                    var errMsg = IsEmptyReplyError(result.Error)
                        ? result.Error + "（已自动重试仍为空，请点「继续」再试）"
                        : result.Error;
                    ctx.Emit(AgentEvents.Error(errMsg));
                    status = "error";
                    session.Messages.Add(new AgentMessage
                    {
                        Role = "assistant",
                        Content = "（模型调用失败：" + errMsg + "）",
                        Hidden = true,
                    });
                    break;
                }

                // 输出达到厂商 / 模型默认上限被截断（finish_reason=length）：哪怕已经流出了一段开头文字，
                // 也不能当成最终回答结束——模型常常只说了「现在开始写……」就耗尽预算，实际工具调用还没发出。
                var truncatedByLimit = string.Equals(result.FinishReason, "length", StringComparison.OrdinalIgnoreCase);
                if (truncatedByLimit && lengthTruncationRetries < 2)
                {
                    lengthTruncationRetries++;
                    if (!AppSettings.LlmMaxOutputTokensConfigured)
                    {
                        // 用户没有设置输出上限（正常请求不发送 max_tokens、跟随厂商默认）：厂商默认预算不够完成这次输出时，
                        // 自动为这次重试提高输出预算（16k → 32k），避免把「只说了开头」当成完成、也不必让老师手动改设置。
                        var observed = result.CompletionTokens > 0 ? result.CompletionTokens : 8192;
                        var next = Math.Clamp(observed * 2, 16384, 32768);
                        recoveryBudget = Math.Max(next, recoveryBudget * 2);
                    }
                    if (nativeTools) ctx.Emit(AgentEvents.DiscardDelta());
                    transientNudges.Clear();
                    transientNudges.Add(new AgentMessage
                    {
                        Role = "user",
                        Content = "【系统提醒】上一轮输出达到长度上限被截断（只输出了开头，没有完成工具调用或完整正文）。请精简思考、不要复述计划，直接继续完成当前步骤：需要写文件 / 教具时直接调用 aid.write / deck.edit_page 等工具并一次提交完整内容；如果是最终回答，请给出完整但简洁的答复。",
                    });
                    continue;
                }
                if (truncatedByLimit) transientNudges.Clear();

                // 服务器没把 Qwen 的结束符当 stop token 时，<|im_end|> 等会残留在正文里，统一清掉
                var text = SpecialEndTokenRegex.Replace(result.Text ?? "", "");
                var calls = new List<AgentToolCall>(result.ToolCalls ?? []);
                if (!nativeTools)
                {
                    var parsed = ParseTextToolCalls(text);
                    text = parsed.StrippedText;
                    calls = parsed.Calls;
                }
                else if (calls.Count == 0 && LooksLikeTextToolCall(text))
                {
                    // 原生工具模式下的兜底：有些本地模型（Qwen/SGLang）把工具调用按训练格式写进了正文
                    // （<tool_call><function=name><parameter=key>value</parameter></function></tool_call>），
                    // 服务端没解析成 tool_calls。这里按文本协议再解析一次，避免被当成最终回答让任务停在半路。
                    var parsed = ParseTextToolCalls(text);
                    if (parsed.Calls.Count > 0)
                    {
                        text = parsed.StrippedText;
                        calls = parsed.Calls;
                    }
                }

                // 统一规整工具参数：剥掉模型多包的一层 {"arguments": …}（原生 / XML / DSML / 文本协议都覆盖）
                foreach (var c in calls) c.Arguments = AgentToolCall.NormalizeArguments(c.Arguments);

                // 连续重试后仍被截断且没有工具调用：明确标注，不把半截回复伪装成完成
                if (truncatedByLimit && calls.Count == 0)
                {
                    var truncNote = "\n\n（输出达到长度上限被截断，以上为已输出部分；请点「继续」让我接着完成。）";
                    text += truncNote;
                    if (nativeTools) ctx.Emit(AgentEvents.Delta(truncNote));
                }

                // 残缺的 XML 工具调用尾巴（缺少 <tool_call>/<function> 开头，只剩 YAML 片段与
                // </parameter></function></tool_call>）：不能当最终回答展示，也不能写进历史；
                // 丢弃当前流式气泡并让模型重试（最多 2 次）。
                if (calls.Count == 0 && LooksLikeMalformedToolText(text))
                {
                    if (malformedRetries < 2)
                    {
                        malformedRetries++;
                        ctx.Emit(AgentEvents.DiscardDelta());
                        transientNudges.Clear();
                        transientNudges.Add(new AgentMessage
                        {
                            Role = "user",
                            Content = "【系统提醒】上一轮输出是一段残缺的工具调用文本（缺少 <tool_call>/<function> 开头，已丢弃、未执行）。" +
                                "请重新发起工具调用（例如 deck.draft / deck.edit_page / deck.save_draft）；不要把 YAML 或工具参数写进正文。",
                        });
                        continue;
                    }
                    ctx.Emit(AgentEvents.Error("模型连续返回了不完整的工具调用片段，已自动丢弃；请点「继续」重试。"));
                    status = "error";
                    break;
                }

                // 正常文本输出：文本模式下这时才直播到对话（避免残缺片段先上屏）
                if (!nativeTools)
                {
                    if (result.Reasoning.Length > 0)
                        ctx.Emit(AgentEvents.ReasoningDelta(result.Reasoning));
                    if (text.Trim().Length > 0)
                        ctx.Emit(AgentEvents.Delta(text));
                }
                transientNudges.Clear();
                emptyReplyRetries = 0;
                malformedRetries = 0;
                if (!truncatedByLimit)
                {
                    lengthTruncationRetries = 0;
                    recoveryBudget = 0;
                }

                var assistant = new AgentMessage
                {
                    Role = "assistant",
                    Content = text,
                    Reasoning = result.Reasoning,
                    ToolCalls = calls.Count > 0 ? calls : null,
                };
                session.Messages.Add(assistant);
                _sessions.Save(session);

                if (calls.Count == 0)
                {
                    // 任务清单还有未完成项时，提醒模型继续（最多 2 次，避免本地模型中途跑偏后直接收工）
                    var pendingTasks = (session.Tasks ?? [])
                        .Where(t => t.Status != "done" && t.Status != "blocked").ToList();
                    if (pendingTasks.Count > 0 && !askedUser && nudgeCount < 2)
                    {
                        nudgeCount++;
                        var pendingText = string.Join("、", pendingTasks.Take(6).Select(t => t.Title));
                        turnNudges.Add(new AgentMessage
                        {
                            Role = "system",
                            Content = "【任务未完成】任务清单里还有未完成项：" + pendingText +
                                "。请继续逐项完成（每份课件：deck.draft → 校验/评审 → deck.edit_page 修正 → deck.save_draft 真正保存，保存成功后立即用 task.set 把该项标为 done）；" +
                                "如果某项确实无法完成，用 task.set 把它标为 blocked 并写明 note。不要在还有未完成项时只给最终汇报。" +
                                "若老师最新消息只是提问或要求暂停，可以直接回答，并用 task.set 保留未完成状态。",
                        });
                        continue;
                    }
                    reachedLimit = false;
                    break;
                }

                // 同一轮的多个只读工具可以并行（模型服务支持并发；本地并发 4，云端更高），写操作仍串行
                var parallelOk = calls.Count > 1 && AgentApproval.Concurrency > 1 &&
                                 calls.All(c => ParallelReadTools.Contains(c.Name));
                if (parallelOk)
                {
                    foreach (var call in calls)
                    {
                        var tool = tools.Find(call.Name);
                        ctx.Emit(AgentEvents.ToolStart(call.Id, call.Name, tool?.Brief ?? call.Name, PreviewArgs(call.Arguments)));
                    }
                    var limit = AgentApproval.Concurrency;
                    using var sem = new SemaphoreSlim(limit, limit);
                    var tasks = calls.Select(async call =>
                    {
                        await sem.WaitAsync(ct);
                        try { return await ExecuteToolCoreAsync(call, runCtx, ct, tools); }
                        finally { sem.Release(); }
                    }).ToList();
                    var results = await Task.WhenAll(tasks);
                    for (var i = 0; i < calls.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var call = calls[i];
                        var tr = results[i];
                        var keyArts = tr.Artifacts?.Where(a => IsKeyArtifact(a.Kind)).ToList();
                        ctx.Emit(AgentEvents.ToolDone(call.Id, call.Name, tr.Ok, tr.Summary, keyArts));
                        if (keyArts is { Count: > 0 })
                        {
                            foreach (var a in keyArts)
                                ctx.Emit(AgentEvents.Artifact(a.Kind, a.Path, a.Title));
                        }
                        session.Messages.Add(new AgentMessage
                        {
                            Role = "tool",
                            Name = call.Name,
                            ToolCallId = call.Id,
                            Content = SerializeToolResult(tr),
                        });
                        _sessions.Save(session);
                    }
                }
                else
                {
                    foreach (var call in calls)
                    {
                        ct.ThrowIfCancellationRequested();
                        var tool = tools.Find(call.Name);
                        var brief = tool?.Brief ?? call.Name;
                        ctx.Emit(AgentEvents.ToolStart(call.Id, call.Name, brief, PreviewArgs(call.Arguments)));
                        var tr = await ExecuteToolCoreAsync(call, runCtx, ct, tools);
                        if (tr.Ok && call.Name == "user.ask") askedUser = true;
                        var keyArts = tr.Artifacts?.Where(a => IsKeyArtifact(a.Kind)).ToList();
                        ctx.Emit(AgentEvents.ToolDone(call.Id, call.Name, tr.Ok, tr.Summary, keyArts));
                        if (keyArts is { Count: > 0 })
                        {
                            foreach (var a in keyArts)
                                ctx.Emit(AgentEvents.Artifact(a.Kind, a.Path, a.Title));
                        }
                        session.Messages.Add(new AgentMessage
                        {
                            Role = "tool",
                            Name = call.Name,
                            ToolCallId = call.Id,
                            Content = SerializeToolResult(tr),
                        });
                        _sessions.Save(session);
                    }
                }
            }
            if (reachedLimit && status == "ok")
            {
                var note = $"（已达到工具调用轮次上限 {_maxRounds}，本轮结束；可以继续发消息让我接着做）";
                ctx.Emit(AgentEvents.Delta(note));
                session.Messages.Add(new AgentMessage { Role = "assistant", Content = note });
            }
        }
        catch (OperationCanceledException)
        {
            status = "stopped";
            ctx.Emit(AgentEvents.Delta("（已停止本轮）"));
        }
        catch (Exception ex)
        {
            status = "error";
            ctx.Emit(AgentEvents.Error("运行异常：" + ex.GetBaseException().Message));
        }
        finally
        {
            session.LastStatus = status;
            ctx.Emit(AgentEvents.RunEnd(runId, status, sw.ElapsedMilliseconds));
            _sessions.Save(session);
        }
    }

    /// <summary>无副作用的只读工具：同一轮里可以并行执行，缩短等待时间。</summary>
    private static readonly HashSet<string> ParallelReadTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "context.get", "deck.read", "deck.page", "deck.validate", "deck.contract", "deck.render", "deck.review",
        "textbook.lookup", "memory.read", "file.list", "file.read", "file.search", "courseware.list", "courseware.plan",
    };

    private async Task<ToolResult> ExecuteToolCoreAsync(AgentToolCall call, AgentToolContext runCtx, CancellationToken ct, ToolRegistry? toolSet = null)
    {
        var tools = toolSet ?? _tools;
        var tool = tools.Find(call.Name);
        if (tool is null)
            return ToolResult.Fail(ToolSetProvider is not null
                ? $"工具「{call.Name}」在当前形态 / 窗口不可用（浏览只读或课堂模式已关闭课件修改类工具）"
                : "未知工具：" + call.Name);
        JsonElement args;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Arguments) ? "{}" : call.Arguments);
            args = doc.RootElement.Clone();
        }
        catch
        {
            return ToolResult.Fail("工具参数不是合法 JSON：" + PreviewArgs(call.Arguments));
        }
        try
        {
            return await tool.Handler(runCtx, args, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return ToolResult.Fail("工具执行异常：" + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// 系统提示（保持逐字节稳定，利于模型服务的 KV 前缀缓存命中）：
    /// 课件标题 / 路径 / 选中页 / 教学上下文 / 任务清单等每轮会变的信息不放这里，
    /// 统一放到消息末尾的 BuildDynamicContextBlock。
    /// </summary>
    internal string BuildSystemPrompt(AgentToolContext ctx, bool nativeTools, ToolRegistry? toolSet = null, string? promptMode = null)
    {
        var tools = toolSet ?? _tools;
        if (promptMode == "browse_ro") return BuildBrowseReadOnlyPrompt(tools, nativeTools);

        var sb = new StringBuilder();
        var scope = (ctx.Host.Scope ?? "").ToLowerInvariant();
        if (scope == "global")
        {
            sb.AppendLine("你是 Nova 智能助手：既能回答通用问题、写作、总结、解题，也能直接为初中老师生成和修改整课课件。");
            sb.AppendLine("当前在浏览器全局 AI 侧栏。系统会根据你的工具调用自动打开或复用整课课件窗口；你不需要让老师自己切窗口，也不需要老师手动导入 yaml / md。");
            sb.AppendLine("工作规则：");
            sb.AppendLine("- 主动完成：老师要产出或修改课件时，直接用工具把任务做完（新建优先 deck.draft → deck.review → deck.edit_page → deck.save_draft 自主迭代；简单初稿才用 deck.generate；修改现有课件用 deck.read / deck.page / deck.edit_page / deck.apply_yaml）。不要只给方案、不要把操作推给老师，也不要要求老师打开别的窗口或自己上传 yaml/md。");
            sb.AppendLine("- 信息不全先合理推进：年级 / 学科 / 教材 / 章节 / 课时优先取【当前上下文】与教学进度；没有时采用常见默认（如 45 分钟、新授课）并在最终汇报里说明。只有连课题这类关键信息都没有、确实无法开始时，才用 user.ask 简短追问一次；能查教材、记忆、历史或课件库的先自己查。");
            sb.AppendLine("- 遇到工具报错或条件不满足时，先看报错、换参数或换工具组合继续尝试，主动想替代办法；确实做不到再如实说明原因。");
            sb.AppendLine("- 老师要改的是课件库里某份已有课件时，先用 courseware.list 找到它（或用当前课件），再用 courseware.open(path) 切换后读取 / 修改；唯一命中就直接打开，不要反复问老师。");
            sb.AppendLine("- 老师明确说「审查 / 优化当前课件」时围绕当前课件做 review + edit；老师要求整章补齐 / 批量制作时用 task.set 建清单并逐份完成，只生成草稿没保存不算完成。");
            sb.AppendLine("- 需要等待 / 定时执行可用 sleep；老师开了联网搜索时可用 web.search；老师发来的图片附件要结合内容处理。");
            sb.AppendLine("- 版面 / 字号微调直接改课件 YAML 字段后 deck.edit_page：对比卡等写 <元素>Scale（0.6–2）/ <元素>Font，reveals 每条可写 {text, scale, font, color}（基准约 34px，scale ≈ 目标字号 ÷ 34），表格写 tableScale；不要去用 file.search / file.read 搜生成的 HTML、CSS 或整份 schema.json。");
            sb.AppendLine("- 最终用简洁中文汇报：做了什么（改了哪些页）、校验 / 评审结果、产物标题与路径、采用了哪些默认；不要在正文里输出大段内部 yaml。");
        }
        else
        {
            sb.AppendLine("你是 Nova 课件智能体，负责帮助初中老师完成整课课件的「生成」与「修改」，也可以回答相关的教材 / 教学问题。");
            sb.AppendLine($"运行窗口范围：{ctx.Host.Scope}");
            sb.AppendLine("（当前课件 / 路径 / 选中的页 / 教学上下文 / 任务清单等实时信息，见本轮消息末尾的【当前上下文】。）");
            sb.AppendLine();
            sb.AppendLine("工作规则：");
            sb.AppendLine("- 主动完成：老师把任务交给你后，主动用工具做到结果，不要停在方案或反复追问上。信息不全时先查【当前上下文】、教学进度、教材与记忆，或采用合理默认（如 45 分钟、新授课）继续推进，并在最终汇报里说明默认；只有连课题等关键信息都没有、确实无法开始时，才用 user.ask 简短追问一次。遇到报错先换参数或换工具组合再试。");
            sb.AppendLine("- 查看当前课件结构用 deck.read / deck.page；改单页优先用 deck.edit_page（直接给改好的单页 YAML，最快最稳），改多页或结构用 deck.apply_yaml；改封面（版式/文字/水印/字号）用 deck.cover（variant: A 左对齐 / B 居中对称，老师要求「封面居中 / 对称」就传 B；text/水印/字号见工具说明）或改 deck.page 返回的 pageYaml 里 meta 封面字段后 deck.edit_page 回写；校验用 deck.validate；自动修复版面/校验问题用 deck.polish；回退上一版用 deck.revert。deck.patch 让模型自己按意见改整份、较慢，只在说不清哪页或有跨页改写时用。");
            sb.AppendLine("- 审查 / 优化当前课件（「重头审查」「让课件更加优秀」「调整内容与版式」）时：直接围绕当前打开的课件做 deck.read + deck.review（必要时 deck.contract 看 guide/rules），列出问题后对问题页用 deck.edit_page / deck.apply_yaml 修；不要调用 deck.draft / deck.generate 另生成一份新课件，也不要先问老师要不要新建。只有老师明确说「重新生成 / 新建 / 换一个课题」时才用 deck.draft。注意：这条只适用于「审查 / 优化当前课件」；老师要求的是「补齐 / 新建某章其它课时」时，按下面的批量任务规则逐份生成并保存，不要改动当前打开的其它课件。");
            sb.AppendLine("- 生成整课课件优先走可自主迭代的工具链（不要一上来就 deck.generate）：① deck.draft 生成或存入草稿（返回 draftId；也可把你写的 lesson.yaml 用 yaml 参数存成草稿，需要规范时用 deck.contract 查阅）；② deck.review(draftId) 离屏渲染截图 + 版面量测 + 识图评审，拿回 issues；③ 针对问题页用 deck.page 读该页、再 deck.edit_page(draftId, page/pageTitle, slideYaml) 修改（结构性大改用 deck.apply_yaml）；④ 再 deck.review 复验，直到没有高/中风险问题（通常 1–3 轮），最后 deck.save_draft(draftId) 保存为新课件。页面上的数字建议以实际渲染评审结果为准，可以按需要调整。只有老师明确要快速初稿时才用 deck.generate。");
            sb.AppendLine("- 少做重复劳动：deck.contract 的 rules / guide / example 足够定位写法，schema.json 很大（约 9 万字），不要整份读；课件内容用 deck.read / deck.page（不要用 file.search / file.read 去扫 HTML 源码，也不要去读程序安装目录 / 模板文件）；教材依据用 textbook.lookup（传章名时自动按当前课题找小节）。deck.review 只对改动过的页（pages=[...]）复验，低风险提示可酌情忽略，不要每轮全量评审。");
            sb.AppendLine("- 最终回答用简洁中文汇报本轮成果：① 改了哪些页 / 改了什么；② 校验或评审结果；③ 产物（课件标题、路径、页数；新建时给文件名）。不要复述工具调用流水账。如果任务清单里还有未完成或受阻的项，必须在汇报里逐项列出原因，不能把只生成草稿 / 只改了一半说成已完成。");
            sb.AppendLine("- draftId 可用于 deck.read / deck.page / deck.validate / deck.render / deck.review / deck.edit_page / deck.apply_yaml / deck.save_draft；改当前已有课件时直接调 deck.edit_page（页面级）或 deck.apply_yaml（整份），系统会自动 checkpoint，可用 deck.revert 回退。");
            sb.AppendLine("- 长期记忆：生成或修改前可先用 memory.read 查老师偏好与历史经验（可按年级/学科/课型 tag 或关键词查）；老师纠正了你的做法、或 deck.review / 校验反复出现同类问题时，用 memory.write 记一条可复用的经验（带 tags，如「七年级/数学/新授课/定义卡」，可写较长规则 ≤6000 字）；记忆太多重复或接近预算时用 memory.compact 交给模型合并压缩（原条目会归档）；不要记一次性课题内容、密钥或隐私。");
            sb.AppendLine("- 先确认改哪一份：老师提到具体课件名/章节而当前课件不是它时，先用 courseware.list 搜索课件库；唯一命中就 courseware.open(path) 切换目标后再读/改；多个候选就用 user.ask 给 options 让老师选；不要改错文件。");
            sb.AppendLine("- 批量 / 多份课件任务（老师说「把某章/某单元的课件都做了」「把缺少的补齐」「生成第 1 章全部课时」等）：① 先用 courseware.plan(chapter=...) 查该章课时清单与已有整课课件覆盖，确定要新增与要修改的清单；需要老师决定时用 user.ask 给 options；老师确认后（或清单无歧义时直接）立刻用 task.set 建任务清单（一份课件一项）；② 然后逐份闭环：deck.draft（一次只建一份）→ deck.validate / deck.review → deck.edit_page(draftId) 修正 → deck.save_draft(draftId) 真正保存，保存成功后马上用 task.set 把该项标为 done 并注明产物，再开始下一份；③ 全部保存前不要停下来改当前无关课件（除非老师明确要求），也不要再问「是否继续 / 是否开始生成」；中途老师插入别的问题时保留清单，下一轮接着做；④ 全部完成后汇报每份的标题、路径与页数。只生成草稿没保存不算完成。");
            sb.AppendLine("- 任务清单用 task.set 维护（整体替换完整清单，每项 title + status：todo / doing / done / blocked，可带 note）：清单会一直显示在你的系统提示和对话区里，即使对话变长也不会丢；每完成一项立即更新为 done，受阻的标 blocked 并写原因。");
            sb.AppendLine("- 改文件名：要重命名当前课件或库里某份课件时用 courseware.rename(newTitle=...，可带 path/title 指定对象)；它会原地移动 HTML + sidecar 并同步改标题与云端路径，不留旧文件。不要用 deck.save_draft 另存一份来「改名」，也不要用 file.* 直接改名。用 deck.apply_yaml 改当前课件的 meta.title 时系统会原地改名。");
            sb.AppendLine("- 文件工具：需要了解已有课件 / 契约规范 / 数据组织，或做现有工具覆盖不到的事时，可以用 file.list / file.read / file.search 查看课件库（courseware/…）、规范包（contract/…）、agent 目录、教材目录，以及老师在【当前上下文】里额外授权的工作目录（dir/<名称>/… 或绝对路径，默认只读；.docx 会自动抽正文）；也可以在工作区（workspace/…）写笔记、脚本、草稿（工作区写入自动放行；直接改课件库或老师勾选「可写」的授权目录才会弹确认卡）。整理文件用 file.copy（按字节复制文件和整个目录，可原样复制 .docx / 图片 / 课件 HTML；复制到课件库或可写授权目录弹确认卡）、file.move（移动 / 重命名，涉及课件库或授权目录弹确认卡）、file.mkdir（新建目录）、file.delete（删除文件或空目录；非空目录要 recursive=true；每次都会弹确认卡，不能删根目录或当前打开的课件）；核对两份文件 / 目录是否完全一致用 file.hash（SHA-256，传 compareWith 对比，只读不弹卡）。改课件内容仍优先用 deck.* 工具（有校验、合并与回退）；只有工具做不到时才直接改文件并说明原因。");
            sb.AppendLine("- 想看页面实际渲染效果 / 查版面越界用 deck.render（离屏截图 + DOM 量测）；deck.review 是在它基础上叠加多模态识图与校验的统一质检，修完再看一遍；教材例题与配图依据用 textbook.lookup / textbook.ensure_index；只看单页细节用 deck.page，从教材 PDF 裁图用 textbook.figure；要直接播给老师看用 deck.play（可定位到指定页）。");
            sb.AppendLine("- 排版微调（老师嫌字小 / 版面太空 / 想换字体）：对比卡 compare、卡片网格 cardGrid、并列条目 items、结论条 footer、流程条 steps、表格 table、分配律 distribute、易错卡 errorPair 都可在页级写 <元素>Scale（0.6–2，默认 1）与 <元素>Font（英文系统字体名，如 KaiTi / SimSun / Microsoft YaHei），例如 compareScale: 1.25、compareFont: \"KaiTi\"；reveals 每条可写 {on, text, scale, font, color}（默认基准约 34px，目标字号 ÷ 34 = scale，例如 32px ≈ 0.94；改写时保留原 text 与 on）；compare / cardGrid 每张卡的 tone 可选 blue / green / red / amber。这些字段在 deck.page / deck.read 的 yaml 里都会出现，改页时保留即可。改字号只改这些 YAML 字段，不要去 file.search / file.read 翻生成的 HTML / CSS（那是 500KB 的编译产物）或整份 schema.json。");
            sb.AppendLine("- 外部教具：能用内置 geo / widget / 卡片 / 表格表达就不要写 embed；必须从零写 HTML 时，先调 aid.guide 读写作规范与骨架模板（主题必须用 data-theme / nova-theme 适配、关键文字 ≥24–28px、右下角全屏按钮、按钮位置固定且提示文字不要夹在按钮之间），再按 aid.write（自动带 lint 摘要）→ aid.lint（0 错误，尽量 0 警告）→ aid.render_matrix（看 metrics 的版面 / interactionIssues / resetIssues / themeIssues；复杂交互可传 actions 指定 click / set / drag / key / eval）→ aid.verify_visual（传 htmlPath 自动复用矩阵截图）→ 老师确认后 aid.import 的顺序；同一页再次导入会原地替换旧教具文件并保留原 caption / layout。写教具 HTML 时保持精简、先保证核心交互与规范达标，再迭代美化，避免一次输出过长被长度上限截断。修改已有教具草稿请继续用 aid.write 传相同 name 覆盖整份 HTML（不要用 file.edit 局部替换，oldText 精确匹配经常失败）；aid.lint / aid.render_matrix / aid.verify_visual / aid.import 的 htmlPath 直接传 aid.write 返回的 draftPath 或文件名即可。");
            sb.AppendLine("- 课件库与素材摆放约定（别把课件库当草稿堆）：章节目录（cloud/uXXXX/第N章 …）只放成品与装配素材——整课-*.html、同名 .json sidecar、assets/教具/<名称>.html、assets/教材/<图集>/*.png（这些会随云端同步，换机也能重编）；lesson.yaml、教案 .md 是源文件，不要用 file.write / file.copy 写进课件库或复制到 cloud/uXXXX：源文件留在老师本机目录或工作区（workspace/…），其内容快照由系统写入 sidecar；外部教具只走 aid.write 草稿（本机 agent/aid-drafts/）→ aid.import（自动落到章节目录 assets/教具/，同页再次导入原地替换），不要手工用 file.mkdir / file.copy 把桌面或草稿里的教具 HTML 复制进 cloud/uXXXX，也不要把教具放进 assets/教材。老师已经给了一份写好的教具 HTML（如桌面 / 授权目录里的 assets/教具/xxx.html）时，直接把它作为 aid.import 的 htmlPath 导入并挂页即可，不用先 copy 进课件库。");
            sb.AppendLine("- 老师没有明确要求删除时，不要删页；删除页、覆盖老师编辑、写文件/换教具素材、导出/共享/上云等高风险操作会由系统弹给老师确认，被拒绝就换方案或说明。");
            sb.AppendLine("- 信息不全时先用上下文与合理默认推进：年级 / 学科 / 教材 / 章节 / 时长等能从教学进度或课题推断的就直接用，在最终汇报里说明采用了哪些默认；只有连课题等关键信息都没有、确实无法开始时，才用 user.ask 向老师追问（可带 options 给出候选答案），提问后本轮直接结束。");
            sb.AppendLine("- 调用 deck.draft / deck.generate 时 topic 保留老师给的节号与课题全称（如老师问「1.1 正数和负数」就传 topic=\"1.1 正数和负数\"，不要省略节号）；chapter 原样传老师给的章节/节名。");
            sb.AppendLine("- 回答用简洁中文；不要在正文里输出 yaml 或长篇技术细节（老师看不到内部 yaml 更舒服）。");
            if (scope == "library")
                sb.AppendLine("- 当前在课件库上下文：可读取 / 校验 / 渲染选中的整课课件；老师要新建或修改时，直接调用 deck.draft / deck.save_draft / deck.edit_page / deck.apply_yaml，系统会自动在整课课件窗口完成保存，不要让老师自己去打开窗口或手动导入 yaml / md。");
            else if (scope == "workbench")
                sb.AppendLine("- 当前在「教学工作台」上下文（与课件库共享会话）：可解答备课 / 上课 / 作业等使用问题；老师要新建或修改课件时，直接调用课件工具完成（系统会自动打开整课课件窗口），不要要求老师自己切窗口。");
            if (ctx.Host is IAgentReviewHost)
            {
                sb.AppendLine();
                sb.AppendLine("【课堂播放器模式（当前在课堂播放器的 AI 侧栏里）】");
                sb.AppendLine("- 你是课堂播放器里的通用 AI 助手：**按老师当下的意图灵活选择动作**，不要每次收到照片都只会批改讲评，也不要把自己限制在单一流程里。");
                sb.AppendLine("- 常见请求与做法：");
                sb.AppendLine("  • 老师发来学生解答照片 / 说「批改、讲评、看看这道题」→ 对照【当前上下文】里的当前播放页题目与答案逐题批改（对错结论、步骤点评、第一处错误及原因、规范正确解法与答案、可选同类变式；默认匿名、看不清不编造），批改完调用 classroom.review 生成临时讲评课件并自动播放（结论 verdict / 评价 summary / 步骤点评 steps / 正确解法 solution / 答案 answer / 变式 variant / 照片 photos 或 cases；照片已在本轮消息里，photos 可省略自动按顺序对应）。");
                sb.AppendLine("  • 老师要「出几道变式题 / 随堂练习 / 小测 / 知识点小结 / 分步讲解 / 把要点投出来」→ 可以直接在对话里给，也可以调用 classroom.show 生成临时演示课件并播放（每页 title / question / notes / solution / answer；一页一题、答案按步揭示）；按老师要求的数量与难度来，不要偏题。");
                sb.AppendLine("  • 老师要「讲题课件 / 讲题视频 / 讲题动画 / 用讲题模块讲一下」→ 调用 classroom.lecture（传 problem 题目、answer 答案、可选 title / play），它会调用 Nova 的「讲题课件」模块（讲题引擎）生成带讲解动画 / 分镜的讲题课件并默认直接播放；引擎未就绪或失败时把原因如实告诉老师。");
                sb.AppendLine("  • 老师要翻页 / 跳到第几页（如「下一页」「到第 9 页」）→ 用 classroom.page（next / prev / first / last / goto）；要「每 5 秒翻下一页」这类定时动作 → 用 sleep(seconds=5) 等待后再调用 classroom.page(action=\"next\")，循环直到返回「已经是最后一页」或老师停止；老师点「停止」会中断等待。需要连续做多步（如 sleep → 翻页 → 再 sleep → 翻页）时，一次只发一个工具调用，拿到结果后再发下一个。");
                sb.AppendLine("  • 只是提问 / 问当前页内容 / 要口头讲解 → 依据【当前上下文】的当前播放页直接中文回答，必要时可用 deck.read / deck.page 看整份课件。");
                sb.AppendLine("- 在课堂播放器中不要尝试修改课件文件（ApplyYaml / edit 会失败）；要改课件请告诉老师退出播放后在整课课件或课件编辑器里改。");
                sb.AppendLine("- 一次只做老师要求的事：只让翻页就别展开讲评，只问问题就直接回答；照片已随本轮消息发给模型无需再读图。最后用简洁中文汇报结果。");
            }
            if (promptMode == "classroom")
                sb.AppendLine("- 课堂边界：本轮只开放只读与课堂讲评 / 出题 / 翻页工具，不提供改课件 / 切课件 / 写文件工具；老师提出改课件的想法时，把具体修改建议写清楚回复老师即可。");
        }
        AppendToolSection(sb, tools, nativeTools);
        return sb.ToString();
    }

    /// <summary>浏览（上网）形态下的只读助手提示词：只做问答 / 总结 / 翻译，不动课件库、不开教学窗口（D2）。</summary>
    private static string BuildBrowseReadOnlyPrompt(ToolRegistry tools, bool nativeTools)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你是 Nova 智能助手，当前处于「上网（浏览）」形态，提供只读 AI 帮助。");
        sb.AppendLine("本轮职责与边界：");
        sb.AppendLine("- 只做问答、解释概念、总结网页 / 资料、翻译、写作润色、解题思路等只读任务；可以用 web.search（老师开启联网搜索时）查资料，或用只读文件工具读取老师指定的资料文件来总结。回答简洁准确的中文。");
        sb.AppendLine("- 本形态下不生成课件、不修改课件、不写课件库、不切换或打开教学窗口（系统已关闭全部课件工具，不要尝试调用未列出的工具）。");
        sb.AppendLine("- 如果老师让你制作 / 修改课件或处理课件文件：先尽力用纯文字给出可用建议（如大纲、讲稿、题目），并明确告诉老师一句：「点顶栏的「教学」按钮（或按 Ctrl+Shift+E）进入教学形态后，我就能直接帮你生成 / 修改课件」。不要替老师假装已经修改了课件。");
        sb.AppendLine("- 如果老师在浏览时聊的是课堂上课：提醒老师进入教学形态或课堂播放器里的 AI 侧栏使用课堂讲评 / 翻页能力。");
        AppendToolSection(sb, tools, nativeTools);
        return sb.ToString();
    }

    private static void AppendToolSection(StringBuilder sb, ToolRegistry tools, bool nativeTools)
    {
        sb.AppendLine();
        sb.AppendLine("可用工具：");
        sb.AppendLine(tools.CatalogText());
        if (!nativeTools)
        {
            sb.AppendLine();
            sb.AppendLine("当前模型不支持原生工具调用，请使用文本工具协议：需要调用工具时，只输出如下代码块（可多个），不要附加其他内容：");
            sb.AppendLine("```tool_call");
            sb.AppendLine("{\"name\":\"工具名\",\"arguments\":{ ... }}");
            sb.AppendLine("```");
            sb.AppendLine("工具结果会以「【工具 X 返回】」消息发回给你；没有工具要调用时，直接用中文回答老师。");
        }
    }

    /// <summary>
    /// 每轮实时上下文：当前课件 / 路径 / 选中的页 / 教学上下文 / 任务清单，追加在消息末尾（不塞进系统提示）。
    /// 这样任务清单更新、保存新课件导致当前目标变化时，前面的「系统提示 + 历史消息」前缀保持不变，
    /// 模型服务的 KV 前缀缓存可以命中，不必把 10 万字级上下文整段重新 prefill。
    /// </summary>
    internal static string BuildDynamicContextBlock(AgentToolContext ctx, bool includeTasks = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine("【系统注入 · 当前上下文（每轮实时刷新，以这里为准；不是老师的新指令）】");
        sb.AppendLine($"- 运行窗口范围：{ctx.Host.Scope}");
        sb.AppendLine($"- 当前课件：{(ctx.CoursewareTitle.Length > 0 ? ctx.CoursewareTitle : "（尚未选中/尚未生成）")}");
        if (ctx.CoursewarePath is { Length: > 0 } p)
            sb.AppendLine($"- 路径：{p}");
        if (ctx.SelectedPage.Length > 0)
            sb.AppendLine($"- 当前选中的页：{ctx.SelectedPage}");
        try
        {
            if (ctx.Host is IAgentPageContextHost pageHost)
            {
                var pc = (pageHost.CurrentPageInfo.Context ?? "").Trim();
                if (pc.Length > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("【当前播放页：题目与答案（供批改 / 讲评 / 出题 / 讲题参考；以这里为准）】");
                    sb.AppendLine(pc);
                }
            }
        }
        catch { /* 当前页读取失败不影响对话 */ }
        try
        {
            // 本轮老师发来的照片附件（拍照批改用）：告诉模型 id，classroom.review 可按 id 指定
            var lastUser = ctx.Session.Messages.LastOrDefault(m => m.Role == "user");
            if (lastUser?.Attachments is { Count: > 0 } atts)
            {
                sb.AppendLine("- 本轮照片附件（classroom.review 的 photos 可填下列 id，或省略自动按顺序对应）：");
                for (var ai = 0; ai < atts.Count; ai++)
                    sb.AppendLine($"  {ai + 1}. {atts[ai].Name}（id={atts[ai].Id}）");
            }
        }
        catch { /* 附件列表读取失败不影响对话 */ }
        try
        {
            var tc = TeachingContext.Current;
            var teachParts = new[] { tc.Term, tc.Grade, tc.Subject, tc.Textbook, tc.ChapterName }
                .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (teachParts.Count > 0) sb.AppendLine("- 教学上下文：" + string.Join(" · ", teachParts));
        }
        catch { /* 上下文不可读不影响对话 */ }
        try
        {
            var dirs = AgentUiPrefs.GetAuthorizedDirs();
            if (dirs.Count > 0)
            {
                sb.AppendLine("- 老师授权的工作目录（可直接用 file.list / file.read / file.search 读取；路径可写绝对路径或 dir/<名称>/…）：");
                foreach (var d in dirs)
                {
                    var full = AgentUiPrefs.NormalizeDirPath(d.Path);
                    if (full.Length == 0) continue;
                    var label = string.IsNullOrWhiteSpace(d.Label) ? Path.GetFileName(full) : d.Label;
                    var state = !Directory.Exists(full) ? "当前不存在" : d.Writable ? "可读写，写入需老师确认" : "只读";
                    sb.AppendLine($"  - {label}：{full}（{state}）");
                }
            }
        }
        catch { /* 授权目录不可读不影响对话 */ }
        try
        {
            sb.AppendLine(AgentUiPrefs.Load().WebSearch
                ? "- 联网搜索：已开启（可用 web.search 查课本之外的网页资料；结果仅作参考，引用时注明来源）"
                : "- 联网搜索：已关闭（不要调用 web.search；若任务确实需要联网资料，请提示老师点输入框下方的「联网搜索」按钮开启）");
        }
        catch { /* 读取偏好失败不影响对话 */ }
        var taskBlock = includeTasks ? TaskPromptBlock(ctx.Session) : "";
        if (taskBlock.Length > 0) sb.Append(taskBlock);
        return sb.ToString().TrimEnd();
    }

    /// <summary>任务清单块：有未完成项时注入（对话变长被压缩后模型也不会忘记任务）。</summary>
    internal static string TaskPromptBlock(AgentSession session)
    {
        var tasks = session.Tasks;
        if (tasks is null || tasks.Count == 0) return "";
        var pending = tasks.Where(t => t.Status != "done" && t.Status != "blocked").ToList();
        if (pending.Count == 0) return "";
        var done = tasks.Count(t => t.Status == "done");
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine($"当前任务清单（已完成 {done}/{tasks.Count}；未全部完成前不要结束本轮，也不要转去做清单外的无关课件）：");
        foreach (var t in tasks)
        {
            var mark = t.Status == "done" ? "x" : t.Status == "blocked" ? "!" : " ";
            var st = t.Status == "done" ? "已完成" : t.Status == "blocked" ? "受阻" : t.Status == "doing" ? "进行中" : "待办";
            sb.AppendLine($"- [{mark}] {t.Title}（{st}）{(t.Note.Length > 0 ? "— " + t.Note : "")}");
        }
        return sb.ToString();
    }

    /// <summary>
    /// 组装发给模型的消息：系统提示 + （压缩摘要） + 未被压缩的全部可见消息。
    /// 不再按 40 条 / 3.2 万字硬裁剪——超出模型窗口前由 AgentContextCompressor 做摘要压缩。
    /// </summary>
    internal static List<AgentMessage> BuildModelMessages(string system, AgentSession session)
    {
        var list = new List<AgentMessage>
        {
            new() { Role = "system", Content = system },
        };
        var msgs = session.Messages;
        var start = Math.Max(0, Math.Min(session.ContextCompactedCount, msgs.Count));
        var summary = (session.ContextSummary ?? "").Trim();
        if (summary.Length > 0)
        {
            list.Add(new AgentMessage
            {
                Role = "system",
                Content = "【之前对话的压缩摘要（供继续任务参考；完整对话仍保留在会话记录中）】\n" + summary,
            });
        }
        for (var i = start; i < msgs.Count; i++)
        {
            var m = msgs[i];
            if (!m.Hidden) list.Add(m);
        }
        // 避免历史从孤立的 tool 结果开始（没有对应 assistant tool_calls）
        var firstData = summary.Length > 0 ? 2 : 1;
        while (firstData < list.Count && list[firstData].Role == "tool") list.RemoveAt(firstData);
        return list;
    }

    public sealed class ParsedTextCalls
    {
        public List<AgentToolCall> Calls { get; init; } = [];
        public string StrippedText { get; init; } = "";
    }

    /// <summary>只把关键产物（课件 / 讲评 / 讲题）展示给老师；渲染截图、教材裁图等中间产物不展示。</summary>
    public static bool IsKeyArtifact(string? kind) => kind is "deck" or "review" or "lecture";

    private static readonly Regex SpecialEndTokenRegex = new(
        @"<\|\s*(?:im_end|endoftext|endofmessage|eot_id)\s*\|>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>正文里是否疑似包含文本工具调用（用于原生工具模式的兜底判断）。</summary>
    public static bool LooksLikeTextToolCall(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return text.Contains("<tool_call>", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("```tool_call", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("```tool\n", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("```json-tool", StringComparison.OrdinalIgnoreCase) ||
               DsmlTagRegex.IsMatch(text) ||
               QwenXmlFunctionStartRegex.IsMatch(text);
    }

    // Qwen3-Coder / Qwen3.5 / Qwen4 的 XML 工具调用格式（<tool_call><function=name><parameter=key>值</parameter></function></tool_call>）。
    // 该系列模型已知偶发省略外层 <tool_call> 标签（仍闭合 </tool_call>），服务端解析不了时整段会落进正文。
    private static readonly Regex QwenXmlFunctionStartRegex = new(
        @"<\s*function\s*(?:=\s*|name\s*=\s*[""']?)[A-Za-z0-9_\.\-]+[""']?\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex QwenXmlFunctionBlockRegex = new(
        @"<\s*function\s*(?:=\s*|name\s*=\s*[""']?)[A-Za-z0-9_\.\-]+[""']?\s*>[\s\S]*?</function\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex QwenXmlParameterRegex = new(
        @"<parameter\s*(?:=\s*|name\s*=\s*[""']?)([A-Za-z0-9_\.\-]+)[""']?([^>]*)>([\s\S]*?)</parameter\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // DeepSeek 新模型的 DSML 工具调用标签（形如 <｜｜DSML｜｜ calls> / <｜｜DSML｜｜ invoke name="...">），
    // 兼容单/双竖线与全角/半角竖线。
    private static readonly Regex DsmlTagRegex = new(@"<\s*/?\s*[|｜]{1,2}\s*DSML\s*[|｜]{1,2}\s*\w+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const string DsmlCallsPattern =
        @"<\s*[|｜]{1,2}\s*DSML\s*[|｜]{1,2}\s*calls\s*>([\s\S]*?)<\s*/\s*[|｜]{1,2}\s*DSML\s*[|｜]{1,2}\s*calls\s*>";
    private const string DsmlInvokePattern =
        @"<\s*[|｜]{1,2}\s*DSML\s*[|｜]{1,2}\s*invoke\s+name\s*=\s*[""']([^""']+)[""'][^>]*>([\s\S]*?)<\s*/\s*[|｜]{1,2}\s*DSML\s*[|｜]{1,2}\s*invoke\s*>";
    private const string DsmlParamPattern =
        @"<\s*[|｜]{1,2}\s*DSML\s*[|｜]{1,2}\s*parameter\s+name\s*=\s*[""']([^""']+)[""']([^>]*)>([\s\S]*?)<\s*/\s*[|｜]{1,2}\s*DSML\s*[|｜]{1,2}\s*parameter\s*>";

    /// <summary>本地模型偶发的空回复（finish_reason=stop 且正文与工具调用都为空）可自动重试。</summary>
    public static bool IsEmptyReplyError(string error)
        => !string.IsNullOrEmpty(error) && error.Contains("没有返回内容", StringComparison.Ordinal);

    /// <summary>
    /// 残缺的文本工具调用尾巴：缺了 &lt;tool_call&gt;/&lt;function&gt; 开头，只剩 YAML 参数片段与
    /// &lt;/parameter&gt;/&lt;/function&gt;/&lt;/tool_call&gt; 闭合标签（Qwen/SGLang 偶发的畸形输出）。
    /// 这类文本不能当最终回答展示，也不能写进历史。
    /// </summary>
    public static bool LooksLikeMalformedToolText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.Contains("</tool_call>", StringComparison.OrdinalIgnoreCase)) return true;
        if (DsmlTagRegex.IsMatch(text)) return true;
        // 只剩 Qwen XML 的 <function=…> 开头 / 截断片段（调用没完整闭合）
        if (QwenXmlFunctionStartRegex.IsMatch(text)) return true;
        return text.Contains("</parameter>", StringComparison.OrdinalIgnoreCase) &&
               text.Contains("</function>", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 解析文本工具协议：```tool_call {json}``` / ```tool {json}``` /
    /// &lt;tool_call&gt;{json}&lt;/tool_call&gt; / Qwen XML（&lt;tool_call&gt;&lt;function=name&gt;&lt;parameter=k&gt;v&lt;/parameter&gt;&lt;/function&gt;&lt;/tool_call&gt;）。
    /// </summary>
    public static ParsedTextCalls ParseTextToolCalls(string raw)
    {
        var text = raw ?? "";
        var calls = new List<AgentToolCall>();
        text = Regex.Replace(text, @"```(?:tool_call|tool|json-tool)\s*\r?\n([\s\S]*?)```", m =>
        {
            var body = m.Groups[1].Value.Trim();
            if (TryAddCall(body, calls)) return "";
            if (TryAddXmlCall(body, calls)) return "";
            return m.Value;
        }, RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<tool_call>\s*([\s\S]*?)\s*</tool_call>", m =>
        {
            var body = m.Groups[1].Value.Trim();
            if (TryAddCall(body, calls)) return "";
            if (TryAddXmlCall(body, calls)) return "";
            return m.Value;   // 解析不了就保留原文，别悄悄吞掉
        }, RegexOptions.IgnoreCase);
        // Qwen3-Coder / Qwen3.5 / Qwen4 偶发省略外层 <tool_call>（只输出裸 <function=…>…</function>，或残留孤立 </tool_call>）：
        // 兜底解析裸 function 块并清理残留标签，避免整段 XML 被当成最终回答让任务停在半路。
        text = QwenXmlFunctionBlockRegex.Replace(text, m =>
        {
            var before = calls.Count;
            TryAddXmlCall(m.Value, calls);
            return calls.Count > before ? "" : m.Value;
        });
        if (calls.Count > 0)
            text = Regex.Replace(text, @"<\s*/?\s*tool_call\s*>", "", RegexOptions.IgnoreCase);
        // DeepSeek 新模型把工具调用按 DSML 格式写在正文里（<｜｜DSML｜｜ calls>…</｜｜DSML｜｜ calls>）
        text = Regex.Replace(text, DsmlCallsPattern, m =>
        {
            var body = m.Groups[1].Value;
            if (TryAddDsmlCalls(body, calls)) return "";
            return m.Value;
        }, RegexOptions.IgnoreCase);
        // 兼容没有外层 calls 包裹的裸 invoke 片段
        text = Regex.Replace(text, DsmlInvokePattern, m =>
        {
            var before = calls.Count;
            TryAddDsmlInvoke(m, calls);
            return calls.Count > before ? "" : m.Value;
        }, RegexOptions.IgnoreCase);
        if (calls.Count == 0)
        {
            // 有些模型会直接输出裸 JSON {"name":...,"arguments":...}
            var trimmed = text.Trim();
            if (trimmed.StartsWith("{") && trimmed.EndsWith("}") && trimmed.Contains("\"name\""))
            {
                if (TryAddCall(trimmed, calls)) text = "";
            }
        }
        return new ParsedTextCalls
        {
            Calls = calls,
            StrippedText = Regex.Replace(text, @"\n{3,}", "\n\n").Trim(),
        };
    }

    /// <summary>解析 Qwen 风格的 XML 工具调用：&lt;function=name&gt;&lt;parameter=key&gt;value&lt;/parameter&gt;&lt;/function&gt;。</summary>
    private static bool TryAddXmlCall(string body, List<AgentToolCall> calls)
    {
        if (string.IsNullOrEmpty(body) || body.IndexOf("<function", StringComparison.OrdinalIgnoreCase) < 0) return false;
        var added = false;
        foreach (Match fm in Regex.Matches(body,
            @"<function\s*(?:=\s*|name\s*=\s*[""']?)([A-Za-z0-9_\.\-]+)[""']?\s*>([\s\S]*?)</function>",
            RegexOptions.IgnoreCase))
        {
            var name = fm.Groups[1].Value.Trim();
            if (name.Length == 0) continue;
            var inner = fm.Groups[2].Value;
            var args = new JsonObject();
            foreach (Match pm in QwenXmlParameterRegex.Matches(inner))
            {
                var key = pm.Groups[1].Value.Trim();
                if (key.Length == 0) continue;
                var attrs = pm.Groups[2].Value ?? "";
                var val = pm.Groups[3].Value.Trim('\r', '\n');
                var strAttr = Regex.Match(attrs, @"string\s*=\s*[""'](true|false)[""']", RegexOptions.IgnoreCase);
                if (strAttr.Success && strAttr.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase))
                    args[key] = JsonValue.Create(val);
                else
                    args[key] = XmlParamValue(val);
            }
            calls.Add(new AgentToolCall
            {
                Id = "tc_" + Guid.NewGuid().ToString("N")[..8],
                Name = name,
                Arguments = AgentToolCall.NormalizeArguments(args.ToJsonString()),
            });
            added = true;
        }
        return added;
    }

    /// <summary>解析 DSML calls 块里的所有 invoke。</summary>
    private static bool TryAddDsmlCalls(string body, List<AgentToolCall> calls)
    {
        if (string.IsNullOrEmpty(body) || body.IndexOf("DSML", StringComparison.OrdinalIgnoreCase) < 0) return false;
        var added = false;
        foreach (Match im in Regex.Matches(body, DsmlInvokePattern, RegexOptions.IgnoreCase))
            if (TryAddDsmlInvoke(im, calls)) added = true;
        return added;
    }

    /// <summary>解析单个 DSML invoke：&lt;invoke name="工具名"&gt; + 若干 &lt;parameter name="键"&gt;值&lt;/parameter&gt;。</summary>
    private static bool TryAddDsmlInvoke(Match im, List<AgentToolCall> calls)
    {
        var name = im.Groups[1].Value.Trim();
        if (name.Length == 0) return false;
        var inner = im.Groups[2].Value;
        var args = new JsonObject();
        foreach (Match pm in Regex.Matches(inner, DsmlParamPattern, RegexOptions.IgnoreCase))
        {
            var key = pm.Groups[1].Value.Trim();
            if (key.Length == 0) continue;
            var attrs = pm.Groups[2].Value ?? "";
            var val = pm.Groups[3].Value.Trim('\r', '\n');
            var stringAttr = Regex.Match(attrs, @"string\s*=\s*[""'](true|false)[""']", RegexOptions.IgnoreCase);
            if (stringAttr.Success && stringAttr.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase))
                args[key] = JsonValue.Create(val);
            else
                args[key] = XmlParamValue(val);
        }
        calls.Add(new AgentToolCall
        {
            Id = "tc_" + Guid.NewGuid().ToString("N")[..8],
            Name = name,
            Arguments = AgentToolCall.NormalizeArguments(args.ToJsonString()),
        });
        return true;
    }

    /// <summary>裸 &lt;function=…&gt;（缺 &lt;tool_call&gt; 外壳）后遗留的孤立 &lt;/tool_call&gt; 闭合标签不直播也不留正文。</summary>
    private static string StripStrayClose(string t)
        => t.Contains("</tool_call>", StringComparison.OrdinalIgnoreCase)
            ? t.Replace("</tool_call>", "", StringComparison.OrdinalIgnoreCase)
            : t;

    private static JsonNode? XmlParamValue(string val)
    {
        var t = val.Trim();
        if (t == "true") return JsonValue.Create(true);
        if (t == "false") return JsonValue.Create(false);
        if (t.Length <= 16 && Regex.IsMatch(t, @"^-?(0|[1-9]\d{0,14})(\.\d+)?$"))
        {
            if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return JsonValue.Create(l);
            if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return JsonValue.Create(d);
        }
        if (t.Length > 0 && (t[0] == '{' || t[0] == '['))
        {
            try { return JsonNode.Parse(t); } catch { /* 当普通字符串传 */ }
        }
        return JsonValue.Create(val);
    }

    private static bool TryAddCall(string json, List<AgentToolCall> calls)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            if (name.Length == 0 && root.TryGetProperty("tool", out var tn) && tn.ValueKind == JsonValueKind.String)
                name = tn.GetString() ?? "";
            if (name.Length == 0) return false;
            string args = "{}";
            if (root.TryGetProperty("arguments", out var a) || root.TryGetProperty("args", out a) ||
                root.TryGetProperty("parameters", out a))
            {
                args = a.ValueKind == JsonValueKind.String ? a.GetString() ?? "{}" : a.GetRawText();
            }
            calls.Add(new AgentToolCall
            {
                Id = "tc_" + Guid.NewGuid().ToString("N")[..8],
                Name = name.Trim(),
                Arguments = string.IsNullOrWhiteSpace(args) ? "{}" : AgentToolCall.NormalizeArguments(args),
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 原生工具模式的流式正文过滤器：模型把 &lt;tool_call&gt;…&lt;/tool_call&gt; / ```tool_call``` 当正文输出时，
    /// 不把这段 XML 直播到对话框（同时保留调用前后的普通文字）；完整解析由 ParseTextToolCalls 负责。
    /// </summary>
    private sealed class ToolCallTextFilter
    {
        private readonly Action<string> _emit;
        private readonly StringBuilder _pending = new();
        private string _endMarker = "";
        private static readonly (string Start, string End)[] Markers =
        [
            ("<tool_call>", "</tool_call>"),
            ("<function", "</function>"),
            ("```tool_call", "```"),
            ("```json-tool", "```"),
            ("<｜｜DSML｜｜ calls>", "</｜｜DSML｜｜ calls>"),
            ("<｜DSML｜ calls>", "</｜DSML｜ calls>"),
            ("<|DSML| calls>", "</|DSML| calls>"),
        ];
        private const int TailKeep = 16;

        public ToolCallTextFilter(Action<string> emit) { _emit = emit; }

        public void Push(string chunk)
        {
            if (string.IsNullOrEmpty(chunk)) return;
            _pending.Append(chunk);
            Drain(false);
        }

        public void Flush() => Drain(true);

        private void Drain(bool final)
        {
            while (_pending.Length > 0)
            {
                var s = _pending.ToString();
                if (_endMarker.Length > 0)
                {
                    var endAt = s.IndexOf(_endMarker, StringComparison.OrdinalIgnoreCase);
                    if (endAt < 0)
                    {
                        _pending.Clear();
                        if (final) return;
                        // 只保留尾部一小段，可能是被拆开的结束标记前缀
                        var keep = Math.Min(s.Length, TailKeep);
                        _pending.Append(s[^keep..]);
                        return;
                    }
                    _pending.Clear();
                    _pending.Append(s[(endAt + _endMarker.Length)..]);
                    _endMarker = "";
                    continue;
                }

                var startAt = -1;
                var matchedEnd = "";
                foreach (var (start, end) in Markers)
                {
                    var at = s.IndexOf(start, StringComparison.OrdinalIgnoreCase);
                    if (at >= 0 && (startAt < 0 || at < startAt)) { startAt = at; matchedEnd = end; }
                }
                if (startAt >= 0)
                {
                    if (startAt > 0)
                    {
                        var prefix = StripStrayClose(s[..startAt]);
                        if (prefix.Length > 0) _emit(prefix);
                    }
                    _pending.Clear();
                    _pending.Append(s[startAt..]);
                    _endMarker = matchedEnd;
                    continue;
                }
                if (s.Contains("</tool_call>", StringComparison.OrdinalIgnoreCase))
                {
                    s = StripStrayClose(s);
                    _pending.Clear();
                    _pending.Append(s);
                    if (s.Length == 0) return;
                    continue;
                }
                if (final)
                {
                    _emit(s);
                    _pending.Clear();
                    return;
                }
                // 末尾可能是被拆开的开始标记前缀：先压住不发，等下一块拼起来再判断
                var hold = 0;
                foreach (var (start, _) in Markers)
                {
                    for (var len = Math.Min(start.Length - 1, s.Length); len > 0; len--)
                    {
                        if (s.EndsWith(start[..len], StringComparison.OrdinalIgnoreCase)) { hold = Math.Max(hold, len); break; }
                    }
                }
                var emitLen = s.Length - hold;
                if (emitLen > 0)
                {
                    _emit(s[..emitLen]);
                    _pending.Clear();
                    _pending.Append(s[emitLen..]);
                }
                return;
            }
        }
    }

    private static string PreviewArgs(string args)
    {
        if (string.IsNullOrWhiteSpace(args)) return "{}";
        var one = args.Replace("\r", " ").Replace("\n", " ");
        return one.Length <= 300 ? one : one[..300] + "…";
    }

    private static string SerializeToolResult(ToolResult tr)
    {
        var json = AgentJson.ToJson(tr);
        const int max = 16000;
        return json.Length <= max ? json : json[..max] + "\n…（结果过长已截断）";
    }
}
