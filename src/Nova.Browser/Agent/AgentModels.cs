using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Nova.Browser.Agent;

/// <summary>Agent JSON 序列化统一选项：camelCase、忽略 null、中文不转义。</summary>
public static class AgentJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        AllowTrailingCommas = true,
    };

    public static string ToJson(object? value) => JsonSerializer.Serialize(value, Options);
}

/// <summary>一次工具调用（与 OpenAI tool_calls 结构对齐）。</summary>
public sealed class AgentToolCall
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "";

    /// <summary>
    /// 规整模型给出的工具参数：有些模型会把参数再包一层 {"arguments": {...}} 或 {"arguments": "{...}"}，
    /// 导致下游取不到 query / path 等字段；这里剥掉多余的一层（最多两层），其它内容保持原样。
    /// </summary>
    public static string NormalizeArguments(string? raw)
    {
        var cur = (raw ?? "").Trim();
        if (cur.Length == 0) return "{}";
        for (var i = 0; i < 2; i++)
        {
            try
            {
                using var doc = JsonDocument.Parse(cur);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) break;
                if (root.EnumerateObject().Count() != 1) break;
                if (!root.TryGetProperty("arguments", out var inner)) break;
                if (inner.ValueKind == JsonValueKind.Object)
                {
                    cur = inner.GetRawText();
                    continue;
                }
                if (inner.ValueKind == JsonValueKind.String)
                {
                    var s = (inner.GetString() ?? "").Trim();
                    if (s.StartsWith("{") && s.EndsWith("}")) { cur = s; continue; }
                }
                break;
            }
            catch { break; }
        }
        return cur;
    }
}

/// <summary>会话里的一条消息；role = user / assistant / tool / system。</summary>
public sealed class AgentMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Role { get; set; } = "user";
    public string Content { get; set; } = "";
    /// <summary>思考过程：只展示，不回灌模型上下文。</summary>
    public string Reasoning { get; set; } = "";
    public List<AgentToolCall>? ToolCalls { get; set; }
    public string ToolCallId { get; set; } = "";
    public string Name { get; set; } = "";
    public string ChangeSetId { get; set; } = "";
    public string CreatedAt { get; set; } = DateTime.Now.ToString("O");
    public bool Hidden { get; set; }
    /// <summary>图片等附件（文件存 DataRoot/agent/attachments，消息里只存引用元数据）。</summary>
    public List<AgentAttachment>? Attachments { get; set; }
}

/// <summary>一条会话附件（目前只有图片）：原图与缩略图按相对 DataRoot 的路径引用。</summary>
public sealed class AgentAttachment
{
    public string Id { get; set; } = "a_" + Guid.NewGuid().ToString("N")[..12];
    public string Kind { get; set; } = "image";
    public string Name { get; set; } = "";
    public string Mime { get; set; } = "image/png";
    /// <summary>原图相对路径（相对 App.DataRoot，如 agent/attachments/s_xxx/a_xxx.png）。</summary>
    public string Path { get; set; } = "";
    /// <summary>缩略图相对路径（PNG；没有则空）。</summary>
    public string Thumb { get; set; } = "";
    public long Size { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

/// <summary>任务清单里的一项（多步骤 / 多份课件任务用）；status = todo / doing / done / blocked。</summary>
public sealed class AgentTaskItem
{
    public string Id { get; set; } = "t_" + Guid.NewGuid().ToString("N")[..8];
    public string Title { get; set; } = "";
    public string Status { get; set; } = "todo";
    public string Note { get; set; } = "";
}

/// <summary>一个对话会话；scope=courseware 时按课件路径共享。</summary>
public sealed class AgentSession
{
    public string Id { get; set; } = "s_" + Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = "新会话";
    public string Scope { get; set; } = "global";
    public string CoursewarePath { get; set; } = "";
    public string WorkspacePath { get; set; } = "";
    public string EndpointBase { get; set; } = "";
    public string Model { get; set; } = "";
    public string CreatedAt { get; set; } = DateTime.Now.ToString("O");
    public string UpdatedAt { get; set; } = DateTime.Now.ToString("O");
    /// <summary>最近一轮结束状态：ok / error / stopped（空=还没跑过），对话列表用来标错。</summary>
    public string LastStatus { get; set; } = "";
    /// <summary>最近一次模型请求实际使用的上下文 token 数（来自 usage；0=还没测过，用估算）</summary>
    public int ContextUsedTokens { get; set; }
    public List<AgentMessage> Messages { get; set; } = [];
    /// <summary>当前任务清单（多份课件等任务）：会常驻系统提示，避免对话变长后模型忘记任务。</summary>
    public List<AgentTaskItem> Tasks { get; set; } = [];
    /// <summary>上下文压缩摘要：早期消息交给模型整理成摘要，之后请求只发「系统提示 + 摘要 + 最近一段原文」；完整消息仍在 Messages 里供界面回看。</summary>
    public string ContextSummary { get; set; } = "";
    /// <summary>Messages 里前 N 条已压缩进 ContextSummary（不再发给模型）。</summary>
    public int ContextCompactedCount { get; set; }
}

/// <summary>对话管理列表里的一份会话摘要（不把整段消息发给前端）。</summary>
public sealed class AgentSessionSummary
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Scope { get; set; } = "";
    public string CoursewarePath { get; set; } = "";
    public string WorkspacePath { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public int MessageCount { get; set; }
    public bool IsEmpty { get; set; }
    public string Status { get; set; } = "";
}

public sealed class AgentArtifact
{
    public string Kind { get; set; } = "deck";
    public string Path { get; set; } = "";
    public string Title { get; set; } = "";
}

/// <summary>工具统一返回（成功与否看 Ok，不靠文字猜）。</summary>
public sealed class ToolResult
{
    public bool Ok { get; set; }
    public string Summary { get; set; } = "";
    public JsonNode? Data { get; set; }
    public string Error { get; set; } = "";
    public List<AgentArtifact>? Artifacts { get; set; }

    public static ToolResult Success(string summary, JsonNode? data = null, List<AgentArtifact>? artifacts = null)
        => new() { Ok = true, Summary = summary, Data = data, Artifacts = artifacts };

    public static ToolResult Fail(string error, string? summary = null)
        => new() { Ok = false, Error = error, Summary = summary ?? error };
}

/// <summary>宿主窗口（整课课件 / 编辑器 / 课件库 / 浏览器）提供给 Agent 的能力。</summary>
public interface IAgentHost
{
    string Scope { get; }
    string? CoursewarePath { get; }
    string CoursewareTitle { get; }
    string SelectedPage { get; }
    Task<string> GetCurrentYamlAsync(CancellationToken ct);
    Task<AgentApplyOutcome> ApplyYamlAsync(string yaml, string source, string note, CancellationToken ct);
    /// <summary>把模型直写的 yaml 当新课件装配保存（不覆盖当前已打开的课件）。</summary>
    Task<AgentApplyOutcome> GenerateYamlAsync(string yaml, string source, string note, CancellationToken ct);
    Task<AgentApplyOutcome> RevertAsync(string? checkpointId, CancellationToken ct);
    /// <summary>把当前窗口的修改目标切换到指定课件（整课窗口选中并加载 / 编辑器切换文件 / 课件库打开编辑器）。</summary>
    Task<AgentApplyOutcome> OpenCoursewareAsync(string path, CancellationToken ct);
    /// <summary>通过对话区确认卡向老师要一次高风险确认；返回 allow / always / trust / deny。</summary>
    Task<string> ConfirmAsync(string tool, string action, string summary, string risk, CancellationToken ct);
    /// <summary>打开课堂播放器并定位到指定页（1 起）；返回错误说明，空串=已打开。</summary>
    Task<string> PlayAsync(int page, CancellationToken ct);
}

/// <summary>可选能力：宿主窗口能接收 Agent 的实时过程事件（草稿流式直播 / 正在改哪一页）时实现它。</summary>
public interface IAgentLiveHost
{
    void OnAgentLive(JsonObject ev);
}

/// <summary>当前播放页的题面与答案（课堂讲评：模型据此批改学生解答）。</summary>
public sealed class AgentPageInfo
{
    public int Page { get; init; }
    public string Title { get; init; } = "";
    public string Question { get; init; } = "";
    public string Answer { get; init; } = "";
    public string Context { get; init; } = "";
}

/// <summary>可选能力：宿主（课堂播放器）能提供当前播放页的题目与答案上下文。</summary>
public interface IAgentPageContextHost
{
    AgentPageInfo CurrentPageInfo { get; }
}

/// <summary>可选能力：宿主（课堂播放器）能直接播放临时讲评课件（不写入课件库，讲完可返回原课件原页）。</summary>
public interface IAgentReviewHost
{
    /// <summary>在当前播放器内播放一份临时讲评课件；返回错误说明，空串=已播放。</summary>
    Task<string> PlayReviewFileAsync(string htmlPath, string title, CancellationToken ct);
}

/// <summary>可选能力：宿主声明本轮对话发送云端模型时无需弹确认卡（课堂讲评：手写解题截图几乎不含隐私）。</summary>
public interface IAgentCloudPolicy
{
    bool SkipCloudModelGate { get; }
}

/// <summary>可选能力：宿主（课堂播放器）能按动作翻页 / 跳到指定页（配合 sleep 做定时翻页）。</summary>
public interface IAgentPlaybackHost
{
    /// <summary>action = next / prev / first / last / goto（goto 用 page，从 1 开始）；返回结果说明，非空即给模型看的结果（失败时以"无法/失败/超出"开头）。</summary>
    Task<string> PlaybackAsync(string action, int page, CancellationToken ct);
}

public sealed class AgentApplyOutcome
{
    public bool Ok { get; init; }
    public string Path { get; init; } = "";
    public string Error { get; init; } = "";
}

public sealed class AgentModelConfig
{
    public string BaseUrl { get; init; } = "";
    public string Model { get; init; } = "";
    public string Label { get; init; } = "";

    public static AgentModelConfig FromSettings()
    {
        var baseUrl = (AppSettings.LlmBaseUrl ?? "").Trim();
        if (baseUrl.Length == 0) baseUrl = "http://127.0.0.1:8000/v1";
        baseUrl = baseUrl.TrimEnd('/');
        // 老师上次选过的模型（跨窗口 / 重启沿用）；对应的端点已被删掉时回退到默认本地模型
        var prefs = AgentUiPrefs.Load();
        var selBase = (prefs.SelectedModelBaseUrl ?? "").Trim().TrimEnd('/');
        var selModel = (prefs.SelectedModelId ?? "").Trim();
        if (selBase.Length > 0 && selModel.Length > 0)
        {
            var known = string.Equals(selBase, baseUrl, StringComparison.OrdinalIgnoreCase) ||
                        (AppSettings.LlmEndpoints ?? []).Any(e =>
                            string.Equals((e.BaseUrl ?? "").Trim().TrimEnd('/'), selBase, StringComparison.OrdinalIgnoreCase));
            if (known)
            {
                return new AgentModelConfig
                {
                    BaseUrl = selBase,
                    Model = selModel,
                    Label = string.IsNullOrWhiteSpace(prefs.SelectedModelLabel) ? selBase : prefs.SelectedModelLabel.Trim(),
                };
            }
        }
        return new AgentModelConfig
        {
            BaseUrl = baseUrl,
            Model = (AppSettings.LlmModel ?? "").Trim(),
            Label = "Nova 本地 AI",
        };
    }

    public LlmEndpoint ToEndpoint() => new() { Name = Label, BaseUrl = BaseUrl, Model = Model };
}

/// <summary>事件构造器：宿主发给 WebView2 对话区的事件统一走这里。</summary>
public static class AgentEvents
{
    private static JsonObject E(string type) => new() { ["type"] = type };

    public static JsonObject RunStart(string runId, string sessionId)
    {
        var e = E("run_start"); e["runId"] = runId; e["sessionId"] = sessionId; return e;
    }

    public static JsonObject Delta(string text)
    {
        var e = E("delta"); e["text"] = text; return e;
    }

    /// <summary>丢弃当前正在流式显示的助手气泡（模型输出的是残缺工具调用片段，不应当成回答展示）。</summary>
    public static JsonObject DiscardDelta()
    {
        var e = E("discard_delta"); return e;
    }

    public static JsonObject ReasoningDelta(string text)
    {
        var e = E("reasoning_delta"); e["text"] = text; return e;
    }

    public static JsonObject ToolStart(string callId, string name, string brief, string argsPreview)
    {
        var e = E("tool_start");
        e["callId"] = callId; e["name"] = name; e["brief"] = brief; e["argsPreview"] = argsPreview;
        return e;
    }

    public static JsonObject ToolDone(string callId, string name, bool ok, string summary, List<AgentArtifact>? artifacts = null)
    {
        var e = E("tool_done");
        e["callId"] = callId; e["name"] = name; e["ok"] = ok; e["summary"] = summary;
        if (artifacts is { Count: > 0 })
        {
            var arr = new JsonArray();
            foreach (var a in artifacts)
                arr.Add(new JsonObject { ["kind"] = a.Kind, ["path"] = a.Path, ["title"] = a.Title });
            e["artifacts"] = arr;
        }
        return e;
    }

    public static JsonObject ChangeSet(string id, string source, IReadOnlyList<(string Page, string Kind, string Summary)> items,
        string status, string checkpointId = "", bool canRevert = true)
    {
        var e = E("changeset");
        e["id"] = id; e["source"] = source; e["status"] = status; e["checkpointId"] = checkpointId; e["canRevert"] = canRevert;
        var arr = new JsonArray();
        foreach (var (page, kind, summary) in items)
            arr.Add(new JsonObject { ["pageTitle"] = page, ["kind"] = kind, ["summary"] = summary });
        e["items"] = arr;
        return e;
    }

    public static JsonObject GatePending(string permitId, string tool, string action, string summary, string risk)
    {
        var e = E("gate_pending");
        e["permitId"] = permitId; e["tool"] = tool; e["action"] = action;
        e["summary"] = summary; e["risk"] = risk;
        e["options"] = new JsonArray("allow", "always", "trust", "deny");
        return e;
    }

    public static JsonObject GateDone(string permitId, string decision)
    {
        var e = E("gate_done"); e["permitId"] = permitId; e["decision"] = decision; return e;
    }

    public static JsonObject Ask(string question, IReadOnlyList<string>? options = null)
    {
        var e = E("ask");
        e["question"] = question;
        var arr = new JsonArray();
        if (options is not null)
            foreach (var o in options) arr.Add(o);
        e["options"] = arr;
        return e;
    }

    public static JsonObject Artifact(string kind, string path, string title)
    {
        var e = E("artifact"); e["kind"] = kind; e["path"] = path; e["title"] = title; return e;
    }

    /// <summary>任务清单数组（事件与历史恢复共用）。</summary>
    public static JsonArray TaskArray(IReadOnlyList<AgentTaskItem> tasks)
    {
        var arr = new JsonArray();
        foreach (var t in tasks)
        {
            arr.Add(new JsonObject
            {
                ["id"] = t.Id, ["title"] = t.Title, ["status"] = t.Status, ["note"] = t.Note,
            });
        }
        return arr;
    }

    public static JsonObject TaskUpdate(IReadOnlyList<AgentTaskItem> tasks)
    {
        var e = E("task_update");
        e["tasks"] = TaskArray(tasks);
        return e;
    }

    public static JsonObject Error(string message)
    {
        var e = E("error"); e["message"] = message; return e;
    }

    /// <summary>上下文已压缩（自动 / 手动）：removed=本次压缩条数，totalCompacted=累计压缩条数，kept=保留原文条数。</summary>
    public static JsonObject ContextCompressed(int removed, int totalCompacted, int kept, int summaryChars)
    {
        var e = E("context_compressed");
        e["removed"] = removed; e["totalCompacted"] = totalCompacted; e["kept"] = kept; e["summaryChars"] = summaryChars;
        return e;
    }

    public static JsonObject RunEnd(string runId, string status, long elapsedMs)
    {
        var e = E("run_end"); e["runId"] = runId; e["status"] = status; e["elapsedMs"] = elapsedMs; return e;
    }

    /// <summary>实时过程事件（不进入会话记录）：如草稿流式直播 draft_start/draft_delta/draft_done、检查中、正在改第几页。</summary>
    public static JsonObject Live(string kind, JsonObject? fields = null)
    {
        var e = E("live");
        e["kind"] = kind;
        if (fields is not null)
        {
            foreach (var kv in fields.ToList())
            {
                var v = kv.Value?.DeepClone();
                fields.Remove(kv.Key);
                e[kv.Key] = v;
            }
        }
        return e;
    }
}
