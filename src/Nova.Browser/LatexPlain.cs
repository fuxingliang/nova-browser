using System;
using System.Text;

namespace Nova.Browser;

/// <summary>
/// LaTeX 题目文本 → 方便阅读的纯文本（云端习题列表 / 放大查看用）：
/// <c>\frac{2}{a+1}</c> → <c>2/(a+1)</c>，<c>\sqrt{x}</c> → <c>√(x)</c>，<c>x^{2}</c> → <c>x²</c>，<c>\le</c> → <c>≤</c>。
/// 只用于展示，不改原题：板书里仍按 LaTeX 交给 MathJax 排版。
/// </summary>
internal static class LatexPlain
{
    public static string ToPlain(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var s = text.Replace("\r\n", "\n");
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            if (s[i] == '\\' && i + 1 < s.Length && s[i + 1] == '[')
            {
                var end = s.IndexOf("\\]", i + 2, StringComparison.Ordinal);
                if (end < 0) { sb.Append(s[i..]); break; }
                sb.Append(Render(s[(i + 2)..end]));
                i = end + 2;
                continue;
            }
            if (s[i] == '\\' && i + 1 < s.Length && s[i + 1] == '(')
            {
                var end = s.IndexOf("\\)", i + 2, StringComparison.Ordinal);
                if (end < 0) { sb.Append(s[i..]); break; }
                sb.Append(Render(s[(i + 2)..end]));
                i = end + 2;
                continue;
            }
            if (s[i] == '$')
            {
                var end = s.IndexOf('$', i + 1);
                if (end < 0) { sb.Append(s[i..]); break; }
                sb.Append(Render(s[(i + 1)..end]));
                i = end + 1;
                continue;
            }
            sb.Append(s[i]);
            i++;
        }
        return sb.ToString().Trim();
    }

    // ══════════════════ TeX 子集 → 纯文本 ══════════════════

    private static string Render(string tex)
    {
        var sb = new StringBuilder(tex.Length);
        var i = 0;
        while (i < tex.Length)
        {
            var c = tex[i];
            if (c == '{')
            {
                sb.Append(Render(ReadGroup(tex, ref i)));
                continue;
            }
            if (c == '}') { i++; continue; }
            if (c == '\\')
            {
                RenderCommand(sb, tex, ref i);
                continue;
            }
            if (c == '^')
            {
                i++;
                sb.Append(Sup(Render(ReadArg(tex, ref i))));
                continue;
            }
            if (c == '_')
            {
                i++;
                sb.Append(Sub(Render(ReadArg(tex, ref i))));
                continue;
            }
            if (c is '&' or '~')
            {
                sb.Append(' ');
                i++;
                continue;
            }
            // 数学里的连字符显示成减号，和数字一样高，读起来不会像「a-2」连在一起
            sb.Append(c == '-' ? '\u2212' : c);
            i++;
        }
        return sb.ToString();
    }

    private static void RenderCommand(StringBuilder sb, string tex, ref int i)
    {
        var j = i + 1;
        if (j >= tex.Length) { i = j; return; }
        if (!char.IsLetter(tex[j]))
        {
            var sym = tex[j];
            if (sym is ',' or ';' or ':' or '!' or ' ' or '\\') sb.Append(' ');
            else sb.Append(sym);
            i = j + 1;
            return;
        }
        var start = j;
        while (j < tex.Length && char.IsLetter(tex[j])) j++;
        var name = tex[start..j];
        i = j;
        switch (name)
        {
            case "frac" or "dfrac" or "tfrac":
            {
                var a = Render(ReadArg(tex, ref i));
                var b = Render(ReadArg(tex, ref i));
                sb.Append(Paren(a)).Append('/').Append(Paren(b));
                return;
            }
            case "sqrt":
            {
                if (i < tex.Length && tex[i] == '[')
                {
                    var close = tex.IndexOf(']', i);
                    if (close > 0) i = close + 1;   // 根指数略过：√(x) 已经够读
                }
                sb.Append('√').Append(Paren(Render(ReadArg(tex, ref i))));
                return;
            }
            case "text" or "mathrm" or "mathit" or "mathbf" or "textbf" or "operatorname":
                sb.Append(ReadArg(tex, ref i));
                return;
        }
        if (MathPreview.Symbols.TryGetValue(name, out var ch)) { sb.Append(ch); return; }
        // 认不出的命令保留原文，老师一眼能看出哪里没转好
        sb.Append('\\').Append(name);
    }

    /// <summary>读一个参数：<c>{…}</c> 分组、<c>\cmd</c> 或单个字符。</summary>
    private static string ReadArg(string s, ref int i)
    {
        while (i < s.Length && (s[i] == ' ' || s[i] == '\t')) i++;
        if (i >= s.Length) return "";
        if (s[i] == '{') return ReadGroup(s, ref i);
        if (s[i] == '\\')
        {
            var start = i;
            i++;
            while (i < s.Length && char.IsLetter(s[i])) i++;
            if (i == start + 1) i++;
            return s[start..Math.Min(i, s.Length)];
        }
        var ch = s[i];
        i++;
        return ch.ToString();
    }

    private static string ReadGroup(string s, ref int i)
    {
        if (i >= s.Length || s[i] != '{') return "";
        var depth = 0;
        var start = i + 1;
        for (; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    var inner = s[start..i];
                    i++;
                    return inner;
                }
            }
        }
        return s[start..];
    }

    /// <summary>分母 / 根号里带运算符时加括号：<c>a+1</c> → <c>(a+1)</c>，<c>2</c> 原样。</summary>
    private static string Paren(string s) => s.IndexOfAny(['+', '\u2212', '-', '=']) >= 0 ? "(" + s + ")" : s;

    private static string Sup(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            if (SupMap.TryGetValue(c, out var m)) sb.Append(m);
            else return "^(" + s + ")";
        }
        return sb.ToString();
    }

    private static string Sub(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s)
        {
            if (SubMap.TryGetValue(c, out var m)) sb.Append(m);
            else return "_(" + s + ")";
        }
        return sb.ToString();
    }

    private static readonly System.Collections.Generic.Dictionary<char, char> SupMap = new()
    {
        ['0'] = '⁰', ['1'] = '¹', ['2'] = '²', ['3'] = '³', ['4'] = '⁴',
        ['5'] = '⁵', ['6'] = '⁶', ['7'] = '⁷', ['8'] = '⁸', ['9'] = '⁹',
        ['+'] = '⁺', ['-'] = '⁻', ['n'] = 'ⁿ', ['i'] = 'ⁱ',
    };

    private static readonly System.Collections.Generic.Dictionary<char, char> SubMap = new()
    {
        ['0'] = '₀', ['1'] = '₁', ['2'] = '₂', ['3'] = '₃', ['4'] = '₄',
        ['5'] = '₅', ['6'] = '₆', ['7'] = '₇', ['8'] = '₈', ['9'] = '₉',
        ['+'] = '₊', ['-'] = '₋',
    };
}
