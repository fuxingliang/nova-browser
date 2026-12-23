using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nova.Browser.Recording;

namespace Nova.Browser;

/// <summary>
/// 设置面板：主页 URL + 默认搜索引擎。
/// 保存即写回 AppSettings 并持久化，浏览器其余部分实时读取。
/// </summary>
public partial class SettingsWindow : Window
{
    /// <summary>数据目录展示（只读信息）。</summary>
    public string DataFolder { get; } = App.UserDataFolder;

    /// <summary>程序版本号（关于页展示）：取自 InformationalVersion，形如「版本 1.0.0 (build 2026-10-14)」。</summary>
    public string Version { get; } = BuildVersionText();

    /// <summary>关于页「更新日志」的一条（只写用户能感知的变化，不写内部实现）。
    /// DateLabel 由 <see cref="BuildChangelog"/> 填充：同一天只在当天第一条上显示日期。</summary>
    public sealed record ChangelogItem(string Title, string Detail, string Date, string DateLabel = "");

    /// <summary>关于页只展示最新 3 条（完整历史在官网 /#updates，渲染上百条会让打开设置明显变慢）。</summary>
    public IReadOnlyList<ChangelogItem> Changelog { get; } = AllChangelog.Take(AboutChangelogCount).ToList();

    /// <summary>更新日志总条数（「查看完整更新说明」按钮上显示）。</summary>
    public int ChangelogTotal { get; } = AllChangelog.Count;

    /// <summary>关于页保留的条数。</summary>
    private const int AboutChangelogCount = 3;

    /// <summary>完整更新日志（从内嵌的 Changelog.json 读取，官网 /#updates 读同一份）。</summary>
    private static readonly IReadOnlyList<ChangelogItem> AllChangelog = BuildChangelog();

    /// <summary>
    /// 读取内嵌的更新日志：发版时只改仓库里的 Changelog.json，客户端与官网同时生效。
    /// dll 瘦身（1.9.178）：程序里嵌的是构建时 gzip 过的 Changelog.json.gz（243KB → 约 70KB），这里解压后再解析。
    /// </summary>
    private static IReadOnlyList<ChangelogItem> BuildChangelog()
    {
        try
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(".Changelog.json.gz", StringComparison.OrdinalIgnoreCase));
            if (name is null) return [];
            using var stream = asm.GetManifestResourceStream(name);
            if (stream is null) return [];
            using var gz = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionMode.Decompress);
            using var doc = System.Text.Json.JsonDocument.Parse(gz);
            if (!doc.RootElement.TryGetProperty("items", out var arr)) return [];
            var list = new List<ChangelogItem>();
            var lastDate = "";
            foreach (var e in arr.EnumerateArray())
            {
                var date = e.TryGetProperty("date", out var d) ? (d.GetString() ?? "") : "";
                list.Add(new ChangelogItem(
                    e.TryGetProperty("title", out var t) ? (t.GetString() ?? "") : "",
                    e.TryGetProperty("detail", out var det) ? (det.GetString() ?? "") : "",
                    date,
                    date == lastDate ? "" : date));   // 同一天只在当天第一条显示日期
                lastDate = date;
            }
            return list;
        }
        catch
        {
            return [];   // 内嵌资源异常时宁可留空，也不能让设置窗口打不开
        }
    }

    private static string BuildVersionText()
    {
        var asm = System.Reflection.Assembly.GetExecutingAssembly();
        var attr = Attribute.GetCustomAttribute(asm, typeof(System.Reflection.AssemblyInformationalVersionAttribute))
                   as System.Reflection.AssemblyInformationalVersionAttribute;
        var info = attr?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');   // 去掉可能的源码链接 +commit 后缀
            if (plus >= 0) info = info[..plus];
            return "版本 " + info.Trim();
        }
        return "版本 " + (asm.GetName().Version?.ToString(3) ?? "0.0.0");
    }

    /// <summary>WebDAV 云同步默认服务器地址（坚果云）。用户只管账号和密码，地址已预填。</summary>
    private const string DefaultWebDavUrl = "https://dav.jianguoyun.com/dav/";

    /// <summary>"保存"成功并落盘后触发：主窗口订阅此事件把变更实时应用到所有标签（无需关窗）。</summary>
    public event Action? SettingsApplied;

    /// <summary>设置页分类（顺序与 XAML 中各 TabItem 一致，用于打开时定位到指定页）。</summary>
    public enum Tab
    {
        General = 0, LocalAI = 1, Appearance = 2, Fonts = 3, Download = 4,
        Privacy = 5, SitePermissions = 6, Performance = 7, Campus = 8, About = 9,
    }

    /// <summary>打开时默认选中的分类（对象初始化后生效，见 Loaded）。</summary>
    public Tab InitialTab { get; set; } = Tab.General;

    /// <summary>本设置窗口操作的校园账号会话（由打开它的主窗口注入；私密窗口传入各自的独立会话）。</summary>
    public CampusAuth Campus { get; set; } = CampusAuth.Shared;

    private bool _campusHooked;

    public SettingsWindow()
    {
        InitializeComponent();
        DataContext = this;
        ChangelogMoreButton.Content = $"查看完整更新说明（共 {ChangelogTotal} 个版本）";
        Loaded += (_, _) =>
        {
            Tabs.SelectedIndex = (int)InitialTab;
            if (!_campusHooked) // Loaded 可能多次触发，避免重复订阅
            {
                _campusHooked = true;
                Campus.Changed += RefreshCampusUi; // 账号变化即时刷新本页（Campus 由主窗口在构造后注入，此刻已确定）
            }
            RefreshCampusUi();
        };
        Closed += (_, _) =>
        {
            Campus.Changed -= RefreshCampusUi;
            try { _micTestPlayer?.Stop(); } catch { /* 窗口关掉就别再出声 */ }
        };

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

        // 校园账号：服务器地址 + 登录状态（账号变化订阅见上方 Loaded）
        CampusServerBox.Text = Campus.ServerBase;
        CloudWebDavCheck.IsChecked = AppSettings.CloudSyncUseWebDav;
        RefreshCampusUi();
        // 铺满 Owner 并把浏览器内容整体压暗，让本窗口成为视觉焦点
        SourceInitialized += (_, _) => ModalOverlay.Attach(this);

        // 本地 AI：网页翻译服务配置（API Key 按服务地址独立存取，换厂商互不串扰）
        LlmBaseUrlBox.Text = AppSettings.LlmBaseUrl;
        LlmManualModelBox.Text = AppSettings.LlmModel; // 生效模型名走手动框；下拉列表待"刷新模型"或选预设后填充
        LlmApiKeyBox.Password = AppSettings.LlmKeyFor(AppSettings.LlmBaseUrl);
        MarkingConcurrencyBox.Text = AppSettings.LlmMarkingConcurrency.ToString();
        MaxOutputTokensBox.Text = AppSettings.LlmMaxOutputTokens > 0 ? AppSettings.LlmMaxOutputTokens.ToString() : "";
        SelectReasoningEffort(AppSettings.LlmReasoningEffort);
        LlmTranslateToggle.IsChecked = AppSettings.LlmTranslateEnabled;

        // 云端预设下拉：首项"自定义" + 各免费云服务；按当前地址自动选中对应预设（初始化期间抑制事件，不触发填充/写状态）
        var presetItems = new List<LlmPresetEntry> { new(LlmClient.LlmCustomLabel, null) };
        foreach (var p in LlmClient.LlmPreset.All)
            presetItems.Add(new LlmPresetEntry(p.Name, p));
        LlmPresetBox.ItemsSource = presetItems;
        _presetFill = true;
        var matched = LlmClient.LlmPreset.Match(AppSettings.LlmBaseUrl);
        LlmPresetBox.SelectedIndex = matched != null ? presetItems.FindIndex(i => i.Preset == matched) : 0;
        _presetFill = false;
        // 事件挂在最后：避免上面回填 AppSettings 值时触发 TextChanged 把选中项复位成"自定义"。
        // 模型框为可编辑下拉，改选/手输模型名不算换服务 → 只挂地址框（预设按地址匹配）。
        LlmBaseUrlBox.TextChanged += LlmField_Edited;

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

        // 页面背景色调：Key=预设 Id（对应 PageBgTints.All），Value=显示名
        var tints = PageBgTints.All
            .Select(t => new KeyValuePair<string, string>(t.Id, t.Name))
            .ToArray();
        PageBgTintBox.ItemsSource = tints;
        PageBgTintBox.DisplayMemberPath = "Value";
        PageBgTintBox.SelectedValuePath = "Key";
        PageBgTintBox.SelectedValue = AppSettings.PageBgTintId;

        // 阅读模式配色：""=跟随浏览器主题，其余对应 reader.html data-theme
        var readerThemes = new[]
        {
            new KeyValuePair<string, string>("", "跟随浏览器主题"),
            new KeyValuePair<string, string>("dark", "深色"),
            new KeyValuePair<string, string>("light", "浅色"),
            new KeyValuePair<string, string>("cyan", "科技青蓝"),
            new KeyValuePair<string, string>("purple", "潮流紫"),
            new KeyValuePair<string, string>("green", "护眼绿"),
            new KeyValuePair<string, string>("sepia", "泛黄纸"),
        };
        ReaderThemeBox.ItemsSource = readerThemes;
        ReaderThemeBox.DisplayMemberPath = "Value";
        ReaderThemeBox.SelectedValuePath = "Key";
        ReaderThemeBox.SelectedValue = AppSettings.ReaderThemeId;

        // 阅读栏宽：0=不限；字号缩放百分比（80%~160%，页内 A+/A− 以 5% 步进，非档位值补一项显示）
        var widths = new[]
        {
            new KeyValuePair<int, string>(35, "窄（35em，适合手机/专注）"),
            new KeyValuePair<int, string>(46, "标准（46em）"),
            new KeyValuePair<int, string>(70, "宽（70em）"),
            new KeyValuePair<int, string>(0, "不限"),
        };
        ReaderWidthBox.ItemsSource = widths;
        ReaderWidthBox.DisplayMemberPath = "Value";
        ReaderWidthBox.SelectedValuePath = "Key";
        ReaderWidthBox.SelectedValue = AppSettings.ReaderColumnWidthEm;

        var scales = new List<int> { 80, 90, 100, 110, 120, 130, 140, 150, 160 };
        if (!scales.Contains(AppSettings.ReaderFontScalePct)) scales.Add(AppSettings.ReaderFontScalePct);
        ReaderFontSizeBox.ItemsSource = scales.Select(p => new KeyValuePair<int, string>(p, p + "%")).ToArray();
        ReaderFontSizeBox.DisplayMemberPath = "Value";
        ReaderFontSizeBox.SelectedValuePath = "Key";
        ReaderFontSizeBox.SelectedValue = AppSettings.ReaderFontScalePct;

        DownloadFolderBox.Text = AppSettings.DownloadFolder;
        DownloadConfirmToggle.IsChecked = AppSettings.DownloadConfirmEnabled;
        UpdateAutoSaveCount();

        // 快捷键（0 = 禁用；F1~F12）
        var keyItems = new List<KeyValuePair<int, string>> { new(0, "禁用") };
        for (var i = 0; i < 12; i++)
            keyItems.Add(new KeyValuePair<int, string>(0x70 + i, "F" + (i + 1)));
        foreach (var box in new[] { CaptureKeyBox, RecordKeyBox, ReaderKeyBox, SplitKeyBox })
        {
            box.ItemsSource = keyItems;
            box.DisplayMemberPath = "Value";
            box.SelectedValuePath = "Key";
        }
        CaptureKeyBox.SelectedValue = AppSettings.CaptureHotkey;
        RecordKeyBox.SelectedValue = AppSettings.RecordingHotkey;
        ReaderKeyBox.SelectedValue = AppSettings.ReaderHotkey;
        SplitKeyBox.SelectedValue = AppSettings.SplitHotkey;

        // 录屏：默认保存目录 + 帧率（当前值不在预设里也补进去，避免下拉显示空白）
        RecordFolderBox.Text = AppSettings.RecordingFolder;
        var fpsItems = new List<int> { 5, 10, 15, 20, 24, 25, 30, 60 };
        if (!fpsItems.Contains(AppSettings.RecordingFps)) fpsItems.Add(AppSettings.RecordingFps);
        fpsItems.Sort();
        RecordFpsBox.ItemsSource = fpsItems.Select(f => new KeyValuePair<int, string>(f, f + " fps")).ToArray();
        RecordFpsBox.DisplayMemberPath = "Value";
        RecordFpsBox.SelectedValuePath = "Key";
        RecordFpsBox.SelectedValue = AppSettings.RecordingFps;
        RecordAudioToggle.IsChecked = AppSettings.RecordingAudioEnabled;
        RecordMicToggle.IsChecked = AppSettings.RecordingMicEnabled;
        RecordMicNoiseToggle.IsChecked = AppSettings.RecordingMicNoiseReduction;
        _ = LoadMicDevicesAsync(); // 枚举麦克风放在后台，避免打开设置卡顿

        RefreshPermissionList(); // 站点权限记忆列表

        // 默认浏览器：显示当前注册状态（http 协议是否已指向本程序）
        var exe = Environment.ProcessPath ?? "";
        DefaultBrowserStatus.Text = DefaultBrowser.IsRegistered(exe)
            ? "已注册为浏览器候选。若系统默认浏览器仍是其他浏览器，点下方按钮打开系统设置切换。"
            : "点击「设为默认浏览器」：注册本程序后打开系统设置，把默认浏览器切换为 Nova。";
    }

    // ==================== 麦克风设备 ====================

    /// <summary>电平条满格宽度（与 XAML 中 MicLevelTrack 宽度一致）。</summary>
    private const double MicLevelMaxWidth = 160;

    /// <summary>最近一次试音的 WAV（含 44 字节头），用于「播放试音」。</summary>
    private byte[]? _micTestWav;
    private byte[] _micTestBytes = [];
    private System.Media.SoundPlayer? _micTestPlayer;

    /// <summary>枚举录音设备填充下拉：首项为「跟随系统默认（默认设备名）」，其余为各录音设备。</summary>
    private async Task LoadMicDevicesAsync()
    {
        IReadOnlyList<AudioInputDevice> devices;
        var defaultName = "";
        try { (devices, defaultName) = await WasapiDevices.ListAsync(); }
        catch { devices = []; }

        var items = new List<KeyValuePair<string, string>>
        {
            new("", string.IsNullOrEmpty(defaultName)
                ? Locale.Get("Str.RecordMicDefault")
                : string.Format(Locale.Get("Str.RecordMicDefaultName"), defaultName)),
        };
        foreach (var d in devices) items.Add(new(d.Id, d.Name));

        var saved = AppSettings.RecordingMicDeviceId;
        RecordMicBox.ItemsSource = items;
        RecordMicBox.DisplayMemberPath = "Value";
        RecordMicBox.SelectedValuePath = "Key";

        if (saved.Length > 0 && devices.All(d => d.Id != saved))
        {
            // 设备被拔掉/禁用：退回系统默认，并明确告知（保存时才真正写回）
            RecordMicBox.SelectedIndex = 0;
            MicStatusText.Text = Locale.Get("Str.RecordMicMissingDevice");
        }
        else
        {
            RecordMicBox.SelectedValue = saved;
            if (RecordMicBox.SelectedIndex < 0) RecordMicBox.SelectedIndex = 0;
            if (devices.Count == 0) MicStatusText.Text = Locale.Get("Str.RecordMicNoDevice");
        }

        // 系统级隐私开关关闭时，任何桌面程序都录不到声音：直接把原因和入口摆出来
        if (MicPermission.DesktopBlocked())
        {
            MicStatusText.Text = Locale.Get("Str.RecordMicBlocked");
            MicPrivacyButton.Visibility = Visibility.Visible;
        }
    }

    /// <summary>打开 Windows 麦克风隐私设置页（桌面应用访问权限在那里）。</summary>
    private void MicPrivacyButton_Click(object sender, RoutedEventArgs e) => MicPermission.OpenSettings();

    private void CloudModelManagerButton_Click(object sender, RoutedEventArgs e)
    {
        new MarkingModelWindow(this).ShowDialog();
    }

    /// <summary>拾音测试：采 4 秒，边采边刷新电平条，结束时报告峰值并可回放试音。</summary>
    private async void TestMicButton_Click(object sender, RoutedEventArgs e)
    {
        var deviceId = RecordMicBox.SelectedValue as string ?? "";
        TestMicButton.IsEnabled = false;
        PlayMicTestButton.IsEnabled = false;
        MicStatusText.Text = Locale.Get("Str.RecordMicTesting");
        SetMicLevel(0);
        try
        {
            // 打开设备会阻塞到 2 秒，放后台线程；电平更新回 UI 线程
            var (peak, error, wav) = await Task.Run(() => RunMicTest(deviceId, 4));
            if (error != null)
            {
                MicStatusText.Text = string.Format(Locale.Get("Str.RecordMicTestFail"), error);
                if (MicPermission.DesktopBlocked()) MicPrivacyButton.Visibility = Visibility.Visible;
                return;
            }
            _micTestWav = wav;
            PlayMicTestButton.IsEnabled = wav is { Length: > 44 };
            MicStatusText.Text = peak < 0.005f
                ? Locale.Get("Str.RecordMicTestSilent")
                : string.Format(Locale.Get("Str.RecordMicTestOk"), (int)Math.Round(peak * 100));
        }
        catch (Exception ex)
        {
            MicStatusText.Text = string.Format(Locale.Get("Str.RecordMicTestFail"), ex.GetBaseException().Message);
        }
        finally
        {
            SetMicLevel(0);
            TestMicButton.IsEnabled = true;
        }
    }

    /// <summary>回放刚才那 4 秒试音（SoundPlayer 只支持 WAV，正好是采集到的 PCM）。</summary>
    private void PlayMicTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_micTestWav is not { Length: > 44 }) return;
        try
        {
            _micTestPlayer ??= new System.Media.SoundPlayer();
            _micTestPlayer.Stream = new MemoryStream(_micTestWav);
            _micTestPlayer.Play();
        }
        catch (Exception ex)
        {
            MicStatusText.Text = string.Format(Locale.Get("Str.RecordMicTestFail"), ex.GetBaseException().Message);
        }
    }

    /// <summary>后台拾音：返回峰值（0–1）、失败原因与试音 WAV（可直接播放）；采集期间同步回调电平给 UI。</summary>
    private (float Peak, string? Error, byte[]? Wav) RunMicTest(string deviceId, int seconds)
    {
        var capture = MicCapture.Open(deviceId, out var error);
        if (capture == null) return (0, error ?? "", null);
        using (capture)
        {
            capture.Start();

            // 试音回放要和录屏效果一致：走同一套降噪
            var reducer = AppSettings.RecordingMicNoiseReduction ? new MicNoiseReducer(capture.SampleRate) : null;
            using var audio = new MemoryStream();
            var peak = 0f;
            var until = Environment.TickCount64 + seconds * 1000L;
            while (Environment.TickCount64 < until)
            {
                var level = 0f;
                while (capture.TryRead(out var packet))
                {
                    var pcm = packet.Pcm;
                    var count = packet.ByteCount;
                    if (reducer != null)
                    {
                        var samples = new short[count / 2];
                        Buffer.BlockCopy(pcm, 0, samples, 0, count);
                        reducer.Process(samples, samples.Length / 2);
                        level = Math.Max(level, PeakOf(samples));
                        if (_micTestBytes.Length < count) _micTestBytes = new byte[count];
                        Buffer.BlockCopy(samples, 0, _micTestBytes, 0, count);
                        pcm = _micTestBytes;
                    }
                    else
                    {
                        level = Math.Max(level, PeakOf(packet));
                    }
                    audio.Write(pcm, 0, count);
                }
                peak = Math.Max(peak, level);
                try { Dispatcher.BeginInvoke(new Action(() => SetMicLevel(level))); } catch { /* 窗口已关闭 */ }
                Thread.Sleep(60);
            }
            return (peak, null, BuildWav(audio.ToArray(), capture.SampleRate));
        }
    }

    /// <summary>PCM16 立体声 → 最小 WAV（44 字节头），供 SoundPlayer 直接播放。</summary>
    private static byte[] BuildWav(byte[] pcm, int sampleRate)
    {
        using var ms = new MemoryStream(44 + pcm.Length);
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            var byteRate = sampleRate * 2 * 2;
            w.Write("RIFF"u8);
            w.Write(36 + pcm.Length);
            w.Write("WAVE"u8);
            w.Write("fmt "u8);
            w.Write(16);              // fmt 块长度
            w.Write((short)1);        // PCM
            w.Write((short)2);        // 立体声
            w.Write(sampleRate);
            w.Write(byteRate);
            w.Write((short)4);        // block align
            w.Write((short)16);       // 位深
            w.Write("data"u8);
            w.Write(pcm.Length);
            w.Write(pcm);
            w.Flush();
        }
        return ms.ToArray();
    }

    /// <summary>取一个 PCM16 立体声包的最大绝对值（0–1）。</summary>
    private static float PeakOf(in WasapiAudioCapture.AudioPacket packet)
    {
        var peak = 0;
        var bytes = packet.Pcm;
        for (var i = 0; i + 1 < packet.ByteCount; i += 2)
        {
            var v = Math.Abs((short)(bytes[i] | (bytes[i + 1] << 8)));
            if (v > peak) peak = v;
        }
        return peak / 32768f;
    }

    /// <summary>取一串 PCM16 样本的最大绝对值（0–1）。</summary>
    private static float PeakOf(short[] samples)
    {
        var peak = 0;
        foreach (var s in samples)
        {
            var v = Math.Abs((int)s);
            if (v > peak) peak = v;
        }
        return peak / 32768f;
    }

    /// <summary>刷新电平条：×3 让正常说话音量更容易看出来，超过满格则夹住。</summary>
    private void SetMicLevel(float level)
        => MicLevelBar.Width = Math.Round(MicLevelMaxWidth * Math.Clamp(level * 3f, 0f, 1f));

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

    /// <summary>选择录屏默认保存目录（留空则每次录完询问）。</summary>
    private void BrowseRecordFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = Locale.Get("Str.RecordFolder") };
        var current = RecordFolderBox.Text.Trim();
        if (current.Length > 0 && Directory.Exists(current)) dlg.InitialDirectory = current;
        if (dlg.ShowDialog(this) == true) RecordFolderBox.Text = dlg.FolderName;
    }

    /// <summary>用 Windows 原生目录选择器浏览 WSL 下载目录（\\wsl.localhost\&lt;发行版&gt;…），可直接浏览/新建/管理。</summary>
    private void WslBrowseButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var start = AppSettings.GetWslBrowseStart(DownloadFolderBox.Text.Trim());
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择 WSL 下载目录" };
            if (Directory.Exists(start)) dlg.InitialDirectory = start;
            if (dlg.ShowDialog(this) == true)
                DownloadFolderBox.Text = dlg.FolderName;
        }
        catch { /* 无法定位 WSL 目录（如未装 WSL / 发行版未运行）时保持原值 */ }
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
        // 阅读模式偏好（配色 / 栏宽 / 字号）；保存后经 SettingsApplied → ApplyReaderPrefs 实时生效
        AppSettings.ReaderThemeId = ReaderThemeBox.SelectedValue is string rtid && Array.IndexOf(AppSettings.ReaderThemeIds, rtid) >= 0
            ? rtid : "";
        if (ReaderWidthBox.SelectedValue is int rw)
            AppSettings.ReaderColumnWidthEm = Math.Clamp(rw, 0, 120);
        if (ReaderFontSizeBox.SelectedValue is int rfs)
            AppSettings.ReaderFontScalePct = Math.Clamp(rfs, 80, 160);
        AppSettings.PageBgTintId = PageBgTintBox.SelectedValue is string tid && PageBgTints.All.Any(t => t.Id == tid)
            ? tid : "none";
        AppSettings.DownloadFolder = DownloadFolderBox.Text.Trim();
        AppSettings.DownloadConfirmEnabled = DownloadConfirmToggle.IsChecked == true;
        AppSettings.CaptureHotkey = CaptureKeyBox.SelectedValue is int ck ? ck : 0;
        AppSettings.RecordingHotkey = RecordKeyBox.SelectedValue is int rck ? rck : 0;
        AppSettings.ReaderHotkey = ReaderKeyBox.SelectedValue is int rk ? rk : 0;
        AppSettings.SplitHotkey = SplitKeyBox.SelectedValue is int sk ? sk : 0;
        AppSettings.RecordingFolder = RecordFolderBox.Text.Trim(); // 空 = 每次录完询问保存位置
        if (RecordFpsBox.SelectedValue is int rfps) AppSettings.RecordingFps = Math.Clamp(rfps, 5, 60);
        AppSettings.RecordingAudioEnabled = RecordAudioToggle.IsChecked == true;
        AppSettings.RecordingMicEnabled = RecordMicToggle.IsChecked == true;
        AppSettings.RecordingMicNoiseReduction = RecordMicNoiseToggle.IsChecked == true;
        // 下拉首项（空串）= 跟随系统默认；具体设备存 WASAPI 端点 ID
        AppSettings.RecordingMicDeviceId = RecordMicBox.SelectedValue as string ?? "";
        AppSettings.WebDavUrl = WebDavUrlBox.Text.Trim();
        AppSettings.WebDavUser = WebDavUserBox.Text.Trim();
        AppSettings.WebDavPassword = WebDavPasswordBox.Password;
        AppSettings.HfToken = HfTokenBox.Text.Trim();
        AppSettings.LlmBaseUrl = LlmBaseUrlBox.Text.Trim();
        AppSettings.LlmModel = LlmManualModelBox.Text.Trim(); // 生效模型名以手动框为准（下拉点选也会回填它）
        // 按服务地址记忆该模型名：之后切换预设再切回时优先恢复此值，不被其它厂商覆盖
        var modelKey = AppSettings.LlmServiceKey(LlmBaseUrlBox.Text);
        if (LlmManualModelBox.Text.Trim().Length > 0)
            AppSettings.LlmModelByBase[modelKey] = LlmManualModelBox.Text.Trim();
        else
            AppSettings.LlmModelByBase.Remove(modelKey);
        AppSettings.SetLlmKey(LlmBaseUrlBox.Text, LlmApiKeyBox.Password); // Key 按服务地址独立保存；空值清除该条目
        AppSettings.LlmTranslateEnabled = LlmTranslateToggle.IsChecked == true;
        // 阅卷逐题并发：夹取到 1–20，并把输入框回填成实际生效值（避免保存了 99 却按 20 跑）
        if (int.TryParse((MarkingConcurrencyBox.Text ?? "").Trim(), out var markingCc))
            AppSettings.LlmMarkingConcurrency = Math.Clamp(markingCc, 1, 20);
        else
            AppSettings.LlmMarkingConcurrency = 4;
        MarkingConcurrencyBox.Text = AppSettings.LlmMarkingConcurrency.ToString();
        var rawMaxOut = (MaxOutputTokensBox.Text ?? "").Trim();
        if (rawMaxOut.Length > 0 && int.TryParse(rawMaxOut, out var maxOut) && maxOut > 0)
        {
            AppSettings.LlmMaxOutputTokens = AppSettings.NormalizeMaxOutputTokens(maxOut);
            AppSettings.LlmMaxOutputTokensConfigured = true;
        }
        else
        {
            AppSettings.LlmMaxOutputTokens = 0;
            AppSettings.LlmMaxOutputTokensConfigured = false;
        }
        MaxOutputTokensBox.Text = AppSettings.LlmMaxOutputTokens > 0 ? AppSettings.LlmMaxOutputTokens.ToString() : "";
        AppSettings.LlmReasoningEffort = AppSettings.NormalizeReasoningEffort(
            (ReasoningEffortBox.SelectedItem as ComboBoxItem)?.Content?.ToString());
        // 校园账号：服务器地址与云同步模式（token 由 CampusAuth 经 SecretStore 单独保存）
        var campusSrv = (CampusServerBox.Text ?? "").Trim();
        AppSettings.CampusServerBase = CampusTls.NormalizeServerBase(
            campusSrv.Length == 0 ? AppSettings.DefaultCampusServerBase : campusSrv);
        AppSettings.CloudSyncUseWebDav = CloudWebDavCheck.IsChecked == true;
        LlmClient.InvalidateResolution(); // 换地址/换模型/换 key 保存后立即生效，无需重启
        AppSettings.Save();
        SettingsApplied?.Invoke();   // 主窗口实时应用（NTP / 广告猎手 / 页面偏好等）
        ShowSavedStatus();          // 不关闭窗口：用户可继续调整其它设置，手动点标题栏 × 关闭
    }

    /// <summary>把设置里的思考强度选到下拉项（"auto" → 自动（推荐）…）。</summary>
    private void SelectReasoningEffort(string value)
    {
        var label = AppSettings.ReasoningEffortLabel(value);
        foreach (var item in ReasoningEffortBox.Items)
            if (item is ComboBoxItem ci && (ci.Content?.ToString() ?? "") == label)
            {
                ReasoningEffortBox.SelectedItem = ci;
                return;
            }
        ReasoningEffortBox.SelectedIndex = 0;
    }

    /// <summary>底部"已保存 HH:mm"提示，2.5 秒后自动消失。</summary>
    private void ShowSavedStatus()
    {
        SaveStatusText.Text = "已保存 " + DateTime.Now.ToString("HH:mm");
        if (_saveStatusTimer == null)
        {
            _saveStatusTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            _saveStatusTimer.Tick += (_, _) => { SaveStatusText.Text = ""; _saveStatusTimer.Stop(); }; // 仅创建时订阅一次
        }
        _saveStatusTimer.Stop();
        _saveStatusTimer.Start();
    }

    /// <summary>"已保存"提示的自动消失定时器。</summary>
    private System.Windows.Threading.DispatcherTimer? _saveStatusTimer;

    /// <summary>窗口会话内的临时模型记忆（key=规范化 base）——切换预设时未保存的输入也能带回去，不丢用户刚敲的内容。</summary>
    private readonly Dictionary<string, string> _llmSessionModels = new();

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close(); // 不保存，直接关闭（非模态窗口无 DialogResult）

    // ==================== 软件更新（关于页） ====================

    /// <summary>最近一次检查到的新版本（点「立即更新」时用）。</summary>
    private UpdateInfo? _pendingUpdate;

    /// <summary>完整更新日志在官网的独立页 /updates/（客户端只内嵌最新 3 条）。</summary>
    private void ChangelogMore_Click(object sender, RoutedEventArgs e)
    {
        var url = AppSettings.DefaultCampusServerBase + "/updates/";
        try
        {
            if (Owner is MainWindow main) main.OpenUrlInNewTab(url);
            else Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "打不开更新说明：" + ex.Message;
        }
    }

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        InstallUpdateButton.Visibility = Visibility.Collapsed;
        _pendingUpdate = null;
        UpdateStatusText.Text = "正在检查更新…";
        try
        {
            var (info, err) = await UpdateService.CheckAsync(Campus, CancellationToken.None);
            if (err.Length > 0)
            {
                UpdateStatusText.Text = err switch
                {
                    "no_release" => "服务器暂无发布版本。",
                    "no_server" => "尚未配置校园服务器地址。",
                    _ => CampusAuth.ErrorText(err),
                };
                return;
            }
            if (info is null)
            {
                UpdateStatusText.Text = $"已是最新版本（{UpdateService.CurrentVersion}）。";
                return;
            }
            _pendingUpdate = info;
            UpdateStatusText.Text = $"发现新版本 {info.Version}"
                + (info.SizeText.Length > 0 ? $"（{info.SizeText}）" : "") + "。";
            InstallUpdateButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "检查失败：" + ex.GetBaseException().Message;
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private void InstallUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null) return;
        // 非模态：下载时可以把 Nova 最小化去干别的；设置窗口在开始下载后会自动关掉
        new UpdateWindow(_pendingUpdate, Campus, _pendingUpdate.Mandatory, this).Show();
    }

    /// <summary>
    /// 验证并修复（Steam 式完整性检查）：把本地文件与**当前版本**发布清单逐一比对，
    /// 缺失/不一致的从服务器 blob 重新下载并覆盖（不删除任何文件）。发现异常时会重启 Nova 完成修复。
    /// </summary>
    private async void VerifyRepairButton_Click(object sender, RoutedEventArgs e)
    {
        VerifyRepairButton.IsEnabled = false;
        UpdateStatusText.Text = "正在校验本地文件…";
        try
        {
            if (!Campus.IsLoggedIn)
            {
                UpdateStatusText.Text = "请先登录校园账号后再校验（需从服务器获取当前版本的发布清单）。";
                return;
            }
            var (plan, err) = await UpdateService.PlanAsync(Campus, UpdateService.CurrentVersion, CancellationToken.None);
            if (plan is null)
            {
                UpdateStatusText.Text = err switch
                {
                    "no_manifest" => "服务器缺少当前版本的发布清单，无法校验（可重装最新版）。",
                    "no_server" => "尚未配置校园服务器地址。",
                    _ => CampusAuth.ErrorText(err),
                };
                return;
            }
            if (plan.IsEmpty)
            {
                UpdateStatusText.Text = $"文件完整，无需修复（版本 {UpdateService.CurrentVersion}）。";
                return;
            }
            UpdateStatusText.Text = $"发现 {plan.ToDownload.Count} 个文件缺失/异常，正在重新下载…（Nova 将重启完成修复）";
            var (ok, e2) = await UpdateService.ApplyAsync(Campus, plan,
                s => Dispatcher.Invoke(() => UpdateStatusText.Text = s),
                _ => { }, CancellationToken.None);
            if (ok) Application.Current.Shutdown();   // 交给落地器覆盖并重启
            else UpdateStatusText.Text = "修复失败：" + e2;
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "校验失败：" + ex.GetBaseException().Message;
        }
        finally
        {
            VerifyRepairButton.IsEnabled = true;
        }
    }

    /// <summary>下拉条目：Name 供 DisplayMemberPath 显示（自定义项取本地化文案），Preset=null 表示"自定义"。</summary>
    private sealed class LlmPresetEntry(string name, LlmClient.LlmPreset? preset = null)
    {
        public string Name { get; } = name;
        public LlmClient.LlmPreset? Preset { get; } = preset;
    }

    /// <summary>程序填充标记：预设下拉 → 写地址/模型框时置 true，避免 TextChanged 把选中项复位成"自定义"。</summary>
    private bool _presetFill;

    /// <summary>选预设 → 填充地址 + 生效模型名，并自动加载该服务地址已保存的 API Key（未配置则清空）；同时刷新模型下拉列表。</summary>
    private void LlmPresetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_presetFill || LlmPresetBox.SelectedItem is not LlmPresetEntry entry) return;
        _presetFill = true; // 阻止下方地址赋值触发的 TextChanged 复位选中项
        try
        {
            // 切换前把当前服务下未保存的手动输入记入会话记忆（按规范化 base），切回时不丢
            var oldKey = AppSettings.LlmServiceKey(LlmBaseUrlBox.Text);
            _llmSessionModels[oldKey] = LlmManualModelBox.Text;

            if (entry.Preset is { } p)
            {
                LlmBaseUrlBox.Text = p.BaseUrl;
                // 该服务"已保存的模型名"优先恢复；其次用预设默认（本地留空=自动探测）
                var newKey = AppSettings.LlmServiceKey(p.BaseUrl);
                string? model = null;
                if (!_llmSessionModels.TryGetValue(newKey, out model))
                    model = AppSettings.LlmModelByBase.GetValueOrDefault(newKey);
                LlmManualModelBox.Text = model ?? (string.IsNullOrEmpty(p.Model) ? "" : p.Model);

                // 每个厂商的 Key 独立保存：换服务时载入该地址的 Key，避免残留上一家密钥
                LlmApiKeyBox.Password = AppSettings.LlmKeyFor(p.BaseUrl);
                LlmTestStatus.Text = string.IsNullOrEmpty(p.Note) ? "" : p.Note;
                _ = RefreshLlmModelsAsync(); // 异步填充模型下拉（失败仅提示，不影响手动填写）
            }
        }
        finally { _presetFill = false; }
    }

    /// <summary>列表点选模型 → 填入下方"生效"字段（保存以下方框为准；列表外名称直接手填即可）。</summary>
    private void LlmModelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LlmModelBox.SelectedItem is string name && name.Length > 0)
            LlmManualModelBox.Text = name;
    }

    /// <summary>手动改了服务地址 → 预设下拉复位为"自定义"，并载入该地址已保存的 API Key（防止厂商间密钥串扰）。</summary>
    private void LlmField_Edited(object sender, TextChangedEventArgs e)
    {
        if (_presetFill) return; // 程序填充引起的变化不算用户编辑
        LlmPresetBox.SelectedIndex = 0;
        LlmApiKeyBox.Password = AppSettings.LlmKeyFor(LlmBaseUrlBox.Text);
    }

    /// <summary>"刷新模型"按钮：按当前填写的地址 + Key 调 /models，把可用模型填进下拉框。</summary>
    private async void LlmRefreshButton_Click(object sender, RoutedEventArgs e)
        => await RefreshLlmModelsAsync();

    /// <summary>拉取服务端模型列表填充 LlmModelBox（供点选；生效值以下方手动框为准）。
    /// 失败/为空仅在状态行提示，不打断用户继续填写。</summary>
    private async Task RefreshLlmModelsAsync()
    {
        var url = LlmBaseUrlBox.Text.Trim();
        if (url.Length == 0)
        {
            LlmTestStatus.Text = Locale.Get("Str.LlmRefreshNeedUrl");
            return;
        }
        LlmRefreshButton.IsEnabled = false;
        LlmTestStatus.Text = Locale.Get("Str.LlmRefreshingModels");
        try
        {
            var models = await LlmClient.ListModelsAsync(url, LlmApiKeyBox.Password.Trim());
            if (models.Count == 0)
            {
                LlmTestStatus.Text = Locale.Get("Str.LlmRefreshEmpty");
                return;
            }
            LlmModelBox.ItemsSource = models; // 点选后自动回填生效框（LlmModelBox_SelectionChanged）
            var current = LlmManualModelBox.Text.Trim();
            if (current.Length > 0 && models.Contains(current))
                LlmModelBox.SelectedItem = current; // 高亮当前生效模型
            else if (current.Length == 0)
            {
                // 留空时默认取第一个，减少手填出错；本地预设留空 = 自动探测翻译模型，不覆盖用户意图
                var isLocalPreset = LlmPresetBox.SelectedItem is LlmPresetEntry pe && string.IsNullOrEmpty(pe.Preset?.Model);
                if (!isLocalPreset) LlmManualModelBox.Text = models[0];
            }
            LlmTestStatus.Text = string.Format(Locale.Get("Str.LlmRefreshOk"), models.Count);
        }
        catch
        {
            LlmTestStatus.Text = Locale.Get("Str.LlmRefreshFail");
        }
        finally { LlmRefreshButton.IsEnabled = true; }
    }

    /// <summary>本地 AI 测试连接：用设置页当前填写的地址/密钥探测 /models，即时反馈（无需先保存，也不影响翻译解析缓存）。</summary>
    private async void LlmTestButton_Click(object sender, RoutedEventArgs e)
    {
        LlmTestButton.IsEnabled = false;
        LlmTestStatus.Text = Locale.Get("Str.LlmTesting");
        try
        {
            var (_, detail) = await LlmClient.ProbeAsync(LlmBaseUrlBox.Text, LlmApiKeyBox.Password);
            LlmTestStatus.Text = detail;
        }
        finally
        {
            LlmTestButton.IsEnabled = true;
        }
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
        if (ok) Close(); // 关闭窗口，防止旧表单值再保存覆盖导入结果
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

    // ==================== 校园账号 ====================

    /// <summary>刷新校园账号区的显示（登录状态 / 单位 / 剩余天数）。</summary>
    private void RefreshCampusUi()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(RefreshCampusUi); return; }
        var who = string.IsNullOrEmpty(Campus.RealName) ? Campus.Phone : $"{Campus.RealName}（{Campus.Phone}）";
        CampusStatusText.Text = Campus.IsLoggedIn
            ? (Campus.IsAdminAccount
                ? $"已登录：{who} · 管理员账号（管理端使用，无需单位授权）"
                : $"已登录：{who} · {Campus.OrgName} · {(Campus.IsActive ? "授权有效" : "授权已过期")}，剩余 {Campus.DaysLeft} 天")
            : "未登录：点「登录 / 激活」用学校发放的手机号与授权码开通。";
        CampusLogoutButton.IsEnabled = Campus.IsLoggedIn;
        CampusRenewButton.IsEnabled = Campus.IsLoggedIn && !Campus.IsAdminAccount;
        CampusChangePwdButton.IsEnabled = Campus.IsLoggedIn;
    }

    private void CampusLoginButton_Click(object sender, RoutedEventArgs e)
    {
        Campus.ServerBase = (CampusServerBox.Text ?? "").Trim();
        if (new LoginWindow(Campus) { Owner = this }.ShowDialog() == true)
            CloudStatusText.Text = "";
        RefreshCampusUi();
    }

    private void CampusRenewButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Campus.IsLoggedIn)
        {
            MessageBox.Show("请先登录校园账号。", "续期", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        new LicenseRenewWindow(Campus) { Owner = this }.ShowDialog();
        RefreshCampusUi();
    }

    private async void CampusLogoutButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Campus.IsLoggedIn) return;
        if (MessageBox.Show("确定退出校园账号？退出后需重新登录才能使用阅卷与云端收藏。", "退出登录",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await Campus.LogoutAsync();
        RefreshCampusUi();
    }

    private void CampusChangePwdButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Campus.IsLoggedIn)
        {
            MessageBox.Show("请先登录校园账号，再修改密码。", "修改密码", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        new PasswordWindow(PasswordMode.Change, Campus) { Owner = this }.ShowDialog();
    }

    private void CampusForgotButton_Click(object sender, RoutedEventArgs e)
    {
        new PasswordWindow(PasswordMode.Reset, Campus) { Owner = this }.ShowDialog();
    }

    private void CloudWebDavCheck_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.CloudSyncUseWebDav = CloudWebDavCheck.IsChecked == true;
        AppSettings.Save();
        CloudStatusText.Text = AppSettings.CloudSyncUseWebDav
            ? "云同步模式：坚果云 WebDAV。"
            : "云同步模式：学校服务器（需登录校园账号）。";
    }

    /// <summary>云端收藏（服务端模式）门禁：登录 + 授权未过期 + 单位已开放 cloud_sync。</summary>
    private async Task<bool> EnsureCloudSyncAsync()
    {
        if (!Campus.IsLoggedIn)
        {
            if (new LoginWindow(Campus) { Owner = this }.ShowDialog() != true)
            {
                CloudStatusText.Text = "未登录，已取消。";
                return false;
            }
        }
        var (ok, err) = await Campus.RefreshAsync();
        if (!ok) { CloudStatusText.Text = "无法连接服务器：" + CampusAuth.ErrorText(err); return false; }
        if (!Campus.IsActive)
        {
            if (new LicenseRenewWindow(Campus) { Owner = this }.ShowDialog() != true)
            {
                CloudStatusText.Text = "授权已过期，已取消。";
                return false;
            }
        }
        if (!Campus.HasFeature("cloud_sync"))
        {
            CloudStatusText.Text = $"云端收藏未对「{Campus.OrgName}」开放，请联系学校管理员。";
            return false;
        }
        return true;
    }

    /// <summary>上传备份：默认走学校服务器（需登录）；勾选 WebDAV 时走坚果云。
    /// 本机数据先加密成 nova-backup.nova，再整包上传。</summary>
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

        // 服务端模式（默认）：需登录 + 授权 + cloud_sync 功能
        if (!AppSettings.CloudSyncUseWebDav)
        {
            if (!await EnsureCloudSyncAsync()) return;
            CloudUploadButton.IsEnabled = false;
            CloudStatusText.Text = "正在上传到学校服务器…";
            try
            {
                var tmpS = Path.Combine(App.TempDir, $"nova-backup-{Guid.NewGuid():N}.nova");
                try
                {
                    await DataBackup.ExportAsync(tmpS, password);
                    var b64 = Convert.ToBase64String(await File.ReadAllBytesAsync(tmpS));
                    var (ok, err) = await Campus.CloudPutAsync(b64);
                    CloudStatusText.Text = ok
                        ? $"已上传到学校服务器（{DateTime.Now:HH:mm}）。"
                        : "上传失败：" + CampusAuth.ErrorText(err);
                }
                finally
                {
                    try { File.Delete(tmpS); } catch { }
                }
            }
            catch (Exception ex)
            {
                CloudStatusText.Text = "上传失败：" + ex.Message;
            }
            finally
            {
                CloudUploadButton.IsEnabled = true;
            }
            return;
        }

        // WebDAV 模式（可选）
        if (!SaveAndValidateWebDav(out var err2))
        {
            MessageBox.Show(err2, "云同步", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        CloudUploadButton.IsEnabled = false;
        CloudStatusText.Text = "正在上传…";
        try
        {
            var tmp = Path.Combine(App.TempDir, $"nova-backup-{Guid.NewGuid():N}.nova");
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

    /// <summary>从云端恢复：默认走学校服务器（需登录）；勾选 WebDAV 时走坚果云。</summary>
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

        // 服务端模式（默认）
        if (!AppSettings.CloudSyncUseWebDav)
        {
            if (!await EnsureCloudSyncAsync()) return;
            if (MessageBox.Show("将从学校服务器拉取备份并覆盖本机设置与新标签页卡片，确定继续？", "从云端恢复",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            CloudRestoreButton.IsEnabled = false;
            CloudStatusText.Text = "正在下载…";
            try
            {
                var (okGet, errGet, b64) = await Campus.CloudGetAsync();
                if (!okGet) { CloudStatusText.Text = "下载失败：" + CampusAuth.ErrorText(errGet); return; }
                if (string.IsNullOrEmpty(b64)) { CloudStatusText.Text = "云端暂无备份，请先上传。"; return; }
                var tmpS = Path.Combine(App.TempDir, $"nova-restore-{Guid.NewGuid():N}.nova");
                try
                {
                    await File.WriteAllBytesAsync(tmpS, Convert.FromBase64String(b64));
                    var (okImp, errImp) = await DataBackup.ImportAsync(tmpS, password);
                    if (!okImp) { CloudStatusText.Text = "恢复失败：" + errImp; return; }
                }
                finally
                {
                    try { File.Delete(tmpS); } catch { }
                }
                MessageBox.Show("已从学校服务器恢复，设置生效。", "从云端恢复",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                Close();
            }
            catch (Exception ex)
            {
                CloudStatusText.Text = "下载失败：" + ex.Message;
            }
            finally
            {
                CloudRestoreButton.IsEnabled = true;
            }
            return;
        }

        // WebDAV 模式（可选）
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
            var tmp = Path.Combine(App.TempDir, $"nova-restore-{Guid.NewGuid():N}.nova");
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
            Close(); // 关闭设置窗口，防止旧表单值再保存覆盖导入结果（非模态无 DialogResult）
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
