using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace Nova.Browser;

/// <summary>
/// 把 .docx 正文读成纯文本：按段落换行，含表格单元格内文字，并把 Word 公式（OMML）还原成可读算式。
/// .docx 本质是 zip，正文在 word/document.xml；只用系统自带的解压 + XML 解析，无第三方库、无许可证问题。
/// 与 WPF 界面解耦，便于回归测试直接编译引用。
/// </summary>
public static class DocxReader
{
    /// <summary>没实现的公式元素占位标记（导入时会提示，便于老师发现并手工补一句）。</summary>
    public const string MathUnknown = "〖?公式〗";

    /// <summary>老式公式编辑器 / MathType 的 OLE 嵌入对象：公式内容读不到，只留占位。</summary>
    public const string ObjectUnknown = "〖?公式对象〗";

    /// <summary>图片/图形（电路图、结构式、几何图等）：正文里读不到内容，只留占位。</summary>
    public const string ImageUnknown = "〖?图〗";

    /// <summary>文本里是否含任何「没能读出来」的占位标记（统一以 〖? 开头）。</summary>
    public static bool HasUnread(string? s) => s is not null && s.Contains("〖?", StringComparison.Ordinal);

    /// <summary>文档里抽出来的一张图（已是能直接发给多模态模型的 PNG/JPEG）。</summary>
    public sealed record DocxImage(string Mime, byte[] Data)
    {
        /// <summary>按文件头判断类型；WMF/EMF 这类矢量图（老版公式）渲染成 PNG。认不出来返回 null。</summary>
        internal static DocxImage? TryFrom(byte[] raw)
        {
            if (raw.Length < 8) return null;
            if (raw[0] == 0x89 && raw[1] == 0x50) return new("image/png", raw);
            if (raw[0] == 0xFF && raw[1] == 0xD8) return new("image/jpeg", raw);
            if (raw[0] == 0x47 && raw[1] == 0x49) return new("image/gif", raw);
            var png = RasterizeVector(raw);
            return png is null ? null : new("image/png", png);
        }

        /// <summary>WMF/EMF → PNG：矢量图原始尺寸很小（公式往往十几像素高），放大 4 倍白底重绘，便于模型看清。</summary>
        private static byte[]? RasterizeVector(byte[] raw)
        {
            try
            {
                using var ms = new MemoryStream(raw);
                using var mf = new System.Drawing.Imaging.Metafile(ms);
                const int scale = 4;
                var w = Math.Max(1, mf.Width);
                var h = Math.Max(1, mf.Height);
                if (w * scale <= 4000 && h * scale <= 4000) { w *= scale; h *= scale; }
                using var bmp = new System.Drawing.Bitmap(w, h);
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.Clear(System.Drawing.Color.White);
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(mf, new System.Drawing.Rectangle(0, 0, w, h));
                }
                using var outMs = new MemoryStream();
                bmp.Save(outMs, System.Drawing.Imaging.ImageFormat.Png);
                return outMs.ToArray();
            }
            catch (Exception)
            {
                return null;   // 不是能渲染的矢量图（或系统不支持），交由调用方退回静态占位
            }
        }
    }

    /// <summary>某张内嵌图在正文里的占位标记（编号对应 <see cref="Read"/> 返回的字典键）。</summary>
    public static string ImageMarker(int index) => $"〖?图{index}〗";

    private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly System.Text.RegularExpressions.Regex ImageMarkerRe =
        new(@"〖\?图(\d+)〗", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>取出文本里引用的图片编号（供导入时按编号替换）。</summary>
    public static IEnumerable<int> ReferencedImageIndexes(string? text)
    {
        if (text is null) yield break;
        foreach (System.Text.RegularExpressions.Match m in ImageMarkerRe.Matches(text))
            yield return int.Parse(m.Groups[1].Value);
    }

    /// <summary>把文本里的某个图片占位替换成识别出来的内容。</summary>
    public static string ReplaceImageMarker(string text, int index, string replacement) =>
        text.Replace(ImageMarker(index), replacement, StringComparison.Ordinal);

    /// <summary>读取 .docx 正文（按段落换行；Word 公式已还原为文本）。</summary>
    public static string ReadText(string path) => Read(path).Text;

    /// <summary>
    /// 读取 .docx 正文 + 内嵌图片。图片在正文中的位置以 <see cref="ImageMarker"/> 标出（编号即返回字典的键）。
    /// 老版公式（WPS 公式编辑器 3.0 / MathType）就是「OLE 对象 + WMF 图」，正文读不到，但图能抽出来。
    /// </summary>
    public static (string Text, IReadOnlyDictionary<int, DocxImage> Images) Read(string path)
    {
        // 用 FileShare.ReadWrite 打开：老师常开着 Word/WPS，不能因为文件被占用就读不了。
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        var entry = zip.GetEntry("word/document.xml")
            ?? throw new InvalidDataException("不是有效的 .docx 文件（缺少 word/document.xml）。");

        var imageRels = ReadImageRels(zip);
        var collector = new ImageCollector(rid =>
        {
            if (!imageRels.TryGetValue(rid, out var target)) return null;
            var imgEntry = zip.GetEntry("word/" + target);
            if (imgEntry is null) return null;
            using var s = imgEntry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return DocxImage.TryFrom(ms.ToArray());
        });

        using var stream = entry.Open();
        var text = ReadDocument(XDocument.Load(stream), collector);
        return (text, collector.Picked);
    }

    /// <summary>关系表里「图片」类关系的 rId → 包内路径（例如 rId5 → media/image1.wmf）。</summary>
    private static Dictionary<string, string> ReadImageRels(ZipArchive zip)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var entry = zip.GetEntry("word/_rels/document.xml.rels");
        if (entry is null) return map;
        using var s = entry.Open();
        var root = XDocument.Load(s).Root;
        if (root is null) return map;
        foreach (var r in root.Elements())
        {
            if (!((string?)r.Attribute("Type") ?? "").EndsWith("/image", StringComparison.Ordinal)) continue;
            var id = (string?)r.Attribute("Id");
            var target = (string?)r.Attribute("Target");
            if (id is not null && target is not null) map[id] = target.Replace('\\', '/');
        }
        return map;
    }

    /// <summary>收集正文里引用到的内嵌图，并给每张分配一个编号占位。</summary>
    private sealed class ImageCollector(Func<string, DocxImage?> resolve)
    {
        public readonly Dictionary<int, DocxImage> Picked = new();
        private int _next = 1;

        /// <summary>把 rId 指向的图收进来并返回占位标记；取不到就返回 null，调用方退回静态占位。</summary>
        public string? Take(string? rid)
        {
            if (rid is null) return null;
            var img = resolve(rid);
            if (img is null) return null;
            var n = _next++;
            Picked[n] = img;
            return ImageMarker(n);
        }
    }

    /// <summary>找出一段 XML 里引用的图片 rId（v:imagedata 的 r:id、a:blip 的 r:embed）。</summary>
    private static string? FindImageRid(XElement e) =>
        e.DescendantsAndSelf()
            .SelectMany(d => d.Attributes())
            .Where(a => a.Name.NamespaceName == RelNs && a.Name.LocalName is "id" or "embed")
            .Select(a => a.Value)
            .FirstOrDefault();

    /// <summary>从已加载的 document.xml 提取正文（便于测试直接喂内存 XML）。</summary>
    internal static string ReadDocument(XDocument doc) => ReadDocument(doc, null);

    private static string ReadDocument(XDocument doc, ImageCollector? images)
    {
        var sb = new StringBuilder();
        // 从 body 逐块遍历：段落一行，表格按「行」输出、单元格用 ｜ 分隔。
        // 旧实现用 Descendants() 只取段落，表格会变成一列没有边界的文字，参考答案里的
        // 「题号｜答案｜分值」表格因此整块错位（大模型/规则解析都读不出行列关系）。
        var body = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "body") ?? doc.Root;
        if (body is null) return "";
        WalkBlocks(body, sb, images);
        return sb.ToString();
    }

    /// <summary>按文档块顺序输出：段落 → 一行；表格 → 每行一行、单元格用 ｜ 分隔；其余容器递归。</summary>
    private static void WalkBlocks(XElement node, StringBuilder sb, ImageCollector? images)
    {
        foreach (var child in node.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "p":
                    AppendInlines(child, sb, images);
                    sb.Append('\n');
                    break;
                case "tbl":
                    AppendTable(child, sb, images);
                    break;
                case "tr":
                case "tc":
                    break;   // 表格内部由 AppendTable 处理
                default:
                    WalkBlocks(child, sb, images);   // sdt / customXml 等容器
                    break;
            }
        }
    }

    /// <summary>表格按行输出，单元格之间用「｜」分隔，保留行列关系供解析器识别。</summary>
    private static void AppendTable(XElement tbl, StringBuilder sb, ImageCollector? images)
    {
        foreach (var tr in tbl.Elements().Where(e => e.Name.LocalName == "tr"))
        {
            var cells = new List<string>();
            foreach (var tc in tr.Elements().Where(e => e.Name.LocalName == "tc"))
            {
                var cell = new StringBuilder();
                WalkBlocks(tc, cell, images);
                var one = cell.ToString().Replace("\r", "").Replace('\n', ' ').Trim();
                cells.Add(one);
            }
            if (cells.Any(c => c.Length > 0))
                sb.Append(string.Join(" ｜ ", cells)).Append('\n');
        }
    }

    /// <summary>这些命名空间下的元素只承载图形/OLE 属性，没有正文文字（如 o:LockedField、v:fill），一律跳过。</summary>
    private static readonly HashSet<string> SkipNamespaces = new(StringComparer.Ordinal)
    {
        "urn:schemas-microsoft-com:vml",                                  // VML 图形
        "urn:schemas-microsoft-com:office:office",                        // OLE 对象属性
        "urn:schemas-microsoft-com:office:word",                          // w10 扩展
        "http://schemas.openxmlformats.org/drawingml/2006/main",          // DrawingML
        "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing",
    };

    /// <summary>按文档顺序拼接一个段落的文本；公式（OMML）交给 <see cref="RenderMath"/> 还原成可读算式。</summary>
    private static void AppendInlines(XElement node, StringBuilder sb, ImageCollector? images)
    {
        foreach (var child in node.Nodes())
        {
            if (child is XText txt) { sb.Append(txt.Value); continue; }
            if (child is not XElement e) continue;
            if (SkipNamespaces.Contains(e.Name.NamespaceName)) continue;
            switch (e.Name.LocalName)
            {
                case "oMath":
                case "oMathPara":
                    sb.Append(RenderMath(e));           // Word 公式：分式/根号/上下标等
                    break;
                case "t":
                    sb.Append(e.Value);                 // 普通文字（w:t）
                    break;
                case "tab":
                case "br":
                    sb.Append(' ');
                    break;
                case "object":                          // 老式公式编辑器 / MathType 的 OLE 对象：正文读不到，能抽到内嵌图就抽
                    sb.Append(images?.Take(FindImageRid(e)) ?? ObjectUnknown);
                    AppendInlines(e, sb, images);
                    break;
                case "drawing":
                case "pict":                            // 图片/图形（文本框里的文字仍继续下探保留）
                    sb.Append(images?.Take(FindImageRid(e)) ?? ImageUnknown);
                    AppendInlines(e, sb, images);
                    break;
                case "AlternateContent":                // 同一内容的两种表示（Choice 新版 / Fallback 兼容），只取前者避免重复
                    var firstChoice = e.Elements().FirstOrDefault();
                    if (firstChoice is not null) AppendInlines(firstChoice, sb, images);
                    break;
                case "pPr": case "rPr":                 // 段落/文字属性，跳过
                    break;
                default:
                    AppendInlines(e, sb, images);       // w:r / w:hyperlink / w:tbl 等继续下探
                    break;
            }
        }
    }

    /// <summary>
    /// 把一段 Word 公式（OMML）还原成可读文本（纯文本，不丢语义符号）：
    /// 分式 a/b、上/下标 a^b / a_b、根号 √(x)、括号 (x)、求和积分 ∑_{..}^{..}、方程组、矩阵等。
    /// 按本地名匹配，不依赖命名空间；<b>遇到没实现的元素输出 <see cref="MathUnknown"/> 占位，绝不静默丢内容</b>。
    /// </summary>
    internal static string RenderMath(XElement? node)
    {
        if (node is null) return "";
        var sb = new StringBuilder();
        foreach (var child in node.Elements())
        {
            var ln = child.Name.LocalName;
            if (ln.EndsWith("Pr", StringComparison.Ordinal)) continue;   // 各类属性元素（fPr/dPr/naryPr…），跳过
            switch (ln)
            {
                case "r":                                                    // 数学 run：取其中的 m:t
                    sb.Append(string.Concat(child.Descendants()
                        .Where(d => d.Name.LocalName == "t").Select(d => d.Value)));
                    break;
                case "t":
                    sb.Append(child.Value);
                    break;

                case "f":                                                    // 分式 a/b；组合数（nobar）写成 C(n,k)
                {
                    var num = RenderMath(Part(child, "num"));
                    var den = RenderMath(Part(child, "den"));
                    if (string.Equals(Val(Part(Part(child, "fPr"), "type")), "nobar", StringComparison.OrdinalIgnoreCase))
                        sb.Append("C(").Append(num).Append(',').Append(den).Append(')');
                    else
                        sb.Append(WrapMath(num)).Append('/').Append(WrapMath(den));
                    break;
                }
                case "sSup":                                                 // 上标：e^sup（导数撇号直接跟随：f′ 而非 f^′）
                {
                    var sup = RenderMath(Part(child, "sup"));
                    sb.Append(WrapMath(RenderMath(Part(child, "e"))));
                    sb.Append(IsPrime(sup) ? sup : "^" + Brace(sup));
                    break;
                }
                case "sSub":                                                 // 下标：e_sub
                    sb.Append(WrapMath(RenderMath(Part(child, "e"))))
                      .Append('_').Append(Brace(RenderMath(Part(child, "sub"))));
                    break;
                case "sSubSup":                                              // 上下标：e_sub^sup
                    sb.Append(WrapMath(RenderMath(Part(child, "e"))))
                      .Append('_').Append(Brace(RenderMath(Part(child, "sub"))))
                      .Append('^').Append(Brace(RenderMath(Part(child, "sup"))));
                    break;
                case "sPre":                                                 // 前置上下标（同位素 ¹⁴₆C）：_sub^sup e
                    sb.Append('_').Append(Brace(RenderMath(Part(child, "sub"))))
                      .Append('^').Append(Brace(RenderMath(Part(child, "sup"))))
                      .Append(RenderMath(Part(child, "e")));
                    break;

                case "rad":                                                  // 根号：√(x)／√[3](x)
                {
                    var deg = RenderMath(Part(child, "deg"));
                    sb.Append(deg.Length == 0 ? "√" : $"√[{deg}]")
                      .Append('(').Append(RenderMath(Part(child, "e"))).Append(')');
                    break;
                }
                case "d":                                                    // 括号对：begChr + 内容 + endChr
                {
                    var beg = Val(Part(child, "begChr")) ?? "(";
                    var end = Val(Part(child, "endChr")) ?? ")";
                    sb.Append(beg);
                    foreach (var e in child.Elements().Where(c => c.Name.LocalName == "e"))
                        sb.Append(RenderMath(e));
                    sb.Append(end);
                    break;
                }
                case "nary":                                                 // 求和/积分等 n 元算子：∑_{..}^{..} e
                {
                    var chr = Val(Part(Part(child, "naryPr"), "chr"));
                    if (string.IsNullOrEmpty(chr)) chr = "∫";
                    sb.Append(chr);
                    var sub = RenderMath(Part(child, "sub"));
                    var sup = RenderMath(Part(child, "sup"));
                    if (sub.Length > 0) sb.Append('_').Append(Brace(sub));
                    if (sup.Length > 0) sb.Append('^').Append(Brace(sup));
                    sb.Append(' ').Append(RenderMath(Part(child, "e")));
                    break;
                }
                case "func":                                                 // 函数名：sin x
                    sb.Append(RenderMath(Part(child, "fName"))).Append(' ')
                      .Append(RenderMath(Part(child, "e")));
                    break;
                case "limLow":                                               // 下限（lim_{x→0}）
                    sb.Append(RenderMath(Part(child, "e")))
                      .Append('_').Append(Brace(RenderMath(Part(child, "lim"))));
                    break;
                case "limUpp":                                               // 上限
                    sb.Append(RenderMath(Part(child, "e")))
                      .Append('^').Append(Brace(RenderMath(Part(child, "lim"))));
                    break;
                case "acc":                                                  // 重音/矢量箭头：e + 组合音标
                {
                    sb.Append(RenderMath(Part(child, "e")));
                    var chr = Val(Part(Part(child, "accPr"), "chr"));
                    if (!string.IsNullOrEmpty(chr)) sb.Append(chr);
                    break;
                }
                case "bar":                                                  // 上/下划线：e + 组合线
                {
                    sb.Append(RenderMath(Part(child, "e")));
                    var pos = Val(Part(Part(child, "barPr"), "pos")) ?? "top";
                    sb.Append(pos == "bot" ? '\u0332' : '\u0305');
                    break;
                }
                case "groupChr":                                             // 上/下括号（⏞/⏟）
                {
                    var chr = Val(Part(Part(child, "groupChrPr"), "chr")) ?? "";
                    var pos = Val(Part(Part(child, "groupChrPr"), "pos")) ?? "bot";
                    if (pos == "top") sb.Append(chr).Append(RenderMath(Part(child, "e")));
                    else sb.Append(RenderMath(Part(child, "e"))).Append(chr);
                    break;
                }
                case "m":                                                    // 矩阵：[a b ; c d]
                {
                    var rows = child.Elements().Where(c => c.Name.LocalName == "mr")
                        .Select(r => string.Join(" ", r.Elements()
                            .Where(c => c.Name.LocalName == "e").Select(RenderMath)));
                    sb.Append('[').Append(string.Join(" ; ", rows)).Append(']');
                    break;
                }
                case "eqArr":                                                // 方程组/多行对齐：各行用「 ; 」分隔
                    sb.Append(string.Join(" ; ", child.Elements()
                        .Where(c => c.Name.LocalName == "e").Select(RenderMath)));
                    break;

                // 纯容器：继续下探（内容原样保留）
                case "e": case "num": case "den": case "sub": case "sup": case "lim": case "deg":
                case "fName": case "mr": case "mc": case "oMath": case "oMathPara":
                case "box": case "borderBox": case "phant":
                    sb.Append(RenderMath(child));
                    break;

                default:                                                     // 没实现的元素：显式标记，不静默丢
                    sb.Append(MathUnknown).Append(RenderMath(child));
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>取公式里指定本地名的子元素（如 m:num / m:den / m:e / m:sup）；入参可为 null。</summary>
    private static XElement? Part(XElement? node, string localName) =>
        node?.Elements().FirstOrDefault(c => c.Name.LocalName == localName);

    /// <summary>取元素的 m:val 属性值（按本地名匹配，不依赖命名空间）。</summary>
    private static string? Val(XElement? node) =>
        node?.Attributes().FirstOrDefault(a => a.Name.LocalName == "val")?.Value;

    /// <summary>上/下标内容：单字符直接接，多字符加花括号（a_{n+1}），避免与后文粘连。</summary>
    private static string Brace(string s) => s.Length <= 1 ? s : "{" + s + "}";

    /// <summary>是不是导数撇号（′ ″ ‴ ⁗）：出现在上标位置时直接跟随，写成 f′ 而不是 f^′。</summary>
    private static bool IsPrime(string s) =>
        s.Length is > 0 and <= 3 && s.All(c => c is '\'' or '\u2032' or '\u2033' or '\u2034' or '\u2057');

    /// <summary>已整体被一对括号包住（不再重复加括号：(−2)^3 不写成 ((−2))^3）。</summary>
    private static bool IsParenWrapped(string s)
    {
        if (s.Length < 2 || s[0] != '(' || s[^1] != ')') return false;
        var depth = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '(') depth++;
            else if (s[i] == ')' && --depth == 0) return i == s.Length - 1;
        }
        return false;
    }

    /// <summary>含运算符/负号时加括号，避免 3/4 与 (x−1)/2 混淆（已整体带括号的不重复加）。</summary>
    private static string WrapMath(string s) =>
        s.Length > 1 && !IsParenWrapped(s) && s.IndexOfAny(['+', '−', '-', '×', '÷', '=', ' ', '（']) >= 0
            ? $"({s})" : s;
}
