using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Nova.Browser;

/// <summary>
/// 教材 PDF 页图裁切（textbook.figure）：用系统自带 Windows.Data.Pdf 把指定页渲染成位图，
/// 再按 0–1000 归一化 bbox 裁成 PNG，落到本机 DataRoot/agent/textbook-figures（不写教材目录）。
/// </summary>
public static class TextbookFigure
{
    public sealed class Result
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public string Path { get; init; } = "";
        public int Page { get; init; }
        public int RenderWidth { get; init; }
        public int RenderHeight { get; init; }
        public int CropWidth { get; init; }
        public int CropHeight { get; init; }
        public string PdfPath { get; init; } = "";
    }

    /// <summary>定位教材 PDF：优先 pdfPath；其次按 bookId（书名 / 文件夹名）匹配；最后按年级/学科/教材/章节自动找。</summary>
    public static string ResolvePdf(string bookId, string pdfPath, string grade, string subject, string textbook, string chapter)
    {
        if (!string.IsNullOrWhiteSpace(pdfPath) && File.Exists(pdfPath)) return Path.GetFullPath(pdfPath!);
        var root = AppSettings.GetTextbookFolder();
        if (!string.IsNullOrWhiteSpace(bookId) && Directory.Exists(root))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var name = Path.GetFileName(dir);
                    if (!name.Contains(bookId!, StringComparison.OrdinalIgnoreCase) &&
                        !bookId!.Contains(name, StringComparison.OrdinalIgnoreCase)) continue;
                    var p = Path.Combine(dir, "source.pdf");
                    if (File.Exists(p)) return p;
                    var any = Directory.EnumerateFiles(dir, "*.pdf", SearchOption.TopDirectoryOnly).FirstOrDefault();
                    if (any is not null) return any;
                }
            }
            catch { /* 按书名匹配失败再走默认解析 */ }
        }
        try { return TextbookIngest.ResolvePdfPath(grade, subject, textbook, chapter, pdfPath); }
        catch { return ""; }
    }

    /// <summary>把 PDF 的第 <paramref name="page"/> 页（从 1 开始）渲染成 PNG；有 bbox 时按 0–1000 归一化矩形裁切。</summary>
    public static async Task<Result> RenderAsync(string pdfPath, int page, double[]? bbox, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
                return new Result { Error = "找不到教材 PDF" };
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(pdfPath));
            var doc = await PdfDocument.LoadFromFileAsync(file);
            if (doc.PageCount == 0) return new Result { Error = "这份 PDF 里没有页面" };
            var total = (int)doc.PageCount;
            if (page < 1 || page > total)
                return new Result { Error = $"page 超出范围：共 {total} 页（1–{total}）" };

            using var pdfPage = doc.GetPage((uint)(page - 1));
            // 目标渲染宽度：正常教材页约 1800px（清晰、内存可控）；长页适当收窄
            var size = pdfPage.Size;
            var aspect = size.Height / Math.Max(1, size.Width);
            var opts = new PdfPageRenderOptions
            {
                DestinationWidth = aspect > 1.6 ? 1300u : 1800u,
            };
            using var stream = new InMemoryRandomAccessStream();
            await pdfPage.RenderToStreamAsync(stream, opts);
            var png = await ReadAllAsync(stream);
            if (png.Length == 0) return new Result { Error = "PDF 页渲染结果为空" };

            var frame = DecodePng(png);
            if (frame is null) return new Result { Error = "PDF 页渲染结果解码失败" };
            int w = frame.PixelWidth, h = frame.PixelHeight;
            int x0 = 0, y0 = 0, x1 = w, y1 = h;
            if (bbox is { Length: >= 4 })
            {
                var bx0 = Math.Clamp(Math.Min(bbox[0], bbox[2]), 0, 1000);
                var by0 = Math.Clamp(Math.Min(bbox[1], bbox[3]), 0, 1000);
                var bx1 = Math.Clamp(Math.Max(bbox[0], bbox[2]), 0, 1000);
                var by1 = Math.Clamp(Math.Max(bbox[1], bbox[3]), 0, 1000);
                x0 = Math.Clamp((int)Math.Floor(bx0 / 1000.0 * w), 0, w - 1);
                y0 = Math.Clamp((int)Math.Floor(by0 / 1000.0 * h), 0, h - 1);
                x1 = Math.Clamp((int)Math.Ceiling(bx1 / 1000.0 * w), x0 + 1, w);
                y1 = Math.Clamp((int)Math.Ceiling(by1 / 1000.0 * h), y0 + 1, h);
                if (x1 - x0 < 8 || y1 - y0 < 8)
                    return new Result { Error = "bbox 太小（裁出来不足 8px），请检查 0–1000 归一化坐标" };
            }

            BitmapSource output = (x0 == 0 && y0 == 0 && x1 == w && y1 == h)
                ? frame
                : new CroppedBitmap(frame, new Int32Rect(x0, y0, x1 - x0, y1 - y0));
            var outBytes = EncodePng(output);

            var bookKey = Hash(Path.GetDirectoryName(Path.GetFullPath(pdfPath)) ?? pdfPath);
            var dir = Path.Combine(App.DataRoot, "agent", "textbook-figures", bookKey);
            Directory.CreateDirectory(dir);
            var hash = Convert.ToHexString(SHA256.HashData(outBytes))[..8].ToLowerInvariant();
            var outPath = Path.Combine(dir, $"p{page}-{hash}.png");
            await File.WriteAllBytesAsync(outPath, outBytes, ct);
            return new Result
            {
                Ok = true,
                Path = outPath,
                Page = page,
                PdfPath = Path.GetFullPath(pdfPath),
                RenderWidth = w,
                RenderHeight = h,
                CropWidth = output.PixelWidth,
                CropHeight = output.PixelHeight,
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new Result { Error = "教材页渲染失败：" + ex.GetBaseException().Message };
        }
    }

    private static BitmapSource? DecodePng(byte[] png)
    {
        try
        {
            using var ms = new MemoryStream(png);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;
            var f = decoder.Frames[0];
            if (f.CanFreeze) f.Freeze();
            return f;
        }
        catch { return null; }
    }

    private static byte[] EncodePng(BitmapSource src)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static string Hash(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..12].ToLowerInvariant();

    private static async Task<byte[]> ReadAllAsync(IRandomAccessStream stream)
    {
        stream.Seek(0);
        var size = (int)stream.Size;
        if (size <= 0) return [];
        var data = new byte[size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)size);
        reader.ReadBytes(data);
        return data;
    }
}
