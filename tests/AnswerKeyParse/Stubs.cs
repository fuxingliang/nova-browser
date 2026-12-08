// AppSettings.cs / SmallExamGrader.cs 依赖的外部类型（正式项目在别的文件里），这里给最小桩，仅为让链接进来的源码可编译。
// 本工程只用到 RubricFormat / DocxReader / SmallExamGrader.EffectiveRubric，不会真正触碰这些桩。
namespace Nova.Browser;

public static class App
{
    public static string DataRoot => System.IO.Path.GetTempPath();
}

public static class SecretStore
{
    public static string WebDavPassword { get; set; } = "";
    public static string HfToken { get; set; } = "";
    public static string GetLlmKey(string baseUrl) => "";
    public static void SetLlmKey(string baseAddr, string value) { }
}

public static class CampusTls
{
    public static string NormalizeServerBase(string s) => s;
}

public static class Locale
{
    public static string Get(string key) => key;
}

/// <summary>AutoMarkingService 依赖 WPF（System.Windows / WebView2），控制台测试编不进，给最小桩。本工程不调用它。</summary>
public static class AutoMarkingService
{
    internal sealed class Score
    {
        public int Total;
        public string Items = "";
        public string Reason = "";
        public readonly System.Collections.Generic.List<(string Label, double? Score, double? Max)> Raw = [];
    }

    internal static Score? ParseScore(string text) => null;
    internal static void ApplyRubric(Score s, MarkingRubric? set) { }
}
