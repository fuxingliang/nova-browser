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

    /// <summary>按年级 / 学科 / 章节名找最贴近的一节；找不到返回 null（生成流程照旧）。</summary>
    public static Source? Find(string grade, string subject, string chapterName)
    {
        if (chapterName.Trim().Length == 0) return null;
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
                    if (!doc.RootElement.TryGetProperty("chapter", out var ch)) continue;
                    if (!ch.TryGetProperty("sections", out var secs) || secs.ValueKind != JsonValueKind.Array) continue;
                    foreach (var sec in secs.EnumerateArray())
                    {
                        var id = Str(sec, "id");
                        var name = Str(sec, "name");
                        var score = MatchScore(chapterName, id, name, book, grade, subject);
                        if (score <= bestScore) continue;
                        bestScore = score;
                        best = Build(book, id, name, sec);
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

    /// <summary>章节名（如「6.3.2 角的比较与运算」）与索引里的节（id「6.3」+ name「角」）配对打分。</summary>
    private static int MatchScore(string chapterName, string id, string name, string book,
        string grade, string subject)
    {
        var flat = chapterName.Replace(" ", "").Replace("　", "");
        var score = 0;
        var num = Regex.Match(flat, @"^(\d+(?:\.\d+)*)").Groups[1].Value;
        if (num.Length > 0 && id.Length > 0 && (num == id || num.StartsWith(id + ".")))
            score += 8;
        if (name.Length >= 2 && flat.Contains(name))
            score += 4;
        if (score == 0) return 0;
        if (grade.Length > 0 && book.Contains(grade)) score += 2;
        if (subject.Length > 0 && book.Contains(subject)) score += 2;
        return score;
    }

    private static Source Build(string book, string id, string name, JsonElement sec)
    {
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
                        if (cap.Length > 0 && !figureCaps.Contains(cap)) figureCaps.Add(cap);
                    }
                }
                if (kind == "example")
                {
                    exampleCount++;
                    if (examples.Count < 8) examples.Add($"{no}（P{page}）{Clip(text, 400)}");
                }
                else if (kind == "exercise" && no.StartsWith("第"))
                {
                    exerciseCount++;
                    if (exercises.Count < 10) exercises.Add($"{no}（P{page}）{Clip(text, 150)}");
                }
            }
        }

        var sb = new StringBuilder();
        sb.Append(book).Append(" · ").Append(id).Append(' ').AppendLine(name);
        if (examples.Count > 0) sb.AppendLine("例题：" + string.Join("\n", examples));
        if (exercises.Count > 0) sb.AppendLine("习题：" + string.Join("\n", exercises));
        if (figureCaps.Count > 0) sb.AppendLine("配图：" + string.Join("、", figureCaps.Take(20)));
        return new Source(book, id, name, Clip(sb.ToString(), 2800), exampleCount, exerciseCount,
            figureCaps.Count);
    }

    private static string Clean(string s)
        => Regex.Replace(s, @"\s+", " ").Trim();

    private static string Clip(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    private static string Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) &&
           v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";
}
