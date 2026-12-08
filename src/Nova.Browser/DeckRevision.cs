using System.IO;
using System.Text;
using System.Text.Json;

namespace Nova.Browser;

/// <summary>一轮修订：意见 + 产出 yaml + 双闸结果 + diff 摘要 + 是否被接受。</summary>
public sealed class DeckRevision
{
    public int Version { get; set; }
    public string Instruction { get; set; } = "";
    public string Yaml { get; set; } = "";
    public List<string> Errors { get; set; } = [];
    public string Diff { get; set; } = "";
    public bool Accepted { get; set; }
    public DateTime At { get; set; } = DateTime.Now;
}

/// <summary>
/// 修订闭环（P2）：老师意见 → 模型改 yaml → 双闸 → diff 待接受 → 接受才装配保存。
/// 会话存 DataRoot/revisions/&lt;key&gt;.json（原子写），重启可续、可回退到任意已接受版。
/// 助教定位：模型只提议，接受权在老师；每轮 grounding = 契约硬规则 + 当前 yaml + 意见 + 上轮报错。
/// </summary>
public static class DeckRevisions
{
    public static string TurnPrompt(string currentYaml, string instruction, List<string> lastErrors)
    {
        var sb = new StringBuilder();
        sb.AppendLine(ContractPack.PromptRules());
        sb.AppendLine();
        sb.AppendLine("老师的修改意见（只改意见涉及的部分，其余逐字保持）：");
        sb.AppendLine(instruction);
        if (lastErrors.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("上一版未通过校验的报错（必须一并修掉）：");
            foreach (var e in lastErrors.Take(15)) sb.AppendLine("- " + e);
        }
        sb.AppendLine();
        sb.AppendLine("当前 lesson.yaml：");
        sb.AppendLine(currentYaml);
        sb.AppendLine();
        sb.AppendLine("只输出修改后的**完整** lesson.yaml（不要围栏、不要解释、不要省略未改部分）。");
        return sb.ToString();
    }

    /// <summary>自动打磨：把 Check/认知/版面问题喂回模型，改到全绿（token 自由时多轮）。</summary>
    public static string AutoPolishPrompt(string currentYaml, List<string> issues)
    {
        var sb = new StringBuilder();
        sb.AppendLine(ContractPack.PromptRules());
        sb.AppendLine();
        sb.AppendLine("以下是 Nova 校验/认知/版面提示，请逐条修掉（保持教学内容不变，只改结构与表述）：");
        foreach (var e in issues.Take(20)) sb.AppendLine("- " + e);
        sb.AppendLine();
        sb.AppendLine("当前 lesson.yaml：");
        sb.AppendLine(currentYaml);
        sb.AppendLine();
        sb.AppendLine("只输出修改后的**完整** lesson.yaml（不要围栏、不要解释）。");
        return sb.ToString();
    }

    /// <summary>页级 diff 摘要：+新增 / −删除 / 改（题干/揭示/分钟/页型/交互/几何），给老师一眼可决。</summary>
    public static string Diff(string aYaml, string bYaml)
    {
        var a = DeckPlan.BuildLessonFromYaml(aYaml, "diffA")?.Cycles.SelectMany(c => c.Slides).ToList() ?? [];
        var b = DeckPlan.BuildLessonFromYaml(bYaml, "diffB")?.Cycles.SelectMany(c => c.Slides).ToList() ?? [];
        var sb = new StringBuilder();
        var added = b.Where(x => !a.Any(y => y.Title == x.Title)).ToList();
        var removed = a.Where(x => !b.Any(y => y.Title == x.Title)).ToList();
        var changed = new List<string>();
        foreach (var x in b)
        {
            var y = a.FirstOrDefault(z => z.Title == x.Title);
            if (y is null) continue;
            var bits = new List<string>();
            if (Stem(x) != Stem(y)) bits.Add("题干");
            if (x.Reveal.Count != y.Reveal.Count ||
                string.Join("|", x.Reveal.Select(r => r.Content)) != string.Join("|", y.Reveal.Select(r => r.Content))) bits.Add("揭示");
            if (Math.Abs(x.Minutes - y.Minutes) > 0.01) bits.Add("分钟");
            if (x.Type != y.Type) bits.Add("页型");
            if ((x.Widget?.Kind ?? "") != (y.Widget?.Kind ?? "")) bits.Add("交互");
            if (x.Blocks.Any(bl => bl.Type == "geo") != y.Blocks.Any(bl => bl.Type == "geo")) bits.Add("几何");
            if (x.Items.Count != y.Items.Count) bits.Add("条目");
            if (bits.Count > 0) changed.Add($"改《{x.Title}》：" + string.Join("/", bits));
        }
        sb.Append($"+{added.Count} −{removed.Count} 改{changed.Count}");
        foreach (var x in added) sb.Append($"\n+ 《{x.Title}》（{x.Type} · {x.Minutes:0.#} 分钟）");
        foreach (var x in removed) sb.Append($"\n− 《{x.Title}》");
        foreach (var c in changed) sb.Append('\n' + c);
        return sb.ToString();
    }

    private static string Stem(WholeSlide s)
    {
        foreach (var b in s.Blocks)
        {
            if (b.Type == "problem" && b.Text.Length > 0) return b.Text;
            if (b.Type == "box" && b.Caption.Length > 0) return b.Caption;
            if (b.Type == "text" && b.Text.Length > 0) return b.Text;
        }
        return "";
    }

    public static string SessionPath(string key)
    {
        var safe = string.Join("_", key.Split(Path.GetInvalidFileNameChars()));
        if (safe.Length > 60) safe = safe[..60];
        return Path.Combine(App.DataRoot, "revisions", safe + ".json");
    }

    public static List<DeckRevision> Load(string key)
    {
        try
        {
            var p = SessionPath(key);
            if (!File.Exists(p)) return [];
            return JsonSerializer.Deserialize<List<DeckRevision>>(File.ReadAllText(p)) ?? [];
        }
        catch { return []; }
    }

    public static void Save(string key, List<DeckRevision> list)
    {
        try
        {
            var p = SessionPath(key);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            var tmp = p + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list.TakeLast(30).ToList()));
            if (File.Exists(p)) File.Replace(tmp, p, null); else File.Move(tmp, p);
        }
        catch { /* 会话丢失不挡课堂 */ }
    }
}