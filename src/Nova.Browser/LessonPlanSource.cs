using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Nova.Browser;

/// <summary>
/// 教案原文 → 整堂课件生成用的素材。
/// 以前只把教案摘要（目标 / 环节名 + 分钟）喂给模型，例题、变式、练习与参考答案全靠模型另编，
/// 结果"教案是一份、课件是另一份"。这里把教案原文按环节切开，逐环节交给对应的生成步骤，
/// 让课件照着教案长出来。
/// </summary>
public static class LessonPlanSource
{
    /// <summary>整篇交给模型的上限（提纲那一步用）。教案的「参考答案」「配套课件制作建议」都在末尾，宁可放宽。</summary>
    public const int MaxFull = 16000;

    /// <summary>单个环节的上限（逐环节生成用）。</summary>
    public const int MaxPhase = 7000;

    /// <summary>教案里的一个教学环节。</summary>
    public sealed record Phase(string Label, string Text);

    private static readonly Regex ScriptStyle = new(
        @"<(script|style)\b[^>]*>.*?</\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Tag = new(@"<[^>]+>", RegexOptions.Compiled);

    // 环节标题：环节一 / 环节 1 / 第1环节 / 【环节1】…
    private static readonly Regex PhaseLine = new(
        @"^(?:【\s*环节\s*\d+\s*】|环节\s*[一二三四五六七八九十]+\s*[、.．:：]?|第\s*[一二三四五六七八九十\d]+\s*环节)",
        RegexOptions.Compiled);

    // 一级标题：一、二、…（不含「环节」）
    private static readonly Regex TopHeading = new(@"^[一二三四五六七八九十]{1,3}\s*、", RegexOptions.Compiled);

    // 结构化教案里的方括号小标题：【板书设计】【作业布置】…
    private static readonly Regex BracketHeading = new(@"^【[^】]{1,10}】", RegexOptions.Compiled);

    // 流程总览表的一行：单独一行的「8 min」「约 10 分钟」
    private static readonly Regex OverviewRow = new(@"(?m)^\s*(约\s*)?\d+\s*(min|分钟)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 只写给老师看的备课说明（设计意图 / 反思）：不是课堂内容，不喂给生成
    private static readonly Regex TeacherNote = new(
        @"^\s*(【\s*(设计意图|教学反思|设计思路|课标依据)\s*】|(设计意图|教学反思|设计思路|课标依据)\s*[：:])",
        RegexOptions.Compiled);

    // 「十一、教学反思」这类整节都属于备课说明
    private static readonly Regex ReflectionHeading = new(
        @"^\s*[一二三四五六七八九十]{1,3}\s*、\s*(教学反思|教学后记|课后反思|教学评价)", RegexOptions.Compiled);

    /// <summary>
    /// 教案 HTML（导入的 Word / PDF、或 Nova 生成后编译的 A4 版）→ 纯文本。
    /// 保留段落换行与表格分隔（制表符），去掉脚本、样式和标签。
    /// </summary>
    public static string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var s = ScriptStyle.Replace(html, " ");
        var head = Regex.Match(s, @"<head\b.*?</head>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (head.Success) s = s.Remove(head.Index, head.Length);
        s = Regex.Replace(s, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        // Word 公式的上标 / 下标：直接拍平会变成「x2」，模型分不清是 x² 还是 x2
        s = Regex.Replace(s, @"<sup\b[^>]*>(.*?)</sup>", "^$1", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<sub\b[^>]*>(.*?)</sub>", "_$1", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</(p|div|li|tr|h[1-6]|table|ul|ol|pre|blockquote)\s*>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</t[dh]\s*>", "\t", RegexOptions.IgnoreCase);
        s = Tag.Replace(s, " ");
        s = WebUtility.HtmlDecode(s);
        return StripTeacherNotes(Clean(s));
    }

    /// <summary>去掉只给老师看的备课说明（设计意图 / 教学反思…），课件里不该出现这些。</summary>
    public static string StripTeacherNotes(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var kept = new List<string>();
        var inReflection = false;
        foreach (var line in text.Split('\n'))
        {
            // 「十一、教学反思」整节都是写给老师看的，连同正文一起跳过
            if (ReflectionHeading.IsMatch(line))
            {
                inReflection = true;
                continue;
            }
            if (inReflection)
            {
                if (TopHeading.IsMatch(line)) inReflection = false;
                else continue;
            }
            if (TeacherNote.IsMatch(line)) continue;
            kept.Add(line);
        }
        return string.Join("\n", kept);
    }

    /// <summary>按「环节」把教学过程切成一块块；切不出来返回空表（调用方退回整篇）。</summary>
    public static List<Phase> SplitPhases(string text)
    {
        // 先只取「七、教学过程」这类正文小节里的环节；教案没有这种小节时才全文找
        var list = Split(text ?? "", true);
        return list.Count > 0 ? list : Split(text ?? "", false);
    }

    private static List<Phase> Split(string text, bool onlyInProcess)
    {
        var list = new List<Phase>();
        var label = "";
        var body = new StringBuilder();
        // false 表示还没进入教学过程正文：在这之前遇到的「环节一」多半是流程总览表格
        var inProcess = !onlyInProcess;

        void Flush()
        {
            var t = Clean(body.ToString());
            body.Clear();
            // 目录式的「环节一　情境引入」只有标题没有内容，不能当成真正的环节
            if (label.Length == 0 || t.Length < 20) return;
            if (t.Length < 200 && OverviewRow.IsMatch(t)) return;
            list.Add(new Phase(label, Cut(t, MaxPhase)));
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (PhaseLine.IsMatch(line))
            {
                if (!inProcess) continue;
                Flush();
                var head = Regex.Replace(line, @"^【\s*环节\s*\d+\s*】", "").Trim();
                // 「环节一　情境引入：算术的困惑（约 8 分钟）」→ 只留环节名，便于和提纲环节名对上
                var colon = head.IndexOfAny(['：', ':']);
                label = (colon > 0 ? head[..colon] : head).Trim();
                continue;
            }
            // 环节正文里的【教师活动】【学生活动】【师生共识】【设计意图】都是正文的一部分，
            // 只有下一个一级标题（八、板书设计…）才结束本环节
            if (TopHeading.IsMatch(line))
            {
                Flush();
                label = "";
                inProcess = IsProcessHeading(line);
                continue;
            }
            if (label.Length > 0) body.AppendLine(line);
        }
        Flush();
        return list;
    }

    private static bool IsProcessHeading(string line)
        => line.Contains("教学过程", StringComparison.Ordinal) ||
           line.Contains("教学活动", StringComparison.Ordinal) ||
           line.Contains("教学环节", StringComparison.Ordinal) ||
           (line.Contains("教学流程", StringComparison.Ordinal) && !line.Contains("总览", StringComparison.Ordinal));

    /// <summary>
    /// 本环节要交给模型的教案原文：优先取名字对得上的那一环节，其次按序号；
    /// 练习类环节再带上教案的参考答案，最后一个环节再带上板书与作业。
    /// 切不出环节时退回整篇（有上限）。
    /// </summary>
    public static string ForCycle(string fullText, int cycleIndex, int cycleTotal, string cycleLabel)
    {
        if (string.IsNullOrWhiteSpace(fullText)) return "";
        var phases = SplitPhases(fullText);
        var body = phases.Count == 0 ? Cut(fullText, MaxPhase) : FindPhase(phases, cycleIndex, cycleTotal, cycleLabel).Text;

        var sb = new StringBuilder();
        sb.AppendLine("【本环节对应的教案原文】");
        sb.AppendLine(body);
        // 练习 / 检测类环节：把教案的参考答案一起给过去，答案才不会被模型另算一遍
        var isPractice = Mentions(body, "A 组", "分层练习") ||
                         Mentions(cycleLabel, "练习", "检测", "巩固");
        if (isPractice)
        {
            var answers = Section(fullText, "参考答案");
            if (answers.Length == 0) answers = Section(fullText, "答案与提示");
            if (answers.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("【教案参考答案（只用于本环节的题）】");
                sb.AppendLine(Cut(answers, 2600));
            }
        }
        if (cycleIndex == cycleTotal - 1)
        {
            var board = Section(fullText, "板书");
            if (board.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("【教案板书设计（小结 / 板书页参照它）】");
                sb.AppendLine(Cut(board, 900));
            }
            var homework = Section(fullText, "作业");
            if (homework.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("【教案作业布置】");
                sb.AppendLine(Cut(homework, 800));
            }
        }
        return Cut(sb.ToString().TrimEnd(), MaxPhase + 3500);
    }

    /// <summary>本环节的教案正文（不含附加的参考答案 / 板书）：用来核对「教案里的题有没有写进课件」。</summary>
    public static string PhaseBody(string fullText, int cycleIndex, int cycleTotal, string cycleLabel)
    {
        if (string.IsNullOrWhiteSpace(fullText)) return "";
        var phases = SplitPhases(fullText);
        return phases.Count == 0
            ? Cut(fullText, MaxPhase)
            : FindPhase(phases, cycleIndex, cycleTotal, cycleLabel).Text;
    }

    /// <summary>本环节对应教案里的哪一块：先按环节名，名字对不上按序号比例落位。</summary>
    private static Phase FindPhase(List<Phase> phases, int cycleIndex, int cycleTotal, string cycleLabel)
    {
        var key = Norm(cycleLabel);
        var hit = phases
            .Where(p => key.Length > 1 && (Norm(p.Label).Contains(key, StringComparison.Ordinal) ||
                                           key.Contains(Norm(p.Label), StringComparison.Ordinal)))
            .OrderByDescending(p => p.Text.Length)
            .FirstOrDefault();
        if (hit is not null) return hit;
        // 环节名对不上（模型改了叫法）时按序号比例落位：宁可给相邻环节的原文，也不要整篇截断
        var at = Math.Clamp(cycleIndex * phases.Count / Math.Max(1, cycleTotal), 0, phases.Count - 1);
        return phases[at];
    }

    /// <summary>教案里「（1）…（2）…」这种成组对象的原文（模型经常只写前两三个）。</summary>
    public static string InlineGroup(string text)
    {
        var lines = (text ?? "").Split('\n')
            .Where(l => CountTags(l) >= 3)
            .ToList();
        return lines.Count == 0 ? "" : string.Join("\n", lines.Take(6));
    }

    private static readonly Regex TagNo = new(@"[（(]\s*\d{1,2}\s*[）)]", RegexOptions.Compiled);

    /// <summary>一段文字里有几个「（1）（2）…」这样的标号。</summary>
    public static int CountTags(string text) => text is null ? 0 : TagNo.Matches(text).Count;

    /// <summary>取一个以「一、」「二、」或「【…】」开头、标题含关键词的小节（到下一个标题为止）。</summary>
    public static string Section(string text, params string[] keywords)
    {
        var lines = (text ?? "").Split('\n');
        // 先找「一、二、」这类一级标题（如「八、板书设计」），再找「【板书定义】」这类小标题，
        // 否则「板书」会先命中正文里的【板书定义】，取出来的不是板书设计。
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0) continue;
                var isTop = TopHeading.IsMatch(line);
                var isBracket = BracketHeading.IsMatch(line);
                if (pass == 0 ? !isTop : !isBracket) continue;
                // 结构化教案里「【环节1】」也是方括号标题，但它不是小节标题
                if (pass == 1 && PhaseLine.IsMatch(line)) continue;
                if (!keywords.Any(k => line.Contains(k, StringComparison.Ordinal))) continue;

                var headingNum = TopNum(line);
                var sb = new StringBuilder();
                for (var j = i + 1; j < lines.Length; j++)
                {
                    var l = lines[j].Trim();
                    if (l.Length == 0) continue;
                    if (BracketHeading.IsMatch(l) || PhaseLine.IsMatch(l)) break;
                    // 「八、板书设计」下面又从「一、」编号（三栏板书），那是子标题，不是下一个小节
                    if (TopHeading.IsMatch(l) && TopNum(l) > headingNum) break;
                    sb.AppendLine(l);
                }
                if (sb.Length > 0) return sb.ToString().TrimEnd();
            }
        }
        return "";
    }

    private static bool Mentions(string text, params string[] words)
        => words.Any(w => text.Contains(w, StringComparison.Ordinal));

    /// <summary>匹配用的归一化：只留中文、字母、数字，去掉标点与空格。</summary>
    private static string Norm(string s)
        => Regex.Replace(s ?? "", @"[^\u4e00-\u9fffA-Za-z0-9]", "").ToLowerInvariant();

    private static readonly Regex TopNumRx = new(@"^([一二三四五六七八九十]{1,3})\s*、", RegexOptions.Compiled);

    /// <summary>解析「八、」「十一、」这类一级标题的序号，用于判断是否进入下一个小节。</summary>
    private static int TopNum(string line)
    {
        var s = TopNumRx.Match(line ?? "").Groups[1].Value;
        if (s.Length == 0) return 0;
        const string digits = "一二三四五六七八九";
        if (s == "十") return 10;
        if (s.Length == 1) return digits.IndexOf(s) + 1;
        if (s[0] == '十') return 10 + digits.IndexOf(s[1]) + 1;
        if (s[1] == '十')
        {
            var tens = digits.IndexOf(s[0]) + 1;
            return s.Length == 2 ? tens * 10 : tens * 10 + digits.IndexOf(s[2]) + 1;
        }
        return 0;
    }

    private static string Clean(string text)
    {
        var s = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        s = Regex.Replace(s, @"[ \t\u00a0]+", " ");
        s = Regex.Replace(s, @" *\n *", "\n");
        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        return s.Trim();
    }

    /// <summary>超长时切在最后一个换行处，避免半个句子。</summary>
    private static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var at = text.LastIndexOf('\n', Math.Min(max, text.Length - 1));
        if (at < max / 2) at = max;
        return text[..at] + "\n……（教案后面还有内容，已省略）";
    }
}
