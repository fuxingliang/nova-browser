using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nova.Browser.Shell;

/// <summary>
/// 外壳级偏好（形态 / 密度 / 布局 / 视图状态）。
/// 独立于 settings.json：Phase 0 只新增文件，不改动既有设置的读写路径。
/// 落盘位置：App.DataRoot/shell/prefs.json（原子替换）。
/// </summary>
public sealed class ShellPrefsData
{
    /// <summary>上次形态：browse / teach。</summary>
    public string Mode { get; set; } = "browse";

    /// <summary>界面密度：compact（键鼠）/ touch（一体机大按钮）。</summary>
    public string Density { get; set; } = "compact";

    /// <summary>教学形态上次的工作区：prep / class / mark / roster。</summary>
    public string LastWorkspace { get; set; } = "prep";

    /// <summary>视图内部状态（instanceKey → JSON 串），关闭时存、打开时恢复。</summary>
    public Dictionary<string, string> ViewStates { get; set; } = new();

    /// <summary>面板尺寸（key → DIP）。</summary>
    public Dictionary<string, double> PanelSizes { get; set; } = new();
}

/// <summary>外壳偏好的读写入口。</summary>
public static class ShellPrefs
{
    private static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static ShellPrefsData Data { get; private set; } = new();

    public static string FilePath => Path.Combine(App.DataRoot, "shell", "prefs.json");

    /// <summary>启动时读取；文件不存在或坏了都按默认值启动，不影响使用。</summary>
    public static void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var d = JsonSerializer.Deserialize<ShellPrefsData>(File.ReadAllText(FilePath), Opts);
            if (d is not null) Data = d;
        }
        catch { /* 偏好坏了不该挡住启动 */ }
    }

    /// <summary>原子写：tmp → Replace/Move，避免写一半断电留下坏文件。</summary>
    public static void Save()
    {
        try
        {
            var p = FilePath;
            var dir = Path.GetDirectoryName(p);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = p + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Data, Opts), new UTF8Encoding(false));
            if (File.Exists(p)) File.Replace(tmp, p, null); else File.Move(tmp, p);
        }
        catch { /* 写不进去只影响下次启动的恢复，不影响本次会话 */ }
    }
}
