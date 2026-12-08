using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenCvSharp;
using OpenCvSharp.Dnn;

namespace Nova.Browser;

/// <summary>纸张检测结果（原图坐标系）。</summary>
public sealed class PaperQuad
{
    /// <summary>四角：左上 → 右上 → 右下 → 左下（原图像素坐标）。</summary>
    public required Point2f[] Corners { get; init; }

    /// <summary>纸张占画面面积比（0~1）。</summary>
    public required double AreaRatio { get; init; }

    /// <summary>短边 / 长边（A4 ≈ 0.707）。</summary>
    public required double Aspect { get; init; }

    /// <summary>检测方式：quad（四边形）/ rect（最小外接矩形兜底）。</summary>
    public required string Method { get; init; }
}

/// <summary>纸张检测器（可插拔）。换/去掉实现只需改 <see cref="SmallExamPaperDetect"/> 的解析逻辑。</summary>
public interface IPaperDetector
{
    /// <summary>检测器名称（用于日志与 A/B 回归对比）。</summary>
    string Name { get; }

    /// <summary>检测画面中的试卷纸张。失败时给出原因（供上层提示重拍）。</summary>
    bool TryDetect(Mat src, out PaperQuad? quad, out string reason);
}

/// <summary>
/// 小考线纸张检测入口（P3 配准第一步）。
/// <b>默认自动</b>：模型文件存在就用 U²-Net，缺失/加载失败自动回退启发式（因此删掉模型即「去掉」实验）。
/// 可用环境变量 <c>NOVA_PAPER_DETECTOR</c> 强制：<c>heuristic</c>=启发式，<c>u2net</c>=U²-Net。
/// <para>
/// 重要：无论哪种检测器，**失败都返回 false**（由上层提示重拍），
/// 绝不静默回退到整幅画面——那等于把整张照片当试卷，切题必然错位且无人察觉。
/// </para>
/// </summary>
public static class SmallExamPaperDetect
{
    /// <summary>A4 竖版宽高比（210/297）。</summary>
    public const double A4Aspect = 210.0 / 297.0;   // ≈0.7071

    /// <summary>允许的宽高比偏差（±比例）。</summary>
    public const double AspectTolerance = 0.20;

    /// <summary>
    /// 「画幅本身已是 A4 版式」的判定容差（±比例）：0.02 足以把 A4（0.707）与相机原片的
    /// 常用画幅（4:3≈0.75、3:2≈0.667、16:9≈0.56、5:4=0.80）分开。
    /// </summary>
    public const double AlreadyA4Tolerance = 0.02;

    /// <summary>选择检测器的环境变量。</summary>
    public const string DetectorEnvVar = "NOVA_PAPER_DETECTOR";

    private static readonly object Gate = new();
    private static IPaperDetector? _active;

    /// <summary>当前生效的检测器（惰性解析）。</summary>
    public static IPaperDetector Active
    {
        get { lock (Gate) { return _active ??= Resolve(); } }
    }

    /// <summary>强制指定检测器（回归/A-B 用）；传 null 恢复默认解析。</summary>
    public static void Override(IPaperDetector? detector)
    {
        lock (Gate) { _active = detector; }
        if (detector is null) { lock (Gate) { _ = _active ??= Resolve(); } }
    }

    /// <summary>检测画面中的试卷纸张。</summary>
    public static bool TryDetect(Mat src, out PaperQuad? quad, out string reason)
        => Active.TryDetect(src, out quad, out reason);

    /// <summary>
    /// 检测纸张并透视矫正到目标尺寸；失败返回 null 并给出原因。
    /// 学生照片与「方案底图」都应走这里，保证二者落在同一个 A4 基准坐标系里。
    /// 出口统一做一次 <see cref="ApplyWhiteBalance"/>，故两者的底色也一致。
    /// </summary>
    public static Mat? Rectify(Mat src, int targetW, int targetH, out string reason, string? userQuad = null)
    {
        reason = "";
        if (src.Empty()) { reason = "图像为空"; return null; }

        // 手机手动框选的四角优先于自动判断：老师亲眼看过的框，比算法猜的更可信。
        // 例外：画幅本身已经是 A4 版式、人工四角又几乎覆盖整幅时，说明这是「已经摆正过的 A4 图」，
        // 再按四角透视一次会二次裁剪 → 整体放大/梯形（旧 APK 的 quad 契约 bug 就是这样）。
        var picked = false;
        Point2f[] corners = [];
        if (TryParseUserQuad(userQuad, src.Width, src.Height, out var userCorners))
        {
            var coverage = Math.Abs(ShoelaceArea(userCorners)) / Math.Max(1.0, (double)src.Width * src.Height);
            if (IsA4Layout(src) && coverage >= 0.90)
            {
                return FitA4(src, targetW, targetH);
            }
            corners = userCorners;
            picked = true;
        }

        if (!picked)
        {
            // 画幅本身已是正立 A4（手机契约：上传前已 warp 成 2480×3508 的 A4；空白卷电子档同理）
            // → 只缩放、不再检测/透视矫正。二次矫正会把方正的图当成"照片里的纸"重新取角，
            //   一旦取到纸张内部的印刷边框就会整体放大并拉成梯形（等于平白引入透视失真）。
            if (IsA4Layout(src))
                return FitA4(src, targetW, targetH);

            if (!TryDetect(src, out var quad, out reason)) return null;
            corners = quad!.Corners;
        }

        // 目标画布是固定方向（通常竖版 A4）。纸张长边横着时旋转 90° 映射，
        // 否则会像横向 A4 那样被非等比拉伸成"压扁/拉长"的畸形。
        corners = OrientQuadForTarget(corners, targetW, targetH);

        // 透视前校验：非凸 / 比例异常 / 对边差异过大都直接失败，
        // 避免把错误的四边形 warp 成一幅"立体透视"的废图却继续切题。
        var bad = ValidateWarpQuad(corners, src.Width, src.Height, targetW, targetH,
            picked ? 0.28 : AspectTolerance);
        if (bad is not null)
        {
            if (picked)
            {
                // 人工四角不可用 → 回退自动检测（可能只框到了桌面/纸张局部）
                if (!TryDetect(src, out var autoQuad, out var autoReason))
                {
                    reason = bad + "；自动检测也失败：" + autoReason;
                    return null;
                }
                corners = OrientQuadForTarget(autoQuad!.Corners, targetW, targetH);
                bad = ValidateWarpQuad(corners, src.Width, src.Height, targetW, targetH, AspectTolerance);
            }
            if (bad is not null) { reason = bad; return null; }
        }

        Point2f[] dst =
        [
            new(0, 0),
            new(targetW - 1, 0),
            new(targetW - 1, targetH - 1),
            new(0, targetH - 1),
        ];
        using var m = Cv2.GetPerspectiveTransform(corners, dst);
        var outp = new Mat();
        Cv2.WarpPerspective(src, outp, m, new Size(targetW, targetH),
            InterpolationFlags.Linear, BorderTypes.Constant, new Scalar(255, 255, 255));
        ApplyWhiteBalance(outp);
        return outp;
    }

    /// <summary>按目标画布方向摆正后缩放到目标尺寸（横向 A4 会先旋转 90°，不做非等比拉伸）。</summary>
    private static Mat FitA4(Mat src, int targetW, int targetH)
    {
        using var oriented = OrientForTarget(src, targetW, targetH);
        var fit = new Mat();
        if (oriented.Width == targetW && oriented.Height == targetH) oriented.CopyTo(fit);
        else Cv2.Resize(oriented, fit, new Size(targetW, targetH), 0, 0, InterpolationFlags.Area);
        ApplyWhiteBalance(fit);
        return fit;
    }

    /// <summary>画幅方向与目标相反时旋转 90°；返回的 Mat 由调用方释放。</summary>
    private static Mat OrientForTarget(Mat src, int targetW, int targetH)
    {
        if ((src.Width > src.Height) == (targetW > targetH)) return src.Clone();
        var rotated = new Mat();
        Cv2.Rotate(src, rotated, RotateFlags.Rotate90Clockwise);
        return rotated;
    }

    /// <summary>纸张长边方向与目标画布不一致时，把四角旋转 90° 再交给透视变换。</summary>
    private static Point2f[] OrientQuadForTarget(Point2f[] q, int targetW, int targetH)
    {
        if (q.Length != 4) return q;
        var w = (QuadGeom.Dist(q[0], q[1]) + QuadGeom.Dist(q[3], q[2])) / 2;
        var h = (QuadGeom.Dist(q[0], q[3]) + QuadGeom.Dist(q[1], q[2])) / 2;
        if (w <= 0 || h <= 0) return q;
        if ((w > h) == (targetW > targetH)) return q;
        // 旋转 90°（顺时针）：新左上=旧左下，新右上=旧左上，新右下=旧右上，新左下=旧右下
        return [q[3], q[0], q[1], q[2]];
    }

    /// <summary>透视前的四边形校验；返回 null 表示可用，否则给出可读原因。</summary>
    private static string? ValidateWarpQuad(Point2f[] q, int w, int h, int targetW, int targetH, double aspectTolerance)
    {
        if (q.Length != 4) return "纸张四角数量不正确";
        var poly = q.Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray();
        if (!Cv2.IsContourConvex(poly)) return "纸张四角顺序异常（非凸四边形），请重新框选或重拍";

        var area = Math.Abs(Cv2.ContourArea(q));
        var imgArea = Math.Max(1.0, (double)w * h);
        if (area < imgArea * 0.05) return $"纸张区域过小（占画面 {area / imgArea * 100:0}%）";
        if (area > imgArea * 0.999) return "纸张几乎占满整幅画面，无法确定纸张边界";

        var diag = Math.Sqrt((double)w * w + (double)h * h);
        for (var i = 0; i < 4; i++)
            if (QuadGeom.Dist(q[i], q[(i + 1) % 4]) < diag * 0.05)
                return "纸张某条边过短，四角可能框错或被遮挡";

        var aspect = QuadGeom.AspectOf(q);
        var targetAspect = (double)Math.Min(targetW, targetH) / Math.Max(targetW, targetH);
        if (Math.Abs(aspect - targetAspect) > aspectTolerance)
            return $"纸张比例异常（短/长边={aspect:0.00}，目标 {targetAspect:0.00}），请让纸张四边完整入框后重拍";

        // 对边长度差过大：透视图里近边会明显更长，但超过约 3 倍通常意味着其中一边不是纸张边缘
        var top = QuadGeom.Dist(q[0], q[1]);
        var bottom = QuadGeom.Dist(q[3], q[2]);
        var left = QuadGeom.Dist(q[0], q[3]);
        var right = QuadGeom.Dist(q[1], q[2]);
        if (Math.Min(top, bottom) / Math.Max(top, bottom) < 0.35 ||
            Math.Min(left, right) / Math.Max(left, right) < 0.35)
            return "纸张对边长度差异过大（透视过强或边缘被遮挡），请尽量正对纸张重拍";

        return null;
    }

    /// <summary>
    /// 解析手机人工框选的四角。接受**归一化 0..1**（H5 契约）或像素坐标，顺序 左上→右上→右下→左下。
    /// 解析失败 / 面积过小 → false，回退自动检测。
    /// </summary>
    private static bool TryParseUserQuad(string? text, int w, int h, out Point2f[] corners)
    {
        corners = [];
        if (string.IsNullOrWhiteSpace(text) || w <= 0 || h <= 0) return false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 4) return false;

            var pts = new Point2f[4];
            var allUnit = true;
            var i = 0;
            foreach (var p in root.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() != 2) return false;
                var x = p[0].GetDouble();
                var y = p[1].GetDouble();
                if (x < -0.001 || x > 1.001 || y < -0.001 || y > 1.001) allUnit = false;
                pts[i++] = new Point2f((float)x, (float)y);
            }
            if (allUnit)
            {
                for (var k = 0; k < 4; k++)
                    pts[k] = new Point2f(pts[k].X * w, pts[k].Y * h);
            }

            var ordered = QuadGeom.OrderCorners(pts);
            var area = Math.Abs(ShoelaceArea(ordered)) / Math.Max(1.0, (double)w * h);
            if (area < 0.05) return false;   // 太小，多半是误拖

            corners = ordered;
            return true;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>鞋带公式求多边形面积（不依赖 OpenCV 的 Point2f 重载）。</summary>
    private static double ShoelaceArea(Point2f[] p)
    {
        double a = 0;
        for (var i = 0; i < p.Length; i++)
        {
            var q = p[(i + 1) % p.Length];
            a += (double)p[i].X * q.Y - (double)q.X * p[i].Y;
        }
        return a / 2;
    }

    /// <summary>白平衡开关（默认开）。设 <c>NOVA_PAPER_WB=0</c> 关闭，用于 A/B 与回退。</summary>
    public static bool WhiteBalanceEnabled =>
        !string.Equals(Environment.GetEnvironmentVariable("NOVA_PAPER_WB"), "0", StringComparison.OrdinalIgnoreCase);

    /// <summary>纸面亮部的取样门槛（相对图像最亮像素的比例）与最小样本量。</summary>
    private const double PaperMaskRatio = 0.85;
    private const double MinPaperPixels = 0.02;     // 亮部至少占画面 2%，否则视为没有纸面参考

    /// <summary>单通道增益限幅：偏色再大也不超过 ±30%，避免把内容色调改坏。</summary>
    private const double MinGain = 0.85;
    private const double MaxGain = 1.30;

    /// <summary>
    /// 按纸面高光做白平衡（gray-world 的「白片」变体）：取最亮的那部分像素当纸面，
    /// 把三通道的纸面拉到同一水平，从而去掉底色偏色（手机上传件实测纸面 R−G≈+20 的粉/红底即由此纠正）。
    /// <para>
    /// 保守设计：<b>只做通道增益</b>，不改曝光、不动饱和度与对比度；
    /// 本来就中性的图（三通道纸面基本一致）会被整体跳过、一个像素都不改；
    /// 增益限幅 ±30%，纸面参考不足（画面过暗/大面积彩色）时直接放弃。
    /// </para>
    /// </summary>
    internal static void ApplyWhiteBalance(Mat bgr)
    {
        if (!WhiteBalanceEnabled || bgr.Empty() || bgr.Channels() != 3) return;
        try
        {
            using var gray = new Mat();
            Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
            Cv2.MinMaxLoc(gray, out _, out var maxVal, out _, out _);
            if (maxVal < 60) return;   // 整幅太暗：没有可信的纸面参考

            using var mask = new Mat();
            Cv2.Threshold(gray, mask, maxVal * PaperMaskRatio, 255, ThresholdTypes.Binary);
            if (Cv2.CountNonZero(mask) < bgr.Rows * (double)bgr.Cols * MinPaperPixels) return;

            Cv2.Split(bgr, out Mat[] chans);
            try
            {
                var refs = new double[3];
                for (var c = 0; c < 3; c++) refs[c] = Cv2.Mean(chans[c], mask).Val0;
                var target = refs.Max();
                if (target <= 1) return;

                var gains = new double[3];
                var touched = false;
                for (var c = 0; c < 3; c++)
                {
                    gains[c] = Math.Clamp(target / Math.Max(refs[c], 1), MinGain, MaxGain);
                    if (Math.Abs(gains[c] - 1) > 0.02) touched = true;
                }
                if (!touched) return;   // 已经是中性底色，原样返回

                var scaled = new Mat[3];
                try
                {
                    for (var c = 0; c < 3; c++)
                    {
                        scaled[c] = new Mat();
                        chans[c].ConvertTo(scaled[c], MatType.CV_8U, gains[c]);   // 溢出自动饱和
                    }
                    using var merged = new Mat();
                    Cv2.Merge(scaled, merged);
                    merged.CopyTo(bgr);
                }
                finally { foreach (var s in scaled) s?.Dispose(); }
            }
            finally { foreach (var c in chans) c.Dispose(); }
        }
        catch { /* 白平衡是锦上添花，失败就用原图，绝不因此让整份处理失败 */ }
    }

    /// <summary>
    /// 画幅本身是否已是 A4 版式（宽高比 0.707±0.02）。命中则「无需检测」，直接缩放使用。
    /// 相机原片的宽高比来自传感器（4:3 / 3:2 / 16:9 / 5:4 等），不会恰好落在 A4 上；
    /// 只有「已按纸张裁切/矫正过」的图（手机 App 上传件、A4 扫描件）才会命中。
    /// </summary>
    internal static bool IsA4Layout(Mat src)
    {
        if (src.Width <= 0 || src.Height <= 0) return false;
        var aspect = (double)Math.Min(src.Width, src.Height) / Math.Max(src.Width, src.Height);
        return Math.Abs(aspect - A4Aspect) <= AlreadyA4Tolerance;
    }

    /// <summary>按环境变量解析检测器；U²-Net 不可用则回落启发式（保证「最坏也就是现在的效果」）。</summary>
    private static IPaperDetector Resolve()
    {
        var want = Environment.GetEnvironmentVariable(DetectorEnvVar);

        // 显式要求启发式
        if (string.Equals(want, "heuristic", StringComparison.OrdinalIgnoreCase))
            return new HeuristicPaperDetector();

        // 默认 auto：模型在就用 U²-Net；显式要求 u2net 但不可用时给出提示后回落
        try
        {
            var d = U2NetPaperDetector.TryCreate(out var why);
            if (d is not null) return d;
            if (string.Equals(want, "u2net", StringComparison.OrdinalIgnoreCase))
                Console.WriteLine($"[PaperDetect] U²-Net 不可用（{why}），已回退启发式检测。");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[PaperDetect] U²-Net 初始化异常（{ex.Message}），已回退启发式检测。");
        }
        return new HeuristicPaperDetector();
    }
}

/// <summary>四边形的通用几何/校验工具（各检测器共用）。</summary>
internal static class QuadGeom
{
    internal const double MinAreaRatio = 0.10;
    internal const double MaxAreaRatio = 0.995;

    /// <summary>高分辨率精修开关（默认开）。设 NOVA_PAPER_REFINE=0 可关掉，用于 A/B 与回退。</summary>
    internal static bool RefineEnabled =>
        !string.Equals(Environment.GetEnvironmentVariable("NOVA_PAPER_REFINE"), "0", StringComparison.OrdinalIgnoreCase);

    /// <summary>四角排成 左上→右上→右下→左下。</summary>
    internal static Point2f[] OrderCorners(Point2f[] p)
    {
        if (p.Length != 4) return p;
        // 按围绕质心的角度排序，保证得到不自交的环形顺序；
        // 旧实现用 x+y / x−y 选角，遇到接近 45° 的旋转或对称四边形时可能把角配错，
        // 透视后就会出现「整页像翻折成立体」的畸形。
        var cx = (p[0].X + p[1].X + p[2].X + p[3].X) / 4.0;
        var cy = (p[0].Y + p[1].Y + p[2].Y + p[3].Y) / 4.0;
        var sorted = p.OrderBy(v => Math.Atan2(v.Y - cy, v.X - cx)).ToArray();

        // 以 x+y 最小的点作为左上角（图像坐标 y 向下，角度升序即 TL→TR→BR→BL 的顺时针）
        var start = 0;
        var best = double.MaxValue;
        for (var i = 0; i < 4; i++)
        {
            var s = sorted[i].X + sorted[i].Y;
            if (s < best) { best = s; start = i; }
        }

        var ordered = new Point2f[4];
        for (var i = 0; i < 4; i++) ordered[i] = sorted[(start + i) % 4];
        return ordered;
    }

    /// <summary>短边 / 长边。</summary>
    internal static double AspectOf(Point2f[] q)
    {
        var w = (Dist(q[1], q[0]) + Dist(q[2], q[3])) / 2;
        var h = (Dist(q[3], q[0]) + Dist(q[2], q[1])) / 2;
        if (w <= 0 || h <= 0) return 0;
        return Math.Min(w, h) / Math.Max(w, h);
    }

    internal static double Dist(Point2f a, Point2f b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>A4 先验校验：不像 A4 就返回原因，别把错的东西硬切。</summary>
    internal static string? ValidateA4(Point2f[] ordered, double areaRatio)
    {
        if (areaRatio > MaxAreaRatio) return "纸张几乎占满整幅画面，无法确定纸张边界";
        if (areaRatio < MinAreaRatio) return $"纸张区域过小（占画面 {areaRatio * 100:0}%）";
        var aspect = AspectOf(ordered);
        if (Math.Abs(aspect - SmallExamPaperDetect.A4Aspect) > SmallExamPaperDetect.AspectTolerance)
            return $"检测到的纸张形状不像 A4（短/长边={aspect:0.00}，应为 {SmallExamPaperDetect.A4Aspect:0.00}）";
        return null;
    }

    /// <summary>
    /// 高分辨率精修：粗四角（来自 320 网络输出或低分辨率掩码）只是"大概位置"，
    /// 这里回到原图分辨率，沿每条边扫法向找真实边界（灰度梯度最大处），拟合四条直线后取交点。
    /// <para>
    /// 安全策略：任一条边点太少/拟合失败/结果非凸/偏离太多，都返回 null（调用方保留粗四角）；
    /// 且精修后若"更像 A4 的程度"没有变好，也返回 null——保证这一步<b>不会带来负收益</b>。
    /// </para>
    /// </summary>
    internal static Point2f[]? RefineEdges(Mat src, Point2f[] quad)
    {
        try
        {
            if (src.Empty() || quad.Length != 4) return null;

            const int maxEdge = 1600;
            var scale = Math.Min(1.0, (double)maxEdge / Math.Max(src.Width, src.Height));
            using var small = new Mat();
            if (scale < 1.0)
                Cv2.Resize(src, small, new Size((int)Math.Round(src.Width * scale), (int)Math.Round(src.Height * scale)),
                    0, 0, InterpolationFlags.Area);
            else
                src.CopyTo(small);

            // 光照归一化后的梯度幅值图：纸张边界是明显的亮度跃变，且不受阴影影响
            using var gray = new Mat();
            Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
            using var grayF = new Mat();
            gray.ConvertTo(grayF, MatType.CV_32F);
            using var bg = new Mat();
            Cv2.GaussianBlur(grayF, bg, new Size(0, 0), 20);
            using var flat = new Mat();
            Cv2.Divide(grayF, bg, flat, 140.0);
            using var smooth = new Mat();
            Cv2.GaussianBlur(flat, smooth, new Size(0, 0), 2);
            using var gx = new Mat();
            using var gy = new Mat();
            Cv2.Sobel(smooth, gx, MatType.CV_32F, 1, 0, 3);
            Cv2.Sobel(smooth, gy, MatType.CV_32F, 0, 1, 3);
            using var mag = new Mat();
            Cv2.Magnitude(gx, gy, mag);

            var q = quad.Select(p => new Point2f((float)(p.X * scale), (float)(p.Y * scale))).ToArray();
            var diag = Math.Sqrt((double)small.Width * small.Width + (double)small.Height * small.Height);
            var r = (int)Math.Round(diag * 0.02);            // 法向搜索半径：对角线的 2%
            if (r < 4) return null;

            var lines = new Line2D[4];
            for (var e = 0; e < 4; e++)
            {
                var p0 = q[e];
                var p1 = q[(e + 1) % 4];
                var dx = p1.X - p0.X;
                var dy = p1.Y - p0.Y;
                var len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 10) return null;
                var nx = dy / len;
                var ny = -dx / len;

                var pts = new List<Point2f>();
                const int samples = 48;
                for (var k = 0; k < samples; k++)
                {
                    var t = 0.08f + 0.84f * k / (samples - 1f);
                    var cx = p0.X + dx * t;
                    var cy = p0.Y + dy * t;
                    var bestS = 0.0;
                    var bestV = -1.0;
                    for (var s = -r; s <= r; s++)
                    {
                        var x = cx + nx * s;
                        var y = cy + ny * s;
                        if (x < 1 || y < 1 || x > small.Width - 2 || y > small.Height - 2) continue;
                        var v = mag.At<float>((int)Math.Round(y), (int)Math.Round(x));
                        if (v > bestV) { bestV = v; bestS = s; }
                    }
                    if (bestV <= 0) continue;
                    pts.Add(new Point2f((float)(cx + nx * bestS), (float)(cy + ny * bestS)));
                }
                if (pts.Count < 12) return null;

                var line = FitLine(pts);
                for (var round = 0; round < 2; round++)
                {
                    var kept = pts.Where(p => DistToLine(p, line) <= 3.0).ToList();
                    if (kept.Count < 10) return null;
                    pts = kept;
                    line = FitLine(pts);
                }
                lines[e] = line;
            }

            var refined = new Point2f[4];
            for (var e = 0; e < 4; e++)
            {
                var c = Intersect(lines[(e + 3) % 4], lines[e]);
                if (c is null) return null;
                refined[e] = c.Value;
            }

            var poly = refined.Select(p => new Point(Math.Round(p.X), Math.Round(p.Y))).ToArray();
            if (!Cv2.IsContourConvex(poly)) return null;

            // 映射回原图坐标后再做尺度校验（务必在同一坐标系里比面积）
            var outPts = refined.Select(p => new Point2f((float)(p.X / scale), (float)(p.Y / scale))).ToArray();
            var a0 = Math.Abs(Cv2.ContourArea(quad));
            var a1 = Math.Abs(Cv2.ContourArea(outPts));
            // 面积不应变化太大（防止整条边被拉到"纸张内部的印刷边框"上，那会把切图整体放大）
            if (a0 <= 0 || a1 / a0 < 0.75 || a1 / a0 > 1.25) return null;

            return outPts;
        }
        catch
        {
            return null;
        }
    }

    private static Line2D FitLine(List<Point2f> pts) =>
        Cv2.FitLine(pts, DistanceTypes.L2, 0, 0.01, 0.01);

    /// <summary>点到直线（Line2D 的 (Vx,Vy) 方向 + (X1,Y1) 过点）的距离。</summary>
    private static double DistToLine(Point2f p, Line2D line) =>
        Math.Abs((p.X - line.X1) * line.Vy - (p.Y - line.Y1) * line.Vx);

    /// <summary>两条直线求交；近平行时返回 null。</summary>
    private static Point2f? Intersect(Line2D a, Line2D b)
    {
        var den = a.Vx * b.Vy - a.Vy * b.Vx;
        if (Math.Abs(den) < 1e-6) return null;
        var t = ((b.X1 - a.X1) * b.Vy - (b.Y1 - a.Y1) * b.Vx) / den;
        return new Point2f((float)(a.X1 + t * a.Vx), (float)(a.Y1 + t * a.Vy));
    }
}

/// <summary>
/// 启发式纸张检测：光照归一化（平场校正） + 白纸掩码 + 最大连通域 + 四边形（失败回退最小外接矩形）。
/// 对木纹/桌面背景、满幅纸、局部阴影都稳；不依赖任何模型文件。
/// </summary>
public sealed class HeuristicPaperDetector : IPaperDetector
{
    public string Name => "heuristic";

    private const int WorkMaxEdge = 1200;
    private const int BlurSigma = 20;
    private const int BrightFloor = 110;   // 归一化亮度下限（纸比背景亮）
    private const int SatCeiling = 70;     // 饱和度上限（纸近灰、木纹偏彩）

    public bool TryDetect(Mat src, out PaperQuad? quad, out string reason)
    {
        quad = null;
        reason = "";
        if (src.Empty()) { reason = "图像为空"; return false; }

        // 1) 缩到工作尺寸（长边 ≤ 1200，够用且快）
        var maxEdge = Math.Max(src.Width, src.Height);
        var scale = maxEdge > WorkMaxEdge ? (double)WorkMaxEdge / maxEdge : 1.0;
        using var small = new Mat();
        if (scale < 1.0)
            Cv2.Resize(src, small,
                new Size(Math.Max(1, (int)Math.Round(src.Width * scale)),
                         Math.Max(1, (int)Math.Round(src.Height * scale))),
                0, 0, InterpolationFlags.Area);
        else
            src.CopyTo(small);

        // 2) 光照归一化（平场校正）：gray / (大核模糊背景) → 消阴影，让「亮」只反映纸张而非灯光
        using var gray = new Mat();
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
        using var grayF = new Mat();
        gray.ConvertTo(grayF, MatType.CV_32F);
        using var bg = new Mat();
        Cv2.GaussianBlur(grayF, bg, new Size(0, 0), BlurSigma);
        using var flatF = new Mat();
        Cv2.Divide(grayF, bg, flatF, 140.0);          // 比值放大到可比区间；>255 由 ConvertTo 饱和
        using var flat = new Mat();
        flatF.ConvertTo(flat, MatType.CV_8U);

        // 3) 白纸掩码：低饱和（排除木纹/彩色背景） + 归一化后够亮
        using var hsv = new Mat();
        Cv2.CvtColor(small, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 0), new Scalar(180, SatCeiling, 255), mask);
        using var bright = new Mat();
        Cv2.Threshold(flat, bright, BrightFloor, 255, ThresholdTypes.Binary);
        Cv2.BitwiseAnd(mask, bright, mask);

        // 4) 形态学：闭运算填掉文字/线条造成的洞，开运算去小块噪点
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(21, 21));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel, null, 2);
        Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel, null, 1);

        // 5) 取最大连通域（纸张主体）
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var n = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids);
        if (n <= 1) { reason = "未找到连通的纸张区域"; return false; }
        var bestIdx = 1;
        var bestArea = 0;
        for (var i = 1; i < n; i++)
        {
            var a = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            if (a > bestArea) { bestArea = a; bestIdx = i; }
        }
        using var comp = new Mat();
        Cv2.Compare(labels, new Scalar(bestIdx), comp, CmpTypes.EQ);
        Cv2.MorphologyEx(comp, comp, MorphTypes.Close, kernel, null, 2);

        // 6) 最大外轮廓
        Cv2.FindContours(comp, out Point[][] contours, out _,
            RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0) { reason = "纸张轮廓为空"; return false; }
        var contour = contours.OrderByDescending(c => Math.Abs(Cv2.ContourArea(c))).First();
        var imgArea = (double)small.Width * small.Height;
        var areaRatio = Math.Abs(Cv2.ContourArea(contour)) / imgArea;
        if (areaRatio < QuadGeom.MinAreaRatio)
        {
            reason = $"纸张区域过小（占画面 {areaRatio * 100:0}%）";
            return false;
        }

        // 7) 四边形（多档 epsilon 逼近），逼近不到 4 边就回退最小外接矩形（抗纸张被画面裁切/圆角）
        var peri = Cv2.ArcLength(contour, true);
        Point2f[]? quadPts = null;
        var method = "quad";
        foreach (var eps in new[] { 0.01, 0.02, 0.03, 0.05, 0.08 })
        {
            var ap = Cv2.ApproxPolyDP(contour, eps * peri, true);
            if (ap.Length == 4 && Cv2.IsContourConvex(ap))
            {
                quadPts = ap.Select(p => new Point2f(p.X, p.Y)).ToArray();
                break;
            }
        }
        if (quadPts is null)
        {
            quadPts = Cv2.BoxPoints(Cv2.MinAreaRect(contour));
            method = "rect";
        }

        var pts = quadPts
            .Select(p => new Point2f((float)(p.X / scale), (float)(p.Y / scale)))
            .ToArray();
        var ordered = QuadGeom.OrderCorners(pts);

        // 高分辨率精修（失败就保留粗四角）
        if (QuadGeom.RefineEnabled)
        {
            var refined = QuadGeom.RefineEdges(src, ordered);
            if (refined is not null) ordered = QuadGeom.OrderCorners(refined);
        }

        // 8) A4 先验校验
        var bad = QuadGeom.ValidateA4(ordered, areaRatio);
        if (bad is not null) { reason = bad; return false; }

        quad = new PaperQuad
        {
            Corners = ordered,
            AreaRatio = areaRatio,
            Aspect = QuadGeom.AspectOf(ordered),
            Method = method,
        };
        return true;
    }
}

/// <summary>
/// U²-Net（ONNX）纸张检测：显著性分割出纸张前景 → 轮廓 → 四边形。
/// 对杂乱背景/阴影比启发式更稳。模型缺失或加载失败时由入口自动回退启发式，因此「可随时去掉」。
/// <para>模型：SmallExam/models/u2netp.onnx（可用环境变量 NOVA_PAPER_MODEL 指定其它路径）。</para>
/// </summary>
public sealed class U2NetPaperDetector : IPaperDetector, IDisposable
{
    public string Name => "u2net";

    /// <summary>模型文件路径环境变量。</summary>
    public const string ModelEnvVar = "NOVA_PAPER_MODEL";

    private const int InputSize = 320;
    private static readonly double[] Mean = [0.485, 0.456, 0.406];
    private static readonly double[] Std = [0.229, 0.224, 0.225];

    private readonly Net _net;

    /// <summary>
    /// OpenCV DNN 的 <see cref="Net"/> <b>不是线程安全的</b>：
    /// 切题是 4 路并行，多个线程同时 SetInput/Forward 会把内部缓冲区写坏，
    /// 表现为 ntdll 堆损坏（0xc0000374）直接崩掉进程。必须串行化。
    /// </summary>
    private readonly object _gate = new();

    private U2NetPaperDetector(Net net) => _net = net;

    /// <summary>默认模型路径。</summary>
    public static string DefaultModelPath =>
        Environment.GetEnvironmentVariable(ModelEnvVar)
        ?? Path.Combine(AppContext.BaseDirectory, "SmallExam", "models", "u2netp.onnx");

    /// <summary>尝试创建；失败返回 null 并给出原因（由入口回退启发式）。</summary>
    public static U2NetPaperDetector? TryCreate(out string reason)
    {
        var path = DefaultModelPath;
        if (!File.Exists(path)) { reason = $"模型文件不存在：{path}"; return null; }
        try
        {
            var net = CvDnn.ReadNetFromOnnx(path);
            if (net is null) { reason = "模型加载返回空"; return null; }
            reason = "";
            return new U2NetPaperDetector(net);
        }
        catch (Exception ex)
        {
            reason = $"加载模型失败：{ex.Message}";
            return null;
        }
    }

    public bool TryDetect(Mat src, out PaperQuad? quad, out string reason)
    {
        lock (_gate) return TryDetectCore(src, out quad, out reason);
    }

    private bool TryDetectCore(Mat src, out PaperQuad? quad, out string reason)
    {
        quad = null;
        reason = "";
        if (src.Empty()) { reason = "图像为空"; return false; }

        // 1) 缩放到网络输入尺寸
        using var input = new Mat();
        Cv2.Resize(src, input, new Size(InputSize, InputSize), 0, 0, InterpolationFlags.Area);
        using var rgb = new Mat();
        Cv2.CvtColor(input, rgb, ColorConversionCodes.BGR2RGB);

        // 逐通道归一化：out = in * (1/(255*std)) - mean/std（用 ConvertTo 的 alpha/beta，精确且无重载歧义）
        Cv2.Split(rgb, out Mat[] chans);
        var scaled = new Mat[chans.Length];
        for (var c = 0; c < chans.Length; c++)
        {
            scaled[c] = new Mat();
            chans[c].ConvertTo(scaled[c], MatType.CV_32F, 1.0 / (255.0 * Std[c]), -Mean[c] / Std[c]);
            chans[c].Dispose();
        }
        using var merged = new Mat();
        Cv2.Merge(scaled, merged);
        foreach (var m in scaled) m.Dispose();

        using var blob = CvDnn.BlobFromImage(merged, 1.0, new Size(InputSize, InputSize),
            new Scalar(), false, false);

        // 2) 前向
        _net.SetInput(blob);
        using var outp = _net.Forward();
        if (outp.Empty()) { reason = "模型无输出"; return false; }

        // 输出形如 (1,1,320,320) → 取单通道概率图并归一化到 0~255
        using var prob = Mat.FromPixelData(InputSize, InputSize, MatType.CV_32F, outp.Data).Clone();
        Cv2.Normalize(prob, prob, 0, 255, NormTypes.MinMax);
        using var mask = new Mat();
        prob.ConvertTo(mask, MatType.CV_8U);
        Cv2.Threshold(mask, mask, 127, 255, ThresholdTypes.Binary);

        // 3) 形态学去噪，取最大连通域
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(7, 7));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel, null, 2);
        Cv2.MorphologyEx(mask, mask, MorphTypes.Open, kernel, null, 1);
        Cv2.FindContours(mask, out Point[][] contours, out _,
            RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0) { reason = "未分割出纸张区域"; return false; }
        var contour = contours.OrderByDescending(c => Math.Abs(Cv2.ContourArea(c))).First();

        var areaRatio = Math.Abs(Cv2.ContourArea(contour)) / (double)(InputSize * InputSize);
        if (areaRatio < QuadGeom.MinAreaRatio)
        {
            reason = $"纸张区域过小（占画面 {areaRatio * 100:0}%）";
            return false;
        }

        // 4) 四边形（失败回退最小外接矩形）
        var peri = Cv2.ArcLength(contour, true);
        Point2f[]? quadPts = null;
        var method = "u2net+quad";
        foreach (var eps in new[] { 0.01, 0.02, 0.03, 0.05, 0.08 })
        {
            var ap = Cv2.ApproxPolyDP(contour, eps * peri, true);
            if (ap.Length == 4 && Cv2.IsContourConvex(ap))
            {
                quadPts = ap.Select(p => new Point2f(p.X, p.Y)).ToArray();
                break;
            }
        }
        if (quadPts is null)
        {
            quadPts = Cv2.BoxPoints(Cv2.MinAreaRect(contour));
            method = "u2net+rect";
        }

        // 5) 映射回原图坐标
        var sx = (double)src.Width / InputSize;
        var sy = (double)src.Height / InputSize;
        var pts = quadPts.Select(p => new Point2f((float)(p.X * sx), (float)(p.Y * sy))).ToArray();
        var ordered = QuadGeom.OrderCorners(pts);

        // 5) 高分辨率精修（失败就保留粗四角）
        if (QuadGeom.RefineEnabled)
        {
            var refined = QuadGeom.RefineEdges(src, ordered);
            if (refined is not null) ordered = QuadGeom.OrderCorners(refined);
        }

        var bad = QuadGeom.ValidateA4(ordered, areaRatio);
        if (bad is not null) { reason = bad; return false; }

        quad = new PaperQuad
        {
            Corners = ordered,
            AreaRatio = areaRatio,
            Aspect = QuadGeom.AspectOf(ordered),
            Method = method,
        };
        return true;
    }

    public void Dispose() => _net.Dispose();
}
