using System.IO;
using System.Text;
using System.Text.Json;

namespace Nova.Browser.Agent;

/// <summary>
/// 课堂讲评临时课件：把模型批改学生解答的结果（对错 / 步骤点评 / 正确解法 / 照片）编成
/// 一份标准整课结构（WholeLesson）的单文件 HTML，交给课堂播放器直接播放（支持批注 / 手写 / 翻页）。
/// 不写入课件库，只落在本机 classroom-review 临时目录。
/// </summary>
public static class ClassroomReviewDeck
{
    public static string Root => Path.Combine(App.DataRoot, "classroom-review");

    public sealed class Result
    {
        public string Path { get; init; } = "";
        public string Title { get; init; } = "";
        public int Pages { get; init; }
        public string Error { get; init; } = "";
    }

    private sealed class StepIn
    {
        public string Title { get; init; } = "";
        public string Detail { get; init; } = "";
        public string Comment { get; init; } = "";
        public bool Ok { get; init; } = true;
    }

    private sealed class CaseIn
    {
        public string Title { get; init; } = "";
        public string Student { get; init; } = "";
        public string Verdict { get; init; } = "";
        public string Summary { get; init; } = "";
        public string Question { get; init; } = "";
        public string Answer { get; init; } = "";
        public string Variant { get; init; } = "";
        public string VariantHint { get; init; } = "";
        public List<string> Photos { get; init; } = [];
        public bool HasPhotosField { get; init; }
        public List<string> Notes { get; init; } = [];
        public List<StepIn> Steps { get; init; } = [];
        public List<string> Solution { get; init; } = [];
    }

    // ==================== 读取当前播放页（题面 / 答案 / 描述） ====================

    /// <summary>把整课里的第 pageNumber 页（1 起）读成模型可读的题面 / 答案 / 完整描述。</summary>
    public static AgentPageInfo ReadPage(WholeLesson? lesson, int pageNumber)
    {
        var page = Math.Max(1, pageNumber);
        if (lesson is null) return new AgentPageInfo { Page = page };
        var slides = lesson.Cycles.SelectMany(c => c.Slides).ToList();
        if (slides.Count == 0) return new AgentPageInfo { Page = page };
        var idx = Math.Clamp(page, 1, slides.Count) - 1;
        var s = slides[idx];

        var question = new List<string>();
        var other = new List<string>();
        foreach (var b in s.Blocks ?? [])
        {
            if (b is null) continue;
            var type = (b.Type ?? "text").Trim().ToLowerInvariant();
            var text = (b.Text ?? "").Trim();
            var items = (b.Items ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();
            if (type == "problem")
            {
                var lines = new List<string>();
                if (text.Length > 0) lines.Add(text);
                lines.AddRange(items);
                if (lines.Count > 0) question.Add(string.Join("\n", lines));
                continue;
            }
            if (type == "box")
            {
                var cap = (b.Caption ?? "").Trim();
                if (cap.Length > 0 || text.Length > 0 || items.Count > 0)
                {
                    var head = cap.Length > 0 ? cap + "：" : "";
                    IEnumerable<string> parts = items.Count > 0 ? items : string.IsNullOrWhiteSpace(text) ? [] : [text];
                    other.Add(head + string.Join("；", parts));
                }
                continue;
            }
            if (type == "text")
            {
                if (text.Length > 0 || items.Count > 0)
                {
                    IEnumerable<string> parts = items.Count > 0 ? items : string.IsNullOrWhiteSpace(text) ? [] : [text];
                    other.Add(string.Join("\n", parts));
                }
                continue;
            }
            if (type == "image") { other.Add("[图片]" + (b.Caption ?? "")); continue; }
            if (type == "geo") { other.Add("[几何图]" + (b.Caption ?? "")); continue; }
            if (type == "video" || type == "audio") { other.Add($"[{(type == "video" ? "视频" : "音频")}]" + (b.Caption ?? "")); continue; }
            if (type == "cols")
            {
                foreach (var c in b.Columns ?? [])
                {
                    if (c is null) continue;
                    var part = ((c.Title ?? "").Trim() + " " + (c.Text ?? "").Trim()).Trim();
                    if (part.Length > 0) other.Add(part);
                }
            }
        }
        if (question.Count == 0 && other.Count > 0)
        {
            // 没有 problem 块时，把第一段正文当题面
            question.Add(other[0]);
            other.RemoveAt(0);
        }
        if (s.Items is { Count: > 0 })
            other.Add("条目：" + string.Join("；", s.Items.Select(x => (x ?? "").Trim()).Where(x => x.Length > 0)));
        if (s.Compare is { Count: > 0 })
            foreach (var c in s.Compare)
            {
                if (c is null) continue;
                var part = string.Join(" ", new[] { c.Head, c.Body, c.Formula, c.Result, c.Verdict }
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()));
                if (part.Length > 0) other.Add("对比卡：" + part);
            }
        if (s.CardGrid is { Count: > 0 })
            foreach (var c in s.CardGrid)
            {
                if (c is null) continue;
                var part = string.Join(" ", new[] { c.Head, c.Body, c.Formula, c.Result, c.Verdict }
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()));
                if (part.Length > 0) other.Add("卡片：" + part);
            }
        if (s.Table is not null)
        {
            var rows = s.Table.Rows.Select(r => string.Join(" | ", r.Select(c => (c.T ?? "").Trim())) )
                .Where(x => x.Length > 0).ToList();
            if (rows.Count > 0) other.Add("表格：" + string.Join(" / ", rows));
        }
        if (s.Steps is { Count: > 0 })
        {
            var steps = s.Steps.Select(x => string.Join(" ", new[] { x.Title, x.Formula, x.Result, x.Note }
                .Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()))).Where(x => x.Length > 0).ToList();
            if (steps.Count > 0) other.Add("流程：" + string.Join(" → ", steps));
        }
        if (!string.IsNullOrWhiteSpace(s.Footer)) other.Add("结论：" + s.Footer.Trim());

        var answer = (s.Reveal ?? [])
            .Where(r => r is not null && !string.IsNullOrWhiteSpace(r.Content))
            .Select(r => r.Content.Trim())
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"第 {idx + 1} 页 / 共 {slides.Count} 页");
        if (!string.IsNullOrWhiteSpace(s.Title)) sb.AppendLine("页标题：" + s.Title.Trim());
        if (!string.IsNullOrWhiteSpace(s.Type)) sb.AppendLine("页型：" + s.Type.Trim());
        if (!string.IsNullOrWhiteSpace(s.Do)) sb.AppendLine("学生活动：" + s.Do.Trim());
        if (question.Count > 0)
        {
            sb.AppendLine("【题目】");
            foreach (var q in question) sb.AppendLine(q);
        }
        if (other.Count > 0)
        {
            sb.AppendLine("【页面其他内容（讲解 / 题干补充等）】");
            foreach (var o in other) sb.AppendLine("- " + o);
        }
        if (answer.Count > 0)
        {
            sb.AppendLine("【答案 / 揭示要点（标准答案与讲解）】");
            for (var i = 0; i < answer.Count; i++) sb.AppendLine($"{i + 1}. {answer[i]}");
        }
        if (s.Embed is not null)
            sb.AppendLine("【互动教具】" + (s.Embed.Caption ?? s.Embed.Alt ?? ""));
        if (s.Figures is { Count: > 0 })
        {
            var caps = s.Figures.Select(f => (f.Caption ?? "").Trim()).Where(x => x.Length > 0).Distinct().ToList();
            if (caps.Count > 0) sb.AppendLine("【插图】" + string.Join("；", caps));
        }
        var context = sb.ToString().TrimEnd();
        if (context.Length > 4000) context = context[..4000] + "\n…（已截断）";

        return new AgentPageInfo
        {
            Page = idx + 1,
            Title = (s.Title ?? "").Trim(),
            Question = string.Join("\n", question),
            Answer = string.Join("\n", answer),
            Context = context,
        };
    }

    // ==================== 生成临时讲评课件 ====================

    /// <param name="autoAttachments">
    /// 页面没写 photos 时是否把本轮照片自动对应上去：讲评（classroom.review）= true；
    /// 临时演示（classroom.show，出变式题 / 小结等）= false（需要照片就显式写 photos）。
    /// </param>
    public static Result Build(JsonElement args, string coursewareTitle, AgentPageInfo? pageInfo,
        IReadOnlyList<AgentAttachment> attachments, bool autoAttachments = true)
    {
        try
        {
            if (args.ValueKind != JsonValueKind.Object)
                return new Result { Error = "参数格式不对：需要一个 JSON 对象" };
            var cases = new List<CaseIn>();
            var rootCase = ParseCase(args, isRoot: true);
            JsonElement caseArray = default;
            var hasCaseArray = (args.TryGetProperty("cases", out caseArray) && caseArray.ValueKind == JsonValueKind.Array) ||
                               (args.TryGetProperty("pages", out caseArray) && caseArray.ValueKind == JsonValueKind.Array);
            if (hasCaseArray)
            {
                foreach (var ce in caseArray.EnumerateArray())
                    if (ce.ValueKind == JsonValueKind.Object) cases.Add(MergeDefaults(ParseCase(ce, isRoot: false), rootCase));
            }
            if (cases.Count == 0) cases.Add(rootCase);

            var title = Txt(args, "title");
            if (title.Length == 0)
            {
                var baseName = pageInfo is { Title.Length: > 0 } ? pageInfo.Title : (coursewareTitle ?? "").Trim();
                title = autoAttachments
                    ? (baseName.Length > 0 ? "讲评 · " + baseName : "课堂讲评")
                    : (baseName.Length > 0 ? "课堂板书 · " + baseName : "课堂板书");
            }

            var slides = new List<WholeSlide>();
            for (var i = 0; i < cases.Count; i++)
            {
                var c = cases[i];
                var uris = ResolvePhotoUris(c, i, cases.Count, attachments, autoAttachments);
                slides.Add(BuildCaseSlide(c, uris, pageInfo, i));
                if (c.Variant.Length > 0)
                    slides.Add(BuildVariantSlide(c));
            }
            if (slides.Count == 0) return new Result { Error = "没有收到可展示的内容" };

            var tc = TeachingContext.Current;
            var lesson = new WholeLesson
            {
                Title = title,
                Grade = tc.Grade ?? "",
                Subject = tc.Subject ?? "",
                Chapter = tc.ChapterName ?? "",
                LessonType = "讲评",
                Duration = 45,
                Cycles =
                [
                    new WholeCycle
                    {
                        Id = "review",
                        Label = "课堂讲评",
                        Minutes = Math.Max(5, Math.Min(45, slides.Count * 2)),
                        Slides = slides,
                    },
                ],
            };
            Directory.CreateDirectory(Root);
            WholeLessonHtml.EnsureMathJaxFile(Root);
            var path = Path.Combine(Root, $"讲评-{DateTime.Now:yyyyMMdd-HHmmssfff}.html");
            var html = WholeLessonHtml.Build(lesson);
            File.WriteAllText(path, html, new UTF8Encoding(false));
            try
            {
                var old = new DirectoryInfo(Root).GetFiles("讲评-*.html")
                    .OrderByDescending(f => f.LastWriteTimeUtc).Skip(8).ToList();
                foreach (var f in old) try { f.Delete(); } catch { /* 正在播放的删不掉就算了 */ }
            }
            catch { /* 清理旧临时文件失败不影响播放 */ }
            return new Result { Path = path, Title = title, Pages = slides.Count };
        }
        catch (Exception ex)
        {
            return new Result { Error = "生成临时课件失败：" + ex.GetBaseException().Message };
        }
    }

    private static WholeSlide BuildCaseSlide(CaseIn c, List<string> uris, AgentPageInfo? pageInfo, int index)
    {
        var question = c.Question.Length > 0 ? c.Question : (pageInfo?.Question ?? "").Trim();
        var answer = c.Answer.Length > 0 ? c.Answer : (pageInfo?.Answer ?? "").Trim();
        var verdict = NormalizeVerdict(c.Verdict);
        var blocks = new List<WholeBlock>();
        if (question.Length > 0)
            blocks.Add(new WholeBlock { Type = "problem", Badge = "题目", Text = question });
        if (verdict.Length > 0)
            blocks.Add(new WholeBlock { Type = "text", Style = "lead", Text = "结论：" + verdict, Color = VerdictColor(verdict) });
        if (c.Summary.Length > 0)
            blocks.Add(new WholeBlock { Type = "text", Style = "paragraph", Text = c.Summary });
        if (c.Notes.Count > 0)
            blocks.Add(new WholeBlock { Type = "box", Caption = "要点", Items = c.Notes });
        if (c.Steps.Count > 0)
        {
            var items = new List<string>();
            for (var i = 0; i < c.Steps.Count; i++)
            {
                var st = c.Steps[i];
                var line = new StringBuilder();
                line.Append(st.Ok ? "✓ " : "✗ ");
                line.Append("第").Append(i + 1).Append("步");
                if (st.Title.Length > 0) line.Append(" · ").Append(st.Title);
                if (st.Detail.Length > 0) line.Append("：").Append(st.Detail);
                if (st.Comment.Length > 0) line.Append(" —— ").Append(st.Comment);
                var text = line.ToString();
                if (!st.Ok && !text.Contains("==", StringComparison.Ordinal))
                    text = "==hot:" + text + "==";
                items.Add(text);
            }
            blocks.Add(new WholeBlock { Type = "box", Caption = "步骤点评", Items = items });
        }

        var figures = new List<WholeFigure>();
        for (var i = 0; i < uris.Count; i++)
        {
            figures.Add(new WholeFigure
            {
                Id = "stu" + (i + 1),
                Data = uris[i],
                Caption = uris.Count > 1 ? $"学生解答 {i + 1}" : "学生解答",
                Layout = i == 0 ? "right" : "bottom",
                Width = i == 0 ? 0.4 : 0.72,
                Alt = "学生解答",
            });
        }

        var reveals = new List<WholeReveal>();
        foreach (var line in c.Solution)
            if (line.Length > 0) reveals.Add(new WholeReveal { Content = line });
        if (answer.Length > 0)
            reveals.Add(new WholeReveal { Content = "答案：" + answer, Color = "ok" });
        if (reveals.Count == 0 && c.Steps.Count > 0)
            reveals.Add(new WholeReveal { Content = "按上述正确步骤重新书写一遍。", Color = "ok" });

        string slideTitle;
        if (c.Title.Length > 0)
        {
            slideTitle = c.Title;
        }
        else if (c.Student.Length > 0 || verdict.Length > 0 || uris.Count > 0)
        {
            var who = c.Student.Length > 0 ? c.Student + " 的解答" : (verdict.Length > 0 || uris.Count > 0 ? "学生解答" : "解答");
            slideTitle = verdict.Length > 0 ? who + " · " + verdict : who;
        }
        else
        {
            slideTitle = "第 " + (index + 1) + " 题";
        }
        return new WholeSlide
        {
            Title = slideTitle,
            Type = "practice",
            Blocks = blocks,
            Figures = figures,
            Reveal = reveals,
            BoxCaption = "步骤点评",
        };
    }

    private static WholeSlide BuildVariantSlide(CaseIn c)
    {
        var blocks = new List<WholeBlock>
        {
            new() { Type = "problem", Badge = "变式", Text = c.Variant },
        };
        var reveals = new List<WholeReveal>();
        if (c.VariantHint.Length > 0)
            reveals.Add(new WholeReveal { Content = "提示：" + c.VariantHint, Color = "accent" });
        return new WholeSlide
        {
            Title = "同类变式",
            Type = "practice",
            Blocks = blocks,
            Reveal = reveals,
        };
    }

    private static string NormalizeVerdict(string raw)
    {
        var v = (raw ?? "").Trim();
        if (v.Length == 0) return "";
        if (v.Contains("部分", StringComparison.Ordinal) || v.Contains("半对", StringComparison.Ordinal) ||
            v.Contains("不完全", StringComparison.Ordinal))
            return "部分正确";
        if (v.Contains("错", StringComparison.Ordinal) || v.Contains("误", StringComparison.Ordinal) ||
            v.Equals("×", StringComparison.Ordinal) || v.Equals("✗", StringComparison.Ordinal))
            return "错误";
        if (v.Contains("对", StringComparison.Ordinal) || v.Contains("正确", StringComparison.Ordinal) ||
            v.Equals("✓", StringComparison.Ordinal) || v.Equals("√", StringComparison.Ordinal))
            return "正确";
        return v;
    }

    private static string VerdictColor(string verdict)
    {
        if (verdict.Contains("错", StringComparison.Ordinal)) return "hot";
        if (verdict.Contains("部分", StringComparison.Ordinal)) return "accent";
        if (verdict.Contains("正确", StringComparison.Ordinal)) return "ok";
        return "";
    }

    private static List<string> ResolvePhotoUris(CaseIn c, int caseIndex, int caseCount,
        IReadOnlyList<AgentAttachment> attachments, bool autoAttachments)
    {
        var uris = new List<string>();
        if (c.HasPhotosField)
        {
            // 显式写了 photos（包括空数组 [] = 本页不要照片）：只按写的来
            foreach (var r in c.Photos)
            {
                var att = FindAttachment(r, attachments);
                if (att is not null) { AddAttachmentUri(uris, att); continue; }
                AddFileUri(uris, r);
            }
            return uris;
        }
        if (!autoAttachments || attachments.Count == 0) return uris;
        if (caseCount == 1)
        {
            foreach (var a in attachments) AddAttachmentUri(uris, a);
            return uris;
        }
        if (attachments.Count == caseCount) AddAttachmentUri(uris, attachments[caseIndex]);
        else if (caseIndex < attachments.Count) AddAttachmentUri(uris, attachments[caseIndex]);
        return uris;
    }

    private static AgentAttachment? FindAttachment(string refText, IReadOnlyList<AgentAttachment> attachments)
    {
        var r = (refText ?? "").Trim();
        if (r.Length == 0) return null;
        foreach (var a in attachments)
            if (string.Equals(a.Id, r, StringComparison.OrdinalIgnoreCase)) return a;
        if (int.TryParse(r, out var n) && n >= 1 && n <= attachments.Count) return attachments[n - 1];
        foreach (var a in attachments)
            if (string.Equals(a.Name, r, StringComparison.OrdinalIgnoreCase)) return a;
        return null;
    }

    private static void AddAttachmentUri(List<string> uris, AgentAttachment a)
    {
        try
        {
            var bytes = AgentAttachmentStore.ReadBytes(a);
            if (bytes is null || bytes.Length == 0) return;
            var mime = string.IsNullOrWhiteSpace(a.Mime) ? GuessMime(a.Name) : a.Mime;
            uris.Add("data:" + mime + ";base64," + Convert.ToBase64String(bytes));
        }
        catch { /* 单张读不出就跳过 */ }
    }

    private static void AddFileUri(List<string> uris, string refText)
    {
        try
        {
            var r = (refText ?? "").Trim();
            if (r.Length == 0) return;
            var full = Path.IsPathRooted(r) ? r : Path.Combine(App.DataRoot, r);
            if (!File.Exists(full)) return;
            var bytes = File.ReadAllBytes(full);
            if (bytes.Length == 0) return;
            uris.Add("data:" + GuessMime(full) + ";base64," + Convert.ToBase64String(bytes));
        }
        catch { /* 单张读不出就跳过 */ }
    }

    private static string GuessMime(string? name)
    {
        var ext = Path.GetExtension(name ?? "").ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".gif" => "image/gif",
            _ => "image/jpeg",
        };
    }

    // ==================== 参数解析（宽容：字段缺省 / 类型不符都不报错） ====================

    private static CaseIn MergeDefaults(CaseIn c, CaseIn root) => new()
    {
        Title = c.Title,
        Student = c.Student,
        Verdict = c.Verdict.Length > 0 ? c.Verdict : root.Verdict,
        Summary = c.Summary,
        Question = c.Question.Length > 0 ? c.Question : root.Question,
        Answer = c.Answer.Length > 0 ? c.Answer : root.Answer,
        Variant = c.Variant.Length > 0 ? c.Variant : root.Variant,
        VariantHint = c.VariantHint.Length > 0 ? c.VariantHint : root.VariantHint,
        Photos = c.HasPhotosField ? c.Photos : root.Photos,
        HasPhotosField = c.HasPhotosField || root.HasPhotosField,
        Notes = c.Notes.Count > 0 ? c.Notes : root.Notes,
        Steps = c.Steps.Count > 0 ? c.Steps : root.Steps,
        Solution = c.Solution.Count > 0 ? c.Solution : root.Solution,
    };

    private static CaseIn ParseCase(JsonElement e, bool isRoot)
    {
        if (e.ValueKind != JsonValueKind.Object) return new CaseIn();
        var variant = Txt(e, "variant");
        var variantHint = "";
        if (e.TryGetProperty("variant", out var vEl) && vEl.ValueKind == JsonValueKind.Object)
        {
            variant = Txt(vEl, "question");
            variantHint = Txt(vEl, "hint");
        }
        var photos = new List<string>();
        var hasPhotosField = false;
        if (e.TryGetProperty("photos", out var pe) || e.TryGetProperty("photo", out pe))
        {
            hasPhotosField = true;
            if (pe.ValueKind == JsonValueKind.Array)
                foreach (var x in pe.EnumerateArray()) AddPhotoRef(photos, x);
            else AddPhotoRef(photos, pe);
        }
        var notes = new List<string>();
        if (e.TryGetProperty("notes", out var ne))
        {
            if (ne.ValueKind == JsonValueKind.String)
            {
                var n = (ne.GetString() ?? "").Trim();
                if (n.Length > 0) notes.Add(n);
            }
            else if (ne.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in ne.EnumerateArray())
                {
                    var line = x.ValueKind == JsonValueKind.String ? (x.GetString() ?? "") :
                        x.ValueKind == JsonValueKind.Object ? FirstText(x, "text", "content", "line") : "";
                    line = line.Trim();
                    if (line.Length > 0) notes.Add(line);
                }
            }
        }
        var steps = new List<StepIn>();
        foreach (var se in Array(e, "steps"))
        {
            if (se.ValueKind == JsonValueKind.String)
            {
                var s = (se.GetString() ?? "").Trim();
                if (s.Length == 0) continue;
                var bad = s.Contains("✗", StringComparison.Ordinal) || s.StartsWith("错", StringComparison.Ordinal) ||
                          s.Contains("错误", StringComparison.Ordinal);
                steps.Add(new StepIn { Title = s, Ok = !bad });
            }
            else if (se.ValueKind == JsonValueKind.Object)
            {
                var title = Txt(se, "title");
                if (title.Length == 0) title = Txt(se, "name");
                if (title.Length == 0) title = Txt(se, "step");
                var detail = Txt(se, "detail");
                if (detail.Length == 0) detail = Txt(se, "text");
                if (detail.Length == 0) detail = Txt(se, "content");
                var comment = Txt(se, "comment");
                if (comment.Length == 0) comment = Txt(se, "note");
                if (comment.Length == 0) comment = Txt(se, "why");
                var ok = true;
                if (se.TryGetProperty("ok", out var okEl)) ok = AsBool(okEl, true);
                else if (se.TryGetProperty("correct", out var corEl)) ok = AsBool(corEl, true);
                else if (se.TryGetProperty("wrong", out var wrEl)) ok = !AsBool(wrEl, false);
                else if (title.Contains("✗", StringComparison.Ordinal) || detail.Contains("错误", StringComparison.Ordinal))
                    ok = false;
                if (title.Length > 0 || detail.Length > 0 || comment.Length > 0)
                    steps.Add(new StepIn { Title = title, Detail = detail, Comment = comment, Ok = ok });
            }
        }
        var solution = new List<string>();
        foreach (var name in new[] { "solution", "correct", "correctSolution" })
        {
            if (!e.TryGetProperty(name, out var solEl)) continue;
            if (solEl.ValueKind == JsonValueKind.String)
            {
                foreach (var line in (solEl.GetString() ?? "").Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
                    if (line.Trim().Length > 0) solution.Add(line.Trim());
            }
            else if (solEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in solEl.EnumerateArray())
                {
                    var line = x.ValueKind == JsonValueKind.String ? (x.GetString() ?? "") :
                        x.ValueKind == JsonValueKind.Object ? FirstText(x, "text", "content", "line", "step") : "";
                    line = line.Trim();
                    if (line.Length > 0) solution.Add(line);
                }
            }
            if (solution.Count > 0) break;
        }
        var student = Txt(e, "student");
        if (student.Length == 0) student = Txt(e, "name");
        var verdict = Txt(e, "verdict");
        if (verdict.Length == 0) verdict = Txt(e, "result");
        if (verdict.Length == 0) verdict = Txt(e, "conclusion");
        if (verdict.Length == 0) verdict = Txt(e, "judge");
        var summary = Txt(e, "summary");
        if (summary.Length == 0) summary = Txt(e, "overall");
        if (summary.Length == 0) summary = Txt(e, "comment");
        var question = Txt(e, "question");
        if (question.Length == 0) question = Txt(e, "problem");
        return new CaseIn
        {
            // 根对象的 title 是整份课件标题，不能当成单页标题；分页对象里的 title 才是页标题
            Title = isRoot ? FirstText(e, "pageTitle") : Txt(e, "title"),
            Student = student,
            Verdict = verdict,
            Summary = summary,
            Question = question,
            Answer = Txt(e, "answer"),
            Variant = variant,
            VariantHint = variantHint,
            Photos = photos,
            HasPhotosField = hasPhotosField,
            Notes = notes,
            Steps = steps,
            Solution = solution,
        };
    }

    private static void AddPhotoRef(List<string> photos, JsonElement x)
    {
        if (x.ValueKind == JsonValueKind.String)
        {
            var s = (x.GetString() ?? "").Trim();
            if (s.Length > 0) photos.Add(s);
        }
        else if (x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out var n) && n > 0) photos.Add(n.ToString());
        else if (x.ValueKind == JsonValueKind.Object)
        {
            var id = Txt(x, "id");
            if (id.Length == 0) id = Txt(x, "attachmentId");
            if (id.Length == 0) id = Txt(x, "path");
            if (id.Length > 0) photos.Add(id);
        }
    }

    private static string Txt(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => (v.GetString() ?? "").Trim(),
            JsonValueKind.Number => v.GetRawText(),
            _ => "",
        };
    }

    private static string FirstText(JsonElement e, params string[] names)
    {
        foreach (var n in names)
        {
            var t = Txt(e, n);
            if (t.Length > 0) return t;
        }
        return "";
    }

    private static IEnumerable<JsonElement> Array(JsonElement e, string name)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            return v.EnumerateArray();
        return [];
    }

    private static bool AsBool(JsonElement v, bool def) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => bool.TryParse(v.GetString(), out var b) ? b : def,
        JsonValueKind.Number => !v.TryGetInt32(out var n) || n != 0,
        _ => def,
    };
}
