using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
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
    /// 把"可以设置前台窗口"的权限让渡给指定进程。
    /// 本进程是用户点击直接拉起的（由前台进程 explorer 启动），因此自己持有该权限；
    /// 而要把前台让给**另一个**进程，必须由持有权限的一方向它显式授权，
    /// 否则对方的 SetForegroundWindow 会被系统静默拒绝（只闪一下任务栏）。
    /// </summary>
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
    /// <summary>
    /// Nova 数据根目录：设置 / 卡片 / 书签 / 历史 / 密码库 / WebView2 缓存等都在这里。
    /// 便携优先：exe 同级的 "data" 目录可写就用它（程序与数据同盘，几乎不占用 C 盘）；
    /// exe 位于只读位置（如 Program Files）时回退到 %LocalAppData%\Nova。
    /// 也可用环境变量 NOVA_DATA_DIR 强制指定。
    /// </summary>
    public static string DataRoot { get; }

    /// <summary>
    /// WebView2 用户数据目录：所有标签页共享同一份 Cookie / 缓存 / 历史，
    /// 行为和真实浏览器一致（标签间登录状态互通）。
    /// </summary>
    public static string UserDataFolder { get; }

    /// <summary>
    /// 临时文件目录（跟随数据目录，避免占用 C 盘）。备份/恢复、录制等中间文件都放这里。
    /// 访问时确保目录存在。
    /// </summary>
    public static string TempDir
    {
        get
        {
            var dir = Path.Combine(DataRoot, "temp");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    static App()
    {
        DataRoot = ResolveDataRoot();
        UserDataFolder = Path.Combine(DataRoot, "WebView2");
        MigrateLegacyDataIfNeeded();
        ContractPack.EnsureInstalled();
    }

    /// <summary>确定数据根目录（见 <see cref="DataRoot"/> 说明）。</summary>
    private static string ResolveDataRoot()
    {
        // 1) 环境变量强制指定（运维 / 特殊部署）
        var env = System.Environment.GetEnvironmentVariable("NOVA_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env) && TryEnsureWritable(env.Trim())) return env.Trim();

        // 2) 便携优先：exe 同级的 data 目录，使程序与数据同盘
        var baseDir = AppContext.BaseDirectory
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var portable = Path.Combine(baseDir, "data");
        if (TryEnsureWritable(portable)) return portable;

        // 3) 回退：用户目录（exe 在只读位置时）
        var fallback = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Nova");
        try { Directory.CreateDirectory(fallback); } catch { }
        return fallback;
    }

    /// <summary>目录能否创建并写入（用于判断便携目录是否可用）。</summary>
    private static bool TryEnsureWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".write-test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 从旧位置（%LocalAppData%\Nova）把数据搬到新数据目录，仅在"新目录尚无数据且从未迁移过"时执行一次。
    /// WebView2 缓存体积大且可重建，不参与搬迁（老师最多需要重新登录一次网站）。
    /// </summary>
    private static void MigrateLegacyDataIfNeeded()
    {
        try
        {
            var legacy = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Nova");
            if (string.Equals(
                    Path.GetFullPath(legacy).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(DataRoot).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
                return; // 数据目录本身就是旧位置，无需迁移
            if (!Directory.Exists(legacy)) return;

            var marker = Path.Combine(DataRoot, ".migrated");
            if (File.Exists(marker) || File.Exists(Path.Combine(DataRoot, "settings.json"))) return;

            foreach (var file in Directory.GetFiles(legacy))
                try { File.Copy(file, Path.Combine(DataRoot, Path.GetFileName(file)), overwrite: false); } catch { }
            foreach (var sub in Directory.GetDirectories(legacy))
            {
                if (string.Equals(Path.GetFileName(sub), "WebView2", StringComparison.OrdinalIgnoreCase)) continue;
                CopyDirectory(sub, Path.Combine(DataRoot, Path.GetFileName(sub)));
            }
            File.WriteAllText(marker, DateTime.Now.ToString("o"));
        }
        catch { /* 迁移失败不阻塞启动；老数据仍在原位，用户可自行拷贝 */ }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
            try { File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: false); } catch { }
        foreach (var d in Directory.GetDirectories(src))
            CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // 强制 WPF 走软件渲染：NVIDIA 覆盖层（GeForce Experience / NVIDIA App）会把
        // “未知 exe + 创建 D3D 设备”启发式当成游戏候选，每次启动弹“点击 Alt+Z，打开 NVIDIA 信息浮窗”
        // 这类游戏式提醒，且无官方应用侧 opt-out API。Nova 自家 UI 只有标签栏+工具栏两条
        // （内容区是 WebView2 子窗口，由独立进程 GPU 渲染，属 NVIDIA 浏览器族白名单），
        // 软件渲染代价很小，从源头避开检测。必须在任何窗口/渲染资源创建前设置。
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        // 教学一体机常精简掉 Xbox 游戏栏：若 ms-gamingoverlay 没有可用处理程序，
        // 关闭当前用户的游戏录制，避免全屏播放时被系统当成游戏去唤起游戏栏而弹商店提示。
        GameBarGuard.NeutralizeIfUnavailable();

        Directory.CreateDirectory(UserDataFolder);
        AppSettings.Load(); // 读用户设置（主页 / 默认搜索引擎）
        SecretStore.Load(); // 读敏感凭据库（HF token / WebDAV 密码，DPAPI 加密）
        CampusAuth.Shared.Init();  // 恢复全局校园账号会话（有 token 时后台静默刷新授权状态；不影响未登录使用）
        // NTP 卡片 / 书签与校园账号绑定：登录 → 该账号档案，退出 → 本机档案。
        // 账号档案始终保留在本机磁盘，服务器到期或不可用也不影响（见 DataProfiles）。
        CampusAuth.Shared.Changed += () =>
        {
            DataProfiles.Apply(CampusAuth.Shared);
            // 教学上下文本机按账号分开：换账号后重新读新账号的那份（年级 / 章节 / 班级不串号）
            TeachingContext.Invalidate();
            // 课件缓存与同步索引都按账号分目录：换账号后立刻换成新账号的缓存，并从云端拉一次
            TeachingCloud.OnAccountChanged();
            // 小考线大模型配置：登录后自动从本人云端空间取回（换电脑不用重配）。
            if (CampusAuth.Shared.IsLoggedIn) _ = LlmProfileCloud.SyncAsync();
        };
        DataProfiles.Apply(CampusAuth.Shared);
        SitePermissions.Load(); // 读站点权限记忆（摄像头/麦克风/位置/通知等）
        PasswordStore.Load(); // 读密码库（DPAPI 加密，本机用户可解密）
        ThemeManager.LoadSaved(); // 按保存的主题加载配色（必须在窗口创建前）
        Nova.Browser.Shell.ShellPrefs.Load();               // 外壳偏好：形态 / 密度 / 布局 / 视图状态
        Nova.Browser.Shell.ShellModeManager.LoadSaved();    // 形态状态（Phase 1 才接窗口切换）
        Nova.Browser.Shell.DensityManager.LoadSaved();      // 界面密度字典（与主题字典互不干扰）
        Nova.Browser.Shell.ViewRegistry.RegisterDefaults(); // 登记已迁入的教学视图（P1 期间可能为空）
        DialogShell.Install();    // 统一多窗口行为：压暗 owner、错位、Esc 关闭、关闭后回焦
        LocaleManager.LoadSaved(); // 按保存的语言加载文案（必须在窗口创建前，NTP/设置页据此取文本）
        PhoneInputService.Initialize(); // 手机输入：全局跟踪输入框焦点 + 接收队列（须在窗口创建前）
        CloudPhoneBridge.Start(); // 手机跨网兜底：登录后向云端登记连接码并每 2 秒取命令
        TeachingCloud.Start(); // 教学资料云盘：云端是唯一标准，本机只是按账号分开的离线缓存
        _ = LlmProfileCloud.SyncAsync(); // 小考线模型配置：启动时若已登录，自动从云端取回

        // 全局兜底：任何未捕获异常都写 crash.log，便于事后排查根因。
        // UI 线程异常标记为已处理（浏览器不该因为一个异常就整体退出，尽量继续运行）。
        DispatcherUnhandledException += (_, args) =>
        {
            WriteCrashLog(args.Exception);
            args.Handled = true;
            // 启动阶段（一个窗口都还没建出来）的异常不能吞：否则会留下一个「没有窗口、
            // 却占着单实例互斥体」的僵尸进程，用户再点图标只会看到「已在运行但没有窗口」。
            if (Windows.Count == 0)
            {
                MessageBox.Show(
                    "Nova 启动失败：\n\n" + args.Exception.Message +
                    "\n\n请把这段信息发给管理员。",
                    "Nova 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashLog(args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteCrashLog(args.Exception);
            args.SetObserved();
        };

        // 子窗口关闭后把前台还给它的 Owner：非模态子窗关闭时，系统只是激活 Z 序里的
        // 下一个顶层窗口，那个窗口可能是别的软件（小考线、设置、自动阅卷等都会中招）。
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(Window_Loaded));

        // 输入框的复制/剪切/粘贴/全选走统一兜底：某些自绘 TextBox 模板或窗口级按键处理后，
        // WPF 默认的 Ctrl+C/X/V 可能收不到；这里在窗口隧道阶段直接执行标准命令。
        EventManager.RegisterClassHandler(typeof(Window), Keyboard.PreviewKeyDownEvent,
            new KeyEventHandler(Window_PreviewKeyDownClipboard));

        base.OnStartup(e);

        TvServer.EnsureStarted(); // 在线电视本地代理服务预热（127.0.0.1 固定端口，仅本机）

        // 单例：已运行的 Nova 接管命令行 URL（设为默认浏览器后，点外部链接会带 URL 启动新实例）
        var url = GetUrlFromArgs(e.Args);
        // 上一个 Nova 被任务管理器强杀 / 崩溃时，命名互斥体变成「被遗弃」状态：
        // WaitOne 此时会抛 AbandonedMutexException（所有权其实已经归本进程）。
        // 以前这个异常被 DispatcherUnhandledException 兜住吞掉，表现为「启动后没有窗口、进程还在」，
        // 再点图标就报「已在运行但没有可激活的窗口」。按正常首实例继续启动。
        bool isFirstInstance;
        // 仅测试用：NOVA_ALLOW_MULTI=1 时跳过多实例互斥（配合独立 NOVA_DATA_DIR 同机双开，演示远程协助等）
        var allowMulti = string.Equals(
            System.Environment.GetEnvironmentVariable("NOVA_ALLOW_MULTI"), "1", StringComparison.Ordinal);
        if (allowMulti)
        {
            isFirstInstance = true;
        }
        else
        {
            try
            {
                isFirstInstance = InstanceMutex.WaitOne(0, false);
            }
            catch (AbandonedMutexException)
            {
                isFirstInstance = true;
            }
        }
        if (!isFirstInstance)
        {
            // 已有实例：即使这次没带 URL（双击桌面图标），也要把它叫到前台；
            // 以前这里对 null 直接返回，表现为"双击图标没反应"。
            if (!ForwardUrlToRunningInstance(url))
            {
                MessageBox.Show(
                    "Nova 已在运行，但没有找到可以激活的窗口。\n\n" +
                    "请打开任务管理器，结束所有「Nova」进程后再重新打开。",
                    "Nova", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            Shutdown(); // 转交后退出，避免第二个实例抢用同一 WebView2 UserDataFolder
            return;
        }

        // 没装 WebView2 运行时的机器（部分教学一体机）以前会静默失败/空窗口；
        // 这里先检查，缺了就直接给出可执行的提示。
        if (!EnsureWebView2Runtime())
        {
            Shutdown(1);
            return;
        }

        MainWindow win;
        try
        {
            win = new MainWindow { InitialUrl = url }; // url 为 null 时恢复会话 / 打开 NTP
            win.Show();
            Nova.Browser.Shell.ShellHost.Install(win); // 主窗口关闭 / 应用退出时收尾（可能隐藏着的）教学窗口
#if DEBUG
            // 自检必须在主窗口显示之后跑：它会创建并关闭一个窗口，放在前面会变成"最后一个窗口"导致直接退出
            try { Nova.Browser.Shell.ShellSelfCheck.Run(); } catch { /* 自检失败不影响启动 */ }
            // 开发自测：NOVA_SHELL_FAKE_TASK=1 时跑一个假任务，用来肉眼验跨形态进度指示
            if (Environment.GetEnvironmentVariable("NOVA_SHELL_FAKE_TASK") == "1")
                _ = Nova.Browser.Shell.TaskRunner.RunFakeAsync("一键备课（自测）", "deck.pipeline", 12);
            // 开发自测：NOVA_BRIDGE_CHECK_YAML=<lesson.yaml> 时用后台隐藏窗口生成一份课件，
            // 结果写到 App.DataRoot/shell/bridge-check.log（验证「AI 写课件不弹窗」）
            var bridgeYaml = Environment.GetEnvironmentVariable("NOVA_BRIDGE_CHECK_YAML");
            if (!string.IsNullOrWhiteSpace(bridgeYaml))
                _ = Nova.Browser.Agent.AgentDeckBridge.RunHiddenGenerateCheckAsync(win, bridgeYaml!);
#endif
            Nova.Browser.Shell.TaskIndicatorHost.Install(); // 跨形态进度指示：切到上网时显示后台任务
        }
        catch (Exception ex)
        {
            // 构造主窗口失败时不能静默退出：写日志并弹窗，否则老师只看到"没反应"。
            WriteCrashLog(ex);
            MessageBox.Show(
                "Nova 启动失败：\n\n" + ex.Message +
                "\n\n请把这段信息发给管理员；若提示缺少 WebView2，请先安装 Microsoft Edge WebView2 运行时。",
                "Nova 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        // 增量更新只替换程序文件，不会更新 Windows「应用和功能」里登记的版本号；安装版启动时补齐
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe")))
            UpdateService.SyncUninstallDisplayVersion();

        _ = CheckUpdatesOnStartupAsync(win); // 启动静默检查更新（已登录时；失败静默忽略）
    }

    /// <summary>已挂过 Closed 的窗口（弱引用，窗口销毁后可回收）。</summary>
    private static readonly ConditionalWeakTable<Window, object> FocusHooked = new();

    /// <summary>
    /// 全局挂在每个窗口第一次 Loaded 时：记录它关闭时是否处于前台，并在关闭后把前台交还 Owner。
    /// 只对"用户正在操作的窗口"生效，避免后台程序化关闭窗口时抢焦点。
    /// </summary>
    private static void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window win) return;
        FitToWorkArea(win);
        if (!FocusHooked.TryAdd(win, new object())) return;

        var wasActive = false;
        win.Closing += (_, _) => wasActive = win.IsActive;
        win.Closed += (_, _) =>
        {
            if (wasActive) ReturnFocusToOwner(win);
        };
    }

    /// <summary>
    /// 低分辨率 / 高缩放的屏幕上（如 1920×1080 设 150% 后只剩 1280×720 可用），
    /// 把模块窗口收进工作区：各窗口的初始尺寸按 1080p@100% 设计，直接打开会有按钮
    /// 落在屏幕外、拖也拖不出来。只在确实超出时缩小，不影响大屏上的原尺寸。
    /// </summary>
    private static void FitToWorkArea(Window win)
    {
        if (win.WindowState != WindowState.Normal) return;
        if (win.SizeToContent != SizeToContent.Manual) return;
        var wa = SystemParameters.WorkArea;
        if (wa.Width < 320 || wa.Height < 240) return;

        // 最小尺寸本身比屏幕还大时先放开限制，否则窗口缩不下来
        if (win.MinWidth > wa.Width) win.MinWidth = wa.Width;
        if (win.MinHeight > wa.Height) win.MinHeight = wa.Height;

        if (!double.IsNaN(win.Width) && win.Width > wa.Width)
            win.Width = Math.Max(win.MinWidth, wa.Width);
        if (!double.IsNaN(win.Height) && win.Height > wa.Height)
            win.Height = Math.Max(win.MinHeight, wa.Height);

        // 居中定位是按原尺寸算的，缩小后可能越界：重新收回工作区
        if (!double.IsNaN(win.Left))
        {
            if (win.Left + win.Width > wa.Right) win.Left = wa.Right - win.Width;
            if (win.Left < wa.Left) win.Left = wa.Left;
        }
        if (!double.IsNaN(win.Top))
        {
            if (win.Top + win.Height > wa.Bottom) win.Top = wa.Bottom - win.Height;
            if (win.Top < wa.Top) win.Top = wa.Top;
        }
    }

    /// <summary>
    /// 输入框的剪贴板快捷键兜底：在窗口隧道阶段直接执行标准命令，避免自绘 TextBox 模板
    /// 或窗口级按键处理把 Ctrl+C/X/V/A 吞掉。只对真正获得焦点的 TextBoxBase 生效，
    /// 不影响网页（WebView2）和 PasswordBox。
    /// </summary>
    private static void Window_PreviewKeyDownClipboard(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Shift)) != 0) return;
        if (Keyboard.FocusedElement is not TextBoxBase box) return;

        try
        {
            switch (e.Key)
            {
                case Key.C:
                    if (!ApplicationCommands.Copy.CanExecute(null, box)) return;
                    ApplicationCommands.Copy.Execute(null, box);
                    e.Handled = true;
                    break;
                case Key.X:
                    if (box.IsReadOnly || !ApplicationCommands.Cut.CanExecute(null, box)) return;
                    ApplicationCommands.Cut.Execute(null, box);
                    e.Handled = true;
                    break;
                case Key.V:
                    if (box.IsReadOnly || !ApplicationCommands.Paste.CanExecute(null, box)) return;
                    ApplicationCommands.Paste.Execute(null, box);
                    e.Handled = true;
                    break;
                case Key.A:
                    box.SelectAll();
                    e.Handled = true;
                    break;
            }
        }
        catch
        {
            // 剪贴板被其它程序占用时交回系统默认处理
        }
    }

    /// <summary>
    /// 关闭子窗口后把前台还给 Owner。等消息循环空闲再激活，避免被系统随后的默认激活覆盖；
    /// Owner 已最小化/不可见时不动，保持用户原来的窗口状态。
    /// </summary>
    private static void ReturnFocusToOwner(Window win)
    {
        var owner = win.Owner;
        if (owner is null || ReferenceEquals(owner, win)) return;

        win.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            try
            {
                if (owner.Dispatcher.HasShutdownStarted) return;
                if (!owner.IsLoaded || !owner.IsVisible) return;
                if (owner.WindowState == WindowState.Minimized) return;
                if (!owner.IsActive) owner.Activate();
            }
            catch
            {
                // 关闭过程中窗口可能已经销毁，忽略
            }
        }));
    }

    /// <summary>
    /// 启动时的静默更新检查：仅对已登录校园账号生效（更新经校园服务器鉴权）。
    /// - 强制升级（当前版本低于服务器最低支持版本）：弹出更新对话框（不可"稍后"）。
    /// - 仅有一版可选更新：弹一次询问（同一版本点过「稍后」后不再打扰）。
    /// 失败一律静默忽略，绝不影响启动。
    /// </summary>
    private static async Task CheckUpdatesOnStartupAsync(Window owner)
    {
        try
        {
            var auth = CampusAuth.Shared;
            await Task.Delay(2500); // 等主窗口与网络就绪，避免拖慢启动
            var (info, _) = await UpdateService.CheckAsync(auth, CancellationToken.None);
            if (info is null) return;

            owner.Dispatcher.Invoke(() =>
            {
                if (info.Mandatory)
                {
                    new UpdateWindow(info, auth, true, owner).Show();
                }
                else if (AppSettings.SkippedUpdateVersion != info.Version)
                {
                    var r = MessageBox.Show(owner,
                        $"发现新版本 {info.Version}（当前 {UpdateService.CurrentVersion}）。\n是否现在更新？",
                        "软件更新", MessageBoxButton.YesNo, MessageBoxImage.Information);
                    if (r == MessageBoxResult.Yes)
                        new UpdateWindow(info, auth, false, owner).Show();
                    else
                    {
                        AppSettings.SkippedUpdateVersion = info.Version;
                        AppSettings.Save();
                    }
                }
            });
        }
        catch { /* 启动检查失败静默忽略 */ }
    }

    /// <summary>从命令行参数里取出 URL（http/https/file 协议或本地文件路径，自动转为 file:/// URL）。</summary>
    private static string? GetUrlFromArgs(string[] args)
    {
        foreach (var a in args)
        {
            // http / https 链接
            if (a.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || a.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return a;

            // file:/// 已经是完整 URL
            if (a.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                return a;

            // 本地文件路径（双击 .html/.htm 文件时 Windows 传入的绝对路径）
            var trimmed = a.Trim().Trim('"');
            if (trimmed.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith(".shtml", StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(trimmed))
                    return "file:///" + Path.GetFullPath(trimmed).Replace('\\', '/');
            }

            // 通用绝对路径（UNC \\server\share 或盘符 D:\...），文件存在则转 file:/// URL
            var isUnc = trimmed.StartsWith("\\\\") && trimmed.Length > 2;
            var isDrive = trimmed.Length >= 3 && char.IsLetter(trimmed[0]) && trimmed[1] == ':';
            if ((isUnc || isDrive) && File.Exists(trimmed))
                return "file:///" + Path.GetFullPath(trimmed).Replace('\\', '/');
        }
        return null;
    }

    /// <summary>
    /// 把 URL（没有 URL 时是「激活」指令）通过 WM_COPYDATA 转交给已运行的 Nova 主窗口。
    /// 返回 false 表示没找到可激活的窗口。
    /// </summary>
    private static bool ForwardUrlToRunningInstance(string? url)
    {
        var payload = string.IsNullOrEmpty(url) ? "nova:activate" : url;
        var cds = new COPYDATASTRUCT
        {
            cbData = (payload.Length + 1) * 2,
            lpData = Marshal.StringToHGlobalUni(payload),
        };
        try
        {
            foreach (var p in Process.GetProcessesByName("Nova"))
            {
                if (p.Id == Environment.ProcessId || p.MainWindowHandle == IntPtr.Zero) continue;
                // 先授权，再转交：授权只在**本进程存活期间**有效，而 SendMessage 返回后
                // 我们马上 Shutdown()。所以接收方必须在这一条消息的处理过程中同步置前，
                // 否则等它回到自己的消息队列时授权已随本进程退出而失效 → 只会闪任务栏。
                AllowSetForegroundWindow(p.Id);
                SendMessage(p.MainWindowHandle, WM_COPYDATA, IntPtr.Zero, ref cds);
                return true;
            }
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(cds.lpData);
        }
    }

    /// <summary>检查 WebView2 运行时；缺失时给出明确提示（部分教学一体机没有预装）。</summary>
    private static bool EnsureWebView2Runtime()
    {
        try
        {
            var version = Microsoft.Web.WebView2.Core.CoreWebView2Environment
                .GetAvailableBrowserVersionString();
            return !string.IsNullOrWhiteSpace(version);
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex);
            MessageBox.Show(
                "Nova 需要「Microsoft Edge WebView2 运行时」才能显示网页，但这台电脑没有检测到它。\n\n" +
                "请让管理员安装微软官方的 WebView2 运行时（免费，装一次即可），然后重新打开 Nova。\n\n" +
                "下载地址：https://go.microsoft.com/fwlink/p/?LinkId=2124703",
                "缺少 WebView2 运行时", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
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
