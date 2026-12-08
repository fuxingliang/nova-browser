using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using Rect = System.Windows.Rect;   // OpenCvSharp.Rect 与 System.Windows.Rect 同名，这里一律用 WPF 的
using Point = System.Windows.Point;

namespace Nova.Browser;

/// <summary>
/// 批改图：把对齐后的答卷与「每题得分 + 标准答案」合成一张图存盘，
/// 每题框左上角标出「题号 得分/满分」与参考答案，绿=满分、橙=部分得、红=零分、灰=未判分。
/// <para>
/// 用 WPF 绘图而不是 OpenCV 画字：OpenCV 内置字体不认中文，写公式符号也难；
/// WPF 直接用系统字体（微软雅黑），中文、√、^、分数符号都能原样呈现。
/// </para>
/// </summary>
public static class SmallExamAnnotate
{
    /// <summary>输出长边上限（像素）：A4 扫描件约 170dpi，手机/电脑阅读都清晰，体积只有原图的一小部分。</summary>
    private const int MaxLongEdge = 2000;

    /// <summary>JPEG 质量：85 对文字足够清晰，扫描件通常压到 1MB 左右（PNG 约 7MB）。</summary>
    private const int JpegQuality = 85;

    /// <summary>批改图目录：<c>&lt;场次目录&gt;\批改\</c>。</summary>
    public static string Dir(string sessionId) => Path.Combine(SmallExamStore.SessionDir(sessionId), "批改");

    /// <summary>
    /// 某份答卷的批改图路径（不保证存在）：优先新版 .jpg，兼容旧版 .png。
    /// 手机查看、缩略图都按这个路径取文件。
    /// </summary>
    public static string FileFor(string sessionId, ReceivedPaper paper)
    {
        var dir = Dir(sessionId);
        var jpg = Path.Combine(dir, OutputName(paper));
        if (File.Exists(jpg)) return jpg;
        var png = Path.ChangeExtension(jpg, ".png");
        if (File.Exists(png)) return png;
        // 老数据：第 2 页起当时没有学号，已生成的批改图叫「姓名_第N页_批改.jpg」。
        // 身份补全后文件名会变成「学号_姓名_第N页」，这里回退找旧名，避免要重生成一遍。
        if (paper.StudentNo.Length > 0)
        {
            var legacy = Path.Combine(dir, OutputName(paper, includeNo: false));
            if (File.Exists(legacy)) return legacy;
            var legacyPng = Path.ChangeExtension(legacy, ".png");
            if (File.Exists(legacyPng)) return legacyPng;
        }
        return jpg;
    }

    /// <summary>为一份答卷生成批改图，返回输出文件路径。</summary>
    /// <param name="showAnswers">是否印参考答案；关掉只印每题得分，避免长答案遮住学生笔迹。</param>
    public static string Render(SmallExamSession session, ReceivedPaper paper, bool showAnswers = true)
    {
        var plan = session.Plan;
        if (!plan.IsReady) throw new InvalidOperationException("尚未制作切割方案，无法生成批改图。");

        // 与切题同一套对齐：同一份卷必须落在与题框一致的基准坐标系里，否则框会画偏
        var page = plan.PageAt(paper.PageNo)
            ?? throw new InvalidOperationException($"方案里没有第 {paper.PageNo} 页，无法生成批改图。");
        var w = page.FrameWidth > 0 ? page.FrameWidth : 2480;
        var h = page.FrameHeight > 0 ? page.FrameHeight : 3508;
        var baseAspect = (double)Math.Min(w, h) / Math.Max(w, h);
        if (Math.Abs(baseAspect - SmallExamPaperDetect.A4Aspect) > 0.03)
            throw new InvalidOperationException(
                $"切割方案第 {page.Index} 页的底图不是 A4 版式（{w}×{h}）。请重新制作切割方案后再生成批改图。");

        var srcPath = SmallExamStore.ToAbsolute(session.Id, paper.ImageFile);
        if (!File.Exists(srcPath)) throw new FileNotFoundException("扫描件不存在：" + paper.ImageFile, srcPath);

        using var src = Cv2.ImRead(srcPath, ImreadModes.Color);
        if (src.Empty()) throw new InvalidOperationException("无法解码扫描件：" + paper.ImageFile);

        var bg = LoadAligned(session, page, src, w, h, paper.Quad);

        var scores = paper.ScoresByQuestion;
        // 大图直接按目标尺寸绘制：底图与标注一起缩放，避免先画 2480×3508 再压一遍
        var scale = Math.Min(1.0, (double)MaxLongEdge / Math.Max(w, h));
        var outW = Math.Max(1, (int)Math.Round(w * scale));
        var outH = Math.Max(1, (int)Math.Round(h * scale));

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            if (scale < 1.0) dc.PushTransform(new ScaleTransform(scale, scale));
            var area = new Rect(0, 0, w, h);
            dc.DrawRectangle(Brushes.White, null, area);
            dc.DrawImage(bg, area);

            var typeface = new Typeface(new FontFamily("Microsoft YaHei"),
                FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

            var i = 0;
            foreach (var q in page.Questions)
            {
                i++;
                var b = q.Bbox.Length == 4 ? q.Bbox : [0, 0, 1, 1];
                var box = ToPixels(b, w, h);
                if (box.Width < 4 || box.Height < 4) continue;

                var label = q.No.Length > 0 ? q.No : i.ToString();
                var got = scores.TryGetValue(q.Qid, out var sc) ? sc : (int?)null;
                var color = StatusColor(got, q.MaxScore);

                dc.DrawRectangle(null, new Pen(new SolidColorBrush(color), 5), box);
                // 全对画整勾，部分对画半勾（都用红笔，和老师手改的习惯一致）
                if (got is int g2 && q.MaxScore > 0 && g2 > 0)
                    DrawMark(dc, box, full: g2 >= q.MaxScore);
                // 选择题/填空题的题框只有几十像素宽：用紧凑标注（只写得分 + 答案核心），
                // 避免「参考答案：…」把相邻题框的标注盖住、只剩半截字。
                var compact = box.Width < 300;
                DrawChip(dc, typeface, ChipText(label, got, q, showAnswers, compact), box, color, w, h, compact);
            }

            // 单页卷给「总分」；多页卷每页各印本页得分，避免把某一页的分当成整卷总分
            var multiPage = plan.PageCount > 1;
            DrawTotal(dc, typeface, paper.Score,
                multiPage ? page.Questions.Sum(x => x.MaxScore) : plan.AllQuestions.Sum(x => x.MaxScore),
                w, h, multiPage ? "本页得分" : "总分");

            // 多页卷：第 1 页顶部正中写整卷总分（单科总分），模仿老师红笔打分
            if (multiPage && paper.PageNo <= 1)
            {
                DrawGrandTotal(dc, typeface, StudentTotal(session, paper),
                    plan.AllQuestions.Sum(x => x.MaxScore), w, h);
            }

            if (scale < 1.0) dc.Pop();
        }

        var outDir = Dir(session.Id);
        Directory.CreateDirectory(outDir);
        var outPath = Path.Combine(outDir, OutputName(paper));
        var rtb = new RenderTargetBitmap(outW, outH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = File.Create(outPath)) encoder.Save(fs);
        // 旧版生成的是 7MB 的 PNG，重新生成后顺手清掉同名的旧文件
        var legacy = Path.ChangeExtension(outPath, ".png");
        if (File.Exists(legacy)) { try { File.Delete(legacy); } catch { } }
        return outPath;
    }

    /// <summary>
    /// 云端存档用的小图：长边 ≤1400、JPEG 质量 72，通常 150–350KB/页。
    /// 服务器硬盘有限、家长手机看也不必原图，所以上传前先在本地压好。
    /// </summary>
    public static (byte[] Data, int Width, int Height) RenderCloudJpeg(SmallExamSession session, ReceivedPaper paper)
    {
        var src = FileFor(session.Id, paper);
        if (!File.Exists(src)) src = Render(session, paper, AppSettings.AnnotateShowAnswers);
        using var mat = Cv2.ImRead(src, ImreadModes.Color);
        if (mat.Empty()) throw new InvalidOperationException("批改图读取失败：" + src);
        const int maxSide = 1400;
        var scale = Math.Min(1.0, (double)maxSide / Math.Max(mat.Width, mat.Height));
        var w = Math.Max(1, (int)Math.Round(mat.Width * scale));
        var h = Math.Max(1, (int)Math.Round(mat.Height * scale));
        using var resized = new Mat();
        if (scale < 1.0) Cv2.Resize(mat, resized, new OpenCvSharp.Size(w, h), 0, 0, InterpolationFlags.Area);
        else mat.CopyTo(resized);
        Cv2.ImEncode(".jpg", resized, out var buf,
            new ImageEncodingParam(ImwriteFlags.JpegQuality, 72));
        return (buf, w, h);
    }

    /// <summary>批量生成进度：第几张 / 共几张 / 当前是谁 / 已用时间 / 预计剩余。</summary>
    public readonly record struct AnnotateProgress(
        int Index, int Total, string Who, bool Failed, string Error, TimeSpan Elapsed, TimeSpan? Eta);

    /// <summary>为整场次所有答卷生成批改图；返回（成功张数, 失败说明）。</summary>
    public static (int Ok, List<string> Failed) RenderAll(SmallExamSession session,
        IProgress<AnnotateProgress>? progress = null, bool showAnswers = true)
    {
        var ok = 0;
        var failed = new List<string>();
        ReceivedPaper[] papers;
        lock (session.Papers) papers = session.Papers.ToArray();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < papers.Length; i++)
        {
            var p = papers[i];
            progress?.Report(new AnnotateProgress(i, papers.Length, p.WhoText, false, "", sw.Elapsed, null));
            var err = "";
            try { Render(session, p, showAnswers); ok++; }
            catch (Exception ex)
            {
                err = ex.Message;
                failed.Add($"#{p.Seq} {p.WhoText}：{ex.Message}");
            }
            var done = i + 1;
            var eta = sw.Elapsed.TotalSeconds > 0.5 && done > 0
                ? TimeSpan.FromSeconds(sw.Elapsed.TotalSeconds / done * (papers.Length - done))
                : (TimeSpan?)null;
            progress?.Report(new AnnotateProgress(done, papers.Length, p.WhoText, err.Length > 0, err,
                sw.Elapsed, eta));
        }
        return (ok, failed);
    }

    /// <summary>
    /// 在独立 STA 线程里批量生成：WPF 大图渲染与识别都很吃 CPU，
    /// 放在 UI 线程会让鼠标卡顿、窗口无响应。
    /// </summary>
    public static Task<(int Ok, List<string> Failed)> RenderAllAsync(SmallExamSession session,
        IProgress<AnnotateProgress>? progress = null, bool showAnswers = true)
    {
        var tcs = new TaskCompletionSource<(int Ok, List<string> Failed)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var th = new Thread(() =>
        {
            try { tcs.TrySetResult(RenderAll(session, progress, showAnswers)); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        })
        { IsBackground = true, Name = "Nova批改图" };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        return tcs.Task;
    }

    /// <summary>批改图的文件名（学号_姓名_第N页_批改.jpg，便于在文件夹里排序认人）。</summary>
    private static string OutputName(ReceivedPaper p, bool includeNo = true)
    {
        var parts = new[] { includeNo ? p.StudentNo : "", p.StudentName, $"第{p.PageNo}页" }
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim());
        var s = string.Join("_", parts);
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return (s.Length > 0 ? s : "seq" + p.Seq) + "_批改.jpg";
    }

    /// <summary>把对齐后的图拿到手（白平衡、内容配准等与切题一致），并转成 WPF 位图。</summary>
    /// <param name="userQuad">与切题同一份手动四角（手机网页版框选），保证批改图与切片完全对齐。</param>
    private static BitmapSource LoadAligned(SmallExamSession session, ExamPage page, Mat src,
        int w, int h, string userQuad)
    {
        var templatePath = page.TemplateImage.Length > 0
            ? SmallExamStore.ToAbsolute(session.Id, page.TemplateImage)
            : "";

        // 与切题完全一致：优先用原图直接做内容配准，失败再回退纸张四角 + 内容精配准
        using var aligned = SmallExamTemplateAligner.AlignRaw(
                src, templatePath, w, h, page.Questions, out _, page.FrameRotation)
            ?? Fallback();
        Cv2.ImEncode(".png", aligned, out var buf);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = new MemoryStream(buf);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;

        Mat Fallback()
        {
            using var rectified = SmallExamPaperDetect.Rectify(src, w, h, out var reason, userQuad)
                ?? throw new InvalidOperationException($"未能识别试卷纸张：{reason}。");
            return SmallExamTemplateAligner.Align(rectified, templatePath, page.Questions, out _, page.FrameRotation);
        }
    }

    /// <summary>归一化 bbox → 像素矩形。</summary>
    private static Rect ToPixels(double[] b, int w, int h)
    {
        var x1 = Math.Clamp(b[0] * w, 0, w - 1);
        var y1 = Math.Clamp(b[1] * h, 0, h - 1);
        var x2 = Math.Clamp(b[2] * w, x1 + 1, w);
        var y2 = Math.Clamp(b[3] * h, y1 + 1, h);
        return new Rect(x1, y1, x2 - x1, y2 - y1);
    }

    /// <summary>得分 → 颜色：绿=满分、橙=部分、红=零分、灰=未判分。</summary>
    private static Color StatusColor(int? got, int max)
    {
        if (got is null) return Color.FromRgb(0x9E, 0x9E, 0x9E);
        if (got <= 0) return Color.FromRgb(0xE5, 0x39, 0x35);
        return max > 0 && got >= max ? Color.FromRgb(0x2E, 0x7D, 0x32) : Color.FromRgb(0xEF, 0x6C, 0x00);
    }

    /// <summary>
    /// 标注文字：第一行「12题 3/4分」；参考答案只印「核心答案」——
    /// 解答题取评分标准里「（1）…；（2）…」这段最终结果，去掉后面的逐步演算。
    /// </summary>
    private static string ChipText(string label, int? got, ExamQuestion q, bool showAnswers, bool compact)
    {
        // 选择题/填空题的格子很窄：省掉「题」「分」「参考答案：」这些字，只留得分和答案
        var head = got is null
            ? (compact ? "未判" : $"{label}题 未判分")
            : (compact ? $"{got}/{q.MaxScore}" : $"{label}题 {got}/{q.MaxScore}分");
        if (!showAnswers) return head;

        var ans = CoreAnswer(q);
        if (ans.Length == 0) return head;
        var warn = QuestionKinds.IsAnswerKindMismatch(q.Kind, ans) ? "  ⚠与题型不符，请核对参考答案" : "";
        return compact ? $"{head} {ans}" : $"{head}\n参考答案：{ans}{warn}";
    }

    /// <summary>
    /// 参考答案「核心内容」：AI 导入的答案通常是「（1）−9；（2）−3；…；17(1) 2分 原式=…」，
    /// 前半段是最终结果、后半段是逐步演算。标注只印前半段，避免糊满整道题、遮住学生笔迹。
    /// </summary>
    private static string CoreAnswer(ExamQuestion q)
    {
        var ans = (q.Answer ?? "").Replace("\r\n", " ").Replace('\n', ' ').Trim();
        ans = Regex.Replace(ans, @"\s+", " ");
        while (ans.StartsWith("【答案】", StringComparison.Ordinal)) ans = ans[4..].TrimStart();
        ans = ans.Replace("参考答案：", "").Trim();
        if (ans.Length == 0) return "";

        switch (q.Kind)
        {
            case QuestionKinds.Choice:
                var m = Regex.Match(ans, @"[A-H]{1,4}");
                return m.Success ? m.Value : Cut(ans, 8);
            case QuestionKinds.Judge:
                var j = Regex.Match(ans, @"(正确|错误|√|×|✓|✗|对|错)");
                return j.Success ? j.Value : Cut(ans, 4);
            case QuestionKinds.Fill:
                // 填空答案常带补充说明（如「±4 也可以分开写：4；−4」），
                // 格子只有几十像素宽，只留第一个最终答案
                var fill = Regex.Split(ans, @"[；;]|也可以|或者|：")[0].Trim();
                return Cut(Superscript(fill.Length > 0 ? fill : ans), 12);
            default:
                // 「；17(1) 2分 …」开始是演算过程，从这里截断，只留前面的最终答案
                var core = Regex.Split(ans, @"[；;]\s*\d+\s*[（(]\s*\d+\s*[)）]")[0]
                    .Trim().TrimEnd('；', ';', '，', ',');
                return Cut(Superscript(core.Length > 0 ? core : ans), 110);
        }
    }

    /// <summary>把 a^2 这类写法转成 a²，标注里更像答案本来的样子（宽高也省一半）。</summary>
    private static string Superscript(string s)
    {
        const string digits = "⁰¹²³⁴⁵⁶⁷⁸⁹";
        return Regex.Replace(s, @"\^\{?(\d)\}?", m => digits[m.Groups[1].Value[0] - '0'].ToString());
    }

    /// <summary>按字数截断，补省略号，去掉末尾的标点。</summary>
    private static string Cut(string s, int max)
    {
        s = s.Trim();
        if (s.Length <= max) return s;
        return s[..max].TrimEnd('；', ';', '，', ',', '、', ' ') + "…";
    }

    /// <summary>
    /// 把标注条贴在题框左上角；上方放不下就贴框下方，再放不下才贴框内顶部，
    /// 尽量不压住题目文字与学生手写答案（可用「批改图印参考答案」开关彻底隐藏答案）。
    /// </summary>
    private static void DrawChip(DrawingContext dc, Typeface tf, string text, Rect box, Color color, int imageW,
        int imageH, bool compact)
    {
        var em = compact ? 21.0 : 25.0;
        var padX = compact ? 6.0 : 10.0;
        const double padY = 5, barW = 7;
        // 宽度：窄题框只占自己的格子（否则相邻标注互相盖住，只剩半截字）；
        // 解答题按题框宽度排，最多不超过卷面右边。
        var maxW = compact
            ? Math.Max(72, box.Width + 2)
            : Math.Max(box.Width, 620);
        maxW = Math.Min(maxW, imageW - 12);
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, em,
            Brushes.White, 1.0)
        {
            MaxTextWidth = Math.Max(48, maxW - padX * 2 - barW),
        };

        var chipW = ft.Width + padX * 2 + barW;
        var chipH = ft.Height + padY * 2;
        var y = box.Y - chipH - 4;
        if (y < 2)
        {
            // 上方贴到画外：先试框下方（不挡题目），下方也放不下才贴框内顶部
            var below = box.Bottom + 4;
            y = below + chipH <= imageH - 2 ? below : box.Y + 4;
        }
        var x = compact
            ? Math.Clamp(box.X - 2, 2, Math.Max(2, imageW - chipW - 2))
            : Math.Clamp(box.X - 3, 2, Math.Max(2, imageW - chipW - 2));

        var rect = new Rect(x, y, chipW, chipH);
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(238, 22, 22, 26)), null, rect, 7, 7);
        dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(rect.X, rect.Y, barW, rect.Height));
        dc.DrawText(ft, new Point(rect.X + barW + padX - 2, rect.Y + padY));
    }

    /// <summary>
    /// 红色对勾：全对 = 完整勾；部分对 = 整勾中间再斜画一道短线段（老师"半勾"的写法）。
    /// </summary>
    private static void DrawMark(DrawingContext dc, Rect box, bool full)
    {
        var s = Math.Clamp(Math.Min(box.Width, box.Height) * 0.30, 28, 76);
        var x = box.Right - s - 10;
        var y = box.Top + 10;
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(0xD3, 0x2F, 0x2F)), Math.Max(3, s * 0.15))
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(new Point(x, y + s * 0.55), false, false);
            g.LineTo(new Point(x + s * 0.34, y + s * 0.88), true, false);
            g.LineTo(new Point(x + s * 1.00, y + s * 0.06), true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
        if (full) return;

        // 半勾：在勾的中段斜划一小段（垂直于长笔画），表示"部分正确"
        var midX = x + s * 0.67;
        var midY = y + s * 0.47;
        var cut = new StreamGeometry();
        using (var g = cut.Open())
        {
            g.BeginFigure(new Point(midX - s * 0.16, midY - s * 0.13), false, false);
            g.LineTo(new Point(midX + s * 0.16, midY + s * 0.13), true, false);
        }
        cut.Freeze();
        dc.DrawGeometry(null, pen, cut);
    }

    /// <summary>该学生整场考试（多页）的总分；身份为空时退回本页。</summary>
    private static int StudentTotal(SmallExamSession session, ReceivedPaper paper)
    {
        if (paper.StudentNo.Length == 0 && paper.StudentName.Length == 0) return paper.Score;
        // 按「一摞」合并：第 2 页起常常没有学号，按学号+姓名会漏掉后面的页
        var key = SmallExamStudentRow.KeyOf(session, paper);
        return session.Papers
            .Where(p => SmallExamStudentRow.KeyOf(session, p) == key)
            .Sum(p => p.Score);
    }

    /// <summary>多页卷第 1 页顶部正中：整卷总分 + 红色粗下划线，模仿老师红笔打分。</summary>
    private static void DrawGrandTotal(DrawingContext dc, Typeface tf, int total, int full, int imageW, int imageH)
    {
        if (full <= 0 || imageW < 200) return;
        var red = Color.FromRgb(0xD3, 0x2F, 0x2F);
        var brush = new SolidColorBrush(red);
        var num = new FormattedText(total.ToString(CultureInfo.InvariantCulture),
            CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, 200, brush, 1.0);
        var slash = new FormattedText("/" + full.ToString(CultureInfo.InvariantCulture),
            CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, 62, brush, 1.0);
        var cap = new FormattedText("总分", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            tf, 40, brush, 1.0);

        var blockW = num.Width + slash.Width + 8;
        var x = Math.Max(16, (imageW - blockW) / 2);
        var y = Math.Max(20, imageH * 0.018);
        dc.DrawText(cap, new Point(x + (blockW - cap.Width) / 2, y));
        var ny = y + cap.Height + 2;
        dc.DrawText(num, new Point(x, ny));
        dc.DrawText(slash, new Point(x + num.Width + 8, ny + num.Height - slash.Height - 8));
        var linePen = new Pen(brush, 10)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        var lineY = ny + num.Height + 4;
        dc.DrawLine(linePen, new Point(x + 2, lineY), new Point(x + blockW - 2, lineY));
    }

    /// <summary>右上角印一个醒目的红色总分（大数字 + /满分）。</summary>
    private static void DrawTotal(DrawingContext dc, Typeface tf, int total, int full, int imageW, int imageH,
        string label = "总分")
    {
        if (full <= 0 || imageW < 200) return;
        var red = Color.FromRgb(0xD3, 0x2F, 0x2F);
        var brush = new SolidColorBrush(red);
        var score = new FormattedText(total.ToString(CultureInfo.InvariantCulture),
            CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, 150, brush, 1.0);
        var slash = new FormattedText("/" + full.ToString(CultureInfo.InvariantCulture),
            CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, 52, brush, 1.0);
        var cap = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            tf, 34, brush, 1.0);

        const double padX = 24, padY = 8;
        var innerW = cap.Width + 14 + score.Width + slash.Width;
        var rectW = Math.Min(imageW - 24, innerW + padX * 2);
        var rectH = score.Height + padY * 2;
        var x = imageW - rectW - 16;
        var y = Math.Min(18.0, Math.Max(2, imageH - rectH - 2));

        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(236, 255, 255, 255)),
            new Pen(brush, 4), new Rect(x, y, rectW, rectH), 14, 14);
        var tx = x + padX;
        dc.DrawText(cap, new Point(tx, y + padY + (score.Height - cap.Height) / 2));
        tx += cap.Width + 14;
        dc.DrawText(score, new Point(tx, y + padY));
        tx += score.Width;
        dc.DrawText(slash, new Point(tx, y + padY + score.Height - slash.Height - 8));
    }
}
