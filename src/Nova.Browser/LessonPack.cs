using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nova.Browser;

/// <summary>
/// 备课包：把同一个课题的「教案 / 整堂课件 / 练习单」绑在一起。
/// <para>
/// 三份资料的 sidecar 都写 <c>pack_id / pack_role / pack_title</c>，备课包本身再落一份
/// <c>文档\Nova讲题课件\.nova\lessonpacks\&lt;id&gt;.json</c> 清单（会随云端同步）。
/// 这样既能在同一台电脑上汇总，也能在换电脑 / 手机端认出「这是同一课」。
/// </para>
/// <para>
/// 没有手工建包也能用：单独生成教案 / 整课 / 练习时，会按「年级 + 学科 + 章节 + 课题」
/// 自动算出同一个 id，后续在备课包里就能看到并互相跳转。
/// </para>
/// </summary>
public sealed class LessonPack
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Grade { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Term { get; set; } = "";
    public string Textbook { get; set; } = "";
    public string ChapterId { get; set; } = "";
    public string ChapterName { get; set; } = "";

    public string PlanPath { get; set; } = "";
    public string WholePath { get; set; } = "";
    public string SheetPath { get; set; } = "";
    public string ReviewPath { get; set; } = "";

    public DateTime PlanAt { get; set; }
    public DateTime WholeAt { get; set; }
    public DateTime SheetAt { get; set; }
    public DateTime ReviewAt { get; set; }

    /// <summary>最近一次课堂讲评的学情：份数 / 有错比例 / 主要错误类型 / 涉及知识点。</summary>
    public int ReviewCount { get; set; }
    public double ReviewErrorRate { get; set; }
    public List<string> ReviewTopErrors { get; set; } = [];
    public List<string> ReviewKnowledge { get; set; } = [];

    public bool HasPlan => PlanPath.Length > 0;
    public bool HasWhole => WholePath.Length > 0;
    public bool HasSheet => SheetPath.Length > 0;
    public bool HasReview => ReviewPath.Length > 0;

    public DateTime UpdatedAt => new[] { PlanAt, WholeAt, SheetAt, ReviewAt }.Max();

    /// <summary>备课包页面上的一行学情（没有讲评时为空）。</summary>
    public string ReviewSummaryText
    {
        get
        {
            if (!HasReview || ReviewCount <= 0) return "";
            var text = $"最近讲评：{ReviewCount} 份";
            var wrong = (int)Math.Round(ReviewErrorRate * ReviewCount);
            if (wrong > 0) text += $" · {wrong} 份有错";
            if (ReviewTopErrors.Count > 0) text += " · 主要错误：" + string.Join("、", ReviewTopErrors.Take(2));
            return text;
        }
    }

    /// <summary>左侧列表的一行：课题 + 三份资料的完成情况。</summary>
    public string StatusText
    {
        get
        {
            var marks = new List<string>();
            marks.Add(HasPlan ? "教案 ✓" : "教案 —");
            marks.Add(HasWhole ? "整课 ✓" : "整课 —");
            marks.Add(HasSheet ? "练习 ✓" : "练习 —");
            if (HasReview) marks.Add("讲评 ✓");
            return string.Join(" · ", marks);
        }
    }

    public string MetaText
    {
        get
        {
            var bits = new[] { Grade, Subject, ChapterName }.Where(x => x.Length > 0).ToList();
            return bits.Count > 0 ? string.Join(" · ", bits) : "未归类";
        }
    }

    /// <summary>教案比整课 / 练习新时提示重新生成，避免三份内容各讲一套。</summary>
    public bool WholeOutdated => HasPlan && HasWhole && PlanAt > WholeAt.AddMinutes(2);
    public bool SheetOutdated => HasPlan && HasSheet && PlanAt > SheetAt.AddMinutes(2);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // ==================== 创建 / 查找 ====================

    public static LessonPack FromContext(string title, CoursewareTags tags)
    {
        var t = (title ?? "").Trim();
        return new LessonPack
        {
            Id = MakeId(tags.Grade, tags.Subject, tags.ChapterId, t),
            Title = t,
            Grade = tags.Grade,
            Subject = tags.Subject,
            Term = tags.Term,
            Textbook = tags.Textbook,
            ChapterId = tags.ChapterId,
            ChapterName = tags.ChapterName,
        };
    }

    /// <summary>稳定的包 id：年级 + 学科 + 章节 + 课题（去掉空格与标点后哈希），同一课反复生成仍指向同一包。</summary>
    public static string MakeId(string grade, string subject, string chapterId, string title)
    {
        var raw = string.Join("|", grade ?? "", subject ?? "", chapterId ?? "", Normalize(title));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return "p" + Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private static string Normalize(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var keep = new StringBuilder(s.Length);
        foreach (var c in s.Trim())
        {
            if (char.IsWhiteSpace(c)) continue;
            if (":：,，.。、;；·—-_/\\()（）[]【】<>《》“”\"'".IndexOf(c) >= 0) continue;
            keep.Append(char.ToLowerInvariant(c));
        }
        return keep.ToString();
    }

    /// <summary>扫描清单与 sidecar，汇总所有已有关联的备课包（按最近更新排序）。</summary>
    public static List<LessonPack> ListAll()
    {
        var byId = new Dictionary<string, LessonPack>(StringComparer.Ordinal);
        var root = AppSettings.GetLessonFolder();

        // 1) 显式清单（可能是先建包、还没生成任何资料）
        var manifestDir = Path.Combine(root, ".nova", "lessonpacks");
        if (Directory.Exists(manifestDir))
        {
            foreach (var file in SafeFiles(manifestDir, "*.json"))
            {
                var node = ReadObject(file);
                if (node is null) continue;
                var id = Str(node, "id");
                if (id.Length == 0) continue;
                var pack = Get(byId, id);
                pack.Title = Str(node, "title");
                pack.Grade = Str(node, "grade");
                pack.Subject = Str(node, "subject");
                pack.Term = Str(node, "term");
                pack.Textbook = Str(node, "textbook");
                pack.ChapterId = Str(node, "chapter");
                pack.ChapterName = Str(node, "chapter_name");
            }
        }

        // 2) 各资料的 sidecar
        foreach (var file in SafeFiles(root, "*.json", recursive: true))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (rel.StartsWith(".nova/", StringComparison.OrdinalIgnoreCase)) continue;
            if (rel.StartsWith(".trash/", StringComparison.OrdinalIgnoreCase)
                || rel.Contains("/.trash/", StringComparison.OrdinalIgnoreCase)) continue;
            var html = Path.ChangeExtension(file, ".html");
            if (!File.Exists(html)) continue;
            var node = ReadObject(file);
            if (node is null) continue;
            var id = Str(node, "pack_id");
            var role = Str(node, "pack_role");
            if (role.Length == 0) role = RoleOf(html);
            if (role.Length == 0) continue;
            if (id.Length == 0 && role is "plan" or "sheet")
            {
                // 早期导入 / 手工放进文件夹的教案没有 pack_id：按 sidecar 的年级学科章节与标题补一个，
                // 否则「同课教案」「备课包」里都看不到它——有教案也等于没教案。
                var t = Str(node, "title");
                if (t.Length == 0) continue;
                id = MakeId(Str(node, "grade"), Str(node, "subject"), Str(node, "chapter"), t);
            }
            if (id.Length == 0) continue;

            var pack = Get(byId, id);
            if (pack.Title.Length == 0) pack.Title = Str(node, "pack_title");
            if (pack.Title.Length == 0) pack.Title = Str(node, "title");
            if (pack.Grade.Length == 0) pack.Grade = Str(node, "grade");
            if (pack.Subject.Length == 0) pack.Subject = Str(node, "subject");
            if (pack.ChapterId.Length == 0) pack.ChapterId = Str(node, "chapter");
            if (pack.ChapterName.Length == 0) pack.ChapterName = Str(node, "chapter_name");

            var at = TimeOf(node, file);
            switch (role)
            {
                case "plan" when at >= pack.PlanAt:
                    pack.PlanPath = html; pack.PlanAt = at; break;
                case "whole" when at >= pack.WholeAt:
                    pack.WholePath = html; pack.WholeAt = at; break;
                case "sheet" when at >= pack.SheetAt:
                    pack.SheetPath = html; pack.SheetAt = at; break;
                case "review" when at >= pack.ReviewAt:
                    pack.ReviewPath = html; pack.ReviewAt = at;
                    ReadReviewStats(pack, node);
                    break;
            }
        }

        return byId.Values
            .Where(p => p.HasPlan || p.HasWhole || p.HasSheet || p.HasReview || p.Title.Length > 0)
            .OrderByDescending(p => p.UpdatedAt)
            .ToList();
    }

    public static LessonPack? Find(string id)
        => id.Length == 0 ? null : ListAll().FirstOrDefault(p => p.Id == id);

    /// <summary>
    /// 按课题找同课教案：先精确匹配包 id，再退回「去掉课时号 / 修改版 / 括号注释后包含关系」。
    /// 整堂课件与练习单都靠它自动接上已经有教案的那一课，老师不用手工建包。
    /// </summary>
    public static LessonPack? FindPlan(string grade, string subject, string topic, string chapterId)
    {
        var plans = ListAll().Where(p => p.HasPlan).ToList();
        if (plans.Count == 0) return null;

        var exact = plans.FirstOrDefault(p => p.Id == MakeId(grade, subject, chapterId, topic));
        if (exact is not null) return exact;

        var key = NormalizeForMatch(topic);
        if (key.Length < 2) return null;
        var best = plans
            .Where(p => (grade.Length == 0 || p.Grade.Length == 0 || p.Grade == grade)
                        && (subject.Length == 0 || p.Subject.Length == 0 || p.Subject == subject))
            .Select(p => (Pack: p, Key: NormalizeForMatch(p.Title)))
            .Select(t => (t.Pack, Score: Similarity(t.Key, key)))
            .Where(t => t.Score >= 0.6)
            .OrderByDescending(t => t.Score)
            .ThenByDescending(t => t.Pack.PlanAt)
            .FirstOrDefault();
        return best.Pack;
    }

    /// <summary>匹配用的归一化：先去掉括号注释、「第 N 课时」「修改版」等修饰，再去空格与标点。</summary>
    public static string NormalizeForMatch(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var t = Regex.Replace(s, @"[（(][^）)]*[）)]", " ");
        t = Regex.Replace(t, @"\s*第\s*\d+\s*课时", " ");
        t = Regex.Replace(t, @"(修改版|修订版|定稿|终稿)", " ");
        // 文件名常见后缀：「5.1.1从算式到方程 教学设计.docx」要和课题「从算式到方程」对得上
        t = Regex.Replace(t, @"(教学设计|教学方案|教学案例|导学案|导学稿|备课稿|学案|教案)", " ");
        return Normalize(t);
    }

    /// <summary>
    /// Word 的 dc:title / 首行常常是书名（「人教版（2024）七年级数学上册」），不是课题，
    /// 课件库列表和整课生成的教案匹配都认不出是哪一课。
    /// 文件名里带章节号（5.1.1……）而标题里没有时，以文件名为准。
    /// </summary>
    public static string PreferLessonTitle(string title, string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path ?? "").Trim();
        return stem.Length > 0 && HasSectionCode(stem) && !HasSectionCode(title ?? "") ? stem : (title ?? "");
    }

    private static bool HasSectionCode(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (var i = 0; i + 2 < s.Length; i++)
            if (char.IsAsciiDigit(s[i]) && s[i + 1] == '.' && char.IsAsciiDigit(s[i + 2])) return true;
        return false;
    }

    /// <summary>0–1 相似度：完全相同为 1；一方包含另一方时按长度比给分；否则 0。</summary>
    private static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        var (shortKey, longKey) = a.Length <= b.Length ? (a, b) : (b, a);
        if (shortKey.Length < 2 || !longKey.Contains(shortKey, StringComparison.Ordinal)) return 0;
        return (double)shortKey.Length / longKey.Length;
    }

    /// <summary>讲评按教学上下文找包：先同章节，再同年级同学科，取最近更新的一份。</summary>
    public static LessonPack? FindForContext(string grade, string subject, string chapterId)
    {
        var all = ListAll();
        if (all.Count == 0) return null;
        bool Match(LessonPack p)
            => (grade.Length == 0 || p.Grade.Length == 0 || p.Grade == grade)
               && (subject.Length == 0 || p.Subject.Length == 0 || p.Subject == subject);
        var sameChapter = chapterId.Length == 0 ? null : all
            .Where(p => p.ChapterId == chapterId && Match(p))
            .OrderByDescending(p => p.HasPlan || p.HasWhole || p.HasSheet)
            .ThenByDescending(p => p.UpdatedAt)
            .FirstOrDefault();
        return sameChapter ?? all.Where(Match)
            .OrderByDescending(p => p.HasPlan || p.HasWhole || p.HasSheet)
            .ThenByDescending(p => p.UpdatedAt)
            .FirstOrDefault();
    }

    /// <summary>从讲评 sidecar 里读学情摘要（份数 / 有错比例 / 错误类型 / 知识点）。</summary>
    private static void ReadReviewStats(LessonPack pack, JsonObject node)
    {
        if (!TryGet(node, "review", out var v) || v is not JsonObject r) return;
        pack.ReviewCount = IntOf(r, "count");
        pack.ReviewErrorRate = DoubleOf(r, "errorRate");
        if (TryGet(r, "topErrors", out var te) && te is JsonArray ta)
            pack.ReviewTopErrors = ta.OfType<JsonNode>()
                .Select(x => x?.GetValue<string>() ?? "")
                .Where(x => x.Length > 0).Take(5).ToList();
        if (TryGet(r, "knowledge", out var kn) && kn is JsonArray ka)
            pack.ReviewKnowledge = ka.OfType<JsonNode>()
                .Select(x => x?.GetValue<string>() ?? "")
                .Where(x => x.Length > 0).Take(8).ToList();
    }

    private static int IntOf(JsonObject obj, string key)
    {
        if (!TryGet(obj, key, out var v) || v is not JsonValue jv) return 0;
        return jv.TryGetValue<int>(out var n) ? n : 0;
    }

    private static double DoubleOf(JsonObject obj, string key)
    {
        if (!TryGet(obj, key, out var v) || v is not JsonValue jv) return 0;
        return jv.TryGetValue<double>(out var d) ? d : 0;
    }

    /// <summary>把包清单写一份到 .nova/lessonpacks（随后会随云端同步），先建包也不会丢。</summary>
    public static void SaveManifest(LessonPack pack)
    {
        if (pack.Id.Length == 0) return;
        try
        {
            var dir = Path.Combine(AppSettings.GetLessonFolder(), ".nova", "lessonpacks");
            Directory.CreateDirectory(dir);
            var now = DateTime.Now.ToString("o");
            var node = new JsonObject
            {
                ["id"] = pack.Id,
                ["title"] = pack.Title,
                ["grade"] = pack.Grade,
                ["subject"] = pack.Subject,
                ["term"] = pack.Term,
                ["textbook"] = pack.Textbook,
                ["chapter"] = pack.ChapterId,
                ["chapter_name"] = pack.ChapterName,
                ["updatedAt"] = now,
            };
            File.WriteAllText(Path.Combine(dir, pack.Id + ".json"), node.ToJsonString(JsonOpts),
                new UTF8Encoding(false));
        }
        catch { /* 清单失败不影响资料本身 */ }
    }

    /// <summary>
    /// 按当前上下文拿一个备课包（没有就建一个并落清单）：导入教案时用，
    /// 这样整课 / 练习 / 讲评都能按课题找到这份教案。
    /// </summary>
    public static LessonPack Ensure(string title, string grade, string subject, string term, string textbook,
        string chapterId, string chapterName)
    {
        var id = MakeId(grade, subject, chapterId, title);
        var pack = Find(id) ?? new LessonPack { Id = id };
        if (pack.Title.Length == 0) pack.Title = title;
        if (pack.Grade.Length == 0) pack.Grade = grade;
        if (pack.Subject.Length == 0) pack.Subject = subject;
        if (pack.Term.Length == 0) pack.Term = term;
        if (pack.Textbook.Length == 0) pack.Textbook = textbook;
        if (pack.ChapterId.Length == 0) pack.ChapterId = chapterId;
        if (pack.ChapterName.Length == 0) pack.ChapterName = chapterName;
        SaveManifest(pack);
        return pack;
    }

    /// <summary>把已有资料挂到某个备课包：只改 sidecar，不动 HTML。</summary>
    public static (bool Ok, string Error, string Role) Attach(string htmlPath, LessonPack pack)
    {
        if (!File.Exists(htmlPath)) return (false, "文件不存在", "");
        var role = RoleOf(htmlPath);
        if (role.Length == 0) return (false, "认不出这是教案、整课还是练习单（看 sidecar 或所在文件夹）", "");
        try
        {
            var side = SidecarPath(htmlPath);
            JsonObject obj = new();
            if (File.Exists(side))
            {
                try { obj = JsonNode.Parse(File.ReadAllText(side)) as JsonObject ?? new JsonObject(); }
                catch { obj = new JsonObject(); }
            }
            obj["pack_id"] = pack.Id;
            obj["pack_role"] = role;
            obj["pack_title"] = pack.Title;
            File.WriteAllText(side, obj.ToJsonString(JsonOpts), new UTF8Encoding(false));
            SaveManifest(pack);
            CoursewareStore.Forget(htmlPath);
            return (true, "", role);
        }
        catch (Exception ex)
        {
            return (false, ex.GetBaseException().Message, "");
        }
    }

    // ==================== 生成时喂给模型的摘要 ====================

    /// <summary>教案摘要：目标 / 重难点 / 环节（含分钟）/ 板书 / 作业，给整课与练习生成当硬约束。</summary>
    public static string PlanBrief(string packId)
    {
        var pack = Find(packId);
        if (pack is null || !pack.HasPlan) return "";
        var root = ReadObject(SidecarPath(pack.PlanPath));
        if (root is null || !TryGet(root, "plan", out var pv) || pv is not JsonObject plan)
        {
            // 导入的 Word / PDF 教案没有结构化字段：退回原文摘要，
            // 至少让整课 / 练习生成能认出"这一课已经有教案"，而不是当成没教案。
            var fallback = PlanFullText(packId, 2000);
            return fallback.Length == 0 ? "" : "（教案原文摘要）\n" + fallback;
        }

        var sb = new StringBuilder();
        AppendArray(sb, "教学目标", plan, "objectives", 6, 100);
        AppendArray(sb, "教学重点", plan, "keyPoints", 4, 100);
        AppendArray(sb, "教学难点", plan, "difficulties", 4, 100);
        if (TryGet(plan, "process", out var pnv) && pnv is JsonArray process && process.Count > 0)
        {
            sb.AppendLine("教学环节（名称与分钟数必须沿用）：");
            var n = 0;
            foreach (var x in process)
            {
                if (x is not JsonObject o || n >= 8) break;
                var line = $"- {Str(o, "phase")}（{AnyStr(o, "minutes")} 分钟）";
                var teacher = Str(o, "teacher");
                if (teacher.Length > 0) line += "：教师 " + Cut(teacher, 120);
                sb.AppendLine(line);
                n++;
            }
        }
        var board = Str(plan, "board");
        if (board.Length > 0) sb.AppendLine("板书设计：" + Cut(board.Replace("\r", "").Replace("\n", " / "), 600));
        AppendArray(sb, "教案作业", plan, "homework", 6, 100);
        return sb.Length > 0 ? sb.ToString().TrimEnd() : "";
    }

    /// <summary>
    /// 教案原文（整篇）：Nova 生成的教案按字段拼成文字，导入的 Word / PDF 教案从 A4 版 HTML 取文字。
    /// 整堂课生成用它当「照着写」的依据——例题、变式、练习、参考答案都在里面，
    /// 而不是只给模型一份 100 字一条的摘要去另编题目。
    /// </summary>
    public static string PlanFullText(string packId, int maxChars = LessonPlanSource.MaxFull)
    {
        var pack = Find(packId);
        if (pack is null || !pack.HasPlan) return "";
        var root = ReadObject(SidecarPath(pack.PlanPath));
        var sb = new StringBuilder();
        if (root is not null && TryGet(root, "plan", out var pv) && pv is JsonObject plan)
        {
            AppendLine(sb, "【课题】" + Str(root, "title"));
            var analysis = Str(plan, "analysis");
            if (analysis.Length > 0) AppendBlock(sb, "【教材与学情分析】", analysis);
            AppendList(sb, "【教学目标】", plan, "objectives");
            AppendList(sb, "【教学重点】", plan, "keyPoints");
            AppendList(sb, "【教学难点】", plan, "difficulties");
            AppendList(sb, "【教学准备】", plan, "materials");
            AppendList(sb, "【本课知识点】", plan, "knowledge");
            if (TryGet(plan, "process", out var pnv) && pnv is JsonArray process && process.Count > 0)
            {
                sb.AppendLine("【教学过程】");
                var n = 0;
                foreach (var x in process)
                {
                    if (x is not JsonObject o) continue;
                    n++;
                    sb.AppendLine($"【环节{n}】{Str(o, "phase")}（{AnyStr(o, "minutes")} 分钟）");
                    AppendLine(sb, "教师活动：" + Str(o, "teacher"));
                    AppendLine(sb, "学生活动：" + Str(o, "student"));
                    // intent（设计意图）是备课说明，不喂给课件生成
                }
            }
            var board = Str(plan, "board");
            if (board.Length > 0) AppendBlock(sb, "【板书设计】", board);
            AppendList(sb, "【作业布置】", plan, "homework");
        }
        if (sb.Length == 0)
        {
            try
            {
                var text = LessonPlanSource.HtmlToText(File.ReadAllText(pack.PlanPath));
                if (text.Length > 0) sb.AppendLine(text);
            }
            catch { /* 读不出来就当没有原文，调用方走摘要 */ }
        }
        var full = sb.ToString().Trim();
        if (full.Length <= maxChars) return full;
        var cut = full.LastIndexOf('\n', Math.Min(maxChars, full.Length - 1));
        if (cut < maxChars / 2) cut = maxChars;
        return full[..cut] + "\n……（教案后面还有内容，已省略）";
    }

    private static void AppendLine(StringBuilder sb, string line)
    {
        if (line.Trim().Length > 0) sb.AppendLine(line);
    }

    private static void AppendBlock(StringBuilder sb, string head, string body)
    {
        if (body.Trim().Length == 0) return;
        sb.AppendLine(head);
        sb.AppendLine(body.Trim());
    }

    private static void AppendList(StringBuilder sb, string head, JsonObject obj, string key)
    {
        if (!TryGet(obj, key, out var v) || v is not JsonArray arr) return;
        var items = arr.Where(x => x is not null)
            .Select(x => x is JsonValue jv && jv.TryGetValue<string>(out var s) ? s ?? "" : x!.ToJsonString())
            .Where(s => s.Trim().Length > 0).ToList();
        if (items.Count == 0) return;
        sb.AppendLine(head);
        foreach (var it in items) sb.AppendLine("- " + it.Trim());
    }

    /// <summary>整堂课件摘要：目标 / 重难点 / 各环节页标题 / 作业，给练习单出题对齐难度与例题。</summary>
    public static string WholeBrief(string packId)
    {
        var pack = Find(packId);
        if (pack is null || !pack.HasWhole) return "";
        var root = ReadObject(SidecarPath(pack.WholePath));
        if (root is null || !TryGet(root, "lesson", out var lv) || lv is not JsonObject lesson) return "";

        var sb = new StringBuilder();
        AppendArray(sb, "课件学习目标", lesson, "objectives", 6, 100);
        AppendArray(sb, "课件重点", lesson, "keyPoints", 4, 100);
        AppendArray(sb, "课件难点", lesson, "difficulties", 4, 100);
        if (TryGet(lesson, "cycles", out var cv) && cv is JsonArray cycles && cycles.Count > 0)
        {
            sb.AppendLine("课件环节与页面（练习难度要与例题匹配，不要照抄例题）：");
            var n = 0;
            foreach (var x in cycles)
            {
                if (x is not JsonObject o || n >= 8) break;
                var titles = new List<string>();
                if (TryGet(o, "slides", out var sv) && sv is JsonArray slides)
                    foreach (var s in slides.Take(4))
                        if (s is JsonObject so && Str(so, "title") is { Length: > 0 } t)
                            titles.Add(Cut(t, 40));
                sb.AppendLine($"- {Str(o, "label")}（{AnyStr(o, "minutes")} 分钟）：" +
                              (titles.Count > 0 ? string.Join(" / ", titles) : ""));
                n++;
            }
        }
        if (TryGet(lesson, "homework", out var hwv) && hwv is JsonObject hw)
        {
            var parts = new List<string>();
            foreach (var key in new[] { "必做", "选做" })
            {
                if (TryGet(hw, key, out var av) && av is JsonArray arr)
                {
                    var items = arr.OfType<JsonNode>()
                        .Select(x => x?.GetValue<string>() ?? "")
                        .Where(x => x.Length > 0).Take(4).Select(x => Cut(x, 100));
                    var text = string.Join("；", items);
                    if (text.Length > 0) parts.Add($"{key}：{text}");
                }
            }
            if (parts.Count > 0) sb.AppendLine("课件作业：" + string.Join(" | ", parts));
        }
        return sb.Length > 0 ? sb.ToString().TrimEnd() : "";
    }

    /// <summary>练习单摘要（后续“按练习回看课堂”用，MVP 只负责写进 sidecar）。</summary>
    public static string SheetBrief(string packId)
    {
        var pack = Find(packId);
        if (pack is null || !pack.HasSheet) return "";
        var root = ReadObject(SidecarPath(pack.SheetPath));
        if (root is null || !TryGet(root, "sheet", out var sv) || sv is not JsonObject sheet) return "";
        var sb = new StringBuilder();
        foreach (var (key, label) in new[] { ("basic", "基础"), ("improve", "提高"), ("challenge", "拓展") })
        {
            if (!TryGet(sheet, key, out var av) || av is not JsonArray arr) continue;
            var qs = arr.OfType<JsonObject>().Select(o => Str(o, "q")).Where(x => x.Length > 0)
                .Take(3).Select(x => Cut(x, 80)).ToList();
            if (qs.Count > 0) sb.AppendLine($"{label}：{string.Join("；", qs)}");
        }
        return sb.ToString().TrimEnd();
    }

    // ==================== 工具 ====================

    public static string SidecarPath(string htmlPath) => Path.ChangeExtension(htmlPath, ".json");

    /// <summary>从 sidecar 的 kind / 所在文件夹判断资料在备课包里的角色。</summary>
    public static string RoleOf(string htmlPath)
    {
        var node = ReadObject(SidecarPath(htmlPath));
        var role = node is null ? "" : Str(node, "pack_role");
        if (role is "plan" or "whole" or "sheet") return role;
        var kind = node is null ? "" : Str(node, "kind");
        if (kind == "lesson-plan") return "plan";
        if (kind == "worksheet") return "sheet";
        if (kind == "whole") return "whole";
        var dir = Path.GetFileName(Path.GetDirectoryName(htmlPath) ?? "");
        return dir switch
        {
            "教案" => "plan",
            "整课课件" => "whole",
            "练习单" => "sheet",
            "课堂讲评" => "review",
            _ => "",
        };
    }

    private static LessonPack Get(Dictionary<string, LessonPack> dict, string id)
    {
        if (!dict.TryGetValue(id, out var pack))
        {
            pack = new LessonPack { Id = id };
            dict[id] = pack;
        }
        return pack;
    }

    private static IEnumerable<string> SafeFiles(string dir, string pattern, bool recursive = false)
    {
        try
        {
            return Directory.EnumerateFiles(dir, pattern,
                recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly).ToList();
        }
        catch { return []; }
    }

    private static JsonObject? ReadObject(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch { return null; }
    }

    private static string Str(JsonObject obj, string key)
    {
        if (!TryGet(obj, key, out var v) || v is not JsonValue jv) return "";
        return jv.TryGetValue<string>(out var s) ? s ?? "" : "";
    }

    /// <summary>数字字段（如整课环节的 minutes 是 int）也当字符串读。</summary>
    private static string AnyStr(JsonObject obj, string key)
    {
        if (!TryGet(obj, key, out var v) || v is not JsonValue jv) return "";
        if (jv.TryGetValue<string>(out var s)) return s ?? "";
        return v.ToJsonString();
    }

    /// <summary>sidecar 里的结构化对象是 PascalCase（C# 属性名），这里统一按不区分大小写读。</summary>
    private static bool TryGet(JsonObject obj, string key, out JsonNode? value)
    {
        if (obj.TryGetPropertyValue(key, out value)) return true;
        foreach (var kv in obj)
        {
            if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
            value = kv.Value;
            return true;
        }
        value = null;
        return false;
    }

    private static DateTime TimeOf(JsonObject node, string file)
    {
        foreach (var key in new[] { "createdAt", "updatedAt" })
        {
            var s = Str(node, key);
            if (s.Length > 0 && DateTime.TryParse(s, out var dt)) return dt;
        }
        try { return File.GetLastWriteTime(file); } catch { return DateTime.MinValue; }
    }

    private static string Cut(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    private static void AppendArray(StringBuilder sb, string label, JsonObject obj, string key, int max, int cut)
    {
        if (!TryGet(obj, key, out var v) || v is not JsonArray arr) return;
        var items = arr.OfType<JsonNode>()
            .Select(x => x?.GetValue<string>() ?? "")
            .Where(x => x.Length > 0).Take(max).Select(x => Cut(x, cut)).ToList();
        if (items.Count > 0) sb.AppendLine(label + "：" + string.Join("；", items));
    }
}
