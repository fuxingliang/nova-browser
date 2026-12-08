using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 用 DeepSeek 官方 Search API 给备课找参考资料：
/// <c>POST https://api.deepseek.com/v1/tools/search</c>，按成功请求计费（5 元 / 1000 次），
/// 无结果不计费。返回的 summary 约 600–800 字，正好适合拼进提示词。
/// <para>
/// 只做「搜摘要」，不抓全文，避免把整页网页塞进上下文；模型仍以教材和老师要求为准，
/// 参考结果只用于借鉴教学结构、题型和易错点，不照抄。
/// </para>
/// </summary>
public static class WebResearch
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>一条联网参考资料（用于在教案末尾列出来源，方便老师核对）。</summary>
    public sealed record ResearchSource(string Title, string Site, string Date, string Url);

    /// <summary>搜索结果：Brief 拼进提示词，Sources 写进教案文末；失败时两者都空。</summary>
    public sealed record ResearchResult(string Brief, string Error, List<ResearchSource> Sources, int Found)
    {
        public int Used => Sources.Count;
    }

    /// <summary>当前配置里可用的 DeepSeek Key（官方域名）；没有则返回 null。</summary>
    public static (string BaseUrl, string Key)? DeepSeekEndpoint()
    {
        var urls = new List<string>();
        if (AppSettings.LlmBaseUrl.Length > 0) urls.Add(AppSettings.LlmBaseUrl);
        urls.AddRange(AppSettings.LlmEndpoints.Select(e => e.BaseUrl));
        foreach (var url in urls.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!url.Contains("api.deepseek.com", StringComparison.OrdinalIgnoreCase)) continue;
            var key = AppSettings.LlmKeyFor(url);
            if (key.Length > 0) return (url, key);
        }
        return null;
    }

    /// <summary>按课题搜索教学设计参考；失败时 Brief 为空、Error 给出原因，不影响正常生成。</summary>
    public static async Task<ResearchResult> SearchLessonAsync(
        string grade, string subject, string topic, CancellationToken ct)
    {
        var ep = DeepSeekEndpoint();
        if (ep is null)
            return new ResearchResult("", "未配置 DeepSeek 服务或 Key（设置 → 模型服务里添加 https://api.deepseek.com/v1 并填 Key）", [], 0);

        // 优先找「教学设计 / 教案 / 中考」相关的公开资料；限定中文，避免混入无关英文页面
        var query = $"{grade}{subject} {topic} 教学设计 教案 新课标 中考 lang:zh";
        if (query.Length > 128) query = query[..128];
        return await SearchAsync(ep.Value.BaseUrl, ep.Value.Key, query, topic, ct);
    }

    public static async Task<ResearchResult> SearchAsync(
        string baseUrl, string apiKey, string query, string originalQuestion, CancellationToken ct)
    {
        try
        {
            var root = baseUrl.Trim().TrimEnd('/');
            var url = root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? root + "/tools/search"
                : root + "/v1/tools/search";
            var body = JsonSerializer.Serialize(new
            {
                query,
                count = 8,
                need_content = false,
                ori_question = originalQuestion.Length > 128 ? originalQuestion[..128] : originalQuestion,
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
            using var resp = await Http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new ResearchResult("", DeepSeekError(resp.StatusCode, text), [], 0);

            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
                return new ResearchResult("", "搜索接口返回格式异常", [], 0);

            var sb = new StringBuilder();
            var sources = new List<ResearchSource>();
            foreach (var item in results.EnumerateArray())
            {
                if (sources.Count >= 6 || sb.Length > 6000) break;
                var title = Str(item, "title");
                var link = Str(item, "url");
                if (title.Length == 0 || link.Length == 0) continue;
                var summary = Str(item, "summary");
                if (summary.Length == 0) summary = Str(item, "snippet");
                if (summary.Length == 0) continue;
                var site = Str(item, "site_name");
                var date = Str(item, "date");
                if (date.Length >= 10) date = date[..10];
                sources.Add(new ResearchSource(title, site, date, link));
                sb.Append('〔').Append(sources.Count).Append("〕").Append(title);
                if (site.Length > 0) sb.Append(" · ").Append(site);
                if (date.Length > 0) sb.Append(" · ").Append(date);
                sb.AppendLine();
                sb.AppendLine(Cut(summary, 700));
                sb.AppendLine(link);
                sb.AppendLine();
            }
            return sources.Count > 0
                ? new ResearchResult(sb.ToString().TrimEnd(), "", sources, results.GetArrayLength())
                : new ResearchResult("", "没有搜到可用资料（不计费）", [], 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ResearchResult("", "联网搜索失败：" + ex.GetBaseException().Message, [], 0);
        }
    }

    private static string DeepSeekError(System.Net.HttpStatusCode code, string body)
    {
        var detail = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
                detail = Str(err, "message");
        }
        catch { /* 非 JSON 错误体 */ }
        var hint = code switch
        {
            System.Net.HttpStatusCode.Unauthorized => "Key 无效或未填",
            System.Net.HttpStatusCode.PaymentRequired => "账户余额不足",
            System.Net.HttpStatusCode.TooManyRequests => "请求太频繁，稍后重试",
            System.Net.HttpStatusCode.Forbidden => "请求被安全策略拒绝",
            _ => "HTTP " + (int)code,
        };
        return detail.Length > 0 ? $"{hint}：{detail}" : hint;
    }

    private static string Str(JsonElement obj, string key)
        => obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
           ? v.GetString() ?? "" : "";

    private static string Cut(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";
}
