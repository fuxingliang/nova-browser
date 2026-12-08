using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Nova.Browser;

/// <summary>
/// 教案与 lesson.yaml 的自动配对：同一课时常常存成「…教案.md」与「…lesson.yaml」两份，
/// 老师只导入其中一份时，另一份按文件名自动带上（避免明明有规格、却又调用模型重写正文）。
/// </summary>
public static class DeckPair
{
    // 只有「同名」或「互相包含」才算同一课时；两个候选太接近时宁可不自动匹配，避免配错课时
    private const double MinScore = 0.9;
    private const double MinMargin = 0.05;

    private static readonly string[] Noise =
        ["lesson", "教案", "教学设计", "课件", "原稿", "讲稿", "备课稿", "发trae", "备份", "backup", "bak"];

    /// <summary>从教案找同目录下能装配的 lesson.yaml（规格）。找不到 / 不够确定返回空串。</summary>
    public static string FindPlanForDoc(string docPath)
    {
        var dir = Path.GetDirectoryName(docPath) ?? "";
        if (dir.Length == 0 || !Directory.Exists(dir)) return "";
        var docKey = Key(Path.GetFileNameWithoutExtension(docPath));
        if (docKey.Length == 0) docKey = HeadKey(docPath);   // 叫「教案.md」这种通用名时看正文第一行标题
        if (docKey.Length == 0) return "";
        string best = "";
        double bestScore = 0, second = 0;
        foreach (var f in Candidates(dir, ".yaml", ".yml"))
        {
            string text;
            try { text = File.ReadAllText(f); } catch { continue; }
            if (DeckPlan.BuildLessonFromYaml(text, "", dir) is null) continue;   // 只认能装配的规格
            var (title, _, _, _) = DeckPlan.ReadYamlMeta(text);
            var score = Math.Max(Similar(docKey, Key(Path.GetFileNameWithoutExtension(f))),
                                 Similar(docKey, Key(title)));
            Keep(f, score, ref best, ref bestScore, ref second);
        }
        return Pick(best, bestScore, second);
    }

    /// <summary>从 lesson.yaml 找同目录的教案（md / markdown / docx / pdf）。找不到 / 不够确定返回空串。</summary>
    public static string FindDocForPlan(string planPath)
    {
        var dir = Path.GetDirectoryName(planPath) ?? "";
        if (dir.Length == 0 || !Directory.Exists(dir)) return "";
        var planKey = Key(Path.GetFileNameWithoutExtension(planPath));
        var titleKey = "";
        try { titleKey = Key(DeckPlan.ReadYamlMeta(File.ReadAllText(planPath)).Title); } catch { /* 读不了就只按文件名配 */ }
        if (planKey.Length == 0 && titleKey.Length == 0) return "";
        string best = "";
        double bestScore = 0, second = 0;
        foreach (var f in Candidates(dir, ".md", ".markdown", ".docx", ".pdf"))
        {
            var fKey = Key(Path.GetFileNameWithoutExtension(f));
            if (fKey.Length == 0) fKey = HeadKey(f);
            var score = Math.Max(Similar(planKey, fKey), Similar(titleKey, fKey));
            Keep(f, score, ref best, ref bestScore, ref second);
        }
        return Pick(best, bestScore, second);
    }

    /// <summary>文件名没有辨识度（如「教案.md」）时，用正文第一行标题代替。</summary>
    private static string HeadKey(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".md" or ".markdown")) return "";
        try
        {
            using var reader = new StreamReader(path);
            var buf = new char[2000];
            var n = reader.Read(buf, 0, buf.Length);
            foreach (var raw in new string(buf, 0, n).Split('\n'))
            {
                var line = raw.Trim().TrimStart('#', ' ', '\t', '*');
                if (line.Length >= 4) return Key(line);
            }
        }
        catch { /* 读不了就当没有标题 */ }
        return "";
    }

    private static IEnumerable<string> Candidates(string dir, params string[] exts)
    {
        var set = new HashSet<string>(exts, StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateFiles(dir)
            .Where(f => set.Contains(Path.GetExtension(f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
    }

    private static void Keep(string path, double score, ref string best, ref double bestScore, ref double second)
    {
        if (score > bestScore) { second = bestScore; bestScore = score; best = path; }
        else if (score > second) second = score;
    }

    private static string Pick(string best, double bestScore, double second)
        => best.Length > 0 && bestScore >= MinScore && bestScore - second >= MinMargin ? best : "";

    /// <summary>去掉「教案 / lesson / 备份」等词、只留字母数字与汉字，用来比较两份文件是不是同一课时。</summary>
    public static string Key(string nameWithoutExt)
    {
        var sb = new StringBuilder();
        foreach (var ch in (nameWithoutExt ?? "").ToLowerInvariant())
            if (char.IsLetterOrDigit(ch) || ch is >= '\u4e00' and <= '\u9fff') sb.Append(ch);
        var t = sb.ToString();
        foreach (var w in Noise) t = t.Replace(w, "");
        return t.Trim();
    }

    /// <summary>同一课时判定：完全相同 1.0，互相包含 0.9，其余按二元组重合度（Dice）。</summary>
    public static double Similar(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        if (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal)) return 0.9;
        var sa = Bigrams(a);
        var sb = Bigrams(b);
        var inter = sa.Count(sb.Contains);
        return 2.0 * inter / (sa.Count + sb.Count);
    }

    private static HashSet<string> Bigrams(string s)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < s.Length; i++) set.Add(s.Substring(i, 2));
        if (s.Length == 1) set.Add(s);
        return set;
    }
}
