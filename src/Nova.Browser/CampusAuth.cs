using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nova.Browser;

/// <summary>
/// 校园版账号与授权会话：对接学校服务端的 /api/auth/*、/api/license/*、/api/user/*。
/// - 普通窗口共享全局会话 <see cref="Shared"/>：token 经 SecretStore(DPAPI) 加密保存，重启保留。
/// - 私密窗口通过 <see cref="CreateEphemeral"/> 各自持有独立临时会话：token 只存内存、关闭即消失，
///   互不影响，从而可在一台电脑上同时登录多个校园账号（例如并行跑多路 AI 阅卷）。
/// - 未登录时浏览器照常使用；整个教学平台（教学工作台及其所有模块）与「云端收藏同步」等门禁功能要求先登录。
/// - 状态变化通过 Changed 事件通知 UI（主窗 / 设置页据此刷新显示）。
/// </summary>
public sealed class CampusAuth
{
    /// <summary>普通窗口共享的全局会话（进程内唯一，token 持久化）。</summary>
    public static CampusAuth Shared { get; } = new CampusAuth(persist: true);

    /// <summary>创建独立的临时会话（私密窗口专用，token 不落盘、关闭即失效）。</summary>
    public static CampusAuth CreateEphemeral() => new CampusAuth(persist: false);

    // 走 CampusTls：对校园服务器做证书指纹校验（服务器是自签证书），其它地址走系统默认校验
    private static readonly HttpClient Http = CampusTls.CreateHttpClient(TimeSpan.FromSeconds(20));

    private readonly bool _persist;   // true = 写入本机凭据库；false = 仅内存（私密窗口）
    private CampusAuth(bool persist) => _persist = persist;

    /// <summary>服务端根地址（不含 /api）。空 = 未配置。全局配置（与窗口无关）。</summary>
    public string ServerBase
    {
        get => (AppSettings.CampusServerBase ?? "").Trim().TrimEnd('/');
        set { AppSettings.CampusServerBase = CampusTls.NormalizeServerBase(value); AppSettings.Save(); }
    }

    public string Token { get; private set; } = "";
    public string Phone { get; private set; } = "";
    /// <summary>实名姓名（激活时填写；用于阅卷任务区分与追溯）。</summary>
    public string RealName { get; private set; } = "";
    public int UserNo { get; private set; }
    public string OrgCode { get; private set; } = "";
    public string OrgName { get; private set; } = "";
    /// <summary>ACTIVE / EXPIRED / NONE（无授权） / ADMIN（管理员账号） / ""（未知）。</summary>
    public string LicenseStatus { get; private set; } = "";
    public string LicenseExpireAt { get; private set; } = "";
    public int DaysLeft { get; private set; }

    private readonly HashSet<string> _features = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>任教组合（年级 + 科目）。一位老师可有多条，如「七年级 · 数学」「八年级 · 数学」。</summary>
    public sealed record TeachingItem(string Grade, string Subject);

    /// <summary>任教信息（服务端 user_teaching 表；学校随账号绑定的单位，不在此列表）。</summary>
    public List<TeachingItem> Teaching { get; } = [];

    /// <summary>任教信息的单行摘要，如「七年级数学、八年级数学」。</summary>
    public string TeachingSummary() =>
        string.Join("、", Teaching.Select(t => t.Grade + t.Subject));

    public bool IsLoggedIn => !string.IsNullOrEmpty(Token);
    /// <summary>管理员账号（管理端使用，不依赖单位授权）。</summary>
    public bool IsAdminAccount => string.Equals(LicenseStatus, "ADMIN", StringComparison.OrdinalIgnoreCase);
    public bool IsActive => string.Equals(LicenseStatus, "ACTIVE", StringComparison.OrdinalIgnoreCase) || IsAdminAccount;
    public bool HasFeature(string code) => _features.Contains(code);

    /// <summary>状态变化事件（登录 / 登出 / 刷新 / 续期后触发）。</summary>
    public event Action? Changed;

    /// <summary>启动时对全局会话调用一次：恢复本地 token，并在有 token 时后台静默刷新授权状态。</summary>
    public void Init()
    {
        if (!_persist) return; // 临时会话没有可恢复的持久化内容
        MigrateServerBaseToHttps();
        Token = SecretStore.Get(SecretStore.KeyCampusToken);
        Phone = AppSettings.CampusPhone ?? "";
        if (IsLoggedIn) _ = RefreshAsync();
    }

    /// <summary>
    /// 启动时把服务器地址平滑迁移（只针对内置校园服务器，且会持久化）：
    /// 1) 老版本默认的 IP 直连地址 → 域名（证书受信任，手机浏览器扫码不再报「不安全」）；
    /// 2) 误写成 http 的内置地址 → https。用户自己填的其它地址原样保留。
    /// </summary>
    private static void MigrateServerBaseToHttps()
    {
        var cur = (AppSettings.CampusServerBase ?? "").Trim();
        if (string.Equals(cur.TrimEnd('/'), AppSettings.LegacyCampusServerBase, StringComparison.OrdinalIgnoreCase)
            || string.Equals(cur.TrimEnd('/'), "http://110.42.242.125", StringComparison.OrdinalIgnoreCase))
        {
            AppSettings.CampusServerBase = AppSettings.DefaultCampusServerBase;
            AppSettings.Save();
            return;
        }

        var fixedUp = CampusTls.NormalizeServerBase(cur);
        if (!string.Equals(cur, fixedUp, StringComparison.Ordinal))
        {
            AppSettings.CampusServerBase = fixedUp;
            AppSettings.Save();
        }
    }

    private void Raise() => Changed?.Invoke();

    private static string DeviceId() => "nova-" + Environment.MachineName;

    /// <summary>服务端错误码 → 面向教师的可读提示。</summary>
    public static string ErrorText(string error) => error switch
    {
        "invalid_credentials" => "手机号或密码错误",
        "invalid_code" => "授权码无效或不可用",
        "phone_taken" => "该手机号已注册，请直接用密码登录",
        "invalid_phone" => "手机号格式不正确（11 位，1 开头）",
        "weak_password" => "密码需 8-64 位且同时包含字母和数字",
        "account_disabled" => "该账号已被停用，请联系学校管理员",
        "login_locked" => "尝试次数过多，请约 1 分钟后再试",
        "too_many_requests" => "操作过于频繁，请稍后再试",
        "http_429" => "操作过于频繁，请稍后再试",
        "invalid_token" => "登录已失效，请重新登录",
        "license_expired" => "授权已到期，请使用续期码续期",
        "feature_denied" => "该功能未对本单位开放",
        "missing_password" => "请填写当前密码和新密码",
        "invalid_old_password" => "当前密码不正确",
        "same_password" => "新密码不能与当前密码相同",
        "code_expired" => "重置码已过期，请让管理员重新生成",
        "too_many_attempts" => "错误次数过多，请让管理员重新生成重置码",
        "missing_code" => "请填写重置码",
        "missing_name" => "请填写姓名（实名制）",
        "invalid_name" => "姓名不合法（1-30 个字符）",
        "qr_expired" => "二维码已过期，请点「刷新二维码」",
        "qr_used" => "二维码已使用，请刷新后重试",
        "not_teacher" => "家长账号不能用于电脑登录",
        "invalid_share_code" => "共享码格式不正确",
        "share_not_found" => "共享码无效或已被撤销",
        "invalid_teaching" => "任教信息格式不正确，请重新选择年级与科目",
        "not_same_org" => "这场考试只共享给同校老师",
        "share_too_many" => "共享的考试过多，请先撤销一些",
        "invalid_plan" => "方案内容不完整，无法共享",
        "share_corrupted" => "共享方案已损坏，请让共享老师重新发布",
        "not_owner" => "只有共享发起人可以撤销",
        "need_head_teacher" => "这个班已设班主任，家长码由班主任统一发放（任课老师可单个补发）",
        "roster_conflict" => "全校名册刚被同事改过，请先「从云端恢复」再改",
        "readonly" => "你不是这个班的班主任，不能改全校名册",
        "no_server" => "未配置校园服务器地址",
        "" => "操作失败，请稍后重试",
        _ => error.StartsWith("network:", StringComparison.OrdinalIgnoreCase)
            ? "无法连接服务器，请检查网络或服务器地址"
            : ("操作失败：" + error)
    };

    // ── 核心请求 ────────────────────────────────────────────────────

    private async Task<(bool Ok, string Error, JsonElement Data)> CallAsync(
        HttpMethod method, string path, object? body, string? token, CancellationToken ct = default)
    {
        var baseUrl = ServerBase;
        if (string.IsNullOrEmpty(baseUrl)) return (false, "no_server", default);
        var url = baseUrl + "/api" + path;
        try
        {
            var json = body is null ? "" : JsonSerializer.Serialize(body);
            var bytes = body is null ? null : Encoding.UTF8.GetBytes(json);
            // 大请求体（同步课件时 base64 后的 HTML 约 3MB）先 gzip：上行流量省约 2/3。
            // 旧版服务器不认 gzip 请求体时会返回 4xx/5xx，下面自动退回明文重发一次。
            var tryGzip = bytes is { Length: >= 8 * 1024 };
            for (var attempt = 0; ; attempt++)
            {
                using var req = new HttpRequestMessage(method, url);
                var tk = token ?? "";
                if (tk.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tk);
                if (bytes is not null)
                {
                    req.Content = attempt == 0 && tryGzip
                        ? GzipJsonContent(bytes)
                        : new StringContent(json, Encoding.UTF8, "application/json");
                }
                using var resp = await Http.SendAsync(req, ct);
                var text = await resp.Content.ReadAsStringAsync(ct);
                JsonElement el = default;
                try { using var doc = JsonDocument.Parse(text); el = doc.RootElement.Clone(); } catch { /* 非 JSON */ }
                if (el.ValueKind == JsonValueKind.Object
                    && el.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
                {
                    var err = el.TryGetProperty("error", out var e) ? (e.GetString() ?? "") : "unknown";
                    // 只有「这次请求用的就是当前 token」才清会话：
                    // 换号 / 扫码重登时，旧 token 的迟到响应不应把刚换上的新 token 清掉。
                    if (err == "invalid_token" && tk.Length > 0 &&
                        string.Equals(tk, Token, StringComparison.Ordinal))
                        SetToken("");
                    return (false, err, el);
                }
                if (!resp.IsSuccessStatusCode)
                {
                    if (attempt == 0 && tryGzip) continue;   // 老服务器：退回明文再试一次
                    return (false, "http_" + (int)resp.StatusCode, el);
                }
                return (true, "", el);
            }
        }
        catch (Exception ex)
        {
            return (false, "network:" + ex.GetBaseException().Message, default);
        }
    }

    private static ByteArrayContent GzipJsonContent(byte[] bytes)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(bytes, 0, bytes.Length);
        var content = new ByteArrayContent(ms.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        content.Headers.ContentEncoding.Add("gzip");
        return content;
    }

    private void SetToken(string token)
    {
        Token = token ?? "";
        if (_persist) SecretStore.Set(SecretStore.KeyCampusToken, Token);
    }

    private void ApplyProfile(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return;
        if (el.TryGetProperty("user_no", out var un) && un.ValueKind == JsonValueKind.Number) UserNo = un.GetInt32();
        if (el.TryGetProperty("phone", out var ph) && ph.ValueKind == JsonValueKind.String)
        {
            var v = ph.GetString();
            if (!string.IsNullOrEmpty(v)) Phone = v;
        }
        if (el.TryGetProperty("real_name", out var rn) && rn.ValueKind == JsonValueKind.String)
            RealName = rn.GetString() ?? "";
        _features.Clear();
        if (el.TryGetProperty("license", out var lic) && lic.ValueKind == JsonValueKind.Object)
        {
            LicenseStatus = lic.TryGetProperty("status", out var s) ? (s.GetString() ?? "") : "";
            OrgCode = lic.TryGetProperty("org_code", out var oc) ? (oc.GetString() ?? "") : "";
            OrgName = lic.TryGetProperty("org_name", out var on) ? (on.GetString() ?? "") : "";
            LicenseExpireAt = lic.TryGetProperty("expire_at", out var ex) ? (ex.GetString() ?? "") : "";
            DaysLeft = lic.TryGetProperty("days_left", out var dl) && dl.ValueKind == JsonValueKind.Number ? dl.GetInt32() : 0;
        }
        if (el.TryGetProperty("features", out var fs) && fs.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in fs.EnumerateArray())
                if (f.TryGetProperty("code", out var c) && c.GetString() is { Length: > 0 } code)
                    _features.Add(code);
        }
        Teaching.Clear();
        if (el.TryGetProperty("teaching", out var ts) && ts.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in ts.EnumerateArray())
            {
                var g = t.TryGetProperty("grade", out var ge) ? (ge.GetString() ?? "") : "";
                var s = t.TryGetProperty("subject", out var se) ? (se.GetString() ?? "") : "";
                if (g.Length > 0 && s.Length > 0) Teaching.Add(new TeachingItem(g, s));
            }
        }
    }

    private void Reset()
    {
        UserNo = 0; OrgCode = ""; OrgName = "";
        LicenseStatus = ""; LicenseExpireAt = ""; DaysLeft = 0;
        RealName = "";
        Teaching.Clear();
        _features.Clear();
    }

    /// <summary>登录/激活成功后记住手机号（仅全局会话写盘，私密会话不落盘）。</summary>
    private void RememberPhone()
    {
        if (!_persist) return;
        AppSettings.CampusPhone = Phone;
        AppSettings.Save();
    }

    // ── 对外操作 ────────────────────────────────────────────────────

    /// <summary>首次激活：手机号 + 姓名(实名) + 注册授权码 + 设置密码。
    /// 返回值额外带回「第几位用户 / 当前总人数」，用于注册成功后的欢迎弹窗。</summary>
    public async Task<(bool Ok, string Error, int Ordinal, int Total)> ActivateAsync(string phone, string password, string code, string realName)
    {
        var r = await CallAsync(HttpMethod.Post, "/auth/activate",
            new { phone, password, code, real_name = realName, device_id = DeviceId() }, null);
        if (!r.Ok) return (false, r.Error, 0, 0);
        SetToken(r.Data.TryGetProperty("token", out var t) ? (t.GetString() ?? "") : "");
        ApplyProfile(r.Data);
        RememberPhone();
        Raise();
        var ordinal = r.Data.ValueKind == JsonValueKind.Object
                      && r.Data.TryGetProperty("user_ordinal", out var o) && o.ValueKind == JsonValueKind.Number
            ? o.GetInt32() : 0;
        var total = r.Data.ValueKind == JsonValueKind.Object
                    && r.Data.TryGetProperty("total_users", out var n) && n.ValueKind == JsonValueKind.Number
            ? n.GetInt32() : ordinal;
        return (true, "", ordinal, total);
    }

    /// <summary>日常登录：手机号 + 密码。</summary>
    public async Task<(bool Ok, string Error)> LoginAsync(string phone, string password)
    {
        var r = await CallAsync(HttpMethod.Post, "/auth/login",
            new { phone, password, device_id = DeviceId() }, null);
        if (!r.Ok) return (false, r.Error);
        SetToken(r.Data.TryGetProperty("token", out var t) ? (t.GetString() ?? "") : "");
        ApplyProfile(r.Data);
        RememberPhone();
        Raise();
        return (true, "");
    }

    /// <summary>刷新会话与授权状态（用于启动、门禁前、设置页打开时）。</summary>
    public async Task<(bool Ok, string Error)> RefreshAsync()
    {
        if (!IsLoggedIn) return (false, "invalid_token");
        var used = Token;
        var r = await CallAsync(HttpMethod.Get, "/auth/info", null, used);
        if (!r.Ok)
        {
            // 同上：只有失败的是当前 token 才清资料；旧 token 的迟到响应不动新会话
            if (r.Error == "invalid_token" && string.Equals(used, Token, StringComparison.Ordinal))
            {
                Reset();
                Raise();
            }
            return (false, r.Error);
        }
        ApplyProfile(r.Data);
        Raise();
        return (true, "");
    }

    /// <summary>授权续期：用新的续期码延长到期时间。</summary>
    public async Task<(bool Ok, string Error)> RenewAsync(string code)
    {
        if (!IsLoggedIn) return (false, "invalid_token");
        var r = await CallAsync(HttpMethod.Post, "/license/renew", new { code }, Token);
        if (!r.Ok) return (false, r.Error);
        ApplyProfile(r.Data);
        Raise();
        return (true, "");
    }

    /// <summary>上传云端收藏备份（服务端模式）。base64 = 加密备份文件内容。</summary>
    public async Task<(bool Ok, string Error)> CloudPutAsync(string base64)
    {
        if (!IsLoggedIn) return (false, "invalid_token");
        var r = await CallAsync(HttpMethod.Post, "/cloud/backup", new { payload = base64 }, Token);
        return r.Ok ? (true, "") : (false, r.Error);
    }

    /// <summary>拉取云端收藏备份（服务端模式）。返回加密备份文件的 Base64（无备份时为空串）。</summary>
    public async Task<(bool Ok, string Error, string Base64)> CloudGetAsync()
    {
        if (!IsLoggedIn) return (false, "invalid_token", "");
        var r = await CallAsync(HttpMethod.Get, "/cloud/backup", null, Token);
        if (!r.Ok) return (false, r.Error, "");
        var b64 = r.Data.ValueKind == JsonValueKind.Object && r.Data.TryGetProperty("payload", out var p)
            ? (p.GetString() ?? "") : "";
        return (true, "", b64);
    }

    /// <summary>
    /// 带会话 token 的通用 JSON 请求（给小考线的班级名册同步这类"轻接口"用，
    /// 免得每个功能都自己再写一套 HTTP/鉴权）。未登录返回 <c>invalid_token</c>。
    /// </summary>
    public Task<(bool Ok, string Error, JsonElement Data)> PostJsonAsync(string path, object? body, CancellationToken ct = default)
        => IsLoggedIn ? CallAsync(HttpMethod.Post, path, body, Token, ct)
                      : Task.FromResult<(bool, string, JsonElement)>((false, "invalid_token", default));

    /// <inheritdoc cref="PostJsonAsync"/>
    public Task<(bool Ok, string Error, JsonElement Data)> GetJsonAsync(string path, CancellationToken ct = default)
        => IsLoggedIn ? CallAsync(HttpMethod.Get, path, null, Token, ct)
                      : Task.FromResult<(bool, string, JsonElement)>((false, "invalid_token", default));

    /// <summary>保存本人的任教信息（年级 + 科目，可多行）。学校由账号绑定的单位决定，不可自填。</summary>
    public async Task<(bool Ok, string Error)> SaveTeachingAsync(IReadOnlyList<TeachingItem> items)
    {
        if (!IsLoggedIn) return (false, "invalid_token");
        var payload = new
        {
            teaching = items.Select(i => new { grade = i.Grade, subject = i.Subject }).ToArray(),
        };
        var r = await CallAsync(HttpMethod.Post, "/auth/profile", payload, Token);
        if (!r.Ok) return (false, r.Error);
        ApplyProfile(r.Data);
        Raise();
        return (true, "");
    }

    /// <summary>退出登录：通知服务端作废会话并清除本地 token。</summary>
    public async Task LogoutAsync()
    {
        if (IsLoggedIn)
        {
            try { await CallAsync(HttpMethod.Post, "/auth/logout", new { }, Token); } catch { /* 忽略 */ }
        }
        SetToken("");
        Reset();
        Raise();
    }

    /// <summary>本人修改密码（需当前密码）。成功后服务端会注销其它设备的会话。</summary>
    public async Task<(bool Ok, string Error)> ChangePasswordAsync(string oldPassword, string newPassword)
    {
        if (!IsLoggedIn) return (false, "invalid_token");
        var r = await CallAsync(HttpMethod.Post, "/auth/change_password",
            new { old_password = oldPassword, new_password = newPassword }, Token);
        return r.Ok ? (true, "") : (false, r.Error);
    }

    /// <summary>忘记密码·凭一次性重置码自助重置（无需登录）。成功后需用新密码重新登录。</summary>
    public async Task<(bool Ok, string Error)> ResetPasswordByCodeAsync(string phone, string code, string newPassword)
    {
        var r = await CallAsync(HttpMethod.Post, "/auth/reset_by_code",
            new { phone, code, new_password = newPassword }, null);
        return r.Ok ? (true, "") : (false, r.Error);
    }

    // ── 扫码登录（电脑出码，手机打开 /t/ 确认）─────────────────────────

    /// <summary>
    /// 生成一次扫码登录。返回：
    /// key = 放进二维码的一次性标识；poll = **只给本机**的取值秘钥（绝不进二维码）；
    /// url = 手机要打开的网址（{服务器}/t/?k=…）；expiresSec = 有效期秒数。
    /// </summary>
    public async Task<(bool Ok, string Error, string Key, string Poll, string Url, int ExpiresSec)>
        CreateQrLoginAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(ServerBase)) return (false, "no_server", "", "", "", 0);
        var r = await CallAsync(HttpMethod.Post, "/auth/qr/create", new { device_id = DeviceId() }, null, ct);
        if (!r.Ok) return (false, r.Error, "", "", "", 0);
        var key = r.Data.ValueKind == JsonValueKind.Object && r.Data.TryGetProperty("key", out var k) ? (k.GetString() ?? "") : "";
        var poll = r.Data.ValueKind == JsonValueKind.Object && r.Data.TryGetProperty("poll", out var p) ? (p.GetString() ?? "") : "";
        var sec = r.Data.ValueKind == JsonValueKind.Object && r.Data.TryGetProperty("expires_sec", out var e) && e.ValueKind == JsonValueKind.Number
            ? e.GetInt32() : 180;
        if (key.Length == 0 || poll.Length == 0) return (false, "bad_response", "", "", "", 0);
        return (true, "", key, poll, ServerBase + "/t/?k=" + Uri.EscapeDataString(key), sec);
    }

    /// <summary>
    /// 轮询扫码结果。<c>Status</c>：pending = 还没确认；confirmed = 已确认并**已登录成功**；
    /// 其余为空（看 <c>Error</c>，如 qr_expired / qr_used）。
    /// </summary>
    public async Task<(bool Ok, string Status, string Error)> PollQrLoginAsync(string key, string poll, CancellationToken ct = default)
    {
        var path = "/auth/qr/poll?k=" + Uri.EscapeDataString(key ?? "") + "&p=" + Uri.EscapeDataString(poll ?? "");
        var r = await CallAsync(HttpMethod.Get, path, null, null, ct);
        if (!r.Ok) return (false, "", r.Error);
        var st = r.Data.ValueKind == JsonValueKind.Object && r.Data.TryGetProperty("status", out var s) ? (s.GetString() ?? "") : "";
        if (st == "confirmed")
        {
            SetToken(r.Data.TryGetProperty("token", out var t) ? (t.GetString() ?? "") : "");
            ApplyProfile(r.Data);
            RememberPhone();
            Raise();
            return (true, "confirmed", "");
        }
        return (false, st, "");
    }

    /// <summary>授权状态的中文摘要（供 UI 显示）。</summary>
    public string StatusText()
    {
        if (!IsLoggedIn) return "未登录";
        if (IsAdminAccount)
            return string.IsNullOrEmpty(RealName) ? $"管理员账号 · {Phone}" : $"管理员账号 · {RealName}";
        if (!IsActive) return $"已过期（{OrgName}）";
        var who = string.IsNullOrEmpty(RealName) ? Phone : $"{RealName}（{Phone}）";
        return $"{who} · {OrgName} · 剩余 {DaysLeft} 天";
    }
}
