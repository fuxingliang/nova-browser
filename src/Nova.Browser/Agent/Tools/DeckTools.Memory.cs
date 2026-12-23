using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser.Agent.Tools;

/// <summary>长期记忆工具（memory.read / memory.write / memory.compact）：模型自主沉淀老师偏好与教学经验。</summary>
public static partial class DeckTools
{
    public static void RegisterMemory(ToolRegistry r)
    {
        r.Register(MemoryRead());
        r.Register(MemoryWrite());
        r.Register(MemoryCompact());
    }

    private static JsonObject MemoryEntryJson(AgentMemoryEntry e)
    {
        var tags = new JsonArray();
        foreach (var t in e.Tags) tags.Add(t);
        return new JsonObject
        {
            ["id"] = e.Id,
            ["content"] = e.Content,
            ["tags"] = tags,
            ["createdAt"] = e.CreatedAt,
            ["updatedAt"] = e.UpdatedAt,
            ["uses"] = e.Uses,
        };
    }

    private static AgentTool MemoryRead() => new()
    {
        Name = "memory.read",
        Brief = "查询长期记忆",
        Description = "查询跨课件沉淀的长期记忆（老师偏好、反复有效的教学经验 / 避坑规则）。query 关键词（空格分隔）可选，tags 可选过滤（如 七年级 / 数学 / 新授课 / 定义卡 / 版面），limit 默认 8（最多 50）。不传 query 且不传 tags 时返回最近更新的记忆。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["query"] = new JsonObject { ["type"] = "string", ["description"] = "可选：关键词（空格分隔）" },
                ["tags"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "可选：标签过滤（命中任一即可）",
                },
                ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "最多返回条数，默认 8（最多 50）" },
            },
            ["additionalProperties"] = true,
        },
        Handler = (_, args, _) =>
        {
            var query = GetStr(args, "query", "").Trim();
            var tags = GetStringArray(args, "tags");
            var limit = Math.Clamp(GetInt(args, "limit", 8), 1, 50);
            var list = AgentMemoryStore.Search(query, tags, limit);
            if (list.Count > 0)
            {
                AgentMemoryStore.Touch(list.Select(e => e.Id));
                foreach (var e in list) e.Uses++;
            }
            var total = AgentMemoryStore.Load().Count;
            var arr = new JsonArray();
            foreach (var e in list) arr.Add(MemoryEntryJson(e));
            var filters = new JsonObject();
            if (query.Length > 0) filters["query"] = query;
            var tagArr = new JsonArray();
            foreach (var t in tags) tagArr.Add(t);
            if (tagArr.Count > 0) filters["tags"] = tagArr;
            var data = new JsonObject
            {
                ["total"] = total,
                ["count"] = list.Count,
                ["filters"] = filters,
                ["entries"] = arr,
            };
            var summary = query.Length == 0 && tagArr.Count == 0
                ? $"最近 {list.Count} 条长期记忆（共 {total} 条）"
                : $"命中 {list.Count} 条长期记忆（共 {total} 条）";
            if (list.Count == 0 && total > 0 && (query.Length > 0 || tagArr.Count > 0))
                summary += "；可换关键词或不传 query 查看最近记忆";
            return Task.FromResult(ToolResult.Success(summary, data));
        },
    };

    private static AgentTool MemoryWrite() => new()
    {
        Name = "memory.write",
        Brief = "写入长期记忆",
        Description = "把可复用的教学经验或老师偏好写入长期记忆（跨课件有效；自动去重；单条 ≤6000 字，标签 ≤16 个，最多 1000 条 / 20 万字，超出预算会把最久未用的旧条目归档到 memory-archive.jsonl）。content 必填；tags 可选（年级 / 学科 / 课型 / 主题）；id 可选=更新已有条目。不要记一次性课题数据、密钥或隐私。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["content"] = new JsonObject { ["type"] = "string", ["description"] = "要记住的可复用经验 / 偏好（≤6000 字）" },
                ["tags"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "可选：标签（年级 / 学科 / 课型 / 主题，≤16 个）",
                },
                ["id"] = new JsonObject { ["type"] = "string", ["description"] = "可选：更新已有记忆条目的 id" },
            },
            ["required"] = new JsonArray("content"),
            ["additionalProperties"] = true,
        },
        Handler = (_, args, _) =>
        {
            var content = GetStr(args, "content", "").Trim();
            if (content.Length == 0) return Task.FromResult(ToolResult.Fail("缺少 content（要记住的经验）"));
            var tags = GetStringArray(args, "tags");
            var id = GetStr(args, "id", "").Trim();
            var (entry, created, archived) = AgentMemoryStore.Write(content, tags, id);
            var total = AgentMemoryStore.Load().Count;
            var data = new JsonObject
            {
                ["id"] = entry.Id,
                ["created"] = created,
                ["archived"] = archived,
                ["total"] = total,
                ["entry"] = MemoryEntryJson(entry),
            };
            var summary = created
                ? $"已记住（{entry.Id}），长期记忆共 {total} 条"
                : $"已更新长期记忆（{entry.Id}），共 {total} 条";
            if (archived > 0) summary += $"（超出预算，已归档 {archived} 条旧记忆）";
            return Task.FromResult(ToolResult.Success(summary, data));
        },
    };

    private static AgentTool MemoryCompact() => new()
    {
        Name = "memory.compact",
        Brief = "压缩合并长期记忆",
        Description = "把较旧 / 较少使用的长期记忆交给模型合并压缩成更少的可复用经验；原条目归档到 memory-archive.jsonl 后从活跃记忆移除。可选 ids 指定条目、count 选最久未用条数（默认 30，最多 100）、maxResult 压缩后最多保留条数（默认 6，最多 20）、instruction 额外要求。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["ids"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "可选：指定要压缩的记忆 id 列表",
                },
                ["count"] = new JsonObject { ["type"] = "integer", ["description"] = "不传 ids 时：取最久未用的多少条，默认 30" },
                ["maxResult"] = new JsonObject { ["type"] = "integer", ["description"] = "压缩后最多保留几条，默认 6" },
                ["instruction"] = new JsonObject { ["type"] = "string", ["description"] = "可选：额外压缩要求" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var all = AgentMemoryStore.Load();
            if (all.Count < 2)
                return ToolResult.Success("长期记忆不足 2 条，无需压缩", new JsonObject { ["compacted"] = 0, ["kept"] = 0 });
            var ids = GetStringArray(args, "ids");
            List<AgentMemoryEntry> pick;
            if (ids.Count > 0)
            {
                var set = ids.Select(x => x.Trim()).Where(x => x.Length > 0).ToHashSet(StringComparer.Ordinal);
                pick = all.Where(e => set.Contains(e.Id)).ToList();
            }
            else
            {
                var count = Math.Clamp(GetInt(args, "count", 30), 2, 100);
                pick = all.OrderBy(e => e.Uses).ThenBy(e => e.UpdatedAt, StringComparer.Ordinal).Take(count).ToList();
            }
            if (pick.Count < 2) return ToolResult.Fail("至少需要选中 2 条记忆才能压缩");
            // 控制送模型的总字数（约 2.4 万字），避免本地模型上下文溢出
            var used = 0;
            var bounded = new List<(AgentMemoryEntry Entry, string Text)>();
            foreach (var e in pick)
            {
                var text = e.Content.Length > 4000 ? e.Content[..4000] + "…" : e.Content;
                if (bounded.Count > 0 && used + text.Length > 24000) break;
                bounded.Add((e, text));
                used += text.Length;
            }
            if (bounded.Count < 2) return ToolResult.Fail("选中的记忆过长或过少，请缩小 ids / count 后再压缩");
            var compactSet = bounded.Select(x => x.Entry).ToList();
            var maxResult = Math.Clamp(GetInt(args, "maxResult", 6), 1, 20);
            var instruction = GetStr(args, "instruction", "").Trim();
            var prompt = new StringBuilder();
            prompt.AppendLine($"请把下面的长期记忆条目合并压缩成最多 {maxResult} 条可复用的教学经验 / 老师偏好。");
            prompt.AppendLine("要求：保留所有不同的关键事实、偏好与避坑规则；去掉重复、过时、互相矛盾的旧表述和一次性细节；不要编造；用简洁中文；每条一行（以「- 」开头），不要编号和解释。");
            if (instruction.Length > 0) prompt.AppendLine("额外要求：" + instruction);
            prompt.AppendLine("待压缩条目：");
            foreach (var (e, text) in bounded)
            {
                var tagStr = e.Tags.Count > 0 ? " [" + string.Join("、", e.Tags) + "]" : "";
                prompt.AppendLine($"- ({e.Id}){tagStr} {text}");
            }
            prompt.AppendLine("只输出合并后的条目文本（每行一条，以「- 」开头），不要输出其它内容。");
            var cfg = ctx.Model;
            var model = cfg.Model.Length > 0 ? cfg.Model : (AppSettings.LlmModel.Length > 0 ? AppSettings.LlmModel : "local");
            var (reply, err) = await LlmClient.ChatAsync(prompt.ToString(), model, ct, cfg.ToEndpoint(),
                "你是 Nova 长期记忆整理助手。只输出合并后的条目文本。",
                AppSettings.NormalizeMaxOutputTokens(AppSettings.LlmMaxOutputTokens), null, completeOutput: false);
            if (reply is null) return ToolResult.Fail("压缩记忆调用模型失败：" + err);

            var lines = new List<string>();
            foreach (var raw in reply.Replace("\r", "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                line = line.TrimStart('-', '•', '·', '*', ' ');
                if (line.Length >= 3 && char.IsDigit(line[0]))
                {
                    var sep = line.IndexOfAny(['.', '、', '）', ')']);
                    if (sep > 0 && sep <= 3) line = line[(sep + 1)..].Trim();
                }
                if (line.Length == 0) continue;
                if (!lines.Contains(line)) lines.Add(line);
                if (lines.Count >= maxResult) break;
            }
            if (lines.Count == 0) return ToolResult.Fail("模型没有返回可用的压缩记忆");

            var tags = compactSet.SelectMany(e => e.Tags).Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(AgentMemoryStore.MaxTags).ToList();
            AgentMemoryStore.Archive(compactSet, "compact");
            var removed = AgentMemoryStore.RemoveMany(compactSet.Select(e => e.Id));
            var createdIds = new JsonArray();
            foreach (var line in lines)
            {
                var (entry, _, _) = AgentMemoryStore.Write(line, tags);
                createdIds.Add(entry.Id);
            }
            var data = new JsonObject
            {
                ["compacted"] = removed,
                ["kept"] = createdIds.Count,
                ["entryIds"] = createdIds,
                ["archived"] = compactSet.Count,
            };
            return ToolResult.Success($"已压缩 {removed} 条旧记忆 → {createdIds.Count} 条（原条目已归档到 memory-archive.jsonl）", data);
        },
    };
}
