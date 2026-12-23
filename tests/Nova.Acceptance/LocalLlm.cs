using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Nova.Acceptance;

/// <summary>本地大模型调用（OpenAI 兼容 /chat/completions）：供探索场景生成与结果评审使用，不设输出上限。</summary>
internal sealed class LocalLlm
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly string _baseUrl;
    private readonly string _model;

    public LocalLlm(string baseUrl, string model)
    {
        _baseUrl = (baseUrl ?? "").Trim().TrimEnd('/');
        _model = (model ?? "").Trim();
    }

    public string Model => _model;

    public async Task<(string Text, string Error)> ChatAsync(string system, string user, int timeoutSec, double temperature = 0.2)
    {
        try
        {
            var messages = new JsonArray();
            if (!string.IsNullOrWhiteSpace(system))
                messages.Add(new JsonObject { ["role"] = "system", ["content"] = system });
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = user });
            var body = new JsonObject
            {
                ["model"] = _model,
                ["stream"] = false,
                ["temperature"] = temperature,
                ["messages"] = messages,
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(10, timeoutSec)));
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(_baseUrl + "/chat/completions", content, cts.Token);
            var raw = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
                return ("", $"HTTP {(int)resp.StatusCode}: {Trim(raw, 300)}");
            var node = JsonNode.Parse(raw) as JsonObject;
            var msg = node?["choices"]?[0]?["message"] as JsonObject;
            var text = msg?["content"]?.GetValue<string>() ?? "";
            var finish = node?["choices"]?[0]?["finish_reason"]?.GetValue<string>() ?? "";
            if (text.Trim().Length == 0)
                return ("", $"模型返回空内容（finish_reason={finish}）");
            return (text.Trim(), "");
        }
        catch (OperationCanceledException)
        {
            return ("", "本地大模型调用超时");
        }
        catch (Exception ex)
        {
            return ("", ex.GetBaseException().Message);
        }
    }

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
