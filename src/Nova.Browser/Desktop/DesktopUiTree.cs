using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace Nova.Browser.Desktop;

/// <summary>采集窗口的 UIA 控件并生成编号叠加图（不做任何点击/输入）。</summary>
public static class DesktopUiTree
{
    private const int MaxCandidates = 40;

    private static readonly HashSet<string> AllowedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "MenuItem", "TabItem", "CheckBox", "RadioButton", "Hyperlink", "SplitButton", "ListItem", "TreeItem", "DataItem",
    };

    private static readonly HashSet<string> SkipNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "最小化", "最大化", "还原", "关闭", "Minimize", "Maximize", "Restore", "Close", "系统", "System",
    };

    /// <summary>枚举窗口内可见、可点的控件；Id 从 1 开始，Rect 为模型画布坐标，ScreenRect 为屏幕物理坐标。</summary>
    public static List<DesktopCandidate> Collect(IntPtr hwnd, DesktopScreenFrame frame)
    {
        var raw = new List<(string Name, string Type, DesktopRect Screen, string AutoId)>();
        if (hwnd == IntPtr.Zero || frame.Width <= 0 || frame.Height <= 0) return [];

        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null) return [];
            var cond = new PropertyCondition(AutomationElement.IsControlElementProperty, true);
            var all = root.FindAll(TreeScope.Descendants, cond);
            foreach (AutomationElement el in all)
            {
                try
                {
                    if (el.Current.IsOffscreen || !el.Current.IsEnabled) continue;
                    var type = el.Current.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "";
                    if (!AllowedTypes.Contains(type)) continue;
                    var rawName = (el.Current.Name ?? "").Trim().Replace("\r", " ").Replace("\n", " ");
                    var help = "";
                    try { help = (el.Current.HelpText ?? "").Trim().Replace("\r", " ").Replace("\n", " "); } catch { }
                    // WPF 工具栏图标按钮的 Name 往往只是图标字形（私用区字符，如 \uE72B），真正的含义在 ToolTip→HelpText 里
                    var name = rawName;
                    var readable = Regex.IsMatch(rawName, @"[\u4e00-\u9fffA-Za-z0-9]");
                    if ((!readable || name.Length == 0) && help.Length > 0) name = help;
                    if (name.Length == 0 || name.Length > 40) continue;
                    if (!Regex.IsMatch(name, @"[\u4e00-\u9fffA-Za-z0-9]")) continue; // 仍是纯图标/乱码：没有语义名，跳过
                    if (SkipNames.Contains(name)) continue;
                    var r = el.Current.BoundingRectangle;
                    if (r.IsEmpty || r.Width < 14 || r.Height < 12) continue;
                    if (r.Width > 900 || r.Height > 300) continue;

                    // 落在截图窗口范围内（物理像素）
                    double x = r.X, y = r.Y;
                    if (x < frame.ScreenX + 1 || y < frame.ScreenY + 1) continue;
                    if (x + r.Width > frame.ScreenX + frame.PhysicalWidth - 1) continue;
                    if (y + r.Height > frame.ScreenY + frame.PhysicalHeight - 1) continue;
                    if (r.Width * r.Height < 180) continue;
                    raw.Add((name, type, new DesktopRect(x, y, r.Width, r.Height), el.Current.AutomationId ?? ""));
                }
                catch { /* 单个控件属性读取失败忽略 */ }
            }
        }
        catch
        {
            return [];
        }

        var dedup = raw.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Screen.W * x.Screen.H).First())
            .OrderByDescending(r => ScoreCandidate(r.Name, r.Type, r.Screen))
            .Take(MaxCandidates)
            .OrderBy(r => r.Screen.Y).ThenBy(r => r.Screen.X)
            .ToList();

        var list = new List<DesktopCandidate>();
        var id = 1;
        foreach (var r in dedup)
        {
            var canvas = new DesktopRect(
                (r.Screen.X - frame.ScreenX) * frame.ScaleX,
                (r.Screen.Y - frame.ScreenY) * frame.ScaleY,
                r.Screen.W * frame.ScaleX,
                r.Screen.H * frame.ScaleY);
            list.Add(new DesktopCandidate
            {
                Id = id++,
                Name = r.Name,
                Type = r.Type,
                AutomationId = r.AutoId,
                ScreenRect = r.Screen,
                Rect = canvas,
            });
        }
        return list;

        static int ScoreCandidate(string name, string type, DesktopRect rect)
        {
            int score = 0;
            if (Regex.IsMatch(name, @"[\u4e00-\u9fffA-Za-z0-9]")) score += 24;
            // 带快捷键提示的名称（如「刷新 (F5)」）往往 11~24 字，不能因此被网页内容挤出候选
            if (name.Length <= 10) score += 8;
            else if (name.Length <= 24) score += 5;
            else score += 2;
            double area = rect.W * rect.H;
            if (area is >= 300 and <= 40000) score += 10;
            else if (area > 40000) score += 3;
            if (type is "Button" or "MenuItem" or "CheckBox" or "RadioButton" or "Hyperlink") score += 8;
            return score;
        }
    }

    /// <summary>在截图上叠加绿色控件框与框内左上角编号（与 P0 评测验证过的版式一致），返回 PNG 字节。</summary>
    public static byte[] DrawNumbered(byte[] pngBytes, IReadOnlyList<DesktopCandidate> candidates)
    {
        using var msIn = new MemoryStream(pngBytes);
        using var src = new Bitmap(msIn);
        using var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.DrawImage(src, 0, 0, src.Width, src.Height);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            using var pen = new Pen(Color.FromArgb(0, 220, 110), 2);
            using var fill = new SolidBrush(Color.FromArgb(255, 235, 60));
            using var font = new Font("Segoe UI", 9.5f, FontStyle.Bold, GraphicsUnit.Point);
            using var smallFont = new Font("Segoe UI", 7.5f, FontStyle.Bold, GraphicsUnit.Point);
            using var textBrush = new SolidBrush(Color.FromArgb(20, 20, 20));
            foreach (var c in candidates)
            {
                int x = (int)Math.Round(c.Rect.X), y = (int)Math.Round(c.Rect.Y);
                int w = Math.Max(4, (int)Math.Round(c.Rect.W)), h = Math.Max(4, (int)Math.Round(c.Rect.H));
                g.DrawRectangle(pen, x, y, w, h);
                // 密集小按钮（如 Nova 顶部工具栏）用更小字号徽标，避免相邻徽标重叠、盖住图标
                var small = Math.Min(w, h) < 44;
                var useFont = small ? smallFont : font;
                var label = c.Id.ToString();
                var sz = g.MeasureString(label, useFont);
                int bw = (int)Math.Ceiling(sz.Width) + (small ? 4 : 6);
                int bh = (int)Math.Ceiling(sz.Height) + (small ? 0 : 1);
                // 编号画在框内左上角：紧贴网格的按钮若画在框外上方，会落到上一行控件里导致模型认错归属
                int pad = small ? 1 : 2;
                int bx = Math.Clamp(x + pad, 0, Math.Max(0, bmp.Width - bw - 1));
                int by = Math.Clamp(y + pad, 0, Math.Max(0, bmp.Height - bh - 1));
                g.FillRectangle(fill, bx, by, bw, bh);
                g.DrawRectangle(Pens.Black, bx, by, bw, bh);
                g.DrawString(label, useFont, textBrush, bx + (small ? 2 : 3), by);
            }
        }
        using var msOut = new MemoryStream();
        bmp.Save(msOut, ImageFormat.Png);
        return msOut.ToArray();
    }
}
