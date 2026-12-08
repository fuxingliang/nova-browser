using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Nova.Browser;

/// <summary>
/// 小考线大模型配置的云端加密同步。
/// <para>
/// 每位老师的模型列表、当前选中端点、模型名与 API Key 会整体加密存到本人云端空间；
/// 登录校园账号后自动取回，换电脑不用重新配置。服务端按 user_no 隔离并用 AES-256-GCM 加密落库。
/// </para>
/// </summary>
public static class LlmProfileCloud
{
    private const string Path = "/nova/llm/profile";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    private sealed class ProfileDto
    {
        [JsonPropertyName("v")] public int Version { get; set; } = 1;
        [JsonPropertyName("marking_endpoint_id")] public string MarkingEndpointId { get; set; } = "";
        [JsonPropertyName("marking_model")] public string MarkingModel { get; set; } = "";
        [JsonPropertyName("endpoints")] public List<EndpointDto> Endpoints { get; set; } = [];
    }

    private sealed class EndpointDto
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("base_url")] public string BaseUrl { get; set; } = "";
        [JsonPropertyName("model")] public string Model { get; set; } = "";
        [JsonPropertyName("api_key")] public string ApiKey { get; set; } = "";
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static DispatcherTimer? _timer;
    private static bool _syncing;
    private static bool _pushing;
    private static DateTime _lastCheckUtc = DateTime.MinValue;
    private static int _lastUserNo;

    /// <summary>云端配置已应用（本机模型列表需要刷新）。</summary>
    public static event Action? Applied;

    /// <summary>本机模型配置有改动：记时间并延迟上传（连续修改只传一次）。</summary>
    public static void NotifyChanged()
    {
        AppSettings.LlmProfileLocalChangedAt = DateTime.Now;
        AppSettings.Save();
        if (!AppSettings.LlmProfileCloudEnabled) return;
        if (!CampusAuth.Shared.IsLoggedIn || !CampusAuth.Shared.HasFeature("marking")) return;

        if (Application.Current is not { } app) return;
        if (!app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(new Action(SchedulePush));
            return;
        }
        SchedulePush();
    }

    private static void SchedulePush()
    {
        _timer ??= CreateTimer();
        _timer.Stop();
        _timer.Start();
    }

    private static DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += async (_, _) =>
        {
            _timer?.Stop();
            await PushAsync();
        };
        return timer;
    }

    /// <summary>
    /// 登录/启动时调用：云端有配置就取回；本机改动更新则上传。
    /// 同一账号 30 秒内不重复请求，避免账号状态刷新时频繁访问。
    /// </summary>
    public static async Task SyncAsync(bool force = false)
    {
        if (!AppSettings.LlmProfileCloudEnabled) return;
        if (!CampusAuth.Shared.IsLoggedIn || !CampusAuth.Shared.HasFeature("marking")) return;
        if (_syncing) return;

        var userNo = CampusAuth.Shared.UserNo;
        var accountChanged = userNo != _lastUserNo;
        if (!force && !accountChanged && DateTime.UtcNow - _lastCheckUtc < CheckInterval) return;
        _lastUserNo = userNo;
        _lastCheckUtc = DateTime.UtcNow;

        _syncing = true;
        try
        {
            var (ok, _, data) = await CampusAuth.Shared.GetJsonAsync(Path);
            if (!ok) return;

            var empty = data.ValueKind == JsonValueKind.Object
                        && data.TryGetProperty("empty", out var e)
                        && e.ValueKind == JsonValueKind.True;
            var cloudUpdated = data.ValueKind == JsonValueKind.Object
                               && data.TryGetProperty("updated_at", out var u)
                ? (u.GetString() ?? "") : "";

            if (empty)
            {
                // 云端还没有：把本机已有配置传上去（新用户首次登录也走这里）。
                await PushCoreAsync();
                return;
            }

            var profile = data.ValueKind == JsonValueKind.Object
                          && data.TryGetProperty("profile", out var p)
                ? JsonSerializer.Deserialize<ProfileDto>(p.GetRawText(), JsonOpts)
                : null;
            if (profile is null) return;

            var cloudTime = ParseCloudTime(cloudUpdated);
            var localChanged = AppSettings.LlmProfileLocalChangedAt;
            var hasLocal = AppSettings.LlmEndpoints.Count > 0;
            if (hasLocal && cloudTime is { } ct && localChanged > ct.AddSeconds(2))
            {
                // 本机改动比云端新（例如在教室临时改了模型）：以本机为准上传。
                await PushCoreAsync();
                return;
            }

            OnUi(() => Apply(profile, cloudUpdated));
        }
        catch
        {
            // 云端同步是增强能力：网络/服务器异常时静默保留本机配置。
        }
        finally
        {
            _syncing = false;
        }
    }

    private static async Task PushAsync()
    {
        if (_pushing) return;
        await PushCoreAsync();
    }

    private static async Task PushCoreAsync()
    {
        if (_pushing) return;
        if (!AppSettings.LlmProfileCloudEnabled) return;
        if (!CampusAuth.Shared.IsLoggedIn || !CampusAuth.Shared.HasFeature("marking")) return;

        _pushing = true;
        try
        {
            var dto = Snapshot();
            var r = await CampusAuth.Shared.PostJsonAsync(Path, new { profile = dto });
            if (!r.Ok) return;
            var updated = r.Data.ValueKind == JsonValueKind.Object
                          && r.Data.TryGetProperty("updated_at", out var u)
                ? (u.GetString() ?? "") : "";
            if (updated.Length == 0) return;

            OnUi(() =>
            {
                AppSettings.LlmProfileCloudUpdatedAt = updated;
                AppSettings.LlmProfileLocalChangedAt = ParseCloudTime(updated) ?? DateTime.Now;
                AppSettings.Save();
            });
        }
        catch
        {
            // 上传失败保留 localChanged，下次登录/启动会重试。
        }
        finally
        {
            _pushing = false;
        }
    }

    private static ProfileDto Snapshot() => new()
    {
        MarkingEndpointId = AppSettings.LlmMarkingEndpointId,
        MarkingModel = AppSettings.LlmMarkingModel,
        Endpoints = AppSettings.LlmEndpoints.Select(ep => new EndpointDto
        {
            Id = ep.Id,
            Name = ep.Name,
            BaseUrl = ep.BaseUrl,
            Model = ep.Model,
            ApiKey = SecretStore.GetLlmKey(ep.BaseUrl),
        }).ToList(),
    };

    /// <summary>把云端配置写回本机：模型列表以云端为准，API Key 按服务地址写入 DPAPI 凭据库。</summary>
    private static void Apply(ProfileDto dto, string cloudUpdated)
    {
        var endpoints = dto.Endpoints
            .Where(e => !string.IsNullOrWhiteSpace(e.BaseUrl))
            .Select(e => new LlmEndpoint
            {
                Id = string.IsNullOrWhiteSpace(e.Id) ? Guid.NewGuid().ToString("N")[..8] : e.Id,
                Name = string.IsNullOrWhiteSpace(e.Name) ? e.BaseUrl : e.Name,
                BaseUrl = e.BaseUrl.Trim(),
                Model = (e.Model ?? "").Trim(),
            })
            .ToList();

        if (endpoints.Count > 0)
        {
            AppSettings.LlmEndpoints = endpoints;
            foreach (var e in dto.Endpoints)
            {
                // 空 Key 不覆盖本机已有值，避免云端早期数据把本机凭据清空。
                if (!string.IsNullOrEmpty(e.ApiKey) && !string.IsNullOrWhiteSpace(e.BaseUrl))
                    SecretStore.SetLlmKey(e.BaseUrl, e.ApiKey);
            }
        }

        var ids = AppSettings.LlmEndpoints.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        AppSettings.LlmMarkingEndpointId = ids.Contains(dto.MarkingEndpointId) ? dto.MarkingEndpointId : "";
        AppSettings.LlmMarkingModel = dto.MarkingModel ?? "";
        AppSettings.LlmProfileCloudUpdatedAt = cloudUpdated;
        AppSettings.LlmProfileLocalChangedAt = ParseCloudTime(cloudUpdated) ?? DateTime.Now;
        AppSettings.Save();
        Applied?.Invoke();
    }

    private static DateTime? ParseCloudTime(string iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return null;
        return DateTimeOffset.TryParse(iso, out var t) ? t.LocalDateTime : null;
    }

    private static void OnUi(Action action)
    {
        if (Application.Current is not { } app || app.Dispatcher.CheckAccess())
        {
            action();
            return;
        }
        app.Dispatcher.Invoke(action);
    }
}
