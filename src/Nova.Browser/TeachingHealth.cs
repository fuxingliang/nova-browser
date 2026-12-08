using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace Nova.Browser;

/// <summary>
/// 教学环境自检：资料缓存目录可写、云端账号已登录、文本模型端点可达、讲题引擎端口可达。
/// 用于首次使用或换机器时快速定位“为什么生成不了 / 为什么别的电脑看不到”。
/// </summary>
public static class TeachingHealth
{
    public static async Task<string> CheckAsync()
    {
        var sb = new StringBuilder();

        // 1. 资料缓存目录（云端为准，这里只是本机缓存）
        try
        {
            var folder = AppSettings.GetLessonFolder();
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, ".nova-write-test");
            File.WriteAllText(probe, "ok", new UTF8Encoding(false));
            File.Delete(probe);
            sb.AppendLine("✅ 资料缓存目录可写");
            sb.AppendLine("   " + folder);
        }
        catch (Exception ex)
        {
            sb.AppendLine("❌ 资料缓存目录不可写");
            sb.AppendLine("   " + ex.GetBaseException().Message);
        }

        // 2. 云端账号：课件以云端为准，没登录时只在本机缓存，换电脑取不回来
        sb.AppendLine(CampusAuth.Shared.IsLoggedIn
            ? $"✅ 已登录校园账号「{CampusAuth.Shared.RealName}」，资料自动与云端对齐"
            : "⚠ 未登录校园账号：资料只在本机缓存，换电脑 / 一体机取不回来");

        // 3. 文本模型端点：默认端点若是本机网关（通常未启动），改测已配置的第一个云端端点
        var baseUrl = AppSettings.LlmBaseUrl.Trim().TrimEnd('/');
        var endpointLabel = "默认模型";
        if (baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
            baseUrl.Contains("127.0.0.1", StringComparison.Ordinal))
        {
            var cloud = AppSettings.LlmEndpoints.FirstOrDefault(e =>
                !string.IsNullOrWhiteSpace(e.BaseUrl) &&
                !e.BaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) &&
                !e.BaseUrl.Contains("127.0.0.1", StringComparison.Ordinal));
            if (cloud is not null)
            {
                baseUrl = cloud.BaseUrl.Trim().TrimEnd('/');
                endpointLabel = cloud.Display;
            }
        }

        if (baseUrl.Length == 0)
        {
            sb.AppendLine("⚠ 未配置模型端点：请先在设置里添加模型");
        }
        else
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
                using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models");
                var key = AppSettings.LlmKeyFor(baseUrl);
                if (key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using var response = await http.SendAsync(request);
                sb.AppendLine(response.IsSuccessStatusCode
                    ? $"✅ 模型端点可达（HTTP {(int)response.StatusCode}）"
                    : $"⚠ 模型端点返回 HTTP {(int)response.StatusCode}，仍可能可以对话");
                sb.AppendLine($"   {endpointLabel} · {baseUrl}");
            }
            catch (Exception ex)
            {
                sb.AppendLine("❌ 模型端点不可达");
                sb.AppendLine("   " + baseUrl);
                sb.AppendLine("   " + ex.GetBaseException().Message);
            }
        }

        // 4. 讲题引擎（本机 Python 服务）
        var engine = AppSettings.LessonEngineUrl.Trim();
        try
        {
            var uri = new Uri(engine);
            var reachable = false;
            try
            {
                using var client = new TcpClient();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                // 用取消令牌而不是 WhenAny：超时后连接任务被取消并在这里消化掉，
                // 避免留下未观测的 SocketException（995 已中止 I/O 操作）。
                await client.ConnectAsync(uri.Host, uri.Port, cts.Token);
                reachable = client.Connected;
            }
            catch { /* 拒绝连接 / 超时 / 取消：统一按“未启动”处理 */ }

            if (reachable)
            {
                sb.AppendLine("✅ 讲题引擎端口可达");
                sb.AppendLine("   " + engine);
            }
            else if (!uri.IsLoopback)
            {
                sb.AppendLine("⚠ 讲题引擎未启动或网络不可达（讲题课件暂时无法生成，整课 / 教案 / 练习不受影响）");
                sb.AppendLine("   " + engine);
            }
            else if (File.Exists(LessonEngineLauncher.ExePath))
            {
                sb.AppendLine("⚠ 讲题引擎未启动（首次点「生成」会自动启动，约 5 秒）");
                sb.AppendLine("   " + engine);
                sb.AppendLine("   " + LessonEngineLauncher.ExePath);
            }
            else
            {
                sb.AppendLine("⚠ 未安装讲题引擎：把 NovaLessonEngine.exe 放到 Nova 安装目录即可");
                sb.AppendLine("   应放位置：" + LessonEngineLauncher.ExePath);
                sb.AppendLine("   缺失时讲题课件无法生成，整课 / 教案 / 练习不受影响");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("⚠ 讲题引擎地址无法解析：" + ex.GetBaseException().Message);
            sb.AppendLine("   " + engine);
        }

        // 5. 麦克风（录屏讲课声音）
        if (!AppSettings.RecordingMicEnabled)
        {
            sb.AppendLine("· 麦克风未启用（设置 → 录屏 → 录制麦克风）");
        }
        else
        {
            var (micOk, micError) = await Task.Run(() =>
            {
                try
                {
                    var capture = Recording.MicCapture.Open(AppSettings.RecordingMicDeviceId, out var error);
                    if (capture == null) return (false, error);
                    using (capture) return (true, null);
                }
                catch (Exception ex)
                {
                    return (false, ex.GetBaseException().Message);
                }
            });
            if (micOk)
            {
                sb.AppendLine("✅ 麦克风可用（F2 录屏会录入讲课声音）");
            }
            else
            {
                sb.AppendLine("⚠ 麦克风不可用：" + (micError ?? "未知原因"));
                sb.AppendLine("   录屏仍可进行，但只录系统声音；请检查「设置 → 隐私和安全性 → 麦克风」");
            }
        }

        sb.AppendLine();
        sb.AppendLine("说明：整课课件、教案、练习单只需要文本模型；课堂讲评需要视觉模型。");
        return sb.ToString();
    }
}
