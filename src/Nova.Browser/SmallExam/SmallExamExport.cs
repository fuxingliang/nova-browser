using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Nova.Browser;

/// <summary>
/// 小考线的成绩导出与整场次归档。
/// 成绩 CSV 与归档 zip 用同一套生成逻辑（<see cref="BuildGradesCsv"/>），
/// 保证「屏幕上导出的」和「归档里存的」永远一致。
/// </summary>
public static class SmallExamExport
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 生成成绩表 CSV（**不含 BOM**，由调用方按需添加）。
    /// 行 = 学生（多页自动合并），列 = 学号/姓名/班级/各题得分/总分/满分/页数/逐题明细/接收时间。
    /// <paramref name="onlyPapers"/> 非空时只导出这些答卷（按班级页签单独导出用）。
    /// </summary>
    public static string BuildGradesCsv(SmallExamSession session,
        IReadOnlyCollection<ReceivedPaper>? onlyPapers = null)
    {
        var plan = session.Plan;
        var allQ = plan.AllQuestions.ToList();
        var planTotal = allQ.Sum(q => q.MaxScore);
        var sb = new StringBuilder();
        sb.Append("学号,姓名,班级");
        foreach (var q in allQ)
            sb.Append(',').Append(Csv((q.No.Length > 0 ? q.No : "?") + "题(" + q.MaxScore + ")"));
        sb.AppendLine(",总分,满分,页数,逐题明细,接收时间");

        // 按学生合并多页：题号跨页唯一，总分 = 各页之和。
        // 分组口径与「按学生」列表/成绩上云一致：一摞（StackId）优先；
        // 第 2 页起常常只写姓名，只按「学号+姓名」会拆成两行。
        var source = onlyPapers ?? session.Papers;
        var groups = source
            .GroupBy(p => SmallExamStudentRow.KeyOf(session, p))
            .Select(g =>
            {
                var pages = g.OrderBy(x => x.PageNo).ThenBy(x => x.Seq).ToList();
                var cls = pages
                    .Select(p => p.ClassName.Length > 0 ? p.ClassName : session.ClassOf(p))
                    .FirstOrDefault(n => n.Length > 0) ?? "";
                return new
                {
                    No = pages.Select(p => p.StudentNo).FirstOrDefault(x => x.Length > 0) ?? "",
                    Name = pages.Select(p => p.StudentName).FirstOrDefault(x => x.Length > 0) ?? "",
                    ClassName = cls,
                    Pages = pages,
                    FirstSeq = pages.Min(x => x.Seq),
                };
            })
            .OrderBy(g => g.ClassName, StringComparer.CurrentCulture)
            .ThenBy(g => g.FirstSeq)
            .ToList();

        foreach (var g in groups)
        {
            var scores = new System.Collections.Generic.Dictionary<string, int>();
            foreach (var p in g.Pages)
                foreach (var kv in p.ScoresByQuestion) scores[kv.Key] = kv.Value;
            var total = g.Pages.Sum(p => p.Score);

            sb.Append(Csv(g.No)).Append(',').Append(Csv(g.Name))
              .Append(',').Append(Csv(g.ClassName));
            foreach (var q in allQ)
                sb.Append(',').Append(scores.TryGetValue(q.Qid, out var sc) ? sc.ToString() : "");

            var items = string.Join(" | ",
                g.Pages.Where(p => p.ItemsText.Length > 0).Select(p => $"第{p.PageNo}页 {p.ItemsText}"));
            var reasons = string.Join("；",
                g.Pages.Where(p => p.Reason.Length > 0).Select(p => p.Reason));
            var detailText = items + (reasons.Length > 0 ? " ⚠ " + reasons : "");
            var time = g.Pages.Max(p => p.ReceivedAt).ToString("HH:mm:ss");

            sb.Append(',').Append(total).Append(',').Append(planTotal).Append(',').Append(g.Pages.Count)
              .Append(',').Append(Csv(detailText)).Append(',').Append(Csv(time));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>把整场次打包成一个 zip：成绩表 + 场次存档 json + 原图/底图/切图。返回（文件数, 图片字节数）。</summary>
    public static (int Files, long ImageBytes) ExportArchive(SmallExamSession session, string zipPath)
    {
        var dir = SmallExamStore.SessionDir(session.Id);
        var files = 0;
        long imageBytes = 0;

        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        AddText(zip, "成绩表.csv", BuildGradesCsv(session), withBom: true);
        files++;
        AddText(zip, "场次存档.json", JsonSerializer.Serialize(session, JsonOpts), withBom: false);
        files++;

        foreach (var sub in new[] { "papers", "plan", "crops", "批改" })
        {
            var abs = Path.Combine(dir, sub);
            if (!Directory.Exists(abs)) continue;
            foreach (var f in Directory.EnumerateFiles(abs, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(dir, f).Replace('\\', '/');
                zip.CreateEntryFromFile(f, rel, CompressionLevel.Optimal);
                files++;
                imageBytes += new FileInfo(f).Length;
            }
        }
        return (files, imageBytes);
    }

    private static void AddText(ZipArchive zip, string entryName, string text, bool withBom)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        if (withBom) stream.Write(Encoding.UTF8.GetPreamble());
        stream.Write(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>CSV 字段转义：含逗号/引号/换行时加引号。</summary>
    private static string Csv(string? s)
    {
        s ??= "";
        return s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r')
            ? "\"" + s.Replace("\"", "\"\"") + "\""
            : s;
    }
}
