using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nova.Browser;

/// <summary>
/// 整课课件配套的外部源文件快照（lesson.yaml / 教案 .md）：产出时记进 sidecar，
/// 播放前据此发现外部版本升级并给出变化摘要；确认后按新版本重编课件。
/// </summary>
public sealed class DeckSources
{
    public string YamlPath { get; set; } = "";
    public string YamlHash { get; set; } = "";
    public string YamlText { get; set; } = "";
    public string MdPath { get; set; } = "";
    public string MdHash { get; set; } = "";
    public string MdText { get; set; } = "";
    /// <summary>老师选过「暂不升级」的版本哈希：同一个外部版本不再反复弹框。</summary>
    public string YamlSkipped { get; set; } = "";
    public string MdSkipped { get; set; } = "";

    public bool HasAny => YamlPath.Length > 0 || MdPath.Length > 0;

    private static readonly JsonSerializerOptions SidecarOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Hash(string? text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? ""))).ToLowerInvariant();

    /// <summary>记下产出时实际使用的外部文件内容；文件不存在或不是文本源则跳过。</summary>
    public static DeckSources Build(string? yamlPath, string? yamlText, string? mdPath, string? mdText)
    {
        var s = new DeckSources();
        if (!string.IsNullOrWhiteSpace(yamlPath) && File.Exists(yamlPath))
        {
            var p = Path.GetFullPath(yamlPath);
            var text = yamlText ?? "";
            if (text.Length == 0)
            {
                try { text = File.ReadAllText(p, Encoding.UTF8); } catch { /* 读不到就不记 */ }
            }
            if (text.Length > 0)
            {
                s.YamlPath = p;
                s.YamlText = text;
                s.YamlHash = Hash(text);
            }
        }
        if (!string.IsNullOrWhiteSpace(mdPath) && File.Exists(mdPath))
        {
            var ext = Path.GetExtension(mdPath).ToLowerInvariant();
            if (ext is ".md" or ".markdown")
            {
                var p = Path.GetFullPath(mdPath);
                var text = mdText ?? "";
                if (text.Length == 0)
                {
                    try { text = File.ReadAllText(p, Encoding.UTF8); } catch { /* 读不到就不记 */ }
                }
                if (text.Length > 0)
                {
                    s.MdPath = p;
                    s.MdText = text;
                    s.MdHash = Hash(text);
                }
            }
        }
        return s;
    }

    public JsonObject ToJson() => new()
    {
        ["yamlPath"] = YamlPath,
        ["yamlHash"] = YamlHash,
        ["yamlText"] = YamlText,
        ["mdPath"] = MdPath,
        ["mdHash"] = MdHash,
        ["mdText"] = MdText,
        ["yamlSkipped"] = YamlSkipped,
        ["mdSkipped"] = MdSkipped,
    };

    public static DeckSources FromJson(JsonNode? node)
    {
        var s = new DeckSources();
        if (node is not JsonObject o) return s;
        static string Get(JsonObject obj, string key)
            => obj.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var x)
                ? x ?? "" : "";
        s.YamlPath = Get(o, "yamlPath");
        s.YamlHash = Get(o, "yamlHash");
        s.YamlText = Get(o, "yamlText");
        s.MdPath = Get(o, "mdPath");
        s.MdHash = Get(o, "mdHash");
        s.MdText = Get(o, "mdText");
        s.YamlSkipped = Get(o, "yamlSkipped");
        s.MdSkipped = Get(o, "mdSkipped");
        return s;
    }

    /// <summary>把最新快照写回 sidecar（保留其它字段）：升级接受 / 暂不升级 / 重新生成时用。</summary>
    public static void PatchSidecar(string sidecarPath, DeckSources s)
    {
        try
        {
            JsonObject obj;
            if (File.Exists(sidecarPath) &&
                JsonNode.Parse(File.ReadAllText(sidecarPath, Encoding.UTF8)) is JsonObject existing)
                obj = existing;
            else obj = new JsonObject();
            obj["sources"] = s.ToJson();
            File.WriteAllText(sidecarPath, obj.ToJsonString(SidecarOpts), new UTF8Encoding(false));
        }
        catch { /* 元数据失败不影响课件 */ }
    }

    /// <summary>教案 MD 的简要差异：字数变化 + 增删行数 + 前几条增删内容。</summary>
    public static string MdDiffSummary(string oldText, string newText)
    {
        oldText ??= "";
        newText ??= "";
        var a = Lines(oldText);
        var b = Lines(newText);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var l in a) counts[l] = counts.GetValueOrDefault(l) + 1;
        var added = new List<string>();
        foreach (var l in b)
        {
            if (counts.TryGetValue(l, out var c) && c > 0) counts[l] = c - 1;
            else added.Add(l);
        }
        var removed = new List<string>();
        foreach (var l in a)
        {
            if (counts.TryGetValue(l, out var c) && c > 0) { counts[l] = c - 1; removed.Add(l); }
        }
        var sb = new StringBuilder();
        sb.Append($"字数 {oldText.Length} → {newText.Length}");
        if (added.Count + removed.Count == 0)
            return sb.Append("\n（仅空白 / 标点有调整）").ToString();
        sb.Append($" · 新增 {added.Count} 行 · 删除 {removed.Count} 行");
        foreach (var l in added.Take(3)) sb.Append("\n+ ").Append(Snip(l, 34));
        foreach (var l in removed.Take(2)) sb.Append("\n− ").Append(Snip(l, 34));
        if (added.Count > 3 || removed.Count > 2) sb.Append("\n……");
        return sb.ToString();
    }

    private static List<string> Lines(string text)
    {
        var list = new List<string>();
        foreach (var raw in (text ?? "").Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length > 0) list.Add(line);
        }
        return list;
    }

    private static string Snip(string s, int max)
    {
        s = string.Join(" ", s.Split(new[] { '\r', '\n', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries));
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>把多行摘要压到最多 <paramref name="max"/> 行，避免确认框过高。</summary>
    public static string LimitLines(string text, int max)
    {
        var lines = (text ?? "").Replace("\r", "").Split('\n');
        if (lines.Length <= max) return text ?? "";
        var head = string.Join("\n", lines.Take(max));
        return head + $"\n……（其余 {lines.Length - max} 行略）";
    }
}
