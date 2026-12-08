using System;
using System.IO;
using System.Linq;

namespace Nova.Browser;

/// <summary>
/// Office 文件（PPT / Word / PDF）里的图片统一处理：认格式、WMF/EMF 栅格化、
/// 过大时缩图重压、转 data URI。三处导入共用，避免各写一套。
/// </summary>
internal static class OfficeMedia
{
    /// <summary>单张内嵌图超过这个体积就缩小重压，避免整份课件过大。</summary>
    private const int EmbedLimit = 1_200_000;

    /// <summary>把原始图片字节规范化成浏览器能显示的格式，必要时缩小重压。</summary>
    public static (string Mime, byte[] Data)? Prepare(byte[] raw)
    {
        (string Mime, byte[] Data)? image = null;
        var normalized = DocxReader.DocxImage.TryFrom(raw);
        if (normalized is not null) image = (normalized.Mime, normalized.Data);
        else if (FallbackMime(raw) is { } mime) image = (mime, raw);
        if (image is null) return null;

        var (m, data) = image.Value;
        if (data.Length <= EmbedLimit) return (m, data);
        try
        {
            using var ms = new MemoryStream(data);
            using var src = System.Drawing.Image.FromStream(ms);
            var scale = Math.Min(1.0, 1800.0 / Math.Max(src.Width, src.Height));
            var w = Math.Max(1, (int)(src.Width * scale));
            var h = Math.Max(1, (int)(src.Height * scale));
            var alpha = (src.PixelFormat & System.Drawing.Imaging.PixelFormat.Alpha) != 0;
            using var bmp = new System.Drawing.Bitmap(w, h);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                if (!alpha) g.Clear(System.Drawing.Color.White);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(src, 0, 0, w, h);
            }
            using var outMs = new MemoryStream();
            if (alpha)
            {
                bmp.Save(outMs, System.Drawing.Imaging.ImageFormat.Png);
            }
            else
            {
                var codec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
                    .First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                using var pars = new System.Drawing.Imaging.EncoderParameters(1);
                pars.Param[0] = new System.Drawing.Imaging.EncoderParameter(
                    System.Drawing.Imaging.Encoder.Quality, 85L);
                bmp.Save(outMs, codec, pars);
            }
            var shrunk = outMs.ToArray();
            return shrunk.Length < data.Length ? (alpha ? "image/png" : "image/jpeg", shrunk) : (m, data);
        }
        catch { return (m, data); }
    }

    public static string DataUri((string Mime, byte[] Data) image)
        => $"data:{image.Mime};base64,{System.Convert.ToBase64String(image.Data)}";

    /// <summary>把任意图片（如 PDF 页面的 PNG）压成指定长边的 JPEG。</summary>
    public static byte[] ToJpeg(byte[] imageData, int maxEdge, long quality = 85)
    {
        try
        {
            using var ms = new MemoryStream(imageData);
            using var src = System.Drawing.Image.FromStream(ms);
            var scale = Math.Min(1.0, maxEdge / (double)Math.Max(src.Width, src.Height));
            var w = Math.Max(1, (int)Math.Round(src.Width * scale));
            var h = Math.Max(1, (int)Math.Round(src.Height * scale));
            using var bmp = new System.Drawing.Bitmap(w, h);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.Clear(System.Drawing.Color.White);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(src, 0, 0, w, h);
            }
            using var outMs = new MemoryStream();
            var codec = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
                .First(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
            using var pars = new System.Drawing.Imaging.EncoderParameters(1);
            pars.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            bmp.Save(outMs, codec, pars);
            return outMs.ToArray();
        }
        catch { return imageData; }
    }

    public static string? FallbackMime(byte[] raw)
    {
        if (raw.Length < 4) return null;
        if (raw[0] == 0x42 && raw[1] == 0x4D) return "image/bmp";
        if (raw.Length > 12 && raw[0] == 'R' && raw[1] == 'I' && raw[2] == 'F' && raw[3] == 'F'
            && raw[8] == 'W' && raw[9] == 'E' && raw[10] == 'B' && raw[11] == 'P') return "image/webp";
        return null;
    }
}
