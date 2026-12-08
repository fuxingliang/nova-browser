using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace Nova.Browser;

/// <summary>
/// 把 .docx 正文转成可打印的 HTML 片段：标题 / 段落 / 自动编号列表 / 表格 / 图片 / 简单公式。
/// .docx 本质是 zip + XML，只用系统解压与 XML 解析，不依赖 Word，也不上传文件。
/// </summary>
internal static class DocxToHtml
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace WP = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace M = "http://schemas.openxmlformats.org/officeDocument/2006/math";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";

    /// <summary>Word / PDF 导入共用的正文样式（配合 TeachingDocHtml 的 A4 外壳）。</summary>
    public const string Css = """
        .doc p{margin:6px 0;white-space:pre-wrap}
        .doc h2{margin:22px 0 8px}
        .doc h3{margin:16px 0 6px}
        .doc .blank{margin:4px 0;height:.6em}
        .doc .doc-list{list-style:none;padding-left:1.2em}
        .doc .doc-list li{margin:4px 0;white-space:pre-wrap}
        .doc .li-mark{display:inline-block;min-width:1.5em;color:var(--muted)}
        .doc .doc-img{display:block;margin:8px 0}
        .doc .page-break{page-break-after:always;height:0}
        .doc .tab{display:inline-block;width:2em}
        .doc .math{font-family:"Cambria Math","Times New Roman",serif}
        .doc table.doc-table td{white-space:pre-wrap}
        """;

    public sealed class Result
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public string Title { get; init; } = "";
        public string BodyHtml { get; init; } = "";
        public List<string> Warnings { get; init; } = [];
    }

    public static Result Convert(string path)
    {
        try
        {
            // 用 FileShare.ReadWrite：教案正在 Word 里开着也能导入，不用先关掉
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            var doc = ReadXml(zip, "word/document.xml");
            var body = doc?.Root?.Element(W + "body");
            if (body is null) return Fail("这不是有效的 .docx（缺少 word/document.xml）");

            var ctx = new Ctx
            {
                Zip = zip,
                Rels = ReadRels(zip, "word/document.xml"),
                Numbering = ReadNumbering(zip),
                Headings = ReadHeadingStyles(zip),
            };
            var coreTitle = ReadXml(zip, "docProps/core.xml")?.Root?.Element(Dc + "title")?.Value?.Trim() ?? "";

            var sb = new StringBuilder("<div class=\"doc\">");
            RenderBlocks(ctx, body, sb);
            sb.Append("</div>");
            if (sb.Length <= 20) return Fail("文档里没有可转换的正文");

            var title = coreTitle.Length > 0 ? coreTitle
                : ctx.Title.Length > 0 ? ctx.Title
                : Path.GetFileNameWithoutExtension(path);
            return new Result { Ok = true, Title = title, BodyHtml = sb.ToString(), Warnings = ctx.Warnings };
        }
        catch (InvalidDataException)
        {
            return Fail("文件不是有效的 .docx（可能已损坏或被加密）");
        }
        catch (Exception ex)
        {
            return Fail("转换失败：" + ex.GetBaseException().Message);
        }
    }

    private static Result Fail(string error) => new() { Ok = false, Error = error };

    // ══════════════════ 上下文 ══════════════════

    private sealed class NumLvl
    {
        public string Fmt { get; init; } = "bullet";
        public int Start { get; init; } = 1;
    }

    private sealed class Ctx
    {
        public ZipArchive Zip = null!;
        public Dictionary<string, string> Rels = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<int, NumLvl>> Numbering = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Headings = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> Counters = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Warnings = [];
        public string Title = "";

        public byte[]? Bytes(string part)
        {
            var entry = Zip.GetEntry(part);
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
            if (Warnings.Count >= 10 || Warnings.Contains(text)) return;
            Warnings.Add(text);
        }
    }

    private static XDocument? ReadXml(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        if (entry is null) return null;
        try
        {
            using var stream = entry.Open();
            return XDocument.Load(stream);
        }
        catch { return null; }
    }

    private static Dictionary<string, string> ReadRels(ZipArchive zip, string part)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dir = part.Contains('/') ? part[..part.LastIndexOf('/')] : "";
        var file = part[(part.LastIndexOf('/') + 1)..];
        var doc = ReadXml(zip, $"{dir}/_rels/{file}.rels");
        if (doc?.Root is null) return map;
        foreach (var r in doc.Root.Elements(Rel + "Relationship"))
        {
            var id = r.Attribute("Id")?.Value;
            var target = r.Attribute("Target")?.Value;
            if (id is null || target is null || target.Contains("://", StringComparison.Ordinal)) continue;
            var raw = dir.Length > 0 ? $"{dir}/{target}" : target;
            var stack = new List<string>();
            foreach (var seg in raw.Split('/'))
            {
                if (seg.Length == 0 || seg == ".") continue;
                if (seg == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
                else stack.Add(seg);
            }
            map[id] = string.Join("/", stack);
        }
        return map;
    }

    /// <summary>numId → (层级 → 编号格式 / 起始值)。自动编号靠它决定是圆点还是 1. 2. 3.</summary>
    private static Dictionary<string, Dictionary<int, NumLvl>> ReadNumbering(ZipArchive zip)
    {
        var result = new Dictionary<string, Dictionary<int, NumLvl>>(StringComparer.OrdinalIgnoreCase);
        var doc = ReadXml(zip, "word/numbering.xml");
        if (doc?.Root is null) return result;

        var abstracts = new Dictionary<string, Dictionary<int, NumLvl>>(StringComparer.OrdinalIgnoreCase);
        foreach (var abs in doc.Root.Elements(W + "abstractNum"))
        {
            var id = abs.Attribute(W + "abstractNumId")?.Value;
            if (id is null) continue;
            var lvls = new Dictionary<int, NumLvl>();
            foreach (var lvl in abs.Elements(W + "lvl"))
            {
                var ilvl = int.TryParse(lvl.Attribute(W + "ilvl")?.Value, out var i) ? i : 0;
                var fmt = lvl.Element(W + "numFmt")?.Attribute(W + "val")?.Value ?? "bullet";
                var start = int.TryParse(lvl.Element(W + "start")?.Attribute(W + "val")?.Value, out var s) ? s : 1;
                lvls[ilvl] = new NumLvl { Fmt = fmt, Start = start };
            }
            abstracts[id] = lvls;
        }

        foreach (var num in doc.Root.Elements(W + "num"))
        {
            var numId = num.Attribute(W + "numId")?.Value;
            var absId = num.Element(W + "abstractNumId")?.Attribute(W + "val")?.Value;
            if (numId is null || absId is null) continue;
            result[numId] = abstracts.TryGetValue(absId, out var lvls) ? lvls : [];
        }
        return result;
    }

    private static Dictionary<string, int> ReadHeadingStyles(ZipArchive zip)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var doc = ReadXml(zip, "word/styles.xml");
        if (doc?.Root is null) return map;
        foreach (var style in doc.Root.Elements(W + "style"))
        {
            if ((style.Attribute(W + "type")?.Value ?? "") != "paragraph") continue;
            var id = style.Attribute(W + "styleId")?.Value ?? "";
            var name = style.Element(W + "name")?.Attribute(W + "val")?.Value ?? "";
            var level = HeadingLevel(id, name);
            if (level > 0) map[id] = level;
        }
        return map;
    }

    private static int HeadingLevel(string styleId, string name)
    {
        var text = (styleId + " " + name).ToLowerInvariant();
        for (var i = 1; i <= 9; i++)
        {
            if (text.Contains("heading " + i) || text.Contains("heading" + i)
                || text.Contains("标题 " + i) || text.Contains("标题" + i))
                return i;
        }
        return 0;
    }

    // ══════════════════ 块级：段落 / 列表 / 表格 ══════════════════

    private static void RenderBlocks(Ctx ctx, XElement container, StringBuilder sb)
    {
        var inList = false;
        foreach (var el in container.Elements())
        {
            if (el.Name == W + "p")
            {
                if (ListInfo(el, ctx) is { } info && RenderListItem(ctx, el, info) is { Length: > 0 } item)
                {
                    if (!inList) { sb.Append("<ul class=\"doc-list\">"); inList = true; }
                    sb.Append(item);
                }
                else
                {
                    if (inList) { sb.Append("</ul>"); inList = false; }
                    sb.Append(RenderParagraph(ctx, el));
                }
            }
            else if (el.Name == W + "tbl")
            {
                if (inList) { sb.Append("</ul>"); inList = false; }
                sb.Append(RenderTable(ctx, el));
            }
            else if (el.Name == W + "sdt")
            {
                var content = el.Element(W + "sdtContent");
                if (content is not null) RenderBlocks(ctx, content, sb);
            }
        }
        if (inList) sb.Append("</ul>");
    }

    private static string RenderParagraph(Ctx ctx, XElement p)
    {
        var pPr = p.Element(W + "pPr");
        var styleId = pPr?.Element(W + "pStyle")?.Attribute(W + "val")?.Value ?? "";
        var heading = ctx.Headings.TryGetValue(styleId, out var level) ? level : 0;
        if (heading == 0 && int.TryParse(pPr?.Element(W + "outlineLvl")?.Attribute(W + "val")?.Value,
                out var outline))
            heading = outline + 1;

        var content = RenderInline(ctx, p);
        var plain = PlainText(p).Trim();
        if (ctx.Title.Length == 0 && plain.Length > 0)
            ctx.Title = plain.Length > 60 ? plain[..60] : plain;

        if (heading > 0)
        {
            var tag = heading == 1 ? "h2" : "h3";
            return content.Length == 0 ? "" : $"<{tag}><span>{content}</span></{tag}>";
        }
        if (content.Length == 0) return "<p class=\"blank\">&nbsp;</p>";

        var style = new StringBuilder();
        style.Append((pPr?.Element(W + "jc")?.Attribute(W + "val")?.Value) switch
        {
            "center" => "text-align:center;",
            "right" or "end" => "text-align:right;",
            "both" or "distribute" => "text-align:justify;",
            _ => "",
        });
        var ind = pPr?.Element(W + "ind");
        if (int.TryParse(ind?.Attribute(W + "left")?.Value, out var left) && left > 0)
            style.Append($"margin-left:{left / 15.0:0}px;");
        var spacing = pPr?.Element(W + "spacing");
        if (int.TryParse(spacing?.Attribute(W + "before")?.Value, out var before) && before > 0)
            style.Append($"margin-top:{before / 15.0:0}px;");
        if (int.TryParse(spacing?.Attribute(W + "after")?.Value, out var after) && after > 0)
            style.Append($"margin-bottom:{after / 15.0:0}px;");
        return $"<p style=\"{style}\">{content}</p>";
    }

    /// <summary>段落是否属于自动编号列表：numId=0 表示「取消编号」，找不到定义的按普通段落处理。</summary>
    private static (string NumId, int Level)? ListInfo(XElement p, Ctx ctx)
    {
        var numPr = p.Element(W + "pPr")?.Element(W + "numPr");
        if (numPr is null) return null;
        var numId = numPr.Element(W + "numId")?.Attribute(W + "val")?.Value ?? "";
        if (numId.Length == 0 || numId == "0") return null;
        if (!ctx.Numbering.ContainsKey(numId)) return null;
        var level = int.TryParse(numPr.Element(W + "ilvl")?.Attribute(W + "val")?.Value, out var l) ? l : 0;
        return (numId, level);
    }

    private static string RenderListItem(Ctx ctx, XElement p, (string NumId, int Level) info)
    {
        var mark = ListMark(ctx, info.NumId, info.Level);
        var content = RenderInline(ctx, p);
        if (content.Length == 0) return "";
        var indent = info.Level > 0 ? $"margin-left:{info.Level * 1.4:0.#}em;" : "";
        return $"<li style=\"{indent}\"><span class=\"li-mark\">{Esc(mark)}</span>{content}</li>";
    }

    /// <summary>自动编号：数字格式自己计数（1. 2. 3.），圆点格式用 •。</summary>
    private static string ListMark(Ctx ctx, string numId, int ilvl)
    {
        var fmt = "bullet";
        var start = 1;
        if (ctx.Numbering.TryGetValue(numId, out var lvls) && lvls.TryGetValue(ilvl, out var lvl))
        {
            fmt = lvl.Fmt;
            start = lvl.Start;
        }
        if (fmt is "bullet" or "none") return fmt == "none" ? "" : "•";

        var key = $"{numId}:{ilvl}";
        ctx.Counters.TryGetValue(key, out var next);
        if (next <= 0) next = start;
        ctx.Counters[key] = next + 1;
        // 上层加一，下层重新从起始值开始
        if (ctx.Numbering.TryGetValue(numId, out var all))
        {
            foreach (var deeper in all.Keys.Where(k => k > ilvl).ToList())
                ctx.Counters.Remove($"{numId}:{deeper}");
        }
        return fmt switch
        {
            "chineseCounting" or "chineseCountingThousand" => $"{Cjk(next)}、",
            "decimalEnclosedParen" => $"{next})",
            _ => $"{next}.",
        };
    }

    /// <summary>1 → 一、12 → 十二（chineseCounting 编号格式）。</summary>
    private static string Cjk(int n)
    {
        const string d = "一二三四五六七八九";
        return n switch
        {
            < 1 => n.ToString(),
            < 11 => n == 10 ? "十" : d[n - 1].ToString(),
            < 20 => "十" + d[n - 11],
            < 100 => d[n / 10 - 1] + "十" + (n % 10 == 0 ? "" : d[n % 10 - 1].ToString()),
            _ => n.ToString(),
        };
    }

    private static string RenderTable(Ctx ctx, XElement tbl)
    {
        var sb = new StringBuilder("<table class=\"doc-table\">");
        foreach (var tr in tbl.Elements(W + "tr"))
        {
            sb.Append("<tr>");
            foreach (var tc in tr.Elements(W + "tc"))
            {
                var tcPr = tc.Element(W + "tcPr");
                var span = tcPr?.Element(W + "gridSpan")?.Attribute(W + "val")?.Value;
                var fill = tcPr?.Element(W + "shd")?.Attribute(W + "fill")?.Value;
                var style = fill is { Length: 6 } && !fill.Equals("auto", StringComparison.OrdinalIgnoreCase)
                    ? $" style=\"background:#{fill}\""
                    : "";
                sb.Append("<td");
                if (span is not null) sb.Append($" colspan=\"{span}\"");
                sb.Append(style).Append('>');
                RenderBlocks(ctx, tc, sb);
                sb.Append("</td>");
            }
            sb.Append("</tr>");
        }
        sb.Append("</table>");
        return sb.ToString();
    }

    // ══════════════════ 行内：文字 / 图片 / 公式 ══════════════════

    private static string RenderInline(Ctx ctx, XElement container)
    {
        var sb = new StringBuilder();
        foreach (var child in container.Elements())
        {
            if (child.Name == W + "r") sb.Append(RenderRun(ctx, child));
            else if (child.Name == W + "hyperlink" || child.Name == W + "ins" || child.Name == W + "smartTag"
                     || child.Name == W + "sdt" || child.Name == W + "sdtContent" || child.Name == W + "fldSimple")
                sb.Append(RenderInline(ctx, child));
            else if (child.Name == M + "oMath" || child.Name == M + "oMathPara")
                sb.Append($"<span class=\"math\">{RenderMath(child)}</span>");
        }
        return sb.ToString();
    }

    private static string RenderRun(Ctx ctx, XElement run)
    {
        var rPr = run.Element(W + "rPr");
        var sb = new StringBuilder();
        foreach (var child in run.Elements())
        {
            if (child.Name == W + "t") sb.Append(Esc(child.Value));
            else if (child.Name == W + "tab") sb.Append("<span class=\"tab\"></span>");
            else if (child.Name == W + "br")
                sb.Append(child.Attribute(W + "type")?.Value == "page"
                    ? "<div class=\"page-break\"></div>"
                    : "<br>");
            else if (child.Name == W + "cr") sb.Append("<br>");
            else if (child.Name == W + "sym") sb.Append(Esc(SymChar(child)));
            else if (child.Name == W + "drawing" || child.Name == W + "pict") sb.Append(RenderDrawing(ctx, child));
            else if (child.Name == W + "object") ctx.Warn("有嵌入对象（老公式编辑器 / OLE），已跳过，可截图补上");
            else if (child.Name == M + "oMath") sb.Append($"<span class=\"math\">{RenderMath(child)}</span>");
        }
        return sb.Length == 0 ? "" : WrapRunStyle(rPr, sb.ToString());
    }

    private static string WrapRunStyle(XElement? rPr, string inner)
    {
        if (rPr is null) return inner;
        var css = new StringBuilder();
        if (On(rPr, W + "b")) css.Append("font-weight:700;");
        if (On(rPr, W + "i")) css.Append("font-style:italic;");
        if (On(rPr, W + "u")) css.Append("text-decoration:underline;");
        if (On(rPr, W + "strike")) css.Append("text-decoration:line-through;");
        var color = rPr.Element(W + "color")?.Attribute(W + "val")?.Value;
        if (color is { Length: 6 } && !color.Equals("auto", StringComparison.OrdinalIgnoreCase))
            css.Append($"color:#{color};");
        if (int.TryParse(rPr.Element(W + "sz")?.Attribute(W + "val")?.Value, out var half) && half > 0)
            css.Append($"font-size:{half * 2 / 3.0:0.##}px;");
        var highlight = rPr.Element(W + "highlight")?.Attribute(W + "val")?.Value;
        if (highlight is not null && highlight != "none") css.Append($"background:{Highlight(highlight)};");
        var fonts = rPr.Element(W + "rFonts");
        var font = fonts?.Attribute(W + "eastAsia")?.Value ?? fonts?.Attribute(W + "ascii")?.Value;
        if (!string.IsNullOrWhiteSpace(font))
            css.Append($"font-family:'{font.Replace("'", "").Trim()}',inherit;");
        var vert = rPr.Element(W + "vertAlign")?.Attribute(W + "val")?.Value;
        if (vert == "superscript") return $"<sup>{inner}</sup>";
        if (vert == "subscript") return $"<sub>{inner}</sub>";
        return css.Length == 0 ? inner : $"<span style=\"{css}\">{inner}</span>";
    }

    private static string RenderDrawing(Ctx ctx, XElement drawing)
    {
        var embed = drawing.Descendants(A + "blip").FirstOrDefault()?.Attribute(R + "embed")?.Value;
        if (embed is null || !ctx.Rels.TryGetValue(embed, out var part)) return "";
        var raw = ctx.Bytes(part);
        if (raw is null) return "";
        var image = OfficeMedia.Prepare(raw);
        if (image is null)
        {
            ctx.Warn("有图片格式无法识别，已跳过");
            return "";
        }
        var extent = drawing.Descendants(WP + "extent").FirstOrDefault();
        var widthPx = 0.0;
        if (double.TryParse(extent?.Attribute("cx")?.Value, out var cx) && cx > 0)
            widthPx = Math.Min(680, cx / 9525.0);
        var style = widthPx > 0
            ? $"width:{widthPx:0}px;max-width:100%;height:auto"
            : "max-width:100%;height:auto";
        return $"<img class=\"doc-img\" alt=\"\" src=\"{OfficeMedia.DataUri(image.Value)}\" style=\"{style}\">";
    }

    /// <summary>Word 公式（OMML）只保留可读文本：上下标、分式按常见写法还原。</summary>
    private static string RenderMath(XElement node)
    {
        return node.Name.LocalName switch
        {
            "t" => Esc(node.Value),
            "sSup" => MathChild(node, "e") + "<sup>" + MathChild(node, "sup") + "</sup>",
            "sSub" => MathChild(node, "e") + "<sub>" + MathChild(node, "sub") + "</sub>",
            "sSubSup" => MathChild(node, "e") + "<sub>" + MathChild(node, "sub") + "</sub><sup>"
                         + MathChild(node, "sup") + "</sup>",
            "f" => MathChild(node, "num") + "⁄" + MathChild(node, "den"),
            _ => MathChildren(node),
        };
    }

    private static string MathChild(XElement node, string localName)
    {
        var child = node.Elements().FirstOrDefault(e => e.Name.LocalName == localName);
        return child is null ? "" : MathChildren(child);
    }

    private static string MathChildren(XElement node)
        => string.Concat(node.Elements().Select(RenderMath));

    private static string SymChar(XElement sym)
    {
        var hex = sym.Attribute(W + "char")?.Value ?? "";
        return int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var code)
            ? char.ConvertFromUtf32(code)
            : "";
    }

    private static bool On(XElement rPr, XName name)
    {
        var el = rPr.Element(name);
        if (el is null) return false;
        var value = el.Attribute(W + "val")?.Value;
        return value is null or "1" or "true" or "on";
    }

    private static string Highlight(string val) => val switch
    {
        "yellow" => "#fff59d",
        "green" => "#c8e6c9",
        "cyan" => "#b2ebf2",
        "magenta" => "#f8bbd0",
        "blue" => "#bbdefb",
        "red" => "#ffcdd2",
        _ => "#f5f5f5",
    };

    private static string PlainText(XElement p)
        => string.Concat(p.Descendants(W + "t").Select(t => t.Value));

    private static string Esc(string s)
        => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
