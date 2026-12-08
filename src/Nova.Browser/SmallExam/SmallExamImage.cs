using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nova.Browser;

/// <summary>
/// 小考线图片加载：按 EXIF Orientation 旋转后再显示。
/// <para>
/// 背景：OpenCV 的 <c>ImRead</c> 默认会应用 EXIF 方向，而 WPF 的 <see cref="BitmapImage"/> 不会。
/// 手机竖拍的照片像素可能是横向 + EXIF「旋转 90°」，于是出现「电脑端原图横着、切图却是正的」。
/// 这里统一按 EXIF 旋转，保证预览方向与 OpenCV 处理方向一致。
/// </para>
/// </summary>
internal static class SmallExamImage
{
    /// <summary>按需解码（可限制宽度）并按 EXIF 方向旋转；失败返回 null。</summary>
    public static BitmapSource? LoadOriented(string path, int decodeWidth = 0)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            // 同名覆盖（重切/重拍）时必须绕过 WPF 的 URI 缓存
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            bmp.EndInit();
            bmp.Freeze();

            var orientation = ReadOrientation(bmp);
            // 只处理最常见的旋转（3/6/8）；镜像类（2/4/5/7）极少见，保持原样避免二次出错。
            var angle = orientation switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 };
            if (angle == 0) return bmp;

            var rotated = new TransformedBitmap(bmp, new RotateTransform(angle));
            rotated.Freeze();
            return rotated;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取 EXIF Orientation（1~8）；没有元数据或读取失败时返回 1。</summary>
    private static int ReadOrientation(BitmapImage frame)
    {
        try
        {
            if (frame.Metadata is not BitmapMetadata meta) return 1;
            var v = meta.GetQuery("/app1/ifd/{ushort=274}");
            return v switch
            {
                ushort u => u,
                short s => s,
                int i => i,
                uint ui => (int)ui,
                _ => 1,
            };
        }
        catch
        {
            return 1;
        }
    }
}
