using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nova.Browser;

/// <summary>一份作业记录（本机台账；后续接入服务端后由云端同步替换存储层）。</summary>
public sealed class HomeworkItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Title { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string Subject { get; set; } = "";
    public DateTime DueDate { get; set; } = DateTime.Today.AddDays(1);
    public string Status { get; set; } = "已布置";
    public string Attachment { get; set; } = "";
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public string Meta => string.Join(" · ", new[]
    {
        ClassName, Subject, "截止 " + DueDate.ToString("MM-dd"), Status,
    }.Where(x => x.Length > 0));
}

/// <summary>作业台账本地存储（文档\Nova讲题课件\作业.json）。</summary>
public static class HomeworkStore
{
    private static string FilePath => Path.Combine(AppSettings.GetLessonFolder(), "作业.json");

    public static List<HomeworkItem> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            var list = JsonSerializer.Deserialize<List<HomeworkItem>>(File.ReadAllText(FilePath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            foreach (var item in list)
            {
                item.Title = item.Title ?? "";
                item.ClassName = item.ClassName ?? "";
                item.Subject = item.Subject ?? "";
                item.Status = item.Status ?? "已布置";
                item.Attachment = item.Attachment ?? "";
                item.Note = item.Note ?? "";
                if (item.Id.Length == 0) item.Id = Guid.NewGuid().ToString("N")[..10];
            }
            return list.Where(x => x.Title.Trim().Length > 0).ToList();
        }
        catch
        {
            return [];
        }
    }

    public static bool Save(List<HomeworkItem> items)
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
