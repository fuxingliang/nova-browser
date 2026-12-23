using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Nova.Browser.Controls;

namespace Nova.Browser;

/// <summary>
/// 板书「手机拍照」：手机扫码拍照 → 直接贴到黑板当背景。
/// <para>
/// 优先走校园云中转（手机与电脑不同 Wi-Fi 也能传）；未登录校园账号、或云端不可用时
/// 自动退回局域网直连（同一 Wi-Fi 时最快）。
/// </para>
/// <para>
/// 窗口不模态；整课播放里点「拍照」时用 <see cref="EnsureFor"/> 建一个不显示的实例，
/// 二维码由播放页自己画，照片照样贴到板书。
/// </para>
/// </summary>
internal sealed class BoardPhoneWindow : Window
{
    private static readonly Dictionary<BrowserTab, BoardPhoneWindow> Open = new();

    private readonly BrowserTab _tab;
    private readonly Image _qr;
    private readonly TextBlock _status;
    private readonly TextBlock _url;
    private string _token = "";
    private string _lanUrl = "";
    private bool _cloud;
    private bool _started;
    private bool _receiving;
    private int _count;

    /// <summary>手机可打开的拍照页地址（还没准备好时为空）。</summary>
    public string Url { get; private set; } = "";

    /// <summary>给老师的扫码说明（决定二维码下面的提示语）。</summary>
    public string Hint { get; private set; } = "";

    /// <summary>这次会话已收到的照片张数。</summary>
    public int Count => _count;

    /// <summary>收到一张照片并贴到黑板后触发（参数为累计张数）。</summary>
    public event Action<int>? PhotoAdded;

    /// <summary>取（或创建）某块板书的拍照会话，不弹窗。用于整课播放的「拍照」。</summary>
    public static BoardPhoneWindow EnsureFor(BrowserTab tab)
    {
        if (Open.TryGetValue(tab, out var win)) return win;
        var w = new BoardPhoneWindow(tab);
        Open[tab] = w;
        return w;
    }

    /// <summary>给一块板书开拍照窗口；同一块板书已开着就激活它。</summary>
    public static void ShowFor(BrowserTab tab)
    {
        var w = EnsureFor(tab);
        if (!w.IsVisible) w.Show();
        else w.Activate();
        _ = w.StartSessionAsync();
    }

    private BoardPhoneWindow(BrowserTab tab)
    {
        _tab = tab;
        Title = "手机拍照 → 板书";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Owner = Window.GetWindow(tab);
        ShowInTaskbar = false;

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = "手机拍照 → 板书",
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 10),
        });
        _qr = new Image
        {
            Width = 260,
            Height = 260,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        panel.Children.Add(_qr);
        _url = new TextBlock
        {
            Text = "",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x73, 0x80)),
            Margin = new Thickness(0, 8, 0, 8),
        };
        panel.Children.Add(_url);
        panel.Children.Add(new TextBlock
        {
            Text = "手机扫码拍照，拍完自动贴到黑板当背景，可以连续拍多张；不在同一个 Wi-Fi 也能传。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
        });
        _status = new TextBlock
        {
            Text = "正在准备…",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Margin = new Thickness(0, 10, 0, 0),
        };
        panel.Children.Add(_status);

        var close = new Button
        {
            Content = "关闭",
            Width = 84,
            Height = 30,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        close.Click += (_, _) => Close();
        panel.Children.Add(close);
        Content = panel;

        Closed += (_, _) => StopSession();
        Loaded += (_, _) => _ = StartSessionAsync();
    }

    /// <summary>开启接收（只开一次）：局域网直连 + 云端兜底一起准备好，扫码时由云端判断走哪条。</summary>
    public async Task StartSessionAsync()
    {
        if (_started) return;
        _started = true;

        _status.Text = "正在准备…";

        // 1) 局域网直连：同一个 Wi-Fi 时最快，也带裁图；取不到局域网地址就只走云端
        string? lanUrl = null;
        var server = SmallExamServer.Shared;
        if (server.EnsureStarted() && server.LanIp != "127.0.0.1")
        {
            _token = Guid.NewGuid().ToString("N")[..12];
            server.ClassroomToken = _token;
            server.ClassroomPhotoReceived += OnPhoto;
            _receiving = true;
            lanUrl = server.BaseUrl + "/classroom?t=" + _token;
        }

        // 2) 云端兜底：登录校园账号才有；手机不在同一 Wi-Fi 时走它
        var key = CampusAuth.Shared.IsLoggedIn ? await CloudPhoneBridge.EnsureKeyAsync() : "";
        if (key.Length > 0)
        {
            CloudPhoneBridge.Start();
            _lanUrl = lanUrl ?? "";
            CloudPhoneBridge.PhotoLanUrl = _lanUrl;
            _cloud = true;
            CloudPhoneBridge.PhotoReceived += OnCloudPhoto;
            Url = CampusAuth.Shared.ServerBase + "/api/bridge/go?k=" + key + "&ch=board";
            Hint = lanUrl is null
                ? "手机扫码直接进拍照页：不在同一个 Wi-Fi 也能传，拍完自动贴到黑板。"
                : "手机扫码进拍照页：同一个 Wi-Fi 走局域网（最快），不同 Wi-Fi 自动走校园云。";
            ShowQr(Url);
            _status.Text = "等待手机拍照…";
            return;
        }

        if (lanUrl is null)
        {
            Hint = "没有取到局域网地址、也没登录校园账号：请先让电脑连上 Wi-Fi，或登录校园账号后再试。";
            _status.Text = Hint;
            return;
        }

        Url = lanUrl;
        Hint = "手机与这台电脑连同一个 Wi-Fi；扫码拍照，拍完自动贴到黑板。"
             + "（登录校园账号后，不在同一 Wi-Fi 也能传）";
        ShowQr(Url);
        _status.Text = "等待手机拍照…";
    }

    private void ShowQr(string url)
    {
        var png = QrCodeHelper.CreatePng(url, 8);
        if (png is not null)
        {
            _qr.Source = BitmapFrame.Create(
                new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }
        _url.Text = url;
    }

    /// <summary>手机经云端传上来的一张照片（已经是 JPEG）。</summary>
    private void OnCloudPhoto(byte[] bytes, string channel)
    {
        if (channel != "board") return;
        if (bytes.Length == 0) return;
        _ = AddImageAsync("data:image/jpeg;base64," + Convert.ToBase64String(bytes), "云端");
    }

    private void OnPhoto(ClassroomPhoto photo)
    {
        // 事件来自 HTTP 线程，回 UI 线程再贴图
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var data = EncodeJpeg(photo.Path);
            if (data.Length == 0)
            {
                _status.Text = "这张图读不出来：" + Path.GetFileName(photo.Path);
                return;
            }
            _ = AddImageAsync(data, "局域网");
        }));
    }

    private async Task AddImageAsync(string dataUrl, string via)
    {
        try
        {
            // 板书标签可能刚建出来还在加载：等一下再试一次，避免第一张图丢掉
            if (!await _tab.AddBoardImageAsync(dataUrl, uploadToCloud: true, kind: "photo"))
            {
                await Task.Delay(900);
                if (!await _tab.AddBoardImageAsync(dataUrl, uploadToCloud: true, kind: "photo"))
                {
                    _status.Text = "板书页已经关掉了：图片没有贴上去。";
                    return;
                }
            }
            _count++;
            _status.Text = "已收到 " + _count + " 张（" + via + "），已贴到板书；可以接着拍。";
            PhotoAdded?.Invoke(_count);
        }
        catch (Exception ex)
        {
            _status.Text = "贴图失败：" + ex.Message;
        }
    }

    private void StopSession()
    {
        Open.Remove(_tab);
        if (_cloud)
        {
            CloudPhoneBridge.PhotoReceived -= OnCloudPhoto;
            if (CloudPhoneBridge.PhotoLanUrl == _lanUrl) CloudPhoneBridge.PhotoLanUrl = "";
            _cloud = false;
        }
        if (!_receiving) return;
        var server = SmallExamServer.Shared;
        server.ClassroomPhotoReceived -= OnPhoto;
        if (server.ClassroomToken == _token) server.ClassroomToken = "";
        _receiving = false;
    }

    /// <summary>结束这次的收图会话（板书页关闭 / 换会话时调用）：之后手机再传就不再收。
    /// 板书页把二维码收到右下角只是隐藏，不会走到这里。</summary>
    public void End()
    {
        StopSession();
        if (IsVisible) Close();
    }

    /// <summary>手机原图先缩到 1800px 宽再转 JPEG，免得脚本参数太大、本机存储放不下。</summary>
    internal static string EncodeJpeg(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(path);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.EndInit();
            BitmapSource src = bmp;
            if (src.PixelWidth > 1800)
            {
                var scale = 1800.0 / src.PixelWidth;
                src = new TransformedBitmap(src, new ScaleTransform(scale, scale));
            }
            var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
            encoder.Frames.Add(BitmapFrame.Create(src));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray());
        }
        catch { return ""; }
    }
}
