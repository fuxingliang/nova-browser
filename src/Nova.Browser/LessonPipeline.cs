using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser;

/// <summary>一条「备课流水线」的输入：课题 + 课型 + 难度 + 模型。</summary>
internal sealed class PipelineOptions
{
    public string Grade { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Topic { get; set; } = "";
    public string LessonType { get; set; } = "新授课";
    public LessonTypeSpec? Method { get; set; }
    public int Duration { get; set; } = 45;
    public string Difficulty { get; set; } = TeachingDocWindow.DifficultyFinal;
    public string Requirements { get; set; } = "";
    public string Model { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    /// <summary>教材版本（如「人教版（2024）」「人教版（旧）」「自编」）；空 = 按年级学科自动推荐。</summary>
    public string Textbook { get; set; } = "";
    public bool WithChecks { get; set; } = true;
    public bool SelfCheck { get; set; } = true;
    public bool Research { get; set; } = true;
    /// <summary>本章教学计划（拆课时时生成）：每个课时的教案都与整章衔接。</summary>
    public string ChapterPlan { get; set; } = "";
}

/// <summary>拆课时得到的一课时：标题 + 课型（新授课 / 习题课 / 复习课 / 试卷讲评）。</summary>
internal sealed class LessonSpec
{
    public string Title { get; set; } = "";
    public string Type { get; set; } = "新授课";
    public override string ToString() =>
        Type.Length > 0 && Type != "新授课" && !Title.Contains(Type) ? $"{Title}（{Type}）" : Title;
}

/// <summary>
/// 教案 → 动作卡 → 整课课件的无界面引擎：一键 / 批量共用。
/// 提示词与校验全部复用整课窗口的同一套实现，保证与手动生成同等质量。
/// </summary>
internal static class LessonPipeline
{
    private const string System = "你是严谨的中学备课助手，只输出合法 JSON，不输出 Markdown 代码围栏或解释。";

    private static LlmEndpoint Endpoint(PipelineOptions o) => new()
    {
        Name = "Nova",
        BaseUrl = o.BaseUrl,
        Model = o.Model,
    };

    private static int MaxOut => AppSettings.NormalizeMaxOutputTokens(AppSettings.LlmMaxOutputTokens);

    // ══════════════════ 1. 教案 ══════════════════

    /// <summary>
    /// 教材版本约束：情境与例题必须按现行新教材，模型记忆里的旧版例题不能直接用。
    /// 本地教材索引命中的章节，教材原文优先（OutlineAsync 里会再拼一次）。
    /// </summary>
    private static string TextbookRule(PipelineOptions o, CoursewareTags tags)
    {
        var book = o.Textbook.Length > 0 ? o.Textbook : tags.Textbook;
        var chapter = tags.ChapterName.Length > 0 ? tags.ChapterName : o.Topic;
        if (book == "自编")
            return $"【教材】自编 · {o.Grade}{o.Subject} · {chapter}\n" +
                   "要求：情境与例题按老师要求自编，知识体系自洽、不超纲。\n\n";
        var head = book.Length > 0
            ? $"【教材版本】{book} · {o.Grade}{o.Subject} · {chapter}\n"
            : $"【教材】{o.Grade}{o.Subject} · {chapter}\n";
        return head +
               "要求：情境、例题、习题必须按这个版本教材写；不要混用其他版本或旧版教材的情境与例题" +
               "（同一知识点在不同版本 / 新旧版里的引入情境并不相同）；记不准原文时，宁可自编贴近该版本风格的情境，" +
               "也不要照搬别的版本。\n\n";
    }

    /// <summary>本课知识点清单：按教材本节覆盖概念 / 法则 / 方法 / 相邻概念，防止教案漏点。</summary>
    private static async Task<List<string>> KnowledgeChecklistAsync(
        PipelineOptions o, CoursewareTags tags, Action<string> step, Action<LlmUsage>? usage, CancellationToken ct)
    {
        var book = o.Textbook.Length > 0 ? o.Textbook : tags.Textbook;
        var chapter = tags.ChapterName.Length > 0 ? tags.ChapterName : o.Topic;
        var typeHint = o.LessonType switch
        {
            "习题课" => "本课是习题课：列本课要巩固的方法、题型与易错点。",
            "复习课" => "本课是复习课：列本单元要串起来的概念、方法与综合应用点。",
            "试卷讲评" => "本课是试卷讲评：列本次考试暴露的主要错因与对应方法。",
            _ => "本课是新授课：列本节教材的概念、法则、公式、方法与相邻概念（如「…的解」「解…」），一个都不能漏。",
        };
        var prompt = $$"""
            你是{{o.Subject}}教研员。请列出这一课时必须讲到的全部知识点。
            教材版本：{{(book.Length > 0 ? book : "按现行教材")}}
            年级学科：{{o.Grade}}{{o.Subject}}
            章节：{{chapter}}
            课时：{{o.Topic}}
            {{typeHint}}

            只输出 JSON，不要解释、不要代码围栏：
            {"knowledgePoints":[
              {"name":"方程的解","point":"使方程左右两边相等的未知数的值；解方程就是求这个值的过程"}
            ]}

            要求：
            - 按教材本节的小标题、例题、练习与「归纳 / 思考」栏目覆盖，不要只列大概念。
            - 概念、法则、公式、方法、辨析点都要单独列；容易漏的相邻概念也要单独列。
            - name 不超过 12 字；point 写清定义 / 判定条件 / 关键步骤 / 易错点（40–100 字）。
            - 4–8 条；不要写教学目标，也不要写教学环节。
            """;
        var (text, error) = await LlmClient.ChatAsync(prompt, o.Model, ct, Endpoint(o), System, MaxOut,
            usage, completeOutput: true);
        if (text is null)
        {
            step("知识点清单没拿到（" + error + "），按模型记忆写教案");
            return [];
        }
        try
        {
            var json = LlmJson.Extract(text);
            if (json is null) return [];
            using var doc = JsonDocument.Parse(JsonRepair.Repair(json));
            if (!doc.RootElement.TryGetProperty("knowledgePoints", out var arr) ||
                arr.ValueKind != JsonValueKind.Array)
                return [];
            var list = new List<string>();
            foreach (var it in arr.EnumerateArray())
            {
                if (it.ValueKind != JsonValueKind.Object) continue;
                var name = it.TryGetProperty("name", out var nv) && nv.ValueKind == JsonValueKind.String
                    ? (nv.GetString() ?? "").Trim() : "";
                var point = it.TryGetProperty("point", out var pv) && pv.ValueKind == JsonValueKind.String
                    ? (pv.GetString() ?? "").Trim() : "";
                if (name.Length == 0) continue;
                list.Add(point.Length > 0 ? name + "：" + point : name);
            }
            step($"知识点清单：{list.Count} 条");
            return list;
        }
        catch
        {
            return [];
        }
    }

    private static string KnowledgeName(string item)
    {
        var i = item.IndexOfAny(['：', ':']);
        return (i > 0 ? item[..i] : item).Trim();
    }

    private static string NormText(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    /// <summary>教案正文里是否真的讲到了这条知识点（看教学过程 / 板书 / 作业）。
    /// 不看 knowledge 列表本身：只在清单里列一个名字、正文没讲，也算遗漏。</summary>
    private static bool PlanCovers(LessonPlan plan, string item)
    {
        var key = NormText(KnowledgeName(item));
        if (key.Length < 2) return true;
        var hay = NormText(string.Join("\n", new[]
        {
            plan.Analysis,
            string.Join("；", plan.Objectives),
            string.Join("；", plan.KeyPoints),
            string.Join("；", plan.Difficulties),
            string.Join("\n", plan.Process.Select(p => p.Phase + "\n" + p.Teacher + "\n" + p.Student)),
            plan.Board,
            string.Join("；", plan.Homework),
        }));
        // 「列方程的步骤」这类名称，正文只写「列方程」也算覆盖
        var keys = new List<string> { key };
        foreach (var suffix in new[] { "的步骤", "的方法", "的含义", "的概念", "的区别", "的应用", "的检验" })
            if (key.EndsWith(suffix) && key.Length > suffix.Length + 1)
                keys.Add(key[..^suffix.Length]);
        return keys.Any(k => k.Length >= 2 && hay.Contains(k));
    }

    /// <summary>把清单里模型没写进 knowledge 的条目补进去（不覆盖模型已经写好的）。</summary>
    private static List<string> MergeKnowledge(LessonPlan plan, List<string> checklist)
    {
        var list = new List<string>(plan.Knowledge);
        foreach (var item in checklist)
        {
            var key = NormText(KnowledgeName(item));
            if (key.Length == 0) continue;
            if (list.Any(k => NormText(k).Contains(key))) continue;
            list.Add(item);
        }
        return list;
    }

    public static async Task<(LessonPlan? Plan, string Path, string PackId)> WritePlanAsync(
        PipelineOptions o, CoursewareTags tags, Action<string> step,
        Action<LlmUsage>? usage, CancellationToken ct)
    {
        step($"写教案：{o.Grade}{o.Subject} · {o.Topic} · {o.Difficulty}");
        // 先拿「知识点清单」：模型写教案时最容易漏掉「方程的解 / 解方程」这类相邻概念
        var checklist = await KnowledgeChecklistAsync(o, tags, step, usage, ct);
        var prompt = TextbookRule(o, tags) +
                     TeachingDocWindow.BuildPlanPromptText(o.Grade, o.Subject, o.LessonType, o.Duration,
                         o.Topic, o.Requirements, true, o.Difficulty, o.Method);
        if (checklist.Count > 0)
            prompt += "\n\n【本课知识点清单（必须逐条落实，一条都不能漏）】\n" +
                      string.Join("\n", checklist.Select((k, i) => $"{i + 1}. {k}")) +
                      "\n要求：knowledge 字段照这份清单写全；教学过程中每一条都要有定义/要点 + 例题或变式，" +
                      "不能只在标题里出现。";
        if (o.ChapterPlan.Length > 0)
            prompt += "\n\n【本章教学计划（本课时是其中一节，知识点与难度要和整章衔接，不要重复别课时的内容）】\n" +
                      o.ChapterPlan;
        // 本地有本章教材索引时，教材原文（例题 / 习题）优先于模型记忆
        var textbook = TextbookIndex.Find(o.Grade, o.Subject, tags.ChapterName, "", o.Textbook);
        if (textbook is not null)
            prompt += "\n\n【教材原文（" + textbook.Book + " · " + textbook.SectionId + " " +
                      textbook.SectionName + "）】\n" + textbook.Brief +
                      "\n要求：例题的条件、数字、小问与结论必须与教材一致；不要另编同型题替代。";
        else if (o.Textbook.Length > 0 && o.Textbook != "自编")
            step($"本地没有本章教材索引，按「{o.Textbook}」写：不混用其他版本的情境");
        // 联网参考：按所选教材版本去找教材原文与情境，避免模型凭记忆写成别的版本
        List<WebResearch.ResearchSource> sources = [];
        if (o.Research)
        {
            var ep = WebResearch.DeepSeekEndpoint();
            if (ep is not null)
            {
                var book = o.Textbook.Length > 0 ? o.Textbook : tags.Textbook;
                var query = book.Length > 0 && book != "自编"
                    ? $"{o.Grade}{o.Subject} {o.Topic} {book} 教材原文 情境 例题 教学设计 lang:zh"
                    : $"{o.Grade}{o.Subject} {o.Topic} 教材原文 情境 例题 教学设计 lang:zh";
                if (query.Length > 128) query = query[..128];
                var research = await WebResearch.SearchAsync(ep.Value.BaseUrl, ep.Value.Key, query,
                    o.Topic, ct);
                if (research.Brief.Length > 0)
                {
                    var brief = research.Brief.Length > 4000 ? research.Brief[..4000] + "…" : research.Brief;
                    prompt += "\n\n【网络参考资料（优先采信与 2024 新教材一致的教材原文与情境；只借鉴结构、题型与易错点，" +
                              "不要照抄；与教材、课标或老师要求冲突时，以教材和老师要求为准）】\n" + brief;
                    sources = [.. research.Sources];
                    step($"联网检索：找到 {research.Found} 份，已参考 {research.Used} 份");
                }
                else
                {
                    step("联网参考未成功，按教材与课题写");
                }
            }
        }
        var (text, error) = await LlmClient.ChatAsync(prompt, o.Model, ct, Endpoint(o), System,
            MaxOut, usage, completeOutput: true);
        var plan = TeachingDocWindow.ParsePlanText(text, out error);
        var detailed = false;
        if (plan is null)
        {
            // 一次写不下（常见 8K 输出上限）：不压缩内容，改成「骨架 + 逐环节补写」，
            // 总长度由内容需要决定，单次输出上限只约束一个环节。
            step($"教案一次没写完（{error}），改为「骨架 + 逐环节补写」");
            plan = await BuildDetailedPlanAsync(o, prompt, step, usage, ct);
            detailed = plan is not null;
        }
        if (plan is null)
        {
            step("教案没生成出来：" + error);
            return (null, "", "");
        }
        // 缺「综合 → 挑战」时补一轮，和窗口里同一条规则（习题 / 复习 / 讲评按自己的结构查）
        if (!detailed && TeachingDocWindow.IsPlanFlat(plan))
        {
            step("教案结构不足，补一轮");
            var repairTail = TeachingDocWindow.IsDrillType(plan.LessonType)
                ? "\n\n上次输出结构不完整：请保留已有内容，但必须补齐 4–6 个环节，" +
                  "按「基础回顾 → 典型题精讲 → 同类变式 → 易错纠正 → 当堂检测」组织（按课型取舍），" +
                  "作业至少分必做 / 选做两层。只输出完整 JSON。"
                : "\n\n上次输出缺少递进：请保留已有内容，但必须补齐 5–7 个环节，" +
                  "新增「综合应用」和「挑战提升」两个环节，" +
                  TeachingDocWindow.DifficultyRule(o.Difficulty) +
                  "作业也要有「挑战：…」一项。只输出完整 JSON。";
            var (better, _) = await LlmClient.ChatAsync(
                prompt + repairTail,
                o.Model, ct, Endpoint(o), System, MaxOut, usage, completeOutput: true);
            if (TeachingDocWindow.ParsePlanText(better, out _) is { } fixedPlan &&
                !TeachingDocWindow.IsPlanFlat(fixedPlan))
                plan = fixedPlan;
        }
        if (detailed && TeachingDocWindow.IsPlanFlat(plan))
            step("教案环节偏少（骨架 + 补写），保留现有环节，可在教案窗口里补");
        // 知识点核对：先在「教学过程」里查，漏的补一轮；清单再合并进 knowledge 字段
        if (checklist.Count > 0)
        {
            var missing = checklist.Where(k => !PlanCovers(plan, k)).ToList();
            if (missing.Count > 0)
            {
                if (detailed)
                {
                    step("知识点正文未覆盖：" + string.Join("、", missing.Select(KnowledgeName)) +
                         "（已合并进知识点清单，可在教案窗口里补讲解）");
                }
                else
                {
                    step("教案漏了知识点：" + string.Join("、", missing.Select(KnowledgeName)) + "，补一轮");
                    var (repair, _) = await LlmClient.ChatAsync(
                        prompt + "\n\n上一版遗漏了这些知识点：" + string.Join("；", missing) +
                        "。请在保留已有内容的基础上补全（新增环节或并入相近环节），" +
                        "每个知识点都要有明确的定义或要点，并配例题 / 变式 / 辨析；knowledge 字段也要补全。只输出完整 JSON。",
                        o.Model, ct, Endpoint(o), System, MaxOut, usage, completeOutput: true);
                    if (TeachingDocWindow.ParsePlanText(repair, out _) is { } repaired)
                        plan = repaired;
                }
            }
            plan.Knowledge = MergeKnowledge(plan, checklist);
        }
        // 教案偏薄（尤其习题 / 复习 / 讲评一次写成时）：按环节补写，内容按需要写厚
        if (!detailed)
        {
            var teacherChars = plan.Process.Sum(p => p.Teacher.Length);
            var thinPhases = plan.Process.Count(p => p.Teacher.Length < 400);
            if (plan.Process.Count > 0 && (teacherChars < 5000 || thinPhases >= 2))
            {
                step($"教案偏薄（教师活动 {teacherChars} 字，{thinPhases} 个环节不足 400 字），逐环节补写");
                var overview = BuildPhaseOverview(plan);
                var knowledgeText = plan.Knowledge.Count > 0 ? string.Join("；", plan.Knowledge) : "（按课题判断）";
                for (var i = 0; i < plan.Process.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (plan.Process[i].Teacher.Length >= 400) continue;
                    await ExpandPhaseAsync(o, plan, overview, knowledgeText, i, step, usage, ct);
                }
            }
        }
        if (plan.Grade.Trim().Length == 0) plan.Grade = o.Grade;
        if (plan.Subject.Trim().Length == 0) plan.Subject = o.Subject;
        if (plan.Duration <= 0) plan.Duration = o.Duration;
        // 模型判定出的课型要传给后面的课堂结构与动作卡：概念课必须排定义页、反例页
        o.Method ??= LessonTypeCatalog.Find(plan.LessonType);
        var path = SavePlan(plan, o.Topic, tags, sources);
        step($"教案已存：{Path.GetFileName(path)}");
        var packId = LessonPack.MakeId(tags.Grade, tags.Subject, tags.ChapterId,
            plan.Title.Trim().Length > 0 ? plan.Title : o.Topic);
        return (plan, path, packId);
    }

    /// <summary>
    /// 一次写不完时：先出骨架（环节 / 知识点 / 作业），再逐环节补写教师与学生活动。
    /// 单次输出上限只约束一个环节，整份教案的长度由内容需要决定，不再压缩内容。
    /// </summary>
    private static async Task<LessonPlan?> BuildDetailedPlanAsync(
        PipelineOptions o, string basePrompt, Action<string> step, Action<LlmUsage>? usage,
        CancellationToken ct)
    {
        var skeletonPrompt = basePrompt +
            "\n\n【这次只写骨架，确保一次写完（JSON ≤2500 字）】" +
            "教学过程每个环节只写 phase / minutes / intent，teacher 和 student 都写成空字符串；" +
            "knowledge 4–8 条；analysis 120 字以内；objectives / keyPoints / difficulties / materials / board / homework / reflection 写全。" +
            "只输出完整 JSON。";
        var (text, error) = await LlmClient.ChatAsync(skeletonPrompt, o.Model, ct, Endpoint(o), System,
            MaxOut, usage, completeOutput: true);
        var plan = TeachingDocWindow.ParsePlanText(text, out error);
        if (plan is null || plan.Process.Count == 0)
        {
            step("骨架也没写完整：" + error);
            return null;
        }
        step($"骨架已出：{plan.Process.Count} 个环节，开始逐环节补写（每环节单独一次调用，长度按需要）");
        var overview = BuildPhaseOverview(plan);
        var knowledge = plan.Knowledge.Count > 0 ? string.Join("；", plan.Knowledge) : "（按课题判断）";
        for (var i = 0; i < plan.Process.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await ExpandPhaseAsync(o, plan, overview, knowledge, i, step, usage, ct);
        }
        return plan;
    }

    private static string BuildPhaseOverview(LessonPlan plan) =>
        string.Join("\n", plan.Process.Select((p, i) => $"{i + 1}. {p.Phase}（{p.Minutes} 分钟）{p.Intent}"));

    /// <summary>补写一个环节的教师 / 学生活动（长度由内容决定，只受单次输出上限约束）。</summary>
    private static async Task ExpandPhaseAsync(
        PipelineOptions o, LessonPlan plan, string overview, string knowledge, int i,
        Action<string> step, Action<LlmUsage>? usage, CancellationToken ct)
    {
        var p = plan.Process[i];
        step($"补写教案环节 {i + 1}/{plan.Process.Count}「{p.Phase}」");
        var prompt = $$"""
            你在写初中{{o.Subject}}教案《{{plan.Title}}》的第 {{i + 1}}/{{plan.Process.Count}} 个环节。
            课型：{{plan.LessonType}}；课时：{{plan.Duration}} 分钟；难度：{{o.Difficulty}}
            本课知识点：{{knowledge}}
            当前环节：{{p.Phase}}（{{p.Minutes}} 分钟）；本环节意图：{{p.Intent}}
            全课环节顺序：
            {{overview}}

            只输出 JSON（不要 Markdown、不要解释）：
            {"teacher":"本环节教师活动","student":"学生活动"}

            要求：
            - teacher 用编号分点写，至少 3 点：① 具体问题（老师原话）；② 讲解或板演（例题写完整题干 + 分步板书 + 易错提醒）；③ 追问 / 预设学生回答。
            - 凡是情境、例题、练习，必须写完整题面：已知条件 + 明确的问题（求什么 / 判断什么 / 证明什么）+ 答案或结论；只有条件没有问题视为不合格。
            - 本环节涉及的知识点要有明确的定义或要点，不能只写名称；变式要写出题目与答案。
            - 数学式子用 LaTeX：行内 \( … \)，独立公式 \[ … \]；JSON 字符串里的反斜杠写两个。不要出现裸露的 LaTeX 命令。
            - 长度按内容需要、讲清楚为止；但必须一次写完、JSON 完整收尾，不要截断。
            """;
        var (one, _) = await LlmClient.ChatAsync(prompt, o.Model, ct, Endpoint(o), System,
            MaxOut, usage, completeOutput: true);
        var (teacher, student) = ParsePhaseDetail(one);
        if (teacher.Length > 0) p.Teacher = teacher;
        if (student.Length > 0) p.Student = student;
        if (teacher.Length == 0) step($"「{p.Phase}」补写没成功，保留骨架内容");
    }

    /// <summary>解析单环节补写的 {"teacher","student"}；容忍代码围栏与多余文字。</summary>
    private static (string Teacher, string Student) ParsePhaseDetail(string? text)
    {
        var json = LlmJson.Extract(text);
        if (json is null) return ("", "");
        try
        {
            using var doc = JsonDocument.Parse(JsonRepair.Repair(json));
            var root = doc.RootElement;
            var teacher = root.TryGetProperty("teacher", out var tv) && tv.ValueKind == JsonValueKind.String
                ? (tv.GetString() ?? "").Trim() : "";
            var student = root.TryGetProperty("student", out var sv) && sv.ValueKind == JsonValueKind.String
                ? (sv.GetString() ?? "").Trim() : "";
            return (teacher, student);
        }
        catch
        {
            return ("", "");
        }
    }

    private static string SavePlan(LessonPlan plan, string topic, CoursewareTags tags,
        List<WebResearch.ResearchSource>? sources = null)
    {
        plan.Title = topic.Trim().Length > 0 ? topic.Trim() : plan.Title;
        plan.Grade = plan.Grade.Trim().Length > 0 ? plan.Grade.Trim() : "";
        var folder = Path.Combine(AppSettings.GetLessonFolder(), "教案");
        var path = CoursewareStore.WriteDocFile(folder, $"教案-{SafeName(plan.Title)}",
            TeachingDocHtml.BuildLessonPlan(plan, sources));

        var pack = LessonPack.FromContext(plan.Title, tags);
        var sidecar = new
        {
            kind = "lesson-plan",
            pack_id = pack.Id,
            pack_role = "plan",
            pack_title = pack.Title,
            title = plan.Title,
            grade = plan.Grade,
            subject = plan.Subject,
            lessonType = plan.LessonType,
            duration = plan.Duration,
            term = tags.Term,
            textbook = tags.Textbook,
            chapter = tags.ChapterId,
            chapter_name = tags.ChapterName,
            chapter_path = tags.ChapterPath.Split('/', StringSplitOptions.RemoveEmptyEntries),
            createdAt = DateTime.Now.ToString("o"),
            html = Path.GetFileName(path),
            plan,
        };
        LessonPack.SaveManifest(pack);
        TeachingContext.WriteSidecar(path, sidecar, "");
        return path;
    }

    // ══════════════════ 2. 课堂结构（环节） ══════════════════

    public static async Task<WholeLesson?> OutlineAsync(
        PipelineOptions o, string planFull, CoursewareTags tags, Action<string> step,
        Action<LlmUsage>? usage, CancellationToken ct)
    {
        step("排课堂结构（环节 / 页数 / 分钟）");
        var prompt = WholeLessonWindow.BuildOutlinePrompt(o.Grade, o.Subject, o.LessonType, o.Duration,
            o.Topic, o.Requirements, o.WithChecks, progressive: true, o.Method, "", []);
        // 本地有本章教材索引时，例题原文 / 习题当硬依据（和手动生成同一条规则）
        var textbook = TextbookIndex.Find(o.Grade, o.Subject, tags.ChapterName, "", o.Textbook);
        if (textbook is not null)
        {
            prompt += "\n\n【教材原文（" + textbook.Book + " · " + textbook.SectionId + " " +
                      textbook.SectionName + "）】\n" + textbook.Brief +
                      "\n要求：例题的条件、数字、小问与结论必须与教材一致；优先使用教材例题，" +
                      "不要另编同型题替代；教材没有的知识点不要臆造。";
            step($"教材索引：{textbook.SectionId} {textbook.SectionName} · 例题 {textbook.Examples} · 习题 {textbook.Exercises}");
        }
        else if (o.Textbook.Length > 0 && o.Textbook != "自编")
        {
            step($"本地没有本章教材索引，按「{o.Textbook}」生成：情境与例题不混用其他版本");
        }
        var planPages = planFull.Length > 0
            ? LessonPlanSource.Section(planFull, "配套课件", "课件制作建议", "页面建议", "课件页面")
            : "";
        if (planFull.Length > 0)
        {
            prompt += "\n\n【本课教案原文（课件必须照着这份教案写，不是参考）】\n" + planFull +
                      (planPages.Length > 0
                          ? "\n\n【教案给出的课件页面建议（slides 的标题与顺序照它来）】\n" + planPages
                          : "") +
                      "\n要求：\n" +
                      "- 环节名称、顺序与分钟数沿用教案；教学目标与重难点沿用教案。\n" +
                      "- 教案里的例题、变式、练习、小问、参考答案都要在 slides 里有位置：不得删题、不得删小问、不得改数字与条件。\n" +
                      "- 不要另编教案里没有的例题去替代；教案没提的知识点不要新增。\n" +
                      "- 教案里的【设计意图】【教学反思】是写给老师的备课说明：不要变成页面，也不要写进任何块。\n" +
                      "- 页面标题用知识点或题型；不要出现「学法指导 / 设计意图 / 注意事项 / 学习提示 / 知识拓展」这类页面。\n" +
                      "只输出 JSON。";
        }
        var (text, error) = await LlmClient.ChatAsync(prompt, o.Model, ct, Endpoint(o), System,
            MaxOut, usage, completeOutput: true);
        var lesson = text is null ? null : WholeLessonWindow.ParseOutline(text, out error);
        if (lesson is null)
        {
            step("课堂结构没写完整，压缩后重试");
            var (retry, retryErr) = await LlmClient.ChatAsync(
                prompt + "\n\n上次输出无法解析或没写完。这次从简：3 个环节、每环节 1-2 页，" +
                         "直接输出完整 JSON，不要展开思考。",
                o.Model, ct, Endpoint(o), System, MaxOut, usage,
                completeOutput: true, enableThinking: true);
            lesson = retry is null ? null : WholeLessonWindow.ParseOutline(retry, out retryErr);
        }
        if (lesson is null) { step("课堂结构生成失败"); return null; }
        lesson.Title = o.Topic.Trim().Length > 0 ? o.Topic.Trim() : lesson.Title;
        lesson.Grade = o.Grade;
        lesson.Subject = o.Subject;
        lesson.Duration = o.Duration;
        lesson.LessonType = o.LessonType;
        step($"课堂结构：{lesson.Cycles.Count} 个环节");
        return lesson;
    }

    // ══════════════════ 3. 动作卡 ══════════════════

    public static async Task<Dictionary<int, List<DeckPlan.PagePlan>>> CardsAsync(
        WholeLesson lesson, PipelineOptions o, Action<string> step,
        Action<LlmUsage>? usage, CancellationToken ct)
    {
        if (lesson.Cycles.Count == 0) return [];
        step("排每一页的课堂动作（学生做什么）");
        var prompt = WholeLessonWindow.BuildPagePlanPrompt(lesson, o.Method, hasSource: true);
        var (text, error) = await LlmClient.ChatAsync(prompt, o.Model, ct, Endpoint(o), System,
            MaxOut, usage, completeOutput: true);
        var cards = DeckPlan.Parse(text, lesson.Cycles.Count);
        // 概念课的硬性兜底：模型漏排定义页时补 1 页（正文生成时按教案里的定义写）
        if (o.Method is not null && o.Method.MustHave.Any(m => m.Contains("定义")))
            EnsureDefinePage(lesson, cards);
        step(cards.Count > 0
            ? $"动作卡：{cards.Values.Sum(p => p.Count)} 页（{cards.Count}/{lesson.Cycles.Count} 环节）"
            : "动作卡没排出来，按内容自动补齐：" + error);
        return cards;
    }

    /// <summary>概念课至少要有 1 页 define；没有就插在概念环节第一页之后。</summary>
    private static void EnsureDefinePage(WholeLesson lesson,
        Dictionary<int, List<DeckPlan.PagePlan>> cards)
    {
        if (lesson.Cycles.Count == 0) return;
        if (cards.Values.SelectMany(p => p).Any(p => p.Type == "define")) return;
        var ci = lesson.Cycles.FindIndex(c => c.Label.Contains("概念") || c.Label.Contains("定义"));
        if (ci < 0) ci = 0;
        if (!cards.TryGetValue(ci, out var list)) cards[ci] = list = [];
        list.Insert(list.Count == 0 ? 0 : 1, new DeckPlan.PagePlan
        {
            Title = "概念的定义",
            Type = "define",
            Do = "读出定义，圈出判定的条件",
            Minutes = 4,
            Core = true,
        });
    }

    // ══════════════════ 4. 逐环节写页面 ══════════════════

    public static async Task<WholeLesson?> FillAsync(
        PipelineOptions o, WholeLesson lesson, Dictionary<int, List<DeckPlan.PagePlan>> cards,
        string planFull, CoursewareTags tags, Action<string> step, Action<LlmUsage>? usage, CancellationToken ct)
    {
        var textbook = TextbookIndex.Find(o.Grade, o.Subject, tags.ChapterName, "", o.Textbook);
        var textbookBrief = textbook?.Brief ?? "";
        // 知识点清单：每个环节都要知道本课有哪些点，避免课件只写例题、不写定义
        var knowledge = planFull.Length > 0 ? LessonPlanSource.Section(planFull, "本课知识点") : "";
        var knowledgeBlock = knowledge.Length > 0
            ? "【本课知识点（本环节涉及的要讲到，不要遗漏；尤其别漏「…的解 / 解…」这类相邻概念）】\n" + knowledge + "\n\n"
            : "";
        var total = lesson.Cycles.Count;
        for (var ci = 0; ci < total; ci++)
        {
            ct.ThrowIfCancellationRequested();
            var cycle = lesson.Cycles[ci];
            var label = cycle.Label.Length > 0 ? cycle.Label : $"第 {ci + 1} 环节";
            step($"写第 {ci + 1}/{total} 环节「{label}」");
            cards.TryGetValue(ci, out var cyclePlan);
            var planMaterial = planFull.Length > 0
                ? LessonPlanSource.ForCycle(planFull, ci, total, cycle.Label)
                : "";
            var actionPlan = cyclePlan is null
                ? ""
                : string.Join("\n", cyclePlan.Select((p, pi) =>
                    $"{pi + 1}. {p.Title}｜{p.Type}｜{p.Do}｜{p.Minutes:0.#} 分钟" +
                    (p.Core ? "｜核心" : "") + (p.Cut > 0 ? $"｜删减 {p.Cut}" : "")));
            var prompt = WholeLessonWindow.BuildCyclePrompt(lesson, cycle, ci, total,
                o.WithChecks, o.Method, "",
                textbookBrief: textbookBrief, planMaterial: knowledgeBlock + planMaterial, actionPlan: actionPlan);
            var (text, error) = await LlmClient.ChatAsync(prompt, o.Model, ct, Endpoint(o), System,
                MaxOut, usage, completeOutput: true);
            var slides = text is null ? null : WholeLessonWindow.ParseCycleSlides(text, out error);
            if (slides is not { Count: > 0 })
            {
                step($"「{label}」第一次没写出，开着思考再试");
                var (retry, retryErr) = await LlmClient.ChatAsync(prompt, o.Model, ct, Endpoint(o), System,
                    MaxOut, usage, completeOutput: true, enableThinking: true);
                slides = retry is null ? null : WholeLessonWindow.ParseCycleSlides(retry, out retryErr);
            }
            slides ??= [];

            // 页数由动作卡决定：模型多写的截掉，少写的按卡逐页补
            var need = cyclePlan?.Count ?? Math.Max(slides.Count, 1);
            if (slides.Count > need) slides = slides.Take(need).ToList();
            if (slides.Count < need)
            {
                for (var pi = slides.Count; pi < need; pi++)
                {
                    var pp = cyclePlan is not null && pi < cyclePlan.Count ? cyclePlan[pi] : null;
                    var pagePrompt = WholeLessonWindow.BuildCyclePagePrompt(lesson, cycle, ci, total, pi,
                        o.WithChecks, o.Method, "",
                        textbookBrief: textbookBrief, planMaterial: planMaterial, plannedPage: pp);
                    var (oneText, oneErr) = await LlmClient.ChatAsync(pagePrompt, o.Model, ct, Endpoint(o),
                        System, MaxOut, usage, completeOutput: true);
                    var one = oneText is null ? null : WholeLessonWindow.ParseCycleSlides(oneText, out oneErr);
                    if (one is not { Count: > 0 })
                    {
                        step($"「{label}」第 {pi + 1} 页没写出来：{oneErr}");
                        break;
                    }
                    var filled = one[0];
                    if (pp is not null)
                    {
                        if (string.IsNullOrWhiteSpace(filled.Title)) filled.Title = pp.Title;
                        if (pp.Type.Length > 0) filled.Type = pp.Type;
                        if (pp.Do.Length > 0) filled.Do = pp.Do;
                        if (pp.Minutes > 0) filled.Minutes = pp.Minutes;
                        filled.Core = pp.Core || filled.Core;
                        if (pp.Cut > 0) filled.Cut = pp.Cut;
                    }
                    slides.Add(filled);
                }
            }
            if (slides.Count == 0) { step($"「{label}」没有可用页面"); return null; }

            // 先把模型写的正文换成这一环节的页面（此前 cycle.Slides 只是提纲占位，没有 blocks）
            cycle.Slides = slides;
            // 再按动作卡把页型 / 学生做 / 分钟落到页上，最后整理版式（整理可能去掉整页备课说明）
            DeckPlan.FillCycle(cycle, cyclePlan, ci == total - 1, trustPlan: cyclePlan is not null);

            if (o.SelfCheck && cycle.Slides.Any(s => (s.Blocks ?? []).Any(b => b.Type == "problem")))
            {
                var issues = WholeLessonWindow.ValidateCycle(cycle);
                var (reviewText, _) = await LlmClient.ChatAsync(
                    WholeLessonWindow.BuildReviewPrompt(cycle, issues, planMaterial.Length > 0),
                    o.Model, ct, Endpoint(o), System, MaxOut, usage);
                var fixedSlides = reviewText is null ? null : WholeLessonWindow.ParseCycleSlides(reviewText, out _);
                if (fixedSlides is { Count: > 0 } && fixedSlides.Count == cycle.Slides.Count)
                {
                    var kept = 0;
                    for (var pi = 0; pi < fixedSlides.Count; pi++)
                    {
                        var before = cycle.Slides[pi];
                        var after = fixedSlides[pi];
                        if ((WholeLessonWindow.HasRichBlock(before) && !WholeLessonWindow.HasRichBlock(after)) ||
                            WholeLessonWindow.SlideWeight(after) < WholeLessonWindow.SlideWeight(before) * 0.92)
                        {
                            fixedSlides[pi] = before;
                            kept++;
                        }
                    }
                    cycle.Slides = fixedSlides;
                    if (kept > 0) step($"「{label}」复查后 {kept} 页变薄，保留原稿");
                }
            }
            step($"第 {ci + 1} 环节「{label}」：{cycle.Slides.Count} 页");
        }

        // 只有条件、没有问题的情境页：每页补一句明确的问句（最多 3 页，避免无限调用）
        await FixMissingQuestionsAsync(o, lesson, step, usage, ct);

        foreach (var issue in DeckPlan.Check(lesson))
            step("页级校验：" + issue);
        return lesson;
    }

    /// <summary>页面上只有条件 / 情境、没有明确问题：请模型补一句问句，写进正文末尾。</summary>
    private static async Task FixMissingQuestionsAsync(
        PipelineOptions o, WholeLesson lesson, Action<string> step, Action<LlmUsage>? usage,
        CancellationToken ct)
    {
        var fixedCount = 0;
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
        {
            if (fixedCount >= 3) break;
            var blocks = s.Blocks ?? [];
            if (blocks.Any(b => b.Type == "problem")) continue;
            var text = string.Join(" ", blocks.Where(b => b.Type is "text" or "box")
                .Select(b => b.Text + " " + b.Caption + " " + string.Join(" ", b.Items))).Trim();
            var hasTask = new[] { "判断", "下列", "求", "解方程", "列方程", "计算", "化简", "证明", "说明理由", "比较", "写出" }
                .Any(k => text.Contains(k));
            if (text.Length < 30 || !text.Any(char.IsDigit) || hasTask ||
                text.Contains('？') || text.Contains('?')) continue;
            var hint = s.Title + " " + s.Do + " " + (s.Type ?? "");
            if (s.Type is "define" or "compare" or "structure" or "summary" or "homework") continue;
            var looksLike = hint.Contains("情境") || hint.Contains("导入") || hint.Contains("问题") ||
                            hint.Contains("应用") || hint.Contains("练习") || hint.Contains("挑战") ||
                            s.Type is "predict" or "demo" or "practice" or "layered";
            if (!looksLike) continue;
            step($"「{s.Title}」只有条件、没有问题，补一句");
            var prompt = $$"""
                下面是一页课件的正文（只有条件 / 情境，没有明确的问题）：
                {{text}}

                请只补一句明确的问题（学生要回答 / 求什么），不超过 40 字；不要重复条件，不要给答案。
                只输出 JSON：{"q":"问题"}
                """;
            var (reply, _) = await LlmClient.ChatAsync(prompt, o.Model, ct, Endpoint(o), System, MaxOut,
                usage, completeOutput: true);
            var q = ParseQuestion(reply);
            if (q.Length == 0) continue;
            if (!q.EndsWith('？') && !q.EndsWith('?')) q += "？";
            var host = blocks.FirstOrDefault(b => b.Type == "text");
            if (host is null)
                blocks.Add(new WholeBlock { Type = "text", Style = "lead", Text = q });
            else
                host.Text = host.Text.TrimEnd() + (host.Text.Length > 0 ? "\n" : "") + q;
            fixedCount++;
        }
        if (fixedCount > 0) step($"已补问题：{fixedCount} 页");
    }

    private static string ParseQuestion(string? text)
    {
        var json = LlmJson.Extract(text);
        if (json is null) return "";
        try
        {
            using var doc = JsonDocument.Parse(JsonRepair.Repair(json));
            return doc.RootElement.TryGetProperty("q", out var q) && q.ValueKind == JsonValueKind.String
                ? (q.GetString() ?? "").Trim() : "";
        }
        catch { return ""; }
    }

    // ══════════════════ 5. 保存 ══════════════════

    /// <summary>同名课件是不是同一课（sidecar 的 title 优先）：读不出来就当不同课，另存不覆盖。</summary>
    private static bool SameDeckTitle(string path, string title)
    {
        try
        {
            var sidecar = Path.ChangeExtension(path, ".json");
            if (File.Exists(sidecar) &&
                JsonNode.Parse(File.ReadAllText(sidecar)) is JsonObject o &&
                o["title"] is JsonValue v && v.TryGetValue<string>(out var t) && t.Trim().Length > 0)
                return string.Equals(t.Trim(), (title ?? "").Trim(), StringComparison.Ordinal);
        }
        catch { /* 读不出来就当不同课 */ }
        return false;
    }

    public static string SaveDeck(WholeLesson lesson, CoursewareTags tags, string genInfo)
    {
        var rootFolder = Path.Combine(AppSettings.GetLessonFolder(), "整课课件");
        // 默认落到章节目录（第6章 几何图形）；旧版还躺在「整课课件」根目录的，顺带搬过去再覆盖
        var folder = CoursewareStore.WholeLessonFolder(tags);
        var baseName = $"整课-{SafeName(lesson.Title)}";
        var legacy = Path.Combine(rootFolder, baseName + ".html");
        if (File.Exists(legacy) && SameDeckTitle(legacy, lesson.Title))
            folder = Path.GetDirectoryName(CoursewareStore.AdoptIntoFolder(legacy, folder)) ?? folder;
        // 同名课件已存在且是同一课：重跑时保留老师在课件编辑器里的修改（自由图形 / 图片 / 排版 / 文字等），
        // 与新生成的内容三方合并；同名但不是同一课则另存新文件，不覆盖（云端按路径登记身份）。
        var target = Path.Combine(folder, baseName + ".html");
        JsonNode? oldSources = null;
        JsonNode? mergePending = null;
        var forceFresh = false;
        if (File.Exists(target) && SameDeckTitle(target, lesson.Title))
        {
            oldSources = LessonMerge.ReadSidecarSources(target);
            var oldLesson = LessonMerge.LoadFromSidecar(target);
            if (oldLesson is not null)
            {
                var oldYaml = LessonMerge.ReadSidecarYaml(target, out var oldYamlPath);
                var baseDir = oldYamlPath.Length > 0
                    ? Path.GetDirectoryName(oldYamlPath) ?? ""
                    : Path.GetDirectoryName(target) ?? "";
                var conflicts = LessonMerge.FindConflicts(oldLesson, lesson, oldYaml, baseDir);
                MergeChoice? choice = null;
                if (conflicts.Count > 0)
                {
                    choice = MergeConflictWindow.AskActive(conflicts);
                    if (choice is null)
                    {
                        // 取消覆盖：原课件保留不动，本次另存为新文件
                        forceFresh = true;
                        oldSources = null;
                    }
                }
                if (!forceFresh)
                {
                    mergePending = LessonMerge.PendingNode(conflicts, choice);
                    lesson = LessonMerge.MergeWithExisting(oldLesson, lesson, oldYaml, baseDir, out _, choice);
                }
            }
        }
        var html = WholeLessonHtml.Build(lesson);
        var path = forceFresh || (File.Exists(target) && !SameDeckTitle(target, lesson.Title))
            ? CoursewareStore.WriteDocFileFresh(folder, baseName, html)
            : CoursewareStore.WriteDocFile(folder, baseName, html);

        try
        {
            var pack = LessonPack.FromContext(lesson.Title, tags);
            var sidecar = new
            {
                pack_id = pack.Id,
                pack_role = "whole",
                pack_title = pack.Title,
                title = lesson.Title,
                grade = lesson.Grade,
                subject = lesson.Subject,
                duration = lesson.Duration,
                slides = lesson.Cycles.Sum(c => c.Slides.Count),
                cycles = lesson.Cycles.Count,
                term = tags.Term,
                textbook = tags.Textbook,
                chapter = tags.ChapterId,
                chapter_name = tags.ChapterName,
                chapter_path = tags.ChapterPath.Split('/', StringSplitOptions.RemoveEmptyEntries),
                createdAt = DateTime.Now.ToString("o"),
                html = Path.GetFileName(path),
                gen = genInfo,
                lesson,
                sources = oldSources,
                mergePending,
            };
            LessonPack.SaveManifest(pack);
            TeachingContext.WriteSidecar(path, sidecar, "whole");
        }
        catch { /* 元数据失败不影响课件 */ }
        return path;
    }

    /// <summary>
    /// 把一章拆成完整课时清单（含习题课 / 专题训练 / 复习 / 讲评），并给出本章教学计划。
    /// 联网优先查该章的参考课时安排，再让模型按教材补全。
    /// </summary>
    public static async Task<(string Overview, List<LessonSpec> Lessons)> SplitLessonsAsync(
        PipelineOptions o, Action<string> step, CancellationToken ct)
    {
        var reference = "";
        if (o.Research)
        {
            var ep = WebResearch.DeepSeekEndpoint();
            if (ep is null)
            {
                step("未配置 DeepSeek，课时安排按教材常规处理");
            }
            else
            {
                var query = $"{o.Grade}{o.Subject} {o.Topic} 课时安排 教学进度 课时数 lang:zh";
                if (query.Length > 128) query = query[..128];
                var research = await WebResearch.SearchAsync(ep.Value.BaseUrl, ep.Value.Key, query, o.Topic, ct);
                if (research.Brief.Length > 0)
                {
                    var brief = research.Brief.Length > 4000 ? research.Brief[..4000] + "…" : research.Brief;
                    reference = "\n\n【联网查到的课时安排参考（只借鉴总课时数与专题划分，以教材、课标为准；" +
                                "冲突时以教材为准）】\n" + brief;
                    step($"已查课时安排参考：{research.Used} 份");
                }
                else
                {
                    step("课时安排参考没搜到，按教材常规安排");
                }
            }
        }
        var prompt = $$"""
            你是{{o.Subject}}备课组长。请为下面这一章制定教学计划，并把全章拆成**完整**课时清单（不是示例，要覆盖全章每一节）。
            年级：{{o.Grade}}
            学科：{{o.Subject}}
            章节 / 内容：{{o.Topic}}
            每课时长度：{{o.Duration}} 分钟

            只输出 JSON，不要解释：
            {"overview": "本章教学计划：课时划分依据、知识点先后与衔接、重点难点、易错点、评价方式（300–600 字）",
             "lessons": [
               {"title": "5.1.1 从算式到方程（第1课时 方程）", "type": "新授课"},
               {"title": "5.1.2 等式的性质（第1课时 等式的性质）", "type": "新授课"},
               {"title": "一元一次方程解法专题训练", "type": "习题课"}
             ]}

            要求：
            - 覆盖整章每一节：每节的新授课都要单独列出；习题课、专题训练、章末复习、单元测试讲评也要单独成课时。
            - 课时数按教材与教研的实际安排（一章常见 10–25 课时，多则更多），不要压缩成一两课时，也不要为了凑数把一节课拆碎。
            - type 只能取：新授课 / 习题课 / 复习课 / 试卷讲评；专题训练按内容归到 习题课 或 复习课。
            - 标题写清节号、第几课时与内容，例如「5.1.1 从算式到方程（第1课时 方程）」。
            - overview 要让后面的每一课时知道「这一课时在整章里的位置、前面学过什么、后面还要学什么」。
            - 如果输入本身就是单课时，就只返回 1 个课时。
            """;
        var (text, error) = await LlmClient.ChatAsync(prompt + reference, o.Model, ct, Endpoint(o), System,
            MaxOut, completeOutput: true);
        if (text is null) { step("拆课时失败：" + error); return ("", []); }
        try
        {
            var json = LlmJson.Extract(text);
            if (json is null) return ("", []);
            using var doc = JsonDocument.Parse(JsonRepair.Repair(json));
            var overview = doc.RootElement.TryGetProperty("overview", out var ov) && ov.ValueKind == JsonValueKind.String
                ? (ov.GetString() ?? "").Trim()
                : "";
            if (!doc.RootElement.TryGetProperty("lessons", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return (overview, []);
            var list = new List<LessonSpec>();
            foreach (var it in arr.EnumerateArray())
            {
                if (it.ValueKind == JsonValueKind.String)
                {
                    var s = it.GetString()?.Trim() ?? "";
                    if (s.Length > 0) list.Add(new LessonSpec { Title = s });
                    continue;
                }
                if (it.ValueKind != JsonValueKind.Object) continue;
                var title = it.TryGetProperty("title", out var tv) && tv.ValueKind == JsonValueKind.String
                    ? (tv.GetString() ?? "").Trim()
                    : "";
                var type = it.TryGetProperty("type", out var tyv) && tyv.ValueKind == JsonValueKind.String
                    ? NormalizeLessonType(tyv.GetString())
                    : "新授课";
                if (title.Length > 0) list.Add(new LessonSpec { Title = title, Type = type });
            }
            step($"拆出 {list.Count} 个课时" + (overview.Length > 0 ? "（含本章教学计划）" : ""));
            return (overview, list);
        }
        catch (Exception ex)
        {
            step("拆课时结果解析失败：" + ex.GetBaseException().Message);
            return ("", []);
        }
    }

    private static string NormalizeLessonType(string? type)
    {
        var t = (type ?? "").Trim();
        if (t.Contains("复习")) return "复习课";
        if (t.Contains("讲评")) return "试卷讲评";
        if (t.Contains("习题") || t.Contains("专题")) return "习题课";
        return "新授课";
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in name.Trim())
            sb.Append(invalid.Contains(c) || c == '\\' || c == '/' ? '_' : c);
        var text = sb.ToString().Trim().TrimEnd('.');
        if (text.Length == 0) text = "整课课件";
        return text.Length > 32 ? text[..32] : text;
    }
}
