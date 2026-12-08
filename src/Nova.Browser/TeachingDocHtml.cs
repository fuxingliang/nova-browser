using System.Net;
using System.Text;

namespace Nova.Browser;

/// <summary>教案数据契约：文本模型产出，编译成可打印的单文件 HTML。</summary>
public sealed class LessonPlan
{
    public string Title { get; set; } = "";
    public string Grade { get; set; } = "";
    public string Subject { get; set; } = "";
    public string LessonType { get; set; } = "新授课";
    public int Duration { get; set; } = 45;
    public string Analysis { get; set; } = "";
    /// <summary>本课知识点清单（名称 + 定义 / 判定 / 关键步骤）：教案与课件都必须逐条落实。</summary>
    public List<string> Knowledge { get; set; } = [];
    public List<string> Objectives { get; set; } = [];
    public List<string> KeyPoints { get; set; } = [];
    public List<string> Difficulties { get; set; } = [];
    public List<string> Materials { get; set; } = [];
    public List<PlanPhase> Process { get; set; } = [];
    public string Board { get; set; } = "";
    public List<string> Homework { get; set; } = [];
    public string Reflection { get; set; } = "";
}

public sealed class PlanPhase
{
    public string Phase { get; set; } = "";
    public string Minutes { get; set; } = "";
    public string Teacher { get; set; } = "";
    public string Student { get; set; } = "";
    public string Intent { get; set; } = "";
}

/// <summary>练习单数据契约：按基础 / 提高 / 拓展三层组织。</summary>
public sealed class Worksheet
{
    public string Title { get; set; } = "";
    public string Grade { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Topic { get; set; } = "";
    public string Instructions { get; set; } = "先独立完成，再同桌互查；不会的题先看提示。";
    public List<WorksheetQuestion> Basic { get; set; } = [];
    public List<WorksheetQuestion> Improve { get; set; } = [];
    public List<WorksheetQuestion> Challenge { get; set; } = [];
    public bool WithAnswers { get; set; } = true;
    public bool WithAnalysis { get; set; }
}

public sealed class WorksheetQuestion
{
    public string Q { get; set; } = "";
    public string Answer { get; set; } = "";
    public string Analysis { get; set; } = "";
    public string Tip { get; set; } = "";
}

/// <summary>从模型输出里截取 JSON（容忍 ``` 围栏与前后解释文字）。</summary>
internal static class LlmJson
{
    public static string? Extract(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        if (t.StartsWith("```", StringComparison.Ordinal))
        {
            var firstLine = t.IndexOf('\n');
            if (firstLine >= 0) t = t[(firstLine + 1)..];
            var endFence = t.LastIndexOf("```", StringComparison.Ordinal);
            if (endFence >= 0) t = t[..endFence];
            t = t.Trim();
        }
        var start = t.IndexOf('{');
        var end = t.LastIndexOf('}');
        return start >= 0 && end > start ? t[start..(end + 1)] : null;
    }
}

/// <summary>教案与练习单的打印版 HTML 编译器（A4、白底、可直接 Ctrl+P 或另存 PDF）。</summary>
public static class TeachingDocHtml
{
    public static string BuildLessonPlan(LessonPlan plan, IReadOnlyList<WebResearch.ResearchSource>? sources = null)
    {
        var sb = new StringBuilder();
        sb.Append(Header($"{plan.Grade} · {plan.Subject} · {plan.LessonType} · {plan.Duration} 分钟",
            plan.Title, "教案"));

        if (plan.Analysis.Length > 0)
            sb.Append(Section("教材与学情分析", $"<p>{Text(plan.Analysis)}</p>"));
        if (plan.Objectives.Count > 0)
            sb.Append(Section("教学目标", List(plan.Objectives)));
        if (plan.KeyPoints.Count > 0)
            sb.Append(Section("教学重点", List(plan.KeyPoints)));
        if (plan.Difficulties.Count > 0)
            sb.Append(Section("教学难点", List(plan.Difficulties)));
        if (plan.Materials.Count > 0)
            sb.Append(Section("教学准备", List(plan.Materials)));
        if (plan.Knowledge.Count > 0)
            sb.Append(Section("本课知识点", List(plan.Knowledge)));

        if (plan.Process.Count > 0)
        {
            var rows = new StringBuilder();
            foreach (var phase in plan.Process)
            {
                rows.Append("<tr>")
                    .Append($"<td class=\"c\">{Text(phase.Phase)}</td>")
                    .Append($"<td class=\"c\">{Text(phase.Minutes)}</td>")
                    .Append($"<td>{Text(phase.Teacher)}</td>")
                    .Append($"<td>{Text(phase.Student)}</td>")
                    .Append($"<td>{Text(phase.Intent)}</td>")
                    .Append("</tr>");
            }
            sb.Append(Section("教学过程",
                "<table><thead><tr><th>环节</th><th>时间</th><th>教师活动</th><th>学生活动</th><th>设计意图</th></tr></thead>" +
                $"<tbody>{rows}</tbody></table>"));
        }

        if (plan.Board.Length > 0)
            sb.Append(Section("板书设计", $"<pre class=\"board\">{Text(plan.Board)}</pre>"));
        if (plan.Homework.Count > 0)
            sb.Append(Section("作业布置", List(plan.Homework)));
        if (sources is { Count: > 0 })
            sb.Append(Section("备课参考资料", ReferenceList(sources)));
        if (plan.Reflection.Length > 0)
            sb.Append(Section("教学反思", $"<p class=\"muted\">{Text(plan.Reflection)}</p>"));

        return Footer(sb.ToString(), plan.Title, "教案", plan.Subject);
    }

    public static string BuildWorksheet(Worksheet sheet)
    {
        var sb = new StringBuilder();
        sb.Append(Header($"{sheet.Grade} · {sheet.Subject}" +
                         (sheet.Topic.Length > 0 ? $" · {sheet.Topic}" : ""),
            sheet.Title, "练习单"));

        sb.Append("<div class=\"fill\">班级：____________　姓名：____________　得分：__________</div>");
        if (sheet.Instructions.Length > 0)
            sb.Append($"<div class=\"instructions\">{Text(sheet.Instructions)}</div>");

        var number = 1;
        sb.Append(QuestionSection("一、基础题", sheet.Basic, ref number));
        sb.Append(QuestionSection("二、提高题", sheet.Improve, ref number));
        sb.Append(QuestionSection("三、拓展题", sheet.Challenge, ref number));

        if (sheet.WithAnswers)
            sb.Append(AnswerSection(sheet));

        return Footer(sb.ToString(), sheet.Title, "练习单", sheet.Subject);
    }

    private static string QuestionSection(string heading, List<WorksheetQuestion> questions, ref int number)
    {
        if (questions.Count == 0) return "";
        var sb = new StringBuilder();
        sb.Append($"<h2><i></i>{heading}</h2><ol class=\"questions\" start=\"{number}\">");
        foreach (var q in questions)
        {
            sb.Append($"<li><div class=\"q\">{Text(q.Q)}</div>");
            if (q.Tip.Length > 0) sb.Append($"<div class=\"tip\">提示：{Text(q.Tip)}</div>");
            sb.Append("<div class=\"space\"></div></li>");
            number++;
        }
        sb.Append("</ol>");
        return sb.ToString();
    }

    private static string AnswerSection(Worksheet sheet)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"answers\"><h2><i></i>参考答案</h2>");
        AppendAnswers(sb, "基础题", sheet.Basic);
        AppendAnswers(sb, "提高题", sheet.Improve);
        AppendAnswers(sb, "拓展题", sheet.Challenge);
        sb.Append("</div>");
        return sb.ToString();
    }

    private static void AppendAnswers(StringBuilder sb, string heading, List<WorksheetQuestion> questions)
    {
        if (questions.Count == 0) return;
        sb.Append($"<h3>{heading}</h3><ol>");
        foreach (var q in questions)
        {
            sb.Append($"<li><b>{Text(q.Answer)}</b>");
            if (q.Analysis.Length > 0)
                sb.Append($"<div class=\"analysis\">{Text(q.Analysis)}</div>");
            sb.Append("</li>");
        }
        sb.Append("</ol>");
    }

    /// <summary>
    /// 把导入的 Word / PDF 内容套进同一套 A4 打印样式（白底、可直接打印或另存 PDF）。
    /// <paramref name="fillLine"/> 给练习单加「班级 / 姓名 / 得分」栏。
    /// </summary>
    public static string BuildImported(string title, string meta, string kind, string bodyHtml,
        bool fillLine = false, string extraCss = "")
    {
        var fill = fillLine
            ? "<div class=\"fill\">班级：____________　姓名：____________　得分：__________</div>"
            : "";
        return Footer(Header(meta, title, kind, extraCss) + fill + bodyHtml, title, kind);
    }

    private static string Header(string meta, string title, string kind, string extraCss = "") => $$"""
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{{E(title)}} · {{kind}}</title>
        <style>
          :root{--ink:#1b2433;--muted:#6b7a90;--line:#d9e2ef;--blue:#1d4ed8;--soft:#f5f8fc}
          *{box-sizing:border-box}
          body{margin:0;background:#eef2f8;color:var(--ink);
               font-family:"Microsoft YaHei UI","Microsoft YaHei",system-ui,sans-serif;font-size:15px;line-height:1.7}
          .page{max-width:860px;margin:24px auto;background:#fff;padding:44px 46px 56px;
                box-shadow:0 8px 30px rgba(16,32,64,.12);border-radius:10px}
          .print{position:fixed;right:22px;top:18px;background:var(--blue);color:#fff;border:0;
                 border-radius:9px;padding:10px 18px;font-size:14px;font-family:inherit;cursor:pointer}
          h1{font-size:28px;margin:8px 0 6px;letter-spacing:.5px}
          .meta{color:var(--muted);font-size:13.5px}
          .brand{margin-top:6px;color:var(--blue);font-size:12px;font-weight:700;letter-spacing:2px}
          hr{border:0;border-top:1px solid var(--line);margin:22px 0}
          h2{font-size:17px;margin:26px 0 10px;display:flex;align-items:center;gap:9px}
          h2 i{width:4px;height:18px;background:var(--blue);border-radius:2px;display:inline-block}
          h3{font-size:14.5px;margin:18px 0 6px;color:var(--blue)}
          p{margin:6px 0}
          ul,ol{margin:6px 0;padding-left:1.6em}
          li{margin:5px 0}
          table{width:100%;border-collapse:collapse;font-size:13.5px}
          th,td{border:1px solid var(--line);padding:8px 10px;vertical-align:top;text-align:left}
          th{background:var(--soft);font-weight:700}
          td.c{white-space:nowrap;text-align:center}
          pre.board{background:var(--soft);border:1px dashed var(--line);border-radius:8px;
                    padding:14px 16px;white-space:pre-wrap;font-family:inherit;font-size:14px}
          .muted{color:var(--muted)}
          .fill{margin:18px 0 6px;color:var(--muted);font-size:14px}
          .instructions{background:#f5f8fc;border:1px solid var(--line);border-radius:8px;
                        padding:10px 14px;color:#44536b;font-size:13.5px;margin:10px 0 4px}
          .questions li{margin:12px 0 0;padding-bottom:6px}
          .q{white-space:pre-wrap}
          .tip{color:#8a6d1f;font-size:12.5px;margin-top:4px}
          .space{height:54px;border-bottom:1px dashed #e3eaf4;margin-top:6px}
          .answers{page-break-before:always;border-top:2px solid var(--line);margin-top:34px;padding-top:8px}
          .analysis{color:var(--muted);font-size:13px;margin-top:2px}
          @media print{
            body{background:#fff}
            .page{box-shadow:none;margin:0;max-width:none;padding:0 6mm;border-radius:0}
            .print{display:none}
            @page{size:A4;margin:16mm 14mm}
            h2,h3{page-break-after:avoid}
            li{page-break-inside:avoid}
          }
          {{extraCss}}
        </style>
        </head>
        <body>
        <button class="print" onclick="window.print()">打印 / 存 PDF</button>
        <div class="page">
          <div class="brand">NOVA · {{kind}}</div>
          <h1>{{E(title)}}</h1>
          <div class="meta">{{E(meta)}}</div>
          <hr>
        """;

    /// <summary>收尾：页脚 + 本地 MathJax（数学类学科才内嵌，避免语文英语白背 2MB）。</summary>
    private static string Footer(string body, string title, string kind, string subject = "")
    {
        var tail = "<hr><div class=\"meta\">Nova 教学平台 · " + E(kind) + " · "
                   + DateTime.Now.ToString("yyyy-MM-dd") + "</div></div>";
        var mathJax = SubjectNeedsMath(subject) ? WholeLessonHtml.MathJaxJs.Value : "";
        if (mathJax.Length == 0) return body + tail + "</body></html>";
        // 行内 \( ... \) 与 $...$，独立公式 \[ ... \] 与 $$...$$；pre/code 里也要排版，所以不跳过
        const string config =
            "<script>window.MathJax={tex:{inlineMath:[['\\\\(','\\\\)'],['$','$']]," +
            "displayMath:[['\\\\[','\\\\]'],['$$','$$']],processEscapes:true}," +
            "svg:{fontCache:'global'},options:{enableMenu:false," +
            "skipHtmlTags:['script','noscript','style','textarea']}};</script>";
        return body + tail + config + "<script>" + mathJax + "</script></body></html>";
    }

    /// <summary>数学 / 物理 / 化学才需要公式渲染。</summary>
    private static bool SubjectNeedsMath(string subject)
        => subject.Contains("数学") || subject.Contains("物理") || subject.Contains("化学");

    private static string Section(string heading, string html) =>
        $"<h2><i></i>{E(heading)}</h2>{html}";

    /// <summary>教案末尾列出联网检索到的出处，方便老师核对（正文知识点仍以教材为准）。</summary>
    private static string ReferenceList(IReadOnlyList<WebResearch.ResearchSource> sources)
    {
        var sb = new StringBuilder();
        sb.Append("<p class=\"muted\">生成时参考了以下网络资料，只借鉴教学结构、题型与易错点，" +
                  "知识点与难度以教材和老师要求为准。</p><ol>");
        foreach (var s in sources)
        {
            sb.Append($"<li><a href=\"{E(s.Url)}\" target=\"_blank\" rel=\"noreferrer\">{E(s.Title)}</a>");
            var meta = string.Join(" · ", new[] { s.Site, s.Date }.Where(x => x.Length > 0));
            if (meta.Length > 0) sb.Append($" <span class=\"muted\">{E(meta)}</span>");
            sb.Append("</li>");
        }
        sb.Append("</ol>");
        return sb.ToString();
    }

    private static string List(IEnumerable<string> items) =>
        "<ul>" + string.Join("", items.Select(i => $"<li>{Text(i)}</li>")) + "</ul>";

    private static string Text(string text) =>
        WebUtility.HtmlEncode(text).Replace("\r\n", "\n").Replace("\n", "<br>");

    private static string E(string text) => WebUtility.HtmlEncode(text);
}
