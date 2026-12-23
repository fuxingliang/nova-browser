using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser.Agent;

/// <summary>工具执行上下文：宿主窗口、会话、权限闸、事件出口、当前模型配置。</summary>
public sealed class AgentToolContext
{
    public required IAgentHost Host { get; init; }
    public required AgentSession Session { get; init; }
    public required AgentGate Gate { get; init; }
    public required Action<JsonObject> Emit { get; init; }
    public required AgentModelConfig Model { get; init; }
    public string RunId { get; init; } = "";

    public string? CoursewarePath => Host.CoursewarePath;
    public string CoursewareTitle => Host.CoursewareTitle;
    public string SelectedPage => Host.SelectedPage;
}

/// <summary>一个工具：schema 给模型看，Handler 执行并返回结构化结果。</summary>
public sealed class AgentTool
{
    public required string Name { get; init; }
    public required string Brief { get; init; }
    public required string Description { get; init; }
    public JsonObject Parameters { get; init; } = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(),
        ["additionalProperties"] = true,
    };
    public required Func<AgentToolContext, JsonElement, CancellationToken, Task<ToolResult>> Handler { get; init; }
}

public sealed class ToolRegistry
{
    private readonly Dictionary<string, AgentTool> _tools = new(StringComparer.OrdinalIgnoreCase);

    public void Register(AgentTool tool)
    {
        if (string.IsNullOrWhiteSpace(tool.Name)) throw new ArgumentException("tool name required");
        _tools[tool.Name] = tool;
    }

    public AgentTool? Find(string name)
        => _tools.TryGetValue(name ?? "", out var t) ? t : null;

    public IReadOnlyCollection<AgentTool> All => _tools.Values;

    /// <summary>OpenAI tools 数组（原生 tool calling 时下发）。</summary>
    public JsonArray Definitions()
    {
        var arr = new JsonArray();
        foreach (var t in _tools.Values)
        {
            arr.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    // 原生 function.name 不允许 '.'（DeepSeek 等会 400），下发时编码成 '__'，响应里再还原
                    ["name"] = AgentLlmClient.EncodeToolName(t.Name),
                    ["description"] = t.Description,
                    ["parameters"] = t.Parameters.DeepClone(),
                },
            });
        }
        return arr;
    }

    /// <summary>给文本工具协议用的工具清单（系统提示里列出来）。</summary>
    public string CatalogText()
    {
        var lines = new List<string>();
        foreach (var t in _tools.Values)
        {
            var props = "";
            if (t.Parameters["properties"] is JsonObject p && p.Count > 0)
                props = " 参数: " + string.Join(", ", p.Select(kv => kv.Key));
            lines.Add($"- {t.Name}：{t.Description}{props}");
        }
        return string.Join("\n", lines);
    }
}
