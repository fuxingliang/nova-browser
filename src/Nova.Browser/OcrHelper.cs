using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Nova.Browser;

/// <summary>
/// OCR 识别出的一行文字及其位置。坐标 = 像素，原点 = 识别图片的左上角，
/// 与截图框选区域一一对应（框哪里，坐标就在哪）。
/// </summary>
public sealed record OcrLine(string Text, double X, double Y, double Width, double Height);

/// <summary>
/// 截图文字识别 + 增强报告（给纯文本大模型"看"截图）：
/// 1. 文字识别：Windows 内置 OCR（Windows.Media.Ocr，离线、支持中文），带每行坐标
/// 2. 颜色感知：检测每行文字强调色（红/绿/蓝/黄…）——报错/链接/高亮一目了然
/// 3. 疑似图形标注：孤立单字（图标被 OCR 误识）标 [疑图标]，避免被当正文误读
/// 4. ASCII 布局渲染：文字按坐标排版回二维位置——模型不靠脑算坐标，直接看布局
/// 局限：图形/图标/照片/图表内容仍超出 OCR 能力，只能"文字+布局+颜色"重建近似版式。
/// </summary>
public static class OcrHelper
{
    /// <summary>识别 + 增强，返回报告文本与统计（报告可直接粘贴给纯文本大模型）。</summary>
    public static async Task<(string Report, int LineCount, int CharCount)> BuildReportAsync(BitmapSource image)
    {
        if (image == null) return ("", 0, 0);

        // 统一转 Bgra32（不同来源的像素格式不一致，OCR 与颜色采样都需要固定格式）
        var bgra = image.Format == PixelFormats.Bgra32
            ? image
            : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var sw = bgra.PixelWidth;
        var sh = bgra.PixelHeight;
        if (sw <= 0 || sh <= 0) return ("", 0, 0);
        var stride = sw * 4;
        var pixels = new byte[stride * sh];
        bgra.CopyPixels(pixels, stride, 0);

        var lines = await RecognizeCoreAsync(pixels, sw, sh);
        if (lines.Count == 0) return ("", 0, 0);

        var bg = EstimateBackground(pixels, sw, sh, stride);
        var sb = new StringBuilder();
        sb.AppendLine($"Nova OCR 截图识别报告｜图片 {sw}×{sh}｜识别 {lines.Count} 行");
        sb.AppendLine();
        sb.AppendLine("【明细】色标=[该行文字主色]；[疑图标]=可能是图形（图标）被误认为单字");
        var idx = 1;
        foreach (var l in lines)
        {
            var mark = ClassifyLine(pixels, sw, sh, stride, l, bg);
            if (IsSuspiciousIcon(l)) mark = "[疑图标]" + mark;
            sb.AppendLine($"{idx,2}. {mark}{l.Text}  ({l.X:0},{l.Y:0}) {l.Width:0}×{l.Height:0}");
            idx++;
        }
        sb.AppendLine();
        sb.AppendLine("【布局】文字按坐标排版（近似截图版式）");
        sb.Append(RenderAsciiLayout(lines));

        var chars = lines.Sum(l => l.Text.Length);
        return (sb.ToString(), lines.Count, chars);
    }

    // ==================== OCR 核心 ====================

    private static async Task<IReadOnlyList<OcrLine>> RecognizeCoreAsync(byte[] pixels, int sw, int sh)
    {
        var buffer = pixels.AsBuffer(); // 包装数组（不复制）；CreateCopyFromBuffer 会复制数据
        using var sbmp = SoftwareBitmap.CreateCopyFromBuffer(
            buffer, BitmapPixelFormat.Bgra8, sw, sh);

        var engine = OcrEngine.TryCreateFromLanguage(new Language("zh-CN"))
                     ?? OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine == null) throw new InvalidOperationException("系统未安装可用的 OCR 语言包");
        var result = await engine.RecognizeAsync(sbmp);
        if (result.Lines == null) return [];

        // 行框 = 该行所有词的外接矩形（OcrLine 本身无 BoundingRect，用词的坐标聚合）
        var lines = new List<OcrLine>();
        foreach (var l in result.Lines)
        {
            if (l.Words == null || l.Words.Count == 0) continue;
            var x = l.Words.Min(w => w.BoundingRect.X);
            var y = l.Words.Min(w => w.BoundingRect.Y);
            var right = l.Words.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
            var bottom = l.Words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);
            lines.Add(new OcrLine(l.Text, x, y, right - x, bottom - y));
        }
        return lines;
    }

    // ==================== 颜色感知 ====================

    /// <summary>整图主背景色估计：粗采样 + RGB 量化直方图取最大桶。</summary>
    private static Color EstimateBackground(byte[] px, int w, int h, int stride)
    {
        var buckets = new int[1 << 15]; // 每通道 5bit → 32768 桶
        for (var y = 0; y < h; y += 8)
        {
            var row = y * stride;
            for (var x = 0; x < w; x += 8)
            {
                var o = row + x * 4;
                if (px[o + 3] < 128) continue; // 透明跳过
                var key = (px[o + 2] >> 3) << 10 | (px[o + 1] >> 3) << 5 | (px[o] >> 3);
                buckets[key]++;
            }
        }
        var best = 0;
        var bestKey = 0;
        for (var i = 0; i < buckets.Length; i++)
        {
            if (buckets[i] > best) { best = buckets[i]; bestKey = i; }
        }
        if (best == 0) return Color.FromRgb(255, 255, 255);
        // 桶中心色（<<3 | 4 回到 8bit 中值）
        return Color.FromRgb(
            (byte)(((bestKey >> 10) & 0x1F) << 3 | 4),
            (byte)(((bestKey >> 5) & 0x1F) << 3 | 4),
            (byte)((bestKey & 0x1F) << 3 | 4));
    }

    /// <summary>行框内找与背景差异最大的像素色，粗分类成 红/绿/蓝/黄/橙/紫/青；
    /// 灰阶或与背景太接近（普通前景文字）返回空串。</summary>
    private static string ClassifyLine(byte[] px, int w, int h, int stride, OcrLine l, Color bg)
    {
        var x0 = (int)Math.Clamp(l.X, 0, w - 1);
        var y0 = (int)Math.Clamp(l.Y, 0, h - 1);
        var x1 = (int)Math.Clamp(l.X + l.Width, 0, w);
        var y1 = (int)Math.Clamp(l.Y + l.Height, 0, h);
        var bestScore = 0;
        int br = 0, bgv = 0, bb = 0;
        for (var y = y0; y < y1; y += 2)
        {
            var row = y * stride;
            for (var x = x0; x < x1; x += 2)
            {
                var o = row + x * 4;
                var r = px[o + 2]; var g = px[o + 1]; var b = px[o];
                var score = Math.Abs(r - bg.R) + Math.Abs(g - bg.G) + Math.Abs(b - bg.B);
                if (score > bestScore) { bestScore = score; br = r; bgv = g; bb = b; }
            }
        }
        if (bestScore < 120) return ""; // 与背景太接近 → 普通灰阶前景文字
        var spread = Math.Max(br, Math.Max(bgv, bb)) - Math.Min(br, Math.Min(bgv, bb));
        if (spread < 40) return "";      // 灰阶（黑/白/灰文字不标注）
        // 粗分类（启发式阈值，够用于"报错红/链接蓝/高亮黄"这类场景）
        if (br > 150 && bgv < 120 && bb < 120) return "[红]";
        if (bgv > 140 && br < 120 && bb < 120) return "[绿]";
        if (bb > 150 && br < 130 && bgv < 150) return "[蓝]";
        if (br > 160 && bgv > 140 && bb < 120) return "[黄]";
        if (br > 150 && bb > 140 && bgv < 130) return "[紫]";
        if (br > 180 && bgv > 110 && bgv < 200 && bb < 110) return "[橙]";
        if (bgv > 140 && bb > 150 && br < 130) return "[青]";
        return "";
    }

    /// <summary>孤立单字 → 疑似图形（图标被 OCR 误识成单字）。
    /// 数字/拉丁字母/半角标点/全角标点视为正常文字；单个汉字一律标疑（图标常被误识成单字，
    /// 误报可由大模型结合上下文自行判断，漏报则会把图标当正文误读）。</summary>
    private static bool IsSuspiciousIcon(OcrLine l)
    {
        var t = l.Text.Trim();
        if (t.Length != 1) return false;
        var c = t[0];
        if (char.IsDigit(c)) return false;      // 数字（0-9）
        if (c < 0x1100) return false;           // 拉丁字母/半角符号（O、A 等）
        if (char.IsPunctuation(c)) return false; // 全角标点（。，、！？等）
        return true;                             // 单个汉字 → 疑似图形
    }

    // ==================== ASCII 布局渲染 ====================

    /// <summary>
    /// 把文字按坐标"摆回"二维位置：按 y 聚类成带（同一视觉行），带内按 x 排序，
    /// 全局 x 范围映射到固定列数，中文按 2 个半角宽占位，输出近似截图的文字版式。
    /// </summary>
    private static string RenderAsciiLayout(IReadOnlyList<OcrLine> lines)
    {
        var sorted = lines.OrderBy(l => l.Y).ToList();
        var avgH = sorted.Average(l => l.Height);
        var gap = Math.Max(8, avgH * 0.5); // 行距阈值：行高一半以内视为同一视觉行
        var bands = new List<List<OcrLine>>();
        foreach (var l in sorted)
        {
            if (bands.Count > 0 && l.Y - bands[^1][^1].Y < gap) bands[^1].Add(l);
            else bands.Add([l]);
        }
        if (bands.Count == 0) return "";

        var minX = lines.Min(l => l.X);
        var maxX = lines.Max(l => l.X + l.Width);
        var span = Math.Max(1, maxX - minX);
        // 自适应列数：x 距离按"字符像素宽"换算成列，保证比例真实——
        // 超宽窄条（如标签栏）不会因固定列数把相邻文字挤成一团
        var charPx = Math.Max(8, avgH * 0.8);   // 汉字宽 ≈ 0.8×行高
        var maxCols = (int)Math.Clamp(span / charPx, 40, 400);
        var sb = new StringBuilder();
        foreach (var band in bands)
        {
            var prevEnd = 0;
            foreach (var l in band.OrderBy(l => l.X))
            {
                var col = (int)Math.Round((l.X - minX) / span * maxCols);
                if (col < prevEnd) col = prevEnd; // 防止与前块重叠
                if (col > prevEnd) sb.Append(' ', col - prevEnd);
                sb.Append(l.Text);
                prevEnd = col + TextWidth(l.Text);
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>字符串的半角显示宽度（CJK/全角字符按 2 计算，等宽排版用）。</summary>
    private static int TextWidth(string s)
    {
        var w = 0;
        foreach (var c in s) w += c >= 0x1100 ? 2 : 1;
        return w;
    }
}
