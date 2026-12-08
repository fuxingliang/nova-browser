using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// 答案实时预览：把老师写的文本（行内公式写 <c>\( … \)</c> 或 <c>$ … $</c>）排成课件里大致的样子。
/// 只覆盖工作台符号条与常见写法（分数 / 根号 / 上下标 / 希腊字母 / 关系符号），
/// 认不出的命令按原文显示，不报错、不联网、不依赖 WebView2。
/// 字体沿用界面字体（不换 Cambria Math），免得 + − 和数字大小不一致。
/// </summary>
public static class MathPreview
{
    /// <summary>重新渲染到目标 TextBlock（先清空）。空文本显示灰色占位提示。</summary>
    public static void Render(TextBlock target, string? text)
    {
        target.Inlines.Clear();
        var fg = target.Foreground ?? Brushes.Black;
        if (string.IsNullOrWhiteSpace(text))
        {
            target.Inlines.Add(new Run("（还没有内容）")
            {
                Foreground = Brushes.Gray,
                FontSize = Math.Max(12, target.FontSize - 1.5),
            });
            return;
        }
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) target.Inlines.Add(new LineBreak());
            RenderLine(target.Inlines, lines[i], target.FontSize, fg);
        }
    }

    // ══════════════════ 文本层：普通文字 + \( … \) / $ … $ ══════════════════

    private static void RenderLine(InlineCollection sink, string line, double size, Brush fg)
    {
        var buf = new StringBuilder();
        var i = 0;
        while (i < line.Length)
        {
            if (line[i] == '\\' && i + 1 < line.Length && line[i + 1] == '(')
            {
                var end = line.IndexOf("\\)", i + 2, StringComparison.Ordinal);
                if (end < 0) { buf.Append(line[i..]); break; }
                Flush(sink, buf, size, fg);
                RenderTex(sink, line[(i + 2)..end], size, BaselineAlignment.Baseline, fg);
                i = end + 2;
                continue;
            }
            if (line[i] == '$')
            {
                var end = line.IndexOf('$', i + 1);
                if (end < 0) { buf.Append(line[i..]); break; }
                Flush(sink, buf, size, fg);
                RenderTex(sink, line[(i + 1)..end], size, BaselineAlignment.Baseline, fg);
                i = end + 1;
                continue;
            }
            buf.Append(line[i]);
            i++;
        }
        Flush(sink, buf, size, fg);
    }

    private static void Flush(InlineCollection sink, StringBuilder buf, double size, Brush fg)
    {
        if (buf.Length == 0) return;
        sink.Add(new Run(buf.ToString()) { FontSize = size, Foreground = fg });
        buf.Clear();
    }

    // ══════════════════ 公式层：TeX 子集 ══════════════════

    private static void RenderTex(InlineCollection sink, string tex, double size,
        BaselineAlignment baseline, Brush fg)
    {
        var i = 0;
        while (i < tex.Length)
        {
            var c = tex[i];
            if (c == '{')
            {
                var group = ReadGroup(tex, ref i);
                RenderTex(sink, group, size, baseline, fg);
                continue;
            }
            if (c == '}')
            {
                i++;
                continue;
            }
            if (c == '\\')
            {
                i = RenderCommand(sink, tex, i, size, baseline, fg);
                continue;
            }
            if (c == '^' || c == '_')
            {
                i++;                        // 跳过 ^ / _ 本身，再读参数
                var arg = ReadArg(tex, ref i);
                RenderTex(sink, arg, size * 0.72,
                    c == '^' ? BaselineAlignment.Superscript : BaselineAlignment.Subscript, fg);
                continue;
            }
            if (c is ' ' or '\t')
            {
                i++;
                continue;
            }
            sink.Add(MathRun(c.ToString(), size, baseline, fg));
            i++;
        }
    }

    private static int RenderCommand(InlineCollection sink, string tex, int i, double size,
        BaselineAlignment baseline, Brush fg)
    {
        var j = i + 1;
        if (j >= tex.Length) return j;

        // 反斜杠 + 非字母：\, \; \! \{ \} \% 这类符号或间距
        if (!char.IsLetter(tex[j]))
        {
            var sym = tex[j];
            var text = sym switch
            {
                ',' or ';' or ':' or '!' or ' ' => " ",
                '\\' => "",             // 换行：预览里忽略
                _ => sym.ToString(),
            };
            if (text.Length > 0) sink.Add(MathRun(text, size, baseline, fg));
            return j + 1;
        }

        var start = j;
        while (j < tex.Length && char.IsLetter(tex[j])) j++;
        var name = tex[start..j];

        switch (name)
        {
            case "frac" or "dfrac" or "tfrac":
            {
                var a = ReadArg(tex, ref j);
                var b = ReadArg(tex, ref j);
                sink.Add(Fraction(a, b, size, fg));
                return j;
            }
            case "sqrt":
            {
                if (j < tex.Length && tex[j] == '[')
                {
                    var close = tex.IndexOf(']', j);
                    if (close > 0) j = close + 1;   // \sqrt[3]{x}：根指数略过
                }
                var a = ReadArg(tex, ref j);
                sink.Add(Root(a, size, fg));
                return j;
            }
            case "text" or "mathrm" or "mathit" or "mathbf" or "operatorname":
            {
                var a = ReadArg(tex, ref j);
                RenderTex(sink, a, size, baseline, fg);
                return j;
            }
        }

        if (Symbols.TryGetValue(name, out var ch))
        {
            sink.Add(MathRun(ch, size, baseline, fg));
            return j;
        }

        // 认不出来：原样显示，方便老师发现写错
        sink.Add(MathRun("\\" + name, size, baseline, fg));
        return j;
    }

    /// <summary>读一个参数：<c>{…}</c> 分组、<c>\cmd</c>、或单个字符。</summary>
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

    /// <summary>读 <c>{…}</c>（支持嵌套），i 指向 '{'，返回后指向 '}' 之后。</summary>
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

    // ══════════════════ 版面：分数 / 根号 ══════════════════

    private static Inline Fraction(string numerator, string denominator, double size, Brush fg)
    {
        var grid = new Grid
        {
            Margin = new Thickness(2, 1, 2, 1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var top = new TextBlock { TextAlignment = TextAlignment.Center, Foreground = fg };
        RenderTex(top.Inlines, numerator, size * 0.92, BaselineAlignment.Baseline, fg);

        var bar = new Border
        {
            BorderBrush = fg,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Margin = new Thickness(0, 1, 0, 1),
            MinWidth = 12,
        };
        Grid.SetRow(bar, 1);

        var bottom = new TextBlock { TextAlignment = TextAlignment.Center, Foreground = fg };
        RenderTex(bottom.Inlines, denominator, size * 0.92, BaselineAlignment.Baseline, fg);
        Grid.SetRow(bottom, 2);

        grid.Children.Add(top);
        grid.Children.Add(bar);
        grid.Children.Add(bottom);
        return new InlineUIContainer(grid);
    }

    private static Inline Root(string body, double size, Brush fg)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(1, 0, 1, 0),
        };
        var sign = new TextBlock
        {
            Text = "√",
            // 只有根号符号用 Cambria Math（它的根号带长钩，接得上下面的横线）；其余字符沿用界面字体
            FontFamily = new FontFamily("Cambria Math"),
            FontSize = size * 1.1,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -3, -1),
        };
        var inner = new TextBlock { Padding = new Thickness(3, 0, 1, 0), Foreground = fg };
        RenderTex(inner.Inlines, body, size, BaselineAlignment.Baseline, fg);
        var over = new Border
        {
            BorderBrush = fg,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = inner,
            Margin = new Thickness(2, 0, 0, 0),
        };
        panel.Children.Add(sign);
        panel.Children.Add(over);
        return new InlineUIContainer(panel);
    }

    /// <summary>公式里的单个字符：字体跟随界面，减号换成数学减号（比连字符宽、和数字一样高）。</summary>
    private static Run MathRun(string text, double size, BaselineAlignment baseline, Brush fg)
        => new(text.Replace('-', '\u2212'))
        {
            FontSize = size,
            BaselineAlignment = baseline,
            Foreground = fg,
        };

    /// <summary>常见 LaTeX 命令 → Unicode（MathJax 与系统字体都能直接显示）。</summary>
    internal static readonly Dictionary<string, string> Symbols = new()
    {
        ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ",
        ["epsilon"] = "ε", ["varepsilon"] = "ε", ["zeta"] = "ζ", ["eta"] = "η",
        ["theta"] = "θ", ["lambda"] = "λ", ["mu"] = "μ", ["nu"] = "ν",
        ["xi"] = "ξ", ["rho"] = "ρ", ["sigma"] = "σ", ["tau"] = "τ",
        ["phi"] = "φ", ["varphi"] = "φ", ["chi"] = "χ", ["psi"] = "ψ", ["omega"] = "ω",
        ["Gamma"] = "Γ", ["Delta"] = "Δ", ["Theta"] = "Θ", ["Lambda"] = "Λ",
        ["Sigma"] = "Σ", ["Phi"] = "Φ", ["Psi"] = "Ψ", ["Omega"] = "Ω",
        ["le"] = "≤", ["leq"] = "≤", ["ge"] = "≥", ["geq"] = "≥",
        ["ne"] = "≠", ["neq"] = "≠", ["approx"] = "≈", ["equiv"] = "≡",
        ["pm"] = "±", ["mp"] = "∓", ["times"] = "×", ["div"] = "÷", ["cdot"] = "·",
        ["pi"] = "π", ["angle"] = "∠", ["triangle"] = "△", ["perp"] = "⊥",
        ["parallel"] = "∥", ["circ"] = "°", ["degree"] = "°",
        ["because"] = "∵", ["therefore"] = "∴", ["infty"] = "∞",
        ["in"] = "∈", ["notin"] = "∉", ["subset"] = "⊂", ["subseteq"] = "⊆",
        ["cup"] = "∪", ["cap"] = "∩", ["emptyset"] = "∅", ["varnothing"] = "∅",
        ["to"] = "→", ["rightarrow"] = "→", ["leftarrow"] = "←",
        ["Rightarrow"] = "⇒", ["Leftarrow"] = "⇐", ["Leftrightarrow"] = "⇔",
        ["left"] = "", ["right"] = "",
        ["quad"] = " ", ["qquad"] = "  ",
        ["sin"] = "sin", ["cos"] = "cos", ["tan"] = "tan",
        ["log"] = "log", ["ln"] = "ln", ["lg"] = "lg",
    };
}
