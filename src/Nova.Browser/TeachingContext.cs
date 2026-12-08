using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;

namespace Nova.Browser;

/// <summary>
/// 教学上下文：此刻在教哪个学期 / 年级 / 学科 / 教材 / 章节 / 班级。
/// <para>
/// 老师只需要在「教学工作台」顶部选一次，之后新建的讲题课件、整课课件、教案、练习单、课堂讲评、
/// 错题单都会自动带上这些标签；云端与手机按这些标签筛选，形成「按章节备课」。
/// </para>
/// <para>
/// 落盘在 <c>%AppData%\Nova\teaching-context.json</c>（登录时按账号分成 teaching-context.u&lt;账号&gt;.json），
/// 只是这台电脑上的界面选择，不随课件同步。同一台电脑换账号会各用各的上下文。
/// </para>
/// </summary>
public sealed class TeachingContext
{
    /// <summary>上下文文件：按校园账号分开（未登录用 teaching-context.json）。</summary>
    private static string StorePath
    {
        get
        {
            var suffix = "";
            try
            {
                if (CampusAuth.Shared.IsLoggedIn && CampusAuth.Shared.UserNo > 0)
                    suffix = ".u" + CampusAuth.Shared.UserNo;
            }
            catch { /* 账号状态不可用时用本机默认 */ }
            var path = Path.Combine(App.DataRoot, "teaching-context" + suffix + ".json");
            // 升级后第一次登录：把原来全局那份抄给本账号，老师不用重选一次
            if (suffix.Length > 0 && !File.Exists(path))
            {
                var legacy = Path.Combine(App.DataRoot, "teaching-context.json");
                try { if (File.Exists(legacy)) File.Copy(legacy, path); } catch { /* 抄不过来就重选 */ }
            }
            return path;
        }
    }

    private static readonly object Gate = new();
    private static TeachingContext? _current;

    /// <summary>切换账号后丢掉内存里的上下文，下一次读 <see cref="Current"/> 时按新账号的文件重新加载。</summary>
    public static void Invalidate()
    {
        lock (Gate) _current = null;
    }

    public string Term { get; set; } = TeachingCurriculum.CurrentTerm();
    public string Grade { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Textbook { get; set; } = "";
    public string ChapterId { get; set; } = "";
    public string ChapterName { get; set; } = "";
    public string ChapterPath { get; set; } = "";
    public string ClassIds { get; set; } = "";

    public static TeachingContext Current
    {
        get
        {
            lock (Gate)
            {
                if (_current is not null) return _current;
                try
                {
                    if (File.Exists(StorePath))
                        _current = JsonSerializer.Deserialize<TeachingContext>(File.ReadAllText(StorePath));
                }
                catch { /* 损坏时用默认 */ }
                return _current ??= new TeachingContext();
            }
        }
    }

    public void Save()
    {
        lock (Gate)
        {
            _current = this;
            try
            {
                Directory.CreateDirectory(App.DataRoot);
                File.WriteAllText(StorePath, JsonSerializer.Serialize(this, JsonOpts));
            }
            catch { /* 只读目录时仅本次生效 */ }
        }
    }

    /// <summary>选了章节：同时记 id / 名称 / 祖先 id 链。</summary>
    public void SetChapter(TeachingCurriculum.Node? node)
    {
        if (node is null)
        {
            ChapterId = ChapterName = ChapterPath = "";
            return;
        }
        ChapterId = node.Id;
        ChapterName = node.Name;
        ChapterPath = string.Join("/", TeachingCurriculum.PathIds(node));
        if (node.Grade.Length > 0) Grade = node.Grade;
        if (node.Subject.Length > 0) Subject = node.Subject;
        if (node.Textbook.Length > 0) Textbook = node.Textbook;
    }

    /// <summary>给 sidecar 补默认元数据（已有值的字段不覆盖，生成器写得更准）。</summary>
    public void Apply(JsonObject obj, string kind)
    {
        if (kind.Length > 0 && !Has(obj, "kind")) obj["kind"] = kind;
        SetIfEmpty(obj, "term", Term);
        SetIfEmpty(obj, "grade", Grade);
        SetIfEmpty(obj, "subject", Subject);
        SetIfEmpty(obj, "textbook", Textbook);
        SetIfEmpty(obj, "chapter", ChapterId);
        SetIfEmpty(obj, "chapter_name", ChapterName);
        if (ChapterPath.Length > 0 && !Has(obj, "chapter_path"))
            obj["chapter_path"] = new JsonArray(ChapterPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        SetIfEmpty(obj, "class_ids", ClassIds);
        if (!Has(obj, "context_at")) obj["context_at"] = DateTime.Now.ToString("s");
    }

    /// <summary>写课件旁边的 sidecar：原有的 title / grade / subject 保留，缺的按上下文补齐。</summary>
    public static void WriteSidecar(string htmlPath, object payload, string kind)
    {
        try
        {
            var path = Path.ChangeExtension(htmlPath, ".json");
            var node = JsonSerializer.SerializeToNode(payload, JsonOpts) as JsonObject ?? new JsonObject();
            Current.Apply(node, kind);
            // 兜底内容（错例 / 追问 / 变式）和课堂小结按题存在同一个 sidecar 里，重新生成或补标签时原样带过去
            if (File.Exists(path))
            {
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject old)
                        foreach (var key in new[] { "fallback", "summary" })
                            if (node[key] is null && old[key] is JsonNode keep)
                                node[key] = keep.DeepClone();
                }
                catch { /* 旧 sidecar 坏了就算了，不影响新内容 */ }
            }
            File.WriteAllText(path, node.ToJsonString(JsonOpts));
        }
        catch { /* 元数据失败不影响文件本身 */ }
    }

    /// <summary>
    /// 云端用的精简元数据：只取白名单字段，避免把整份 HTML 塞进数据库。
    /// 没有 sidecar 时返回空串（云端就按「未归类」处理）。
    /// </summary>
    public static string BuildMetaJson(string fullPath)
    {
        try
        {
            var sidecar = Path.ChangeExtension(fullPath, ".json");
            if (!File.Exists(sidecar)) return "";
            using var doc = JsonDocument.Parse(File.ReadAllText(sidecar));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return "";
            var root = doc.RootElement;
            var meta = new JsonObject();
            foreach (var key in MetaKeys)
            {
                if (!root.TryGetProperty(key, out var v)) continue;
                switch (v.ValueKind)
                {
                    case JsonValueKind.String:
                        var s = v.GetString() ?? "";
                        if (s.Length > 0) meta[key] = s.Length > 200 ? s[..200] : s;
                        break;
                    case JsonValueKind.Number:
                    case JsonValueKind.True:
                    case JsonValueKind.False:
                        meta[key] = v.ToString();
                        break;
                    case JsonValueKind.Array:
                        var arr = new JsonArray();
                        foreach (var x in v.EnumerateArray())
                        {
                            if (x.ValueKind != JsonValueKind.String) continue;
                            var t = x.GetString() ?? "";
                            if (t.Length > 0) arr.Add(t.Length > 120 ? t[..120] : t);
                        }
                        if (arr.Count > 0) meta[key] = arr;
                        break;
                }
            }
            return meta.Count == 0 ? "" : meta.ToJsonString(JsonOpts);
        }
        catch { return ""; }
    }

    private static readonly string[] MetaKeys =
    [
        "kind", "title", "grade", "term", "subject", "textbook", "chapter", "chapter_name",
        "chapter_path", "knowledge_points", "tags", "class_ids",
        // 备课包：教案 / 整课 / 练习共享同一 pack_id，换电脑与手机端也能认出同一课
        "pack_id", "pack_role", "pack_title",
    ];

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static bool Has(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var v) || v is null) return false;
        return v is not JsonValue jv || (jv.TryGetValue<string>(out var s) && s.Length > 0);
    }

    private static void SetIfEmpty(JsonObject obj, string key, string value)
    {
        if (value.Length == 0 || Has(obj, key)) return;
        obj[key] = value;
    }
}
