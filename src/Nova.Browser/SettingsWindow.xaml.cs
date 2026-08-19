using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// 设置面板：主页 URL + 默认搜索引擎。
/// 保存即写回 AppSettings 并持久化，浏览器其余部分实时读取。
/// </summary>
public partial class SettingsWindow : Window
{
    /// <summary>数据目录展示（只读信息）。</summary>
    public string DataFolder { get; } = App.UserDataFolder;

    /// <summary>程序版本号（关于页展示）。</summary>
    public string Version { get; } =
        "版本 " + System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3);

    /// <summary>WebDAV 云同步默认服务器地址（坚果云）。用户只管账号和密码，地址已预填。</summary>
    private const string DefaultWebDavUrl = "https://dav.jianguoyun.com/dav/";

    public SettingsWindow()
    {
        InitializeComponent();
        DataContext = this;

        HomePageBox.Text = AppSettings.HomePage;

        // 主题：选择即全局生效（ThemeManager 同步持久化）
        ThemeBox.ItemsSource = new[]
        {
            new KeyValuePair<string, ThemeId>("深色", ThemeId.Dark),
            new KeyValuePair<string, ThemeId>("浅色", ThemeId.Light),
            new KeyValuePair<string, ThemeId>("科技青蓝", ThemeId.Cyan),
            new KeyValuePair<string, ThemeId>("潮流紫", ThemeId.Purple),
        };
        ThemeBox.DisplayMemberPath = "Key";
        ThemeBox.SelectedValuePath = "Value";
        ThemeBox.SelectedValue = ThemeManager.Current;
        ThemeBox.SelectionChanged += (_, _) =>
        {
            if (ThemeBox.SelectedValue is ThemeId id) ThemeManager.Apply(id);
        };

        // 语言：中文/英语（即时生效；AppSettings.Language 持久化，重启后保持）
        LanguageBox.ItemsSource = new[]
        {
            new KeyValuePair<string, LocaleId>("中文（简体）", LocaleId.ZhCn),
            new KeyValuePair<string, LocaleId>("English", LocaleId.EnUs),
        };
        LanguageBox.DisplayMemberPath = "Key";
        LanguageBox.SelectedValuePath = "Value";
        LanguageBox.SelectedValue = LocaleManager.Current;
        LanguageBox.SelectionChanged += (_, _) => { if (LanguageBox.SelectedValue is LocaleId id) LocaleManager.Apply(id); };

        // 下拉框直接展示内置搜索引擎列表
        EngineBox.ItemsSource = SearchEngines.All;
        EngineBox.DisplayMemberPath = nameof(SearchEngine.Name);
        for (var i = 0; i < SearchEngines.All.Length; i++)
        {
            if (SearchEngines.All[i].Id == AppSettings.SearchEngineId)
            {
                EngineBox.SelectedIndex = i;
                break;
            }
        }

        AdBlockToggle.IsChecked = AppSettings.AdBlockEnabled;
        PasswordAutosaveToggle.IsChecked = AppSettings.PasswordAutosaveEnabled;
        ThrottleToggle.IsChecked = AppSettings.BackgroundThrottleEnabled;
        StatusBarToggle.IsChecked = AppSettings.ShowStatusBar;

        // 云同步（WebDAV）：回填已保存的配置；服务器地址未设置时预填坚果云默认值（用户只管账号和密码）
        WebDavUrlBox.Text = string.IsNullOrWhiteSpace(AppSettings.WebDavUrl) ? DefaultWebDavUrl : AppSettings.WebDavUrl;
        WebDavUserBox.Text = AppSettings.WebDavUser;
        WebDavPasswordBox.Password = AppSettings.WebDavPassword;
        HfTokenBox.Text = AppSettings.HfToken;

        // 本地 AI：网页翻译服务配置
        LlmBaseUrlBox.Text = AppSettings.LlmBaseUrl;
        LlmModelBox.Text = AppSettings.LlmModel;
        LlmTranslateToggle.IsChecked = AppSettings.LlmTranslateEnabled;

        // 字体与页面
        PageWidthBox.ItemsSource = new[]
        {
            new KeyValuePair<int, string>(0, "不限制"),
            new KeyValuePair<int, string>(700, "700px"),
            new KeyValuePair<int, string>(800, "800px"),
            new KeyValuePair<int, string>(900, "900px"),
            new KeyValuePair<int, string>(1000, "1000px"),
            new KeyValuePair<int, string>(1200, "1200px"),
        };
        PageWidthBox.DisplayMemberPath = "Value";
        PageWidthBox.SelectedValuePath = "Key";
        PageWidthBox.SelectedValue = AppSettings.MaxPageWidth;

        FontSizeBox.ItemsSource = new[]
        {
            new KeyValuePair<int, string>(0, "不覆盖"),
            new KeyValuePair<int, string>(12, "12px"),
            new KeyValuePair<int, string>(13, "13px"),
            new KeyValuePair<int, string>(14, "14px"),
            new KeyValuePair<int, string>(15, "15px"),
            new KeyValuePair<int, string>(16, "16px"),
            new KeyValuePair<int, string>(18, "18px"),
            new KeyValuePair<int, string>(20, "20px"),
            new KeyValuePair<int, string>(22, "22px"),
            new KeyValuePair<int, string>(24, "24px"),
        };
        FontSizeBox.DisplayMemberPath = "Value";
        FontSizeBox.SelectedValuePath = "Key";
        FontSizeBox.SelectedValue = AppSettings.PageFontSize;

        MinFontSizeBox.ItemsSource = new[]
        {
            new KeyValuePair<int, string>(0, "不限制"),
            new KeyValuePair<int, string>(10, "10px"),
            new KeyValuePair<int, string>(12, "12px"),
            new KeyValuePair<int, string>(14, "14px"),
            new KeyValuePair<int, string>(16, "16px"),
            new KeyValuePair<int, string>(18, "18px"),
        };
        MinFontSizeBox.DisplayMemberPath = "Value";
        MinFontSizeBox.SelectedValuePath = "Key";
        MinFontSizeBox.SelectedValue = AppSettings.MinPageFontSize;

        var fonts = new[] { "默认", "微软雅黑", "宋体", "楷体", "仿宋", "Consolas" };
        FontFamilyBox.ItemsSource = fonts;
        FontFamilyBox.SelectedIndex = Math.Max(0,
            Array.IndexOf(fonts, AppSettings.PageFontFamily));

        DownloadFolderBox.Text = AppSettings.DownloadFolder;
        DownloadConfirmToggle.IsChecked = AppSettings.DownloadConfirmEnabled;
        UpdateAutoSaveCount();

        // 快捷键（0 = 禁用；F1~F12）
        var keyItems = new List<KeyValuePair<int, string>> { new(0, "禁用") };
        for (var i = 0; i < 12; i++)
            keyItems.Add(new KeyValuePair<int, string>(0x70 + i, "F" + (i + 1)));
        foreach (var box in new[] { CaptureKeyBox, ReaderKeyBox, SplitKeyBox })
        {
            box.ItemsSource = keyItems;
            box.DisplayMemberPath = "Value";
            box.SelectedValuePath = "Key";
        }
        CaptureKeyBox.SelectedValue = AppSettings.CaptureHotkey;
        ReaderKeyBox.SelectedValue = AppSettings.ReaderHotkey;
        SplitKeyBox.SelectedValue = AppSettings.SplitHotkey;

        RefreshPermissionList(); // 站点权限记忆列表

        // 默认浏览器：显示当前注册状态（http 协议是否已指向本程序）
        var exe = Environment.ProcessPath ?? "";
        DefaultBrowserStatus.Text = DefaultBrowser.IsRegistered(exe)
            ? "已注册为浏览器候选。若系统默认浏览器仍是其他浏览器，点下方按钮打开系统设置切换。"
            : "点击「设为默认浏览器」：注册本程序后打开系统设置，把默认浏览器切换为 Nova。";
    }

    /// <summary>设为默认浏览器：注册当前 exe + 打开系统「默认应用」设置页，引导用户完成最后切换。</summary>
    private void DefaultBrowserButton_Click(object sender, RoutedEventArgs e)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        DefaultBrowser.Register(exe); // 免管理员：应用候选 + http/https 协议关联（重复注册无害）
        DefaultBrowserStatus.Text =
            $"已注册：{exe}\n请在弹出的系统设置里，把 http / https 的默认程序切换为 Nova（Win11 必须由用户手动确认）。";
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true });
        }
        catch { /* 打不开系统设置也不影响注册本身 */ }
    }

    /// <summary>刷新"站点权限"列表：host ｜ 权限 ｜ 允许/拒绝，选中项 Tag 存 (host, kind)。</summary>
    private void RefreshPermissionList()
    {
        PermissionList.Items.Clear();
        foreach (var (host, kind, allowed) in SitePermissions.All())
        {
            var item = new ListBoxItem
            {
                Content = $"{host} ｜ {SitePermissions.KindName(kind)} ｜ {(allowed ? "允许" : "拒绝")}",
                Tag = (host, kind),
                Padding = new Thickness(8, 4, 8, 4),
            };
            PermissionList.Items.Add(item);
        }
    }

    /// <summary>删除选中的权限记忆。</summary>
    private void RemovePermissionButton_Click(object sender, RoutedEventArgs e)
    {
        if (PermissionList.SelectedItem is not ListBoxItem { Tag: (string host, string kind) })
        {
            MessageBox.Show("请先选中一条权限记录。", "站点权限", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        SitePermissions.Remove(host, kind);
        RefreshPermissionList();
    }

    /// <summary>清除全部权限记忆。</summary>
    private void ClearPermissionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (PermissionList.Items.Count == 0) return;
        if (MessageBox.Show("确定清除全部站点权限记忆？", "站点权限",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        SitePermissions.Clear();
        RefreshPermissionList();
    }

    /// <summary>选择默认下载目录。</summary>
    private void BrowseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择默认下载目录" };
        if (dlg.ShowDialog(this) == true)
            DownloadFolderBox.Text = dlg.FolderName;
    }

    /// <summary>选择 WSL 里的下载目录（SMB 共享 \\wsl.localhost\&lt;发行版&gt;，WSL2 自动提供）。</summary>
    private void WslBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var initial = DownloadFolderBox.Text.Trim();
        var pick = new WslFolderPickerWindow(AppSettings.IsWslPath(initial) ? initial : null) { Owner = this };
        if (pick.ShowDialog() == true && pick.SelectedPath != null)
            DownloadFolderBox.Text = pick.SelectedPath;
    }

    /// <summary>在当前路径下新建子目录（Windows / WSL 路径均可），并回填输入框。</summary>
    private void NewDirButton_Click(object sender, RoutedEventArgs e)
    {
        var baseDir = DownloadFolderBox.Text.Trim();
        if (baseDir.Length == 0) baseDir = AppSettings.GetDownloadFolder();
        var dlg = new PromptInputWindow("新建子目录", $"在 {baseDir} 下新建：", "models", this);
        if (dlg.ShowDialog() != true) return;
        var name = dlg.Input!;
        if (name.Any(Path.GetInvalidFileNameChars().Contains))
        {
            MessageBox.Show("文件夹名包含非法字符。", "新建子目录",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            var full = Path.Combine(baseDir, name);
            Directory.CreateDirectory(full);
            DownloadFolderBox.Text = full;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法创建文件夹：{ex.Message}", "新建子目录",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>刷新"始终保存"记忆数量显示。</summary>
    private void UpdateAutoSaveCount()
    {
        var exts = AppSettings.DownloadAutoSaveExtensions;
        AutoSaveCountText.Text = exts.Count == 0
            ? "尚未记忆任何文件类型"
            : "已记忆：" + string.Join("、", exts);
    }

    /// <summary>清除"始终保存此类文件"记忆，恢复全部下载前询问。</summary>
    private void ResetAutoSaveButton_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.DownloadAutoSaveExtensions.Clear();
        AppSettings.Save();
        UpdateAutoSaveCount();
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        // 快捷键冲突校验
        var hk = new[] { CaptureKeyBox.SelectedValue is int c ? c : 0,
                         ReaderKeyBox.SelectedValue is int r ? r : 0,
                         SplitKeyBox.SelectedValue is int s ? s : 0 }
                 .Where(v => v != 0).ToArray();
        if (hk.Distinct().Count() != hk.Length)
        {
            MessageBox.Show("快捷键冲突：请为截图 / 阅读模式 / 分屏分配不同的键（或设为禁用）。",
                "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var home = HomePageBox.Text.Trim();
        if (home.Length > 0) AppSettings.HomePage = home;
        if (EngineBox.SelectedItem is SearchEngine se) AppSettings.SearchEngineId = se.Id;
        AppSettings.AdBlockEnabled = AdBlockToggle.IsChecked == true;
        AppSettings.PasswordAutosaveEnabled = PasswordAutosaveToggle.IsChecked == true;
        AppSettings.BackgroundThrottleEnabled = ThrottleToggle.IsChecked == true;
        AppSettings.ShowStatusBar = StatusBarToggle.IsChecked == true;
        AppSettings.MaxPageWidth = PageWidthBox.SelectedValue is int mw ? mw : 0;
        AppSettings.PageFontSize = FontSizeBox.SelectedValue is int fs ? fs : 0;
        AppSettings.MinPageFontSize = MinFontSizeBox.SelectedValue is int mf ? mf : 0;
        AppSettings.PageFontFamily = FontFamilyBox.SelectedItem as string is { Length: > 0 } f and not "默认"
            ? f : "";
        AppSettings.DownloadFolder = DownloadFolderBox.Text.Trim();
        AppSettings.DownloadConfirmEnabled = DownloadConfirmToggle.IsChecked == true;
        AppSettings.CaptureHotkey = CaptureKeyBox.SelectedValue is int ck ? ck : 0;
        AppSettings.ReaderHotkey = ReaderKeyBox.SelectedValue is int rk ? rk : 0;
        AppSettings.SplitHotkey = SplitKeyBox.SelectedValue is int sk ? sk : 0;
        AppSettings.WebDavUrl = WebDavUrlBox.Text.Trim();
        AppSettings.WebDavUser = WebDavUserBox.Text.Trim();
        AppSettings.WebDavPassword = WebDavPasswordBox.Password;
        AppSettings.HfToken = HfTokenBox.Text.Trim();
        AppSettings.LlmBaseUrl = LlmBaseUrlBox.Text.Trim();
        AppSettings.LlmModel = LlmModelBox.Text.Trim();
        AppSettings.LlmTranslateEnabled = LlmTranslateToggle.IsChecked == true;
        AppSettings.Save();
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    /// <summary>自绘标题栏关闭按钮。</summary>
    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => Close();

    /// <summary>一键清理：确认后清除全部浏览数据（与 Ctrl+Shift+Delete 行为一致）。</summary>
    private void ClearDataButton_Click(object sender, RoutedEventArgs e)
        => _ = MainWindow.RequestClearBrowsingDataAsync();

    /// <summary>导入其他浏览器（傲游/Chrome）的登录 Cookie 到 Nova：默认目标域取当前页面。</summary>
    private void ImportCookiesButton_Click(object sender, RoutedEventArgs e)
        => CookieImportWindow.Show(this, CookieImporter.DeriveDomain(MainWindow.ActiveCurrentPage.Url));

    /// <summary>打开历史记录窗口：先关掉模态设置窗口，避免两窗互相遮挡。</summary>
    private void OpenHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        var main = Owner as MainWindow;
        Close();
        main?.OpenHistoryWindow();
    }

    /// <summary>打开密码管理器：先关设置，由主窗口打开/激活单实例。</summary>
    private void PasswordManagerButton_Click(object sender, RoutedEventArgs e)
    {
        var main = Owner as MainWindow;
        Close();
        main?.OpenPasswordManager();
    }

    /// <summary>导入浏览器书签为 NTP 卡片（对话框内选来源 / 手动选文件）。</summary>
    private void ImportBookmarksButton_Click(object sender, RoutedEventArgs e)
        => ImportBookmarksDialog.Show(this);

    /// <summary>导出备份（设置 + NTP 卡片，AES 加密）。</summary>
    private async void ExportBackupButton_Click(object sender, RoutedEventArgs e)
    {
        var password = BackupPasswordBox.Password;
        if (string.IsNullOrEmpty(password))
        {
            MessageBox.Show("请先填写备份密码（用于加密，导入时需输入同一密码）。",
                "导出备份", MessageBoxButton.OK, MessageBoxImage.Information);
            BackupPasswordBox.Focus();
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出备份",
            Filter = "Nova 备份|*.nova",
            FileName = $"nova-backup-{DateTime.Now:yyyyMMdd}.nova",
        };
        if (dlg.ShowDialog(this) != true) return;
        await DataBackup.ExportAsync(dlg.FileName, password);
        MessageBox.Show("备份已导出：\n" + dlg.FileName, "导出备份",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>导入备份：覆盖当前设置与 NTP 卡片。</summary>
    private async void ImportBackupButton_Click(object sender, RoutedEventArgs e)
    {
        var password = BackupPasswordBox.Password;
        if (string.IsNullOrEmpty(password))
        {
            MessageBox.Show("请输入导入备份时使用的密码。", "导入备份",
                MessageBoxButton.OK, MessageBoxImage.Information);
            BackupPasswordBox.Focus();
            return;
        }
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入备份",
            Filter = "Nova 备份|*.nova|所有文件|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        if (MessageBox.Show("导入会覆盖当前设置与新标签页卡片，确定继续？", "导入备份",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        var (ok, err) = await DataBackup.ImportAsync(dlg.FileName, password);
        MessageBox.Show(ok ? "导入成功，设置已生效。" : "导入失败：" + err, "导入备份",
            MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        if (ok) { DialogResult = true; Close(); } // 关闭窗口，防止旧表单值再保存覆盖导入结果
    }

    /// <summary>保存 WebDAV 配置并校验填写完整性。</summary>
    private bool SaveAndValidateWebDav(out string err)
    {
        AppSettings.WebDavUrl = WebDavUrlBox.Text.Trim();
        AppSettings.WebDavUser = WebDavUserBox.Text.Trim();
        AppSettings.WebDavPassword = WebDavPasswordBox.Password;
        AppSettings.Save();
        if (string.IsNullOrEmpty(AppSettings.WebDavUrl) || string.IsNullOrEmpty(AppSettings.WebDavUser)
            || string.IsNullOrEmpty(AppSettings.WebDavPassword))
        {
            err = "请完整填写 WebDAV 地址、账号与密码（坚果云密码 = 第三方应用授权码）。";
            return false;
        }
        err = "";
        return true;
    }

    /// <summary>上传备份到 WebDAV：本机数据加密 → 推送到云端（坚果云等）。</summary>
    private async void CloudUploadButton_Click(object sender, RoutedEventArgs e)
    {
        var password = BackupPasswordBox.Password;
        if (string.IsNullOrEmpty(password))
        {
            MessageBox.Show("请先填写上方「备份密码」（云备份用它加密，恢复时需同一密码）。",
                "云同步", MessageBoxButton.OK, MessageBoxImage.Information);
            BackupPasswordBox.Focus();
            return;
        }
        if (!SaveAndValidateWebDav(out var err))
        {
            MessageBox.Show(err, "云同步", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        CloudUploadButton.IsEnabled = false;
        CloudStatusText.Text = "正在上传…";
        try
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"nova-backup-{Guid.NewGuid():N}.nova");
            try
            {
                await DataBackup.ExportAsync(tmp, password);
                var bytes = await File.ReadAllBytesAsync(tmp);
                await WebDavClient.MkcolAsync(AppSettings.WebDavUrl, AppSettings.WebDavUser,
                    AppSettings.WebDavPassword, WebDavClient.CloudFolder);
                await WebDavClient.UploadAsync(AppSettings.WebDavUrl, AppSettings.WebDavUser,
                    AppSettings.WebDavPassword, WebDavClient.CloudFilePath, bytes);
            }
            finally
            {
                try { File.Delete(tmp); } catch { }
            }
            CloudStatusText.Text = $"已上传（{DateTime.Now:HH:mm}），云端文件：" + WebDavClient.CloudFilePath;
        }
        catch (Exception ex)
        {
            CloudStatusText.Text = "上传失败：" + ex.Message;
        }
        finally
        {
            CloudUploadButton.IsEnabled = true;
        }
    }

    /// <summary>从 WebDAV 恢复：拉取云端备份 → 解密 → 覆盖本机设置与 NTP 卡片。</summary>
    private async void CloudRestoreButton_Click(object sender, RoutedEventArgs e)
    {
        var password = BackupPasswordBox.Password;
        if (string.IsNullOrEmpty(password))
        {
            MessageBox.Show("请先填写上方「备份密码」（云端备份用它加密）。",
                "从云端恢复", MessageBoxButton.OK, MessageBoxImage.Information);
            BackupPasswordBox.Focus();
            return;
        }
        if (!SaveAndValidateWebDav(out var err))
        {
            MessageBox.Show(err, "从云端恢复", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show("将从云端拉取备份并覆盖本机设置与新标签页卡片，确定继续？", "从云端恢复",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        CloudRestoreButton.IsEnabled = false;
        CloudStatusText.Text = "正在下载…";
        try
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"nova-restore-{Guid.NewGuid():N}.nova");
            try
            {
                var bytes = await WebDavClient.DownloadAsync(AppSettings.WebDavUrl, AppSettings.WebDavUser,
                    AppSettings.WebDavPassword, WebDavClient.CloudFilePath);
                await File.WriteAllBytesAsync(tmp, bytes);
                var (ok, err2) = await DataBackup.ImportAsync(tmp, password);
                if (!ok)
                {
                    CloudStatusText.Text = "恢复失败：" + err2;
                    return;
                }
            }
            finally
            {
                try { File.Delete(tmp); } catch { }
            }
            MessageBox.Show("已从云端恢复，设置生效。", "从云端恢复",
                MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
            Close(); // 关闭设置窗口，防止旧表单值再保存覆盖导入结果
        }
        catch (Exception ex)
        {
            CloudStatusText.Text = "下载失败：" + ex.Message;
        }
        finally
        {
            CloudRestoreButton.IsEnabled = true;
        }
    }
}
