using System.IO;
using System.Text;
using System.Text.Json;

namespace Nova.Browser;

/// <summary>
/// 一次课堂事件：点名后的表扬 / 待改进 / 违纪记录。
/// 一条记录只说一件事，便于周月聚合，也便于事后核对（不是状态机，只追加）。
/// </summary>
public sealed class ClassroomObservation
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime At { get; set; } = DateTime.Now;
    public string ClassId { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string StudentNo { get; set; } = "";
    public string StudentName { get; set; } = "";

    /// <summary>praise（表扬）/ improve（待改进）/ violation（违纪）</summary>
    public string Kind { get; set; } = "praise";

    /// <summary>细分标签：answer / thinking / help / offtask / talk / sleep / late / nobook / nohw / other</summary>
    public string Tag { get; set; } = "";
    public string Note { get; set; } = "";
    public string Subject { get; set; } = "";
    public string LessonId { get; set; } = "";
    public bool Uploaded { get; set; }
}

/// <summary>标签词表：表扬 / 待改进 / 违纪各自一套，家长端看到的是具体行为而不是笼统评价。</summary>
public static class ObservationTags
{
    public static readonly (string Key, string Label)[] Praise =
    [
        ("answer", "回答到位"), ("thinking", "思路清晰"), ("progress", "进步明显"),
        ("help", "帮助同学"), ("board", "板演规范"), ("focus", "专注认真"),
    ];

    public static readonly (string Key, string Label)[] Improve =
    [
        ("offtask", "走神"), ("confuse", "理解偏差"), ("express", "表达不清"),
        ("practice", "需要多练"), ("homework", "作业未改"),
    ];

    public static readonly (string Key, string Label)[] Violation =
    [
        ("talk", "上课说话"), ("murmur", "碎碎念"), ("interrupt", "插嘴"),
        ("defy", "顶撞老师"), ("sleep", "打瞌睡"), ("phone", "玩手机"),
        ("late", "迟到"), ("nobook", "未带书"), ("nohw", "未完成作业"), ("other", "其他"),
    ];

    public static (string Key, string Label)[] For(string kind) => kind switch
    {
        "violation" => Violation,
        "improve" => Improve,
        _ => Praise,
    };

    public static string Label(string kind, string key)
    {
        foreach (var (k, l) in For(kind)) if (k == key) return l;
        return key;
    }

    public static string KindLabel(string kind) => kind switch
    {
        "violation" => "违纪",
        "improve" => "待改进",
        _ => "表扬",
    };
}

/// <summary>按学生聚合后的计数（本周 / 本月 / 今日都用它）。</summary>
public sealed class ObservationTally
{
    public string Name { get; init; } = "";
    public string No { get; init; } = "";
    public int Praise { get; set; }
    public int Improve { get; set; }
    public int Violation { get; set; }
}

/// <summary>
/// 课堂观察的本地仓库：JSONL 追加写，掉电不丢；登录校园账号后批量上传，成功后回写标记。
/// 没网 / 没登录就攒着，绝不影响上课。
/// </summary>
public static class ClassroomObservationStore
{
    private static readonly object Gate = new();

    public static string FilePath
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nova");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "classroom-observations.jsonl");
        }
    }

    public static void Add(ClassroomObservation record)
    {
        try
        {
            lock (Gate)
            {
                File.AppendAllText(FilePath,
                    JsonSerializer.Serialize(record) + Environment.NewLine, new UTF8Encoding(false));
            }
        }
        catch
        {
            // 本地写失败不影响课堂，下一次操作再试
        }
    }

    public static List<ClassroomObservation> LoadAll()
    {
        var list = new List<ClassroomObservation>();
        try
        {
            if (!File.Exists(FilePath)) return list;
            string[] lines;
            lock (Gate) lines = File.ReadAllLines(FilePath, Encoding.UTF8);
            foreach (var line in lines)
            {
                if (line.Length == 0) continue;
                try
                {
                    var item = JsonSerializer.Deserialize<ClassroomObservation>(line);
                    if (item is not null) list.Add(item);
                }
                catch
                {
                    // 单行损坏（手动改过）跳过，不影响其余记录
                }
            }
        }
        catch
        {
            // 读失败返回已读到的部分
        }
        return list;
    }

    private static bool RewriteAll(List<ClassroomObservation> items)
    {
        try
        {
            lock (Gate)
            {
                var sb = new StringBuilder();
                foreach (var item in items) sb.Append(JsonSerializer.Serialize(item)).Append(Environment.NewLine);
                File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>改一条记录（类型 / 标签 / 备注）；改完标记未上传，下次自动补传。</summary>
    public static bool Update(ClassroomObservation updated)
    {
        var all = LoadAll();
        var index = all.FindIndex(r => r.Id == updated.Id);
        if (index < 0) return false;
        updated.Uploaded = false;
        all[index] = updated;
        return RewriteAll(all);
    }

    public static bool Delete(string id)
    {
        var all = LoadAll();
        if (all.RemoveAll(r => r.Id == id) == 0) return false;
        return RewriteAll(all);
    }

    public static List<ClassroomObservation> Load(DateTime from, DateTime to)
    {
        return LoadAll().Where(r => r.At >= from && r.At < to).ToList();
    }

    /// <summary>按学生聚合；classId 为空表示不按班级过滤（课堂工具里通常只有一个班）。</summary>
    public static List<ObservationTally> Tally(DateTime from, DateTime to, string classId)
    {
        var map = new Dictionary<string, ObservationTally>();
        foreach (var r in Load(from, to))
        {
            if (classId.Length > 0 && r.ClassId.Length > 0 && r.ClassId != classId) continue;
            var key = r.StudentNo.Length > 0 ? r.StudentNo : r.StudentName;
            if (key.Length == 0) continue;
            if (!map.TryGetValue(key, out var t))
            {
                t = new ObservationTally { Name = r.StudentName, No = r.StudentNo };
                map[key] = t;
            }
            switch (r.Kind)
            {
                case "violation": t.Violation++; break;
                case "improve": t.Improve++; break;
                default: t.Praise++; break;
            }
        }
        return map.Values
            .OrderByDescending(t => t.Violation)
            .ThenByDescending(t => t.Praise)
            .ToList();
    }

    public static (int Praise, int Improve, int Violation) Counts(DateTime from, DateTime to, string classId)
    {
        var list = Load(from, to);
        if (classId.Length > 0)
            list = list.Where(r => r.ClassId.Length == 0 || r.ClassId == classId).ToList();
        return (
            list.Count(r => r.Kind == "praise"),
            list.Count(r => r.Kind == "improve"),
            list.Count(r => r.Kind == "violation"));
    }

    /// <summary>本周一 0 点 → 下周一 0 点。</summary>
    public static (DateTime From, DateTime To) ThisWeek()
    {
        var today = DateTime.Today;
        var offset = ((int)today.DayOfWeek + 6) % 7;   // 周一 = 0
        var from = today.AddDays(-offset);
        return (from, from.AddDays(7));
    }

    /// <summary>把未上传的记录推给云端；返回成功上传的条数（失败返回 0，不抛异常）。</summary>
    public static async Task<int> UploadPendingAsync(CancellationToken ct = default)
    {
        try
        {
            if (!File.Exists(FilePath)) return 0;
            string[] lines;
            lock (Gate) lines = File.ReadAllLines(FilePath, Encoding.UTF8);
            var pending = new List<(int Index, ClassroomObservation Item)>();
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                try
                {
                    var item = JsonSerializer.Deserialize<ClassroomObservation>(lines[i]);
                    if (item is { Uploaded: false }) pending.Add((i, item));
                }
                catch
                {
                    // 跳过坏行
                }
            }
            if (pending.Count == 0) return 0;

            var batch = pending.Take(200).Select(p => new
            {
                id = p.Item.Id,
                at = p.Item.At.ToString("o"),
                class_id = p.Item.ClassId,
                class_name = p.Item.ClassName,
                student_no = p.Item.StudentNo,
                student_name = p.Item.StudentName,
                kind = p.Item.Kind,
                tag = p.Item.Tag,
                note = p.Item.Note,
                subject = p.Item.Subject,
                lesson_id = p.Item.LessonId,
            }).ToList();

            var (ok, _, _) = await CampusAuth.Shared.PostJsonAsync("/nova/observations", new { items = batch }, ct);
            if (!ok) return 0;

            var done = pending.Take(200).Select(p => p.Index).ToHashSet();
            for (var i = 0; i < lines.Length; i++)
            {
                if (!done.Contains(i)) continue;
                try
                {
                    var item = JsonSerializer.Deserialize<ClassroomObservation>(lines[i]);
                    if (item is null) continue;
                    item.Uploaded = true;
                    lines[i] = JsonSerializer.Serialize(item);
                }
                catch
                {
                    // 单行失败保持原样，下次重传
                }
            }
            lock (Gate) File.WriteAllLines(FilePath, lines, new UTF8Encoding(false));
            return done.Count;
        }
        catch
        {
            return 0;
        }
    }
}
