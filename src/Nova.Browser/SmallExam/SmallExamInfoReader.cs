using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nova.Browser;

/// <summary>视觉模型从「考试信息区」读出的原始结果。</summary>
public sealed class StudentInfoGuess
{
    [JsonPropertyName("class")] public string ClassName { get; set; } = "";
    [JsonPropertyName("student_no")] public string StudentNo { get; set; } = "";
    [JsonPropertyName("name")] public string StudentName { get; set; } = "";
    [JsonPropertyName("confidence")] public double Confidence { get; set; }
}

/// <summary>
/// 第 1 页「考试信息区」识别：裁图 → 视觉模型 → 与名册匹配 → 回填 / 冲突提示。
/// <para>
/// 识别只做「补全和核对」，不覆盖老师已在手机上选定的学生：卷面与所选不一致时只标「待确认」，
/// 由老师在列表里一键选择正确的考生（<see cref="ReceivedPaper.NeedsStudentConfirm"/>）。
/// </para>
/// </summary>
public static class SmallExamInfoReader
{
    /// <summary>未框选信息区时，回退到页眉上沿 2%~24%（班级/姓名/学号的常见位置）。</summary>
    public static readonly double[] DefaultBox = [0.02, 0.02, 0.98, 0.24];

    /// <summary>本方案第 1 页的考试信息区；未框选时用默认页眉区域。</summary>
    public static double[] InfoBoxOf(SmallExamSession session) =>
        session.Plan.PageAt(1) is { HasInfoBox: true } page ? page.InfoBox : DefaultBox;

    /// <summary>这一页是否需要识别：只有第 1 页，且还没成功识别过（切割失败也读，原图仍能认出是谁）。</summary>
    public static bool ShouldRead(ReceivedPaper paper) =>
        paper.PageNo == 1 && paper.InfoConfidence <= 0;

    /// <summary>
    /// 识别一份答卷的第 1 页考生信息并写回 <paramref name="paper"/>（必要时同步同摞其它页）。
    /// 返回给状态栏/提示用的一句话说明。
    /// </summary>
    public static async Task<string> ReadAsync(
        SmallExamSession session, ReceivedPaper paper, LlmEndpoint? endpoint, string visionModel,
        CancellationToken ct)
    {
        var jpeg = CropJpeg(session, paper);
        if (jpeg.Length == 0)
        {
            paper.InfoConfidence = 0;
            paper.InfoNote = "找不到第 1 页图片，无法识别考生信息";
            return paper.InfoNote;
        }

        var b64 = Convert.ToBase64String(jpeg);
        var prompt = BuildPrompt(session);
        // 本地 Qwen 一类思考模型：加 /no_think 软开关，少花几百 token 在“思考”上（云端模型不受影响）。
        if (IsThinkingLocalModel(endpoint, visionModel)) prompt += "\n/no_think";

        // 识别只是一段短 JSON，但思考型模型会把预算花在 reasoning_content 上：
        // 给它留足 2 万 token；仍为空（极少数会陷入长思考）就再加一档重试。
        var (text, err) = await LlmClient.ChatWithImageAsync(
            prompt, "image/jpeg", b64, visionModel, ct, endpoint, maxTokens: 20000).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            SmallExamServer.LogUi($"[识别] 首次无结果（{err}），加大预算重试一次");
            (text, err) = await LlmClient.ChatWithImageAsync(
                prompt + "\n不要输出思考过程，直接给出 JSON。", "image/jpeg", b64, visionModel, ct, endpoint,
                maxTokens: 24000).ConfigureAwait(false);
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            paper.InfoConfidence = 0;
            paper.InfoNote = "识别失败：" + (err.Length > 0 ? err : "模型无返回");
            return paper.InfoNote;
        }

        var guess = Parse(text);
        if (guess is null)
        {
            paper.InfoConfidence = 0;
            paper.InfoNote = "识别结果无法解析";
            return paper.InfoNote;
        }
        return Apply(session, paper, guess);
    }

    /// <summary>把识别结果与名册比对后写回；返回一句话说明。</summary>
    public static string Apply(SmallExamSession session, ReceivedPaper paper, StudentInfoGuess guess)
    {
        var clsName = Clean(guess.ClassName);
        var no = DigitsOnly(guess.StudentNo);
        var name = CleanName(guess.StudentName);
        // 模型经常不返回 confidence：有值才用它，没有则按“中等可信”处理。
        // 不能把 0 当成真实置信度——否则会被判成“没识别过”，每次重切都再调一次模型。
        var given = Math.Clamp(guess.Confidence, 0, 1);
        var conf = given > 0 ? given : 0.8;

        if (name.Length == 0 && no.Length == 0)
        {
            Set(paper, 0, "信息区未识别出学号/姓名，请手动确认");
            return paper.InfoNote;
        }

        var candidates = Candidates(session, clsName);
        var match = MatchOne(candidates, no, name);
        // 班级可能被看错：收窄后没找到，再到全名册里按姓名/学号找一遍
        if (match is null && clsName.Length > 0)
            match = MatchOne(AllCandidates(session), no, name);
        var shown = Join(clsName, no, name);

        if (match is null)
        {
            // 名册里找不到：仍然按卷面回填（老师拍完就能在列表里看到是谁）
            var placeholders = Siblings(session, paper);
            var note = candidates.Count == 0
                ? $"卷面识别：{shown}（本场未设名册，未核对）"
                : $"名册中未找到「{shown}」，请确认";

            if (IsPlaceholder(paper.StudentName))
            {
                foreach (var p in placeholders)
                {
                    if (p.StudentName.Length == 0 || IsPlaceholder(p.StudentName))
                    {
                        p.StudentName = name;
                        p.StudentNo = no;
                        if (p.ClassName.Length == 0) p.ClassName = clsName;
                    }
                }
                note += "；已按卷面填入";
            }
            else if (!MatchesPaper(paper, no, name))
            {
                note = $"卷面识别为「{shown}」，与所选「{Who(paper)}」冲突";
                conf = Math.Min(conf, 0.5);
            }

            if (given > 0 && given < 0.75) note += $"（置信度 {given:0%}）";
            Set(paper, conf, note);
            return note;
        }

        var m = match.Value;
        var st = m.Candidate.Student;
        var targetName = st.Name.Length > 0 ? st.Name : name;
        var targetNo = st.No.Length > 0 ? st.No : no;
        var targetCls = m.Candidate.ClassName;
        // 模糊认名（手写常错一个字）只给 0.6~0.74：仍按名册回填，但会让这一行标「待确认」，
        // 避免把卷子悄悄判给同班同音/近名的另一名学生。
        var score = m.Weak ? m.Confidence : Math.Max(conf, m.Confidence);
        var sb = new StringBuilder();

        if (IsPlaceholder(paper.StudentName))
        {
            foreach (var p in Siblings(session, paper))
            {
                if (p.StudentName.Length == 0 || IsPlaceholder(p.StudentName))
                {
                    p.StudentName = targetName;
                    p.StudentNo = targetNo;
                    if (p.ClassName.Length == 0)
                    {
                        p.ClassId = m.Candidate.ClassId;
                        p.ClassName = targetCls;
                    }
                }
            }
            sb.Append($"已按卷面填为「{Join(targetCls, targetNo, targetName)}」");
        }
        else if (paper.StudentName == targetName && SameNo(paper.StudentNo, targetNo))
        {
            sb.Append("卷面与所选一致");
        }
        else if (paper.StudentName == targetName)
        {
            // 姓名一致、学号有出入（常见：卷面写校级学号）→ 只提示，不降置信度、也不标待确认
            if (paper.StudentNo.Length > 0)
                sb.Append($"卷面学号 {targetNo} 与所选 {paper.StudentNo} 不同，已按所选");
            else if (targetNo.Length > 0)
            {
                paper.StudentNo = targetNo;
                sb.Append($"已按名册补齐学号 {targetNo}");
            }
            else sb.Append("卷面与所选一致");
        }
        else
        {
            sb.Append($"卷面识别为「{Join(targetCls, targetNo, targetName)}」，与所选「{Who(paper)}」冲突");
            score = 0.5;
        }

        if (given > 0 && given < 0.75) sb.Append($"（置信度 {given:0%}）");
        Set(paper, score, sb.ToString());
        return paper.InfoNote;
    }

    /// <summary>
    /// 考试信息区的预览图（老师选人时对照手写内容）。优先用校正后的整页图，退回原图。
    /// </summary>
    public static BitmapSource? LoadInfoCrop(SmallExamSession session, ReceivedPaper paper, int maxWidth = 900)
    {
        var path = ResolveImagePath(session, paper);
        if (path.Length == 0) return null;
        // 解码时就限制宽度，避免大图占内存；页眉只占高度一小段，仍足够看清手写
        var img = SmallExamImage.LoadOriented(path, decodeWidth: Math.Max(maxWidth * 2, 1600));
        if (img is null) return null;

        var box = InfoBoxOf(session);
        var x = Clamp((int)Math.Round(box[0] * img.PixelWidth), 0, Math.Max(0, img.PixelWidth - 1));
        var y = Clamp((int)Math.Round(box[1] * img.PixelHeight), 0, Math.Max(0, img.PixelHeight - 1));
        var w = Clamp((int)Math.Round((box[2] - box[0]) * img.PixelWidth), 1, img.PixelWidth - x);
        var h = Clamp((int)Math.Round((box[3] - box[1]) * img.PixelHeight), 1, img.PixelHeight - y);
        try
        {
            var crop = new CroppedBitmap(img, new Int32Rect(x, y, w, h));
            if (w > maxWidth)
            {
                var scale = maxWidth / (double)w;
                var small = new TransformedBitmap(crop, new ScaleTransform(scale, scale));
                small.Freeze();
                return small;
            }
            crop.Freeze();
            return crop;
        }
        catch
        {
            return null;
        }
    }

    // ==================== 图片 ====================

    private static byte[] CropJpeg(SmallExamSession session, ReceivedPaper paper)
    {
        var path = ResolveImagePath(session, paper);
        if (path.Length == 0) return [];
        var img = SmallExamImage.LoadOriented(path, decodeWidth: 2400);
        if (img is null) return [];

        var box = InfoBoxOf(session);
        var x = Clamp((int)Math.Round(box[0] * img.PixelWidth), 0, Math.Max(0, img.PixelWidth - 1));
        var y = Clamp((int)Math.Round(box[1] * img.PixelHeight), 0, Math.Max(0, img.PixelHeight - 1));
        var w = Clamp((int)Math.Round((box[2] - box[0]) * img.PixelWidth), 1, img.PixelWidth - x);
        var h = Clamp((int)Math.Round((box[3] - box[1]) * img.PixelHeight), 1, img.PixelHeight - y);
        try
        {
            var crop = new CroppedBitmap(img, new Int32Rect(x, y, w, h));
            var enc = new JpegBitmapEncoder { QualityLevel = 92 };
            enc.Frames.Add(BitmapFrame.Create(crop));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static string ResolveImagePath(SmallExamSession session, ReceivedPaper paper)
    {
        var aligned = SmallExamStore.AlignedPath(session.Id, paper.Seq);
        if (File.Exists(aligned)) return aligned;
        if (paper.ImageFile.Length == 0) return "";
        var abs = SmallExamStore.ToAbsolute(session.Id, paper.ImageFile);
        return File.Exists(abs) ? abs : "";
    }

    // ==================== 提示词与解析 ====================

    private static string BuildPrompt(SmallExamSession session)
    {
        var roster = new StringBuilder();
        var count = 0;
        foreach (var cls in session.Classes.Where(c => c.Students.Count > 0))
        {
            foreach (var s in cls.Students)
            {
                if (count++ >= 200) break;
                roster.Append(cls.Name.Length > 0 ? cls.Name : "（未分班）")
                      .Append('｜').Append(s.No).Append('｜').Append(s.Name).Append('\n');
            }
            if (count >= 200) break;
        }

        return """
你是试卷考生信息识别器。图片是从试卷第 1 页顶部裁出的「考试信息区」，里面有手写的班级、学号、姓名。
请只输出一个 JSON 对象，不要解释、不要 Markdown：
{"class":"…","student_no":"…","name":"…","confidence":0.0}

规则：
- class：班级，照抄卷面（如「七(3)班」「2605」）；看不清留空。
- student_no：只保留数字；看不清留空。
- name：中文姓名；看不清或不确定的字不要猜，留空。
- confidence：0~1，表示对姓名/学号的整体把握。
""" + (roster.Length > 0
            ? "\n候选名册（班级｜学号｜姓名），优先从名册中选择；卷面明显不在名册里时按卷面原样输出：\n" + roster
            : "\n本场未设名册，请直接按卷面输出。\n");
    }

    private static StudentInfoGuess? Parse(string text)
    {
        try
        {
            var s = text.Trim();
            var i = s.IndexOf('{');
            var j = s.LastIndexOf('}');
            if (i < 0 || j <= i) return null;
            s = s[i..(j + 1)];
            var dto = JsonSerializer.Deserialize<StudentInfoGuess>(s);
            if (dto is null) return null;
            // 有些模型会把 confidence 输出成字符串
            if (dto.Confidence <= 0 && s.Contains("\"confidence\"", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(s);
                if (doc.RootElement.TryGetProperty("confidence", out var c) &&
                    c.ValueKind == JsonValueKind.String &&
                    double.TryParse(c.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    dto.Confidence = v;
            }
            return dto;
        }
        catch
        {
            return null;
        }
    }

    // ==================== 名册匹配 ====================

    private readonly record struct Candidate(string ClassId, string ClassName, RosterStudent Student);

    private static List<Candidate> AllCandidates(SmallExamSession session)
    {
        var all = new List<Candidate>();
        foreach (var c in session.Classes.Where(c => c.Students.Count > 0))
            foreach (var s in c.Students)
                all.Add(new Candidate(c.ClassId, c.Name, s));
        return all;
    }

    private static List<Candidate> Candidates(SmallExamSession session, string clsName)
    {
        var all = AllCandidates(session);
        if (clsName.Length == 0) return all;
        var narrowed = all.Where(c => ClassLike(c.ClassName, clsName)).ToList();
        // 卷面班级对不上时不做收窄，靠姓名/学号在全部名册里找
        return narrowed.Count > 0 ? narrowed : all;
    }

    /// <summary>候选 + 这一匹配有多可信（<see cref="Weak"/> = 只靠字形相近，界面要标「待确认」）。</summary>
    private readonly record struct Match(Candidate Candidate, double Confidence, bool Weak = false);

    /// <summary>
    /// 在候选名册里找这个人。姓名的优先级高于学号（手写学号常写错/写校级学号）；
    /// 但「同名多人且学号对不上」「学号明确指向另一个名字」时不猜，交给老师确认。
    /// </summary>
    private static Match? MatchOne(List<Candidate> candidates, string no, string name)
    {
        if (name.Length > 0)
        {
            var exact = candidates.Where(c => c.Student.Name == name).ToList();
            if (exact.Count == 1) return new Match(exact[0], 0.95);
            if (exact.Count > 1)
            {
                // 同名多人：只有学号能唯一确定时才用，否则宁可返回“没找到”让老师选。
                var byNo = exact.FirstOrDefault(c => SameNo(c.Student.No, no));
                return byNo.Student is not null ? new Match(byNo, 0.92) : null;
            }

            // 手写偶尔错一个字：按字符重合度找最接近的（3 字错 1 字 = 0.67，仍能对上）
            Candidate? best = null;
            var bestSim = 0.0;
            foreach (var c in candidates)
            {
                var sim = Similarity(c.Student.Name, name);
                if (sim > bestSim) { bestSim = sim; best = c; }
            }
            if (best is { } b && bestSim >= 0.6)
            {
                // 卷面学号明确指向另一个名字：这是冲突，不能按“长得像”硬猜。
                if (no.Length > 0)
                {
                    var byNo = candidates.Where(c => SameNo(c.Student.No, no)).ToList();
                    if (byNo.Count == 1 && Similarity(byNo[0].Student.Name, name) < 0.6) return null;
                }
                // 模糊匹配给低分（<0.75），界面会标「待确认」，老师扫一眼即可。
                return new Match(b, Math.Clamp(0.55 + bestSim * 0.2, 0, 0.74), Weak: true);
            }
        }

        if (no.Length > 0)
        {
            var byNo = candidates.Where(c => SameNo(c.Student.No, no)).ToList();
            if (byNo.Count == 1) return new Match(byNo[0], 0.9);
        }
        return null;
    }

    /// <summary>
    /// 第 2 页起上传得比第 1 页识别更晚时，从同一摞里已认出身份的页补齐，
    /// 避免「按图片」视图/批改图里这一页一直显示“考生N”。返回是否有改动。
    /// </summary>
    public static bool InheritFromStack(SmallExamSession session, ReceivedPaper paper)
    {
        if (!IsPlaceholder(paper.StudentName)) return false;

        List<ReceivedPaper> snapshot;
        lock (session.Papers) snapshot = session.Papers.ToList();
        var named = snapshot.FirstOrDefault(p =>
            !ReferenceEquals(p, paper) &&
            p.StudentName.Length > 0 && !IsPlaceholder(p.StudentName) &&
            (paper.StackId.Length > 0
                ? string.Equals(p.StackId, paper.StackId, StringComparison.Ordinal)
                : SmallExamStudentRow.KeyOf(session, p) == SmallExamStudentRow.KeyOf(session, paper)));
        if (named is null) return false;

        paper.StudentName = named.StudentName;
        paper.StudentNo = named.StudentNo;
        if (paper.ClassName.Length == 0)
        {
            paper.ClassName = named.ClassName;
            paper.ClassId = named.ClassId;
        }
        return true;
    }

    /// <summary>同一摞（或老数据同一身份）的所有页，用于把识别结果连带填到其它页。</summary>
    private static List<ReceivedPaper> Siblings(SmallExamSession session, ReceivedPaper paper)
    {
        // 识别要跑几秒，期间手机可能还在上传（会往 Papers 里加行）→ 先拷一份再筛
        List<ReceivedPaper> snapshot;
        lock (session.Papers) snapshot = session.Papers.ToList();

        var key = SmallExamStudentRow.KeyOf(session, paper);
        return snapshot
            .Where(p => p.StackId.Length > 0 && paper.StackId.Length > 0
                ? p.StackId == paper.StackId
                : SmallExamStudentRow.KeyOf(session, p) == key)
            .ToList();
    }

    private static bool MatchesPaper(ReceivedPaper p, string no, string name) =>
        (name.Length > 0 && p.StudentName == name) ||
        (no.Length > 0 && SameNo(p.StudentNo, no));

    private static bool SameNo(string a, string b)
    {
        a = DigitsOnly(a);
        b = DigitsOnly(b);
        if (a.Length == 0 || b.Length == 0) return a.Length == b.Length;
        if (a == b) return true;
        return int.TryParse(a, out var x) && int.TryParse(b, out var y) && x == y;
    }

    private static bool ClassLike(string roster, string written)
    {
        if (roster.Length == 0) return false;
        var a = NormalizeClass(roster);
        var b = NormalizeClass(written);
        return a.Length > 0 && b.Length > 0 && (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal));
    }

    private static string NormalizeClass(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch)) continue;
            sb.Append(ch switch { '（' => '(', '）' => ')', '－' => '-', '—' => '-', _ => ch });
        }
        return sb.ToString();
    }

    private static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        // 最长公共子序列 / 平均长度
        var dp = new int[a.Length + 1, b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                dp[i, j] = a[i - 1] == b[j - 1]
                    ? dp[i - 1, j - 1] + 1
                    : Math.Max(dp[i - 1, j], dp[i, j - 1]);
        return 2.0 * dp[a.Length, b.Length] / (a.Length + b.Length);
    }

    // ==================== 小工具 ====================

    /// <summary>
    /// 是否是“会先思考”的本地模型（Qwen 等）：给提示词加 /no_think 能少花几百 token 在思考上。
    /// 云端模型保持原提示词，避免把软开关当正文。
    /// </summary>
    private static bool IsThinkingLocalModel(LlmEndpoint? endpoint, string model)
    {
        var baseUrl = (endpoint?.BaseUrl ?? AppSettings.LlmBaseUrl).Trim().ToLowerInvariant();
        var local = baseUrl.Contains("127.0.0.1") || baseUrl.Contains("localhost") || baseUrl.Contains("0.0.0.0");
        var name = model.Length > 0 ? model : AppSettings.LlmModel;
        return local || name.Contains("qwen", StringComparison.OrdinalIgnoreCase);
    }

    private static void Set(ReceivedPaper p, double confidence, string note)
    {
        p.InfoConfidence = Math.Round(Math.Clamp(confidence, 0, 1), 2);
        p.InfoNote = note.Trim();
    }

    private static bool IsPlaceholder(string name) =>
        name.Length == 0 || name.StartsWith("考生", StringComparison.Ordinal);

    private static string Who(ReceivedPaper p) =>
        p.StudentName.Length > 0 ? p.StudentName : (p.StudentNo.Length > 0 ? "学号 " + p.StudentNo : "未署名");

    private static string Join(string cls, string no, string name)
    {
        var parts = new[] { cls, no.Length > 0 ? "学号 " + no : "", name }
            .Where(x => x.Length > 0);
        return string.Join(" ", parts);
    }

    private static string Clean(string? s) => (s ?? "").Trim();

    private static string CleanName(string? s) =>
        new((s ?? "").Where(ch => !char.IsWhiteSpace(ch)).ToArray());

    private static string DigitsOnly(string? s) =>
        new((s ?? "").Where(char.IsDigit).ToArray());

    private static int Clamp(int v, int min, int max) => Math.Max(min, Math.Min(max, v));
}
