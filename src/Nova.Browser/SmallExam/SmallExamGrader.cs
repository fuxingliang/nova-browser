using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

namespace Nova.Browser;

/// <summary>
/// 小考线逐题判分（P4）：按切割方案把每道题的切片送识图大模型判分，复用 LlmClient 与评分标准（Rubric）。
/// 结果写回此份卷（Score=总分 / ItemsText=逐题得分 / Reason=逐题理由）。
/// 评分标准优先取「本卷标准」（<see cref="ExamPlan.Rubrics"/>），回退全局 <see cref="AppSettings.Rubrics"/>。
/// 逐题并发判分（默认 <see cref="DefaultConcurrency"/> 路），大幅缩短一题一调用串行的等待。
/// </summary>
public static class SmallExamGrader
{
    /// <summary>逐题并发的默认路数（同一份卷内）。</summary>
    public const int DefaultConcurrency = 4;

    /// <summary>
    /// 单题判分的输出预算（思考 + 正文共用）。复杂解答题可能需要很长的推理，
    /// 固定给足 32768；还不够时 AskAsync 会自动加倍到 65536。
    /// 不复用设置里的「最大输出 token」——那是给文本任务的，可能被调得很小。
    /// </summary>
    private const int GradeMaxTokens = 32768;

    /// <summary>
    /// 判分调用（带一次“思考吃光预算”的重试）：空正文且确认是思考导致时，加倍预算再要一次。
    /// 正常题目只会调用一次，不影响速度；判分允许模型充分思考，不加 /no_think。
    /// </summary>
    private static async Task<(string? Text, string Error)> AskAsync(
        string prompt, string b64, string visionModel, CancellationToken ct, LlmEndpoint? endpoint)
    {
        var max = GradeMaxTokens;
        // 判分用流式：本地推理服务能一边生成一边交回 token，部署窗口里能看到实时速度；
        // 不支持流式的端点会自动退回非流式，结果不变。
        var (text, err) = await LlmClient.ChatWithImageAsync(
            prompt, "image/jpeg", b64, visionModel, ct, endpoint,
            maxTokens: max, stream: true).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text) && err.Contains("思考", StringComparison.Ordinal) && max < 65536)
        {
            (text, err) = await LlmClient.ChatWithImageAsync(
                prompt, "image/jpeg", b64, visionModel, ct, endpoint,
                maxTokens: Math.Min(max * 2, 65536), stream: true).ConfigureAwait(false);
        }
        return (text, err);
    }

    /// <summary>判一份卷（逐题并发）。返回是否全部题目都判分成功。</summary>
    /// <param name="waitWhilePaused">
    /// 可选的「暂停闸门」：每道题真正开始前都会 await 它；暂停时挂起，继续时放行。
    /// 已发出的请求不会被取消，会在后台做完。
    /// </param>
    public static async Task<bool> GradePaperAsync(
        SmallExamSession session,
        ReceivedPaper paper,
        LlmEndpoint? endpoint,
        string visionModel,
        Action<string>? progress,
        CancellationToken ct,
        int concurrency = DefaultConcurrency,
        Func<Task>? waitWhilePaused = null,
        Action<int>? questionStarted = null,
        Action<int, int?, int>? questionDone = null)
    {
        var plan = session.Plan;
        if (!plan.IsReady) throw new InvalidOperationException("尚未制作切割方案。");

        // 第 p 张照片只判方案第 p 页的题；页号对不上直接报错（不静默回退第 1 页）
        var page = plan.PageAt(paper.PageNo)
            ?? throw new InvalidOperationException(
                $"该份是第 {paper.PageNo} 页，但方案里没有第 {paper.PageNo} 页（方案共 {plan.PageCount} 页）。");
        var questions = page.Questions;
        var n = questions.Count;
        if (n == 0)
        {
            paper.Score = 0;
            paper.ScoresByQuestion.Clear();
            paper.QuestionGrades.Clear();
            paper.ItemsText = "";
            paper.Reason = $"第{paper.PageNo}页未配置题目（方案里该页为空）";
            return true;
        }
        var lines = new string[n];
        var reasons = new string?[n];
        var results = new int?[n];   // null = 本题未判成功
        var done = 0;

        using var gate = new SemaphoreSlim(Math.Max(1, concurrency));
        var tasks = new List<Task>(n);
        for (var idx = 0; idx < n; idx++)
        {
            var i = idx;
            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (waitWhilePaused is not null)
                        await waitWhilePaused().ConfigureAwait(false);
                    // 逐题“开始”回调（下标 0 起）：界面据此把这一题的题框变成红色扫描。
                    questionStarted?.Invoke(i);
                    var (line, reason, score) = await GradeOneAsync(
                        session, paper, questions[i], i + 1, endpoint, visionModel, ct).ConfigureAwait(false);
                    lines[i] = line;
                    reasons[i] = reason;
                    results[i] = score;
                    // 逐题回调（下标 0 起、得分、满分）：界面据此把题号方块点亮。
                    questionDone?.Invoke(i, score, questions[i].MaxScore);
                }
                finally
                {
                    gate.Release();
                    var d = Interlocked.Increment(ref done);
                    progress?.Invoke($"判分中：{paper.WhoText} {d}/{n}");
                }
            }, ct));
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);

        var total = 0;
        var allOk = true;
        paper.ScoresByQuestion.Clear();
        paper.QuestionGrades.Clear();
        for (var i = 0; i < n; i++)
        {
            var no = questions[i].No.Length > 0 ? questions[i].No : (i + 1).ToString();
            paper.QuestionGrades.Add(new QuestionGrade
            {
                Qid = questions[i].Qid,
                No = no,
                MaxScore = questions[i].MaxScore,
                Score = results[i],
                Comment = reasons[i] ?? "",
            });
            if (results[i] is int s)
            {
                total += s;
                paper.ScoresByQuestion[questions[i].Qid] = s;
            }
            else
            {
                allOk = false;
            }
        }

        paper.Score = total;
        paper.ItemsText = string.Join(" · ", lines);
        paper.Reason = string.Join("；", reasons.Where(x => !string.IsNullOrEmpty(x)));
        return allOk;
    }

    /// <summary>
    /// 只重判一道题：用于老师微调题框后，让模型重新看这张新切图。
    /// 成功时覆盖该题得分/评语并重算总分；失败时保留原结果。
    /// </summary>
    public static async Task<(bool Ok, string Message)> RegradeQuestionAsync(
        SmallExamSession session, ReceivedPaper paper, ExamQuestion q,
        LlmEndpoint? endpoint, string visionModel, CancellationToken ct)
    {
        var page = session.Plan.PageAt(paper.PageNo)
            ?? throw new InvalidOperationException($"方案里没有第 {paper.PageNo} 页。");
        var index = page.Questions.IndexOf(q) + 1;
        if (index <= 0) index = 1;

        // 单题重判不能凭空造出「只有这一题」的总分：整页还没判过时先让老师整页判。
        EnsureQuestionGrades(session, paper);
        if (paper.QuestionGrades.Count == 0)
            return (false, "这一页还没有判分结果，请先用「AI 复阅」整页判分。");

        var (_, reason, score) = await GradeOneAsync(
            session, paper, q, index, endpoint, visionModel, ct).ConfigureAwait(false);
        if (score is null)
            return (false, reason.Length > 0 ? reason : $"{q.No}：重判失败");

        var grade = paper.QuestionGrades.FirstOrDefault(g => g.Qid == q.Qid)
                    ?? paper.QuestionGrades.FirstOrDefault(g => g.No == q.No);
        if (grade is null)
        {
            grade = new QuestionGrade
            {
                Qid = q.Qid,
                No = q.No.Length > 0 ? q.No : index.ToString(),
                MaxScore = q.MaxScore,
            };
            paper.QuestionGrades.Add(grade);
        }

        grade.MaxScore = q.MaxScore;
        grade.Score = score;
        grade.Comment = reason;
        grade.Manual = false;
        grade.OriginalScore = null;
        grade.ModelComment = "";
        grade.ManualNote = "";
        paper.RecomputeFromGrades();
        return (true, $"{q.No} 题已重阅：{grade.ScoreText}");
    }

    /// <summary>
    /// 读切片并编码成 base64。客观题切片往往很小（只有一个手写字母），先放大再送模型：
    /// 手机拍的小图直接送识图模型时，B 很容易被认成 13 之类的数字。
    /// </summary>
    private static async Task<string> EncodeCropAsync(string path, bool upscaleSmall, CancellationToken ct)
    {
        var raw = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        if (!upscaleSmall) return Convert.ToBase64String(raw);
        try
        {
            using var mat = Cv2.ImDecode(raw, ImreadModes.Color);
            if (mat.Empty()) return Convert.ToBase64String(raw);
            var longEdge = Math.Max(mat.Width, mat.Height);
            if (longEdge >= 700) return Convert.ToBase64String(raw);

            var scale = Math.Min(3.0, 900.0 / Math.Max(1, longEdge));
            using var bigger = new Mat();
            Cv2.Resize(mat, bigger, new OpenCvSharp.Size(0, 0), scale, scale, InterpolationFlags.Cubic);
            Cv2.ImEncode(".jpg", bigger, out var buf,
                new ImageEncodingParam(ImwriteFlags.JpegQuality, 92));
            return Convert.ToBase64String(buf);
        }
        catch
        {
            return Convert.ToBase64String(raw);
        }
    }

    /// <summary>判一道题（切图 → 送模型 → 解析）。返回（逐题得分行, 理由, 得分）；失败时得分为 null。</summary>
    private static async Task<(string Line, string Reason, int? Score)> GradeOneAsync(
        SmallExamSession session, ReceivedPaper paper, ExamQuestion q, int index,
        LlmEndpoint? endpoint, string visionModel, CancellationToken ct)
    {
        var no = q.No.Length > 0 ? q.No : index.ToString();
        var rel = SmallExamStore.CropRel(session.Id, paper.Seq, no, q.Qid);
        var abs = SmallExamStore.ToAbsolute(session.Id, rel);
        if (!File.Exists(abs))
            return ($"{no} ?/{q.MaxScore}", $"{no}：缺切图", null);

        var b64 = await EncodeCropAsync(abs, q.IsObjective, ct).ConfigureAwait(false);

        // 客观题（选择/填空/判断）：只看是否与参考答案一致，全对全给
        if (q.IsObjective)
        {
            if (q.Answer.Trim().Length == 0)
                return ($"{no} ?/{q.MaxScore}", $"{no}：未填参考答案", null);

            // 选择题：先让模型只「读出学生写的选项字母」，再由本地比对——比让模型边认边判稳得多
            // （手写 B 常被识别成 13，直接比对就会误判 0 分）。
            if (q.Kind == QuestionKinds.Choice)
            {
                var want = ChoiceLettersOfAnswer(q.Answer);
                if (want.Length > 0)
                {
                    var (rtext, _) = await AskAsync(
                        BuildChoiceReadPrompt(no), b64, visionModel, ct, endpoint).ConfigureAwait(false);
                    var gotLetters = ChoiceLettersRead(rtext);
                    if (gotLetters.Length > 0)
                    {
                        var same = SameLetters(gotLetters, want);
                        var score = same ? q.MaxScore : 0;
                        return ($"{no} {score}/{q.MaxScore}",
                            $"{no}：学生选 {gotLetters}，参考答案 {want}（{(same ? "一致" : "不一致")}）",
                            score);
                    }
                }
                // 读不出字母时退回「看图判分」的通用流程
            }

            var (otext, oerr) = await AskAsync(
                BuildObjectivePrompt(no, q.Kind, q.Answer, q.MaxScore), b64, visionModel, ct, endpoint).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(otext))
                return ($"{no} ?/{q.MaxScore}", $"{no}：{(oerr.Length > 0 ? oerr : "模型无返回")}", null);

            var oscored = AutoMarkingService.ParseScore(otext);
            if (oscored is null)
                return ($"{no} ?/{q.MaxScore}", $"{no}：模型输出无法解析", null);

            var got = oscored.Total >= q.MaxScore ? q.MaxScore : 0;   // 全对全给
            oscored.Total = got;
            oscored.Items = $"{no} {got}/{q.MaxScore}";
            return ($"{no} {got}/{q.MaxScore}", oscored.Reason.Length > 0 ? $"{no}：{oscored.Reason}" : "", got);
        }

        var rubric = EffectiveRubric(session.Plan, q);
        var prompt = BuildQuestionPrompt(no, q.MaxScore, rubric);

        var (text, err) = await AskAsync(prompt, b64, visionModel, ct, endpoint).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
            return ($"{no} ?/{q.MaxScore}", $"{no}：{(err.Length > 0 ? err : "模型无返回")}", null);

        var scored = AutoMarkingService.ParseScore(text);
        if (scored is null)
            return ($"{no} ?/{q.MaxScore}", $"{no}：模型输出无法解析", null);

        AutoMarkingService.ApplyRubric(scored, rubric);
        return ($"{no} {scored.Total}/{q.MaxScore}", scored.Reason.Length > 0 ? $"{no}：{scored.Reason}" : "", scored.Total);
    }

    /// <summary>
    /// 取某题实际生效的评分标准：优先本卷标准（<see cref="ExamPlan.Rubrics"/>）→ 回退全局；
    /// 若标准含多题得分点，按题号前缀切出属于本题的部分。
    /// 供判分与「切割方案制作」的满分对账共用，保证两处口径一致。
    /// </summary>
    public static MarkingRubric? EffectiveRubric(ExamPlan plan, ExamQuestion q)
    {
        MarkingRubric? baseR = null;
        if (q.RubricId.Length > 0)
        {
            baseR = plan.Rubrics.FirstOrDefault(r => r.Id == q.RubricId);
            baseR ??= AppSettings.Rubrics.FirstOrDefault(r => r.Id == q.RubricId);
        }
        baseR ??= plan.Rubrics.FirstOrDefault();
        baseR ??= AppSettings.Rubrics.FirstOrDefault(r => r.Id == AppSettings.RubricId);
        return SliceByQuestion(baseR, q);
    }

    /// <summary>
    /// 修正「解答题却只存了选择题选项字母」的参考答案——这是导入参考答案时串题的典型症状
    /// （例如第 18 题实际答案是 6，却留着 B）。只在标准里能找到同题号的正常答案时才回填。
    /// 返回被修正的题号。
    /// </summary>
    public static List<string> RepairAnswerMismatches(ExamPlan plan)
    {
        var fixedNos = new List<string>();
        var items = plan.Rubrics.SelectMany(r => r.Items)
            .Where(i => i.Points.Trim().Length > 0)
            .ToList();
        if (items.Count == 0) return fixedNos;

        foreach (var q in plan.AllQuestions)
        {
            if (!QuestionKinds.IsAnswerKindMismatch(q.Kind, q.Answer)) continue;
            var no = Digits(q.No);
            if (no.Length == 0) continue;
            var fix = items
                .Where(i => Digits(i.Label) == no && !QuestionKinds.IsChoiceLetterAnswer(i.Points))
                .OrderBy(i => i.Kind == q.Kind ? 0 : 1)
                .FirstOrDefault();
            if (fix is null) continue;
            q.Answer = fix.Points.Trim();
            if (fix.Kind.Length > 0 && QuestionKinds.All.Contains(fix.Kind)) q.Kind = fix.Kind;
            fixedNos.Add(q.No);
        }
        return fixedNos;
    }

    /// <summary>若一套标准里含多道题的得分点，按本题题号前缀挑出属于本题的（匹配不到或全都匹配则原样返回）。</summary>
    public static MarkingRubric? SliceByQuestion(MarkingRubric? baseR, ExamQuestion q)
    {
        if (baseR is null || baseR.Items.Count == 0) return baseR;
        var no = Digits(q.No);
        if (no.Length == 0) return baseR;
        var re = new Regex("^" + Regex.Escape(no) + "(?![0-9])");
        var matched = baseR.Items.Where(it => re.IsMatch(NormalizeLabel(it.Label))).ToList();
        if (matched.Count == 0 || matched.Count == baseR.Items.Count) return baseR;
        return new MarkingRubric { Id = baseR.Id, Name = baseR.Name, Requirements = baseR.Requirements, Items = matched };
    }

    private static string NormalizeLabel(string s) =>
        (s ?? "").Trim().Replace("（", "(").Replace("）", ")");

    private static string Digits(string s)
    {
        var m = Regex.Match(s ?? "", "\\d+");
        return m.Success ? m.Value : "";
    }

    /// <summary>拼单题判分提示词（与 AutoMarkingService 的 JSON 结构一致，便于复用其解析器）。</summary>
    private static string BuildQuestionPrompt(string no, int max, MarkingRubric? rubric)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"请只判这一道题（题号 {no}，满分 {max} 分）。");
        var set = rubric is { Items.Count: > 0 } ? rubric : null;
        if (set is not null)
        {
            sb.AppendLine("评分标准（严格按下列得分点逐项判分，不要遗漏、不要合并、不要新增得分点）：");
            if (set.Requirements.Trim().Length > 0) sb.AppendLine("【阅卷要求】" + set.Requirements.Trim());
            sb.AppendLine("【得分点】");
            foreach (var it in set.Items)
                sb.AppendLine($"- {it.Label}（满分 {it.Max} 分）：{it.Points}");
        }
        sb.AppendLine("看这张题目图片，按标准判分；计算题主要看答案，也要有适当步骤；算对一部分可适当给分，尽量给分。");
        sb.Append("只输出一个 JSON，不要多余文字，格式：{\"items\":[");
        if (set is not null)
        {
            var ex = set.Items.Take(2).Select(it => $"{{\"label\":\"{it.Label}\",\"score\":{it.Max},\"max\":{it.Max}}}");
            sb.Append(string.Join(",", ex));
        }
        else
        {
            sb.Append($"{{\"label\":\"{no}\",\"score\":0,\"max\":{max}}}");
        }
        sb.AppendLine("],\"total\":n,\"reason\":\"简述得分/扣分依据\"}。");
        sb.AppendLine("items 必须按上面的得分点逐个列出（label 与标准里的标签完全一致，score 为整数得分，max 为该得分点满分），total 为本题总分（整数）。");
        sb.Append("注意：JSON 里的引号、冒号、逗号一律用英文半角（\" : ,），不要用中文全角标点，也不要给数字或键名多余加引号。");
        return sb.ToString();
    }

    /// <summary>选择题读字母提示词：只让模型转录手写选项，不判分。</summary>
    private static string BuildChoiceReadPrompt(string no) =>
        $"这张图片是试卷第 {no} 题（选择题）的作答区域，学生把选项字母写在括号里。\n"
        + "只做一件事：读出括号里的手写内容并转成选项字母（A–H；多选按顺序连写，如 AC）。\n"
        + "手写字母可能看着像数字（B 像 13、A 像 4、D 像 0、C 像 6），一律按字母理解；实在看不清就写 ?。\n"
        + "只输出 JSON：{\"answer\":\"B\"}，不要解释。";

    private static bool IsChoiceLetter(char c) => c is >= 'A' and <= 'H' or >= 'a' and <= 'h';

    /// <summary>参考答案里的选项字母（如「【答案】B」「B；3分…」→ B）。取不出字母时返回空串。</summary>
    private static string ChoiceLettersOfAnswer(string? answer)
    {
        var s = (answer ?? "").Replace("【答案】", "").Trim();
        var m = Regex.Match(s, "^[A-Ha-h]{1,4}");
        return m.Success ? m.Value.ToUpperInvariant() : "";
    }

    /// <summary>模型回答里的选项字母：优先读 JSON 的 answer 字段，其次接受「B」「BD」这种裸输出。</summary>
    private static string ChoiceLettersRead(string? reply)
    {
        var s = (reply ?? "").Trim();
        if (s.Length == 0) return "";
        var m = Regex.Match(s, "\"answer\"\\s*:\\s*\"(?<a>[^\"]*)\"");
        if (m.Success) s = m.Groups["a"].Value;
        else if (s.Length > 8) return "";        // 一堆解释文字时不猜，退回看图判分
        var letters = new string(s.Where(IsChoiceLetter).ToArray());
        return letters.ToUpperInvariant();
    }

    private static bool SameLetters(string a, string b) =>
        a.Length > 0 && b.Length > 0 &&
        a.OrderBy(c => c).SequenceEqual(b.OrderBy(c => c));

    /// <summary>拼客观题（选择/填空/判断）判分提示词：只看是否与参考答案一致，全对全给。</summary>
    private static string BuildObjectivePrompt(string no, string kind, string answer, int max)
    {
        var reference = (answer ?? "").Trim();
        // AI 解析出来的答案带「【答案】」标记，去掉后模型更容易照着比对
        while (reference.StartsWith("【答案】", StringComparison.Ordinal))
            reference = reference[4..].TrimStart();
        var sb = new StringBuilder();
        sb.AppendLine($"请只判这一道题（题号 {no}，题型：{kind}，满分 {max} 分）。");
        sb.AppendLine("参考答案：" + reference);
        sb.AppendLine("看这张题目图片，判断学生作答是否与参考答案一致：");
        sb.AppendLine("- 选择题：只看所选选项是否一致。学生手写字母常被误看成数字（B 像 13、A 像 4、D 像 0、C 像 6），"
                      + "请按「选择题只可能是 A–H 的字母」来判断；看不清但明显与某个选项字母形似的，按该选项处理，不要因字迹判错。");
        sb.AppendLine("- 判断题：只看判断（对/错）是否一致；");
        sb.AppendLine("- 填空题：按「；」分隔的各空逐一与参考答案核对，只要有一处不符即算不对。");
        sb.AppendLine("- 填空题参考答案写成「A 或 B」「A、B」这种并列的多个结果（同一题的两个解）时，"
                      + "学生必须全部写出才算正确；只写出其中一个视为不完整，本题记 0 分（客观题不做部分给分）。");
        sb.Append($"只输出一个 JSON，不要多余文字，格式：{{\"items\":[{{\"label\":\"{no}\",\"score\":{max},\"max\":{max}}}],\"total\":{max},\"reason\":\"学生作答：X；判定依据\"}}。");
        sb.AppendLine("完全一致 total 记满分，否则 total 记 0，不做部分给分。JSON 一律用英文半角标点。");
        return sb.ToString();
    }

    /// <summary>
    /// 确保这份卷有逐题结果：老场次没有 <see cref="ReceivedPaper.QuestionGrades"/>，
    /// 按 <see cref="ReceivedPaper.ItemsText"/> / <see cref="ReceivedPaper.Reason"/> 回填，
    /// 供抽屉「逐题明细」和人工复阅使用。
    /// </summary>
    public static void EnsureQuestionGrades(SmallExamSession session, ReceivedPaper paper)
    {
        if (paper.QuestionGrades.Count > 0) return;
        var page = session.Plan.PageAt(paper.PageNo);
        if (page is null) return;

        // ItemsText 形如「1 3/3 · 2 ?/4」
        var scoreByNo = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in paper.ItemsText.Split('·', StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim();
            var sp = token.LastIndexOf(' ');
            if (sp <= 0) continue;
            scoreByNo[token[..sp].Trim()] = token[(sp + 1)..].Trim();
        }
        // Reason 形如「1：…；2：…」
        var reasonByNo = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in paper.Reason.Split('；', StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim();
            var idx = token.IndexOf('：');
            if (idx > 0) reasonByNo[token[..idx].Trim()] = token[(idx + 1)..].Trim();
        }

        var i = 1;
        foreach (var q in page.Questions)
        {
            var no = q.No.Length > 0 ? q.No : i.ToString();
            int? score = null;
            if (scoreByNo.TryGetValue(no, out var st))
            {
                var slash = st.IndexOf('/');
                if (slash > 0 && int.TryParse(st[..slash], out var got))
                    score = Math.Clamp(got, 0, q.MaxScore);
            }
            paper.QuestionGrades.Add(new QuestionGrade
            {
                Qid = q.Qid,
                No = no,
                MaxScore = q.MaxScore,
                Score = score,
                Comment = reasonByNo.TryGetValue(no, out var c) ? c : "",
            });
            i++;
        }
    }
}
