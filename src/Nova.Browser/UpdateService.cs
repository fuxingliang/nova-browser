using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Nova.Browser;

/// <summary>服务器下发的发布信息（来自校园服务器 /api/nova/update）。</summary>
public sealed class UpdateInfo
{
    public string Version { get; set; } = "";
    /// <summary>全量安装包地址（已解析为绝对地址）。</summary>
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long? Size { get; set; }
    /// <summary>增量补丁地址（第二阶段使用；本期只做全量）。</summary>
    public string PatchUrl { get; set; } = "";
    public string PatchSha256 { get; set; } = "";
    public long? PatchSize { get; set; }
    public string BaseVersion { get; set; } = "";
    public string Notes { get; set; } = "";
    /// <summary>最低支持版本；当前版本低于它则强制升级。</summary>
    public string MinSupported { get; set; } = "";
    public bool Mandatory { get; set; }
    public string PublishedAt { get; set; } = "";

    /// <summary>人类可读的安装包大小（如 "55.4 MB"）。</summary>
    public string SizeText => Size is { } s && s > 0
        ? (s >= 1024 * 1024 ? $"{s / 1024.0 / 1024.0:0.0} MB" : $"{s / 1024.0:0} KB")
        : "";
}

/// <summary>发布清单里的一个文件（来自 /api/update/file/manifests/&lt;版本&gt;.json）。</summary>
public sealed class ManifestFile
{
    public string Path { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
}

/// <summary>清单更新计划：需下载的文件、需删除的相对路径、预计下载字节数。</summary>
public sealed class BlobUpdatePlan
{
    public System.Collections.Generic.List<ManifestFile> ToDownload { get; } = new();
    public System.Collections.Generic.List<string> ToDelete { get; } = new();
    public long DownloadBytes { get; set; }

    public bool IsEmpty => ToDownload.Count == 0 && ToDelete.Count == 0;
    public string DownloadSizeText => DownloadBytes >= 1024 * 1024
        ? $"{DownloadBytes / 1024.0 / 1024.0:0.0} MB"
        : $"{DownloadBytes / 1024.0:0} KB";
}

/// <summary>
/// 应用更新：走校园服务器（复用 <see cref="CampusTls"/> 指纹校验 HTTPS）。
/// 更新元数据是公开的（`/api/nova/update` **不要求登录**）——否则未登录/会话过期的用户永远升不了级。
/// 本期为「全量更新」：下载安装包 → 校验 SHA-256 → 静默运行安装器（安装器会保留 data 目录）。
/// </summary>
public static class UpdateService
{
    /// <summary>当前程序版本（三段落，如 1.0.0）。</summary>
    public static string CurrentVersion =>
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>
    /// 向服务器查询最新版本。返回 (UpdateInfo, 错误码)；无更新时 info 为 null 且错误为空。
    /// **不要求登录**：只依赖已保存的服务器地址；有会话时顺带带上 Bearer，服务端不把它当门槛。
    /// </summary>
    public static async Task<(UpdateInfo? Info, string Error)> CheckAsync(CampusAuth auth, CancellationToken ct)
    {
        var baseUrl = (auth.ServerBase ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0) return (null, "no_server");

        var url = baseUrl + "/api/nova/update?platform=win-x64&current=" + Uri.EscapeDataString(CurrentVersion);
        try
        {
            using var http = CampusTls.CreateHttpClient(TimeSpan.FromSeconds(20));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (auth.IsLoggedIn && auth.Token.Length > 0)
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", auth.Token);
            using var resp = await http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) return (null, "http_" + (int)resp.StatusCode);

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
                return (null, root.TryGetProperty("error", out var e) ? (e.GetString() ?? "unknown") : "unknown");

            var info = new UpdateInfo
            {
                Version = Str(root, "version"),
                Sha256 = Str(root, "sha256"),
                PatchSha256 = Str(root, "patch_sha256"),
                BaseVersion = Str(root, "base_version"),
                Notes = Str(root, "notes"),
                MinSupported = Str(root, "min_supported"),
                PublishedAt = Str(root, "published_at"),
                Url = ResolveUrl(baseUrl, Str(root, "url")),
                PatchUrl = ResolveUrl(baseUrl, Str(root, "patch_url")),
                Size = Num(root, "size"),
                PatchSize = Num(root, "patch_size"),
            };
            if (root.TryGetProperty("mandatory", out var mEl) && mEl.ValueKind == JsonValueKind.True) info.Mandatory = true;

            if (info.Version.Length == 0) return (null, "no_release");
            if (!IsNewer(info.Version, CurrentVersion)) return (null, "");   // 已是最新
            return (info, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (null, "network:" + ex.GetBaseException().Message); }
    }

    /// <summary>服务器相对地址（/update/file/xxx）补全为绝对地址；已是 http(s) 则原样返回。</summary>
    private static string ResolveUrl(string baseUrl, string url)
    {
        var u = (url ?? "").Trim();
        if (u.Length == 0) return "";
        if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return u;
        return u.StartsWith("/") ? baseUrl + u : baseUrl + "/" + u;
    }

    /// <summary>把安装包下载到本地并校验 SHA-256。progress 回调报告 0–100（未知总长时不回调）。</summary>
    public static async Task<(bool Ok, string Error, string FilePath)> DownloadAsync(
        string url, string expectedSha256, string destFile, Action<double>? progress, CancellationToken ct)
    {
        try
        {
            using var http = CampusTls.CreateHttpClient(TimeSpan.FromMinutes(30));
            var (ok, err, _) = await DownloadToFileAsync(http, url, expectedSha256, destFile,
                (read, total) => { if (total > 0) progress?.Invoke(read * 100.0 / total); }, ct);
            return ok ? (true, "", destFile) : (false, "下载失败：" + err, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (false, "下载失败：" + ex.GetBaseException().Message, ""); }
    }

    /// <summary>流式下载并校验 SHA-256（全量与 blob 下载共用）。onProgress(read,total)，total 未知时为 -1。</summary>
    private static async Task<(bool Ok, string Error, long Total)> DownloadToFileAsync(
        HttpClient http, string url, string expectedSha256, string destFile, Action<long, long>? onProgress, CancellationToken ct)
    {
        try
        {
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return (false, $"HTTP {(int)resp.StatusCode}", -1);
            var total = resp.Content.Headers.ContentLength ?? -1;

            var dir = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            await using (var fs = File.Create(destFile))
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            {
                var buf = new byte[81920];
                long read = 0;
                int n;
                using var sha = SHA256.Create();
                while ((n = await src.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, n), ct);
                    sha.TransformBlock(buf, 0, n, null, 0);
                    read += n;
                    onProgress?.Invoke(read, total);
                }
                sha.TransformFinalBlock([], 0, 0);
                var hex = Convert.ToHexString(sha.Hash ?? []);
                if (expectedSha256.Length > 0 && !hex.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                    return (false, "校验失败：文件哈希与发布清单不一致（下载损坏或被篡改）", read);
                return (true, "", read);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (false, ex.GetBaseException().Message, -1); }
    }

    /// <summary>下载目录（安装包临时存放）。</summary>
    public static string UpdateTempDir => Path.Combine(App.TempDir, "update");

    /// <summary>启动已下载的安装器（静默模式）并返回；调用方随即退出本进程交给安装器。</summary>
    public static void LaunchInstaller(string setupPath)
    {
        Process.Start(new ProcessStartInfo(setupPath)
        {
            UseShellExecute = true,
            Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
            WorkingDirectory = Path.GetDirectoryName(setupPath) ?? App.TempDir,
        });
    }

    /// <summary>
    /// 把 Windows「应用和功能」里为本程序登记的版本号同步为当前版本。
    /// 增量更新只替换程序文件，不会更新 Inno 写在注册表 Uninstall 项里的 DisplayVersion，
    /// 导致该处版本号滞后；此处按 InstallLocation 找到本程序的卸载项并补齐。
    /// 仅对「安装版」有意义（安装目录下有 unins000.exe），且只在版本不一致时写入。
    /// </summary>
    public static void SyncUninstallDisplayVersion()
    {
        try
        {
            var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            const string uninstallPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                {
                    try
                    {
                        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                        using var uninstall = baseKey.OpenSubKey(uninstallPath);
                        if (uninstall is null) continue;
                        foreach (var sub in uninstall.GetSubKeyNames())
                        {
                            using var key = uninstall.OpenSubKey(sub);   // 只读扫描（避免对无关项做可写打开）
                            if (key is null) continue;
                            if (key.GetValue("InstallLocation") is not string loc || loc.Length == 0) continue;
                            if (!string.Equals(loc.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                                    appDir, StringComparison.OrdinalIgnoreCase)) continue;

                            if (string.Equals(key.GetValue("DisplayVersion") as string, CurrentVersion, StringComparison.Ordinal))
                                return;   // 已一致
                            using var writable = uninstall.OpenSubKey(sub, writable: true);
                            writable?.SetValue("DisplayVersion", CurrentVersion, RegistryValueKind.String);
                            return;
                        }
                    }
                    catch { /* 无权限（如非管理员访问 HKLM）或其它：忽略 */ }
                }
            }
        }
        catch { /* 纯展示信息，失败不影响使用 */ }
    }

    /// <summary>版本比较：a 是否比 b 新（按数字段比较，如 1.10.0 &gt; 1.9.0）。</summary>
    public static bool IsNewer(string a, string b)
    {
        var ta = VerTuple(a);
        var tb = VerTuple(b);
        var n = Math.Max(ta.Length, tb.Length);
        for (var i = 0; i < n; i++)
        {
            var x = i < ta.Length ? ta[i] : 0;
            var y = i < tb.Length ? tb[i] : 0;
            if (x != y) return x > y;
        }
        return false;
    }

    private static int[] VerTuple(string v)
    {
        var parts = (v ?? "").Split('.', StringSplitOptions.RemoveEmptyEntries);
        var list = new System.Collections.Generic.List<int>();
        foreach (var p in parts)
        {
            var digits = new string(p.TakeWhile(char.IsDigit).ToArray());
            list.Add(int.TryParse(digits, out var d) ? d : 0);
        }
        return list.Count == 0 ? [0] : list.ToArray();
    }

    // ==================== 增量更新（文件级补丁） ====================
    //
    // 服务端约定：patch_url 指向一个 ZIP，base_version 指明它由哪个版本升级而来。
    // ZIP 结构：
    //   payload/...        改动/新增的文件（保持相对路径）
    //   nova-patch.json    { from, to, files:[{path,sha256,size}], delete:[...] }（供人查阅）
    //   deletes.txt        每行一个“需删除的相对路径”
    // 应用：下载→校验 SHA-256→解压→写一个落地器(apply-update.cmd)→退出 Nova→落地器等旧进程退出后
    //      robocopy 覆盖 + 删旧文件 + 重启 Nova。这样避免“运行中自覆盖 exe”。

    /// <summary>该更新是否可用增量补丁（补丁存在且基线正是当前版本）。</summary>
    public static bool CanUsePatch(UpdateInfo info) =>
        info.PatchUrl.Length > 0
        && info.BaseVersion.Length > 0
        && string.Equals(info.BaseVersion, CurrentVersion, StringComparison.OrdinalIgnoreCase);

    /// <summary>是否优先用增量补丁：基线匹配，且补丁明显小于整包（大小未知时也倾向补丁）。</summary>
    public static bool PreferPatch(UpdateInfo info)
    {
        if (!CanUsePatch(info)) return false;
        if (info.PatchSize is not { } ps || ps <= 0) return true;
        if (info.Size is not { } full || full <= 0) return true;
        return ps < full;
    }

    /// <summary>
    /// 下载并准备增量补丁，成功则启动落地器（调用方随后应 <c>Application.Current.Shutdown()</c>）。
    /// 返回 (是否成功, 错误说明)；失败时调用方可回退到全量安装。
    /// </summary>
    public static async Task<(bool Ok, string Error)> ApplyPatchAsync(
        UpdateInfo info, Action<double>? progress, CancellationToken ct)
    {
        var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!IsWritable(appDir))
            return (false, "安装目录不可写（可能装在 Program Files），改用完整安装包更新。");

        var zip = Path.Combine(UpdateTempDir, $"NovaPatch-{info.BaseVersion}-to-{info.Version}.zip");
        var (ok, err, _) = await DownloadAsync(info.PatchUrl, info.PatchSha256, zip, progress, ct);
        if (!ok) return (false, err);

        var extractDir = Path.Combine(UpdateTempDir, "patch-extract");
        try
        {
            if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
            ZipFile.ExtractToDirectory(zip, extractDir, overwriteFiles: true);
        }
        catch (Exception ex) { return (false, "补丁解压失败：" + ex.GetBaseException().Message); }

        var payload = Path.Combine(extractDir, "payload");
        if (!Directory.Exists(payload)) return (false, "补丁包缺少 payload 目录（可能不是增量补丁）。");

        var deletes = Path.Combine(extractDir, "deletes.txt");
        var cmdPath = Path.Combine(UpdateTempDir, "apply-update.cmd");
        try
        {
            File.WriteAllText(cmdPath, BuildApplierScript(appDir, payload, deletes, Environment.ProcessId),
                new UTF8Encoding(false));
        }
        catch (Exception ex) { return (false, "落地脚本写入失败：" + ex.GetBaseException().Message); }

        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{cmdPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = UpdateTempDir,
            });
        }
        catch (Exception ex) { return (false, "启动落地程序失败：" + ex.GetBaseException().Message); }

        return (true, "");
    }

    // ==================== 清单 + 内容寻址 blob：通用增量 & 完整性修复 ====================
    //
    // 服务器约定（复用现有 /api/update/file/ 静态接口，服务端零改动）：
    //   /api/update/file/manifests/<版本>.json   发布清单 { version, files:[{path,sha256,size}] }
    //   /api/update/file/blobs/<sha256>           按内容寻址的文件内容（跨版本去重、只存一份）
    // 客户端：拉目标版本清单 → 比对本地文件哈希 → 只下载不一致/缺失的文件 → 落地器覆盖（升级时并删多余）。
    // 因为清单带全部文件哈希，从**任意旧版本**都能一步到最新；同一套逻辑即「验证并修复」。

    /// <summary>拉取某版本的发布清单；取不到（未发布/网络失败）返回 null。</summary>
    public static async Task<List<ManifestFile>?> FetchManifestAsync(CampusAuth auth, string version, CancellationToken ct)
    {
        var baseUrl = (auth.ServerBase ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0 || string.IsNullOrWhiteSpace(version)) return null;
        var url = $"{baseUrl}/api/update/file/manifests/{Uri.EscapeDataString(version.Trim())}.json";
        try
        {
            using var http = CampusTls.CreateHttpClient(TimeSpan.FromSeconds(20));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (auth.IsLoggedIn) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", auth.Token);
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("files", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
            var list = new List<ManifestFile>();
            foreach (var e in arr.EnumerateArray())
            {
                var p = Str(e, "path");
                var h = Str(e, "sha256");
                if (p.Length == 0 || h.Length == 0 || p.Contains("..")) continue;
                list.Add(new ManifestFile { Path = p, Sha256 = h.ToLowerInvariant(), Size = Num(e, "size") ?? 0 });
            }
            return list.Count > 0 ? list : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    /// <summary>
    /// 规划更新/修复：比对本地文件与 <paramref name="targetVersion"/> 清单，算出需下载与需删除的文件。
    /// targetVersion == 当前版本 时即为「验证并修复」场景（不删除任何文件）。
    /// </summary>
    public static async Task<(BlobUpdatePlan? Plan, string Error)> PlanAsync(
        CampusAuth auth, string targetVersion, CancellationToken ct)
    {
        var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!IsWritable(appDir))
            return (null, "安装目录不可写（可能装在 Program Files），请改用完整安装包。");

        var target = await FetchManifestAsync(auth, targetVersion, ct);
        if (target is null) return (null, "no_manifest");

        var plan = new BlobUpdatePlan();
        // 本地文件哈希要读几百个文件（约 300 MB），放在 UI 线程上会把窗口卡住；
        // 这里整体丢到线程池并并行计算，界面仍可绘制（「正在校验本地文件…」不会定格）。
        var changed = await Task.Run(() =>
        {
            var list = new System.Collections.Concurrent.ConcurrentBag<ManifestFile>();
            var options = new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = 4,
            };
            Parallel.ForEach(target, options, f =>
            {
                var full = Path.Combine(appDir, f.Path.Replace('/', Path.DirectorySeparatorChar));
                var localHash = TryHashFile(full);
                if (localHash is null || !string.Equals(localHash, f.Sha256, StringComparison.OrdinalIgnoreCase))
                    list.Add(f);
            });
            return list.ToList();
        }, ct);

        foreach (var f in changed)
        {
            plan.ToDownload.Add(f);
            plan.DownloadBytes += f.Size;
        }

        // 仅"升级"场景删除旧版本多出的文件；同版本（修复）不删任何东西，避免误删 data 等非清单文件
        if (!string.Equals(targetVersion.Trim(), CurrentVersion, StringComparison.OrdinalIgnoreCase))
        {
            var current = await FetchManifestAsync(auth, CurrentVersion, ct);
            if (current is not null)
            {
                var keep = new HashSet<string>(target.Select(x => x.Path), StringComparer.OrdinalIgnoreCase);
                foreach (var c in current)
                    if (!keep.Contains(c.Path)) plan.ToDelete.Add(c.Path);
            }
        }
        return (plan, "");
    }

    /// <summary>
    /// 执行：把计划内需要的 blob 下到暂存目录并校验 → 生成落地器（复用 apply-update.cmd）并启动。
    /// 成功后调用方应 <c>Application.Current.Shutdown()</c>，由落地器覆盖文件并重启 Nova。
    /// </summary>
    public static async Task<(bool Ok, string Error)> ApplyAsync(
        CampusAuth auth, BlobUpdatePlan plan, Action<string>? status, Action<double>? progress, CancellationToken ct)
    {
        var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var baseUrl = (auth.ServerBase ?? "").Trim().TrimEnd('/');
        var stage = Path.Combine(UpdateTempDir, "blob-stage");
        try
        {
            // 上次失败可能留下很大的暂存目录；删除也别放在 UI 线程上
            await Task.Run(() =>
            {
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
                Directory.CreateDirectory(stage);
            }, ct);
        }
        catch (Exception ex) { return (false, "准备暂存目录失败：" + ex.GetBaseException().Message); }

        var total = Math.Max(1, plan.DownloadBytes);
        long done = 0;
        try
        {
            using var http = CampusTls.CreateHttpClient(TimeSpan.FromMinutes(30));
            foreach (var f in plan.ToDownload)
            {
                ct.ThrowIfCancellationRequested();
                status?.Invoke($"下载 {f.Path}");
                var url = $"{baseUrl}/api/update/file/blobs/{f.Sha256}";
                var dest = Path.Combine(stage, f.Path.Replace('/', Path.DirectorySeparatorChar));
                var (ok, err, _) = await DownloadToFileAsync(http, url, f.Sha256, dest,
                    (read, _) => progress?.Invoke(Math.Min(100.0, (done + read) * 100.0 / total)), ct);
                if (!ok) return (false, $"下载 {f.Path} 失败：{err}");
                done += f.Size;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (false, "下载失败：" + ex.GetBaseException().Message); }

        var deletesFile = Path.Combine(UpdateTempDir, "blob-deletes.txt");
        try { File.WriteAllText(deletesFile, string.Join("\n", plan.ToDelete), new UTF8Encoding(false)); }
        catch (Exception ex) { return (false, "写入删除清单失败：" + ex.GetBaseException().Message); }

        try
        {
            var cmdPath = Path.Combine(UpdateTempDir, "apply-update.cmd");
            File.WriteAllText(cmdPath, BuildApplierScript(appDir, stage, deletesFile, Environment.ProcessId),
                new UTF8Encoding(false));
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{cmdPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = UpdateTempDir,
            });
        }
        catch (Exception ex) { return (false, "启动落地程序失败：" + ex.GetBaseException().Message); }

        return (true, "");
    }

    /// <summary>计算文件 SHA-256；不存在或读失败返回 null。</summary>
    private static string? TryHashFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var s = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
        }
        catch { return null; }
    }

    /// <summary>目录是否可写（落地器需覆盖该目录；Program Files 下普通权限不可写）。</summary>
    private static bool IsWritable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".nova-write-test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    /// <summary>生成落地器批处理：等旧进程退出 → robocopy 覆盖 → 删旧文件 → 重启 Nova。
    /// 隐藏窗口下不能用 timeout（需控制台）；用 ping 作延时。</summary>
    private static string BuildApplierScript(string appDir, string payload, string deletesFile, int pid)
    {
        const string tpl = """
@echo off
setlocal enableextensions
set "APP={APP}"
set "PAYLOAD={PAYLOAD}"
set "DEL={DEL}"
set "PID={PID}"
:wait
tasklist /FI "PID eq %PID%" 2>nul | find "%PID%" >nul
if not errorlevel 1 (
  ping -n 2 127.0.0.1 >nul
  goto wait
)
robocopy "%PAYLOAD%" "%APP%" /E /COPY:DAT /R:3 /W:1 /NFL /NDL /NJH /NJS /NP >nul
if exist "%DEL%" for /f "usebackq delims=" %%L in ("%DEL%") do del /f /q "%APP%\%%L" >nul 2>nul
start "" "%APP%\Nova.exe"
endlocal
""";
        return tpl
            .Replace("{APP}", appDir)
            .Replace("{PAYLOAD}", payload)
            .Replace("{DEL}", deletesFile)
            .Replace("{PID}", pid.ToString());
    }

    private static string Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

    private static long? Num(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetInt64();
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var n)) return n;
        return null;
    }
}
