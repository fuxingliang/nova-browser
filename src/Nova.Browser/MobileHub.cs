using System.IO;
using System.Linq;

namespace Nova.Browser;

/// <summary>手机端一个可用模块（由电脑端实时判断是否已开启）。</summary>
public sealed record MobileModule(string Key, string Name, string Desc, string Url, bool Enabled, string Hint);

/// <summary>
/// 手机端总入口：所有课堂二维码都指向同一个 <c>/hub</c> 地址，扫任意一个都能看到全部模块。
/// 口令在整个 Nova 进程内固定；模块是否可用按电脑端当前状态实时判断（播放器/讲评/小考场次）。
/// </summary>
public static class MobileHub
{
    // 固定令牌：写进手机保存的链接里，Nova 重启后手机页仍能打开（以前每次启动换新，手机要重新扫码）
    private static readonly string TokenValue = LoadOrCreateToken();

    private static string LoadOrCreateToken()
    {
        try
        {
            var t = SecretStore.Get(SecretStore.KeyHubToken);
            if (t.Length >= 8) return t;
            t = Guid.NewGuid().ToString("N")[..16];
            SecretStore.Set(SecretStore.KeyHubToken, t);
            return t;
        }
        catch
        {
            return Guid.NewGuid().ToString("N")[..12];
        }
    }

    public static string Token => TokenValue;

    /// <summary>电脑端当前登录账号的显示名（未登录为空）。由主窗口在账号变化时同步。</summary>
    public static string AccountName { get; set; } = "";

    public static bool LoggedIn { get; set; }

    /// <summary>手机端点「让这台电脑下线」时触发；主窗口订阅后执行真正的退出。</summary>
    public static event Action? LogoutRequested;

    public static void RequestLogout() => LogoutRequested?.Invoke();

    public static bool IsValid(string token) =>
        token.Length > 0 && string.Equals(token, TokenValue, StringComparison.Ordinal);

    /// <summary>统一扫码地址（所有二维码都用它）。</summary>
    public static string Url => SmallExamServer.Shared.BaseUrl + "/hub?t=" + TokenValue;

    /// <summary>
    /// 二维码里放的入口地址：优先云端「一张码」（同网自动回局域网 /hub，跨网进云端兜底页），
    /// 未登录校园账号或云端登记失败时退回局域网地址。
    /// </summary>
    public static string EntryUrl
    {
        get
        {
            var key = CloudPhoneBridge.Key;
            var baseUrl = CampusAuth.Shared.ServerBase;
            if (key.Length > 0 && baseUrl.Length > 0)
                return baseUrl.TrimEnd('/') + "/api/bridge/go?k=" + Uri.EscapeDataString(key);
            return Url;
        }
    }

    /// <summary>当前可用模块；不可用的模块也返回（手机页显示为灰色并说明原因）。</summary>
    public static IReadOnlyList<MobileModule> Modules()
    {
        var list = new List<MobileModule>
        {
            new("type", "手机输入", "用手机输入法打字，文字直接进电脑光标",
                "/type?t=" + PhoneInputHub.Token, true, ""),
        };

        var boardOpen = WhiteboardRemoteHub.IsOpen;
        list.Add(new("board", "白板控制", "最大化 · 移动 · 新建板书 · 撤销 · 保存",
            "/board?t=" + TokenValue, boardOpen,
            boardOpen ? "" : "电脑上打开白板后可用"));

        var remote = RemoteControlHub.ActiveToken;
        list.Add(new("remote", "课堂遥控", "翻页 · 切换课件 · 开白板 · 退出播放",
            remote.Length > 0 ? "/remote?t=" + remote : "", remote.Length > 0,
            remote.Length > 0 ? "" : "电脑上打开课堂播放后可用"));

        var classroom = SmallExamServer.Shared.ClassroomToken;
        list.Add(new("classroom", "拍照讲评", "拍学生解答，电脑分析后投屏讲解",
            classroom.Length > 0 ? "/classroom?t=" + classroom : "", classroom.Length > 0,
            classroom.Length > 0 ? "" : "电脑上打开「课堂讲评」并点「同一 Wi-Fi 直传」后可用"));

        var hasSession = SmallExamServer.Shared.Session != null;
        list.Add(new("exam", "小考拍照上传", "按名册拍答卷，自动识别学生",
            "/app", hasSession,
            hasSession ? "" : "电脑上打开小考线场次后可用"));

        // 手机看批改图：和上面所有课堂功能共用这一张码，扫码后在这里选
        var session = SmallExamServer.Shared.Session;
        var hasPapers = false;
        var reviewToken = "";
        if (session is not null)
        {
            lock (session.Papers)
            {
                reviewToken = session.Token;
                hasPapers = session.Papers.Any(p => File.Exists(SmallExamAnnotate.FileFor(session.Id, p)));
            }
        }
        list.Add(new("review", "看批改图", "在手机上看本次批改图（同一 WiFi）",
            hasPapers ? "/review" + (reviewToken.Length > 0 ? "?t=" + Uri.EscapeDataString(reviewToken) : "") : "",
            hasPapers,
            hasPapers ? "" : "电脑上收到答卷并生成批改图后可用"));

        return list;
    }
}
