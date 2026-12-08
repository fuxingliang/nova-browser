using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 板书题目识图：把老师粘贴的题目截图交给视觉模型，转成带 LaTeX 的纯文本题目。
/// <para>
/// 只做「抄题」，不判分、不解析；多道题之间用空行分开，正好对上板书「一道题一段」的规则。
/// 端点优先用阅卷模型（都是识图能力强的），没配就用 Nova 默认模型并自动探测。
/// </para>
/// </summary>
internal static class BoardQuestionAi
{
    private const string Prompt = """
        你是老师的板书题目录入助手。图片里是一道或几道题目，可能带手写解答、答案或批注。

        请把题目完整抄成纯文本，要求：
        - 数学式子用 LaTeX，行内公式用 \( \) 包起来，例如 \( \frac{2}{a+1}+\frac{1}{b}=1 \)；
        - 保留原来的题号 (1)(2)、括号、单位、分数、根号、角符号（如 ∠AOB = 90°）；
        - 图里的"如图""如图所示"要保留，几何条件（垂直、平分、平行）照抄；
        - 有多道题时，每道题之间空一行；
        - 手写解答和答案不用抄，除非题目本身就是"求答案"的填空；
        - 只输出题目文字本身：不要解释、不要 Markdown 代码块、不要"以下是识别结果"这类话。
        """;

    /// <summary>识别一张题目图；成功返回题目文字，失败返回 null + 原因。</summary>
    public static async Task<(string? Text, string Error)> RecognizeAsync(string dataUrl, CancellationToken ct = default)
    {
        var (mime, base64) = ParseDataUrl(dataUrl);
        if (base64.Length == 0) return (null, "图片读取失败，请重新截图再试");

        var endpoint = AppSettings.LlmEndpoints.FirstOrDefault(x => x.Id == AppSettings.LlmMarkingEndpointId);
        var model = (endpoint?.Model ?? "").Trim();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(120));   // 识图 + 推理，给足两分钟
        try
        {
            var (text, error) = await LlmClient.ChatWithImageAsync(
                Prompt, mime, base64, model, cts.Token, endpoint);
            var clean = Clean(text);
            if (clean.Length == 0)
                return (null, error.Length > 0 ? error : "模型没有读出题目，换一张更清晰的图片试试");
            return (clean, "");
        }
        catch (OperationCanceledException)
        {
            return (null, "识别超时（120 秒），可以换一张更小的图片重试");
        }
        catch (Exception ex)
        {
            return (null, ex.GetBaseException().Message);
        }
    }

    private static (string Mime, string Base64) ParseDataUrl(string dataUrl)
    {
        var s = (dataUrl ?? "").Trim();
        if (!s.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return ("image/jpeg", "");
        var comma = s.IndexOf(',');
        if (comma <= 0 || comma + 1 >= s.Length) return ("image/jpeg", "");
        var head = s[5..comma];                                  // image/jpeg;base64
        var semi = head.IndexOf(';');
        var mime = semi > 0 ? head[..semi] : head;
        return (mime.Length > 0 ? mime : "image/jpeg", s[(comma + 1)..]);
    }

    /// <summary>去掉模型常包的一层 ``` / 前缀说明，顺手把 $$ 换成 \[ \]。</summary>
    private static string Clean(string? text)
    {
        var s = (text ?? "").Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNl = s.IndexOf('\n');
            if (firstNl > 0) s = s[(firstNl + 1)..];
            var fence = s.LastIndexOf("```", StringComparison.Ordinal);
            if (fence >= 0) s = s[..fence];
        }
        s = s.Replace("\r\n", "\n").Replace("$$", "$").Trim();
        // 「以下是识别结果：」这类寒暄删掉，正文只留题目
        foreach (var junk in new[] { "以下是识别结果：", "识别结果：", "题目如下：", "题目文字：" })
            if (s.StartsWith(junk, StringComparison.Ordinal)) s = s[junk.Length..].TrimStart();
        return s.Trim();
    }
}
