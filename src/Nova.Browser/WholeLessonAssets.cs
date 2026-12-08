using System.IO;
using System.Reflection;
using System.Text;

namespace Nova.Browser;

/// <summary>
/// 整课播放模板（`Web/WholeLesson/`）：构建时作为嵌入资源打进程序集，生成课件时拼装。
/// <para>
/// 组成：`template.html`（骨架 + 占位）＋ `css/*.css`＋ `js/*.js`（按资源名排序，拼在同一个 IIFE 里）。
/// 模板不再以 C# 原始字符串的形式躺在 WholeLessonHtml.cs 里：编辑时按 HTML / CSS / JS 语法高亮，
/// 也方便继续按模块拆分；部署仍是单文件（资源编进 DLL，不产生运行时外部文件）。
/// </para>
/// </summary>
internal static class WholeLessonAssets
{
    private const string TemplateResource = "Nova.WholeLesson.template.html";
    private const string CssPrefix = "Nova.WholeLesson.css.";
    private const string JsPrefix = "Nova.WholeLesson.js.";

    private static readonly Lazy<string> LazyTemplate = new(LoadTemplate);
    private static readonly Lazy<string> LazyCss = new(() => LoadMany(CssPrefix));
    private static readonly Lazy<string> LazyJs = new(() => LoadMany(JsPrefix));

    public static string Template => LazyTemplate.Value;
    public static string Css => LazyCss.Value;
    public static string Js => LazyJs.Value;

    private static string LoadTemplate()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(TemplateResource)
            ?? throw new InvalidOperationException("找不到整课模板嵌入资源：" + TemplateResource);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>同一目录下的模块按资源名排序拼接（css/ 下只有一份，js/ 下用 01-… 前缀控制顺序）。
    /// 模块文件按原始字符区间切分，直接首尾相接即还原原模板，**不额外补换行**。</summary>
    private static string LoadMany(string prefix)
    {
        var names = Assembly.GetExecutingAssembly().GetManifestResourceNames()
            .Where(n => n.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        if (names.Count == 0) throw new InvalidOperationException("找不到整课模板模块：" + prefix);
        return string.Concat(names.Select(ReadText));
    }

    private static string ReadText(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("找不到整课模板嵌入资源：" + name);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }
}
