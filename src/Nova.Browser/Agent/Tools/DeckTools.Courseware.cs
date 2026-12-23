using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Nova.Browser.Agent.Tools;

/// <summary>
/// 课件目标与产出规划工具：
/// courseware.list 搜索课件库、courseware.open 切换修改目标、courseware.plan 按章节列课时与已有整课课件覆盖。
/// </summary>
public static partial class DeckTools
{
    public static void RegisterCourseware(ToolRegistry r)
    {
        r.Register(CoursewareList());
        r.Register(CoursewareOpen());
        r.Register(CoursewareRename());
        r.Register(CoursewarePlan());
    }

    /// <summary>按 path / title 在课件库里定位一份课件（精确标题优先，唯一命中才返回；多个候选留给调用方处理）。</summary>
    private static async Task<(CoursewareItem? Hit, List<CoursewareItem> Candidates, string Error)> ResolveCoursewareAsync(
        AgentToolContext ctx, string path, string titleQuery, CancellationToken ct)
    {
        if (path.Length > 0 && File.Exists(path))
        {
            var full = Path.GetFullPath(path);
            var allItems = await ScanCoursewaresAsync(ct);
            var item = allItems.FirstOrDefault(x => string.Equals(x.Path, full, StringComparison.OrdinalIgnoreCase));
            return (item ?? new CoursewareItem { Path = full, Title = Path.GetFileNameWithoutExtension(full) }, [], "");
        }
        var query = titleQuery.Length > 0 ? titleQuery : path;
        if (query.Length == 0) return (null, [], "请传 path 或 title 指定课件");
        var all = await ScanCoursewaresAsync(ct);
        var hits = FilterCoursewareList(all, query, "all", "", "", "", 20);
        var qKey = NormName(query);
        var exact = hits.FirstOrDefault(x => NormName(x.Title) == qKey)
                    ?? hits.FirstOrDefault(x => string.Equals(Path.GetFileNameWithoutExtension(x.Path), query, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return (exact, [], "");
        if (hits.Count == 1) return (hits[0], [], "");
        if (hits.Count == 0) return (null, [], $"没有找到匹配「{query}」的课件；可先用 courseware.list 搜索准确标题");
        return (null, hits, "");
    }

    private static async Task<List<CoursewareItem>> ScanCoursewaresAsync(CancellationToken ct)
        => await Task.Run(() => CoursewareStore.Scan(), ct);

    internal static bool IsWholeCoursewareItem(CoursewareItem item)
        => string.Equals(item.Kind, "whole", StringComparison.OrdinalIgnoreCase) ||
           Path.GetFileName(item.Path).StartsWith("整课-", StringComparison.OrdinalIgnoreCase);

    private static string NormName(string? text)
    {
        var sb = new StringBuilder();
        foreach (var ch in (text ?? "").ToLowerInvariant())
        {
            if (char.IsWhiteSpace(ch)) continue;
            if (ch is '《' or '》' or '：' or ':' or '·' or '，' or ',' or '。' or '、' or '“' or '”' or '"' or '\'' or '（' or '）' or '(' or ')') continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string NormChapterName(string? text)
    {
        var key = NormName(text);
        return Regex.Replace(key, @"^第[一二三四五六七八九十百零〇\d]+[章单元]", "");
    }

    private static string LessonCore(string? name)
    {
        var key = NormName(name);
        var core = Regex.Replace(key, @"^\d+(\.\d+)*", "");
        if (core.Length == 0) core = Regex.Replace(key, @"^第\d+[课节]", "");
        return core;
    }

    private static JsonObject CoursewareItemJson(CoursewareItem it, string? currentPath = null)
    {
        var obj = new JsonObject
        {
            ["path"] = it.Path,
            ["title"] = it.Title,
            ["kind"] = it.Kind,
            ["kindLabel"] = it.KindLabel,
            ["grade"] = it.Grade,
            ["subject"] = it.Subject,
            ["chapterName"] = it.ChapterName,
            ["folder"] = it.Folder,
            ["modified"] = it.Modified == DateTime.MinValue ? "" : it.Modified.ToString("yyyy-MM-dd HH:mm"),
        };
        if (!string.IsNullOrWhiteSpace(currentPath) &&
            string.Equals(it.Path, currentPath, StringComparison.OrdinalIgnoreCase))
            obj["current"] = true;
        return obj;
    }

    internal static List<CoursewareItem> FilterCoursewareList(
        IReadOnlyList<CoursewareItem> all, string? query, string? kind,
        string? grade, string? subject, string? chapter, int limit)
    {
        var wantKind = (kind ?? "whole").Trim().ToLowerInvariant();
        var g = (grade ?? "").Trim();
        var s = (subject ?? "").Trim();
        var ch = NormChapterName(chapter);
        var rawQuery = (query ?? "").Trim();
        var qTokens = rawQuery.Split([' ', '\t', '\r', '\n', ',', '，'], StringSplitOptions.RemoveEmptyEntries)
            .Select(NormName).Where(t => t.Length > 0).ToList();
        var qAll = NormName(rawQuery);
        var scored = new List<(CoursewareItem Item, int Score, int Exact)>();
        foreach (var it in all)
        {
            if (wantKind.Length > 0 && wantKind != "all" && wantKind != "any")
            {
                if (wantKind == "whole")
                {
                    if (!IsWholeCoursewareItem(it)) continue;
                }
                else if (!string.Equals(it.Kind, wantKind, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            if (g.Length > 0 && !string.Equals(it.Grade, g, StringComparison.OrdinalIgnoreCase)) continue;
            if (s.Length > 0 && !string.Equals(it.Subject, s, StringComparison.OrdinalIgnoreCase)) continue;
            if (ch.Length > 0)
            {
                var chKey = NormChapterName(it.ChapterName);
                var titleKey = NormName(it.Title);
                if (!(chKey.Contains(ch) || ch.Contains(chKey) || titleKey.Contains(ch))) continue;
            }
            var hay = NormName($"{it.Title} {it.ChapterName} {it.Folder} {it.Grade} {it.Subject}");
            if (qTokens.Count > 0 && !qTokens.All(tok => hay.Contains(tok))) continue;
            var score = 0;
            if (qTokens.Count > 0)
            {
                var titleKey = NormName(it.Title);
                if (titleKey.Contains(qAll)) score += 10;
                if (titleKey == qAll) score += 20;
            }
            scored.Add((it, score, qTokens.Count > 0 && NormName(it.Title) == qAll ? 1 : 0));
        }
        return scored
            .OrderByDescending(x => x.Exact)
            .ThenByDescending(x => x.Score)
            .ThenByDescending(x => x.Item.Modified)
            .Take(Math.Clamp(limit, 1, 50))
            .Select(x => x.Item)
            .ToList();
    }

    internal static List<CoursewareItem> ExistingForLesson(IReadOnlyList<CoursewareItem> all, TeachingCurriculum.Node lesson)
    {
        var lessonKey = NormName(lesson.Name);
        var core = LessonCore(lesson.Name);
        var hits = new List<CoursewareItem>();
        foreach (var it in all)
        {
            if (!IsWholeCoursewareItem(it)) continue;
            var titleKey = NormName(it.Title);
            if (titleKey.Length == 0) continue;
            var match = titleKey == lessonKey ||
                        titleKey.Contains(lessonKey) ||
                        (titleKey.Length >= 3 && lessonKey.Contains(titleKey)) ||
                        (core.Length >= 2 && titleKey.Contains(core));
            if (match) hits.Add(it);
        }
        return hits.OrderByDescending(i => i.Modified).ToList();
    }

    internal static (TeachingCurriculum.Node? Chapter, TeachingCurriculum.Node? Section, List<TeachingCurriculum.Node> Candidates)
        ResolveCurriculum(string? grade, string? subject, string? textbook, string? chapterQuery, string? topic)
    {
        var g = (grade ?? "").Trim();
        var s = (subject ?? "").Trim();
        var tb = (textbook ?? "").Trim();

        List<TeachingCurriculum.Node> ChaptersFor(bool useFilters)
        {
            var list = new List<TeachingCurriculum.Node>();
            foreach (var book in TeachingCurriculum.Books)
            {
                if (useFilters)
                {
                    if (g.Length > 0 && !string.Equals(book.Grade, g, StringComparison.OrdinalIgnoreCase)) continue;
                    if (s.Length > 0 && !string.Equals(book.Subject, s, StringComparison.OrdinalIgnoreCase)) continue;
                    if (tb.Length > 0 && !string.Equals(book.Textbook, tb, StringComparison.OrdinalIgnoreCase)) continue;
                }
                list.AddRange(book.Children);
            }
            return list;
        }

        var candidates = ChaptersFor(true);
        if (candidates.Count == 0) candidates = ChaptersFor(false);

        TeachingCurriculum.Node? chapter = null;
        TeachingCurriculum.Node? section = null;
        var rawQ = (chapterQuery ?? "").Trim();
        if (rawQ.Length > 0)
        {
            var byId = TeachingCurriculum.Find(rawQ);
            if (byId is not null)
            {
                var path = TeachingCurriculum.PathIds(byId);
                if (byId.Children.Count > 0) chapter = byId;
                else
                {
                    var parent = path.Count >= 2 ? TeachingCurriculum.Find(path[^2]) : null;
                    if (parent is not null && parent.Children.Count > 0) { chapter = parent; section = byId; }
                    else section = byId;
                }
            }
        }

        static bool NameMatches(string key, string q)
            => key == q || key.Contains(q) || (key.Length >= 3 && q.Contains(key));

        if (chapter is null && section is null && rawQ.Length > 0)
        {
            var q = NormChapterName(rawQ);
            var qName = NormName(rawQ);
            if (q.Length > 0)
            {
                chapter = candidates.FirstOrDefault(c => NormChapterName(c.Name) == q)
                          ?? candidates.FirstOrDefault(c => NormChapterName(c.Name).Contains(q) || q.Contains(NormChapterName(c.Name)));
            }
            // 只说了「第1章」/「第一单元」这类章号时，按章名前缀匹配
            if (chapter is null && qName.Length > 0)
                chapter = candidates.FirstOrDefault(c => NormName(c.Name).StartsWith(qName, StringComparison.Ordinal));
            if (chapter is null && qName.Length > 0)
            {
                foreach (var c in candidates)
                {
                    var hit = c.Children.FirstOrDefault(x => NameMatches(NormName(x.Name), qName));
                    if (hit is not null) { chapter = c; section = hit; break; }
                }
            }
        }

        if (chapter is null && section is null)
        {
            var t = NormName(topic);
            if (t.Length > 0)
            {
                foreach (var c in candidates)
                {
                    var hit = c.Children.FirstOrDefault(x =>
                    {
                        var key = NormName(x.Name);
                        var core = LessonCore(x.Name);
                        return NameMatches(key, t) || (core.Length >= 2 && t.Contains(core));
                    });
                    if (hit is not null) { chapter = c; section = hit; break; }
                }
            }
        }

        // 直接找到节（而不是章）时也补齐它所属的章
        if (chapter is null && section is not null)
        {
            var path = TeachingCurriculum.PathIds(section);
            var byId = TeachingCurriculum.Find(path.Count >= 2 ? path[^2] : "");
            if (byId is not null && byId.Children.Count > 0) chapter = byId;
        }
        return (chapter, section, candidates);
    }

    private static AgentTool CoursewareList() => new()
    {
        Name = "courseware.list",
        Brief = "搜索课件库里的课件",
        Description = "搜索课件库（本地/云端缓存）里的课件，返回 path / title / kind / grade / subject / chapterName / folder / modified 与是否当前课件。用于老师提到某份课件但当前不是它时先定位目标。query 关键词（空格分隔）；kind 默认 whole（整课课件），可传 all / lesson / review 等；可用 grade / subject / chapter 过滤；limit 默认 20（最多 50）。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["query"] = new JsonObject { ["type"] = "string", ["description"] = "可选：关键词（标题 / 章节 / 文件夹）" },
                ["kind"] = new JsonObject { ["type"] = "string", ["description"] = "课件类型，默认 whole；all = 不限类型" },
                ["grade"] = new JsonObject { ["type"] = "string", ["description"] = "可选：年级" },
                ["subject"] = new JsonObject { ["type"] = "string", ["description"] = "可选：学科" },
                ["chapter"] = new JsonObject { ["type"] = "string", ["description"] = "可选：章节名或章节 id 关键词" },
                ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "最多返回条数，默认 20（最多 50）" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var query = GetStr(args, "query", "").Trim();
            var kind = GetStr(args, "kind", "whole").Trim();
            var grade = GetStr(args, "grade", "").Trim();
            var subject = GetStr(args, "subject", "").Trim();
            var chapter = GetStr(args, "chapter", "").Trim();
            var limit = Math.Clamp(GetInt(args, "limit", 20), 1, 50);
            var all = await ScanCoursewaresAsync(ct);
            var hits = FilterCoursewareList(all, query, kind, grade, subject, chapter, limit);
            var currentPath = ctx.CoursewarePath ?? "";
            var items = new JsonArray();
            foreach (var it in hits) items.Add(CoursewareItemJson(it, currentPath));
            var current = new JsonObject();
            if (currentPath.Length > 0)
            {
                current["path"] = currentPath;
                current["title"] = ctx.CoursewareTitle;
            }
            var data = new JsonObject
            {
                ["total"] = all.Count,
                ["count"] = hits.Count,
                ["items"] = items,
                ["current"] = current,
            };
            var titles = string.Join("、", hits.Take(5).Select(x => x.Title));
            var summary = hits.Count == 0
                ? (string.IsNullOrWhiteSpace(query) ? "课件库里没有符合条件的课件" : $"没有找到匹配「{query}」的课件；可用 courseware.plan 看某章课时清单")
                : $"找到 {hits.Count} 份课件：{titles}" + (hits.Count > 5 ? "…" : "");
            if (hits.Count > 0 && currentPath.Length > 0)
            {
                var cur = hits.FirstOrDefault(x => string.Equals(x.Path, currentPath, StringComparison.OrdinalIgnoreCase));
                if (cur is not null) summary += $"（含当前课件《{cur.Title}》）";
            }
            return ToolResult.Success(summary, data);
        },
    };

    private static AgentTool CoursewareOpen() => new()
    {
        Name = "courseware.open",
        Brief = "切换要修改的课件目标",
        Description = "把当前窗口的修改目标切换到课件库里的某份课件：整课课件窗口会选中并加载它（之后 deck.page / deck.edit_page / deck.apply_yaml / deck.review 都针对它）；课件编辑窗口会切换当前文件；课件库上下文会打开该课件的编辑窗口并继续以它为当前修改目标。可传精确 path 或 title（模糊匹配）；匹配多份时返回候选不切换，可再用 user.ask 让老师选或传 path。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "可选：课件完整路径（来自 courseware.list）" },
                ["title"] = new JsonObject { ["type"] = "string", ["description"] = "可选：课件标题或关键词" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var path = GetStr(args, "path", "").Trim();
            var titleQuery = GetStr(args, "title", "").Trim();
            var (hit, candidates, err) = await ResolveCoursewareAsync(ctx, path, titleQuery, ct);
            if (hit is null)
            {
                if (candidates.Count > 0)
                {
                    var arr = new JsonArray();
                    foreach (var h in candidates) arr.Add(CoursewareItemJson(h, ctx.CoursewarePath));
                    var data = new JsonObject
                    {
                        ["opened"] = false,
                        ["ambiguous"] = true,
                        ["candidates"] = arr,
                    };
                    var names = string.Join("、", candidates.Take(6).Select(x => $"《{x.Title}》"));
                    var query = titleQuery.Length > 0 ? titleQuery : path;
                    return ToolResult.Success($"找到 {candidates.Count} 份匹配「{query}」的课件（{names}），未切换；请确认要打开哪一份（可传 path），或问老师", data);
                }
                return ToolResult.Fail(err.Length > 0 ? err : "没有找到要切换的课件");
            }
            var targetPath = hit.Path;
            var targetTitle = hit.Title;
            var outcome = await ctx.Host.OpenCoursewareAsync(targetPath, ct);
            if (!outcome.Ok)
                return ToolResult.Fail(string.IsNullOrWhiteSpace(outcome.Error) ? "切换课件失败" : outcome.Error);
            if (targetTitle.Length == 0)
            {
                try { targetTitle = CoursewareLibraryWindow.LoadLesson(targetPath)?.Title ?? ""; } catch { /* 用文件名 */ }
                if (targetTitle.Length == 0) targetTitle = Path.GetFileNameWithoutExtension(targetPath);
            }
            var scope = ctx.Host.Scope;
            var dataOk = new JsonObject
            {
                ["opened"] = true,
                ["path"] = targetPath,
                ["title"] = targetTitle,
                ["scope"] = scope,
                ["readOnly"] = false,
            };
            var summary = $"已切换到课件《{targetTitle}》：{targetPath}";
            if (string.Equals(scope, "library", StringComparison.OrdinalIgnoreCase))
                summary += "（课件库上下文已打开编辑窗口；后续可直接读取 / 修改，系统会自动同步保存）";
            return ToolResult.Success(summary, dataOk);
        },
    };

    private static AgentTool CoursewareRename() => new()
    {
        Name = "courseware.rename",
        Brief = "重命名课件（原地改名）",
        Description = "给一份课件改标题 / 文件名：原地移动 HTML + sidecar（整课课件自动保留「整课-」前缀），同时更新 sidecar 标题、HTML 内嵌标题与云端路径，不会留下旧文件副本。path 或 title 指定要改的课件（当前课件可不传，默认当前课件）；newTitle 是新标题。改当前课件后会自动把修改目标切到新路径。改名会移动文件并同步云端，会先弹确认卡。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "可选：课件完整路径（来自 courseware.list）" },
                ["title"] = new JsonObject { ["type"] = "string", ["description"] = "可选：要改名的课件标题或关键词；都不传时用当前课件" },
                ["newTitle"] = new JsonObject { ["type"] = "string", ["description"] = "新标题（也用作文件名；整课课件自动加「整课-」前缀）" },
            },
            ["required"] = new JsonArray("newTitle"),
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var newTitle = GetStr(args, "newTitle", "").Trim();
            if (newTitle.Length == 0) return ToolResult.Fail("缺少 newTitle（新的课件标题）");
            var path = GetStr(args, "path", "").Trim();
            var titleQuery = GetStr(args, "title", "").Trim();
            if (path.Length == 0 && titleQuery.Length == 0)
            {
                path = ctx.CoursewarePath ?? "";
                if (path.Length == 0)
                    return ToolResult.Fail("当前没有打开的课件；请传 path 或 title 指定要改名的课件");
            }
            var (hit, candidates, err) = await ResolveCoursewareAsync(ctx, path, titleQuery, ct);
            if (hit is null)
            {
                if (candidates.Count > 0)
                {
                    var arr = new JsonArray();
                    foreach (var c in candidates) arr.Add(CoursewareItemJson(c, ctx.CoursewarePath));
                    return ToolResult.Success($"找到 {candidates.Count} 份匹配课件，未改名；请用 path 指定要改哪一份",
                        new JsonObject { ["renamed"] = false, ["ambiguous"] = true, ["candidates"] = arr });
                }
                return ToolResult.Fail(err.Length > 0 ? err : "没有找到要改名的课件");
            }
            if (!File.Exists(hit.Path))
                return ToolResult.Fail("找不到课件文件：" + hit.Path);
            var oldTitle = hit.Title.Length > 0 ? hit.Title : Path.GetFileNameWithoutExtension(hit.Path);
            var oldName = Path.GetFileName(hit.Path);
            var expectedName = IsWholeCoursewareItem(hit) && !newTitle.StartsWith("整课-", StringComparison.OrdinalIgnoreCase)
                ? $"整课-{newTitle}.html"
                : $"{newTitle}.html";
            var decision = await ctx.Gate.RequestAsync(
                "courseware.rename",
                "重命名课件",
                $"把《{oldTitle}》改名为《{newTitle}》\n文件：{oldName} → {expectedName}\n会同时改 sidecar / HTML 标题并移动云端路径，不留旧文件。",
                "重命名会移动课件文件并同步修改云端路径，属于高风险操作，需要老师确认。选择「本会话总是允许」后本次会话的改名不再询问",
                ct);
            if (decision == "deny")
                return ToolResult.Fail("老师拒绝重命名，课件保持不变", "已取消重命名");
            var (ok, error, newPath) = await CoursewareStore.RenameAsync(hit, newTitle);
            if (!ok || newPath.Length == 0)
                return ToolResult.Fail("重命名失败：" + (error.Length > 0 ? error : "未知错误"));
            var isCurrent = string.Equals(hit.Path, ctx.CoursewarePath, StringComparison.OrdinalIgnoreCase);
            var retargeted = false;
            if (isCurrent)
            {
                try
                {
                    var open = await ctx.Host.OpenCoursewareAsync(newPath, ct);
                    retargeted = open.Ok;
                }
                catch { /* 切换失败不影响改名结果 */ }
            }
            var data = new JsonObject
            {
                ["renamed"] = true,
                ["oldPath"] = hit.Path,
                ["path"] = newPath,
                ["oldTitle"] = oldTitle,
                ["title"] = newTitle,
                ["current"] = isCurrent,
                ["retargeted"] = retargeted,
            };
            var summary = $"已重命名《{oldTitle}》→《{newTitle}》：{newPath}";
            if (isCurrent && !retargeted)
                summary += "（未能自动切换当前目标，请重新打开新文件）";
            return ToolResult.Success(summary, data,
                [new AgentArtifact { Kind = "deck", Path = newPath, Title = newTitle }]);
        },
    };

    private static AgentTool CoursewarePlan() => new()
    {
        Name = "courseware.plan",
        Brief = "列出章节课时与已有课件覆盖",
        Description = "按教材目录查某个章节有哪些课时（小节），并对照课件库看每节是否已有整课课件、对应路径是什么；用于老师问「这一章要做哪些课件 / 还缺哪些课件」时给出产出清单。可传 chapter（章节名 / 章节 id / 小节名）与 grade / subject / textbook；缺省用当前教学上下文。返回 chapter、lessons（topic / sectionId / hasWholeCourseware / status / coursewares）以及 existing / missing 数量；没定位到章节时返回候选 chapters。",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["chapter"] = new JsonObject { ["type"] = "string", ["description"] = "章节名（如「第1章 有理数」）或章节 id 或小节名" },
                ["grade"] = new JsonObject { ["type"] = "string", ["description"] = "年级，缺省用教学上下文" },
                ["subject"] = new JsonObject { ["type"] = "string", ["description"] = "学科，缺省用教学上下文" },
                ["textbook"] = new JsonObject { ["type"] = "string", ["description"] = "教材版本，缺省用教学上下文" },
                ["topic"] = new JsonObject { ["type"] = "string", ["description"] = "可选：小节/课题关键词" },
            },
            ["additionalProperties"] = true,
        },
        Handler = async (ctx, args, ct) =>
        {
            var tags = CoursewareTags.FromContext();
            var grade = GetStr(args, "grade", "").Trim();
            if (grade.Length == 0) grade = tags.Grade;
            var subject = GetStr(args, "subject", "").Trim();
            if (subject.Length == 0) subject = tags.Subject;
            var textbook = GetStr(args, "textbook", "").Trim();
            if (textbook.Length == 0) textbook = tags.Textbook;
            var chapterArg = GetStr(args, "chapter", "").Trim();
            var topic = GetStr(args, "topic", "").Trim();
            if (chapterArg.Length == 0 && topic.Length == 0 && tags.ChapterId.Length > 0)
                chapterArg = tags.ChapterId;

            var (chapter, section, candidates) = ResolveCurriculum(grade, subject, textbook, chapterArg, topic);
            if (chapter is null)
            {
                var chaptersArr = new JsonArray();
                foreach (var c in candidates.Take(60))
                {
                    chaptersArr.Add(new JsonObject
                    {
                        ["id"] = c.Id,
                        ["name"] = c.Name,
                        ["lessonCount"] = c.Children.Count,
                        ["grade"] = c.Grade,
                        ["subject"] = c.Subject,
                        ["textbook"] = c.Textbook,
                        ["volume"] = c.Volume,
                    });
                }
                var dataCh = new JsonObject
                {
                    ["chapter"] = null,
                    ["chapters"] = chaptersArr,
                    ["grade"] = grade,
                    ["subject"] = subject,
                    ["textbook"] = textbook,
                };
                var names = string.Join("、", candidates.Take(8).Select(c => c.Name));
                var msg = candidates.Count == 0
                    ? "没有找到教材章节；可先确认年级 / 学科 / 教材版本，或直接传章节名"
                    : $"没有定位到章节；候选章节：{names}" + (candidates.Count > 8 ? "…" : "") + "。请指定要规划哪一章";
                return ToolResult.Success(msg, dataCh);
            }

            var lessonNodes = section is not null
                ? new List<TeachingCurriculum.Node> { section }
                : (chapter.Children.Count > 0 ? chapter.Children.ToList() : new List<TeachingCurriculum.Node> { chapter });
            var all = await ScanCoursewaresAsync(ct);
            var lessonsArr = new JsonArray();
            var missingTopics = new List<string>();
            var existingCount = 0;
            foreach (var lesson in lessonNodes)
            {
                var hits = ExistingForLesson(all, lesson);
                var has = hits.Count > 0;
                if (has) existingCount++; else missingTopics.Add(lesson.Name);
                var cwArr = new JsonArray();
                foreach (var h in hits.Take(5)) cwArr.Add(CoursewareItemJson(h, ctx.CoursewarePath));
                lessonsArr.Add(new JsonObject
                {
                    ["sectionId"] = lesson.Id,
                    ["topic"] = lesson.Name,
                    ["suggestedTopic"] = lesson.Name,
                    ["hasWholeCourseware"] = has,
                    ["status"] = has ? "existing" : "missing",
                    ["coursewares"] = cwArr,
                });
            }
            var missing = lessonNodes.Count - existingCount;
            var chapterObj = new JsonObject
            {
                ["id"] = chapter.Id,
                ["name"] = chapter.Name,
                ["grade"] = chapter.Grade,
                ["subject"] = chapter.Subject,
                ["textbook"] = chapter.Textbook,
                ["volume"] = chapter.Volume,
                ["pathNames"] = TeachingCurriculum.PathNames(chapter),
            };
            var data = new JsonObject
            {
                ["chapter"] = chapterObj,
                ["matchedSection"] = section is null ? null : section.Name,
                ["total"] = lessonNodes.Count,
                ["existing"] = existingCount,
                ["missing"] = missing,
                ["missingTopics"] = new JsonArray(missingTopics.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                ["lessons"] = lessonsArr,
            };
            var summary = $"《{chapter.Name}》" + (section is null ? "" : $" · 《{section.Name}》")
                          + $" 共 {lessonNodes.Count} 个课时：已有整课课件 {existingCount} 份，缺少 {missing} 份";
            if (missingTopics.Count > 0)
                summary += "；待产出：" + string.Join("、", missingTopics.Take(6)) + (missingTopics.Count > 6 ? "…" : "");
            else if (lessonNodes.Count > 0)
                summary += "；已全部覆盖";
            return ToolResult.Success(summary, data);
        },
    };
}
