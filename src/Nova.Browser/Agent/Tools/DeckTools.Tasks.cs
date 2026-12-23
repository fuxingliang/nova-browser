using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser.Agent.Tools;

/// <summary>任务清单工具：多步骤 / 多份课件任务时让模型维护进度，清单常驻系统提示与对话区。</summary>
public static partial class DeckTools
{
    private static AgentTool TaskSet() => new()
    {
        Name = "task.set",
        Brief = "更新任务清单",
        Description = "创建或更新任务清单（整体替换，建议一次传入完整清单）：多步骤任务（如「补齐某章缺失的多个课时」「一次生成 / 修改多份课件」）先建清单，每完成一项立即把状态改为 done；全部完成后才能给最终汇报。每项字段：title（任务内容）、status（todo 待办 / doing 进行中 / done 已完成 / blocked 受阻，省略则沿用原状态或 todo）、note（可选，进度或产物说明）。传空数组 [] 清空清单。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["items"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "完整任务清单（整体替换）",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["title"] = new JsonObject { ["type"] = "string", ["description"] = "任务内容，如「1.2.1 有理数的概念」" },
                            ["status"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JsonArray("todo", "doing", "done", "blocked"),
                                ["description"] = "todo / doing / done / blocked",
                            },
                            ["note"] = new JsonObject { ["type"] = "string", ["description"] = "可选：进度或产物说明" },
                        },
                        ["required"] = new JsonArray("title"),
                        ["additionalProperties"] = true,
                    },
                },
            },
            ["required"] = new JsonArray("items"),
            ["additionalProperties"] = true,
        },
        Handler = (ctx, args, _) =>
        {
            if (args.ValueKind != JsonValueKind.Object ||
                !args.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return Task.FromResult(ToolResult.Fail("缺少 items（任务数组）；传 [] 可清空清单"));

            var prev = ctx.Session.Tasks ?? [];
            var items = new List<AgentTaskItem>();
            foreach (var el in arr.EnumerateArray())
            {
                if (items.Count >= 30) break;
                var title = "";
                var status = "";
                var note = "";
                if (el.ValueKind == JsonValueKind.String)
                {
                    title = (el.GetString() ?? "").Trim();
                }
                else if (el.ValueKind == JsonValueKind.Object)
                {
                    title = GetStr(el, "title", "").Trim();
                    status = GetStr(el, "status", "").Trim().ToLowerInvariant();
                    note = GetStr(el, "note", "").Trim();
                }
                if (title.Length == 0) continue;
                if (title.Length > 120) title = title[..120];
                if (note.Length > 200) note = note[..200];
                var old = prev.FirstOrDefault(p => string.Equals(p.Title, title, StringComparison.Ordinal));
                if (status.Length == 0) status = old?.Status ?? "todo";
                if (status is "pending") status = "todo";
                if (status is "in_progress" or "in-progress" or "running") status = "doing";
                if (status is "finished" or "completed" or "complete") status = "done";
                if (status is not ("todo" or "doing" or "done" or "blocked")) status = "todo";
                if (note.Length == 0 && old is not null && old.Note.Length > 0) note = old.Note;
                items.Add(new AgentTaskItem
                {
                    Id = old?.Id ?? "t_" + Guid.NewGuid().ToString("N")[..8],
                    Title = title,
                    Status = status,
                    Note = note,
                });
            }

            ctx.Session.Tasks = items;
            try { ctx.Emit(AgentEvents.TaskUpdate(items)); } catch { /* 清单事件失败不影响工具 */ }

            var done = items.Count(x => x.Status == "done");
            var blocked = items.Count(x => x.Status == "blocked");
            var next = items.FirstOrDefault(x => x.Status == "doing") ?? items.FirstOrDefault(x => x.Status == "todo");
            var data = new JsonObject
            {
                ["total"] = items.Count,
                ["done"] = done,
                ["pending"] = items.Count - done - blocked,
                ["blocked"] = blocked,
                ["next"] = next?.Title ?? "",
            };
            var summary = items.Count == 0
                ? "已清空任务清单"
                : $"任务清单：已完成 {done}/{items.Count}"
                  + (next is not null ? $"，下一项：{next.Title}" : (blocked > 0 ? $"，{blocked} 项受阻" : "（全部完成）"));
            return Task.FromResult(ToolResult.Success(summary, data));
        },
    };
}
