using System;
using System.Threading.Tasks;
using System.Windows.Threading;
using Nova.Browser.Recording;

namespace Nova.Browser;

/// <summary>
/// 手机扫码登录的“后台看护”：生成一次性登录码后，即使「手机连接」窗口已经关掉，
/// 电脑也会继续轮询，老师在手机页点登录/切换后电脑能立即切换账号。
/// 只操作共享会话（CampusAuth.Shared），与整台电脑的账号一致。
/// </summary>
public static class HubLoginService
{
    private static DispatcherTimer? _timer;
    private static string _key = "";
    private static string _poll = "";
    private static DateTime _deadline = DateTime.MinValue;
    private static bool _busy;

    /// <summary>手机确认并切换成功后触发（「手机连接」窗口据此换一张新码，方便下一位老师直接扫）。</summary>
    public static event Action? Succeeded;

    /// <summary>生成一个新的登录链接（云端 /t/?k=…&amp;back=…），并在后台等到手机确认。</summary>
    /// <param name="backUrl">确认后手机去哪：空 = 自动分流（同网走局域网 /hub，跨网走云端兜底页）。</param>
    public static async Task<string> CreateUrlAsync(string backUrl)
    {
        var campus = CampusAuth.Shared;
        if (string.IsNullOrEmpty(campus.ServerBase)) return "";

        // 跨网兜底：手机确认后先落到云端，由云端按出口 IP 决定去局域网还是云端页
        var hub = backUrl;
        if (hub.Length == 0)
        {
            var bridgeKey = await CloudPhoneBridge.EnsureKeyAsync();
            hub = bridgeKey.Length > 0
                ? campus.ServerBase.TrimEnd('/') + "/api/bridge/go?k=" + Uri.EscapeDataString(bridgeKey)
                : (SmallExamServer.Shared.Port > 0 ? MobileHub.Url : ""); // 云端登记失败：退回局域网总入口（同 WiFi 仍可用）
        }

        var (ok, _, key, poll, _, sec) = await campus.CreateQrLoginAsync();
        if (!ok || key.Length == 0) return "";

        _key = key;
        _poll = poll;
        _deadline = DateTime.UtcNow.AddSeconds(Math.Max(60, sec));
        EnsureTimer().Start();

        var url = campus.ServerBase.TrimEnd('/') + "/t/?k=" + Uri.EscapeDataString(key);
        if (hub.Length > 0) url += "&back=" + Uri.EscapeDataString(hub);
        return url;
    }

    private static DispatcherTimer EnsureTimer()
    {
        if (_timer != null) return _timer;
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _timer.Tick += (_, _) => Poll();
        return _timer;
    }

    private static async void Poll()
    {
        if (_busy || _key.Length == 0) return;
        _busy = true;
        try
        {
            if (DateTime.UtcNow > _deadline)
            {
                Stop();
                return;
            }

            var (ok, _, err) = await CampusAuth.Shared.PollQrLoginAsync(_key, _poll);
            if (ok)
            {
                var who = CampusAuth.Shared.RealName;
                if (string.IsNullOrEmpty(who)) who = CampusAuth.Shared.Phone;
                Stop();
                RecordingToastWindow.ShowInfo("已切换账号", who);
                Succeeded?.Invoke();
            }
            else if (err is "qr_expired" or "qr_used")
            {
                Stop();
            }
        }
        catch
        {
            /* 网络抖动：下一轮再查 */
        }
        finally
        {
            _busy = false;
        }
    }

    private static void Stop()
    {
        _key = "";
        _poll = "";
        _deadline = DateTime.MinValue;
        _timer?.Stop();
    }
}
