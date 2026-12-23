using System.Text.Json.Nodes;

namespace Nova.Browser.Agent.Tools;

/// <summary>联网搜索工具：用现有 DeepSeek Search API（WebResearch）查网页资料，再交给当前模型整理。</summary>
public static partial class DeckTools
{
    public static void RegisterWeb(ToolRegistry r) => r.Register(WebSearchTool());

    private static AgentTool WebSearchTool() => new()
    {
        Name = "web.search",
        Brief = "联网搜索（需开启联网搜索按钮）",
        Description = "用 DeepSeek 搜索 API 联网查网页资料，返回摘要（每条约 700 字，最多 6 条）与来源列表（标题 / 站点 / 日期 / 网址）。适合查新课标、时事素材、课外习题、教学拓展等课本之外的信息；教材原文仍优先用 textbook.lookup。需要老师在输入框下方的「联网搜索」按钮打开（默认关闭，未开启会报错）；搜索结果是参考，引用时注明来源，不要照抄。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["query"] = new JsonObject { ["type"] = "string", ["description"] = "搜索关键词（简洁具体，如「七年级 有理数 相反数 教学设计」）" },
                ["topic"] = new JsonObject { ["type"] = "string", ["description"] = "可选：原始课题 / 问题（帮助搜索接口理解意图，默认同 query）" },
            },
            ["required"] = new JsonArray("query"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            if (!AgentUiPrefs.Load().WebSearch)
                return ToolResult.Fail("联网搜索未开启：请老师点输入框下方的「联网搜索」按钮开启后再试（默认关闭）。");
            var query = GetStr(args, "query", "").Trim();
            if (query.Length == 0) return ToolResult.Fail("缺少 query（要搜索的关键词）");
            if (query.Length > 160) query = query[..160];
            var topic = GetStr(args, "topic", "").Trim();
            if (topic.Length == 0) topic = query;
            if (topic.Length > 128) topic = topic[..128];
            var ep = WebResearch.DeepSeekEndpoint();
            if (ep is null)
                return ToolResult.Fail("未配置 DeepSeek 服务或 Key：请到「设置 → 模型服务」添加 https://api.deepseek.com/v1 并填 Key 后再开启联网搜索。");
            var res = await WebResearch.SearchAsync(ep.Value.BaseUrl, ep.Value.Key, query, topic, ct);
            if (res.Error.Length > 0)
                return ToolResult.Fail(res.Error);
            var sources = new JsonArray();
            foreach (var s in res.Sources)
                sources.Add(new JsonObject
                {
                    ["title"] = s.Title,
                    ["site"] = s.Site,
                    ["date"] = s.Date,
                    ["url"] = s.Url,
                });
            var data = new JsonObject
            {
                ["query"] = query,
                ["brief"] = res.Brief,
                ["sources"] = sources,
                ["found"] = res.Found,
                ["used"] = res.Used,
            };
            return ToolResult.Success($"联网搜索「{query}」：找到 {res.Found} 条，引用 {res.Used} 条来源", data);
        },
    };
}
