using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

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

    /// <summary>
    /// 页面级修订提示词：只输出改动/新增/删除的页，未改页不输出、逐字保留。
    /// 整份重写到 8k tokens 要 40 秒；只改一两页通常 1–2k tokens，几秒完成。
    /// 若意见只涉及全局 meta（课题/年级/时长），允许直接输出完整 lesson.yaml（合并逻辑会识别）。
    /// </summary>
    public static string PageTurnPrompt(string currentYaml, string instruction, List<string> lastErrors)
    {
        var sb = new StringBuilder();
        sb.AppendLine(ContractPack.PromptRules());
        sb.AppendLine();
        sb.AppendLine("只改需要改的页面，不要重写整份课件。输出格式（YAML，slides 必须在最前面）：");
        sb.AppendLine("slides:");
        sb.AppendLine("  - title: \"与当前课件同名 = 原地替换；新标题 = 新增页\"");
        sb.AppendLine("    cycle: \"这个页所属的环节名（新增页必须写）\"");
        sb.AppendLine("    type / do / stem / minutes / reveals / items / geo / widget … 该页的完整字段，未改字段也照抄");
        sb.AppendLine("remove: [\"要删除的页标题\"]");
        sb.AppendLine("规则：");
        sb.AppendLine("- 未改动的页不要出现在输出里；改动的页要给完整字段（Nova 会整页替换）。");
        sb.AppendLine("- 页面里的 cards[].geo（卡片小图）原样照抄：老师没让改图就别删、别重算坐标，删了图就没了。");
        sb.AppendLine("- 页面里的 embed（外部教具包间）原样照抄：只写 src / caption / layout / height / alt，别改 src、别删，正文由 Nova 装配时内联。");
        sb.AppendLine("- 删除页面用 remove 列出标题；没有删除就写 remove: []。");
        sb.AppendLine("- 若意见只涉及课题/年级/学科/教材/总时长这类全局 meta，无法用页面补丁表达：直接输出完整 lesson.yaml（含 meta 与全部 slides）。");
        sb.AppendLine();
        sb.AppendLine("老师的修改意见（只改意见涉及的部分）：");
        sb.AppendLine(instruction);
        if (lastErrors.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("上一版未通过校验的报错（必须一并修掉）：");
            foreach (var e in lastErrors.Take(15)) sb.AppendLine("- " + e);
        }
        sb.AppendLine();
        sb.AppendLine("当前 lesson.yaml（只作为上下文，不要整份复述）：");
        sb.AppendLine(currentYaml);
        sb.AppendLine();
        sb.AppendLine("只输出补丁 YAML（slides + remove），不要围栏、不要解释、不要省略改动页的字段。");
        return sb.ToString();
    }

    /// <summary>
    /// 把页面级补丁合并回当前课件：同名页原地替换、新页追加到目标环节、remove 列出删除页；
    /// 未出现的页保持原样。补丁页数 ≥ 当前页数视为模型选择了整份重写（直接返回）。
    /// 返回 null 表示补丁解析不出来（调用方退回整份重写）。
    /// </summary>
    public static string? MergePagePatch(string baseYaml, string patchText, out string error)
    {
        error = "";
        var current = DeckPlan.BuildLessonFromYaml(baseYaml, "rev");
        if (current is null || current.Cycles.Count == 0)
        {
            error = "当前课件转不回结构";
            return null;
        }
        var remove = ExtractRemoveTitles(patchText);
        var patch = DeckPlan.BuildLessonFromYaml(patchText, current.Title);
        var currentCount = current.Cycles.Sum(c => c.Slides.Count);
        if (patch is null)
        {
            if (remove.Count == 0)
            {
                error = "补丁里没有可解析的 slides";
                return null;
            }
        }
        else
        {
            var patchCount = patch.Cycles.Sum(c => c.Slides.Count);
            if (patchCount > 0 && patchCount >= currentCount) return patchText.Trim();   // 模型选择了整份重写
            foreach (var pc in patch.Cycles)
            {
                foreach (var page in pc.Slides)
                {
                    var owner = current.Cycles.FirstOrDefault(c => c.Slides.Any(s => s.Title == page.Title));
                    if (owner is not null)
                    {
                        var idx = owner.Slides.FindIndex(s => s.Title == page.Title);
                        if (idx >= 0) owner.Slides[idx] = page;
                        continue;
                    }
                    var target = current.Cycles.FirstOrDefault(c => c.Label == pc.Label);
                    if (target is null)
                    {
                        target = new WholeCycle { Label = pc.Label.Length > 0 ? pc.Label : "整课" };
                        current.Cycles.Add(target);
                    }
                    target.Slides.Add(page);
                }
            }
        }
        foreach (var title in remove)
            foreach (var cycle in current.Cycles)
                cycle.Slides.RemoveAll(s => s.Title == title);
        current.Cycles.RemoveAll(c => c.Slides.Count == 0);
        if (current.Cycles.Count == 0)
        {
            error = "补丁把页面删空了";
            return null;
        }
        foreach (var cycle in current.Cycles)
            cycle.Minutes = (int)Math.Round(cycle.Slides.Sum(s => s.Minutes));
        return DeckYaml.Write(current);
    }

    /// <summary>从补丁文本里读 remove: [标题] 或 remove: 换行 - 标题（模型两种写法都接）。</summary>
    private static List<string> ExtractRemoveTitles(string text)
    {
        var list = new List<string>();
        var lines = (text ?? "").Replace("\r", "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var m = Regex.Match(lines[i], @"^\s*remove\s*:\s*(.*)$", RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            var rest = m.Groups[1].Value.Trim();
            if (rest.StartsWith('['))
            {
                foreach (var part in rest.Trim('[', ']').Split(','))
                {
                    var t = Unquote(part.Trim());
                    if (t.Length > 0) list.Add(t);
                }
            }
            else if (rest.Length > 0)
            {
                var t = Unquote(rest);
                if (t.Length > 0) list.Add(t);
            }
            else
            {
                for (var j = i + 1; j < lines.Length; j++)
                {
                    var mm = Regex.Match(lines[j], @"^\s*-\s*(.+)$");
                    if (!mm.Success) break;
                    var t = Unquote(mm.Groups[1].Value.Trim());
                    if (t.Length > 0) list.Add(t);
                }
            }
        }
        return list;
    }

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return s[1..^1].Trim();
        return s.Trim();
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
            var oldStem = Stem(y);
            var newStem = Stem(x);
            if (oldStem != newStem) bits.Add("题干「" + Snip(oldStem) + "」→「" + Snip(newStem) + "」");
            else if (BlockSig(x) != BlockSig(y)) bits.Add("正文");
            if (x.Do != y.Do) bits.Add("学生做「" + Snip(x.Do) + "」");
            if (x.Reveal.Count != y.Reveal.Count ||
                string.Join("|", x.Reveal.Select(r => r.Content)) != string.Join("|", y.Reveal.Select(r => r.Content)))
            {
                var detail = "揭示 " + y.Reveal.Count + "→" + x.Reveal.Count + " 条";
                var k = 0;
                while (k < Math.Min(y.Reveal.Count, x.Reveal.Count) && y.Reveal[k].Content == x.Reveal[k].Content) k++;
                if (k < x.Reveal.Count) detail += "，第" + (k + 1) + "条「" + Snip(x.Reveal[k].Content) + "」";
                else if (k < y.Reveal.Count) detail += "，删掉第" + (k + 1) + "条";
                bits.Add(detail);
            }
            if (Math.Abs(x.Minutes - y.Minutes) > 0.01) bits.Add("分钟 " + y.Minutes.ToString("0.#") + "→" + x.Minutes.ToString("0.#"));
            if (x.Type != y.Type) bits.Add("页型 " + (y.Type ?? "") + "→" + (x.Type ?? ""));
            if ((x.Widget?.Kind ?? "") != (y.Widget?.Kind ?? ""))
                bits.Add("交互 " + (y.Widget?.Kind ?? "无") + "→" + (x.Widget?.Kind ?? "无"));
            var hasGeo = x.Blocks.Any(bl => bl.Type == "geo");
            if (hasGeo != y.Blocks.Any(bl => bl.Type == "geo")) bits.Add(hasGeo ? "加了几何" : "去掉几何");
            if (x.Items.Count != y.Items.Count) bits.Add("条目 " + y.Items.Count + "→" + x.Items.Count);
            if (x.Steps.Count != y.Steps.Count) bits.Add("流程 " + y.Steps.Count + "→" + x.Steps.Count + " 步");
            if (x.CardGrid.Count != y.CardGrid.Count) bits.Add("卡片 " + y.CardGrid.Count + "→" + x.CardGrid.Count + " 张");
            // 卡片小图（cards[].geo）：增删一张图、改点坐标 / 图元 / 标注都要让老师看得见
            var ga = y.CardGrid.Count(c => c.Geo is not null);
            var gb = x.CardGrid.Count(c => c.Geo is not null);
            if (ga != gb) bits.Add("卡片配图 " + ga + "→" + gb + " 张");
            else if (gb > 0 && CardGeoSig(x) != CardGeoSig(y)) bits.Add("卡片配图");
            // 外部教具（包间）：加 / 删 / 换文件都让老师看得见
            var ea = y.Embed?.Src ?? "";
            var eb = x.Embed?.Src ?? "";
            if (ea != eb) bits.Add(eb.Length == 0 ? "去掉包间" : (ea.Length == 0 ? "加包间" : "换包间"));
            if (x.Footer != y.Footer) bits.Add("结论「" + Snip(x.Footer) + "」");
            if (bits.Count > 0) changed.Add("改《" + x.Title + "》：" + string.Join("；", bits));
        }
        sb.Append($"+{added.Count} −{removed.Count} 改{changed.Count}");
        foreach (var x in added) sb.Append($"\n+ 《{x.Title}》（{x.Type} · {x.Minutes:0.#} 分钟）");
        foreach (var x in removed) sb.Append($"\n− 《{x.Title}》");
        foreach (var c in changed) sb.Append('\n' + c);
        return sb.ToString();
    }

    private static string BlockSig(WholeSlide s) =>
        string.Join("\u0001", s.Blocks.Select(b => b.Type + "\u0002" + b.Text + "\u0003" + string.Join("\u0004", b.Items)));

    /// <summary>卡片小图的形状签名：只比看得见的东西（点名 / 坐标 / 图元类型 / 半径 / 标注）。</summary>
    private static string CardGeoSig(WholeSlide s) =>
        string.Join("\u0001", s.CardGrid.Select(c => c.Geo is null ? "-" :
            c.Head + "\u0002" +
            string.Join("\u0003", c.Geo.Shapes.Select(sh =>
                sh.Type + "|" + string.Join(",", sh.Names) + "|" + string.Join(",", sh.Labels) + "|" +
                string.Join(";", sh.Pts.Select(p => string.Join(",", p))) + "|" + sh.Center + "|" + sh.R + "|" +
                sh.FromDeg + "|" + sh.ToDeg + "|" +
                string.Join(",", sh.LabelDx) + "|" + string.Join(",", sh.LabelDy))) +
            "\u0004" + string.Join("\u0005", c.Geo.Marks.Select(m => m.Type + "," + m.At + "," + m.From + "," + m.To +
                "," + m.LabelDx + "," + m.LabelDy))));

    private static string Snip(string s)
    {
        s = string.Join(" ", s.Split(new[] { '\r', '\n', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries));
        return s.Length <= 30 ? s : s[..30] + "…";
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