using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;

namespace Nova.Browser;

/// <summary>小考线：把连接信息生成二维码位图（供小考窗口显示、手机 APK 扫码）。</summary>
public static class QrCodeHelper
{
    /// <summary>按载荷文本生成 PNG 二维码位图；失败返回 null（界面显示占位提示即可）。</summary>
    public static BitmapImage? Create(string payload, int pixelsPerModule = 8)
    {
        var png = CreatePng(payload, pixelsPerModule);
        if (png is null) return null;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = new MemoryStream(png);
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch { return null; }
    }

    /// <summary>
    /// 按目标像素生成二维码：模块取整数像素、位图按原尺寸显示（不缩放），
    /// 屏幕上的方块边缘锐利，手机对着显示器扫更容易识别（登录码专用）。
    /// </summary>
    public static BitmapImage? CreateFitted(string payload, int maxPx,
        QRCodeGenerator.ECCLevel ecc = QRCodeGenerator.ECCLevel.Q)
    {
        try
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(payload, ecc);
            // QRCoder 的 ModuleMatrix 已含四周 4 模块静区，直接按它换算整数模块像素
            var modules = data.ModuleMatrix.Count;
            var ppm = Math.Max(2, maxPx / modules);
            var png = new PngByteQRCode(data).GetGraphic(ppm);
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = new MemoryStream(png);
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch { return null; }
    }

    /// <summary>直接生成 PNG 字节（HTTP 端点返回二维码图片用）。</summary>
    public static byte[]? CreatePng(string payload, int pixelsPerModule = 8)
    {
        try
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
            return new PngByteQRCode(data).GetGraphic(pixelsPerModule);
        }
        catch { return null; }
    }
}
