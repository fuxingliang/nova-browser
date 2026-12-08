using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nova.Browser;

/// <summary>
/// 云端题图 / 云端习题的「查看」：教室里一体机上缩略图看不清，点一下放大到接近全屏。
/// 图片点任意处（或 Esc）关闭；题目文字按公式排版，可滚动，点「关闭」或按 Esc 退出。
/// </summary>
internal sealed class BoardCloudPreviewWindow : Window
{
    private static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0xEE, 0xF3, 0xEE));
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x8F, 0x9B, 0xA6));

    private BoardCloudPreviewWindow(string title)
    {
        Title = title;
        Width = FitWidth();
        Height = FitHeight();
        MinWidth = 560;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowState = WindowState.Normal;
        Background = new SolidColorBrush(Color.FromRgb(0x0F, 0x15, 0x19));
        Foreground = Ink;
        Topmost = true;                 // 讲题时临时盖在板书 / 课件上面看一眼
        ShowInTaskbar = true;
        ResizeMode = ResizeMode.CanResize;
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Close(); };
    }

    /// <summary>放大看一张题图（JPEG 字节）。</summary>
    public static void ShowImage(Window? owner, byte[] jpeg, string caption = "")
    {
        var w = new BoardCloudPreviewWindow("查看题图" + (caption.Length > 0 ? " · " + caption : ""));
        if (owner is { IsVisible: true }) w.Owner = owner;

        var img = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(jpeg);
            bmp.EndInit();
            bmp.Freeze();
            img.Source = bmp;
        }
        catch { /* 解不出来就显示空窗 */ }

        var hint = new TextBlock
        {
            Text = "点击图片任意位置或按 Esc 关闭",
            FontSize = 12.5,
            Foreground = Muted,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0),
        };
        var panel = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(hint, Dock.Bottom);
        panel.Children.Add(hint);
        panel.Children.Add(img);
        w.Content = panel;
        img.MouseLeftButtonUp += (_, _) => w.Close();
        w.Show();
    }

    /// <summary>放大看一道题（带 LaTeX 的纯文本，按课件里的公式样式排版）。</summary>
    public static void ShowText(Window? owner, string body, string title = "查看题目")
    {
        var w = new BoardCloudPreviewWindow(title);
        if (owner is { IsVisible: true }) w.Owner = owner;

        var text = new TextBlock
        {
            Text = LatexPlain.ToPlain(body),
            FontSize = 26,
            LineHeight = 46,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Ink,
        };
        var scroll = new ScrollViewer
        {
            Content = text,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(28, 18, 28, 18),
        };
        var close = new Button
        {
            Content = "关闭",
            Height = 40,
            MinWidth = 120,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 4, 0),
        };
        close.Click += (_, _) => w.Close();
        var panel = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(close, Dock.Bottom);
        panel.Children.Add(close);
        panel.Children.Add(scroll);
        w.Content = panel;
        w.Show();
    }

    private static double FitWidth() => Math.Max(720, SystemParameters.WorkArea.Width * 0.88);
    private static double FitHeight() => Math.Max(480, SystemParameters.WorkArea.Height * 0.88);
}
