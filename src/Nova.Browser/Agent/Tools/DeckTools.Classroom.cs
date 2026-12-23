using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser.Agent.Tools;

/// <summary>课堂播放器工具：讲评、临时演示页、讲题课件模块、翻页控制（仅在课堂播放器宿主里注册）。</summary>
public static partial class DeckTools
{
    /// <summary>讲评：拍照学生解答后生成临时讲评课件并立即播放（只在实现 IAgentReviewHost 的宿主里注册）。</summary>
    public static AgentTool ClassroomReview() => new()
    {
        Name = "classroom.review",
        Brief = "生成临时讲评课件并播放",
        Description = "根据老师拍来的学生解题照片，生成一份临时讲评课件并在课堂播放器里立即播放（不保存到课件库）：同一页展示原题、学生解答照片、对错结论、步骤点评，并按步揭示正确解法与答案；播放时支持批注 / 手写 / 翻页等正常播放功能，讲完点「返回原课件」回到原课件原页。参数：title（讲评标题）；question / answer（题目与答案，缺省自动用当前播放页的题目与答案）；verdict（正确 / 部分正确 / 错误）；summary（整体评价）；steps（步骤点评数组：{title, detail, comment, ok}）；solution（正确解法分步，字符串数组）；variant（同类变式题，字符串或 {question, hint}）；photos（照片 id 或序号数组，缺省按本轮照片顺序自动对应）；一题多份解答时用 cases 数组一次传入多份（每份字段同上，可带 student 姓名，默认匿名）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["title"] = new JsonObject { ["type"] = "string", ["description"] = "讲评标题（可选，默认按当前页标题）" },
                ["question"] = new JsonObject { ["type"] = "string", ["description"] = "题目（可选，缺省用当前播放页题目）" },
                ["answer"] = new JsonObject { ["type"] = "string", ["description"] = "标准答案（可选，缺省用当前播放页答案）" },
                ["verdict"] = new JsonObject { ["type"] = "string", ["description"] = "对错结论：正确 / 部分正确 / 错误" },
                ["summary"] = new JsonObject { ["type"] = "string", ["description"] = "整体评价（可选）" },
                ["student"] = new JsonObject { ["type"] = "string", ["description"] = "学生姓名（可选，默认匿名）" },
                ["steps"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "步骤点评：每步 {title, detail, comment, ok}（ok=false 表示这一步有错）",
                    ["items"] = new JsonObject { ["type"] = "object" },
                },
                ["solution"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "正确解法分步（字符串数组，按步揭示）",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
                ["variant"] = new JsonObject { ["type"] = "string", ["description"] = "同类变式题（可选）" },
                ["photos"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "学生解答照片的附件 id 或序号（可选，缺省按本轮照片顺序自动对应）",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
                ["cases"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "一题多份解答时传多份：每份字段同本参数（student / verdict / summary / steps / solution / photos）",
                    ["items"] = new JsonObject { ["type"] = "object" },
                },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            if (ctx.Host is not IAgentReviewHost reviewHost)
                return ToolResult.Fail("当前窗口不支持课堂讲评播放：请在课堂播放器的 AI 侧栏里使用该工具");
            var pageInfo = ctx.Host is IAgentPageContextHost pageHost ? pageHost.CurrentPageInfo : null;
            var attachments = CurrentTurnAttachments(ctx);
            var built = ClassroomReviewDeck.Build(args, ctx.CoursewareTitle, pageInfo, attachments, autoAttachments: true);
            if (built.Path.Length == 0)
                return ToolResult.Fail(built.Error.Length > 0 ? built.Error : "生成讲评课件失败");
            var err = await reviewHost.PlayReviewFileAsync(built.Path, built.Title, ct);
            if (err.Length > 0) return ToolResult.Fail(err);
            return ToolResult.Success(
                $"已生成临时讲评课件《{built.Title}》（{built.Pages} 页）并开始播放；老师讲完点底部「返回原课件」回到原页。",
                new JsonObject
                {
                    ["title"] = built.Title,
                    ["pages"] = built.Pages,
                    ["path"] = built.Path,
                },
                [
                    new AgentArtifact { Kind = "review", Path = built.Path, Title = built.Title },
                ]);
        },
    };

    /// <summary>临时演示课件：现场出变式题 / 随堂练习 / 知识点小结 / 分步讲解，生成后立即播放。</summary>
    public static AgentTool ClassroomShow() => new()
    {
        Name = "classroom.show",
        Brief = "生成临时演示课件并播放",
        Description = "生成一份临时课件（不保存到课件库）并在课堂播放器立即播放，适合现场出变式题 / 随堂练习 / 知识点小结 / 分步讲解等。参数：title（课件标题，可选）；pages 数组（每页字段：title 页标题、question 题面或正文、notes 要点 / 讲解提示（字符串数组）、solution 解答 / 答案分步（字符串数组，按步揭示）、answer 最终答案、photos 照片附件 id（缺省不带照片）、verdict / summary 可选结论与评价）；单页时也可直接把字段写在根对象上。播放时支持批注 / 手写 / 翻页，底部「返回原课件」回到原页。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["title"] = new JsonObject { ["type"] = "string", ["description"] = "临时课件标题（可选）" },
                ["pages"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "页面数组：每页 {title, question, notes?, solution?, answer?, photos?}",
                    ["items"] = new JsonObject { ["type"] = "object" },
                },
                ["question"] = new JsonObject { ["type"] = "string", ["description"] = "单页时的题面（可选）" },
                ["notes"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "单页时的要点 / 提示（可选）",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
                ["solution"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "单页时的解答分步（可选，按步揭示）",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
                ["answer"] = new JsonObject { ["type"] = "string", ["description"] = "单页时的最终答案（可选）" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            if (ctx.Host is not IAgentReviewHost reviewHost)
                return ToolResult.Fail("当前窗口不支持临时课件播放：请在课堂播放器的 AI 侧栏里使用该工具");
            var pageInfo = ctx.Host is IAgentPageContextHost pageHost ? pageHost.CurrentPageInfo : null;
            var attachments = CurrentTurnAttachments(ctx);
            // 出变式题 / 小结时默认不把老师本轮发的学生照片贴到每一页（需要照片就显式传 photos）
            var built = ClassroomReviewDeck.Build(args, ctx.CoursewareTitle, pageInfo, attachments, autoAttachments: false);
            if (built.Path.Length == 0)
                return ToolResult.Fail(built.Error.Length > 0 ? built.Error : "生成临时课件失败");
            var err = await reviewHost.PlayReviewFileAsync(built.Path, built.Title, ct);
            if (err.Length > 0) return ToolResult.Fail(err);
            return ToolResult.Success(
                $"已生成临时课件《{built.Title}》（{built.Pages} 页）并开始播放；讲完点底部「返回原课件」回到原页。",
                new JsonObject
                {
                    ["title"] = built.Title,
                    ["pages"] = built.Pages,
                    ["path"] = built.Path,
                },
                [
                    new AgentArtifact { Kind = "review", Path = built.Path, Title = built.Title },
                ]);
        },
    };

    /// <summary>调用 Nova「讲题课件」模块（讲题引擎）生成一份讲题课件（带讲解动画 / 分镜）并播放。</summary>
    public static AgentTool ClassroomLecture() => new()
    {
        Name = "classroom.lecture",
        Brief = "调用讲题课件模块生成讲题并播放",
        Description = "调用 Nova 的「讲题课件」模块（讲题引擎）：按题目 problem 与答案 answer 生成一份带讲解动画 / 分镜的讲题课件，保存到课件库，并在课堂播放器里直接播放（play 默认 true）。problem / answer 缺省时自动使用当前播放页的题目与答案；可传 title（标题）；play=false 只生成不播放。讲题引擎未启动时会尝试自动拉起；未就绪 / 生成失败会把原因如实返回。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["problem"] = new JsonObject { ["type"] = "string", ["description"] = "题目（可选，缺省用当前播放页题目）" },
                ["answer"] = new JsonObject { ["type"] = "string", ["description"] = "答案 / 解析（可选，缺省用当前播放页答案）" },
                ["title"] = new JsonObject { ["type"] = "string", ["description"] = "讲题课件标题（可选）" },
                ["play"] = new JsonObject { ["type"] = "boolean", ["description"] = "生成后是否立即在播放器里播放，默认 true" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var pageInfo = ctx.Host is IAgentPageContextHost pageHost ? pageHost.CurrentPageInfo : null;
            var rawProblem = GetStr(args, "problem", "").Trim();
            if (rawProblem.Length == 0) rawProblem = (pageInfo?.Question ?? "").Trim();
            var rawAnswer = GetStr(args, "answer", "").Trim();
            if (rawAnswer.Length == 0) rawAnswer = (pageInfo?.Answer ?? "").Trim();
            if (rawProblem.Length == 0)
                return ToolResult.Fail("没有题目：请传入 problem，或先把播放器停在有题目的页面再调用");
            var title = GetStr(args, "title", "").Trim();
            var wantPlay = GetBool(args, "play", true);
            if (wantPlay && ctx.Host is not IAgentReviewHost)
                return ToolResult.Fail("当前窗口不支持播放讲题课件：请在课堂播放器的 AI 侧栏里使用该工具");

            var tc = TeachingContext.Current;
            var subject = (tc.Subject ?? "").Trim();
            var mathy = subject.Length == 0 || subject.Contains("数学") || subject.Contains("物理") ||
                        subject.Contains("化学") || subject.Contains("生物");
            var problem = mathy ? MathText.ToTex(rawProblem) : rawProblem;
            var answer = mathy ? MathText.ToTex(rawAnswer) : rawAnswer;

            // 模型端点：默认 Nova 默认模型；默认是未启动的 localhost 时优先用已配置的云端端点（与讲题课件窗口一致）
            var baseUrl = AppSettings.LlmBaseUrl;
            var apiKey = AppSettings.LlmKeyFor();
            var model = AppSettings.LlmModel;
            var label = "Nova 默认模型";
            if (baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase))
            {
                var alt = AppSettings.LlmEndpoints.FirstOrDefault(e =>
                    !string.IsNullOrWhiteSpace(e.BaseUrl) &&
                    !string.Equals(e.BaseUrl.TrimEnd('/'), baseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
                if (alt is not null)
                {
                    baseUrl = alt.BaseUrl;
                    apiKey = AppSettings.LlmKeyFor(alt.BaseUrl);
                    var altModel = alt.Model;
                    if (string.IsNullOrWhiteSpace(altModel))
                        AppSettings.LlmModelByBase.TryGetValue(AppSettings.LlmServiceKey(alt.BaseUrl), out altModel);
                    model = altModel ?? "";
                    label = alt.Display;
                }
            }
            var (engineOk, engineDetail) = await LessonEngineLauncher.EnsureRunningAsync(ct);
            if (!engineOk) return ToolResult.Fail("讲题引擎未就绪：" + engineDetail);
            var tags = new CoursewareTags
            {
                Term = tc.Term,
                Grade = tc.Grade ?? "",
                Subject = tc.Subject ?? "",
                Textbook = TeachingCurriculum.PreferredTextbook(tc.Grade ?? "", tc.Subject ?? ""),
            };
            var result = await LessonEngineClient.GenerateAsync(
                problem, answer,
                new LessonEngineClient.Endpoint { BaseUrl = baseUrl, ApiKey = apiKey, Model = model, Label = label },
                tags, ct);
            if (!result.Ok)
                return ToolResult.Fail("讲题课件生成失败：" + (result.Error.Length > 0 ? result.Error : "未知错误"));

            var source = new LessonEngineClient.SourceInfo
            {
                Problem = rawProblem,
                Answer = rawAnswer,
                Title = title,
                Model = label,
            };
            var path = LessonEngineClient.SaveLesson(result, tags, title.Length > 0 ? title : null, null, source);
            try { CoursewareStore.Forget(path); } catch { /* 刷新缓存失败不影响播放 */ }
            var savedTitle = title.Length > 0 ? title
                : (result.Title.Length > 0 ? result.Title : Path.GetFileNameWithoutExtension(path));
            var played = false;
            if (wantPlay && ctx.Host is IAgentReviewHost reviewHost)
            {
                var err = await reviewHost.PlayReviewFileAsync(path, savedTitle, ct);
                if (err.Length > 0) return ToolResult.Fail(err);
                played = true;
            }
            var data = new JsonObject
            {
                ["path"] = path,
                ["title"] = savedTitle,
                ["duration"] = result.Duration,
                ["played"] = played,
                ["warnings"] = new JsonArray(result.Warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
            };
            return ToolResult.Success(
                (played
                    ? $"已调用讲题课件模块生成《{savedTitle}》（约 {Math.Max(1, Math.Round(result.Duration))} 秒）并开始播放；讲完点底部「返回原课件」回到原页。"
                    : $"已调用讲题课件模块生成《{savedTitle}》并保存到课件库：{path}")
                + (result.Warnings.Count > 0 ? "（提示：" + string.Join("；", result.Warnings.Take(2)) + "）" : ""),
                data,
                [new AgentArtifact { Kind = "lecture", Path = path, Title = savedTitle }]);
        },
    };

    /// <summary>播放器翻页控制：next / prev / first / last / goto（配合 sleep 可定时自动翻页）。</summary>
    public static AgentTool ClassroomPage() => new()
    {
        Name = "classroom.page",
        Brief = "控制播放器翻页",
        Description = "控制当前课堂播放器翻页：action=next（下一页）、prev（上一页）、first（第一页）、last（最后一页）、goto（跳到指定页，需传 page，从 1 开始）。返回当前页号与总页数；已经在第一页 / 最后一页时会明确提示。做「每 5 秒翻下一页」时：先 sleep(seconds=5)，再 classroom.page(action=\"next\")，如此循环，直到返回「已经是最后一页」或老师喊停。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["action"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "翻页动作：next / prev / first / last / goto",
                },
                ["page"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "action=goto 时的目标页号（从 1 开始）",
                },
            },
            ["required"] = new JsonArray("action"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            if (ctx.Host is not IAgentPlaybackHost playback)
                return ToolResult.Fail("当前窗口不支持翻页控制：请在课堂播放器的 AI 侧栏里使用该工具");
            var action = GetStr(args, "action", "").Trim().ToLowerInvariant();
            if (action.Length == 0) return ToolResult.Fail("缺少 action（next / prev / first / last / goto）");
            var page = GetInt(args, "page", 0);
            var msg = await playback.PlaybackAsync(action, page, ct);
            if (msg.StartsWith("不支持", StringComparison.Ordinal) ||
                msg.StartsWith("无法", StringComparison.Ordinal) ||
                msg.StartsWith("失败", StringComparison.Ordinal) ||
                msg.StartsWith("播放器", StringComparison.Ordinal) ||
                msg.StartsWith("page 超出", StringComparison.Ordinal) ||
                msg.StartsWith("翻页失败", StringComparison.Ordinal))
                return ToolResult.Fail(msg);
            return ToolResult.Success(msg, new JsonObject { ["action"] = action, ["page"] = page, ["message"] = msg });
        },
    };

    /// <summary>等待工具（sleep）：让模型可以按时间间隔执行动作（如每 5 秒翻一页）。</summary>
    public static AgentTool SleepTool() => new()
    {
        Name = "sleep",
        Brief = "等待指定秒数",
        Description = "等待指定秒数后再继续下一步（例如老师要求「每 5 秒翻下一页」：循环执行 sleep(seconds=5) → classroom.page(next)）。支持小数秒，单次 0.2–60 秒；更长等待请连续调用。等待期间老师点「停止」会立即中断。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["seconds"] = new JsonObject
                {
                    ["type"] = "number",
                    ["description"] = "等待秒数（0.2–60；例如 5 表示 5 秒）",
                },
            },
            ["required"] = new JsonArray("seconds"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var raw = GetStr(args, "seconds", "").Trim();
            if (raw.Length == 0) raw = GetStr(args, "sec", "").Trim();
            if (raw.Length == 0) raw = GetStr(args, "s", "").Trim();
            raw = raw.TrimEnd('s', 'S', '秒').Trim();
            if (!double.TryParse(raw, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var seconds))
            {
                // 数字类型参数：直接取数值
                var d = GetDouble(args, "seconds", double.NaN);
                if (double.IsNaN(d)) return ToolResult.Fail("seconds 参数无效：需要数字秒数，例如 {\"seconds\":5}");
                seconds = d;
            }
            if (double.IsNaN(seconds) || double.IsInfinity(seconds))
                return ToolResult.Fail("seconds 参数无效：需要数字秒数，例如 {\"seconds\":5}");
            seconds = Math.Clamp(seconds, 0.2, 60);
            var ms = (int)Math.Round(seconds * 1000);
            await Task.Delay(ms, ct);
            var shown = Math.Abs(seconds - Math.Round(seconds)) < 0.05
                ? Math.Round(seconds).ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                : seconds.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            return ToolResult.Success($"已等待 {shown} 秒", new JsonObject { ["seconds"] = seconds });
        },
    };

    /// <summary>本轮老师发来的照片附件（最后一条带附件的用户消息）。</summary>
    private static List<AgentAttachment> CurrentTurnAttachments(AgentToolContext ctx)
    {
        try
        {
            for (var i = ctx.Session.Messages.Count - 1; i >= 0; i--)
            {
                var m = ctx.Session.Messages[i];
                if (m.Role == "user") return m.Attachments is { Count: > 0 } ? m.Attachments.ToList() : [];
            }
        }
        catch { /* 读不到附件按无照片处理 */ }
        return [];
    }
}
