using System;
using System.Windows;

namespace Nova.Browser.Shell;

/// <summary>
/// 形态宿主：浏览形态与教学形态之间切换。
///
/// 关键约定：**切换 = 隐藏 / 显示，不销毁**——视图保持加载、后台任务继续跑
/// （老师可以在生成课件时切回浏览器看视频）。只有显式关闭（点 × / 退出程序）才真正收尾。
/// </summary>
public static class ShellHost
{
    private static TeachShellWindow? _shell;
    private static bool _hooked;

    /// <summary>
    /// 主窗口创建后调用一次：主窗口关闭或应用退出时，把（可能隐藏着的）教学窗口一起收尾，
    /// 否则隐藏窗口还活着，进程不会退出。
    /// </summary>
    public static void Install(Window? mainWindow)
    {
        if (_hooked) return;
        _hooked = true;
        if (mainWindow is not null) mainWindow.Closed += (_, _) => CloseTeachWindow(force: true);
        if (Application.Current is { } app) app.Exit += (_, _) => CloseTeachWindow(force: true);
    }

    /// <summary>进入教学形态（已开着就只显示并激活，不重复创建）。</summary>
    public static void EnterTeach()
    {
        ShellModeManager.Apply(ShellMode.Teach);
        if (_shell is null)
        {
            var w = new TeachShellWindow();
            w.Closed += (_, _) =>
            {
                if (ReferenceEquals(_shell, w)) _shell = null;
                ShellModeManager.Apply(ShellMode.Browse);
                try { Application.Current?.MainWindow?.Activate(); } catch { /* 激活失败不影响关闭 */ }
            };
            _shell = w;
            w.Show();
        }
        else
        {
            try { _shell.Show(); } catch { /* 忽略 */ }
        }
        try { _shell?.Activate(); } catch { /* 个别环境不允许激活，忽略 */ }
    }

    /// <summary>返回浏览形态：只隐藏教学窗口（任务继续跑），并把浏览器主窗口提到前台。</summary>
    public static void ExitToBrowse()
    {
        ShellModeManager.Apply(ShellMode.Browse);
        var w = _shell;
        if (w is not null)
        {
            try { w.SaveViewStates(); } catch { /* 存状态失败不影响切换 */ }
            try { w.Hide(); } catch { /* 忽略 */ }
        }
        try { Application.Current?.MainWindow?.Activate(); } catch { /* 忽略 */ }
    }

    /// <summary>真正关闭教学形态窗口（退出程序 / 主窗口关闭时用）。</summary>
    public static void CloseTeachWindow(bool force)
    {
        var w = _shell;
        _shell = null;
        if (w is null) return;
        try { if (force) w.ForceClose(); else w.Close(); } catch { /* 已关闭就忽略 */ }
    }
}
