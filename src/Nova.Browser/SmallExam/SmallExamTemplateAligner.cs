using System;
using System.Collections.Generic;
using System.IO;
using OpenCvSharp;

namespace Nova.Browser;

/// <summary>内容配准结果。</summary>
internal readonly record struct TemplateAlignInfo(string Method, double Score, string Issue);

/// <summary>
/// 印刷内容配准：在「纸张四角粗定位」之后，用方案底图上的题号/文字/横线做特征匹配，
/// 把残余的平移、缩放、旋转与轻微透视修正到像素级。
/// <para>
/// 纸张边缘检测只能做到粗定位：A4 @300dpi 下 1% 的角点误差就是 25px，足以切掉半行字。
/// 同一张试卷的印刷内容是稳定的，因此用 SIFT + RANSAC 求单应，做第二级精配准。
/// </para>
/// <para>
/// 安全策略：匹配不足、修正幅度过大、或结果非凸时都<b>保留原定位</b>，绝不强行 warp；
/// 最后再用手写笔迹与题框的关系给出「定位存疑」提示，供界面标记。
/// </para>
/// </summary>
internal static class SmallExamTemplateAligner
{
    /// <summary>内容配准开关（默认开）。设 <c>NOVA_ALIGN=0</c> 可关闭，用于 A/B 与回退。</summary>
    public static bool Enabled =>
        !string.Equals(Environment.GetEnvironmentVariable("NOVA_ALIGN"), "0", StringComparison.OrdinalIgnoreCase);

    /// <summary>特征提取的工作分辨率上限（长边）。</summary>
    private const int FeatureMaxSide = 1200;

    /// <summary>笔迹校验的工作分辨率上限（长边）。</summary>
    private const int CheckMaxSide = 900;

    /// <summary>RANSAC 允许的最小内点数与内点比例。</summary>
    private const int MinInliers = 12;
    private const double MinInlierRatio = 0.20;

    /// <summary>
    /// 方案底图常常本身就是某位学生的「已作答页」，手写内容不同会拉低整幅灰度相关，
    /// 因此当灰度分不够时改用「印刷结构」复核：边缘相关 + 更多内点/更高内点比例。
    /// </summary>
    private const int MinStructuralInliers = 40;
    private const double MinStructuralInlierRatio = 0.30;
    private const double MinEdgeScore = 0.15;

    /// <summary>允许的修正幅度：平移（相对宽高）、缩放、旋转。</summary>
    private const double MaxShiftRatio = 0.20;
    private const double MaxScaleDeviation = 0.20;
    private const double MaxRotationDeg = 12.0;

    /// <summary>题框外扩的观察带（相对页面高度），用于判断答案是否写到框外。</summary>
    private const double RingMarginRatio = 0.025;

    /// <summary>笔迹判定的最小差异比例。</summary>
    private const double MinInkRatio = 0.0015;

    /// <summary>题框外扩带里的手写量阈值（相对整页面积 / 相对题框总面积）。</summary>
    private const double MaxRingInkRatio = 0.0012;
    private const double MaxRingVsBoxRatio = 0.03;

    /// <summary>
    /// 直接从**原始照片**配准到方案底图（不依赖纸张四角检测）。
    /// 试卷的印刷内容与底图一致，SIFT+RANSAC 可以直接求出 照片→A4 的单应，
    /// 对拍歪、背景杂乱、纸张边缘被裁掉的情况比"先找纸边"更稳。
    /// <para>返回 null 表示匹配不可信，调用方应回退到纸张四角检测。</para>
    /// </summary>
    public static Mat? AlignRaw(Mat src, string templatePath, int targetW, int targetH,
        IReadOnlyList<ExamQuestion> questions, out TemplateAlignInfo info, int templateRotation = 0)
    {
        info = new TemplateAlignInfo("none", 0, "");
        if (!Enabled || src.Empty()) return null;
        if (string.IsNullOrWhiteSpace(templatePath) || !File.Exists(templatePath)) return null;

        try
        {
            using var templateRaw = Cv2.ImRead(templatePath, ImreadModes.Color);
            if (templateRaw.Empty()) return null;
            // 方案底图可能只转正了「视角」：这里转回正确方向，题框（按正确方向记录）才和底图对得上。
            using var templateUpright = RotateMat(templateRaw, -templateRotation);
            using var tpl = new Mat();
            if (templateUpright.Width != targetW || templateUpright.Height != targetH)
                Cv2.Resize(templateUpright, tpl, new Size(targetW, targetH), 0, 0, InterpolationFlags.Area);
            else
                templateUpright.CopyTo(tpl);

            const int workSide = 1600;
            var sSrc = Math.Min(1.0, (double)workSide / Math.Max(src.Width, src.Height));
            var sTpl = Math.Min(1.0, (double)workSide / Math.Max(tpl.Width, tpl.Height));
            using var srcSmall = Resize(src, sSrc);
            using var tplSmall = Resize(tpl, sTpl);
            using var srcGray = ToGray(srcSmall);
            using var tplGray = ToGray(tplSmall);

            using var detector = CreateDetector();
            var isSift = detector is OpenCvSharp.Features2D.SIFT;
            KeyPoint[] kpS;
            KeyPoint[] kpT;
            using var desS = new Mat();
            using var desT = new Mat();
            detector.DetectAndCompute(srcGray, null, out kpS, desS);
            detector.DetectAndCompute(tplGray, null, out kpT, desT);
            if (desS.Empty() || desT.Empty() || kpS.Length < 2 || kpT.Length < 2) return null;

            using var matcher = new BFMatcher(isSift ? NormTypes.L2 : NormTypes.Hamming, false);
            var knn = matcher.KnnMatch(desS, desT, 2);
            var ratio = isSift ? 0.75 : 0.80;
            var from = new List<Point2d>();
            var to = new List<Point2d>();
            foreach (var pair in knn)
            {
                if (pair.Length != 2 || pair[0].Distance >= ratio * pair[1].Distance) continue;
                var p = kpS[pair[0].QueryIdx].Pt;
                var q = kpT[pair[0].TrainIdx].Pt;
                from.Add(new Point2d(p.X / sSrc, p.Y / sSrc));   // 还原到原图坐标
                to.Add(new Point2d(q.X / sTpl, q.Y / sTpl));     // 还原到 A4 画布坐标
            }
            if (from.Count < MinInliers) return null;

            using var mask = new Mat();
            var h = Cv2.FindHomography(from, to, HomographyMethods.Ransac, 4.0, mask, 3000, 0.995);
            if (h is null || h.Empty()) return null;

            var inliers = 0;
            for (var i = 0; i < from.Count; i++)
                if (!mask.Empty() && mask.At<byte>(i, 0) != 0) inliers++;
            var inlierRatio = inliers / (double)from.Count;
            if (inliers < MinInliers || inlierRatio < MinInlierRatio)
            {
                h.Dispose();
                return null;
            }

            var warped = new Mat();
            Cv2.WarpPerspective(src, warped, h, new Size(targetW, targetH),
                InterpolationFlags.Linear, BorderTypes.Constant, Scalar.White);
            h.Dispose();
            SmallExamPaperDetect.ApplyWhiteBalance(warped);

            var score = ContentScore(warped, tpl);
            var edgeScore = 0.0;
            if (score < 0.15)
            {
                // 灰度相关低，可能是「底图来自另一个学生的已作答页」：手写不同但印刷结构一致。
                // 这时看边缘结构是否真的对齐；同时要求足够多的内点，避免把误匹配当成成功。
                edgeScore = EdgeScore(warped, tpl);
                var structural = edgeScore >= MinEdgeScore
                                 && inliers >= MinStructuralInliers
                                 && inlierRatio >= MinStructuralInlierRatio;
                if (!structural)
                {
                    warped.Dispose();
                    return null;
                }
            }

            var issue = CheckInkCoverage(warped, tpl, questions);
            info = new TemplateAlignInfo("content-raw", inlierRatio, issue);
            if (Environment.GetEnvironmentVariable("NOVA_ALIGN_METRICS") == "1")
                info = new TemplateAlignInfo("content-raw", inlierRatio,
                    $"METRICS raw inliers={inliers}/{from.Count} score={score:0.000} edge={edgeScore:0.000} {(issue.Length > 0 ? issue : "")}");
            return warped;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 把已摆正到 A4 的答卷与方案底图做内容配准。
    /// 始终返回一张可继续切题的图（配准失败时是原图的副本）。
    /// </summary>
    public static Mat Align(Mat rectified, string templatePath, IReadOnlyList<ExamQuestion> questions,
        out TemplateAlignInfo info, int templateRotation = 0)
    {
        info = new TemplateAlignInfo("none", 0, "");
        if (rectified.Empty()) return rectified.Clone();
        if (!Enabled) return rectified.Clone();

        if (string.IsNullOrWhiteSpace(templatePath) || !File.Exists(templatePath))
            return rectified.Clone();

        using var templateRaw = Cv2.ImRead(templatePath, ImreadModes.Color);
        if (templateRaw.Empty()) return rectified.Clone();

        // 底图与答卷统一到同一分辨率后再比较（方案底图可能来自不同大小的扫描件）
        using var template = RotateMat(templateRaw, -templateRotation);
        using var tpl = new Mat();
        if (template.Width != rectified.Width || template.Height != rectified.Height)
            Cv2.Resize(template, tpl, rectified.Size(), 0, 0, InterpolationFlags.Area);
        else
            template.CopyTo(tpl);

        Mat result;
        var method = "none";
        var score = 0.0;
        var issue = "";

        var attempt = TryFeatureAlign(rectified, tpl, out var homography, out var inlierRatio, out var reason);
        if (attempt && homography is not null)
        {
            score = inlierRatio;
            var sane = IsSane(homography, rectified.Width, rectified.Height, out var why);
            using var candidate = Warp(rectified, homography);

            // 不迷信特征内点：实际 warp 一份候选，和原图比「谁更像方案底图」。
            // 只有确实更接近模板（或小幅修正且不变差）才采用，避免把本来正确的定位改坏。
            var before = ContentScore(rectified, tpl);
            var after = ContentScore(candidate, tpl);
            var accept = sane ? after >= before - 0.002 : after > before + 0.03;
            var (dx, dy, sc, rot) = Describe(homography, rectified.Width, rectified.Height);
            if (accept)
            {
                result = candidate.Clone();
                method = "content";
            }
            else
            {
                result = rectified.Clone();
                // 特征认为需要一次较大的修正，但修正后反而更不像模板：
                // 说明这一页的自动定位不可靠，标记出来让老师重点检查。
                if (Math.Abs(dx) > 0.04 || Math.Abs(dy) > 0.04
                    || Math.Abs(sc - 1) > 0.10 || Math.Abs(rot) > 3)
                    issue = "定位存疑：自动校准未能改善匹配";
            }

            if (Environment.GetEnvironmentVariable("NOVA_ALIGN_METRICS") == "1")
            {
                issue = $"METRICS align={(accept ? "ok" : "keep")} sane={(sane ? 1 : 0)}{(sane ? "" : ":" + why)} "
                        + $"before={before:0.000} after={after:0.000} dx={dx * 100:0.0}% dy={dy * 100:0.0}% sc={sc:0.000} rot={rot:0.0}";
            }
            homography.Dispose();
        }
        else
        {
            homography?.Dispose();
            result = rectified.Clone();
            score = inlierRatio;
            // 匹配不足本身不告警：空白面/印刷很少的页面很正常；由下面的笔迹校验兜底
            if (Environment.GetEnvironmentVariable("NOVA_ALIGN_METRICS") == "1" && reason.Length > 0)
                issue = "METRICS align=0 " + reason;
        }

        var coverageIssue = CheckInkCoverage(result, tpl, questions);
        if (coverageIssue.Length > 0)
            issue = issue.Length > 0 ? issue + "；" + coverageIssue : coverageIssue;

        // 最后用 ECC 在特征配准的基础上做一次「像素级微调」。只有确实更像模板才采用。
        var ecc = TryEccRefine(result, tpl, out _);
        if (ecc is not null)
        {
            var cur = ContentScore(result, tpl);
            var refined = ContentScore(ecc, tpl);
            if (refined > cur + 0.005)
            {
                result.Dispose();
                result = ecc;
                method = method == "content" ? "content+ecc" : "ecc";
                if (issue.StartsWith("定位存疑", StringComparison.Ordinal)) issue = "";
            }
            else
            {
                ecc.Dispose();
            }
        }

        info = new TemplateAlignInfo(method, score, issue);
        return result;
    }

    // ==================== 特征配准 ====================

    private static bool TryFeatureAlign(Mat image, Mat template, out Mat? homography,
        out double inlierRatio, out string reason)
    {
        homography = null;
        inlierRatio = 0;
        reason = "";
        try
        {
            var scale = Math.Min(1.0,
                (double)FeatureMaxSide / Math.Max(image.Width, image.Height));
            using var imgSmall = Resize(image, scale);
            using var tplSmall = Resize(template, scale);
            using var imgGray = ToGray(imgSmall);
            using var tplGray = ToGray(tplSmall);

            using var detector = CreateDetector();
            var isSift = detector is OpenCvSharp.Features2D.SIFT;

            KeyPoint[] kpImg;
            KeyPoint[] kpTpl;
            using var desImg = new Mat();
            using var desTpl = new Mat();
            detector.DetectAndCompute(imgGray, null, out kpImg, desImg);
            detector.DetectAndCompute(tplGray, null, out kpTpl, desTpl);

            {
                if (desImg.Empty() || desTpl.Empty() ||
                    kpImg.Length < 2 || kpTpl.Length < 2)
                {
                    reason = "特征点不足";
                    return false;
                }

                using var matcher = new BFMatcher(isSift ? NormTypes.L2 : NormTypes.Hamming, false);
                var knn = matcher.KnnMatch(desImg, desTpl, 2);

                var ratio = isSift ? 0.75 : 0.80;
                var src = new List<Point2d>();
                var dst = new List<Point2d>();
                foreach (var pair in knn)
                {
                    if (pair.Length != 2) continue;
                    if (pair[0].Distance >= ratio * pair[1].Distance) continue;
                    src.Add(new Point2d(kpImg[pair[0].QueryIdx].Pt.X, kpImg[pair[0].QueryIdx].Pt.Y));
                    dst.Add(new Point2d(kpTpl[pair[0].TrainIdx].Pt.X, kpTpl[pair[0].TrainIdx].Pt.Y));
                }
                if (src.Count < MinInliers)
                {
                    reason = $"匹配点不足（{src.Count}）";
                    return false;
                }

                using var mask = new Mat();
                var aff = Cv2.EstimateAffinePartial2D(InputArray.Create(src), InputArray.Create(dst),
                    mask, RobustEstimationAlgorithms.RANSAC, 3.0, 2000, 0.995, 10);
                if (aff is null || aff.Empty())
                {
                    reason = "相似变换估计失败";
                    return false;
                }

                // 统一成 3×3 单应，后面的校验/warp 共用一套代码
                var h = new Mat(3, 3, MatType.CV_64F, Scalar.All(0));
                using (var roi = new Mat(h, new OpenCvSharp.Rect(0, 0, 3, 2)))
                    aff.CopyTo(roi);
                aff.Dispose();
                h.At<double>(2, 0) = 0;
                h.At<double>(2, 1) = 0;
                h.At<double>(2, 2) = 1;

                var inliers = 0;
                for (var i = 0; i < src.Count; i++)
                {
                    if (!mask.Empty() && mask.At<byte>(i, 0) != 0) inliers++;
                }
                inlierRatio = inliers / (double)src.Count;
                if (inliers < MinInliers || inlierRatio < MinInlierRatio)
                {
                    h.Dispose();
                    reason = $"内点不足（{inliers}/{src.Count}）";
                    return false;
                }

                homography = h;
                return true;
            }
        }
        catch (Exception ex)
        {
            reason = ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>修正幅度必须是小范围微调，否则宁可保留原定位。</summary>
    private static bool IsSane(Mat h, int w, int hgt, out string why)
    {
        why = "";
        try
        {
            var corners = new[]
            {
                Map(h, 0, 0), Map(h, w, 0), Map(h, w, hgt), Map(h, 0, hgt),
            };
            var target = new[]
            {
                new Point2d(0, 0), new Point2d(w, 0), new Point2d(w, hgt), new Point2d(0, hgt),
            };

            var dx = ((corners[0].X - target[0].X) + (corners[1].X - target[1].X)
                    + (corners[2].X - target[2].X) + (corners[3].X - target[3].X)) / 4 / w;
            var dy = ((corners[0].Y - target[0].Y) + (corners[1].Y - target[1].Y)
                    + (corners[2].Y - target[2].Y) + (corners[3].Y - target[3].Y)) / 4 / hgt;

            var top = Len(corners[0], corners[1]) / w;
            var bottom = Len(corners[3], corners[2]) / w;
            var left = Len(corners[0], corners[3]) / hgt;
            var right = Len(corners[1], corners[2]) / hgt;
            var scale = (top + bottom + left + right) / 4;

            var rot = Math.Abs(Math.Atan2(corners[1].Y - corners[0].Y, corners[1].X - corners[0].X) * 180 / Math.PI);

            foreach (var c in corners)
            {
                if (c.X < -w * 0.5 || c.X > w * 1.5 || c.Y < -hgt * 0.5 || c.Y > hgt * 1.5)
                {
                    why = "角点越界";
                    return false;
                }
            }
            if (Math.Abs(dx) > MaxShiftRatio || Math.Abs(dy) > MaxShiftRatio)
            {
                why = $"平移 {dx * 100:0.0}% / {dy * 100:0.0}%";
                return false;
            }
            if (Math.Abs(scale - 1) > MaxScaleDeviation)
            {
                why = $"缩放 {scale * 100:0.0}%";
                return false;
            }
            if (rot > MaxRotationDeg)
            {
                why = $"旋转 {rot:0.0}°";
                return false;
            }
            return true;
        }
        catch
        {
            why = "单应不可用";
            return false;
        }
    }

    private static Point2d Map(Mat h, double x, double y)
    {
        var z = h.At<double>(2, 0) * x + h.At<double>(2, 1) * y + h.At<double>(2, 2);
        if (Math.Abs(z) < 1e-9) z = 1e-9;
        return new Point2d(
            (h.At<double>(0, 0) * x + h.At<double>(0, 1) * y + h.At<double>(0, 2)) / z,
            (h.At<double>(1, 0) * x + h.At<double>(1, 1) * y + h.At<double>(1, 2)) / z);
    }

    private static double Len(Point2d a, Point2d b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>把变换拆成「平移百分比 / 缩放 / 旋转度」，用于日志与门槛判断。</summary>
    private static (double Dx, double Dy, double Scale, double RotDeg) Describe(Mat h, int w, int hgt)
    {
        var c = new[]
        {
            Map(h, 0, 0), Map(h, w, 0), Map(h, w, hgt), Map(h, 0, hgt),
        };
        var dx = ((c[0].X + c[1].X + c[2].X + c[3].X) / 4 - w / 2.0) / w;
        var dy = ((c[0].Y + c[1].Y + c[2].Y + c[3].Y) / 4 - hgt / 2.0) / hgt;
        var top = Len(c[0], c[1]) / w;
        var bottom = Len(c[3], c[2]) / w;
        var left = Len(c[0], c[3]) / hgt;
        var right = Len(c[1], c[2]) / hgt;
        var scale = (top + bottom + left + right) / 4;
        var rot = Math.Atan2(c[1].Y - c[0].Y, c[1].X - c[0].X) * 180 / Math.PI;
        return (dx, dy, scale, rot);
    }

    // ==================== 笔迹覆盖校验 ====================

    /// <summary>
    /// 学生图与方案底图的差异≈手写笔迹。若差异像素有较大比例落在所有题框之外，
    /// 说明定位/题框可能没对上，给出「定位存疑」提示。
    /// </summary>
    private static string CheckInkCoverage(Mat aligned, Mat template, IReadOnlyList<ExamQuestion> questions)
    {
        if (questions.Count == 0) return "";
        try
        {
            var scale = Math.Min(1.0, (double)CheckMaxSide / Math.Max(aligned.Width, aligned.Height));
            using var a = Resize(aligned, scale);
            using var t = Resize(template, scale);

            using var grayA = ToGray(a);
            using var grayT = ToGray(t);

            // 学生笔迹 ≈ 学生图的墨迹 −（略微膨胀后的）模板墨迹。
            // 直接做整图差分会被印刷文字 1~2px 的错位淹没；先取自适应二值墨迹，再把模板墨迹
            // 膨胀几像素作为"已印刷区域"减掉，剩下的主要是学生新写上去的手写内容。
            using var inkA = AdaptiveInk(grayA);
            using var inkT = AdaptiveInk(grayT);
            using var probeKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
            using var tplDilated = new Mat();
            Cv2.Dilate(inkT, tplDilated, probeKernel, null, 1);
            using var onlyStudent = new Mat();
            Cv2.Subtract(inkA, tplDilated, onlyStudent);

            // 去掉残余的细碎噪点与印刷边缘
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            Cv2.MorphologyEx(onlyStudent, onlyStudent, MorphTypes.Open, kernel, null, 1);

            var total = Cv2.CountNonZero(onlyStudent);
            var area = (double)a.Width * a.Height;
            if (total < area * MinInkRatio) return "";    // 几乎没有手写差异，不判

            using var outside = new Mat(a.Size(), MatType.CV_8UC1, Scalar.Black);
            var boxArea = 0L;
            var ringArea = 0L;
            var margin = Math.Max(10, (int)Math.Round(a.Height * RingMarginRatio));
            foreach (var q in questions)
            {
                var b = q.Bbox.Length == 4 ? q.Bbox : [0, 0, 1, 1];
                var x1 = (int)Math.Round(b[0] * a.Width);
                var y1 = (int)Math.Round(b[1] * a.Height);
                var x2 = (int)Math.Round(b[2] * a.Width);
                var y2 = (int)Math.Round(b[3] * a.Height);
                x1 = Math.Clamp(x1, 0, a.Width - 1);
                y1 = Math.Clamp(y1, 0, a.Height - 1);
                x2 = Math.Clamp(x2, x1 + 1, a.Width);
                y2 = Math.Clamp(y2, y1 + 1, a.Height);

                // 只看题框四周一圈：既不会把页眉姓名当成"框外答案"，
                // 又能捕捉"答案写到框外面"的情况。
                var ex1 = Math.Max(0, x1 - margin);
                var ey1 = Math.Max(0, y1 - margin);
                var ex2 = Math.Min(a.Width, x2 + margin);
                var ey2 = Math.Min(a.Height, y2 + margin);
                Cv2.Rectangle(outside, new OpenCvSharp.Rect(ex1, ey1, ex2 - ex1, ey2 - ey1), Scalar.White, -1);
                Cv2.Rectangle(outside, new OpenCvSharp.Rect(x1, y1, x2 - x1, y2 - y1), Scalar.Black, -1);

                boxArea += (long)(x2 - x1) * (y2 - y1);
                ringArea += (long)(ex2 - ex1) * (ey2 - ey1) - (long)(x2 - x1) * (y2 - y1);
            }

            using var ringInkMat = new Mat();
            Cv2.BitwiseAnd(onlyStudent, outside, ringInkMat);
            var ringInk = Cv2.CountNonZero(ringInkMat);
            var pageArea = (double)a.Width * a.Height;

            var flag = ringInk > pageArea * MaxRingInkRatio
                       && ringInk > boxArea * MaxRingVsBoxRatio;

            if (Environment.GetEnvironmentVariable("NOVA_ALIGN_METRICS") == "1")
                return $"METRICS ring={ringInk} ringArea={ringArea} box={boxArea} total={total} page={pageArea:0}";
            if (flag)
                return $"答案有较多内容写在题框周围（{ringInk} 像素），定位可能不准";
            return "";
        }
        catch
        {
            return "";
        }
    }

    // ==================== 小工具 ====================

    /// <summary>SIFT 优先；不可用时回退 ORB（短文本/低配机器也能跑）。</summary>
    private static Feature2D CreateDetector()
    {
        try
        {
            return OpenCvSharp.Features2D.SIFT.Create(4000, 3, 0.008, 12, 1.6);
        }
        catch
        {
            return ORB.Create(4000);
        }
    }

    private static Mat Warp(Mat src, Mat homography)
    {
        var outp = new Mat();
        Cv2.WarpPerspective(src, outp, homography, src.Size(),
            InterpolationFlags.Linear, BorderTypes.Constant, Scalar.White);
        return outp;
    }

    /// <summary>
    /// 用 ECC（增强相关系数）做一次平移+旋转的微调。失败返回 null。
    /// 输入图必须已经大致对齐（特征配准/四角定位之后），否则 ECC 容易收敛到局部最优。
    /// </summary>
    private static Mat? TryEccRefine(Mat image, Mat template, out double cc)
    {
        cc = 0;
        try
        {
            const int maxSide = 700;
            var scale = Math.Min(1.0, (double)maxSide / Math.Max(image.Width, image.Height));
            using var a = Resize(image, scale);
            using var t = Resize(template, scale);
            using var ga = ToGray(a);
            using var gt = ToGray(t);
            using var ba = new Mat();
            using var bt = new Mat();
            Cv2.GaussianBlur(ga, ba, new Size(0, 0), 2.0);
            Cv2.GaussianBlur(gt, bt, new Size(0, 0), 2.0);

            using var warp = new Mat(2, 3, MatType.CV_32F, Scalar.All(0));
            warp.At<float>(0, 0) = 1;
            warp.At<float>(1, 1) = 1;

            var criteria = new TermCriteria(CriteriaTypes.Count | CriteriaTypes.Eps, 60, 1e-5);
            cc = Cv2.FindTransformECC(bt, ba, warp, MotionTypes.Euclidean, criteria, null, 5);

            var outp = new Mat();
            Cv2.WarpAffine(image, outp, warp, image.Size(),
                InterpolationFlags.Linear, BorderTypes.Constant, Scalar.White);
            return outp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 印刷内容与模板的相似度：灰度 → 强模糊 → 归一化相关。
    /// 强模糊让 1~2px 的残余错位不至于把分数打穿（Canny 细边缘对亚像素位移过于敏感），
    /// 同时印刷主体仍占主导，可用于比较"校正前后谁更像模板"。
    /// </summary>
    private static double ContentScore(Mat image, Mat template)
    {
        try
        {
            const int maxSide = 700;
            var scale = Math.Min(1.0, (double)maxSide / Math.Max(image.Width, image.Height));
            using var a = Resize(image, scale);
            using var t = Resize(template, scale);
            using var ga = ToGray(a);
            using var gt = ToGray(t);
            using var ba = new Mat();
            using var bt = new Mat();
            Cv2.GaussianBlur(ga, ba, new Size(0, 0), 3.0);
            Cv2.GaussianBlur(gt, bt, new Size(0, 0), 3.0);
            using var res = new Mat();
            Cv2.MatchTemplate(ba, bt, res, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(res, out _, out var max, out _, out _);
            return max;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 印刷结构相似度：Canny 边缘图 + 轻微膨胀后做归一化相关（容忍 1~2px 错位）。
    /// 方案底图可能来自另一位学生的已作答页，手写不同会拉低灰度相关；
    /// 但题框横线、题号与印刷文字的轮廓是稳定的，用它判断“位置是否真的对齐”。
    /// </summary>
    private static double EdgeScore(Mat image, Mat template)
    {
        try
        {
            const int maxSide = 700;
            var scale = Math.Min(1.0, (double)maxSide / Math.Max(image.Width, image.Height));
            using var a = Resize(image, scale);
            using var t = Resize(template, scale);
            using var ga = ToGray(a);
            using var gt = ToGray(t);
            using var ba = new Mat();
            using var bt = new Mat();
            Cv2.GaussianBlur(ga, ba, new Size(0, 0), 1.2);
            Cv2.GaussianBlur(gt, bt, new Size(0, 0), 1.2);
            using var ea = new Mat();
            using var et = new Mat();
            Cv2.Canny(ba, ea, 60, 160);
            Cv2.Canny(bt, et, 60, 160);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            Cv2.Dilate(ea, ea, kernel);
            Cv2.Dilate(et, et, kernel);
            using var res = new Mat();
            Cv2.MatchTemplate(ea, et, res, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(res, out _, out var max, out _, out _);
            return max;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>按 90° 步进旋转一张图（顺时针为正）；0 返回副本。调用方负责释放。</summary>
    internal static Mat RotateMat(Mat src, int deg)
    {
        var d = ((deg % 360) + 360) % 360;
        if (d == 0) return src.Clone();
        var dst = new Mat();
        Cv2.Rotate(src, dst, d switch
        {
            90 => RotateFlags.Rotate90Clockwise,
            180 => RotateFlags.Rotate180,
            _ => RotateFlags.Rotate90Counterclockwise,
        });
        return dst;
    }

    private static Mat Resize(Mat src, double scale)
    {
        if (scale >= 0.999) return src.Clone();
        var dst = new Mat();
        Cv2.Resize(src, dst,
            new Size(Math.Max(1, (int)Math.Round(src.Width * scale)),
                     Math.Max(1, (int)Math.Round(src.Height * scale))),
            0, 0, InterpolationFlags.Area);
        return dst;
    }

    private static Mat ToGray(Mat src)
    {
        if (src.Channels() == 1) return src.Clone();
        var gray = new Mat();
        Cv2.CvtColor(src, gray, ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    /// <summary>平场校正：除以大核模糊背景，把纸面整体明暗压平，只留下局部内容差异。</summary>
    private static Mat FlatField(Mat gray)
    {
        using var f = new Mat();
        gray.ConvertTo(f, MatType.CV_32F);
        using var bg = new Mat();
        Cv2.GaussianBlur(f, bg, new Size(0, 0), Math.Max(12, Math.Max(gray.Width, gray.Height) * 0.03));
        using var flat = new Mat();
        Cv2.Divide(f, bg, flat, 128.0);
        var outp = new Mat();
        flat.ConvertTo(outp, MatType.CV_8U);
        return outp;
    }

    /// <summary>自适应二值墨迹（黑字 = 白掩码），并对光照做平场预处理。</summary>
    private static Mat AdaptiveInk(Mat gray)
    {
        using var flat = FlatField(gray);
        var ink = new Mat();
        var block = Math.Max(21, (Math.Min(gray.Width, gray.Height) / 20) | 1);   // 奇数块
        Cv2.AdaptiveThreshold(flat, ink, 255, AdaptiveThresholdTypes.GaussianC,
            ThresholdTypes.BinaryInv, block, 12);
        return ink;
    }
}
