using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser.Agent;

/// <summary>
/// 每次落盘前给课件拍一份快照（HTML + sidecar 复制到独立目录），
/// 对话里可以按 checkpoint 一键回退；与编辑器手工保存/生成共用同一目录。
/// </summary>
public static class AgentCheckpointStore
{
    private sealed class Meta
    {
        public string Id { get; set; } = "";
        public string CoursewarePath { get; set; } = "";
        public string Source { get; set; } = "";
        public string Note { get; set; } = "";
        public string CreatedAt { get; set; } = "";
    }

    public static string Root => Path.Combine(App.DataRoot, "agent", "checkpoints");

    private static string Key(string coursewarePath)
    {
        var norm = Path.GetFullPath(coursewarePath).ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(norm)))[..16].ToLowerInvariant();
    }

    private static string DirFor(string coursewarePath) => Path.Combine(Root, Key(coursewarePath));

    /// <summary>给当前课件拍快照；课件文件还不存在（首次生成）时返回空串。</summary>
    public static string Create(string coursewarePath, string source, string note)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(coursewarePath) || !File.Exists(coursewarePath)) return "";
            var id = "cp_" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "_" + Guid.NewGuid().ToString("N")[..6];
            var dir = Path.Combine(DirFor(coursewarePath), id);
            Directory.CreateDirectory(dir);
            File.Copy(coursewarePath, Path.Combine(dir, "html.bak"), overwrite: true);
            var sidecar = Path.ChangeExtension(coursewarePath, ".json");
            if (File.Exists(sidecar))
                File.Copy(sidecar, Path.Combine(dir, "sidecar.bak"), overwrite: true);
            var meta = new Meta
            {
                Id = id,
                CoursewarePath = Path.GetFullPath(coursewarePath),
                Source = source,
                Note = note,
                CreatedAt = DateTime.Now.ToString("O"),
            };
            File.WriteAllText(Path.Combine(dir, "meta.json"),
                JsonSerializer.Serialize(meta, AgentJson.Options), new UTF8Encoding(false));
            return id;
        }
        catch
        {
            return "";
        }
    }

    public sealed class RevertResult
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public string Note { get; init; } = "";
        public string CheckpointId { get; init; } = "";
    }

    /// <summary>把指定（或最近一个）快照复制回课件文件。</summary>
    public static RevertResult Revert(string coursewarePath, string? checkpointId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(coursewarePath)) return new RevertResult { Error = "当前没有选中课件" };
            var root = DirFor(coursewarePath);
            if (!Directory.Exists(root)) return new RevertResult { Error = "没有可回退的历史版本" };

            DirectoryInfo? dir = null;
            if (!string.IsNullOrWhiteSpace(checkpointId))
            {
                var candidate = Directory.EnumerateDirectories(root)
                    .FirstOrDefault(d => string.Equals(Path.GetFileName(d), checkpointId, StringComparison.OrdinalIgnoreCase));
                if (candidate is not null) dir = new DirectoryInfo(candidate);
            }
            dir ??= Directory.EnumerateDirectories(root)
                .Select(d => new DirectoryInfo(d))
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .FirstOrDefault();
            if (dir is null) return new RevertResult { Error = "没有可回退的历史版本" };

            var htmlBak = Path.Combine(dir.FullName, "html.bak");
            if (!File.Exists(htmlBak)) return new RevertResult { Error = "这份历史版本缺少备份文件" };
            File.Copy(htmlBak, coursewarePath, overwrite: true);
            var sidecarBak = Path.Combine(dir.FullName, "sidecar.bak");
            var sidecar = Path.ChangeExtension(coursewarePath, ".json");
            if (File.Exists(sidecarBak)) File.Copy(sidecarBak, sidecar, overwrite: true);
            else if (File.Exists(sidecar)) File.Delete(sidecar);

            var note = "";
            try
            {
                var metaFile = Path.Combine(dir.FullName, "meta.json");
                if (File.Exists(metaFile) && JsonNode.Parse(File.ReadAllText(metaFile)) is JsonObject o)
                    note = o["note"]?.ToString() ?? "";
            }
            catch { /* note 不是关键 */ }

            return new RevertResult { Ok = true, Note = note, CheckpointId = dir.Name };
        }
        catch (Exception ex)
        {
            return new RevertResult { Error = "回退失败：" + ex.GetBaseException().Message };
        }
    }

    /// <summary>列出某课件最近的 checkpoint（新→旧），给将来的历史列表/按版本回退用。</summary>
    public static List<(string Id, string Note, DateTime At)> List(string coursewarePath, int max = 10)
    {
        var list = new List<(string, string, DateTime)>();
        try
        {
            var root = DirFor(coursewarePath);
            if (!Directory.Exists(root)) return list;
            foreach (var dir in Directory.EnumerateDirectories(root).OrderByDescending(d => Directory.GetLastWriteTimeUtc(d)).Take(max))
            {
                var note = "";
                try
                {
                    var mf = Path.Combine(dir, "meta.json");
                    if (File.Exists(mf) && JsonNode.Parse(File.ReadAllText(mf)) is JsonObject o)
                        note = o["note"]?.ToString() ?? "";
                }
                catch { /* ignore */ }
                list.Add((Path.GetFileName(dir), note, Directory.GetLastWriteTime(dir)));
            }
        }
        catch { /* ignore */ }
        return list;
    }
}
