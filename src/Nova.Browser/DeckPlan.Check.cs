using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Nova.Browser;

public static partial class DeckPlan
{
    /// <summary>
    /// 全课硬校验：能确定修复的直接改，返回的每条都写明改了什么。
    /// <paramref name="trustPlan"/> = 页数 / 分钟来自导入的规格：
    /// 分钟数是权威，不做等比调整，只在偏差 &gt; 1 分钟时报告。
    /// </summary>
    public static List<string> Check(WholeLesson lesson, bool trustPlan = false)
    {
        var issues = new List<string>();
        var slides = lesson.Cycles.SelectMany(c => c.Slides).ToList();
        if (slides.Count == 0) return issues;

        // 表格整理必须先于校验：省略 head 时首行会被提升为表头，
        // 校验若跑在整理之前，首行的跨列被误报「数据行跨列」、高亮行按提升前的行数校验（越界漏报）。
        // 但「表头超过 2 行」要按整理前的原始行数报，否则整理把证据夹掉了，校验就漏报。
        var rawHeadRows = new Dictionary<WholeSlide, int>();
        foreach (var s in slides)
        {
            if (s.Table is null) continue;
            rawHeadRows[s] = s.Table.Head?.Count ?? 0;
            s.Table = WholeLessonHtml.NormalizeTable(s.Table);
        }

        // 0.0 定义卡防滥用：define 页只放教材原话的定义 / 法则 / 结论（陈述句）
        var (defAsPractice, defRecap) = FixDefineMisuse(lesson);
        if (defAsPractice.Count > 0)
            issues.Add($"定义卡被误用为提问：{defAsPractice.Count} 页已改为练习页（{string.Join("、", defAsPractice.Take(3))}）；define 只放教材原话定义");
        if (defRecap.Count > 0)
            issues.Add($"定义卡内容不是定义：{defRecap.Count} 页框题已改为提示/要点等（{string.Join("、", defRecap.Take(3))}）；define 只放教材原话定义");

        // 0. 定义页必须有可见定义（只在揭示里学生看不到）
        var fixedDef = EnsureDefineVisible(lesson);
        if (fixedDef > 0) issues.Add($"定义页缺少可见定义：{fixedDef} 页，已把定义补进正文主区");

        // 0.1 有交互件的页：正文里不要再把卡片里的式子列一遍
        var dup = DropWidgetDuplicateBlocks(lesson);
        if (dup > 0) issues.Add($"与交互件重复的对象清单：{dup} 页已去掉（卡片里已经有这些对象）");

        // 0.2 待判断的式子只在揭示里：补到正文主区（只补对象，不补答案）
        var added = EnsureQuestionObjectsVisible(lesson);
        if (added > 0) issues.Add($"题目对象补进正文：{added} 页（原来只在揭示里，学生看不到要判断什么）");

        // 0.3 拖拽卡判错（「不是一元一次」被当成「不是方程」）：按筐名重新判一遍
        var binsFixed = FixDragSortBins(lesson);
        if (binsFixed > 0) issues.Add($"拖拽卡判错：{binsFixed} 张已按筐名纠正（是 / 不是方程，或 一元一次）");

        // 0.4 定义表述：把旧版「等号两边都是整式」统一成教材原话
        var wording = NormalizeDefinitionWording(lesson);
        if (wording > 0) issues.Add($"定义表述：{wording} 处已改回教材原话「含有未知数的式子都是整式」");

        // 1. 死页与展示页占比
        var dead = slides.Count(s => string.IsNullOrWhiteSpace(s.Do));
        if (dead > 0) issues.Add($"死页：{dead} 页没有「学生做」，请重写或标成演示页");
        var show = slides.Count(s => s.Type is "cover" or "demo" or "summary" or "homework" or "generic");
        if (slides.Count >= 10 && show * 2 > slides.Count)
            issues.Add($"展示页偏多：{show}/{slides.Count} 页没有学生动作（动作页应 ≥ 50%）");

        // 2. 时长偏差：规格里的分钟是权威（不改），模型排的页才自动等比调整
        var sum = slides.Sum(s => s.Minutes);
        if (lesson.Duration > 0 && sum > 0)
        {
            if (trustPlan)
            {
                if (Math.Abs(sum - lesson.Duration) > 1)
                    issues.Add($"时长偏差：页面合计 {sum:0.#} 分钟，与课时 {lesson.Duration} 分钟差 {Math.Abs(sum - lesson.Duration):0.#} 分钟（规格原样保留，请回 YAML 调整）");
            }
            else if (Math.Abs(sum - lesson.Duration) > lesson.Duration * 0.15)
            {
                var k = lesson.Duration / sum;
                foreach (var s in slides)
                    s.Minutes = Math.Clamp(Math.Round(s.Minutes * k * 10) / 10, 0.5, 40);
                issues.Add($"时长偏差：页面合计 {sum:0.#} 分钟，已按 {lesson.Duration} 分钟等比调整");
            }
        }

        // 3. 核心页缺失：按信息量标 3 页
        if (!slides.Any(s => s.Core))
        {
            foreach (var s in slides.OrderByDescending(Weight).Take(3)) s.Core = true;
            issues.Add("核心页缺失：已按信息量标出 3 页为不可删");
        }

        // 4. 题面不完整：只有条件、没有可执行的任务（没有问号，也没有 problem 块）
        var noQ = slides.Count(s =>
        {
            if (s.Type is "define" or "cover" or "summary" or "homework") return false;
            var text = string.Join(" ", (s.Blocks ?? [])
                .Where(b => b.Type is "text" or "box")
                .Select(b => b.Text + " " + b.Caption + " " + string.Join(" ", b.Items)));
            var hasTask = new[] { "判断", "下列", "求", "解方程", "列方程", "计算", "化简", "证明", "说明理由", "比较", "写出",
                    "检验", "是不是", "回答", "完成", "指出", "填", "选择", "连线", "分类", "归纳", "观察", "思考" }
                .Any(k => text.Contains(k));
            return text.Length >= 30 && text.Any(char.IsDigit) && !hasTask &&
                   !text.Contains('？') && !text.Contains('?') &&
                   !(s.Blocks ?? []).Any(b => b.Type == "problem");
        });
        if (noQ > 0)
            issues.Add($"题面缺问题：{noQ} 页只有条件、没有问句（可在课件编辑器里补上问题，或重排这一环节）");

        // 5. 题目对象只在揭示里
        var hiddenObjects = slides.Count(s => TryHiddenObjects(s, out _));
        if (hiddenObjects > 0)
            issues.Add($"题目对象只在揭示里：{hiddenObjects} 页的式子没有在主区列出（可在课件编辑器里把它补到题干下）");

        // 6. 标题唯一：同一标题出现两次，讲课时会分不清讲到哪一页
        var dupTitles = slides
            .Where(s => !string.IsNullOrWhiteSpace(s.Title))
            .GroupBy(s => s.Title.Trim())
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (dupTitles.Count > 0)
            issues.Add($"标题重复：{string.Join("、", dupTitles.Take(4))}（每页标题应唯一）");

        // 7. 揭示与题干对不上：reveals 绑定的对象（on，或「式子 → 结论」箭头左边）必须在本页题干 / 卡片里
        var badReveals = 0;
        var badSamples = new List<string>();
        foreach (var s in slides)
        {
            var hay = RevealHaystack(s);
            foreach (var r in s.Reveal)
            {
                var obj = RevealObject(r);
                if (obj.Length == 0 || hay.Contains(obj)) continue;
                badReveals++;
                if (badSamples.Count < 3) badSamples.Add($"{s.Title}「{obj}」");
            }
        }
        if (badReveals > 0)
            issues.Add($"揭示对不上题干：{badReveals} 条（{string.Join("、", badSamples)}），请核对 reveals 是否配错了题");

        // 8. 插图：缺图 / 宽越界 / layout 非法 / anchor 不在题干 / 题干引用了图却没有 figures
        var figMissing = new List<string>();
        var figBad = 0;
        var figAnchor = 0;
        var embMissing = new List<string>();
        var embBad = 0;
        var embExt = 0;
        foreach (var s in slides)
        {
            var hay = SlideText(s);
            var refMatch = Regex.Match(hay, @"图\s*\d+\s*[\.\-－]\s*\d+");
            if (refMatch.Success && s.Figures.Count == 0 && !GeoHasCaption(s, refMatch.Value))
                figMissing.Add($"{s.Title}（题干引用了{refMatch.Value}）");
            foreach (var f in s.Figures)
            {
                if (f.Data.Length == 0) { figMissing.Add($"{s.Title}（{f.Src}）"); continue; }
                if (f.Layout is not ("right" or "left" or "top" or "bottom")) { f.Layout = "right"; figBad++; }
                // 宽度只在左右并排时起作用（上下排一律整行），所以上下排的 1.0 不当作错误
                if (f.Layout is "right" or "left" && (f.Width < 0.15 || f.Width > 0.45)) { f.Width = 0.3; figBad++; }
                if (f.Anchor.Length > 0 && !hay.Contains(f.Anchor)) figAnchor++;
            }
            // 外部教具（包间）：只收本地自包含 HTML；缺文件 / 外链 / 超大 / 参数越界都报
            if (s.Embed is { } em)
            {
                if (em.Src.Length == 0) embMissing.Add($"{s.Title}（src 为空）");
                else if (em.Src.Contains("://") || Path.IsPathRooted(em.Src)) { embBad++; }
                else if (em.Html.Length == 0) embMissing.Add($"{s.Title}（{em.Src}）");
                else if (em.Html.Length > EmbedMaxBytes) embBad++;
                else if (Regex.IsMatch(em.Html, @"(?:src|href)\s*=\s*[""']?\s*(?:https?:)?//|@import\s+url\(\s*[""']?\s*(?:https?:)?//|url\(\s*[""']?\s*(?:https?:)?//",
                             RegexOptions.IgnoreCase)) embExt++;
                if (em.Layout is not ("bottom" or "top" or "right" or "left")) { em.Layout = "bottom"; embBad++; }
                if (em.Height is < 0 or > 1) { em.Height = 0; embBad++; }
            }
        }
        if (figMissing.Count > 0)
            issues.Add($"缺图：{figMissing.Count} 张（{string.Join("、", figMissing.Take(3))}）——figures 的 src 要相对 lesson.yaml 存在");
        if (figBad > 0)
            issues.Add($"插图参数：{figBad} 处已修正（宽度夹到 0.15–0.45、layout 回 right）");
        if (figAnchor > 0)
            issues.Add($"插图 anchor：{figAnchor} 处写的对象不在题干里，请核对挂的位置");
        if (embMissing.Count > 0)
            issues.Add($"缺包间：{embMissing.Count} 页（{string.Join("、", embMissing.Take(3))}）——embed.src 要相对 lesson.yaml 存在、是 ≤5MB 的 .html");
        if (embBad > 0)
            issues.Add($"包间参数：{embBad} 处已修正（src 只收本地相对路径的 .html；layout 回 bottom；height 夹 0–1）");
        if (embExt > 0)
            issues.Add($"包间含外部引用：{embExt} 页引用了外部脚本 / 图片——断网会缺资源，请把素材内联进 HTML");

        // 9. 对比卡：必须恰好两张（第三张不会显示）；两张都空也算错
        var cmpBad = slides
            .Where(s => s.Compare.Count > 0 && s.Compare.Count != 2)
            .Select(s => $"{s.Title}（{s.Compare.Count} 张）")
            .ToList();
        if (cmpBad.Count > 0)
            issues.Add($"对比卡不是两张：{string.Join("、", cmpBad.Take(3))}（compare 必须恰好 2 项，多余的不显示）");

        // 9.5 易错对比卡（errorPair）：两侧都要有式子；hl 必须能在对应式子里找到（找不到不会报错但不生效）
        var errpBad = slides.Where(s => s.ErrorPair is not null &&
                (s.ErrorPair.Right is null || s.ErrorPair.Wrong is null))
            .Select(s => s.Title).ToList();
        if (errpBad.Count > 0)
            issues.Add($"易错对比卡缺一侧：{string.Join("、", errpBad.Take(3))}（right / wrong 两侧都要写式子）");
        var errpHlMiss = slides.Where(s => s.ErrorPair is not null &&
                (HlMiss(s.ErrorPair.Right) || HlMiss(s.ErrorPair.Wrong)))
            .Select(s => s.Title).ToList();
        if (errpHlMiss.Count > 0)
            issues.Add($"易错对比卡高亮没对上：{string.Join("、", errpHlMiss.Take(3))}（hl 要逐字匹配式子原文，如 +2x / -\\frac{{1}}{{2}}）");

        // 9.6 移项搬家图（moveVisual）：每个 move 的 id 必须在 before / after 各标记一次
        var mvBad = slides.Where(s => s.MoveVisual is not null &&
                s.MoveVisual.Moves.Any(m =>
                    !s.MoveVisual.Before.Contains("{" + m.Id + "}", StringComparison.Ordinal) ||
                    !s.MoveVisual.After.Contains("{" + m.Id + "}", StringComparison.Ordinal)))
            .Select(s => s.Title).ToList();
        if (mvBad.Count > 0)
            issues.Add($"搬家图连线对不上：{string.Join("、", mvBad.Take(3))}（moves 的 id 要在 before / after 里各用 {{id}}…{{/id}} 标记一次）");

        // 9.7 搬家图等式守恒（确定性）：after 必须是 before 把被标记的项搬到另一边并变号。
        //     ① 去掉标记后，左右两边各自逐字相同（除被搬运的项以外没改别的）
        //     ② 每个 move 的「搬家前 / 搬家后」文字必须只差一个负号（学生最容易漏的就是这个）
        var mvSign = new List<string>();
        foreach (var s in slides)
        {
            var mv = s.MoveVisual;
            if (mv is null) continue;
            var before = StripMarked(mv.Before);
            var after = StripMarked(mv.After);
            var bi = before.IndexOf('=');
            var ai = after.IndexOf('=');
            if (bi > 0 && ai > 0 &&
                (NormExpr(before[..bi]) != NormExpr(after[..ai]) ||
                 NormExpr(before[(bi + 1)..]) != NormExpr(after[(ai + 1)..])))
                mvSign.Add($"{s.Title}（左右两边除搬运项外还有别的变化）");
            foreach (var m in mv.Moves)
            {
                var bt = MarkedText(mv.Before, m.Id);
                var at = MarkedText(mv.After, m.Id);
                if (bt is null || at is null) continue;
                if (NormExpr(SignFlip(at)) != NormExpr(bt))
                    mvSign.Add($"{s.Title}（{bt.Trim()} → {at.Trim()} 没变号）");
            }
        }
        if (mvSign.Count > 0)
            issues.Add($"搬家图没变号：{string.Join("、", mvSign.Take(3))}（移项要变号：after 里被搬过去的项必须取反）");

        // 9.8 流程条链式（确定性）：下一步的原式要等于上一步的结果。
        //     v4 只渲染一次 formula（之后都取上一步 result），抄错会让学生看到断层。
        var chainBad = new List<string>();
        foreach (var s in slides)
        {
            for (var k = 1; k < s.Steps.Count; k++)
            {
                var prev = s.Steps[k - 1].Result;
                var cur = s.Steps[k].Formula;
                if (string.IsNullOrWhiteSpace(prev) || string.IsNullOrWhiteSpace(cur)) continue;
                if (NormExpr(prev) != NormExpr(cur))
                    chainBad.Add($"{s.Title}（第 {k + 1} 步「{cur.Trim()}」≠ 上一步结果「{prev.Trim()}」）");
            }
        }
        if (chainBad.Count > 0)
            issues.Add($"流程条步骤不衔接：{string.Join("、", chainBad.Take(3))}（下一步的 formula 要等于上一步的 result）");

        // 9.9 易错卡「只差高亮处」（确定性）：两侧正文去掉 hl 之后必须完全一致，
        //     否则学生看不出「错在哪一处」，对比卡就只剩下两张不一样的式子。
        var errpDiff = new List<string>();
        foreach (var s in slides)
        {
            var ep = s.ErrorPair;
            if (ep?.Right is null || ep.Wrong is null) continue;
            if (ep.Right.Hl.Count == 0 && ep.Wrong.Hl.Count == 0) continue;
            if (NormExpr(StripAll(ep.Right.Body, ep.Right.Hl)) != NormExpr(StripAll(ep.Wrong.Body, ep.Wrong.Hl)))
                errpDiff.Add(s.Title);
        }
        if (errpDiff.Count > 0)
            issues.Add($"易错卡差异不止高亮处：{string.Join("、", errpDiff.Take(3))}（right / wrong 除 hl 那一处外要逐字相同）");

        // 9.10 几何图元类型（确定性）：播放端只认下面这些 type，其它类型以前会静默画不出来（空白框）。
        var geoSure = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "point", "segment", "line", "ray", "polygon", "polyline",
            "rect", "circle", "arc", "axes", "numberline", "func",
        };
        var geoBad = slides.SelectMany(s => (s.Blocks ?? [])
                .Where(b => string.Equals(b.Type, "geo", StringComparison.OrdinalIgnoreCase))
                .SelectMany(b => (b.Shapes ?? [])
                    .Where(sh => !geoSure.Contains(sh.Type ?? ""))
                    .Select(sh => $"{s.Title}（{sh.Type}）")))
            .ToList();
        if (geoBad.Count > 0)
            issues.Add($"几何图元不支持：{string.Join("、", geoBad.Take(3))}（播放端只支持 点/线段/直线/射线/多边形/折线/矩形/圆/弧/坐标系/数轴/函数，其它类型要换成这些）");

        // 9.10b 构造点（point/midpoint/foot/intersection）：类型要认、引用要解得出来，
        //       否则图会缺线或缺点（以前只能写死坐标，点一动全错）。
        var geoBlocks = slides.SelectMany(s => (s.Blocks ?? [])
                .Where(b => string.Equals(b.Type, "geo", StringComparison.OrdinalIgnoreCase))
                .Select(b => (Title: s.Title, Block: b)))
            .ToList();
        var objSure = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "point", "midpoint", "divide", "foot", "intersection", "circleintersect", "linecircleintersect",
        };
        var geoObjBad = new List<string>();
        var geoRefBad = new List<string>();
        var geoArcBad = new List<string>();
        var geoMarkBad = new List<string>();
        var geoRotateBad = new List<string>();
        var geoUntilBad = new List<string>();
        foreach (var (title, block) in geoBlocks)
        {
            var objs = block.Objects ?? [];
            var ids = objs.Where(o => !string.IsNullOrWhiteSpace(o?.Id))
                .Select(o => o!.Id.Trim()).ToHashSet(StringComparer.Ordinal);
            foreach (var o in objs)
            {
                if (o is null) continue;
                var t = (o.Type ?? "").Trim();
                if (!objSure.Contains(t)) { geoObjBad.Add($"{title}（{t}）"); continue; }
                string[] refs = t.ToLowerInvariant() switch
                {
                    "midpoint" => [o.A, o.B],
                    "divide" => [o.A, o.B],
                    "foot" => [o.P, o.Line.ElementAtOrDefault(0) ?? "", o.Line.ElementAtOrDefault(1) ?? ""],
                    "intersection" =>
                    [
                        o.L1.ElementAtOrDefault(0) ?? "", o.L1.ElementAtOrDefault(1) ?? "",
                        o.L2.ElementAtOrDefault(0) ?? "", o.L2.ElementAtOrDefault(1) ?? "",
                    ],
                    "circleintersect" =>
                    [
                        o.C1, o.C2,
                        .. o.Through1,
                        .. o.Through2,
                    ],
                    "linecircleintersect" =>
                    [
                        o.Center,
                        o.Line.ElementAtOrDefault(0) ?? "", o.Line.ElementAtOrDefault(1) ?? "",
                        .. o.Through1,
                    ],
                    _ => [],
                };
                if (refs.Any(r => string.IsNullOrWhiteSpace(r) || !ids.Contains(r.Trim())))
                    geoRefBad.Add($"{title}（{o.Id}）");
                if (t.Equals("circleintersect", StringComparison.OrdinalIgnoreCase) &&
                    ((o.R1 <= 0 && o.Through1.Count == 0) ||
                     (o.R2 <= 0 && o.Through2.Count == 0)))
                    geoArcBad.Add($"{title}（{o.Id}）");
                if (t.Equals("linecircleintersect", StringComparison.OrdinalIgnoreCase) &&
                    o.R1 <= 0 && o.Through1.Count == 0)
                    geoArcBad.Add($"{title}（{o.Id}）");
            }
            foreach (var sh in block.Shapes ?? [])
                foreach (var nm in sh.Names ?? [])
                    if (!string.IsNullOrWhiteSpace(nm) && !ids.Contains(nm.Trim()))
                        geoRefBad.Add($"{title}（{nm}）");
            // 标注引用：at/from/to 必须落在某个图元画出的字母里（labels / names / label），
            // 否则标注会静默消失——学生看不到直角 / 角 / 等长刻线，老师也不知道为什么。
            var labelSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sh in block.Shapes ?? [])
            {
                if (!string.IsNullOrWhiteSpace(sh.Label)) labelSet.Add(sh.Label.Trim());
                foreach (var l in sh.Labels ?? [])
                    if (!string.IsNullOrWhiteSpace(l)) labelSet.Add(l.Trim());
                foreach (var nm in sh.Names ?? [])
                    if (!string.IsNullOrWhiteSpace(nm)) labelSet.Add(nm.Trim());
            }
            foreach (var mk in block.Marks ?? [])
            {
                if (mk is null) continue;
                var mkType = (mk.Type ?? "").ToLowerInvariant();
                string[] refs = mkType is "tick" or "len"
                    ? (mk.At.Trim().Length > 0 ? [mk.At] : [mk.From, mk.To])
                    : [mk.At, mk.From, mk.To];
                if (refs.Any(r => string.IsNullOrWhiteSpace(r) || !labelSet.Contains(r.Trim())))
                {
                    var tag = mk.At.Trim().Length > 0 ? mk.At : mk.From + "-" + mk.To;
                    geoMarkBad.Add($"{title}（{mk.Type} {tag}）");
                }
            }
            // 显隐窗口（until）：until = 第几拍消失；写 0 / 不写 = 永久可见（旧行为）。
            // until < step 的图元一拍都看不到（显然写错）；until > 8 时 +1 拍会超出 9 档上限。
            var untilBad = new List<string>();
            foreach (var sh in block.Shapes ?? [])
            {
                if (sh.Until > 8) untilBad.Add($"{sh.Type} until {sh.Until}");
                else if (sh.Until > 0 && sh.Until < sh.Step) untilBad.Add($"{sh.Type} step {sh.Step} > until {sh.Until}");
            }
            foreach (var mk in block.Marks ?? [])
            {
                if (mk.Until > 8) untilBad.Add($"{mk.Type} until {mk.Until}");
                else if (mk.Until > 0 && mk.Until < mk.Step) untilBad.Add($"{mk.Type} step {mk.Step} > until {mk.Until}");
            }
            foreach (var x in untilBad.Take(3))
                geoUntilBad.Add($"{title}（{x}）");
            // rotate 动画：必须有一条 ray 图元（names[0]=旋转中心，names[1] 定起始方向），sweep 正逆时针 / 负顺时针，绝对值 1–360。
            // 缺了会静默画不出动画——老师在课堂上才发现，必须在这里报出来。
            if (string.Equals(block.Anim, "rotate", StringComparison.OrdinalIgnoreCase))
            {
                var rays = (block.Shapes ?? [])
                    .Where(sh => string.Equals(sh.Type, "ray", StringComparison.OrdinalIgnoreCase)).ToList();
                var sweep = block.Sweep != 0 ? block.Sweep : block.Angle;
                if (rays.Count == 0 || (rays[0].Names ?? []).Count < 2)
                    geoRotateBad.Add($"{title}（缺起始射线）");
                else if (sweep is 0 or < -360 or > 360)
                    geoRotateBad.Add($"{title}（sweep 需 -360–-1 或 1–360，负数=顺时针）");
            }
        }
        if (geoObjBad.Count > 0)
            issues.Add($"几何构造点类型不支持：{string.Join("、", geoObjBad.Distinct().Take(3))}（只支持 point / midpoint / divide / foot / intersection / circleIntersect / lineCircleIntersect）");
        if (geoRefBad.Count > 0)
            issues.Add($"几何构造点引用不到：{string.Join("、", geoRefBad.Distinct().Take(3))}（midpoint/divide/foot/intersection/两交点 和 names 只能引用 objects 里定义过的 id）");
        if (geoArcBad.Count > 0)
            issues.Add($"交点缺少半径：{string.Join("、", geoArcBad.Distinct().Take(3))}（r1 或 through1 每张圆至少给一个；两圆交点 r2/through2 也要）");
        if (geoMarkBad.Count > 0)
            issues.Add($"几何标注引用不到：{string.Join("、", geoMarkBad.Distinct().Take(3))}（right/angle/tick/len 的 at/from/to 必须出现在某个图元的 labels / names 里）");
        if (geoUntilBad.Count > 0)
            issues.Add($"几何显隐窗口写错：{string.Join("、", geoUntilBad.Distinct().Take(3))}（until = 第几拍消失，0/不写 = 永久可见；必须 ≥ step 且 ≤ 8）");
        if (geoRotateBad.Count > 0)
            issues.Add($"几何动画参数不对：{string.Join("、", geoRotateBad.Distinct().Take(3))}（rotate 必须有一条 ray 图元、names 写 [旋转中心, 起点]，并给 sweep -360–-1 或 1–360，负数=顺时针）");

        // 9.10c 几何动画（geo.anim）：类型只认 point / line / plane；plane 必须给预设，
        //        预设的参数必须齐（圆柱 / 圆锥 / 球要 r（球还要 r 当半径），圆台要 r1 / r2 / h），否则动画放不出来。
        var geoAnimBad = new List<string>();
        var geoFoldRefBad = new List<string>();   // 折痕引用的点名（在动画循环里查，汇总要在循环之后）
        var geoXformRefBad = new List<string>();  // 变换 center / from / to 引用的点名
        foreach (var (title, block) in geoBlocks)
        {
            var anim = (block.Anim ?? "").Trim().ToLowerInvariant();
            if (anim.Length == 0) continue;
            if (anim is not ("point" or "line" or "plane" or "rotate" or "reflect" or "net" or "stack" or "translate" or "spin" or "dilate"))
            {
                geoAnimBad.Add($"{title}（anim: {block.Anim}）");
                continue;
            }
            if (anim is "translate" or "spin" or "dilate")
            {
                var xIds = (block.Objects ?? []).Where(o => !string.IsNullOrWhiteSpace(o?.Id))
                    .Select(o => o!.Id.Trim()).ToHashSet(StringComparer.Ordinal);
                void XRef(string? n, string what)
                {
                    n = (n ?? "").Trim();
                    if (n.Length > 0 && !xIds.Contains(n)) geoXformRefBad.Add($"{title}（{what} {n}）");
                }
                if (anim == "translate")
                {
                    if (block.From.Length > 0 || block.To.Length > 0)
                    {
                        if (block.From.Length == 0 || block.To.Length == 0)
                            geoAnimBad.Add($"{title}（translate 的 from/to 要成对给点名）");
                        XRef(block.From, "from"); XRef(block.To, "to");
                    }
                    else if (block.Dx == 0 && block.Dy == 0)
                        geoAnimBad.Add($"{title}（translate 要给 from/to 点名或非零 dx/dy）");
                }
                else
                {
                    if (block.Center.Length == 0) geoAnimBad.Add($"{title}（{anim} 要给 center 点名）");
                    XRef(block.Center, "center");
                    if (anim == "spin" && block.Angle == 0 && block.Sweep == 0)
                        geoAnimBad.Add($"{title}（spin 要给 angle，逆时针为正）");
                    if (anim == "dilate" && block.K == 0)
                        geoAnimBad.Add($"{title}（dilate 要给 k，可负、0 非法）");
                }
                // 被变换的图元要按名字引用点：像的坐标由 Nova 解算，手写 pts 跟不上变换
                // （fixed 参照图元除外：它不动，手写 pts 完全合法）
                foreach (var sh in block.Shapes)
                {
                    if (!GeoTransform.Transformable(sh.Type) || sh.Fixed) continue;
                    var hasRef = sh.Type switch
                    {
                        "point" => sh.Names.Count > 0 || sh.Label.Length > 0,
                        "circle" or "arc" => sh.Center.Length > 0 || sh.Names.Count > 0,
                        _ => sh.Names.Count > 0,
                    };
                    if (!hasRef && sh.Pts.Count > 0)
                        geoAnimBad.Add($"{title}（变换页的 {sh.Type} 请用 names 引用点名）");
                }
                if (!block.Shapes.Any(sh => GeoTransform.Transformable(sh.Type) && !sh.Fixed))
                    geoAnimBad.Add($"{title}（变换页没有可动图元：全写了 fixed）");
                continue;
            }
            if (anim == "reflect")
            {
                // 折痕：axis 两点，或 crease 推导（垂直平分线 / 把顶点折到某边上）
                var cr = block.Crease;
                var hasAxis = block.Axis.Count == 2;
                var hasCrease = cr is not null &&
                    (cr.PerpBisector.Count == 2 ||
                     (cr.Vertex.Length > 0 && cr.Onto.Count == 2 && cr.Through.Length > 0));
                if (!hasAxis && !hasCrease)
                {
                    geoAnimBad.Add($"{title}（reflect 要给 axis: [两点] 或 crease 推导）");
                    continue;
                }
                if (!block.Shapes.Any(sh =>
                    string.Equals(sh.Type, "ray", StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(sh.Type, "polygon", StringComparison.OrdinalIgnoreCase) &&
                     (sh.Pts.Count >= 3 || sh.Names.Count >= 3))))
                {
                    geoAnimBad.Add($"{title}（reflect 要有一条 ray 或一个 polygon 当被翻折的图形）");
                    continue;
                }
                // 折痕 / 推导引用的点名必须解得出来，否则动画静默不播
                var objIds = (block.Objects ?? []).Where(o => !string.IsNullOrWhiteSpace(o?.Id))
                    .Select(o => o!.Id.Trim()).ToHashSet(StringComparer.Ordinal);
                var foldRefs = new List<string>(block.Axis);
                if (cr is not null)
                {
                    foldRefs.AddRange(cr.PerpBisector);
                    foldRefs.AddRange(cr.Onto);
                    if (cr.Vertex.Length > 0) foldRefs.Add(cr.Vertex);
                    if (cr.Through.Length > 0) foldRefs.Add(cr.Through);
                    if (cr.Near.Length > 0) foldRefs.Add(cr.Near);
                }
                if (block.Side.Length > 0 && block.Side is not ("both" or "+1" or "-1")) foldRefs.Add(block.Side);
                foreach (var r in foldRefs.Where(x => !string.IsNullOrWhiteSpace(x)))
                    if (!objIds.Contains(r.Trim())) geoFoldRefBad.Add($"{title}（{r}）");
                // 凹多边形：半平面裁剪会产生多余连接边，教材折叠题请用凸多边形
                foreach (var sh in block.Shapes.Where(x => string.Equals(x.Type, "polygon", StringComparison.OrdinalIgnoreCase)))
                {
                    var pp = sh.Pts;
                    if (pp.Count < 4) continue;
                    var pos = false; var neg = false;
                    for (var i = 0; i < pp.Count; i++)
                    {
                        var a = pp[i]; var b2 = pp[(i + 1) % pp.Count]; var c2 = pp[(i + 2) % pp.Count];
                        var z = (b2[0] - a[0]) * (c2[1] - b2[1]) - (b2[1] - a[1]) * (c2[0] - b2[0]);
                        if (z > 1e-6) pos = true; else if (z < -1e-6) neg = true;
                    }
                    if (pos && neg) geoAnimBad.Add($"{title}（凹多边形折叠会画出多余连接边，建议拆成凸多边形）");
                }
                continue;
            }
            if (anim == "net")
            {
                if (block.Cells.Count > 0)
                {
                    if (block.Cells.Count != 6)
                        geoAnimBad.Add($"{title}（任意展开图 cells 必须正好 6 格）");
                    else if (block.Cells.Any(c => c.Count != 4))
                        geoAnimBad.Add($"{title}（每格要 4 个点 [x,y]）");
                    continue;
                }
                var isCuboid = string.Equals(block.Net, "cuboid", StringComparison.OrdinalIgnoreCase);
                if (isCuboid && block.NetDims.Count != 3)
                    geoAnimBad.Add($"{title}（net: cuboid 要给 dims: [a,b,c] 三个正数）");
                var whichCount = isCuboid ? 54 : 11;
                if (block.NetWhich < 0 || block.NetWhich >= whichCount)
                    geoAnimBad.Add($"{title}（net 的 which 取 0–{whichCount - 1}）");
                continue;
            }
            if (anim == "stack")
            {
                if (block.Cells.Count < 2 || block.Cells.Count > 8)
                    geoAnimBad.Add($"{title}（stack 要给 cells：2–8 格，一格 4 个点）");
                else if (block.Cells.Any(c => c.Count != 4))
                    geoAnimBad.Add($"{title}（每格要 4 个点 [x,y]）");
                continue;
            }
            if (anim != "plane") continue;
            var preset = (block.Preset ?? "").Trim().ToLowerInvariant();
            if (preset.Length == 0)
            {
                geoAnimBad.Add($"{title}（plane 缺 preset）");
                continue;
            }
            var need = preset switch
            {
                "rect-rotate-cylinder" => block.R > 0 && block.H > 0,
                "right-triangle-rotate-cone" => block.R > 0 && block.H > 0,
                "trapezoid-rotate-frustum" => block.R1 > 0 && block.R2 > 0 && block.H > 0,
                "semicircle-rotate-sphere" => block.R > 0,
                _ => false,
            };
            if (!need) geoAnimBad.Add($"{title}（preset: {block.Preset}）");
        }
        if (geoFoldRefBad.Count > 0)
            issues.Add($"折痕点名解不到：{string.Join("、", geoFoldRefBad.Distinct().Take(3))}（axis / crease / side 引用的点名要在 objects 里声明过，否则动画静默不播）");
        if (geoXformRefBad.Count > 0)
            issues.Add($"变换点名解不到：{string.Join("、", geoXformRefBad.Distinct().Take(3))}（center / from / to 要在 objects 里声明过，否则变换静默不播）");
        // 9.10d 折叠正方体/长方体必须用 net：reflect 只能绕一条折痕翻一个面，
        //        模型常把展开图一个面一个面地 reflect，看起来「折到第二个位置」但永远拼不成体。
        foreach (var s in slides)
        {
            var text = s.Do + " " + string.Join(" ", s.Reveal.Select(r => r.Content)) + " " +
                       string.Join(" ", (s.Blocks ?? []).Where(b => b.Type != "geo").Select(b => b.Text));
            var stepwise = text.Contains("每次只折一个") || text.Contains("一格一格") ||
                           text.Contains("依次翻折") || text.Contains("叠回");
            if (!text.Contains('折') || (!text.Contains("正方体") && !text.Contains("长方体") && !stepwise)) continue;
            var geo = (s.Blocks ?? []).FirstOrDefault(b => b.Type == "geo");
            if (geo is null) continue;   // 纯文字题（讲正方体但不画图）不拦
            var anim = (geo.Anim ?? "").Trim().ToLowerInvariant();
            if (anim is "net" or "stack") continue;
            issues.Add(stepwise
                ? $"{s.Title}：一格一格折回要用 geo.anim: stack（cells 2–8 格），由 Nova 自动交替折回；reflect 只能单折痕"
                : $"{s.Title}：折叠正方体/长方体要用 geo.anim: net（任意 6 格给 cells，自动判合法/反例）或 stack（逐格叠回）；reflect 只能单折痕，1×6 长条不是展开图");
        }
        // 滑块探究件：参数 + expr 白名单（只允许 k±v / v±k / k×v，防注入、保证确定性）
        var sliderBad = new List<string>();
        foreach (var s in slides)
        {
            if (s.Widget is not { Kind: "slider" } w) continue;
            if (!(w.Min < w.Max)) sliderBad.Add($"{s.Title}（min 须 < max）");
            if (!(w.Step > 0)) sliderBad.Add($"{s.Title}（step 须 > 0）");
            else if (Math.Abs((w.Max - w.Min) % w.Step) > 1e-9) sliderBad.Add($"{s.Title}（(max-min) 须被 step 整除）");
            if (w.Initial < w.Min || w.Initial > w.Max) sliderBad.Add($"{s.Title}（initial 须在 [min,max]）");
            else if (w.Step > 0 && Math.Abs((w.Initial - w.Min) % w.Step) > 1e-9) sliderBad.Add($"{s.Title}（initial 须对齐 step）");
            if (w.Label.Length > 12) sliderBad.Add($"{s.Title}（label ≤12 字）");
            if (w.Unit.Length > 4) sliderBad.Add($"{s.Title}（unit ≤4 字）");
            if (w.Foot.Length > 40) sliderBad.Add($"{s.Title}（foot ≤40 字）");
            if (w.Readouts.Count < 1 || w.Readouts.Count > 4) sliderBad.Add($"{s.Title}（readouts 1–4 条）");
            foreach (var r in w.Readouts)
                if (!SliderExprOk(r.Expr)) sliderBad.Add($"{s.Title}（expr 只允许 k±v / v±k / k×v：{r.Expr}）");
        }
        if (sliderBad.Count > 0)
            issues.Add($"滑块探究件参数不对：{string.Join("、", sliderBad.Distinct().Take(4))}");
        // 坐标算式（滑块驱动的点）：文法只允许数字 / v / 四则 / 括号；引用 v 的页必须有滑块
        var coordBad = new List<string>();
        foreach (var s in slides)
        {
            var hasSlider = s.Widget is { Kind: "slider" };
            foreach (var b in s.Blocks)
            {
                if (b is not { Type: "geo" }) continue;
                var oIds = b.Objects.Where(o => !string.IsNullOrWhiteSpace(o.Id))
                    .Select(o => o.Id.Trim()).ToHashSet(StringComparer.Ordinal);
                foreach (var o in b.Objects)
                {
                    foreach (var (axis, ex) in new[] { ("x", o.XExpr), ("y", o.YExpr) })
                    {
                        if (string.IsNullOrWhiteSpace(ex)) continue;
                        if (!CoordExprOk(ex)) coordBad.Add($"{s.Title}（{o.Id}.{axis} 算式文法外：{ex}）");
                        else if (ex.Contains('v') && !hasSlider) coordBad.Add($"{s.Title}（{o.Id}.{axis} 引用 v 但本页没有滑块）");
                    }
                    if (o.Orbit is not { } ob) continue;
                    // orbit 轨道绑定：只挂 point；center 可解且非嵌套；r∈(0,100]；deg 同坐标文法；与 x/y 互斥
                    if (o.Type != "point") coordBad.Add($"{s.Title}（orbit 只能挂 point：{o.Id} 是 {o.Type}）");
                    if (ob.Center.Length == 0) coordBad.Add($"{s.Title}（{o.Id} orbit 缺 center）");
                    else if (!oIds.Contains(ob.Center)) coordBad.Add($"{s.Title}（orbit 中心点名解不到：{ob.Center}）");
                    else if (b.Objects.Any(x => x.Id == ob.Center && x.Orbit is not null))
                        coordBad.Add($"{s.Title}（orbit 嵌套：{ob.Center} 自己也是轨道点）");
                    if (!(ob.R > 0 && ob.R <= 100)) coordBad.Add($"{s.Title}（{o.Id} orbit r 须在 (0,100]：{ob.R}）");
                    if (!CoordExprOk(ob.Deg)) coordBad.Add($"{s.Title}（{o.Id} orbit deg 文法外：{ob.Deg}）");
                    else if (ob.Deg.Contains('v') && !hasSlider) coordBad.Add($"{s.Title}（{o.Id} orbit deg 引用 v 但本页没有滑块）");
                    if (o.X != 0 || o.Y != 0 || o.XExpr.Length > 0 || o.YExpr.Length > 0)
                        coordBad.Add($"{s.Title}（{o.Id} orbit 与 x/y 互斥，二选一）");
                }
            }
        }
        if (coordBad.Count > 0)
            issues.Add($"坐标算式不对：{string.Join("、", coordBad.Distinct().Take(4))}（坐标/deg 只允许数字、v、+ - * / 与括号；orbit 要 center 可解且不嵌套、r∈(0,100]、与 x/y 二选一）");
        if (geoAnimBad.Count > 0)
            issues.Add($"几何动画参数不对：{string.Join("、", geoAnimBad.Distinct().Take(3))}（anim 只支持 point / line / plane / rotate / reflect / net / translate / spin / dilate；plane 要写 preset：rect-rotate-cylinder / right-triangle-rotate-cone / trapezoid-rotate-frustum / semicircle-rotate-sphere，且 r / h / r1 / r2 按预设给正数；reflect 要写 axis 或 crease；net: cuboid 要写 dims；translate 要 from/to 或 dx/dy；spin 要 center+angle；dilate 要 center+k）");

        // 9.11 卡片网格（cardGrid，灵犀《Nova-卡片网格cardGrid规范》）：1–8 张卡自动布局。
        //      超过 8 张必须拆页（第 9 张起不显示）；vs 只用于两张对立卡，3 张以上是并列不是对比；
        //      徽章最多 2 个字符；配色只有四色；每张卡 body / rows 至少一项
        var cgMany = slides.Where(s => s.CardGrid.Count > 8)
            .Select(s => $"{s.Title}（{s.CardGrid.Count} 张）").ToList();
        if (cgMany.Count > 0)
            issues.Add($"卡片网格超过 8 张：{string.Join("、", cgMany.Take(3))}，必须拆页（第 9 张起不显示）");
        var cgVs = slides.Where(s => s.CardGridVs && s.CardGrid.Count != 2)
            .Select(s => $"{s.Title}（{s.CardGrid.Count} 张）").ToList();
        if (cgVs.Count > 0)
            issues.Add($"卡片网格 vs 用法不对：{string.Join("、", cgVs.Take(3))}（vs:true 只能用于两张对立卡；3 张以上请写 vs:false）");
        var cgMark = slides.SelectMany(s => s.CardGrid
                .Where(c => c.Mark.Trim().Length > 2).Select(c => $"{s.Title}（{c.Mark}）"))
            .Distinct().ToList();
        if (cgMark.Count > 0)
            issues.Add($"卡片网格徽章过长：{string.Join("、", cgMark.Take(3))}（mark 最多 2 个字符，如 ① ✓）");
        var cgTone = slides.SelectMany(s => s.CardGrid
                .Where(c => c.Tone.Trim().Length > 0 &&
                            c.Tone.Trim().ToLowerInvariant() is not ("blue" or "green" or "red" or "amber"))
                .Select(c => $"{s.Title}（{c.Tone}）"))
            .Distinct().ToList();
        if (cgTone.Count > 0)
            issues.Add($"卡片网格配色不支持：{string.Join("、", cgTone.Take(3))}（只能是 blue / green / red / amber）");
        var cgEmpty = slides.SelectMany(s => s.CardGrid
                .Where(c => c.Body.Trim().Length == 0 && c.Rows.Count == 0)
                .Select(c => $"{s.Title}（{c.Head}）"))
            .Distinct().ToList();
        if (cgEmpty.Count > 0)
            issues.Add($"卡片网格有卡片没正文：{string.Join("、", cgEmpty.Take(3))}（body 与 rows 至少写一项）");
        var cgMix = slides.Where(s => s.CardGrid.Count > 0 && s.Compare.Count >= 2).Select(s => s.Title).ToList();
        if (cgMix.Count > 0)
            issues.Add($"同一页既有对比卡又有卡片网格：{string.Join("、", cgMix.Take(3))}（二选一，对比卡请改用 cardGrid(vs:true)）");

        // 9.11b 卡片小图（cards[].geo）：页级 geo 的静态子集，判断题「看图判断」用。
        //       对象只许 point + 字面 x/y；图元 / 标注走小图白名单；恒为全画（anim / duration / step>1 都报）。
        string[] cardShapes = ["point", "segment", "line", "ray", "polygon", "polyline", "rect", "circle", "arc"];
        string[] cardMarks = ["angle", "right", "tick"];
        var cgGeoAnim = new List<string>();
        var cgGeoType = new List<string>();
        var cgGeoStep = new List<string>();
        var cgGeoUntil = new List<string>();
        var cgGeoName = new List<string>();
        var cgGeoCount = new List<string>();
        var cgGeoCap = new List<string>();
        foreach (var s in slides)
        {
            foreach (var c in s.CardGrid)
            {
                var g = c.Geo;
                if (g is null) continue;
                var who = c.Head.Trim().Length > 0 ? c.Head.Trim() : (c.Mark.Trim().Length > 0 ? c.Mark.Trim() : "无标题卡");
                var at = $"{s.Title}（{who}）";
                if ((g.Anim ?? "").Trim().Length > 0 || g.Duration > 0)
                    cgGeoAnim.Add(at);
                if (g.Caption.Trim().Length > 16) cgGeoCap.Add(at);
                if (g.Objects.Count > 16) cgGeoCount.Add($"{at} objects {g.Objects.Count} 个");
                if (g.Shapes.Count > 24) cgGeoCount.Add($"{at} shapes {g.Shapes.Count} 个");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var o in g.Objects)
                {
                    if (o is null) continue;
                    var t = (o.Type ?? "point").Trim().ToLowerInvariant();
                    if (t != "point" || (o.XExpr ?? "").Trim().Length > 0 || (o.YExpr ?? "").Trim().Length > 0 ||
                        o.Orbit is not null)
                        cgGeoType.Add($"{at} 点 {o.Id}（{t}）");
                    if (o.Id.Trim().Length > 0) ids.Add(o.Id.Trim());
                }
                foreach (var sh in g.Shapes)
                {
                    if (sh is null) continue;
                    var t = (sh.Type ?? "").Trim().ToLowerInvariant();
                    if (!cardShapes.Contains(t)) cgGeoType.Add($"{at} 图元 {t}");
                    if (sh.Step > 1) cgGeoStep.Add($"{at} 图元 {t}");
                    if (sh.Until > 0) cgGeoUntil.Add($"{at} 图元 {t}");
                }
                foreach (var m in g.Marks)
                {
                    if (m is null) continue;
                    var t = (m.Type ?? "").Trim().ToLowerInvariant();
                    if (!cardMarks.Contains(t)) cgGeoType.Add($"{at} 标注 {t}");
                    if (m.Step > 1) cgGeoStep.Add($"{at} 标注 {t}");
                    if (m.Until > 0) cgGeoUntil.Add($"{at} 标注 {t}");
                }
                foreach (var sh in g.Shapes)
                {
                    if (sh is null) continue;
                    var t = (sh.Type ?? "").Trim().ToLowerInvariant();
                    foreach (var n in sh.Names)
                        if (n.Trim().Length > 0 && !ids.Contains(n.Trim())) cgGeoName.Add($"{at} {t}.names={n}");
                    if (t == "arc" && sh.Center.Trim().Length > 0 && !ids.Contains(sh.Center.Trim()))
                        cgGeoName.Add($"{at} arc.center={sh.Center}");
                }
                foreach (var m in g.Marks)
                {
                    if (m is null) continue;
                    foreach (var n in new[] { m.At, m.From, m.To })
                        if (n.Trim().Length > 0 && !ids.Contains(n.Trim()))
                            cgGeoName.Add($"{at} {m.Type}.{n}");
                }
            }
        }
        if (cgGeoAnim.Count > 0)
            issues.Add($"卡片小图不支持动画：{string.Join("、", cgGeoAnim.Distinct().Take(3))}（cards[].geo 恒为静态全画，去掉 anim / duration；要动画请另开页级 geo）");
        if (cgGeoType.Count > 0)
            issues.Add($"卡片小图图元不支持：{string.Join("、", cgGeoType.Distinct().Take(4))}（点只许 point + 字面 x/y；图元只许 point/segment/line/ray/polygon/polyline/rect/circle/arc；标注只许 angle/right/tick，曲线用 polyline 多点近似）");
        if (cgGeoStep.Count > 0)
            issues.Add($"卡片小图不支持分档：{string.Join("、", cgGeoStep.Distinct().Take(3))}（card geo 一步全画，step 只能空或 1）");
        if (cgGeoUntil.Count > 0)
            issues.Add($"卡片小图不支持 until：{string.Join("、", cgGeoUntil.Distinct().Take(3))}（card geo 恒为静态全画，没有时间线；要显隐请另开页级 geo）");
        if (cgGeoName.Count > 0)
            issues.Add($"卡片小图点名解不到：{string.Join("、", cgGeoName.Distinct().Take(4))}（先在 cards[].geo.objects 里声明 point）");
        if (cgGeoCount.Count > 0)
            issues.Add($"卡片小图元素过多：{string.Join("、", cgGeoCount.Take(3))}（objects ≤16、shapes ≤24）");
        if (cgGeoCap.Count > 0)
            issues.Add($"卡片小图图注过长：{string.Join("、", cgGeoCap.Take(3))}（caption ≤16 字，卡片里空间小）");
        var cgGeoAll = slides.Where(s => s.CardGrid.Count >= 7 && s.CardGrid.All(c => c.Geo is not null))
            .Select(s => $"{s.Title}（{s.CardGrid.Count} 张）").ToList();
        if (cgGeoAll.Count > 0)
            issues.Add($"卡片网格整页都配了小图：{string.Join("、", cgGeoAll.Take(3))}（7–8 张卡图区会很小，建议拆页或只给关键卡配图）");

        // 9.12 表格（table，灵犀《Nova-table 表格元素规范》）：每行列跨度之和相等（双层表头最容易少写 span）、
        //      列数 2–7、行数（含表头）≤10、head ≤2 行、span 只在表头、align 长度 = 列数、
        //      高亮不越界、单元格 ≤24 字（警告）。「一页 ≤1 张表」由数据模型本身保证（一个 Table 字段）。
        var tblSpan = new List<string>();
        var tblCols = new List<string>();
        var tblRows = new List<string>();
        var tblHead = new List<string>();
        var tblRowSpan = new List<string>();
        var tblAlign = new List<string>();
        var tblHl = new List<string>();
        var tblLong = new List<string>();
        foreach (var s in slides)
        {
            var t = s.Table;
            if (t is null) continue;
            var first = t.Head.Count > 0 ? t.Head[0] : t.Rows.Count > 0 ? t.Rows[0] : null;
            var ncol = WholeLessonHtml.TableCols(first);
            if (ncol < 2 || ncol > 7) tblCols.Add($"{s.Title}（{ncol} 列）");
            var total = t.Head.Count + t.Rows.Count;
            if (total > 10) tblRows.Add($"{s.Title}（{total} 行）");
            if (t.Head.Count > 2) tblHead.Add($"{s.Title}（{t.Head.Count} 行）");
            else if (rawHeadRows.TryGetValue(s, out var rawHead) && rawHead > 2)
                tblHead.Add($"{s.Title}（{rawHead} 行）");
            for (var ri = 0; ri < t.Head.Count; ri++)
            {
                var w = WholeLessonHtml.TableCols(t.Head[ri]);
                if (w != ncol) tblSpan.Add($"{s.Title}（第 {ri + 1} 行表头列跨度 = {w}，应为 {ncol}）");
                if (t.Head[ri].Any(c => (c?.Span ?? 1) > ncol))
                    tblSpan.Add($"{s.Title}（第 {ri + 1} 行表头的 span 超过列数 {ncol}）");
            }
            for (var ri = 0; ri < t.Rows.Count; ri++)
            {
                var w = WholeLessonHtml.TableCols(t.Rows[ri]);
                if (w != ncol) tblSpan.Add($"{s.Title}（第 {ri + 1} 行列跨度 = {w}，应为 {ncol}）");
                if (t.Rows[ri].Any(c => (c?.Span ?? 1) > 1)) tblRowSpan.Add($"{s.Title}（第 {ri + 1} 行）");
            }
            if (t.Align.Count > 0 && t.Align.Count != ncol)
                tblAlign.Add($"{s.Title}（{t.Align.Count} 个，应为 {ncol}）");
            foreach (var r in t.Highlight.Rows)
                if (r < 1 || r > t.Rows.Count) tblHl.Add($"{s.Title}（高亮行 {r}）");
            foreach (var c in t.Highlight.Cols)
                if (c < 1 || c > ncol) tblHl.Add($"{s.Title}（高亮列 {c}）");
            foreach (var x in t.Highlight.Cells)
            {
                var parts = x.Split(['-', '－', '–']);
                if (parts.Length != 2 || !int.TryParse(parts[0], out var rr) || !int.TryParse(parts[1], out var cc) ||
                    rr < 1 || rr > t.Rows.Count || cc < 1 || cc > ncol)
                    tblHl.Add($"{s.Title}（高亮格 {x}）");
            }
            var longCell = t.Head.Concat(t.Rows).Any(r => r.Any(c => (c?.T ?? "").Length > 24));
            if (longCell) tblLong.Add(s.Title);
        }
        if (tblSpan.Count > 0)
            issues.Add($"表格列跨度不齐：{string.Join("、", tblSpan.Take(3))}（每行 span 之和必须相等）");
        if (tblCols.Count > 0)
            issues.Add($"表格列数不合法：{string.Join("、", tblCols.Take(3))}（只能 2–7 列，超过请拆页）");
        if (tblRows.Count > 0)
            issues.Add($"表格行数过多：{string.Join("、", tblRows.Take(3))}（含表头最多 10 行，再多请拆页）");
        if (tblHead.Count > 0)
            issues.Add($"表格表头超过 2 行：{string.Join("、", tblHead.Take(3))}（最多 2 行，双层表头用 span 合并）");
        if (tblRowSpan.Count > 0)
            issues.Add($"表格数据行跨列：{string.Join("、", tblRowSpan.Take(3))}（span 只允许出现在表头）");
        if (tblAlign.Count > 0)
            issues.Add($"表格对齐个数不对：{string.Join("、", tblAlign.Take(3))}（align 长度要等于列数）");
        if (tblHl.Count > 0)
            issues.Add($"表格高亮越界：{string.Join("、", tblHl.Take(3))}（行列都是 1 基，行不含表头）");
        if (tblLong.Count > 0)
            issues.Add($"表格单元格过长：{string.Join("、", tblLong.Take(3))}（超过 24 字在格子里会折行，建议缩短或拆页）");

        // 9.13 渲染器插件（renderers/*.js，实验组件）：数据里出现未登记的 type（插件被删 / 改名）要报出来；
        //      占拍按数据里的最大 beat 算，超过 8 拍要拆页
        var knownPlugins = RendererPlugins.All.Select(p => p.Type).ToHashSet(StringComparer.Ordinal);
        var pluginUnknown = slides
            .SelectMany(s => (s.Extra ?? new Dictionary<string, JsonElement>())
                .Where(kv => kv.Value.ValueKind == JsonValueKind.Object &&
                             !knownPlugins.Contains(kv.Key) && !RendererPlugins.Aliases.ContainsKey(kv.Key))
                .Select(kv => $"{s.Title}（{kv.Key}）"))
            .Distinct().ToList();
        if (pluginUnknown.Count > 0)
            issues.Add($"未知渲染器：{string.Join("、", pluginUnknown.Take(3))}（renderers/ 里没有登记这个 type，页面会显示兜底文本）");
        var pluginMany = slides
            .SelectMany(s => s.PluginTypes
                .Where(t => RendererPlugins.Beats(s.PluginData(t)) > 8)
                .Select(t => $"{s.Title}（{t} {RendererPlugins.Beats(s.PluginData(t))} 拍）"))
            .ToList();
        if (pluginMany.Count > 0)
            issues.Add($"渲染器插件拍数过多：{string.Join("、", pluginMany.Take(3))}（最多 8 拍，再多请拆页）");

        // 10. 并列条目：超过 6 条必须拆页（单条 42px + 间距 10px，再多就放不下）
        var tooManyItems = slides.Where(s => s.Items.Count > 6)
            .Select(s => $"{s.Title}（{s.Items.Count} 条）").ToList();
        if (tooManyItems.Count > 0)
            issues.Add($"并列条目过多：{string.Join("、", tooManyItems.Take(3))}，超过 6 条必须拆页");

        // 11. 流程条（steps，灵犀《steps 流水线实现规格》v3.1）：2–8 步；横向最多 2 步（3 步放不下）；
        //     一步不是流程（用 define 页型）；动作名必填；note 超过 40 字会在窄列里折行
        var stepOne = slides.Where(s => s.Steps.Count == 1)
            .Select(s => s.Title).ToList();
        if (stepOne.Count > 0)
            issues.Add($"流程条只有 1 步：{string.Join("、", stepOne.Take(3))}（1 步请用 define 页型）");
        var stepMany = slides.Where(s => s.Steps.Count > 8)
            .Select(s => $"{s.Title}（{s.Steps.Count} 步）").ToList();
        if (stepMany.Count > 0)
            issues.Add($"流程条超过 8 步：{string.Join("、", stepMany.Take(3))}，必须拆页");
        var stepWide = slides.Where(s => s.Steps.Count > 2 && s.StepsLayout == "horizontal")
            .Select(s => $"{s.Title}（{s.Steps.Count} 步）").ToList();
        if (stepWide.Count > 0)
            issues.Add($"流程条横向布局最多 2 步：{string.Join("、", stepWide.Take(3))}，3 步以上请删掉 steps_layout（默认走纵向流水线）或拆页");
        var stepNoTitle = slides.Where(s => s.Steps.Any(x => x.Title.Trim().Length == 0))
            .Select(s => s.Title).ToList();
        if (stepNoTitle.Count > 0)
            issues.Add($"流程条缺少动作名：{string.Join("、", stepNoTitle.Take(3))}（每一步都要写 title）");
        var stepLongNote = slides.SelectMany(s => s.Steps.Where(x => x.Note.Length > 40).Select(x => s.Title))
            .Distinct().ToList();
        if (stepLongNote.Count > 0)
            issues.Add($"流程条说明过长：{string.Join("、", stepLongNote.Take(3))}（note 超过 40 字会在窄列里折行）");

        // 11.5 分配律展开（distribute，灵犀《distribute 字段规范》）：2–4 项；必须写因数；
        //      乘开后必然变化（before 与 after 相同多半写反了）；整课最多 1 页开动画，且不与流程条混页
        var dstBad = slides.Where(s => s.Distribute is not null)
            .SelectMany(s => (s.Distribute!.Terms.Count is < 2 or > 4
                    ? new[] { $"{s.Title}（{s.Distribute!.Terms.Count} 项）" } : [])
                .Concat(s.Distribute!.Factor.Trim().Length == 0 ? [$"{s.Title}（缺因数）"] : []))
            .ToList();
        if (dstBad.Count > 0)
            issues.Add($"分配律展开不合法：{string.Join("、", dstBad.Take(3))}（2–4 项、必须写 factor）");
        var dstSame = slides
            .Where(s => s.Distribute is not null && s.Distribute!.Terms.Any(t =>
                t.Before.Trim().Length > 0 && NormMath(t.Before) == NormMath(t.After)))
            .Select(s => s.Title).ToList();
        if (dstSame.Count > 0)
            issues.Add($"分配律展开前后相同：{string.Join("、", dstSame.Take(3))}（乘开后必然变化，可能写反了）");
        var animated = slides.Where(s => s.Distribute is not null && s.Distribute.Animate.Length > 0).ToList();
        if (animated.Count > 1)
            issues.Add($"整课最多 1 页开分配律动画：{string.Join("、", animated.Skip(1).Select(s => s.Title).Take(3))}");
        var animClash = animated.Where(s => s.Steps.Count > 0 || s.Compare.Count > 0 || s.CardGrid.Count > 0)
            .Select(s => s.Title).ToList();
        if (animClash.Count > 0)
            issues.Add($"动画页不要再放流程条 / 对比卡 / 卡片网格：{string.Join("、", animClash.Take(3))}（视线打架）");

        // 11.6 封面（灵犀《封面规范》）：整课最多 1 页、必须在第一页；
        //      写了新式封面字段（brand / lesson_no / lesson_name）时，period 与 lesson_name 必填
        var covers = slides
            .Where(s => string.Equals(s.Type, "cover", StringComparison.OrdinalIgnoreCase)).ToList();
        if (covers.Count > 1)
            issues.Add($"封面只能有 1 页：现有 {covers.Count} 页");
        if (covers.Count > 0 && !string.Equals(slides[0].Type, "cover", StringComparison.OrdinalIgnoreCase))
            issues.Add($"封面不在第一页：{covers[0].Title}");
        var coverMeta = lesson.LessonName.Length > 0 || lesson.LessonNo.Length > 0 || lesson.Brand.Length > 0;
        if (covers.Count > 0 && coverMeta && lesson.Period.Length == 0)
            issues.Add("封面缺少课时（meta.period）：课时是封面核心信息，不能空");
        if (covers.Count > 0 && coverMeta && lesson.LessonName.Length == 0)
            issues.Add("封面缺少课题（meta.lesson_name）：会用整课标题代替");

        // 12. 步骤时间线：把每页元素编成一条步骤线，渲染器只按当前步显示
        CompileSteps(lesson);
        return issues;
    }

    /// <summary>
    /// 滑块读数 expr 白名单：k±v / v±k / k×v 三种一元式，外加纯常数（不变量常驻读出，如 MN＝5）。
    /// 不做任意 JS eval——文法外直接校验失败，这是防注入底线也是确定性校验的前提。
    /// </summary>
    private static bool SliderExprOk(string e)
    {
        var s = (e ?? "").Replace(" ", "").Replace("×", "*");
        if (s.Length == 0) return false;
        const string num = @"-?\d+(\.\d+)?";
        if (Regex.IsMatch(s, "^" + num + "$")) return true;
        return Regex.IsMatch(s, "^" + num + @"[+\-*]v$")
            || Regex.IsMatch(s, @"^v[+\-]" + num + "$")
            || Regex.IsMatch(s, "^" + num + @"\*v$");
    }

    /// <summary>
    /// 坐标算式文法（滑块驱动的点 x/y）：只允许数字、唯一标识符 v、四则运算与括号。
    /// 递归下降全consumption 校验，与播放端 evalArith 同一文法；函数名 / 其它标识符 / 赋值一律拒绝。
    /// </summary>
    private static bool CoordExprOk(string e)
    {
        var s = (e ?? "").Replace(" ", "").Replace("×", "*").Replace("÷", "/");
        if (s.Length == 0) return false;
        var pos = 0;
        bool Expr()
        {
            if (!Term()) return false;
            while (pos < s.Length && (s[pos] == '+' || s[pos] == '-')) { pos++; if (!Term()) return false; }
            return true;
        }
        bool Term()
        {
            if (!Factor()) return false;
            while (pos < s.Length && (s[pos] == '*' || s[pos] == '/')) { pos++; if (!Factor()) return false; }
            return true;
        }
        bool Factor()
        {
            if (pos >= s.Length) return false;
            if (s[pos] == '+' || s[pos] == '-') { pos++; return Factor(); }
            if (s[pos] == '(') { pos++; if (!Expr()) return false; if (pos >= s.Length || s[pos] != ')') return false; pos++; return true; }
            if (s[pos] == 'v') { pos++; return true; }
            var start = pos;
            while (pos < s.Length && (char.IsDigit(s[pos]) || s[pos] == '.')) pos++;
            if (pos == start) return false;
            return double.TryParse(s[start..pos], out _);
        }
        return Expr() && pos == s.Length;
    }

    /// <summary>
    /// 版面预算提示（只提示、不算校验失败）：按 1600×900 投影的实测行高粗估每页高度，
    /// 超过 800px 的页在投影上很可能出现滚动条（下半页看不到），建议拆页。
    /// 估算只用于生成日志；真正的判定以播放页左下角的溢出角标为准。
    /// </summary>
}
