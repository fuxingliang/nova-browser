using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Windows;
using System.Windows.Data;
using Microsoft.Web.WebView2.Core;

namespace Nova.Browser;

/// <summary>一条下载记录（实时进度 + 状态 + 自研引擎句柄）。</summary>
public sealed class DownloadItem : INotifyPropertyChanged
{
    public string FileName { get; init; } = "";
    public string FilePath { get; init; } = "";
    public string Url { get; init; } = "";
    public DateTime StartedAt { get; init; }
    public bool Cancelled { get; set; }

    /// <summary>自研下载引擎任务（暂停/继续/取消用）；持久化时忽略。</summary>
    [JsonIgnore]
    public DownloadTask? Task { get; set; }

    /// <summary>内核原生下载操作（blob:/data: 用）；暂停/继续/取消直接转发给内核。</summary>
    [JsonIgnore]
    public CoreWebView2DownloadOperation? NativeOp { get; set; }

    private long _totalBytes;
    private long _receivedBytes;
    private string _state = "下载中";
    private string _speedText = "";
    private bool _fileMissing;

    public long TotalBytes
    {
        get => _totalBytes;
        set { if (_totalBytes != value) { _totalBytes = value; OnChanged(nameof(TotalBytes)); OnChanged(nameof(ProgressPercent)); OnChanged(nameof(ProgressText)); OnChanged(nameof(DetailText)); } }
    }

    public long ReceivedBytes
    {
        get => _receivedBytes;
        set { if (_receivedBytes != value) { _receivedBytes = value; OnChanged(nameof(ReceivedBytes)); OnChanged(nameof(ProgressPercent)); OnChanged(nameof(ProgressText)); OnChanged(nameof(DetailText)); } }
    }

    public string State
    {
        get => _state;
        set { if (_state != value) { _state = value; OnChanged(nameof(State)); OnChanged(nameof(DetailText)); OnChanged(nameof(DateText)); } }
    }

    /// <summary>磁盘上的文件是否缺失（手动删除/移动后标记；仅对"已完成"有效，UI 据此隐藏"打开"并提示）。</summary>
    public bool FileMissing
    {
        get => _fileMissing;
        set { if (_fileMissing != value) { _fileMissing = value; OnChanged(nameof(FileMissing)); OnChanged(nameof(DetailText)); } }
    }

    /// <summary>下载开始时间（列表按此倒序；UI 显示"MM-dd HH:mm"，跨年的加年份）。</summary>
    public string StartedAtText => DateTime.Now.Year == StartedAt.Year
        ? StartedAt.ToString("MM-dd HH:mm")
        : StartedAt.ToString("yyyy-MM-dd HH:mm");

    /// <summary>"已完成/已取消"行的日期片段（含分隔符，如 "· 09-06 14:32"；其余状态为空）。</summary>
    public string DateText => State is "已完成" or "已取消" ? $" · {StartedAtText}" : "";

    /// <summary>是否保存到 WSL 共享路径（\\wsl.localhost\ / \\wsl$\）；UI 据此显示徽标。FilePath 为 init 只读，无需 INPC。</summary>
    public bool IsWsl => AppSettings.IsWslPath(FilePath);

    /// <summary>实时速度文本（如 "3.2 MB/s"），下载中每 1 秒刷新。</summary>
    public string SpeedText
    {
        get => _speedText;
        set { if (_speedText != value) { _speedText = value; OnChanged(nameof(SpeedText)); } }
    }

    public double ProgressPercent => TotalBytes > 0 ? Math.Min(100, ReceivedBytes * 100.0 / TotalBytes) : 0;

    public string ProgressText => TotalBytes > 0
        ? $"{FormatBytes(ReceivedBytes)} / {FormatBytes(TotalBytes)}"
        : $"{FormatBytes(ReceivedBytes)}…";

    /// <summary>
    /// 状态行细节文本（按状态自适应，避免已完成时 "x / x" 冗余）：
    /// 下载中/暂停 = "63% · 1.2 / 1.9 GB"；已完成 = "15.75 GB"（文件缺失时提示 ⚠）；已取消 = 已接收量；失败 = ""。
    /// </summary>
    public string DetailText => State switch
    {
        "下载中" or "暂停" => TotalBytes > 0
            ? $"{ProgressPercent:0}% · {FormatBytes(ReceivedBytes)} / {FormatBytes(TotalBytes)}"
            : FormatBytes(ReceivedBytes),
        "已完成" => FileMissing ? $"⚠ 文件缺失（{FormatBytes(TotalBytes)}）" : FormatBytes(TotalBytes),
        "已取消" => TotalBytes > 0 ? $"已接收 {FormatBytes(ReceivedBytes)} / {FormatBytes(TotalBytes)}"
                                   : $"已接收 {FormatBytes(ReceivedBytes)}",
        _ => "", // 失败等：无有效细节
    };

    public static string FormatBytes(long b)
    {
        if (b < 1024) return $"{b} B";
        if (b < 1024 * 1024) return $"{b / 1024.0:0.#} KB";
        if (b < 1024L * 1024 * 1024) return $"{b / (1024.0 * 1024):0.##} MB";
        return $"{b / (1024.0 * 1024 * 1024):0.##} GB";
    }

    /// <summary>字节/秒 → 可读速度文本。</summary>
    public static string FormatSpeed(long bps)
    {
        if (bps < 1024) return $"{bps} B/s";
        if (bps < 1024 * 1024) return $"{bps / 1024.0:0.#} KB/s";
        if (bps < 1024L * 1024 * 1024) return $"{bps / (1024.0 * 1024):0.##} MB/s";
        return $"{bps / (1024.0 * 1024 * 1024):0.##} GB/s";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 下载管理器：接管浏览器下载，转交自研多线程分段引擎（DownloadTask），
/// 维护实时列表 + 历史持久化（%LocalAppData%\Nova\downloads.json），
/// 提供暂停/继续/取消/打开文件夹等操作。
/// </summary>
public static class DownloadManager
{
    public static ObservableCollection<DownloadItem> Items { get; } = new();

    /// <summary>绑定用的排序视图：按开始时间倒序，后下载的在上、先下载的在下。</summary>
    public static ICollectionView SortedItems { get; private set; } = null!;

    private static readonly string HistoryFile = Path.Combine(App.DataRoot, "downloads.json");

    private static DownloadWindow? _window;
    private static readonly System.Windows.Threading.DispatcherTimer SpeedTimer;

    static DownloadManager()
    {
        LoadHistory();
        // 排序视图：新下载置顶（StartedAt 越大越靠上），增删自动重排
        SortedItems = CollectionViewSource.GetDefaultView(Items);
        SortedItems.SortDescriptions.Add(
            new SortDescription(nameof(DownloadItem.StartedAt), ListSortDirection.Descending));
        // 每 1 秒刷新所有"下载中"任务的速度文本
        SpeedTimer = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromSeconds(1) };
        SpeedTimer.Tick += (_, _) => RefreshSpeeds();
        SpeedTimer.Start();
    }

    /// <summary>启动自研下载任务（新下载或续传，自动判断）。</summary>
    public static void Start(string url, string path, int maxSegments = 4, string? cookieHeader = null, string? referer = null)
    {
        // WSL 目标路径预检：发行版未运行时提前给出明确提示，而不是下载中报含糊 IO 错误
        var wslErr = AppSettings.CheckWslPath(path);
        if (wslErr != null)
        {
            Application.Current?.Dispatcher.Invoke(() =>
                MessageBox.Show(wslErr, "下载目录不可用", MessageBoxButton.OK, MessageBoxImage.Warning));
            return;
        }
        // 同名已存在 → 自动编号，避免覆盖
        path = UniqueDownloadPath(path);
        var task = new DownloadTask(url, path, maxSegments, cookieHeader, referer);

        var item = new DownloadItem
        {
            FileName = Path.GetFileName(path),
            FilePath = path,
            Url = url,
            StartedAt = DateTime.Now,
            TotalBytes = Math.Max(0, task.TotalBytes),
            Task = task,
        };
        Items.Add(item);

        _ = RunTaskAsync(item, task);
        OpenWindow();
    }

    private static async System.Threading.Tasks.Task RunTaskAsync(DownloadItem item, DownloadTask task)
    {
        try
        {
            await task.RunAsync();
        }
        catch { /* 引擎内部已标记状态 */ }

        // 引擎结束后同步最终状态（在 UI 线程）
        Application.Current?.Dispatcher.Invoke(() =>
        {
            item.TotalBytes = Math.Max(0, task.TotalBytes);
            item.ReceivedBytes = Math.Max(0, task.ReceivedBytes);
            item.State = task.State switch
            {
                "已完成" => "已完成",
                "已取消" => "已取消",
                "暂停" => "暂停",
                "失败" => "失败",
                _ => "下载中",
            };
            if (item.State == "下载中" && item.TotalBytes > 0 && item.ReceivedBytes >= item.TotalBytes)
                item.State = "已完成";
            item.SpeedText = "";
            Persist();
        });
    }

    /// <summary>
    /// 接管 WebView2 原生下载（blob: / data: 等自研引擎无法发 HTTP 请求的地址）：
    /// 内核照常下载，但隐藏默认下载 UI。调用方会在 DownloadStarting 里把
    /// e.ResultFilePath 指向目标路径，让内核直接写到老师选定的位置；若内核仍落在
    /// 默认下载目录，则在此处兜底搬移。
    /// </summary>
    public static void AttachNative(CoreWebView2DownloadOperation op, string targetPath)
    {
        targetPath = UniqueDownloadPath(targetPath);
        var item = new DownloadItem
        {
            FileName = Path.GetFileName(targetPath),
            FilePath = targetPath,
            Url = op.Uri,
            StartedAt = DateTime.Now,
            // 内核在开始后才给出总大小，先置 0；进度轮询会补上
            TotalBytes = Clamp(op.TotalBytesToReceive ?? 0),
            NativeOp = op,
        };
        Items.Add(item);

        static long Clamp(ulong v) => v > long.MaxValue ? long.MaxValue : (long)v;

        // 不用 BytesReceivedChanged：内核按块触发，大文件一秒可达上千次，
        // 每次回调 + 属性通知会把 UI 线程刷爆（表现为鼠标卡顿）。
        // 改为 400ms 轮询一次，进度仍然流畅。
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(400),
        };
        timer.Tick += (_, _) => UpdateProgress();
        timer.Start();

        void UpdateProgress()
        {
            item.TotalBytes = Clamp(op.TotalBytesToReceive ?? 0);
            item.ReceivedBytes = Math.Max(0, op.BytesReceived);
            // 暂停时内核仍报 InProgress，不要把手动暂停覆盖成“下载中”
            if (op.State == CoreWebView2DownloadState.InProgress && item.State != "暂停")
                item.State = "下载中";
        }

        var finished = false;
        async void OnStateChanged(object? sender, object e)
        {
            if (op.State == CoreWebView2DownloadState.InProgress)
            {
                UpdateProgress();
                return;
            }
            if (finished) return;
            finished = true;
            timer.Stop();
            if (op.State == CoreWebView2DownloadState.Interrupted || item.Cancelled)
            {
                item.State = item.Cancelled ? "已取消" : "失败";
                TryDeleteTemp();
                Persist();
                return;
            }

            item.TotalBytes = Clamp(op.TotalBytesToReceive ?? 0);
            item.ReceivedBytes = Math.Max(0, op.BytesReceived);
            // CoreWebView2DownloadOperation 只能在 UI 线程访问：先在 UI 线程取出保存路径，
            // 跨盘/跨 WSL 的搬移再丢到后台线程，避免完成回调时 UI 冻一下。
            // （直接在后台线程读 op.ResultFilePath 会抛 “members can only be accessed from the UI thread”，
            //   这正是此前 blob 下载（网页生成的 PDF 等）一律失败的原因。）
            var resultPath = op.ResultFilePath;
            var (ok, _) = await System.Threading.Tasks.Task.Run(() => MoveResult(resultPath));
            item.State = ok ? "已完成" : "失败";
            Persist();
        }

        void TryDeleteTemp()
        {
            try
            {
                var src = op.ResultFilePath;
                if (!string.IsNullOrEmpty(src) && File.Exists(src)) File.Delete(src);
            }
            catch { /* 内核会自行清理 */ }
        }

        (bool Ok, string Error) MoveResult(string src)
        {
            // src 由 UI 线程取出（CoreWebView2DownloadOperation 不能跨线程访问），这里只做文件 IO。
            // 内核 Completed 回调可能早于文件最终落盘：最多等约 10 秒再放弃。
            var lastError = "文件尚未就绪";
            for (var attempt = 0; attempt < 50; attempt++)
            {
                try
                {
                    if (!string.IsNullOrEmpty(src) && File.Exists(src))
                    {
                        if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(targetPath),
                                StringComparison.OrdinalIgnoreCase))
                            return (true, "");
                        var dir = Path.GetDirectoryName(targetPath);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        File.Move(src, targetPath, overwrite: true);
                        return (true, "");
                    }
                    // 内核已按 DownloadStarting 里设置的 ResultFilePath 直接写到目标位置
                    if (File.Exists(targetPath)) return (true, "");
                    lastError = "文件尚未就绪";
                }
                catch (Exception ex)
                {
                    lastError = ex.Message; // 被内核短暂占用：稍后重试
                }
                Thread.Sleep(200);
            }
            return (false, lastError);
        }

        op.StateChanged += OnStateChanged;
        UpdateProgress();
        OpenWindow();
    }

    /// <summary>刷新下载中任务的速度显示。</summary>
    private static void RefreshSpeeds()
    {
        foreach (var item in Items)
        {
            if (item.Task is { State: "下载中" })
            {
                item.TotalBytes = Math.Max(0, item.Task.TotalBytes);
                item.ReceivedBytes = Math.Max(0, item.Task.ReceivedBytes);
                item.SpeedText = DownloadItem.FormatSpeed(item.Task.SpeedBps);
            }
        }
    }

    public static void Pause(DownloadItem item)
    {
        if (item.State != "下载中") return;
        try
        {
            if (item.NativeOp is not null)
            {
                item.NativeOp.Pause();
                item.State = "暂停";
                return;
            }
            item.Task?.Pause();
            item.State = "暂停";
        }
        catch { /* 已结束 */ }
    }

    public static void Resume(DownloadItem item)
    {
        // 暂停、失败均可续传（失败时 .part + 元数据保留，断点恢复）
        if (item.State is not ("暂停" or "失败")) return;
        try
        {
            if (item.NativeOp is not null)
            {
                item.NativeOp.Resume();
                item.State = "下载中";
                return;
            }
            if (item.Task == null)
            {
                // 历史记录续传：无内存任务则重建
                if (!DownloadTask.HasPartialData(item.FilePath)) return;
                var task = new DownloadTask(item.Url, item.FilePath, AppSettings.DownloadSegments);
                item.Task = task;
                _ = RunTaskAsync(item, task);
            }
            else
            {
                item.State = "下载中";
                _ = RunTaskAsync(item, item.Task);
            }
        }
        catch { /* 已结束 */ }
    }

    public static void Cancel(DownloadItem item)
    {
        item.Cancelled = true;
        try
        {
            item.Task?.Cancel();
            item.NativeOp?.Cancel();
            item.State = "已取消";
        }
        catch { item.State = "已取消"; }
        Persist();
    }

    public static void OpenFolder(DownloadItem item)
    {
        try
        {
            var dir = Path.GetDirectoryName(item.FilePath) ?? "";
            if (File.Exists(item.FilePath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FilePath}\"") { UseShellExecute = true });
            else if (Directory.Exists(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch { }
    }

    public static void OpenFile(DownloadItem item)
    {
        if (!File.Exists(item.FilePath))
        {
            // 文件被手动删除/移动：标记缺失（UI 隐藏"打开"按钮）并给出明确提示，而非静默无反应
            if (item.State == "已完成") item.FileMissing = true;
            Application.Current?.Dispatcher.Invoke(() =>
                MessageBox.Show($"找不到已下载的文件：\n{item.FilePath}", "文件不存在",
                    MessageBoxButton.OK, MessageBoxImage.Warning));
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(item.FilePath) { UseShellExecute = true });
        }
        catch { /* 无关联程序等 */ }
    }

    /// <summary>删除已下载文件到回收站，并把记录从列表移除。</summary>
    public static void Delete(DownloadItem item)
    {
        try
        {
            if (File.Exists(item.FilePath))
                SendToRecycleBin(item.FilePath);
        }
        catch { /* 文件不存在或回收站失败，仍移除记录 */ }
        Items.Remove(item);
        Persist();
    }

    // ---- 发送到回收站（SHFileOperation + FOF_ALLOWUNDO）----
    private const uint FO_DELETE = 0x03;
    private const uint FOF_ALLOWUNDO = 0x40;
    private const uint FOF_SILENT = 0x04;
    private const uint FOF_NOCONFIRMATION = 0x10;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public uint fFlags;
        public int fAborted;
        public IntPtr fAny;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Auto)]
    private static extern int SHFileOperation(SHFILEOPSTRUCT fi);

    private static void SendToRecycleBin(string path)
    {
        // 路径必须以两个 NUL 结尾（API 要求以 \0\0 结束）
        var pFrom = Marshal.StringToHGlobalUni(path + "\0\0");
        try
        {
            var op = new SHFILEOPSTRUCT
            {
                wFunc = FO_DELETE,
                pFrom = pFrom,
                fFlags = FOF_ALLOWUNDO | FOF_SILENT | FOF_NOCONFIRMATION,
            };
            SHFileOperation(op);
        }
        finally
        {
            Marshal.FreeHGlobal(pFrom);
        }
    }

    /// <summary>清除已结束的记录（下载中/暂停的保留）；clearFailed=false 时只清"已完成"，true 时连同取消/失败一起。</summary>
    public static void ClearFinished(bool clearFailed = true)
    {
        var finished = Items.Where(i =>
            i.State is "已取消" or "失败" ? clearFailed : i.State == "已完成").ToList();
        foreach (var f in finished) Items.Remove(f);
        Persist();
    }

    public static void OpenWindow(Window? owner = null)
    {
        if (_window is { IsVisible: true })
        {
            _window.Activate();
            return;
        }
        _window = new DownloadWindow
        {
            // 归属到当前 Nova 窗口：关闭下载管理器后前台回到浏览器，而不是落到别的软件。
            Owner = owner
                ?? Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault(w => w.IsActive)
                ?? Application.Current?.MainWindow,
        };
        _window.Show();
    }

    private static void Persist()
    {
        try
        {
            var dir = Path.GetDirectoryName(HistoryFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var finished = Items.Where(i => i.State is "已完成" or "已取消" or "失败").ToList();
            File.WriteAllText(HistoryFile,
                JsonSerializer.Serialize(finished, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* 写失败下次再写 */ }
    }

    private static void LoadHistory()
    {
        try
        {
            if (!File.Exists(HistoryFile)) return;
            var list = JsonSerializer.Deserialize<System.Collections.Generic.List<DownloadItem>>(File.ReadAllText(HistoryFile));
            if (list == null) return;
            foreach (var item in list)
            {
                // "暂停"状态跨重启归一化：无 .part 断点数据则恢复不了，改标"失败"（UI 给重试/删除入口）
                if (item.State == "暂停" && !DownloadTask.HasPartialData(item.FilePath))
                    item.State = "失败";
                // 文件已不在磁盘（手动删了）：标记缺失，避免 UI 显示无效的"打开"按钮
                if (item.State == "已完成")
                    item.FileMissing = !File.Exists(item.FilePath);
                Items.Add(item);
            }
        }
        catch { /* 历史损坏则忽略 */ }
    }

    /// <summary>同名文件自动加编号（a.txt → a (1).txt），避免覆盖。</summary>
    public static string UniqueDownloadPath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var ext = Path.GetExtension(path);
        var stem = Path.GetFileNameWithoutExtension(path);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }
}
