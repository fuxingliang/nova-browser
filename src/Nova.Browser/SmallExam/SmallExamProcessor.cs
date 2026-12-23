using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenCvSharp;
using Path = System.IO.Path;

namespace Nova.Browser;

/// <summary>一份卷的切题结果。</summary>
public sealed class CropResult
{
    public required ExamQuestion Question { get; init; }
    /// <summary>切片相对场次目录的路径（crops/q{seq}/Q{no}_{qid}.jpg）。</summary>
    public required string File { get; init; }
}

/// <summary>
/// 小考线几何处理（P3）：
/// 1) 配准——把收到的扫描件对齐到切割方案坐标系（本期只做四角对齐：检测纸张四角 → 透视 warp 到方案基准分辨率）；
/// 2) 切题——按方案里每题的归一化 bbox 切成「一题一图」。
/// 几何蓝本参考 g:\fxl\paizhao_saomiao\server\app\pipeline\{register,rectify,crop}.py。
/// </summary>
public static class SmallExamProcessor
{
    /// <summary>处理一份卷：配准 + 切题，返回逐题切片（同时落盘到 crops 目录）。按该份的页号取对应页的模板与题框。</summary>
    public static List<CropResult> ProcessPaper(SmallExamSession session, ReceivedPaper paper)
    {
        var plan = session.Plan;
        if (!plan.IsReady) throw new InvalidOperationException("尚未制作切割方案。");

        // 第 p 张照片（page_no）必须对到方案里 Index == p 的那一页；对不上就报错，
        // 不再静默回退第 1 页——否则拍摄顺序错（如先拍反面）会拿错页的题框切题且无人察觉。
        var page = plan.PageAt(paper.PageNo)
            ?? throw new InvalidOperationException(
                $"该份是第 {paper.PageNo} 页，但方案里没有第 {paper.PageNo} 页（方案共 {plan.PageCount} 页）。请核对拍摄顺序或方案页数。");
        var w = page.FrameWidth > 0 ? page.FrameWidth : 2480;
        var h = page.FrameHeight > 0 ? page.FrameHeight : 3508;

        // 底图必须是 A4 版式：切割时会把「检测到的纸张」整幅 warp 到 (w,h)。
        // 若方案底图是带背景的原始照片（3:4 / 9:16 等），warp 出来的画面与题框坐标系对不上，
        // 切题会整体偏移、把桌面背景切进来 —— 与其默默切错，不如直接报错让老师重做方案。
        var baseAspect = (double)Math.Min(w, h) / Math.Max(w, h);
        if (Math.Abs(baseAspect - SmallExamPaperDetect.A4Aspect) > 0.03)
            throw new InvalidOperationException(
                $"切割方案第 {page.Index} 页的底图不是 A4 版式（{w}×{h}），切题会错位。" +
                "请重新制作切割方案：底图改用能自动摆正的学生照片或 A4 扫描件。");

        var srcPath = SmallExamStore.ToAbsolute(session.Id, paper.ImageFile);
        if (!File.Exists(srcPath)) throw new FileNotFoundException("扫描件不存在：" + paper.ImageFile, srcPath);

        using var src = Cv2.ImRead(srcPath, ImreadModes.Color);
        if (src.Empty()) throw new InvalidOperationException("无法解码扫描件：" + paper.ImageFile);

        var templatePath = page.TemplateImage.Length > 0
            ? SmallExamStore.ToAbsolute(session.Id, page.TemplateImage)
            : "";

        // 一级：直接用原图与印刷内容配准（不依赖纸张四角）。拍歪、背景杂乱时更稳。
        // 底图若只转了「视角」，这里连同 / 内容配准一起转回正确方向，题框（正确方向）才能直接用。
        var rawAligned = SmallExamTemplateAligner.AlignRaw(
            src, templatePath, w, h, page.Questions, out var align, page.FrameRotation);

        // 二级：内容配准不可信时，回退到「纸张四角粗定位 + 内容精配准」。
        using var aligned = rawAligned ?? AlignFromPaper();

        {
            paper.AlignMethod = align.Method;
            paper.AlignScore = align.Score;
            paper.AlignIssue = align.Issue;

            // 第三级：逐题局部吸附。整页配准后，每个题框再做一次小范围平移匹配，
            // 把残余的几像素漂移吸到印刷题号/横线上，并给出单题置信度。
            // 老师人工确认/微调过的框优先保留，重新整页切割时不覆盖。
            var manualBoxes = paper.QuestionSnaps
                .Where(s => s.Manual && s.Box.Length == 4)
                .GroupBy(s => s.Qid)
                .ToDictionary(g => g.Key, g => g.First());
            var snaps = SmallExamLocalSnap.Snap(templatePath, aligned, page.Questions, page.FrameRotation);
            foreach (var snap in snaps)
            {
                if (!manualBoxes.TryGetValue(snap.Qid, out var manual)) continue;
                snap.Box = (double[])manual.Box.Clone();
                snap.Applied = true;
                snap.Manual = true;
                snap.Confidence = 1.0;
                snap.Note = manual.Note.Length > 0 ? manual.Note : "人工确认";
            }
            paper.QuestionSnaps = snaps;
            var snappedBoxes = snaps
                .Where(s => s.Applied && s.Box.Length == 4)
                .ToDictionary(s => s.Qid, s => s.Box);

            // 落盘「校正后的整页图」：去背景、拉正后真正用来切题的图，供界面「无背景图」核对。
            // 失败不影响切割本身。
            try
            {
                var alignedPath = SmallExamStore.AlignedPath(session.Id, paper.Seq);
                Directory.CreateDirectory(Path.GetDirectoryName(alignedPath)!);
                Cv2.ImWrite(alignedPath, aligned, new ImageEncodingParam(ImwriteFlags.JpegQuality, 88));
            }
            catch { /* 预览图落盘失败不影响切题 */ }

            // 诊断：NOVA_ALIGN_DUMP=<目录> 时落盘对齐结果与题框叠加图（回归排查用，不影响正常流程）
            var dumpDir = Environment.GetEnvironmentVariable("NOVA_ALIGN_DUMP");
            if (!string.IsNullOrWhiteSpace(dumpDir))
            {
                try
                {
                    Directory.CreateDirectory(dumpDir);
                    Cv2.ImWrite(Path.Combine(dumpDir, $"{paper.Seq}_p{paper.PageNo}.jpg"), aligned);
                    File.WriteAllText(Path.Combine(dumpDir, $"{paper.Seq}_p{paper.PageNo}_snap.json"),
                        JsonSerializer.Serialize(snaps, new JsonSerializerOptions { WriteIndented = true }));
                    using var overlay = aligned.Clone();
                    foreach (var q in page.Questions)
                    {
                        var b = q.Bbox.Length == 4 ? q.Bbox : [0, 0, 1, 1];
                        var bx1 = (int)Math.Round(b[0] * w);
                        var by1 = (int)Math.Round(b[1] * h);
                        var bx2 = (int)Math.Round(b[2] * w);
                        var by2 = (int)Math.Round(b[3] * h);
                        // 原框：细红线；吸附后的框：绿色（可信）/ 橙色（存疑），便于人工核对。
                        Cv2.Rectangle(overlay, new OpenCvSharp.Rect(bx1, by1, bx2 - bx1, by2 - by1),
                            new Scalar(0, 0, 255), 1);
                        var snap = snaps.FirstOrDefault(s => s.Qid == q.Qid);
                        if (snap is { Applied: true })
                        {
                            var sb = snap.Box;
                            var sx1 = (int)Math.Round(sb[0] * w);
                            var sy1 = (int)Math.Round(sb[1] * h);
                            var sx2 = (int)Math.Round(sb[2] * w);
                            var sy2 = (int)Math.Round(sb[3] * h);
                            var color = snap.Low ? new Scalar(0, 165, 255) : new Scalar(0, 200, 0);
                            Cv2.Rectangle(overlay, new OpenCvSharp.Rect(sx1, sy1, sx2 - sx1, sy2 - sy1),
                                color, 3);
                            Cv2.PutText(overlay, $"{snap.No} {snap.Confidence * 100:0}",
                                new Point(sx1 + 2, Math.Max(14, sy1 - 4)),
                                HersheyFonts.HersheySimplex, 0.7, color, 2);
                        }
                    }
                    Cv2.ImWrite(Path.Combine(dumpDir, $"{paper.Seq}_p{paper.PageNo}_boxes.jpg"), overlay);
                }
                catch { /* 诊断输出失败不影响切割 */ }
            }

            var outDir = SmallExamStore.CropDir(session.Id, paper.Seq);
            foreach (var old in Directory.GetFiles(outDir)) { try { File.Delete(old); } catch { /* 占用忽略 */ } }

            var results = new List<CropResult>();
            var i = 1;
            foreach (var q in page.Questions)
            {
                var b = snappedBoxes.TryGetValue(q.Qid, out var nb) ? nb : q.Bbox;
                if (b.Length != 4) b = [0, 0, 1, 1];
                var x1 = (int)Math.Round(b[0] * w);
                var y1 = (int)Math.Round(b[1] * h);
                var x2 = (int)Math.Round(b[2] * w);
                var y2 = (int)Math.Round(b[3] * h);
                x1 = Math.Clamp(x1, 0, w - 1);
                y1 = Math.Clamp(y1, 0, h - 1);
                x2 = Math.Clamp(x2, x1 + 1, w);
                y2 = Math.Clamp(y2, y1 + 1, h);

                using var crop = new Mat(aligned, new Rect(x1, y1, x2 - x1, y2 - y1));
                var no = q.No.Length > 0 ? q.No : i.ToString();
                var fileName = $"Q{no}_{q.Qid}.jpg";
                var full = Path.Combine(outDir, fileName);
                Cv2.ImWrite(full, crop, new ImageEncodingParam(ImwriteFlags.JpegQuality, 90));
                results.Add(new CropResult
                {
                    Question = q,
                    File = Path.Combine("crops", $"q{paper.Seq}", fileName).Replace('\\', '/'),
                });
                i++;
            }
            return results;
        }

        Mat AlignFromPaper()
        {
            using var rectified = Align(src, w, h, paper.Quad);
            return SmallExamTemplateAligner.Align(rectified, templatePath, page.Questions, out align, page.FrameRotation);
        }
    }

    /// <summary>
    /// 只做「配准」，不切题：还没做题框时，全自动模式也能先识别第 1 页的考生信息。
    /// 成功时落盘校正后的整页图（后续正式切割会用同样的参数重新生成）。
    /// 返回是否产出了校正图；失败时识别会退回原始照片。
    /// </summary>
    public static bool AlignInfoPage(SmallExamSession session, ReceivedPaper paper)
    {
        var page = session.Plan.PageAt(paper.PageNo);
        if (page is null || paper.ImageFile.Length == 0) return false;

        var w = page.FrameWidth > 0 ? page.FrameWidth : 2480;
        var h = page.FrameHeight > 0 ? page.FrameHeight : 3508;

        var srcPath = SmallExamStore.ToAbsolute(session.Id, paper.ImageFile);
        if (!File.Exists(srcPath)) return false;
        using var src = Cv2.ImRead(srcPath, ImreadModes.Color);
        if (src.Empty()) return false;

        var templatePath = page.TemplateImage.Length > 0
            ? SmallExamStore.ToAbsolute(session.Id, page.TemplateImage)
            : "";

        Mat? aligned = null;
        try
        {
            // 与 ProcessPaper 相同的两级配准，只是没有题框（不需要切题）。
            aligned = SmallExamTemplateAligner.AlignRaw(src, templatePath, w, h, [], out _, page.FrameRotation);
            if (aligned is null)
            {
                using var rectified = SmallExamPaperDetect.Rectify(src, w, h, out _, paper.Quad);
                if (rectified is null) return false;
                aligned = SmallExamTemplateAligner.Align(rectified, templatePath, [], out _, page.FrameRotation);
            }
            if (aligned is null || aligned.Empty()) return false;

            var alignedPath = SmallExamStore.AlignedPath(session.Id, paper.Seq);
            Directory.CreateDirectory(Path.GetDirectoryName(alignedPath)!);
            Cv2.ImWrite(alignedPath, aligned, new ImageEncodingParam(ImwriteFlags.JpegQuality, 88));
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            aligned?.Dispose();
        }
    }

    /// <summary>
    /// 对齐：检测试卷纸张四角 → 透视变换到方案基准分辨率。
    /// 检测失败时<b>直接抛错</b>（由上层标为该份失败并提示重拍），不再静默用整幅画面兜底——
    /// 拿整张照片当试卷会让后续切题整体错位且不报错。
    /// </summary>
    private static Mat Align(Mat src, int targetW, int targetH, string userQuad)
    {
        var rectified = SmallExamPaperDetect.Rectify(src, targetW, targetH, out var reason, userQuad);
        if (rectified is null)
            throw new InvalidOperationException(
                $"未能识别试卷纸张：{reason}。请重拍（纸张四边完整入框、光线均匀、尽量摆正）；"
                + "手机网页版可在该页点「调整」，手动框住试卷四角后重传。");
        return rectified;
    }

    /// <summary>
    /// 只重切一道题：按老师人工确认/微调后的归一化框，从校正图裁出并覆盖该题切图。
    /// 不重新配准、不影响同页其他题；返回新的切图路径。
    /// </summary>
    public static CropResult RecutQuestion(SmallExamSession session, ReceivedPaper paper, ExamQuestion q, double[] box)
    {
        var page = session.Plan.PageAt(paper.PageNo)
            ?? throw new InvalidOperationException($"方案里没有第 {paper.PageNo} 页。");
        var alignedPath = SmallExamStore.AlignedPath(session.Id, paper.Seq);
        if (!File.Exists(alignedPath))
            throw new InvalidOperationException("校正图不存在，请先对这一页执行「重新切割」。");

        using var aligned = Cv2.ImRead(alignedPath, ImreadModes.Color);
        if (aligned.Empty()) throw new InvalidOperationException("校正图无法解码，请重新切割这一页。");

        var b = box.Length == 4 ? box : q.Bbox;
        var x1 = (int)Math.Round(Math.Clamp(b[0], 0, 1) * aligned.Width);
        var y1 = (int)Math.Round(Math.Clamp(b[1], 0, 1) * aligned.Height);
        var x2 = (int)Math.Round(Math.Clamp(b[2], 0, 1) * aligned.Width);
        var y2 = (int)Math.Round(Math.Clamp(b[3], 0, 1) * aligned.Height);
        x1 = Math.Clamp(x1, 0, aligned.Width - 2);
        y1 = Math.Clamp(y1, 0, aligned.Height - 2);
        x2 = Math.Clamp(x2, x1 + 2, aligned.Width);
        y2 = Math.Clamp(y2, y1 + 2, aligned.Height);

        using var crop = new Mat(aligned, new OpenCvSharp.Rect(x1, y1, x2 - x1, y2 - y1));
        var outDir = SmallExamStore.CropDir(session.Id, paper.Seq);
        Directory.CreateDirectory(outDir);
        foreach (var old in Directory.GetFiles(outDir, $"*_{q.Qid}.jpg"))
        {
            try { File.Delete(old); } catch { /* 被占用时忽略，下面会覆盖同名文件 */ }
        }
        var index = page.Questions.IndexOf(q) + 1;
        var no = q.No.Length > 0 ? q.No : Math.Max(1, index).ToString();
        var fileName = $"Q{no}_{q.Qid}.jpg";
        Cv2.ImWrite(Path.Combine(outDir, fileName), crop, new ImageEncodingParam(ImwriteFlags.JpegQuality, 90));
        return new CropResult
        {
            Question = q,
            File = Path.Combine("crops", $"q{paper.Seq}", fileName).Replace('\\', '/'),
        };
    }

    /// <summary>切图是否已存在（列表据此判断能否预览）。</summary>
    public static bool HasCrops(SmallExamSession session, ReceivedPaper paper)
    {
        try
        {
            var dir = Path.Combine(SmallExamStore.SessionDir(session.Id), "crops", $"q{paper.Seq}");
            return Directory.Exists(dir) && Directory.EnumerateFiles(dir).Any();
        }
        catch { return false; }
    }
}
