using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Nova.Browser.Agent;

/// <summary>
/// 课件草稿存储：主 Agent 自主迭代时的工作区文件（DataRoot/agent/drafts/&lt;id&gt;.yaml）。
/// 草稿不覆盖任何现有课件；校验通过后由 deck.save_draft 保存为新课件。
/// </summary>
public static class AgentDraftStore
{
    public static string Root => Path.Combine(App.DataRoot, "agent", "drafts");

    private static bool ValidId(string? id)
        => !string.IsNullOrWhiteSpace(id) && Regex.IsMatch(id, "^[A-Za-z0-9_\\-]{1,40}$");

    private static string FileFor(string id) => Path.Combine(Root, id + ".yaml");

    public static string Create(string yaml)
    {
        Directory.CreateDirectory(Root);
        var id = "d_" + Guid.NewGuid().ToString("N")[..10];
        File.WriteAllText(FileFor(id), yaml ?? "", new UTF8Encoding(false));
        return id;
    }

    public static string? Load(string? id)
    {
        if (!ValidId(id)) return null;
        try
        {
            var p = FileFor(id!);
            return File.Exists(p) ? File.ReadAllText(p, Encoding.UTF8) : null;
        }
        catch { return null; }
    }

    public static bool Update(string id, string yaml)
    {
        if (!ValidId(id)) return false;
        try
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(FileFor(id), yaml ?? "", new UTF8Encoding(false));
            return true;
        }
        catch { return false; }
    }

    public static bool Delete(string? id)
    {
        if (!ValidId(id)) return false;
        try
        {
            var p = FileFor(id!);
            if (!File.Exists(p)) return false;
            File.Delete(p);
            return true;
        }
        catch { return false; }
    }
}
