using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace Nova.Browser;

/// <summary>
/// 单题局部吸附的实验实现：整页配准之后，对每个题框再做一次小范围「印刷结构」平移匹配，
/// 把框吸到真正的题号/横线/边框上，并给出每题的可信度。
/// <para>
/// 为什么需要它：全局单应只能描述平面，纸张轻微弯曲或打印机缩放会让页底的题框偏几个像素；
/// 这些残余误差在整页分数上看不出来，但足以切掉一行手写答案。
/// </para>
/// <para>
/// 安全策略：只允许平移、位移上限 4% 页宽；匹配分数不足、或「移动后并不比原地更像模板」时保留原框。
/// 设 <c>NOVA_LOCAL_SNAP=0</c> 可关闭，用于 A/B 对比。
/// </para>
/// </summary>
public static class SmallExamLocalSnap
{
    /// <summary>局部吸附开关（默认开；NOVA_LOCAL_SNAP=0 关闭）。</summary>
    public static bool Enabled =>
        !string.Equals(Environment.GetEnvironmentVariable("NOVA_LOCAL_SNAP"), "0", StringComparison.OrdinalIgnoreCase);

    /// <summary>局部匹配的工作分辨率上限（长边）。</summary>
    private const int WorkMaxSide = 1200;

    /// <summary>模板块的长边上限；太大时匹配会变慢，缩小后仍保留足够结构。</summary>
    private const int PatchMaxSide = 340;

    /// <summary>搜索半径（相对工作页宽）：覆盖全局配准后的残余漂移。</summary>
    private const double SearchRatio = 0.030;

    /// <summary>允许吸附的最大位移（相对工作页宽）。</summary>
    private const double MaxShiftRatio = 0.040;

    /// <summary>边缘相关的最低采用分数。</summary>
    private const double MinScore = 0.28;

    /// <summary>移动超过 2px 时，best 至少要比原地高出的分数，避免吸到相邻题。</summary>
    private const double MinGain = 0.025;

    /// <summary>低于该置信度视为「题框存疑」，界面提示老师复核。</summary>
    public const double LowConfidence = 0.45;

    /// <summary>判定「匹配在别处明显更像」的最低相关分数（低于它当作正常手写/留白差异）。</summary>
    public const double SuspectScore = 0.50;

    /// <summary>判定「明显更像」的最小分数增益（避免把正常题框大面积误标成存疑）。</summary>
    public const double SuspectGain = 0.12;

    /// <summary>是否有足够证据说明题框可能切歪：模板在别处的匹配又强又明显优于原地。</summary>
    public static bool IsSuspicious(double score, double centerScore) =>
        score >= SuspectScore && score - centerScore >= SuspectGain;

    /// <summary>模板块边缘像素占比过低（几乎空白）时，不做判断，给中性置信度。</summary>
    private const double MinEdgeDensity = 0.004;

    /// <summary>
    /// 对一页的每个题框做局部吸附。
    /// 返回与 <paramref name="questions"/> 同序的结果；<see cref="QuestionSnapResult.Box"/> 是吸附后的归一化框。
    /// </summary>
    public static List<QuestionSnapResult> Snap(string templatePath, Mat aligned,
        IReadOnlyList<ExamQuestion> questions, int templateRotation = 0)
    {
        var results = new List<QuestionSnapResult>();
        if (!Enabled || aligned.Empty() || questions.Count == 0) return results;
        if (string.IsNullOrWhiteSpace(templatePath) || !File.Exists(templatePath)) return results;

        try
        {
            using var templateRaw = Cv2.ImRead(templatePath, ImreadModes.Color);
            if (templateRaw.Empty()) return results;
            // 底图只转了视角：转回正确方向后再和（同样是正确方向的）答卷比较
            using var templateUpright = SmallExamTemplateAligner.RotateMat(templateRaw, -templateRotation);
            using var template = new Mat();
            if (templateUpright.Width != aligned.Width || templateUpright.Height != aligned.Height)
                Cv2.Resize(templateUpright, template, aligned.Size(), 0, 0, InterpolationFlags.Area);
            else
                templateUpright.CopyTo(template);

            var scale = Math.Min(1.0, (double)WorkMaxSide / Math.Max(aligned.Width, aligned.Height));
            using var imgSmall = Resize(aligned, scale);
            using var tplSmall = Resize(template, scale);
            using var imgGray = ToGray(imgSmall);
            using var tplGray = ToGray(tplSmall);
            using var imgEdge = EdgeMap(imgGray);
            using var tplEdge = EdgeMap(tplGray);

            var workW = imgEdge.Width;
            var workH = imgEdge.Height;
            var searchPad = Math.Max(6, (int)Math.Round(workW * SearchRatio));
            var maxShift = Math.Max(6.0, workW * MaxShiftRatio);

            foreach (var q in questions)
            {
                var metric = new QuestionSnapResult
                {
                    Qid = q.Qid,
                    No = q.No,
                    Box = (double[])q.Bbox.Clone(),
                    Confidence = 0.5,
                    Note = "未处理",
                };
                results.Add(metric);
                if (q.Bbox.Length != 4) continue;

                var b = q.Bbox;
                var bx1 = (int)Math.Round(Math.Clamp(b[0], 0, 1) * workW);
                var by1 = (int)Math.Round(Math.Clamp(b[1], 0, 1) * workH);
                var bx2 = (int)Math.Round(Math.Clamp(b[2], 0, 1) * workW);
                var by2 = (int)Math.Round(Math.Clamp(b[3], 0, 1) * workH);
                bx1 = Math.Clamp(bx1, 0, workW - 2);
                by1 = Math.Clamp(by1, 0, workH - 2);
                bx2 = Math.Clamp(bx2, bx1 + 2, workW);
                by2 = Math.Clamp(by2, by1 + 2, workH);
                var boxW = bx2 - bx1;
                var boxH = by2 - by1;

                // 模板块比题框略大一圈，带上题号/边框等锚点；再在目标图里向四周搜索。
                var margin = Math.Max(3, (int)Math.Round(Math.Min(boxW, boxH) * 0.08));
                var px1 = Math.Max(0, bx1 - margin);
                var py1 = Math.Max(0, by1 - margin);
                var px2 = Math.Min(workW, bx2 + margin);
                var py2 = Math.Min(workH, by2 + margin);
                var patchW = px2 - px1;
                var patchH = py2 - py1;
                if (patchW < 12 || patchH < 12) continue;

                using var patch = new Mat(tplEdge, new OpenCvSharp.Rect(px1, py1, patchW, patchH));
                var edgeDensity = Cv2.CountNonZero(patch) / (double)(patchW * patchH);
                if (edgeDensity < MinEdgeDensity)
                {
                    // 题框里几乎全是空白，匹配没有意义；给中性分，不误报「存疑」。
                    metric.Confidence = 0.60;
                    metric.Note = "印刷内容少";
                    continue;
                }

                var sx1 = Math.Max(0, px1 - searchPad);
                var sy1 = Math.Max(0, py1 - searchPad);
                var sx2 = Math.Min(workW, px2 + searchPad);
                var sy2 = Math.Min(workH, py2 + searchPad);
                // 搜索窗被页面边界裁掉的那一侧，匹配必然贴边，不能当作「跑飞」。
                var clippedLeft = px1 - searchPad < 0;
                var clippedTop = py1 - searchPad < 0;
                var clippedRight = px2 + searchPad > workW;
                var clippedBottom = py2 + searchPad > workH;
                using var search = new Mat(imgEdge, new OpenCvSharp.Rect(sx1, sy1, sx2 - sx1, sy2 - sy1));

                // 大块模板缩到固定长边，匹配开销可控；搜索块按同一比例缩放，位移再还原。
                var ps = Math.Min(1.0, (double)PatchMaxSide / Math.Max(patchW, patchH));
                using var patchSmall = Resize(patch, ps);
                using var searchSmall = Resize(search, ps);
                if (patchSmall.Width > searchSmall.Width || patchSmall.Height > searchSmall.Height) continue;

                using var res = new Mat();
                Cv2.MatchTemplate(searchSmall, patchSmall, res, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(res, out _, out var bestScore, out _, out var bestLoc);

                var expX = (int)Math.Round((px1 - sx1) * ps);
                var expY = (int)Math.Round((py1 - sy1) * ps);
                expX = Math.Clamp(expX, 0, res.Cols - 1);
                expY = Math.Clamp(expY, 0, res.Rows - 1);
                var centerScore = res.At<float>(expY, expX);

                var dxWork = (bestLoc.X - expX) / ps;
                var dyWork = (bestLoc.Y - expY) / ps;
                var shift = Math.Sqrt(dxWork * dxWork + dyWork * dyWork);

                // 只有「最佳位置跑到搜索框边缘、且明显偏离原地」才算贴边失败。
                // 题框本身贴着页边时，搜索框会被裁掉，exp 就在边缘，不能误判。
                var atBorder =
                    (!clippedLeft && bestLoc.X <= 1 && expX > 2)
                    || (!clippedRight && bestLoc.X >= res.Cols - 2 && expX < res.Cols - 3)
                    || (!clippedTop && bestLoc.Y <= 1 && expY > 2)
                    || (!clippedBottom && bestLoc.Y >= res.Rows - 2 && expY < res.Rows - 3);

                var gain = bestScore - centerScore;
                // 大位移必须同时有更高的绝对分数，避免把某个弱匹配硬拽到相邻题上。
                var minScore = shift > searchPad * 0.6 ? 0.40 : MinScore;
                var applied = !atBorder
                              && bestScore >= minScore
                              && shift <= maxShift
                              && (shift <= 2 || gain >= MinGain);

                double confidence;
                var suspicious = false;
                if (shift <= 2)
                {
                    // 原地已经是最佳：绝对分数低往往是「模板/学生手写差异」，不是没对齐。
                    confidence = 0.80 + 0.15 * Clamp01((bestScore - 0.20) / 0.50);
                }
                else if (applied)
                {
                    // 吸附成功本身就说明框跟上了印刷结构，通常是可信的；
                    // 分数越高、增益越大越肯定，只有「勉强过线」时才留在偏低区间。
                    confidence = Clamp01(0.55 + gain * 1.4 + (bestScore - 0.25) * 0.5);
                    if (bestScore >= 0.55 && gain >= 0.08) confidence = Math.Max(confidence, 0.85);
                }
                else
                {
                    // 匹配「跑飞/超距」本身不是题框有问题的证据：模板里含别人的手写、
                    // 大块留白都会让匹配乱跑。只有模板在别处确实又强又明显更好时才提示存疑，
                    // 否则维持中性——阈值定高是为了避免把正常题框成片误标成黄色。
                    suspicious = IsSuspicious(bestScore, centerScore);
                    confidence = suspicious ? 0.30 : 0.52;
                }

                metric.Score = bestScore;
                metric.CenterScore = centerScore;
                metric.Dx = dxWork / scale;   // 还原到方案基准分辨率
                metric.Dy = dyWork / scale;
                metric.Confidence = confidence;
                metric.Applied = applied;
                metric.Note = atBorder
                    ? (suspicious ? "匹配跑到搜索边界，保留原框" : "页边搜索受限，维持原框")
                    : !applied
                        ? (suspicious ? "位移超限，保留原框" : "匹配不可靠，维持原框")
                        : shift <= 1 ? "已对齐"
                        : "已吸附";

                if (applied)
                {
                    var dx = dxWork / workW;
                    var dy = dyWork / workH;
                    metric.Box =
                    [
                        Math.Clamp(b[0] + dx, 0, 1),
                        Math.Clamp(b[1] + dy, 0, 1),
                        Math.Clamp(b[2] + dx, 0, 1),
                        Math.Clamp(b[3] + dy, 0, 1),
                    ];
                }
            }
        }
        catch
        {
            // 局部吸附失败不影响切题：调用方会继续使用原题框。
            results.Clear();
        }
        return results;
    }

    private static double Clamp01(double v) => Math.Clamp(v, 0, 1);

    /// <summary>印刷结构图：Canny 细边缘 + 3×3 膨胀，容忍 1~2px 的错位。</summary>
    private static Mat EdgeMap(Mat gray)
    {
        using var blur = new Mat();
        Cv2.GaussianBlur(gray, blur, new Size(0, 0), 1.2);
        var edges = new Mat();
        Cv2.Canny(blur, edges, 60, 160);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.Dilate(edges, edges, kernel);
        return edges;
    }

    private static Mat Resize(Mat src, double scale)
    {
        if (scale >= 0.999) return src.Clone();
        var outp = new Mat();
        Cv2.Resize(src, outp,
            new Size(Math.Max(1, (int)Math.Round(src.Width * scale)),
                     Math.Max(1, (int)Math.Round(src.Height * scale))),
            0, 0, InterpolationFlags.Area);
        return outp;
    }

    private static Mat ToGray(Mat src)
    {
        if (src.Channels() == 1) return src.Clone();
        var gray = new Mat();
        Cv2.CvtColor(src, gray, ColorConversionCodes.BGR2GRAY);
        return gray;
    }
}

/// <summary>一道题的局部吸附结果（持久化到 session.json，供界面与回归分析）。</summary>
public sealed class QuestionSnapResult
{
    public string Qid { get; set; } = "";
    public string No { get; set; } = "";
    /// <summary>吸附后的归一化题框；未吸附时与原框相同。</summary>
    public double[] Box { get; set; } = [];
    /// <summary>局部边缘相关分数（best）。</summary>
    public double Score { get; set; }
    /// <summary>原地（未移动）的边缘相关分数。</summary>
    public double CenterScore { get; set; }
    /// <summary>吸附位移（方案基准分辨率像素）。</summary>
    public double Dx { get; set; }
    public double Dy { get; set; }
    /// <summary>0~1；越低越需要老师复核。</summary>
    public double Confidence { get; set; }
    public bool Applied { get; set; }
    /// <summary>老师人工确认或微调过；重新整页切割时保留此框。</summary>
    public bool Manual { get; set; }
    public string Note { get; set; } = "";

    /// <summary>
    /// 是否存疑：置信度低，并且匹配确实在别处又强又明显更好。
    /// 后者用存下来的分数现算，所以旧场次也能按新标准重新判定，不必整页重切。
    /// </summary>
    [JsonIgnore]
    public bool Low => Confidence < SmallExamLocalSnap.LowConfidence
                       && SmallExamLocalSnap.IsSuspicious(Score, CenterScore);

    [JsonIgnore]
    public string Text => Manual
        ? $"{No}题 人工确认（{Note}）"
        : Applied
            ? $"{No}题 {Confidence * 100:0}%（移动 {Dx:0},{Dy:0}px）"
            : $"{No}题 {Confidence * 100:0}%（{Note}）";
}
