using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nova.Browser;

/// <summary>错题本中的一条记录：按学生 / 班级 / 知识点归档，便于讲评与复习。</summary>
public sealed class MistakeEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public DateTime Date { get; set; } = DateTime.Now;
    public string Grade { get; set; } = "";
    public string Subject { get; set; } = "数学";
    public string ClassName { get; set; } = "";
    public string Student { get; set; } = "";
    public string Topic { get; set; } = "";
    public string ErrorType { get; set; } = "概念不清";
    public string Q { get; set; } = "";
    public string Answer { get; set; } = "";
    public string Note { get; set; } = "";

    [JsonIgnore]
    public string Head => Q.Replace("\r", " ").Replace("\n", " ").Trim();

    [JsonIgnore]
    public string Meta => string.Join(" · ", new[]
        {
            Date.ToString("MM-dd"), ClassName, Student, Topic, ErrorType,
        }.Where(x => x.Length > 0));
}

/// <summary>错题本本地存储（文档\Nova讲题课件\错题本.json）。</summary>
public static class MistakeBookStore
{
    private static string FilePath => Path.Combine(AppSettings.GetLessonFolder(), "错题本.json");

    public static List<MistakeEntry> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            var list = JsonSerializer.Deserialize<List<MistakeEntry>>(File.ReadAllText(FilePath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            foreach (var e in list)
            {
                e.Grade = e.Grade ?? "";
                e.Subject = e.Subject ?? "";
                e.ClassName = e.ClassName ?? "";
                e.Student = e.Student ?? "";
                e.Topic = e.Topic ?? "";
                e.ErrorType = e.ErrorType ?? "";
                e.Q = e.Q ?? "";
                e.Answer = e.Answer ?? "";
                e.Note = e.Note ?? "";
                if (e.Id.Length == 0) e.Id = Guid.NewGuid().ToString("N")[..10];
            }
            return list.Where(e => e.Q.Trim().Length > 0).ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>写入错题本；失败返回 false，由界面提示（不静默吞掉）。</summary>
    public static bool Save(List<MistakeEntry> items)
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (dir is { Length: > 0 }) Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(items, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }),
                new UTF8Encoding(false));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
