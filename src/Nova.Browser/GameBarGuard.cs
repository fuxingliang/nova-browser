using System.IO;
using Microsoft.Win32;

namespace Nova.Browser;

/// <summary>
/// 处理「需要使用新应用以打开此 ms-gamingoverlay 链接」弹窗。
///
/// ms-gamingoverlay: 是 Xbox Game Bar（游戏栏）的协议。教室一体机的系统镜像常把 Game Bar
/// 精简掉，但系统的游戏录制（GameDVR）仍会把 Nova 这类全屏 WebView2 窗口当成游戏，
/// 尝试唤起游戏栏 → 协议没有处理程序 → Windows 弹出"去 Microsoft Store 查找应用"的提示。
///
/// 这里在检测到该协议确实没有可用处理程序时，按**当前用户**关闭 GameDVR（"录制游戏剪辑"），
/// 从源头不再触发；随时可在 Windows 设置 → 游戏 → 捕获 里重新打开。不改系统级配置、不需要管理员。
/// </summary>
public static class GameBarGuard
{
    /// <summary>启动时调用一次；已装有可用游戏栏的机器不做任何改动。</summary>
    public static void NeutralizeIfUnavailable()
    {
        try
        {
            if (HasWorkingOverlayHandler()) return;
            // 关闭后台录制：没有 GameDVR，就没有"检测到游戏 → 拉起游戏栏"这条链路。
            SetDword(@"System\GameConfigStore", "GameDVR_Enabled", 0);
            SetDword(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0);
            SetDword(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "HistoricalCaptureEnabled", 0);
        }
        catch
        {
            // 注册表不可写（被安全软件锁定等）也不影响浏览；键盘钩子仍会吞掉 Win+G。
        }
    }

    /// <summary>ms-gamingoverlay 是否注册了处理程序，且程序文件确实存在（避免残留失效项）。</summary>
    private static bool HasWorkingOverlayHandler()
    {
        using var key = Registry.ClassesRoot.OpenSubKey(@"ms-gamingoverlay\shell\open\command");
        var command = key?.GetValue(null) as string;
        if (string.IsNullOrWhiteSpace(command)) return false;

        var exe = ExtractExePath(command);
        return exe.Length == 0 || File.Exists(exe); // 解析不出路径时按"可用"处理，宁可不动注册表
    }

    /// <summary>从命令行里取出 exe 路径（支持带引号与不带引号两种写法）。</summary>
    private static string ExtractExePath(string command)
    {
        var s = command.Trim();
        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            return end > 1 ? s[1..end] : "";
        }
        var exe = s.IndexOf(".exe", System.StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? s[..(exe + 4)] : "";
    }

    private static void SetDword(string subKey, string name, int value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subKey, writable: true);
        key?.SetValue(name, value, RegistryValueKind.DWord);
    }
}
