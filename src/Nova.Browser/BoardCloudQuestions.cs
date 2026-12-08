using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 板书「云端习题」：老师在「＋题目」里粘贴 / 识图得到的题目，云端只留最近 30 道。
/// <para>
/// 和云端题图一样：板书题目原本只在本机浏览器里，换电脑就带不走；
/// 存一份云端后，在另一台电脑的板书「＋题目」里点「云端习题」就能取回来。
/// 服务端按老师账号隔离、超额自动淘汰最旧的（见 <c>features/board_questions.py</c>）。
/// </para>
/// </summary>
public static class BoardCloudQuestions
{
    private const string PathPut = "/nova/board/questions/put";
    private const string PathList = "/nova/board/questions";
    private const string PathDelete = "/nova/board/questions/delete";

    /// <summary>云端一道题（带 LaTeX 的纯文本）。</summary>
    public sealed record Item(string Id, string Body, string CreatedAt);

    /// <summary>把一道题存到云端；失败返回 false（课堂上不打断，悄悄放过即可）。</summary>
    public static async Task<bool> PutAsync(string body, CancellationToken ct = default)
    {
        var text = (body ?? "").Trim();
        if (!CampusAuth.Shared.IsLoggedIn || text.Length == 0) return false;
        try
        {
            var (ok, _, _) = await CampusAuth.Shared.PostJsonAsync(PathPut, new { body = text }, ct);
            return ok;
        }
        catch { return false; }
    }

    /// <summary>最近保存的题（新的在前），最多 30 道。</summary>
    public static async Task<(bool Ok, string Error, List<Item> Items)> ListAsync(CancellationToken ct = default)
    {
        var (ok, error, data) = await CampusAuth.Shared.GetJsonAsync(PathList, ct);
        if (!ok) return (false, error, []);
        var items = new List<Item>();
        try
        {
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var arr)
                && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray())
                {
                    var id = Str(it, "id");
                    var body = Str(it, "body");
                    if (id.Length == 0 || body.Trim().Length == 0) continue;
                    items.Add(new Item(id, body, Str(it, "created_at")));
                }
            }
        }
        catch { /* 字段缺失按空列表处理 */ }
        return (true, "", items);
    }

    /// <summary>删除若干道题（批量）；返回实际删掉的数量。</summary>
    public static async Task<(bool Ok, string Error, int Removed)> DeleteAsync(
        IEnumerable<string> ids, CancellationToken ct = default)
    {
        var list = ids.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Take(100).ToList();
        if (list.Count == 0) return (true, "", 0);
        try
        {
            var (ok, error, data) = await CampusAuth.Shared.PostJsonAsync(PathDelete, new { ids = list }, ct);
            if (!ok) return (false, error, 0);
            var removed = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("removed", out var r)
                          && r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out var n) ? n : 0;
            return (true, "", removed);
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message, 0); }
    }

    private static string Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "") : "";
}
