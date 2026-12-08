using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace Nova.Browser;

/// <summary>
/// 把 .pptx（.ppsx / .pptm 同容器）转成单文件 HTML 课件：按原版式还原文字、图片、表格与线条，
/// 图片以 data URI 内嵌，播放器里用 ← → 翻页。
/// <para>
/// 不还原的内容：动画、切换、图表、SmartArt、音视频、OLE 对象（会在导入提示里点名）。
/// 只读 zip + XML，不依赖 PowerPoint，也不上传任何文件。
/// </para>
/// </summary>
public static class PptxToHtml
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>1 英寸 = 914400 EMU = 96px。</summary>
    private const double EmuPerPx = 9525.0;

    public sealed class Result
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public string Html { get; init; } = "";
        public string Title { get; init; } = "";
        public int Slides { get; init; }
        public int Width { get; init; } = 1280;
        public int Height { get; init; } = 720;
        public List<string> Warnings { get; init; } = [];
    }

    public static Result Convert(string path)
    {
        if (!File.Exists(path)) return Fail("找不到文件：" + path);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".ppt") return Fail("旧版 .ppt 不支持：请先用 PowerPoint / WPS 另存为 .pptx 再导入");
        if (ext is not (".pptx" or ".ppsx" or ".pptm"))
            return Fail("只支持 .pptx / .ppsx / .pptm（Word 文档请另走教案导入）");

        try
        {
            using var zip = ZipFile.OpenRead(path);
            var ctx = new Ctx(zip);
            var pres = ctx.Xml("ppt/presentation.xml");
            if (pres?.Root is null) return Fail("这不是有效的 PowerPoint 文件（缺少 ppt/presentation.xml）");

            var sldSz = pres.Root.Element(P + "sldSz");
            var width = (int)Math.Round((Num(sldSz?.Attribute("cx")) ?? 12192000) / EmuPerPx);
            var height = (int)Math.Round((Num(sldSz?.Attribute("cy")) ?? 6858000) / EmuPerPx);
            if (width < 200 || height < 200) { width = 1280; height = 720; }

            var parts = SlideParts(ctx, pres);
            if (parts.Count == 0) return Fail("这份 PPT 里没有幻灯片");
            if (parts.Count > 300) return Fail($"幻灯片太多（{parts.Count} 页），请拆分后再导入");

            var body = new StringBuilder();
            var title = "";
            for (var i = 0; i < parts.Count; i++)
            {
                var slideDoc = ctx.Xml(parts[i]);
                if (slideDoc?.Root is null) continue;
                if (title.Length == 0) title = SlideTitle(slideDoc);
                body.Append(RenderSlide(ctx, slideDoc, parts[i], i + 1, width, height));
            }
            if (title.Length == 0) title = Path.GetFileNameWithoutExtension(path);

            var html = Wrap(title, width, height, body.ToString());
            var sizeMb = Encoding.UTF8.GetByteCount(html) / 1024.0 / 1024.0;
            if (sizeMb > 15)
                ctx.Warn($"课件约 {sizeMb:0.#} MB，超过云同步单文件 16 MB 上限：本地能播放，" +
                         "但不会同步到手机 / 共享库（减少大图后重新导入即可）");
            return new Result
            {
                Ok = true, Html = html, Title = title, Slides = parts.Count,
                Width = width, Height = height, Warnings = ctx.Warnings,
            };
        }
        catch (InvalidDataException)
        {
            return Fail("文件不是有效的 .pptx（可能已损坏或被加密）");
        }
        catch (Exception ex)
        {
            return Fail("转换失败：" + ex.GetBaseException().Message);
        }
    }

    private static Result Fail(string error) => new() { Ok = false, Error = error };

    // ══════════════════ 包结构：主题 / 幻灯片 / 关系 ══════════════════

    private sealed class Ctx
    {
        private readonly ZipArchive _zip;
        private readonly Dictionary<string, XDocument?> _docs = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _warned = new(StringComparer.OrdinalIgnoreCase);

        public readonly Dictionary<string, string> Colors = new(StringComparer.OrdinalIgnoreCase);
        public string MinorFont = "";
        public string MajorFont = "";
        public readonly List<string> Warnings = [];

        public Ctx(ZipArchive zip)
        {
            _zip = zip;
            LoadTheme();
        }

        public XDocument? Xml(string name)
        {
            if (_docs.TryGetValue(name, out var hit)) return hit;
            XDocument? doc = null;
            var entry = _zip.GetEntry(name);
            if (entry is not null)
            {
                try
                {
                    using var stream = entry.Open();
                    doc = XDocument.Load(stream);
                }
                catch { doc = null; /* 单个部件坏了不影响其它页 */ }
            }
            _docs[name] = doc;
            return doc;
        }

        public XDocument? RelDoc(string part)
        {
            var dir = part.Contains('/') ? part[..part.LastIndexOf('/')] : "";
            var file = part[(part.LastIndexOf('/') + 1)..];
            return Xml(dir.Length > 0 ? $"{dir}/_rels/{file}.rels" : $"_rels/{file}.rels");
        }

        public Dictionary<string, string> Rels(string part)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var doc = RelDoc(part);
            if (doc?.Root is null) return map;
            foreach (var r in doc.Root.Elements(Rel + "Relationship"))
            {
                var id = r.Attribute("Id")?.Value;
                var target = r.Attribute("Target")?.Value;
                if (id is null || target is null) continue;
                map[id] = r.Attribute("TargetMode")?.Value == "External"
                    ? target
                    : Resolve(part, target);
            }
            return map;
        }

        public string? RelTarget(string part, string typeSuffix)
        {
            var doc = RelDoc(part);
            if (doc?.Root is null) return null;
            foreach (var r in doc.Root.Elements(Rel + "Relationship"))
            {
                var type = r.Attribute("Type")?.Value ?? "";
                if (!type.EndsWith(typeSuffix, StringComparison.Ordinal)) continue;
                var target = r.Attribute("Target")?.Value;
                if (!string.IsNullOrEmpty(target)) return Resolve(part, target);
            }
            return null;
        }

        public byte[]? Bytes(string part)
        {
            var entry = _zip.GetEntry(part);
            if (entry is null) return null;
            try
            {
                using var stream = entry.Open();
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                return ms.ToArray();
            }
            catch { return null; }
        }

        public void Warn(string text)
        {
            if (Warnings.Count >= 12 || !_warned.Add(text)) return;
            Warnings.Add(text);
        }

        private void LoadTheme()
        {
            var themePart = "ppt/theme/theme1.xml";
            if (_zip.GetEntry(themePart) is null)
            {
                themePart = _zip.Entries
                    .Where(e => e.FullName.StartsWith("ppt/theme/", StringComparison.OrdinalIgnoreCase)
                                && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                                && !e.FullName.Contains("_rels", StringComparison.OrdinalIgnoreCase))
                    .Select(e => e.FullName)
                    .FirstOrDefault() ?? themePart;
            }
            var theme = Xml(themePart);
            var root = theme?.Root;
            if (root is null) return;
            foreach (var scheme in root.Descendants(A + "clrScheme"))
            {
                foreach (var slot in scheme.Elements())
                {
                    var val = slot.Element(A + "srgbClr")?.Attribute("val")?.Value
                              ?? slot.Element(A + "sysClr")?.Attribute("lastClr")?.Value;
                    if (!string.IsNullOrEmpty(val)) Colors[slot.Name.LocalName] = "#" + val;
                }
                break;
            }
            var fonts = root.Descendants(A + "fontScheme").FirstOrDefault();
            MajorFont = fonts?.Element(A + "majorFont")?.Element(A + "latin")?.Attribute("typeface")?.Value ?? "";
            MinorFont = fonts?.Element(A + "minorFont")?.Element(A + "latin")?.Attribute("typeface")?.Value ?? "";
        }
    }

    private static string Resolve(string basePart, string target)
    {
        if (target.StartsWith('/')) return target.TrimStart('/');
        var dir = basePart.Contains('/') ? basePart[..basePart.LastIndexOf('/')] : "";
        var raw = dir.Length > 0 ? dir + "/" + target : target;
        var stack = new List<string>();
        foreach (var seg in raw.Split('/'))
        {
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
            else stack.Add(seg);
        }
        return string.Join("/", stack);
    }

    private static List<string> SlideParts(Ctx ctx, XDocument pres)
    {
        var list = new List<string>();
        var rels = ctx.Rels("ppt/presentation.xml");
        var ids = pres.Root?.Element(P + "sldIdLst")?.Elements(P + "sldId")
                  ?? Enumerable.Empty<XElement>();
        foreach (var id in ids)
        {
            var rid = id.Attribute(R + "id")?.Value;
            if (rid is null || !rels.TryGetValue(rid, out var part)) continue;
            list.Add(part);
        }
        return list;
    }

    /// <summary>第一页的标题占位符文字，用作课件标题。</summary>
    private static string SlideTitle(XDocument slide)
    {
        var ph = slide.Descendants(P + "ph")
            .FirstOrDefault(x => (x.Attribute("type")?.Value ?? "") is "title" or "ctrTitle");
        var sp = ph?.Ancestors(P + "sp").FirstOrDefault();
        if (sp is null) return "";
        var text = string.Join("\n", sp.Element(P + "txBody")?.Elements(A + "p")
            .Select(p => string.Concat(p.Elements(A + "r").Select(r => r.Element(A + "t")?.Value ?? ""))
                .Trim())
            .Where(t => t.Length > 0) ?? []);
        return text.Length > 60 ? text[..60] : text;
    }

    // ══════════════════ 单页渲染 ══════════════════

    private sealed class SlideCtx
    {
        public Ctx Ctx = null!;
        public Dictionary<string, string> Rels = new();
        public Dictionary<string, XElement> LayoutPh = new();
        public Dictionary<string, XElement> MasterPh = new();
        public XDocument? LayoutDoc;
        public XDocument? MasterDoc;
        public int SlideNo;
        public int Width;
        public int Height;
        public StringBuilder Sink = new();
    }

    private static string RenderSlide(Ctx ctx, XDocument slide, string part, int slideNo, int width, int height)
    {
        var cSld = slide.Root?.Element(P + "cSld");
        var layoutPart = ctx.RelTarget(part, "/slideLayout");
        var masterPart = layoutPart is null ? null : ctx.RelTarget(layoutPart, "/slideMaster");

        var sc = new SlideCtx
        {
            Ctx = ctx,
            Rels = ctx.Rels(part),
            SlideNo = slideNo,
            Width = width,
            Height = height,
            LayoutDoc = layoutPart is null ? null : ctx.Xml(layoutPart),
            MasterDoc = masterPart is null ? null : ctx.Xml(masterPart),
            LayoutPh = layoutPart is null ? new() : Placeholders(ctx, layoutPart),
            MasterPh = masterPart is null ? new() : Placeholders(ctx, masterPart),
        };

        var bg = Background(sc, cSld);
        var sink = new StringBuilder();
        sink.Append($"<section class=\"s{(slideNo == 1 ? " on" : "")}\" style=\"width:{width}px;height:{height}px;background:{bg}\">");
        sc.Sink = sink;
        var spTree = cSld?.Element(P + "spTree");
        if (spTree is not null)
        {
            var root = new Aff(0, 0, 1 / EmuPerPx, 1 / EmuPerPx);
            RenderShapes(sc, spTree, root);
        }
        sink.Append("</section>");
        return sink.ToString();
    }

    private static string Background(SlideCtx sc, XElement? cSld)
    {
        foreach (var doc in new[] { cSld, sc.LayoutDoc?.Root?.Element(P + "cSld"),
                                    sc.MasterDoc?.Root?.Element(P + "cSld") })
        {
            var color = BgColor(sc.Ctx, doc?.Element(P + "bg"));
            if (color is not null) return color;
        }
        return "#FFFFFF";
    }

    private static string? BgColor(Ctx ctx, XElement? bg)
    {
        if (bg is null) return null;
        var bgPr = bg.Element(P + "bgPr");
        var solid = bgPr?.Element(A + "solidFill");
        if (solid is not null) return ResolveColor(ctx, solid.Elements().FirstOrDefault());
        var grad = bgPr?.Element(A + "gradFill");
        return grad is null
            ? null
            : ResolveColor(ctx, grad.Descendants().FirstOrDefault(e => e.Name.LocalName.EndsWith("Clr")));
    }

    /// <summary>占位符位置：slide 自己没写 xfrm 时，从版式、母版按 idx / 类型继承。</summary>
    private static Dictionary<string, XElement> Placeholders(Ctx ctx, string part)
    {
        var map = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        var spTree = ctx.Xml(part)?.Root?.Element(P + "cSld")?.Element(P + "spTree");
        if (spTree is null) return map;
        foreach (var sp in spTree.Descendants(P + "sp"))
        {
            var ph = sp.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph");
            var xfrm = sp.Element(P + "spPr")?.Element(A + "xfrm");
            if (ph is null || xfrm is null) continue;
            var idx = ph.Attribute("idx")?.Value;
            var type = ph.Attribute("type")?.Value ?? "body";
            if (idx is not null) map.TryAdd("idx:" + idx, xfrm);
            map.TryAdd("type:" + type, xfrm);
        }
        return map;
    }

    private static XElement? InheritXfrm(SlideCtx sc, XElement? ph)
    {
        if (ph is null) return null;
        var idx = ph.Attribute("idx")?.Value;
        var type = ph.Attribute("type")?.Value ?? "body";
        if (idx is not null && sc.LayoutPh.TryGetValue("idx:" + idx, out var a)) return a;
        if (sc.LayoutPh.TryGetValue("type:" + type, out var b)) return b;
        if (idx is not null && sc.MasterPh.TryGetValue("idx:" + idx, out var c)) return c;
        if (sc.MasterPh.TryGetValue("type:" + type, out var d)) return d;
        return null;
    }

    /// <summary>元素坐标从 EMU 映射到舞台像素：screen = Ox + local * S。</summary>
    private readonly record struct Aff(double Ox, double Oy, double Sx, double Sy);

    private static void RenderShapes(SlideCtx sc, XElement parent, Aff aff)
    {
        foreach (var el in parent.Elements())
        {
            if (el.Name == P + "sp") RenderSp(sc, el, aff);
            else if (el.Name == P + "pic") RenderPic(sc, el, aff);
            else if (el.Name == P + "graphicFrame") RenderGraphicFrame(sc, el, aff);
            else if (el.Name == P + "cxnSp") RenderConnector(sc, el, aff);
            else if (el.Name == P + "grpSp") RenderGroup(sc, el, aff);
        }
    }

    private static void RenderGroup(SlideCtx sc, XElement grp, Aff aff)
    {
        var xfrm = grp.Element(P + "grpSpPr")?.Element(A + "xfrm");
        if (xfrm is null) { RenderShapes(sc, grp, aff); return; }
        var (x, y, cx, cy, _, _, _) = ReadXfrm(xfrm);
        var chOff = xfrm.Element(A + "chOff");
        var chExt = xfrm.Element(A + "chExt");
        var ox = Num(chOff?.Attribute("x")) ?? 0;
        var oy = Num(chOff?.Attribute("y")) ?? 0;
        var ecx = Num(chExt?.Attribute("cx")) ?? cx;
        var ecy = Num(chExt?.Attribute("cy")) ?? cy;
        if (ecx <= 0 || ecy <= 0) { RenderShapes(sc, grp, aff); return; }
        var kx = cx / ecx;
        var ky = cy / ecy;
        var child = new Aff(
            aff.Ox + (x - ox * kx) * aff.Sx,
            aff.Oy + (y - oy * ky) * aff.Sy,
            aff.Sx * kx,
            aff.Sy * ky);
        RenderShapes(sc, grp, child);
    }

    private static void RenderSp(SlideCtx sc, XElement sp, Aff aff)
    {
        var spPr = sp.Element(P + "spPr");
        var ph = sp.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph");
        var xfrm = spPr?.Element(A + "xfrm") ?? InheritXfrm(sc, ph);
        var txBody = sp.Element(P + "txBody");
        if (xfrm is null)
        {
            // 没有位置的元素（极少见）：放在页面底部一条，至少文字不丢
            if (txBody is not null)
            {
                sc.Sink.Append("<div class=\"sh\" style=\"left:40px;right:40px;bottom:32px;top:auto;height:auto;max-height:45%;overflow:auto;padding:8px;\">");
                foreach (var p in txBody.Elements(A + "p"))
                    sc.Sink.Append(Paragraph(sc, p, 1, "#1F1F1F", txBody, ""));
                sc.Sink.Append("</div>");
            }
            return;
        }

        var (x, y, cx, cy, rot, flipH, flipV) = ReadXfrm(xfrm);
        var style = sp.Element(P + "style");
        var css = new StringBuilder();
        css.Append($"left:{Px(aff.Ox + x * aff.Sx)};top:{Px(aff.Oy + y * aff.Sy)};");
        css.Append($"width:{Px(cx * aff.Sx)};height:{Px(cy * aff.Sy)};");
        // PowerPoint 里「根据文字调整形状大小」的文本框：高度交给内容，别把后加的字裁掉
        if (txBody?.Element(A + "bodyPr")?.Element(A + "spAutoFit") is not null)
            css.Append($"height:auto;min-height:{Px(cy * aff.Sy)};overflow:visible;");
        css.Append(FillOf(sc.Ctx, spPr, style));
        css.Append(LineOf(sc.Ctx, spPr, style));
        css.Append(Radius(spPr?.Element(A + "prstGeom")?.Attribute("prst")?.Value ?? ""));
        css.Append(TransformOf(rot, flipH, flipV));

        sc.Sink.Append($"<div class=\"sh\" style=\"{css}\">");
        if (txBody is not null)
        {
            var fallback = ResolveColor(sc.Ctx,
                style?.Element(A + "fontRef")?.Elements().FirstOrDefault()) ?? "#1F1F1F";
            var phType = ph?.Attribute("type")?.Value ?? (ph is null ? "" : "body");
            sc.Sink.Append(TextBody(sc, txBody, txBody.Element(A + "bodyPr"), fallback, false, phType));
        }
        sc.Sink.Append("</div>");
    }

    private static void RenderPic(SlideCtx sc, XElement pic, Aff aff)
    {
        var xfrm = pic.Element(P + "spPr")?.Element(A + "xfrm");
        if (xfrm is null) return;
        var nvPr = pic.Element(P + "nvPicPr")?.Element(P + "nvPr");
        if (nvPr?.Element(A + "videoFile") is not null)
        {
            sc.Ctx.Warn($"第 {sc.SlideNo} 页有视频，已跳过（PPT 视频不转换，可截图后作为图片插入）");
            return;
        }
        var embed = pic.Element(P + "blipFill")?.Element(A + "blip")?.Attribute(R + "embed")?.Value;
        if (embed is null || !sc.Rels.TryGetValue(embed, out var part)) return;
        var raw = sc.Ctx.Bytes(part);
        if (raw is null) return;
        var image = OfficeMedia.Prepare(raw);
        if (image is null)
        {
            sc.Ctx.Warn($"第 {sc.SlideNo} 页有一张图片格式无法识别，已跳过");
            return;
        }

        var (x, y, cx, cy, rot, flipH, flipV) = ReadXfrm(xfrm);
        var css = new StringBuilder();
        css.Append($"left:{Px(aff.Ox + x * aff.Sx)};top:{Px(aff.Oy + y * aff.Sy)};");
        css.Append($"width:{Px(cx * aff.Sx)};height:{Px(cy * aff.Sy)};");
        css.Append(TransformOf(rot, flipH, flipV));
        sc.Sink.Append($"<div class=\"sh\" style=\"{css}\">" +
                       $"<img alt=\"\" src=\"{OfficeMedia.DataUri(image.Value)}\" " +
                       "style=\"width:100%;height:100%;object-fit:fill;display:block\"></div>");
    }

    private static void RenderConnector(SlideCtx sc, XElement cxn, Aff aff)
    {
        var spPr = cxn.Element(P + "spPr");
        var xfrm = spPr?.Element(A + "xfrm");
        if (xfrm is null) return;
        var (x, y, cx, cy, _, flipH, flipV) = ReadXfrm(xfrm);
        var left = aff.Ox + x * aff.Sx;
        var top = aff.Oy + y * aff.Sy;
        var w = cx * aff.Sx;
        var h = cy * aff.Sy;
        var ln = spPr?.Element(A + "ln");
        var thick = Math.Max(1.0, (Num(ln?.Attribute("w")) ?? 12700) * aff.Sx);
        var color = ResolveColor(sc.Ctx, ln?.Element(A + "solidFill")?.Elements().FirstOrDefault())
                    ?? ResolveColor(sc.Ctx, cxn.Element(P + "style")?.Element(A + "lnRef")?.Elements().FirstOrDefault())
                    ?? "#666666";

        // 线段 = 包围盒对角线：旋转到两端点方向
        var x1 = flipH ? left + w : left;
        var x2 = flipH ? left : left + w;
        var y1 = flipV ? top + h : top;
        var y2 = flipV ? top : top + h;
        var len = Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
        if (len < 0.5) return;
        var angle = Math.Atan2(y2 - y1, x2 - x1) * 180 / Math.PI;
        sc.Sink.Append($"<div class=\"sh\" style=\"left:{Px(x1)};top:{Px(y1 - thick / 2)};width:{Px(len)};height:{Px(thick)};" +
                       $"background:{color};transform:rotate({angle:0.##}deg);transform-origin:0 50%;border-radius:{Px(thick / 2)};\"></div>");
    }

    private static void RenderGraphicFrame(SlideCtx sc, XElement frame, Aff aff)
    {
        var xfrm = frame.Element(P + "xfrm");
        var data = frame.Element(A + "graphic")?.Element(A + "graphicData");
        var uri = data?.Attribute("uri")?.Value ?? "";
        if (xfrm is null || data is null) return;
        if (uri.EndsWith("/table", StringComparison.Ordinal))
        {
            var tbl = data.Element(A + "tbl");
            if (tbl is not null) RenderTable(sc, tbl, xfrm, aff);
            return;
        }
        if (uri.EndsWith("/chart", StringComparison.Ordinal))
        {
            sc.Ctx.Warn($"第 {sc.SlideNo} 页有图表，已跳过（PPT 图表不转换，可截图后作为图片插入）");
            return;
        }
        if (uri.Contains("diagram", StringComparison.Ordinal))
        {
            sc.Ctx.Warn($"第 {sc.SlideNo} 页有 SmartArt，已跳过（建议截图后作为图片插入）");
            return;
        }
        sc.Ctx.Warn($"第 {sc.SlideNo} 页有嵌入对象，已跳过");
    }

    private static void RenderTable(SlideCtx sc, XElement tbl, XElement xfrm, Aff aff)
    {
        var (x, y, cx, cy, rot, flipH, flipV) = ReadXfrm(xfrm);
        var css = new StringBuilder();
        css.Append($"left:{Px(aff.Ox + x * aff.Sx)};top:{Px(aff.Oy + y * aff.Sy)};");
        css.Append($"width:{Px(cx * aff.Sx)};height:{Px(cy * aff.Sy)};");
        css.Append(TransformOf(rot, flipH, flipV));

        var cols = tbl.Element(A + "tblGrid")?.Elements(A + "gridCol")
            .Select(c => Num(c.Attribute("w")) ?? 0).ToList() ?? [];

        var html = new StringBuilder();
        html.Append($"<div class=\"sh\" style=\"{css}\"><table class=\"tt\">");
        if (cols.Count > 0)
        {
            html.Append("<colgroup>");
            foreach (var w in cols) html.Append($"<col style=\"width:{Px(w * aff.Sx)}\">");
            html.Append("</colgroup>");
        }
        foreach (var tr in tbl.Elements(A + "tr"))
        {
            var rowH = Num(tr.Attribute("h")) ?? 0;
            html.Append($"<tr style=\"height:{Px(rowH * aff.Sy)}\">");
            foreach (var tc in tr.Elements(A + "tc"))
            {
                var tcPr = tc.Element(A + "tcPr");
                var cellCss = new StringBuilder();
                cellCss.Append(FillOf(sc.Ctx, tcPr, null));
                cellCss.Append(CellBorders(sc.Ctx, tcPr));
                var colspan = tc.Attribute("gridSpan")?.Value;
                var rowspan = tc.Attribute("rowSpan")?.Value;
                html.Append($"<td style=\"{cellCss}\"");
                if (colspan is not null) html.Append($" colspan=\"{colspan}\"");
                if (rowspan is not null) html.Append($" rowspan=\"{rowspan}\"");
                html.Append('>');
                var txBody = tc.Element(A + "txBody");
                if (txBody is not null)
                    html.Append(TextBody(sc, txBody, txBody.Element(A + "bodyPr"), "#1F1F1F", true));
                html.Append("</td>");
            }
            html.Append("</tr>");
        }
        html.Append("</table></div>");
        sc.Sink.Append(html);
    }

    // ══════════════════ 文字 ══════════════════

    private static string TextBody(SlideCtx sc, XElement txBody, XElement? bodyPr, string fallbackColor,
        bool inCell, string phType = "")
    {
        var anchor = bodyPr?.Attribute("anchor")?.Value ?? "t";
        var wrap = bodyPr?.Attribute("wrap")?.Value ?? "square";
        var l = inCell ? 0 : (Num(bodyPr?.Attribute("lIns")) ?? 91440) / EmuPerPx;
        var r = inCell ? 0 : (Num(bodyPr?.Attribute("rIns")) ?? 91440) / EmuPerPx;
        var t = inCell ? 0 : (Num(bodyPr?.Attribute("tIns")) ?? 45720) / EmuPerPx;
        var b = inCell ? 0 : (Num(bodyPr?.Attribute("bIns")) ?? 45720) / EmuPerPx;

        var autofit = 1.0;
        var norm = bodyPr?.Element(A + "normAutofit");
        if (norm?.Attribute("fontScale")?.Value is { } fsStr
            && int.TryParse(fsStr, out var fs) && fs > 0)
            autofit = fs / 100000.0;

        var sb = new StringBuilder();
        sb.Append("<div class=\"tb\" style=\"");
        if (!inCell) sb.Append($"padding:{Px(t)} {Px(r)} {Px(b)} {Px(l)};");
        sb.Append(anchor switch
        {
            "ctr" => "justify-content:center;",
            "b" => "justify-content:flex-end;",
            _ => "",
        });
        if (wrap == "none") sb.Append("white-space:nowrap;");
        sb.Append("\">");
        foreach (var p in txBody.Elements(A + "p"))
            sb.Append(Paragraph(sc, p, autofit, fallbackColor, txBody, phType));
        sb.Append("</div>");
        return sb.ToString();
    }

    /// <summary>
    /// 段落实际生效的层级样式：形状自己的 lstStyle 优先，其次母版 txStyles（按占位符类型 + 层级）。
    /// PowerPoint 里标题 44pt、正文 28/24pt 这些都是从这里继承的，不读就会把标题排得太小。
    /// </summary>
    private static XElement? LevelPPr(SlideCtx sc, XElement? txBody, string phType, int lvl)
    {
        var own = txBody?.Element(A + "lstStyle")?.Element(A + $"lvl{lvl + 1}pPr");
        if (own is not null) return own;
        var styles = sc.MasterDoc?.Root?.Element(P + "txStyles");
        if (styles is null) return null;
        var bucket = phType switch
        {
            "title" or "ctrTitle" => "titleStyle",
            "body" or "obj" => "bodyStyle",
            _ => "otherStyle",
        };
        return styles.Element(P + bucket)?.Element(A + $"lvl{lvl + 1}pPr");
    }

    private static string Paragraph(SlideCtx sc, XElement p, double autofit, string fallbackColor,
        XElement? txBody, string phType)
    {
        var pPr = p.Element(A + "pPr");
        var lvl = int.TryParse(pPr?.Attribute("lvl")?.Value, out var l) ? l : 0;
        var lvlPPr = LevelPPr(sc, txBody, phType, lvl);
        var style = new StringBuilder();
        style.Append((pPr?.Attribute("algn")?.Value ?? lvlPPr?.Attribute("algn")?.Value) switch
        {
            "ctr" => "text-align:center;",
            "r" => "text-align:right;",
            "just" => "text-align:justify;",
            _ => "",
        });
        if (lvl > 0) style.Append($"margin-left:{lvl * 1.6:0.##}em;");
        var lnSpc = pPr?.Element(A + "lnSpc") ?? lvlPPr?.Element(A + "lnSpc");
        var lnPct = Num(lnSpc?.Element(A + "spcPct")?.Attribute("val"));
        if (lnPct is > 0) style.Append($"line-height:{lnPct / 100000.0 * 1.18:0.###};");
        var lnPts = Num(lnSpc?.Element(A + "spcPts")?.Attribute("val"));
        if (lnPts is > 0) style.Append($"line-height:{Px(lnPts.Value / 100.0 * 96 / 72)};");
        var before = Num(pPr?.Element(A + "spcBef")?.Element(A + "spcPts")?.Attribute("val"));
        if (before is > 0) style.Append($"margin-top:{Px(before.Value / 100.0 * 96 / 72)};");
        var after = Num(pPr?.Element(A + "spcAft")?.Element(A + "spcPts")?.Attribute("val"));
        if (after is > 0) style.Append($"margin-bottom:{Px(after.Value / 100.0 * 96 / 72)};");

        // 段落自己没写项目符号时，用母版里该层级的默认符号
        var bullet = BulletOf(HasBullet(pPr) ? pPr : lvlPPr);
        var def = lvlPPr?.Element(A + "defRPr");
        var sb = new StringBuilder();
        sb.Append($"<div class=\"p\" style=\"{style}\">");
        if (bullet.Length > 0) sb.Append($"<span class=\"bu\">{Esc(bullet)}</span>");
        var any = false;
        foreach (var child in p.Elements())
        {
            if (child.Name == A + "r" || child.Name == A + "fld")
            {
                sb.Append(Run(sc, child, autofit, fallbackColor, def, phType));
                any = true;
            }
            else if (child.Name == A + "br")
            {
                sb.Append("<br>");
                any = true;
            }
        }
        if (!any) sb.Append("&nbsp;");
        sb.Append("</div>");
        return sb.ToString();
    }

    private static bool HasBullet(XElement? pPr)
        => pPr?.Element(A + "buChar") is not null
           || pPr?.Element(A + "buAutoNum") is not null
           || pPr?.Element(A + "buNone") is not null;

    private static string BulletOf(XElement? pPr)
    {
        if (pPr is null || pPr.Element(A + "buNone") is not null) return "";
        var ch = pPr.Element(A + "buChar")?.Attribute("char")?.Value;
        if (!string.IsNullOrEmpty(ch)) return ch + " ";
        return pPr.Element(A + "buAutoNum") is null ? "" : "• ";
    }

    private static string Run(SlideCtx sc, XElement run, double autofit, string fallbackColor,
        XElement? def, string phType)
    {
        var text = run.Element(A + "t")?.Value ?? "";
        if (text.Length == 0) return "";
        var rPr = run.Element(A + "rPr");
        var pt = 0.0;
        if (int.TryParse(rPr?.Attribute("sz")?.Value, out var sz) && sz > 0) pt = sz / 100.0;
        else if (int.TryParse(def?.Attribute("sz")?.Value, out var dsz) && dsz > 0) pt = dsz / 100.0;
        else pt = phType is "title" or "ctrTitle" ? 44 : 18;
        var px = pt * 96.0 / 72.0 * autofit;
        var color = ResolveColor(sc.Ctx, rPr?.Element(A + "solidFill")?.Elements().FirstOrDefault())
                    ?? ResolveColor(sc.Ctx, def?.Element(A + "solidFill")?.Elements().FirstOrDefault())
                    ?? fallbackColor;
        var css = new StringBuilder();
        css.Append($"font-size:{px:0.##}px;color:{color};");
        if (Flag(rPr, def, "b")) css.Append("font-weight:700;");
        if (Flag(rPr, def, "i")) css.Append("font-style:italic;");
        if (Flag(rPr, def, "u") || (rPr?.Attribute("u")?.Value ?? "") is not ("" or "none")) css.Append("text-decoration:underline;");
        var font = rPr?.Element(A + "latin")?.Attribute("typeface")?.Value
                   ?? def?.Element(A + "latin")?.Attribute("typeface")?.Value ?? "";
        if (font.StartsWith("+mj", StringComparison.Ordinal)) font = sc.Ctx.MajorFont;
        else if (font.StartsWith("+mn", StringComparison.Ordinal)) font = sc.Ctx.MinorFont;
        else if (font.Length == 0) font = sc.Ctx.MinorFont;
        font = font.Replace("'", "").Replace("\"", "").Trim();
        if (font.Length > 0) css.Append($"font-family:'{font}',inherit;");
        return $"<span style=\"{css}\">{Esc(text)}</span>";
    }

    /// <summary>run 自己写了就用 run 的，否则看样式继承里的默认值。</summary>
    private static bool Flag(XElement? rPr, XElement? def, string name)
    {
        var v = rPr?.Attribute(name)?.Value ?? def?.Attribute(name)?.Value;
        return v is "1" or "true";
    }

    // ══════════════════ 颜色 / 填充 / 线条 ══════════════════

    private static string? ResolveColor(Ctx ctx, XElement? el)
    {
        if (el is null) return null;
        var val = el.Attribute("val")?.Value;
        string? hex = el.Name.LocalName switch
        {
            "srgbClr" => val is null ? null : "#" + val,
            "sysClr" => "#" + (el.Attribute("lastClr")?.Value ?? "000000"),
            "schemeClr" => SchemeColor(ctx, val),
            "prstClr" => PresetColor(val),
            _ => null,
        };
        if (hex is null || hex.Length < 7) return null;

        var (r, g, b) = HexToRgb(hex);
        var alpha = 1.0;
        foreach (var mod in el.Elements())
        {
            if (mod.Attribute("val")?.Value is not { } raw || !int.TryParse(raw, out var v)) continue;
            var k = v / 100000.0;
            switch (mod.Name.LocalName)
            {
                case "alpha": alpha *= k; break;
                case "lumMod": (r, g, b) = WithLum(r, g, b, m => m * k); break;
                case "lumOff": (r, g, b) = WithLum(r, g, b, m => m + k); break;
                case "shade": (r, g, b) = ((int)(r * k), (int)(g * k), (int)(b * k)); break;
                case "tint": (r, g, b) = ((int)(r + (255 - r) * (1 - k)), (int)(g + (255 - g) * (1 - k)), (int)(b + (255 - b) * (1 - k))); break;
            }
        }
        return alpha >= 0.999
            ? $"#{r:X2}{g:X2}{b:X2}"
            : $"rgba({r},{g},{b},{alpha.ToString("0.###", CultureInfo.InvariantCulture)})";
    }

    private static string? SchemeColor(Ctx ctx, string? name)
    {
        if (name is null) return null;
        name = name switch
        {
            "tx1" => "dk1",
            "bg1" => "lt1",
            "tx2" => "dk2",
            "bg2" => "lt2",
            _ => name,
        };
        return ctx.Colors.TryGetValue(name, out var hex) ? hex : null;
    }

    private static string? PresetColor(string? name) => name switch
    {
        "black" => "#000000",
        "white" => "#FFFFFF",
        "red" => "#FF0000",
        "green" => "#008000",
        "blue" => "#0000FF",
        "yellow" => "#FFFF00",
        "orange" => "#FFA500",
        "gray" or "grey" => "#808080",
        "dkGray" => "#404040",
        "ltGray" => "#C0C0C0",
        _ => null,
    };

    private static (int R, int G, int B) HexToRgb(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 3) hex = string.Concat(hex.Select(c => new string(c, 2)));
        if (hex.Length != 6) return (0, 0, 0);
        return (System.Convert.ToInt32(hex[..2], 16), System.Convert.ToInt32(hex.Substring(2, 2), 16), System.Convert.ToInt32(hex.Substring(4, 2), 16));
    }

    private static (int, int, int) WithLum(int r, int g, int b, Func<double, double> change)
    {
        RgbToHsl(r, g, b, out var h, out var s, out var l);
        l = Math.Clamp(change(l), 0, 1);
        return HslToRgb(h, s, l);
    }

    private static void RgbToHsl(int r, int g, int b, out double h, out double s, out double l)
    {
        var rd = r / 255.0;
        var gd = g / 255.0;
        var bd = b / 255.0;
        var max = Math.Max(rd, Math.Max(gd, bd));
        var min = Math.Min(rd, Math.Min(gd, bd));
        l = (max + min) / 2;
        if (Math.Abs(max - min) < 0.0001) { h = 0; s = 0; return; }
        var d = max - min;
        s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        if (max == rd) h = ((gd - bd) / d + (gd < bd ? 6 : 0)) / 6;
        else if (max == gd) h = ((bd - rd) / d + 2) / 6;
        else h = ((rd - gd) / d + 4) / 6;
    }

    private static (int, int, int) HslToRgb(double h, double s, double l)
    {
        if (s <= 0) { var v = (int)Math.Round(l * 255); return (v, v, v); }
        var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        var p = 2 * l - q;
        return (
            (int)Math.Round(Hue(p, q, h + 1.0 / 3) * 255),
            (int)Math.Round(Hue(p, q, h) * 255),
            (int)Math.Round(Hue(p, q, h - 1.0 / 3) * 255));
    }

    private static double Hue(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        if (t < 1.0 / 6) return p + (q - p) * 6 * t;
        if (t < 1.0 / 2) return q;
        if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
        return p;
    }

    /// <summary>填充：直接写死优先，其次形状样式引用（填充色 / 主题色）。</summary>
    private static string FillOf(Ctx ctx, XElement? props, XElement? style)
    {
        var solid = props?.Element(A + "solidFill");
        if (solid is not null)
        {
            var color = ResolveColor(ctx, solid.Elements().FirstOrDefault());
            return color is null ? "" : $"background:{color};";
        }
        if (props?.Element(A + "noFill") is not null) return "background:transparent;";
        var grad = props?.Element(A + "gradFill");
        if (grad is not null)
        {
            var color = ResolveColor(ctx, grad.Elements()
                .FirstOrDefault(e => e.Name == A + "gsLst")?
                .Elements(A + "gs").FirstOrDefault()?
                .Elements().FirstOrDefault(e => e.Name.LocalName.EndsWith("Clr")));
            if (color is not null) return $"background:{color};";
        }
        var fillRef = style?.Element(A + "fillRef");
        if (fillRef is not null && (Num(fillRef.Attribute("idx")) ?? 0) > 0)
        {
            var color = ResolveColor(ctx, fillRef.Elements().FirstOrDefault());
            if (color is not null) return $"background:{color};";
        }
        return "";
    }

    private static string LineOf(Ctx ctx, XElement? props, XElement? style)
    {
        var ln = props?.Element(A + "ln");
        if (ln is not null)
        {
            if (ln.Element(A + "noFill") is not null) return "border:0;";
            var w = Num(ln.Attribute("w")) ?? 12700;
            var color = ResolveColor(ctx, ln.Element(A + "solidFill")?.Elements().FirstOrDefault());
            if (color is not null && w > 0)
                return $"border:{Math.Max(0.5, w / EmuPerPx):0.##}px solid {color};";
        }
        var lnRef = style?.Element(A + "lnRef");
        if (lnRef is not null && (Num(lnRef.Attribute("idx")) ?? 0) > 0)
        {
            var color = ResolveColor(ctx, lnRef.Elements().FirstOrDefault());
            if (color is not null) return $"border:1px solid {color};";
        }
        return "";
    }

    private static string CellBorders(Ctx ctx, XElement? tcPr)
    {
        var sb = new StringBuilder();
        foreach (var (tag, side) in new[]
                 {
                     (A + "lnL", "left"), (A + "lnR", "right"),
                     (A + "lnT", "top"), (A + "lnB", "bottom"),
                 })
        {
            var ln = tcPr?.Element(tag);
            if (ln is null) continue;
            if (ln.Element(A + "noFill") is not null) { sb.Append($"border-{side}:0;"); continue; }
            var w = Num(ln.Attribute("w")) ?? 12700;
            var color = ResolveColor(ctx, ln.Element(A + "solidFill")?.Elements().FirstOrDefault());
            if (color is not null)
                sb.Append($"border-{side}:{Math.Max(0.5, w / EmuPerPx):0.##}px solid {color};");
        }
        return sb.ToString();
    }

    // ══════════════════ HTML 外壳（翻页 / 自适应 / 投影） ══════════════════

    private static string Wrap(string title, int width, int height, string slides)
    {
        var safeTitle = Esc(title);
        return $$"""
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>{{safeTitle}}</title>
<style>
  *{box-sizing:border-box}
  html,body{margin:0;height:100%;background:#0b0f17;overflow:hidden;
    font-family:"Microsoft YaHei UI","Microsoft YaHei","PingFang SC","Segoe UI",sans-serif;
    -webkit-user-select:none;user-select:none;color:#1f1f1f}
  #wrap{position:fixed;inset:0;display:flex;align-items:center;justify-content:center}
  body.has-dock #wrap{padding-bottom:84px}
  #deck{position:relative;width:{{width}}px;height:{{height}}px;transform-origin:center center;
    background:#fff;box-shadow:0 18px 60px rgba(0,0,0,.55)}
  .s{position:absolute;left:0;top:0;display:none;overflow:hidden}
  .s.on{display:block}
  .sh{position:absolute;box-sizing:border-box;overflow:hidden}
  .tb{display:flex;flex-direction:column;width:100%;height:100%;box-sizing:border-box;
    white-space:pre-wrap;overflow:hidden}
  .p{margin:0;white-space:pre-wrap}
  .bu{display:inline-block;margin-right:.35em}
  table.tt{border-collapse:collapse;table-layout:fixed;width:100%;height:100%}
  table.tt td{padding:4px 6px;vertical-align:middle;white-space:pre-wrap;overflow:hidden}
  #hud{position:fixed;right:14px;top:10px;padding:3px 9px;border-radius:999px;font-size:12px;
    background:rgba(10,16,28,.55);color:#dbe6f7;letter-spacing:.04em;pointer-events:none}
  #tip{position:fixed;left:50%;bottom:12px;transform:translateX(-50%);font-size:12px;color:#9fb0c8;
    pointer-events:none;opacity:.8}
  @media (max-height:520px){ #tip{display:none;} }
</style>
</head>
<body data-nova-fs>
<div id="wrap"><div id="deck">{{slides}}</div></div>
<div id="hud">1 / 1</div>
<div id="tip">← → 翻页</div>
<script>
(function () {
  var deck = document.getElementById('deck');
  var hud = document.getElementById('hud');
  var slides = [].slice.call(document.querySelectorAll('.s'));
  var i = 0;
  function hasDock() { return document.body.classList.contains('has-dock'); }
  function fit() {
    var pad = 48;
    var dock = hasDock() ? 84 : 0;
    var k = Math.min((window.innerWidth - pad) / {{width}}, (window.innerHeight - dock - 40) / {{height}});
    if (!(k > 0)) k = 1;
    deck.style.transform = 'scale(' + k.toFixed(4) + ')';
  }
  function show(n) {
    if (!slides.length) return;
    i = (n + slides.length) % slides.length;
    for (var j = 0; j < slides.length; j++) slides[j].classList.toggle('on', j === i);
    hud.textContent = (i + 1) + ' / ' + slides.length;
  }
  window.addEventListener('resize', fit);
  window.addEventListener('keydown', function (e) {
    var k = e.key;
    if (k === 'ArrowRight' || k === 'PageDown' || k === ' ' || k === 'Enter') { e.preventDefault(); show(i + 1); }
    else if (k === 'ArrowLeft' || k === 'PageUp' || k === 'Backspace') { e.preventDefault(); show(i - 1); }
    else if (k === 'Home') { e.preventDefault(); show(0); }
    else if (k === 'End') { e.preventDefault(); show(slides.length - 1); }
  });
  deck.addEventListener('click', function (e) {
    var r = deck.getBoundingClientRect();
    if (!r.width) return;
    if ((e.clientX - r.left) / r.width > 0.3) show(i + 1); else show(i - 1);
  });
  var sx = 0;
  deck.addEventListener('touchstart', function (e) { sx = e.touches[0].clientX; }, { passive: true });
  deck.addEventListener('touchend', function (e) {
    var dx = e.changedTouches[0].clientX - sx;
    if (Math.abs(dx) > 40) show(dx < 0 ? i + 1 : i - 1);
  }, { passive: true });
  fit();
  show(0);
  // 播放器会在页面加载后注入底部控制条：发现它就自动让出底部空间
  var tries = 0;
  var timer = setInterval(function () {
    tries++;
    if (document.getElementById('nova-dock')) {
      document.body.classList.add('has-dock');
      clearInterval(timer);
      fit();
    } else if (tries > 12) {
      clearInterval(timer);
    }
  }, 300);
})();
</script>
</body>
</html>
""";
    }

    // ══════════════════ 工具 ══════════════════

    private static (double X, double Y, double Cx, double Cy, double Rot, bool FlipH, bool FlipV)
        ReadXfrm(XElement xfrm)
    {
        var off = xfrm.Element(A + "off");
        var ext = xfrm.Element(A + "ext");
        return (
            Num(off?.Attribute("x")) ?? 0,
            Num(off?.Attribute("y")) ?? 0,
            Num(ext?.Attribute("cx")) ?? 0,
            Num(ext?.Attribute("cy")) ?? 0,
            (Num(xfrm.Attribute("rot")) ?? 0) / 60000.0,
            (xfrm.Attribute("flipH")?.Value ?? "0") is "1" or "true",
            (xfrm.Attribute("flipV")?.Value ?? "0") is "1" or "true");
    }

    private static string TransformOf(double rot, bool flipH, bool flipV)
    {
        var parts = new List<string>();
        if (Math.Abs(rot) > 0.01) parts.Add($"rotate({rot:0.##}deg)");
        if (flipH) parts.Add("scaleX(-1)");
        if (flipV) parts.Add("scaleY(-1)");
        return parts.Count == 0 ? "" : "transform:" + string.Join(" ", parts) + ";";
    }

    private static string Radius(string geom) => geom switch
    {
        "ellipse" => "border-radius:50%;",
        "roundRect" => "border-radius:12px;",
        _ => "",
    };

    private static double? Num(XAttribute? attr)
        => attr is not null
           && double.TryParse(attr.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v
            : null;

    private static string Px(double v) => v.ToString("0.##", CultureInfo.InvariantCulture) + "px";

    private static string Esc(string s) => s
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
