using System.Globalization;
using System.Text;

namespace Nova.Browser;

/// <summary>
/// WholeLesson → lesson.yaml（Nova 子集）发射器：修订闭环要作用于任何来源的课件
/// （导入规格 / pipeline 产物 / 模型写规格），先把课件转回源码 yaml 再让模型改。
/// 只写作者面字段；gen 像 / 步号等自动产物不写（装配时重新生成）。
/// 字符串一律双引号 + 转义（\n / \" / \\），空串写 ''；与 DeckPlan.UnescapeDouble 同口径。
/// </summary>
public static class DeckYaml
{
    public static string Write(WholeLesson l)
    {
        var sb = new StringBuilder();
        sb.Append("meta: {title: ").Append(Q(l.Title))
          .Append(", grade: ").Append(Q(l.Grade))
          .Append(", subject: ").Append(Q(l.Subject))
          .Append(", minutes: ").Append(N(l.Duration));
        if (l.Textbook.Length > 0) sb.Append(", textbook: ").Append(Q(l.Textbook));
        if (l.Chapter.Length > 0) sb.Append(", chapter: ").Append(Q(l.Chapter));
        // 封面字段（整课级）：不回写的话模型改封面 / 读页往返都会把它们弄丢
        if (l.Brand.Length > 0) sb.Append(", brand: ").Append(Q(l.Brand));
        if (l.Edition.Length > 0) sb.Append(", edition: ").Append(Q(l.Edition));
        if (l.LessonNo.Length > 0) sb.Append(", lesson_no: ").Append(Q(l.LessonNo));
        if (l.LessonName.Length > 0) sb.Append(", lesson_name: ").Append(Q(l.LessonName));
        if (l.Period.Length > 0) sb.Append(", period: ").Append(Q(l.Period));
        if (l.Org.Length > 0) sb.Append(", org: ").Append(Q(l.Org));
        if (l.CoverVariant.Length > 0) sb.Append(", cover_variant: ").Append(Q(l.CoverVariant));
        if (l.CoverWatermark.Length > 0) sb.Append(", cover_watermark: ").Append(Q(l.CoverWatermark));
        if (l.CoverScales.Count > 0)
        {
            sb.Append(", cover_scales: {");
            sb.Append(string.Join(", ", l.CoverScales.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => kv.Key + ": " + N(kv.Value))));
            sb.Append('}');
        }
        sb.Append("}\nslides:\n");
        foreach (var c in l.Cycles)
            foreach (var s in c.Slides)
                Slide(sb, s, c.Label);
        return sb.ToString();
    }

    private static void Slide(StringBuilder sb, WholeSlide s, string cycle)
    {
        sb.Append("  - title: ").Append(Q(s.Title)).Append('\n');
        sb.Append("    type: ").Append(s.Type.Length > 0 ? s.Type : "generic").Append('\n');
        sb.Append("    cycle: ").Append(Q(cycle)).Append('\n');
        if (s.Do.Length > 0) sb.Append("    do: ").Append(Q(s.Do)).Append('\n');
        sb.Append("    minutes: ").Append(N(s.Minutes)).Append('\n');
        if (s.Core) sb.Append("    core: true\n");
        if (s.Cut > 0) sb.Append("    cut: ").Append(s.Cut).Append('\n');
        // 自定义框题（boxCaption）要写回，否则模型改页时丢掉「方法 / 提示 / 情境」变成默认「定义」
        var boxCaption = s.BoxCaption;
        if (boxCaption.Length == 0)
        {
            var box0 = s.Blocks.FirstOrDefault(b => b.Type == "box");
            if (box0 is not null && box0.Caption.Length > 0 && box0.Caption != "定义") boxCaption = box0.Caption;
        }
        if (boxCaption.Length > 0 && boxCaption != "定义")
            sb.Append("    boxCaption: ").Append(Q(boxCaption)).Append('\n');
        var stem = StemOf(s);
        if (stem.Length > 0) sb.Append("    stem: ").Append(Q(stem)).Append('\n');
        if (s.Reveal.Count > 0)
        {
            sb.Append("    reveals:\n");
            foreach (var r in s.Reveal)
            {
                if (string.IsNullOrWhiteSpace(r.Content)) continue;
                var sc = r.Scale > 0 ? r.Scale : 1.0;
                var styled = Math.Abs(sc - 1.0) > 0.005 || r.Font.Length > 0 || r.Color.Length > 0;
                if (r.On.Length == 0 && !styled)
                {
                    sb.Append("      - ").Append(Q(r.Content)).Append('\n');
                    continue;
                }
                // 带样式或对象绑定的揭示写成映射（模型可读可改 scale / font / color）
                var parts = new List<string>();
                if (r.On.Length > 0) parts.Add("on: " + Q(r.On));
                parts.Add("text: " + Q(r.Content));
                if (Math.Abs(sc - 1.0) > 0.005) parts.Add("scale: " + N(sc));
                if (r.Font.Length > 0) parts.Add("font: " + Q(r.Font));
                if (r.Color.Length > 0) parts.Add("color: " + Q(r.Color));
                sb.Append("      - {").Append(string.Join(", ", parts)).Append("}\n");
            }
        }
        if (s.Items.Count > 0)
        {
            sb.Append("    items:\n");
            foreach (var it in s.Items) sb.Append("      - ").Append(Q(it)).Append('\n');
        }
        var geo = s.Blocks.FirstOrDefault(b => b.Type == "geo");
        if (geo is not null) Geo(sb, geo);
        foreach (var b in s.Blocks.Where(b => b.Type == "problem"))
            if (b.Text.Length > 0 && stem.Length == 0) sb.Append("    stem: ").Append(Q(b.Text)).Append('\n');
        if (s.Widget is { } w) Widget(sb, w);
        if (s.Steps.Count > 0)
        {
            sb.Append("    steps:\n");
            foreach (var st in s.Steps)
                sb.Append("      - {label: ").Append(Q(st.Label)).Append(", title: ").Append(Q(st.Title))
                  .Append(", formula: ").Append(Q(st.Formula)).Append(", result: ").Append(Q(st.Result))
                  .Append(", note: ").Append(Q(st.Note)).Append("}\n");
            if (s.StepsLayout.Length > 0) sb.Append("    steps_layout: ").Append(s.StepsLayout).Append('\n');
        }
        if (s.Compare.Count > 0) Cards(sb, "compare", s.Compare, false, false);
        if (s.CardGrid.Count > 0) Cards(sb, "cardGrid", s.CardGrid, s.CardGridVs, s.CardGridEach);
        if (s.Footer.Length > 0) sb.Append("    footer: ").Append(Q(s.Footer)).Append('\n');
        if (s.Table is { } t) Table(sb, t);
        if (s.Figures.Count > 0)
        {
            sb.Append("    figures:\n");
            foreach (var f in s.Figures)
                sb.Append("      - {src: ").Append(Q(f.Src)).Append(", caption: ").Append(Q(f.Caption))
                  .Append(", layout: ").Append(f.Layout.Length > 0 ? f.Layout : "right")
                  .Append(", width: ").Append(N(f.Width))
                  .Append(f.Step > 1 ? ", step: " + f.Step : "")
                  .Append(f.AfterBlock >= -1 ? ", after_block: " + f.AfterBlock : "").Append("}\n");
        }
        if (s.Embed is { Src.Length: > 0 } em)
            sb.Append("    embed: {src: ").Append(Q(em.Src))
              .Append(", caption: ").Append(Q(em.Caption))
              .Append(", layout: ").Append(em.Layout.Length > 0 ? em.Layout : "bottom")
              .Append(", height: ").Append(N(em.Height))
              .Append(", alt: ").Append(Q(em.Alt))
              .Append(em.Step > 1 ? ", step: " + em.Step : "")
              .Append(em.AfterBlock >= -1 ? ", after_block: " + em.AfterBlock : "").Append("}\n");
        if (s.Distribute is { } d)
        {
            sb.Append("    distribute: {animate: ").Append(Q(d.Animate))
              .Append(", factor: ").Append(Q(d.Factor)).Append(", note: ").Append(Q(d.Note)).Append(", terms: [");
            sb.Append(string.Join(", ", d.Terms.Select(t => "{before: " + Q(t.Before) + ", after: " + Q(t.After) + ", changed: " + (t.Changed ? "true" : "false") + "}")));
            sb.Append("]}\n");
        }
        if (s.MoveVisual is { } mv)
        {
            sb.Append("    moveVisual: {before: ").Append(Q(mv.Before)).Append(", after: ").Append(Q(mv.After))
              .Append(", definition: ").Append(Q(mv.Definition)).Append(", basis: ").Append(Q(mv.Basis)).Append(", moves: [");
            sb.Append(string.Join(", ", mv.Moves.Select(m => "{id: " + Q(m.Id) + ", tone: " + Q(m.Tone) + "}")));
            sb.Append("]}\n");
        }
        if (s.ErrorPair is { } ep)
        {
            sb.Append("    errorPair: {question: ").Append(Q(ep.Question))
              .Append(", right: ").Append(ErrorSide(ep.Right))
              .Append(", wrong: ").Append(ErrorSide(ep.Wrong))
              .Append(", foot: ").Append(Q(ep.Foot)).Append("}\n");
        }
        // 元素级字号 / 字体（模型调版面用；只在非默认值时写出）
        if (s.Items.Count > 0) ScaleFont(sb, "itemsScale", s.ItemsScale, "itemsFont", s.ItemsFont);
        if (s.Compare.Count > 0) ScaleFont(sb, "compareScale", s.CompareScale, "compareFont", s.CompareFont);
        if (s.CardGrid.Count > 0) ScaleFont(sb, "cardGridScale", s.CardGridScale, "cardGridFont", s.CardGridFont);
        if (s.Footer.Length > 0) ScaleFont(sb, "footerScale", s.FooterScale, "footerFont", s.FooterFont);
        if (s.Steps.Count > 0) ScaleFont(sb, "stepsScale", s.StepsScale, "stepsFont", s.StepsFont);
        if (s.Table is not null) ScaleFont(sb, "tableScale", s.TableScale, "tableFont", s.TableFont);
        if (s.Distribute is not null) ScaleFont(sb, "distributeScale", s.DistributeScale, "distributeFont", s.DistributeFont);
        if (s.ErrorPair is not null) ScaleFont(sb, "errorPairScale", s.ErrorPairScale, "errorPairFont", s.ErrorPairFont);
    }

    /// <summary>写出非默认的元素级字号倍率（0.6–2，默认 1 不写）与字体（空不写）。</summary>
    private static void ScaleFont(StringBuilder sb, string scaleKey, double scale, string fontKey, string font)
    {
        if (scale > 0 && Math.Abs(scale - 1.0) > 0.005)
            sb.Append("    ").Append(scaleKey).Append(": ").Append(N(scale)).Append('\n');
        if (!string.IsNullOrWhiteSpace(font))
            sb.Append("    ").Append(fontKey).Append(": ").Append(Q(font.Trim())).Append('\n');
    }

    private static string ErrorSide(WholeErrorPairSide? s) =>
        s is null ? "{}" : "{head: " + Q(s.Head) + ", body: " + Q(s.Body) + ", why: " + Q(s.Why)
            + ", hl: [" + string.Join(", ", s.Hl.Select(Q)) + "]}";

    private static string StemOf(WholeSlide s)
    {
        // 装配时 stem 落成了 box / text / problem 块；转回 yaml 时取第一个主内容块。
        // 注意：box 的 Caption 是框题（定义 / 方法…），不属于 stem；把它拼进 stem 会在
        // 「读页 → 改页 → 再读页」的往返里每轮多出一行「定义」，定义卡就出现重复文字。
        foreach (var b in s.Blocks)
        {
            if (b.Type == "problem" && b.Text.Length > 0) return b.Text;
            if (b.Type == "box")
            {
                if (b.Items.Count > 0) return string.Join("\n", b.Items);
                if (b.Text.Length > 0) return b.Text;
            }
            if (b.Type == "text" && b.Text.Length > 0) return b.Text;
        }
        return "";
    }

    private static void Cards(StringBuilder sb, string key, List<WholeCompareCard> cards, bool vs, bool each)
    {
        if (key == "cardGrid")
        {
            sb.Append("    cardGrid:\n      vs: ").Append(vs ? "true" : "false")
              .Append("\n      each: ").Append(each ? "true" : "false").Append("\n      cards:\n");
            foreach (var c in cards) sb.Append("        - ").Append(CardFlow(c)).Append('\n');
            return;
        }
        sb.Append("    compare:\n");
        foreach (var c in cards) sb.Append("      - ").Append(CardFlow(c)).Append('\n');
    }

    private static string CardFlow(WholeCompareCard c)
    {
        var sb = new StringBuilder("{head: ").Append(Q(c.Head)).Append(", mark: ").Append(Q(c.Mark))
          .Append(", tag: ").Append(Q(c.Tag)).Append(", tone: ").Append(c.Tone.Length > 0 ? c.Tone : "blue")
          .Append(", body: ").Append(Q(c.Body));
        if (c.Rows.Count > 0) sb.Append(", rows: [").Append(string.Join(", ", c.Rows.Select(Q))).Append(']');
        sb.Append(", formula: ").Append(Q(c.Formula)).Append(", result: ").Append(Q(c.Result))
          .Append(", verdict: ").Append(Q(c.Verdict));
        if (c.Geo is { } g && (g.Shapes.Count > 0 || g.Marks.Count > 0))
            sb.Append(", geo: ").Append(CardGeoFlow(g));
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>卡片小图（cards[].geo）写成 flow 映射：开关往返不丢图。</summary>
    private static string CardGeoFlow(WholeCardGeo g)
    {
        var parts = new List<string>();
        if (g.Caption.Length > 0) parts.Add("caption: " + Q(g.Caption));
        if (g.Objects.Count > 0)
            parts.Add("objects: [" + string.Join(", ", g.Objects.Select(o =>
                "{id: " + Q(o.Id) + ", type: point, x: " + N(o.X) + ", y: " + N(o.Y) + "}")) + "]");
        if (g.Shapes.Count > 0)
            parts.Add("shapes: [" + string.Join(", ", g.Shapes.Select(GeoShapeFlow)) + "]");
        if (g.Marks.Count > 0)
            parts.Add("marks: [" + string.Join(", ", g.Marks.Select(m =>
                "{type: " + (m.Type.Length > 0 ? m.Type : "angle") + ", at: " + Q(m.At) +
                ", from: " + Q(m.From) + ", to: " + Q(m.To) +
                (m.Label.Length > 0 ? ", label: " + Q(m.Label) : "") +
                (m.Until > 0 ? ", until: " + m.Until : "") +
                (m.Radius > 0 ? ", radius: " + N(m.Radius) : "") +
                (m.LabelDx != 0 ? ", labelDx: " + N(m.LabelDx) : "") +
                (m.LabelDy != 0 ? ", labelDy: " + N(m.LabelDy) : "") + "}")) + "]");
        return "{" + string.Join(", ", parts) + "}";
    }

    private static string GeoShapeFlow(GeoShape sh)
    {
        var parts = new List<string> { "type: " + (sh.Type.Length > 0 ? sh.Type : "segment") };
        if (sh.Names.Count > 0) parts.Add("names: [" + string.Join(", ", sh.Names.Select(Q)) + "]");
        if (sh.Labels.Count > 0) parts.Add("labels: [" + string.Join(", ", sh.Labels.Select(Q)) + "]");
        if (sh.Pts.Count > 0)
            parts.Add("pts: [" + string.Join(", ", sh.Pts.Select(p =>
                "[" + string.Join(", ", p.Select(N)) + "]")) + "]");
        if (sh.Label.Length > 0) parts.Add("label: " + Q(sh.Label));
        if (sh.Dash) parts.Add("dash: true");
        if (sh.Center.Length > 0) parts.Add("center: " + Q(sh.Center));
        if (sh.R > 0) parts.Add("r: " + N(sh.R));
        if (sh.FromDeg != 0) parts.Add("from: " + N(sh.FromDeg));
        if (sh.ToDeg != 0) parts.Add("to: " + N(sh.ToDeg));
        if (sh.Through.Count > 0) parts.Add("through: [" + string.Join(", ", sh.Through.Select(Q)) + "]");
        if (sh.Near.Length > 0) parts.Add("near: " + Q(sh.Near));
        if (sh.Span > 0) parts.Add("span: " + N(sh.Span));
        if (sh.Width > 0) parts.Add("width: " + N(sh.Width));
        if (sh.Dot > 0) parts.Add("dot: " + N(sh.Dot));
        if (sh.Color.Length > 0) parts.Add("color: " + Q(sh.Color));
        if (sh.Until > 0) parts.Add("until: " + sh.Until);
        if (sh.LabelDx.Count > 0 && sh.LabelDx.Any(v => v != 0)) parts.Add("labelDx: " + DList(sh.LabelDx));
        if (sh.LabelDy.Count > 0 && sh.LabelDy.Any(v => v != 0)) parts.Add("labelDy: " + DList(sh.LabelDy));
        return "{" + string.Join(", ", parts) + "}";
    }

    /// <summary>数值列表（顶点字母偏移）：与 labels 一一对应的数组写法。</summary>
    private static string DList(List<double> xs) => "[" + string.Join(", ", xs.Select(N)) + "]";

    private static void Table(StringBuilder sb, WholeTable t)
    {
        sb.Append("    table:\n      caption: ").Append(Q(t.Caption)).Append("\n      note: ").Append(Q(t.Note)).Append('\n');
        if (t.Head.Count > 0)
        {
            sb.Append("      head:\n");
            foreach (var row in t.Head) sb.Append("        - [").Append(string.Join(", ", row.Select(Cell))).Append("]\n");
        }
        sb.Append("      rows:\n");
        foreach (var row in t.Rows) sb.Append("        - [").Append(string.Join(", ", row.Select(Cell))).Append("]\n");
    }

    private static string Cell(WholeTableCell c) =>
        c.Span > 1 ? "{t: " + Q(c.T) + ", span: " + c.Span + "}" : Q(c.T);

    private static void Widget(StringBuilder sb, WholeWidget w)
    {
        sb.Append("    widget:\n      kind: ").Append(w.Kind).Append('\n');
        if (w.Kind == "slider")
        {
            sb.Append("      label: ").Append(Q(w.Label)).Append('\n')
              .Append("      min: ").Append(N(w.Min)).Append('\n')
              .Append("      max: ").Append(N(w.Max)).Append('\n')
              .Append("      step: ").Append(N(w.Step)).Append('\n')
              .Append("      initial: ").Append(N(w.Initial)).Append('\n');
            if (w.Unit.Length > 0) sb.Append("      unit: ").Append(Q(w.Unit)).Append('\n');
            if (w.Readouts.Count > 0)
            {
                sb.Append("      readouts:\n");
                foreach (var r in w.Readouts)
                    sb.Append("        - {label: ").Append(Q(r.Label)).Append(", expr: ").Append(Q(r.Expr)).Append("}\n");
            }
            if (w.Foot.Length > 0) sb.Append("      foot: ").Append(Q(w.Foot)).Append('\n');
            return;
        }
        sb.Append("      bins:\n");
        foreach (var b in w.Bins) sb.Append("        - ").Append(Q(b)).Append('\n');
        sb.Append("      items:\n");
        foreach (var it in w.Items)
            sb.Append("        - {text: ").Append(Q(it.Text)).Append(", bin: ").Append(it.Bin).Append("}\n");
    }

    private static void Geo(StringBuilder sb, WholeBlock g)
    {
        sb.Append("    geo:\n");
        if (g.Caption.Length > 0) sb.Append("      caption: ").Append(Q(g.Caption)).Append('\n');
        if (g.Anim.Length > 0)
        {
            sb.Append("      anim: ").Append(g.Anim).Append('\n');
            if (g.Duration > 0) sb.Append("      duration: ").Append((int)g.Duration).Append('\n');
            if (g.Step > 0) sb.Append("      step: ").Append(g.Step).Append('\n');
            foreach (var (k, v) in new[] { ("preset", g.Preset), ("net", g.Net), ("mode", g.NetMode), ("center", g.Center), ("from", g.From), ("to", g.To) })
                if (v.Length > 0) sb.Append("      ").Append(k).Append(": ").Append(Q(v)).Append('\n');
            foreach (var (k, v) in new[] { ("r", g.R), ("h", g.H), ("r1", g.R1), ("r2", g.R2), ("sweep", (double)g.Sweep), ("angle", (double)g.Angle), ("foldAngle", g.FoldAngle), ("dx", g.Dx), ("dy", g.Dy), ("k", g.K) })
                if (v != 0) sb.Append("      ").Append(k).Append(": ").Append(N(v)).Append('\n');
            if (g.NetDims.Count > 0) sb.Append("      dims: [").Append(string.Join(", ", g.NetDims.Select(N))).Append("]\n");
            if (g.NetWhich > 0) sb.Append("      which: ").Append(g.NetWhich).Append('\n');
            if (g.Cells.Count > 0)
            {
                sb.Append("      cells:\n");
                foreach (var cell in g.Cells)
                    sb.Append("        - [").Append(string.Join(", ", cell.Select(p => "[" + string.Join(", ", p.Select(N)) + "]"))).Append("]\n");
            }
            if (g.Axis.Count > 0) sb.Append("      axis: [").Append(string.Join(", ", g.Axis.Select(Q))).Append("]\n");
        }
        if (g.Objects.Count > 0)
        {
            sb.Append("      objects:\n");
            foreach (var o in g.Objects.Where(o => !o.Gen))
            {
                sb.Append("        - {id: ").Append(Q(o.Id)).Append(", type: ").Append(o.Type);
                if (o.Type == "point")
                {
                    if (o.Orbit is { } ob)
                        sb.Append(", orbit: {center: ").Append(Q(ob.Center)).Append(", r: ").Append(N(ob.R)).Append(", deg: ").Append(Q(ob.Deg)).Append('}');
                    else if (o.XExpr.Length > 0 || o.YExpr.Length > 0)
                        sb.Append(", x: ").Append(Q(o.XExpr.Length > 0 ? o.XExpr : N(o.X))).Append(", y: ").Append(Q(o.YExpr.Length > 0 ? o.YExpr : N(o.Y)));
                    else sb.Append(", x: ").Append(N(o.X)).Append(", y: ").Append(N(o.Y));
                }
                else
                {
                    foreach (var (k, v) in new[] { ("a", o.A), ("b", o.B), ("p", o.P), ("c1", o.C1), ("c2", o.C2), ("center", o.Center), ("src", o.Src) })
                        if (v.Length > 0) sb.Append(", ").Append(k).Append(": ").Append(Q(v));
                    foreach (var (k, v) in new[] { ("line", o.Line), ("l1", o.L1), ("l2", o.L2), ("through1", o.Through1), ("through2", o.Through2) })
                        if (v.Count > 0) sb.Append(", ").Append(k).Append(": [").Append(string.Join(", ", v.Select(Q))).Append(']');
                    if (o.R1 > 0) sb.Append(", r1: ").Append(N(o.R1));
                    if (o.R2 > 0) sb.Append(", r2: ").Append(N(o.R2));
                    if (o.Ratio.Length > 0) sb.Append(", ratio: ").Append(Q(o.Ratio));
                    if (o.Side < 0) sb.Append(", side: -1");
                }
                sb.Append("}\n");
            }
        }
        if (g.Shapes.Count > 0)
        {
            sb.Append("      shapes:\n");
            foreach (var sh in g.Shapes.Where(x => !x.Gen))
            {
                sb.Append("        - {type: ").Append(sh.Type);
                if (sh.Names.Count > 0) sb.Append(", names: [").Append(string.Join(", ", sh.Names.Select(Q))).Append(']');
                if (sh.Labels.Count > 0) sb.Append(", labels: [").Append(string.Join(", ", sh.Labels.Select(x => x.Length == 0 ? "''" : Q(x)))).Append(']');
                if (sh.Label.Length > 0) sb.Append(", label: ").Append(Q(sh.Label));
                if (sh.Pts.Count > 0 && sh.Names.Count == 0)
                    sb.Append(", pts: [").Append(string.Join(", ", sh.Pts.Select(p => "[" + string.Join(", ", p.Select(N)) + "]"))).Append(']');
                if (sh.Center.Length > 0) sb.Append(", center: ").Append(Q(sh.Center));
                if (sh.R > 0) sb.Append(", r: ").Append(N(sh.R));
                if (sh.Color.Length > 0) sb.Append(", color: ").Append(Q(sh.Color));
                if (sh.Width > 0) sb.Append(", width: ").Append(N(sh.Width));
                if (sh.Dot > 0) sb.Append(", dot: ").Append(N(sh.Dot));
                if (sh.Dash) sb.Append(", dash: true");
                if (sh.Fixed) sb.Append(", fixed: true");
                if (sh.Step > 1) sb.Append(", step: ").Append(sh.Step);
                if (sh.Until > 0) sb.Append(", until: ").Append(sh.Until);
                if (sh.Expr.Length > 0) sb.Append(", expr: ").Append(Q(sh.Expr));
                if (sh.LabelDx.Count > 0 && sh.LabelDx.Any(v => v != 0))
                    sb.Append(", labelDx: ").Append(DList(sh.LabelDx));
                if (sh.LabelDy.Count > 0 && sh.LabelDy.Any(v => v != 0))
                    sb.Append(", labelDy: ").Append(DList(sh.LabelDy));
                sb.Append("}\n");
            }
        }
        if (g.Marks.Count > 0)
        {
            sb.Append("      marks:\n");
            foreach (var m in g.Marks)
            {
                sb.Append("        - {type: ").Append(m.Type);
                foreach (var (k, v) in new[] { ("at", m.At), ("from", m.From), ("to", m.To), ("label", m.Label) })
                    if (v.Length > 0) sb.Append(", ").Append(k).Append(": ").Append(Q(v));
                if (m.Color.Length > 0) sb.Append(", color: ").Append(Q(m.Color));
                if (m.LabelDx != 0) sb.Append(", labelDx: ").Append(N(m.LabelDx));
                if (m.LabelDy != 0) sb.Append(", labelDy: ").Append(N(m.LabelDy));
                if (m.Step > 1) sb.Append(", step: ").Append(m.Step);
                if (m.Until > 0) sb.Append(", until: ").Append(m.Until);
                sb.Append("}\n");
            }
        }
    }

    private static string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Q(string s)
    {
        if (s.Length == 0) return "''";
        var sb = new StringBuilder("\"");
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.Append('"').ToString();
    }
}