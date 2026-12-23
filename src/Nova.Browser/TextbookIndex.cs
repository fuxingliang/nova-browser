using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nova.Browser;

/// <summary>
/// 教材索引：读 <c>文档\Nova讲题课件\.nova\textbooks\&lt;书&gt;\index.json</c>，
/// 按当前章节取出例题原文 / 习题 / 图，供整课生成当依据。
/// 索引本身只落本机（不上云），这里也只读不写。
/// </summary>
public static class TextbookIndex
{
    /// <summary>一章里取出来的一份教材依据。</summary>
    public sealed record Source(string Book, string SectionId, string SectionName, string Brief,
        int Examples, int Exercises, int Figures);

    /// <summary>按年级 / 学科 / 章节名找最贴近的一节；找不到返回 null（生成流程照旧）。topic 可补位（章节只写了「第1章 有理数」时用课题命中小节）。
    /// textbook 可选（如「人教版（2024）」/「人教版」）：新老教材章节号重叠（如九上第 26 章二次函数 vs 旧九下第 26 章反比例函数），按版本加权避免串册。</summary>
    public static Source? Find(string grade, string subject, string chapterName, string topic = "", string textbook = "")
    {
        if (chapterName.Trim().Length == 0 && (topic ?? "").Trim().Length == 0) return null;
        try
        {
            var root = TextbookDownloader.TextbooksRoot();
            if (!Directory.Exists(root)) return null;

            Source? best = null;
            var bestScore = 0;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var file = Path.Combine(dir, "index.json");
                if (!File.Exists(file)) continue;
                var book = Path.GetFileName(dir);
                JsonDocument doc;
                try { doc = JsonDocument.Parse(File.ReadAllText(file)); }
                catch { continue; }                       // 索引没生成完 / 文件损坏，跳过
                using (doc)
                {
                    var bookTextbook = doc.RootElement.TryGetProperty("textbook", out var tbv) && tbv.ValueKind == JsonValueKind.String
                        ? tbv.GetString() ?? ""
                        : "";
                    // 新格式 roots.chapters[]；兼容旧格式单个 chapter
                    var chapterList = new List<JsonElement>();
                    if (doc.RootElement.TryGetProperty("chapters", out var chs) && chs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var c in chs.EnumerateArray())
                            if (c.ValueKind == JsonValueKind.Object) chapterList.Add(c);
                    }
                    else if (doc.RootElement.TryGetProperty("chapter", out var single) && single.ValueKind == JsonValueKind.Object)
                    {
                        chapterList.Add(single);
                    }

                    foreach (var ch in chapterList)
                    {
                        var chName = Str(ch, "name");
                        if (!ch.TryGetProperty("sections", out var secs) || secs.ValueKind != JsonValueKind.Array) continue;
                        foreach (var sec in secs.EnumerateArray())
                        {
                            var id = Str(sec, "id");
                            var name = Str(sec, "name");
                            var score = MatchScore(chapterName, id, name, book, grade, subject);
                            if (score > 0) score += TextbookPreference(textbook, bookTextbook);
                            // 章节名（如「第1章 有理数」）只定位到章：用课题再匹配一次小节
                            if (score <= 0 && !string.IsNullOrWhiteSpace(topic))
                            {
                                var inChapter = chName.Length > 0 && ChapterMatches(chName, chapterName);
                                if (inChapter || chapterName.Trim().Length == 0)
                                {
                                    score = MatchScore(topic!, id, name, book, grade, subject);
                                    if (score > 0) score += TextbookPreference(textbook, bookTextbook);
                                }
                            }
                            if (score <= bestScore) continue;
                            bestScore = score;
                            best = Build(book, id, name, sec);
                        }
                    }
                }
            }
            return bestScore > 0 ? best : null;
        }
        catch
        {
            return null;
        }
    }

    private static string CompactName(string s) => Regex.Replace(s ?? "", @"\s+", "").Replace("　", "");

    /// <summary>章节名是否指向这一章（「第1章 有理数」「有理数」「第1章」都能认出来）。</summary>
    internal static bool ChapterMatches(string chName, string query)
    {
        var a = CompactName(chName);
        var b = CompactName(query);
        if (a.Length == 0 || b.Length == 0) return false;
        if (a == b || a.Contains(b)) return true;
        if (a.Length >= 3 && b.Contains(a)) return true;
        var m = Regex.Match(b, @"^第[一二三四五六七八九十百零〇\d]+[章单元]");
        return m.Success && a.StartsWith(m.Value, StringComparison.Ordinal);
    }

    /// <summary>章节名（如「6.3.2 角的比较与运算」「第1章 第1课时 1.1 正数和负数」）与索引里的节（id「6.3」+ name「角」）配对打分。</summary>
    internal static int MatchScore(string chapterName, string id, string name, string book,
        string grade, string subject)
    {
        var flat = CompactName(chapterName);
        var score = 0;
        if (id.Length > 0)
        {
            foreach (Match m in Regex.Matches(flat, @"\d+(?:\.\d+)*"))
            {
                var num = m.Value;
                if (num == id || num.StartsWith(id + ".", StringComparison.Ordinal))
                {
                    score += 8;
                    break;
                }
            }
        }
        // 节名匹配与节号匹配叠加计分：同号不同节（如九上 26.1 二次函数 vs 旧九下 26.1 反比例函数）时靠节名区分
        var nameKey = CompactName(name);
        var nameHit = false;
        if (nameKey.Length >= 2 && flat.Contains(nameKey)) nameHit = true;
        else if (nameKey.Length >= 2)
        {
            var core = Regex.Replace(nameKey, @"^\d+(?:\.\d+)*", "");
            if (core.Length >= 2 && flat.Contains(core)) nameHit = true;
        }
        if (nameHit) score += 4;
        if (score == 0) return 0;
        if (grade.Length > 0 && book.Contains(grade)) score += 2;
        if (subject.Length > 0 && book.Contains(subject)) score += 2;
        return score;
    }

    /// <summary>教材版本偏好：完全一致加分；新旧版（如「人教版」与「人教版（2024）」）明确错位时降权。</summary>
    internal static int TextbookPreference(string want, string actual)
    {
        if (string.IsNullOrWhiteSpace(want) || string.IsNullOrWhiteSpace(actual)) return 0;
        var a = want.Trim();
        var b = actual.Trim();
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return 10;
        var ya = Regex.Match(a, @"(?:19|20)\d{2}").Value;
        var yb = Regex.Match(b, @"(?:19|20)\d{2}").Value;
        if (!string.Equals(ya, yb, StringComparison.Ordinal)) return -6;
        return 0;
    }

    private static Source Build(string book, string id, string name, JsonElement sec)
    {
        var definitions = new List<string>();
        var examples = new List<string>();
        var exercises = new List<string>();
        var figureCaps = new List<string>();
        var exampleCount = 0;
        var exerciseCount = 0;

        if (sec.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in items.EnumerateArray())
            {
                var kind = Str(it, "kind");
                var text = Clean(Str(it, "text"));
                if (text.Length == 0) continue;
                var no = Str(it, "no");
                var page = it.TryGetProperty("page", out var p) && p.ValueKind == JsonValueKind.Number
                    ? p.GetInt32() : 0;
                if (it.TryGetProperty("figures", out var figs) && figs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in figs.EnumerateArray())
                    {
                        var cap = Str(f, "caption");
                        if (IsUsefulCaption(cap) && !figureCaps.Contains(cap)) figureCaps.Add(cap);
                    }
                }
                if (kind == "figure")
                {
                    if (IsUsefulCaption(text) && !figureCaps.Contains(text)) figureCaps.Add(text);
                    continue;
                }
                if (kind == "example")
                {
                    exampleCount++;
                    if (examples.Count < 8) examples.Add($"{no}（P{page}）{Clip(text, 420)}");
                }
                else if (kind == "exercise")
                {
                    exerciseCount++;
                    if (exercises.Count < 10) exercises.Add($"{(no.Length > 0 ? no : "练习")}（P{page}）{Clip(text, 220)}");
                }
                else if (kind == "p")
                {
                    // 定义 / 概念段落：教材原话是课件定义页的依据（此前只给例题，模型容易用自己的话替代）
                    if (text.Length < 16 || definitions.Count >= 8) continue;
                    if (Regex.IsMatch(text, @"第[一二三四五六七八九十\d]+章\s*\S{0,12}$")) continue; // 页脚残片
                    var line = Clip(text, 180);
                    if (!definitions.Contains(line)) definitions.Add(line);
                }
            }
        }

        var sb = new StringBuilder();
        sb.Append(book).Append(" · ").Append(id).Append(' ').AppendLine(name);
        if (definitions.Count > 0) sb.AppendLine("教材正文：" + string.Join("\n", definitions));
        if (examples.Count > 0) sb.AppendLine("例题：" + string.Join("\n", examples));
        if (exercises.Count > 0) sb.AppendLine("习题：" + string.Join("\n", exercises));
        if (figureCaps.Count > 0) sb.AppendLine("配图：" + string.Join("、", figureCaps.Take(20)));
        return new Source(book, id, name, Clip(sb.ToString(), 3600), exampleCount, exerciseCount,
            figureCaps.Count);
    }

    private static string Clean(string s)
        => Regex.Replace(s, @"\s+", " ").Trim();

    private static string Clip(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    private static bool IsUsefulCaption(string text)
        => !string.IsNullOrWhiteSpace(text) && !Regex.IsMatch(text.Trim(), @"^第\d+页图\d+$");

    private static string Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) &&
           v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";
}
