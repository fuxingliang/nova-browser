using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace Nova.Browser;

/// <summary>
/// 教材 PDF → index.json 提取器（有文字层 PDF）：
/// - 用 PdfPig 取每页文字与内嵌图片；
/// - 用 TeachingCurriculum 的章节树定位每节起始页；
/// - 把例题 / 练习 / 段落 / 图 分块写进 index.json（兼容 TextbookIndex.Find）；
/// - 只为匹配到的目标章节抽图（避免整本几百张图一次全落盘）。
/// 教材原文/索引只落本机教材目录，不上云。
/// </summary>
public static class TextbookIngest
    {
    private const int IndexSchema = 3;

    // 官方教材 PDF 有部分非常规字体编码；宽松解析 + 跳过缺字，避免整本打不开
    private static readonly ParsingOptions LenientPdf = new()
    {
        UseLenientParsing = true,
        SkipMissingFonts = true,
    };

    public sealed class IngestResult
    {
        public bool Ok { get; init; }
        public bool Reused { get; init; }
        public string BookDir { get; init; } = "";
        public string PdfPath { get; init; } = "";
        public string IndexPath { get; init; } = "";
        public int Chapters { get; init; }
        public int Sections { get; init; }
        public int Figures { get; init; }
        public string Error { get; init; } = "";
    }

    public static async Task<IngestResult> EnsureAsync(string grade, string subject, string textbook,
        string chapterName, string? pdfPath, CancellationToken ct = default)
    {
        try
        {
            var tbRoot = AppSettings.GetTextbookFolder();
            var pdf = ResolvePdf(tbRoot, grade, subject, textbook, chapterName, pdfPath);
            if (pdf.Length == 0 || !File.Exists(pdf))
                return new IngestResult
                {
                    Error = "没有找到教材 PDF：请先把教材 PDF 放到教材目录，或传 pdfPath",
                };

            var bookDir = Path.GetDirectoryName(Path.GetFullPath(pdf)) ?? "";
            if (!IsUnder(bookDir, tbRoot))
            {
                var folder = SafeName(Path.GetFileNameWithoutExtension(pdf));
                if (folder.Length == 0) folder = "教材";
                bookDir = Path.Combine(tbRoot, folder);
            }
            Directory.CreateDirectory(bookDir);
            var indexPath = Path.Combine(bookDir, "index.json");
            var sha = Sha256File(pdf);

            if (File.Exists(indexPath))
            {
                try
                {
                    var node = JsonNode.Parse(File.ReadAllText(indexPath, Encoding.UTF8)) as JsonObject;
                    var prevSha = node?["source"]?["sha256"]?.ToString() ?? "";
                    var hasSections = node?["chapters"] is JsonArray { Count: > 0 } || node?["chapter"] is JsonObject;
                    var schemaOk = int.TryParse(node?["schema"]?.ToString(), out var schema) && schema >= IndexSchema;
                    if (string.Equals(prevSha, sha, StringComparison.OrdinalIgnoreCase) && hasSections && schemaOk)
                    {
                        return new IngestResult
                        {
                            Ok = true, Reused = true, BookDir = bookDir, PdfPath = pdf, IndexPath = indexPath,
                            Chapters = (node?["chapters"] as JsonArray)?.Count ?? 1,
                            Sections = CountSections(node),
                            Figures = CountFigures(node),
                        };
                    }
                }
                catch { /* 旧索引坏了就重建 */ }
            }

            var result = await Task.Run(() => BuildIndex(pdf, bookDir, indexPath, sha, grade, subject, textbook,
                chapterName, ct), ct);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new IngestResult { Error = "教材索引构建失败：" + ex.GetBaseException().Message };
        }
    }

    /// <summary>按当前教材目录解析 PDF 路径（给 textbook.figure 等复用同一套册别/年级/学科匹配）。</summary>
    public static string ResolvePdfPath(string grade, string subject, string textbook, string chapterName, string? pdfPath = null)
        => ResolvePdf(AppSettings.GetTextbookFolder(), grade, subject, textbook, chapterName, pdfPath);

    private static string ResolvePdf(string tbRoot, string grade, string subject, string textbook,
        string chapterName, string? pdfPath)
    {
        if (!string.IsNullOrWhiteSpace(pdfPath) && File.Exists(pdfPath)) return pdfPath!;
        if (!Directory.Exists(tbRoot)) return "";

        // 从 TeachingCurriculum 判断这次章节属于哪一册（上册/下册）
        var volume = "";
        try
        {
            foreach (var ch in TeachingCurriculum.Chapters(grade, subject, textbook))
            {
                var hitCh = !string.IsNullOrWhiteSpace(chapterName) && Matches(ch.Name, chapterName);
                var hitSec = ch.Children.Any(sec => !string.IsNullOrWhiteSpace(chapterName) && Matches(sec.Name, chapterName));
                if (!hitCh && !hitSec) continue;
                volume = ch.Volume.Contains("上") ? "上册" : ch.Volume.Contains("下") ? "下册" : "";
                if (volume.Length > 0) break;
            }
        }
        catch { /* 目录树不可用就按文件名筛 */ }

        var candidates = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(tbRoot))
        {
            var p = Path.Combine(dir, "source.pdf");
            if (File.Exists(p)) candidates.Add(p);
        }
        if (candidates.Count == 0)
        {
            // 也允许教材目录里直接放 PDF
            candidates.AddRange(Directory.EnumerateFiles(tbRoot, "*.pdf", SearchOption.AllDirectories));
        }
        if (candidates.Count == 0) return "";

        IEnumerable<string> filtered = candidates;
        if (volume.Length > 0)
        {
            var vmatch = filtered.Where(p => Path.GetFileName(p).Contains(volume) ||
                                              Path.GetFileName(Path.GetDirectoryName(p) ?? "").Contains(volume)).ToList();
            if (vmatch.Count > 0) filtered = vmatch;
        }
        if (!string.IsNullOrWhiteSpace(grade))
        {
            var gmatch = filtered.Where(p => p.Contains(grade)).ToList();
            if (gmatch.Count > 0) filtered = gmatch;
        }
        if (!string.IsNullOrWhiteSpace(subject))
        {
            var smatch = filtered.Where(p => p.Contains(subject)).ToList();
            if (smatch.Count > 0) filtered = smatch;
        }
        return filtered.FirstOrDefault() ?? candidates[0];
    }

    private static IngestResult BuildIndex(string pdf, string bookDir, string indexPath, string sha,
        string grade, string subject, string textbook, string chapterName, CancellationToken ct)
    {
        var bookName = Path.GetFileName(bookDir);
        var pdfName = Path.GetFileName(pdf);
        var volume = bookName.Contains("上册") || pdfName.Contains("上册") || bookName.Contains("七上")
            ? "上册"
            : bookName.Contains("下册") || pdfName.Contains("下册") || bookName.Contains("七下")
                ? "下册"
                : "";
        if (grade.Length == 0) grade = InferGrade(bookName + " " + pdfName);
        if (subject.Length == 0) subject = "数学";
        if (textbook.Length == 0)
        {
            try { textbook = TeachingCurriculum.PreferredTextbook(grade, subject); } catch { /* ignore */ }
            if (textbook.Length == 0) textbook = "人教版（2024）";
        }

        using var doc = PdfDocument.Open(pdf, LenientPdf);
        var pageCount = doc.NumberOfPages;
        var pages = new List<PageData>(pageCount);
        for (var i = 1; i <= pageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var page = doc.GetPage(i);
            var lines = ExtractLines(page);
            pages.Add(new PageData
            {
                Number = i,
                Lines = lines,
                Text = string.Join("\n", lines),
                Compact = Compact(string.Join("", lines)),
            });
        }

        var chapters = BuildChaptersFromCurriculum(grade, subject, textbook, volume);
        if (chapters.Count == 0) chapters = BuildChaptersFallback(pages);

        var contentStart = FindContentStart(pages);
        var figureBudget = chapterName.Length > 0 ? 60 : 0;
        var figureDir = Path.Combine(bookDir, "img");
        var figuresMade = 0;

        // 为每节找起始页
        var allSections = new List<SectionScan>();
        foreach (var ch in chapters)
        {
            foreach (var sec in ch.Sections)
            {
                var start = FindSectionStart(pages, contentStart, sec);
                if (start < 0) continue;
                allSections.Add(new SectionScan { Chapter = ch, Section = sec, Start = start });
            }
        }
        allSections.Sort((a, b) => a.Start.CompareTo(b.Start));

        var sectionNodes = new Dictionary<string, JsonArray>();
        var chapterPages = new Dictionary<string, int>();
        var sectionCount = 0;
        for (var idx = 0; idx < allSections.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            var cur = allSections[idx];
            var end = idx + 1 < allSections.Count ? allSections[idx + 1].Start - 1 : pageCount - 1;
            if (end < cur.Start) end = cur.Start;
            end = Math.Min(end, pageCount - 1);

            var target = chapterName.Length == 0 ||
                         Matches(cur.Section.Name, chapterName) || Matches(cur.Chapter.Name, chapterName) ||
                         Matches(chapterName, cur.Section.Name) || Matches(chapterName, cur.Chapter.Name);
            var items = BuildItems(pages, cur.Start, end, target ? () => figuresMade < figureBudget : null,
                figureDir, pdf, pages, cur, ref figuresMade);

            if (!sectionNodes.TryGetValue(cur.Chapter.Key, out var arr))
            {
                arr = new JsonArray();
                sectionNodes[cur.Chapter.Key] = arr;
            }
            arr.Add(new JsonObject
            {
                ["id"] = cur.Section.Id,
                ["name"] = cur.Section.Name,
                ["page"] = cur.Start + 1,
                ["items"] = items,
            });
            sectionCount++;
            if (!chapterPages.ContainsKey(cur.Chapter.Key)) chapterPages[cur.Chapter.Key] = cur.Start + 1;
        }

        var chaptersJson = new JsonArray();
        foreach (var ch in chapters)
        {
            if (!sectionNodes.TryGetValue(ch.Key, out var secs) || secs.Count == 0) continue;
            chaptersJson.Add(new JsonObject
            {
                ["no"] = ch.No,
                ["name"] = ch.Name,
                ["page"] = chapterPages.TryGetValue(ch.Key, out var p) ? p : 0,
                ["sections"] = secs,
            });
        }
        if (chaptersJson.Count == 0)
            return new IngestResult { Error = "PDF 里没有识别出可用章节（文字层为空或章节名对不上目录）", PdfPath = pdf, BookDir = bookDir };

        var root = new JsonObject
        {
            ["schema"] = IndexSchema,
            ["id"] = SafeId(bookName),
            ["grade"] = grade,
            ["subject"] = subject,
            ["textbook"] = textbook,
            ["volume"] = volume,
            ["title"] = bookName,
            ["source"] = new JsonObject
            {
                ["name"] = pdfName,
                ["sha256"] = sha,
                ["pages"] = pageCount,
                ["builtAt"] = DateTime.Now.ToString("O"),
            },
            ["chapters"] = chaptersJson,
        };
        Directory.CreateDirectory(bookDir);
        var tmp = indexPath + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }),
            new UTF8Encoding(false));
        if (File.Exists(indexPath)) File.Replace(tmp, indexPath, null); else File.Move(tmp, indexPath);
        return new IngestResult
        {
            Ok = true, BookDir = bookDir, PdfPath = pdf, IndexPath = indexPath,
            Chapters = chaptersJson.Count, Sections = sectionCount, Figures = figuresMade,
        };
    }

    private sealed class PageData
    {
        public int Number { get; init; }
        public List<string> Lines { get; init; } = [];
        public string Text { get; init; } = "";
        public string Compact { get; init; } = "";
    }

    private sealed class CurSection
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string CompactNum { get; init; } = "";
        public string CompactTitle { get; init; } = "";
    }

    private sealed class CurChapter
    {
        public string Key { get; init; } = "";
        public int No { get; init; }
        public string Name { get; init; } = "";
        public List<CurSection> Sections { get; init; } = [];
    }

    private sealed class SectionScan
    {
        public required CurChapter Chapter { get; init; }
        public required CurSection Section { get; init; }
        public int Start { get; init; }
    }

    private static List<CurChapter> BuildChaptersFromCurriculum(string grade, string subject, string textbook, string volume)
    {
        var list = new List<CurChapter>();
        try
        {
            foreach (var ch in TeachingCurriculum.Chapters(grade, subject, textbook))
            {
                if (volume.Length > 0)
                {
                    var v = ch.Volume;
                    if (v.Length > 0)
                    {
                        var match = volume == "上册"
                            ? v.Contains("上")
                            : v.Contains("下");
                        if (!match) continue;
                    }
                }
                var no = 0;
                foreach (var sec in ch.Children)
                {
                    if (no == 0)
                    {
                        var m = Regex.Match(sec.Name, @"^\s*(\d+)\.");
                        if (m.Success && int.TryParse(m.Groups[1].Value, out var n)) no = n;
                    }
                    if (no == 0) break;
                    break;
                }
                if (no == 0)
                {
                    var m = Regex.Match(ch.Id.Replace('\\', '/'), @"/ch?(\d+)$");
                    if (m.Success) int.TryParse(m.Groups[1].Value, out no);
                }
                if (no == 0)
                {
                    foreach (var sec in ch.Children)
                    {
                        var m = Regex.Match(sec.Name, @"^\s*(\d+)\.");
                        if (m.Success && int.TryParse(m.Groups[1].Value, out var n)) { no = n; break; }
                    }
                }
                var sections = new List<CurSection>();
                foreach (var sec in ch.Children)
                {
                    var idm = Regex.Match(sec.Name, @"^\s*(\d+(?:\.\d+)+)");
                    var id = idm.Success ? idm.Groups[1].Value : sec.Name;
                    var title = Regex.Replace(sec.Name, @"^\s*\d+(?:\.\d+)*\s*", "").Trim();
                    sections.Add(new CurSection
                    {
                        Id = id,
                        Name = sec.Name.Trim(),
                        CompactNum = Compact(sec.Name),
                        CompactTitle = Compact(title),
                    });
                }
                if (sections.Count == 0) continue;
                list.Add(new CurChapter
                {
                    Key = "ch" + no + "_" + ch.Name,
                    No = no,
                    Name = ch.Name,
                    Sections = sections,
                });
            }
        }
        catch { /* ignore */ }
        return list;
    }

    private static List<CurChapter> BuildChaptersFallback(List<PageData> pages)
    {
        // PDF 里按「第X章」+ 数字编号小节抓一个最小章节树
        var chapters = new List<CurChapter>();
        var chapterRegex = new Regex(@"第([一二三四五六七八九十\d]+)章\s*([^\n]{1,20})");
        var secRegex = new Regex(@"^\s*(\d+(?:\.\d+)+)\s*([^\d\s][^\n]{1,24})");
        CurChapter? cur = null;
        foreach (var p in pages)
        {
            foreach (var line in p.Lines)
            {
                var cm = chapterRegex.Match(line);
                if (cm.Success)
                {
                    var no = ChineseOrInt(cm.Groups[1].Value);
                    if (no <= 0) continue;
                    cur = new CurChapter { Key = "ch" + no, No = no, Name = cm.Groups[2].Value.Trim() };
                    chapters.Add(cur);
                    continue;
                }
                if (cur is null) continue;
                var sm = secRegex.Match(line);
                if (!sm.Success) continue;
                var name = sm.Groups[1].Value + " " + sm.Groups[2].Value.Trim();
                if (cur.Sections.Any(s => s.Id == sm.Groups[1].Value)) continue;
                cur.Sections.Add(new CurSection
                {
                    Id = sm.Groups[1].Value,
                    Name = name,
                    CompactNum = Compact(name),
                    CompactTitle = Compact(sm.Groups[2].Value),
                });
            }
        }
        return chapters.Where(c => c.Sections.Count > 0).ToList();
    }

    private static int ChineseOrInt(string s)
    {
        if (int.TryParse(s, out var n)) return n;
        var map = new Dictionary<char, int> { ['一'] = 1, ['二'] = 2, ['三'] = 3, ['四'] = 4, ['五'] = 5, ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9 };
        if (s.Length == 1 && map.TryGetValue(s[0], out var v)) return v;
        if (s == "十") return 10;
        if (s.StartsWith('十') && s.Length == 2 && map.TryGetValue(s[1], out var u)) return 10 + u;
        if (s.EndsWith('十') && s.Length == 2 && map.TryGetValue(s[0], out var t)) return t * 10;
        if (s.Length == 3 && s[1] == '十' && map.TryGetValue(s[0], out var a) && map.TryGetValue(s[2], out var b)) return a * 10 + b;
        return 0;
    }

    private static int FindContentStart(List<PageData> pages)
    {
        var toc = -1;
        for (var i = 0; i < pages.Count; i++)
        {
            if (pages[i].Compact.Contains("目录")) { toc = i; break; }
        }
        if (toc < 0) return 0;
        var i2 = toc + 1;
        var guard = 0;
        while (i2 < pages.Count && guard < 12 && pages[i2].Text.Length < 300) { i2++; guard++; }
        return Math.Min(i2, pages.Count - 1);
    }

    private static int FindSectionStart(List<PageData> pages, int contentStart, CurSection sec)
    {
        for (var i = contentStart; i < pages.Count; i++)
        {
            var c = pages[i].Compact;
            if (sec.CompactNum.Length >= 2 && c.Contains(sec.CompactNum)) return i;
        }
        if (sec.CompactTitle.Length >= 4)
        {
            for (var i = contentStart; i < pages.Count; i++)
            {
                if (pages[i].Compact.Contains(sec.CompactTitle)) return i;
            }
        }
        return -1;
    }

    private static JsonArray BuildItems(List<PageData> pages, int start, int end, Func<bool>? wantFigures,
        string figureDir, string pdf, List<PageData> allPages, SectionScan cur, ref int figuresMade)
    {
        var items = new JsonArray();
        var kind = "p";
        var no = "";
        var pageNo = start + 1;
        var sb = new StringBuilder();

        void Flush()
        {
            var text = sb.ToString().Trim();
            sb.Clear();
            if (text.Length == 0) return;
            if (text.Length > 2400) text = text[..2400] + "…";
            items.Add(new JsonObject
            {
                ["kind"] = kind,
                ["no"] = no,
                ["page"] = pageNo,
                ["text"] = text,
            });
        }

        for (var pi = start; pi <= end && pi < pages.Count; pi++)
        {
            var pg = pages[pi];
            foreach (var raw in pg.Lines)
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (IsJunkLine(line)) continue;

                var em = Regex.Match(line, @"^\s*例\s*(\d*)");
                if (em.Success)
                {
                    Flush();
                    kind = "example";
                    var n = em.Groups[1].Value;
                    no = n.Length > 0 ? "例" + n : "例";
                    pageNo = pi + 1;
                    sb.Append(line);
                    continue;
                }
                var xm = Regex.Match(line, @"^\s*(练习|习题|复习题|数学活动|小结)");
                if (xm.Success)
                {
                    Flush();
                    kind = "exercise";
                    no = xm.Groups[1].Value;
                    pageNo = pi + 1;
                    sb.Append(line);
                    continue;
                }
                var fm = Regex.Match(line, @"^\s*图\s*\d+");
                if (fm.Success && line.Length <= 40)
                {
                    Flush();
                    kind = "figure";
                    no = "";
                    pageNo = pi + 1;
                    sb.Append(line);
                    Flush();
                    kind = "p";
                    continue;
                }
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(line);
            }
        }
        Flush();

        // 抽图：仅对匹配到的章节，按页取内嵌图片（PNG），配上本页图注
        if (wantFigures is not null && wantFigures())
        {
            Directory.CreateDirectory(figureDir);
            for (var pi = start; pi <= end && pi < pages.Count && wantFigures(); pi++)
            {
                var pg = pages[pi];
                var captions = pg.Lines.Where(l => Regex.IsMatch(l.Trim(), @"^\s*图\s*\d+")).Select(l => l.Trim()).Take(8).ToList();
                try
                {
                    var sourcePage = PdfDocument.Open(pdf, LenientPdf).GetPage(pi + 1);
                    var imgIdx = 0;
                    foreach (var img in sourcePage.GetImages())
                    {
                        if (img.IsImageMask) continue;
                        if (img.WidthInSamples < 48 || img.HeightInSamples < 48) continue;
                        if (img.WidthInSamples > 2400 || img.HeightInSamples > 2400) continue;

                        // 教材图多为 PDF 内嵌 JPEG（部分为 CMYK Adobe JPEG），TryGetPng 不一定支持：
                        // 优先 TryGetPng，失败则直接用 RawBytes 里原始 JPEG / PNG 字节。
                        byte[]? bytes = null;
                        var ext = "png";
                        if (img.TryGetPng(out var png) && png is { Length: > 0 })
                        {
                            bytes = png;
                        }
                        else
                        {
                            var raw = img.RawBytes.ToArray();
                            if (raw.Length >= 4 && raw[0] == 0xFF && raw[1] == 0xD8)
                            {
                                bytes = raw;
                                ext = "jpg";
                            }
                            else if (raw.Length >= 8 && raw[0] == 0x89 && raw[1] == 0x50)
                            {
                                bytes = raw;
                            }
                        }
                        if (bytes is null || bytes.Length == 0) continue;

                        var file = $"p{pi + 1}-{imgIdx + 1}.{ext}";
                        var path = Path.Combine(figureDir, file);
                        File.WriteAllBytes(path, bytes);
                        var caption = imgIdx < captions.Count ? captions[imgIdx] : $"第{pi + 1}页图{imgIdx + 1}";
                        items.Add(new JsonObject
                        {
                            ["kind"] = "figure",
                            ["no"] = "",
                            ["page"] = pi + 1,
                            ["text"] = caption,
                            ["ref"] = "img/" + file,
                        });
                        figuresMade++;
                        imgIdx++;
                        if (!wantFigures()) break;
                    }
                }
                catch { /* 单页抽图失败不影响索引 */ }
            }
        }
        return items;
    }

    private static List<string> ExtractLines(Page page)
    {
        var rows = new List<(double Y, List<Word> Words)>();
        try
        {
            foreach (var w in page.GetWords())
            {
                var y = w.BoundingBox.Bottom;
                var hit = -1;
                for (var i = 0; i < rows.Count; i++)
                {
                    if (Math.Abs(rows[i].Y - y) <= 3.5) { hit = i; break; }
                }
                if (hit < 0) rows.Add((y, new List<Word> { w }));
                else rows[hit].Words.Add(w);
            }
        }
        catch { return []; }

        var lines = new List<string>();
        foreach (var row in rows.OrderByDescending(r => r.Y))
        {
            var sb = new StringBuilder();
            foreach (var w in row.Words.OrderBy(x => x.BoundingBox.Left))
            {
                // 先归一化再判断词间空格：全角数字/字母与半角一样按西文词处理，避免“2”和“50”粘成“250”
                var t = NormalizeText(w.Text ?? "").Trim();
                if (t.Length == 0) continue;
                if (sb.Length > 0 && NeedsSpace(sb[^1], t[0])) sb.Append(' ');
                sb.Append(t);
            }
            var line = Regex.Replace(sb.ToString().Trim(), @"（\s*）\s*(\d{1,2})(?!\d)", "（$1）");
            if (line.Length > 0) lines.Add(line);
        }
        return lines;
    }

    private static bool NeedsSpace(char a, char b)
    {
        static bool AsciiWord(char c) => char.IsLetterOrDigit(c) && c < 128;
        return AsciiWord(a) && AsciiWord(b);
    }

    private static string NormalizeText(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch >= '０' && ch <= '９') sb.Append((char)('0' + (ch - '０')));
            else if (ch >= 'Ａ' && ch <= 'Ｚ') sb.Append((char)('A' + (ch - 'Ａ')));
            else if (ch >= 'ａ' && ch <= 'ｚ') sb.Append((char)('a' + (ch - 'ａ')));
            else if (ch == '．') sb.Append('.');
            else if (ch == '：') sb.Append(':');
            else if (ch == '％') sb.Append('%');
            else if (ch == '　') sb.Append(' ');
            // 教材数学公式专用字体的私用区字符：E010 常作小数点分隔、E011 常作连字符，其余丢掉
            else if (ch == '\uE010') sb.Append('.');
            else if (ch == '\uE011') sb.Append('-');
            else if ((ch >= '\uE000' && ch <= '\uF8FF') || ch < ' ') continue;
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string Compact(string s)
        => Regex.Replace(NormalizeText(s), @"[\s.、，,;；:：()（）\-—–]", "");

    private static bool Matches(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        var ca = Compact(a);
        var cb = Compact(b);
        if (ca.Length == 0 || cb.Length == 0) return false;
        if (ca.Contains(cb) || cb.Contains(ca)) return true;
        // 数字编号一致也算命中（如 6.1.1）
        var na = Regex.Match(ca, @"^\d+(?:\.\d+)*").Value;
        var nb = Regex.Match(cb, @"^\d+(?:\.\d+)*").Value;
        return na.Length > 0 && na == nb;
    }

    private static bool IsJunkLine(string line)
    {
        if (line.Contains("仅供个人学习使用")) return true;
        if (Regex.IsMatch(line, @"^[0-9０-９]{1,3}$")) return true;
        if (Regex.IsMatch(line, @"^[\s，,。.、；;：:（）()－\-—–]+$")) return true;
        if (line.StartsWith("图说数学史") || line.StartsWith("阅读与思考") || line.StartsWith("信息技术应用")) return true;
        return false;
    }

    private static string InferGrade(string text)
    {
        foreach (var g in TeachingCurriculum.Grades)
            if (text.Contains(g)) return g;
        return "";
    }

    private static string Sha256File(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static bool IsUnder(string dir, string root)
    {
        try
        {
            var a = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var b = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return a.StartsWith(b, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string SafeName(string s)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in s.Trim())
            sb.Append(invalid.Contains(c) || c is '/' or '\\' ? '_' : c);
        var text = sb.ToString().Trim();
        if (text.Length > 60) text = text[..60];
        return text;
    }

    private static string SafeId(string s)
    {
        var id = Regex.Replace(s, @"[^\w\-]+", "-").Trim('-').ToLowerInvariant();
        return id.Length > 48 ? id[..48] : id;
    }

    private static int CountSections(JsonNode? node)
    {
        var n = 0;
        if (node is JsonObject o)
        {
            if (o["chapters"] is JsonArray arr)
                foreach (var ch in arr) if (ch?["sections"] is JsonArray secs) n += secs.Count;
            else if (o["chapter"]?["sections"] is JsonArray secs2) n += secs2.Count;
        }
        return n;
    }

    private static int CountFigures(JsonNode? node)
    {
        var n = 0;
        if (node is JsonObject o && o["chapters"] is JsonArray arr)
        {
            foreach (var ch in arr)
                if (ch?["sections"] is JsonArray secs)
                    foreach (var sec in secs)
                        if (sec?["items"] is JsonArray items)
                            foreach (var it in items)
                                if (it?["kind"]?.ToString() == "figure") n++;
        }
        return n;
    }
}
