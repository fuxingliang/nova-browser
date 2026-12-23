using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>一份资料上的教学标签（学期 / 年级 / 学科 / 教材 / 章节）。</summary>
public sealed class CoursewareTags
{
    public string Term { get; init; } = "";
    public string Grade { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Textbook { get; init; } = "";
    public string ChapterId { get; init; } = "";
    public string ChapterName { get; init; } = "";
    public string ChapterPath { get; init; } = "";

    public bool HasGradeSubject => Grade.Length > 0 && Subject.Length > 0;
    public bool IsEmpty => Grade.Length == 0 && Subject.Length == 0 && ChapterId.Length == 0;

    public string Summary
    {
        get
        {
            var text = string.Join(" · ", new[] { Grade, Subject, ChapterName }.Where(x => x.Length > 0));
            return text.Length > 0 ? text : "未归类";
        }
    }

    /// <summary>教学工作台顶部选定的上下文。</summary>
    public static CoursewareTags FromContext()
    {
        var ctx = TeachingContext.Current;
        return new CoursewareTags
        {
            Term = ctx.Term, Grade = ctx.Grade, Subject = ctx.Subject, Textbook = ctx.Textbook,
            ChapterId = ctx.ChapterId, ChapterName = ctx.ChapterName, ChapterPath = ctx.ChapterPath,
        };
    }

    public static CoursewareTags FromNode(TeachingCurriculum.Node? node, string term)
    {
        if (node is null)
            return new CoursewareTags { Term = term };
        return new CoursewareTags
        {
            Term = term, Grade = node.Grade, Subject = node.Subject, Textbook = node.Textbook,
            ChapterId = node.Id, ChapterName = node.Name,
            ChapterPath = string.Join("/", TeachingCurriculum.PathIds(node)),
        };
    }
}

/// <summary>课件库里的一份资料（本地文件 + 同名 sidecar 标签）。</summary>
public sealed class CoursewareItem
{
    public string Path { get; init; } = "";
    public string Folder { get; init; } = "";
    public string Title { get; init; } = "";
    public string Kind { get; init; } = "lesson";
    public string KindLabel { get; init; } = "讲题";
    public bool IsSlide { get; init; }
    public string Grade { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Term { get; init; } = "";
    public string Textbook { get; init; } = "";
    public string ChapterId { get; init; } = "";
    public string ChapterName { get; init; } = "";
    public List<string> ChapterPath { get; init; } = [];
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    /// <summary>讲题 / 整课课件的时长（秒），0 表示未知。</summary>
    public double Duration { get; init; }

    /// <summary>内容摘要：只在"有其它文件大小相同"时才计算，用来认出同内容的不同副本。</summary>
    public string Sha256 { get; init; } = "";
    /// <summary>同内容的副本（不是被保留的那一份），列表里不显示。</summary>
    public bool IsDuplicate { get; set; }
    /// <summary>被保留的那份上记录：库里还有几份同内容副本。</summary>
    public int Duplicates { get; set; }
    public List<string> DuplicatePaths { get; init; } = [];

    /// <summary>与 yaml 更新冲突时老师选了保留自己的修改，仍有几处 yaml 更新被跳过（0 = 无）。</summary>
    public int MergePending { get; init; }

    /// <summary>列表标题：同内容副本 / 未合并的 yaml 更新都直接告诉老师。</summary>
    public string TitleDisplay
    {
        get
        {
            var t = Duplicates > 0 ? $"{Title}　· 另有 {Duplicates} 份相同" : Title;
            if (MergePending > 0) t += $"　⚠ {MergePending} 处 yaml 更新未合并";
            return t;
        }
    }

    public string Meta
    {
        get
        {
            var parts = new List<string>();
            if (Duration > 0) parts.Add($"{(int)Math.Round(Duration) / 60}:{(int)Math.Round(Duration) % 60:00}");
            if (ChapterName.Length > 0) parts.Add(ChapterName);
            if (Grade.Length > 0) parts.Add(Grade);
            if (Subject.Length > 0) parts.Add(Subject);
            if (Folder.Length > 0) parts.Add(Folder);
            parts.Add(Modified.ToString("MM-dd HH:mm"));
            return string.Join(" · ", parts);
        }
    }

    public string ActionHint => IsSlide ? "▶ 课堂播放" : "📄 打印 / PDF";

    public string SizeText => Size >= 1024 * 1024
        ? $"{Size / 1024.0 / 1024.0:0.#} MB"
        : (Size >= 1024 ? $"{Size / 1024.0:0.#} KB" : $"{Size} B");

    public string TimeText => Modified == DateTime.MinValue ? "" : Modified.ToString("yyyy-MM-dd HH:mm");

    public string ChapterText => ChapterName.Length > 0 ? ChapterName : "未归类";

    public CoursewareTags Tags => new()
    {
        Term = Term, Grade = Grade, Subject = Subject, Textbook = Textbook,
        ChapterId = ChapterId, ChapterName = ChapterName,
        ChapterPath = string.Join("/", ChapterPath),
    };
}

/// <summary>
/// 课件库的唯一数据源：扫描本机缓存目录（<c>&lt;数据目录&gt;/cloud/u&lt;账号&gt;</c>）、读写 sidecar、移动 / 重命名 / 删除 / 批量归类。
/// <para>
/// 目录就是分类：根目录的文件是「讲题课件」，<c>整课课件</c> / <c>课堂讲评</c> / <c>教案</c> / <c>练习单</c>
/// 是内置分类，其余一级目录是老师自建的文件夹（可再嵌套）。云端是唯一标准：
/// 移动 / 改名 / 删除都走 <see cref="TeachingCloud"/> 的云端原子接口，各端下次同步后保持一致。
/// </para>
/// </summary>
public static class CoursewareStore
{
    /// <summary>内置分类：(目录, kind, 简称, 是否课件)。空目录表示根目录（只取顶层文件）。</summary>
    public static readonly (string Dir, string Kind, string Label, bool Slide)[] Types =
    [
        ("", "lesson", "讲题", true),
        ("整课课件", "whole", "整课", true),
        ("课堂讲评", "review", "讲评", true),
        ("教案", "lesson-plan", "教案", false),
        ("练习单", "worksheet", "练习", false),
    ];

    /// <summary>文件夹最多 3 层（含文件共 4 段，云盘同步上限 5 段）。</summary>
    public const int MaxFolderDepth = 3;

    private static readonly Dictionary<string, (string Label, bool Slide)> KindMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["lesson"] = ("讲题", true),
            ["whole"] = ("整课", true),
            ["review"] = ("讲评", true),
            ["lesson-plan"] = ("教案", false),
            ["worksheet"] = ("练习", false),
        };

    public static string Root => AppSettings.GetLessonFolder();

    /// <summary>整课课件默认落盘目录：选了章节就直接落到「第6章 几何图形」这样的章节目录，省得生成后再手工移动；没选章节仍落到内置的「整课课件」。</summary>
    public static string WholeLessonFolder(CoursewareTags tags)
    {
        var chapter = ChapterFolderName(tags.ChapterName);
        return chapter.Length == 0
            ? Path.Combine(Root, "整课课件")
            : Path.Combine(Root, chapter);
    }

    /// <summary>章节名 → 目录名：「第六章 几何图形」统一成「第6章 几何图形」，与内置教材目录同名，避免一章两个文件夹。</summary>
    public static string ChapterFolderName(string name)
    {
        var text = SafeFileName(name);
        if (text.Length == 0) return "";
        var m = System.Text.RegularExpressions.Regex.Match(text, @"^第([一二三四五六七八九十百零〇\d]+)(章|单元|专题|讲|节)(.*)$");
        if (!m.Success) return text;
        var no = ChineseNumber(m.Groups[1].Value);
        return no > 0 ? $"第{no}{m.Groups[2].Value}{m.Groups[3].Value}" : text;
    }

    /// <summary>「六」「十二」「二十一」这类章节序号转数字；本来就是数字的原样返回。</summary>
    private static int ChineseNumber(string text)
    {
        if (int.TryParse(text, out var plain)) return plain;
        var digits = new Dictionary<char, int>
        {
            ['零'] = 0, ['〇'] = 0, ['一'] = 1, ['二'] = 2, ['三'] = 3, ['四'] = 4,
            ['五'] = 5, ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9,
        };
        var total = 0;
        var current = 0;
        foreach (var ch in text)
        {
            if (digits.TryGetValue(ch, out var d)) { current = d; continue; }
            if (ch != '十') return 0;
            total += (current == 0 ? 1 : current) * 10;
            current = 0;
        }
        return total + current;
    }

    /// <summary>回收站目录（不进云盘、不进列表）。</summary>
    public static string TrashDir => Path.Combine(Root, ".trash");

    /// <summary>
    /// 写一份资料（课件 / 教案 / 练习单）到指定文件夹。
    /// <para>
    /// 同名的文件已存在就原地覆盖：云端同一条记录、每台电脑看到的名字都一样，
    /// 重新生成同一课时不会堆出一串带时间戳的副本。文件正被播放 / 预览占用时退到带序号的名字。
    /// </para>
    /// </summary>
    public static string WriteDocFile(string folder, string baseName, string html)
    {
        Directory.CreateDirectory(folder);
        for (var i = 1; i <= 20; i++)
        {
            var path = Path.Combine(folder, i == 1 ? baseName + ".html" : $"{baseName} ({i}).html");
            try
            {
                File.WriteAllText(path, html, new UTF8Encoding(false));
                return path;
            }
            catch (IOException) { /* 正在被播放器 / 预览占用：换下一个名字，不打断上课 */ }
        }
        throw new IOException("同名文件都被占用，暂时写不进去");
    }

    /// <summary>
    /// 写一份「新名字」的文件：同名已存在就自动加 (2)(3)…，**绝不覆盖**已有文件。
    /// 用于「重新生成时发现同名课件」的另存为分支（防止悄悄覆盖老师已有的课件）。
    /// </summary>
    public static string WriteDocFileFresh(string folder, string baseName, string html)
    {
        Directory.CreateDirectory(folder);
        for (var i = 1; i <= 20; i++)
        {
            var path = Path.Combine(folder, i == 1 ? baseName + ".html" : $"{baseName} ({i}).html");
            if (File.Exists(path)) continue;
            try
            {
                File.WriteAllText(path, html, new UTF8Encoding(false));
                return path;
            }
            catch (IOException) { /* 正好被占用：换下一个序号 */ }
        }
        throw new IOException("同名文件都被占用，暂时写不进去");
    }

    // ══════════════════ 读取 ══════════════════

    /// <summary>
    /// 扫描全部资料（HTML）。单个目录不可读时跳过，不影响其它资料。
    /// <para>
    /// 上千份课件时逐个读 sidecar 会很慢，所以按「HTML 大小 + HTML 修改时间 + sidecar 修改时间」
    /// 做进程内缓存：只有真的变过的文件才重新解析。首次扫描并行读，之后刷新只做 stat。
    /// </para>
    /// </summary>
    public static List<CoursewareItem> Scan()
    {
        var root = Root;
        if (!Directory.Exists(root)) return [];
        var dirInfo = new DirectoryInfo(root);
        List<FileInfo> files;
        try
        {
            // DirectoryInfo 枚举出来的 FileInfo 直接带着大小与时间（系统目录枚举结果），
            // 比逐个 new FileInfo 少一次系统调用，几千份课件差别很明显
            files = dirInfo.EnumerateFiles("*.html", SearchOption.AllDirectories).ToList();
        }
        catch { return []; }

        // sidecar 的修改时间也在一次枚举里拿齐，避免每份课件再单独问一次系统
        var sideTicks = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var json in dirInfo.EnumerateFiles("*.json", SearchOption.AllDirectories))
                sideTicks[json.FullName] = json.LastWriteTimeUtc.Ticks;
        }
        catch { /* 拿不全就按「没有 sidecar」处理，只是多解析几次 */ }

        var work = new List<(FileInfo File, string Folder, long SideTicks)>(files.Count);
        foreach (var file in files)
        {
            string rel;
            try { rel = Path.GetRelativePath(root, file.FullName).Replace('\\', '/'); }
            catch { continue; }
            if (IsInternal(rel)) continue;
            var folder = rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "";
            if (folder.Length > 0 && folder.Split('/').Length > MaxFolderDepth) continue;
            var sidecar = Path.ChangeExtension(file.FullName, ".json");
            work.Add((file, folder, sideTicks.TryGetValue(sidecar, out var ticks) ? ticks : 0));
        }

        var items = new CoursewareItem?[work.Count];
        // 只给"大小撞车"的文件算摘要：一般课件体积各不相同，这一步几乎不花时间
        var sameSize = work.GroupBy(w => w.File.Length).Where(g => g.Count() > 1)
            .SelectMany(g => g).ToList();
        var hashes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (sameSize.Count > 0)
        {
            Parallel.ForEach(sameSize, w =>
            {
                try { hashes[w.File.FullName] = HashFile(w.File.FullName); } catch { /* 读不到就当没有摘要 */ }
            });
        }
        Parallel.For(0, work.Count, i =>
        {
            try
            {
                hashes.TryGetValue(work[i].File.FullName, out var sha);
                items[i] = Read(work[i].File, work[i].Folder, work[i].SideTicks, sha ?? "");
            }
            catch { /* 单个文件损坏不影响列表 */ }
        });
        return items.Where(x => x is not null).Select(x => x!).ToList();
    }

    /// <summary>文件内容摘要（SHA256，小写十六进制）。</summary>
    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    /// <summary>库里是否已有内容完全相同的课件：有就返回它的路径（不要再新建一份副本）。</summary>
    public static string? FindSameContent(string htmlText)
    {
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(htmlText))).ToLowerInvariant();
        try
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*.html", SearchOption.AllDirectories))
            {
                try
                {
                    var rel = Path.GetRelativePath(Root, file).Replace('\\', '/');
                    if (IsInternal(rel)) continue;
                    if (HashFile(file) == sha) return file;
                }
                catch { /* 单个文件读不到就跳过 */ }
            }
        }
        catch { /* 根目录不可读 */ }
        return null;
    }

    /// <summary>内部目录不当作课件：.nova（自建章节）、.trash（回收站）。</summary>
    public static bool IsInternal(string rel)
        => rel.Equals(".nova", StringComparison.OrdinalIgnoreCase)
           || rel.StartsWith(".nova/", StringComparison.OrdinalIgnoreCase)
           || rel.Contains("/.nova/", StringComparison.OrdinalIgnoreCase)
           || rel.Equals(".trash", StringComparison.OrdinalIgnoreCase)
           || rel.StartsWith(".trash/", StringComparison.OrdinalIgnoreCase)
           || rel.Contains("/.trash/", StringComparison.OrdinalIgnoreCase);

    /// <summary>sidecar 解析结果的缓存（按文件指纹失效）。</summary>
    private sealed class MetaCache
    {
        public long Length { get; set; }
        public long HtmlTicks { get; set; }
        public long SideTicks { get; set; }
        public string Title { get; set; } = "";
        public string Grade { get; set; } = "";
        public string Subject { get; set; } = "";
        public string Term { get; set; } = "";
        public string Textbook { get; set; } = "";
        public string ChapterId { get; set; } = "";
        public string ChapterName { get; set; } = "";
        public string Kind { get; set; } = "";
        public double Duration { get; set; }
        public int MergePending { get; set; }
        public string[] ChapterPath { get; set; } = [];
    }

    private static readonly ConcurrentDictionary<string, MetaCache> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private static CoursewareItem Read(FileInfo info, string folder, long sideTicks, string sha = "")
    {
        var path = info.FullName;
        long length = info.Length;
        long htmlTicks = info.LastWriteTimeUtc.Ticks;
        var sidecar = Path.ChangeExtension(path, ".json");

        MetaCache meta;
        if (!Cache.TryGetValue(path, out meta!) || meta.Length != length
            || meta.HtmlTicks != htmlTicks || meta.SideTicks != sideTicks)
        {
            meta = ParseSidecar(sidecar);
            meta.Length = length;
            meta.HtmlTicks = htmlTicks;
            meta.SideTicks = sideTicks;
            Cache[path] = meta;
        }

        var title = meta.Title.Length > 0 ? meta.Title : Path.GetFileNameWithoutExtension(path);
        var chapterName = meta.ChapterName;
        if (chapterName.Length == 0 && meta.ChapterId.Length > 0)
            chapterName = TeachingCurriculum.Find(meta.ChapterId)?.Name ?? "";
        var kind = meta.Kind;
        if (kind.Length == 0 || !KindMap.ContainsKey(kind)) kind = KindFromFolder(folder);
        var (label, slide) = KindMap.TryGetValue(kind, out var k) ? k : ("讲题", true);

        return new CoursewareItem
        {
            Path = path, Folder = folder, Title = title, Kind = kind,
            KindLabel = label, IsSlide = slide,
            Grade = meta.Grade, Subject = meta.Subject, Term = meta.Term, Textbook = meta.Textbook,
            ChapterId = meta.ChapterId, ChapterName = chapterName,
            ChapterPath = [.. meta.ChapterPath],
            Size = length,
            Modified = info.Exists ? info.LastWriteTime : DateTime.MinValue,
            Duration = meta.Duration,
            MergePending = meta.MergePending,
            Sha256 = sha,
        };
    }

    private static MetaCache ParseSidecar(string sidecar)
    {
        var meta = new MetaCache();
        if (!File.Exists(sidecar)) return meta;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(sidecar));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return meta;
            meta.Title = Str(root, "title");
            meta.Grade = Str(root, "grade");
            meta.Subject = Str(root, "subject");
            meta.Term = Str(root, "term");
            meta.Textbook = Str(root, "textbook");
            meta.ChapterId = Str(root, "chapter");
            meta.ChapterName = Str(root, "chapter_name");
            meta.Kind = Str(root, "kind");
            if (root.TryGetProperty("duration", out var du) && du.TryGetDouble(out var seconds) && seconds > 0)
                meta.Duration = seconds;
            if (root.TryGetProperty("mergePending", out var mp) && mp.ValueKind == JsonValueKind.Object &&
                mp.TryGetProperty("count", out var mc) && mc.TryGetInt32(out var mcount) && mcount > 0)
                meta.MergePending = mcount;
            if (root.TryGetProperty("chapter_path", out var cp) && cp.ValueKind == JsonValueKind.Array)
            {
                var ids = new List<string>();
                foreach (var x in cp.EnumerateArray())
                    if (x.GetString() is { Length: > 0 } sid && !ids.Contains(sid))
                        ids.Add(sid);
                meta.ChapterPath = [.. ids];
            }
        }
        catch { /* sidecar 损坏时用文件名与目录推断 */ }
        return meta;
    }

    /// <summary>文件或 sidecar 被改动后清掉缓存项（改名 / 归类 / 删除后调用）。</summary>
    public static void Forget(string path) => Cache.TryRemove(path, out _);

    /// <summary>没有 sidecar 时按所在目录判断类型。</summary>
    public static string KindFromFolder(string folder)
    {
        if (folder.Length == 0) return "lesson";
        var first = folder.Split('/')[0];
        return Types.FirstOrDefault(t => t.Dir.Length > 0 && t.Dir == first).Kind ?? "lesson";
    }

    private static string Str(JsonElement root, string key)
        => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "")
            : "";

    /// <summary>内置分类以外的自建文件夹（相对路径，'/' 分隔）。</summary>
    public static List<string> Folders()
    {
        var list = new List<string>();
        var root = Root;
        if (!Directory.Exists(root)) return list;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, dir).Replace('\\', '/');
                if (IsInternal(rel)) continue;
                if (rel.Split('/').Length > MaxFolderDepth) continue;
                if (rel.Split('/').Length == 1 && Types.Any(t => t.Dir == rel)) continue;
                list.Add(rel);
            }
        }
        catch { /* 目录不可读时只显示已有文件夹 */ }
        list.Sort(StringComparer.CurrentCultureIgnoreCase);
        return list;
    }

    // ══════════════════ 修改 ══════════════════

    /// <summary>移动到另一个文件夹（'/' 分隔的相对路径，空串 = 根目录）。会同步清理云端旧路径。</summary>
    public static async Task<(bool Ok, string Error, string Path)> MoveAsync(CoursewareItem item, string targetFolder)
    {
        var root = Root;
        var dir = targetFolder.Length == 0
            ? root
            : Path.Combine(root, targetFolder.Replace('/', Path.DirectorySeparatorChar));
        if (string.Equals(dir.TrimEnd('\\'), (Path.GetDirectoryName(item.Path) ?? root).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))
            return (true, "", item.Path);
        try
        {
            Directory.CreateDirectory(dir);
            // 目标文件夹里已经有完全相同的一份（多半是上次同步把旧路径又拉回来了）：
            // 直接并成一份，不再生成「C (2).html」，否则两个文件夹都留着，清理时又不知道该删哪个
            if (SameContentFileIn(dir, item.Path) is { } dup)
            {
                var fromRel = Path.GetRelativePath(root, Path.GetDirectoryName(item.Path) ?? root)
                    .Replace('\\', '/');
                if (fromRel == ".") fromRel = "";
                MoveToTrash(item.Path, fromRel, new FileInfo(item.Path).Length);
                var side = Path.ChangeExtension(item.Path, ".json");
                var dstSide = Path.ChangeExtension(dup, ".json");
                if (File.Exists(side))
                {
                    if (File.Exists(dstSide)) File.Delete(side);
                    else { File.Move(side, dstSide); await TeachingCloud.UploadOneAsync(dstSide); }
                }
                Forget(item.Path);
                Forget(dup);
                var cloudRel = TeachingCloud.CloudPathOf(item.Path);
                if (cloudRel.Length > 0)
                {
                    await TeachingCloud.DeleteCloudAsync(cloudRel);
                    await TeachingCloud.DeleteCloudAsync(
                        Path.ChangeExtension(cloudRel, ".json").Replace('\\', '/'));
                }
                return (true, "", dup);
            }
            var dst = UniquePath(dir, Path.GetFileNameWithoutExtension(item.Path),
                Path.GetExtension(item.Path));
            return await ApplyFileMoveAsync(item, dst);
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message, item.Path); }
    }

    /// <summary>
    /// 把「整课课件」根目录里的旧课件挪进章节目录（重新生成时顺带搬家，省得老师再手工移动）。
    /// 本地移动 + 云端按 file_id 改名，分享给家长的那条记录也跟着走；失败就留在原处。
    /// </summary>
    public static string AdoptIntoFolder(string sourceHtml, string targetFolder)
    {
        try
        {
            var srcDir = (Path.GetDirectoryName(sourceHtml) ?? "").TrimEnd(Path.DirectorySeparatorChar);
            var dstDir = targetFolder.TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(srcDir, dstDir, StringComparison.OrdinalIgnoreCase)) return sourceHtml;
            Directory.CreateDirectory(dstDir);
            var dst = UniquePath(dstDir, Path.GetFileNameWithoutExtension(sourceHtml), Path.GetExtension(sourceHtml));
            var side = Path.ChangeExtension(sourceHtml, ".json");
            var dstSide = Path.ChangeExtension(dst, ".json");
            var fromRel = TeachingCloud.CloudPathOf(sourceHtml);
            File.Move(sourceHtml, dst);
            if (File.Exists(side)) File.Move(side, dstSide);
            Forget(sourceHtml);
            Forget(dst);
            var toRel = TeachingCloud.CloudPathOf(dst);
            if (fromRel.Length > 0 && toRel.Length > 0)
            {
                _ = Task.Run(async () =>
                {
                    await TeachingCloud.MoveCloudAsync(fromRel, toRel);
                    await TeachingCloud.MoveCloudAsync(
                        Path.ChangeExtension(fromRel, ".json").Replace('\\', '/'),
                        Path.ChangeExtension(toRel, ".json").Replace('\\', '/'));
                });
            }
            return dst;
        }
        catch { return sourceHtml; }
    }

    /// <summary>目录里有没有和这份课件内容完全相同的另一份（先比大小，再比摘要）。</summary>
    private static string? SameContentFileIn(string dir, string path)
    {
        try
        {
            var len = new FileInfo(path).Length;
            var sha = "";
            foreach (var f in Directory.EnumerateFiles(dir, "*.html", SearchOption.TopDirectoryOnly))
            {
                if (string.Equals(f, path, StringComparison.OrdinalIgnoreCase)) continue;
                if (new FileInfo(f).Length != len) continue;
                sha = sha.Length > 0 ? sha : HashFile(path);
                if (string.Equals(HashFile(f), sha, StringComparison.OrdinalIgnoreCase)) return f;
            }
        }
        catch { /* 读不到就当没有重复 */ }
        return null;
    }

    /// <summary>原地改名（标题同时写回 sidecar）。整课课件保留「整课-」文件名前缀。</summary>
    public static async Task<(bool Ok, string Error, string Path)> RenameAsync(CoursewareItem item, string newTitle)
    {
        var clean = (newTitle ?? "").Trim();
        if (clean.Length == 0) return (false, "名称不能为空", item.Path);
        var isWhole = string.Equals(item.Kind, "whole", StringComparison.OrdinalIgnoreCase) ||
                      Path.GetFileName(item.Path).StartsWith("整课-", StringComparison.OrdinalIgnoreCase);
        var name = SafeFileName(clean);
        if (name.Length == 0) return (false, "名称不能为空", item.Path);
        if (isWhole && !name.StartsWith("整课-", StringComparison.OrdinalIgnoreCase))
            name = "整课-" + name;
        var dir = Path.GetDirectoryName(item.Path) ?? Root;
        if (string.Equals(Path.GetFileNameWithoutExtension(item.Path), name, StringComparison.Ordinal))
        {
            // 文件名没变（例如只改了整课-前缀或大小写）：标题仍要写回
            try { WriteField(item.Path, "title", clean); RetitleDocument(item.Path, clean); } catch { /* 标题写失败不影响改名判定 */ }
            return (true, "", item.Path);
        }
        try
        {
            var dst = UniquePath(dir, name, Path.GetExtension(item.Path));
            var (ok, error, path) = await ApplyFileMoveAsync(item, dst);
            if (ok)
            {
                WriteField(path, "title", clean);
                // 播放页页眉 / 导出用的是课件内部标题（sidecar 的 lesson.title + HTML 内嵌数据），一并改掉
                RetitleDocument(path, clean);
            }
            return (ok, error, path);
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message, item.Path); }
    }

    /// <summary>改名后同步课件内部标题：sidecar 的 lesson.title 与 HTML 里嵌入的数据（播放页页眉、导出都用它）。</summary>
    private static void RetitleDocument(string htmlPath, string newTitle)
    {
        try
        {
            var sidecar = Path.ChangeExtension(htmlPath, ".json");
            if (!File.Exists(sidecar)) return;
            if (JsonNode.Parse(File.ReadAllText(sidecar)) is not JsonObject obj) return;
            if (obj["lesson"] is not JsonObject les) return;
            les["title"] = newTitle;
            File.WriteAllText(sidecar, obj.ToJsonString(JsonOpts));
            var lesson = les.Deserialize<WholeLesson>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (lesson is null) return;
            lesson.Title = newTitle;
            File.WriteAllText(htmlPath, WholeLessonHtml.Build(lesson), new UTF8Encoding(false));
        }
        catch { /* 标题同步失败不影响改名本身 */ }
    }

    private static async Task<(bool Ok, string Error, string Path)> ApplyFileMoveAsync(CoursewareItem item, string dst)
    {
        var root = Root;
        var oldRel = Path.GetRelativePath(root, item.Path).Replace('\\', '/');
        var newRel = Path.GetRelativePath(root, dst).Replace('\\', '/');
        File.Move(item.Path, dst);
        var oldSidecar = Path.ChangeExtension(item.Path, ".json");
        var newSidecar = Path.ChangeExtension(dst, ".json");
        var hadSidecar = File.Exists(oldSidecar);
        if (hadSidecar) File.Move(oldSidecar, newSidecar, overwrite: true);
        Forget(item.Path);
        Forget(dst);

        // 云端按 file_id 改同一条记录的路径：其它电脑下次同步跟着改名，名字不会分叉
        await TeachingCloud.MoveCloudAsync(oldRel, newRel);
        if (hadSidecar)
            await TeachingCloud.MoveCloudAsync(
                Path.ChangeExtension(oldRel, ".json"), Path.ChangeExtension(newRel, ".json"));
        await TeachingCloud.UploadOneAsync(dst);
        if (hadSidecar) await TeachingCloud.UploadOneAsync(newSidecar);
        return (true, "", dst);
    }

    /// <summary>复制一份（HTML + sidecar，含源与分镜），标题后自动加「副本」。</summary>
    public static async Task<(bool Ok, string Error, string Path)> DuplicateAsync(CoursewareItem item)
    {
        try
        {
            var dir = Path.GetDirectoryName(item.Path) ?? Root;
            var dst = UniquePath(dir, SafeFileName(item.Title + " 副本"), Path.GetExtension(item.Path));
            File.Copy(item.Path, dst);
            var side = Path.ChangeExtension(item.Path, ".json");
            if (File.Exists(side))
            {
                var copy = Path.ChangeExtension(dst, ".json");
                File.Copy(side, copy, overwrite: true);
                WriteField(dst, "title", Path.GetFileNameWithoutExtension(dst));
                WriteField(dst, "updated", DateTime.Now.ToString("s"));
            }
            Forget(dst);
            await TeachingCloud.UploadOneAsync(dst);
            return (true, "", dst);
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message, item.Path); }
    }

    // ══════════════════ 回收站 ══════════════════

    /// <summary>回收站里的一条记录。</summary>
    public sealed class TrashEntry
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>原来所在文件夹（'/' 分隔，空串 = 根目录）。</summary>
        public string From { get; set; } = "";
        public string TrashedAt { get; set; } = "";
        public long Size { get; set; }

        public string Title => Path.GetFileNameWithoutExtension(Name);
        public string FromText => From.Length == 0 ? "我的课件" : From.Replace("/", " / ");
        public string SizeText => Size >= 1024 * 1024
            ? $"{Size / 1024.0 / 1024.0:0.#} MB"
            : (Size >= 1024 ? $"{Size / 1024.0:0.#} KB" : $"{Size} B");
    }

    private static string TrashIndexPath => Path.Combine(TrashDir, "index.json");
    private static readonly object TrashGate = new();

    public static List<TrashEntry> TrashList()
    {
        lock (TrashGate)
        {
            try
            {
                if (!File.Exists(TrashIndexPath)) return [];
                return JsonSerializer.Deserialize<List<TrashEntry>>(File.ReadAllText(TrashIndexPath)) ?? [];
            }
            catch { return []; }
        }
    }

    private static void SaveTrash(List<TrashEntry> list)
    {
        lock (TrashGate)
        {
            try
            {
                Directory.CreateDirectory(TrashDir);
                File.WriteAllText(TrashIndexPath,
                    JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { /* 写不了清单时不影响文件本身 */ }
        }
    }

    /// <summary>删除 = 先放进回收站：本地移走、云端清掉，列表里立刻消失，随时可恢复。</summary>
    public static async Task<(bool Ok, string Error)> TrashAsync(CoursewareItem item)
    {
        try
        {
            var cloudRel = TeachingCloud.CloudPathOf(item.Path);
            MoveToTrash(item.Path, item.Folder, item.Size);
            if (cloudRel.Length > 0)
            {
                // 云端会记删除墓碑：这台电脑删了，其它电脑同步时也会把本地那份删掉
                await TeachingCloud.DeleteCloudAsync(cloudRel);
                await TeachingCloud.DeleteCloudAsync(Path.ChangeExtension(cloudRel, ".json").Replace('\\', '/'));
            }
            return (true, "");
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message); }
    }

    /// <summary>把本地课件（HTML + sidecar）移进回收站，本地立刻消失但可恢复。</summary>
    private static string MoveToTrash(string path, string folder, long size)
    {
        Directory.CreateDirectory(TrashDir);
        var id = $"{DateTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var srcSidecar = Path.ChangeExtension(path, ".json");
        File.Move(path, Path.Combine(TrashDir, id + ".html"));
        if (File.Exists(srcSidecar))
            File.Move(srcSidecar, Path.Combine(TrashDir, id + ".json"));
        Forget(path);

        var list = TrashList();
        list.Insert(0, new TrashEntry
        {
            Id = id, Name = Path.GetFileName(path), From = folder,
            TrashedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), Size = size,
        });
        SaveTrash(list);
        return id;
    }

    /// <summary>
    /// 只把本地文件移进回收站（用在「别的电脑删了这份资料」的云端墓碑上）：
    /// 本地这份也跟着下架，但留一份在回收站，需要时能恢复并重新上传。
    /// </summary>
    public static bool TrashLocalOnly(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return false;
            // 标签文件跟着课件一起下架：课件已经进了回收站时，标签直接删掉，不单独占一条
            if (string.Equals(Path.GetExtension(fullPath), ".json", StringComparison.OrdinalIgnoreCase)
                && !File.Exists(Path.ChangeExtension(fullPath, ".html")))
            {
                TryDelete(fullPath);
                return true;
            }
            var dir = Path.GetDirectoryName(fullPath) ?? Root;
            var rel = Path.GetRelativePath(Root, dir).Replace('\\', '/');
            if (rel == ".") rel = "";
            MoveToTrash(fullPath, rel, new FileInfo(fullPath).Length);
            return true;
        }
        catch { return false; }
    }

    /// <summary>从回收站恢复到原来的文件夹（同名时自动加序号），并重新传云端。</summary>
    public static async Task<(bool Ok, string Error, string Path)> RestoreAsync(TrashEntry entry)
    {
        try
        {
            var srcHtml = Path.Combine(TrashDir, entry.Id + ".html");
            var srcJson = Path.Combine(TrashDir, entry.Id + ".json");
            if (!File.Exists(srcHtml)) return (false, "回收站里的文件已经不在了", "");
            var dir = entry.From.Length == 0
                ? Root
                : Path.Combine(Root, entry.From.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(dir);
            var dst = UniquePath(dir, Path.GetFileNameWithoutExtension(entry.Name),
                Path.GetExtension(entry.Name));
            File.Move(srcHtml, dst);
            if (File.Exists(srcJson))
                File.Move(srcJson, Path.ChangeExtension(dst, ".json"), overwrite: true);
            Forget(dst);

            SaveTrash(TrashList().Where(x => x.Id != entry.Id).ToList());
            await TeachingCloud.UploadOneAsync(dst);   // 重新上传会撤掉云端的删除墓碑
            return (true, "", dst);
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message, ""); }
    }

    /// <summary>
    /// 彻底删除：只清理本机回收站里的文件与清单项。
    /// 云端副本在「移进回收站」那一刻已经按 file_id 删掉（没删成功的由同步索引里的待删记录继续补删），
    /// 这里绝不能再按路径去删云端：老回收站条目的原路径可能已经被重新生成的同名课件占用，
    /// 按路径删会把现在正常使用的课件从云端删掉并留下墓碑，同步时还会把本机那份也拖进回收站。
    /// </summary>
    public static Task<(int Ok, int Failed)> PurgeAsync(IEnumerable<TrashEntry> entries)
    {
        int ok = 0, failed = 0;
        var list = TrashList();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            try
            {
                var src = Path.Combine(TrashDir, entry.Id + ".html");
                var srcJson = Path.Combine(TrashDir, entry.Id + ".json");
                TryDelete(src);
                TryDelete(srcJson);
                // 文件被占用没删掉时保留清单项，下次还能再清；不假装成功把索引抹掉留下孤儿文件
                if (File.Exists(src) || File.Exists(srcJson)) { failed++; continue; }
                ids.Add(entry.Id);
                ok++;
            }
            catch { failed++; }
        }
        SaveTrash(list.Where(x => !ids.Contains(x.Id)).ToList());
        return Task.FromResult((ok, failed));
    }

    public static Task<(int Ok, int Failed)> PurgeAllAsync() => PurgeAsync(TrashList());

    /// <summary>
    /// 不进回收站、直接从库里和云端彻底删除一份课件。
    /// 删除后同步不会把它再拉回来。
    /// </summary>
    public static async Task<(bool Ok, string Error, string Sha)> HardDeleteAsync(CoursewareItem item)
    {
        var sha = item.Sha256;
        try
        {
            if (sha.Length == 0) sha = HashFile(item.Path);
        }
        catch { /* 算不出摘要就只按路径删 */ }

        var cloudRel = TeachingCloud.CloudPathOf(item.Path);
        try
        {
            TryDelete(item.Path);
            TryDelete(Path.ChangeExtension(item.Path, ".json"));
            if (File.Exists(item.Path)) return (false, "文件正被占用，关掉预览后再删", sha);
            Forget(item.Path);
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message, sha); }

        if (cloudRel.Length > 0)
        {
            var relJson = Path.ChangeExtension(cloudRel, ".json").Replace('\\', '/');
            await TeachingCloud.DeleteCloudAsync(cloudRel);
            await TeachingCloud.DeleteCloudAsync(relJson);
        }
        return (true, "", sha);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 被占用就下次再删 */ }
    }

    /// <summary>把教学标签写进 sidecar 并重传一次，云端与手机端立刻能按章节筛选。</summary>
    public static async Task<(int Ok, int Failed)> ApplyTagsAsync(IEnumerable<CoursewareItem> items, CoursewareTags tags)
    {
        int ok = 0, failed = 0;
        foreach (var item in items)
        {
            try
            {
                ApplyTags(item.Path, tags);
                Forget(item.Path);
                // sidecar 本身就是云端的一条记录（换电脑后错例 / 追问 / 课堂小结要能取回），
                // HTML 也重传一次：内容没变时服务端只刷新标签，版本号不涨
                await TeachingCloud.UploadOneAsync(Path.ChangeExtension(item.Path, ".json"));
                await TeachingCloud.UploadOneAsync(item.Path);
                ok++;
            }
            catch { failed++; }
        }
        return (ok, failed);
    }

    /// <summary>把标签写进指定课件的 sidecar（空值不覆盖已有标签）。</summary>
    public static void ApplyTags(string htmlPath, CoursewareTags tags)
    {
        var sidecar = Path.ChangeExtension(htmlPath, ".json");
        JsonObject obj;
        try
        {
            obj = File.Exists(sidecar)
                ? (JsonNode.Parse(File.ReadAllText(sidecar)) as JsonObject ?? new JsonObject())
                : new JsonObject();
        }
        catch { obj = new JsonObject(); }

        Set(obj, "term", tags.Term);
        Set(obj, "grade", tags.Grade);
        Set(obj, "subject", tags.Subject);
        Set(obj, "textbook", tags.Textbook);
        Set(obj, "chapter", tags.ChapterId);
        Set(obj, "chapter_name", tags.ChapterName);
        if (tags.ChapterPath.Length > 0)
            obj["chapter_path"] = new JsonArray(tags.ChapterPath
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        obj["context_at"] = DateTime.Now.ToString("s");
        File.WriteAllText(sidecar, obj.ToJsonString(JsonOpts));
    }

    /// <summary>只改 sidecar 里的一个字符串字段（改名用）。</summary>
    public static void WriteField(string htmlPath, string key, string value)
    {
        var sidecar = Path.ChangeExtension(htmlPath, ".json");
        try
        {
            var obj = File.Exists(sidecar)
                ? (JsonNode.Parse(File.ReadAllText(sidecar)) as JsonObject ?? new JsonObject())
                : new JsonObject();
            obj[key] = value;
            File.WriteAllText(sidecar, obj.ToJsonString(JsonOpts));
        }
        catch { /* 元数据失败不影响文件本身 */ }
    }

    // ══════════════════ 文件夹 ══════════════════

    public static (bool Ok, string Error, string Rel) CreateFolder(string parentRel, string name)
    {
        var clean = SafeFileName(name);
        if (clean.Length == 0) return (false, "文件夹名不能为空", "");
        var rel = parentRel.Length == 0 ? clean : parentRel + "/" + clean;
        if (rel.Split('/').Length > MaxFolderDepth)
            return (false, $"最多 {MaxFolderDepth} 层文件夹", "");
        var full = Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));
        if (Directory.Exists(full)) return (false, "同名文件夹已存在", rel);
        try
        {
            Directory.CreateDirectory(full);
            return (true, "", rel);
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message, rel); }
    }

    /// <summary>重命名文件夹：云端旧路径逐份清理，避免同步把旧目录拉回来。</summary>
    public static async Task<(bool Ok, string Error)> RenameFolderAsync(string rel, string newName)
    {
        var clean = SafeFileName(newName);
        if (clean.Length == 0) return (false, "文件夹名不能为空");
        var parent = rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "";
        var target = parent.Length == 0 ? clean : parent + "/" + clean;
        if (string.Equals(rel, target, StringComparison.OrdinalIgnoreCase)) return (true, "");
        var full = Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));
        var to = Path.Combine(Root, target.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(full)) return (false, "文件夹不存在");
        if (Directory.Exists(to)) return (false, "同名文件夹已存在");
        try
        {
            var under = Scan().Where(x => x.Folder == rel || x.Folder.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase)).ToList();
            Directory.Move(full, to);
            var root = Root;
            foreach (var item in under)
            {
                // 云端按 file_id 改路径：整文件夹改名后，各端看到的还是同一批文件、同一个名字
                var oldRel = Path.GetRelativePath(root, item.Path).Replace('\\', '/');
                var newPath = Path.Combine(to, Path.GetRelativePath(full, item.Path));
                var newRel = Path.GetRelativePath(root, newPath).Replace('\\', '/');
                await TeachingCloud.MoveCloudAsync(oldRel, newRel);
                await TeachingCloud.MoveCloudAsync(
                    Path.ChangeExtension(oldRel, ".json"), Path.ChangeExtension(newRel, ".json"));
                await TeachingCloud.UploadOneAsync(newPath);
            }
            return (true, "");
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message); }
    }

    /// <summary>删除文件夹及其中的全部资料（本地 + 云端）。</summary>
    public static async Task<(bool Ok, string Error, int Count)> DeleteFolderAsync(string rel)
    {
        var full = Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(full)) return (false, "文件夹不存在", 0);
        try
        {
            var items = Scan().Where(x => x.Folder == rel || x.Folder.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var item in items) await TrashAsync(item);
            if (Directory.Exists(full))
                Directory.Delete(full, recursive: true);
            return (true, "", items.Count);
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message, 0); }
    }

    // ══════════════════ 工具 ══════════════════

    public static string SafeFileName(string name)
    {
        var s = (name ?? "").Trim();
        foreach (var ch in Path.GetInvalidFileNameChars()) s = s.Replace(ch, '_');
        s = s.Replace('/', '_').Replace('\\', '_').Trim('.', ' ');
        return s.Length > 80 ? s[..80] : s;
    }

    // ══════════════════ 批量移动 / 导出导入 ══════════════════

    /// <summary>批量移动到某个文件夹（拖拽、右键都走这里）。</summary>
    public static async Task<(int Ok, int Failed, string Error)> MoveManyAsync(
        IEnumerable<CoursewareItem> items, string targetFolder)
    {
        int ok = 0, failed = 0;
        var firstError = "";
        foreach (var item in items)
        {
            if (item.Folder == targetFolder) continue;
            var (good, error, _) = await MoveAsync(item, targetFolder);
            if (good) ok++;
            else { failed++; if (firstError.Length == 0) firstError = error; }
        }
        return (ok, failed, firstError);
    }

    /// <summary>
    /// 导出成 .novacw（zip）：每份课件的 HTML + sidecar，保留原来的相对目录。
    /// 生成的 HTML 已经把音频、图片都内嵌了，所以单份文件就能独立播放。
    /// </summary>
    public static (bool Ok, string Error) Export(IEnumerable<CoursewareItem> items, string zipPath)
    {
        try
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            var root = Root;
            var count = 0;
            foreach (var item in items)
            {
                var rel = Path.GetRelativePath(root, item.Path).Replace('\\', '/');
                zip.CreateEntryFromFile(item.Path, rel, CompressionLevel.Optimal);
                var side = Path.ChangeExtension(item.Path, ".json");
                if (File.Exists(side))
                    zip.CreateEntryFromFile(side, Path.ChangeExtension(rel, ".json"), CompressionLevel.Optimal);
                count++;
            }
            var manifest = zip.CreateEntry("nova-courseware.json");
            using var writer = new StreamWriter(manifest.Open());
            writer.Write(JsonSerializer.Serialize(new
            {
                app = "nova-browser",
                version = 1,
                count,
                exported_at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            }, JsonOpts));
            return (true, "");
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message); }
    }

    /// <summary>
    /// 导入 .novacw / zip 到指定文件夹：解出 HTML + sidecar，重名自动加序号，并立刻传云端。
    /// <para>
    /// 同名处理：内容完全一样 → 跳过（不产生第二份）；内容不同且 overwrite=true → 旧版移进回收站再写入；
    /// overwrite=false → 自动改名保留两份。
    /// </para>
    /// </summary>
    public static async Task<(int Ok, int Skipped, int Failed, string Error)> ImportAsync(
        string zipPath, string targetFolder, bool overwrite = false)
    {
        int ok = 0, skipped = 0, failed = 0;
        var firstError = "";
        try
        {
            var target = TargetDir(targetFolder);
            Directory.CreateDirectory(target);
            var baseDepth = targetFolder.Length == 0 ? 0 : targetFolder.Split('/').Length;

            // 同内容不再产生副本：先按大小分桶，只对大小相同的文件比内容（几乎不花时间）
            var bySize = new Dictionary<long, List<string>>();
            try
            {
                foreach (var f in Directory.EnumerateFiles(Root, "*.html", SearchOption.AllDirectories))
                {
                    try
                    {
                        var rel = Path.GetRelativePath(Root, f).Replace('\\', '/');
                        if (IsInternal(rel)) continue;
                        var len = new FileInfo(f).Length;
                        if (!bySize.TryGetValue(len, out var list)) bySize[len] = list = [];
                        list.Add(f);
                    }
                    catch { /* 单个读不到就跳过 */ }
                }
            }
            catch { /* 索引建不起来就退化成按文件名判重 */ }

            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                if (!entry.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) continue;
                if (entry.FullName.Contains("..", StringComparison.Ordinal)) continue;
                try
                {
                    if (bySize.TryGetValue(entry.Length, out var sameSize) &&
                        sameSize.Any(p => SameContent(entry, p)))
                    {
                        skipped++;
                        continue;
                    }
                    var innerDir = (Path.GetDirectoryName(entry.FullName) ?? "").Replace('\\', '/');
                    if (innerDir.Length > 0 && baseDepth + innerDir.Split('/').Length > MaxFolderDepth)
                        innerDir = "";   // 太深就放到当前目录，别把层级撑破
                    var dir = innerDir.Length == 0
                        ? target
                        : Path.Combine(target, innerDir.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(dir);

                    var baseName = SafeFileName(Path.GetFileNameWithoutExtension(entry.FullName));
                    var dst = Path.Combine(dir, baseName + ".html");
                    if (File.Exists(dst))
                    {
                        if (SameContent(entry, dst))
                        {
                            skipped++;
                            continue;
                        }
                        if (overwrite)
                        {
                            var folderRel = Path.GetRelativePath(Root, dir).Replace('\\', '/');
                            if (folderRel == ".") folderRel = "";
                            var cloudRel = TeachingCloud.CloudPathOf(dst);
                            MoveToTrash(dst, folderRel, new FileInfo(dst).Length);
                            if (cloudRel.Length > 0)
                            {
                                await TeachingCloud.DeleteCloudAsync(cloudRel);
                                await TeachingCloud.DeleteCloudAsync(
                                    Path.ChangeExtension(cloudRel, ".json").Replace('\\', '/'));
                            }
                        }
                        else dst = UniquePath(dir, baseName, ".html");
                    }

                    entry.ExtractToFile(dst, overwrite: true);
                    // 新落地的文件也进索引：同一个包里两条同内容也只留一份
                    if (!bySize.TryGetValue(entry.Length, out var added)) bySize[entry.Length] = added = [];
                    if (!added.Contains(dst, StringComparer.OrdinalIgnoreCase)) added.Add(dst);

                    var sideEntry = zip.GetEntry(Path.ChangeExtension(entry.FullName, ".json"));
                    if (sideEntry is not null)
                        sideEntry.ExtractToFile(Path.ChangeExtension(dst, ".json"), overwrite: true);

                    Forget(dst);
                    await TeachingCloud.UploadOneAsync(dst);
                    ok++;
                }
                catch (Exception ex) { failed++; if (firstError.Length == 0) firstError = ex.GetBaseException().Message; }
            }
        }
        catch (Exception ex) { return (0, 0, 0, ex.GetBaseException().Message); }
        return (ok, skipped, failed, firstError);
    }

    /// <summary>
    /// 把 PowerPoint（.pptx / .ppsx / .pptm）转成单文件 HTML 课件：按原版式还原文字、图片、表格，
    /// 图片内嵌、播放器里 ← → 翻页；写 sidecar（标题 / 归属 / 来源 / 转换提示）并立刻传云端。
    /// </summary>
    public static async Task<(bool Ok, string Error, string Path, int Slides, List<string> Warnings)>
        ImportPptxAsync(string pptxPath, string folder, CoursewareTags? tags)
    {
        try
        {
            // 转换（尤其图片重压）放到后台，界面不会卡住
            var conv = await Task.Run(() => PptxToHtml.Convert(pptxPath));
            if (!conv.Ok) return (false, conv.Error, "", 0, conv.Warnings);

            var dir = TargetDir(folder);
            Directory.CreateDirectory(dir);
            var title = conv.Title.Length > 0 ? conv.Title : Path.GetFileNameWithoutExtension(pptxPath);
            var dst = UniquePath(dir, SafeFileName(title), ".html");
            File.WriteAllText(dst, conv.Html, new UTF8Encoding(false));

            // PPT 是整课播放的片子；放进根目录也按「整课」登记，别混进「讲题」
            var kind = folder.Length == 0 ? "whole" : KindFromFolder(folder);
            var obj = new JsonObject
            {
                ["title"] = title,
                ["kind"] = kind,
                ["created"] = DateTime.Now.ToString("s"),
                ["updated"] = DateTime.Now.ToString("s"),
                ["warnings"] = new JsonArray(conv.Warnings.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray()),
                ["source"] = new JsonObject
                {
                    ["format"] = "pptx",
                    ["original"] = pptxPath,
                    ["slides"] = conv.Slides,
                    ["converted_at"] = DateTime.Now.ToString("s"),
                },
            };
            if (tags is not null)
            {
                Set(obj, "term", tags.Term);
                Set(obj, "grade", tags.Grade);
                Set(obj, "subject", tags.Subject);
                Set(obj, "textbook", tags.Textbook);
                Set(obj, "chapter", tags.ChapterId);
                Set(obj, "chapter_name", tags.ChapterName);
                if (tags.ChapterPath.Length > 0)
                    obj["chapter_path"] = new JsonArray(tags.ChapterPath
                        .Split('/', StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            }
            TeachingContext.Current.Apply(obj, kind);
            // 教案 / 练习单挂进备课包：否则「同课教案」里看不到导入的教案，整课生成等于没教案
            if (kind is "lesson-plan" or "worksheet")
            {
                var pack = LessonPack.Ensure(title, Tag(obj, "grade"), Tag(obj, "subject"), Tag(obj, "term"),
                    Tag(obj, "textbook"), Tag(obj, "chapter"), Tag(obj, "chapter_name"));
                obj["pack_id"] = pack.Id;
                obj["pack_role"] = kind == "lesson-plan" ? "plan" : "sheet";
                obj["pack_title"] = pack.Title;
            }
            File.WriteAllText(Path.ChangeExtension(dst, ".json"), obj.ToJsonString(JsonOpts));

            Forget(dst);
            await TeachingCloud.UploadOneAsync(dst);
            return (true, "", dst, conv.Slides, conv.Warnings);
        }
        catch (Exception ex)
        {
            return (false, ex.GetBaseException().Message, "", 0, []);
        }
    }

    /// <summary>
    /// 把 Word（.docx）/ PDF 转成教案或练习单（A4 打印版 HTML），放进指定文件夹并同步云端。
    /// 目标文件夹决定类型：<c>教案</c> → lesson-plan，<c>练习单</c> → worksheet。
    /// </summary>
    public static async Task<(bool Ok, string Error, string Path, int Pages, List<string> Warnings)>
        ImportDocAsync(string docPath, string folder, CoursewareTags? tags)
    {
        try
        {
            var ext = Path.GetExtension(docPath).ToLowerInvariant();
            var kind = KindFromFolder(folder);
            if (kind is not ("lesson-plan" or "worksheet"))
                kind = ext == ".pdf" ? "worksheet" : "lesson-plan";

            string title, body, css, format;
            int pages;
            List<string> warnings;
            if (ext == ".pdf")
            {
                var conv = await PdfToHtml.ConvertAsync(docPath);
                if (!conv.Ok) return (false, conv.Error, "", 0, conv.Warnings);
                title = conv.Title;
                body = conv.BodyHtml;
                css = PdfToHtml.Css;
                pages = conv.Pages;
                warnings = conv.Warnings;
                format = "pdf";
            }
            else
            {
                var conv = await Task.Run(() => DocxToHtml.Convert(docPath));
                if (!conv.Ok) return (false, conv.Error, "", 0, conv.Warnings);
                title = LessonPack.PreferLessonTitle(conv.Title, docPath);
                body = conv.BodyHtml;
                css = DocxToHtml.Css;
                pages = 0;
                warnings = conv.Warnings;
                format = "docx";
            }

            var kindLabel = kind == "worksheet" ? "练习单" : "教案";
            var meta = $"{kindLabel} · 由 {(format == "pdf" ? "PDF" : "Word")} 导入 · {DateTime.Now:yyyy-MM-dd}";
            var html = TeachingDocHtml.BuildImported(title, meta, kindLabel, body,
                fillLine: kind == "worksheet", extraCss: css);

            var dir = TargetDir(folder);
            Directory.CreateDirectory(dir);
            var dst = UniquePath(dir, SafeFileName(title), ".html");
            File.WriteAllText(dst, html, new UTF8Encoding(false));

            var obj = new JsonObject
            {
                ["title"] = title,
                ["kind"] = kind,
                ["created"] = DateTime.Now.ToString("s"),
                ["updated"] = DateTime.Now.ToString("s"),
                ["warnings"] = new JsonArray(warnings.Select(w => (JsonNode)JsonValue.Create(w)!).ToArray()),
                ["source"] = new JsonObject
                {
                    ["format"] = format,
                    ["original"] = docPath,
                    ["pages"] = pages,
                    ["converted_at"] = DateTime.Now.ToString("s"),
                },
            };
            if (tags is not null)
            {
                Set(obj, "term", tags.Term);
                Set(obj, "grade", tags.Grade);
                Set(obj, "subject", tags.Subject);
                Set(obj, "textbook", tags.Textbook);
                Set(obj, "chapter", tags.ChapterId);
                Set(obj, "chapter_name", tags.ChapterName);
                if (tags.ChapterPath.Length > 0)
                    obj["chapter_path"] = new JsonArray(tags.ChapterPath
                        .Split('/', StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            }
            TeachingContext.Current.Apply(obj, kind);
            // 导入的教案 / 练习单挂进备课包：整课生成才能按课题找到它
            if (kind is "lesson-plan" or "worksheet")
            {
                var pack = LessonPack.Ensure(title, Tag(obj, "grade"), Tag(obj, "subject"), Tag(obj, "term"),
                    Tag(obj, "textbook"), Tag(obj, "chapter"), Tag(obj, "chapter_name"));
                obj["pack_id"] = pack.Id;
                obj["pack_role"] = kind == "lesson-plan" ? "plan" : "sheet";
                obj["pack_title"] = pack.Title;
            }
            File.WriteAllText(Path.ChangeExtension(dst, ".json"), obj.ToJsonString(JsonOpts));

            Forget(dst);
            await TeachingCloud.UploadOneAsync(dst);
            return (true, "", dst, pages, warnings);
        }
        catch (Exception ex)
        {
            return (false, ex.GetBaseException().Message, "", 0, []);
        }
    }

    /// <summary>导入前先看一眼：总份数、完全相同的（可直接跳过）、同名但内容不同的（要问是否覆盖）。</summary>
    public static (int Total, int Same, List<string> Conflicts) InspectImport(string zipPath, string targetFolder)
    {
        var conflicts = new List<string>();
        int total = 0, same = 0;
        try
        {
            var target = TargetDir(targetFolder);
            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                if (!entry.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) continue;
                if (entry.FullName.Contains("..", StringComparison.Ordinal)) continue;
                total++;
                var innerDir = (Path.GetDirectoryName(entry.FullName) ?? "").Replace('\\', '/');
                var dir = innerDir.Length == 0
                    ? target
                    : Path.Combine(target, innerDir.Replace('/', Path.DirectorySeparatorChar));
                var dst = Path.Combine(dir, SafeFileName(Path.GetFileNameWithoutExtension(entry.FullName)) + ".html");
                if (!File.Exists(dst)) continue;
                if (SameContent(entry, dst)) same++;
                else conflicts.Add(Path.GetFileNameWithoutExtension(entry.FullName));
            }
        }
        catch { /* 打不开的包交给 ImportAsync 报错 */ }
        return (total, same, conflicts);
    }

    private static string TargetDir(string targetFolder)
        => targetFolder.Length == 0
            ? Root
            : Path.Combine(Root, targetFolder.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>包里的文件与已有的同名文件是否一模一样（同大小 + 同 SHA256）。</summary>
    private static bool SameContent(ZipArchiveEntry entry, string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length != entry.Length) return false;
            using var existing = info.OpenRead();
            using var incoming = entry.Open();
            var a = System.Security.Cryptography.SHA256.HashData(existing);
            var b = System.Security.Cryptography.SHA256.HashData(incoming);
            return a.AsSpan().SequenceEqual(b);
        }
        catch { return false; }
    }

    private static string UniquePath(string dir, string baseName, string ext)
    {
        var path = Path.Combine(dir, baseName + ext);
        for (var i = 2; File.Exists(path); i++)
            path = Path.Combine(dir, $"{baseName} ({i}){ext}");
        return path;
    }

    private static void Set(JsonObject obj, string key, string value)
    {
        if (value.Length == 0) return;
        obj[key] = value;
    }

    private static string Tag(JsonObject obj, string key)
        => obj.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : "";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
