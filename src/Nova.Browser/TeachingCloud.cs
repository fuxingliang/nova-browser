using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 教学资料云盘：<b>云端是唯一标准</b>，本机目录只是这台电脑的离线缓存（按校园账号分目录）。
/// <para>
/// 为什么这样设计（对齐希沃 / 坚果云的做法）：以前「本机为准 + 双向同步」时，
/// 同一账号下哪台电脑最后写入就上传哪份，文件名 / 目录各自为政，越同步越乱。
/// 现在只认云端的一份清单：每条记录有稳定身份 <c>file_id</c>（改名也不变）和版本号 <c>rev</c>，
/// 所有电脑看到的课件列表、名字、内容都来自同一条记录，永远不会出现两份。
/// </para>
/// <para>
/// 规则：
/// 1) 云端有、本机没有 / 本机版本旧 → 下载覆盖本机缓存（云端赢）；
/// 2) 本机改了（保存 / 标记）→ 带 <c>base_rev</c> 上传同一条记录（本次保存赢，只留一条）；
/// 3) 改名 / 移动 → 云端 <c>/nova/files/move</c> 改同一条记录的路径，其它电脑跟着改，名字不会分叉；
/// 4) 删除 → 云端按 <c>file_id</c> 删掉并记墓碑，其它电脑把本机那份移进回收站；
/// 5) 离线时改 / 删只记在本机索引里，下次同步补齐（部署在一体机上断网也能正常上课）。
/// </para>
/// </summary>
public static class TeachingCloud
{
    private const int MaxOne = 16 * 1024 * 1024;

    private static readonly HashSet<string> Exts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".json", ".pdf", ".docx", ".pptx",
        ".png", ".jpg", ".jpeg", ".svg", ".txt", ".csv",
    };

    private static readonly object Gate = new();
    private static readonly HashSet<string> Pending = new(StringComparer.OrdinalIgnoreCase);
    private static FileSystemWatcher? _watcher;
    private static Timer? _timer;
    private static DateTime _debounceAt;
    private static int _busy;
    /// <summary>正在把云端内容写进缓存：这期间的文件变动不算「本地修改」，不能回传。</summary>
    private static volatile bool _applying;
    /// <summary>账号切换计数：切换后旧账号的索引 / watcher / 队列立即作废。</summary>
    private static int _accountKey;
    /// <summary>当前缓存根对应的账号标记（u12 / local）；没变就只确保 watcher 在，不推倒重来。</summary>
    private static string _rootTag = "";

    // ══════════════════ 同步索引（file_id → 本机缓存状态）══════════════════

    private sealed class Entry
    {
        public string FileId { get; set; } = "";
        public string Path { get; set; } = "";
        public int Rev { get; set; }
        public long Size { get; set; }
        public long Mtime { get; set; }
        /// <summary>本机有新保存还没上传（下次同步带 base_rev 覆盖同一条记录）。</summary>
        public bool Dirty { get; set; }
        /// <summary>本机已删、云端还没删成功（下次同步补删）。</summary>
        public bool Deleted { get; set; }
    }

    private static Dictionary<string, Entry>? _index;   // key = file_id

    private static string AccountTag()
        => CampusAuth.Shared.IsLoggedIn && CampusAuth.Shared.UserNo > 0
            ? "u" + CampusAuth.Shared.UserNo
            : "local";

    private static string IndexPath => Path.Combine(App.DataRoot, "cloud", AccountTag() + ".sync.json");

    private static Dictionary<string, Entry> Index()
    {
        lock (Gate)
        {
            if (_index is not null) return _index;
            _index = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(IndexPath))
                {
                    var map = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(IndexPath));
                    if (map is not null)
                        foreach (var kv in map)
                            if (kv.Key.Length > 0 && kv.Value is not null) _index[kv.Key] = kv.Value;
                }
            }
            catch { /* 索引坏了就当第一次同步，按路径 + 内容重新认领 */ }
            return _index;
        }
    }

    private static void SaveIndex()
    {
        lock (Gate)
        {
            try
            {
                if (_index is null) return;
                Directory.CreateDirectory(Path.GetDirectoryName(IndexPath) ?? App.DataRoot);
                File.WriteAllText(IndexPath, JsonSerializer.Serialize(_index));
            }
            catch { /* 索引写不了不影响同步 */ }
        }
    }

    private static Entry? ById(string fileId)
    {
        if (fileId.Length == 0) return null;
        lock (Gate) return Index().TryGetValue(fileId, out var e) ? e : null;
    }

    private static Entry? ByPath(string rel)
    {
        if (rel.Length == 0) return null;
        lock (Gate)
        {
            foreach (var e in Index().Values)
                if (!e.Deleted && string.Equals(e.Path, rel, StringComparison.OrdinalIgnoreCase))
                    return e;
        }
        return null;
    }

    private static List<Entry> Snapshot()
    {
        lock (Gate) return Index().Values.ToList();
    }

    private static void RemoveEntry(string fileId)
    {
        if (fileId.Length == 0) return;
        lock (Gate) Index().Remove(fileId);
    }

    /// <summary>索引里的 key：正常记录用 file_id；「按路径待删」的临时记录用 path:。</summary>
    private static string KeyOf(Entry e) => e.FileId.Length > 0 ? e.FileId : "path:" + e.Path;

    /// <summary>
    /// 记一条「这个路径要删」的本机意图：没登录 / 断网时删掉的文件，
    /// 下次同步先按路径把云端那条删掉，否则它会被当成「云端有、本机没有」又拉回来。
    /// </summary>
    private static void EnsurePathDeleted(string rel)
    {
        if (rel.Length == 0) return;
        lock (Gate)
        {
            var idx = Index();
            var key = "path:" + rel;
            if (!idx.TryGetValue(key, out var e))
                idx[key] = e = new Entry { FileId = "", Path = rel };
            e.Deleted = true;
        }
        SaveIndex();
    }

    /// <summary>同一路径换了身份（重新生成 / 覆盖后云端给了新的 file_id）：清掉旧身份。</summary>
    private static void ForgetPathEntries(string rel, string keepId)
    {
        lock (Gate)
        {
            var idx = Index();
            foreach (var key in idx.Where(kv =>
                         !string.Equals(kv.Key, keepId, StringComparison.OrdinalIgnoreCase)
                         && string.Equals(kv.Value.Path, rel, StringComparison.OrdinalIgnoreCase))
                     .Select(kv => kv.Key).ToList())
                idx.Remove(key);
        }
    }

    /// <summary>最近一次同步结果（教学工作台底部显示）。</summary>
    public static string LastStatus { get; private set; } = "尚未同步";

    /// <summary>同步状态变化（在后台线程触发，订阅方需自己切回 UI 线程）。</summary>
    public static event Action? StatusChanged;

    // ══════════════════ 启动 / 账号切换 ══════════════════

    public static void Start()
    {
        if (_watcher is not null) return;
        _rootTag = AccountTag();
        try
        {
            var root = AppSettings.GetLessonFolder();
            var w = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            w.Changed += (_, e) => Queue(e.FullPath);
            w.Created += (_, e) => Queue(e.FullPath);
            w.Renamed += (_, e) => Queue(e.FullPath);
            w.EnableRaisingEvents = true;
            _watcher = w;
        }
        catch
        {
            // 目录不可用时只保留定时同步
        }
        _timer ??= new Timer(_ => _ = SyncAsync(), null, TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(3));
    }

    /// <summary>
    /// 登录 / 退出 / 切换账号后调用：缓存根与同步索引都是按账号分开的，
    /// 这里丢掉旧账号的一切，换成新账号的目录并立刻从云端拉一次。
    /// 授权状态刷新（同一账号）只确保 watcher 在，不推倒重来。
    /// </summary>
    public static void OnAccountChanged()
    {
        var tag = AccountTag();
        if (string.Equals(tag, _rootTag, StringComparison.OrdinalIgnoreCase))
        {
            Start();
            return;
        }
        _rootTag = tag;
        Interlocked.Increment(ref _accountKey);
        lock (Gate)
        {
            try { _watcher?.Dispose(); } catch { /* 已释放 */ }
            _watcher = null;
            _index = null;
            Pending.Clear();
        }
        Start();
        if (CampusAuth.Shared.IsLoggedIn) _ = SyncAsync();
    }

    /// <summary>把改动的文件排队，2 秒内的连续保存合并成一次上传（编辑器常连续写多次）。</summary>
    private static void Queue(string? fullPath)
    {
        if (_applying) return;
        var p = fullPath ?? "";
        if (!Wanted(p)) return;
        lock (Gate)
        {
            Pending.Add(p);
            // sidecar 单独保存时，同名的 HTML 也要重传一次，云端元数据（年级 / 章节）才会更新
            if (string.Equals(Path.GetExtension(p), ".json", StringComparison.OrdinalIgnoreCase))
            {
                var html = Path.ChangeExtension(p, ".html");
                if (File.Exists(html) && Wanted(html)) Pending.Add(html);
            }
            _debounceAt = DateTime.UtcNow.AddSeconds(2);
        }
        _ = FlushAsync();
    }

    private static async Task FlushAsync()
    {
        // 简单的去抖：等待期间有新变化就顺延，最多等 10 秒
        var waited = 0;
        while (true)
        {
            await Task.Delay(600);
            waited += 600;
            lock (Gate)
            {
                if (DateTime.UtcNow >= _debounceAt || waited >= 10000) break;
            }
        }
        string[] files;
        lock (Gate)
        {
            files = Pending.ToArray();
            Pending.Clear();
        }
        if (files.Length == 0 || !CampusAuth.Shared.IsLoggedIn) return;
        var key = _accountKey;
        var ok = 0;
        foreach (var f in files)
        {
            try { if ((await UploadOneExAsync(f, CancellationToken.None)).Length > 0) ok++; }
            catch { /* 单个失败不影响其他 */ }
            if (key != _accountKey) return;   // 中途切换账号：剩下的交给新账号那一轮
        }
        if (ok > 0) SetStatus($"已保存到云端 {ok} 个文件");
    }

    // ══════════════════ 路径与类型 ══════════════════

    private static string RelPathFrom(string root, string fullPath)
    {
        try { return Path.GetRelativePath(root, fullPath).Replace('\\', '/'); }
        catch { return ""; }
    }

    private static string RelPath(string fullPath) => RelPathFrom(AppSettings.GetLessonFolder(), fullPath);

    private static bool Wanted(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath)) return false;
        var root = AppSettings.GetLessonFolder();
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
        var ext = Path.GetExtension(fullPath);
        if (!Exts.Contains(ext)) return false;
        var rel = RelPathFrom(root, fullPath);
        if (rel.Length == 0 || rel.Contains("..")) return false;
        // 回收站与历史版本只在本机，永远不上云（.nova 里的自建章节 / 备课包仍要同步）
        var relSlash = rel.Replace('\\', '/');
        if (relSlash.Equals(".trash", StringComparison.OrdinalIgnoreCase)
            || relSlash.StartsWith(".trash/", StringComparison.OrdinalIgnoreCase)
            || relSlash.Contains("/.trash/", StringComparison.OrdinalIgnoreCase))
            return false;
        if (relSlash.StartsWith(".nova/versions/", StringComparison.OrdinalIgnoreCase)
            || relSlash.Contains("/.nova/versions/", StringComparison.OrdinalIgnoreCase))
            return false;
        // 教材原文（PDF / 裁剪图 / 索引）只落本机：版权原因不上云，也不占云端配额
        if (relSlash.StartsWith(".nova/textbooks/", StringComparison.OrdinalIgnoreCase)
            || relSlash.Contains("/.nova/textbooks/", StringComparison.OrdinalIgnoreCase))
            return false;
        return rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length <= 5;
    }

    private static string MimeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".svg" => "image/svg+xml",
        ".txt" => "text/plain; charset=utf-8",
        ".csv" => "text/csv; charset=utf-8",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        _ => "application/octet-stream",
    };

    private static string TrySha(string fullPath)
    {
        try { return CoursewareStore.HashFile(fullPath); }
        catch { return ""; }
    }

    /// <summary>本地文件能否共享（必须在缓存目录里、类型受支持）。</summary>
    public static string CloudPathOf(string fullPath)
    {
        try
        {
            if (!Wanted(fullPath)) return "";
            return RelPath(fullPath);
        }
        catch { return ""; }
    }

    // ══════════════════ 上传 ══════════════════

    /// <summary>上传单个文件（内容没变时服务端只刷新标签，不涨版本）。</summary>
    public static async Task<bool> UploadOneAsync(string fullPath, CancellationToken ct = default)
        => (await UploadOneExAsync(fullPath, ct)).Length > 0;

    /// <summary>上传单个文件；成功返回云端 <c>file_id</c>，失败返回空串。</summary>
    private static async Task<string> UploadOneExAsync(string fullPath, CancellationToken ct)
    {
        if (!Wanted(fullPath)) return "";
        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length <= 0 || info.Length > MaxOne) return "";
        byte[] data;
        try { data = await File.ReadAllBytesAsync(fullPath, ct); }
        catch { return ""; }   // 文件正被写入，下一轮再说
        var rel = RelPath(fullPath);
        if (rel.Length == 0) return "";
        // 课件旁边的 sidecar 里带年级 / 学期 / 章节，手机端才能按章节备课
        var meta = TeachingContext.BuildMetaJson(fullPath);
        var entry = ByPath(rel);
        var body = new Dictionary<string, object?>
        {
            ["path"] = rel,
            ["mime"] = MimeFor(rel),
            ["content"] = Convert.ToBase64String(data),
        };
        if (meta.Length > 0) body["meta"] = meta;
        if (entry is not null && entry.FileId.Length > 0)
        {
            body["file_id"] = entry.FileId;
            body["base_rev"] = entry.Rev;
        }
        var (ok, error, resp) = await CampusAuth.Shared.PostJsonAsync("/nova/files/put", body, ct);
        if (!ok)
        {
            // conflict / path_exists 是 409，CampusAuth 也会报 ok=false：先看是不是这两种可重试的情况
            if (error is not ("conflict" or "path_exists")) return "";
            // conflict：别的电脑先保存了同一份 → 这一次保存更新，覆盖同一条记录（云端始终只有一条）。
            // path_exists：新文件落在一条已有记录的路径上（例如重新生成同名课件）→ 收编成那条记录。
            var id = ReadStr(resp, "file_id");
            body.Remove("base_rev");
            if (id.Length > 0) body["file_id"] = id;
            var (retryOk, _, retryResp) = await CampusAuth.Shared.PostJsonAsync("/nova/files/put", body, ct);
            if (!retryOk) return "";
            resp = retryResp;
        }
        else if (resp.ValueKind == JsonValueKind.Object
                 && resp.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
        {
            return "";
        }

        var fileId = ReadStr(resp, "file_id");
        if (fileId.Length == 0) return "";
        var rev = ReadInt(resp, "rev");
        lock (Gate)
        {
            var idx = Index();
            var e = idx.TryGetValue(fileId, out var old) ? old : new Entry { FileId = fileId };
            e.Path = rel;
            e.Rev = rev;
            e.Size = info.Length;
            e.Mtime = info.LastWriteTimeUtc.Ticks;
            e.Dirty = false;
            e.Deleted = false;
            idx[fileId] = e;
        }
        ForgetPathEntries(rel, fileId);
        SaveIndex();
        return fileId;
    }

    // ══════════════════ 改名 / 移动 ══════════════════

    /// <summary>
    /// 改名 / 移动一份资料：云端改同一条记录的路径（<c>file_id</c> 不变），
    /// 其它电脑下一次同步就会跟着改名，不会出现「每台电脑一个名字」。
    /// 离线时只记在本机索引里，下次同步带新路径上传，服务端同样做原子改名。
    /// </summary>
    public static async Task<bool> MoveCloudAsync(string fromRel, string toRel, CancellationToken ct = default)
    {
        if (fromRel.Length == 0 || toRel.Length == 0) return false;
        var e = ByPath(fromRel);
        if (e is null) return true;   // 还没同步过：下次同步会作为新文件上传
        lock (Gate) { e.Path = toRel; e.Dirty = true; }
        SaveIndex();
        if (!CampusAuth.Shared.IsLoggedIn) return false;
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(
            "/nova/files/move", new { file_id = e.FileId, to_path = toRel }, ct);
        // 409 path_exists 也走 ok=false；留在 Dirty，下一轮上传会带着新路径做原子改名
        if (!ok || ReadStr(data, "error").Length > 0) return false;
        lock (Gate)
        {
            if (Index().TryGetValue(e.FileId, out var cur))
            {
                var p = ReadStr(data, "path");
                if (p.Length > 0) cur.Path = p;
                var rev = ReadInt(data, "rev");
                if (rev > 0) cur.Rev = rev;
                cur.Dirty = false;
            }
        }
        SaveIndex();
        return true;
    }

    // ══════════════════ 删除 ══════════════════

    /// <summary>
    /// 删除云端的一份资料：按 <c>file_id</c> 删（云端会记墓碑，别的电脑同步时把本机那份也移进回收站）。
    /// 没登录 / 网络失败时只记在本机索引里，下次同步补删。
    /// </summary>
    public static async Task<bool> DeleteCloudAsync(string rel, CancellationToken ct = default)
    {
        if (rel.Length == 0) return true;
        var e = ByPath(rel);
        if (e is null)
        {
            // 本机没有这条索引（例如云端还有一份同路径的旧记录）：记下删除意图，下次同步补删
            EnsurePathDeleted(rel);
            if (!CampusAuth.Shared.IsLoggedIn) return false;
            var (okPath, _, _) = await CampusAuth.Shared.PostJsonAsync(
                "/nova/files/delete", new { path = rel }, ct);
            if (okPath) RemoveEntry("path:" + rel);
            return okPath;
        }
        lock (Gate) { e.Deleted = true; e.Dirty = false; }
        SaveIndex();
        if (!CampusAuth.Shared.IsLoggedIn) return false;
        var (ok, _, _) = await CampusAuth.Shared.PostJsonAsync(
            "/nova/files/delete", new { file_id = e.FileId }, ct);
        if (ok) { RemoveEntry(e.FileId); SaveIndex(); }
        return ok;
    }

    // ══════════════════ 同步 ══════════════════

    private sealed class Remote
    {
        public string Path { get; init; } = "";
        public string FileId { get; init; } = "";
        public int Rev { get; init; }
        public long Size { get; init; }
        public string Sha { get; init; } = "";
        public JsonElement Meta { get; init; }
    }

    /// <summary>
    /// 与云端对齐：云端是唯一标准。
    /// 先把云端清单取回来，再逐条比对本地缓存（按 file_id 认人），最后把本机新出现的 / 改过的传上去。
    /// 返回给用户看的一句话结果（含上传/下载数量、字节数、耗时）。
    /// </summary>
    public static async Task<string> SyncAsync(CancellationToken ct = default, Action<string>? progress = null)
    {
        if (!CampusAuth.Shared.IsLoggedIn) return SetStatus("未登录校园账号，暂不能同步");
        if (Interlocked.Exchange(ref _busy, 1) == 1) return "正在同步中，请稍候…";
        var key = _accountKey;
        var watch = Stopwatch.StartNew();
        try
        {
            progress?.Invoke("正在读取云端资料清单…");
            var root = AppSettings.GetLessonFolder();
            var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync("/nova/files/list", ct);
            if (!ok) return SetStatus("读取云端资料失败：" + ErrorText(error));
            if (key != _accountKey) return LastStatus;

            var remote = new List<Remote>();
            var byId = new Dictionary<string, Remote>(StringComparer.OrdinalIgnoreCase);
            var byRemotePath = new Dictionary<string, Remote>(StringComparer.OrdinalIgnoreCase);
            if (data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in items.EnumerateArray())
                {
                    var r = new Remote
                    {
                        Path = ReadStr(it, "path"),
                        FileId = ReadStr(it, "file_id"),
                        Rev = ReadInt(it, "rev"),
                        Size = ReadLong(it, "size"),
                        Sha = ReadStr(it, "sha256"),
                        Meta = it.TryGetProperty("meta", out var mv) ? mv.Clone() : default,
                    };
                    if (r.Path.Length == 0) continue;
                    remote.Add(r);
                    if (r.FileId.Length > 0) byId[r.FileId] = r;
                    byRemotePath[r.Path] = r;
                }
            }

            // 云端删除墓碑：别的电脑删掉的资料，这台电脑上还留着的也移进回收站（可恢复）
            var tombed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("deleted", out var dels) && dels.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in dels.EnumerateArray())
                {
                    var p = ReadStr(it, "path");
                    if (p.Length > 0) tombed.Add(p);
                }
            }

            // ── 1) 本机标了「已删除」的，先把云端记录删干净（离线没删成的，下次接着删）
            var purged = 0;
            foreach (var e in Snapshot().Where(x => x.Deleted).ToList())
            {
                ct.ThrowIfCancellationRequested();
                if (e.FileId.Length == 0)
                {
                    // 离线时按路径记下的删除意图：按路径把云端记录删掉
                    if (!byRemotePath.TryGetValue(e.Path, out var rp)) { RemoveEntry(KeyOf(e)); continue; }
                    progress?.Invoke($"清理云端：{e.Path}");
                    var (pok, _, _) = await CampusAuth.Shared.PostJsonAsync(
                        "/nova/files/delete", new { path = e.Path }, ct);
                    if (!pok) continue;
                    RemoveEntry(KeyOf(e));
                    remote.Remove(rp);
                    if (rp.FileId.Length > 0) byId.Remove(rp.FileId);
                    purged++;
                    continue;
                }
                if (!byId.TryGetValue(e.FileId, out _)) { RemoveEntry(e.FileId); continue; }
                progress?.Invoke($"清理云端：{e.Path}");
                var (dok, _, _) = await CampusAuth.Shared.PostJsonAsync(
                    "/nova/files/delete", new { file_id = e.FileId }, ct);
                if (!dok) continue;
                RemoveEntry(e.FileId);
                remote.RemoveAll(x => string.Equals(x.FileId, e.FileId, StringComparison.OrdinalIgnoreCase));
                byId.Remove(e.FileId);
                purged++;
            }

            // ── 2) 逐条对齐云端记录
            int down = 0, adopted = 0, renamed = 0, failed = 0;
            long downBytes = 0;
            var toUpload = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (Gate)
            {
                foreach (var p in Pending)
                    if (Wanted(p)) toUpload.Add(p);
                Pending.Clear();
            }

            foreach (var r in remote)
            {
                ct.ThrowIfCancellationRequested();
                if (key != _accountKey) return LastStatus;
                var e = ById(r.FileId);
                var full = Path.Combine(root, r.Path.Replace('/', Path.DirectorySeparatorChar));

                if (e is null)
                {
                    // 本机还没登记这份：同路径同内容就直接认领，否则拉下来覆盖（云端赢）
                    if (File.Exists(full) && new FileInfo(full).Length == r.Size && r.Sha.Length > 0)
                    {
                        var localSha = TrySha(full);
                        if (localSha.Length > 0
                            && string.Equals(localSha, r.Sha, StringComparison.OrdinalIgnoreCase))
                        {
                            Adopt(r, full);
                            adopted++;
                            continue;
                        }
                    }
                    progress?.Invoke($"下载 {r.Path}（{FmtSize(r.Size)}）");
                    if (await DownloadAsync(r, root, ct)) { down++; downBytes += r.Size; }
                    continue;
                }
                if (e.Deleted) continue;   // 本机删了、云端还没删：下一轮

                // 云端改名（别的电脑改的）：本机缓存跟着改，名字永远只有一份；
                // 本机有还没上传的保存时，这次保存说了算（上传时服务端会做原子改名）
                if (!e.Dirty && !string.Equals(e.Path, r.Path, StringComparison.OrdinalIgnoreCase))
                {
                    var oldFull = Path.Combine(root, e.Path.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(oldFull))
                    {
                        try
                        {
                            _applying = true;
                            Directory.CreateDirectory(Path.GetDirectoryName(full) ?? root);
                            if (File.Exists(full) && !string.Equals(oldFull, full, StringComparison.OrdinalIgnoreCase))
                                File.Delete(full);
                            File.Move(oldFull, full);
                        }
                        catch { /* 改不了名就按旧的先留着，下一轮再试 */ }
                        finally { _applying = false; }
                    }
                    lock (Gate) { e.Path = r.Path; }
                    renamed++;
                }

                if (!File.Exists(full))
                {
                    // 缓存被清掉了（换电脑 / 手动删了目录）：云端就是唯一来源，取回来
                    if (await DownloadAsync(r, root, ct)) { down++; downBytes += r.Size; }
                    else failed++;
                    continue;
                }
                // 本机这份在同步之外被改过（离线编辑 / 手工替换）：先当成本机的新保存，别被云端覆盖
                if (!e.Dirty)
                {
                    var fi = new FileInfo(full);
                    if (fi.Length != e.Size || fi.LastWriteTimeUtc.Ticks != e.Mtime)
                        lock (Gate) e.Dirty = true;
                }
                if (e.Dirty)
                {
                    toUpload.Add(full);
                    continue;
                }
                if (e.Rev != r.Rev || new FileInfo(full).Length != r.Size)
                {
                    if (await DownloadAsync(r, root, ct)) { down++; downBytes += r.Size; }
                    else failed++;
                }
            }

            // ── 3) 本机新出现的文件 / 缓存里的改动 → 待上传
            foreach (var f in EnumerateLocal(root))
            {
                ct.ThrowIfCancellationRequested();
                var rel = RelPathFrom(root, f);
                if (rel.Length == 0) continue;
                var e = ByPath(rel);
                if (e is not null)
                {
                    if (e.Deleted) continue;
                    var fi = new FileInfo(f);
                    if (fi.Length > MaxOne) continue;
                    if (fi.Length != e.Size || fi.LastWriteTimeUtc.Ticks != e.Mtime)
                        lock (Gate) e.Dirty = true;
                    if (e.Dirty) toUpload.Add(f);
                    continue;
                }
                // 云端有这条路径（内容不同已在第 2 步覆盖缓存）或云端已删：不重新上传
                if (byRemotePath.ContainsKey(rel)) continue;
                if (tombed.Contains(rel)) continue;
                toUpload.Add(f);
            }

            // ── 4) 云端墓碑：本地这份移进回收站；改名留下的旧路径由第 2 步已经处理
            var trashed = 0;
            foreach (var p in tombed)
            {
                ct.ThrowIfCancellationRequested();
                if (byRemotePath.ContainsKey(p)) continue;      // 云端又有这份了（撤销删除 / 重新上传）
                var e = ByPath(p);
                if (e is not null && byId.TryGetValue(e.FileId, out _)) continue;   // 只是改名：记录还在
                var full = Path.Combine(root, p.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full) && CoursewareStore.TrashLocalOnly(full)) trashed++;
                if (e is not null) RemoveEntry(KeyOf(e));
            }

            // ── 5) 上传
            int up = 0;
            long upBytes = 0;
            var uploads = toUpload.ToList();
            for (var i = 0; i < uploads.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (key != _accountKey) return LastStatus;
                var full = uploads[i];
                var size = 0L;
                try { size = new FileInfo(full).Length; } catch { continue; }
                progress?.Invoke($"上传 {i + 1}/{uploads.Count}：{RelPathFrom(root, full)}（{FmtSize(size)}）");
                if ((await UploadOneExAsync(full, ct)).Length > 0) { up++; upBytes += size; }
                else failed++;
            }

            SaveIndex();
            watch.Stop();
            var took = FmtSpan(watch.Elapsed);
            var notes = new List<string>();
            if (purged > 0) notes.Add($"补删 {purged} 份");
            if (renamed > 0) notes.Add($"云端改名 {renamed} 份");
            if (adopted > 0) notes.Add($"本机已有 {adopted} 份");
            if (trashed > 0) notes.Add($"按云端删除 {trashed} 份");
            var note = notes.Count > 0 ? "、" + string.Join("、", notes) : "";
            if (up == 0 && down == 0)
                return SetStatus($"已是最新：云端与这台电脑一致{note}（{remote.Count} 份资料，用时 {took}）"
                                 + (failed > 0 ? $"，失败 {failed} 个" : ""));
            return SetStatus($"已同步：下载 {down} 个（{FmtSize(downBytes)}）、上传 {up} 个（{FmtSize(upBytes)}）"
                             + note + $"，用时 {took}" + (failed > 0 ? $"，失败 {failed} 个" : ""));
        }
        catch (OperationCanceledException) { return LastStatus; }
        catch (Exception ex) { return SetStatus("同步失败：" + ex.Message); }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    private static List<string> EnumerateLocal(string root)
    {
        var list = new List<string>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (!Wanted(f)) continue;
                list.Add(f);
            }
        }
        catch { /* 目录读不到就当没有本地文件 */ }
        return list;
    }

    private static string FmtSize(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1024.0 / 1024 / 1024:0.00} GB"
        : bytes >= 1024 * 1024
            ? $"{bytes / 1024.0 / 1024:0.0} MB"
            : $"{Math.Max(0, bytes) / 1024.0:0} KB";

    private static string FmtSpan(TimeSpan t)
    {
        if (t.TotalSeconds < 60) return $"{Math.Max(1, (int)Math.Round(t.TotalSeconds))} 秒";
        return $"{(int)t.TotalMinutes} 分 {t.Seconds:00} 秒";
    }

    /// <summary>本机已有同一份内容：只登记身份，不下载。</summary>
    private static void Adopt(Remote r, string full)
    {
        if (r.FileId.Length == 0) return;
        long mtime;
        try { mtime = new FileInfo(full).LastWriteTimeUtc.Ticks; } catch { mtime = 0; }
        lock (Gate)
        {
            Index()[r.FileId] = new Entry
            {
                FileId = r.FileId, Path = r.Path, Rev = r.Rev,
                Size = r.Size, Mtime = mtime, Dirty = false, Deleted = false,
            };
        }
        // 云端只有内容、没有 sidecar 时（例如从共享库取用），按云端 meta 补一份标签
        if (string.Equals(Path.GetExtension(full), ".html", StringComparison.OrdinalIgnoreCase))
            WriteSidecarIfMissing(full, r.Meta);
        SaveIndex();
    }

    private static async Task<bool> DownloadAsync(Remote r, string root, CancellationToken ct)
    {
        var (ok, _, data) = await CampusAuth.Shared.GetJsonAsync(
            "/nova/files/get?path=" + Uri.EscapeDataString(r.Path), ct);
        if (!ok) return false;
        var b64 = ReadStr(data, "content");
        if (b64.Length == 0) return false;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(b64); }
        catch { return false; }
        var full = Path.Combine(root, r.Path.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full) ?? root);
            _applying = true;
            try { await File.WriteAllBytesAsync(full, bytes, ct); }
            finally { _applying = false; }
            if (string.Equals(Path.GetExtension(full), ".html", StringComparison.OrdinalIgnoreCase))
                WriteSidecarIfMissing(full, r.Meta);
        }
        catch { return false; }

        var fileId = ReadStr(data, "file_id");
        if (fileId.Length == 0) fileId = r.FileId;
        var rev = ReadInt(data, "rev");
        if (rev <= 0) rev = r.Rev;
        long mtime;
        try { mtime = new FileInfo(full).LastWriteTimeUtc.Ticks; } catch { mtime = 0; }
        lock (Gate)
        {
            if (fileId.Length > 0)
            {
                var idx = Index();
                var e = idx.TryGetValue(fileId, out var old) ? old : new Entry { FileId = fileId };
                e.Path = r.Path;
                e.Rev = rev;
                e.Size = bytes.LongLength;
                e.Mtime = mtime;
                e.Dirty = false;
                e.Deleted = false;
                idx[fileId] = e;
            }
        }
        SaveIndex();
        return true;
    }

    /// <summary>下载到的新课件如果没有 sidecar，用云端 meta（年级 / 学期 / 章节）补写一份。</summary>
    private static void WriteSidecarIfMissing(string html, JsonElement meta)
    {
        try
        {
            var side = Path.ChangeExtension(html, ".json");
            if (File.Exists(side)) return;
            if (meta.ValueKind != JsonValueKind.Object) return;
            var count = 0;
            foreach (var _ in meta.EnumerateObject()) count++;
            if (count == 0) return;
            File.WriteAllText(side, JsonSerializer.Serialize(meta, SidecarJson), new UTF8Encoding(false));
        }
        catch { /* 标签补不上不影响文件本身 */ }
    }

    private static readonly JsonSerializerOptions SidecarJson = new() { WriteIndented = true };

    private static string ErrorText(string error) => error switch
    {
        "invalid_token" => "登录已失效",
        "feature_denied" => "本单位未开通该功能",
        "network" => "网络不通",
        "quota_exceeded" or "too_many_files" => "云端空间已满",
        "need_grade_subject" => "这份资料还没标年级/科目，先补标签再共享",
        "need_grade" => "共享到本年级前要先填年级",
        "not_allowed" => "没有权限",
        "file_not_synced" => "还没同步到云端，稍后再试",
        "file_missing" => "云端内容缺失，请重新同步后再共享",
        "bad_scope" => "共享范围不正确",
        "no_org" => "当前账号还没有归属学校，暂时不能共享（请联系学校管理员把账号加入学校组织）",
        _ => string.IsNullOrEmpty(error) ? "未知错误" : error,
    };

    private static string SetStatus(string text)
    {
        LastStatus = text;
        try { StatusChanged?.Invoke(); } catch { }
        return text;
    }

    // ═══════════════════ 共享资源（备课组 / 本年级 / 全校）═══════════════════

    /// <summary>线上共享区的一件资源。</summary>
    public sealed class SharedFile
    {
        public string SharedId { get; init; } = "";
        public string Sha256 { get; init; } = "";
        public long Size { get; init; }
        public string Mime { get; init; } = "";
        public string Name { get; init; } = "";
        public string Title { get; init; } = "";
        public string Kind { get; init; } = "";
        public string Grade { get; init; } = "";
        public string Subject { get; init; } = "";
        public string Chapter { get; init; } = "";
        public string Scope { get; init; } = "";
        public string ScopeLabel { get; init; } = "";
        public int Owner { get; init; }
        public string OwnerName { get; init; } = "";
        public int Downloads { get; init; }
        public int Sharers { get; init; }
        public bool Mine { get; init; }
        public bool CanManage { get; init; }
        public bool Viewable { get; init; }
        public string Status { get; init; } = "active";
        public string Ext { get; init; } = "";
        /// <summary>共享时所在的文件夹（相对路径），用于在共享库里按文件夹归组。</summary>
        public string Folder { get; init; } = "";
        public string CreatedAt { get; init; } = "";
        public string UpdatedAt { get; init; } = "";

        /// <summary>共享库分组名：有文件夹按文件夹，没有就归到「未分文件夹」。</summary>
        public string FolderGroup => Folder.Length > 0 ? Folder : "未分文件夹";

        public string Meta
        {
            get
            {
                var parts = new List<string>();
                if (Grade.Length > 0) parts.Add(Grade);
                if (Subject.Length > 0) parts.Add(Subject);
                if (Chapter.Length > 0) parts.Add("第 " + Chapter + " 节");
                if (Kind.Length > 0) parts.Add(Kind);
                parts.Add(ScopeLabel);
                parts.Add(OwnerName.Length > 0 ? OwnerName + " 共享" : "同事共享");
                if (Sharers > 1) parts.Add($"{Sharers} 人共享");
                if (Downloads > 0) parts.Add($"下载 {Downloads}");
                return string.Join(" · ", parts);
            }
        }

        public string SizeText => Size >= 1024 * 1024
            ? $"{Size / 1024.0 / 1024.0:0.#} MB"
            : (Size >= 1024 ? $"{Size / 1024.0:0.#} KB" : $"{Size} B");

        public string StateText => Status == "hidden" ? "已下架" : (Mine ? "我共享的" : "");
        public string ActionHint
        {
            get
            {
                var view = Viewable ? "预览 / 取用" : "取用";
                return Mine || CanManage ? view + " · 可下架" : view;
            }
        }
    }

    /// <summary>把本地资料共享到备课组 / 本年级 / 全校（同内容自动去重）。</summary>
    public static async Task<(bool Ok, string Error, string SharedId, bool Deduped, string ScopeLabel)>
        ShareAsync(string fullPath, string scope, CoursewareTags? tags = null, CancellationToken ct = default)
    {
        if (!CampusAuth.Shared.IsLoggedIn) return (false, "未登录", "", false, "");
        var rel = CloudPathOf(fullPath);
        if (rel.Length == 0) return (false, "这类文件暂不支持共享", "", false, "");
        // 先确保云端有这份内容（本地刚生成、还没自动上传时也能立刻共享）
        await UploadOneAsync(fullPath, ct);
        var body = new Dictionary<string, object?>
        {
            ["path"] = rel,
            ["scope"] = scope,
        };
        // 带上所在文件夹：共享库里按文件夹归组，整文件夹共享后看到的是一叠课件
        var folder = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
        if (folder.Length > 0) body["folder"] = folder;
        // 标签随请求带上：sidecar 还没同步到云端时，服务端也能按年级 / 科目判定备课组
        if (tags is not null)
        {
            if (tags.Grade.Length > 0) body["grade"] = tags.Grade;
            if (tags.Subject.Length > 0) body["subject"] = tags.Subject;
            if (tags.ChapterId.Length > 0) body["chapter"] = tags.ChapterId;
            if (tags.ChapterName.Length > 0) body["chapter_name"] = tags.ChapterName;
        }
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync("/nova/files/share", body, ct);
        if (!ok) return (false, ErrorText(error), "", false, "");
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ok", out var okEl)
            && okEl.ValueKind == JsonValueKind.False)
            return (false, ErrorText(ReadStr(data, "error")), "", false, "");
        return (true, "", ReadStr(data, "shared_id"), ReadBool(data, "deduped"), ReadStr(data, "scope_label"));
    }

    /// <summary>某份课件当前分享给了哪些班级（桌面端回显勾选状态）。</summary>
    public static async Task<(bool Ok, string Error, List<string> Classes)> ParentShareStatusAsync(
        string fullPath, CancellationToken ct = default)
    {
        var classes = new List<string>();
        if (!CampusAuth.Shared.IsLoggedIn) return (false, "未登录", classes);
        var rel = CloudPathOf(fullPath);
        if (rel.Length == 0) return (false, "这类文件暂不支持分享", classes);
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync(
            "/nova/files/parent_share?path=" + Uri.EscapeDataString(rel), ct);
        if (!ok) return (false, ErrorText(error), classes);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("classes", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                var s = e.ValueKind == JsonValueKind.String ? (e.GetString() ?? "") : "";
                if (s.Length > 0) classes.Add(s);
            }
        }
        return (true, "", classes);
    }

    /// <summary>
    /// 把课件分享给指定班级的家长（整体设置：传哪些班就分享给哪些班；空列表 = 全部取消）。
    /// </summary>
    public static async Task<(bool Ok, string Error, int Count)> SetParentShareAsync(
        string fullPath, IEnumerable<(string Id, string Name)> classes, string kind = "",
        CoursewareTags? tags = null, CancellationToken ct = default)
    {
        if (!CampusAuth.Shared.IsLoggedIn) return (false, "未登录", 0);
        var rel = CloudPathOf(fullPath);
        if (rel.Length == 0) return (false, "这类文件暂不支持分享", 0);
        await UploadOneAsync(fullPath, ct);   // 本地刚生成、还没自动上传时也能立刻分享
        var body = new Dictionary<string, object?>
        {
            ["path"] = rel,
            ["classes"] = classes
                .Where(c => !string.IsNullOrWhiteSpace(c.Name))
                .Select(c => new Dictionary<string, string> { ["id"] = c.Id ?? "", ["name"] = c.Name.Trim() })
                .ToList(),
        };
        if (kind.Length > 0) body["kind"] = kind;
        if (tags is not null)
        {
            if (tags.Grade.Length > 0) body["grade"] = tags.Grade;
            if (tags.Subject.Length > 0) body["subject"] = tags.Subject;
        }
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync("/nova/files/parent_share/set", body, ct);
        if (!ok) return (false, ErrorText(error), 0);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ok", out var okEl)
            && okEl.ValueKind == JsonValueKind.False)
            return (false, ErrorText(ReadStr(data, "error")), 0);
        var count = data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("count", out var c) && c.TryGetInt32(out var ci) ? ci : 0;
        return (true, "", count);
    }

    /// <summary>我可见的共享资源。</summary>
    public static async Task<(bool Ok, string Error, List<SharedFile> Items,
        List<string> Grades, List<string> Subjects, List<string> Kinds)>
        SharedListAsync(string grade = "", string subject = "", string kind = "", string keyword = "",
            string scope = "all", CancellationToken ct = default)
    {
        var q = "";
        void Add(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value == "all") return;
            q += (q.Length == 0 ? "?" : "&") + key + "=" + Uri.EscapeDataString(value.Trim());
        }
        Add("grade", grade);
        Add("subject", subject);
        Add("kind", kind);
        Add("keyword", keyword);
        Add("scope", scope);

        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync("/nova/files/shared" + q, ct);
        var items = new List<SharedFile>();
        var grades = new List<string>();
        var subjects = new List<string>();
        var kinds = new List<string>();
        if (!ok) return (false, error, items, grades, subjects, kinds);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in arr.EnumerateArray())
            {
                items.Add(new SharedFile
                {
                    SharedId = ReadStr(it, "shared_id"), Sha256 = ReadStr(it, "sha256"),
                    Size = ReadLong(it, "size"), Mime = ReadStr(it, "mime"),
                    Name = ReadStr(it, "name"), Title = ReadStr(it, "title"),
                    Kind = ReadStr(it, "kind"), Grade = ReadStr(it, "grade"),
                    Subject = ReadStr(it, "subject"), Chapter = ReadStr(it, "chapter"),
                    Scope = ReadStr(it, "scope"), ScopeLabel = ReadStr(it, "scope_label"),
                    Owner = ReadInt(it, "owner"), OwnerName = ReadStr(it, "owner_name"),
                    Downloads = ReadInt(it, "downloads"), Sharers = ReadInt(it, "sharers"),
                    Mine = ReadBool(it, "mine"), CanManage = ReadBool(it, "can_manage"),
                    Viewable = ReadBool(it, "viewable"), Status = ReadStr(it, "status"),
                    Ext = ReadStr(it, "ext"), CreatedAt = ReadStr(it, "created_at"),
                    UpdatedAt = ReadStr(it, "updated_at"),
                    Folder = ReadMetaStr(it, "folder"),
                });
            }
        }
        ReadStrings(data, "grades", grades);
        ReadStrings(data, "subjects", subjects);
        ReadStrings(data, "kinds", kinds);
        return (true, "", items, grades, subjects, kinds);
    }

    /// <summary>把共享资源存到我的库（副本，之后可独立修改）。</summary>
    public static async Task<(bool Ok, string Error, string Path)> SaveSharedAsync(
        string sharedId, CancellationToken ct = default)
    {
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(
            "/nova/files/shared/save", new { shared_id = sharedId }, ct);
        if (!ok) return (false, ErrorText(error), "");
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ok", out var okEl)
            && okEl.ValueKind == JsonValueKind.False)
            return (false, ErrorText(ReadStr(data, "error")), "");
        return (true, "", ReadStr(data, "path"));
    }

    /// <summary>取消我自己的共享（别人还共享着就继续保留）。</summary>
    public static async Task<(bool Ok, string Error)> RevokeSharedAsync(
        string sharedId, CancellationToken ct = default)
    {
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(
            "/nova/files/share/revoke", new { shared_id = sharedId }, ct);
        if (!ok) return (false, ErrorText(error));
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ok", out var okEl)
            && okEl.ValueKind == JsonValueKind.False)
            return (false, ErrorText(ReadStr(data, "error")));
        return (true, "");
    }

    /// <summary>批量取消我自己的共享（整文件夹用）；只撤自己的记录，别人的同内容共享不受影响。</summary>
    public static async Task<(bool Ok, string Error, int Removed, int Skipped)> RevokeSharedBatchAsync(
        IEnumerable<string> sharedIds, CancellationToken ct = default)
    {
        var ids = sharedIds.Where(x => !string.IsNullOrWhiteSpace(x)).Take(200).ToArray();
        if (ids.Length == 0) return (true, "", 0, 0);
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(
            "/nova/files/share/revoke_batch", new { shared_ids = ids }, ct);
        if (!ok) return (false, ErrorText(error), 0, 0);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ok", out var okEl)
            && okEl.ValueKind == JsonValueKind.False)
            return (false, ErrorText(ReadStr(data, "error")), 0, 0);
        var removed = data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("removed", out var r) && r.TryGetInt32(out var ri) ? ri : 0;
        var skipped = data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("skipped", out var s) && s.TryGetInt32(out var si) ? si : 0;
        return (true, "", removed, skipped);
    }

    /// <summary>整理共享资源：下架 / 恢复 / 改标签（创建者或备课组长、年级干事、教务干事）。</summary>
    public static async Task<(bool Ok, string Error)> ManageSharedAsync(
        string sharedId, string action, string title = "", string chapter = "", CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["shared_id"] = sharedId,
            ["action"] = action,
        };
        if (title.Length > 0) body["title"] = title;
        if (chapter.Length > 0) body["chapter"] = chapter;
        var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync("/nova/files/share/manage", body, ct);
        if (!ok) return (false, ErrorText(error));
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ok", out var okEl)
            && okEl.ValueKind == JsonValueKind.False)
            return (false, ErrorText(ReadStr(data, "error")));
        return (true, "");
    }

    /// <summary>共享资源的直接打开地址（手机/浏览器同款；HTML 跑在沙箱里）。</summary>
    public static string SharedUrl(string sharedId, bool download = false)
    {
        var baseUrl = CampusAuth.Shared.ServerBase.TrimEnd('/');
        return baseUrl + "/api/nova/files/shared/raw?shared_id=" + Uri.EscapeDataString(sharedId)
               + "&token=" + Uri.EscapeDataString(CampusAuth.Shared.Token)
               + (download ? "&dl=1" : "");
    }

    private static string ReadStr(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "").Trim() : "";

    /// <summary>读共享记录里 meta 对象中的字段（folder 等）。</summary>
    private static string ReadMetaStr(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty("meta", out var meta)
        && meta.ValueKind == JsonValueKind.Object
        && meta.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "").Trim() : "";

    private static int ReadInt(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;

    private static long ReadLong(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.TryGetInt64(out var l) ? l : 0;

    private static bool ReadBool(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static void ReadStrings(JsonElement el, string name, List<string> target)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var arr)
            || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var x in arr.EnumerateArray())
            if (x.ValueKind == JsonValueKind.String) target.Add(x.GetString() ?? "");
    }
}
