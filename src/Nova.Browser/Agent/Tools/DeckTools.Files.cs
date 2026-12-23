using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nova.Browser.Agent.Tools;

/// <summary>
/// 通用文件工具（对标 coding IDE 的 ls / read / grep / write / edit）：
/// 只允许在课件库（courseware）、agent 工作区（workspace）、agent 目录、契约规范包（contract）、教材目录（textbook）内读取；
/// 写入只允许工作区与课件库，且统一经权限闸确认。
/// </summary>
public static partial class DeckTools
{
    public static void RegisterFiles(ToolRegistry r)
    {
        r.Register(FileList());
        r.Register(FileRead());
        r.Register(FileSearch());
        r.Register(FileWrite());
        r.Register(FileEdit());
        r.Register(FileCopy());
        r.Register(FileMove());
        r.Register(FileDelete());
        r.Register(FileMkdir());
        r.Register(FileHash());
    }

    internal static string AgentWorkspaceDir
    {
        get
        {
            var dir = Path.Combine(App.DataRoot, "agent", "workspace");
            try { Directory.CreateDirectory(dir); } catch { /* 目录不可用时由读写报错 */ }
            return dir;
        }
    }

    private static List<(string Name, string Dir)> FileReadRoots()
    {
        var list = new List<(string, string)>();
        void Add(string name, string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try { list.Add((name, Path.GetFullPath(dir))); } catch { /* 非法路径跳过 */ }
        }
        Add("workspace", AgentWorkspaceDir);
        Add("courseware", CoursewareStore.Root);
        Add("agent", Path.Combine(App.DataRoot, "agent"));
        Add("contract", ContractPack.InstallDir);
        Add("textbook", AppSettings.GetTextbookFolder());
        foreach (var d in AgentUiPrefs.GetAuthorizedDirs())
            Add(AuthorizedRootName(d), d.Path);
        return list;
    }

    private static List<(string Name, string Dir)> FileWriteRoots()
    {
        var list = new List<(string, string)>();
        void Add(string name, string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try { list.Add((name, Path.GetFullPath(dir))); } catch { /* 非法路径跳过 */ }
        }
        Add("workspace", AgentWorkspaceDir);
        Add("courseware", CoursewareStore.Root);
        foreach (var d in AgentUiPrefs.GetAuthorizedDirs())
            if (d.Writable) Add(AuthorizedRootName(d), d.Path);
        return list;
    }

    private static string AuthorizedRootName(AgentAuthorizedDir d)
    {
        var label = string.IsNullOrWhiteSpace(d.Label) ? Path.GetFileName(d.Path) : d.Label;
        if (string.IsNullOrWhiteSpace(label)) label = "目录";
        return "dir:" + label;
    }

    private static string? FileAliasRoot(string head) => head switch
    {
        "workspace" or "工作区" => AgentWorkspaceDir,
        "courseware" or "课件库" => CoursewareStore.Root,
        "aid-drafts" or "aid" or "draft" or "drafts" or "教具草稿" => Path.Combine(App.DataRoot, "agent", "aid-drafts"),
        "agent" => Path.Combine(App.DataRoot, "agent"),
        "contract" or "契约" => ContractPack.InstallDir,
        "textbook" or "教材" => AppSettings.GetTextbookFolder(),
        _ => null,
    };

    internal static bool IsPathInside(string full, string dir)
    {
        try
        {
            var d = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var f = Path.GetFullPath(full);
            if (string.Equals(f, d, StringComparison.OrdinalIgnoreCase)) return true;
            return f.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// 解析模型给的文件路径：支持别名前缀（courseware/、workspace/、agent/、contract/、textbook/）；
    /// 相对路径默认落在工作区；绝对路径必须在允许的根目录内。forWrite=true 时只允许工作区与课件库。
    /// </summary>
    internal static bool TryResolveAgentPath(string? raw, bool forWrite, out string full, out string error, out string rootName)
    {
        full = "";
        rootName = "";
        error = "";
        var p = (raw ?? "").Trim().Trim('"');
        if (p.Length == 0)
        {
            error = "缺少 path";
            return false;
        }
        p = p.Replace('\\', '/');
        var slash = p.IndexOf('/');
        var head = (slash >= 0 ? p[..slash] : p).ToLowerInvariant();
        var rest = slash >= 0 ? p[(slash + 1)..] : "";
        string candidate;
        var alias = FileAliasRoot(head);
        if (alias is not null)
            candidate = Path.Combine(alias, rest.Replace('/', Path.DirectorySeparatorChar));
        else if (head is "dir" or "dirs" or "auth" or "授权" or "授权目录")
        {
            // 老师授权的工作目录：dir/<名称>/…（名称见上下文的授权目录列表）
            var segSlash = rest.IndexOf('/');
            var dirAlias = (segSlash >= 0 ? rest[..segSlash] : rest).Trim();
            var dirRest = segSlash >= 0 ? rest[(segSlash + 1)..] : "";
            var grant = AgentUiPrefs.FindAuthorizedDir(dirAlias);
            if (grant is null)
            {
                error = "未找到老师授权的工作目录：" + dirAlias + "（名称见本轮上下文里的授权目录列表）";
                return false;
            }
            candidate = Path.Combine(grant.Path, dirRest.Replace('/', Path.DirectorySeparatorChar));
        }
        else if (Path.IsPathRooted(p))
            candidate = p;
        else
        {
            candidate = Path.Combine(AgentWorkspaceDir, p.Replace('/', Path.DirectorySeparatorChar));
            // 模型常直接写教具草稿文件名（如 正方体截面.html）：工作区没有同名文件时，回退到教具草稿目录
            if (!File.Exists(candidate) && p.IndexOf('/') < 0)
            {
                var draftGuess = Path.Combine(App.DataRoot, "agent", "aid-drafts", p);
                if (File.Exists(draftGuess)) candidate = draftGuess;
            }
        }

        try { full = Path.GetFullPath(candidate); }
        catch
        {
            error = "路径不合法：" + raw;
            return false;
        }

        // 教具草稿目录是 agent 的临时沙盒：视同工作区，读写/局部替换自动放行，不弹确认卡
        if (forWrite && IsPathInside(full, Path.Combine(App.DataRoot, "agent", "aid-drafts")))
        {
            rootName = "workspace";
            return true;
        }

        var roots = forWrite ? FileWriteRoots() : FileReadRoots();
        foreach (var (name, dir) in roots)
        {
            if (!IsPathInside(full, dir)) continue;
            rootName = name;
            return true;
        }
        error = forWrite
            ? "只能写入工作区（workspace）、课件库（courseware）或老师勾选了「可写」的授权工作目录（dir/<名称>/…）内的文件；相对路径默认在工作区。"
            : "只能读取课件库（courseware）、工作区（workspace）、agent、契约规范包（contract）、教材目录（textbook）以及老师授权的工作目录（dir/<名称>/… 或绝对路径）内的文件。";
        return false;
    }

    internal static bool WildcardMatch(string text, string pattern)
    {
        if (string.IsNullOrEmpty(pattern) || pattern == "*") return true;
        var sb = new StringBuilder("^");
        foreach (var ch in pattern)
        {
            switch (ch)
            {
                case '*': sb.Append(".*"); break;
                case '?': sb.Append('.'); break;
                default: sb.Append(Regex.Escape(ch.ToString())); break;
            }
        }
        sb.Append('$');
        try { return Regex.IsMatch(text ?? "", sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.Singleline); }
        catch { return false; }
    }

    private static List<string> SplitGlobs(string? glob)
        => (glob ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static bool MatchAnyGlob(string name, string rel, List<string> globs)
    {
        if (globs.Count == 0) return true;
        return globs.Any(g => WildcardMatch(name, g) || WildcardMatch(rel, g));
    }

    /// <summary>按文本读文件：过大的或二进制文件返回空并给出原因；.docx 用内置 DocxReader 抽正文。</summary>
    internal static (string? Text, string Error) ReadTextFile(string path, int maxBytes = 5_000_000)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return (null, "文件不存在：" + path);
            if (info.Length > maxBytes) return (null, $"文件太大（{info.Length / 1024} KB），超过 {maxBytes / 1024} KB 上限");
            if (string.Equals(info.Extension, ".docx", StringComparison.OrdinalIgnoreCase))
            {
                try { return (DocxReader.ReadText(path), ""); }
                catch (Exception ex) { return (null, "读取 .docx 失败：" + ex.GetBaseException().Message); }
            }
            var bytes = File.ReadAllBytes(path);
            if (IsBinary(bytes)) return (null, "这看起来是二进制文件，不能按文本读取（支持文本格式与 .docx）");
            using var ms = new MemoryStream(bytes);
            using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return (reader.ReadToEnd(), "");
        }
        catch (Exception ex) { return (null, "读取失败：" + ex.GetBaseException().Message); }
    }

    private static bool IsBinary(byte[] bytes)
    {
        var n = Math.Min(bytes.Length, 8192);
        for (var i = 0; i < n; i++)
            if (bytes[i] == 0) return true;
        return false;
    }

    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        if (text.Length == 0) return lines;
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                lines.Add(sb.ToString());
                sb.Clear();
            }
            else if (ch == '\n')
            {
                lines.Add(sb.ToString());
                sb.Clear();
            }
            else sb.Append(ch);
        }
        lines.Add(sb.ToString());
        return lines;
    }

    private static string ClipPreview(string text, int max = 60)
    {
        var one = (text ?? "").Replace("\r", "").Replace("\n", " ").Trim();
        return one.Length <= max ? one : one[..max] + "…";
    }

    private static AgentTool FileList() => new()
    {
        Name = "file.list",
        Brief = "列出目录文件",
        Description = "列出目录内容（名字 / 是否目录 / 大小 / 修改时间）。path 可用别名前缀：courseware/课件库、workspace/工作区（省略或相对路径默认）、agent、contract/契约规范包、textbook/教材，以及老师授权工作目录 dir/<名称>/… 或绝对路径。pattern 可按通配符过滤（如 *.html,*.json）；recursive 默认 false；limit 默认 100（最多 500）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "目录（默认 workspace）" },
                ["pattern"] = new JsonObject { ["type"] = "string", ["description"] = "可选：文件名通配符，如 *.html,*.json" },
                ["recursive"] = new JsonObject { ["type"] = "boolean", ["description"] = "是否递归子目录，默认 false" },
                ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "最多返回条数，默认 100（最多 500）" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var raw = GetStr(args, "path", "").Trim();
            if (raw.Length == 0) raw = "workspace";
            if (!TryResolveAgentPath(raw, forWrite: false, out var full, out var err, out var rootName))
                return ToolResult.Fail(err);
            var pattern = GetStr(args, "pattern", "").Trim();
            var recursive = GetBool(args, "recursive", false);
            var limit = Math.Clamp(GetInt(args, "limit", 100), 1, 500);
            var result = await Task.Run(() =>
            {
                if (!Directory.Exists(full))
                    return (Entries: new List<JsonObject>(), Total: 0, Error: File.Exists(full) ? "这是文件，不是目录：" + full : "目录不存在：" + full);
                var globs = SplitGlobs(pattern);
                var entries = new List<(bool Dir, string Name, string Path, long Size, DateTime Modified)>();
                try
                {
                    var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                    foreach (var dir in Directory.EnumerateDirectories(full, "*", option))
                    {
                        var name = System.IO.Path.GetFileName(dir);
                        if (name is ".trash" or ".git" or "node_modules") continue;
                        if (globs.Count > 0 && !MatchAnyGlob(name, System.IO.Path.GetRelativePath(full, dir).Replace('\\', '/'), globs)) continue;
                        entries.Add((true, name, dir, 0, Directory.GetLastWriteTime(dir)));
                    }
                    foreach (var file in Directory.EnumerateFiles(full, "*", option))
                    {
                        var rel = System.IO.Path.GetRelativePath(full, file).Replace('\\', '/');
                        if (rel.Contains("/.trash/", StringComparison.OrdinalIgnoreCase) || rel.StartsWith(".trash/", StringComparison.OrdinalIgnoreCase)) continue;
                        var name = System.IO.Path.GetFileName(file);
                        if (globs.Count > 0 && !MatchAnyGlob(name, rel, globs)) continue;
                        var fi = new FileInfo(file);
                        entries.Add((false, name, file, fi.Length, fi.LastWriteTime));
                    }
                }
                catch (Exception ex) { return (Entries: new List<JsonObject>(), Total: 0, Error: "列目录失败：" + ex.GetBaseException().Message); }
                entries.Sort((a, b) => a.Dir == b.Dir ? string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase) : (a.Dir ? -1 : 1));
                var total = entries.Count;
                var list = new List<JsonObject>();
                foreach (var e in entries.Take(limit))
                {
                    list.Add(new JsonObject
                    {
                        ["name"] = e.Name,
                        ["path"] = e.Path,
                        ["isDir"] = e.Dir,
                        ["size"] = e.Size,
                        ["modified"] = e.Modified.ToString("yyyy-MM-dd HH:mm"),
                    });
                }
                return (Entries: list, Total: total, Error: "");
            }, ct);
            if (result.Error.Length > 0) return ToolResult.Fail(result.Error);
            var arr = new JsonArray();
            foreach (var e in result.Entries) arr.Add(e);
            var data = new JsonObject
            {
                ["path"] = full,
                ["root"] = rootName,
                ["total"] = result.Total,
                ["count"] = result.Entries.Count,
                ["entries"] = arr,
            };
            var summary = result.Total == 0
                ? $"目录 {full} 是空的（或没有匹配项）"
                : $"目录 {full}：共 {result.Total} 项" + (result.Total > result.Entries.Count ? $"，显示前 {result.Entries.Count} 项" : "");
            return ToolResult.Success(summary, data);
        },
    };

    private static AgentTool FileRead() => new()
    {
        Name = "file.read",
        Brief = "读取文本文件",
        Description = "读取文本文件内容（支持分段：offset 从第几行开始，默认 1；limit 读多少行，默认 200，最多 2000；maxChars 限制返回字数，默认 60000，最多 200000）。可读课件库（courseware/…）、工作区（workspace/…）、agent、契约规范包（contract/guide.md 等）、教材目录，以及老师在【当前上下文】里授权的工作目录（用 dir/<名称>/… 或绝对路径；.docx 也会自动抽正文）；二进制 / 超大文件会被拒绝，可用 file.search 定位内容。返回 content / totalLines / startLine / endLine / truncated / nextOffset。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "文件路径（可用 courseware/… 等别名或相对工作区路径）" },
                ["offset"] = new JsonObject { ["type"] = "integer", ["description"] = "起始行号（从 1 开始），默认 1" },
                ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "最多读多少行，默认 200（最多 2000）" },
                ["maxChars"] = new JsonObject { ["type"] = "integer", ["description"] = "最多返回多少字符，默认 60000（最多 200000）" },
            },
            ["required"] = new JsonArray("path"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var raw = GetStr(args, "path", "").Trim();
            if (!TryResolveAgentPath(raw, forWrite: false, out var full, out var err, out var rootName))
                return ToolResult.Fail(err);
            if (Directory.Exists(full)) return ToolResult.Fail("这是目录，不是文件；可用 file.list 查看目录内容");
            var offset = Math.Max(1, GetInt(args, "offset", 1));
            var limit = Math.Clamp(GetInt(args, "limit", 200), 1, 2000);
            var maxChars = Math.Clamp(GetInt(args, "maxChars", 60000), 500, 200000);
            var result = await Task.Run(() =>
            {
                var (text, readErr) = ReadTextFile(full);
                if (text is null) return (Text: (string?)null, Lines: new List<string>(), Total: 0, End: 0, Truncated: false, Error: readErr);
                var lines = SplitLines(text);
                return (Text: (string?)text, Lines: lines, Total: lines.Count, End: 0, Truncated: false, Error: "");
            }, ct);
            if (result.Text is null) return ToolResult.Fail(result.Error);
            var lines = result.Lines;
            var total = result.Total;
            if (offset > total + 1)
                return ToolResult.Fail($"起始行 {offset} 超出范围：共 {total} 行");
            var sb = new StringBuilder();
            var end = offset - 1;
            var truncated = false;
            for (var i = offset - 1; i < total && i < offset - 1 + limit; i++)
            {
                var line = lines[i];
                if (sb.Length + line.Length + 1 > maxChars)
                {
                    if (sb.Length == 0)
                    {
                        // 单行太长：截断这一行
                        sb.Append(line[..Math.Min(line.Length, maxChars)]);
                        end = i + 1;
                    }
                    truncated = true;
                    break;
                }
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(line);
                end = i + 1;
            }
            if (end < total && end == offset - 1 + limit) truncated = true;
            if (offset > total) { end = total; }
            var nextOffset = truncated ? end + 1 : 0;
            var startLine = total == 0 ? 0 : Math.Min(offset, total);
            var data = new JsonObject
            {
                ["path"] = full,
                ["root"] = rootName,
                ["totalLines"] = total,
                ["startLine"] = startLine,
                ["endLine"] = end,
                ["content"] = sb.ToString(),
                ["truncated"] = truncated,
                ["nextOffset"] = nextOffset,
            };
            var summary = $"读取 {Path.GetFileName(full)}：共 {total} 行 / {result.Text.Length} 字符，本次第 {startLine}–{end} 行"
                          + (truncated ? $"，已截断（可用 offset={nextOffset} 继续读）" : "");
            return ToolResult.Success(summary, data);
        },
    };

    private static AgentTool FileSearch() => new()
    {
        Name = "file.search",
        Brief = "搜索文件内容",
        Description = "在目录或文件里搜索文本（类似 grep）：query 关键词或正则（regex=true）；path 默认 courseware（课件库），也可用 workspace/…、contract/… 等；glob 过滤文件名（如 *.json,*.yaml）；caseSensitive 默认 false；limit 默认 40（最多 200）。返回 matches[{path,line,text}] 与 truncated；跳过二进制与大于 2MB 的文件。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["query"] = new JsonObject { ["type"] = "string", ["description"] = "要搜索的文本或正则" },
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "可选：目录或文件，默认 courseware" },
                ["glob"] = new JsonObject { ["type"] = "string", ["description"] = "可选：文件名通配符，如 *.json,*.yaml" },
                ["regex"] = new JsonObject { ["type"] = "boolean", ["description"] = "query 是否按正则解释，默认 false" },
                ["caseSensitive"] = new JsonObject { ["type"] = "boolean", ["description"] = "是否区分大小写，默认 false" },
                ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "最多返回命中条数，默认 40（最多 200）" },
            },
            ["required"] = new JsonArray("query"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var query = GetStr(args, "query", "");
            if (query.Length == 0) return ToolResult.Fail("缺少 query（要搜索的内容）");
            var raw = GetStr(args, "path", "").Trim();
            if (raw.Length == 0) raw = "courseware";
            if (!TryResolveAgentPath(raw, forWrite: false, out var full, out var err, out var rootName))
                return ToolResult.Fail(err);
            var useRegex = GetBool(args, "regex", false);
            var caseSensitive = GetBool(args, "caseSensitive", false);
            var limit = Math.Clamp(GetInt(args, "limit", 40), 1, 200);
            var globs = SplitGlobs(GetStr(args, "glob", ""));
            Regex? rx = null;
            if (useRegex)
            {
                try { rx = new Regex(query, caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase); }
                catch (Exception ex) { return ToolResult.Fail("正则表达式不合法：" + ex.Message); }
            }
            var result = await Task.Run(() =>
            {
                var matches = new List<JsonObject>();
                var truncated = false;
                void ScanFile(string file)
                {
                    if (truncated) return;
                    try
                    {
                        var info = new FileInfo(file);
                        if (!info.Exists || info.Length > 2_000_000) return;
                        var (text, _) = ReadTextFile(file, 2_000_000);
                        if (text is null) return;
                        var lines = SplitLines(text);
                        for (var i = 0; i < lines.Count; i++)
                        {
                            var line = lines[i];
                            bool hit;
                            if (rx is not null) hit = rx.IsMatch(line);
                            else hit = line.Contains(query, caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
                            if (!hit) continue;
                            matches.Add(new JsonObject
                            {
                                ["path"] = file,
                                ["line"] = i + 1,
                                ["text"] = ClipPreview(line, 240),
                            });
                            if (matches.Count >= limit) { truncated = true; return; }
                        }
                    }
                    catch { /* 单个文件读不到就跳过 */ }
                }
                if (File.Exists(full)) ScanFile(full);
                else if (Directory.Exists(full))
                {
                    var files = new List<string>();
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                        {
                            var rel = System.IO.Path.GetRelativePath(full, file).Replace('\\', '/');
                            if (rel.StartsWith(".trash/", StringComparison.OrdinalIgnoreCase) || rel.Contains("/.trash/", StringComparison.OrdinalIgnoreCase)) continue;
                            if (rel.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase) || rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)) continue;
                            if (globs.Count > 0 && !MatchAnyGlob(System.IO.Path.GetFileName(file), rel, globs)) continue;
                            files.Add(file);
                            if (files.Count > 4000) break;
                        }
                    }
                    catch { /* 目录不可读就按已有列表 */ }
                    foreach (var file in files)
                    {
                        if (truncated) break;
                        ct.ThrowIfCancellationRequested();
                        ScanFile(file);
                    }
                }
                else return (Matches: matches, Truncated: truncated, Error: "路径不存在：" + full);
                return (Matches: matches, Truncated: truncated, Error: "");
            }, ct);
            if (result.Error.Length > 0) return ToolResult.Fail(result.Error);
            var arr = new JsonArray();
            foreach (var m in result.Matches) arr.Add(m);
            var data = new JsonObject
            {
                ["path"] = full,
                ["root"] = rootName,
                ["count"] = result.Matches.Count,
                ["truncated"] = result.Truncated,
                ["matches"] = arr,
            };
            var summary = result.Matches.Count == 0
                ? $"在 {full} 中没有找到「{ClipPreview(query, 30)}」"
                : $"在 {full} 找到 {result.Matches.Count} 处「{ClipPreview(query, 30)}」" + (result.Truncated ? "（已到达上限）" : "");
            return ToolResult.Success(summary, data);
        },
    };

    private static AgentTool FileWrite() => new()
    {
        Name = "file.write",
        Brief = "写入/新建文件",
        Description = "把文本写入文件（UTF-8）。只能写工作区（workspace，默认）、课件库（courseware）或老师勾选了「可写」的授权工作目录（dir/<名称>/…）；写课件库或授权目录会直接改原文件、绕过课件校验与合并，改课件优先用 deck.* 工具。path 可相对工作区；append=true 追加到末尾（默认覆盖）。会弹确认卡；内容与现有文件完全相同时不写也不弹卡。返回 path / bytes / created / updated。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "文件路径（相对工作区，或 courseware/… 等）" },
                ["content"] = new JsonObject { ["type"] = "string", ["description"] = "要写入的文本内容" },
                ["append"] = new JsonObject { ["type"] = "boolean", ["description"] = "可选：追加到文件末尾，默认覆盖" },
            },
            ["required"] = new JsonArray("path", "content"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var raw = GetStr(args, "path", "").Trim();
            if (!TryResolveAgentPath(raw, forWrite: true, out var full, out var err, out var rootName))
                return ToolResult.Fail(err);
            if (Directory.Exists(full)) return ToolResult.Fail("目标是目录，不能当文件写入：" + full);
            var content = GetStr(args, "content", "");
            var append = GetBool(args, "append", false);
            var existed = File.Exists(full);
            var finalText = content;
            if (append && existed)
            {
                try { finalText = File.ReadAllText(full) + content; }
                catch (Exception ex) { return ToolResult.Fail("读取原文件失败：" + ex.GetBaseException().Message); }
            }
            if (existed && !append)
            {
                try
                {
                    if (string.Equals(File.ReadAllText(full), finalText, StringComparison.Ordinal))
                        return ToolResult.Success($"文件内容相同，未改动：{full}", new JsonObject
                        {
                            ["path"] = full,
                            ["bytes"] = Encoding.UTF8.GetByteCount(finalText),
                            ["created"] = false,
                            ["updated"] = false,
                        });
                }
                catch { /* 读不出来就按正常写入走 */ }
            }
            // 工作区是沙盒，写入不打扰老师；直接改课件库或授权可写目录才走权限闸
            if (!string.Equals(rootName, "workspace", StringComparison.OrdinalIgnoreCase))
            {
                var risk = rootName.StartsWith("dir:", StringComparison.OrdinalIgnoreCase)
                    ? $"写入老师授权的工作目录「{rootName[4..]}」会直接改写原文件，属于高风险操作，需要老师确认。选择「本会话总是允许」后本次会话不再询问"
                    : "写入课件库文件会直接改写原文件（绕过课件校验与合并），属于高风险操作，需要老师确认。选择「本会话总是允许」后本次会话不再询问";
                var decision = await ctx.Gate.RequestAsync(
                    "file.write",
                    "写入文件",
                    $"{(append ? "追加写入" : existed ? "覆盖写入" : "新建")}文件：{full}\n内容约 {finalText.Length} 字{(!append && existed ? "（原文件将被覆盖）" : "")}",
                    risk,
                    ct);
                if (decision == "deny") return ToolResult.Fail("老师拒绝写入文件，未改动。", "已取消写入");
            }
            try
            {
                var dir = Path.GetDirectoryName(full) ?? "";
                if (dir.Length > 0) Directory.CreateDirectory(dir);
                File.WriteAllText(full, finalText, new UTF8Encoding(false));
                var bytes = Encoding.UTF8.GetByteCount(finalText);
                var data = new JsonObject
                {
                    ["path"] = full,
                    ["root"] = rootName,
                    ["bytes"] = bytes,
                    ["chars"] = finalText.Length,
                    ["created"] = !existed,
                    ["updated"] = existed,
                };
                var summary = $"{(existed ? (append ? "已追加写入" : "已覆盖写入") : "已新建")}：{full}（{finalText.Length} 字）";
                return ToolResult.Success(summary, data);
            }
            catch (Exception ex) { return ToolResult.Fail("写入失败：" + ex.GetBaseException().Message); }
        },
    };

    private static AgentTool FileEdit() => new()
    {
        Name = "file.edit",
        Brief = "局部替换文件内容",
        Description = "在文本文件里替换一段文字（精确匹配）：oldText 必须存在；默认要求只出现一次（多处命中请传 replaceAll=true 或写更长的 oldText）。只能改工作区（workspace）、教具草稿（aid-drafts/…，自动放行）、课件库（courseware）或老师勾选了「可写」的授权工作目录内的文件；改课件库/授权目录会弹确认卡。改外部教具 HTML 草稿请优先用 aid.write 传相同 name 整份覆盖，file.edit 局部替换容易因精确匹配失败。返回 path / replaced / bytes；找不到 oldText 时不写入并返回提示。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "文件路径（相对工作区，或 courseware/… 等）" },
                ["oldText"] = new JsonObject { ["type"] = "string", ["description"] = "要替换的原文本（需精确匹配）" },
                ["newText"] = new JsonObject { ["type"] = "string", ["description"] = "替换后的文本" },
                ["replaceAll"] = new JsonObject { ["type"] = "boolean", ["description"] = "可选：替换全部匹配，默认 false（仅允许唯一匹配）" },
            },
            ["required"] = new JsonArray("path", "oldText", "newText"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var raw = GetStr(args, "path", "").Trim();
            if (!TryResolveAgentPath(raw, forWrite: true, out var full, out var err, out var rootName))
                return ToolResult.Fail(err);
            if (!File.Exists(full)) return ToolResult.Fail("文件不存在：" + full + "（新建文件请用 file.write）");
            var oldText = GetStr(args, "oldText", "");
            var newText = GetStr(args, "newText", "");
            if (oldText.Length == 0) return ToolResult.Fail("缺少 oldText（要替换的原文本）");
            if (string.Equals(oldText, newText, StringComparison.Ordinal)) return ToolResult.Fail("oldText 与 newText 相同，无需替换");
            var replaceAll = GetBool(args, "replaceAll", false);
            string original;
            try { original = File.ReadAllText(full); }
            catch (Exception ex) { return ToolResult.Fail("读取失败：" + ex.GetBaseException().Message); }
            var hits = 0;
            var pos = 0;
            while ((pos = original.IndexOf(oldText, pos, StringComparison.Ordinal)) >= 0)
            {
                hits++;
                pos += oldText.Length;
                if (hits > 10000) break;
            }
            if (hits == 0)
                return ToolResult.Fail($"没有找到 oldText（共 {original.Length} 字）。可先用 file.read 看原文或 file.search 定位。" +
                    (IsPathInside(full, Path.Combine(App.DataRoot, "agent", "aid-drafts"))
                        ? "这是教具草稿：建议改用 aid.write 传相同 name 整份重写 HTML（比局部替换更稳）。"
                        : ""), "未找到要替换的文本");
            if (hits > 1 && !replaceAll)
                return ToolResult.Fail($"oldText 出现了 {hits} 次，为避免误改未写入；请把 oldText 写得更具体，或传 replaceAll=true 全部替换。", $"oldText 命中 {hits} 处，未改动");
            var updated = replaceAll
                ? original.Replace(oldText, newText, StringComparison.Ordinal)
                : ReplaceFirst(original, oldText, newText);
            // 工作区是沙盒，写入不打扰老师；直接改课件库或授权可写目录才走权限闸
            if (!string.Equals(rootName, "workspace", StringComparison.OrdinalIgnoreCase))
            {
                var risk = rootName.StartsWith("dir:", StringComparison.OrdinalIgnoreCase)
                    ? $"修改老师授权的工作目录「{rootName[4..]}」会直接改写原文件，属于高风险操作，需要老师确认。选择「本会话总是允许」后本次会话不再询问"
                    : "修改课件库文件会直接改写原文件（绕过课件校验与合并），属于高风险操作，需要老师确认。选择「本会话总是允许」后本次会话不再询问";
                var decision = await ctx.Gate.RequestAsync(
                    "file.edit",
                    "修改文件",
                    $"在 {full} 中替换 {(replaceAll ? hits : 1)} 处：\n「{ClipPreview(oldText, 50)}」→「{ClipPreview(newText, 50)}」",
                    risk,
                    ct);
                if (decision == "deny") return ToolResult.Fail("老师拒绝修改文件，未改动。", "已取消修改");
            }
            try
            {
                File.WriteAllText(full, updated, new UTF8Encoding(false));
                var data = new JsonObject
                {
                    ["path"] = full,
                    ["root"] = rootName,
                    ["replaced"] = replaceAll ? hits : 1,
                    ["bytes"] = Encoding.UTF8.GetByteCount(updated),
                };
                return ToolResult.Success($"已修改 {Path.GetFileName(full)}：替换 {(replaceAll ? hits : 1)} 处", data);
            }
            catch (Exception ex) { return ToolResult.Fail("写入失败：" + ex.GetBaseException().Message); }
        },
    };

    private static string ReplaceFirst(string text, string oldText, string newText)
    {
        var idx = text.IndexOf(oldText, StringComparison.Ordinal);
        if (idx < 0) return text;
        return string.Concat(text.AsSpan(0, idx), newText, text.AsSpan(idx + oldText.Length));
    }

    private static string RootRiskText(string rootName, string verb)
        => rootName.StartsWith("dir:", StringComparison.OrdinalIgnoreCase)
            ? $"{verb}老师授权的工作目录「{rootName[4..]}」会直接改动原文件，属于高风险操作，需要老师确认。选择「本会话总是允许」后本次会话不再询问"
            : $"{verb}课件库文件会直接改动原文件（绕过课件校验与合并），属于高风险操作，需要老师确认。选择「本会话总是允许」后本次会话不再询问";

    private static bool SameFullPath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>是否为内置 / 授权根目录本身（根目录不允许删除或移动）。</summary>
    private static bool IsProtectedRoot(string full)
    {
        foreach (var (_, dir) in FileReadRoots().Concat(FileWriteRoots()))
            if (SameFullPath(full, dir)) return true;
        return false;
    }

    private static bool IsCurrentCourseware(AgentToolContext ctx, string full)
        => ctx.CoursewarePath is { Length: > 0 } cur && SameFullPath(full, cur);

    private static AgentTool FileCopy() => new()
    {
        Name = "file.copy",
        Brief = "复制文件或目录",
        Description = "按字节复制文件或整个目录（二进制安全：.docx / 图片 / 课件 HTML 都能原样复制）。source 可来自任何可读目录（courseware/…、workspace/…、agent、contract/…、textbook/…、授权工作目录 dir/<名称>/… 或绝对路径）；destination 只能在工作区（workspace/…，自动放行）、课件库（courseware/…，弹确认卡）或老师勾选了「可写」的授权工作目录（dir/<名称>/…，弹确认卡）。默认不覆盖已存在的目标文件（overwrite=true 才覆盖）；复制目录时目标目录必须不存在（不合并）。返回 source / destination / kind / count / bytes。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["source"] = new JsonObject { ["type"] = "string", ["description"] = "源文件或目录（可用 courseware/…、dir/<名称>/… 等别名或绝对路径）" },
                ["destination"] = new JsonObject { ["type"] = "string", ["description"] = "目标路径（相对工作区，或 workspace/…、courseware/…、dir/<名称>/…）" },
                ["overwrite"] = new JsonObject { ["type"] = "boolean", ["description"] = "可选：目标文件已存在时是否覆盖，默认 false" },
            },
            ["required"] = new JsonArray("source", "destination"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var rawSrc = GetStr(args, "source", "").Trim();
            var rawDst = GetStr(args, "destination", "").Trim();
            if (!TryResolveAgentPath(rawSrc, forWrite: false, out var srcFull, out var srcErr, out _))
                return ToolResult.Fail("源路径：" + srcErr);
            if (!TryResolveAgentPath(rawDst, forWrite: true, out var dstFull, out var dstErr, out var dstRoot))
                return ToolResult.Fail("目标路径：" + dstErr);
            if (SameFullPath(srcFull, dstFull)) return ToolResult.Fail("源和目标相同，无需复制");
            var srcIsDir = Directory.Exists(srcFull);
            if (!srcIsDir && !File.Exists(srcFull)) return ToolResult.Fail("源文件或目录不存在：" + srcFull);
            var overwrite = GetBool(args, "overwrite", false);
            if (srcIsDir)
            {
                if (IsPathInside(dstFull, srcFull)) return ToolResult.Fail("不能把目录复制到它自己内部");
                if (File.Exists(dstFull)) return ToolResult.Fail("目标是文件，不能作为目录复制的目标：" + dstFull);
                if (Directory.Exists(dstFull)) return ToolResult.Fail("目标目录已存在，请换一个不存在的目标路径（目录复制不合并）：" + dstFull);
            }
            else
            {
                if (Directory.Exists(dstFull)) return ToolResult.Fail("目标是目录，请给出具体文件名：" + dstFull);
                if (File.Exists(dstFull) && !overwrite)
                    return ToolResult.Fail("目标文件已存在：" + dstFull + "（确认覆盖请传 overwrite=true）");
            }
            if (!string.Equals(dstRoot, "workspace", StringComparison.OrdinalIgnoreCase))
            {
                var decision = await ctx.Gate.RequestAsync(
                    "file.copy",
                    srcIsDir ? "复制目录" : "复制文件",
                    $"复制：{srcFull}\n→ {dstFull}{(File.Exists(dstFull) ? "（将覆盖已有文件）" : "")}",
                    RootRiskText(dstRoot, "复制到"),
                    ct);
                if (decision == "deny") return ToolResult.Fail("老师拒绝复制，未改动。", "已取消复制");
            }
            try
            {
                var (count, bytes) = await Task.Run(() =>
                {
                    var dir = Path.GetDirectoryName(dstFull) ?? "";
                    if (dir.Length > 0) Directory.CreateDirectory(dir);
                    if (!srcIsDir)
                    {
                        File.Copy(srcFull, dstFull, overwrite);
                        return (1, new FileInfo(dstFull).Length);
                    }
                    long totalBytes = 0;
                    var n = 0;
                    var baseFull = Path.GetFullPath(srcFull).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    Directory.CreateDirectory(dstFull);
                    foreach (var d in Directory.EnumerateDirectories(baseFull, "*", SearchOption.AllDirectories))
                    {
                        var relDir = Path.GetRelativePath(baseFull, d);
                        Directory.CreateDirectory(Path.Combine(dstFull, relDir));
                    }
                    foreach (var f in Directory.EnumerateFiles(baseFull, "*", SearchOption.AllDirectories))
                    {
                        var rel = Path.GetRelativePath(baseFull, f);
                        var target = Path.Combine(dstFull, rel);
                        var targetDir = Path.GetDirectoryName(target) ?? "";
                        if (targetDir.Length > 0) Directory.CreateDirectory(targetDir);
                        File.Copy(f, target, overwrite);
                        totalBytes += new FileInfo(target).Length;
                        n++;
                    }
                    return (n, totalBytes);
                }, ct);
                var data = new JsonObject
                {
                    ["source"] = srcFull,
                    ["destination"] = dstFull,
                    ["kind"] = srcIsDir ? "dir" : "file",
                    ["count"] = count,
                    ["bytes"] = bytes,
                };
                var summary = srcIsDir
                    ? $"已复制目录到 {dstFull}（{count} 个文件，{bytes} 字节）"
                    : $"已复制文件到 {dstFull}（{bytes} 字节）";
                return ToolResult.Success(summary, data);
            }
            catch (Exception ex) { return ToolResult.Fail("复制失败：" + ex.GetBaseException().Message); }
        },
    };

    private static AgentTool FileMove() => new()
    {
        Name = "file.move",
        Brief = "移动/重命名文件或目录",
        Description = "移动文件或目录（也可用来重命名文件）：source 与 destination 都必须在可写目录内（工作区 workspace/…、课件库 courseware/…、老师勾选「可写」的授权工作目录 dir/<名称>/…）。工作区内移动自动放行；涉及课件库或授权目录会弹确认卡；不能移动根目录本身，当前打开的课件请用 courseware.rename。默认不覆盖已存在的目标（overwrite=true 才覆盖文件）；目标目录已存在时目录移动不合并。返回 source / destination / kind。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["source"] = new JsonObject { ["type"] = "string", ["description"] = "源路径（相对工作区，或 workspace/…、courseware/…、dir/<名称>/…）" },
                ["destination"] = new JsonObject { ["type"] = "string", ["description"] = "目标路径（相对工作区，或 workspace/…、courseware/…、dir/<名称>/…）" },
                ["overwrite"] = new JsonObject { ["type"] = "boolean", ["description"] = "可选：目标文件已存在时是否覆盖，默认 false" },
            },
            ["required"] = new JsonArray("source", "destination"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var rawSrc = GetStr(args, "source", "").Trim();
            var rawDst = GetStr(args, "destination", "").Trim();
            if (!TryResolveAgentPath(rawSrc, forWrite: true, out var srcFull, out var srcErr, out var srcRoot))
                return ToolResult.Fail("源路径：" + srcErr);
            if (!TryResolveAgentPath(rawDst, forWrite: true, out var dstFull, out var dstErr, out var dstRoot))
                return ToolResult.Fail("目标路径：" + dstErr);
            if (SameFullPath(srcFull, dstFull)) return ToolResult.Fail("源和目标相同，无需移动");
            if (IsProtectedRoot(srcFull)) return ToolResult.Fail("不能移动根目录本身：" + srcFull);
            if (IsProtectedRoot(dstFull)) return ToolResult.Fail("不能覆盖根目录本身：" + dstFull);
            if (IsCurrentCourseware(ctx, srcFull))
                return ToolResult.Fail("当前打开的课件不能用 file.move 移动；重命名当前课件请用 courseware.rename。");
            var srcIsDir = Directory.Exists(srcFull);
            if (!srcIsDir && !File.Exists(srcFull)) return ToolResult.Fail("源文件或目录不存在：" + srcFull);
            var overwrite = GetBool(args, "overwrite", false);
            if (srcIsDir)
            {
                if (IsPathInside(dstFull, srcFull)) return ToolResult.Fail("不能把目录移动到它自己内部");
                if (File.Exists(dstFull)) return ToolResult.Fail("目标是文件，不能作为目录移动的目标：" + dstFull);
                if (Directory.Exists(dstFull)) return ToolResult.Fail("目标目录已存在，请换一个目标路径：" + dstFull);
            }
            else
            {
                if (Directory.Exists(dstFull)) return ToolResult.Fail("目标是目录，请给出具体文件名：" + dstFull);
                if (File.Exists(dstFull) && !overwrite)
                    return ToolResult.Fail("目标文件已存在：" + dstFull + "（确认覆盖请传 overwrite=true）");
            }
            if (!string.Equals(srcRoot, "workspace", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(dstRoot, "workspace", StringComparison.OrdinalIgnoreCase))
            {
                var riskParts = new List<string>();
                if (!string.Equals(srcRoot, "workspace", StringComparison.OrdinalIgnoreCase))
                    riskParts.Add(RootRiskText(srcRoot, "移动"));
                if (!string.Equals(dstRoot, "workspace", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(dstRoot, srcRoot, StringComparison.OrdinalIgnoreCase))
                    riskParts.Add(RootRiskText(dstRoot, "移动目的地"));
                var risk = string.Join("；", riskParts);
                var decision = await ctx.Gate.RequestAsync(
                    "file.move",
                    srcIsDir ? "移动目录" : "移动文件",
                    $"移动：{srcFull}\n→ {dstFull}{(File.Exists(dstFull) ? "（将覆盖已有文件）" : "")}",
                    risk,
                    ct);
                if (decision == "deny") return ToolResult.Fail("老师拒绝移动，未改动。", "已取消移动");
            }
            try
            {
                var dir = Path.GetDirectoryName(dstFull) ?? "";
                if (dir.Length > 0) Directory.CreateDirectory(dir);
                if (srcIsDir) Directory.Move(srcFull, dstFull);
                else File.Move(srcFull, dstFull, overwrite);
                var data = new JsonObject
                {
                    ["source"] = srcFull,
                    ["destination"] = dstFull,
                    ["kind"] = srcIsDir ? "dir" : "file",
                };
                return ToolResult.Success($"已移动：{srcFull} → {dstFull}", data);
            }
            catch (Exception ex) { return ToolResult.Fail("移动失败：" + ex.GetBaseException().Message); }
        },
    };

    private static AgentTool FileDelete() => new()
    {
        Name = "file.delete",
        Brief = "删除文件或目录",
        Description = "删除文件或目录（不可恢复，不进回收站）：只能删工作区（workspace/…）、课件库（courseware/…）或老师勾选「可写」的授权工作目录（dir/<名称>/…）里的内容；不能删除根目录本身或当前打开的课件。删非空目录必须传 recursive=true。每次删除都会弹确认卡（归为「删除」类，自动审批也会问）。返回 path / kind / deleted。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "要删除的文件或目录（相对工作区，或 workspace/…、courseware/…、dir/<名称>/…）" },
                ["recursive"] = new JsonObject { ["type"] = "boolean", ["description"] = "可选：删除非空目录时传 true，默认 false" },
            },
            ["required"] = new JsonArray("path"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var raw = GetStr(args, "path", "").Trim();
            if (!TryResolveAgentPath(raw, forWrite: true, out var full, out var err, out _))
                return ToolResult.Fail(err);
            if (IsProtectedRoot(full)) return ToolResult.Fail("不能删除根目录本身：" + full);
            if (IsCurrentCourseware(ctx, full))
                return ToolResult.Fail("当前打开的课件不能用 file.delete 删除；请先切到别的课件或关闭它，避免正在编辑的文件被删。");
            var isDir = Directory.Exists(full);
            if (!isDir && !File.Exists(full)) return ToolResult.Fail("文件或目录不存在：" + full);
            var recursive = GetBool(args, "recursive", false);
            if (isDir && !recursive)
            {
                try
                {
                    if (Directory.EnumerateFileSystemEntries(full).Any())
                        return ToolResult.Fail("目录不是空的；确认连同其中全部内容一起删除请传 recursive=true。");
                }
                catch (Exception ex) { return ToolResult.Fail("读取目录失败：" + ex.GetBaseException().Message); }
            }
            var decision = await ctx.Gate.RequestAsync(
                "file.delete",
                isDir ? "删除目录" : "删除文件",
                $"删除{(isDir ? "目录（连同其中全部内容）" : "文件")}：{full}",
                "删除后不可恢复（不进回收站）。",
                ct);
            if (decision == "deny") return ToolResult.Fail("老师拒绝删除，未改动。", "已取消删除");
            try
            {
                if (isDir) Directory.Delete(full, recursive);
                else File.Delete(full);
                var data = new JsonObject
                {
                    ["path"] = full,
                    ["kind"] = isDir ? "dir" : "file",
                    ["deleted"] = true,
                };
                return ToolResult.Success($"已删除{(isDir ? "目录" : "文件")}：{full}", data);
            }
            catch (Exception ex) { return ToolResult.Fail("删除失败：" + ex.GetBaseException().Message); }
        },
    };

    private static AgentTool FileMkdir() => new()
    {
        Name = "file.mkdir",
        Brief = "新建目录",
        Description = "在可写目录里创建文件夹（含必要的上级目录）：path 可用 workspace/…（自动放行）、courseware/… 或 dir/<名称>/…（弹确认卡）；目录已存在时返回 created=false。返回 path / created。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "要创建的目录路径（相对工作区，或 workspace/…、courseware/…、dir/<名称>/…）" },
            },
            ["required"] = new JsonArray("path"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var raw = GetStr(args, "path", "").Trim();
            if (!TryResolveAgentPath(raw, forWrite: true, out var full, out var err, out var rootName))
                return ToolResult.Fail(err);
            if (File.Exists(full)) return ToolResult.Fail("已存在同名文件，不能创建目录：" + full);
            if (Directory.Exists(full))
                return ToolResult.Success($"目录已存在：{full}", new JsonObject { ["path"] = full, ["created"] = false });
            if (!string.Equals(rootName, "workspace", StringComparison.OrdinalIgnoreCase))
            {
                var decision = await ctx.Gate.RequestAsync(
                    "file.mkdir",
                    "新建目录",
                    $"新建目录：{full}",
                    RootRiskText(rootName, "在"),
                    ct);
                if (decision == "deny") return ToolResult.Fail("老师拒绝新建目录，未改动。", "已取消新建目录");
            }
            try
            {
                Directory.CreateDirectory(full);
                return ToolResult.Success($"已新建目录：{full}", new JsonObject { ["path"] = full, ["created"] = true });
            }
            catch (Exception ex) { return ToolResult.Fail("新建目录失败：" + ex.GetBaseException().Message); }
        },
    };

    private static AgentTool FileHash() => new()
    {
        Name = "file.hash",
        Brief = "计算 SHA-256 / 对比文件是否一致",
        Description = "计算文件或目录的 SHA-256 校验值，用来核对两份文件 / 目录内容是否完全一致（sha256 对比）：path 为文件时返回 sha256 / size / modified；path 为目录时递归（recursive 默认 true）列出各文件哈希并给出整体 digest；compareWith 可选，传另一个文件或目录路径时比较两者是否完全相同（返回 same=true/false 与两边 digest）。只读操作，不弹确认卡；按字节流式计算，二进制 / .docx / 图片 / 大文件都可直接算。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "要计算哈希的文件或目录（可读目录别名或绝对路径）" },
                ["compareWith"] = new JsonObject { ["type"] = "string", ["description"] = "可选：另一个文件或目录，比较两者是否完全一致" },
                ["recursive"] = new JsonObject { ["type"] = "boolean", ["description"] = "可选：目录是否递归计算，默认 true" },
            },
            ["required"] = new JsonArray("path"),
            ["additionalProperties"] = true,
        },
        Handler = (ctx, args, ct) =>
        {
            var raw = GetStr(args, "path", "").Trim();
            if (!TryResolveAgentPath(raw, forWrite: false, out var full, out var err, out _))
                return Task.FromResult(ToolResult.Fail(err));
            var recursive = GetBool(args, "recursive", true);
            var a = ComputePathDigest(full, recursive);
            if (a.Error.Length > 0) return Task.FromResult(ToolResult.Fail(a.Error));
            var data = new JsonObject
            {
                ["path"] = full,
                ["kind"] = a.Kind,
                ["size"] = a.Size,
                ["digest"] = a.Digest,
            };
            if (a.Kind == "file")
            {
                data["sha256"] = a.Digest;
                data["modified"] = a.Modified;
            }
            else
            {
                data["fileCount"] = a.FileCount;
                var arr = new JsonArray();
                foreach (var e in a.Entries!) arr.Add(e);
                data["entries"] = arr;
                data["truncated"] = a.FileCount > a.Entries!.Count;
            }
            var rawCmp = GetStr(args, "compareWith", "").Trim();
            if (rawCmp.Length > 0)
            {
                if (!TryResolveAgentPath(rawCmp, forWrite: false, out var cmpFull, out var cmpErr, out _))
                    return Task.FromResult(ToolResult.Fail("compareWith：" + cmpErr));
                var b = ComputePathDigest(cmpFull, recursive);
                if (b.Error.Length > 0) return Task.FromResult(ToolResult.Fail("compareWith：" + b.Error));
                var same = string.Equals(a.Kind, b.Kind, StringComparison.Ordinal) &&
                           string.Equals(a.Digest, b.Digest, StringComparison.Ordinal);
                data["compareWith"] = cmpFull;
                data["kindB"] = b.Kind;
                data["sizeB"] = b.Size;
                data["digestB"] = b.Digest;
                data["same"] = same;
                var kindText = a.Kind == "file" ? "文件" : "目录";
                var summaryCmp = same
                    ? $"两个{kindText}完全一致（SHA-256 {a.Digest}，{a.Size} 字节）"
                    : $"两个路径内容不一致：{Path.GetFileName(full)} = {a.Digest}，{Path.GetFileName(cmpFull)} = {b.Digest}";
                return Task.FromResult(ToolResult.Success(summaryCmp, data));
            }
            var summary = a.Kind == "file"
                ? $"SHA-256 {a.Digest}（{a.Size} 字节）"
                : $"目录共 {a.FileCount} 个文件 / {a.Size} 字节，整体 digest：{a.Digest}";
            return Task.FromResult(ToolResult.Success(summary, data));
        },
    };

    private readonly record struct PathDigest(
        string Digest, string Kind, long Size, string Modified, List<JsonObject>? Entries, int FileCount, string Error);

    private static string Sha256File(string path)
    {
        using var sha = SHA256.Create();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    private static string Sha256Text(string text)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>文件返回 sha256；目录返回按相对路径排序后的整体 digest 与前 200 个文件明细。</summary>
    private static PathDigest ComputePathDigest(string full, bool recursive)
    {
        try
        {
            if (File.Exists(full))
            {
                var info = new FileInfo(full);
                return new PathDigest(Sha256File(full), "file", info.Length,
                    info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"), null, 1, "");
            }
            if (!Directory.Exists(full))
                return new PathDigest("", "missing", 0, "", null, 0, "文件或目录不存在：" + full);
            var files = new List<string>();
            var enumeration = recursive
                ? Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
                : Directory.EnumerateFiles(full, "*", SearchOption.TopDirectoryOnly);
            foreach (var f in enumeration)
            {
                files.Add(f);
                if (files.Count > 2000)
                    return new PathDigest("", "dir", 0, "", null, files.Count, "目录里文件超过 2000 个，请缩小范围后再计算哈希");
            }
            files.Sort(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            var entries = new List<JsonObject>();
            var sb = new StringBuilder();
            foreach (var f in files)
            {
                var info = new FileInfo(f);
                string h;
                try { h = Sha256File(f); total += info.Length; }
                catch (Exception ex) { h = "ERROR:" + ex.GetType().Name; }
                var rel = Path.GetRelativePath(full, f).Replace('\\', '/');
                sb.Append(rel).Append('|').Append(info.Length).Append('|').Append(h).Append('\n');
                if (entries.Count < 200)
                    entries.Add(new JsonObject { ["path"] = rel, ["size"] = info.Length, ["sha256"] = h });
            }
            return new PathDigest(Sha256Text(sb.ToString()), "dir", total, "", entries, files.Count, "");
        }
        catch (Exception ex)
        {
            return new PathDigest("", "error", 0, "", null, 0, "计算哈希失败：" + ex.GetBaseException().Message);
        }
    }
}
