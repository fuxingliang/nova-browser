using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nova.Browser;
using OpenCvSharp;

namespace CutRegression;

/// <summary>
/// 「拍照 → 切割」回归/验收工具。
///
/// 用法：
///   dotnet run --project tests\CutRegression -- "G:\test picture"
///   dotnet run --project tests\CutRegression -- "G:\test picture" -robust
///   dotnet run --project tests\CutRegression -- "G:\test picture" -cuts "G:\out"
///   dotnet run --project tests\CutRegression -- "G:\test picture" -detector u2net   # A/B 对比启发式 vs U²-Net
///
/// -detector：heuristic（默认）或 u2net；u2net 需设 NOVA_PAPER_MODEL 指向 u2netp.onnx。
/// 高分辨率精修默认开启，设 NOVA_PAPER_REFINE=0 可关闭（用于 A/B 对比）。
/// -cuts：跑完整条链路（纸张检测 → 透视矫正到 A4）并把所有页拼成一张总览图 + 逐页输出，
///        用于直接肉眼验收「切题质量」，无需进界面。
/// </summary>
internal static class Program
{
    private static readonly Size Preview = new(620, 877);      // A4 缩略尺度
    private const int PlanW = 2480, PlanH = 3508;              // A4 @300dpi（与产品一致）
    private const int Cols = 6;                                // 总览图列数
    private const int TileH = 260;                             // 总览图每格高度

    private static int Main(string[] args)
    {
        // 参数： [目录] [输出目录] [-robust] [-cuts] [-detector heuristic|u2net]
        string? dirArg = null, outArg = null, detArg = null;
        var flags = new HashSet<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "-detector" && i + 1 < args.Length) detArg = args[++i];
            else if (a.StartsWith('-')) flags.Add(a);
            else if (dirArg is null) dirArg = a;
            else if (outArg is null) outArg = a;
        }

        var dir = dirArg ?? @"G:\test picture";
        var outDir = outArg ?? Path.Combine(Path.GetTempPath(), "nova_cut_preview");
        var robust = flags.Contains("-robust");
        var cuts = flags.Contains("-cuts");
        if (!Directory.Exists(dir)) { Console.WriteLine($"目录不存在：{dir}"); return 1; }

        // 选择检测器（A/B 实验）
        if (string.Equals(detArg, "u2net", StringComparison.OrdinalIgnoreCase))
        {
            var d = U2NetPaperDetector.TryCreate(out var why);
            if (d is null) { Console.WriteLine($"U²-Net 不可用：{why}"); return 1; }
            SmallExamPaperDetect.Override(d);
        }
        else
        {
            SmallExamPaperDetect.Override(new HeuristicPaperDetector());
        }

        var files = Directory.GetFiles(dir)
            .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f).ToList();

        Console.WriteLine($"图片目录：{dir}（{files.Count} 张）");
        Console.WriteLine($"检测器：{SmallExamPaperDetect.Active.Name}     A4 期望宽高比 = {SmallExamPaperDetect.A4Aspect:0.000}\n");
        Console.WriteLine($"{"文件",-34}{"结果",-8}{"方式",-8}{"占画面",-10}{"宽高比",-9}{"偏差",-8}");

        var ok = 0; var fail = 0;
        foreach (var f in files)
        {
            using var img = Read(f);
            if (img.Empty()) { Console.WriteLine($"{Name(f),-34}读取失败"); continue; }
            if (!SmallExamPaperDetect.TryDetect(img, out var q, out var reason))
            {
                fail++;
                Console.WriteLine($"{Name(f),-34}{"FAIL",-8}{reason}");
                continue;
            }
            ok++;
            var err = Math.Abs(q!.Aspect - SmallExamPaperDetect.A4Aspect) / SmallExamPaperDetect.A4Aspect;
            Console.WriteLine($"{Name(f),-34}{"OK",-8}{q.Method,-8}{q.AreaRatio * 100,-10:0.0}{q.Aspect,-9:0.000}{err * 100,-8:0.0}%");
        }
        Console.WriteLine($"\n==== 检出 {ok} / {ok + fail} ====");

        if (robust) RunRobust(files);
        if (cuts) RunCuts(files, outDir);
        if (flags.Contains("-parallel")) RunParallel(files);
        if (flags.Contains("-selfcheck")) RunSelfCheck();
        return fail == 0 ? 0 : 2;
    }

    // ==================== 自检（不依赖样本图） ====================

    /// <summary>合成图自检：横向 A4、90° 旋转、已校正 A4 + 覆盖整幅的人工四角。</summary>
    private static void RunSelfCheck()
    {
        Console.WriteLine("\n########## 自检：方向与几何 ##########");
        var bad = 0;

        void Check(string name, Mat? mat, string why)
        {
            var ok = mat is not null && mat.Width == PlanW && mat.Height == PlanH;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL"),-6}{name}{(ok ? "" : "  " + why)}");
            if (!ok) bad++;
            mat?.Dispose();
        }

        // 合成一张「棕色桌面 + 白色竖版 A4 纸」（3:4 画幅，纸约占 70%）
        // 桌面用高饱和色，确保启发式检测的「低饱和白纸」掩码能把背景排除掉。
        using var photo = new Mat(1600, 1200, MatType.CV_8UC3, new Scalar(60, 90, 140));
        Cv2.Rectangle(photo, new Rect(100, 100, 1000, 1400), new Scalar(245, 245, 245), -1);
        for (var i = 0; i < 12; i++)
            Cv2.Line(photo, new Point(180, 260 + i * 90), new Point(1000, 260 + i * 90),
                new Scalar(40, 40, 40), 3);

        Check("竖拍 A4 → 矫正", SmallExamPaperDetect.Rectify(photo, PlanW, PlanH, out var why1), why1);

        using (var rotated = new Mat())
        {
            Cv2.Rotate(photo, rotated, RotateFlags.Rotate90Clockwise);
            Check("横拍（旋转 90°）→ 矫正", SmallExamPaperDetect.Rectify(rotated, PlanW, PlanH, out var why2), why2);
        }

        // 已校正的 A4 图 + 几乎覆盖整幅的人工四角：必须直接采用，不能二次透视
        using var a4 = new Mat(PlanH, PlanW, MatType.CV_8UC3, new Scalar(245, 245, 245));
        for (var i = 0; i < 12; i++)
            Cv2.Line(a4, new Point(160, 300 + i * 260), new Point(PlanW - 160, 300 + i * 260),
                new Scalar(40, 40, 40), 4);
        const string fullQuad = "[[0.005,0.005],[0.995,0.005],[0.995,0.995],[0.005,0.995]]";
        Check("已 A4 + 覆盖整幅 quad → 不二次透视",
            SmallExamPaperDetect.Rectify(a4, PlanW, PlanH, out var why3, fullQuad), why3);

        // 横向 A4（3508×2480）必须旋转 90°，不能被压扁成 2480×3508
        using (var a4Landscape = new Mat())
        {
            Cv2.Rotate(a4, a4Landscape, RotateFlags.Rotate90Clockwise);
            Check("横向 A4 画幅 → 旋转后矫正",
                SmallExamPaperDetect.Rectify(a4Landscape, PlanW, PlanH, out var why5), why5);
        }

        // 真正非凸的人工四角（一点在内部）→ 校验失败后自动回退到检测，仍应得到正常页面
        const string concaveQuad = "[[0.10,0.10],[0.90,0.10],[0.50,0.50],[0.10,0.90]]";
        Check("非凸人工四角 → 自动回退",
            SmallExamPaperDetect.Rectify(photo, PlanW, PlanH, out var why4, concaveQuad), why4);

        Console.WriteLine(bad == 0 ? "自检全部通过。" : $"自检失败 {bad} 项。");
    }

    // ==================== 并发回归 ====================

    /// <summary>
    /// 与「重新切割试卷」同一并发度（4 路）同时跑 Rectify，重复 3 轮。
    /// 用于验证检测器（尤其 U²-Net 的 OpenCvSharp DNN Net）是线程安全的 ——
    /// 曾经并发调用同一个 Net 会把原生堆写坏，进程直接崩（0xc0000374）。
    /// </summary>
    private static void RunParallel(List<string> files)
    {
        Console.WriteLine("\n########## 并发回归（4 路 × 3 轮）##########");
        var ok = 0;
        for (var round = 1; round <= 3; round++)
        {
            var roundOk = 0;
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 4 }, f =>
            {
                using var img = Read(f);
                if (img.Empty()) return;
                using var rect = SmallExamPaperDetect.Rectify(img, PlanW, PlanH, out _);
                if (rect is not null) Interlocked.Increment(ref roundOk);
            });
            ok += roundOk;
            Console.WriteLine($"  第 {round} 轮完成：{roundOk}/{files.Count}");
        }
        Console.WriteLine($"  合计成功 {ok} 次，无崩溃。");
    }

    // ==================== 切题质量预览 ====================

    private static void RunCuts(List<string> files, string outDir)
    {
        var pageDir = Path.Combine(outDir, "pages");
        Directory.CreateDirectory(pageDir);
        Console.WriteLine($"\n########## 切题质量预览 → {outDir} ##########");

        var tiles = new List<Mat>();
        var failed = new List<string>();
        foreach (var f in files)
        {
            using var img = Read(f);
            if (img.Empty()) continue;
            using var rect = SmallExamPaperDetect.Rectify(img, PlanW, PlanH, out _);
            if (rect is null) { failed.Add(Name(f)); continue; }

            // 逐页整页输出（原分辨率，可放大核对）
            SaveJpg(rect, Path.Combine(pageDir, Name(f)));
            // 总览缩略图
            tiles.Add(Thumb(rect));
        }
        SaveGrid(tiles, Path.Combine(outDir, "all_pages.jpg"), Cols);
        foreach (var t in tiles) t.Dispose();

        Console.WriteLine($"  已输出总览图：{Path.Combine(outDir, "all_pages.jpg")}");
        Console.WriteLine($"  已输出逐页矫正图：{pageDir}（{tiles.Count} 页，可放大核对）");
        if (failed.Count > 0) Console.WriteLine($"  [未识别] {string.Join("、", failed)}");
    }

    /// <summary>整页缩放为总览格。</summary>
    private static Mat Thumb(Mat rect)
    {
        var small = new Mat();
        Cv2.Resize(rect, small, new Size(Preview.Width, Preview.Height), 0, 0, InterpolationFlags.Area);
        var s = (double)TileH / small.Height;
        var t = new Mat();
        Cv2.Resize(small, t, new Size((int)(small.Width * s), TileH), 0, 0, InterpolationFlags.Area);
        small.Dispose();
        Cv2.CopyMakeBorder(t, t, 2, 2, 2, 2, BorderTypes.Constant, new Scalar(160, 160, 160));
        return t;
    }

    /// <summary>拼成 Cols 列的总览网格。</summary>
    private static void SaveGrid(List<Mat> tiles, string path, int cols)
    {
        if (tiles.Count == 0) return;
        var rows = (int)Math.Ceiling(tiles.Count / (double)cols);
        var th = tiles[0].Rows; var tw = tiles[0].Cols;
        using var canvas = new Mat(rows * th, cols * tw, MatType.CV_8UC3, new Scalar(255, 255, 255));
        for (var i = 0; i < tiles.Count; i++)
        {
            var r = i / cols; var c = i % cols;
            var roi = new Rect(c * tw, r * th, tw, th);
            using var dst = new Mat(canvas, roi);
            if (tiles[i].Rows == th && tiles[i].Cols == tw) tiles[i].CopyTo(dst);
            else
            {
                var fit = new Mat();
                Cv2.Resize(tiles[i], fit, new Size(tw, th), 0, 0, InterpolationFlags.Area);
                fit.CopyTo(dst);
                fit.Dispose();
            }
        }
        SaveJpg(canvas, path);
    }

    // ==================== 压力测试 ====================

    private static void RunRobust(List<string> files)
    {
        Console.WriteLine("\n########## 压力测试（人为扰动） ##########");
        var samples = files.Take(6).ToList();
        var cases = new (string Name, Func<Mat, Mat> Fn)[]
        {
            ("原图", m => m.Clone()),
            ("旋+8°", m => Rotate(m, 8)),
            ("旋-12°", m => Rotate(m, -12)),
            ("旋+25°", m => Rotate(m, 25)),
            ("旋+40°", m => Rotate(m, 40)),
            ("底缺12%", m => Crop(m, 0.12, true)),
            ("右缺12%", m => Crop(m, 0.12, false)),
            ("强阴影", Shadow),
            ("1/3分辨率", m => Scale(m, 1.0 / 3)),
        };
        Console.Write($"{"样本",-26}");
        foreach (var c in cases) Console.Write($"{c.Name,-12}");
        Console.WriteLine();
        foreach (var f in samples)
        {
            using var img = Read(f);
            Console.Write($"{Name(f).Substring(0, Math.Min(24, Name(f).Length)),-26}");
            foreach (var c in cases)
            {
                try
                {
                    using var m = c.Fn(img);
                    if (!SmallExamPaperDetect.TryDetect(m, out var q, out _)) { Console.Write($"{"FAIL",-12}"); continue; }
                    var err = Math.Abs(q!.Aspect - SmallExamPaperDetect.A4Aspect) / SmallExamPaperDetect.A4Aspect;
                    Console.Write($"{(err <= 0.12 ? "OK" : $"偏{err * 100:0}%"),-12}");
                }
                catch { Console.Write($"{"异常",-12}"); }
            }
            Console.WriteLine();
        }
    }

    // ==================== 基础工具 ====================

    private static Mat Read(string path) => Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);

    private static string Name(string path) => Path.GetFileName(path);

    private static void SaveJpg(Mat img, string path)
    {
        Cv2.ImEncode(".jpg", img, out var buf, new ImageEncodingParam(ImwriteFlags.JpegQuality, 88));
        File.WriteAllBytes(path, buf);
    }

    private static Mat Rotate(Mat src, double deg)
    {
        var c = new Point2f(src.Width / 2f, src.Height / 2f);
        using var m = Cv2.GetRotationMatrix2D(c, deg, 1.0);
        var dst = new Mat();
        Cv2.WarpAffine(src, dst, m, new Size(src.Width, src.Height), InterpolationFlags.Linear, BorderTypes.Replicate);
        return dst;
    }

    private static Mat Crop(Mat src, double frac, bool bottom)
    {
        var h = bottom ? Math.Max(1, (int)(src.Height * (1 - frac))) : src.Height;
        var w = bottom ? src.Width : Math.Max(1, (int)(src.Width * (1 - frac)));
        return new Mat(src, new Rect(0, 0, w, h)).Clone();
    }

    private static Mat Scale(Mat src, double k)
    {
        var dst = new Mat();
        Cv2.Resize(src, dst, new Size(Math.Max(1, (int)(src.Width * k)), Math.Max(1, (int)(src.Height * k))),
            0, 0, InterpolationFlags.Area);
        return dst;
    }

    /// <summary>左暗右亮的水平光照梯度（模拟阴影）。</summary>
    private static Mat Shadow(Mat src)
    {
        using var ramp = new Mat(1, 2, MatType.CV_8UC1);
        ramp.Set(0, 0, (byte)255);
        ramp.Set(0, 1, (byte)110);
        using var row = new Mat();
        Cv2.Resize(ramp, row, new Size(src.Width, 1), 0, 0, InterpolationFlags.Linear);
        using var grad = new Mat();
        Cv2.Resize(row, grad, new Size(src.Width, src.Height), 0, 0, InterpolationFlags.Linear);
        using var grad3 = new Mat();
        Cv2.CvtColor(grad, grad3, ColorConversionCodes.GRAY2BGR);
        var dst = new Mat();
        Cv2.Multiply(src, grad3, dst, 1.0 / 255);
        return dst;
    }
}
