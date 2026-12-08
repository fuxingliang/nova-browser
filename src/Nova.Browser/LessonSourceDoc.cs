using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Nova.Browser;

/// <summary>
/// 从 Word / PowerPoint 原稿里取出「标题 + 要点文字」，作为整课课件生成的素材。
/// 只取文字层，不搬版式：生成仍按我们自己的结构重排，避免把课件写成原稿的复读。
/// 图片（含截图里的字）读不出来，这是格式本身的限制。
/// </summary>
public static class LessonSourceDoc
{
    /// <summary>交给模型的上限：再长就稀释重点，超出按行截断。</summary>
    public const int MaxChars = 8000;

    /// <summary>原稿里的一条题目 / 练习：生成后逐条核对有没有写进课件。</summary>
    public sealed class SourceItem
    {
        public string Key { get; init; } = "";
        public string Text { get; init; } = "";
        /// <summary>在原稿的第几页（0 = 没读到页码），用来把原稿图形分给对应环节。</summary>
        public int Page { get; init; }
        public HashSet<string> Grams { get; init; } = [];
    }

    /// <summary>
    /// 把原稿切成一条一条的题目：遇到 例1 / 变式2 / 练习3 / 1. / 【例2】 这类行就开一条，
    /// 之后到下一题之前都算这一条的题干（含小问）。没有题号的原稿返回空表，此时不做核对。
    /// </summary>
    public static List<SourceItem> ExtractItems(string text)
    {
        var items = new List<SourceItem>();
        var page = 0;
        var body = new StringBuilder();
        var label = "";
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Flush()
        {
            var t = body.ToString().Trim();
            body.Clear();
            var tag = label;
            label = "";
            if (tag.Length == 0) return;
            // 正文太少的多半是一句标题 / 提示，不当题目核对，避免误报
            if (t.Count(IsContentChar) < 8) return;
            if (!seen.Add(tag + "|" + (t.Length > 24 ? t[..24] : t))) return;
            items.Add(new SourceItem
            {
                Key = tag,
                Text = t.Length > 600 ? t[..600] : t,
                Page = page,
                Grams = Bigrams(t),
            });
        }

        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var pm = Regex.Match(line, @"^第\s*(\d+)\s*页[^：:\n]{0,10}[：:]");
            if (pm.Success)
            {
                Flush();
                page = int.Parse(pm.Groups[1].Value);
                line = line[pm.Length..].Trim();
                if (line.Length == 0) continue;
            }
            if (ItemTag(line, out var tag))
            {
                Flush();
                label = (page > 0 ? "第" + page + "页 " : "") + tag;
                body.Append(line);
            }
            else if (label.Length > 0)
            {
                body.Append('\n').Append(line);
            }
        }
        Flush();
        return items.Count > 60 ? items.Take(60).ToList() : items;
    }

    /// <summary>中文 / 数字 / 字母的二元组：判断一段内容有没有出现在生成结果里（措辞改写会掉分，公式写法不同不掉分）。</summary>
    public static HashSet<string> Bigrams(string text)
    {
        var chars = new List<char>((text ?? "").Length);
        foreach (var ch in text ?? "")
        {
            if (IsContentChar(ch))
                chars.Add(char.IsAsciiLetter(ch) ? char.ToLowerInvariant(ch) : ch);
        }
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < chars.Count; i++)
            set.Add(new string([chars[i], chars[i + 1]]));
        return set;
    }

    /// <summary>这条原稿内容是否已经写进生成结果：自身二元组有一半以上能找到就算写进去了。</summary>
    public static bool Covers(HashSet<string> generated, SourceItem item)
    {
        var grams = item.Grams;
        if (grams.Count < 6) return true;   // 太短，判断不了，按“已在”处理，不误报
        var hit = 0;
        foreach (var g in grams)
            if (generated.Contains(g)) hit++;
        return hit >= grams.Count * 0.5;
    }

    private static bool IsContentChar(char ch)
        => char.IsDigit(ch) || char.IsAsciiLetter(ch) || (ch >= 0x4E00 && ch <= 0x9FFF);

    private static bool ItemTag(string line, out string tag)
    {
        tag = "";
        var m = Regex.Match(line, @"^【\s*(例题|例|变式|练习|习题)\s*(\d{0,2})\s*】");
        if (m.Success) { tag = m.Groups[1].Value + m.Groups[2].Value; return true; }
        m = Regex.Match(line, @"^(例题|例|变式|练习|习题)\s*(\d{1,2})(?!\d)");
        if (m.Success) { tag = m.Groups[1].Value + m.Groups[2].Value; return true; }
        m = Regex.Match(line, @"^(例题|例|变式|练习|习题)\s*[：:]\s*\S");
        if (m.Success) { tag = m.Groups[1].Value; return true; }
        // 截图识别出来的题目常常只写「例 如图，…」（没有题号），也当成一条
        m = Regex.Match(line, @"^(例题|例(?!如)|变式|练习|习题)\s+\S");
        if (m.Success) { tag = m.Groups[1].Value; return true; }
        // 纯数字题号：1. / 2、 / 3． 后面必须紧跟正文
        m = Regex.Match(line, @"^(\d{1,2})\s*[.．、]\s*\S");
        if (m.Success) { tag = "第" + m.Groups[1].Value + "题"; return true; }
        return false;
    }

    /// <summary>
    /// 原稿里的一张截图。希沃的几何课件把题目、公式、图形都贴成图片（Picture 元素），
    /// 文字层只剩章节标题，必须靠视觉模型逐页读图，内容才不会丢。
    /// </summary>
    public sealed class SourcePicture
    {
        public int Page { get; init; }
        public string Entry { get; init; } = "";
        public string Name { get; init; } = "";
        public double X { get; init; }
        public double Y { get; init; }
        public double Width { get; init; }
        public double Height { get; init; }
        public byte[] Data { get; init; } = [];

        /// <summary>按文件头判断 MIME，视觉接口要用。</summary>
        public string Mime =>
            Data.Length > 2 && Data[0] == 0xFF && Data[1] == 0xD8 ? "image/jpeg" : "image/png";
    }

    /// <summary>
    /// 取出希沃每一页里的截图（按页、按从上到下的顺序）。
    /// 装饰性的细线 / 小图标（小于 1.5KB 或边长小于 40）直接跳过，不浪费识图次数。
    /// </summary>
    public static List<SourcePicture> ReadEnbxPictures(string path)
    {
        var list = new List<SourcePicture>();
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var slides = zip.Entries
                .Select(e => (Entry: e, Match: Regex.Match(e.FullName, @"^Slides/Slide_(\d+)\.xml$")))
                .Where(x => x.Match.Success)
                .Select(x => (x.Entry, Page: int.Parse(x.Match.Groups[1].Value) + 1))
                .OrderBy(x => x.Page)
                .ToList();
            foreach (var (entry, page) in slides)
            {
                XDocument doc;
                try
                {
                    using var stream = entry.Open();
                    doc = XDocument.Load(stream);
                }
                catch { continue; }
                var elements = doc.Root?.Elements().FirstOrDefault(x => x.Name.LocalName == "Elements");
                if (elements is null) continue;
                foreach (var pic in elements.Elements().Where(x => x.Name.LocalName == "Picture"))
                {
                    var source = pic.Elements().FirstOrDefault(x => x.Name.LocalName == "Source")?.Value ?? "";
                    if (!source.StartsWith("id://", StringComparison.Ordinal)) continue;
                    var id = source[5..].Trim();
                    var res = zip.Entries.FirstOrDefault(e =>
                        e.FullName.StartsWith("Resources/" + id, StringComparison.Ordinal) &&
                        Regex.IsMatch(e.FullName, @"\.(png|jpe?g|webp)$", RegexOptions.IgnoreCase));
                    if (res is null) continue;
                    byte[] data;
                    try
                    {
                        using var s = res.Open();
                        using var ms = new MemoryStream();
                        s.CopyTo(ms);
                        data = ms.ToArray();
                    }
                    catch { continue; }
                    double Num(string name)
                        => double.TryParse(
                            pic.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value,
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
                    var w = Num("Width");
                    var h = Num("Height");
                    if (data.Length < 1500 || w < 40 || h < 40) continue;
                    list.Add(new SourcePicture
                    {
                        Page = page,
                        Entry = res.FullName,
                        Name = pic.Elements().FirstOrDefault(x => x.Name.LocalName == "PictureName")?.Value ?? "",
                        X = Num("X"),
                        Y = Num("Y"),
                        Width = w,
                        Height = h,
                        Data = data,
                    });
                }
            }
        }
        catch { /* 读不出来就当没有图，文字层照旧 */ }
        return list;
    }

    public static (bool Ok, string Title, string Text, string Warning) Read(string path)
    {
        try
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            var text = ext switch
            {
                ".docx" => ReadDocx(path),
                ".md" or ".markdown" => ReadMarkdown(path),
                ".pptx" or ".ppsx" or ".pptm" => ReadPptx(path),
                ".enbx" => ReadEnbx(path),
                _ => "",
            };
            if (text.Trim().Length == 0)
                return (false, "", "", ext switch
                {
                    ".docx" => "Word 里没读到文字：这份文档可能整篇是图片或扫描件。",
                    ".md" or ".markdown" => "Markdown 文件里没读到文字。",
                    ".enbx" => "希沃课件里没读到文字：可能整页都是图片或手写笔迹。",
                    _ => "PPT 里没读到文字：可能整份都是图片（图片里的字读不出来）。",
                });

            var title = FirstLine(text, 60);
            if (ext is ".md" or ".markdown") title = title.TrimStart('#', '>', '*', ' ');
            if (ext == ".enbx") title = ReadEnbxTitle(path, title);
            if (title.Length == 0) title = Path.GetFileNameWithoutExtension(path);
            // Word 首行常常是书名（「人教版（2024）七年级数学上册」）：文件名带章节号时以文件名为准
            title = LessonPack.PreferLessonTitle(title, path);
            var warning = text.Trim().Length < 40 ? "读到的文字很少，可能整份是图片" : "";
            return (true, title, Cut(text, MaxChars), warning);
        }
        catch (Exception ex)
        {
            return (false, "", "", "读取失败：" + ex.GetBaseException().Message);
        }
    }

    private static string ReadDocx(string path)
    {
        // 复用现成的 docx 文本提取（图片位置会留下 〖?图N〗 标记，这里去掉）
        var raw = DocxReader.ReadText(path);
        raw = Regex.Replace(raw, @"〖\?图\d+〗", " ");
        return Clean(raw);
    }

    /// <summary>Markdown：直接读文本，保留标题 / 表格行（提示词能读）。</summary>
    private static string ReadMarkdown(string path) => Clean(File.ReadAllText(path));

    /// <summary>PPT：只读每页 XML 里的文字（a:t），按页码顺序拼成「第N页：…」。</summary>
    private static string ReadPptx(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var pages = zip.Entries
            .Select(e => (Entry: e, Match: Regex.Match(e.FullName, @"^ppt/slides/slide(\d+)\.xml$")))
            .Where(x => x.Match.Success)
            .Select(x => (x.Entry, No: int.Parse(x.Match.Groups[1].Value)))
            .OrderBy(x => x.No)
            .Take(60)
            .ToList();

        var sb = new StringBuilder();
        foreach (var (entry, no) in pages)
        {
            try
            {
                using var stream = entry.Open();
                var doc = XDocument.Load(stream);
                var text = string.Join(" ", doc.Descendants()
                    .Where(x => x.Name.LocalName == "t")
                    .Select(x => x.Value.Trim())
                    .Where(x => x.Length > 0));
                if (text.Length == 0) continue;   // 纯图片页就跳过，不占素材长度
                sb.Append("第").Append(no).Append("页：").Append(text).Append('\n');
            }
            catch { /* 单页坏了不影响其它页 */ }
        }
        return Clean(sb.ToString());
    }

    /// <summary>
    /// 希沃白板（.enbx）：本质是 zip，Slides/Slide_N.xml 里 TextRun 存文字。
    /// 按 TextLine 把同一行的多段文字拼起来（否则 "4(a" "＋" "b)" 会被拆成一堆碎片）；
    /// 上下标（FontVariants = Superscript / Subscript）写成 ^{…} / _{…}，模型读得懂。
    /// 只取文字层：图片、手写笔迹、动画都不搬。
    /// </summary>
    private static string ReadEnbx(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var slides = zip.Entries
            .Select(e => (Entry: e, Match: Regex.Match(e.FullName, @"^Slides/Slide_(\d+)\.xml$")))
            .Where(x => x.Match.Success)
            .Select(x => (x.Entry, No: int.Parse(x.Match.Groups[1].Value)))
            .OrderBy(x => x.No)
            .Take(60)
            .ToList();

        var sb = new StringBuilder();
        foreach (var (entry, no) in slides)
        {
            try
            {
                using var stream = entry.Open();
                var doc = XDocument.Load(stream);
                var lines = new List<string>();
                foreach (var line in doc.Descendants().Where(x => x.Name.LocalName == "TextLine"))
                {
                    var text = EnbxLine(line);
                    if (text.Length > 0) lines.Add(text);
                }
                // 少数对象没有 TextLine 包着，退化为一页里所有文字跑一遍
                if (lines.Count == 0)
                {
                    var text = EnbxLine(doc.Root);
                    if (text.Length > 0) lines.Add(text);
                }
                if (lines.Count == 0) continue;
                // 希沃的文件名是 Slide_0…Slide_N，给人看的页码从 1 开始
                sb.Append("第").Append(no + 1).Append("页：\n");
                sb.Append(string.Join("\n", lines)).Append("\n\n");
            }
            catch { /* 单页坏了不影响其它页 */ }
        }
        return Clean(sb.ToString());
    }

    private static string EnbxLine(XElement? root)
    {
        if (root is null) return "";
        var sb = new StringBuilder();
        foreach (var run in root.Descendants().Where(x => x.Name.LocalName == "TextRun"))
        {
            var text = run.Elements().FirstOrDefault(x => x.Name.LocalName == "Text")?.Value ?? "";
            if (text.Length == 0) continue;
            var variant = run.Elements().FirstOrDefault(x => x.Name.LocalName == "FontVariants")?.Value ?? "";
            if (variant == "Superscript") text = "^{" + text + "}";
            else if (variant == "Subscript") text = "_{" + text + "}";
            sb.Append(text);
        }
        return sb.ToString().Trim();
    }

    /// <summary>希沃课件自己的标题在 Document.xml 的 Name 里，比取第一页文字更准。</summary>
    private static string ReadEnbxTitle(string path, string fallback)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, "Document.xml", StringComparison.OrdinalIgnoreCase));
            if (entry is null) return fallback;
            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            var name = doc.Root?.Elements().FirstOrDefault(x => x.Name.LocalName == "Name")?.Value ?? "";
            name = name.Trim();
            return name.Length == 0 ? fallback : (name.Length > 60 ? name[..60] : name);
        }
        catch
        {
            return fallback;
        }
    }

    private static string Clean(string text)
    {
        var s = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        s = Regex.Replace(s, @"[ \t]+", " ");
        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        return s.Trim();
    }

    private static string FirstLine(string text, int max)
    {
        foreach (var line in text.Split('\n'))
        {
            var s = line.Trim();
            if (s.Length > 0) return s.Length > max ? s[..max] : s;
        }
        return "";
    }

    /// <summary>超长时切在最后一个换行处，末尾注明还有省略，避免半个句子。</summary>
    private static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var at = text.LastIndexOf('\n', Math.Min(max, text.Length - 1));
        if (at < max / 2) at = max;
        return text[..at] + "\n……（原稿后面还有内容，已省略）";
    }
}
