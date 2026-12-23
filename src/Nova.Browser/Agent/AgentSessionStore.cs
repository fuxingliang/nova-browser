using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nova.Browser.Agent;

/// <summary>
/// 会话存储：按上下文（课件路径 / 全局 / 课件库）挂一个「当前会话」索引，
/// 同一上下文可以保留多个历史会话（对话管理：新建 / 切换 / 重命名 / 删除 / 清空）。
/// 落盘 App.DataRoot/agent/sessions/&lt;id&gt;.json；key-*.txt 记录每个上下文的当前会话 id。
/// </summary>
public sealed class AgentSessionStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, AgentSession> _cache = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>每个会话文件上次读到 / 写入的时间戳：另一个窗口改了磁盘上的会话时能自动重载。</summary>
    private readonly Dictionary<string, long> _loadedTicks = new(StringComparer.OrdinalIgnoreCase);

    public static string Root => Path.Combine(App.DataRoot, "agent", "sessions");

    /// <summary>课程窗口「上次停留在哪个对话」的粘性索引：重开整课 / 编辑窗口时恢复，不因点选别的课件被换掉。</summary>
    private const string LastCoursewareKey = "last:courseware";

    private static string FileFor(string id) => Path.Combine(Root, id + ".json");
    private static string KeyFileFor(string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        return Path.Combine(Root, "key-" + hash + ".txt");
    }

    /// <summary>课件上下文 key（大小写归一）。</summary>
    public static string CoursewareKey(string coursewarePath)
        => "cw:" + SafeFull(coursewarePath).ToLowerInvariant();

    /// <summary>非课件上下文 key（workbench 与课件库共用 library）。</summary>
    public static string ScopeKey(string scope, string workspacePath = "")
        => NormalizeScope(scope) + ":" + (workspacePath ?? "").Trim().ToLowerInvariant();

    private static string NormalizeScope(string? scope)
    {
        var s = (scope ?? "").Trim().ToLowerInvariant();
        if (s == "workbench") s = "library";
        if (s.Length == 0) s = "global";
        return s;
    }

    private static string SafeFull(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return (path ?? "").Trim(); }
    }

    private static string ContextKeyFor(AgentSession session)
    {
        if (!string.IsNullOrWhiteSpace(session.CoursewarePath))
            return CoursewareKey(session.CoursewarePath);
        return ScopeKey(session.Scope, session.WorkspacePath);
    }

    private static long FileTicks(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0; }
        catch { return 0; }
    }

    /// <summary>磁盘上的会话比本窗口内存里的新（另一个窗口刚写过）时重载磁盘版本。</summary>
    public AgentSession RefreshIfNewer(AgentSession session)
    {
        if (session is null) return session!;
        lock (_lock)
        {
            var key = ContextKeyFor(session);
            return RefreshIfNewer(key, session);
        }
    }

    /// <summary>缓存里的会话若落后于磁盘（另一个窗口刚追加了消息），重载磁盘版本。</summary>
    private AgentSession RefreshIfNewer(string key, AgentSession session)
    {
        try
        {
            var ticks = FileTicks(FileFor(session.Id));
            if (ticks <= 0) return session;
            if (_loadedTicks.TryGetValue(session.Id, out var known) && known >= ticks) return session;
            var fresh = LoadById(session.Id);
            if (fresh is null) return session;
            _loadedTicks[session.Id] = ticks;
            _cache[key] = fresh;
            return fresh;
        }
        catch { return session; }
    }

    /// <summary>课件路径 → 当前会话；不存在就新建并记住（同时写 key 文件）。</summary>
    public AgentSession GetOrCreateForCourseware(string coursewarePath, string title = "")
    {
        var full = SafeFull(coursewarePath);
        var key = CoursewareKey(full);
        lock (_lock)
        {
            if (_cache.TryGetValue(key, out var cached)) return RefreshIfNewer(key, cached);
            var loaded = LoadActiveByKey(key);
            if (loaded is not null && !string.IsNullOrWhiteSpace(loaded.CoursewarePath) &&
                string.Equals(SafeFull(loaded.CoursewarePath), full, StringComparison.OrdinalIgnoreCase))
            {
                _cache[key] = loaded;
                _loadedTicks[loaded.Id] = FileTicks(FileFor(loaded.Id));
                return loaded;
            }
            // key 索引缺失（老版本 / 被删）时，优先接回该课件最近的一份会话
            var latest = FindLatest(s => !string.IsNullOrWhiteSpace(s.CoursewarePath) &&
                                         string.Equals(SafeFull(s.CoursewarePath), full, StringComparison.OrdinalIgnoreCase));
            if (latest is not null)
            {
                _cache[key] = latest;
                _loadedTicks[latest.Id] = FileTicks(FileFor(latest.Id));
                WriteKey(key, latest.Id);
                return latest;
            }

            var session = new AgentSession
            {
                Scope = "courseware",
                CoursewarePath = full,
                Title = string.IsNullOrWhiteSpace(title) ? "新对话" : title,
            };
            _cache[key] = session;
            Save(session);
            WriteKey(key, session.Id);
            return session;
        }
    }

    /// <summary>全局 / 课件库等非课件会话：同一 scope+workspace 取当前会话，找不到就新建。</summary>
    public AgentSession GetOrCreate(string scope, string workspacePath = "")
    {
        var normScope = NormalizeScope(scope);
        var ws = (workspacePath ?? "").Trim();
        var key = ScopeKey(normScope, ws);
        lock (_lock)
        {
            if (_cache.TryGetValue(key, out var cached)) return RefreshIfNewer(key, cached);
            var loaded = LoadActiveByKey(key);
            if (loaded is not null && string.IsNullOrWhiteSpace(loaded.CoursewarePath) &&
                string.Equals(NormalizeScope(loaded.Scope), normScope, StringComparison.OrdinalIgnoreCase) &&
                string.Equals((loaded.WorkspacePath ?? "").Trim(), ws, StringComparison.OrdinalIgnoreCase))
            {
                _cache[key] = loaded;
                _loadedTicks[loaded.Id] = FileTicks(FileFor(loaded.Id));
                return loaded;
            }
            var latest = FindLatest(s => string.IsNullOrWhiteSpace(s.CoursewarePath) &&
                                         string.Equals(NormalizeScope(s.Scope), normScope, StringComparison.OrdinalIgnoreCase) &&
                                         string.Equals((s.WorkspacePath ?? "").Trim(), ws, StringComparison.OrdinalIgnoreCase));
            if (latest is not null)
            {
                _cache[key] = latest;
                _loadedTicks[latest.Id] = FileTicks(FileFor(latest.Id));
                WriteKey(key, latest.Id);
                return latest;
            }

            var session = new AgentSession
            {
                Scope = normScope,
                WorkspacePath = ws,
                Title = normScope == "global" ? "通用助手" : "课件工作区",
            };
            _cache[key] = session;
            Save(session);
            WriteKey(key, session.Id);
            return session;
        }
    }

    /// <summary>在同一上下文里新建一份会话，并设为当前会话。</summary>
    public AgentSession CreateForContext(string scope, string coursewarePath = "", string title = "", string workspacePath = "")
    {
        var full = string.IsNullOrWhiteSpace(coursewarePath) ? "" : SafeFull(coursewarePath);
        var normScope = full.Length > 0 ? "courseware" : NormalizeScope(scope);
        var session = new AgentSession
        {
            Scope = normScope,
            CoursewarePath = full,
            WorkspacePath = full.Length > 0 ? "" : (workspacePath ?? "").Trim(),
            Title = string.IsNullOrWhiteSpace(title) ? "新对话" : title.Trim(),
        };
        lock (_lock)
        {
            Save(session);
            ActivateLocked(session);
        }
        return session;
    }

    /// <summary>把已有会话（如首轮生成时的空上下文会话）绑定到一份课件，并写入按路径查会话的索引。</summary>
    public void BindCourseware(AgentSession session, string coursewarePath, string title = "")
    {
        if (string.IsNullOrWhiteSpace(coursewarePath)) return;
        var full = SafeFull(coursewarePath);
        var key = CoursewareKey(full);
        lock (_lock)
        {
            session.Scope = "courseware";
            session.CoursewarePath = full;
            if (!string.IsNullOrWhiteSpace(title) &&
                (session.Title.Length == 0 || session.Title is "新会话" or "新对话"))
                session.Title = title;
            _cache[key] = session;
            Save(session);
            WriteKey(key, session.Id);
            WriteKey(LastCoursewareKey, session.Id);
            _loadedTicks[session.Id] = FileTicks(FileFor(session.Id));
        }
    }

    /// <summary>把某个会话设为它所属上下文的当前会话。</summary>
    public void Activate(AgentSession session)
    {
        lock (_lock)
        {
            ActivateLocked(session);
        }
    }

    private void ActivateLocked(AgentSession session)
    {
        var key = ContextKeyFor(session);
        if (key.Length == 0) return;
        _cache[key] = session;
        _loadedTicks[session.Id] = FileTicks(FileFor(session.Id));
        WriteKey(key, session.Id);
        if (string.Equals(NormalizeScope(session.Scope), "courseware", StringComparison.OrdinalIgnoreCase))
            WriteKey(LastCoursewareKey, session.Id);
    }

    /// <summary>记住课程窗口当前停留的对话（重开窗口 / 重启 Nova 后恢复）。</summary>
    public void RememberLastCourseware(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        lock (_lock)
        {
            var s = _cache.Values.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal)) ?? LoadById(id);
            if (s is null) return;
            if (!string.Equals(NormalizeScope(s.Scope), "courseware", StringComparison.OrdinalIgnoreCase)) return;
            WriteKey(LastCoursewareKey, id);
        }
    }

    /// <summary>取上次停留的课程对话；文件已不存在 / 不是课程会话则返回 null。</summary>
    public AgentSession? LoadLastCourseware()
    {
        lock (_lock)
        {
            var s = LoadActiveByKey(LastCoursewareKey);
            if (s is null) return null;
            if (!string.Equals(NormalizeScope(s.Scope), "courseware", StringComparison.OrdinalIgnoreCase)) return null;
            return s;
        }
    }

    private void WriteKey(string key, string id)
    {
        try
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(KeyFileFor(key), id, new UTF8Encoding(false));
        }
        catch { /* 索引写不了不阻挡对话 */ }
    }

    private AgentSession? LoadActiveByKey(string key)
    {
        try
        {
            var keyFile = KeyFileFor(key);
            if (!File.Exists(keyFile)) return null;
            var id = File.ReadAllText(keyFile, Encoding.UTF8).Trim();
            if (id.Length == 0) return null;
            return LoadById(id);
        }
        catch { return null; }
    }

    private AgentSession? FindLatest(Func<AgentSession, bool> match)
    {
        try
        {
            if (!Directory.Exists(Root)) return null;
            var files = Directory.EnumerateFiles(Root, "s_*.json")
                .OrderByDescending(f =>
                {
                    try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MinValue; }
                });
            foreach (var f in files)
            {
                var s = LoadById(Path.GetFileNameWithoutExtension(f));
                if (s is null || !match(s)) continue;
                return s;
            }
        }
        catch { /* 扫描失败按没有处理 */ }
        return null;
    }

    /// <summary>列出某个上下文下的全部会话摘要（按最近更新倒序），供对话管理面板使用。</summary>
    public List<AgentSessionSummary> ListForContext(string scope, string coursewarePath = "", string workspacePath = "", int max = 200)
    {
        var list = new List<AgentSessionSummary>();
        try
        {
            if (!Directory.Exists(Root)) return list;
            var full = string.IsNullOrWhiteSpace(coursewarePath) ? "" : SafeFull(coursewarePath);
            var normScope = NormalizeScope(scope);
            var ws = (workspacePath ?? "").Trim();
            var files = Directory.EnumerateFiles(Root, "s_*.json")
                .OrderByDescending(f =>
                {
                    try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MinValue; }
                });
            foreach (var f in files)
            {
                if (list.Count >= max) break;
                var s = LoadById(Path.GetFileNameWithoutExtension(f));
                if (s is null) continue;
                bool match = full.Length > 0
                    ? !string.IsNullOrWhiteSpace(s.CoursewarePath) &&
                      string.Equals(SafeFull(s.CoursewarePath), full, StringComparison.OrdinalIgnoreCase)
                    : string.IsNullOrWhiteSpace(s.CoursewarePath) &&
                      string.Equals(NormalizeScope(s.Scope), normScope, StringComparison.OrdinalIgnoreCase) &&
                      string.Equals((s.WorkspacePath ?? "").Trim(), ws, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;
                list.Add(ToSummary(s));
            }
        }
        catch { /* 列表失败返回已有部分 */ }
        return list.OrderByDescending(x => x.UpdatedAt, StringComparer.Ordinal).ToList();
    }

    private static AgentSessionSummary ToSummary(AgentSession s)
    {
        var visible = s.Messages.Count(m => !m.Hidden && !string.IsNullOrWhiteSpace(m.Content) &&
                                            (m.Role == "user" || m.Role == "assistant"));
        return new AgentSessionSummary
        {
            Id = s.Id,
            Title = s.Title,
            Scope = s.Scope,
            CoursewarePath = s.CoursewarePath,
            WorkspacePath = s.WorkspacePath,
            CreatedAt = s.CreatedAt,
            UpdatedAt = s.UpdatedAt,
            MessageCount = visible,
            IsEmpty = s.Messages.Count == 0,
            Status = s.LastStatus,
        };
    }

    /// <summary>列出全部非空会话摘要（跨课件 / 跨上下文），按最近更新倒序，供全局历史对话面板分组展示。</summary>
    public List<AgentSessionSummary> ListAll(int max = 300)
    {
        var list = new List<AgentSessionSummary>();
        try
        {
            if (!Directory.Exists(Root)) return list;
            var files = Directory.EnumerateFiles(Root, "s_*.json")
                .OrderByDescending(f =>
                {
                    try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MinValue; }
                });
            foreach (var f in files)
            {
                if (list.Count >= max) break;
                var s = LoadById(Path.GetFileNameWithoutExtension(f));
                if (s is null || s.Messages.Count == 0) continue;
                list.Add(ToSummary(s));
            }
        }
        catch { /* 列表失败返回已有部分 */ }
        return list.OrderByDescending(x => x.UpdatedAt, StringComparer.Ordinal).ToList();
    }

    public AgentSession? LoadById(string id)
    {
        try
        {
            var p = FileFor(id);
            if (!File.Exists(p)) return null;
            return JsonSerializer.Deserialize<AgentSession>(File.ReadAllText(p, Encoding.UTF8), AgentJson.Options);
        }
        catch { return null; }
    }

    public void Save(AgentSession session)
    {
        lock (_lock)
        {
            try
            {
                session.UpdatedAt = DateTime.Now.ToString("O");
                Directory.CreateDirectory(Root);
                var p = FileFor(session.Id);
                var tmp = p + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(session, AgentJson.Options), new UTF8Encoding(false));
                try
                {
                    if (File.Exists(p)) File.Replace(tmp, p, null); else File.Move(tmp, p);
                }
                catch (IOException)
                {
                    File.Move(tmp, p, overwrite: true);
                }
                _loadedTicks[session.Id] = FileTicks(p);
            }
            catch { /* 会话丢失不挡对话 */ }
        }
    }

    /// <summary>重命名会话；标题为空则不改，返回更新后的会话。</summary>
    public AgentSession? Rename(string id, string title)
    {
        var clean = (title ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (clean.Length == 0) return null;
        if (clean.Length > 60) clean = clean[..60];
        lock (_lock)
        {
            AgentSession? s = _cache.Values.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));
            s ??= LoadById(id);
            if (s is null) return null;
            s.Title = clean;
            Save(s);
            return s;
        }
    }

    /// <summary>清空会话里的消息（保留会话本身），同时删掉这些消息引用的图片附件。</summary>
    public bool RemoveMessages(string id)
    {
        lock (_lock)
        {
            var s = _cache.Values.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal)) ?? LoadById(id);
            if (s is null) return false;
            AgentAttachmentStore.DeleteMessageAttachments(s.Messages);
            s.Messages.Clear();
            s.ContextUsedTokens = 0;
            s.ContextSummary = "";
            s.ContextCompactedCount = 0;
            s.LastStatus = "";
            Save(s);
            return true;
        }
    }

    public void RemoveMessages(AgentSession session)
    {
        AgentAttachmentStore.DeleteMessageAttachments(session.Messages);
        session.Messages.Clear();
        session.ContextUsedTokens = 0;
        session.ContextSummary = "";
        session.ContextCompactedCount = 0;
        session.LastStatus = "";
        Save(session);
    }

    /// <summary>删除会话文件，并清掉指向它的上下文索引。</summary>
    public bool Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (_lock)
        {
            try
            {
                var p = FileFor(id);
                if (!File.Exists(p)) return false;
                File.Delete(p);
                foreach (var k in _cache.Where(kv => string.Equals(kv.Value.Id, id, StringComparison.Ordinal))
                             .Select(kv => kv.Key).ToList())
                    _cache.Remove(k);
                _loadedTicks.Remove(id);
                try
                {
                    if (Directory.Exists(Root))
                        foreach (var kf in Directory.EnumerateFiles(Root, "key-*.txt"))
                        {
                            try
                            {
                                if (string.Equals(File.ReadAllText(kf, Encoding.UTF8).Trim(), id, StringComparison.Ordinal))
                                    File.Delete(kf);
                            }
                            catch { /* 单个索引删不掉不影响 */ }
                        }
                }
                catch { /* 忽略 */ }
                AgentAttachmentStore.DeleteSession(id);
                return true;
            }
            catch { return false; }
        }
    }

    /// <summary>清理当前上下文里没有任何消息的空对话（保留当前会话）。返回删除个数。</summary>
    public int DeleteEmptySessions(string scope, string coursewarePath = "", string workspacePath = "", string keepId = "")
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(Root)) return 0;
            var full = string.IsNullOrWhiteSpace(coursewarePath) ? "" : SafeFull(coursewarePath);
            var normScope = NormalizeScope(scope);
            var ws = (workspacePath ?? "").Trim();
            foreach (var f in Directory.EnumerateFiles(Root, "s_*.json").ToList())
            {
                var s = LoadById(Path.GetFileNameWithoutExtension(f));
                if (s is null) continue;
                if (s.Messages.Count > 0) continue;
                if (!string.IsNullOrWhiteSpace(keepId) && string.Equals(s.Id, keepId, StringComparison.Ordinal)) continue;
                bool match = full.Length > 0
                    ? !string.IsNullOrWhiteSpace(s.CoursewarePath) &&
                      string.Equals(SafeFull(s.CoursewarePath), full, StringComparison.OrdinalIgnoreCase)
                    : string.IsNullOrWhiteSpace(s.CoursewarePath) &&
                      string.Equals(NormalizeScope(s.Scope), normScope, StringComparison.OrdinalIgnoreCase) &&
                      string.Equals((s.WorkspacePath ?? "").Trim(), ws, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;
                if (Delete(s.Id)) removed++;
            }
        }
        catch { /* 清理失败返回已清数量 */ }
        return removed;
    }

    /// <summary>最近更新过的会话（给将来多会话列表用）。</summary>
    public List<AgentSession> ListRecent(int max = 20)
    {
        var list = new List<AgentSession>();
        try
        {
            if (!Directory.Exists(Root)) return list;
            foreach (var f in Directory.EnumerateFiles(Root, "s_*.json"))
            {
                var s = LoadById(Path.GetFileNameWithoutExtension(f));
                if (s is not null) list.Add(s);
            }
        }
        catch { /* 忽略 */ }
        return list.OrderByDescending(x => x.UpdatedAt, StringComparer.Ordinal).Take(max).ToList();
    }
}
