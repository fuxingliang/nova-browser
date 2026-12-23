using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Nova.Browser;

public static partial class DeckPlan
{
    public static List<string> BudgetWarnings(WholeLesson lesson)
    {
        var crowded = new List<string>();
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
        {
            var est = string.IsNullOrWhiteSpace(s.Do) ? 0 : 31;
            foreach (var b in s.Blocks ?? [])
            {
                var len = (b.Text ?? "").Length + string.Join("", b.Items ?? []).Length;
                if (b.Type == "geo" || b.Type is "image" or "video" or "audio") est += 260;
                else est += (len / 26 + 1) * 45;
            }
            if (s.Widget is not null) est += 279;
            foreach (var f in s.Figures)
                if (f.Layout is "top" or "bottom") est += 300;
            // 外部教具（包间）：上下排占一整块；左右排与题干并排
            if (s.Embed is not null) est += s.Embed.Layout is "top" or "bottom" ? 340 : 240;
            // 并列条目：单条 42px + 间距 10px（和播放页 .ilist 的实际行高一致）
            foreach (var it in s.Items) est += ((it ?? "").Length / 30 + 1) * 42 + 10;
            // 对比卡：两张并排 ≈ 两卡较高者 + 底部结论条
            if (s.Compare.Count >= 2)
            {
                var tallest = s.Compare.Take(2).Max(c =>
                    60 + ((c.Body ?? "").Length / 26 + 1) * 36 +
                    c.Rows.Sum(r => ((r ?? "").Length / 26 + 1) * 30) +
                    (c.Formula.Length > 0 ? 56 : 0) + (c.Result.Length > 0 ? 40 : 0));
                est += tallest + (s.Footer.Length > 0 ? 60 : 0);
            }
            // 卡片网格：按「最高一张卡 × 行数」估（1–3 卡 1 行、4–8 卡 2 行）
            if (s.CardGrid.Count > 0)
            {
                var cgTallest = s.CardGrid.Take(8).Max(c =>
                    56 + ((c.Body ?? "").Length / 26 + 1) * 34 +
                    c.Rows.Sum(r => ((r ?? "").Length / 26 + 1) * 28) +
                    (c.Formula.Length > 0 ? 51 : 0) + (c.Result.Length > 0 ? 38 : 0) +
                    // 卡片小图：固定图区高度（CSS clamp 上限 132px）
                    (c.Geo is not null ? 132 : 0));
                var cgRows = s.CardGrid.Count <= 3 ? 1 : 2;
                est += cgTallest * cgRows + (cgRows - 1) * 14;
            }
            // 流程条：横向 2 步卡片 ≈356；纵向 v4 流水线 = (N+1) 行式子 + N 行动作，字号按步数递减
            if (s.Steps.Count >= 2)
            {
                if (s.StepsLayout == "horizontal")
                {
                    est += 356;
                }
                else
                {
                    var fs = s.Steps.Count >= 6 ? 28
                        : s.Steps.Count == 5 ? 31 : s.Steps.Count == 4 ? 34 : s.Steps.Count == 3 ? 37 : 42;
                    est += (int)((s.Steps.Count + 1) * fs * 1.45 + s.Steps.Count * fs * 0.72) + 12;
                }
            }
            // 分配律展开：三行 ≈92px，含 note ≈113px（与项数无关）
            if (s.Distribute is not null) est += s.Distribute.Note.Length > 0 ? 113 : 92;
            // 搬家图：两行方程（≈70 + 132 空隙）+ 定义框 + 依据条 ≈ 360px
            if (s.MoveVisual is not null) est += 360;
            // 易错对比卡：追问行 + 两张并排卡（各 head + 式子 + 错因）+ 底部铁律 ≈ 260px
            if (s.ErrorPair is not null)
                est += (s.ErrorPair.Question.Length > 0 ? 34 : 0) + 190 +
                       (s.ErrorPair.Foot.Length > 0 ? 60 : 0);
            // 表格：每行 56px 起（含表头）+ 表题 / 脚注；表格是题干的一部分，通常和题干同屏
            if (s.Table is not null && (s.Table.Head.Count > 0 || s.Table.Rows.Count > 0))
            {
                var trs = s.Table.Head.Count + s.Table.Rows.Count;
                est += trs * 56 + 16 +
                       (s.Table.Caption.Length > 0 ? 34 : 0) +
                       (s.Table.Note.Length > 0 ? 30 : 0);
            }
            // 渲染器插件：C# 不执行 JS，按统一估值算（真实高度以播放页溢出角标为准）
            foreach (var _ in s.PluginTypes) est += 220;
            foreach (var r in s.Reveal) est += (r.Content ?? "").Length > 34 ? 70 : 50;
            est += 60;
            if (est > 800) crowded.Add($"{s.Title}(约{est}px)");
        }
        return crowded;
    }

    /// <summary>认知规范提示（灵犀《版式与视觉规范》§9 / §13-13，只提示、不进 Check）：
    /// 单页组件 ≤4（认知分块上限）、强调标记 ≤2、屏上不留整句讲解。</summary>
    public static List<string> CognitiveWarnings(WholeLesson lesson)
    {
        var notes = new List<string>();
        var all = lesson.Cycles.SelectMany(c => c.Slides).ToList();
        for (var i = 0; i < all.Count; i++)
        {
            var s = all[i];
            var name = $"第 {i + 1} 页「{s.Title}」";
            var comp = (s.Blocks ?? []).Count(b => b is not null && !string.IsNullOrWhiteSpace(b.Type))
                     + (s.Items.Count > 0 ? 1 : 0)
                     + (s.Compare.Count >= 2 ? 1 : 0)
                     + (s.CardGrid.Count > 0 ? 1 : 0)
                     + (s.Steps.Count >= 2 ? 1 : 0)
                     + (s.Distribute is not null ? 1 : 0)
                     + (s.Table is not null ? 1 : 0)
                     + (s.PluginTypes.Any() ? 1 : 0)
                     + (s.Widget is not null ? 1 : 0);
            if (comp > 4) notes.Add($"{name}有 {comp} 个组件（建议 ≤4，超过请拆页）");

            var body = string.Join("\n", (s.Blocks ?? []).Select(b =>
                           (b?.Text ?? "") + " " + string.Join(" ", b?.Items ?? [])))
                     + "\n" + string.Join("\n", s.Reveal.Select(r => r.Content ?? ""));
            var em = CountMark(body, "==") + CountMark(body, "**");
            if (em > 2) notes.Add($"{name}有 {em} 处强调标记（建议 ≤2）");

            foreach (var b in s.Blocks ?? [])
            {
                // 题干本来就是完整的一句话，不算「整句讲解」；只挑讲解 / 说明类的长段落
                if (b is null || string.Equals(b.Type, "problem", StringComparison.OrdinalIgnoreCase)) continue;
                var t = (b.Text ?? "").Trim();
                if (t.Length >= 60 && t.Contains('。'))
                {
                    notes.Add($"{name}有一段 {t.Length} 字的整句讲解（屏上只留式子 + 关键词，讲解靠嘴）");
                    break;
                }
            }
        }
        return notes;
    }

    private static int CountMark(string text, string mark)
    {
        var n = 0;
        for (var at = text.IndexOf(mark, StringComparison.Ordinal);
             at >= 0;
             at = text.IndexOf(mark, at + mark.Length, StringComparison.Ordinal))
            n++;
        return n / 2;   // **…** / ==…== 成对出现
    }

    /// <summary>本页「学生能看到的文字」（不归一化，用于插图引用 / anchor 比对）。</summary>
    private static string SlideText(WholeSlide s)
    {
        var sb = new StringBuilder();
        foreach (var b in s.Blocks ?? [])
        {
            sb.Append(b.Text).Append(' ').Append(b.Caption).Append(' ');
            foreach (var it in b.Items) sb.Append(it).Append(' ');
        }
        // 并列条目也是学生要读的正文（题组页的题都在这里）
        foreach (var it in s.Items) sb.Append(it).Append(' ');
        foreach (var c in s.Compare)
        {
            sb.Append(c.Head).Append(' ').Append(c.Tag).Append(' ').Append(c.Body).Append(' ');
            foreach (var r in c.Rows) sb.Append(r).Append(' ');
            sb.Append(c.Formula).Append(' ').Append(c.Result).Append(' ').Append(c.Verdict).Append(' ');
        }
        // 卡片网格与对比卡是同一张卡，同样是学生要读的正文
        foreach (var c in s.CardGrid)
        {
            sb.Append(c.Head).Append(' ').Append(c.Tag).Append(' ').Append(c.Body).Append(' ');
            foreach (var r in c.Rows) sb.Append(r).Append(' ');
            sb.Append(c.Formula).Append(' ').Append(c.Result).Append(' ').Append(c.Verdict).Append(' ');
        }
        sb.Append(s.Footer).Append(' ');
        // 流程条上的式子也是学生要读的正文
        foreach (var st in s.Steps)
            sb.Append(st.Label).Append(' ').Append(st.Title).Append(' ')
              .Append(st.Formula).Append(' ').Append(st.Result).Append(' ').Append(st.Note).Append(' ');
        // 分配律展开：因数与每一项的「原项 / 结果」同样是学生要读的正文
        if (s.Distribute is not null)
        {
            sb.Append(s.Distribute.Factor).Append(' ').Append(s.Distribute.Note).Append(' ');
            foreach (var t in s.Distribute.Terms) sb.Append(t.Before).Append(' ').Append(t.After).Append(' ');
        }
        // 表格：表题、每个格子、脚注都是学生要读的正文
        if (s.Table is not null)
        {
            sb.Append(s.Table.Caption).Append(' ').Append(s.Table.Note).Append(' ');
            foreach (var row in s.Table.Head.Concat(s.Table.Rows))
                foreach (var c in row) sb.Append(c.T).Append(' ');
        }
        // 渲染器插件：插件数据里的文字（点名 / 标注 / 式子）同样是学生要读的正文
        foreach (var t in s.PluginTypes) sb.Append(RendererPlugins.Text(s.PluginData(t))).Append(' ');
        return sb.ToString();
    }

    /// <summary>
    /// 一条揭示绑定的题干对象：优先用 YAML 里显式写的 `on`（`*` = 通用结论，不绑定），
    /// 否则认「3x+5 → 不是方程」这种箭头写法里的左半边。
    /// </summary>
    private static string RevealObject(WholeReveal r)
    {
        var on = (r.On ?? "").Trim();
        if (on.Length > 0) return on == "*" ? "" : NormMath(on);
        var m = Regex.Match(r.Content ?? "", @"^\s*([^：:，,。；;]{2,24}?)\s*(?:→|->)");
        if (!m.Success) return "";
        var left = m.Groups[1].Value.Trim();
        // 左半边是一句叙述（在 / 作 / 则 / 圆心 C、半径 = AB…）而不是式子：不参与「配错题」比对
        if (Regex.IsMatch(left, @"[在作则因为所以把将使若已由得]") || Regex.IsMatch(left, @"[\u4e00-\u9fa5]")) return "";
        return NormMath(left);
    }

    /// <summary>页内几何图的图注是否就是这个图号（题干写「图 6.2-9」但图是 geo 画的，不算缺图）。</summary>
    private static bool GeoHasCaption(WholeSlide s, string refText)
    {
        var want = Regex.Replace(refText, @"\s", "");
        foreach (var b in s.Blocks ?? [])
        {
            if (!string.Equals(b.Type, "geo", StringComparison.OrdinalIgnoreCase)) continue;
            var cap = Regex.Replace(b.Caption ?? "", @"\s", "");
            if (cap.Length > 0 && cap.Contains(want)) return true;
        }
        return false;
    }

    /// <summary>本页「学生能看到的对象」：题干、要点框、列表、拖拽卡（归一化后用于比对）。</summary>
    private static string RevealHaystack(WholeSlide s)
    {
        var sb = new StringBuilder();
        foreach (var b in s.Blocks ?? [])
        {
            sb.Append(b.Text).Append(' ').Append(b.Caption).Append(' ');
            foreach (var it in b.Items) sb.Append(it).Append(' ');
        }
        if (s.Widget is not null)
            foreach (var it in s.Widget.Items) sb.Append(it.Text).Append(' ');
        // 并列条目里的式子同样是「本页题干对象」：揭示绑到题组里的式子不算配错题
        foreach (var it in s.Items) sb.Append(it).Append(' ');
        // 对比卡里的式子同理（x = 2 / x = 5 这类标题就是题干对象）
        foreach (var c in s.Compare)
        {
            sb.Append(c.Head).Append(' ').Append(c.Body).Append(' ');
            foreach (var r in c.Rows) sb.Append(r).Append(' ');
            sb.Append(c.Formula).Append(' ').Append(c.Result).Append(' ');
        }
        // 卡片网格与对比卡同一套卡片，对象同样在卡里
        foreach (var c in s.CardGrid)
        {
            sb.Append(c.Head).Append(' ').Append(c.Body).Append(' ');
            foreach (var r in c.Rows) sb.Append(r).Append(' ');
            sb.Append(c.Formula).Append(' ').Append(c.Result).Append(' ');
        }
        // 流程条里的式子同理：揭示绑到某一步的原式 / 结果不算配错题
        foreach (var st in s.Steps)
            sb.Append(st.Title).Append(' ').Append(st.Formula).Append(' ').Append(st.Result).Append(' ');
        // 几何图：图注 / 顶点字母 / 构造点名也是本页对象（揭示「AB < CD」「D 在弧上」不算配错题）
        foreach (var b in s.Blocks ?? [])
        {
            if (!string.Equals(b.Type, "geo", StringComparison.OrdinalIgnoreCase)) continue;
            sb.Append(b.Caption).Append(' ');
            foreach (var o in b.Objects ?? []) sb.Append(o.Id).Append(' ');
            foreach (var sh in b.Shapes ?? [])
            {
                sb.Append(sh.Label).Append(' ');
                foreach (var l in sh.Labels ?? []) sb.Append(l).Append(' ');
                foreach (var n in sh.Names ?? []) sb.Append(n).Append(' ');
            }
        }
        // 分配律展开的每一项同理（原项与乘开后的结果都是本页对象）
        if (s.Distribute is not null)
        {
            sb.Append(s.Distribute.Factor).Append(' ');
            foreach (var t in s.Distribute.Terms) sb.Append(t.Before).Append(' ').Append(t.After).Append(' ');
        }
        // 表格里的式子（表头 / 数据行 / 脚注）同样是本页对象：揭示绑到表里的式子不算配错题
        if (s.Table is not null)
        {
            sb.Append(s.Table.Caption).Append(' ').Append(s.Table.Note).Append(' ');
            foreach (var row in s.Table.Head.Concat(s.Table.Rows))
                foreach (var c in row) sb.Append(c.T).Append(' ');
        }
        // 插件的文字（点名 / 标注 / 式子）同理
        foreach (var t in s.PluginTypes) sb.Append(RendererPlugins.Text(s.PluginData(t))).Append(' ');
        return NormMath(sb.ToString());
    }

    /// <summary>数学写法归一：去空白、统一减号与乘号、上标 ²³ 转 ^2 ^3，避免「同一个式子两种写法」被误报。</summary>
    private static string NormMath(string t) => (t ?? "")
        .Replace(" ", "").Replace("\u3000", "")
        .Replace('−', '-').Replace('－', '-')
        .Replace('×', '*').Replace('·', '*').Replace('⋅', '*')
        .Replace('²', '2').Replace("^2", "2").Replace('³', '3').Replace("^3", "3");

    /// <summary>去掉 moveVisual 的整段标记（{id}…{/id} 连同内容），只留没被搬运的部分（等式守恒校验用）。</summary>
    private static string StripMarked(string t)
        => Regex.Replace(t ?? "", @"\{([A-Za-z0-9_]+)\}.*?\{/\1\}", "", RegexOptions.Singleline);

    /// <summary>取某条 move 在两个标记之间的文字（搬家前 / 搬家后）。</summary>
    private static string? MarkedText(string t, string id)
    {
        var m = Regex.Match(t ?? "",
            "{" + Regex.Escape(id) + "}(.*?){/" + Regex.Escape(id) + "}", RegexOptions.Singleline);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>取反：+20 → -20、-20 → 20（「移项必须变号」校验用）。</summary>
    private static string SignFlip(string t)
    {
        var v = (t ?? "").Trim();
        if (v.StartsWith('+')) v = v[1..].Trim();
        if (v.StartsWith('-') || v.StartsWith('−') || v.StartsWith('－')) return v[1..].Trim();
        return "-" + v;
    }

    /// <summary>表达式归一（在 NormMath 上再去掉公式定界符与首加号），用于「同一个式子两种写法」比对。</summary>
    private static string NormExpr(string t)
        => NormMath(Regex.Replace(t ?? "", @"\\[()\[\]]|\$", "")).TrimStart('+').Trim();

    /// <summary>去掉正文里所有 hl 片段（易错卡「只差高亮处」校验用）。</summary>
    private static string StripAll(string body, List<string> hl)
    {
        var s = body ?? "";
        foreach (var h in hl)
            if (!string.IsNullOrEmpty(h)) s = s.Replace(h, "", StringComparison.Ordinal);
        return s;
    }

    /// <summary>
    /// 步骤时间线编译：把每页的显示元素编成一条有序的「步骤」线（像 PPT 的动画窗格）。
    /// <para>颗粒度：普通块 = 1 步；文字列表 = 每条 1 步；拖拽卡整件 = 1 步；揭示卡 = 1 张 1 步。</para>
    /// <para>顺序：块数组顺序 → 交互件（按 lead 位置）→ 揭示。步号是独立属性，已有的保留、允许重复。</para>
    /// </summary>
    public static void CompileSteps(WholeLesson lesson)
    {
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
            CompileSlideSteps(s);
    }

    private static void CompileSlideSteps(WholeSlide s)
    {
        // 编辑器「转换 / 删除」会把这些字段置 null，JSON 反序列化后就是 null：先兜住再编步号
        s.Blocks ??= [];
        s.Free ??= [];
        s.Reveal ??= [];
        s.Items ??= [];
        var blocks = s.Blocks ?? [];

        // 动画块（geo.anim）：Step 是「动画那一拍」，不是块的登场拍（图从第 1 拍就在场）。
        // 它不参与「未设步的块排到已有步之后」的 maxEnd 计算，否则题干会被推到动画后面。
        static bool IsAnimGeo(WholeBlock b) => b.Type == "geo" && !string.IsNullOrEmpty(b.Anim);

        // 封面是一次性版式（整屏独立排版，不参与逐步）：进页即全部显示，按一下「下一步」直接翻页。
        // 以前封面也编了步（标题 / 定位 / 目标各占一步），老师要连按几次才离开封面，体感像「失去响应」。
        if (string.Equals(s.Type, "cover", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var b in blocks) if (b is not null) b.Step = 0;
            foreach (var r in s.Reveal) r.Step = 0;
            s.WidgetStep = 0;
            foreach (var f in s.Figures) f.Step = 0;
            foreach (var fr in s.Free) if (fr is not null) fr.Step = 0;
            if (s.Embed is not null) s.Embed.Step = 0;
            foreach (var e in DeckExtras.All) e.SetStep(s, 0);
            s.StepCount = 1;
            return;
        }

        // 滑块页同挂几何画布：图进页全画（shapes/marks 的 step 被忽略），不占拍；
        // 学生拖滑块时必须看到完整图（含构造点与标注），揭示仍走闸门。
        if (s.Widget is { Kind: "slider" })
            foreach (var b in blocks)
                if (b is not null && b.Type == "geo") b.Step = 0;

        // 全空页：没有步可编（额外元素统一走注册表，别再逐个列字段）；自由画布有元素就不算空页
        if (blocks.Count == 0 && s.Widget is null && s.Reveal.Count == 0 && !DeckExtras.AnyContent(s)
            && s.Figures.Count == 0 && s.Embed is null && s.Free.Count == 0)
        {
            s.StepCount = 0;
            s.WidgetStep = 0;
            return;
        }

        // 已有步号（编辑器里手动设过的）一律保留，允许重复（同号 = 同时出现）
        var leadN = 0;
        if (s.Widget is not null)
        {
            while (leadN < blocks.Count && blocks[leadN] is { } lb && lb.Type != "problem")
                leadN++;
            // 题干必须在交互件之前：有题干时，交互件排到题干后面
            // （否则第一页先出卡片、题干还没出现，学生不知道要做什么）
            if (leadN < blocks.Count) leadN++;
        }

        var maxEnd = 0;
        foreach (var b in blocks)
            if (b is not null && b.Step > 0 && !IsAnimGeo(b)) maxEnd = Math.Max(maxEnd, b.Step + BeatCount(b) - 1);
        if (s.Widget is not null && s.WidgetStep > 0) maxEnd = Math.Max(maxEnd, s.WidgetStep);
        foreach (var r in s.Reveal)
            if (s.MoveVisual is null && !string.IsNullOrEmpty(r.Content) && r.Step > 0) maxEnd = Math.Max(maxEnd, r.Step);
        foreach (var e in DeckExtras.All)
        {
            var st = e.GetStep(s);
            var beats = e.Beats(s);
            if (st > 0 && beats > 0) maxEnd = Math.Max(maxEnd, st + beats - 1);
        }
        // 教材插图 / 外部教具也可以手动指定显示步号（>0 保留，未设默认第 1 步进页即显示）
        foreach (var f in s.Figures) if (f.Step > 0) maxEnd = Math.Max(maxEnd, f.Step);
        if (s.Embed is not null && s.Embed.Step > 0) maxEnd = Math.Max(maxEnd, s.Embed.Step);
        // 自由画布元素（自由图形 / 文本框）：step > 0 才参与步线，0 = 常驻
        foreach (var fr in s.Free) if (fr is not null && fr.Step > 0) maxEnd = Math.Max(maxEnd, fr.Step);

        var next = maxEnd + 1;
        foreach (var f in s.Figures) if (f.Step <= 0) f.Step = 1;
        if (s.Embed is not null && s.Embed.Step <= 0) s.Embed.Step = 1;
        // 滑块探究件常驻（进页就在，不占拍）；拖拽件仍到步才出现
        if (s.Widget is { Kind: "slider" }) s.WidgetStep = 0;
        var widgetPlaced = s.Widget is null || s.WidgetStep > 0 || s.Widget.Kind == "slider";
        // 几何图紧跟说明 / 题干时与它「同一步」出现（进页就能看到图的第 1 档，之后每按一次下一步再画一档）。
        // 否则定义页进页只有「定义」框、图要按一次下一步才出来，老师会以为图丢了。
        var prevStep = 0;
        var prevType = "";
        for (var i = 0; i < blocks.Count; i++)
        {
            if (!widgetPlaced && i == leadN) { s.WidgetStep = next; next += 1; widgetPlaced = true; }
            var b = blocks[i];
            if (b is null) continue;
            var bType = (b.Type ?? "").ToLowerInvariant();
            if (s.Widget is { Kind: "slider" } && bType == "geo") { prevType = bType; continue; }
            if (IsAnimGeo(b))
            {
                // 没写动画步时默认第 2 拍（第 1 拍先显示静态起始帧）；后续块排到动画之后
                var start = b.Step > 0 ? b.Step : Math.Max(2, next);
                b.Step = start;
                next = Math.Max(next, start + BeatCount(b));
                prevStep = b.Step;
                prevType = bType;
                continue;
            }
            if (b.Step > 0) { prevStep = b.Step; prevType = bType; continue; }
            if (bType == "geo" && prevStep > 0 && prevType != "geo")
            {
                // 与前一拍共用步号：第 1 档同时出现，第 2 档 = prevStep + 1（正好是原 next）
                b.Step = prevStep;
                next = Math.Max(next, prevStep + BeatCount(b));
            }
            else
            {
                b.Step = next;
                next += BeatCount(b);
            }
            prevStep = b.Step;
            prevType = bType;
        }
        if (!widgetPlaced) { s.WidgetStep = next; next += 1; }

        // 顺序与渲染器的 DOM 顺序一致：题干 → moveVisual → distribute → steps → items → compare → footer → 揭示
        // （顺序来自 DeckExtras.Order；errorPair 不在这一串里，它在揭示之后单独排）
        foreach (var e in DeckExtras.BeforeReveals)
        {
            var beats = e.Beats(s);
            if (beats <= 0) { e.SetStep(s, 0); continue; }
            if (e.GetStep(s) > 0) continue;
            e.SetStep(s, next);
            next += beats;
        }

        // 流程条 v4 按行占拍后，旧数据里的揭示卡可能仍停在原来的 3/4 步（那时流程只占 1 拍），
        // 和流程行重叠。有流程的页：揭示一律按数组顺序排在流程之后（想调顺序请用编辑器 ↑/↓）；
        // 没有流程的页仍尊重老师手动设过的步号。
        if (s.Steps.Count > 0)
        {
            // 从「流程 / 条目的真实末尾」之后开始，不能把揭示卡自己的旧步号算进去（否则每次保存都往后漂）
            var floor = 0;
            foreach (var b in blocks)
                if (b is not null && b.Step > 0) floor = Math.Max(floor, b.Step + BeatCount(b) - 1);
            if (s.WidgetStep > 0) floor = Math.Max(floor, s.WidgetStep);
            foreach (var e in DeckExtras.BeforeReveals)
            {
                var st = e.GetStep(s);
                var beats = e.Beats(s);
                if (st > 0 && beats > 0) floor = Math.Max(floor, st + beats - 1);
            }
            foreach (var f in s.Figures) if (f.Step > 0) floor = Math.Max(floor, f.Step);
            if (s.Embed is not null && s.Embed.Step > 0) floor = Math.Max(floor, s.Embed.Step);
            foreach (var fr in s.Free) if (fr is not null && fr.Step > 0) floor = Math.Max(floor, fr.Step);
            next = floor + 1;
        }
        foreach (var r in s.Reveal)
        {
            if (string.IsNullOrEmpty(r.Content)) { r.Step = 0; continue; }
            // 有搬家图：reveals 只作无渲染器 fallback，不再逐步揭示（搬家图替代它）
            if (s.MoveVisual is not null) { r.Step = 0; continue; }
            if (s.Steps.Count == 0 && r.Step > 0) continue;
            r.Step = next; next += 1;
        }

        // 易错对比卡：讲完解答才「关闭」错误，所以排在所有揭示之后（一步整件出现）
        if (s.ErrorPair is not null)
        {
            if (s.ErrorPairStep <= 0)
            {
                var afterReveal = next - 1;
                foreach (var r in s.Reveal)
                    if (!string.IsNullOrEmpty(r.Content) && r.Step > 0) afterReveal = Math.Max(afterReveal, r.Step);
                s.ErrorPairStep = afterReveal + 1;
            }
        }
        else s.ErrorPairStep = 0;

        var end = 0;
        foreach (var b in blocks)
            if (b is not null && b.Step > 0) end = Math.Max(end, b.Step + BeatCount(b) - 1);
        if (s.Widget is not null && s.WidgetStep > 0) end = Math.Max(end, s.WidgetStep);
        foreach (var r in s.Reveal)
            if (!string.IsNullOrEmpty(r.Content) && r.Step > 0) end = Math.Max(end, r.Step);
        foreach (var e in DeckExtras.All)
        {
            var st = e.GetStep(s);
            var beats = e.Beats(s);
            if (st > 0 && beats > 0) end = Math.Max(end, st + beats - 1);
        }
        foreach (var f in s.Figures) if (f.Step > 0) end = Math.Max(end, f.Step);
        if (s.Embed is not null && s.Embed.Step > 0) end = Math.Max(end, s.Embed.Step);
        foreach (var fr in s.Free) if (fr is not null && fr.Step > 0) end = Math.Max(end, fr.Step);
        s.StepCount = end;
    }

    /// <summary>
    /// 一个内容块占几步：文字列表按条拆步；几何图按作图档数拆步（1 档 = 静图，多档 = 动图）；其它整块 1 步。
    /// </summary>
    private static int BeatCount(WholeBlock b)
    {
        if (b.Type == "geo")
        {
            var n = 1;
            // until（显隐窗口终点）：设了 until 的图元 / 标注要多占一拍，页面才到得了「擦掉之后」的终态
            foreach (var s in b.Shapes ?? [])
            {
                n = Math.Max(n, Math.Clamp(s.Step <= 0 ? 1 : s.Step, 1, 9));
                if (s.Until > 0) n = Math.Max(n, Math.Min(9, s.Until + 1));
            }
            foreach (var m in b.Marks ?? [])
            {
                n = Math.Max(n, Math.Clamp(m.Step <= 0 ? 1 : m.Step, 1, 9));
                if (m.Until > 0) n = Math.Max(n, Math.Min(9, m.Until + 1));
            }
            // 动画块：图从第 1 拍就在场，b.Step 是动画那一拍；shapes 的 step 2 是终帧，不另占一步
            if (string.IsNullOrEmpty(b.Anim)) return n;
            var start = Math.Clamp(b.Step <= 0 ? 1 : b.Step, 1, 9);
            return Math.Max(1, Math.Min(9, Math.Max(n, start)) - start + 1);
        }
        if (b.Type != "text") return 1;
        var style = string.IsNullOrEmpty(b.Style) ? "bullets" : b.Style.ToLowerInvariant();
        // para 不是 paragraph：播放器与编辑器都把它当列表渲染（每条一拍），
        // 这里若算 1 拍，后面几条的步号会超出 StepCount，永远不出现
        if (style is "paragraph" or "lead") return 1;
        return Math.Max(1, b.Items?.Count ?? 0);
    }

    /// <summary>
    /// 待判断 / 待分类的式子有时只写在揭示里（「方程：2x+1=5、x²=1…」），学生看不到要判断什么。
    /// 这里把这些式子抽出来补到正文主区（只补对象，分类与答案仍留在揭示里）。
    /// 「检查」与「修复」共用本判据，避免报了修不了 / 修了又报。
    /// </summary>
    private static int EnsureQuestionObjectsVisible(WholeLesson lesson)
    {
        var n = 0;
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
        {
            s.Blocks ??= [];
            // 旧版本生成的自动清单可能被中文标点切成残片，先整块丢掉再重抽
            s.Blocks.RemoveAll(b => b.Type == "box" && b.Caption.Contains("判断下列") &&
                                    b.Items.Count > 0 &&
                                    b.Items.Any(x => !IsWholeFormula(
                                        x.Trim().Replace("\\(", "").Replace("\\)", "").Trim())));
            if (!TryHiddenObjects(s, out var pool)) continue;
            s.Blocks.Insert(0, new WholeBlock
            {
                Type = "box",
                Caption = "判断下列式子",
                Items = pool,
            });
            n++;
        }
        return n;
    }

    /// <summary>一页是否「待判断的对象只写在揭示里」；是则给出应补进正文的对象清单（去重、最多 10 个）。</summary>
    private static bool TryHiddenObjects(WholeSlide s, out List<string> pool)
    {
        pool = [];
        if (s.Widget is not null) return false;
        if (s.Type is "define" or "summary" or "homework") return false;
        if (s.Reveal.Count == 0) return false;
        // 并列条目里已经是完整题目（题组 / 分层题）：对象都在主区，不需要再补清单
        if (s.Items.Count > 0) return false;
        // 对比页的对象就写在两张卡里，也不用再补
        if (s.Compare.Count > 0) return false;
        // 卡片网格的对象同样写在卡里
        if (s.CardGrid.Count > 0) return false;
        // 流程条本身就是把对象一步步行出来，不需要再补清单
        if (s.Steps.Count > 0) return false;
        // 分配律展开页的对象就写在原式与结果两行里
        if (s.Distribute is not null) return false;
        // 表格页的对象就在格子里
        if (s.Table is not null) return false;
        // 渲染器插件的对象就在图里
        if (s.PluginTypes.Any()) return false;
        var blocks = s.Blocks ?? [];
        if (blocks.Any(b => b.Type == "problem")) return false;
        var rev = string.Join(" ", s.Reveal.Select(r => r.Content));
        var classify = rev.Contains("方程：") || rev.Contains("不是方程") || rev.Contains("一元一次") ||
                       rev.Contains("等式：") || rev.Contains("方程的解");
        if (!classify) return false;
        if (!(rev.Contains('=') || rev.Contains('^') || rev.Contains("\\frac"))) return false;
        var hint = s.Do + " " + s.Title;
        if (!(hint.Contains("判断") || hint.Contains("哪些") || hint.Contains("分类") ||
              hint.Contains("辨析") || s.Type is "drag-sort" or "compare")) return false;
        var main = Norm(string.Join(" ", blocks
            .Select(b => b.Text + " " + b.Caption + " " + string.Join(" ", b.Items))));
        pool = MathTokens(rev)
            .Where(t => !main.Contains(Norm(t)))
            .DistinctBy(Norm)
            .ToList();
        return pool.Count >= 2;
    }

    /// <summary>
    /// 从一段文字里抽出「完整的数学式子」：先整段取 \( … \) / \[ … \] 里的公式，
    /// 再处理没有 LaTeX 包裹的片段；首尾是运算符、含残留反斜杠、没有等号/上标的残片一律丢掉。
    /// </summary>
    private static IEnumerable<string> MathTokens(string? text)
    {
        var raw = text ?? "";
        foreach (Match m in Regex.Matches(raw, @"\\[\(\[](.*?)\\[\)\]]"))
        {
            var f = m.Groups[1].Value.Trim();
            if (IsWholeFormula(f)) yield return f;
        }
        var plain = Regex.Replace(raw, @"\\[\(\[](.*?)\\[\)\]]", " ");
        foreach (var piece in Regex.Split(plain,
                     @"[，、；。：;:（）()【】\[\]①②③④⑤⑥⑦⑧⑨⑩\s]+"))
        {
            var t = piece.Trim().TrimEnd('\\').Trim();
            if (IsWholeFormula(t)) yield return t;
        }
    }

    private static bool IsWholeFormula(string t)
    {
        if (t.Length < 3 || t.Length > 40) return false;
        if (t.Any(ch => ch > 0x2E80)) return false;
        if (!(t.Any(char.IsDigit) || t.Any(IsLatinLetter))) return false;
        // 「完整式子」不等于「方程」：3x+5、a+b、a≠0 正是辨析页要判断的反例对象，
        // 只认等号会把它们当残片，连带把整块自动清单删掉
        if (!(t.Contains('=') || t.Contains('^') || t.Contains('_') || t.Contains('+') || t.Contains('-') ||
              t.Contains('×') || t.Contains('÷') || t.Contains('*') || t.Contains('/') ||
              t.Contains('≠') || t.Contains('<') || t.Contains('>') ||
              t.Contains("\\frac") || t.Contains("\\sqrt"))) return false;
        if (t.Contains('\\') && !(t.StartsWith("\\frac") || t.StartsWith("\\sqrt") ||
                                  t.Contains("\\frac") || t.Contains("\\sqrt") ||
                                  t.Contains("\\times") || t.Contains("\\cdot") ||
                                  t.Contains("\\pi") || t.Contains("\\left") || t.Contains("\\right")))
            return false;
        if ("=+-×÷*/<>（）(){}".Contains(t[0])) return false;
        if ("=+-×÷*/<>（）(){}".Contains(t[^1])) return false;
        return true;
    }

    /// <summary>有交互件的页：把「整块就是卡片对象清单」的正文块去掉，避免同一组式子出现两次。</summary>
    private static int DropWidgetDuplicateBlocks(WholeLesson lesson)
    {
        var n = 0;
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
        {
            var w = s.Widget;
            if (w is null) continue;
            var pool = w.Items.Select(i => i.Text).Select(Norm).Where(x => x.Length >= 2).ToHashSet();
            if (pool.Count < 2) continue;
            var removed = (s.Blocks ?? []).RemoveAll(b =>
            {
                if (b.Type is not ("text" or "box")) return false;
                var items = b.Items.Count > 0
                    ? b.Items
                    : (b.Text.Length > 0 ? new List<string> { b.Text } : new List<string>());
                if (items.Count < 2) return false;
                var hit = items.Count(x => pool.Contains(Norm(x)));
                return hit >= Math.Max(2, (int)Math.Ceiling(items.Count * 0.8));
            });
            if (removed > 0) n++;
        }
        return n;
    }

    /// <summary>
    /// 定义卡防滥用（define 页的黄色框只放教材原话的定义 / 法则 / 结论）：
    /// ① 框里是提问 / 辨析 / 练习（带问号、请问、吗…）→ 页面改为练习页，框改成题目块；
    /// ② 框里既不是定义也不是法则 / 结论，却沿用默认「定义」标题 → 框题改成 提示 / 方法 / 情境 / 类比 / 要点。
    /// 返回（改成练习页的页标题, 改框题的页标题）。
    /// 必须排在 EnsureDefineVisible 之前：先把误用的提问页移出 define，再谈把揭示里的定义搬进主区。
    /// </summary>
    private static (List<string> AsPractice, List<string> Recaptioned) FixDefineMisuse(WholeLesson lesson)
    {
        var asPractice = new List<string>();
        var recaptioned = new List<string>();
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
        {
            if (NormalizeType(s.Type) != "define") continue;
            if (s.MoveVisual is not null) continue;   // 搬家图自带「定义」黄框，不走这条
            var boxes = (s.Blocks ?? []).Where(b => b.Type == "box").ToList();
            if (boxes.Count == 0) continue;
            var content = string.Join("\n", boxes.Select(BoxContent)).Trim();
            if (content.Length == 0) continue;

            if (LooksLikeQuestion(content))
            {
                s.Type = "practice";
                if (string.IsNullOrWhiteSpace(s.Do) || s.Do == DefaultDo("define")) s.Do = DefaultDo("practice");
                foreach (var b in boxes)
                {
                    var text = (b.Text ?? "").Trim();
                    if (text.Length == 0 && b.Items.Count > 0) text = string.Join("\n", b.Items);
                    b.Type = "problem";
                    b.Text = text;
                    b.Items = [];
                    b.Caption = "";
                }
                asPractice.Add(s.Title);
                continue;
            }
            // 自定义框题（boxCaption）是作者有意为之，不改
            if (s.BoxCaption.Length > 0) continue;
            // 真定义 / 法则 / 结论：保留「定义」标题；真正的定义还在揭示里时交给 EnsureDefineVisible 搬进来
            if (IsDefinitionText(content) || ContainsAny(content, "法则", "性质", "结论", "定理", "规定", "公理")) continue;
            if (s.Reveal.Any(r => IsDefinitionText(r.Content ?? ""))) continue;
            var cap = CaptionFor(content);
            foreach (var b in boxes) b.Caption = cap;
            s.BoxCaption = cap;
            recaptioned.Add(s.Title);
        }
        return (asPractice, recaptioned);
    }

    private static string BoxContent(WholeBlock b)
    {
        var body = (b.Text ?? "").Trim();
        if (body.Length == 0 && b.Items.Count > 0) body = string.Join("\n", b.Items);
        return body;
    }

    private static bool ContainsAny(string t, params string[] keys) => keys.Any(t.Contains);

    /// <summary>框里像在提问 / 布置练习（而不是陈述定义）。</summary>
    private static bool LooksLikeQuestion(string t)
    {
        if (t.Contains('？') || t.Contains('?')) return true;
        return ContainsAny(t, "请问", "吗", "为什么", "是否", "试一试", "想一想", "做一做",
            "判断下列", "填一填", "说说", "你能", "分别读作");
    }

    private static string CaptionFor(string t)
    {
        if (ContainsAny(t, "方法", "步骤", "技巧")) return "方法";
        if (ContainsAny(t, "提示", "注意", "易错", "说明")) return "提示";
        if (ContainsAny(t, "情境", "背景")) return "情境";
        if (ContainsAny(t, "类比")) return "类比";
        return "要点";
    }

    /// <summary>定义页的定义必须在主区可见：只写在 reveal 里的，搬到正文第一块，并从揭示中移除。</summary>
    private static int EnsureDefineVisible(WholeLesson lesson)
    {
        var n = 0;
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
        {
            if (NormalizeType(s.Type) != "define") continue;
            // 搬家图自带「定义」黄框，算作可见定义，不要再把揭示搬进主区（否则与搬家图重复）
            if (s.MoveVisual is not null) continue;
            s.Blocks ??= [];
            var visible = s.Blocks.Any(b =>
                b.Type is "text" or "box" &&
                string.Join("", new[] { b.Text, b.Caption }.Concat(b.Items)).Trim().Length >= 8);
            if (visible) continue;
            // 只搬「真的是定义」的那条：随便拿第一条揭示当定义，会把例题答案提前亮给学生
            var def = s.Reveal.Select(r => (r.Content ?? "").Trim())
                .FirstOrDefault(x => x.Length >= 8 && IsDefinitionText(x));
            if (def is null) continue;
            s.Blocks.Insert(0, new WholeBlock
            {
                Type = "box",
                Caption = s.BoxCaption.Length > 0 ? s.BoxCaption : "定义",
                Items = [def],
            });
            s.Reveal.RemoveAll(r => (r.Content ?? "").Trim() == def);
            n++;
        }
        return n;
    }

    /// <summary>这条揭示是不是定义表述（而不是例题 / 答案）。</summary>
    private static bool IsDefinitionText(string t)
        => t.Contains("叫做") || t.Contains("叫作") || t.Contains("称为") || t.Contains("定义") ||
           t.Contains("记作") || t.Contains("读作") || t.Contains("简称");

    private static double Weight(WholeSlide s)
    {
        double w = (s.Blocks ?? []).Count * 2;
        foreach (var b in s.Blocks ?? [])
        {
            w += b.Items.Count;
            w += Math.Min(b.Text.Length, 200) / 40.0;
        }
        return w + s.Minutes;
    }

    /// <summary>拖拽卡按筐名重判：方程 / 不是方程，或一元一次 / 不是一元一次。返回纠正张数。</summary>
    private static int FixDragSortBins(WholeLesson lesson)
    {
        var n = 0;
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
        {
            if (s.Widget is not { } w || w.Bins.Count < 2 || w.Items.Count == 0) continue;
            var pos = -1;
            var neg = -1;
            var linear = false;
            for (var i = 0; i < w.Bins.Count; i++)
            {
                var b = Norm(w.Bins[i]);
                if (b.Contains("不是一元一次") || b.Contains("非一元一次")) { neg = i; linear = true; }
                else if (b.Contains("一元一次")) { pos = i; linear = true; }
                else if (b.Contains("不是方程")) neg = i;
                else if (b.Contains("方程")) pos = i;
            }
            if (pos < 0 || neg < 0 || pos == neg) continue;
            foreach (var it in w.Items)
            {
                var ok = linear ? IsLinearEquation(it.Text) : IsEquation(it.Text);
                if (ok is null) continue;
                var want = ok.Value ? pos : neg;
                if (it.Bin != want)
                {
                    it.Bin = want;
                    n++;
                }
            }
        }
        return n;
    }

    /// <summary>是不是方程：含未知数的等式（有等号、有字母、不是不等式）。空串返回 null（不判）。</summary>
    private static bool? IsEquation(string? text)
    {
        var t = NormFormula(text);
        if (t.Length == 0) return null;
        if (t.Contains('<') || t.Contains('>') || t.Contains('≠') || t.Contains('≤') || t.Contains('≥')) return false;
        if (!t.Contains('=')) return false;
        return t.Any(IsLatinLetter);
    }

    /// <summary>是不是一元一次方程：一个未知数、未知数不在分母、最高次为 1。</summary>
    private static bool? IsLinearEquation(string? text)
    {
        var t = NormFormula(text);
        if (t.Length == 0) return null;
        if (t.Contains('<') || t.Contains('>') || t.Contains('≠') || t.Contains('≤') || t.Contains('≥') || !t.Contains('=')) return false;
        var vars = t.Where(IsLatinLetter).Select(char.ToLowerInvariant).Distinct().ToList();
        if (vars.Count != 1) return false;
        if (t.Contains('²') || t.Contains('³') || t.Contains("^2") || t.Contains("^3") || t.Contains('√')) return false;
        return !VariableInDenominator(t, vars[0]);
    }

    /// <summary>未知数是否出现在分母（1/x、2/(x+1)）。</summary>
    private static bool VariableInDenominator(string t, char v)
    {
        for (var i = 0; i < t.Length; i++)
        {
            if (t[i] != '/') continue;
            var depth = 0;
            for (var k = i + 1; k < t.Length; k++)
            {
                var ch = t[k];
                if (ch == '(') depth++;
                else if (ch == ')') { if (depth == 0) break; depth--; }
                else if (depth == 0 && ch is '+' or '-' or '=' or '*') break;
                if (char.ToLowerInvariant(ch) == v) return true;
            }
        }
        return false;
    }

    private static bool IsLatinLetter(char ch) => ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    /// <summary>
    /// 去掉公式外包装（\( \) $ 全角括号、空格），只留算式本身，方便判断「是不是方程」。
    /// \frac{A}{B} 必须先展开成 (A)/(B)：直接剥掉反斜杠与花括号会把 frac 的字母当成未知数，
    /// 于是 \frac{x}{2}=3 被判成「不是一元一次」，拖拽卡的正确筐被改错。
    /// </summary>
    private static string NormFormula(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text.Replace("\\dfrac", "\\frac").Replace("\\tfrac", "\\frac")
                    .Replace("\\left", "").Replace("\\right", "");
        s = ExpandFrac(s);
        s = Regex.Replace(s, @"\\sqrt\s*", "√");
        s = Regex.Replace(s, @"\\(?:times|cdot)\b", "*");
        s = Regex.Replace(s, @"\\div\b", "/");
        s = Regex.Replace(s, @"\\ne\b", "≠");
        s = Regex.Replace(s, @"\\le\b", "≤");
        s = Regex.Replace(s, @"\\ge\b", "≥");
        s = Regex.Replace(s, @"\\lt\b", "<");
        s = Regex.Replace(s, @"\\gt\b", ">");
        s = Regex.Replace(s, @"\\pi\b", "π");
        s = Regex.Replace(s, @"\\[A-Za-z]+", "");   // 其余命令名只丢名字，保留参数
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch is ' ' or '\t' or '\n' or '$' or '\\' or '{' or '}') continue;
            sb.Append(ch switch { '−' => '-', '－' => '-', '＋' => '+', '＝' => '=', '＜' => '<', '＞' => '>', _ => ch });
        }
        return sb.ToString();
    }

    /// <summary>把 \frac{A}{B} 展开成 (A)/(B)（支持嵌套与 \frac12 的无花括号写法）。</summary>
    private static string ExpandFrac(string s)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (i < s.Length)
        {
            var at = s.IndexOf("\\frac", i, StringComparison.Ordinal);
            if (at < 0) { sb.Append(s[i..]); break; }
            sb.Append(s[i..at]);
            var p = at + 5;
            var num = ReadBraceGroup(s, ref p);
            var den = ReadBraceGroup(s, ref p);
            if (num is null || den is null) { sb.Append("\\frac"); i = at + 5; continue; }
            sb.Append('(').Append(ExpandFrac(num)).Append(")/(").Append(ExpandFrac(den)).Append(')');
            i = p;
        }
        return sb.ToString();
    }

    private static string? ReadBraceGroup(string s, ref int p)
    {
        while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
        if (p >= s.Length) return null;
        if (s[p] != '{')
        {
            var one = s[p].ToString();
            p++;
            return one;
        }
        var depth = 0;
        var start = p + 1;
        for (var k = p; k < s.Length; k++)
        {
            if (s[k] == '{') depth++;
            else if (s[k] == '}' && --depth == 0)
            {
                p = k + 1;
                return s[start..k];
            }
        }
        return null;
    }

    /// <summary>统一定义表述：旧版「等号两边都是整式」改成教材原话。返回改动处数。</summary>
    private static int NormalizeDefinitionWording(WholeLesson lesson)
    {
        var n = 0;
        string Fix(string t)
        {
            if (string.IsNullOrEmpty(t)) return t;
            var x = Regex.Replace(t, @"等[号式]两边都是整式", "含有未知数的式子都是整式");
            if (x != t) n++;
            return x;
        }
        foreach (var s in lesson.Cycles.SelectMany(c => c.Slides))
        {
            foreach (var b in s.Blocks ?? [])
            {
                b.Text = Fix(b.Text);
                b.Caption = Fix(b.Caption);
                for (var i = 0; i < b.Items.Count; i++) b.Items[i] = Fix(b.Items[i]);
            }
            foreach (var r in s.Reveal) r.Content = Fix(r.Content);
        }
        return n;
    }

    /// <summary>
    /// 只读 YAML 的 meta（title / grade / subject / chapter）：导入规格时用来把界面上的课题对齐到规格，
    /// 避免还留着上一节课的题目，生成时存成旧课件同名文件、把原来的课件覆盖掉。
    /// </summary>
    public static (string Title, string Grade, string Subject, string Chapter) ReadYamlMeta(string text)
    {
        try
        {
            if (!LooksLikeYaml(text)) return ("", "", "", "");
            if (YamlLite(text) is not Dictionary<string, object?> root) return ("", "", "", "");
            var meta = root.TryGetValue("meta", out var mo) && mo is Dictionary<string, object?> mm ? mm : root;
            return (YamlStr(meta, "title"), YamlStr(meta, "grade"), YamlStr(meta, "subject"), YamlStr(meta, "chapter"));
        }
        catch { return ("", "", "", ""); }
    }

    /// <summary>
    /// 按 lesson.yaml 直接装配整课课件（不调用模型）：页数 / 页型 / 题干 / 答案 / 拖拽卡全部原样取自规划。
    /// 这是「规格即源码」的主路径；返回 null 表示这份文本不是可装配的 YAML。
    /// </summary>
    public static WholeLesson? BuildLessonFromYaml(string text, string fallbackTitle = "", string baseDir = "")
    {
        if (!LooksLikeYaml(text)) return null;
        Dictionary<string, object?>? root;
        try { root = YamlLite(text) as Dictionary<string, object?>; }
        catch { return null; }
        if (root is null) return null;

        var meta = root.TryGetValue("meta", out var mo) && mo is Dictionary<string, object?> mm ? mm : root;
        var flat = YamlList(root, "slides");
        if (flat.Count == 0) flat = YamlList(root, "pages");
        // 分组式规格（`cycles: [{name, pages:[…]}]`）：摊平并把环节名写进每页，
        // 否则这种合法形状装配不出来，会退回模型重写（既花钱又改内容）
        if (flat.Count == 0)
        {
            flat = [];
            foreach (var c in YamlList(root, "cycles"))
            {
                if (c is not Dictionary<string, object?> cm) continue;
                var name = YamlStr(cm, "name");
                if (name.Length == 0) name = YamlStr(cm, "label");
                if (name.Length == 0) name = YamlStr(cm, "环节");
                var pages = YamlList(cm, "pages");
                if (pages.Count == 0) pages = YamlList(cm, "slides");
                foreach (var p in pages)
                {
                    if (p is not Dictionary<string, object?> pm) continue;
                    var copy = new Dictionary<string, object?>(pm, StringComparer.Ordinal);
                    if (name.Length > 0 && YamlStr(copy, "cycle").Length == 0) copy["cycle"] = name;
                    flat.Add(copy);
                }
            }
        }
        if (flat.Count == 0) return null;

        string MetaStr(params string[] keys)
        {
            foreach (var k in keys)
            {
                var v = YamlStr(meta, k);
                if (v.Length > 0) return v;
            }
            return "";
        }
        var lesson = new WholeLesson
        {
            Title = YamlStr(meta, "title"),
            Grade = YamlStr(meta, "grade"),
            Subject = YamlStr(meta, "subject"),
            Textbook = YamlStr(meta, "textbook"),
            Chapter = YamlStr(meta, "chapter"),
            Duration = (int)Math.Round(ParseNum(YamlStr(meta, "minutes"))),
            // 封面六要素（灵犀《封面规范》）：只写在 meta 里，各课时只改 lesson_no / lesson_name / period
            Brand = MetaStr("brand"),
            Edition = MetaStr("edition"),
            LessonNo = MetaStr("lesson_no", "lessonNo"),
            LessonName = MetaStr("lesson_name", "lessonName"),
            Period = MetaStr("period"),
            Org = MetaStr("org"),
            CoverVariant = MetaStr("cover_variant", "coverVariant"),
            CoverWatermark = MetaStr("cover_watermark", "coverWatermark"),
            CoverScales = YamlCoverScales(meta),
        };
        if (lesson.Title.Length == 0) lesson.Title = fallbackTitle;
        if (lesson.Title.Length == 0) lesson.Title = "未命名课件";
        if (lesson.Duration <= 0) lesson.Duration = 45;

        // 按 cycle 名顺序分组（没写 cycle 的页跟上一页）
        var groups = new List<(string Label, List<PagePlan> Pages)>();
        foreach (var item in flat)
        {
            if (item is not Dictionary<string, object?> m) continue;
            var page = YamlPage(m);
            if (page.Title.Length == 0 && page.Type.Length == 0 && page.Stem.Length == 0 &&
                !PagePlanHasContent(page)) continue;
            var cycle = YamlStr(m, "cycle");
            if (cycle.Length == 0 && groups.Count > 0) cycle = groups[^1].Label;
            if (cycle.Length == 0) cycle = "整课";
            if (groups.Count == 0 || groups[^1].Label != cycle) groups.Add((cycle, []));
            groups[^1].Pages.Add(page);
        }
        if (groups.Count == 0) return null;

        for (var gi = 0; gi < groups.Count; gi++)
        {
            var (label, pages) = groups[gi];
            var cycle = new WholeCycle { Label = label, Minutes = (int)Math.Round(pages.Sum(p => p.Minutes)) };
            foreach (var p in pages)
            {
                var title = p.Title.Length > 0 ? p.Title : ShortStem(p.Stem, p.Type);
                cycle.Slides.Add(new WholeSlide
                {
                    Title = title,
                    Type = p.Type,
                    Do = p.Do,
                    Minutes = p.Minutes,
                    Core = p.Core,
                    Cut = p.Cut,
                });
            }
            FillCycle(cycle, pages, gi == groups.Count - 1, trustPlan: true);
            lesson.Cycles.Add(cycle);
        }
        // 教材插图：按 lesson.yaml 所在目录把 src 读成 data URI（单文件交付）
        ResolveFigures(lesson, baseDir);
        // 外部教具：同样按 lesson.yaml 目录把自包含 HTML 读进正文（播放时走 iframe srcdoc）
        ResolveEmbeds(lesson, baseDir);
        return lesson;
    }

    /// <summary>封面各行字号缩放：meta.cover_scales（兼容 coverScales）→ {brand: 1.5, lesson: 1.2…}。</summary>
    private static Dictionary<string, double> YamlCoverScales(Dictionary<string, object?> meta)
    {
        var dict = new Dictionary<string, double>(StringComparer.Ordinal);
        object? node = null;
        if (!meta.TryGetValue("cover_scales", out node) && !meta.TryGetValue("coverScales", out node)) return dict;
        if (node is not Dictionary<string, object?> map) return dict;
        foreach (var (k, v) in map)
        {
            var raw = v switch
            {
                string s => s,
                double d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
                float f => f.ToString(System.Globalization.CultureInfo.InvariantCulture),
                int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => "",
            };
            var n = ParseNum(raw);
            if (n > 0) dict[k] = n;
        }
        return dict;
    }

    /// <summary>页标题为空时，从题干取一小段当标题。</summary>
    private static string ShortStem(string stem, string type)
    {
        var t = (stem ?? "").Trim();
        // 题干可能多行（题组 / 多问）：标题只取第一行，页头不跟着换行
        var nl = t.IndexOfAny(['\n', '\r']);
        if (nl > 0) t = t[..nl].Trim();
        if (t.Length > 18) t = t[..18] + "…";
        if (t.Length > 0) return t;
        return type switch
        {
            "cover" => "封面",
            "summary" => "课堂小结",
            "homework" => "作业",
            _ => "未命名页",
        };
    }

    private static string NormalizeType(string? type)
    {
        var t = (type ?? "").Trim().ToLowerInvariant();
        if (t == "exercise") t = "practice";
        if (t == "intro") t = "demo";
        // 别的课件工具常见的页型：收敛到我们保留的 11 种
        if (t is "objectives" or "objective" or "goals" or "目标") t = "generic";
        if (t is "structure" or "mindmap" or "结构") t = "generic";
        if (t is "slider" or "flip" or "drag" or "interactive") t = t == "drag" ? "drag-sort" : "practice";
        // 卡片网格的几种常见写法
        if (t is "card-grid" or "cards" or "卡片网格") t = "cardgrid";
        return Array.IndexOf(PageTypes, t) >= 0 ? t : "";
    }

    private static string Trim(string? text, int max)
    {
        var s = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= max ? s : s[..max];
    }

    /// <summary>
    /// 多行字段（题干 / 条目）的裁剪：**保留换行**，只统一 \r\n、去掉首尾空行与行尾空白。
    /// 单行字段仍用 <see cref="Trim"/>（把换行折成空格），题干里的「（1）…\n（2）…」必须留住分行。
    /// </summary>
    private static string TrimBlock(string? text, int max)
    {
        var s = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n', ' ', '\t');
        if (s.Length == 0) return s;
        s = string.Join("\n", s.Split('\n').Select(l => l.TrimEnd()));
        return s.Length <= max ? s : s[..max];
    }

    private static string Norm(string? text) =>
        (text ?? "").Replace(" ", "").Replace("\u00a0", "").Replace("$", "")
            .Replace("\\", "").Replace("(", "").Replace(")", "").Replace("{", "").Replace("}", "");

    private static string ExtractObject(string text)
    {
        var a = text.IndexOf('{');
        var b = text.LastIndexOf('}');
        return a >= 0 && b > a ? text[a..(b + 1)] : "";
    }
}
