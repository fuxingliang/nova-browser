using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace Nova.Browser;

/// <summary>切图核对窗口（P3）：把一份卷的逐题切片铺开给老师肉眼确认切割是否准确。</summary>
public partial class CropPreviewWindow : Window
{
    /// <summary>一个切片的展示项。</summary>
    public sealed class CropView
    {
        public required string Label { get; init; }
        public required string Path { get; init; }
        public required BitmapImage Image { get; init; }
    }

    private readonly List<CropView> _views = [];
    private readonly string _heading;

    /// <param name="items">（标签, 切片绝对路径）列表。</param>
    /// <param name="who">卷归属（学生），用于标题。</param>
    /// <param name="title">窗口用途（切图核对 / 批改图）。</param>
    /// <param name="decodeWidth">缩略图解码宽度；0 = 原图。批改图张数多，限宽可避免一次吃进几百 MB 内存。</param>
    public CropPreviewWindow(IEnumerable<(string Label, string AbsPath)> items, string who, Window owner,
        string title = "切图核对", int decodeWidth = 0)
    {
        InitializeComponent();
        Owner = owner;
        _heading = title + (who.Length > 0 ? " · " + who : "");
        TitleText.Text = _heading;
        foreach (var (label, path) in items)
        {
            var img = LoadImage(path, decodeWidth);
            if (img is not null) _views.Add(new CropView { Label = label, Path = path, Image = img });
        }
        CropList.ItemsSource = _views;
        StatusText.Text = $"共 {_views.Count} 张。点击任意一张可放大查看，放大后按 ← / → 连续翻看（标题会显示是谁、第几页）。";
        StateChanged += (_, _) => UpdateMaxGlyph();
    }

    private static BitmapImage? LoadImage(string path, int decodeWidth)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            // 重拍/重切后磁盘上的切片文件路径不变(同名覆盖),必须绕过 WPF 的按 URI 图片缓存,
            // 否则这里会一直显示上一次的旧图。
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void UpdateMaxGlyph() =>
        MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";

    /// <summary>点任意切图 → 打开查看器，并把整组一起带上：可以 ← / → 连续翻看，标题显示是谁。</summary>
    private void CropImage_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CropView view) return;
        var index = _views.IndexOf(view);
        if (index < 0) index = 0;
        var items = _views.Select(v => (v.Label, v.Path)).ToList();
        new ImageZoomWindow(items, index, this, _heading).ShowDialog();
    }
}
