using System.IO;
using System.Text;
using System.Text.Json;

namespace Nova.Browser.Agent;

/// <summary>一条长期记忆：跨课件沉淀的老师偏好 / 教学经验 / 避坑规则。</summary>
public sealed class AgentMemoryEntry
{
    public string Id { get; set; } = "";
    public string Content { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public string CreatedAt { get; set; } = DateTime.Now.ToString("O");
    public string UpdatedAt { get; set; } = DateTime.Now.ToString("O");
    public string ArchivedAt { get; set; } = "";
    public int Uses { get; set; }
}

/// <summary>
/// 长期记忆存储：DataRoot/agent/memory/memory.json（可直接人工编辑）。
/// 容量：上限 1000 条 / 单条 ≤6000 字 / 活跃总量 ≤20 万字 / 标签 ≤16 个；
/// 超出预算不再静默删除，而是把最久未用/最少使用的旧条目追加到 memory-archive.jsonl 归档；
/// 模型也可用 memory.compact 让 LLM 合并压缩旧条目（原条目同样归档）。
/// </summary>
public static class AgentMemoryStore
{
    public const int MaxEntries = 1000;
    public const int MaxContentLength = 6000;
    public const int MaxTags = 16;
    public const int MaxTagLength = 24;
    public const int MaxTotalChars = 200_000;
    private static readonly object Lock = new();

    public static string Root => Path.Combine(App.DataRoot, "agent", "memory");
    public static string FilePath => Path.Combine(Root, "memory.json");
    public static string ArchivePath => Path.Combine(Root, "memory-archive.jsonl");

    public static List<AgentMemoryEntry> Load()
    {
        lock (Lock)
        {
            try
            {
                if (!File.Exists(FilePath)) return [];
                var list = JsonSerializer.Deserialize<List<AgentMemoryEntry>>(File.ReadAllText(FilePath, Encoding.UTF8), AgentJson.Options);
                return list ?? [];
            }
            catch { return []; }
        }
    }

    public static void Save(List<AgentMemoryEntry> list)
    {
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(Root);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(list, AgentJson.Options), new UTF8Encoding(false));
                try
                {
                    if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                    else File.Move(tmp, FilePath);
                }
                catch (IOException)
                {
                    File.Move(tmp, FilePath, overwrite: true);
                }
            }
            catch { /* 记忆写失败不影响对话 */ }
        }
    }

    /// <summary>检索记忆：query 按空格/逗号分关键词，命中正文 +2、命中标签 +1；tags 先按标签过滤；不传 query 返回最近更新。</summary>
    public static List<AgentMemoryEntry> Search(string? query = null, IEnumerable<string>? tags = null, int limit = 10)
    {
        limit = Math.Clamp(limit, 1, 50);
        var all = Load();
        var wantTags = (tags ?? []).Select(t => (t ?? "").Trim()).Where(t => t.Length > 0).ToList();
        IEnumerable<AgentMemoryEntry> seq = all;
        if (wantTags.Count > 0)
        {
            seq = seq.Where(e => e.Tags.Any(t =>
                wantTags.Any(w => t.Contains(w, StringComparison.OrdinalIgnoreCase) || w.Contains(t, StringComparison.OrdinalIgnoreCase))));
        }
        var q = (query ?? "").Trim();
        var tokens = q.Length == 0
            ? new List<string>()
            : q.Split([' ', '\t', '\r', '\n', ',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries).ToList();
        if (tokens.Count == 0)
        {
            return seq.OrderByDescending(e => e.UpdatedAt, StringComparer.Ordinal).Take(limit).ToList();
        }
        return seq
            .Select(e =>
            {
                var score = 0;
                foreach (var tok in tokens)
                {
                    if (e.Content.Contains(tok, StringComparison.OrdinalIgnoreCase)) score += 2;
                    if (e.Tags.Any(t => t.Contains(tok, StringComparison.OrdinalIgnoreCase))) score += 1;
                }
                return (Entry: e, Score: score);
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Entry.UpdatedAt, StringComparer.Ordinal)
            .Take(limit)
            .Select(x => x.Entry)
            .ToList();
    }

    /// <summary>写入或更新记忆：同 id 更新；否则相同正文自动去重；超出容量预算时归档最久未用/最少使用的旧条目。</summary>
    public static (AgentMemoryEntry Entry, bool Created, int Archived) Write(string content, IEnumerable<string>? tags = null, string? id = null)
    {
        var text = Normalize(content);
        if (text.Length > MaxContentLength) text = text[..MaxContentLength];
        var cleanTags = (tags ?? [])
            .Select(t => (t ?? "").Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxTags)
            .Select(t => t.Length > MaxTagLength ? t[..MaxTagLength] : t)
            .ToList();
        lock (Lock)
        {
            var list = Load();
            var now = DateTime.Now.ToString("O");
            AgentMemoryEntry? hit = null;
            if (!string.IsNullOrWhiteSpace(id))
                hit = list.FirstOrDefault(e => string.Equals(e.Id, id.Trim(), StringComparison.Ordinal));
            if (hit is null && text.Length > 0)
                hit = list.FirstOrDefault(e => string.Equals(Normalize(e.Content), text, StringComparison.OrdinalIgnoreCase));
            var created = hit is null;
            if (hit is null)
            {
                hit = new AgentMemoryEntry
                {
                    Id = "m_" + Guid.NewGuid().ToString("N")[..10],
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                list.Add(hit);
            }
            hit.Content = text;
            if (cleanTags.Count > 0) hit.Tags = cleanTags;
            hit.UpdatedAt = now;

            var archived = 0;
            if (list.Count > MaxEntries || TotalChars(list) > MaxTotalChars)
            {
                var removed = new List<AgentMemoryEntry>();
                var total = TotalChars(list);
                foreach (var victim in list.Where(e => !string.Equals(e.Id, hit.Id, StringComparison.Ordinal))
                             .OrderBy(e => e.Uses)
                             .ThenBy(e => e.UpdatedAt, StringComparer.Ordinal)
                             .ToList())
                {
                    if (list.Count <= MaxEntries && total <= MaxTotalChars) break;
                    list.Remove(victim);
                    removed.Add(victim);
                    total -= victim.Content.Length;
                }
                if (removed.Count > 0)
                {
                    AppendArchive(removed, "overflow");
                    archived = removed.Count;
                }
            }
            Save(list);
            return (hit, created, archived);
        }
    }

    public static bool Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (Lock)
        {
            var list = Load();
            var n = list.RemoveAll(e => string.Equals(e.Id, id.Trim(), StringComparison.Ordinal));
            if (n == 0) return false;
            Save(list);
            return true;
        }
    }

    /// <summary>批量移除活跃记忆（不归档；归档请先调 Archive）。返回移除条数。</summary>
    public static int RemoveMany(IEnumerable<string> ids)
    {
        var set = ids.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToHashSet(StringComparer.Ordinal);
        if (set.Count == 0) return 0;
        lock (Lock)
        {
            var list = Load();
            var n = list.RemoveAll(e => set.Contains(e.Id));
            if (n > 0) Save(list);
            return n;
        }
    }

    /// <summary>把条目追加到 memory-archive.jsonl（原文保留，供老师查阅/恢复）。返回归档条数。</summary>
    public static int Archive(IEnumerable<AgentMemoryEntry> entries, string reason = "")
    {
        var list = entries?.Where(e => e is not null).ToList() ?? [];
        if (list.Count == 0) return 0;
        AppendArchive(list, reason);
        return list.Count;
    }

    /// <summary>记录命中次数（供容量淘汰/压缩时判断重要程度）。</summary>
    public static void Touch(IEnumerable<string> ids)
    {
        var set = ids.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToHashSet(StringComparer.Ordinal);
        if (set.Count == 0) return;
        lock (Lock)
        {
            var list = Load();
            var changed = false;
            foreach (var e in list)
            {
                if (!set.Contains(e.Id)) continue;
                e.Uses++;
                changed = true;
            }
            if (changed) Save(list);
        }
    }

    private static void AppendArchive(IEnumerable<AgentMemoryEntry> entries, string reason)
    {
        try
        {
            Directory.CreateDirectory(Root);
            var now = DateTime.Now.ToString("O");
            var sb = new StringBuilder();
            foreach (var e in entries)
            {
                e.ArchivedAt = now;
                sb.Append(JsonSerializer.Serialize(e, AgentJson.Options)).Append('\n');
            }
            File.AppendAllText(ArchivePath, sb.ToString(), new UTF8Encoding(false));
        }
        catch { /* 归档失败不阻挡记忆写入 */ }
    }

    private static int TotalChars(List<AgentMemoryEntry> list)
    {
        var total = 0;
        foreach (var e in list) total += e.Content.Length;
        return total;
    }

    private static string Normalize(string? content)
        => string.Join(" ", (content ?? "").Replace("\r", " ").Replace("\n", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim();
}
