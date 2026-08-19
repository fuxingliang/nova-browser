using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Diagnostics;

namespace Nova.Browser;

/// <summary>
/// 全局应用入口。
/// </summary>
public partial class App : Application
{
    /// <summary>进程单例互斥体：设为默认浏览器后，外部链接会以"带 URL 的第二个实例"启动，需转交并退出。</summary>
    private static readonly Mutex InstanceMutex = new(true, "NovaBrowser_SingleInstance");

    private const int WM_COPYDATA = 0x004A;

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref COPYDATASTRUCT data);
    /// <summary>
    /// WebView2 用户数据目录：所有标签页共享同一份 Cookie / 缓存 / 历史，
    /// 行为和真实浏览器一致（标签间登录状态互通）。
    /// </summary>
    public static string UserDataFolder { get; } = Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
        "Nova", "WebView2");

    protected override void OnStartup(StartupEventArgs e)
    {
        // 强制 WPF 走软件渲染：NVIDIA 覆盖层（GeForce Experience / NVIDIA App）会把
        // “未知 exe + 创建 D3D 设备”启发式当成游戏候选，每次启动弹“点击 Alt+Z，打开 NVIDIA 信息浮窗”
        // 这类游戏式提醒，且无官方应用侧 opt-out API。Nova 自家 UI 只有标签栏+工具栏两条
        // （内容区是 WebView2 子窗口，由独立进程 GPU 渲染，属 NVIDIA 浏览器族白名单），
        // 软件渲染代价很小，从源头避开检测。必须在任何窗口/渲染资源创建前设置。
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        Directory.CreateDirectory(UserDataFolder);
        AppSettings.Load(); // 读用户设置（主页 / 默认搜索引擎）
        SecretStore.Load(); // 读敏感凭据库（HF token / WebDAV 密码，DPAPI 加密）
        SitePermissions.Load(); // 读站点权限记忆（摄像头/麦克风/位置/通知等）
        PasswordStore.Load(); // 读密码库（DPAPI 加密，本机用户可解密）
        ThemeManager.LoadSaved(); // 按保存的主题加载配色（必须在窗口创建前）
        LocaleManager.LoadSaved(); // 按保存的语言加载文案（必须在窗口创建前，NTP/设置页据此取文本）

        // 全局兜底：任何未捕获异常都写 crash.log，便于事后排查根因。
        // UI 线程异常标记为已处理（浏览器不该因为一个异常就整体退出，尽量继续运行）。
        DispatcherUnhandledException += (_, args) =>
        {
            WriteCrashLog(args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashLog(args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteCrashLog(args.Exception);
            args.SetObserved();
        };

        base.OnStartup(e);

        TvServer.EnsureStarted(); // 在线电视本地代理服务预热（127.0.0.1 固定端口，仅本机）

        // 单例：已运行的 Nova 接管命令行 URL（设为默认浏览器后，点外部链接会带 URL 启动新实例）
        var url = GetUrlFromArgs(e.Args);
        if (!InstanceMutex.WaitOne(0, false))
        {
            ForwardUrlToRunningInstance(url);
            Shutdown(); // 转交后退出，避免第二个实例抢用同一 WebView2 UserDataFolder
            return;
        }

        var win = new MainWindow { InitialUrl = url }; // url 为 null 时恢复会话 / 打开 NTP
        win.Show();
    }

    /// <summary>从命令行参数里取出 http/https URL（默认浏览器协议关联传入的第一个参数）。</summary>
    private static string? GetUrlFromArgs(string[] args)
    {
        foreach (var a in args)
        {
            if (a.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || a.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return a;
        }
        return null;
    }

    /// <summary>把 URL 通过 WM_COPYDATA 转交给已运行的 Nova 主窗口，然后本实例退出。</summary>
    private static void ForwardUrlToRunningInstance(string? url)
    {
        if (string.IsNullOrEmpty(url)) return;
        var cds = new COPYDATASTRUCT
        {
            cbData = (url.Length + 1) * 2,
            lpData = Marshal.StringToHGlobalUni(url),
        };
        try
        {
            foreach (var p in Process.GetProcessesByName("Nova"))
            {
                if (p.Id == Environment.ProcessId || p.MainWindowHandle == IntPtr.Zero) continue;
                SendMessage(p.MainWindowHandle, WM_COPYDATA, IntPtr.Zero, ref cds);
                break;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(cds.lpData);
        }
    }

    /// <summary>把未捕获异常写入 %LocalAppData%\Nova\crash.log（与 WebView2 数据目录同级）。</summary>
    private static void WriteCrashLog(Exception? ex)
    {
        if (ex == null) return;
        try
        {
            var path = Path.Combine(
                Path.GetDirectoryName(UserDataFolder) ?? UserDataFolder, "crash.log");
            File.AppendAllText(path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\r\n{new string('-', 80)}\r\n");
        }
        catch { /* 写日志失败不再抛，避免二次崩溃 */ }
    }
}
