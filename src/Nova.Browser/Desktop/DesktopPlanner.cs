using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser.Desktop;

/// <summary>
/// 桌面引导的规划器（只读）：把窗口截图（有控件时叠加编号）发给视觉模型，返回要提示的目标编号或坐标。
/// 不执行任何输入；默认用 Nova 设置的本地 AI 端点（如 qwen4-35b-a3b）。
/// </summary>
public static class DesktopPlanner
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(150) };

    public sealed class PlanOutcome
    {
        public bool Ok { get; init; }
        public string Mode { get; init; } = "";          // numbered / raw
        public int? CandidateId { get; init; }
        public double? NormX { get; init; }
        public double? NormY { get; init; }
        public string RawReply { get; init; } = "";
        public string Error { get; init; } = "";
        public long ElapsedMs { get; init; }
    }

    public static string BuildNumberedPrompt(int candidateCount, string instruction, IReadOnlyList<DesktopCandidate>? candidates = null)
    {
        var sb = new StringBuilder();
        sb.Append("你是 Windows 桌面操控智能体。截图里的候选控件已用绿色矩形框标出，并在框内左上角标了黄色编号（1~")
          .Append(candidateCount).Append("）。\n");
        if (candidates is { Count: > 0 })
        {
            sb.Append("候选控件列表（编号、类型、名称/提示）：\n");
            foreach (var c in candidates)
            {
                var nm = string.IsNullOrWhiteSpace(c.Name) ? "（无名称，按截图图标辨认）" : c.Name;
                sb.Append(c.Id).Append(". ").Append(c.Type).Append(" 「").Append(nm).Append("」\n");
            }
        }
        sb.Append("任务：").Append(instruction).Append("。\n");
        sb.Append("优先按控件名称/提示匹配；名称缺失时再按截图里的图标或文字选择编号。只输出一行 JSON，不要解释：\n");
        sb.Append("{\"id\": 编号}\n如果无法确定，输出 {\"id\": null}。");
        return sb.ToString();
    }

    public static string BuildRawPrompt(int width, int height, string instruction)
        => "你是 Windows 桌面操控智能体。下面是一张应用窗口截图，尺寸 " + width + "×" + height + "。\n" +
           "坐标使用 0~1000 的归一化整数：左上角 (0,0)，右下角 (1000,1000)；x 向右增大，y 向下增大。\n" +
           "任务：" + instruction + "。\n" +
           "请给出目标控件/文字中心的坐标。只输出一行 JSON，不要解释：\n" +
           "{\"x\": 整数, \"y\": 整数}";

    public static (bool Ok, int? Id) ParseId(string raw)
    {
        var obj = ExtractJson(raw);
        if (obj is null) return (false, null);
        try
        {
            using var doc = JsonDocument.Parse(obj);
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var id)) return (false, null);
            if (id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var iv)) return (true, iv);
            if (id.ValueKind == JsonValueKind.String && int.TryParse((id.GetString() ?? "").Trim(), out var sv)) return (true, sv);
            if (id.ValueKind == JsonValueKind.Null) return (false, null);
            return (false, null);
        }
        catch { return (false, null); }
    }

    public static (bool Ok, double X, double Y) ParseCoordinate(string raw)
    {
        var obj = ExtractJson(raw);
        if (obj is null) return (false, 0, 0);
        try
        {
            using var doc = JsonDocument.Parse(obj);
            var root = doc.RootElement;
            if (!TryNum(root, "x", out var x) || !TryNum(root, "y", out var y)) return (false, 0, 0);
            return (true, x, y);
        }
        catch { return (false, 0, 0); }
    }

    /// <summary>有 UIA 控件时走“编号选择”，模型选不到（null/错/解析失败）时退回裸坐标一次。</summary>
    public static async Task<PlanOutcome> PlanAsync(DesktopScreenFrame frame, IReadOnlyList<DesktopCandidate> candidates,
        string instruction, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var lastRaw = "";
        var lastErr = "";
        if (candidates.Count > 0)
        {
            try
            {
                var numbered = DesktopUiTree.DrawNumbered(frame.Png, candidates);
                var (reply, err) = await CallModelAsync(numbered, BuildNumberedPrompt(candidates.Count, instruction, candidates), ct);
                lastRaw = reply;
                if (err.Length == 0)
                {
                    var (ok, id) = ParseId(reply);
                    if (ok && id is int cid && candidates.Any(c => c.Id == cid))
                    {
                        return new PlanOutcome
                        {
                            Ok = true, Mode = "numbered", CandidateId = cid,
                            RawReply = reply, ElapsedMs = sw.ElapsedMilliseconds,
                        };
                    }
                    lastErr = ok ? $"模型返回编号 {id} 不在候选里" : "模型未给出可解析的编号";
                }
                else lastErr = err;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { lastErr = ex.Message; }
        }

        // 兜底：裸坐标
        try
        {
            var (reply, err) = await CallModelAsync(frame.Png, BuildRawPrompt(frame.Width, frame.Height, instruction), ct);
            lastRaw = reply;
            if (err.Length == 0)
            {
                var (ok, x, y) = ParseCoordinate(reply);
                if (ok)
                {
                    return new PlanOutcome
                    {
                        Ok = true, Mode = "raw",
                        NormX = Math.Clamp(x, 0, 1000), NormY = Math.Clamp(y, 0, 1000),
                        RawReply = reply, ElapsedMs = sw.ElapsedMilliseconds,
                    };
                }
                lastErr = "模型未给出可解析的坐标";
            }
            else lastErr = err;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { lastErr = ex.Message; }

        return new PlanOutcome
        {
            Ok = false, RawReply = lastRaw, Error = lastErr.Length > 0 ? lastErr : "未得到有效结果",
            ElapsedMs = sw.ElapsedMilliseconds,
        };
    }

    private static async Task<(string Reply, string Error)> CallModelAsync(byte[] png, string prompt, CancellationToken ct)
    {
        var baseUrl = (AppSettings.LlmBaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0) baseUrl = "http://127.0.0.1:8000/v1";
        var apiKey = "";
        try { apiKey = AppSettings.LlmKeyFor(baseUrl); } catch { }
        var model = (AppSettings.LlmModel ?? "").Trim();
        if (model.Length == 0)
        {
            try { model = LlmClient.DetectVisionModel(baseUrl, apiKey); } catch { }
            if (model.Length == 0) model = "local";
        }
        var isLocal = Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.IsLoopback;

        var content = new List<Dictionary<string, object?>>
        {
            new() { ["type"] = "text", ["text"] = prompt },
            new()
            {
                ["type"] = "image_url",
                ["image_url"] = new Dictionary<string, object?>
                {
                    ["url"] = "data:image/png;base64," + Convert.ToBase64String(png),
                },
            },
        };
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["stream"] = false,
            ["temperature"] = 0,
            ["max_tokens"] = 2048,
            ["messages"] = new[] { new Dictionary<string, object?> { ["role"] = "user", ["content"] = content } },
        };
        if (isLocal) body["thinking"] = new Dictionary<string, object?> { ["type"] = "disabled" };
        var json = JsonSerializer.Serialize(body);

        var lastErr = "未收到模型响应";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions");
                if (apiKey.Length > 0) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using var resp = await Http.SendAsync(req, ct);
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    lastErr = $"模型返回 HTTP {(int)resp.StatusCode}";
                    if (attempt == 0) { await Task.Delay(400, ct); continue; }
                    return ("", lastErr);
                }
                using var doc = JsonDocument.Parse(text);
                var msg = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
                var reply = msg.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
                if (reply.Trim().Length == 0)
                {
                    var reasoning = msg.TryGetProperty("reasoning_content", out var rc) ? rc.GetString() ?? "" : "";
                    lastErr = reasoning.Length > 0 ? "模型只输出了思考、没有给出结果（可调大输出上限）" : "模型没有返回内容";
                    if (attempt == 0) { await Task.Delay(300, ct); continue; }
                    return ("", lastErr);
                }
                return (reply.Trim(), "");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastErr = ex.GetBaseException().Message;
                if (attempt == 0) { try { await Task.Delay(400, ct); } catch { } }
            }
        }
        return ("", lastErr);
    }

    private static string? ExtractJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = Regex.Replace(raw, "```(?:json)?", "", RegexOptions.IgnoreCase).Replace("```", "");
        var m = Regex.Match(s, @"\{[\s\S]*\}");
        return m.Success ? m.Value : null;
    }

    private static bool TryNum(JsonElement root, string key, out double value)
    {
        value = 0;
        if (!root.TryGetProperty(key, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value)) return true;
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), out value)) return true;
        return false;
    }
}
