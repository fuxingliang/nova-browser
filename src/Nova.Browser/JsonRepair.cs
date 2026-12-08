using System.Text;
using System.Text.Json;

namespace Nova.Browser;

/// <summary>
/// 修补大模型返回的 JSON：模型写 LaTeX 时经常只写一个反斜杠（\(、\frac），
/// 而 JSON 会把 \f 当成换页符、\t 当成制表符，轻则公式被吃掉，重则整份解析失败。
/// 这里逐字符扫描字符串内部，把"看起来是 LaTeX 命令"的单反斜杠补成双反斜杠，
/// 并把字符串里的裸换行/制表符转义。只动字符串内部，不碰结构。
/// </summary>
public static class JsonRepair
{
    public static string Repair(string text)
    {
        var sb = new StringBuilder(text.Length + 256);
        var inString = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (!inString)
            {
                if (ch == '"') inString = true;
                sb.Append(ch);
                continue;
            }

            if (ch == '\\')
            {
                if (i + 1 >= text.Length)
                {
                    sb.Append("\\\\");
                    continue;
                }
                var next = text[i + 1];
                if (next == '"' || next == '\\' || next == '/')
                {
                    sb.Append(ch).Append(next);
                    i++;
                    continue;
                }
                if (next is 'b' or 'f' or 'n' or 'r' or 't')
                {
                    if (LooksLikeLatex(next, text, i + 2))
                        sb.Append("\\\\").Append(next);
                    else
                        sb.Append(ch).Append(next);
                    i++;
                    continue;
                }
                if (next == 'u')
                {
                    if (IsHex4(text, i + 2))
                        sb.Append(ch).Append(next);
                    else
                        sb.Append("\\\\").Append(next);
                    i++;
                    continue;
                }
                // JSON 里非法的转义（\(、\)、\[、\, …）一律按 LaTeX 处理
                sb.Append("\\\\").Append(next);
                i++;
                continue;
            }

            if (ch == '"')
            {
                inString = false;
                sb.Append(ch);
                continue;
            }
            if (ch == '\n') { sb.Append("\\n"); continue; }
            if (ch == '\r') { sb.Append("\\r"); continue; }
            if (ch == '\t') { sb.Append("\\t"); continue; }
            if (ch < ' ') { sb.Append(' '); continue; }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// 输出被截断时尽量救回完整部分：从最后一个结构闭合处往前找，补齐未闭合的 } / ]，
    /// 能反序列化就返回。目的：内容多的课不该因为最后几个字被截掉就整段丢掉、
    /// 再"压缩重写"——那才是导入原稿后内容缺失的主因。
    /// </summary>
    public static T? Salvage<T>(string text, JsonSerializerOptions opts) where T : class
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var cuts = SafeCuts(text);
        var tries = 0;
        for (var i = cuts.Count - 1; i >= 0 && tries < 6; i--)
        {
            var candidate = text[..(cuts[i] + 1)];
            var closed = CloseBrackets(candidate);
            if (closed.Length == candidate.Length) continue;   // 这段本身就配平，不是截断点
            tries++;
            try
            {
                var value = JsonSerializer.Deserialize<T>(Repair(closed), opts);
                if (value is not null) return value;
            }
            catch { /* 这一段救不回来，再往前找一个闭合点 */ }
        }
        return null;
    }

    /// <summary>字符串外的 } / ] 位置，可以安全地在这里截断并补齐括号。</summary>
    private static List<int> SafeCuts(string text)
    {
        var cuts = new List<int>();
        var inString = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (ch == '\\') i++;
                else if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') { inString = true; continue; }
            if (ch == '}' || ch == ']') cuts.Add(i);
        }
        return cuts;
    }

    private static string CloseBrackets(string text)
    {
        var stack = new Stack<char>();
        var inString = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (ch == '\\') i++;
                else if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') { inString = true; continue; }
            if (ch == '{' || ch == '[') stack.Push(ch);
            else if ((ch == '}' || ch == ']') && stack.Count > 0) stack.Pop();
        }
        if (stack.Count == 0) return text;
        var sb = new StringBuilder(text);
        while (stack.Count > 0)
        {
            var open = stack.Pop();
            sb.Append(open == '{' ? '}' : ']');
        }
        return sb.ToString();
    }

    /// <summary>花括号/方括号是否配平（忽略字符串内部），用来判断输出是不是被截断了。</summary>
    public static bool IsBalanced(string json)
    {
        var depth = 0;
        var inString = false;
        for (var i = 0; i < json.Length; i++)
        {
            var ch = json[i];
            if (inString)
            {
                if (ch == '\\') { i++; continue; }
                if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') { inString = true; continue; }
            if (ch == '{' || ch == '[') depth++;
            else if (ch == '}' || ch == ']') depth--;
        }
        return depth == 0 && !inString;
    }

    // \b \f \n \r \t 在 JSON 里是合法转义，但如果后面紧跟的是 LaTeX 命令的剩余部分，就要还原成反斜杠
    private static bool LooksLikeLatex(char first, string text, int start)
    {
        var rest = text.AsSpan(start);
        return first switch
        {
            'b' => StartsWithAny(rest, "egin", "ar", "eta", "ot", "ig", "mod", "mu", "ecause", "inom", "oxed", "lackslash"),
            'f' => StartsWithAny(rest, "rac", "orall", "lat"),
            'n' => StartsWithAny(rest, "eq", "leq", "geq", "abla", "otin", "ot", "parallel", "mid", "ewline"),
            'r' => StartsWithAny(rest, "ight", "angle", "ho", "m", "Vert", "ceil", "floor"),
            't' => StartsWithAny(rest, "riangle", "imes", "ext", "herefore", "heta", "frac", "binom", "an", "o"),
            _ => false,
        };
    }

    private static bool StartsWithAny(ReadOnlySpan<char> rest, params string[] prefix)
    {
        foreach (var p in prefix)
            if (rest.StartsWith(p, StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool IsHex4(string text, int start)
    {
        if (start + 4 > text.Length) return false;
        for (var i = start; i < start + 4; i++)
        {
            var c = text[i];
            var hex = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!hex) return false;
        }
        return true;
    }
}
