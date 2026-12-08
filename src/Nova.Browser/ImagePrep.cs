using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nova.Browser;

/// <summary>把本地图片压到长边 1600px 的 JPEG，再转 base64，减少识图请求体积。</summary>
internal static class ImagePrep
{
    public static (string Mime, string Base64) Load(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream,
                BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];

            const int maxEdge = 1600;
            var scale = Math.Min(1.0, maxEdge / (double)Math.Max(frame.PixelWidth, frame.PixelHeight));
            BitmapSource source = frame;
            if (scale < 1)
                source = new TransformedBitmap(frame, new ScaleTransform(scale, scale));

            var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var output = new MemoryStream();
            encoder.Save(output);
            return ("image/jpeg", Convert.ToBase64String(output.ToArray()));
        }
        catch
        {
            // 解码失败（少见格式）时原图直发，交给模型判断
            var bytes = File.ReadAllBytes(path);
            var mime = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                _ => "image/jpeg",
            };
            return (mime, Convert.ToBase64String(bytes));
        }
    }
}
