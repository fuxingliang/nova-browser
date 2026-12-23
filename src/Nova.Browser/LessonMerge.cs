using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser;

/// <summary>一处合并冲突：同一字段同时被 yaml（新版）和老师（旧 sidecar）修改。</summary>
public sealed class MergeConflict
{
    /// <summary>冲突归属页（用于按页让老师选择）；整课 / 环节属性为 "全局"。</summary>
    public string PageKey { get; set; } = "全局";
    public string PageTitle { get; set; } = "整课 / 环节属性";
    /// <summary>人类可读的字段名（如「正文·文字」「揭示·内容」）。</summary>
    public string Field { get; set; } = "";
    public string OldPreview { get; set; } = "";
    public string NewPreview { get; set; } = "";
}

/// <summary>冲突选择：按冲突页决定用 yaml 还是保留老师修改（只作用于真正冲突的字段）。</summary>
public sealed class MergeChoice
{
    public bool AllUseYaml { get; set; }
    public HashSet<string> UseYamlPages { get; set; } = new(StringComparer.Ordinal);
    public bool UseYaml(MergeConflict c) => AllUseYaml || UseYamlPages.Contains(c.PageKey);
}

/// <summary>合并结果：课件 + 冲突列表 + 是否确实合并了老师修改。</summary>
public sealed class MergeOutcome
{
    public WholeLesson Lesson { get; init; } = new();
    public List<MergeConflict> Conflicts { get; init; } = [];
    public bool TeacherEdited { get; init; }
}

/// <summary>
/// 课件编辑保留：sidecar 里的 lesson JSON 是课件唯一真源，lesson.yaml 是作者侧源。
/// 重新按 yaml 装配 / 外部 yaml 升级 / 模型修订时，用「三方合并」把老师的修改保留下来：
///   base  = 上一次 yaml 装配出的课件（没有老师修改的基线）
///   old   = sidecar 里当前（可能被老师编辑过）的课件
///   fresh = 新 yaml 装配出的课件
/// 规则：老师没改过的字段用 fresh（yaml 更新生效）；yaml 没改过的字段保留 old（老师修改不丢）；
/// 双方都改了的字段记为「冲突」，默认保留 old，也可由 MergeChoice 按页指定用 yaml。
/// 编辑器产物（free / layout / layoutMode / canvasPos / columns 等）在 base 与 fresh 里都不存在，天然保留。
/// </summary>
public static class LessonMerge
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>从课件路径读 sidecar 里的结构化 lesson（没有 sidecar 时退回 HTML 内嵌数据）。</summary>
    public static WholeLesson? LoadFromSidecar(string htmlPath)
    {
        try
        {
            var sidecar = Path.ChangeExtension(htmlPath, ".json");
            if (File.Exists(sidecar))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(sidecar, Encoding.UTF8));
                var raw = doc.RootElement.TryGetProperty("lesson", out var les) ? les : doc.RootElement;
                if (raw.ValueKind == JsonValueKind.Object)
                    return JsonSerializer.Deserialize<WholeLesson>(raw.GetRawText(), JsonOpts);
            }
            if (File.Exists(htmlPath))
                return WholeLessonHtml.LessonFromEmbeddedHtml(File.ReadAllText(htmlPath, Encoding.UTF8));
        }
        catch { /* 读不出按无旧课件处理 */ }
        return null;
    }

    /// <summary>读 sidecar 里的 sources 快照（修订 / 模型重写时保留它，外部 yaml 升级仍能检测与合并）。</summary>
    public static JsonNode? ReadSidecarSources(string htmlPath)
    {
        try
        {
            var sidecar = Path.ChangeExtension(htmlPath, ".json");
            if (!File.Exists(sidecar)) return null;
            if (JsonNode.Parse(File.ReadAllText(sidecar, Encoding.UTF8)) is JsonObject root &&
                root["sources"] is JsonNode src)
                return src.DeepClone();
        }
        catch { /* 读不到按无来源 */ }
        return null;
    }

    /// <summary>读 sidecar 里记录的「上一次装配用的 lesson.yaml」快照与路径（没有返回空串）。</summary>
    public static string ReadSidecarYaml(string htmlPath, out string yamlPath)
    {
        yamlPath = "";
        try
        {
            var sidecar = Path.ChangeExtension(htmlPath, ".json");
            if (!File.Exists(sidecar)) return "";
            if (JsonNode.Parse(File.ReadAllText(sidecar, Encoding.UTF8)) is not JsonObject root) return "";
            var src = DeckSources.FromJson(root["sources"]);
            yamlPath = src.YamlPath;
            return src.YamlText;
        }
        catch { return ""; }
    }

    /// <summary>从 lesson.yaml 重建一份与原始装配结果一致的基线/新课件（含 DeriveAll / Check / Normalize / CompileSteps）。</summary>
    public static WholeLesson? Rebuild(string yaml, string title, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(yaml)) return null;
        WholeLesson? lesson;
        try { lesson = DeckPlan.BuildLessonFromYaml(yaml, title, baseDir); }
        catch { return null; }
        if (lesson is null || lesson.Cycles.Count == 0) return null;
        Finalize(lesson);
        return lesson;
    }

    /// <summary>
    /// 把课件整理到「可直接合并比较」的终态（与装配保存时一致）：
    /// DeriveAll → Check（结构修复）→ Normalize → CompileSteps。幂等，可重复调用。
    /// </summary>
    public static void Finalize(WholeLesson lesson)
    {
        try { DeckPlan.DeriveAll(lesson); } catch { /* 结构异常不挡合并 */ }
        try { DeckPlan.Check(lesson, trustPlan: true); } catch { /* 校验只做修复性整理 */ }
        try { WholeLessonHtml.Normalize(lesson); } catch { /* 同上 */ }
        try { DeckPlan.CompileSteps(lesson); } catch { /* 同上 */ }
    }

    /// <summary>只分析冲突（内部按默认保留老师跑一遍合并，结果丢弃）。</summary>
    public static List<MergeConflict> FindConflicts(WholeLesson oldEdited, WholeLesson fresh, string oldYaml, string baseDir)
        => RunMerge(oldEdited, fresh, oldYaml, baseDir, null).Conflicts;

    /// <summary>
    /// 本次合并后仍「保留老师、跳过 yaml 更新」的冲突记录（写进 sidecar，课件库显示角标提醒）；
    /// 全部按 yaml 处理或没有冲突时返回 null（清除旧标记）。
    /// </summary>
    public static JsonNode? PendingNode(IReadOnlyList<MergeConflict> conflicts, MergeChoice? choice)
    {
        var kept = conflicts.Where(c => choice?.UseYaml(c) != true).ToList();
        if (kept.Count == 0) return null;
        var o = new JsonObject
        {
            ["count"] = kept.Count,
            ["at"] = DateTime.Now.ToString("o"),
        };
        var pages = new JsonArray();
        foreach (var p in kept.Select(c => c.PageKey).Distinct())
            pages.Add(p);
        o["pages"] = pages;
        var fields = new JsonArray();
        foreach (var f in kept.Select(c => c.Field).Distinct().Take(10))
            fields.Add(f);
        o["fields"] = fields;
        return o;
    }

    /// <summary>三方合并：choice 为空时冲突默认保留老师；指定 choice 时冲突按页采用 yaml。</summary>
    public static WholeLesson MergeWithExisting(WholeLesson oldEdited, WholeLesson fresh, string oldYaml, string baseDir,
        out bool merged, MergeChoice? choice = null)
    {
        var outcome = RunMerge(oldEdited, fresh, oldYaml, baseDir, choice);
        merged = outcome.TeacherEdited;
        return outcome.Lesson;
    }

    private static MergeOutcome RunMerge(WholeLesson oldEdited, WholeLesson fresh, string oldYaml, string baseDir, MergeChoice? choice)
    {
        Finalize(fresh);
        var baselineYaml = !string.IsNullOrWhiteSpace(oldYaml) ? oldYaml : DeckYaml.Write(oldEdited);
        var baseLesson = Rebuild(baselineYaml, oldEdited.Title, baseDir);
        if (baseLesson is not null)
        {
            // 图片 / 包间等外部资源文件可能已被改过：基线不能用「从磁盘重新读」的最新内容，
            // 否则 base 与 fresh 都变成新内容，合并会误判 yaml 没改而保留旧内嵌数据。
            RestoreBaselineAssets(baseLesson, oldEdited);
            var st = new MergeState { Choice = choice };
            var o = JsonSerializer.SerializeToNode(oldEdited, JsonOpts);
            var b = JsonSerializer.SerializeToNode(baseLesson, JsonOpts);
            var n = JsonSerializer.SerializeToNode(fresh, JsonOpts);
            var teacherEdited = o is not null && b is not null && !JsonNode.DeepEquals(o, b);
            if (o is not null && b is not null && n is not null)
            {
                var merged = Merge3(Val.Of(o), Val.Of(b), Val.Of(n), st, "全局", "");
                if (merged.Has && merged.Node is not null)
                {
                    try
                    {
                        var lesson = merged.Node.Deserialize<WholeLesson>(JsonOpts);
                        if (lesson is not null && lesson.Cycles.Count > 0)
                        {
                            if (teacherEdited) Finalize(lesson);
                            // 自由画布坐标按元素下标存（b:0 / r:1 / f:0）：yaml 增删 / 重排内容后，
                            // 按「同类型 + 内容相近 + 顺序」对齐新旧元素，把老师的版式搬到对应的新下标上
                            RemapMergedCanvasPos(oldEdited, lesson);
                            return new MergeOutcome { Lesson = lesson, Conflicts = st.Conflicts, TeacherEdited = teacherEdited };
                        }
                    }
                    catch { /* 反序列化失败走兜底 */ }
                }
            }
        }
        return new MergeOutcome { Lesson = PreserveEditorFields(oldEdited, fresh), Conflicts = [], TeacherEdited = true };
    }

    /// <summary>用旧课件里的外部资源内容覆盖基线（防止磁盘资源已更新让 base==fresh 误判）。</summary>
    private static void RestoreBaselineAssets(WholeLesson baseLesson, WholeLesson oldLesson)
    {
        var oldByTitle = new Dictionary<string, WholeSlide>(StringComparer.Ordinal);
        foreach (var s in oldLesson.Cycles.SelectMany(c => c.Slides))
        {
            var t = (s.Title ?? "").Trim();
            if (t.Length > 0 && !oldByTitle.ContainsKey(t)) oldByTitle[t] = s;
        }
        foreach (var s in baseLesson.Cycles.SelectMany(c => c.Slides))
        {
            var t = (s.Title ?? "").Trim();
            if (t.Length == 0 || !oldByTitle.TryGetValue(t, out var old)) continue;
            for (var i = 0; i < s.Figures.Count; i++)
            {
                var bf = s.Figures[i];
                var of = old.Figures.FirstOrDefault(f => string.Equals((f.Src ?? "").Trim(), (bf.Src ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
                if (of is null && old.Figures.Count == s.Figures.Count) of = old.Figures[i];
                if (of is not null && of.Data.Length > 0) bf.Data = of.Data;
            }
            if (s.Embed is { } be && old.Embed is { } oe &&
                string.Equals((be.Src ?? "").Trim(), (oe.Src ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            {
                if (oe.Html.Length > 0) be.Html = oe.Html;
                if (oe.BaseDir.Length > 0) be.BaseDir = oe.BaseDir;
            }
        }
    }

    /// <summary>
    /// 没有基线时的兜底：只把「编辑器产物」（自由图形 / 自由图片 / 调序 / 画布坐标 /
    /// 封面字号 / 各类元素的步号字号字体）从旧课件拷到新课件，正文内容仍以新 yaml 为准。
    /// </summary>
    public static WholeLesson PreserveEditorFields(WholeLesson oldEdited, WholeLesson fresh)
    {
        if (oldEdited.CoverScales.Count > 0) fresh.CoverScales = new Dictionary<string, double>(oldEdited.CoverScales);
        var oldByTitle = new Dictionary<string, WholeSlide>(StringComparer.Ordinal);
        foreach (var s in oldEdited.Cycles.SelectMany(c => c.Slides))
            if (!string.IsNullOrWhiteSpace(s.Title) && !oldByTitle.ContainsKey(s.Title)) oldByTitle[s.Title] = s;
        foreach (var s in fresh.Cycles.SelectMany(c => c.Slides))
        {
            if (string.IsNullOrWhiteSpace(s.Title) || !oldByTitle.TryGetValue(s.Title, out var o)) continue;
            if (o.Free.Count > 0) s.Free = o.Free.Select(CloneFree).ToList();
            if (o.Layout.Count > 0) s.Layout = [.. o.Layout];
            if (o.LayoutMode.Length > 0) s.LayoutMode = o.LayoutMode;
            if (o.CanvasPos.Count > 0)
                s.CanvasPos = o.CanvasPos.ToDictionary(kv => kv.Key, kv => new WholeCanvasBox
                {
                    X = kv.Value.X, Y = kv.Value.Y, W = kv.Value.W, H = kv.Value.H,
                    Rot = kv.Value.Rot, Z = kv.Value.Z, Locked = kv.Value.Locked,
                });
            s.ItemsStep = o.ItemsStep; s.ItemsScale = o.ItemsScale; s.ItemsFont = o.ItemsFont;
            s.CompareStep = o.CompareStep; s.CompareScale = o.CompareScale; s.CompareFont = o.CompareFont;
            s.FooterStep = o.FooterStep; s.FooterScale = o.FooterScale; s.FooterFont = o.FooterFont;
            s.StepsStep = o.StepsStep; s.StepsScale = o.StepsScale; s.StepsFont = o.StepsFont;
            s.CardGridStep = o.CardGridStep; s.CardGridScale = o.CardGridScale; s.CardGridFont = o.CardGridFont;
            s.TableStep = o.TableStep; s.TableScale = o.TableScale; s.TableFont = o.TableFont;
            s.DistributeStep = o.DistributeStep; s.DistributeScale = o.DistributeScale; s.DistributeFont = o.DistributeFont;
            s.ErrorPairStep = o.ErrorPairStep; s.ErrorPairScale = o.ErrorPairScale; s.ErrorPairFont = o.ErrorPairFont;
            s.MoveVisualStep = o.MoveVisualStep;
            s.WidgetStep = o.WidgetStep;
            if (s.Figures.Count == o.Figures.Count)
                for (var i = 0; i < s.Figures.Count; i++)
                {
                    s.Figures[i].Step = o.Figures[i].Step;
                    s.Figures[i].AfterBlock = o.Figures[i].AfterBlock;
                    if (s.Figures[i].Data.Length == 0) s.Figures[i].Data = o.Figures[i].Data;
                }
            if (s.Embed is { } ne && o.Embed is { } oe)
            {
                ne.Step = oe.Step;
                ne.AfterBlock = oe.AfterBlock;
                if (ne.Html.Length == 0) { ne.Html = oe.Html; ne.BaseDir = oe.BaseDir; }
            }
            if (s.Blocks.Count == o.Blocks.Count)
                for (var i = 0; i < s.Blocks.Count; i++)
                {
                    s.Blocks[i].Scale = o.Blocks[i].Scale;
                    s.Blocks[i].Font = o.Blocks[i].Font;
                    s.Blocks[i].Color = o.Blocks[i].Color;
                }
            if (s.Reveal.Count == o.Reveal.Count)
                for (var i = 0; i < s.Reveal.Count; i++)
                {
                    s.Reveal[i].Step = o.Reveal[i].Step;
                    s.Reveal[i].Scale = o.Reveal[i].Scale;
                    s.Reveal[i].Font = o.Reveal[i].Font;
                    s.Reveal[i].Color = o.Reveal[i].Color;
                }
        }
        RemapMergedCanvasPos(oldEdited, fresh);
        return fresh;
    }

    // ── 画布版式对齐：把旧课件的 canvasPos 下标键搬到合并后课件对应元素的新下标上 ──
    private static void RemapMergedCanvasPos(WholeLesson oldLesson, WholeLesson newLesson)
    {
        var oldAll = oldLesson.Cycles.SelectMany(c => c.Slides).ToList();
        var newAll = newLesson.Cycles.SelectMany(c => c.Slides).ToList();
        if (oldAll.Count == 0 || newAll.Count == 0) return;
        var oldByTitle = new Dictionary<string, Queue<WholeSlide>>(StringComparer.Ordinal);
        foreach (var s in oldAll)
        {
            var t = (s.Title ?? "").Trim();
            if (t.Length == 0) continue;
            if (!oldByTitle.TryGetValue(t, out var q)) oldByTitle[t] = q = new Queue<WholeSlide>();
            q.Enqueue(s);
        }
        for (var i = 0; i < newAll.Count; i++)
        {
            var ns = newAll[i];
            if (ns.CanvasPos.Count == 0) continue;
            WholeSlide? os = null;
            var t = (ns.Title ?? "").Trim();
            if (t.Length > 0 && oldByTitle.TryGetValue(t, out var q) && q.Count > 0) os = q.Dequeue();
            if (os is null && oldAll.Count == newAll.Count) os = oldAll[i];
            if (os is null || os.CanvasPos.Count == 0) continue;
            var bm = AlignBlocks(os.Blocks, ns.Blocks);
            var rm = AlignReveals(os.Reveal, ns.Reveal);
            var fm = AlignFigures(os.Figures, ns.Figures);
            var outPos = new Dictionary<string, WholeCanvasBox>(StringComparer.Ordinal);
            foreach (var kv in ns.CanvasPos)
            {
                var parts = kv.Key.Split('+');
                var mapped = new string[parts.Length];
                var ok = true;
                for (var k = 0; k < parts.Length; k++)
                {
                    var mp = RemapCanvasPart(parts[k], bm, rm, fm);
                    if (mp is null) { ok = false; break; }
                    mapped[k] = mp;
                }
                if (!ok) continue;
                outPos[string.Join("+", mapped)] = kv.Value;
            }
            ns.CanvasPos = outPos;
        }
    }

    private static string? RemapCanvasPart(string part, Dictionary<int, int> bm, Dictionary<int, int> rm, Dictionary<int, int> fm)
    {
        if (part.StartsWith("b:", StringComparison.Ordinal) && int.TryParse(part.AsSpan(2), out var bi))
            return bm.TryGetValue(bi, out var nb) ? "b:" + nb : null;
        if (part.StartsWith("r:", StringComparison.Ordinal) && int.TryParse(part.AsSpan(2), out var ri))
            return rm.TryGetValue(ri, out var nr) ? "r:" + nr : null;
        if (part.StartsWith("f:", StringComparison.Ordinal) && int.TryParse(part.AsSpan(2), out var fi))
            return fm.TryGetValue(fi, out var nf) ? "f:" + nf : null;
        return part;   // task / hint2 / x:* / embed / widget / cv:* / dst-* 等按 key 直接稳定
    }

    private static Dictionary<int, int> AlignBlocks(IReadOnlyList<WholeBlock> oldList, IReadOnlyList<WholeBlock> newList)
    {
        var oSig = oldList.Select(BlockSig).ToList();
        var nSig = newList.Select(BlockSig).ToList();
        var oType = oldList.Select(BlockType).ToList();
        var nType = newList.Select(BlockType).ToList();
        return AlignSequences(oType, oSig, nType, nSig);
    }

    private static Dictionary<int, int> AlignReveals(IReadOnlyList<WholeReveal> oldList, IReadOnlyList<WholeReveal> newList)
    {
        var oType = oldList.Select(_ => "reveal").ToList();
        var nType = newList.Select(_ => "reveal").ToList();
        var oSig = oldList.Select(r => (r.Content ?? "").Trim()).ToList();
        var nSig = newList.Select(r => (r.Content ?? "").Trim()).ToList();
        return AlignSequences(oType, oSig, nType, nSig);
    }

    private static Dictionary<int, int> AlignFigures(IReadOnlyList<WholeFigure> oldList, IReadOnlyList<WholeFigure> newList)
    {
        var oType = oldList.Select(_ => "figure").ToList();
        var nType = newList.Select(_ => "figure").ToList();
        var oSig = oldList.Select(f => (f.Src ?? "").Trim() + "|" + (f.Caption ?? "").Trim()).ToList();
        var nSig = newList.Select(f => (f.Src ?? "").Trim() + "|" + (f.Caption ?? "").Trim()).ToList();
        return AlignSequences(oType, oSig, nType, nSig);
    }

    private static string BlockType(WholeBlock b) => (b.Type ?? "text").Trim().ToLowerInvariant();

    private static string BlockSig(WholeBlock b) =>
        BlockType(b) + "|" + (b.Text ?? "").Replace("\r", "").Replace("\n", "").Trim() + "|" +
        string.Join("\u0001", (b.Items ?? []).Select(x => (x ?? "").Trim())) + "|" +
        (b.Caption ?? "").Trim() + "|" + (b.Src ?? "").Trim();

    /// <summary>
    /// 顺序保持的对齐（Needleman–Wunsch）：同类型元素才配对，内容相同加权；
    /// 返回 旧下标 → 新下标。yaml 只是改文字时按位置对上；yaml 增删元素时对齐其余元素、不串位。
    /// </summary>
    private static Dictionary<int, int> AlignSequences(IReadOnlyList<string> oType, IReadOnlyList<string> oSig,
        IReadOnlyList<string> nType, IReadOnlyList<string> nSig)
    {
        var map = new Dictionary<int, int>();
        var n = oType.Count; var m = nType.Count;
        if (n == 0 || m == 0) return map;
        var dp = new double[n + 1, m + 1];
        var take = new byte[n + 1, m + 1];   // 1 = 配对, 2 = 跳过 old, 3 = 跳过 new
        for (var i = 1; i <= n; i++){ dp[i, 0] = 0; take[i, 0] = 2; }
        for (var j = 1; j <= m; j++){ dp[0, j] = 0; take[0, j] = 3; }
        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                double score = -1;
                if (string.Equals(oType[i - 1], nType[j - 1], StringComparison.Ordinal))
                    score = string.Equals(oSig[i - 1], nSig[j - 1], StringComparison.Ordinal) ? 3.0 : 2.0;
                // 完全不同的页型（text ↔ image）也允许弱配对，避免整页内容大改时版式全丢
                else score = 0.2;
                var best = dp[i - 1, j]; var ch = (byte)2;
                if (dp[i, j - 1] > best){ best = dp[i, j - 1]; ch = 3; }
                if (dp[i - 1, j - 1] + score > best){ best = dp[i - 1, j - 1] + score; ch = 1; }
                dp[i, j] = best; take[i, j] = ch;
            }
        }
        var x = n; var y = m;
        while (x > 0 && y > 0)
        {
            var ch = take[x, y];
            if (ch == 1){ map[x - 1] = y - 1; x--; y--; }
            else if (ch == 2) x--;
            else y--;
        }
        return map;
    }

    private static WholeFreeElement CloneFree(WholeFreeElement f) => new()
    {
        Kind = f.Kind, X = f.X, Y = f.Y, W = f.W, H = f.H, Rot = f.Rot,
        Fill = f.Fill, Stroke = f.Stroke, StrokeW = f.StrokeW, Text = f.Text, Color = f.Color,
        Scale = f.Scale, Step = f.Step, Img = f.Img, Fit = f.Fit,
        CropX = f.CropX, CropY = f.CropY, CropW = f.CropW, CropH = f.CropH,
        Group = f.Group, Locked = f.Locked,
    };

    // ── JSON 三方合并 ──

    private readonly struct Val
    {
        public readonly bool Has;
        public readonly JsonNode? Node;
        private Val(bool has, JsonNode? node) { Has = has; Node = node; }
        public static Val Missing => new(false, null);
        public static Val Of(JsonNode? node) => new(true, node);
    }

    private sealed class MergeState
    {
        public MergeChoice? Choice;
        public List<MergeConflict> Conflicts = [];
    }

    private static bool Same(Val a, Val b)
    {
        if (a.Has != b.Has) return false;
        if (!a.Has) return true;
        return JsonNode.DeepEquals(a.Node, b.Node);
    }

    private static bool TryGetProp(JsonNode? node, string name, out JsonNode? child)
    {
        child = null;
        if (node is not JsonObject obj) return false;
        foreach (var kv in obj)
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                child = kv.Value;
                return true;
            }
        return false;
    }

    private static bool HasProp(JsonNode? node, string name) => TryGetProp(node, name, out _);

    private static string StrOf(JsonNode? node, string key) =>
        TryGetProp(node, key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s ?? "" : "";

    private static Val Get(JsonNode? node, string key) =>
        TryGetProp(node, key, out var child) ? Val.Of(child) : Val.Missing;

    private static Val At(JsonNode? node, int i) =>
        node is JsonArray a && i >= 0 && i < a.Count ? Val.Of(a[i]) : Val.Missing;

    private static Val Merge3(Val o, Val b, Val n, MergeState st, string pageKey, string path)
    {
        // 老师没改过 → 用新 yaml 的结果
        if (Same(o, b)) return n;
        // yaml 没改过 → 保留老师的修改
        if (Same(b, n)) return o;
        if (Same(o, n)) return o;

        // 双方都改了：对象按字段递归
        if (o.Node is JsonObject oo && b.Node is JsonObject bo && n.Node is JsonObject no)
        {
            var slide = IsSlideObject(oo) || IsSlideObject(bo) || IsSlideObject(no);
            var childPage = pageKey;
            var basePath = path;
            if (slide)
            {
                var title = StrOf(oo, "Title");
                if (title.Length == 0) title = StrOf(no, "Title");
                if (title.Length == 0) title = StrOf(bo, "Title");
                if (title.Length > 0) childPage = title.Trim();
                basePath = "";
            }
            var res = new JsonObject();
            var keys = new List<string>();
            void AddKeys(JsonObject? obj)
            {
                if (obj is null) return;
                foreach (var kv in obj)
                    if (!keys.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) keys.Add(kv.Key);
            }
            AddKeys(oo);
            AddKeys(no);
            AddKeys(bo);
            foreach (var k in keys)
            {
                var cp = basePath.Length == 0 ? k : basePath + "." + k;
                var cv = Merge3(Get(o.Node, k), Get(b.Node, k), Get(n.Node, k), st, childPage, cp);
                if (cv.Has) res[k] = cv.Node?.DeepClone();
            }
            return Val.Of(res);
        }

        // 数组：有唯一键（slides 的 title / 带 id 的对象）按 key 对齐，否则按下标对齐（双方改同一项才冲突）
        if (o.Node is JsonArray oa && b.Node is JsonArray ba && n.Node is JsonArray na)
            return Val.Of(MergeArray(oa, ba, na, st, pageKey, path));

        // 标量 / 类型 / 增删冲突：记录冲突，按页面选择采用 yaml 或老师
        return Conflict(st, pageKey, path, o, n);
    }

    private static bool IsSlideObject(JsonNode? node) =>
        node is JsonObject && ((HasProp(node, "Blocks") && HasProp(node, "Reveal")) || HasProp(node, "Do"));

    private static Val Conflict(MergeState st, string pageKey, string path, Val o, Val n)
    {
        var c = new MergeConflict
        {
            PageKey = string.IsNullOrWhiteSpace(pageKey) ? "全局" : pageKey,
            PageTitle = string.IsNullOrWhiteSpace(pageKey) || pageKey == "全局" ? "整课 / 环节属性" : pageKey,
            Field = DescribePath(path),
            OldPreview = Preview(o),
            NewPreview = Preview(n),
        };
        st.Conflicts.Add(c);
        var pick = st.Choice?.UseYaml(c) == true ? n : o;
        return pick.Has ? Val.Of(pick.Node?.DeepClone()) : Val.Missing;
    }

    private static string Preview(Val v)
    {
        if (!v.Has) return "（无 / 已删除）";
        if (v.Node is null) return "（空）";
        if (v.Node is JsonValue jv)
        {
            if (jv.TryGetValue<string>(out var s))
            {
                s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                return s.Length <= 26 ? s : s[..26] + "…";
            }
            return jv.ToJsonString();
        }
        if (v.Node is JsonArray a) return $"列表（{a.Count} 项）";
        if (v.Node is JsonObject) return "整块内容";
        return "…";
    }

    private static readonly Dictionary<string, string> FieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Title"] = "标题", ["Label"] = "环节名", ["Minutes"] = "分钟", ["Duration"] = "课时",
        ["Grade"] = "年级", ["Subject"] = "学科", ["Textbook"] = "教材", ["Chapter"] = "章节",
        ["Brand"] = "封面品牌", ["Edition"] = "封面版本", ["LessonNo"] = "封面节号",
        ["LessonName"] = "封面课题", ["Period"] = "封面课时", ["Org"] = "封面单位",
        ["CoverWatermark"] = "封面水印", ["CoverVariant"] = "封面版式",
        ["Do"] = "学生做", ["Type"] = "页型", ["Stem"] = "题干", ["Core"] = "核心页", ["Cut"] = "删减",
        ["Blocks"] = "正文", ["Reveal"] = "揭示", ["Items"] = "并列条目", ["Compare"] = "对比卡",
        ["CardGrid"] = "卡片网格", ["Steps"] = "流程条", ["Table"] = "表格", ["Footer"] = "结论条",
        ["Figures"] = "插图", ["Embed"] = "包间", ["Distribute"] = "分配律", ["ErrorPair"] = "易错对比卡",
        ["MoveVisual"] = "搬家图", ["Widget"] = "交互件", ["Notes"] = "教师提示",
        ["Text"] = "文字", ["Content"] = "内容", ["Body"] = "正文", ["Head"] = "小标题", ["Rows"] = "行",
        ["Note"] = "说明", ["Src"] = "资源路径", ["Data"] = "图片", ["Html"] = "教具正文",
        ["Caption"] = "图注", ["Layout"] = "布局", ["Step"] = "步号", ["Scale"] = "字号", ["Font"] = "字体",
        ["Color"] = "颜色", ["BoxCaption"] = "框题", ["Formula"] = "公式", ["Result"] = "结果",
        ["On"] = "绑定对象", ["Answer"] = "答案",
    };

    private static string DescribePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "内容";
        var parts = path.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => FieldNames.TryGetValue(p, out var cn) ? cn : p);
        return string.Join("·", parts);
    }

    private static JsonArray MergeArray(JsonArray oa, JsonArray ba, JsonArray na, MergeState st, string pageKey, string path)
    {
        if (IsCycleArray(oa, ba, na)) return MergeCycles(oa, ba, na, st);
        var key = DetectKey(oa, ba, na);
        if (key is not null) return MergeKeyed(oa, ba, na, key, st, pageKey, path);

        // 下标对齐：逐项走三方合并（追加/删除/编辑都能区分；同一项双方都改才记冲突）
        var max = Math.Max(oa.Count, Math.Max(ba.Count, na.Count));
        var res = new JsonArray();
        for (var i = 0; i < max; i++)
        {
            var cv = Merge3(At(oa, i), At(ba, i), At(na, i), st, pageKey, path);
            if (cv.Has) res.Add(cv.Node?.DeepClone());
        }
        return res;
    }

    private sealed class CycleSlot
    {
        public JsonNode? Old;
        public JsonNode? Base;
        public JsonNode? New;
    }

    private static bool IsCycleArray(params JsonArray[] arrays)
    {
        var any = false;
        foreach (var arr in arrays)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject || !TryGetProp(item, "Slides", out var sl) || sl is not JsonArray) return false;
                any = true;
            }
        }
        return any;
    }

    private static HashSet<string> SlideTitles(JsonNode? cycle)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (TryGetProp(cycle, "Slides", out var node) && node is JsonArray arr)
            foreach (var it in arr)
            {
                var t = StrOf(it, "Title");
                if (t.Length > 0) set.Add(t);
            }
        return set;
    }

    private static bool SharesTitle(JsonNode? a, JsonNode? b)
    {
        var x = SlideTitles(a);
        if (x.Count == 0) return false;
        foreach (var t in SlideTitles(b))
            if (x.Contains(t)) return true;
        return false;
    }

    private static JsonArray MergeCycles(JsonArray oa, JsonArray ba, JsonArray na, MergeState st)
    {
        var slots = new List<CycleSlot>();
        foreach (var b in ba) slots.Add(new CycleSlot { Base = b });

        var pendingOld = new List<JsonNode>();
        foreach (var o in oa)
        {
            var label = StrOf(o, "Label");
            var slot = label.Length > 0
                ? slots.FirstOrDefault(s => s.Old is null && StrOf(s.Base, "Label") == label)
                : null;
            if (slot is not null) slot.Old = o;
            else if (o is not null) pendingOld.Add(o);
        }
        foreach (var o in pendingOld)
        {
            var slot = slots.FirstOrDefault(s => s.Old is null && SharesTitle(s.Base, o));
            if (slot is not null) slot.Old = o;
            else slots.Add(new CycleSlot { Old = o });
        }

        foreach (var n in na)
        {
            var label = StrOf(n, "Label");
            var slot = label.Length > 0
                ? slots.FirstOrDefault(s => s.New is null &&
                    (StrOf(s.Base, "Label") == label || StrOf(s.Old, "Label") == label))
                : null;
            if (slot is null)
                slot = slots.FirstOrDefault(s => s.New is null && (SharesTitle(s.Base, n) || SharesTitle(s.Old, n)));
            if (slot is not null) slot.New = n;
            else slots.Add(new CycleSlot { New = n });
        }

        var ordered = new List<CycleSlot>();
        foreach (var o in oa)
        {
            var slot = slots.FirstOrDefault(s => ReferenceEquals(s.Old, o));
            if (slot is not null && !ordered.Contains(slot)) ordered.Add(slot);
        }
        foreach (var s in slots)
            if (!ordered.Contains(s)) ordered.Add(s);

        var res = new JsonArray();
        foreach (var s in ordered)
        {
            var cv = Merge3(
                s.Old is null ? Val.Missing : Val.Of(s.Old),
                s.Base is null ? Val.Missing : Val.Of(s.Base),
                s.New is null ? Val.Missing : Val.Of(s.New),
                st, "全局", "Cycles");
            if (cv.Has) res.Add(cv.Node?.DeepClone());
        }
        return res;
    }

    private static string? DetectKey(params JsonArray[] arrays)
    {
        foreach (var cand in new[] { "Title", "Id", "Label" })
        {
            var ok = true;
            var any = false;
            foreach (var arr in arrays)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in arr)
                {
                    if (item is not JsonObject) { ok = false; break; }
                    var s = StrOf(item, cand);
                    if (string.IsNullOrWhiteSpace(s) || !seen.Add(s)) { ok = false; break; }
                    any = true;
                }
                if (!ok) break;
            }
            if (ok && any) return cand;
        }
        return null;
    }

    private static JsonArray MergeKeyed(JsonArray oa, JsonArray ba, JsonArray na, string key, MergeState st, string pageKey, string path)
    {
        // 页 / 环节标题原位改名（页数不变、同一位置换了名字）时，按位置把新旧标题对齐到基线标题，
        // 避免「改名 = 删一页 + 加一页」导致老师改过的内容留在旧标题页、yaml 新内容变成重复页
        var oAlias = IsRenameKey(key) ? AliasToBase(ba, oa, key) : new Dictionary<string, string>();
        var nAlias = IsRenameKey(key) ? AliasToBase(ba, na, key) : new Dictionary<string, string>();

        var oMap = Remap(IndexByKey(oa, key), oAlias);
        var bMap = IndexByKey(ba, key);
        var nMap = Remap(IndexByKey(na, key), nAlias);

        var order = new List<string>();
        void AddOrder(JsonArray a, Dictionary<string, string> alias)
        {
            foreach (var it in a)
            {
                var s = StrOf(it, key);
                if (s.Length == 0) continue;
                if (alias.TryGetValue(s, out var c) && c.Length > 0) s = c;
                if (!order.Contains(s)) order.Add(s);
            }
        }
        AddOrder(oa, oAlias);
        AddOrder(na, nAlias);
        AddOrder(ba, new Dictionary<string, string>());
        var res = new JsonArray();
        foreach (var k in order)
        {
            // slides 按 title 对齐时，冲突归属页用该页标题
            var keyPage = string.Equals(key, "Title", StringComparison.OrdinalIgnoreCase) && k.Trim().Length > 0 ? k.Trim() : pageKey;
            var cv = Merge3(
                oMap.TryGetValue(k, out var oe) ? Val.Of(oe) : Val.Missing,
                bMap.TryGetValue(k, out var be) ? Val.Of(be) : Val.Missing,
                nMap.TryGetValue(k, out var ne) ? Val.Of(ne) : Val.Missing,
                st, keyPage, path);
            if (cv.Has) res.Add(cv.Node?.DeepClone());
        }
        return res;
    }

    private static bool IsRenameKey(string key) =>
        string.Equals(key, "Title", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "Label", StringComparison.OrdinalIgnoreCase);

    /// <summary>若 arr 与 base 数量相同、某个位置只是名字换了一个且双方都不认识对方的名字，则视为原位改名。</summary>
    private static Dictionary<string, string> AliasToBase(JsonArray ba, JsonArray arr, string key)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var bKeys = new List<string>();
        var aKeys = new List<string>();
        foreach (var it in ba) bKeys.Add(StrOf(it, key));
        foreach (var it in arr) aKeys.Add(StrOf(it, key));
        if (bKeys.Count != aKeys.Count || bKeys.Count == 0) return map;
        var bSet = new HashSet<string>(bKeys, StringComparer.Ordinal);
        var aSet = new HashSet<string>(aKeys, StringComparer.Ordinal);
        for (var i = 0; i < aKeys.Count; i++)
        {
            if (aKeys[i].Length == 0 || bKeys[i].Length == 0) continue;
            if (string.Equals(aKeys[i], bKeys[i], StringComparison.Ordinal)) continue;
            if (bSet.Contains(aKeys[i]) || aSet.Contains(bKeys[i])) continue;
            map[aKeys[i]] = bKeys[i];
        }
        return map;
    }

    private static Dictionary<string, JsonNode?> Remap(Dictionary<string, JsonNode?> map, Dictionary<string, string> alias)
    {
        if (alias.Count == 0) return map;
        var outMap = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var kv in map)
        {
            var k = alias.TryGetValue(kv.Key, out var c) && c.Length > 0 ? c : kv.Key;
            if (!outMap.ContainsKey(k)) outMap[k] = kv.Value;
        }
        return outMap;
    }

    private static Dictionary<string, JsonNode?> IndexByKey(JsonArray arr, string key)
    {
        var map = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var it in arr)
        {
            var s = StrOf(it, key);
            if (s.Length == 0) continue;
            if (!map.ContainsKey(s)) map[s] = it;
        }
        return map;
    }
}
