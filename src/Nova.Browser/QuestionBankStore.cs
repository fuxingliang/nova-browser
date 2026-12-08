using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nova.Browser;

/// <summary>校本题库中的一道题。Difficulty：1 基础 / 2 提高 / 3 拓展。</summary>
public sealed class BankQuestion
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Grade { get; set; } = "";
    public string Subject { get; set; } = "数学";
    public string Topic { get; set; } = "";
    public string Type { get; set; } = "解答题";
    public int Difficulty { get; set; } = 1;
    public string Q { get; set; } = "";
    public string Answer { get; set; } = "";
    public string Analysis { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public string Head => Q.Replace("\r", " ").Replace("\n", " ").Trim();

    [JsonIgnore]
    public string DifficultyLabel => Difficulty switch { 1 => "基础", 2 => "提高", _ => "拓展" };

    [JsonIgnore]
    public string Meta => string.Join(" · ", new[] { Grade, Subject, Topic, DifficultyLabel }
        .Where(x => x.Length > 0));
}

/// <summary>校本题库本地存储（文档\Nova讲题课件\题库.json），供练习单导出与后续作业模块共用。</summary>
public static class QuestionBankStore
{
    private static string FilePath => Path.Combine(AppSettings.GetLessonFolder(), "题库.json");

    public static List<BankQuestion> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            var list = JsonSerializer.Deserialize<List<BankQuestion>>(File.ReadAllText(FilePath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            foreach (var q in list)
            {
                q.Grade = q.Grade ?? "";
                q.Subject = q.Subject ?? "";
                q.Topic = q.Topic ?? "";
                q.Type = q.Type ?? "";
                q.Q = q.Q ?? "";
                q.Answer = q.Answer ?? "";
                q.Analysis = q.Analysis ?? "";
                q.Difficulty = Math.Clamp(q.Difficulty, 1, 3);
                if (q.Id.Length == 0) q.Id = Guid.NewGuid().ToString("N")[..10];
            }
            return list.Where(q => q.Q.Trim().Length > 0).ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>写入题库；失败返回 false，由界面提示（不静默吞掉）。</summary>
    public static bool Save(List<BankQuestion> items)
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
