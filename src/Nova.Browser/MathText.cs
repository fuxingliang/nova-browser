using System.Text;

namespace Nova.Browser;

/// <summary>
/// 自然数学写法 → 课件要的行内公式。
/// 老师直接写「√232 + 23/43 - 3^4」，生成前换成 <c>\(\sqrt{232}+\frac{23}{43}-3^{4}\)</c>，
/// 输入框里永远是看得懂的写法，排版交给课件。
/// 已经写成 <c>\( … \)</c> / <c>$ … $</c> 的片段原样保留，不会二次转换。
/// </summary>
public static class MathText
{
    /// <summary>能把左右两段公式连成一个公式的“连接符”（运算符、空格、逗号顿号）。</summary>
    private const string Connectors = "+-−*×·÷=≈≠≤≥<>，、；;：:() \u3000";

    public static string ToTex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(ConvertLine(lines[i]));
        }
        return sb.ToString();
    }

    // ══════════════════ 一行：找可转换的片段，其余原样 ══════════════════

    private static string ConvertLine(string line)
    {
        var parts = Merge(Scan(line, 0, line.Length));
        var sb = new StringBuilder();
        foreach (var (text, isMath) in parts)
            sb.Append(isMath ? "\\(" + text + "\\)" : text);
        return sb.ToString();
    }

    private static List<(string Text, bool Math)> Scan(string s, int from, int to)
    {
        var parts = new List<(string Text, bool Math)>();
        var plain = new StringBuilder();
        var i = from;
        while (i < to)
        {
            // 已经是 \( … \) / $ … $ 的片段：原样搬过去
            if (s[i] == '\\' && i + 1 < to && s[i + 1] == '(')
            {
                var end = s.IndexOf("\\)", i + 2, StringComparison.Ordinal);
                if (end > 0 && end + 2 <= to)
                {
                    Flush(parts, plain);
                    parts.Add((s[i..(end + 2)], false));
                    i = end + 2;
                    continue;
                }
            }
            if (s[i] == '$')
            {
                var end = s.IndexOf('$', i + 1);
                if (end > 0 && end + 1 <= to)
                {
                    Flush(parts, plain);
                    parts.Add((s[i..(end + 1)], false));
                    i = end + 1;
                    continue;
                }
            }

            var (tex, next, converted) = ParseTerm(s, i, to);
            if (converted && next > i)
            {
                Flush(parts, plain);
                parts.Add((tex, true));
                i = next;
                continue;
            }
            plain.Append(s[i]);
            i++;
        }
        Flush(parts, plain);
        return parts;
    }

    private static void Flush(List<(string Text, bool Math)> parts, StringBuilder plain)
    {
        if (plain.Length == 0) return;
        parts.Add((plain.ToString(), false));
        plain.Clear();
    }

    // ══════════════════ 一小节：原子 + 上标 / 下标 / 分数线 ══════════════════

    private static (string Tex, int Next, bool Converted) ParseTerm(string s, int i, int to)
    {
        var (tex, next, converted, grouped) = ParseBase(s, i, to);
        if (tex.Length == 0) return ("", i, false);

        while (next < to)
        {
            var op = s[next];
            if (op is not ('^' or '_' or '/')) break;
            var (arg, argNext, _, _) = ParseBase(s, next + 1, to);
            if (arg.Length == 0) break;
            if (op == '/')
            {
                // 分数线：分子分母本来就分组，括号可以去掉
                tex = $"\\frac{{{tex}}}{{{arg}}}";
                grouped = false;
            }
            else
            {
                // 上标 / 下标：括号要保留，(-2)^2 不能写成 -2^2
                if (grouped)
                {
                    tex = "(" + tex + ")";
                    grouped = false;
                }
                tex = op == '^' ? $"{tex}^{{{arg}}}" : $"{tex}_{{{arg}}}";
            }
            next = argNext;
            converted = true;
        }
        return (grouped && converted ? "(" + tex + ")" : tex, next, converted);
    }

    private static (string Tex, int Next, bool Converted, bool Grouped) ParseBase(string s, int i, int to)
    {
        if (i >= to) return ("", i, false, false);
        var c = s[i];

        // √3、√(x+1)、√23/2 → 根号只包住紧跟的那一个原子
        if (c == '√')
        {
            var (inner, next, _, _) = ParseBase(s, i + 1, to);
            if (inner.Length == 0) return ("\\surd", i + 1, true, false);
            return ($"\\sqrt{{{inner}}}", next, true, false);
        }

        // (a+b)/2、(-2)^2：括号里的内容先转换，括号本身交给调用方决定要不要留
        if (c == '(')
        {
            var close = MatchParen(s, i, to);
            if (close < 0) return ("", i, false, false);
            var inner = Scan(s, i + 1, close);
            var converted = inner.Any(p => p.Math);
            var tex = string.Concat(inner.Select(p => p.Text));
            return (tex.Length == 0 ? "" : tex, close + 1, converted, true);
        }

        if (char.IsDigit(c))
        {
            var j = i;
            while (j < to && (char.IsDigit(s[j]) || s[j] == '.')) j++;
            return (s[i..j], j, false, false);
        }

        if (IsMathLetter(c)) return (c.ToString(), i + 1, false, false);

        return ("", i, false, false);
    }

    private static int MatchParen(string s, int i, int to)
    {
        var depth = 0;
        for (var j = i; j < to; j++)
        {
            if (s[j] == '(') depth++;
            else if (s[j] == ')')
            {
                depth--;
                if (depth == 0) return j;
            }
        }
        return -1;
    }

    private static bool IsMathLetter(char c)
        => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    // ══════════════════ 相邻公式合并：√2 + 3/4 → 一个公式 ══════════════════

    private static List<(string Text, bool Math)> Merge(List<(string Text, bool Math)> parts)
    {
        var result = new List<(string Text, bool Math)>();
        foreach (var part in parts)
        {
            if (!part.Math)
            {
                if (result.Count > 0 && !result[^1].Math)
                {
                    result[^1] = (result[^1].Text + part.Text, false);
                    continue;
                }
                result.Add(part);
                continue;
            }

            // 前一段是连接符（+ - = ，空格…），再前一段是公式：并成一个公式
            if (result.Count >= 2 && !result[^1].Math && result[^2].Math
                && result[^1].Text.Length > 0
                && result[^1].Text.All(ch => Connectors.Contains(ch)))
            {
                var connector = result[^1].Text.Replace(" ", "").Replace("\u3000", "");
                var previous = result[^2].Text;
                result.RemoveRange(result.Count - 2, 2);
                result.Add((previous + connector + part.Text, true));
                continue;
            }
            result.Add(part);
        }
        return result;
    }
}
