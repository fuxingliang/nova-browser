using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Nova.Browser;

/// <summary>
/// 把 .pdf 转成可打印的 HTML：每一页渲染成图片（内嵌 data URI），按 A4 版心排版。
/// 用系统自带的 Windows.Data.Pdf，不引第三方 PDF 库；文字不可选中（保持原版式的代价）。
/// </summary>
internal static class PdfToHtml
{
    /// <summary>PDF 页图在 A4 打印宽度下的目标像素宽（约 150 DPI）。</summary>
    private const uint RenderWidth = 1240;

    public const string Css = """
        .doc .pdf-page{display:block;width:100%;height:auto;margin:0 0 14px;border:1px solid var(--line);background:#fff}
        @media print{ .doc .pdf-page{page-break-after:always;border:0;margin:0} }
        """;

    public sealed class Result
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = "";
        public string Title { get; init; } = "";
        public string BodyHtml { get; init; } = "";
        public int Pages { get; init; }
        public List<string> Warnings { get; init; } = [];
    }

    public static async Task<Result> ConvertAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
            var doc = await PdfDocument.LoadFromFileAsync(file);
            if (doc.PageCount == 0) return Fail("这份 PDF 里没有页面");
            if (doc.PageCount > 200) return Fail($"PDF 页数太多（{doc.PageCount} 页），请拆分后再导入");

            var sb = new StringBuilder("<div class=\"doc\">");
            for (uint i = 0; i < doc.PageCount; i++)
            {
                using var page = doc.GetPage(i);
                using var stream = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(stream,
                    new PdfPageRenderOptions { DestinationWidth = RenderWidth });
                var png = await ReadAllAsync(stream);
                if (png.Length == 0) continue;
                var jpeg = OfficeMedia.ToJpeg(png, 1400);
                sb.Append($"<img class=\"pdf-page\" alt=\"第 {i + 1} 页\" src=\"data:image/jpeg;base64,")
                  .Append(System.Convert.ToBase64String(jpeg))
                  .Append("\">");
            }
            sb.Append("</div>");

            var warnings = new List<string>
            {
                "PDF 按整页图片导入：文字不能选中 / 搜索；需要可编辑内容请用原始 Word 文档",
            };
            var sizeMb = Encoding.UTF8.GetByteCount(sb.ToString()) / 1024.0 / 1024.0;
            if (sizeMb > 15)
                warnings.Add($"这份 PDF 转出来约 {sizeMb:0.#} MB，超过云同步单文件 16 MB 上限：" +
                             "本地能看，但不会同步到手机 / 共享库");

            return new Result
            {
                Ok = true,
                Title = Path.GetFileNameWithoutExtension(path),
                BodyHtml = sb.ToString(),
                Pages = (int)doc.PageCount,
                Warnings = warnings,
            };
        }
        catch (Exception ex)
        {
            return Fail("PDF 转换失败：" + ex.GetBaseException().Message);
        }
    }

    private static Result Fail(string error) => new() { Ok = false, Error = error };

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
