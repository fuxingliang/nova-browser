using System.IO;
using System.IO.Compression;
using System.Text;

namespace Nova.Browser;

/// <summary>
/// 把教案写成最小可用的 .docx（Word / WPS 直接打开），不依赖 Office。
/// 公式走 <see cref="LatexPlain"/> 转成可读文本；表格用教学过程五行表。
/// </summary>
internal static class DocxExport
{
    public static void WriteLessonPlan(string path, LessonPlan plan)
    {
        var body = new StringBuilder();
        body.Append(Para(plan.Title, bold: true, size: 36, center: true));
        var meta = string.Join("　", new[] { plan.Grade, plan.Subject, plan.LessonType, plan.Duration + " 分钟" }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        if (meta.Length > 0) body.Append(Para(meta, size: 21, center: true, color: "666666"));
        body.Append(Para(""));

        Section(body, "一、教材与学情分析", plan.Analysis);
        SectionList(body, "二、教学目标", plan.Objectives);
        SectionList(body, "三、教学重点", plan.KeyPoints);
        SectionList(body, "四、教学难点", plan.Difficulties);
        if (plan.Materials.Count > 0) SectionList(body, "五、教学准备", plan.Materials);
        if (plan.Knowledge.Count > 0) SectionList(body, "本课知识点", plan.Knowledge);

        body.Append(Para("六、教学过程", bold: true, size: 26));
        body.Append(ProcessTable(plan));
        body.Append(Para(""));

        Section(body, "七、板书设计", plan.Board);
        SectionList(body, "八、作业布置", plan.Homework);
        if (!string.IsNullOrWhiteSpace(plan.Reflection)) Section(body, "九、教学反思", plan.Reflection);

        Write(path, body.ToString());
    }

    // ══════════════════ 结构 ══════════════════

    private static void Section(StringBuilder body, string title, string text)
    {
        body.Append(Para(title, bold: true, size: 26));
        foreach (var line in SplitLines(text)) body.Append(Para(line, indent: 420));
        body.Append(Para(""));
    }

    private static void SectionList(StringBuilder body, string title, List<string> items)
    {
        if (items.Count == 0) return;
        body.Append(Para(title, bold: true, size: 26));
        for (var i = 0; i < items.Count; i++)
            body.Append(Para($"{i + 1}. {Clean(items[i])}", indent: 420));
        body.Append(Para(""));
    }

    private static string ProcessTable(LessonPlan plan)
    {
        const int wPhase = 1100, wMin = 700, wTeacher = 3600, wStudent = 2400, wIntent = 1838;
        var sb = new StringBuilder();
        sb.Append("<w:tbl><w:tblPr><w:tblW w:w=\"").Append(wPhase + wMin + wTeacher + wStudent + wIntent)
          .Append("\" w:type=\"dxa\"/>")
          .Append("<w:tblBorders>")
          .Append(Border("top")).Append(Border("left")).Append(Border("bottom"))
          .Append(Border("right")).Append(Border("insideH")).Append(Border("insideV"))
          .Append("</w:tblBorders></w:tblPr><w:tblGrid>")
          .Append($"<w:gridCol w:w=\"{wPhase}\"/><w:gridCol w:w=\"{wMin}\"/>")
          .Append($"<w:gridCol w:w=\"{wTeacher}\"/><w:gridCol w:w=\"{wStudent}\"/>")
          .Append($"<w:gridCol w:w=\"{wIntent}\"/></w:tblGrid>");

        sb.Append(Row(["环节", "时间", "教师活动", "学生活动", "设计意图"],
            [wPhase, wMin, wTeacher, wStudent, wIntent], header: true));
        foreach (var phase in plan.Process)
        {
            sb.Append(Row(
                [phase.Phase, phase.Minutes, phase.Teacher, phase.Student, phase.Intent],
                [wPhase, wMin, wTeacher, wStudent, wIntent]));
        }
        sb.Append("</w:tbl>");
        return sb.ToString();
    }

    private static string Border(string name) =>
        $"<w:{name} w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"999999\"/>";

    private static string Row(string[] cells, int[] widths, bool header = false)
    {
        var sb = new StringBuilder("<w:tr>");
        for (var i = 0; i < cells.Length; i++)
        {
            sb.Append("<w:tc><w:tcPr><w:tcW w:w=\"").Append(widths[i]).Append("\" w:type=\"dxa\"/>")
              .Append(header ? "<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"EAF1EA\"/>" : "")
              .Append("</w:tcPr>");
            var lines = SplitLines(cells[i]);
            if (lines.Count == 0) lines = [""];
            foreach (var line in lines) sb.Append(Para(line, size: 21, bold: header));
            sb.Append("</w:tc>");
        }
        sb.Append("</w:tr>");
        return sb.ToString();
    }

    // ══════════════════ 段落 ══════════════════

    private static string Para(string text, bool bold = false, int size = 21,
        bool center = false, string color = "", int indent = 0)
    {
        var sb = new StringBuilder("<w:p><w:pPr>");
        if (center) sb.Append("<w:jc w:val=\"center\"/>");
        sb.Append("<w:spacing w:after=\"80\" w:line=\"300\" w:lineRule=\"auto\"/>");
        if (indent > 0) sb.Append($"<w:ind w:firstLine=\"{indent}\"/>");
        sb.Append("</w:pPr>");
        sb.Append(Run(text, bold, size, color));
        sb.Append("</w:p>");
        return sb.ToString();
    }

    private static string Run(string text, bool bold, int size, string color)
    {
        var rpr = new StringBuilder("<w:rPr>");
        rpr.Append("<w:rFonts w:ascii=\"Times New Roman\" w:hAnsi=\"Times New Roman\" w:eastAsia=\"宋体\"/>");
        if (bold) rpr.Append("<w:b/>");
        if (color.Length > 0) rpr.Append($"<w:color w:val=\"{color}\"/>");
        rpr.Append($"<w:sz w:val=\"{size}\"/><w:szCs w:val=\"{size}\"/>");
        rpr.Append("</w:rPr>");

        var sb = new StringBuilder();
        var lines = SplitLines(text);
        for (var i = 0; i < lines.Count; i++)
        {
            sb.Append("<w:r>").Append(rpr)
              .Append("<w:t xml:space=\"preserve\">").Append(Escape(lines[i])).Append("</w:t></w:r>");
            if (i < lines.Count - 1) sb.Append("<w:r>").Append(rpr).Append("<w:br/></w:r>");
        }
        if (sb.Length == 0) sb.Append("<w:r>").Append(rpr).Append("<w:t/></w:r>");
        return sb.ToString();
    }

    /// <summary>公式转纯文本，再按换行拆段（Word 里用 w:br 断行）。</summary>
    private static List<string> SplitLines(string? text)
    {
        var plain = LatexPlain.ToPlain(text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        return plain.Length == 0 ? [] : [.. plain.Split('\n')];
    }

    private static string Clean(string? text) => LatexPlain.ToPlain(text ?? "").Replace("\r", "").Replace("\n", " ");

    private static string Escape(string text) => text
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("\"", "&quot;");

    // ══════════════════ 打包 ══════════════════

    private static void Write(string path, string body)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(path)) File.Delete(path);

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Put(zip, "[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
            </Types>
            """);
        Put(zip, "_rels/.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
            </Relationships>
            """);
        Put(zip, "word/document.xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" +
            body +
            "<w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/>" +
            "<w:pgMar w:top=\"1134\" w:right=\"1134\" w:bottom=\"1134\" w:left=\"1134\"" +
            " w:header=\"851\" w:footer=\"992\" w:gutter=\"0\"/></w:sectPr>" +
            "</w:body></w:document>");
    }

    private static void Put(ZipArchive zip, string name, string xml)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = new UTF8Encoding(false).GetBytes(xml);
        stream.Write(bytes, 0, bytes.Length);
    }
}
