using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nova.Browser;

public static partial class WholeLessonHtml
{
    /// <summary>
    /// 兜底整理：v1 → v2；补标题/分钟；丢掉空页；未知块类型降级成文字。
    /// 让模型偶尔跑偏时也能出片，而不是整节课失败。
    /// </summary>
    public static void Normalize(WholeLesson lesson)
    {
        lesson.Title = (lesson.Title ?? "").Trim();
        lesson.Grade = (lesson.Grade ?? "").Trim();
        lesson.Subject = (lesson.Subject ?? "").Trim();
        lesson.Textbook = (lesson.Textbook ?? "").Trim();
        lesson.Chapter = (lesson.Chapter ?? "").Trim();
        lesson.LessonType = (lesson.LessonType ?? "").Trim();
        lesson.CoverScales ??= [];
        // 封面字号：只留正数并夹在 0.5–2.5（编辑器 A−A＋ 改的）
        foreach (var ck in lesson.CoverScales.Keys.ToList())
        {
            var cv = lesson.CoverScales[ck];
            if (!(cv > 0)) lesson.CoverScales.Remove(ck);
            else lesson.CoverScales[ck] = Math.Clamp(cv, 0.5, 2.5);
        }
        if (lesson.Duration <= 0) lesson.Duration = 45;
        lesson.Homework ??= [];
        lesson.Brand = (lesson.Brand ?? "").Trim();
        lesson.Edition = (lesson.Edition ?? "").Trim();
        lesson.LessonNo = (lesson.LessonNo ?? "").Trim();
        lesson.LessonName = (lesson.LessonName ?? "").Trim();
        lesson.Period = (lesson.Period ?? "").Trim();
        lesson.Org = (lesson.Org ?? "").Trim();
        lesson.CoverVariant = (lesson.CoverVariant ?? "").Trim().ToUpperInvariant();
        if (lesson.CoverVariant is not ("A" or "B")) lesson.CoverVariant = "";
        lesson.CoverWatermark = (lesson.CoverWatermark ?? "").Trim();

        var cycles = new List<WholeCycle>();
        foreach (var c in lesson.Cycles ?? [])
        {
            c.Label = (c.Label ?? "").Trim();
            c.Slides ??= [];
            foreach (var s in c.Slides)
            {
                s.Title = (s.Title ?? "").Trim();
                s.Blocks ??= [];
                s.Layout ??= [];
                s.LayoutMode = (s.LayoutMode ?? "").Trim().ToLowerInvariant();
                if (s.LayoutMode != "canvas") s.LayoutMode = "";
                s.Free ??= [];
                var pt = (s.Type ?? "").Trim().ToLowerInvariant();
                if (pt == "exercise") pt = "practice";
                if (pt == "intro") pt = "demo";
                if (pt.Length > 0 && Array.IndexOf(PageTypes, pt) < 0) pt = "";
                s.Type = pt.Length > 0 ? pt : null;
                s.Do = (s.Do ?? "").Trim();
                if (s.Do.Length > 120) s.Do = s.Do[..120];
                s.Minutes = Math.Clamp(s.Minutes, 0, 120);
                s.Cut = Math.Clamp(s.Cut, 0, 99);
                if (s.Embed is { } emb)
                {
                    emb.Src = (emb.Src ?? "").Trim().Replace('\\', '/');
                    emb.Caption = (emb.Caption ?? "").Trim();
                    if (emb.Caption.Length > 40) emb.Caption = emb.Caption[..40];
                    emb.Alt = (emb.Alt ?? "").Trim();
                    if (emb.Alt.Length > 120) emb.Alt = emb.Alt[..120];
                    var embLay = (emb.Layout ?? "").Trim().ToLowerInvariant();
                    emb.Layout = embLay is "top" or "right" or "left" ? embLay : "bottom";
                    // 0 = 占满剩余内容区；否则 0.25–1（太小会看不清 3D 教具）
                    emb.Height = double.IsFinite(emb.Height) && emb.Height >= 0.25 ? Math.Min(1, emb.Height) : 0;
                }
                s.Reveal = (s.Reveal ?? [])
                    .Where(r => r is not null && !string.IsNullOrWhiteSpace(r.Content))
                    .Select(r =>
                    {
                        // 步号要保留：Build() 走 Normalize 后才投影到 HTML，
                        // 这里重建对象时若丢掉 Step，揭示就会变成「步号 0 = 永远可见」
                        var scale = r.Scale > 0 ? Math.Clamp(r.Scale, 0.6, 2) : 1.0;
                        return new WholeReveal
                        {
                            Content = r.Content.Trim(), Step = r.Step, Scale = scale,
                            Font = (r.Font ?? "").Trim(), Color = NormColor(r.Color),
                            On = (r.On ?? "").Trim(),
                        };
                    })
                    .ToList();
                // 并列条目 / 对比卡 / 结论条：去空行、步号与字号夹回合理范围（编辑器里改的值原样保留）
                s.Items = (s.Items ?? []).Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => (x ?? "").Trim()).ToList();
                s.ItemsScale = s.ItemsScale > 0 ? Math.Clamp(s.ItemsScale, 0.6, 2) : 1.0;
                s.ItemsFont = (s.ItemsFont ?? "").Trim();
                s.Compare = (s.Compare ?? []).Where(c => c is not null).ToList();
                s.CompareScale = s.CompareScale > 0 ? Math.Clamp(s.CompareScale, 0.6, 2) : 1.0;
                s.CompareFont = (s.CompareFont ?? "").Trim();
                s.Footer = (s.Footer ?? "").Trim();
                s.FooterScale = s.FooterScale > 0 ? Math.Clamp(s.FooterScale, 0.6, 2) : 1.0;
                s.FooterFont = (s.FooterFont ?? "").Trim();
                // 卡片网格：只去掉空卡，条数不在 Normalize 截断（>8 由校验器提示拆页，渲染只画前 8 张）；
                // 配色收敛到四色；VS 只在正好 2 张时生效
                s.CardGrid = (s.CardGrid ?? [])
                    .Where(c => c is not null)
                    .Select(c =>
                    {
                        var tone = (c.Tone ?? "").Trim().ToLowerInvariant();
                        if (tone is not ("green" or "red" or "amber")) tone = "blue";
                        return new WholeCompareCard
                        {
                            Head = (c.Head ?? "").Trim(),
                            Mark = (c.Mark ?? "").Trim(),
                            Tag = (c.Tag ?? "").Trim(),
                            Tone = tone,
                            Body = (c.Body ?? "").Trim(),
                            Rows = (c.Rows ?? []).Where(x => !string.IsNullOrWhiteSpace(x))
                                .Select(x => (x ?? "").Trim()).ToList(),
                            Formula = (c.Formula ?? "").Trim(),
                            Result = (c.Result ?? "").Trim(),
                            Verdict = (c.Verdict ?? "").Trim(),
                            Geo = NormalizeCardGeo(c.Geo),
                        };
                    })
                    .Where(c => c.Head.Length > 0 || c.Mark.Length > 0 || c.Body.Length > 0 ||
                                c.Rows.Count > 0 || c.Formula.Length > 0 || c.Geo is not null)
                    .ToList();
                s.CardGridScale = s.CardGridScale > 0 ? Math.Clamp(s.CardGridScale, 0.6, 2) : 1.0;
                s.CardGridFont = (s.CardGridFont ?? "").Trim();
                // 表格：格子去空白、span 夹回 1–7（数据行不跨列）、对齐只认 left/center/right
                s.Table = NormalizeTable(s.Table);
                s.TableScale = s.TableScale > 0 ? Math.Clamp(s.TableScale, 0.6, 2) : 1.0;
                s.TableFont = (s.TableFont ?? "").Trim();
                // 渲染器插件：旧字段名（如 segment）迁到新 type（journey），旧课件继续能开
                s.NormalizePluginAliases();
                // 流程条（steps）：字段裁剪；步数不在这里截断（>8 由校验器报，拆页是作者的决定）
                s.Steps = (s.Steps ?? [])
                    .Where(x => x is not null && (x.Title.Trim().Length > 0 || x.Formula.Trim().Length > 0))
                    .Select(x => new WholeStep
                    {
                        Label = (x.Label ?? "").Trim(),
                        Title = Trim(x.Title, 24),
                        Formula = Trim(x.Formula, 120),
                        Result = Trim(x.Result, 120),
                        Note = Trim(x.Note, 60),
                    })
                    .ToList();
                s.StepsLayout = (s.StepsLayout ?? "").Trim().ToLowerInvariant();
                if (s.StepsLayout is not ("horizontal" or "vertical")) s.StepsLayout = "";
                s.StepsScale = s.StepsScale > 0 ? Math.Clamp(s.StepsScale, 0.6, 2) : 1.0;
                s.StepsFont = (s.StepsFont ?? "").Trim();
                // 分配律展开（distribute）：factor / terms / note 裁剪；animate 只认 A / B
                if (s.Distribute is not null)
                {
                    var d = s.Distribute;
                    d.Factor = Trim(d.Factor, 40);
                    d.Terms = (d.Terms ?? [])
                        .Where(t => t is not null && (t.Before.Trim().Length > 0 || t.After.Trim().Length > 0))
                        .Select(t => new WholeDistributeTerm
                        {
                            Before = Trim(t.Before, 40),
                            After = Trim(t.After, 40),
                            Changed = t.Changed,
                        })
                        .ToList();
                    d.Note = Trim(d.Note, 60);
                    d.Animate = (d.Animate ?? "").Trim().ToUpperInvariant();
                    if (d.Animate is not ("A" or "B")) d.Animate = "";
                    if (d.Factor.Length == 0 || d.Terms.Count == 0) s.Distribute = null;
                }
                s.DistributeScale = s.DistributeScale > 0 ? Math.Clamp(s.DistributeScale, 0.6, 2) : 1.0;
                s.DistributeFont = (s.DistributeFont ?? "").Trim();
                // 易错对比卡（errorPair）：两侧都缺正文就整块丢掉；有 errorPair 时去掉旧的「易错：」文字条
                if (s.ErrorPair is not null)
                {
                    var ep = s.ErrorPair;
                    ep.Question = Trim(ep.Question, 80);
                    ep.Foot = Trim(ep.Foot, 80);
                    ep.Right = NormalizeErrorSide(ep.Right);
                    ep.Wrong = NormalizeErrorSide(ep.Wrong);
                    s.ErrorPairScale = s.ErrorPairScale > 0 ? Math.Clamp(s.ErrorPairScale, 0.6, 2) : 1.0;
                    s.ErrorPairFont = (s.ErrorPairFont ?? "").Trim();
                    if (ep.Right is null || ep.Wrong is null) s.ErrorPair = null;
                    else
                        s.Reveal = s.Reveal
                            .Where(r => !IsOldErrorLine(r.Content))
                            .ToList();
                }
                // 移项搬家图（moveVisual）：before / after 必须都有、moves 里 id 成对；tone 只认 hot / accent
                if (s.MoveVisual is not null)
                {
                    var mv = s.MoveVisual;
                    mv.Before = Trim(mv.Before, 200);
                    mv.After = Trim(mv.After, 200);
                    mv.Definition = Trim(mv.Definition, 200);
                    mv.Basis = Trim(mv.Basis, 200);
                    mv.Moves = (mv.Moves ?? [])
                        .Where(m => m is not null && m.Id.Trim().Length > 0)
                        .Select(m => new WholeMove { Id = m.Id.Trim(), Tone = NormalizeMoveTone(m.Tone) })
                        .Take(4).ToList();
                    var okBefore = mv.Before.Contains('{') && mv.After.Contains('{') && mv.Moves.Count > 0;
                    if (mv.Before.Length == 0 || mv.After.Length == 0 || !okBefore) s.MoveVisual = null;
                }
                // 交互件保留「拖拽分类」与「滑块探究」；其它（翻牌等）丢掉
                if (s.Widget is not null)
                {
                    var w = s.Widget;
                    var kind = (w.Kind ?? "").Trim().ToLowerInvariant();
                    if (kind == "slider")
                    {
                        w.Kind = kind;
                        w.Label = (w.Label ?? "").Trim();
                        w.Unit = (w.Unit ?? "").Trim();
                        w.Foot = (w.Foot ?? "").Trim();
                        if (!(w.Step > 0)) w.Step = 1;
                        if (!(w.Max > w.Min)) { w.Min = 0; w.Max = 100; }
                        w.Initial = Math.Clamp(w.Initial, w.Min, w.Max);
                        w.Readouts = (w.Readouts ?? [])
                            .Where(x => x is not null && !string.IsNullOrWhiteSpace(x.Expr))
                            .Select(x => new WholeSliderReadout { Label = (x.Label ?? "").Trim(), Expr = (x.Expr ?? "").Trim() })
                            .Take(4).ToList();
                        if (w.Readouts.Count == 0) s.Widget = null;
                    }
                    else if (kind != "drag-sort")
                    {
                        s.Widget = null;
                    }
                    else
                    {
                        w.Kind = kind;
                        w.Bins = (w.Bins ?? [])
                            .Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Take(4).ToList();
                        w.Items = (w.Items ?? [])
                            .Where(x => x is not null && !string.IsNullOrWhiteSpace(x.Text))
                            .Select(x => new WholeWidgetItem
                            {
                                Text = x.Text.Trim(),
                                Bin = w.Bins.Count > 0 ? Math.Clamp(x.Bin, -1, w.Bins.Count - 1) : -1,
                            })
                            .Take(12)
                            .ToList();
                        // 内容不够就退化，别在课堂上留一个空交互件
                        if (w.Bins.Count < 2 || w.Items.Count < 2) s.Widget = null;
                    }
                }
                foreach (var b in s.Blocks)
                {
                    b.Type = (b.Type ?? "text").Trim().ToLowerInvariant();
                    // 只认这几种元素；公式 / 表格 / 其它一律降级成文字（内容不丢）
                    if (b.Type is not ("text" or "box" or "image" or "video" or "audio" or "problem" or "geo" or "cols"))
                        b.Type = "text";
                    b.Items ??= [];
                    if (!(b.Scale > 0)) b.Scale = 1;
                    b.Scale = Math.Clamp(b.Scale, 0.6, 2);
                    b.Font = (b.Font ?? "").Trim();
                    b.Color = NormColor(b.Color);
                    b.Caption = (b.Caption ?? "").Trim();
                    b.Badge = (b.Badge ?? "").Trim();
                    b.Src = (b.Src ?? "").Trim();
                    b.Style = (b.Style ?? "bullets").Trim().ToLowerInvariant();
                    if (b.Type == "text" && b.Style is not ("para" or "lead" or "bullets")) b.Style = "bullets";
                    if (b.Type == "geo") NormalizeGeo(b);
                    if (b.Type == "cols")
                    {
                        // 分栏容器：最多 4 栏；空的栏丢掉；配色只认四种语义色
                        b.Columns ??= [];
                        var colsOut = new List<WholeColumn>();
                        foreach (var colIn in b.Columns)
                        {
                            if (colIn is null) continue;
                            var title = (colIn.Title ?? "").Trim();
                            var text = (colIn.Text ?? "").Trim();
                            var img = (colIn.Img ?? "").Trim();
                            var cap = (colIn.Caption ?? "").Trim();
                            if (title.Length == 0 && text.Length == 0 && img.Length == 0) continue;
                            var tone = (colIn.Tone ?? "").Trim().ToLowerInvariant();
                            if (tone is not ("blue" or "green" or "red" or "amber")) tone = "";
                            colsOut.Add(new WholeColumn { Title = title, Text = text, Img = img, Caption = cap, Tone = tone });
                        }
                        b.Columns = colsOut.Take(4).ToList();
                    }
                }
                s.Blocks.RemoveAll(b => b.Type == "text" && b.Items.Count == 0 && string.IsNullOrWhiteSpace(b.Text));
                s.Blocks.RemoveAll(b => b.Type == "box" && b.Items.Count == 0 && string.IsNullOrWhiteSpace(b.Text));
                s.Blocks.RemoveAll(b => b.Type is "image" or "video" or "audio" && b.Src.Length == 0);
                s.Blocks.RemoveAll(b => b.Type == "problem" && string.IsNullOrWhiteSpace(b.Text));
                s.Blocks.RemoveAll(b => b.Type == "cols" && b.Columns.Count == 0);
                // 自由画布元素：坐标 / 尺寸夹在页面内，配色只认白名单，最多 40 个
                s.Free = (s.Free ?? [])
                    .Where(x => x is not null)
                    .Select(x =>
                    {
                        var kind = (x.Kind ?? "rect").Trim().ToLowerInvariant();
                        if (kind is not ("rect" or "round" or "ellipse" or "line" or "arrow" or "text" or "image")) kind = "rect";
                        var img = (x.Img ?? "").Trim();
                        if (!img.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) img = "";
                        var fit = (x.Fit ?? "").Trim().ToLowerInvariant();
                        if (fit is not ("cover" or "contain")) fit = "cover";
                        var w = double.IsFinite(x.W) ? Math.Clamp(x.W, 2, 100) : 20;
                        var h = double.IsFinite(x.H) ? Math.Clamp(x.H, 2, 100) : 12;
                        var px = double.IsFinite(x.X) ? Math.Clamp(x.X, 0, 100 - w) : 20;
                        var py = double.IsFinite(x.Y) ? Math.Clamp(x.Y, 0, 100 - h) : 20;
                        var fill = (x.Fill ?? "").Trim().ToLowerInvariant();
                        if (fill is not ("blue" or "green" or "red" or "amber" or "ink" or "white" or "soft")) fill = "";
                        var stroke = (x.Stroke ?? "").Trim().ToLowerInvariant();
                        if (stroke is not ("blue" or "green" or "red" or "amber" or "ink" or "white")) stroke = "";
                        var swDefault = kind is "line" or "arrow" ? 3.0 : 0.0;
                        var sw = double.IsFinite(x.StrokeW) ? Math.Clamp(x.StrokeW, 0, 8) : swDefault;
                        var rot = double.IsFinite(x.Rot) ? Math.Clamp(x.Rot, -180, 180) : 0;
                        var scale = x.Scale > 0 ? Math.Clamp(x.Scale, 0.5, 2.5) : 1.0;
                        var cropW = double.IsFinite(x.CropW) && x.CropW > 0 ? Math.Clamp(x.CropW, 2, 100) : 100;
                        var cropH = double.IsFinite(x.CropH) && x.CropH > 0 ? Math.Clamp(x.CropH, 2, 100) : 100;
                        var cropX = double.IsFinite(x.CropX) ? Math.Clamp(x.CropX, 0, 100 - cropW) : 0;
                        var cropY = double.IsFinite(x.CropY) ? Math.Clamp(x.CropY, 0, 100 - cropH) : 0;
                        var group = (x.Group ?? "").Trim();
                        if (group.Length > 24) group = group[..24];
                        return new WholeFreeElement
                        {
                            Kind = kind,
                            X = Math.Round(px, 2),
                            Y = Math.Round(py, 2),
                            W = Math.Round(w, 2),
                            H = Math.Round(h, 2),
                            Rot = Math.Round(rot, 1),
                            Fill = fill,
                            Stroke = stroke,
                            StrokeW = sw,
                            Text = (x.Text ?? "").Trim(),
                            Color = NormColor(x.Color),
                            Scale = scale,
                            Step = Math.Max(0, x.Step),
                            Img = img,
                            Fit = fit,
                            CropX = Math.Round(cropX, 2),
                            CropY = Math.Round(cropY, 2),
                            CropW = Math.Round(cropW, 2),
                            CropH = Math.Round(cropH, 2),
                            Group = group,
                            Locked = x.Locked,
                        };
                    })
                    .Where(x => x.Kind != "text" || x.Text.Length > 0)
                    .Where(x => x.Kind != "image" || x.Img.Length > 0)
                    .Take(40)
                    .ToList();
                // 自由画布实验：元素键 → 百分比矩形位置；只留合法键，矩形夹在页面内
                var cleanPos = new Dictionary<string, WholeCanvasBox>();
                foreach (var kv in s.CanvasPos ?? [])
                {
                    var ck = (kv.Key ?? "").Trim();
                    if (ck.Length == 0 || ck.Length > 80 || kv.Value is null) continue;
                    var cv = kv.Value;
                    if (!double.IsFinite(cv.X) || !double.IsFinite(cv.Y) || !double.IsFinite(cv.W) || !double.IsFinite(cv.H)) continue;
                    var cbw = Math.Clamp(cv.W, 2, 100);
                    var cbh = Math.Clamp(cv.H, 2, 100);
                    cleanPos[ck] = new WholeCanvasBox
                    {
                        W = Math.Round(cbw, 2),
                        H = Math.Round(cbh, 2),
                        X = Math.Round(Math.Clamp(cv.X, 0, 100 - cbw), 2),
                        Y = Math.Round(Math.Clamp(cv.Y, 0, 100 - cbh), 2),
                        Rot = Math.Round(Math.Clamp(double.IsFinite(cv.Rot) ? cv.Rot : 0, -180, 180), 1),
                        Z = Math.Clamp(cv.Z, 0, 999),
                        Locked = cv.Locked,
                    };
                    if (cleanPos.Count >= 80) break;
                }
                s.CanvasPos = cleanPos;
                if (s.LayoutMode == "canvas" && s.CanvasPos.Count == 0) s.LayoutMode = "";
                // 几何图：一个图元都没有（连 caption 都没有）就整块丢掉；带几何动画的块（可能没有图元）保留
                s.Blocks.RemoveAll(b => b.Type == "geo" && b.Shapes.Count == 0 && b.Marks.Count == 0 &&
                                        b.Anim.Length == 0 && string.IsNullOrWhiteSpace(b.Caption));
                if (s.Title.Length == 0) s.Title = DeriveTitle(s);
            }
            c.Slides.RemoveAll(s => s.Blocks.Count == 0 && s.Free.Count == 0 && string.IsNullOrWhiteSpace(s.Title));
            if (c.Slides.Count == 0) continue;
            if (c.Label.Length == 0) c.Label = "课堂环节";
            if (c.Minutes <= 0) c.Minutes = Math.Max(3, lesson.Duration / Math.Max(1, cycles.Count + 1));
            cycles.Add(c);
        }
        lesson.Cycles = cycles;

        var n = 1;
        foreach (var c in lesson.Cycles)
        {
            if (c.Id.Length == 0) c.Id = "c" + n;
            n++;
        }
    }

    /// <summary>
    /// 文字颜色只认语义色（暗色主题自动跟随、投影对比度有保证）：
    /// hot 红 / ok 绿 / accent 蓝 / kw 紫 / box 琥珀 / ink 墨；中文与英文别名都收，未知一律清空。
    /// </summary>
    private static string NormColor(string? v)
    {
        var s = (v ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "hot" or "red" or "红" => "hot",
            "ok" or "green" or "绿" => "ok",
            "accent" or "blue" or "蓝" => "accent",
            "kw" or "purple" or "紫" => "kw",
            "box" or "amber" or "yellow" or "黄" or "琥珀" => "box",
            "ink" or "black" or "墨" or "黑" => "ink",
            _ => "",
        };
    }

    /// <summary>
    /// 卡片小图：复用页级 geo 的清洗（坐标 clamp / 空图元丢弃），但**不清 anim/duration**——
    /// 那是校验器的证据（卡片小图不支持动画，写了要报错），渲染端自己忽略。
    /// 图元类型白名单也在 Check 里判，这里不悄悄删（否则「写了不支持的类型」永远报不出来）。
    /// </summary>
    private static WholeCardGeo? NormalizeCardGeo(WholeCardGeo? g)
    {
        if (g is null) return null;
        g.Caption = Trim(g.Caption ?? "", 16);
        g.Objects ??= [];
        g.Shapes ??= [];
        g.Marks ??= [];
        var anim = (g.Anim ?? "").Trim();
        var duration = g.Duration;
        var b = new WholeBlock
        {
            Caption = g.Caption, Anim = anim, Duration = duration,
            Objects = g.Objects, Shapes = g.Shapes, Marks = g.Marks,
        };
        NormalizeGeo(b);
        // 还原动画字段：NormalizeGeo 会把「没有 anim」的 duration 清零，校验器就看不到作者写了什么
        b.Anim = anim;
        b.Duration = duration;
        if (b.Shapes.Count == 0 && b.Marks.Count == 0) return null;
        return new WholeCardGeo
        {
            Caption = b.Caption,
            Anim = b.Anim,
            Duration = b.Duration,
            Objects = b.Objects,
            Shapes = b.Shapes,
            Marks = b.Marks,
        };
    }

    /// <summary>
    /// 几何图整理：坐标夹到 0–100、档号夹到 1–9、按类型检查点数，
    /// 点数不够的图元直接丢掉（宁缺勿画出乱七八糟的线）。
    /// </summary>
    private static void NormalizeGeo(WholeBlock b)
    {
        b.Shapes ??= [];
        b.Marks ??= [];
        b.Objects ??= [];
        // 变换的「像」是投影期自动产物：模型 / sidecar 里不留，反复保存不会叠出第二份
        b.Objects.RemoveAll(o => o is not null && o.Gen);
        b.Shapes.RemoveAll(sh => sh is not null && sh.Gen);
        // 图形变换参数夹取（translate 向量 / spin 角度 / dilate 比）
        b.Dx = Math.Clamp(b.Dx, -100, 100);
        b.Dy = Math.Clamp(b.Dy, -100, 100);
        b.Angle = Math.Clamp(b.Angle, -360, 360);
        if (b.K != 0) b.K = Math.Sign(b.K) * Math.Clamp(Math.Abs(b.K), 0.2, 5);
        b.Center = (b.Center ?? "").Trim();
        b.From = (b.From ?? "").Trim();
        b.To = (b.To ?? "").Trim();
        b.Axis = (b.Axis ?? []).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).ToList();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var objs = new List<GeoObject>();
        foreach (var o in b.Objects)
        {
            if (o is null) continue;
            o.Id = (o.Id ?? "").Trim();
            o.Type = (o.Type ?? "").Trim().ToLowerInvariant();
            o.A = (o.A ?? "").Trim();
            o.B = (o.B ?? "").Trim();
            o.P = (o.P ?? "").Trim();
            o.Line = (o.Line ?? []).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).ToList();
            o.L1 = (o.L1 ?? []).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).ToList();
            o.L2 = (o.L2 ?? []).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).ToList();
            o.C1 = (o.C1 ?? "").Trim();
            o.C2 = (o.C2 ?? "").Trim();
            o.Center = (o.Center ?? "").Trim();
            o.Through1 = (o.Through1 ?? []).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Take(2).ToList();
            o.Through2 = (o.Through2 ?? []).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Take(2).ToList();
            if (!double.IsFinite(o.R1) || o.R1 < 0) o.R1 = 0;
            if (!double.IsFinite(o.R2) || o.R2 < 0) o.R2 = 0;
            o.Side = o.Side < 0 ? -1 : 1;
            o.Ratio = (o.Ratio ?? "").Trim().Replace('：', ':');
            if (o.Type == "divide" && o.Ratio.Length == 0) o.Ratio = "1:1";
            if (o.Id.Length == 0) continue;
            var ok = o.Type switch
            {
                "point" => double.IsFinite(o.X) && double.IsFinite(o.Y),
                "midpoint" => o.A.Length > 0 && o.B.Length > 0,
                "divide" => o.A.Length > 0 && o.B.Length > 0 && RatioOk(o.Ratio),
                "foot" => o.P.Length > 0 && o.Line.Count >= 2,
                "intersection" => o.L1.Count >= 2 && o.L2.Count >= 2,
                "circleintersect" => o.C1.Length > 0 && o.C2.Length > 0 &&
                                     (o.R1 > 0 || o.Through1.Count > 0) &&
                                     (o.R2 > 0 || o.Through2.Count > 0),
                "linecircleintersect" => o.Center.Length > 0 && o.Line.Count >= 2 &&
                                         (o.R1 > 0 || o.Through1.Count > 0),
                _ => false,
            };
            if (!ok) continue;
            o.X = Math.Clamp(o.X, 0, 100);
            o.Y = Math.Clamp(o.Y, 0, 100);
            if (!ids.Add(o.Id)) continue;
            objs.Add(o);
        }
        b.Objects = objs;

        var shapes = new List<GeoShape>();
        foreach (var sh in b.Shapes)
        {
            if (sh is null) continue;
            sh.Type = (sh.Type ?? "").Trim().ToLowerInvariant();
            if (sh.Type.Length == 0) sh.Type = "segment";
            sh.Pts ??= [];
            var pts = new List<List<double>>();
            foreach (var p in sh.Pts)
            {
                if (p is null || p.Count < 2) continue;
                pts.Add([Math.Clamp(p[0], 0, 100), Math.Clamp(p[1], 0, 100)]);
            }
            sh.Pts = pts;
            sh.Names = (sh.Names ?? []).Select(x => (x ?? "").Trim()).Take(12).ToList();
            sh.Label = (sh.Label ?? "").Trim();
            sh.Expr = (sh.Expr ?? "").Trim();
            sh.Color = (sh.Color ?? "").Trim();
            sh.Width = sh.Width > 0 ? Math.Clamp(sh.Width, 2, 12) : 0;
            sh.Dot = sh.Dot > 0 ? Math.Clamp(sh.Dot, 4, 16) : 0;
            sh.Center = (sh.Center ?? "").Trim();
            sh.Through = (sh.Through ?? []).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Take(2).ToList();
            sh.Near = (sh.Near ?? "").Trim();
            if (!double.IsFinite(sh.R) || sh.R < 0) sh.R = 0;
            if (!double.IsFinite(sh.FromDeg)) sh.FromDeg = 0;
            if (!double.IsFinite(sh.ToDeg)) sh.ToDeg = 0;
            if (!double.IsFinite(sh.Span) || sh.Span <= 0) sh.Span = 0;
            else sh.Span = Math.Clamp(sh.Span, 1, 360);
            sh.Labels = (sh.Labels ?? []).Select(x => (x ?? "").Trim()).Take(Math.Max(pts.Count, sh.Names.Count)).ToList();
            // 顶点字母的手动微调：与 labels / 点名一一对应（point 的单字母用第 0 位），
            // 编辑器里在画布上拖动字母写入；0 = 自动位置。长度按顶点数补齐，渲染端按索引取。
            var nLab = Math.Max(Math.Max(pts.Count, sh.Names.Count), sh.Label.Length > 0 ? 1 : 0);
            sh.LabelDx = (sh.LabelDx ?? []).Take(nLab)
                .Select(v => double.IsFinite(v) ? Math.Clamp(v, -40, 40) : 0).ToList();
            sh.LabelDy = (sh.LabelDy ?? []).Take(nLab)
                .Select(v => double.IsFinite(v) ? Math.Clamp(v, -40, 40) : 0).ToList();
            while (sh.LabelDx.Count < nLab) sh.LabelDx.Add(0);
            while (sh.LabelDy.Count < nLab) sh.LabelDy.Add(0);
            sh.Step = Math.Clamp(sh.Step <= 0 ? 1 : sh.Step, 1, 9);
            // 显隐窗口终点：0 = 永久可见；负数当没写。上界（≤8）交给 Check 报，别在这里悄悄改掉
            if (sh.Until < 0) sh.Until = 0;
            var need = sh.Type switch
            {
                "point" => 1,
                "axes" or "numberline" => 1,
                "arc" => 3,
                "segment" or "line" or "ray" or "circle" or "rect" => 2,
                "polygon" or "polyline" => 2,
                _ => 2,
            };
            var ok = sh.Type switch
            {
                "func" => sh.Expr.Length > 0,
                "arc" => (sh.Center.Length > 0 && (sh.R > 0 || sh.Through.Count > 0)) ||
                         pts.Count >= 3 || sh.Names.Count >= 3,
                "circle" => (sh.Center.Length > 0 && (sh.R > 0 || sh.Through.Count > 0)) ||
                            pts.Count >= 2 || sh.Names.Count >= 2,
                _ => pts.Count >= need || sh.Names.Count >= need,
            };
            if (!ok) continue;
            if (sh.Type is "axes" or "numberline" && sh.Range <= 0) sh.Range = sh.Type == "axes" ? 5 : 10;
            if (sh.Type == "func" && sh.Range <= 0) sh.Range = 5;
            shapes.Add(sh);
        }
        b.Shapes = shapes;

        var marks = new List<GeoMark>();
        foreach (var m in b.Marks)
        {
            if (m is null) continue;
            m.Type = (m.Type ?? "").Trim().ToLowerInvariant();
            if (m.Type is not ("right" or "angle" or "tick" or "len")) continue;
            m.At = (m.At ?? "").Trim();
            m.From = (m.From ?? "").Trim();
            m.To = (m.To ?? "").Trim();
            m.Label = (m.Label ?? "").Trim();
            m.Side = m.Side < 0 ? -1 : 1;
            m.Step = Math.Clamp(m.Step <= 0 ? 1 : m.Step, 1, 9);
            // 显隐窗口终点：0 = 永久可见；负数当没写（上界由 Check 报）
            if (m.Until < 0) m.Until = 0;
            // 角弧半径：0 = 用默认；给了就夹到 6–200（写 0 / 负数当没给，写太大把弧画出图外）
            m.Radius = m.Radius > 0 ? Math.Clamp(m.Radius, 6, 200) : 0;
            m.Color = (m.Color ?? "").Trim();
            // 标注文字微调（度数 / 长度压线时老师手动挪）：-40–40 版面百分比，0 = 自动
            m.LabelDx = double.IsFinite(m.LabelDx) ? Math.Clamp(m.LabelDx, -40, 40) : 0;
            m.LabelDy = double.IsFinite(m.LabelDy) ? Math.Clamp(m.LabelDy, -40, 40) : 0;
            // tick 两种写法：at（顶点到下一点的边）或 from+to（指定线段，如 AM = MB）
            // len（长度标注，教材「线段和差」的画法）必须给 from+to，文字写在这一段中点上方
            var okMark = m.Type switch
            {
                "tick" => m.At.Length > 0 || (m.From.Length > 0 && m.To.Length > 0),
                "len" => m.From.Length > 0 && m.To.Length > 0 && m.Label.Length > 0,
                _ => m.At.Length > 0 && m.From.Length > 0 && m.To.Length > 0,
            };
            if (!okMark) continue;
            marks.Add(m);
        }
        b.Marks = marks;

        // 几何动画（geo.anim）：point = 点动成线 / line = 线动成面 / plane = 面动成体 / rotate = 射线旋转 /
        // reflect = 轴对称折纸；类型不认就清空（退回静态图），preset 只认四种旋转预设，参数只收正数。
        // 这份白名单必须与 DeckPlan.Check 的那份一致：漏一个就会「校验通过但渲染成静态图」。
        var anim = (b.Anim ?? "").Trim().ToLowerInvariant();
        if (anim is not ("point" or "line" or "plane" or "rotate" or "reflect" or "net" or "stack" or "translate" or "spin" or "dilate")) anim = "";
        b.Anim = anim;
        if (anim.Length > 0) b.Duration = b.Duration <= 0 ? 3000 : Math.Clamp(b.Duration, 500, 10000);
        else b.Duration = 0;
        // rotate：扫过角 -360–360（正 = 逆时针，负 = 顺时针；angle 是原型侧的别名），终止射线标签默认取 imageLabels[0]
        var sweep = b.Sweep != 0 ? b.Sweep : b.Angle;
        b.Sweep = anim == "rotate"
            ? (sweep == 0 ? 180 : Math.Clamp(sweep, -360, 360))
            : 0;
        var endLabel = (b.EndLabel ?? "").Trim();
        if (endLabel.Length == 0 && b.ImageLabels.Count > 0) endLabel = (b.ImageLabels[0] ?? "").Trim();
        // 终止标签：rotate 是终止射线端点，reflect 是镜像端点，两者都要保留
        b.EndLabel = anim is "rotate" or "reflect" ? endLabel : "";
        // reflect：折哪侧 / 折多少度 / 重叠高亮 / 折痕推导（其余动画类型用不到，清零免得脏数据）
        if (anim == "reflect")
        {
            b.Side = (b.Side ?? "").Trim();
            b.FoldAngle = b.FoldAngle <= 0 ? 180 : Math.Clamp(b.FoldAngle, 1, 180);
            if (b.Crease is not null)
            {
                var cr = b.Crease;
                cr.PerpBisector = (cr.PerpBisector ?? []).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Take(2).ToList();
                cr.Onto = (cr.Onto ?? []).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Take(2).ToList();
                cr.Vertex = (cr.Vertex ?? "").Trim();
                cr.Through = (cr.Through ?? "").Trim();
                cr.Near = (cr.Near ?? "").Trim();
                cr.Side = cr.Side < 0 ? -1 : 1;
            }
        }
        else
        {
            b.Side = ""; b.FoldAngle = 0; b.Overlap = false; b.Crease = null;
        }
        if (anim == "net")
        {
            b.Net = (b.Net ?? "").Trim().ToLowerInvariant();
            if (b.Net is not ("cube" or "cuboid")) b.Net = "cube";
            b.NetDims = (b.NetDims ?? []).Where(x => double.IsFinite(x) && x > 0).Take(3).ToList();
            if (b.Net == "cube") b.NetDims = [1, 1, 1];
            else if (b.NetDims.Count != 3) b.NetDims = [2, 1, 1];
            b.NetWhich = Math.Max(0, b.NetWhich);
            b.NetMode = (b.NetMode ?? "").Trim().ToLowerInvariant() == "unfold" ? "unfold" : "fold";
        }
        else
        {
            b.Net = ""; b.NetDims = []; b.NetWhich = 0; b.NetMode = "";
        }
        // 任意 6 格布局（net / stack）：每格 4 个点，坐标只校验有限性并夹到 ±1000；坏格子整组丢弃（退回 which 预设）。
        // 不能夹 0–100：负数坐标合法（布局可整体平移，引擎按包围盒自动适配），夹成 0 会让格子退化成线段。
        if (anim is "net" or "stack")
        {
            var cells = (b.Cells ?? []).Take(8).Select(c =>
                (c ?? []).Take(4).Select(p =>
                    (p ?? []).Take(2).Select(v => Math.Clamp(double.IsFinite(v) ? v : 0, -1000, 1000)).ToList()).ToList()).ToList();
            b.Cells = cells.Count > 0 && cells.All(c => c.Count == 4) ? cells : [];
        }
        else
        {
            b.Cells = [];
        }
        var preset = (b.Preset ?? "").Trim().ToLowerInvariant();
        if (anim != "plane" || preset is not ("rect-rotate-cylinder" or "right-triangle-rotate-cone" or
                                              "trapezoid-rotate-frustum" or "semicircle-rotate-sphere"))
            preset = "";
        b.Preset = preset;
        b.R = double.IsFinite(b.R) && b.R > 0 ? b.R : 0;
        b.H = double.IsFinite(b.H) && b.H > 0 ? b.H : 0;
        b.R1 = double.IsFinite(b.R1) && b.R1 > 0 ? b.R1 : 0;
        b.R2 = double.IsFinite(b.R2) && b.R2 > 0 ? b.R2 : 0;
    }

    /// <summary>定比分点的比「m:n」：m ≥ 0、n &gt; 0（m=0 时点落在 A 上，合法）。</summary>
    private static bool RatioOk(string s)
    {
        var parts = (s ?? "").Split(':');
        if (parts.Length != 2) return false;
        return double.TryParse(parts[0].Trim(), out var m) && double.TryParse(parts[1].Trim(), out var n)
               && double.IsFinite(m) && double.IsFinite(n) && m >= 0 && n > 0;
    }

}
