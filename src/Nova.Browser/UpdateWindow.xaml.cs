using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 更新对话框：展示新版本信息与更新说明，提供「下载并安装」。
/// - 非模态：下载中可以最小化 Nova 去干别的，也可以随时点 × 取消（不再只能强关浏览器）。
/// - 强制升级（当前版本低于服务器最低支持版本）：隐藏「稍后」，但下载失败 / 取消时仍允许关闭。
/// - 进度：显示文件数、已下载 / 总大小、实时速度与预计剩余时间。
/// - 安装方式：下载到临时目录 → 校验 SHA-256 → 静默运行安装器 → 退出 Nova 交给安装器替换文件（安装器保留 data）。
/// </summary>
public partial class UpdateWindow : Window
{
    private readonly UpdateInfo _info;
    private readonly CampusAuth _auth;
    private readonly Window? _origin;      // 打开本窗口的窗口（可能是模态的「设置」）
    private bool _busy;
    private CancellationTokenSource? _cts;

    // 进度显示：只在 UI 线程访问
    private readonly DispatcherTimer _ticker = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private long _totalBytes;
    private long _doneBytes;
    private long _tickBytes;
    private DateTime _tickAt = DateTime.UtcNow;
    private double _speed;                  // 字节/秒（平滑后）

    public UpdateWindow(UpdateInfo info, CampusAuth auth, bool mandatory, Window owner)
    {
        InitializeComponent();
        _origin = owner;
        // 从「设置」里打开时挂到主窗口：设置窗口随后会被关掉（让主窗口可操作），
        // 若挂到设置窗口，它会跟着一起被关闭。
        var anchor = owner is SettingsWindow ? Application.Current.MainWindow : owner;
        if (anchor is not null && !ReferenceEquals(anchor, this)) Owner = anchor;
        _info = info;
        _auth = auth;

        HeadText.Text = mandatory ? "需要更新后才能继续使用" : "发现新版本";
        // 实际下载量取决于变更文件（清单增量），这里只给完整包大小作最坏情况参考
        var size = info.SizeText.Length > 0 ? $"　·　完整包 {info.SizeText}" : "";
        VersionText.Text = $"当前版本 {UpdateService.CurrentVersion}　→　新版本 {info.Version}{size}";
        NotesText.Text = info.Notes.Length > 0 ? info.Notes : "（本次发布未填写更新说明）";
        if (mandatory)
        {
            LaterButton.Visibility = Visibility.Collapsed;
            MandatoryHint.Text = $"你的版本过低（最低支持 {info.MinSupported}），请更新后使用。";
        }
        _ticker.Tick += (_, _) => UpdateDetail();
        Closed += (_, _) => { try { _cts?.Cancel(); } catch { /* 已释放 */ } _ticker.Stop(); };
    }

    private void LaterButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            CancelDownload();
            return;
        }
        AppSettings.SkippedUpdateVersion = _info.Version;
        AppSettings.Save();
        Close();
    }

    private async void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        InstallButton.IsEnabled = false;
        LaterButton.IsEnabled = true;
        LaterButton.Content = "取消";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        // 从「设置」里点进来时，设置窗口是模态的：先把它关掉，用户才能最小化 Nova 去干别的
        if (_origin is SettingsWindow settings)
        {
            try { settings.Close(); } catch { /* 已关闭 */ }
        }

        try
        {
            // 1) 清单 + 内容寻址 blob：与版本无关的通用增量（只下载变更文件）
            StatusText.Text = "正在校验本地文件并与服务器清单比对…";
            DetailText.Text = "";
            var (plan, planErr) = await UpdateService.PlanAsync(_auth, _info.Version, ct);
            if (plan is not null && !plan.IsEmpty)
            {
                BeginProgress($"需更新 {plan.ToDownload.Count} 个文件（共 {plan.DownloadSizeText}），开始下载…",
                    plan.DownloadBytes);
                var (bok, berr) = await UpdateService.ApplyAsync(_auth, plan,
                    s => Dispatcher.Invoke(() => StatusText.Text = s),
                    p => Dispatcher.Invoke(() => ReportPercent(p)),
                    ct);
                if (bok)
                {
                    FinishAndRestart("增量已就绪，正在应用更新…（Nova 将自动重启）");
                    Application.Current.Shutdown();
                    return;
                }
                StatusText.Text = $"清单增量不可用（{berr}），回退…";
                Progress.Value = 0;
            }
            else if (planErr.Length > 0 && planErr != "no_manifest")
            {
                StatusText.Text = $"清单增量不可用（{planErr}），回退…";
            }

            // 2) latest-1 补丁（次选）；失败回退全量
            if (UpdateService.PreferPatch(_info))
            {
                BeginProgress($"正在下载增量补丁（{_info.BaseVersion} → {_info.Version}）…",
                    _info.PatchSize ?? 0);
                var (pok, perr) = await UpdateService.ApplyPatchAsync(
                    _info, p => Dispatcher.Invoke(() => ReportPercent(p)), ct);
                if (pok)
                {
                    FinishAndRestart("补丁已就绪，正在应用更新…（Nova 将自动重启）");
                    Application.Current.Shutdown();
                    return;
                }
                StatusText.Text = $"增量补丁不可用（{perr}），改用完整安装包…";
                Progress.Value = 0;
            }

            // 3) 全量：下载安装包 → 校验 → 静默运行安装器
            var url = _info.Url.Length > 0 ? _info.Url : _info.PatchUrl;
            if (url.Length == 0)
            {
                StatusText.Text = "服务器未提供下载地址。";
                ResetAfterFailure();
                return;
            }
            var dest = Path.Combine(UpdateService.UpdateTempDir, $"NovaSetup-{_info.Version}.exe");

            BeginProgress($"正在下载完整安装包（{_info.SizeText}）…", _info.Size ?? 0);
            var (ok, err, path) = await UpdateService.DownloadAsync(
                url, _info.Sha256, dest,
                p => Dispatcher.Invoke(() => ReportPercent(p)),
                ct);
            if (!ok)
            {
                StatusText.Text = err;
                ResetAfterFailure();
                return;
            }

            FinishAndRestart("下载完成，正在启动安装程序…（Nova 将退出以完成更新）");
            UpdateService.LaunchInstaller(path);
            // 交给安装器：安装器会接管并替换文件；本进程退出以免占用文件
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消更新。可以稍后重试，或先继续使用当前版本。";
            ResetAfterFailure();
        }
        catch (Exception ex)
        {
            StatusText.Text = "更新失败：" + ex.GetBaseException().Message;
            ResetAfterFailure();
        }
    }

    private void FinishAndRestart(string status)
    {
        StopProgress();
        Progress.Value = 100;
        DetailText.Text = "";
        StatusText.Text = status;
        AppSettings.SkippedUpdateVersion = "";   // 已升级，清除"稍后"记录
        AppSettings.Save();
    }

    /// <summary>取消下载：正在进行的 HTTP 流会立刻中断，界面恢复可重试状态。</summary>
    private void CancelDownload()
    {
        try { _cts?.Cancel(); } catch { /* 已释放 */ }
        StatusText.Text = "正在取消…";
    }

    /// <summary>开始一段带总量可算的下载：重置进度与测速窗口。</summary>
    private void BeginProgress(string phase, long totalBytes)
    {
        _totalBytes = Math.Max(0, totalBytes);
        _doneBytes = 0;
        _tickBytes = 0;
        _speed = 0;
        _tickAt = DateTime.UtcNow;
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        StatusText.Text = phase;
        DetailText.Text = _totalBytes > 0 ? $"共 {Fmt(_totalBytes)}" : "";
        _ticker.Start();
    }

    /// <summary>服务层只给百分比；按本段总字节换回"已下载多少"，速度由定时器算。</summary>
    private void ReportPercent(double p)
    {
        Progress.Value = Math.Clamp(p, 0, 100);
        if (_totalBytes > 0) _doneBytes = (long)Math.Round(p / 100.0 * _totalBytes);
        UpdateDetail();
    }

    private void UpdateDetail()
    {
        var now = DateTime.UtcNow;
        var dt = (now - _tickAt).TotalSeconds;
        if (dt >= 0.2)
        {
            var inst = Math.Max(0, (_doneBytes - _tickBytes) / dt);
            // 轻微平滑，避免速度数字跳来跳去
            _speed = _speed <= 0 ? inst : _speed * 0.6 + inst * 0.4;
            _tickBytes = _doneBytes;
            _tickAt = now;
        }
        if (_totalBytes <= 0 && _doneBytes <= 0)
        {
            DetailText.Text = "";
            return;
        }
        var parts = new List<string>
        {
            _totalBytes > 0 ? $"已下载 {Fmt(_doneBytes)} / {Fmt(_totalBytes)}" : $"已下载 {Fmt(_doneBytes)}"
        };
        if (_speed >= 1024)
        {
            // MB/s 是字节，Mbps 是比特：换算后一起显示，避免把 4.2 MB/s 当成 4.2 Mbps
            parts.Add($"{Fmt((long)_speed)}/s（约 {_speed * 8 / 1_000_000:0.#} Mbps）");
            if (_totalBytes > _doneBytes)
                parts.Add($"预计还需 {FmtEta((_totalBytes - _doneBytes) / _speed)}");
        }
        DetailText.Text = string.Join("　·　", parts);
    }

    private static string Fmt(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1024.0 / 1024 / 1024:0.00} GB"
        : bytes >= 1024 * 1024
            ? $"{bytes / 1024.0 / 1024:0.0} MB"
            : $"{Math.Max(0, bytes) / 1024.0:0} KB";

    private static string FmtEta(double seconds)
    {
        if (seconds < 1) return "不到 1 秒";
        if (seconds < 60) return $"{Math.Ceiling(seconds):0} 秒";
        var m = (int)(seconds / 60);
        var s = (int)(seconds % 60);
        return m >= 60 ? $"{m / 60} 小时 {m % 60} 分" : $"{m} 分 {s:00} 秒";
    }

    private void StopProgress()
    {
        _ticker.Stop();
        Progress.Visibility = Visibility.Collapsed;
    }

    /// <summary>失败 / 取消后恢复按钮可点（允许重试）。</summary>
    private void ResetAfterFailure()
    {
        StopProgress();
        DetailText.Text = "";
        _busy = false;
        InstallButton.IsEnabled = true;
        LaterButton.Content = "稍后";
        LaterButton.IsEnabled = true;
        try { _cts?.Dispose(); } catch { /* 忽略 */ }
        _cts = null;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            // 下载中点 × 也应当有效：先取消下载，再关窗口（不再强迫用户强关 Nova）
            CancelDownload();
            Close();
            return;
        }
        Close();
    }
}
