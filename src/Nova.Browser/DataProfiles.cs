using System;

namespace Nova.Browser;

/// <summary>
/// NTP 卡片与书签的"数据档案"和校园账号绑定：
/// - 未登录 → local 档案（本机的卡片与书签）
/// - 已登录 → u{user_no} 档案（该账号的卡片与书签）
///
/// 退出登录只是切回 local 档案，账号档案文件仍留在本机磁盘上；云端同步（上传/下载备份）
/// 是手动操作、只是副本通道，因此即使服务器到期、无法续期或彻底不可用，
/// 老师本地的卡片与书签也照常可用。
/// </summary>
internal static class DataProfiles
{
    /// <summary>会话对应的档案键（未登录 = local）。</summary>
    public static string KeyFor(CampusAuth auth)
        => auth.IsLoggedIn && auth.UserNo > 0 ? "u" + auth.UserNo : "local";

    /// <summary>按会话切换档案；发生变化时即时刷新已打开的 NTP 页面与书签窗口。</summary>
    public static void Apply(CampusAuth auth)
    {
        var key = KeyFor(auth);
        var changed = NtpCards.SetProfile(key);
        changed |= Bookmarks.SetProfile(key);
        if (changed) RefreshUi();
    }

    /// <summary>让已打开的 NTP 页面与书签窗口改用新档案的数据。</summary>
    private static void RefreshUi()
    {
        try
        {
            foreach (var w in MainWindow.AllWindows)
                foreach (var tab in w.AllTabs())
                    tab.View.PushNtpCards();
            BookmarkWindow.ReloadAll();
        }
        catch { /* 刷新失败不影响数据本身，下次打开时自然读到新档案 */ }
    }
}
