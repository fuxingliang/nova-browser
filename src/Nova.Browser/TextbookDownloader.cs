using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace Nova.Browser;

/// <summary>
/// 国家中小学智慧教育平台电子教材直下：从课本页面地址取 contentId → 调详情接口拿源 PDF 直链 →
/// 用页面里登录后的 ND_UC_AUTH 凭据（access_token / mac_key / diff）现算 X-ND-AUTH 签名 → 下载明文 PDF。
/// <para>
/// 为什么不用平台给的 .edupdf：那是一个加密 ZIP（内含 document.pdf，带解压密码），
/// 而同一本书的源 PDF 在 CDN 上本来就是明文，只是私有桶需要签名头。
/// </para>
/// 版权边界：只落本机备课用，不上云、不对外分发。
/// </summary>
public static class TextbookDownloader
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };

    private const string Ua =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private const string Site = "https://basic.smartedu.cn";
    private const string DetailApi = "https://s-file-1.ykt.cbern.com.cn/zxx/ndrv2/resources/tch_material/details/";

    /// <summary>登录凭据：官网 UC SDK 写进 localStorage 的 ND_UC_AUTH-*。</summary>
    public sealed record Credentials(string AccessToken, string MacKey, long Diff);

    /// <summary>解析出来的一本书：源文件直链 + 可选的逐页图片目录。</summary>
    public sealed record BookSource(
        string ContentId,
        string Title,
        string Format,
        long Size,
        IReadOnlyList<string> Urls,
        string? ImageFolder);

    /// <summary>从课本预览页地址里取 contentId（详情页/阅读器页都带这个查询参数）。</summary>
    public static string? ExtractContentId(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var m = Regex.Match(url, @"[?&#]contentId=([^&#]+)");
        return m.Success ? Uri.UnescapeDataString(m.Groups[1].Value) : null;
    }

    /// <summary>
    /// 读登录凭据。凭据存在 localStorage 的 ND_UC_AUTH-* 里，结构可能是
    /// <c>{"value":"{\"access_token\":…,\"mac_key\":…}"}</c> 或直接是那段 JSON，
    /// 所以脚本递归找第一个同时含 access_token / mac_key 的对象。
    /// </summary>
    public static async Task<(Credentials? Cred, string Error)> ReadCredentialsAsync(CoreWebView2 core)
    {
        string raw;
        try
        {
            raw = await core.ExecuteScriptAsync(CredentialScript);
        }
        catch (Exception ex)
        {
            return (null, "读取登录状态失败：" + ex.Message);
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            // ExecuteScriptAsync 把 JS 字符串再套一层 JSON 引号，这里剥掉
            if (root.ValueKind == JsonValueKind.String)
            {
                var inner = root.GetString() ?? "";
                using var doc2 = JsonDocument.Parse(inner);
                root = doc2.RootElement.Clone();
            }
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
                return (null, "没找到登录凭据：请确认当前这个标签就是 basic.smartedu.cn 的页面（电子课本详情页），并且已经在这个网站登录。");

            var token = root.GetProperty("token").GetString() ?? "";
            var key = root.GetProperty("key").GetString() ?? "";
            var diff = root.TryGetProperty("diff", out var d) && d.TryGetInt64(out var dv) ? dv : 0;
            if (token.Length == 0 || key.Length == 0)
                return (null, "登录凭据不完整（缺少 access_token 或 mac_key），请重新登录一次。");
            return (new Credentials(token, key, diff), "");
        }
        catch
        {
            return (null, "没找到登录凭据：请确认当前这个标签就是 basic.smartedu.cn 的页面（电子课本详情页），并且已经在这个网站登录。");
        }
    }

    /// <summary>调详情接口，挑出源 PDF 直链（顺带记下逐页图片目录，后面做教材索引可直接用）。</summary>
    public static async Task<(BookSource? Book, string Error)> ResolveAsync(string contentId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, DetailApi + contentId + ".json");
        req.Headers.TryAddWithoutValidation("User-Agent", Ua);
        req.Headers.TryAddWithoutValidation("Referer", Site + "/");
        req.Headers.TryAddWithoutValidation("Origin", Site);
        HttpResponseMessage resp;
        try { resp = await Http.SendAsync(req, ct); }
        catch (Exception ex) { return (null, "连接教材信息接口失败：" + ex.Message); }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
                return (null, $"教材信息接口返回 HTTP {(int)resp.StatusCode}，这个 contentId 可能不是电子课本。");

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            if (!root.TryGetProperty("ti_items", out var items) || items.ValueKind != JsonValueKind.Array)
                return (null, "教材信息里没有文件列表。");

            List<string>? pdfUrls = null;
            var pdfSize = 0L;
            string? imageFolder = null;

            foreach (var item in items.EnumerateArray())
            {
                var flag = Str(item, "ti_file_flag");
                var format = Str(item, "ti_format");
                var storages = Storages(item);

                if (imageFolder is null && flag == "image" && storages.Count > 0)
                    imageFolder = storages[0];

                if (pdfUrls is not null) continue;
                var isSource = item.TryGetProperty("ti_is_source_file", out var sf) &&
                               sf.ValueKind == JsonValueKind.True;
                if (!isSource || format != "pdf" || storages.Count == 0) continue;
                if (item.TryGetProperty("ti_size", out var sz) && sz.TryGetInt64(out var sv)) pdfSize = sv;
                pdfUrls = storages;
            }

            if (pdfUrls is null || pdfUrls.Count == 0)
                return (null, "这本教材没有提供 PDF 源文件（可能只有图片版）。");

            return (new BookSource(contentId, title, "pdf", pdfSize, pdfUrls, imageFolder), "");
        }
    }

    /// <summary>
    /// 下载到指定路径。逐个 CDN 节点重试；每个请求现算一次签名（nonce 与时间相关）。
    /// </summary>
    public static async Task<(bool Ok, string Error)> DownloadAsync(
        BookSource book, Credentials cred, string savePath,
        IProgress<(long Received, long Total)>? progress, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(savePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = savePath + ".part";

        var lastErr = "";
        foreach (var url in book.Urls)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", Ua);
                req.Headers.TryAddWithoutValidation("Referer", Site + "/");
                req.Headers.TryAddWithoutValidation("Origin", Site);
                req.Headers.TryAddWithoutValidation("X-ND-AUTH", BuildAuthHeader(url, "GET", cred));

                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    lastErr = $"CDN 返回 HTTP {(int)resp.StatusCode}";
                    continue;
                }

                var total = resp.Content.Headers.ContentLength ?? book.Size;
                await using (var src = await resp.Content.ReadAsStreamAsync(ct))
                await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None,
                                 1 << 16, useAsync: true))
                {
                    var buf = new byte[1 << 16];
                    long got = 0;
                    int n;
                    while ((n = await src.ReadAsync(buf, ct)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n), ct);
                        got += n;
                        progress?.Report((got, total));
                    }
                }

                File.Move(tmp, savePath, overwrite: true);
                return (true, "");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { lastErr = ex.Message; }
        }

        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        return (false, lastErr.Length > 0 ? lastErr : "所有 CDN 节点都下载失败");
    }

    /// <summary>按官网 UC SDK 规则生成 X-ND-AUTH：HMAC-SHA256(mac_key, nonce\nMETHOD\npath?query\nhost\n)。</summary>
    public static string BuildAuthHeader(string url, string method, Credentials cred)
    {
        var uri = new Uri(url);
        var nonce = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + cred.Diff}:{RandomSuffix(8)}";
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        var relative = uri.Query.Length > 0 ? path + uri.Query : path;
        var text = $"{nonce}\n{method.ToUpperInvariant()}\n{relative}\n{uri.Host}\n";
        var mac = Convert.ToBase64String(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(cred.MacKey), Encoding.UTF8.GetBytes(text)));
        return $"MAC id=\"{cred.AccessToken}\",nonce=\"{nonce}\",mac=\"{mac}\"";
    }

    /// <summary>官网 Ze() 的字符表：只取 1–35 号（数字 + 大写字母），0 几乎抽不到。</summary>
    private static string RandomSuffix(int len)
    {
        const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var sb = new StringBuilder(len);
        for (var i = 0; i < len; i++) sb.Append(alphabet[Random.Shared.Next(1, 36)]);
        return sb.ToString();
    }

    /// <summary>书名 → 目录名：去掉文件名非法字符，空则退回 contentId。</summary>
    public static string SafeFolderName(string name, string fallback)
    {
        var s = name.Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        s = s.Replace('•', '·');
        if (s.Length > 80) s = s[..80];
        return s.Length > 0 ? s : fallback;
    }

    /// <summary>教材本地根目录：文档\Nova讲题课件\.nova\textbooks（只在用它的电脑上，不上云，跨账号共用）。</summary>
    public static string TextbooksRoot()
        => AppSettings.GetTextbookFolder();

    private static string Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static List<string> Storages(JsonElement item)
    {
        var list = new List<string>();
        if (!item.TryGetProperty("ti_storages", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var u in arr.EnumerateArray())
        {
            if (u.ValueKind != JsonValueKind.String) continue;
            var s = u.GetString();
            if (!string.IsNullOrWhiteSpace(s)) list.Add(s!);
        }
        return list;
    }

    /// <summary>在页面的 localStorage 里递归找登录凭据。</summary>
    private const string CredentialScript = """
        (function () {
          function findCred(o, depth) {
            if (o == null || depth > 5) return null;
            if (typeof o === 'string') {
              try { return findCred(JSON.parse(o), depth + 1); } catch (e) { return null; }
            }
            if (typeof o !== 'object') return null;
            if (o.access_token && o.mac_key) return o;
            for (const k of Object.keys(o)) {
              const r = findCred(o[k], depth + 1);
              if (r) return r;
            }
            return null;
          }
          try {
            for (const k of Object.keys(localStorage)) {
              if (k.indexOf('ND_UC_AUTH') !== 0) continue;
              const c = findCred(localStorage.getItem(k), 0);
              if (!c) continue;
              return JSON.stringify({
                ok: true,
                token: String(c.access_token),
                key: String(c.mac_key),
                diff: parseInt(c.diff, 10) || 0
              });
            }
          } catch (e) { }
          return JSON.stringify({ ok: false });
        })();
        """;
}
