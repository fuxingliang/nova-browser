using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Nova.Browser.Desktop;

/// <summary>窗口抓图与窗口枚举（只读，不发送任何键鼠输入）。</summary>
public static class DesktopCapture
{
    public static IntPtr GetForegroundWindow() => GetForegroundWindowNative();

    public static (int X, int Y) VirtualScreenOrigin()
        => (GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN));

    public static bool IsUsableWindow(IntPtr hwnd, int minW = 200, int minH = 150)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return false;
        if (!GetWindowRect(hwnd, out var r)) return false;
        return r.Right - r.Left >= minW && r.Bottom - r.Top >= minH;
    }

    public static string TitleOf(IntPtr hwnd)
    {
        try
        {
            var sb = new StringBuilder(512);
            GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }
        catch { return ""; }
    }

    /// <summary>找不到之前记住的窗口时，取最上层一个非排除的可见窗口。</summary>
    public static IntPtr FindFallbackWindow(ISet<IntPtr> exclude, IntPtr preferred = default)
    {
        if (IsUsableWindow(preferred, 120, 80) && !exclude.Contains(preferred)) return preferred;
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (exclude.Contains(hwnd)) return true;
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            var cls = new StringBuilder(128);
            GetClassName(hwnd, cls, cls.Capacity);
            var cn = cls.ToString();
            if (cn is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Windows.UI.Core.CoreWindow") return true;
            if (!GetWindowRect(hwnd, out var r)) return true;
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (w < 320 || h < 200) return true;
            var title = TitleOf(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;
            found = hwnd;
            return false;   // EnumWindows 从上到下（Z 序）
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>抓取一个窗口的当前屏幕画面（CopyFromScreen）；长边超过 maxLongEdge 时等比缩小后返回 PNG。</summary>
    public static DesktopScreenFrame? CaptureWindow(IntPtr hwnd, int maxLongEdge = 1600)
    {
        try
        {
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return null;
            if (!GetWindowRect(hwnd, out var r)) return null;
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (w < 80 || h < 60) return null;

            using var full = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(full))
                g.CopyFromScreen(r.Left, r.Top, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);

            double scale = Math.Min(1.0, (double)maxLongEdge / Math.Max(w, h));
            int fw = Math.Max(16, (int)Math.Round(w * scale));
            int fh = Math.Max(16, (int)Math.Round(h * scale));
            Bitmap target = full;
            Bitmap? scaled = null;
            if (scale < 0.999)
            {
                scaled = new Bitmap(fw, fh, PixelFormat.Format24bppRgb);
                using var g2 = Graphics.FromImage(scaled);
                g2.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g2.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g2.DrawImage(full, 0, 0, fw, fh);
                target = scaled;
            }
            using var ms = new MemoryStream();
            target.Save(ms, ImageFormat.Png);
            scaled?.Dispose();
            return new DesktopScreenFrame
            {
                Png = ms.ToArray(),
                Width = fw,
                Height = fh,
                PhysicalWidth = w,
                PhysicalHeight = h,
                ScreenX = r.Left,
                ScreenY = r.Top,
                WindowHandle = hwnd,
                WindowTitle = TitleOf(hwnd),
            };
        }
        catch
        {
            return null;
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")] private static extern IntPtr GetForegroundWindowNative();
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
}
