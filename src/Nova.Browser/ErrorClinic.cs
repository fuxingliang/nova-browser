using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 错误辨析汇总：把一段时间的课堂讲评学情（错误类型 / 知识点）聚合成一份
/// 可直接课前播放的课件。复用整课课件的渲染与播放器，因此公式、键盘翻页都可用。
/// <para>
/// 产物落在 <c>文档\Nova讲题课件\课堂讲评\</c>，课件库「讲评」里能看到；
/// 因为是跨课时的汇总，不挂到某一个备课包，避免覆盖那一课的单次讲评。
/// </para>
/// </summary>
public static class ErrorClinic
{
    public sealed class Stats
    {
        public string ScopeLabel = "";
        public string ChapterName = "";
        public int Reviews;
        public int Cases;
        public int WrongCases;
        public readonly Dictionary<string, int> Errors = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> Knowledge = new(StringComparer.Ordinal);
        public readonly List<string> Titles = [];
    }

    private sealed class ClinicDto
    {
        public string? Title { get; set; }
        public string? Summary { get; set; }
        public List<ClinicItem>? Items { get; set; }
    }

    private sealed class ClinicItem
    {
        public string? Error { get; set; }
        public string? Why { get; set; }
        public string? Example { get; set; }
        public List<string>? Correct { get; set; }
        public string? Check { get; set; }
        public string? Variant { get; set; }
        public string? Hint { get; set; }
        public string? Answer { get; set; }
    }

    /// <summary>收集讲评学情：<paramref name="chapterId"/> 为空或 <paramref name="wholeTerm"/> 为真时按学期汇总。</summary>
    public static Stats Collect(string grade, string subject, string chapterId, string chapterName, bool wholeTerm)
    {
        var stats = new Stats
        {
            ScopeLabel = wholeTerm || chapterId.Length == 0 ? "本学期" : "本章",
            ChapterName = wholeTerm ? "" : chapterName,
        };
        var folder = Path.Combine(AppSettings.GetLessonFolder(), "课堂讲评");
        if (!Directory.Exists(folder)) return stats;

        var cutoff = DateTime.Now.AddDays(-200);
        foreach (var file in SafeJsonFiles(folder))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                var g = Str(root, "grade");
                var s = Str(root, "subject");
                if (grade.Length > 0 && g.Length > 0 && !g.Equals(grade, StringComparison.OrdinalIgnoreCase)) continue;
                if (subject.Length > 0 && s.Length > 0 && !s.Equals(subject, StringComparison.OrdinalIgnoreCase)) continue;

                if (!stats.ScopeLabel.Equals("本学期", StringComparison.Ordinal))
                {
                    // 本章：章节本身或章节祖先链命中即可
                    var ch = Str(root, "chapter");
                    var chain = new List<string>();
                    if (root.TryGetProperty("chapter_path", out var cp) && cp.ValueKind == JsonValueKind.Array)
                        foreach (var x in cp.EnumerateArray())
                            if (x.ValueKind == JsonValueKind.String) chain.Add(x.GetString() ?? "");
                    if (chapterId.Length > 0 && ch != chapterId && !chain.Contains(chapterId)) continue;
                }

                if (DateTime.TryParse(Str(root, "createdAt"), out var created) && created < cutoff) continue;
                if (!root.TryGetProperty("review", out var rv) || rv.ValueKind != JsonValueKind.Object)
                {
                    // 老讲评（还没有 review 摘要）从 HTML 里的 D.cases 兜底统计
                    if (!TryReadReviewHtml(Path.ChangeExtension(file, ".html"),
                            out var oldCount, out var oldRate, out var oldErrors, out var oldTitles))
                        continue;
                    stats.Reviews++;
                    stats.Cases += oldCount;
                    stats.WrongCases += (int)Math.Round(oldRate * oldCount);
                    foreach (var e in oldErrors.Distinct())
                        stats.Errors[e] = stats.Errors.TryGetValue(e, out var n0) ? n0 + 1 : 1;
                    foreach (var t in oldTitles)
                        if (stats.Titles.Count < 12 && !stats.Titles.Contains(t)) stats.Titles.Add(t);
                    continue;
                }

                var count = Int(rv, "count");
                if (count <= 0) continue;
                stats.Reviews++;
                stats.Cases += count;
                stats.WrongCases += (int)Math.Round(Double(rv, "errorRate") * count);

                if (rv.TryGetProperty("topErrors", out var te) && te.ValueKind == JsonValueKind.Array)
                    foreach (var x in te.EnumerateArray())
                        if (x.ValueKind == JsonValueKind.String && x.GetString() is { Length: > 0 } err)
                        {
                            var key = err.Trim();
                            stats.Errors[key] = stats.Errors.TryGetValue(key, out var n) ? n + 1 : 1;
                        }

                if (rv.TryGetProperty("knowledge", out var kn) && kn.ValueKind == JsonValueKind.Array)
                    foreach (var x in kn.EnumerateArray())
                        if (x.ValueKind == JsonValueKind.String && x.GetString() is { Length: > 0 } k)
                        {
                            var key = k.Trim();
                            stats.Knowledge[key] = stats.Knowledge.TryGetValue(key, out var n) ? n + 1 : 1;
                        }

                var title = Str(root, "title");
                if (title.Length > 0 && stats.Titles.Count < 12 && !stats.Titles.Contains(title))
                    stats.Titles.Add(title);
            }
            catch { /* 单个 sidecar 坏了不影响整体汇总 */ }
        }
        return stats;
    }

    /// <summary>让模型归纳典型错误并生成课件；失败返回空路径与原因。</summary>
    public static async Task<(string Path, string Error)> GenerateAsync(
        Stats stats, string grade, string subject, string chapterName,
        LlmEndpoint endpoint, string model, CancellationToken ct)
    {
        if (stats.Reviews == 0) return ("", "还没有可汇总的课堂讲评");
        if (model.Trim().Length == 0) return ("", "请先填写识图/文本模型名");

        var scope = stats.ScopeLabel;
        var errors = string.Join("\n", stats.Errors.OrderByDescending(kv => kv.Value).Take(8)
            .Select(kv => $"- {kv.Key}（{kv.Value} 次）"));
        var knowledge = string.Join("、", stats.Knowledge.OrderByDescending(kv => kv.Value)
            .Take(10).Select(kv => kv.Key));
        var titles = string.Join("\n", stats.Titles.Take(10).Select(t => "- " + t));

        var prompt = $$"""
            你是{{grade}}{{subject}}备课助手。下面是{{scope}}课堂讲评的学情汇总：
            - 共 {{stats.Reviews}} 次讲评、{{stats.Cases}} 份学生解答，其中 {{stats.WrongCases}} 份出现错误。
            - 错误类型（出现次数）：
            {{(errors.Length > 0 ? errors : "（无分类数据）")}}
            - 涉及知识点：{{(knowledge.Length > 0 ? knowledge : "（无）")}}
            - 近期讲评的题目 / 主题：
            {{(titles.Length > 0 ? titles : "（无）")}}

            请归纳 3–5 个最典型、最值得统一纠正的错误，按「出现次数 × 影响面」排序。
            只输出一个 JSON 对象，不要 Markdown、不要解释：
            {
              "title": "{{(chapterName.Length > 0 ? chapterName : "本阶段")}}错误辨析",
              "summary": "一句话总览：最容易错在什么、根源是什么（80 字以内）",
              "items": [
                {
                  "error": "错因短标题（不超过 14 字）",
                  "why": "学生为什么会这么想（1–2 句）",
                  "example": "一个典型错误写法或式子",
                  "correct": ["正确做法第 1 步", "第 2 步", "…"],
                  "check": "下次遇到这类题，先做的自检动作（一句话）",
                  "variant": "一道变式题",
                  "hint": "变式的分步提示",
                  "answer": "变式答案"
                }
              ]
            }
            要求：
            - 不要编造统计数字，只基于上面的学情归纳；数据不足时按学科常识补全典型错误。
            - 只用教材内的方法，不要引入本学段没学过的方法。
            - 变式题难度略高于原错误处的题目，但不超纲。
            - 数学式子用 LaTeX：行内写 \( … \)，JSON 字符串里的反斜杠写两个（例如 \\(x^{2}\\)）。
            - 只输出 JSON，确保结尾完整。
            """;

        var (text, error) = await LlmClient.ChatAsync(prompt, model, ct, endpoint,
            "你是严谨的中学备课助手，只输出合法 JSON，不输出 Markdown 或解释。", 6000);
        if (text is null) return ("", error.Length > 0 ? error : "模型没有返回内容");

        var json = LlmJson.Extract(text);
        if (json is null) return ("", "模型没有返回可解析的 JSON");
        ClinicDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ClinicDto>(JsonRepair.Repair(json),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex)
        {
            return ("", "JSON 解析失败：" + ex.GetBaseException().Message);
        }
        if (dto?.Items is not { Count: > 0 }) return ("", "模型没有归纳出典型错误");

        var title = (dto.Title ?? "").Trim();
        if (title.Length == 0)
            title = (chapterName.Length > 0 ? chapterName : "本阶段") + "错误辨析";

        var lesson = BuildLesson(dto.Items, title, (dto.Summary ?? "").Trim(), stats, grade, subject);
        var folder = Path.Combine(AppSettings.GetLessonFolder(), "课堂讲评");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"错误辨析-{SafeName(title)}-{DateTime.Now:yyyyMMdd-HHmmss}.html");
        File.WriteAllText(path, WholeLessonHtml.Build(lesson), new UTF8Encoding(false));

        try
        {
            var sidecar = new
            {
                kind = "review",
                title,
                grade,
                subject,
                scope,
                chapter_name = chapterName,
                createdAt = DateTime.Now.ToString("o"),
                html = Path.GetFileName(path),
                clinic = new
                {
                    scope,
                    reviews = stats.Reviews,
                    cases = stats.Cases,
                    wrong = stats.WrongCases,
                    errors = stats.Errors.OrderByDescending(kv => kv.Value).Take(8).Select(kv => kv.Key).ToList(),
                },
            };
            TeachingContext.WriteSidecar(path, sidecar, "review");
            CoursewareStore.Forget(path);
        }
        catch { /* 元数据失败不影响课件 */ }

        return (path, "");
    }

    private static WholeLesson BuildLesson(List<ClinicItem> items, string title, string summary,
        Stats stats, string grade, string subject)
    {
        var lesson = new WholeLesson
        {
            Title = title,
            Grade = grade,
            Subject = subject,
            LessonType = "错题辨析",
            Duration = Math.Max(8, 2 + items.Count * 2),
        };

        // 开场：统计 + 总览
        var overview = new List<string>
        {
            $"共汇总 {stats.Reviews} 次讲评、{stats.Cases} 份解答，其中 {stats.WrongCases} 份出现错误",
        };
        var topErrors = stats.Errors.OrderByDescending(kv => kv.Value).Take(4)
            .Select(kv => $"{kv.Key}（{kv.Value} 次）").ToList();
        if (topErrors.Count > 0) overview.Add("出现最多的错误：" + string.Join("、", topErrors));
        var topKnowledge = stats.Knowledge.OrderByDescending(kv => kv.Value).Take(6)
            .Select(kv => kv.Key).ToList();
        if (topKnowledge.Count > 0) overview.Add("涉及知识点：" + string.Join("、", topKnowledge));

        lesson.Cycles.Add(new WholeCycle
        {
            Id = "overview",
            Label = "开场",
            Minutes = 1,
            Slides =
            [
                new WholeSlide
                {
                    Title = title,
                    Blocks =
                    [
                        new WholeBlock { Type = "text", Style = "lead", Text = summary.Length > 0 ? summary : "把最近错得最多的几处统一纠正一遍。" },
                        new WholeBlock { Type = "text", Style = "bullets", Items = overview },
                    ],
                },
            ],
        });

        var no = 0;
        foreach (var item in items.Take(6))
        {
            var err = (item.Error ?? "").Trim();
            if (err.Length == 0) continue;
            no++;
            var wrongSide = new List<string>();
            if (!string.IsNullOrWhiteSpace(item.Why)) wrongSide.Add("学生的想法：" + item.Why!.Trim());
            if (!string.IsNullOrWhiteSpace(item.Example)) wrongSide.Add("典型写法：" + item.Example!.Trim());

            var correct = (item.Correct ?? [])
                .Select(x => (x ?? "").Trim())
                .Where(x => x.Length > 0)
                .ToList();

            var slides = new List<WholeSlide>
            {
                new()
                {
                    Title = err,
                    Blocks =
                    [
                        new WholeBlock { Type = "text", Style = "bullets", Items = wrongSide },
                        new WholeBlock
                        {
                            Type = "text",
                            Style = "para",
                            Text = string.IsNullOrWhiteSpace(item.Check) ? "" : "自检：" + item.Check!.Trim(),
                        },
                    ],
                    Reveal = [new WholeReveal { Content = "怎么改：" + string.Join("；", correct) }],
                },
            };

            if (!string.IsNullOrWhiteSpace(item.Variant))
            {
                slides.Add(new WholeSlide
                {
                    Title = "马上练一道",
                    Blocks =
                    [
                        new WholeBlock
                        {
                            Type = "problem",
                            Badge = "变式",
                            Text = item.Variant!.Trim(),
                        },
                    ],
                    Reveal = string.IsNullOrWhiteSpace(item.Answer)
                        ? []
                        : [new WholeReveal { Content = "解：" + item.Answer!.Trim() }],
                });
            }

            lesson.Cycles.Add(new WholeCycle
            {
                Id = $"e{no}",
                Label = err,
                Minutes = 2,
                Slides = slides,
            });
        }

        if (lesson.Cycles.Count == 1)
        {
            lesson.Cycles.Add(new WholeCycle
            {
                Id = "empty",
                Label = "提示",
                Minutes = 1,
                Slides =
                [
                    new WholeSlide
                    {
                        Title = "暂时没有可归纳的错误",
                        Blocks = [new WholeBlock { Type = "text", Style = "para", Text = "多讲评几份学生解答后，再回来汇总。" }],
                    },
                ],
            });
        }

        WholeLessonHtml.Normalize(lesson);
        return lesson;
    }

    private static IEnumerable<string> SafeJsonFiles(string folder)
    {
        try { return Directory.EnumerateFiles(folder, "*.json", SearchOption.TopDirectoryOnly).ToList(); }
        catch { return []; }
    }

    /// <summary>老讲评没有 review 摘要时，从生成的 HTML 里读 D.cases 统计份数、错误率与错因。</summary>
    private static bool TryReadReviewHtml(string path,
        out int count, out double errorRate, out List<string> errors, out List<string> titles)
    {
        count = 0;
        errorRate = 0;
        errors = [];
        titles = [];
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 16 * 1024 * 1024) return false; // 带照片的单文件可能很大
            var text = File.ReadAllText(path);
            var at = text.IndexOf("const D =", StringComparison.Ordinal);
            if (at < 0) return false;
            at = text.IndexOf('{', at);
            if (at < 0) return false;
            var json = SliceJsonObject(text, at);
            if (json is null) return false;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("cases", out var cases) || cases.ValueKind != JsonValueKind.Array) return false;

            var total = 0;
            var wrong = 0;
            foreach (var c in cases.EnumerateArray())
            {
                total++;
                var t = Str(c, "title");
                if (t.Length > 0 && titles.Count < 12 && !titles.Contains(t)) titles.Add(t);
                if (c.TryGetProperty("firstError", out var fe) && fe.ValueKind == JsonValueKind.Object && BoolOf(fe, "found"))
                {
                    wrong++;
                    var et = Str(fe, "title");
                    if (et.Length > 0) errors.Add(et.Trim());
                }
            }
            if (total == 0) return false;
            count = total;
            errorRate = (double)wrong / total;
            return true;
        }
        catch { return false; }
    }

    /// <summary>从 start 处的 '{' 起，按括号配平截出完整 JSON 对象（跳过字符串内的括号）。</summary>
    private static string? SliceJsonObject(string text, int start)
    {
        var depth = 0;
        var inString = false;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (c == '\\') { i++; continue; }
                if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; continue; }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return text[start..(i + 1)];
            }
        }
        return null;
    }

    private static string SafeName(string s)
    {
        var keep = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (char.IsLetterOrDigit(c) || c is ' ' or '·' or '-' or '_') keep.Append(c);
            else keep.Append('_');
        }
        var text = keep.ToString().Trim();
        return text.Length == 0 ? "错误辨析" : text.Length > 40 ? text[..40] : text;
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int Int(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    private static double Double(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : 0;

    private static bool BoolOf(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
