using System;
using Microsoft.Win32;

namespace Nova.Browser;

/// <summary>
/// 把 Nova 注册为系统浏览器候选（当前用户级，免管理员权限）：
/// - StartMenuInternet\Nova：让 Windows「设置 → 默认应用」能列出 Nova
/// - HKCU\Software\Classes\http|https\shell\open\command：外部链接（http/https）调用 Nova 打开
/// - HKCU\Software\Classes\.html|.htm → NovaHTML：本地 HTML 文件双击用 Nova 打开
/// 新版 Windows 不允许程序强制抢默认，注册后仍需用户在系统设置里手动把 http/https/.html 指向 Nova。
/// </summary>
public static class DefaultBrowser
{
    /// <summary>注册表应用键（当前用户）。</summary>
    private const string AppKey = @"Software\Clients\StartMenuInternet\Nova";

    /// <summary>当前 exe 是否已注册为 http/https 的打开程序。</summary>
    public static bool IsRegistered(string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\http\shell\open\command");
            var cmd = key?.GetValue("") as string;
            return cmd != null && cmd.Contains(exePath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>注册 Nova 为浏览器候选并关联 http/https 协议 + .html/.htm 文件类型（当前用户，免管理员）。</summary>
    public static void Register(string exePath)
    {
        // 1) 应用身份：Windows「设置 → 默认应用」据此列出 Nova（带图标、名字、打开命令）。
        //    注意 Capabilities 子键是 Win11 面板识别"浏览器"的关键——没有它，StartMenuInternet
        //    条目不会出现在默认应用列表里（Maxthon/Chrome 用户级安装都带这份结构）。
        using (var app = Registry.CurrentUser.CreateSubKey(AppKey))
        {
            app.SetValue("", "Nova 浏览器");
            using (var icon = app.CreateSubKey("DefaultIcon"))
                icon.SetValue("", $"\"{exePath}\",0");
            using (var shell = app.CreateSubKey(@"shell\open\command"))
                shell.SetValue("", $"\"{exePath}\" \"%1\"");
            using (var caps = app.CreateSubKey("Capabilities"))
            {
                caps.SetValue("ApplicationName", "Nova 浏览器");
                caps.SetValue("ApplicationDescription",
                    "Nova 浏览器：外壳自研的轻快浏览器，内置广告过滤、阅读模式、网页截图、资源嗅探等实用功能。");
                caps.SetValue("ApplicationIcon", $"\"{exePath}\",0");
                using (var sm = caps.CreateSubKey("Startmenu"))
                    sm.SetValue("StartMenuInternet", "Nova");
                using (var url = caps.CreateSubKey("URLAssociations"))
                {
                    url.SetValue("http", "NovaHTML");
                    url.SetValue("https", "NovaHTML");
                    url.SetValue(".html", "NovaHTML");
                    url.SetValue(".htm", "NovaHTML");
                }
            }
        }

        // 2) 应用登记：HKCU\Software\RegisteredApplications —— Win11「默认应用」面板
        //    正是枚举这个键来列出应用的（Maxthon/OneDrive 等都在此登记）。
        //    值名 = 应用标识，值 = 指向上面 Capabilities 键的相对路径。
        using (var regApps = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
            regApps.SetValue("Nova", @"Software\Clients\StartMenuInternet\Nova\Capabilities");

        // 3) ProgID：NovaHTML（Capabilities 里 URLAssociations 指向的协议处理程序，
        //    设置面板点"Nova 浏览器"时实际调用的打开命令）
        using (var pid = Registry.CurrentUser.CreateSubKey(@"Software\Classes\NovaHTML"))
        {
            pid.SetValue("", "Nova HTML 文档");
            using (var icon = pid.CreateSubKey("DefaultIcon"))
                icon.SetValue("", $"\"{exePath}\",0");
            using (var cmd = pid.CreateSubKey(@"shell\open\command"))
                cmd.SetValue("", $"\"{exePath}\" \"%1\"");
        }

        // 4) http/https 协议直接关联（外部链接不经系统裁决、直接交给 Nova）
        foreach (var proto in new[] { "http", "https" })
        {
            using var p = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{proto}");
            p.SetValue("", "NovaHTML");
            using var cmd = p.CreateSubKey(@"shell\open\command");
            cmd.SetValue("", $"\"{exePath}\" \"%1\"");
        }

        // 5) .html / .htm 文件扩展名关联（本地 HTML 文件双击用 Nova 打开）
        foreach (var ext in new[] { ".html", ".htm" })
        {
            using var f = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ext}");
            f.SetValue("", "NovaHTML");
        }
    }
}
