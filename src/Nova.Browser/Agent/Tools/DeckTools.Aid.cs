using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nova.Browser.Agent.Aid;
using Nova.Browser.Agent.Render;

namespace Nova.Browser.Agent.Tools;

/// <summary>外部教具（从零写 HTML）工具链：草稿 → 静态检查 → 渲染矩阵 → 识图验收 → 导入（gate）。</summary>
public static partial class DeckTools
{
    public static void RegisterAid(ToolRegistry r)
    {
        r.Register(AidGuide());
        r.Register(AidWrite());
        r.Register(AidLint());
        r.Register(AidRenderMatrix());
        r.Register(AidVerifyVisual());
        r.Register(AidImport());
    }

    private static AgentTool AidGuide() => new()
    {
        Name = "aid.guide",
        Brief = "外部教具写作规范与骨架模板",
        Description = "写外部教具 HTML 之前先读：返回 Nova 教具写作规范（主题 / 触控 / 投影字号 / 全屏按钮 / 固定按钮布局 / 测试流程 / 常见返工）与一份通过 lint 和矩阵检查的最小骨架模板。part 可选：all（默认，规范 + 模板）/ spec（只要规范）/ template（只要模板）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["part"] = new JsonObject { ["type"] = "string", ["description"] = "可选：all（默认）/ spec / template" },
            },
            ["additionalProperties"] = true,
        },
        Handler = (ctx, args, _) =>
        {
            var part = GetStr(args, "part", "all").Trim().ToLowerInvariant();
            var data = new JsonObject();
            var summary = "外部教具写作规范与骨架模板";
            if (part is "spec" or "all")
            {
                data["spec"] = Nova.Browser.Agent.Aid.AidGuide.Spec;
                summary = "外部教具写作规范";
            }
            if (part is "template" or "all")
            {
                data["template"] = Nova.Browser.Agent.Aid.AidGuide.Template;
                summary = part == "all" ? "外部教具写作规范 + 最小骨架模板" : "外部教具最小骨架模板（已通过 lint 与矩阵检查）";
            }
            if (part is not ("spec" or "template" or "all"))
                return Task.FromResult(ToolResult.Fail("part 只支持 all / spec / template"));
            return Task.FromResult(ToolResult.Success(summary, data));
        },
    };

    private static string AidDraftDir => Path.Combine(App.DataRoot, "agent", "aid-drafts");

    private static AgentTool AidWrite() => new()
    {
        Name = "aid.write",
        Brief = "写入外部教具草稿",
        Description = "把模型产出的自包含单文件 HTML 写入教具草稿目录（DataRoot/agent/aid-drafts/），返回 draftPath，并自动附带静态检查摘要（lint.errors / lint.warnings / lint.issues，便于立刻发现问题）。html 必填；name / pageTitle 用于命名（同名会覆盖草稿，便于多轮修改）。修改既有教具请再次调用 aid.write 并传相同的 name 整份覆盖——不要用 file.edit 局部替换教具 HTML（精确匹配经常失败）；后续 aid.lint / aid.render_matrix / aid.verify_visual / aid.import 的 htmlPath 直接传 draftPath 或文件名即可。写之前建议先调 aid.guide 看规范和骨架模板。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["pageTitle"] = new JsonObject { ["type"] = "string", ["description"] = "目标页标题（用于默认命名）" },
                ["name"] = new JsonObject { ["type"] = "string", ["description"] = "可选：草稿文件名（带不带 .html 均可）" },
                ["html"] = new JsonObject { ["type"] = "string", ["description"] = "完整的自包含单文件 HTML" },
            },
            ["required"] = new JsonArray("html"),
            ["additionalProperties"] = true,
        },
        Handler = (ctx, args, _) =>
        {
            var raw = GetStr(args, "html", "");
            var text = StripYamlFences(raw);
            if (text.Length == 0 || !text.Contains('<'))
                return Task.FromResult(ToolResult.Fail("缺少 html，或内容不是 HTML 文档"));
            var name = GetStr(args, "name", "").Trim();
            if (name.Length == 0) name = GetStr(args, "pageTitle", "").Trim();
            if (name.Length == 0) name = "教具";
            var stem = SafeAidFileName(name);
            var fileName = stem + ".html";
            try
            {
                Directory.CreateDirectory(AidDraftDir);
                var path = Path.Combine(AidDraftDir, fileName);
                File.WriteAllText(path, text, new UTF8Encoding(false));
                var bytes = Encoding.UTF8.GetByteCount(text);
                var issues = Nova.Browser.Agent.Aid.AidLint.Lint(text);
                var errs = issues.Count(i => i.Severity == "error");
                var warns = issues.Count(i => i.Severity == "warn");
                var lintArr = new JsonArray();
                foreach (var it in issues)
                    lintArr.Add(new JsonObject { ["code"] = it.Code, ["message"] = it.Message, ["severity"] = it.Severity });
                var data = new JsonObject
                {
                    ["draftPath"] = path,
                    ["name"] = fileName,
                    ["bytes"] = bytes,
                    ["lint"] = new JsonObject
                    {
                        ["errors"] = errs,
                        ["warnings"] = warns,
                        ["issues"] = lintArr,
                    },
                    ["note"] = "修改这份草稿请继续用 aid.write 传相同 name 覆盖整份 HTML；不要用 file.edit 局部替换教具 HTML",
                };
                var lintNote = errs > 0
                    ? $"；静态检查 {errs} 错误 / {warns} 警告（先修 error 再渲染）"
                    : warns > 0 ? $"；静态检查 0 错误 / {warns} 警告" : "；静态检查全绿";
                return Task.FromResult(ToolResult.Success(
                    $"已写入教具草稿：{fileName}（{bytes / 1024.0:F1} KB）{lintNote}；修改请继续用 aid.write 传相同 name 覆盖", data));
            }
            catch (Exception ex)
            {
                return Task.FromResult(ToolResult.Fail("写入教具草稿失败：" + ex.GetBaseException().Message));
            }
        },
    };

    private static AgentTool AidLint() => new()
    {
        Name = "aid.lint",
        Brief = "外部教具静态检查",
        Description = "对外部教具 HTML 做静态规则检查：外链 / 联网 API / 危险 API / 体积 >5MB / viewport / 固定宽度 / Pointer Events / touch-action / 命中区 / hover 依赖 / 重置 / 主题适配。返回 issues（code/message/severity）与 error/warning 计数。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["htmlPath"] = new JsonObject { ["type"] = "string", ["description"] = "教具 HTML 路径（传 aid.write 返回的 draftPath，或草稿文件名如 教具.html）" },
            },
            ["required"] = new JsonArray("htmlPath"),
            ["additionalProperties"] = true,
        },
        Handler = (ctx, args, _) =>
        {
            var path = ResolveAidPath(GetStr(args, "htmlPath", ""));
            if (path.Length == 0 || !File.Exists(path))
                return Task.FromResult(ToolResult.Fail("找不到教具 HTML：" + GetStr(args, "htmlPath", "")));
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) { return Task.FromResult(ToolResult.Fail("读取教具失败：" + ex.GetBaseException().Message)); }
            var issues = Nova.Browser.Agent.Aid.AidLint.Lint(text);
            var errors = issues.Count(i => i.Severity == "error");
            var warnings = issues.Count(i => i.Severity == "warn");
            var arr = new JsonArray();
            foreach (var it in issues)
                arr.Add(new JsonObject { ["code"] = it.Code, ["message"] = it.Message, ["severity"] = it.Severity });
            var data = new JsonObject
            {
                ["htmlPath"] = path,
                ["bytes"] = Encoding.UTF8.GetByteCount(text),
                ["ok"] = errors == 0,
                ["errors"] = errors,
                ["warnings"] = warnings,
                ["issues"] = arr,
            };
            var summary = errors == 0 && warnings == 0
                ? "静态检查全绿：0 错误 0 警告"
                : $"静态检查：{errors} 错误 · {warnings} 警告";
            return Task.FromResult(ToolResult.Success(summary, data));
        },
    };

    private static AgentTool AidRenderMatrix() => new()
    {
        Name = "aid.render_matrix",
        Brief = "外部教具渲染矩阵截图与量测",
        Description = "用离屏 WebView2 把外部教具 HTML 在「尺寸 × 主题 × 状态（初始 / 交互后 / 重置）」矩阵下逐格截图并做 DOM 量测与功能检查：溢出、越界、裁切、控件重叠、命中区 <44px、最小字号、脚本错误、交互后状态是否变化（interactionIssues）、重置是否恢复（resetIssues）、暗色主题是否生效（themeIssues）。默认 4 个尺寸（1280×720 / 960×400 / 720×700 / 1920×1080）× light/dark × 3 状态。可用 actions 自定义真实交互步骤（click / set / drag / key / eval / wait，替代默认的「点第一个按钮 + 改滑块 + 拖画布」探测），例如 [{action:'click', selector:'#btnNext'}, {action:'drag', selector:'#cv', from:[0.35,0.5], to:[0.65,0.5]}]。矩阵清单会保存，随后 aid.verify_visual 传 htmlPath 可直接复用截图。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["htmlPath"] = new JsonObject { ["type"] = "string", ["description"] = "教具 HTML 路径（draftPath 或草稿文件名，如 教具.html）" },
                ["sizes"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" } },
                    ["description"] = "可选：尺寸矩阵 [[w,h], ...]，默认 4 个",
                },
                ["themes"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "可选：主题，light / dark，默认两者",
                },
                ["proj"] = new JsonObject { ["type"] = "boolean", ["description"] = "可选：body.proj 投影态，默认 false" },
                ["actions"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = true },
                    ["description"] = "可选：自定义交互动作序列（最多 20 条），替代默认探测。支持 {action:'click', selector?/text?}、{action:'set', selector, value}、{action:'drag', selector, from:[x,y], to:[x,y]}（0–1 相对坐标）、{action:'key', key}、{action:'eval', js}、{action:'wait', ms}",
                },
            },
            ["required"] = new JsonArray("htmlPath"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var path = ResolveAidPath(GetStr(args, "htmlPath", ""));
            if (path.Length == 0 || !File.Exists(path))
                return ToolResult.Fail("找不到教具 HTML：" + GetStr(args, "htmlPath", ""));

            var sizes = new List<(int W, int H)>();
            if (args.ValueKind == JsonValueKind.Object &&
                args.TryGetProperty("sizes", out var sz) && sz.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in sz.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.Array || it.GetArrayLength() < 2) continue;
                    var a = it[0]; var b = it[1];
                    if (a.ValueKind != JsonValueKind.Number || b.ValueKind != JsonValueKind.Number) continue;
                    var w = Math.Clamp((int)Math.Round(a.GetDouble()), 320, 3840);
                    var h = Math.Clamp((int)Math.Round(b.GetDouble()), 240, 2160);
                    sizes.Add((w, h));
                    if (sizes.Count >= 6) break;
                }
            }
            if (sizes.Count == 0)
            {
                sizes.Add((1280, 720));
                sizes.Add((960, 400));
                sizes.Add((720, 700));
                sizes.Add((1920, 1080));
            }
            var themes = GetStringArray(args, "themes")
                .Select(x => x.Trim().ToLowerInvariant())
                .Where(x => x is "light" or "dark")
                .Distinct()
                .ToList();
            if (themes.Count == 0) themes = ["light", "dark"];
            var proj = GetBool(args, "proj", false);
            var actionSteps = new List<JsonObject>();
            if (args.ValueKind == JsonValueKind.Object &&
                args.TryGetProperty("actions", out var ac) && ac.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in ac.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.Object) continue;
                    try
                    {
                        if (JsonNode.Parse(it.GetRawText()) is JsonObject jo) actionSteps.Add(jo);
                    }
                    catch { /* 单条动作不合法跳过 */ }
                    if (actionSteps.Count >= 20) break;
                }
            }

            var (result, error) = await AidRenderService.RenderAsync(path, sizes, themes, proj, ct, actionSteps.Count > 0 ? actionSteps : null);
            if (result is null)
                return ToolResult.Fail(error.Length > 0 ? error : "教具矩阵渲染失败");

            var shotsArr = new JsonArray();
            foreach (var shot in result.Shots)
            {
                shotsArr.Add(new JsonObject
                {
                    ["size"] = new JsonArray(shot.Size[0], shot.Size[1]),
                    ["theme"] = shot.Theme,
                    ["state"] = shot.State,
                    ["path"] = shot.ImagePath,
                    ["metrics"] = shot.Metrics.DeepClone(),
                });
            }
            var data = new JsonObject
            {
                ["htmlPath"] = path,
                ["shots"] = shotsArr,
                ["metrics"] = result.Metrics.DeepClone(),
            };
            if (result.Actions.Count > 0) data["actions"] = ToArray(result.Actions);

            var issueShots = result.Metrics["shotsWithIssues"] is JsonValue iv && iv.TryGetValue<int>(out var n) ? n : 0;
            int MetricCount(string key) => result.Metrics[key] is JsonArray ja ? ja.Count : 0;
            var summary = $"已生成 {result.Shots.Count} 张矩阵截图（{sizes.Count} 尺寸 × {themes.Count} 主题 × 3 状态）"
                          + (issueShots > 0 ? $"；{issueShots} 张有版面问题" : "；版面量测未发现问题");
            var iCnt = MetricCount("interactionIssues");
            var rCnt = MetricCount("resetIssues");
            var tCnt = MetricCount("themeIssues");
            var aCnt = MetricCount("actionErrors");
            if (iCnt > 0) summary += $"；交互无变化 {iCnt} 处";
            if (rCnt > 0) summary += $"；重置未恢复 {rCnt} 处";
            if (tCnt > 0) summary += $"；暗色主题疑似未适配 {tCnt} 处";
            if (aCnt > 0) summary += $"；actions 失败 {aCnt} 条";

            return ToolResult.Success(summary, data);
        },
    };

    private static AgentTool AidVerifyVisual() => new()
    {
        Name = "aid.verify_visual",
        Brief = "识图验收教具截图",
        Description = "把 aid.render_matrix 的截图交给多模态模型逐张检查：空白、越界、文字裁切/重叠、控件过小、可读性、布局错乱、暗色主题是否生效；返回 issues。可直接传 htmlPath（自动挑选该教具最近一次矩阵截图：各尺寸亮色初始 + 前两个尺寸暗色初始 + 首个尺寸亮/暗交互后，最多 8 张），也可显式传 shots。模型不支持识图时返回 skipped:true（可切云端模型或请老师目检）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["htmlPath"] = new JsonObject { ["type"] = "string", ["description"] = "教具 HTML 路径（推荐，draftPath 或草稿文件名）：自动复用最近一次 aid.render_matrix 的截图" },
                ["shots"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "可选：显式指定截图路径列表（render_matrix 返回的 path，最多 8 张）",
                },
                ["pageTitle"] = new JsonObject { ["type"] = "string", ["description"] = "可选：目标页标题（写进提示词）" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var rawPaths = GetStringArray(args, "shots");
            var files = new List<(string Path, string Label)>();
            if (rawPaths.Count > 0)
            {
                foreach (var raw in rawPaths)
                {
                    var p = ResolveAidArtifactPath(raw);
                    if (p.Length == 0 || !File.Exists(p)) continue;
                    var label = Path.GetFileNameWithoutExtension(p);
                    files.Add((p, label.Length > 0 ? label : Path.GetFileName(p)));
                    if (files.Count >= 8) break;
                }
                if (files.Count == 0) return ToolResult.Fail("没有找到可识图的截图文件（请先调用 aid.render_matrix）");
            }
            else
            {
                var htmlRaw = GetStr(args, "htmlPath", "").Trim();
                var htmlPath = htmlRaw.Length > 0 ? ResolveAidPath(htmlRaw) : "";
                if (htmlPath.Length == 0 || !File.Exists(htmlPath))
                    return ToolResult.Fail("缺少 shots；或传 htmlPath（先调用 aid.render_matrix(htmlPath) 生成矩阵截图）");
                var manifest = AidRenderService.LoadLastMatrix(htmlPath);
                if (manifest is null)
                    return ToolResult.Fail("还没有这份教具的矩阵截图（或 html 改过后尚未重跑）：请先调用 aid.render_matrix(htmlPath) 再识图验收");
                foreach (var shot in PickMatrixShots(manifest))
                {
                    if (!File.Exists(shot.Path)) continue;
                    files.Add(shot);
                    if (files.Count >= 8) break;
                }
                if (files.Count == 0)
                    return ToolResult.Fail("矩阵清单里没有可用截图，请重新调用 aid.render_matrix(htmlPath)");
            }

            var pageTitle = GetStr(args, "pageTitle", "").Trim();
            var endpoint = ctx.Model.ToEndpoint();
            var model = ctx.Model.Model;
            var issues = new List<(string Shot, string Severity, string Message)>();
            var notes = new List<string>();
            var skipped = false;
            var lastError = "";
            const int batchSize = 4;
            for (var off = 0; off < files.Count; off += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                var batchFiles = files.Skip(off).Take(batchSize).ToList();
                var images = new List<LlmClient.ImageInput>();
                var descLines = new List<string>();
                for (var k = 0; k < batchFiles.Count; k++)
                {
                    var b = batchFiles[k];
                    try
                    {
                        var bytes = await File.ReadAllBytesAsync(b.Path, ct);
                        if (bytes.Length > 8 * 1024 * 1024) { notes.Add($"{b.Label}：文件过大未送检"); continue; }
                        var mime = bytes.Length > 3 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                            ? "image/png"
                            : (bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xD8 ? "image/jpeg" : "image/png");
                        images.Add(new LlmClient.ImageInput(mime, bytes));
                        descLines.Add($"第{images.Count}张：{b.Label}");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        notes.Add($"{b.Label}：读取失败（{ex.GetBaseException().Message}）");
                    }
                }
                if (images.Count == 0) continue;

                var prompt = new StringBuilder();
                prompt.AppendLine("你是课件「外部教具」（互动 HTML 小组件）的验收助手。下面按顺序给出同一个教具在不同视口尺寸 / 主题 / 状态下的截图：");
                prompt.AppendLine(string.Join("\n", descLines));
                if (pageTitle.Length > 0) prompt.AppendLine($"目标页：{pageTitle}");
                prompt.AppendLine("请逐张检查是否存在：空白或白屏、内容越出边界 / 被裁切、文字重叠或过小难以阅读、按钮/控件太小不易点击、对比度差看不清、布局错乱；标注 dark 的截图若仍是浅色背景说明暗色主题未生效；提示文字与按钮是否互相遮挡 / 按钮位置是否稳定。");
                prompt.AppendLine("只输出 JSON（不要代码围栏、不要解释）：");
                prompt.AppendLine("{\"issues\":[{\"shot\":\"第1张\",\"severity\":\"high|medium|low\",\"message\":\"具体问题与位置\"}]}");
                prompt.AppendLine("没有问题时返回 {\"issues\":[]}。");

                var (reply, err) = await LlmClient.ChatWithImagesAsync(
                    prompt.ToString(), images, model, ct, endpoint, null, 2500, disableThinking: true);
                if (reply is null)
                {
                    lastError = err;
                    notes.Add("识图调用失败：" + err);
                    continue;
                }
                var obj = TryParseJsonObject(reply);
                if (obj is null)
                {
                    notes.Add("模型返回无法解析为 JSON：" + reply[..Math.Min(120, reply.Length)]);
                    continue;
                }
                if (obj["issues"] is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        if (item is not JsonObject io) continue;
                        var shot = GetStrNode(io["shot"], "");
                        var sev = GetStrNode(io["severity"], "low").ToLowerInvariant();
                        if (sev is not ("high" or "medium" or "low")) sev = "low";
                        var msg = GetStrNode(io["message"], "");
                        if (msg.Length == 0) continue;
                        issues.Add((shot, sev, msg));
                    }
                }
            }

            var parseFailed = false;
            if (issues.Count == 0 && notes.Any(n => n.StartsWith("识图调用失败", StringComparison.Ordinal)))
                skipped = true;
            else if (issues.Count == 0 && notes.Any(n => n.StartsWith("模型返回无法解析", StringComparison.Ordinal)))
                parseFailed = true;

            var issuesArr = new JsonArray();
            foreach (var (shot, sev, msg) in issues)
                issuesArr.Add(new JsonObject { ["shot"] = shot, ["severity"] = sev, ["message"] = msg });
            var data = new JsonObject
            {
                ["ok"] = !skipped && !parseFailed && issues.Count == 0,
                ["skipped"] = skipped,
                ["issues"] = issuesArr,
                ["shots"] = files.Count,
                ["note"] = string.Join("；", notes),
            };
            if (skipped && lastError.Length > 0) data["error"] = lastError;

            string summary;
            if (skipped) summary = "识图验收跳过：当前模型不可用或不支持识图，请切换云端多模态模型或请老师目检截图。";
            else if (parseFailed) summary = "识图验收未完成：模型返回无法解析，请重试或请老师目检截图。";
            else if (issues.Count > 0) summary = $"识图验收发现 {issues.Count} 条问题";
            else summary = "识图验收通过：未发现问题";
            return ToolResult.Success(summary, data);
        },
    };

    private static AgentTool AidImport() => new()
    {
        Name = "aid.import",
        Brief = "导入外部教具到课件（需确认）",
        Description = "把验收通过的外部教具 HTML 拷入当前课件所在章节目录的 assets/教具/，并把 embed 写回目标页、重新装配保存。htmlPath 可以是 aid.write 的草稿路径，也可以直接是老师本机 / 授权目录里已写好的 .html（不用先手工 file.copy 进课件库）。写文件 / 换教具素材属于高风险操作，会先弹确认卡。lint 有 error 时拒绝导入。原课件本来就有的校验问题不会挡住本次只挂教具的保存；校验或保存失败会回滚教具文件。同一页已有教具时再次导入会原地替换旧教具文件并保留原 caption / layout / height（可用 embed 参数显式覆盖），不再生成 -2 / -3 副本。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["htmlPath"] = new JsonObject { ["type"] = "string", ["description"] = "教具 HTML 路径（草稿文件名 / draftPath / 成品路径均可）" },
                ["pageTitle"] = new JsonObject { ["type"] = "string", ["description"] = "挂到哪一页（页标题，包含即可）" },
                ["embed"] = new JsonObject
                {
                    ["type"] = "object",
                    ["description"] = "可选：包间参数 {caption?, layout?: bottom/top/right/left, height?: 0..1, step?, afterBlock?}",
                },
            },
            ["required"] = new JsonArray("htmlPath", "pageTitle"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var htmlPath = ResolveAidPath(GetStr(args, "htmlPath", ""));
            if (htmlPath.Length == 0 || !File.Exists(htmlPath))
                return ToolResult.Fail("找不到教具 HTML：" + GetStr(args, "htmlPath", ""));
            var pageTitle = GetStr(args, "pageTitle", "").Trim();
            if (pageTitle.Length == 0) return ToolResult.Fail("缺少 pageTitle");

            // 静态检查不过（有 error）直接拒绝
            string srcText;
            try { srcText = File.ReadAllText(htmlPath); }
            catch (Exception ex) { return ToolResult.Fail("读取教具失败：" + ex.GetBaseException().Message); }
            var lint = Nova.Browser.Agent.Aid.AidLint.Lint(srcText);
            var errors = lint.Where(x => x.Severity == "error").ToList();
            if (errors.Count > 0)
                return ToolResult.Fail("教具静态检查未通过，不能导入：" + string.Join("；", errors.Take(4).Select(x => x.Message)),
                    $"静态检查有 {errors.Count} 个错误，未导入");

            var cwPath = ctx.CoursewarePath ?? "";
            if (cwPath.Length == 0 || !File.Exists(cwPath))
                return ToolResult.Fail("当前没有关联的课件文件，请先打开或生成一份课件");
            var st = await LoadStateAsync(ctx, null, ct);
            if (string.IsNullOrWhiteSpace(st.Yaml))
                return ToolResult.Fail("读不出当前课件内容");
            var lesson = st.Lesson ?? DeckPlan.BuildLessonFromYaml(st.Yaml, ctx.CoursewareTitle, st.BaseDir);
            if (lesson is null || lesson.Cycles.Count == 0)
                return ToolResult.Fail("读不出课件数据");
            // 原课件本来就有的契约 / 检查问题（如旧 define 页提示、缺图）不应挡住本次只挂教具的保存
            var baselineValidation = Validate(st, ctx.CoursewareTitle);
            var baselineIssueCount = baselineValidation.ContractErrors.Count + baselineValidation.CheckErrors.Count;

            var slides = lesson.Cycles.SelectMany(c => c.Slides).ToList();
            var loose = LooseText(pageTitle);
            var target = slides.FirstOrDefault(s => string.Equals(s.Title.Trim(), pageTitle, StringComparison.OrdinalIgnoreCase))
                         ?? slides.FirstOrDefault(s => s.Title.Contains(pageTitle, StringComparison.OrdinalIgnoreCase) ||
                                                       LooseText(s.Title).Contains(loose, StringComparison.Ordinal));
            if (target is null)
            {
                var hint = string.Join("、", slides.Where(s => s.Title.Length > 0).Take(12).Select(s => s.Title));
                return ToolResult.Fail($"没有找到标题包含「{pageTitle}」的页。可用页标题：{hint}");
            }

            var deckDir = Path.GetDirectoryName(cwPath) ?? "";
            var aidDir = Path.Combine(deckDir, "assets", "教具");
            var existingEmbed = target.Embed;

            // 同一页已有教具：若旧教具文件在 assets/教具/ 且没有别的页共用，就原地替换它（不再生成 -2 / -3 副本）
            string? inPlaceSrc = null;
            string? inPlaceFile = null;
            if (existingEmbed is not null && !string.IsNullOrWhiteSpace(existingEmbed.Src))
            {
                var oldSrc = existingEmbed.Src.Replace('\\', '/').Trim();
                if (oldSrc.StartsWith("assets/教具/", StringComparison.OrdinalIgnoreCase))
                {
                    var shared = slides.Any(s => !ReferenceEquals(s, target) && s.Embed is not null &&
                        string.Equals((s.Embed.Src ?? "").Replace('\\', '/'), oldSrc, StringComparison.OrdinalIgnoreCase));
                    var oldFile = Path.Combine(deckDir, oldSrc.Replace('/', Path.DirectorySeparatorChar));
                    if (!shared && File.Exists(oldFile))
                    {
                        inPlaceSrc = oldSrc;
                        inPlaceFile = oldFile;
                    }
                }
            }

            // embed 参数：已有教具时沿用原设置，args 里显式给了才覆盖
            var caption = existingEmbed?.Caption ?? "";
            var layout = string.IsNullOrWhiteSpace(existingEmbed?.Layout) ? "bottom" : existingEmbed!.Layout.Trim().ToLowerInvariant();
            if (layout is not ("bottom" or "top" or "right" or "left")) layout = "bottom";
            var height = existingEmbed?.Height ?? 0;
            var step = existingEmbed?.Step ?? 0;
            var afterBlock = existingEmbed?.AfterBlock ?? -2;
            var alt = existingEmbed?.Alt ?? "";
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("embed", out var eo) && eo.ValueKind == JsonValueKind.Object)
            {
                if (eo.TryGetProperty("caption", out _)) caption = GetStr(eo, "caption", "");
                if (eo.TryGetProperty("layout", out _))
                {
                    var lay = GetStr(eo, "layout", "bottom").Trim().ToLowerInvariant();
                    if (lay is "bottom" or "top" or "right" or "left") layout = lay;
                }
                if (eo.TryGetProperty("height", out _)) height = Math.Clamp(GetDouble(eo, "height", 0), 0, 1);
                if (eo.TryGetProperty("step", out _)) step = Math.Max(0, GetInt(eo, "step", 0));
                if (eo.TryGetProperty("afterBlock", out _) || eo.TryGetProperty("after_block", out _))
                {
                    var abRaw = eo.TryGetProperty("afterBlock", out _) ? "afterBlock" : "after_block";
                    afterBlock = GetInt(eo, abRaw, -2);
                }
                if (eo.TryGetProperty("alt", out _)) alt = GetStr(eo, "alt", "");
            }
            var stem = SafeAidFileName(Path.GetFileNameWithoutExtension(htmlPath));
            var fileName = inPlaceFile is not null ? Path.GetFileName(inPlaceFile) : stem + ".html";
            if (caption.Length == 0) caption = fileName;
            if (alt.Length == 0) alt = caption;

            // 高风险：写文件 / 换教具素材 → 先确认
            var decision = await ctx.Gate.RequestAsync(
                "aid.import",
                inPlaceFile is not null ? "替换外部教具" : "导入外部教具",
                inPlaceFile is not null
                    ? $"将用新内容替换课件里已有的教具「{fileName}」，并更新《{target.Title}》页"
                    : $"将把教具「{fileName}」写入课件目录 assets/教具/，并挂到《{target.Title}》页",
                "写文件 / 替换教具素材属于高风险操作，需要老师确认",
                ct);
            if (decision == "deny")
                return ToolResult.Fail("老师拒绝导入外部教具，未写入任何文件", "老师已拒绝导入");

            string targetFile = "";
            var embedSrc = "";
            var replaced = false;
            var wroteFile = false;
            string? originalFileContent = null;
            try
            {
                Directory.CreateDirectory(aidDir);
                if (inPlaceFile is not null && inPlaceSrc is not null)
                {
                    targetFile = inPlaceFile;
                    embedSrc = inPlaceSrc;
                    replaced = true;
                    var old = File.ReadAllText(targetFile);
                    if (!string.Equals(old, srcText, StringComparison.Ordinal))
                    {
                        originalFileContent = old;
                        File.WriteAllText(targetFile, srcText, new UTF8Encoding(false));
                        wroteFile = true;
                    }
                    fileName = Path.GetFileName(targetFile);
                }
                else
                {
                    fileName = stem + ".html";
                    targetFile = Path.Combine(aidDir, fileName);
                    for (var n = 2; File.Exists(targetFile); n++)
                    {
                        if (string.Equals(File.ReadAllText(targetFile), srcText, StringComparison.Ordinal)) break;
                        fileName = stem + "-" + n + ".html";
                        targetFile = Path.Combine(aidDir, fileName);
                    }
                    if (!File.Exists(targetFile) || !string.Equals(File.ReadAllText(targetFile), srcText, StringComparison.Ordinal))
                    {
                        File.WriteAllText(targetFile, srcText, new UTF8Encoding(false));
                        wroteFile = true;
                    }
                    embedSrc = "assets/教具/" + fileName;
                }
            }
            catch (Exception ex)
            {
                return ToolResult.Fail("写入教具文件失败：" + ex.GetBaseException().Message);
            }

            // 校验 / 保存失败时回滚刚写入的教具文件，避免留下孤儿文件或破坏旧教具
            void RollbackAidFile()
            {
                if (!wroteFile) return;
                try
                {
                    if (inPlaceFile is not null)
                    {
                        if (originalFileContent is not null)
                            File.WriteAllText(inPlaceFile, originalFileContent, new UTF8Encoding(false));
                    }
                    else if (File.Exists(targetFile))
                    {
                        File.Delete(targetFile);
                    }
                }
                catch { /* 回滚失败不掩盖原始错误 */ }
            }

            target.Embed = new WholeEmbed
            {
                Src = embedSrc,
                Caption = caption,
                Layout = layout,
                Height = height,
                Alt = alt,
                Step = step,
                AfterBlock = afterBlock,
            };
            var newYaml = DeckYaml.Write(lesson);
            var validation = Validate(new DeckState { Yaml = newYaml, BaseDir = deckDir, Existing = st.Existing }, ctx.CoursewareTitle);
            var newErrors = FilterPreexistingErrors(validation, baselineValidation);
            if (newErrors.Count > 0)
            {
                RollbackAidFile();
                return ToolResult.Fail("导入后未通过校验，未保存：" + string.Join("；", newErrors.Take(5)));
            }

            var cp = AgentCheckpointStore.Create(cwPath, "aid.import", "导入教具 " + fileName);
            var outcome = await ctx.Host.ApplyYamlAsync(newYaml, "revise", "导入外部教具：" + fileName, ct);
            if (!outcome.Ok)
            {
                RollbackAidFile();
                return ToolResult.Fail(string.IsNullOrWhiteSpace(outcome.Error) ? "保存失败" : outcome.Error);
            }

            var csId = "cs_" + Guid.NewGuid().ToString("N")[..10];
            ctx.Emit(AgentEvents.ChangeSet(csId, "revise",
                [(target.Title, "change", "挂入外部教具 " + fileName)], "applied", cp, true));

            var data = new JsonObject
            {
                ["path"] = outcome.Path,
                ["embedSrc"] = embedSrc,
                ["filePath"] = targetFile,
                ["replaced"] = replaced,
                ["checkpointId"] = cp,
                ["preexistingIssuesIgnored"] = baselineIssueCount,
                ["warnings"] = new JsonObject
                {
                    ["cognitive"] = ToArray(validation.CognitiveWarnings),
                    ["budget"] = ToArray(validation.BudgetWarnings),
                },
            };
            var summary = $"已将外部教具挂到《{target.Title}》页：{fileName}（{layout}"
                          + (height > 0 ? $"，高度 {height:0.##}" : "") + "）"
                          + (replaced ? "（已原地替换旧教具文件）" : "")
                          + (baselineIssueCount > 0 ? $"（原课件已有的 {baselineIssueCount} 条校验问题未改动，不影响本次挂载）" : "");
            return ToolResult.Success(summary, data,
                [new AgentArtifact { Kind = "deck", Path = outcome.Path, Title = ctx.CoursewareTitle }]);
        },
    };

    // ── 外部教具工具辅助 ──

    /// <summary>从矩阵清单里挑代表性截图：各尺寸亮色初始 + 前两尺寸暗色初始 + 首个尺寸亮/暗交互后，最多 8 张。</summary>
    private static List<(string Path, string Label)> PickMatrixShots(JsonObject manifest)
    {
        var all = new List<(int W, int H, string Theme, string State, string Path)>();
        if (manifest["shots"] is not JsonArray arr) return new();
        foreach (var n in arr)
        {
            if (n is not JsonObject o) continue;
            var path = GetStrNode(o["path"], "");
            if (path.Length == 0) continue;
            var theme = GetStrNode(o["theme"], "light");
            var state = GetStrNode(o["state"], "initial");
            var w = 0;
            var h = 0;
            if (o["size"] is JsonArray sz && sz.Count >= 2)
            {
                try
                {
                    w = sz[0]?.GetValue<int>() ?? 0;
                    h = sz[1]?.GetValue<int>() ?? 0;
                }
                catch { /* 尺寸解析失败按 0 处理 */ }
            }
            all.Add((w, h, theme, state, path));
        }
        var result = new List<(string Path, string Label)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(int w, int h, string theme, string state)
        {
            var hit = all.FirstOrDefault(x => x.W == w && x.H == h &&
                string.Equals(x.Theme, theme, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.State, state, StringComparison.OrdinalIgnoreCase));
            if (hit.Path is null || !seen.Add(hit.Path)) return;
            result.Add((hit.Path, $"{w}×{h} · {theme} · {state}"));
        }
        var sizes = all.Select(x => (x.W, x.H)).Distinct().Take(6).ToList();
        foreach (var (w, h) in sizes.Take(4)) Add(w, h, "light", "initial");
        foreach (var (w, h) in sizes.Take(2)) Add(w, h, "dark", "initial");
        if (sizes.Count > 0)
        {
            Add(sizes[0].W, sizes[0].H, "light", "interact");
            Add(sizes[0].W, sizes[0].H, "dark", "interact");
        }
        foreach (var x in all)
        {
            if (result.Count >= 8) break;
            if (seen.Add(x.Path)) result.Add((x.Path, $"{x.W}×{x.H} · {x.Theme} · {x.State}"));
        }
        return result.Take(8).ToList();
    }

    private static string ResolveAidPath(string raw)
    {
        var p = (raw ?? "").Trim().Trim('"');
        if (p.Length == 0) return "";
        var normalized = p.Replace('\\', '/');
        // 1) 原样（绝对路径 / 当前目录相对）
        if (Path.IsPathRooted(p) && File.Exists(p)) return Path.GetFullPath(p);
        // 2) 草稿目录下按原样 / 去掉 agent/aid-drafts 前缀
        var rel = normalized;
        if (rel.StartsWith("agent/aid-drafts/", StringComparison.OrdinalIgnoreCase)) rel = rel["agent/aid-drafts/".Length..];
        else if (rel.StartsWith("aid-drafts/", StringComparison.OrdinalIgnoreCase)) rel = rel["aid-drafts/".Length..];
        var draft = Path.Combine(AidDraftDir, rel.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(draft)) return Path.GetFullPath(draft);
        // 3) agent/… 相对 DataRoot
        if (normalized.StartsWith("agent/", StringComparison.OrdinalIgnoreCase))
        {
            var underAgent = Path.Combine(App.DataRoot, normalized.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(underAgent)) return Path.GetFullPath(underAgent);
        }
        var cwd = Path.Combine(Environment.CurrentDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(cwd)) return Path.GetFullPath(cwd);
        // 4) 兜底：只按文件名在草稿目录 / agent 目录里找（模型常把目录写错或只给文件名）
        var name = Path.GetFileName(rel);
        if (name.Length > 0)
        {
            var byName = Path.Combine(AidDraftDir, name);
            if (File.Exists(byName)) return Path.GetFullPath(byName);
            try
            {
                var agentRoot = Path.Combine(App.DataRoot, "agent");
                if (Directory.Exists(agentRoot))
                {
                    var hit = Directory.GetFiles(agentRoot, name, SearchOption.AllDirectories).FirstOrDefault();
                    if (hit is not null) return Path.GetFullPath(hit);
                }
            }
            catch { /* 搜索失败按找不到处理 */ }
        }
        return draft;
    }

    private static string ResolveAidArtifactPath(string raw)
    {
        var p = (raw ?? "").Trim();
        if (p.Length == 0) return "";
        if (File.Exists(p)) return Path.GetFullPath(p);
        var underAgent = Path.Combine(App.DataRoot, "agent", p);
        if (File.Exists(underAgent)) return underAgent;
        var agentRoot = Path.Combine(App.DataRoot, "agent");
        try
        {
            if (Directory.Exists(agentRoot))
            {
                var name = Path.GetFileName(p);
                if (name.Length > 0)
                {
                    var hit = Directory.GetFiles(agentRoot, name, SearchOption.AllDirectories).FirstOrDefault();
                    if (hit is not null) return hit;
                }
            }
        }
        catch { /* 搜索失败按找不到处理 */ }
        return "";
    }

    private static string SafeAidFileName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var ch in (s ?? "")) sb.Append(Array.IndexOf(bad, ch) >= 0 ? '_' : ch);
        var r = sb.ToString().Trim().Trim('.');
        // 模型常把 "xxx.html" 直接填进 name；去掉扩展名，避免写成 xxx.html.html
        if (r.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) r = r[..^5];
        else if (r.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)) r = r[..^4];
        r = r.Trim().Trim('.');
        if (r.Length == 0) r = "教具";
        if (r.Length > 60) r = r[..60];
        return r;
    }

    private static string LooseText(string s) =>
        new string((s ?? "").Where(c => !char.IsWhiteSpace(c) && c != '《' && c != '》' && c != '：' && c != ':').ToArray());

    private static List<string> GetStringArray(JsonElement args, string name)
    {
        var list = new List<string>();
        if (args.ValueKind != JsonValueKind.Object) return list;
        if (!args.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return list;
        foreach (var x in v.EnumerateArray())
            if (x.ValueKind == JsonValueKind.String && (x.GetString() ?? "").Length > 0) list.Add(x.GetString()!);
        return list;
    }

    private static string GetStrNode(JsonNode? n, string fallback = "")
    {
        if (n is JsonValue v && v.TryGetValue<string>(out var s)) return s ?? fallback;
        return fallback;
    }

    private static JsonObject? TryParseJsonObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            var nl = s.IndexOf('\n');
            if (nl > 0) s = s[(nl + 1)..];
            var end = s.LastIndexOf("```", StringComparison.Ordinal);
            if (end >= 0) s = s[..end];
            s = s.Trim();
        }
        var a = s.IndexOf('{');
        var b = s.LastIndexOf('}');
        if (a >= 0 && b > a)
        {
            try { return JsonNode.Parse(s[a..(b + 1)]) as JsonObject; }
            catch { /* 再试修复 */ }
        }
        try { return JsonNode.Parse(JsonRepair.Repair(s)) as JsonObject; }
        catch { return null; }
    }
}
