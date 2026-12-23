using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 板书「云端题图」：课堂上拍照 / 截图得到的题目图，云端只留最近 100 张。
/// <para>
/// 为什么要有它：板书上的图片存在本机 localStorage 里，换电脑、换教室就带不走；
/// 存一份云端后，在另一台电脑的板书底部点「云图」就能多选插回来。
/// 服务端按老师账号隔离、超额自动淘汰最旧的（见 <c>features/board_images.py</c>）。
/// </para>
/// </summary>
public static class BoardCloudImages
{
    private const string PathPut = "/nova/board/images/put";
    private const string PathList = "/nova/board/images";
    private const string PathRaw = "/nova/board/images/raw";
    private const string PathDelete = "/nova/board/images/delete";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>云端一张题图（不含图片本身）。</summary>
    public sealed record Item(string Id, string Kind, long Size, string CreatedAt);

    /// <summary>
    /// 把一张 <c>data:image/…;base64,…</c> 的图存到云端。
    /// 课堂上不该被网络打断：失败就悄悄放过，板书照常用。
    /// </summary>
    /// <param name="kind">photo = 手机拍照；shot = 电脑截图 / 粘贴</param>
    public static async Task<bool> UploadAsync(string dataUrl, string kind, CancellationToken ct = default)
    {
        if (!CampusAuth.Shared.IsLoggedIn) return false;
        if (!dataUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return false;
        var comma = dataUrl.IndexOf(',');
        if (comma <= 0 || comma + 1 >= dataUrl.Length) return false;
        try
        {
            var (ok, _, _) = await CampusAuth.Shared.PostJsonAsync(
                PathPut, new { kind, data = dataUrl[(comma + 1)..] }, ct);
            return ok;
        }
        catch { return false; }
    }

    /// <summary>最近用过的题图（新的在前），最多 100 条。</summary>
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
                    if (id.Length == 0) continue;
                    items.Add(new Item(id, Str(it, "kind"), Long(it, "size"), Str(it, "created_at")));
                }
            }
        }
        catch { /* 字段缺失按空列表处理 */ }
        return (true, "", items);
    }

    /// <summary>下载一张题图的 JPEG 原始字节；失败返回 null。</summary>
    public static async Task<byte[]?> DownloadAsync(string id, CancellationToken ct = default)
    {
        var baseUrl = CampusAuth.Shared.ServerBase;
        if (baseUrl.Length == 0 || id.Length == 0) return null;
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get, baseUrl + "/api" + PathRaw + "?id=" + Uri.EscapeDataString(id));
            var token = CampusAuth.Shared.Token;
            if (token.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsByteArrayAsync(ct);
        }
        catch { return null; }
    }

    /// <summary>删除若干张题图（记录和文件一起删）；返回实际删掉的数量。</summary>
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

    /// <summary>把 JPEG 字节包成 data URL，交给板书页当背景图（和本机贴图的格式一致）。</summary>
    public static string ToDataUrl(byte[] jpeg)
        => "data:image/jpeg;base64," + Convert.ToBase64String(jpeg);

    private static string Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "") : "";

    private static long Long(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
           && v.TryGetInt64(out var n) ? n : 0;
}
