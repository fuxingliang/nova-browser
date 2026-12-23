using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Nova.Browser.Agent.Render;

namespace Nova.Browser.Agent.Tools;

/// <summary>课件读写/校验/修订类工具（V1 最小闭环）。</summary>
public static partial class DeckTools
{
    /// <summary>
    /// 浏览器全局侧栏（scope=global）：同样注册完整课件工具，
    /// 老师可以直接在浏览器 AI 框里让助手生成/修改整课课件，不再被要求切到别的窗口。
    /// </summary>
    public static void RegisterGlobal(ToolRegistry r) => Register(r);

    public static void Register(ToolRegistry r)
    {
        RegisterAid(r);
        r.Register(ContextGet());
        r.Register(SleepTool());
        r.Register(DeckRead());
        r.Register(DeckPage());
        r.Register(DeckCover());
        r.Register(DeckValidate());
        r.Register(DeckContract());
        r.Register(DeckDraft());
        r.Register(DeckReview());
        r.Register(DeckEditPage());
        r.Register(DeckApplyYaml());
        r.Register(DeckSaveDraft());
        r.Register(DeckGenerate());
        r.Register(DeckPatch());
        r.Register(DeckPolish());
        r.Register(DeckRevert());
        r.Register(DeckRender());
        r.Register(DeckPlay());
        r.Register(TextbookLookup());
        r.Register(TextbookEnsureIndex());
        r.Register(TextbookFigureTool());
        r.Register(UserAsk());
        r.Register(TaskSet());
        RegisterMemory(r);
        RegisterCourseware(r);
        RegisterFiles(r);
        RegisterWeb(r);
    }

    private sealed class DeckState
    {
        public string Yaml { get; init; } = "";
        public WholeLesson? Lesson { get; init; }
        public string BaseDir { get; init; } = "";
        /// <summary>磁盘上已有课件的结构化原文（用于把已内联的包间 HTML 按页标题接回候选 yaml）。</summary>
        public WholeLesson? Existing { get; init; }
        /// <summary>来自草稿区时非空（deck.draft 产出的 draftId）。</summary>
        public string DraftId { get; init; } = "";
    }

    /// <summary>
    /// 解析工具要操作的课件来源：draftId（草稿区）→ 内联 yaml → path/当前课件。
    /// 草稿 / 内联 yaml 都只读不落课件库；baseDir 优先用当前课件目录以解析图片与包间。
    /// </summary>
    private static async Task<(DeckState? State, string Error)> ResolveWorkYamlAsync(
        AgentToolContext ctx, JsonElement args, CancellationToken ct)
    {
        var draftId = GetStr(args, "draftId", "").Trim();
        var baseDir = ctx.CoursewarePath is { Length: > 0 } cur ? Path.GetDirectoryName(cur) ?? "" : "";
        if (draftId.Length > 0)
        {
            var dy = AgentDraftStore.Load(draftId);
            if (dy is null) return (null, $"找不到草稿 {draftId}（可能已保存或删除）");
            var lesson = DeckPlan.BuildLessonFromYaml(dy, ctx.CoursewareTitle, baseDir);
            return (new DeckState { Yaml = dy, Lesson = lesson, BaseDir = baseDir, DraftId = draftId }, "");
        }
        var inline = GetStr(args, "yaml", "");
        if (inline.Length > 0)
        {
            var lesson = DeckPlan.BuildLessonFromYaml(inline, ctx.CoursewareTitle, baseDir);
            return (new DeckState { Yaml = inline, Lesson = lesson, BaseDir = baseDir }, "");
        }
        var st = await LoadStateAsync(ctx, GetStr(args, "path", ""), ct);
        return (st, "");
    }

    private static async Task<DeckState> LoadStateAsync(AgentToolContext ctx, string? path, CancellationToken ct)
    {
        var currentPath = ctx.CoursewarePath ?? "";
        var target = (path ?? "").Trim();
        var same = target.Length == 0 || string.Equals(Path.GetFullPath(target), Path.GetFullPath(currentPath), StringComparison.OrdinalIgnoreCase);
        if (same)
        {
            var yaml = await ctx.Host.GetCurrentYamlAsync(ct);
            var baseDir = currentPath.Length > 0 ? Path.GetDirectoryName(currentPath) ?? "" : "";
            WholeLesson? existing = null;
            if (currentPath.Length > 0 && File.Exists(currentPath))
            {
                try { existing = CoursewareLibraryWindow.LoadLesson(currentPath); } catch { /* 读不出就算了 */ }
            }
            var lesson = string.IsNullOrWhiteSpace(yaml) ? null : DeckPlan.BuildLessonFromYaml(yaml, ctx.CoursewareTitle, baseDir);
            RestoreEmbeds(lesson, existing);
            return new DeckState { Yaml = yaml ?? "", Lesson = lesson, BaseDir = baseDir, Existing = existing };
        }
        var loaded = CoursewareLibraryWindow.LoadLesson(target);
        var y2 = loaded is null ? "" : DeckYaml.Write(loaded);
        return new DeckState
        {
            Yaml = y2,
            Lesson = loaded,
            BaseDir = Path.GetDirectoryName(target) ?? "",
            Existing = loaded,
        };
    }

    /// <summary>候选 yaml 只有 embed.src：把磁盘上已有课件里已内联的包间 HTML 按页标题接回，避免误报缺包间。</summary>
    private static void RestoreEmbeds(WholeLesson? candidate, WholeLesson? existing)
    {
        if (candidate is null || existing is null) return;
        var byTitle = existing.Cycles.SelectMany(c => c.Slides)
            .Where(s => s.Embed is { Html.Length: > 0 })
            .GroupBy(s => s.Title)
            .ToDictionary(g => g.Key, g => g.First().Embed!);
        if (byTitle.Count == 0) return;
        foreach (var s in candidate.Cycles.SelectMany(c => c.Slides))
        {
            if (s.Embed is null || s.Embed.Html.Length > 0) continue;
            if (byTitle.TryGetValue(s.Title, out var old)) s.Embed.Html = old.Html;
        }
    }

    private sealed record Validation(
        List<string> ContractErrors,
        List<string> CheckErrors,
        List<string> CognitiveWarnings,
        List<string> BudgetWarnings,
        WholeLesson? Lesson);

    private static Validation Validate(DeckState st, string title)
    {
        // 结构闸与语义检查分开返回，避免像 ContractPack.ValidateYaml 那样把 Check 结果重复算进 ContractErrors
        var contract = ContractPack.ValidateStructure(st.Yaml);
        var check = new List<string>();
        WholeLesson? lesson = null;
        try
        {
            lesson = DeckPlan.BuildLessonFromYaml(st.Yaml, title, st.BaseDir);
        }
        catch (Exception ex)
        {
            check.Add("解析 yaml 失败：" + ex.GetBaseException().Message);
        }
        if (lesson is null || lesson.Cycles.Count == 0)
            check.Add("yaml 里没有读出可用的页面");
        RestoreEmbeds(lesson, st.Existing);
        var cognitive = new List<string>();
        var budget = new List<string>();
        if (lesson is not null && lesson.Cycles.Count > 0)
        {
            try
            {
                check.AddRange(DeckPlan.Check(lesson, trustPlan: true));
                cognitive.AddRange(DeckPlan.CognitiveWarnings(lesson));
                budget.AddRange(DeckPlan.BudgetWarnings(lesson));
            }
            catch (Exception ex)
            {
                check.Add("校验异常：" + ex.GetBaseException().Message);
            }
        }
        return new Validation(contract, check, cognitive, budget, lesson);
    }

    /// <summary>Check 提示的类别（冒号 / 括号前的部分），用于判断某类质量项是否原本就存在。</summary>
    private static string CheckCategory(string msg)
    {
        var s = (msg ?? "").Trim();
        if (s.StartsWith("Check: ", StringComparison.Ordinal)) s = s[7..];
        var cut = s.IndexOfAny(['：', ':', '（']);
        return cut > 0 ? s[..cut] : s;
    }

    /// <summary>
    /// 只拦本次修改新引入的错误：原课件本来就有的契约 / 质量检查项（例如旧 define 页被提示「定义卡被误用」）
    /// 不应挡住老师这次只改字号 / 改封面之类的单页保存。
    /// </summary>
    private static List<string> FilterPreexistingErrors(Validation next, Validation baseline)
    {
        var errors = new List<string>();
        var baseContract = new HashSet<string>(baseline.ContractErrors, StringComparer.Ordinal);
        foreach (var e in next.ContractErrors)
            if (!baseContract.Contains(e)) errors.Add(e);
        var baseExact = new HashSet<string>(baseline.CheckErrors, StringComparer.Ordinal);
        var baseCats = new HashSet<string>(baseline.CheckErrors.Select(CheckCategory), StringComparer.Ordinal);
        foreach (var e in next.CheckErrors)
        {
            if (baseExact.Contains(e)) continue;
            if (baseCats.Contains(CheckCategory(e))) continue;
            errors.Add(e);
        }
        return errors;
    }

    private static JsonArray ToArray(IEnumerable<string> list)
    {
        var arr = new JsonArray();
        foreach (var s in list) arr.Add(s);
        return arr;
    }

    private static AgentTool ContextGet() => new()
    {
        Name = "context.get",
        Brief = "读取当前课件上下文",
        Description = "读取当前界面上下文：范围、当前课件标题/路径、选中页、教学上下文（学期/年级/学科/教材/章节）、工作区等。",
        Handler = (ctx, _, _) =>
        {
            JsonObject teaching;
            try
            {
                var tc = TeachingContext.Current;
                teaching = new JsonObject
                {
                    ["term"] = tc.Term,
                    ["grade"] = tc.Grade,
                    ["subject"] = tc.Subject,
                    ["textbook"] = tc.Textbook,
                    ["chapterId"] = tc.ChapterId,
                    ["chapterName"] = tc.ChapterName,
                    ["chapterPath"] = tc.ChapterPath,
                };
            }
            catch { teaching = new JsonObject(); }
            var data = new JsonObject
            {
                ["scope"] = ctx.Host.Scope,
                ["courseware"] = new JsonObject
                {
                    ["path"] = ctx.CoursewarePath ?? "",
                    ["title"] = ctx.CoursewareTitle,
                },
                ["selectedPage"] = ctx.Host.SelectedPage,
                ["teaching"] = teaching,
                ["workspace"] = new JsonObject
                {
                    ["path"] = ctx.Session.WorkspacePath,
                },
                ["model"] = new JsonObject
                {
                    ["baseUrl"] = ctx.Model.BaseUrl,
                    ["model"] = ctx.Model.Model,
                    ["toolsSupported"] = AgentLlmClient.ToolsSupported(ctx.Model.BaseUrl, ctx.Model.Model),
                },
            };
            return Task.FromResult(ToolResult.Success("已读取当前上下文", data));
        },
    };

    private static AgentTool DeckRead() => new()
    {
        Name = "deck.read",
        Brief = "读取当前课件结构",
        Description = "读取课件摘要：标题、年级、学科、时长、环节、页列表（标题/页型/分钟/揭示数/几何/包间）。可选传 includeYaml=true 一并取回完整 lesson.yaml；draftId 可读取草稿，不传则读课件库/当前课件。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "可选：课件路径；不传=当前课件" },
                ["draftId"] = new JsonObject { ["type"] = "string", ["description"] = "可选：读取 deck.draft 产生的草稿" },
                ["includeYaml"] = new JsonObject { ["type"] = "boolean", ["description"] = "是否返回完整 lesson.yaml，默认 false" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var includeYaml = GetBool(args, "includeYaml", false);
            var (st, rerr) = await ResolveWorkYamlAsync(ctx, args, ct);
            if (st is null) return ToolResult.Fail(rerr);
            if (st.Lesson is null || string.IsNullOrWhiteSpace(st.Yaml))
                return ToolResult.Fail("读不出课件数据（当前没有课件，或路径无效）");
            var lesson = st.Lesson;
            var pages = new JsonArray();
            foreach (var cycle in lesson.Cycles)
            {
                foreach (var s in cycle.Slides)
                {
                    pages.Add(new JsonObject
                    {
                        ["title"] = s.Title,
                        ["type"] = s.Type ?? "",
                        ["cycle"] = cycle.Label,
                        ["minutes"] = s.Minutes,
                        ["reveals"] = s.Reveal.Count,
                        ["hasGeo"] = s.Blocks.Any(b => b.Type == "geo"),
                        ["hasEmbed"] = s.Embed is not null,
                    });
                }
            }
            var data = new JsonObject
            {
                ["title"] = lesson.Title,
                ["grade"] = lesson.Grade,
                ["subject"] = lesson.Subject,
                ["textbook"] = lesson.Textbook,
                ["duration"] = lesson.Duration,
                ["cycles"] = lesson.Cycles.Count,
                ["pagesCount"] = lesson.Cycles.Sum(c => c.Slides.Count),
                ["pages"] = pages,
            };
            if (includeYaml) data["yaml"] = st.Yaml;
            return ToolResult.Success($"《{lesson.Title}》：{lesson.Cycles.Count} 个环节 · {lesson.Cycles.Sum(c => c.Slides.Count)} 页", data);
        },
    };

    private static AgentTool DeckPage() => new()
    {
        Name = "deck.page",
        Brief = "只读取课件的某一页",
        Description = "只读取课件/草稿的某一页内容：返回该页的 lesson.yaml 片段（pageYaml，含 meta 与单页 slide）与摘要（页型/环节/分钟/揭示数/块数/是否有几何或外部教具），省上下文。按 page（从 1 开始）或 pageTitle（包含即可）定位；draftId 可读草稿。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["pageTitle"] = new JsonObject { ["type"] = "string", ["description"] = "页标题（包含即可）" },
                ["page"] = new JsonObject { ["type"] = "integer", ["description"] = "页序号（从 1 开始）" },
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "可选：课件路径；不传=当前课件" },
                ["draftId"] = new JsonObject { ["type"] = "string", ["description"] = "可选：读 deck.draft 产生的草稿" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var (st, rerr) = await ResolveWorkYamlAsync(ctx, args, ct);
            if (st is null) return ToolResult.Fail(rerr);
            if (st.Lesson is null || string.IsNullOrWhiteSpace(st.Yaml))
                return ToolResult.Fail("读不出课件数据（当前没有课件，或路径无效）");
            var lesson = st.Lesson;
            var wantPage = GetInt(args, "page", 0);
            var wantTitle = GetStr(args, "pageTitle", "").Trim();
            if (wantPage <= 0 && wantTitle.Length == 0) wantTitle = ctx.SelectedPage.Trim();
            if (wantPage <= 0 && wantTitle.Length == 0)
                return ToolResult.Fail("请传 page（从 1 开始）或 pageTitle 指定要看哪一页");

            WholeCycle? hitCycle = null;
            WholeSlide? hitSlide = null;
            var hitIndex = -1;
            var total = 0;
            var titles = new List<string>();
            var loose = LooseTitle(wantTitle);
            foreach (var c in lesson.Cycles)
            {
                foreach (var s in c.Slides)
                {
                    total++;
                    titles.Add(s.Title ?? "");
                    if (wantPage > 0)
                    {
                        if (total == wantPage) { hitCycle = c; hitSlide = s; hitIndex = total; }
                        continue;
                    }
                    if (hitSlide is not null) continue;
                    var t = s.Title ?? "";
                    if (string.Equals(t.Trim(), wantTitle, StringComparison.OrdinalIgnoreCase) ||
                        t.Contains(wantTitle, StringComparison.OrdinalIgnoreCase) ||
                        (loose.Length > 0 && LooseTitle(t).Contains(loose, StringComparison.Ordinal)))
                    {
                        hitCycle = c; hitSlide = s; hitIndex = total;
                    }
                }
            }
            if (hitSlide is null || hitCycle is null)
            {
                var hint = string.Join("、", titles.Where(t => t.Length > 0).Take(12));
                var err = wantPage > 0
                    ? $"page 超出范围：共 {total} 页（1–{total}）"
                    : $"没有标题包含「{wantTitle}」的页。可用页标题：{hint}";
                return ToolResult.Fail(err);
            }

            var single = new WholeLesson
            {
                Title = lesson.Title,
                Grade = lesson.Grade,
                Subject = lesson.Subject,
                Textbook = lesson.Textbook,
                Chapter = lesson.Chapter,
                LessonType = lesson.LessonType,
                Duration = lesson.Duration,
                // 封面字段随 meta 一并返回，模型改封面版式/文字时才能看到并回写
                Brand = lesson.Brand,
                Edition = lesson.Edition,
                LessonNo = lesson.LessonNo,
                LessonName = lesson.LessonName,
                Period = lesson.Period,
                Org = lesson.Org,
                CoverVariant = lesson.CoverVariant,
                CoverWatermark = lesson.CoverWatermark,
                CoverScales = new Dictionary<string, double>(lesson.CoverScales),
            };
            single.Cycles.Add(new WholeCycle
            {
                Id = hitCycle.Id,
                Label = hitCycle.Label,
                Minutes = hitCycle.Minutes,
                Slides = [hitSlide],
            });
            var pageYaml = DeckYaml.Write(single);
            var summary = new JsonObject
            {
                ["index"] = hitIndex,
                ["total"] = total,
                ["title"] = hitSlide.Title,
                ["type"] = hitSlide.Type ?? "",
                ["cycle"] = hitCycle.Label,
                ["minutes"] = hitSlide.Minutes,
                ["reveals"] = hitSlide.Reveal.Count,
                ["blocks"] = hitSlide.Blocks.Count,
                ["figures"] = hitSlide.Figures.Count,
                ["hasGeo"] = hitSlide.Blocks.Any(b => b.Type == "geo"),
                ["hasEmbed"] = hitSlide.Embed is not null,
                ["hasWidget"] = hitSlide.Widget is not null,
            };
            var data = new JsonObject
            {
                ["pageYaml"] = pageYaml,
                ["slideSummary"] = summary,
            };
            return ToolResult.Success($"已读取第 {hitIndex} 页《{hitSlide.Title}》", data);
        },
    };

    private static AgentTool DeckCover() => new()
    {
        Name = "deck.cover",
        Brief = "调整整课封面（版式/文字/水印/字号）",
        Description = "调整当前课件（或 draftId 草稿）的封面：只改传入字段，其余保留。variant：\"A\" 左对齐 / \"B\" 居中对称（老师要求「封面居中 / 对称」就传 B）；watermark：右下水印公式（空串清除）；scales：各行字号倍率 {brand, edition, chapter, no, lesson, period, org, wm}（0.5–2.5，合并更新）；brand / edition / lessonNo / lessonName / period / org：封面各行文字。封面版式是整课 meta 字段，不要用 file.* 去搜 HTML 模板。改动后自动校验、checkpoint 并保存。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["draftId"] = new JsonObject { ["type"] = "string", ["description"] = "可选：改草稿；不传=改当前课件" },
                ["variant"] = new JsonObject { ["type"] = "string", ["description"] = "封面版式：A=左对齐、B=居中对称；空串=按课题长度自动" },
                ["watermark"] = new JsonObject { ["type"] = "string", ["description"] = "封面右下水印公式，空串清除" },
                ["scales"] = new JsonObject
                {
                    ["type"] = "object",
                    ["description"] = "各行字号倍率（0.5–2.5）：brand / edition / chapter / no / lesson / period / org / wm",
                    ["additionalProperties"] = new JsonObject { ["type"] = "number" },
                },
                ["brand"] = new JsonObject { ["type"] = "string", ["description"] = "封面品牌行" },
                ["edition"] = new JsonObject { ["type"] = "string", ["description"] = "封面版本行" },
                ["lessonNo"] = new JsonObject { ["type"] = "string", ["description"] = "封面节号" },
                ["lessonName"] = new JsonObject { ["type"] = "string", ["description"] = "封面课题行" },
                ["period"] = new JsonObject { ["type"] = "string", ["description"] = "封面课时胶囊" },
                ["org"] = new JsonObject { ["type"] = "string", ["description"] = "封面单位行" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var draftId = GetStr(args, "draftId", "").Trim();
            var isDraft = draftId.Length > 0;
            DeckState st;
            if (isDraft)
            {
                var (ds, derr) = await ResolveWorkYamlAsync(ctx, args, ct);
                if (ds is null) return ToolResult.Fail(derr);
                st = ds;
            }
            else
            {
                st = await LoadStateAsync(ctx, null, ct);
            }
            if (string.IsNullOrWhiteSpace(st.Yaml))
                return ToolResult.Fail(isDraft ? "找不到草稿内容" : "当前没有可修改的课件，请先生成或选中一份课件");
            var lesson = st.Lesson ?? DeckPlan.BuildLessonFromYaml(st.Yaml, ctx.CoursewareTitle, st.BaseDir);
            if (lesson is null)
                return ToolResult.Fail("课件解析失败，无法修改封面");

            string? StrArg(params string[] names)
            {
                if (args.ValueKind != JsonValueKind.Object) return null;
                foreach (var n in names)
                {
                    if (!args.TryGetProperty(n, out var v)) continue;
                    return v.ValueKind switch
                    {
                        JsonValueKind.String => v.GetString() ?? "",
                        JsonValueKind.Number => v.GetRawText(),
                        JsonValueKind.Null => "",
                        _ => v.GetRawText(),
                    };
                }
                return null;
            }

            var changed = new List<string>();
            var variant = StrArg("variant", "coverVariant", "cover_variant");
            if (variant is not null)
            {
                var v = variant.Trim().ToUpperInvariant();
                if (v is "AUTO" or "自动") v = "";
                if (v is not ("" or "A" or "B"))
                    return ToolResult.Fail("variant 只能是 \"A\"（左对齐）或 \"B\"（居中对称），或空串自动");
                lesson.CoverVariant = v;
                changed.Add("版式=" + (v.Length == 0 ? "自动" : v));
            }
            var watermark = StrArg("watermark", "coverWatermark", "cover_watermark");
            if (watermark is not null)
            {
                lesson.CoverWatermark = watermark.Trim();
                changed.Add(lesson.CoverWatermark.Length == 0 ? "清除水印" : "水印=" + lesson.CoverWatermark);
            }
            var brand = StrArg("brand");
            if (brand is not null) { lesson.Brand = brand.Trim(); changed.Add("品牌行"); }
            var edition = StrArg("edition");
            if (edition is not null) { lesson.Edition = edition.Trim(); changed.Add("版本行"); }
            var lessonNo = StrArg("lessonNo", "lesson_no");
            if (lessonNo is not null) { lesson.LessonNo = lessonNo.Trim(); changed.Add("节号"); }
            var lessonName = StrArg("lessonName", "lesson_name");
            if (lessonName is not null) { lesson.LessonName = lessonName.Trim(); changed.Add("课题行"); }
            var period = StrArg("period");
            if (period is not null) { lesson.Period = period.Trim(); changed.Add("课时胶囊"); }
            var org = StrArg("org");
            if (org is not null) { lesson.Org = org.Trim(); changed.Add("单位行"); }

            JsonElement scalesEl = default;
            var hasScales = args.ValueKind == JsonValueKind.Object &&
                            (args.TryGetProperty("scales", out scalesEl) ||
                             args.TryGetProperty("coverScales", out scalesEl) ||
                             args.TryGetProperty("cover_scales", out scalesEl));
            if (hasScales)
            {
                if (scalesEl.ValueKind != JsonValueKind.Object)
                    return ToolResult.Fail("scales 要是对象，如 {\"brand\": 1.2, \"lesson\": 1.1}");
                foreach (var p in scalesEl.EnumerateObject())
                {
                    double n;
                    if (p.Value.ValueKind == JsonValueKind.Number) n = p.Value.GetDouble();
                    else if (p.Value.ValueKind == JsonValueKind.String &&
                             double.TryParse(p.Value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) n = parsed;
                    else return ToolResult.Fail($"scales.{p.Name} 不是数字");
                    if (n <= 0) lesson.CoverScales.Remove(p.Name);
                    else lesson.CoverScales[p.Name] = Math.Clamp(n, 0.5, 2.5);
                }
                changed.Add("字号调整");
            }
            if (changed.Count == 0)
                return ToolResult.Fail("没有提供要修改的封面字段（variant / watermark / scales / brand / edition / lessonNo / lessonName / period / org）");

            var newYaml = DeckYaml.Write(lesson);
            var validation = Validate(new DeckState { Yaml = newYaml, BaseDir = st.BaseDir, Existing = isDraft ? null : st.Existing }, ctx.CoursewareTitle);
            var errors = isDraft
                ? validation.ContractErrors.Concat(validation.CheckErrors).ToList()
                : FilterPreexistingErrors(validation, Validate(st, ctx.CoursewareTitle));
            var warnings = new JsonObject
            {
                ["cognitive"] = ToArray(validation.CognitiveWarnings),
                ["budget"] = ToArray(validation.BudgetWarnings),
            };
            var coverData = new JsonObject
            {
                ["coverVariant"] = lesson.CoverVariant,
                ["coverWatermark"] = lesson.CoverWatermark,
                ["coverScales"] = new JsonObject(lesson.CoverScales.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))),
                ["brand"] = lesson.Brand,
                ["edition"] = lesson.Edition,
                ["lessonNo"] = lesson.LessonNo,
                ["lessonName"] = lesson.LessonName,
                ["period"] = lesson.Period,
                ["org"] = lesson.Org,
            };
            if (isDraft)
            {
                AgentDraftStore.Update(draftId, newYaml);
                var ddata = new JsonObject
                {
                    ["draftId"] = draftId,
                    ["cover"] = coverData.DeepClone(),
                    ["errors"] = ToArray(errors),
                    ["warnings"] = warnings.DeepClone(),
                };
                var dsum = $"草稿 {draftId} 封面已更新：" + string.Join("；", changed)
                           + (errors.Count > 0 ? $"；仍有 {errors.Count} 条校验错误" : "；校验通过");
                return ToolResult.Success(dsum, ddata);
            }
            var targetPath = ctx.CoursewarePath ?? "";
            if (targetPath.Length == 0)
                return ToolResult.Fail("当前没有关联的课件文件，无法保存封面修改");
            if (errors.Count > 0)
                return ToolResult.Fail("未保存：修改后校验未通过：" + string.Join("；", errors.Take(5)),
                    $"校验未通过（{errors.Count} 条）：{string.Join("；", errors.Take(2))}，未保存");

            var diff = DeckRevisions.Diff(st.Yaml, newYaml);
            var items = ParseDiffItems(diff);
            if (items.Count == 0) items.Add(("封面", "change", "改封面"));
            var note = "封面：" + string.Join("、", changed);
            var checkpointId = AgentCheckpointStore.Create(targetPath, "cover", note);
            EmitLive(ctx, "page_editing", new JsonObject { ["page"] = 1, ["title"] = "封面" });
            var outcome = await ctx.Host.ApplyYamlAsync(newYaml, "cover", note, ct);
            EmitLive(ctx, "page_edited", new JsonObject { ["page"] = 1, ["title"] = "封面", ["ok"] = outcome.Ok });
            if (!outcome.Ok)
                return ToolResult.Fail(string.IsNullOrWhiteSpace(outcome.Error) ? "保存失败" : outcome.Error);
            var csId = "cs_" + Guid.NewGuid().ToString("N")[..10];
            ctx.Emit(AgentEvents.ChangeSet(csId, "cover", items, "applied", checkpointId, true));
            var data = new JsonObject
            {
                ["path"] = outcome.Path,
                ["checkpointId"] = checkpointId,
                ["cover"] = coverData.DeepClone(),
                ["diff"] = diff,
                ["warnings"] = warnings.DeepClone(),
            };
            return ToolResult.Success("已更新封面：" + string.Join("；", changed), data);
        },
    };

    private static string LooseTitle(string s) =>
        new string((s ?? "").Where(c => !char.IsWhiteSpace(c) && c != '《' && c != '》' && c != '：' && c != ':').ToArray());

    private static AgentTool DeckPlay() => new()
    {
        Name = "deck.play",
        Brief = "播放当前课件（可定位到指定页）",
        Description = "打开课堂播放器播放当前课件，并可定位到指定页。用 pageTitle（页标题，包含即可）或 page（页序号，从 1 开始）指定页；都不传时按当前选中页（没有则从头）播放。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["pageTitle"] = new JsonObject { ["type"] = "string", ["description"] = "页标题（包含即可）" },
                ["page"] = new JsonObject { ["type"] = "integer", ["description"] = "页序号（从 1 开始）" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var path = ctx.CoursewarePath ?? "";
            if (path.Length == 0 || !File.Exists(path))
                return ToolResult.Fail("当前没有可播放的课件（请先选中或生成一份整课课件）");
            var lesson = CoursewareLibraryWindow.LoadLesson(path);
            if (lesson is null || lesson.Cycles.Count == 0)
                return ToolResult.Fail("读不出课件页面，无法播放");
            var wantPage = GetInt(args, "page", 0);
            var wantTitle = GetStr(args, "pageTitle", "").Trim();
            var fromSelection = wantPage <= 0 && wantTitle.Length == 0;
            if (fromSelection) wantTitle = ctx.SelectedPage.Trim();

            var hitIndex = 0;
            var hitTitle = "";
            var total = 0;
            var titles = new List<string>();
            var loose = LooseTitle(wantTitle);
            foreach (var c in lesson.Cycles)
            {
                foreach (var s in c.Slides)
                {
                    total++;
                    var t = s.Title ?? "";
                    titles.Add(t);
                    if (wantPage <= 0 && wantTitle.Length == 0) continue;
                    if (hitIndex > 0) continue;
                    if (wantPage > 0)
                    {
                        if (total == wantPage) { hitIndex = total; hitTitle = t; }
                    }
                    else if (string.Equals(t.Trim(), wantTitle, StringComparison.OrdinalIgnoreCase) ||
                             t.Contains(wantTitle, StringComparison.OrdinalIgnoreCase) ||
                             (loose.Length > 0 && LooseTitle(t).Contains(loose, StringComparison.Ordinal)))
                    {
                        hitIndex = total;
                        hitTitle = t;
                    }
                }
            }
            if (wantPage > 0 && hitIndex <= 0)
                return ToolResult.Fail($"page 超出范围：共 {total} 页（1–{total}）");
            if (!fromSelection && wantPage <= 0 && wantTitle.Length > 0 && hitIndex <= 0)
                return ToolResult.Fail($"没有标题包含「{wantTitle}」的页。可用页标题：{string.Join("、", titles.Where(t => t.Length > 0).Take(12))}");

            var err = await ctx.Host.PlayAsync(hitIndex, ct);
            if (!string.IsNullOrEmpty(err)) return ToolResult.Fail(err);
            var data = new JsonObject
            {
                ["path"] = path,
                ["page"] = hitIndex,
                ["pageTitle"] = hitTitle,
                ["total"] = total,
            };
            var summary = hitIndex > 0
                ? $"已打开播放器并定位到第 {hitIndex} 页《{hitTitle}》"
                : $"已打开播放器播放《{lesson.Title}》";
            return ToolResult.Success(summary, data);
        },
    };

    private static AgentTool UserAsk() => new()
    {
        Name = "user.ask",
        Brief = "向老师追问缺少的信息",
        Description = "在对话里向老师提问（缺年级 / 学科 / 课题 / 要求等必要信息时用）。question 必填；可带 options 给出 2–4 个可选答案（前端显示为可点选项）。提问后本轮直接结束，不要继续调用其他工具或编造信息。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["question"] = new JsonObject { ["type"] = "string", ["description"] = "要问老师的问题" },
                ["options"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "可选：2–4 个候选答案",
                },
            },
            ["required"] = new JsonArray("question"),
            ["additionalProperties"] = true,
        },
        Handler = (ctx, args, _) =>
        {
            var question = GetStr(args, "question", "").Trim();
            if (question.Length == 0) return Task.FromResult(ToolResult.Fail("请传 question（要问老师的问题）"));
            var options = GetStringArray(args, "options")
                .Select(x => x.Trim()).Where(x => x.Length > 0).Take(6).ToList();
            ctx.Emit(AgentEvents.Ask(question, options));
            var arr = new JsonArray();
            foreach (var o in options) arr.Add(o);
            var data = new JsonObject
            {
                ["question"] = question,
                ["options"] = arr,
                ["awaitingUser"] = true,
            };
            return Task.FromResult(ToolResult.Success("已向老师提问，等待老师回答", data));
        },
    };

    private static AgentTool DeckValidate() => new()
    {
        Name = "deck.validate",
        Brief = "校验当前课件",
        Description = "对课件/草稿做规范结构校验与双闸（Check / 认知提示 / 版面预算），返回结构化问题列表。可传 draftId（草稿）或 yaml（内联文本）；都不传=当前课件。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["yaml"] = new JsonObject { ["type"] = "string", ["description"] = "可选：直接校验一份 yaml；不传=当前课件" },
                ["draftId"] = new JsonObject { ["type"] = "string", ["description"] = "可选：校验 deck.draft 产生的草稿" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var (st, rerr) = await ResolveWorkYamlAsync(ctx, args, ct);
            if (st is null || string.IsNullOrWhiteSpace(st.Yaml))
                return ToolResult.Fail(rerr.Length > 0 ? rerr : "当前没有可校验的课件");
            var v = Validate(st, ctx.CoursewareTitle);
            var data = new JsonObject
            {
                ["contractErrors"] = ToArray(v.ContractErrors),
                ["checkErrors"] = ToArray(v.CheckErrors),
                ["cognitiveWarnings"] = ToArray(v.CognitiveWarnings),
                ["budgetWarnings"] = ToArray(v.BudgetWarnings),
            };
            var total = v.ContractErrors.Count + v.CheckErrors.Count + v.CognitiveWarnings.Count + v.BudgetWarnings.Count;
            var summary = total == 0
                ? "校验通过：0 错误 0 提示"
                : $"校验完成：{v.ContractErrors.Count + v.CheckErrors.Count} 错误、{v.CognitiveWarnings.Count} 认知提示、{v.BudgetWarnings.Count} 版面提示";
            return ToolResult.Success(summary, data);
        },
    };

    private static AgentTool DeckContract() => new()
    {
        Name = "deck.contract",
        Brief = "读取课件写作规范",
        Description = "读取 Nova 课件写作规范，供你自己编写或修改 lesson.yaml 时查阅。part：rules（硬规则，默认）/ guide（完整指南与字段表）/ schema（机器校验 schema）/ example（随包完整示例）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["part"] = new JsonObject { ["type"] = "string", ["description"] = "rules / guide / schema / example，默认 rules" },
            },
            ["additionalProperties"] = true,
        },
        Handler = (_, args, _) =>
        {
            var part = GetStr(args, "part", "rules").Trim().ToLowerInvariant();
            string text;
            if (part is "guide" or "schema" or "example")
            {
                var files = ContractPack.Build();
                var key = part == "guide" ? "guide.md" : part == "schema" ? "schema.json" : "examples/lesson-5.1.1.yaml";
                text = files.TryGetValue(key, out var bytes) ? Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF') : "";
                if (text.Length == 0) return Task.FromResult(ToolResult.Fail("规范包里没有 " + key));
            }
            else
            {
                part = "rules";
                text = ContractPack.PromptRules();
            }
            var data = new JsonObject { ["part"] = part, ["text"] = text };
            return Task.FromResult(ToolResult.Success($"已读取规范（{part}，{text.Length} 字）", data));
        },
    };

    private static AgentTool DeckDraft() => new()
    {
        Name = "deck.draft",
        Brief = "生成或存入一份课件草稿",
        Description = "在草稿区生成一份候选整课课件（返回 draftId，不保存到课件库、不覆盖当前课件）：默认调用模型按 Nova 规范与教材依据写 lesson.yaml；也可传 yaml 直接把你写好的 lesson.yaml 存成草稿。返回页数、校验问题与提示；之后用 deck.review 截图评审、deck.edit_page 改单页、deck.save_draft 保存为新课件。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["topic"] = new JsonObject { ["type"] = "string", ["description"] = "课题（保留节号）；传了 yaml 时可不填" },
                ["grade"] = new JsonObject { ["type"] = "string", ["description"] = "年级，缺省用上下文" },
                ["subject"] = new JsonObject { ["type"] = "string", ["description"] = "学科，缺省用上下文" },
                ["textbook"] = new JsonObject { ["type"] = "string", ["description"] = "教材版本" },
                ["chapter"] = new JsonObject { ["type"] = "string", ["description"] = "章节名" },
                ["duration"] = new JsonObject { ["type"] = "integer", ["description"] = "课时分钟，默认 45" },
                ["lessonType"] = new JsonObject { ["type"] = "string", ["description"] = "课型，默认新授课" },
                ["requirements"] = new JsonObject { ["type"] = "string", ["description"] = "老师要求" },
                ["yaml"] = new JsonObject { ["type"] = "string", ["description"] = "可选：直接提供一份 lesson.yaml 作为草稿（不调用内层模型）" },
                ["includeYaml"] = new JsonObject { ["type"] = "boolean", ["description"] = "是否把草稿 yaml 一并返回，默认 false" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var supplied = GetStr(args, "yaml", "").Trim();
            var topic = GetStr(args, "topic", "").Trim();
            var yaml = "";
            TextbookIndex.Source? tbc = null;
            var textbookIngested = false;
            EmitLive(ctx, "draft_start", new JsonObject { ["topic"] = topic.Length > 0 ? topic : "课件草稿" });
            if (supplied.Length > 0)
            {
                yaml = StripYamlFences(supplied);
            }
            else
            {
                if (topic.Length == 0)
                {
                    EmitLive(ctx, "draft_done", new JsonObject { ["ok"] = false, ["topic"] = "", ["error"] = "缺少 topic" });
                    return ToolResult.Fail("缺少 topic（或直接传 yaml 存成草稿）");
                }
                var tags = CoursewareTags.FromContext();
                var grade = GetStr(args, "grade", "").Trim();
                if (grade.Length == 0) grade = tags.Grade.Length > 0 ? tags.Grade : "七年级";
                var subject = GetStr(args, "subject", "").Trim();
                if (subject.Length == 0) subject = tags.Subject.Length > 0 ? tags.Subject : "数学";
                var chapter = GetStr(args, "chapter", "").Trim();
                if (chapter.Length == 0) chapter = tags.ChapterName;
                var textbook = GetStr(args, "textbook", "").Trim();
                if (textbook.Length == 0)
                {
                    textbook = tags.Textbook.Length > 0 ? tags.Textbook : "";
                    if (textbook.Length == 0)
                    {
                        try { textbook = TeachingCurriculum.PreferredTextbook(grade, subject); } catch { textbook = ""; }
                    }
                }
                var duration = Math.Clamp(GetInt(args, "duration", 45), 20, 120);
                var lessonType = GetStr(args, "lessonType", "").Trim();
                if (lessonType.Length == 0) lessonType = "新授课";
                var requirements = GetStr(args, "requirements", "").Trim();
                var textbookBrief = "";
                if (chapter.Length > 0 || topic.Length > 0)
                {
                    try { tbc = TextbookIndex.Find(grade, subject, chapter, topic, textbook); } catch { tbc = null; }
                    if (tbc is null && chapter.Length > 0)
                    {
                        try
                        {
                            var ing = await TextbookIngest.EnsureAsync(grade, subject, textbook, chapter, null, ct);
                            textbookIngested = ing.Ok;
                            if (ing.Ok) tbc = TextbookIndex.Find(grade, subject, chapter, topic, textbook);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch { /* 无教材索引继续 */ }
                    }
                    if (tbc is not null) textbookBrief = tbc.Brief;
                }
                var notes = new StringBuilder();
                notes.AppendLine($"课题：{topic}；年级：{grade}；学科：{subject}；教材：{textbook}；章节：{chapter}；课时：{duration} 分钟；课型：{lessonType}。");
                if (requirements.Length > 0) notes.AppendLine("老师要求：" + requirements);
                if (tbc is not null)
                {
                    notes.AppendLine($"【教材原文（{tbc.Book} · {tbc.SectionId} {tbc.SectionName}）】");
                    notes.AppendLine(textbookBrief);
                    notes.AppendLine("要求：例题的条件、数字、小问与结论必须与教材一致；优先使用教材例题，不要另编同型题替代；教材没有的知识点不要臆造。");
                }
                notes.AppendLine("范围与顺序：只讲本节教材内容，不要提前引入后续小节的知识点；新授课按 情境导入→探究新知（先概念/定义）→例题精讲→当堂练习→小结作业 组织。");
                notes.AppendLine("教材原文里的数字/分数若残缺或明显错乱，不要臆造数值，可改用完整文字表述或跳过该小题；教材原题优先并保留原条件与数字。");
                notes.AppendLine("版面建议（默认建议，可按内容调整，以 deck.review 实际渲染结果为准）：每页 reveals 精炼、避免长解答纵向溢出。");
                notes.AppendLine("定义卡规则：type: define 的黄色框只放教材原话的定义 / 法则 / 结论（陈述句，数学定义不得改写、不得自编）；提问 / 辨析 / 练习用 predict / practice / demo；提示 / 方法 / 情境 / 类比等重点框写 boxCaption。");
                var prompt = new StringBuilder(WholeLessonWindow.BuildSpecPrompt(
                    grade, subject, duration, topic, lessonType, requirements, ""));
                prompt.AppendLine();
                prompt.Append(notes);
                prompt.AppendLine($"meta 只写必要字段：title: \"{topic}\"，grade: \"{grade}\"，subject: \"{subject}\"，textbook: \"{textbook}\"，chapter: \"{chapter}\"，duration: {duration}；所有字符串值加双引号。");
                prompt.AppendLine("只输出 lesson.yaml 本体（meta + slides），不要代码围栏、不要解释。");
                var cfg = ctx.Model;
                var modelName = cfg.Model.Length > 0 ? cfg.Model : (AppSettings.LlmModel.Length > 0 ? AppSettings.LlmModel : "local");
                // 直播：内层模型写 lesson.yaml 的过程中，把增量文本节流发给中间画布
                var liveText = new StringBuilder();
                var lastSent = 0;
                var lastEmit = 0L;
                void PushLive(bool force)
                {
                    var now = Environment.TickCount64;
                    if (!force && now - lastEmit < 120) return;
                    var all = liveText.ToString();
                    if (all.Length <= lastSent) return;
                    lastEmit = now;
                    var chunk = all[lastSent..];
                    lastSent = all.Length;
                    EmitLive(ctx, "draft_delta", new JsonObject
                    {
                        ["topic"] = topic,
                        ["chunk"] = chunk,
                        ["chars"] = all.Length,
                    });
                }
                void OnDelta(string piece)
                {
                    if (string.IsNullOrEmpty(piece)) return;
                    liveText.Append(piece);
                    PushLive(false);
                }
                var (text, error) = await LlmClient.ChatAsync(prompt.ToString(), modelName, ct, cfg.ToEndpoint(),
                    "你是 Nova 课件生成助手。只输出 lesson.yaml 本体（meta + slides），不要代码围栏、不要解释。",
                    AppSettings.NormalizeMaxOutputTokens(AppSettings.LlmMaxOutputTokens), null, completeOutput: true, onDelta: OnDelta);
                PushLive(true);
                if (text is null)
                {
                    EmitLive(ctx, "draft_done", new JsonObject { ["ok"] = false, ["topic"] = topic, ["error"] = error });
                    return ToolResult.Fail("生成草稿调用模型失败：" + error);
                }
                yaml = StripYamlFences(text);
            }
            if (yaml.Trim().Length == 0)
            {
                EmitLive(ctx, "draft_done", new JsonObject { ["ok"] = false, ["topic"] = topic, ["error"] = "草稿为空" });
                return ToolResult.Fail("草稿为空");
            }
            var st = new DeckState { Yaml = yaml, BaseDir = "" };
            var v = Validate(st, topic.Length > 0 ? topic : ctx.CoursewareTitle);
            var errors = v.ContractErrors.Concat(v.CheckErrors).ToList();
            var draftId = AgentDraftStore.Create(yaml);
            var data = new JsonObject
            {
                ["draftId"] = draftId,
                ["title"] = v.Lesson?.Title ?? topic,
                ["pages"] = v.Lesson?.Cycles.Sum(c => c.Slides.Count) ?? 0,
                ["cycles"] = v.Lesson?.Cycles.Count ?? 0,
                ["errors"] = ToArray(errors),
                ["contractErrors"] = ToArray(v.ContractErrors),
                ["checkErrors"] = ToArray(v.CheckErrors),
                ["cognitiveWarnings"] = ToArray(v.CognitiveWarnings),
                ["budgetWarnings"] = ToArray(v.BudgetWarnings),
                ["textbook"] = tbc is null ? "" : tbc.SectionId + " " + tbc.SectionName,
                ["textbookIngested"] = textbookIngested,
            };
            EmitLive(ctx, "draft_done", new JsonObject
            {
                ["ok"] = true,
                ["draftId"] = draftId,
                ["topic"] = topic,
                ["title"] = v.Lesson?.Title ?? topic,
                ["pages"] = v.Lesson?.Cycles.Sum(c => c.Slides.Count) ?? 0,
                ["cycles"] = v.Lesson?.Cycles.Count ?? 0,
                ["chars"] = yaml.Length,
                ["errors"] = errors.Count,
            });
            if (GetBool(args, "includeYaml", false)) data["yaml"] = yaml;
            var summary = $"已生成草稿 {draftId}：{data["cycles"]} 个环节 · {data["pages"]} 页"
                          + (errors.Count > 0 ? $"；{errors.Count} 条校验错误（可先 deck.validate / deck.edit_page 修）" : "；校验通过")
                          + (tbc is null ? "（未命中本地教材索引）" : $"（教材 {tbc.SectionId}）");
            return ToolResult.Success(summary, data);
        },
    };

    private static JsonObject ReviewIssue(int page, string title, string source, string severity, string code, string message)
        => new()
        {
            ["page"] = page,
            ["title"] = title,
            ["source"] = source,
            ["severity"] = severity,
            ["code"] = code,
            ["message"] = message,
        };

    private static double NodeNum(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        return 0;
    }

    private static void AddDomIssues(DeckRenderPage pg, List<JsonObject> issues)
    {
        var oy = NodeNum(pg.Metrics["overflowY"]);
        var ox = NodeNum(pg.Metrics["overflowX"]);
        var clipped = (pg.Metrics["clipped"] as JsonArray)?.Count ?? 0;
        var overlap = (pg.Metrics["overlap"] as JsonArray)?.Count ?? 0;
        var oov = (pg.Metrics["outOfView"] as JsonArray)?.Count ?? 0;
        var font = NodeNum(pg.Metrics["fontMinPx"]);
        var timeout = pg.Metrics["timeout"] is JsonValue tv && tv.TryGetValue<bool>(out var tb) && tb;
        if (oy > 4 || ox > 4 || clipped > 0 || oov > 0)
            issues.Add(ReviewIssue(pg.Index, pg.Title, "measure", "high", "layout",
                $"版面溢出/显示不全：纵向 {Math.Round(oy)}px、横向 {Math.Round(ox)}px、裁切 {clipped} 处、越界 {oov} 处"));
        if (overlap > 0)
            issues.Add(ReviewIssue(pg.Index, pg.Title, "measure", "medium", "overlap", $"元素重叠 {overlap} 处"));
        if (font > 0 && font < 12)
            issues.Add(ReviewIssue(pg.Index, pg.Title, "measure", "low", "font", $"最小字号 {font}px 偏小"));
        if (timeout)
            issues.Add(ReviewIssue(pg.Index, pg.Title, "measure", "high", "timeout", "页面渲染超时（脚本或动画未完成）"));
    }

    private static int ResolveIssuePage(JsonNode? node, List<DeckRenderPage> group, Dictionary<int, string> titles)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i) && titles.ContainsKey(i)) return i;
            if (v.TryGetValue<double>(out var d) && titles.ContainsKey((int)Math.Round(d))) return (int)Math.Round(d);
            if (v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
            {
                var m = System.Text.RegularExpressions.Regex.Match(s, @"\d+");
                if (m.Success && int.TryParse(m.Value, out var n) && titles.ContainsKey(n)) return n;
                foreach (var kv in titles)
                    if (!string.IsNullOrWhiteSpace(kv.Value) && s.Contains(kv.Value, StringComparison.OrdinalIgnoreCase)) return kv.Key;
            }
        }
        if (group.Count == 1) return group[0].Index;
        return 0;
    }

    // 识图优化参数：每批 8 页（少发几次调用 = 少烧几份固定的「思考 token」）、
    // 单页结果按内容哈希缓存（页面没变不重复识图）。
    // 输出预算保持 2500：实测引擎约 1875 token 花在思考上、余量给 JSON 结论，压太低会让问题多的批次 JSON 被截断。
    private const int VisionBatchSize = 8;
    private const int VisionPromptVersion = 1;
    private const int VisionMaxTokens = 2500;

    internal static string VisionPageCacheKey(string model, int pageIndex, string title, byte[] bytes)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var head = Encoding.UTF8.GetBytes($"vision-v{VisionPromptVersion}|{model}|{pageIndex}|{title}|");
        sha.TransformBlock(head, 0, head.Length, null, 0);
        sha.TransformFinalBlock(bytes, 0, bytes.Length);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant()[..24];
    }

    private static string VisionCacheDir => Path.Combine(App.DataRoot, "agent", "vision-cache");

    private static List<JsonObject>? TryLoadVisionCache(string key)
    {
        try
        {
            var p = Path.Combine(VisionCacheDir, key + ".json");
            if (!File.Exists(p)) return null;
            if (JsonNode.Parse(File.ReadAllText(p, Encoding.UTF8)) is not JsonArray arr) return null;
            var list = new List<JsonObject>();
            foreach (var n in arr)
                if (n is JsonObject o) list.Add((JsonObject)o.DeepClone());
            return list;
        }
        catch { return null; }
    }

    private static void SaveVisionCache(string key, IEnumerable<JsonObject> issues)
    {
        try
        {
            Directory.CreateDirectory(VisionCacheDir);
            var arr = new JsonArray();
            foreach (var o in issues) arr.Add(o.DeepClone());
            File.WriteAllText(Path.Combine(VisionCacheDir, key + ".json"), arr.ToJsonString(), new UTF8Encoding(false));
        }
        catch { /* 缓存失败不影响评审 */ }
    }

    private static async Task<(List<JsonObject> Issues, bool Skipped, string Note)> VisionReviewAsync(
        AgentToolContext ctx, List<DeckRenderPage> pages, CancellationToken ct)
    {
        var issues = new List<JsonObject>();
        if (pages.Count == 0) return (issues, false, "");
        var titles = pages.GroupBy(p => p.Index).ToDictionary(g => g.Key, g => g.First().Title);
        var endpoint = ctx.Model.ToEndpoint();
        var model = ctx.Model.Model.Length > 0 ? ctx.Model.Model : (AppSettings.LlmModel.Length > 0 ? AppSettings.LlmModel : "local");
        var batches = new List<List<DeckRenderPage>>();
        for (var off = 0; off < pages.Count; off += VisionBatchSize)
            batches.Add(pages.Skip(off).Take(VisionBatchSize).ToList());
        // 并发识图：云端端点按老师设置的并发数并行；本地单卡引擎（Basalt 4 槽，每槽各自保存 KV 前缀缓存）
        // 一律串行——多批识图并行会占满全部槽位，把主对话十几万 token 的前缀缓存顶掉，
        // 下一轮只能整段重新 prefill（现场实测冷启动 30–220 秒，甚至显存不足报错）。
        var localEndpoint = false;
        try
        {
            localEndpoint = Uri.TryCreate(ctx.Model.BaseUrl, UriKind.Absolute, out var epUri) && epUri.IsLoopback;
        }
        catch { /* 解析失败按并发处理 */ }
        var limit = localEndpoint ? 1 : Math.Clamp(AgentUiPrefs.Load().Concurrency, 1, 12);
        using var sem = new SemaphoreSlim(limit, limit);
        async Task<(int Index, List<JsonObject> Issues, bool Ok, bool Fail, List<string> Notes)> RunBatch(int bi)
        {
            var outIssues = new List<JsonObject>();
            var notes = new List<string>();
            await sem.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var groupAll = batches[bi].Where(p => p.ImagePath.Length > 0 && File.Exists(p.ImagePath)).ToList();
                if (groupAll.Count == 0) return (bi, outIssues, false, false, notes);
                var images = new List<LlmClient.ImageInput>();
                var desc = new List<string>();
                var group = new List<DeckRenderPage>();
                var pageKeys = new Dictionary<int, string>();
                var hadCache = false;
                foreach (var pg in groupAll)
                {
                    byte[] bytes;
                    try
                    {
                        bytes = await File.ReadAllBytesAsync(pg.ImagePath, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        notes.Add($"第{pg.Index}页截图读取失败");
                        continue;
                    }
                    if (bytes.Length > 8 * 1024 * 1024) { notes.Add($"第{pg.Index}页截图过大未送识图"); continue; }
                    // 按「模型 + 提示词版本 + 页码/标题 + 截图字节」做内容寻址缓存：页面没变就不重复识图
                    var key = VisionPageCacheKey(model, pg.Index, pg.Title ?? "", bytes);
                    var cached = TryLoadVisionCache(key);
                    if (cached is not null)
                    {
                        outIssues.AddRange(cached);
                        hadCache = true;
                        continue;
                    }
                    pageKeys[pg.Index] = key;
                    group.Add(pg);
                    images.Add(new LlmClient.ImageInput("image/png", bytes));
                    desc.Add($"第{images.Count}张：第{pg.Index}页《{pg.Title}》");
                }
                if (group.Count == 0) return (bi, outIssues, hadCache, false, notes);
                var prompt = new StringBuilder();
                prompt.AppendLine("你是 Nova 初中数学课件的质检助手。下面按顺序给出课件页面的渲染截图（每页已展开到终态，含揭示/答案，用于检查版面与排版）：");
                prompt.AppendLine(string.Join("\n", desc));
                prompt.AppendLine("请逐张检查是否存在：1) 内容溢出页面/被裁切/被遮挡；2) 元素重叠或错位；3) 文字过小或对比度差难以阅读；4) 公式渲染异常（乱码、未解析的 LaTeX 命令、上下标明显错误）；5) 图形缺失、空白或明显画错；6) 明显的数学书写错误（等式不成立、符号矛盾）。");
                prompt.AppendLine("不要报主观审美偏好；不要因为展开的揭示/答案而报「答案泄露」。只报你从图中能确定的问题。");
                prompt.AppendLine("只输出 JSON（不要代码围栏、不要解释）：");
                prompt.AppendLine("{\"issues\":[{\"page\": 3, \"severity\": \"high|medium|low\", \"code\": \"layout|math|render|content|other\", \"message\": \"具体问题与位置\"}]}");
                prompt.AppendLine("没有问题时返回 {\"issues\":[]}。");
                var (reply, err) = await LlmClient.ChatWithImagesAsync(prompt.ToString(), images, model, ct, endpoint, null, VisionMaxTokens, disableThinking: true);
                if (reply is null) { notes.Add("识图调用失败：" + err); return (bi, outIssues, false, true, notes); }
                var obj = TryParseJsonObject(reply);
                if (obj is null) { notes.Add("识图返回无法解析为 JSON"); return (bi, outIssues, false, true, notes); }
                var newIssues = new List<JsonObject>();
                if (obj["issues"] is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        if (item is not JsonObject io) continue;
                        var msg = GetStrNode(io["message"], "");
                        if (msg.Length == 0) continue;
                        var page = ResolveIssuePage(io["page"], group, titles);
                        var title = page > 0 && titles.TryGetValue(page, out var tt) ? tt : "";
                        var sev = GetStrNode(io["severity"], "low").ToLowerInvariant();
                        if (sev is not ("high" or "medium" or "low")) sev = "low";
                        var code = GetStrNode(io["code"], "other").ToLowerInvariant();
                        if (code.Length == 0) code = "other";
                        newIssues.Add(ReviewIssue(page, title, "vision", sev, code, msg));
                    }
                }
                // 本批结果按页写缓存（没有问题的页也写空数组，下次直接命中）
                var perPage = new Dictionary<int, List<JsonObject>>();
                foreach (var pg in group) perPage[pg.Index] = new List<JsonObject>();
                foreach (var iss in newIssues)
                {
                    var pi = iss["page"] is JsonValue pv && pv.TryGetValue<int>(out var n) ? n : 0;
                    if (perPage.TryGetValue(pi, out var list)) list.Add(iss);
                }
                foreach (var pg in group)
                {
                    if (pageKeys.TryGetValue(pg.Index, out var k))
                        SaveVisionCache(k, perPage[pg.Index]);
                }
                outIssues.AddRange(newIssues);
                return (bi, outIssues, true, false, notes);
            }
            finally { sem.Release(); }
        }
        var results = await Task.WhenAll(Enumerable.Range(0, batches.Count).Select(RunBatch));
        var okBatches = results.Count(r => r.Ok);
        var failCount = results.Count(r => r.Fail);
        foreach (var r in results.OrderBy(r => r.Index)) issues.AddRange(r.Issues);
        var notes = results.SelectMany(r => r.Notes).Distinct().Take(4).ToList();
        var skipped = okBatches == 0 && failCount > 0;
        return (issues, skipped, string.Join("；", notes));
    }

    private static List<int> GetIntList(JsonElement args, string name)
    {
        var list = new List<int>();
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var x in v.EnumerateArray())
        {
            if (x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out var i)) list.Add(i);
            else if (x.ValueKind == JsonValueKind.String && int.TryParse(x.GetString(), out var j)) list.Add(j);
        }
        return list;
    }

    private static AgentTool DeckReview() => new()
    {
        Name = "deck.review",
        Brief = "渲染并评审课件（截图+版面+识图）",
        Description = "对当前课件、草稿（draftId）或内联 yaml 做一次质检：离屏渲染截图 + DOM 版面量测 + 多模态识图（溢出/裁切/重叠/公式乱码/图形异常/明显数学错误）+ 契约与语义校验，返回统一 issues（page/title/source/severity/code/message）与截图路径。可用 pages（页序号数组）或 page/pageTitle 缩小范围；vision=false 跳过识图。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["draftId"] = new JsonObject { ["type"] = "string", ["description"] = "可选：评审 deck.draft 产生的草稿" },
                ["yaml"] = new JsonObject { ["type"] = "string", ["description"] = "可选：评审内联 lesson.yaml" },
                ["page"] = new JsonObject { ["type"] = "integer", ["description"] = "可选：只评审某一页（从 1 开始）" },
                ["pageTitle"] = new JsonObject { ["type"] = "string", ["description"] = "可选：按页标题匹配" },
                ["pages"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "integer" },
                    ["description"] = "可选：要评审的页序号列表（从 1 开始）",
                },
                ["width"] = new JsonObject { ["type"] = "integer", ["description"] = "视口宽，默认 1280" },
                ["height"] = new JsonObject { ["type"] = "integer", ["description"] = "视口高，默认 720" },
                ["scale"] = new JsonObject { ["type"] = "number", ["description"] = "缩放，默认 1" },
                ["proj"] = new JsonObject { ["type"] = "boolean", ["description"] = "投影模式（收起教师层），默认 false" },
                ["vision"] = new JsonObject { ["type"] = "boolean", ["description"] = "是否做多模态识图评审，默认 true" },
                ["maxVisualPages"] = new JsonObject { ["type"] = "integer", ["description"] = "最多识图多少页，默认 12" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var (st, rerr) = await ResolveWorkYamlAsync(ctx, args, ct);
            if (st is null) return ToolResult.Fail(rerr);
            if (string.IsNullOrWhiteSpace(st.Yaml)) return ToolResult.Fail("当前没有可评审的课件");
            var validation = Validate(st, ctx.CoursewareTitle);
            if (validation.Lesson is null || validation.Lesson.Cycles.Count == 0) return ToolResult.Fail("读不出课件数据");
            var lesson = validation.Lesson;
            RestoreEmbeds(lesson, st.Existing);
            var total = lesson.Cycles.Sum(c => c.Slides.Count);
            var pagesWanted = GetIntList(args, "pages").Where(p => p >= 1 && p <= total).Distinct().OrderBy(p => p).ToList();
            var pageRaw = GetInt(args, "page", 0);
            if (pageRaw > 0) pagesWanted = [Math.Clamp(pageRaw, 1, Math.Max(1, total))];
            var pageTitle = GetStr(args, "pageTitle", "").Trim();
            int? renderPageIndex = pagesWanted.Count == 1 ? pagesWanted[0] : null;
            string? renderPageTitle = renderPageIndex is null && pageTitle.Length > 0 ? pageTitle : null;
            var width = Math.Clamp(GetInt(args, "width", 1280), 480, 3840);
            var height = Math.Clamp(GetInt(args, "height", 720), 320, 2160);
            var scale = Math.Clamp(GetDouble(args, "scale", 1), 0.5, 2);
            var proj = GetBool(args, "proj", false);
            var deckKey = st.DraftId.Length > 0
                ? "review:" + st.DraftId
                : (GetStr(args, "yaml", "").Length > 0
                    ? "review:inline|" + ctx.CoursewareTitle
                    : (ctx.CoursewarePath is { Length: > 0 } p ? p : "review|" + ctx.CoursewareTitle));
            var (render, error) = await DeckRenderService.RenderAsync(lesson, deckKey, renderPageIndex, renderPageTitle,
                width, height, scale, measure: true, proj: proj, ct);
            if (render is null) return ToolResult.Fail(error.Length > 0 ? error : "离屏渲染失败");
            var pages = render.Pages.ToList();
            if (renderPageIndex is null && pagesWanted.Count > 0)
                pages = pages.Where(pg => pagesWanted.Contains(pg.Index)).ToList();
            var issues = new List<JsonObject>();
            foreach (var pg in pages) AddDomIssues(pg, issues);
            foreach (var e in validation.ContractErrors) issues.Add(ReviewIssue(0, "", "validation", "high", "contract", e));
            foreach (var e in validation.CheckErrors) issues.Add(ReviewIssue(0, "", "validation", "high", "check", e));
            foreach (var e in validation.CognitiveWarnings) issues.Add(ReviewIssue(0, "", "validation", "low", "cognitive", e));
            foreach (var e in validation.BudgetWarnings) issues.Add(ReviewIssue(0, "", "validation", "low", "budget", e));
            foreach (var e in render.JsErrors.Take(5)) issues.Add(ReviewIssue(0, "", "measure", "high", "js", e));

            var visionSkipped = false;
            var visionNote = "";
            var wantVision = GetBool(args, "vision", true);
            if (wantVision)
            {
                var maxVisual = Math.Clamp(GetInt(args, "maxVisualPages", 12), 1, 24);
                var visualPages = pages.Take(maxVisual).ToList();
                if (pages.Count > visualPages.Count)
                    visionNote = $"仅识图前 {visualPages.Count} 页（可用 pages 指定其余页）";
                var vr = await VisionReviewAsync(ctx, visualPages, ct);
                issues.AddRange(vr.Issues);
                visionSkipped = vr.Skipped;
                if (vr.Note.Length > 0) visionNote = (visionNote.Length > 0 ? visionNote + "；" : "") + vr.Note;
            }

            var issuesArr = new JsonArray();
            foreach (var it in issues) issuesArr.Add(it);
            var images = new JsonArray();
            foreach (var pg in pages) if (pg.ImagePath.Length > 0) images.Add(pg.ImagePath);
            var data = new JsonObject
            {
                ["draftId"] = st.DraftId,
                ["pages"] = total,
                ["reviewedPages"] = pages.Count,
                ["issues"] = issuesArr,
                ["contractErrors"] = ToArray(validation.ContractErrors),
                ["checkErrors"] = ToArray(validation.CheckErrors),
                ["cognitiveWarnings"] = ToArray(validation.CognitiveWarnings),
                ["budgetWarnings"] = ToArray(validation.BudgetWarnings),
                ["visionSkipped"] = visionSkipped,
                ["visionNote"] = visionNote,
                ["images"] = images,
                ["metrics"] = render.Metrics.DeepClone(),
            };
            var high = issues.Count(i => GetStrNode(i["severity"]) == "high");
            var medium = issues.Count(i => GetStrNode(i["severity"]) == "medium");
            var low = issues.Count(i => GetStrNode(i["severity"]) == "low");
            var summary = $"评审完成：{pages.Count}/{total} 页；高 {high} 条、中 {medium} 条、低 {low} 条"
                          + (wantVision && visionSkipped ? "（识图不可用，仅做保守检查）" : "")
                          + (visionNote.Length > 0 ? "（" + visionNote + "）" : "");
            return ToolResult.Success(summary, data);
        },
    };

    private static AgentTool DeckSaveDraft() => new()
    {
        Name = "deck.save_draft",
        Brief = "把草稿保存为新课件",
        Description = "把 deck.draft 产生的草稿（draftId）校验后保存为一份新课件（不覆盖当前打开的课件），成功后清理草稿。草稿有校验错误时不会保存，先把错误修掉再试。只用于新建课件；要修改当前课件用 deck.edit_page / deck.apply_yaml，要改文件名用 courseware.rename。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["draftId"] = new JsonObject { ["type"] = "string", ["description"] = "deck.draft 返回的草稿 id" },
            },
            ["required"] = new JsonArray("draftId"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var draftId = GetStr(args, "draftId", "").Trim();
            if (draftId.Length == 0) return ToolResult.Fail("缺少 draftId");
            var yaml = AgentDraftStore.Load(draftId);
            if (yaml is null) return ToolResult.Fail($"找不到草稿 {draftId}（可能已保存或删除）");
            var baseDir = ctx.CoursewarePath is { Length: > 0 } cp ? Path.GetDirectoryName(cp) ?? "" : "";
            var validation = Validate(new DeckState { Yaml = yaml, BaseDir = baseDir }, ctx.CoursewareTitle);
            var errs = validation.ContractErrors.Concat(validation.CheckErrors).ToList();
            if (errs.Count > 0)
                return ToolResult.Fail("草稿未通过校验，未保存：" + string.Join("；", errs.Take(5)),
                    $"草稿未通过校验（{errs.Count} 条），未保存");
            var lesson = validation.Lesson;
            var title = lesson?.Title ?? "";
            if (title.Length == 0) title = ctx.CoursewareTitle.Length > 0 ? ctx.CoursewareTitle : "未命名课件";
            var outcome = await ctx.Host.GenerateYamlAsync(yaml, "draft", title, ct);
            if (!outcome.Ok)
                return ToolResult.Fail(outcome.Error.Length > 0 ? outcome.Error : "保存失败");
            AgentDraftStore.Delete(draftId);
            var items = new List<(string Page, string Kind, string Summary)>();
            if (lesson is not null)
                foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
                    items.Add((s.Title, "add", s.Title));
            if (items.Count == 0) items.Add((title, "add", "生成整课课件"));
            var csId = "cs_" + Guid.NewGuid().ToString("N")[..10];
            ctx.Emit(AgentEvents.ChangeSet(csId, "draft", items, "applied", "", false));
            var data = new JsonObject
            {
                ["draftId"] = draftId,
                ["path"] = outcome.Path,
                ["pages"] = lesson?.Cycles.Sum(c => c.Slides.Count) ?? 0,
                ["cycles"] = lesson?.Cycles.Count ?? 0,
                ["warnings"] = new JsonObject
                {
                    ["cognitive"] = ToArray(validation.CognitiveWarnings),
                    ["budget"] = ToArray(validation.BudgetWarnings),
                },
            };
            var summary = $"已保存草稿 {draftId} 为新课件《{title}》：{data["cycles"]} 个环节 · {data["pages"]} 页";
            return ToolResult.Success(summary, data,
                outcome.Path.Length > 0 ? [new AgentArtifact { Kind = "deck", Path = outcome.Path, Title = title }] : null);
        },
    };

    private static AgentTool DeckEditPage() => new()
    {
        Name = "deck.edit_page",
        Brief = "页面级修改（草稿或当前课件）",
        Description = "只改一页：把 slideYaml（单页 YAML，可来自 deck.page 的 pageYaml，或只写一页字段）替换到指定页（page 或 pageTitle）。slideYaml 里若带 meta 的封面字段（cover_variant / cover_watermark / cover_scales / brand / edition / lesson_no / lesson_name / period / org），会一并更新整课封面。传 draftId 改草稿（可带校验问题继续迭代）；不传 draftId 改当前课件（校验不通过不保存，自动 checkpoint 可回退）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["draftId"] = new JsonObject { ["type"] = "string", ["description"] = "可选：改草稿；不传=改当前课件" },
                ["page"] = new JsonObject { ["type"] = "integer", ["description"] = "页序号（从 1 开始）；与 pageTitle 二选一" },
                ["pageTitle"] = new JsonObject { ["type"] = "string", ["description"] = "页标题（包含即可）" },
                ["slideYaml"] = new JsonObject { ["type"] = "string", ["description"] = "替换后的单页 YAML（含完整字段）" },
                ["includeYaml"] = new JsonObject { ["type"] = "boolean", ["description"] = "是否把修改后的完整 yaml 一并返回，默认 false" },
            },
            ["required"] = new JsonArray("slideYaml"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var slideYaml = GetStr(args, "slideYaml", "");
            if (string.IsNullOrWhiteSpace(slideYaml)) return ToolResult.Fail("缺少 slideYaml（替换后的单页 YAML）");
            var page = GetInt(args, "page", 0);
            var pageTitle = GetStr(args, "pageTitle", "").Trim();
            if (page <= 0 && pageTitle.Length == 0) return ToolResult.Fail("请传 page（从 1 开始）或 pageTitle 指定要改哪一页");
            var draftId = GetStr(args, "draftId", "").Trim();
            var isDraft = draftId.Length > 0;
            DeckState st;
            if (isDraft)
            {
                var (ds, derr) = await ResolveWorkYamlAsync(ctx, args, ct);
                if (ds is null) return ToolResult.Fail(derr);
                st = ds;
            }
            else
            {
                st = await LoadStateAsync(ctx, null, ct);
            }
            if (string.IsNullOrWhiteSpace(st.Yaml))
                return ToolResult.Fail(isDraft ? "找不到草稿内容" : "当前没有可修改的课件，请先生成或选中一份课件");
            var targetPath = ctx.CoursewarePath ?? "";
            if (!isDraft && targetPath.Length == 0)
                return ToolResult.Fail("当前没有关联的课件文件；生成新课件请用 deck.draft + deck.edit_page(draftId) + deck.save_draft");
            var newYaml = ApplySlideEdit(st.Yaml, page, pageTitle, slideYaml, out var hitPage, out var hitTitle, out var err);
            if (newYaml is null) return ToolResult.Fail(err.Length > 0 ? err : "单页修改失败");

            var validation = Validate(new DeckState { Yaml = newYaml, BaseDir = st.BaseDir, Existing = isDraft ? null : st.Existing }, ctx.CoursewareTitle);
            var errors = isDraft
                ? validation.ContractErrors.Concat(validation.CheckErrors).ToList()
                : FilterPreexistingErrors(validation, Validate(st, ctx.CoursewareTitle));
            var warnings = new JsonObject
            {
                ["cognitive"] = ToArray(validation.CognitiveWarnings),
                ["budget"] = ToArray(validation.BudgetWarnings),
            };

            if (isDraft)
            {
                AgentDraftStore.Update(draftId, newYaml);
                var data = new JsonObject
                {
                    ["draftId"] = draftId,
                    ["page"] = hitPage,
                    ["title"] = hitTitle,
                    ["errors"] = ToArray(errors),
                    ["contractErrors"] = ToArray(validation.ContractErrors),
                    ["checkErrors"] = ToArray(validation.CheckErrors),
                    ["warnings"] = warnings.DeepClone(),
                };
                if (GetBool(args, "includeYaml", false)) data["yaml"] = newYaml;
                var summary = $"草稿 {draftId} 第 {hitPage} 页《{hitTitle}》已更新"
                              + (errors.Count > 0 ? $"；仍有 {errors.Count} 条校验错误" : "；校验通过");
                return ToolResult.Success(summary, data);
            }

            if (errors.Count > 0)
                return ToolResult.Fail("未保存：修改后校验未通过：" + string.Join("；", errors.Take(5)),
                    $"校验未通过（{errors.Count} 条）：{string.Join("；", errors.Take(2))}，未保存");

            var diff = DeckRevisions.Diff(st.Yaml, newYaml);
            var items = ParseDiffItems(diff);
            if (items.Count == 0) items.Add((hitTitle, "change", "改《" + hitTitle + "》"));
            var checkpointId = AgentCheckpointStore.Create(targetPath, "edit_page", $"第 {hitPage} 页《{hitTitle}》");
            var note = $"第 {hitPage} 页《{hitTitle}》";
            EmitLive(ctx, "page_editing", new JsonObject { ["page"] = hitPage, ["title"] = hitTitle });
            var outcome = await ctx.Host.ApplyYamlAsync(newYaml, "edit_page", note, ct);
            EmitLive(ctx, "page_edited", new JsonObject { ["page"] = hitPage, ["title"] = hitTitle, ["ok"] = outcome.Ok });
            if (!outcome.Ok)
                return ToolResult.Fail(string.IsNullOrWhiteSpace(outcome.Error) ? "保存失败" : outcome.Error);
            var csId = "cs_" + Guid.NewGuid().ToString("N")[..10];
            ctx.Emit(AgentEvents.ChangeSet(csId, "edit_page", items, "applied", checkpointId, true));
            var outData = new JsonObject
            {
                ["path"] = outcome.Path,
                ["checkpointId"] = checkpointId,
                ["page"] = hitPage,
                ["title"] = hitTitle,
                ["diff"] = diff,
                ["warnings"] = warnings.DeepClone(),
            };
            if (GetBool(args, "includeYaml", false)) outData["yaml"] = newYaml;
            return ToolResult.Success($"已更新第 {hitPage} 页《{hitTitle}》", outData);
        },
    };

    private static AgentTool DeckApplyYaml() => new()
    {
        Name = "deck.apply_yaml",
        Brief = "把整份 lesson.yaml 应用到当前课件",
        Description = "把完整 lesson.yaml（或 draftId 指向的草稿）应用到当前打开的课件：先双闸校验，有问题直接返回不保存；删除页面先经老师确认；通过后自动 checkpoint、装配保存并给变更集。如果 yaml 的 meta.title 与当前课件标题不同，会原地改名当前课件（移动 HTML + sidecar，旧文件不留）；新建另一份课件请用 deck.draft + deck.save_draft。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["draftId"] = new JsonObject { ["type"] = "string", ["description"] = "可选：应用草稿区里的 yaml" },
                ["yaml"] = new JsonObject { ["type"] = "string", ["description"] = "可选：完整 lesson.yaml；与 draftId 二选一" },
                ["note"] = new JsonObject { ["type"] = "string", ["description"] = "可选：变更说明" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var targetPath = ctx.CoursewarePath ?? "";
            if (targetPath.Length == 0)
                return ToolResult.Fail("当前没有关联的课件；新建课件请用 deck.draft + deck.save_draft");
            var (st, rerr) = await ResolveWorkYamlAsync(ctx, args, ct);
            if (st is null) return ToolResult.Fail(rerr);
            if (string.IsNullOrWhiteSpace(st.Yaml)) return ToolResult.Fail("缺少要应用的 yaml 或 draftId");
            var current = await LoadStateAsync(ctx, null, ct);
            if (string.IsNullOrWhiteSpace(current.Yaml)) return ToolResult.Fail("当前没有可应用的课件");
            var validation = Validate(new DeckState { Yaml = st.Yaml, BaseDir = current.BaseDir, Existing = current.Existing }, ctx.CoursewareTitle);
            var errs = FilterPreexistingErrors(validation, Validate(current, ctx.CoursewareTitle));
            if (errs.Count > 0)
                return ToolResult.Fail("未保存：校验未通过：" + string.Join("；", errs.Take(5)),
                    $"校验未通过（{errs.Count} 条）：{string.Join("；", errs.Take(2))}，未保存");
            var diff = DeckRevisions.Diff(current.Yaml, st.Yaml);
            var items = ParseDiffItems(diff);
            if (items.Count == 0) items.Add(("整课", "change", "应用 yaml"));
            var removed = items.Where(x => x.Kind == "remove").ToList();
            if (removed.Count > 0)
            {
                var titles = string.Join("、", removed.Select(x => x.Page).Take(6));
                var decision = await ctx.Gate.RequestAsync("deck.apply.delete",
                    "删除页面",
                    $"本次应用会删除 {removed.Count} 页：{titles}",
                    "删除页面属于高风险操作，需要老师确认", ct);
                if (decision == "deny")
                    return ToolResult.Fail("老师拒绝删除页面，本次修改未应用", "老师已拒绝删除");
            }
            var note = GetStr(args, "note", "");
            if (note.Length == 0) note = "应用完整 lesson.yaml";
            var checkpointId = AgentCheckpointStore.Create(targetPath, "apply_yaml", note);
            EmitLive(ctx, "page_editing", new JsonObject { ["page"] = 0, ["title"] = note });
            var outcome = await ctx.Host.ApplyYamlAsync(st.Yaml, "apply_yaml", note, ct);
            EmitLive(ctx, "page_edited", new JsonObject { ["page"] = 0, ["title"] = note, ["ok"] = outcome.Ok });
            if (!outcome.Ok)
                return ToolResult.Fail(string.IsNullOrWhiteSpace(outcome.Error) ? "保存失败" : outcome.Error);
            var csId = "cs_" + Guid.NewGuid().ToString("N")[..10];
            ctx.Emit(AgentEvents.ChangeSet(csId, "apply_yaml", items, "applied", checkpointId, true));
            var data = new JsonObject
            {
                ["path"] = outcome.Path,
                ["checkpointId"] = checkpointId,
                ["diff"] = diff,
                ["warnings"] = new JsonObject
                {
                    ["cognitive"] = ToArray(validation.CognitiveWarnings),
                    ["budget"] = ToArray(validation.BudgetWarnings),
                },
            };
            return ToolResult.Success(diff.Split('\n').FirstOrDefault() ?? "已应用修改", data);
        },
    };

    private static AgentTool DeckGenerate() => new()
    {
        Name = "deck.generate",
        Brief = "一键生成一份整课课件（快捷方式）",
        Description = "一键生成并保存一份整课课件（快捷方式：内层模型写 yaml → 自动校验修复 → 保存）。要可控地打磨质量，优先用工具链：deck.draft → deck.review → deck.edit_page / deck.apply_yaml → deck.review → deck.save_draft。topic 必填（保留老师给的节号，如 1.1 正数和负数）；可传 grade/subject/textbook/chapter/duration/lessonType/requirements。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["topic"] = new JsonObject { ["type"] = "string", ["description"] = "课题，例如：角的比较与运算" },
                ["grade"] = new JsonObject { ["type"] = "string", ["description"] = "年级，如 七年级；缺省用工作台上下文" },
                ["subject"] = new JsonObject { ["type"] = "string", ["description"] = "学科，如 数学；缺省用工作台上下文" },
                ["textbook"] = new JsonObject { ["type"] = "string", ["description"] = "教材版本，如 人教版（2024）" },
                ["chapter"] = new JsonObject { ["type"] = "string", ["description"] = "章节名，如 6.3.2 角的比较与运算" },
                ["duration"] = new JsonObject { ["type"] = "integer", ["description"] = "课时分钟，默认 45" },
                ["lessonType"] = new JsonObject { ["type"] = "string", ["description"] = "课型：新授课/复习课/习题课/试卷讲评，默认新授课" },
                ["requirements"] = new JsonObject { ["type"] = "string", ["description"] = "老师要求（重点、题量、风格等）" },
            },
            ["required"] = new JsonArray("topic"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var topic = GetStr(args, "topic", "").Trim();
            if (topic.Length == 0) return ToolResult.Fail("缺少课题 topic，请先问老师要上哪一节课");
            var tags = CoursewareTags.FromContext();
            var grade = GetStr(args, "grade", "").Trim();
            if (grade.Length == 0) grade = tags.Grade.Length > 0 ? tags.Grade : "七年级";
            var subject = GetStr(args, "subject", "").Trim();
            if (subject.Length == 0) subject = tags.Subject.Length > 0 ? tags.Subject : "数学";
            var chapter = GetStr(args, "chapter", "").Trim();
            if (chapter.Length == 0) chapter = tags.ChapterName;
            var textbook = GetStr(args, "textbook", "").Trim();
            if (textbook.Length == 0)
            {
                textbook = tags.Textbook.Length > 0 ? tags.Textbook : "";
                if (textbook.Length == 0)
                {
                    try { textbook = TeachingCurriculum.PreferredTextbook(grade, subject); } catch { textbook = ""; }
                }
            }
            var duration = Math.Clamp(GetInt(args, "duration", 45), 20, 120);
            var lessonType = GetStr(args, "lessonType", "").Trim();
            if (lessonType.Length == 0) lessonType = "新授课";
            var requirements = GetStr(args, "requirements", "").Trim();

            // 教材依据（本地索引命中时作为硬依据注入；没索引先照常生成并在摘要里说明）
            var textbookBrief = "";
            TextbookIndex.Source? tbc = null;
            var textbookIngested = false;
            if (chapter.Length > 0 || topic.Length > 0)
            {
                try { tbc = TextbookIndex.Find(grade, subject, chapter, topic, textbook); } catch { tbc = null; }
                if (tbc is null && chapter.Length > 0)
                {
                    // 索引还没有：从本地教材 PDF 自动提取一次再查（只落本机教材目录）
                    try
                    {
                        var ing = await TextbookIngest.EnsureAsync(grade, subject, textbook, chapter, null, ct);
                        textbookIngested = ing.Ok;
                        if (ing.Ok) tbc = TextbookIndex.Find(grade, subject, chapter, topic, textbook);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { /* 提取失败就按无教材继续 */ }
                }
                if (tbc is not null) textbookBrief = tbc.Brief;
            }

            // 任务约束（修复轮复用：RepairPrompt 只给上一版，不能丢掉教材依据与老师要求）
            var notes = new StringBuilder();
            notes.AppendLine($"课题：{topic}；年级：{grade}；学科：{subject}；教材：{textbook}；章节：{chapter}；课时：{duration} 分钟；课型：{lessonType}。");
            if (requirements.Length > 0) notes.AppendLine("老师要求：" + requirements);
            if (tbc is not null)
            {
                notes.AppendLine($"【教材原文（{tbc.Book} · {tbc.SectionId} {tbc.SectionName}）】");
                notes.AppendLine(textbookBrief);
                notes.AppendLine("要求：例题的条件、数字、小问与结论必须与教材一致；优先使用教材例题，不要另编同型题替代；教材没有的知识点不要臆造。");
            }
            notes.AppendLine("范围与顺序：只讲本节教材内容，不要提前引入后续小节的知识点（如本节未出现数轴/相反数/绝对值就不要讲）；例题放在对应概念讲解之后；新授课按 情境导入→探究新知（先概念/定义）→例题精讲→当堂练习→小结作业 组织。");
            notes.AppendLine("教材原文里的数字/分数若残缺或明显错乱，不要臆造数值，可改用完整文字表述或跳过该小题；教材原题优先并保留原条件与数字。");
            notes.AppendLine("版面控制：每页 reveals 最多 3 条、每条不超过 40 字；题干与答案精炼，避免 4 条以上长解答在最小缩放（0.76）下纵向溢出。");
            notes.AppendLine("定义卡规则：type: define 的黄色框只放教材原话的定义 / 法则 / 结论（陈述句，数学定义不得改写、不得自编）；提问 / 辨析 / 练习用 predict / practice / demo，不要用 define；提示 / 方法 / 情境 / 类比等重点框写 boxCaption（提示 / 方法 / 情境 / 类比…），不要沿用「定义」标题。");
            var taskNote = notes.ToString();

            var prompt = new StringBuilder(WholeLessonWindow.BuildSpecPrompt(
                grade, subject, duration, topic, lessonType, requirements, ""));
            prompt.AppendLine();
            prompt.Append(notes);
            prompt.AppendLine($"meta 只写必要字段：title: \"{topic}\"，grade: \"{grade}\"，subject: \"{subject}\"，textbook: \"{textbook}\"，chapter: \"{chapter}\"，duration: {duration}；可选封面字段（lessonNo / lessonName / period / brand / edition / org）不用写，若写 lessonNo 必须是字符串（如 \"1.1\"）；所有字符串值一律加双引号；compare 的 rows 每一行都必须是字符串。");
            prompt.AppendLine("只输出 lesson.yaml 本体（meta + slides），不要代码围栏、不要解释。");

            var cfg = ctx.Model;
            var endpoint = cfg.ToEndpoint();
            var modelName = cfg.Model.Length > 0 ? cfg.Model : (AppSettings.LlmModel.Length > 0 ? AppSettings.LlmModel : "local");
            const string system = "你是 Nova 课件生成助手。只输出 lesson.yaml 本体（meta + slides），不要代码围栏、不要解释。";
            string? yaml = null;
            var errs = new List<string>();
            var rounds = 1;
            for (; rounds <= 3; rounds++)
            {
                ct.ThrowIfCancellationRequested();
                var (text, error) = await LlmClient.ChatAsync(prompt.ToString(), modelName, ct, endpoint, system,
                    AppSettings.NormalizeMaxOutputTokens(AppSettings.LlmMaxOutputTokens), null, completeOutput: true);
                if (text is null)
                {
                    errs = new List<string> { "模型调用失败：" + error };
                    break;
                }
                yaml = StripYamlFences(text);
                var v = Validate(new DeckState { Yaml = yaml, BaseDir = "" }, topic);
                errs = v.ContractErrors.Concat(v.CheckErrors).ToList();
                if (errs.Count == 0)
                {
                    break;
                }
                if (rounds < 3)
                {
                    // 保留任务参考（要求/教材依据/版面约束），只补上一版与报错
                    prompt.Clear().Append(taskNote).AppendLine().Append(ContractPack.RepairPrompt(yaml, errs));
                }
            }
            if (yaml is null || errs.Count > 0)
            {
                var firstErr = errs.Count > 0 ? errs[0] : "";
                var firstBrief = firstErr.Length > 90 ? firstErr[..90] + "…" : firstErr;
                return ToolResult.Fail("课件生成未通过双闸校验：" + string.Join("；", errs.Take(4)),
                    $"生成未通过校验（{errs.Count} 条）：{firstBrief}，未保存");
            }

            var validation = Validate(new DeckState { Yaml = yaml, BaseDir = "" }, topic);
            // 版面自检（离屏渲染 + DOM 量测）：溢出时让模型精简一次，再校验；仍不过则带提示保存
            var layoutIssues = await LayoutIssuesAsync(validation.Lesson, topic, ct);
            var layoutRepaired = false;
            if (layoutIssues.Count > 0 && validation.Lesson is not null)
            {
                var fix = new StringBuilder(taskNote);
                fix.AppendLine("上一版渲染检测到以下页面内容超出页面（最小缩放 0.76 下仍显示不全）：");
                foreach (var it in layoutIssues.Take(8)) fix.AppendLine("- " + it);
                fix.AppendLine("请只输出修正后的完整 lesson.yaml（不要围栏、不要解释）：保持教材依据与其它页基本不变，把列出的页精简——每页 reveals 最多 3 条、每条不超过 40 字、题干精炼；必要时可把过长的一页拆成两页。上一版：");
                fix.AppendLine(yaml);
                var (ft, _) = await LlmClient.ChatAsync(fix.ToString(), modelName, ct, endpoint, system,
                    AppSettings.NormalizeMaxOutputTokens(AppSettings.LlmMaxOutputTokens), null, completeOutput: true);
                if (ft is not null)
                {
                    var y2 = StripYamlFences(ft);
                    var v2 = Validate(new DeckState { Yaml = y2, BaseDir = "" }, topic);
                    if (v2.ContractErrors.Count + v2.CheckErrors.Count == 0)
                    {
                        yaml = y2;
                        validation = v2;
                        layoutIssues = await LayoutIssuesAsync(v2.Lesson, topic, ct);
                        layoutRepaired = true;
                    }
                }
            }

            var lessonForSummary = validation.Lesson;
            var outcome = await ctx.Host.GenerateYamlAsync(yaml, "generate", topic, ct);
            if (!outcome.Ok)
                return ToolResult.Fail(outcome.Error.Length > 0 ? outcome.Error : "保存失败");
            var pageCount = lessonForSummary?.Cycles.Sum(c => c.Slides.Count) ?? 0;
            var cycleCount = lessonForSummary?.Cycles.Count ?? 0;
            var items = new List<(string Page, string Kind, string Summary)>();
            if (lessonForSummary is not null)
            {
                foreach (var s in lessonForSummary.Cycles.SelectMany(c => c.Slides))
                    items.Add((s.Title, "add", s.Title));
            }
            if (items.Count == 0) items.Add((topic, "add", "生成整课课件"));
            var csId = "cs_" + Guid.NewGuid().ToString("N")[..10];
            ctx.Emit(AgentEvents.ChangeSet(csId, "generate", items, "applied", "", false));
            var data = new JsonObject
            {
                ["path"] = outcome.Path,
                ["pages"] = pageCount,
                ["cycles"] = cycleCount,
                ["rounds"] = rounds,
                ["layoutRepaired"] = layoutRepaired,
                ["textbook"] = tbc is null ? "" : tbc.SectionId + " " + tbc.SectionName,
                ["warnings"] = new JsonObject
                {
                    ["cognitive"] = ToArray(validation.CognitiveWarnings),
                    ["budget"] = ToArray(validation.BudgetWarnings),
                    ["layout"] = ToArray(layoutIssues),
                },
            };
            var summary = $"已生成《{topic}》：{cycleCount} 个环节 · {pageCount} 页"
                          + (tbc is null
                              ? (textbookIngested ? "（已提取教材索引但未命中该节）" : "（未命中本地教材索引）")
                              : $"（教材 {tbc.SectionId}" + (textbookIngested ? " · 已自动提取" : "") + "）")
                          + (layoutIssues.Count > 0 ? $"（版面自检：{layoutIssues.Count} 页需精简）" : "");
            return ToolResult.Success(summary, data,
                outcome.Path.Length > 0 ? [new AgentArtifact { Kind = "deck", Path = outcome.Path, Title = topic }] : null);
        },
    };

    /// <summary>生成后版面自检：离屏渲染量测，返回溢出/显示不全的页（失败不阻断生成）。</summary>
    private static async Task<List<string>> LayoutIssuesAsync(WholeLesson? lesson, string key, CancellationToken ct)
    {
        var list = new List<string>();
        if (lesson is null) return list;
        try
        {
            var (res, _) = await DeckRenderService.RenderAsync(lesson, "gencheck:" + key, null, null, 1280, 720, 1,
                measure: true, proj: false, ct);
            if (res is null) return list;
            foreach (var pg in res.Pages)
            {
                double oy = 0, ox = 0;
                try { oy = pg.Metrics["overflowY"]?.GetValue<double>() ?? 0; } catch { /* 指标缺失按 0 */ }
                try { ox = pg.Metrics["overflowX"]?.GetValue<double>() ?? 0; } catch { /* 同上 */ }
                var oov = pg.Metrics["outOfView"] is JsonArray a ? a.Count : 0;
                if (oy > 4 || ox > 4 || oov > 0)
                    list.Add($"第{pg.Index}页《{pg.Title}》：纵向溢出 {Math.Round(oy)}px、横向溢出 {Math.Round(ox)}px、{oov} 处显示不全");
            }
        }
        catch { /* 渲染自检失败不影响生成 */ }
        return list;
    }

    private static AgentTool TextbookLookup() => new()
    {
        Name = "textbook.lookup",
        Brief = "查本地教材索引",
        Description = "按年级/学科/章节查本地教材索引（TextbookIndex）：返回教材版本、节号、节名、例题/习题/图号依据。chapter 可传节名（6.3.2 角的比较与运算）或章名（第1章 有理数，此时自动按当前课件课题/topic 找到对应小节）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["grade"] = new JsonObject { ["type"] = "string" },
                ["subject"] = new JsonObject { ["type"] = "string" },
                ["textbook"] = new JsonObject { ["type"] = "string", ["description"] = "可选：教材版本，如 人教版（2024）；九下旧教材传 人教版" },
                ["chapter"] = new JsonObject { ["type"] = "string", ["description"] = "章节名，如 6.3.2 角的比较与运算 或 第1章 有理数" },
                ["topic"] = new JsonObject { ["type"] = "string", ["description"] = "可选：课题 / 小节名，章节只写到章时用来定位小节；缺省用当前课件标题" },
            },
            ["required"] = new JsonArray("chapter"),
            ["additionalProperties"] = true,
        },
        Handler = (ctx, args, _) =>
        {
            var tags = CoursewareTags.FromContext();
            var grade = GetStr(args, "grade", tags.Grade);
            var subject = GetStr(args, "subject", tags.Subject);
            var textbook = GetStr(args, "textbook", tags.Textbook);
            var chapter = GetStr(args, "chapter", "");
            if (chapter.Length == 0) return Task.FromResult(ToolResult.Fail("缺少 chapter"));
            var topic = GetStr(args, "topic", "").Trim();
            if (topic.Length == 0) topic = ctx.CoursewareTitle ?? "";
            TextbookIndex.Source? src = null;
            try { src = TextbookIndex.Find(grade, subject, chapter, topic, textbook); } catch { src = null; }
            if (src is null)
            {
                var miss = new JsonObject
                {
                    ["found"] = false,
                    ["grade"] = grade, ["subject"] = subject, ["chapter"] = chapter,
                };
                return Task.FromResult(ToolResult.Success("没有命中本地教材索引（教材索引尚未构建或章节名不一致）", miss));
            }
            var data = new JsonObject
            {
                ["found"] = true,
                ["book"] = src.Book,
                ["sectionId"] = src.SectionId,
                ["sectionName"] = src.SectionName,
                ["examples"] = src.Examples,
                ["exercises"] = src.Exercises,
                ["figures"] = src.Figures,
                ["brief"] = src.Brief,
            };
            return Task.FromResult(ToolResult.Success($"命中教材：{src.Book} · {src.SectionId} {src.SectionName}", data));
        },
    };

    private static AgentTool TextbookEnsureIndex() => new()
    {
        Name = "textbook.ensure_index",
        Brief = "从教材 PDF 提取索引",
        Description = "从本地教材 PDF（有文字层）提取 index.json 与章节插图，缓存到本机教材目录；可传 pdfPath，或按 grade/subject/textbook/chapter 自动找对应册别的 PDF。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["pdfPath"] = new JsonObject { ["type"] = "string", ["description"] = "可选：教材 PDF 路径；不传=自动从教材目录找" },
                ["grade"] = new JsonObject { ["type"] = "string" },
                ["subject"] = new JsonObject { ["type"] = "string" },
                ["textbook"] = new JsonObject { ["type"] = "string" },
                ["chapter"] = new JsonObject { ["type"] = "string", ["description"] = "章节名，用于定位册别与抽图范围" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var tags = CoursewareTags.FromContext();
            var grade = GetStr(args, "grade", tags.Grade);
            if (grade.Length == 0) grade = "七年级";
            var subject = GetStr(args, "subject", tags.Subject);
            if (subject.Length == 0) subject = "数学";
            var textbook = GetStr(args, "textbook", tags.Textbook);
            if (textbook.Length == 0)
            {
                try { textbook = TeachingCurriculum.PreferredTextbook(grade, subject); } catch { textbook = ""; }
            }
            var chapter = GetStr(args, "chapter", tags.ChapterName);
            var pdfPath = GetStr(args, "pdfPath", "");
            var ing = await TextbookIngest.EnsureAsync(grade, subject, textbook, chapter,
                pdfPath.Length > 0 ? pdfPath : null, ct);
            if (!ing.Ok) return ToolResult.Fail(ing.Error.Length > 0 ? ing.Error : "教材索引提取失败");
            var data = new JsonObject
            {
                ["reused"] = ing.Reused,
                ["indexPath"] = ing.IndexPath,
                ["bookDir"] = ing.BookDir,
                ["pdf"] = ing.PdfPath,
                ["chapters"] = ing.Chapters,
                ["sections"] = ing.Sections,
                ["figures"] = ing.Figures,
            };
            var summary = (ing.Reused ? "教材索引已存在" : "已提取教材索引")
                          + $"：{ing.Chapters} 章 · {ing.Sections} 节" + (ing.Figures > 0 ? $" · 抽图 {ing.Figures} 张" : "");
            return ToolResult.Success(summary, data);
        },
    };

    private static AgentTool DeckPatch() => new()
    {
        Name = "deck.patch",
        Brief = "按老师意见修改课件",
        Description = "按老师的修改意见修改当前课件：模型产出页面级补丁 → 合并 → 双闸校验（不过自动修复最多 2 轮）→ 自动保存并给变更集。instruction 必填；可选 pageTitles 聚焦改动页。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["instruction"] = new JsonObject { ["type"] = "string", ["description"] = "老师的修改意见" },
                ["pageTitles"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "可选：只改这些页的标题",
                },
            },
            ["required"] = new JsonArray("instruction"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var instruction = GetStr(args, "instruction", "").Trim();
            if (instruction.Length == 0) return ToolResult.Fail("缺少修改意见 instruction");
            var pathArg = GetStr(args, "path", "");
            if (pathArg.Length > 0 && ctx.CoursewarePath is { Length: > 0 } cur &&
                !string.Equals(Path.GetFullPath(pathArg), Path.GetFullPath(cur), StringComparison.OrdinalIgnoreCase))
                return ToolResult.Fail("V1 暂只支持修改当前打开的课件");
            var st = await LoadStateAsync(ctx, null, ct);
            if (string.IsNullOrWhiteSpace(st.Yaml))
                return ToolResult.Fail("当前没有可修改的课件，请先生成或选中一份课件");
            var baseYaml = st.Yaml;
            var baseLesson = st.Lesson ?? DeckPlan.BuildLessonFromYaml(baseYaml, ctx.CoursewareTitle, st.BaseDir);

            var focus = "";
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("pageTitles", out var pt) && pt.ValueKind == JsonValueKind.Array)
            {
                var titles = pt.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
                if (titles.Count > 0) focus = "只改这些页：" + string.Join("、", titles) + "。其余页逐字保持。\n";
            }

            var cfg = ctx.Model;
            var endpoint = cfg.ToEndpoint();
            var modelName = cfg.Model.Length > 0 ? cfg.Model : (AppSettings.LlmModel.Length > 0 ? AppSettings.LlmModel : "local");
            const string system = "你是 Nova 课件修订助手。严格按用户要求的格式输出：页面级补丁只输出改动页，整份重写才输出完整 lesson.yaml；不要围栏、不要解释。";

            var lastErrors = new List<string>();
            var pageMode = true;
            var prompt = DeckRevisions.PageTurnPrompt(baseYaml, focus + instruction, lastErrors);
            string? yaml = null;
            var errs = new List<string>();
            for (var round = 1; round <= 3; round++)
            {
                ct.ThrowIfCancellationRequested();
                var (text, error) = await LlmClient.ChatAsync(prompt, modelName, ct, endpoint, system,
                    AppSettings.NormalizeMaxOutputTokens(AppSettings.LlmMaxOutputTokens),
                    null, completeOutput: true);
                if (text is null)
                {
                    errs = new List<string> { "模型调用失败：" + error };
                    break;
                }
                var reply = StripYamlFences(text);
                if (pageMode)
                {
                    var merged = DeckRevisions.MergePagePatch(baseYaml, reply, out var mergeErr);
                    if (merged is null)
                    {
                        pageMode = false;
                        prompt = DeckRevisions.TurnPrompt(baseYaml, focus + instruction, lastErrors);
                        if (round < 3) continue;
                        errs = new List<string> { "页面级补丁解析失败（" + mergeErr + "）" };
                        break;
                    }
                    yaml = merged;
                }
                else
                {
                    yaml = reply;
                }
                errs = ContractPack.ValidateYaml(yaml);
                if (errs.Count == 0) break;
                pageMode = false;
                if (round < 3) prompt = ContractPack.RepairPrompt(yaml, errs);
            }
            if (yaml is null)
                return ToolResult.Fail(errs.Count > 0 ? string.Join("；", errs.Take(4)) : "模型没有产出可用的修订");
            var validation = Validate(new DeckState { Yaml = yaml, BaseDir = st.BaseDir, Existing = st.Existing }, ctx.CoursewareTitle);
            if (validation.ContractErrors.Count > 0 || validation.CheckErrors.Count > 0)
            {
                var all = validation.ContractErrors.Concat(validation.CheckErrors).ToList();
                return ToolResult.Fail("本轮修改未通过校验，未保存：" + string.Join("；", all.Take(5)),
                    "未通过校验（" + all.Count + " 条）");
            }

            var diff = DeckRevisions.Diff(baseYaml, yaml);
            var items = ParseDiffItems(diff);
            var removed = items.Where(x => x.Kind == "remove").ToList();
            if (removed.Count > 0)
            {
                var titles = string.Join("、", removed.Select(x => x.Page).Take(6));
                var decision = await ctx.Gate.RequestAsync("deck.patch.delete",
                    "删除页面",
                    $"本次修改会删除 {removed.Count} 页：{titles}",
                    "删除页面属于高风险操作，需要老师确认", ct);
                if (decision == "deny")
                    return ToolResult.Fail("老师拒绝删除页面，本次修改未应用", "老师已拒绝删除");
            }

            var target = ctx.CoursewarePath ?? "";
            if (target.Length == 0)
                return ToolResult.Fail("当前没有关联的课件文件，无法保存");
            var checkpointId = AgentCheckpointStore.Create(target, "revise", instruction);
            var outcome = await ctx.Host.ApplyYamlAsync(yaml, "revise", instruction, ct);
            if (!outcome.Ok)
                return ToolResult.Fail(string.IsNullOrWhiteSpace(outcome.Error) ? "保存失败" : outcome.Error);

            var csId = "cs_" + Guid.NewGuid().ToString("N")[..10];
            ctx.Emit(AgentEvents.ChangeSet(csId, "revise", items, "applied", checkpointId, true));

            var data = new JsonObject
            {
                ["path"] = outcome.Path,
                ["checkpointId"] = checkpointId,
                ["diff"] = diff,
                ["warnings"] = new JsonObject
                {
                    ["cognitive"] = ToArray(validation.CognitiveWarnings),
                    ["budget"] = ToArray(validation.BudgetWarnings),
                },
            };
            var warnCount = validation.CognitiveWarnings.Count + validation.BudgetWarnings.Count;
            var summary = diff.Split('\n').FirstOrDefault() ?? "已修改";
            if (warnCount > 0) summary += $"；另有 {warnCount} 条版面/认知提示，可继续让我打磨";
            return ToolResult.Success(summary, data, [new AgentArtifact { Kind = "deck", Path = outcome.Path, Title = ctx.CoursewareTitle }]);
        },
    };

    private static AgentTool DeckPolish() => new()
    {
        Name = "deck.polish",
        Brief = "自动打磨到全绿",
        Description = "把校验/认知/版面提示喂回模型逐条修掉（默认最多 4 轮），每轮通过双闸后自动应用。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["maxRounds"] = new JsonObject { ["type"] = "integer", ["description"] = "最多轮数，默认 4" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var maxRounds = Math.Clamp(GetInt(args, "maxRounds", 4), 1, 6);
            var st = await LoadStateAsync(ctx, null, ct);
            if (string.IsNullOrWhiteSpace(st.Yaml)) return ToolResult.Fail("当前没有可打磨的课件");
            var currentYaml = st.Yaml;
            var cfg = ctx.Model;
            var endpoint = cfg.ToEndpoint();
            var modelName = cfg.Model.Length > 0 ? cfg.Model : (AppSettings.LlmModel.Length > 0 ? AppSettings.LlmModel : "local");
            var changed = false;
            var roundsDone = 0;
            var lastIssues = new List<string>();
            for (var round = 1; round <= maxRounds; round++)
            {
                ct.ThrowIfCancellationRequested();
                var v = Validate(new DeckState { Yaml = currentYaml, BaseDir = st.BaseDir, Existing = st.Existing }, ctx.CoursewareTitle);
                var issues = v.ContractErrors.Concat(v.CheckErrors).Concat(v.CognitiveWarnings).Concat(v.BudgetWarnings).ToList();
                if (issues.Count == 0)
                {
                    lastIssues = [];
                    break;
                }
                lastIssues = issues;
                var prompt = DeckRevisions.AutoPolishPrompt(currentYaml, issues);
                var (text, error) = await LlmClient.ChatAsync(prompt, modelName, ct, endpoint,
                    "你是 Nova 课件修订助手。只输出修改后的完整 lesson.yaml，不要围栏、不要解释。",
                    AppSettings.NormalizeMaxOutputTokens(AppSettings.LlmMaxOutputTokens),
                    null, completeOutput: true);
                if (text is null) return ToolResult.Fail("打磨调用模型失败：" + error);
                currentYaml = StripYamlFences(text);
                changed = true;
                roundsDone = round;
            }
            if (!changed) return ToolResult.Success("已全绿：无需打磨", new JsonObject { ["issues"] = ToArray(lastIssues) });
            var final = Validate(new DeckState { Yaml = currentYaml, BaseDir = st.BaseDir, Existing = st.Existing }, ctx.CoursewareTitle);
            if (final.ContractErrors.Count > 0 || final.CheckErrors.Count > 0)
                return ToolResult.Fail("打磨后仍未通过校验：" + string.Join("；", final.ContractErrors.Concat(final.CheckErrors).Take(4)));
            var diff = DeckRevisions.Diff(st.Yaml, currentYaml);
            var items = ParseDiffItems(diff);
            var target = ctx.CoursewarePath ?? "";
            if (target.Length == 0) return ToolResult.Fail("当前没有关联的课件文件，无法保存");
            var cp = AgentCheckpointStore.Create(target, "polish", "自动打磨");
            var outcome = await ctx.Host.ApplyYamlAsync(currentYaml, "polish", "自动打磨", ct);
            if (!outcome.Ok) return ToolResult.Fail(outcome.Error.Length > 0 ? outcome.Error : "保存失败");
            var csId = "cs_" + Guid.NewGuid().ToString("N")[..10];
            ctx.Emit(AgentEvents.ChangeSet(csId, "polish", items, "applied", cp, true));
            var remain = final.CognitiveWarnings.Count + final.BudgetWarnings.Count;
            return ToolResult.Success($"已打磨 {roundsDone} 轮" + (remain == 0 ? "，已全绿" : $"，仍有 {remain} 条提示"),
                new JsonObject { ["diff"] = diff, ["checkpointId"] = cp, ["rounds"] = roundsDone });
        },
    };

    private static AgentTool TextbookFigureTool() => new()
    {
        Name = "textbook.figure",
        Brief = "从教材 PDF 裁一张图",
        Description = "把教材 PDF 的指定页（page 从 1 开始）渲染成 PNG，并按 0–1000 归一化 bbox [x0,y0,x1,y1] 裁切（不传 bbox = 整页）。可传 bookId（书名/文件夹名包含即可）或 pdfPath；都不传则按 grade/subject/textbook/chapter 自动找对应册别。返回图片路径。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["bookId"] = new JsonObject { ["type"] = "string", ["description"] = "可选：教材书名 / 文件夹名（包含即可）" },
                ["pdfPath"] = new JsonObject { ["type"] = "string", ["description"] = "可选：直接给教材 PDF 路径" },
                ["page"] = new JsonObject { ["type"] = "integer", ["description"] = "页码（从 1 开始）" },
                ["bbox"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "number" },
                    ["description"] = "可选：[x0,y0,x1,y1]，0–1000 归一化；不传=整页",
                },
                ["grade"] = new JsonObject { ["type"] = "string" },
                ["subject"] = new JsonObject { ["type"] = "string" },
                ["textbook"] = new JsonObject { ["type"] = "string" },
                ["chapter"] = new JsonObject { ["type"] = "string" },
            },
            ["required"] = new JsonArray("page"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var page = GetInt(args, "page", 0);
            if (page <= 0) return ToolResult.Fail("缺少 page（从 1 开始）");
            var tags = CoursewareTags.FromContext();
            var grade = GetStr(args, "grade", tags.Grade);
            var subject = GetStr(args, "subject", tags.Subject);
            var textbook = GetStr(args, "textbook", tags.Textbook);
            var chapter = GetStr(args, "chapter", tags.ChapterName);
            double[]? bbox = null;
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("bbox", out var bv) &&
                bv.ValueKind == JsonValueKind.Array && bv.GetArrayLength() >= 4)
            {
                var vals = new List<double>();
                foreach (var x in bv.EnumerateArray())
                {
                    if (x.ValueKind == JsonValueKind.Number) vals.Add(x.GetDouble());
                    else if (x.ValueKind == JsonValueKind.String &&
                             double.TryParse(x.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dd)) vals.Add(dd);
                }
                if (vals.Count >= 4) bbox = [vals[0], vals[1], vals[2], vals[3]];
            }
            var pdf = TextbookFigure.ResolvePdf(GetStr(args, "bookId", ""), GetStr(args, "pdfPath", ""),
                grade, subject, textbook, chapter);
            if (pdf.Length == 0 || !File.Exists(pdf))
                return ToolResult.Fail("找不到教材 PDF：请确认教材目录里有对应册别的 PDF，或传 pdfPath / bookId");
            var res = await TextbookFigure.RenderAsync(pdf, page, bbox, ct);
            if (!res.Ok) return ToolResult.Fail(res.Error.Length > 0 ? res.Error : "教材裁图失败");
            var data = new JsonObject
            {
                ["path"] = res.Path,
                ["page"] = res.Page,
                ["pdf"] = res.PdfPath,
                ["renderWidth"] = res.RenderWidth,
                ["renderHeight"] = res.RenderHeight,
                ["cropWidth"] = res.CropWidth,
                ["cropHeight"] = res.CropHeight,
            };
            if (bbox is not null)
            {
                var ba = new JsonArray();
                foreach (var v in bbox) ba.Add(v);
                data["bbox"] = ba;
            }
            var summary = $"已从教材第 {res.Page} 页裁图：{res.CropWidth}×{res.CropHeight}px"
                          + (bbox is null ? "（整页）" : "");
            return ToolResult.Success(summary, data);
        },
    };

    private static AgentTool DeckRender() => new()
    {
        Name = "deck.render",
        Brief = "离屏渲染课件并检查版面",
        Description = "用离屏 WebView2 把课件/草稿渲染成 PNG 截图并做 DOM 版面量测（越界、裁切、重叠、最小字号、脚本错误）。可传 draftId/yaml 渲染候选；不传=当前课件。不传 page/pageTitle 时渲染全部页（上限 60 页）；page 为从 1 开始的页序号，pageTitle 按标题模糊匹配；可选 width/height（默认 1280×720）、scale（缩放，1=原始）、measure（默认 true）、proj（投影模式收起教师层，默认 false）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["page"] = new JsonObject { ["type"] = "integer", ["description"] = "可选：页序号（从 1 开始）" },
                ["pageTitle"] = new JsonObject { ["type"] = "string", ["description"] = "可选：按页标题匹配（包含即可）" },
                ["draftId"] = new JsonObject { ["type"] = "string", ["description"] = "可选：渲染 deck.draft 产生的草稿" },
                ["yaml"] = new JsonObject { ["type"] = "string", ["description"] = "可选：渲染一份内联 lesson.yaml" },
                ["width"] = new JsonObject { ["type"] = "integer", ["description"] = "视口宽，默认 1280" },
                ["height"] = new JsonObject { ["type"] = "integer", ["description"] = "视口高，默认 720" },
                ["scale"] = new JsonObject { ["type"] = "number", ["description"] = "缩放，1=原始；映射为播放器 zoom" },
                ["measure"] = new JsonObject { ["type"] = "boolean", ["description"] = "是否做 DOM 版面量测，默认 true" },
                ["proj"] = new JsonObject { ["type"] = "boolean", ["description"] = "是否投影模式（收起教师层），默认 false" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var (st, rerr) = await ResolveWorkYamlAsync(ctx, args, ct);
            if (st is null) return ToolResult.Fail(rerr);
            if (string.IsNullOrWhiteSpace(st.Yaml))
                return ToolResult.Fail("当前没有可渲染的课件，请先生成或载入一份课件");
            var lesson = st.Lesson ?? DeckPlan.BuildLessonFromYaml(st.Yaml, ctx.CoursewareTitle, st.BaseDir);
            if (lesson is null || lesson.Cycles.Count == 0 || lesson.Cycles.Sum(c => c.Slides.Count) == 0)
                return ToolResult.Fail("读不出课件数据");
            RestoreEmbeds(lesson, st.Existing);

            var pageRaw = GetInt(args, "page", 0);
            int? pageIndex = pageRaw > 0 ? pageRaw : null;
            var pageTitle = GetStr(args, "pageTitle", "").Trim();
            var width = Math.Clamp(GetInt(args, "width", 1280), 480, 3840);
            var height = Math.Clamp(GetInt(args, "height", 720), 320, 2160);
            var scale = GetDouble(args, "scale", 1);
            scale = Math.Clamp(scale, 0.5, 2);
            var measure = GetBool(args, "measure", true);
            var proj = GetBool(args, "proj", false);
            var deckKey = st.DraftId.Length > 0
                ? "draft:" + st.DraftId
                : (GetStr(args, "yaml", "").Length > 0
                    ? "draft:inline|" + ctx.CoursewareTitle
                    : (ctx.CoursewarePath is { Length: > 0 } p ? p : "draft|" + ctx.CoursewareTitle));

            var (result, error) = await DeckRenderService.RenderAsync(
                lesson, deckKey, pageIndex, pageTitle.Length > 0 ? pageTitle : null,
                width, height, scale, measure, proj, ct);
            if (result is null)
                return ToolResult.Fail(error.Length > 0 ? error : "离屏渲染失败");

            var images = new JsonArray();
            var pages = new JsonArray();
            foreach (var pg in result.Pages)
            {
                if (pg.ImagePath.Length > 0) images.Add(pg.ImagePath);
                var po = new JsonObject
                {
                    ["index"] = pg.Index,
                    ["title"] = pg.Title,
                    ["image"] = pg.ImagePath,
                };
                if (pg.Metrics.Count > 0) po["metrics"] = pg.Metrics.DeepClone();
                pages.Add(po);
            }
            var data = new JsonObject
            {
                ["totalPages"] = result.TotalPages,
                ["truncated"] = result.Truncated,
                ["images"] = images,
                ["pages"] = pages,
                ["metrics"] = result.Metrics.DeepClone(),
            };
            if (result.JsErrors.Count > 0) data["jsErrors"] = ToArray(result.JsErrors);

            var issuePages = result.Metrics is JsonObject m && m["pagesWithIssues"] is JsonValue iv && iv.TryGetValue<int>(out var issues)
                ? issues
                : 0;
            var summary = $"已渲染 {result.Pages.Count}/{result.TotalPages} 页"
                          + (result.Truncated ? "（超出上限，只渲染前 60 页）" : "")
                          + (measure
                              ? (issuePages > 0 ? $"；{issuePages} 页有版面提示（纵向溢出最大 {GetIntFromNode(result.Metrics["overflowY"])}px）" : "；版面量测未发现问题")
                              : "");
            if (result.JsErrors.Count > 0) summary += $"；页面脚本报错 {result.JsErrors.Count} 条";

            return ToolResult.Success(summary, data);
        },
    };

    private static int GetIntFromNode(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        return 0;
    }

    private static AgentTool DeckRevert() => new()
    {
        Name = "deck.revert",
        Brief = "回退到上一版",
        Description = "把当前课件回退到上一个修改前的快照（也可指定 checkpointId）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["checkpointId"] = new JsonObject { ["type"] = "string", ["description"] = "可选：指定快照 id；不传=最近一个" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var cp = GetStr(args, "checkpointId", "");
            var outcome = await ctx.Host.RevertAsync(cp.Length > 0 ? cp : null, ct);
            if (!outcome.Ok) return ToolResult.Fail(outcome.Error.Length > 0 ? outcome.Error : "回退失败");
            return ToolResult.Success("已回退到上一版" + (outcome.Path.Length > 0 ? "：" + Path.GetFileName(outcome.Path) : ""),
                new JsonObject { ["path"] = outcome.Path },
                outcome.Path.Length > 0 ? [new AgentArtifact { Kind = "deck", Path = outcome.Path, Title = ctx.CoursewareTitle }] : null);
        },
    };

    // ── 工具函数 ──

    /// <summary>
    /// 页面级修改：把 slideYaml 解析成单页，替换 baseYaml 的第 page 页 / 标题匹配页。
    /// 允许 slideYaml 带新的 cycle 把页面移到别的环节；其余页逐字保留。返回新 yaml，失败返回 null。
    /// </summary>
    internal static string? ApplySlideEdit(string baseYaml, int page, string pageTitle, string slideYaml,
        out int hitPage, out string hitTitle, out string error)
    {
        hitPage = 0;
        hitTitle = "";
        error = "";
        var current = DeckPlan.BuildLessonFromYaml(baseYaml, "edit");
        if (current is null || current.Cycles.Count == 0) { error = "当前课件读不出结构"; return null; }
        var (newSlide, newCycle, editLesson) = ParseSingleSlide(slideYaml, out error);
        if (newSlide is null) return null;
        // 整课级封面字段：slideYaml 的 meta 里写了就合并（未写保留原值），支持直接回写带 meta 的 pageYaml
        ApplyCoverMeta(current, editLesson, slideYaml ?? "");

        WholeCycle? owner = null;
        WholeSlide? oldSlide = null;
        var slideIdx = -1;
        var total = 0;
        var hitNo = 0;
        var loose = LooseTitle(pageTitle);
        var wantTitle = (pageTitle ?? "").Trim();
        foreach (var c in current.Cycles)
        {
            for (var si = 0; si < c.Slides.Count; si++)
            {
                total++;
                var s = c.Slides[si];
                if (page > 0)
                {
                    if (total == page) { owner = c; oldSlide = s; slideIdx = si; break; }
                    continue;
                }
                if (owner is not null) continue;
                if (wantTitle.Length == 0) continue;
                var t = s.Title ?? "";
                if (string.Equals(t.Trim(), wantTitle, StringComparison.OrdinalIgnoreCase) ||
                    t.Contains(wantTitle, StringComparison.OrdinalIgnoreCase) ||
                    (loose.Length > 0 && LooseTitle(t).Contains(loose, StringComparison.Ordinal)))
                {
                    owner = c;
                    oldSlide = s;
                    slideIdx = si;
                    hitNo = total;
                    break;
                }
            }
            if (owner is not null && page > 0) break;
        }
        if (owner is null || oldSlide is null)
        {
            if (page > 0) error = $"page 超出范围：共 {total} 页（1–{total}）";
            else
            {
                var titles = current.Cycles.SelectMany(c => c.Slides).Select(s => s.Title).Where(t => t.Length > 0).Take(12);
                error = $"没有标题包含「{wantTitle}」的页。可用页标题：{string.Join("、", titles)}";
            }
            return null;
        }
        var oldTitle = oldSlide.Title ?? "";
        hitPage = page > 0 ? total : hitNo;
        hitTitle = oldTitle;
        if (string.IsNullOrWhiteSpace(newSlide.Title)) newSlide.Title = oldTitle;
        // 模型改页时没写 boxCaption：沿用原页的自定义框题（「方法 / 提示 / 情境」不被改回「定义」）
        if (newSlide.BoxCaption.Length == 0 && oldSlide.BoxCaption.Length > 0 &&
            string.Equals(newSlide.Type, oldSlide.Type, StringComparison.OrdinalIgnoreCase))
            newSlide.BoxCaption = oldSlide.BoxCaption;
        // 模型改页时没写字号 / 字体：沿用原页（老师在编辑器里 A−A＋ / 字体下拉调好的不被一次改字重置）
        var rawEdit = slideYaml ?? "";
        bool HasEditKey(string key) =>
            rawEdit.Contains(key, StringComparison.OrdinalIgnoreCase) ||
            rawEdit.Contains(key.Replace("Scale", "_scale").Replace("Font", "_font"), StringComparison.OrdinalIgnoreCase);
        if (!HasEditKey("itemsScale")) newSlide.ItemsScale = oldSlide.ItemsScale;
        if (!HasEditKey("itemsFont")) newSlide.ItemsFont = oldSlide.ItemsFont;
        if (!HasEditKey("compareScale")) newSlide.CompareScale = oldSlide.CompareScale;
        if (!HasEditKey("compareFont")) newSlide.CompareFont = oldSlide.CompareFont;
        if (!HasEditKey("cardGridScale")) newSlide.CardGridScale = oldSlide.CardGridScale;
        if (!HasEditKey("cardGridFont")) newSlide.CardGridFont = oldSlide.CardGridFont;
        if (!HasEditKey("footerScale")) newSlide.FooterScale = oldSlide.FooterScale;
        if (!HasEditKey("footerFont")) newSlide.FooterFont = oldSlide.FooterFont;
        if (!HasEditKey("stepsScale")) newSlide.StepsScale = oldSlide.StepsScale;
        if (!HasEditKey("stepsFont")) newSlide.StepsFont = oldSlide.StepsFont;
        if (!HasEditKey("tableScale")) newSlide.TableScale = oldSlide.TableScale;
        if (!HasEditKey("tableFont")) newSlide.TableFont = oldSlide.TableFont;
        if (!HasEditKey("distributeScale")) newSlide.DistributeScale = oldSlide.DistributeScale;
        if (!HasEditKey("distributeFont")) newSlide.DistributeFont = oldSlide.DistributeFont;
        if (!HasEditKey("errorPairScale")) newSlide.ErrorPairScale = oldSlide.ErrorPairScale;
        if (!HasEditKey("errorPairFont")) newSlide.ErrorPairFont = oldSlide.ErrorPairFont;
        // 揭示逐条样式：内容没变又没写样式时沿用旧设置
        if (!rawEdit.Contains("scale", StringComparison.OrdinalIgnoreCase) &&
            !rawEdit.Contains("font", StringComparison.OrdinalIgnoreCase) &&
            !rawEdit.Contains("color", StringComparison.OrdinalIgnoreCase))
        {
            var oldReveals = new Dictionary<string, WholeReveal>(StringComparer.Ordinal);
            foreach (var r in oldSlide.Reveal)
                if (r.Content.Length > 0) oldReveals[r.Content] = r;
            foreach (var r in newSlide.Reveal)
            {
                if (oldReveals.TryGetValue(r.Content, out var oldR))
                {
                    r.Scale = oldR.Scale;
                    r.Font = oldR.Font;
                    r.Color = oldR.Color;
                }
            }
        }

        if (newCycle.Length > 0 && !string.Equals(newCycle, owner.Label, StringComparison.OrdinalIgnoreCase))
        {
            var target = current.Cycles.FirstOrDefault(c => string.Equals(c.Label, newCycle, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                target = new WholeCycle { Label = newCycle };
                current.Cycles.Add(target);
            }
            owner.Slides.RemoveAt(slideIdx);
            target.Slides.Add(newSlide);
            if (owner.Slides.Count == 0) current.Cycles.Remove(owner);
        }
        else
        {
            owner.Slides[slideIdx] = newSlide;
        }
        foreach (var c in current.Cycles)
            c.Minutes = (int)Math.Round(c.Slides.Sum(s => s.Minutes));
        return DeckYaml.Write(current);
    }

    /// <summary>把 slideYaml 的 meta 里出现的封面字段合并到整课（没出现的字段保留原值）。</summary>
    private static void ApplyCoverMeta(WholeLesson target, WholeLesson? edit, string rawYaml)
    {
        if (edit is null || rawYaml.Length == 0) return;
        var keys = MetaTopKeys(rawYaml);
        if (keys.Count == 0) return;
        bool Has(params string[] names) => names.Any(keys.Contains);
        if (Has("brand")) target.Brand = edit.Brand;
        if (Has("edition")) target.Edition = edit.Edition;
        if (Has("lesson_no", "lessonNo")) target.LessonNo = edit.LessonNo;
        if (Has("lesson_name", "lessonName")) target.LessonName = edit.LessonName;
        if (Has("period")) target.Period = edit.Period;
        if (Has("org")) target.Org = edit.Org;
        if (Has("cover_variant", "coverVariant"))
            target.CoverVariant = (edit.CoverVariant ?? "").Trim().ToUpperInvariant();
        if (Has("cover_watermark", "coverWatermark")) target.CoverWatermark = edit.CoverWatermark;
        if (Has("cover_scales", "coverScales"))
            target.CoverScales = new Dictionary<string, double>(edit.CoverScales);
    }

    /// <summary>取 YAML 里 meta 顶层的键（行内 {…} 或块格式），不含 cover_scales 等嵌套子键，避免同名子键误判。</summary>
    private static HashSet<string> MetaTopKeys(string rawYaml)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var text = (rawYaml ?? "").Replace("\r", "");
        var m = Regex.Match(text, @"(?m)^[ \t]*meta[ \t]*:(.*)$");
        if (!m.Success)
        {
            var t = text.Trim();
            if (t.StartsWith("{", StringComparison.Ordinal)) ExtractFlowTopKeys(t, set);
            return set;
        }
        var rest = m.Groups[1].Value.Trim();
        if (rest.StartsWith("{", StringComparison.Ordinal))
        {
            ExtractFlowTopKeys(rest, set);
            return set;
        }
        // 块格式 meta：直接子键在下一层缩进（第一个非空非注释行的缩进），更深缩进的是子映射
        var baseIndent = m.Index - (text.LastIndexOf('\n', m.Index) + 1);
        var childIndent = -1;
        foreach (var raw in text[(m.Index + m.Length)..].Split('\n'))
        {
            var line = raw.TrimEnd();
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal)) continue;
            var ind = line.Length - trimmed.Length;
            if (ind <= baseIndent) break;
            if (childIndent < 0) childIndent = ind;
            if (ind != childIndent) continue;
            var c = trimmed.IndexOf(':');
            if (c <= 0) continue;
            var k = Regex.Replace(trimmed[..c].Trim(), "^[\"']|[\"']$", "");
            if (k.Length > 0) set.Add(k);
        }
        return set;
    }

    private static void ExtractFlowTopKeys(string flow, HashSet<string> set)
    {
        var s = flow.Trim();
        if (!s.StartsWith("{", StringComparison.Ordinal)) return;
        // 只认最外层 {…} 的键：嵌套 {…} / […] 里的同名子键（如 cover_scales 的 brand）跳过
        var depth = 0;
        var quote = '\0';
        var start = 1;
        void Take(string part)
        {
            var c = -1;
            quote = '\0';
            for (var i = 0; i < part.Length; i++)
            {
                if (quote != '\0') { if (part[i] == quote) quote = '\0'; continue; }
                if (part[i] is '"' or '\'') { quote = part[i]; continue; }
                if (part[i] == ':') { c = i; break; }
            }
            if (c <= 0) return;
            var k = Regex.Replace(part[..c].Trim(), "^[\"']|[\"']$", "");
            if (k.Length > 0) set.Add(k);
        }
        for (var i = 1; i < s.Length; i++)
        {
            var ch = s[i];
            if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
            if (ch is '"' or '\'') { quote = ch; continue; }
            if (ch is '{' or '[') { depth++; continue; }
            if (ch is '}' or ']')
            {
                if (depth == 0)
                {
                    if (ch == '}') Take(s[start..i]);
                    break;
                }
                depth--;
                continue;
            }
            if (ch == ',' && depth == 0)
            {
                Take(s[start..i]);
                start = i + 1;
            }
        }
    }

    private static (WholeSlide? Slide, string Cycle, WholeLesson? Lesson) ParseSingleSlide(string slideYaml, out string error)
    {
        error = "";
        var text = StripYamlFences(slideYaml ?? "").Trim();
        if (text.Length == 0) { error = "slideYaml 为空"; return (null, "", null); }
        WholeLesson? lesson = null;
        try { lesson = DeckPlan.BuildLessonFromYaml(text, "patch"); } catch { /* 尝试包一层 slides */ }
        if (lesson is null || lesson.Cycles.Count == 0 || lesson.Cycles.Sum(c => c.Slides.Count) == 0)
        {
            // 裸单页映射（title/type/cycle/stem/...）→ 包成 slides 列表项
            var lines = text.Replace("\r", "").Split('\n').Where(l => l.Trim().Length > 0).ToList();
            if (lines.Count > 0)
            {
                var lead = lines.Min(l => l.Length - l.TrimStart(' ').Length);
                var sbWrap = new StringBuilder("slides:\n  - ");
                sbWrap.Append(lines[0].TrimStart(' ')).Append('\n');
                foreach (var line in lines.Skip(1))
                {
                    var cut = Math.Min(lead, line.Length - line.TrimStart(' ').Length);
                    sbWrap.Append("    ").Append(line[cut..].TrimEnd()).Append('\n');
                }
                var wrapped = sbWrap.ToString();
                try { lesson = DeckPlan.BuildLessonFromYaml(wrapped, "patch"); } catch { lesson = null; }
            }
        }
        if (lesson is null || lesson.Cycles.Count == 0) { error = "slideYaml 不是合法的单页 YAML（可参考 deck.page 返回的 pageYaml）"; return (null, "", null); }
        var count = lesson.Cycles.Sum(c => c.Slides.Count);
        if (count == 0) { error = "slideYaml 里没有页面"; return (null, "", null); }
        if (count > 1) { error = $"slideYaml 只能包含 1 页（收到 {count} 页）"; return (null, "", null); }
        var cycle = lesson.Cycles.First(c => c.Slides.Count > 0);
        return (cycle.Slides[0], cycle.Label, lesson);
    }

    private static string StripYamlFences(string s)
    {
        var t = s.Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal)) return t;
        var firstNl = t.IndexOf('\n');
        if (firstNl < 0) return t;
        var body = t[(firstNl + 1)..];
        var end = body.LastIndexOf("```", StringComparison.Ordinal);
        if (end >= 0) body = body[..end];
        return body.Trim();
    }

    private static List<(string Page, string Kind, string Summary)> ParseDiffItems(string diff)
    {
        var list = new List<(string, string, string)>();
        foreach (var raw in diff.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("+ 《", StringComparison.Ordinal))
            {
                var title = Between(line, "《", "》");
                if (title.Length > 0) list.Add((title, "add", line));
            }
            else if (line.StartsWith("− 《", StringComparison.Ordinal))
            {
                var title = Between(line, "《", "》");
                if (title.Length > 0) list.Add((title, "remove", line));
            }
            else if (line.StartsWith("改《", StringComparison.Ordinal))
            {
                var title = Between(line, "《", "》");
                if (title.Length > 0) list.Add((title, "change", line));
            }
        }
        return list;
    }

    private static string Between(string s, string open, string close)
    {
        var a = s.IndexOf(open, StringComparison.Ordinal);
        if (a < 0) return "";
        a += open.Length;
        var b = s.IndexOf(close, a, StringComparison.Ordinal);
        return b < 0 ? "" : s[a..b];
    }

    /// <summary>发一条实时过程事件（不写入会话）：宿主窗口可在中间画布直播草稿 / 定位正在改的页。</summary>
    private static void EmitLive(AgentToolContext ctx, string kind, JsonObject? fields = null)
    {
        try { ctx.Emit(AgentEvents.Live(kind, fields)); } catch { /* 直播失败不影响工具 */ }
    }

    private static string GetStr(JsonElement args, string name, string fallback = "")
    {
        if (args.ValueKind != JsonValueKind.Object) return fallback;
        if (!args.TryGetProperty(name, out var v)) return fallback;
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
    }

    private static bool GetBool(JsonElement args, string name, bool fallback = false)
    {
        if (args.ValueKind != JsonValueKind.Object) return fallback;
        if (!args.TryGetProperty(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) && b,
            _ => fallback,
        };
    }

    private static int GetInt(JsonElement args, string name, int fallback = 0)
    {
        if (args.ValueKind != JsonValueKind.Object) return fallback;
        if (!args.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var j)) return j;
        return fallback;
    }

    private static double GetDouble(JsonElement args, string name, double fallback = 0)
    {
        if (args.ValueKind != JsonValueKind.Object) return fallback;
        if (!args.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String &&
            double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var e)) return e;
        return fallback;
    }
}
