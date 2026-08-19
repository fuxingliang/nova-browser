using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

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

    private long _totalBytes;
    private long _receivedBytes;
    private string _state = "下载中";
    private string _speedText = "";

    public long TotalBytes
    {
        get => _totalBytes;
        set { if (_totalBytes != value) { _totalBytes = value; OnChanged(nameof(TotalBytes)); OnChanged(nameof(ProgressPercent)); OnChanged(nameof(ProgressText)); } }
    }

    public long ReceivedBytes
    {
        get => _receivedBytes;
        set { if (_receivedBytes != value) { _receivedBytes = value; OnChanged(nameof(ReceivedBytes)); OnChanged(nameof(ProgressPercent)); OnChanged(nameof(ProgressText)); } }
    }

    public string State
    {
        get => _state;
        set { if (_state != value) { _state = value; OnChanged(nameof(State)); } }
    }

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

    private static readonly string HistoryFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nova", "downloads.json");

    private static DownloadWindow? _window;
    private static readonly System.Windows.Threading.DispatcherTimer SpeedTimer;

    static DownloadManager()
    {
        LoadHistory();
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
        try { item.Task?.Pause(); item.State = "暂停"; } catch { /* 已结束 */ }
    }

    public static void Resume(DownloadItem item)
    {
        // 暂停、失败均可续传（失败时 .part + 元数据保留，断点恢复）
        if (item.State is not ("暂停" or "失败")) return;
        try
        {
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
        try { item.Task?.Cancel(); item.State = "已取消"; } catch { item.State = "已取消"; }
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
        try
        {
            if (File.Exists(item.FilePath))
                Process.Start(new ProcessStartInfo(item.FilePath) { UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>清除已结束的记录（下载中/暂停的保留）。</summary>
    public static void ClearFinished()
    {
        var finished = Items.Where(i => i.State is "已完成" or "已取消" or "失败").ToList();
        foreach (var f in finished) Items.Remove(f);
        Persist();
    }

    public static void OpenWindow()
    {
        if (_window is { IsVisible: true })
        {
            _window.Activate();
            return;
        }
        _window = new DownloadWindow();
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
            foreach (var item in list) Items.Add(item);
        }
        catch { /* 历史损坏则忽略 */ }
    }

    /// <summary>同名文件自动加编号（a.txt → a (1).txt），避免覆盖。</summary>
    private static string UniqueDownloadPath(string path)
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
