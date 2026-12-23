using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nova.Browser;

/// <summary>
/// 参考答案结构化解析（大模型优先）。
///
/// 为什么不再只靠正则：参考答案的写法几乎每份都不同——选择题可能一行一串，也可能在表格里；
/// 填空题有「每空 2 分」也有逐题分值；解答题既写题总分又写小问分值；公式还常是图片/OLE。
/// 规则解析只能覆盖见过的排版，遇到新格式就会像 1.8.4 之前那样把 11–16 题并成两行、总分少 12 分。
///
/// 这里的做法是：把整份文本交给大模型做「结构化抽取」，只输出固定 JSON（题号/题型/总分/答案/小问得分点），
/// 再用确定性规则做对账（题号连续性、每题满分、小问分之和、卷面总分）。模型负责理解排版，
/// 代码负责校验数字；任一步失败都回退到原来的规则解析，绝不静默产出错题号或错总分。
/// </summary>
public static class AnswerKeyAi
{
    public sealed record Result(
        bool Ok, MarkingRubric? Rubric, string Summary, string Error, List<string> Warnings);

    private const string SystemPrompt =
        "你是试卷参考答案的结构化解析器。你只输出一个 JSON 对象，不输出 markdown、代码块或任何解释。"
        + "必须忠实于输入文字：读不到的字段留空或写 0，绝不猜测、不编造题目。";

    /// <summary>当前是否配置了可用的文本模型（没有就只能走规则解析）。</summary>
    public static bool IsAvailable => ResolveModel().Model.Length > 0;

    /// <summary>用大模型把参考答案文本解析成一套「本卷评分标准」。失败时返回 Ok=false + Error。</summary>
    public static async Task<Result> ParseAsync(string text, string fallbackName, CancellationToken ct)
    {
        var (endpoint, model) = ResolveModel();
        if (model.Length == 0)
            return new Result(false, null, "", "还没有配置判分模型", []);

        // 单次解析给 45 秒：参考答案一般一两千字，本地/云端都够；超时就回退规则解析，
        // 不让老师在导入窗口前干等（ChatAsync 内部还会重试，所以外面必须收紧）。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        var prompt = BuildPrompt(text);
        string? reply;
        string error;
        try
        {
            (reply, error) = await LlmClient.ChatAsync(prompt, model, timeout.Token, endpoint, SystemPrompt);
            var dto = TryParse(reply);
            if (dto?.questions is not { Count: > 0 })
            {
                // 模型偶尔会包一层解释或漏个逗号：明确要求"只输出 JSON"再试一次
                var retry = prompt + "\n\n注意：上一次输出不是合法的 JSON 对象。请只输出 JSON 本身，不要任何说明文字。";
                (reply, error) = await LlmClient.ChatAsync(retry, model, timeout.Token, endpoint, SystemPrompt);
                dto = TryParse(reply);
            }
            if (dto?.questions is not { Count: > 0 })
                return new Result(false, null, "", error.Length > 0 ? error : "模型没有返回可解析的题目", []);

            return Build(dto, fallbackName);
        }
        catch (OperationCanceledException)
        {
            return new Result(false, null, "", "模型响应超时（45 秒）", []);
        }
    }

    // ==================== 提示词 ====================

    private static string BuildPrompt(string text)
    {
        const int maxChars = 60000;
        var body = text.Length > maxChars ? text[..maxChars] : text;
        var sb = new StringBuilder();
        sb.AppendLine("下面是一份试卷参考答案（从 Word 提取的纯文本；表格每行一条，单元格之间用「｜」分隔）。");
        sb.AppendLine("请把它解析成 JSON，结构必须严格如下：");
        sb.AppendLine("""
        {
          "name": "试卷/参考答案名称（没有就留空）",
          "declaredTotal": 100,
          "requirements": "整卷阅卷要求（没有就留空）",
          "questions": [
            { "no": "1", "kind": "选择", "max": 3, "answer": "B", "points": [] },
            { "no": "21", "kind": "解答", "max": 8, "answer": "最终答案",
              "points": [ { "label": "21(1)", "max": 4, "text": "关键步骤/评分点" },
                          { "label": "21(2)", "max": 4, "text": "关键步骤/评分点" } ] }
          ]
        }
        """);
        sb.AppendLine("规则（务必遵守）：");
        sb.AppendLine("1. questions 用**主问题号**（1、2、…、23），小问放进该题的 points，不要把 21(1) 当成独立题。");
        sb.AppendLine("2. max 是该题总分；points[].max 是小问/得分点分值；两者是包含关系，不要重复相加。");
        sb.AppendLine("3. kind 只能是 选择 / 填空 / 判断 / 解答；计算、证明、应用、实验、简答、论述、作文、书面表达都归为 解答。");
        sb.AppendLine("4. 选择题 answer 只写选项字母（如 B）；填空题 answer 写出所有空（多个空用；分隔）。");
        sb.AppendLine("5. 解答题 answer 写最终答案，points 逐条写关键步骤或评分点，并带上该点分值（读不到分值就写 0）。");
        sb.AppendLine("6. 章节标题里的「每小题 3 分，共 30 分」用于推算各题 max；一行多个答案（如 1. B 2. A）必须拆成多题。");
        sb.AppendLine("7. declaredTotal 取文中的「满分/共 XX 分」；没有就写 0。");
        sb.AppendLine("8. 忽略【解析】【详解】【分析】等讲解块，但其中的最终答案仍要提取到 answer。");
        sb.AppendLine("9. 表格按行、列理解，不要丢行、不要把不同题目的答案混在同一题里。");
        sb.AppendLine("10. 只输出 JSON 对象本身。");
        sb.AppendLine();
        sb.AppendLine("=== 参考答案正文 ===");
        sb.Append(body);
        return sb.ToString();
    }

    // ==================== JSON 解析（容错） ====================

    private sealed class Dto
    {
        public string? name { get; set; }
        public JsonElement declaredTotal { get; set; }
        public string? requirements { get; set; }
        public List<QDto>? questions { get; set; }
    }

    private sealed class QDto
    {
        public string? no { get; set; }
        public string? kind { get; set; }
        public JsonElement max { get; set; }
        public string? answer { get; set; }
        public List<PDto>? points { get; set; }
    }

    private sealed class PDto
    {
        public string? label { get; set; }
        public JsonElement max { get; set; }
        public string? text { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>从模型输出里抠出 JSON：允许被 ```json 包住、前后带说明文字。</summary>
    private static Dto? TryParse(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return null;
        var s = reply.IndexOf('{');
        var e = reply.LastIndexOf('}');
        if (s < 0 || e <= s) return null;
        try
        {
            return JsonSerializer.Deserialize<Dto>(reply[s..(e + 1)], JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    // ==================== 自由文本得分点整理（规则解析认不出时交给大模型） ====================

    /// <summary>
    /// 纯文本得分点整理：老师把参考答案 / 评分标准原文（如「第8题: 【答案】①… 评分标准：每点2分，答对3点计满分)」）
    /// 直接粘贴到「得分点」文本框时，规则解析认不出这种自由格式；这里交给大模型拆成「题号 / 满分 / 要点」。
    /// 与截图识别共用同一套校验（缺满分 / 缺要点只提示不阻断）。
    /// </summary>
    public static async Task<Result> ParseItemsAsync(string text, string fallbackName, CancellationToken ct)
    {
        var (endpoint, model) = ResolveModel();
        if (model.Length == 0)
            return new Result(false, null, "", "还没有配置判分模型", []);
        if (string.IsNullOrWhiteSpace(text))
            return new Result(false, null, "", "没有可解析的文本", []);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        var prompt = BuildItemsTextPrompt(text);
        try
        {
            (var reply, var error) = await LlmClient.ChatAsync(prompt, model, timeout.Token, endpoint, SystemPrompt);
            var dto = TryParseFix(reply);
            if (dto?.items is not { Count: > 0 })
            {
                (reply, error) = await LlmClient.ChatAsync(
                    prompt + "\n\n注意：上一次输出不是合法的 JSON 对象。请只输出 JSON 本身，不要任何说明文字。",
                    model, timeout.Token, endpoint, SystemPrompt);
                dto = TryParseFix(reply);
            }
            if (dto?.items is not { Count: > 0 })
                return new Result(false, null, "", error.Length > 0 ? error : "模型没有返回有效得分点", []);

            var items = new List<RubricItem>();
            MergeItems(items, dto.items!);
            // 要点里带换行会被「题号 满分 要点」的行式解析拆散，统一压成一行
            foreach (var it in items)
                it.Points = Regex.Replace(it.Points ?? "", @"\s+", " ").Trim();
            return BuildResult(items, (dto.name ?? "").Trim(), (dto.requirements ?? "").Trim(),
                ToNumber(dto.declaredTotal), fallbackName, "", []);
        }
        catch (OperationCanceledException)
        {
            return new Result(false, null, "", "模型响应超时（45 秒）", []);
        }
    }

    private static string BuildItemsTextPrompt(string text)
    {
        const int maxChars = 30000;
        var body = text.Length > maxChars ? text[..maxChars] : text;
        var sb = new StringBuilder();
        sb.AppendLine("下面是一段「参考答案 / 评分标准」文本（可能是老师从网页或 Word 里直接粘贴的，排版不规范）。");
        sb.AppendLine("请把它整理成得分点 JSON，结构必须严格如下：");
        sb.AppendLine("""
        {
          "name": "题号或名称（如 第8题）",
          "declaredTotal": 0,
          "requirements": "阅卷要求（没有就留空）",
          "items": [
            { "label": "8", "max": 6, "text": "答案要点 / 评分说明" }
          ]
        }
        """);
        sb.AppendLine("规则（务必遵守）：");
        sb.AppendLine("1. label 用题号或「题号(小问)」（如 8、18(1)、9）；识别不出题号时写 \"1\"。");
        sb.AppendLine("2. max 写该得分点满分：若文中写「每点 2 分，答对 3 点计满分」这类规则，要据此算出该题满分（2×3=6）填入 max；实在没有分值信息才写 0。");
        sb.AppendLine("3. 如果文本只有一道题（如「第8题」），只输出 1 个得分点：label 写题号，把 ①②③④ 等全部答案要点完整写进 text，不要拆成多条；只有文本明确写了小问 (1)(2) 且各有分值时，才按小问拆成多条得分点。");
        sb.AppendLine("4. text 忠实保留原文要点，不要漏点、不要编造，整理为一行文字。");
        sb.AppendLine("5. declaredTotal 取文中的总分 / 满分，没有写 0；requirements 只放通用阅卷要求，没有留空。");
        sb.AppendLine("6. 只输出 JSON 对象本身，不要解释、不要 markdown 代码块。");
        sb.AppendLine();
        sb.AppendLine("=== 文本 ===");
        sb.Append(body);
        return sb.ToString();
    }

    // ==================== 参考答案截图：识图直接读成得分点 ====================

    /// <summary>
    /// 长图分段识别：按顺序把每一段（相邻段留少量重叠）交给识图模型，再按题号合并。
    /// 同一题号保留「文字更长」的一条——重叠区里读残缺的那条会被完整的一条替换掉。
    /// </summary>
    public static async Task<Result> ParseImageSlicesAsync(
        IReadOnlyList<(byte[] Data, string Mime)> slices, string fallbackName, CancellationToken ct)
    {
        var (endpoint, model) = ResolveModel();
        if (model.Length == 0)
            return new Result(false, null, "", "还没有配置判分模型", []);

        var items = new List<RubricItem>();
        var warnings = new List<string>();
        var name = "";
        var requirements = "";
        double declared = 0;
        var got = 0;

        for (var i = 0; i < slices.Count; i++)
        {
            // 识图比纯文本慢，每段给 60 秒；超时记一条，接着读下一段
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var prompt = BuildImagePrompt(slices.Count > 1 ? i + 1 : 0, slices.Count);
            var mime = slices[i].Mime;
            var b64 = Convert.ToBase64String(slices[i].Data);
            try
            {
                (var reply, var error) = await LlmClient.ChatWithImageAsync(prompt, mime, b64, model, timeout.Token, endpoint);
                var dto = TryParseFix(reply);
                if (dto?.items is not { Count: > 0 })
                {
                    (reply, error) = await LlmClient.ChatWithImageAsync(
                        prompt + "\n\n注意：上一次输出不是合法的 JSON 对象。请只输出 JSON 本身，不要任何说明文字。",
                        mime, b64, model, timeout.Token, endpoint);
                    dto = TryParseFix(reply);
                }
                if (dto?.items is not { Count: > 0 })
                {
                    var why = error.Length > 0 ? error : "模型没有从图片里读出得分点";
                    warnings.Add(slices.Count > 1 ? $"第 {i + 1} 段没读出来（{why}）" : why);
                    continue;
                }
                got++;
                if (name.Length == 0) name = (dto.name ?? "").Trim();
                if (requirements.Length == 0) requirements = (dto.requirements ?? "").Trim();
                declared = Math.Max(declared, ToNumber(dto.declaredTotal));
                MergeItems(items, dto.items!);
            }
            catch (OperationCanceledException)
            {
                warnings.Add(slices.Count > 1 ? $"第 {i + 1} 段超时" : "模型响应超时（60 秒）");
            }
        }

        if (got == 0)
            return new Result(false, null, "",
                warnings.Count > 0 ? string.Join("；", warnings.Distinct()) : "模型没有从图片里读出得分点", []);

        return BuildResult(items, name, requirements, declared, fallbackName, "", warnings);
    }

    /// <summary>合并一段的得分点：题号归一后同号只留一条，内容更完整的优先。</summary>
    private static void MergeItems(List<RubricItem> items, List<ItemDto> src)
    {
        foreach (var it in src)
        {
            var label = CleanLabel(it.label);
            if (label.Length == 0) continue;
            var max = (int)Math.Round(ToNumber(it.max));
            var text = (it.text ?? "").Trim();
            var at = items.FindIndex(x => x.Label == label);
            if (at >= 0)
            {
                if (text.Length > items[at].Points.Length)
                {
                    items[at].Points = text;
                    if (max > 0) items[at].Max = max;
                }
                continue;
            }
            items.Add(new RubricItem { Label = label, Max = Math.Max(0, max), Points = text });
        }
    }

    private static string BuildImagePrompt(int sliceNo, int total)
    {
        var sb = new StringBuilder();
        sb.AppendLine("下面这张图是一份试卷「参考答案」的截图或照片（可能是 Word 截图、表格，也可能是手写页）。");
        if (total > 1)
        {
            sb.AppendLine($"这是同一张长图的第 {sliceNo}/{total} 段（相邻段有少量重叠）。");
            sb.AppendLine("只输出这一段里看得完整的题目；跨到下一段的题请在完整的那一段里输出，重复题号不必重复给。");
        }
        sb.AppendLine("请读出每道题的题号、满分，以及答案 / 评分要点，输出 JSON，结构必须严格如下：");
        sb.AppendLine("""
        {
          "name": "试卷/参考答案名称（图上没有就留空）",
          "declaredTotal": 0,
          "requirements": "整卷阅卷要求（图上没有就留空）",
          "items": [
            { "label": "18(1)", "max": 4, "text": "答案 / 关键评分点" },
            { "label": "18(2)", "max": 4, "text": "答案 / 关键评分点" }
          ]
        }
        """);
        sb.AppendLine("规则（务必遵守）：");
        sb.AppendLine("1. 一行一个得分点；label 用「题号」或「题号(小问)」（如 18、18(1)）。");
        sb.AppendLine("2. max 是该得分点满分；图上确实没写分值的不要猜，写 0，由程序提示老师补。");
        sb.AppendLine("3. text 照抄图上的答案或关键评分点；计算题写最终结果与关键步骤，作文类写评分要点。");
        sb.AppendLine("4. 图上写「18题8分，每小题4分」这类时，按小问拆成多条。");
        sb.AppendLine("5. declaredTotal 取图上的「合计 / 总分 / 满分」，没有写 0。");
        sb.AppendLine("6. 只输出图上确实有的题目，不要凭空补题；实在看不清的跳过。");
        sb.AppendLine("7. 只输出 JSON 对象本身，不要解释、不要 markdown 代码块。");
        return sb.ToString();
    }

    private sealed class FixDto
    {
        public string? name { get; set; }
        public JsonElement declaredTotal { get; set; }
        public string? requirements { get; set; }
        public List<ItemDto>? items { get; set; }
    }

    private sealed class ItemDto
    {
        public string? label { get; set; }
        public JsonElement max { get; set; }
        public string? text { get; set; }
    }

    private static FixDto? TryParseFix(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return null;
        var s = reply.IndexOf('{');
        var e = reply.LastIndexOf('}');
        if (s < 0 || e <= s) return null;
        try { return JsonSerializer.Deserialize<FixDto>(reply[s..(e + 1)], JsonOptions); }
        catch { return null; }
    }

    /// <summary>校验识别结果并转成 RubricItem：缺满分 / 缺要点 / 合计不符只提示不阻断。</summary>
    private static Result BuildResult(List<RubricItem> items, string name, string requirements, double declared,
        string fallbackName, string fallbackReq, List<string> warnings)
    {
        if (items.Count == 0) return new Result(false, null, "", "模型没有返回有效得分点", warnings);

        var noMax = items.Where(i => i.Max <= 0).Select(i => i.Label).ToList();
        if (noMax.Count > 0) warnings.Add("没读到满分：" + string.Join("、", noMax.Take(12)) + "，请手工补");
        var noText = items.Where(i => i.Points.Trim().Length == 0).Select(i => i.Label).ToList();
        if (noText.Count > 0) warnings.Add("没有要点：" + string.Join("、", noText.Take(12)));

        var sum = items.Sum(i => i.Max);
        if (declared > 0 && Math.Abs(declared - sum) > 0.01)
            warnings.Add($"得分点合计 {sum} 与图上标注 {declared:0.##} 不一致，请核对");

        if (name.Length == 0) name = fallbackName.Trim();
        if (name.Length == 0) name = "评分标准";
        if (requirements.Length == 0) requirements = fallbackReq.Trim();

        var rubric = new MarkingRubric { Name = name, Requirements = requirements, Items = items };
        var summary = $"AI 识别：{items.Count} 个得分点，合计 {sum} 分"
                      + (declared > 0 ? $"（图上标注 {declared:0.##} 分）" : "");
        return new Result(true, rubric, summary, "", warnings);
    }

    /// <summary>题号规范化：18（1）/18-1/18.1 → 18(1)；18． → 18。</summary>
    private static string CleanLabel(string? raw)
    {
        var t = (raw ?? "").Trim().Replace('（', '(').Replace('）', ')')
            .Replace('－', '-').Replace('–', '-').Replace('—', '-');
        t = Regex.Replace(t, @"\s+", "");
        t = Regex.Replace(t, @"^(\d{1,3})[-.．](\d{1,3})$", "$1($2)");   // 18-1 / 18.1 → 18(1)
        t = Regex.Replace(t, @"^(\d{1,3})[．。、:：]+$", "$1");           // 18． → 18
        return t;
    }

    // ==================== 校验 + 转成 RubricItem ====================

    private static Result Build(Dto dto, string fallbackName)
    {
        var warnings = new List<string>();
        var items = new List<RubricItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var declared = ToNumber(dto.declaredTotal);

        foreach (var q in dto.questions ?? [])
        {
            var no = Digits(q.no);
            if (no.Length == 0) continue;
            var kind = NormalizeKind(q.kind);
            var points = (q.points ?? [])
                .Where(p => !string.IsNullOrWhiteSpace(p.text) || ToNumber(p.max) > 0)
                .ToList();
            var pointSum = (int)Math.Round(points.Sum(p => ToNumber(p.max)));
            var max = (int)Math.Round(ToNumber(q.max));
            if (max <= 0) max = pointSum;
            if (max <= 0) warnings.Add($"第 {no} 题没有读到满分");
            if (points.Count > 0 && pointSum > 0 && max > 0 && pointSum != max)
                warnings.Add($"第 {no} 题小问分合计 {pointSum} ≠ 题总分 {max}（以题总分为准，请核对小问分）");

            var answer = (q.answer ?? "").Trim();
            if (answer.Length == 0 && QuestionKinds.IsObjective(kind))
                warnings.Add($"第 {no} 题（{kind}）没有读到答案");

            var text = ComposePoints(answer, points);
            if (text.Length == 0) warnings.Add($"第 {no} 题没有答案或评分要点");

            if (!seen.Add(no))
            {
                warnings.Add($"题号 {no} 重复，已保留第一条");
                continue;
            }

            items.Add(new RubricItem
            {
                Label = no,
                Max = Math.Max(0, max),
                Kind = kind,
                Points = text,
            });
        }

        if (items.Count == 0)
            return new Result(false, null, "", "模型没有返回有效题目", []);

        // 题号连续性与卷面总分：只提示，不阻断（缺页/选做会正常缺号）
        var maxNo = items.Select(i => int.TryParse(i.Label, out var n) ? n : 0).DefaultIfEmpty(0).Max();
        if (maxNo is > 0 and <= 100)
        {
            var missing = Enumerable.Range(1, maxNo)
                .Where(n => items.All(i => i.Label != n.ToString()))
                .ToList();
            if (missing.Count > 0) warnings.Add("缺少题号：" + string.Join("、", missing));
        }

        var sum = items.Sum(i => i.Max);
        if (declared > 0 && Math.Abs(declared - sum) > 0.01)
            warnings.Add($"各题满分合计 {sum} 与卷面标注 {declared:0.##} 不一致");

        var name = (dto.name ?? "").Trim();
        if (name.Length == 0) name = fallbackName;
        if (name.Length == 0) name = "本卷参考答案";

        var rubric = new MarkingRubric
        {
            Name = name,
            Requirements = string.IsNullOrWhiteSpace(dto.requirements)
                ? RubricFormat.DefaultRequirements
                : dto.requirements.Trim(),
            Items = items,
        };

        var kinds = items.GroupBy(i => i.Kind.Length > 0 ? i.Kind : "未分类")
            .Select(g => $"{g.Key} {g.Count()}")
            .ToList();
        var summary = $"AI 解析：{items.Count} 题，合计 {sum} 分"
                      + (declared > 0 ? $"（卷面标注 {declared:0.##} 分）" : "")
                      + $" · {string.Join(" / ", kinds)}";
        return new Result(true, rubric, summary, "", warnings);
    }

    /// <summary>把小问得分点拼成一段：题答案 + 各小问「4分 要点」。</summary>
    private static string ComposePoints(string answer, List<PDto> points)
    {
        var sb = new StringBuilder();
        if (answer.Length > 0) sb.Append("【答案】").Append(answer);
        foreach (var p in points)
        {
            var label = (p.label ?? "").Trim();
            var pm = (int)Math.Round(ToNumber(p.max));
            var text = (p.text ?? "").Trim();
            if (label.Length == 0 && pm <= 0 && text.Length == 0) continue;
            if (sb.Length > 0) sb.Append("；");
            if (label.Length > 0) sb.Append(label).Append(' ');
            if (pm > 0) sb.Append(pm).Append("分 ");
            sb.Append(text);
        }
        return sb.ToString().Trim(' ', '；', ';');
    }

    private static (LlmEndpoint? Endpoint, string Model) ResolveModel()
    {
        var endpoint = AppSettings.LlmEndpoints.FirstOrDefault(x => x.Id == AppSettings.LlmMarkingEndpointId);
        var model = (endpoint?.Model ?? "").Trim();
        if (model.Length == 0) model = AppSettings.LlmMarkingModel.Trim();
        if (model.Length == 0) model = AppSettings.LlmModel.Trim();
        return (endpoint, model);
    }

    private static string NormalizeKind(string? raw)
    {
        var k = (raw ?? "").Trim();
        if (k.Contains("选择")) return QuestionKinds.Choice;
        if (k.Contains("填空")) return QuestionKinds.Fill;
        if (k.Contains("判断")) return QuestionKinds.Judge;
        if (k.Contains("解答") || k.Contains("计算") || k.Contains("证明") || k.Contains("应用")
            || k.Contains("作图") || k.Contains("综合") || k.Contains("实验") || k.Contains("探究")
            || k.Contains("简答") || k.Contains("论述") || k.Contains("材料") || k.Contains("作文")
            || k.Contains("写作") || k.Contains("书面表达")) return QuestionKinds.Solve;
        return "";
    }

    private static string Digits(string? s)
    {
        var digits = new string((s ?? "").Where(char.IsDigit).ToArray());
        return digits;
    }

    private static double ToNumber(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number => e.TryGetDouble(out var d) ? d : 0,
        JsonValueKind.String => double.TryParse(e.GetString(), out var d) ? d : 0,
        _ => 0,
    };
}
