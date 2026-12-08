using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// 模态遮罩：在所属窗口（浏览器窗口）之上单独铺一层半透明黑窗，把网页内容整体压暗，
/// 突出自绘对话框/设置页。
///
/// 为什么遮罩是"另一个窗口"而不是画在对话框里：半透明必须开 AllowsTransparency，
/// 那会让窗口退化成分层窗口、走软件渲染，鼠标划过输入框触发局部重绘时会连带整窗重画，
/// 出现文字闪烁。所以交互窗口保持不透明（硬件加速、不闪），压暗交给这个不接收交互的独立窗口。
/// </summary>
internal static class ModalOverlay
{
    private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x00000080, WS_EX_TRANSPARENT = 0x00000020;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int index, int value);

    /// <summary>对话框显示前调用（SourceInitialized）；任何异常都不影响对话框本身。</summary>
    public static void Attach(Window dialog)
    {
        Window? dim = null;
        try
        {
            var owner = dialog.Owner;
            if (owner == null) return;

            dim = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                AllowsTransparency = true,      // 只有这块纯色遮罩需要半透明，它不参与交互
                Background = new SolidColorBrush(Color.FromArgb(0xBF, 0, 0, 0)),
                Owner = owner,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            // 注意：只能在 Show() 之后取句柄/改样式。分层窗口在 Show 时会建立自己的窗口，
            // 提前拿到的句柄或设好的几何都会失效（遮罩会整块不出来）。
            dim.Show();

            var dimH = new WindowInteropHelper(dim).Handle;
            if (dimH == IntPtr.Zero) { dim.Close(); return; }
            var dlgH = new WindowInteropHelper(dialog).Handle;

            // 摆位只用一次 SetWindowPos：WPF 的 Left/Top/Width/Height 会各自生效成一次移动/缩放，
            // 四次都让浏览器重绘一遍，看着就是"闪了几下"；这里合成一次，且不动 z-order。
            Sync(dim, owner);
            // 遮罩只负责"压暗"，绝不参与交互：
            //   · WS_EX_TRANSPARENT —— 鼠标事件穿透。这样点"暗区"既不会停在遮罩上，
            //     也不会把遮罩抬到对话框之上，避免"点别处后，再点登录/设置窗口焦点回不来"。
            //   · WS_EX_NOACTIVATE / WS_EX_TOOLWINDOW —— 永不激活、不进 Alt+Tab。
            SetWindowLong(dimH, GWL_EXSTYLE,
                GetWindowLong(dimH, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT);

            // 让对话框始终压在遮罩上方：显示时钉一次，之后每次被激活再钉一次兜底。
            // 注意方向：SetWindowPos(定位窗口, hWndInsertAfter) 会把定位窗口放到 hWndInsertAfter 的"下面"
            // （即 hWndInsertAfter 在上面）。所以要"对话框在遮罩之上"，必须传 SetWindowPos(dim, dlg)。
            void PinOverlayBelowDialog()
            {
                if (dlgH == IntPtr.Zero || dimH == IntPtr.Zero) return;
                SetWindowPos(dimH, dlgH, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            PinOverlayBelowDialog();

            var keep = dim;
            void OnChanged(object? sender, EventArgs e) => Sync(keep, owner);
            void OnActivate(object? sender, EventArgs e) => PinOverlayBelowDialog();
            owner.LocationChanged += OnChanged;
            owner.SizeChanged += OnChanged;
            owner.StateChanged += OnChanged;
            dialog.Activated += OnActivate;
            owner.Activated += OnActivate;
            dialog.Closed += (_, _) =>
            {
                owner.LocationChanged -= OnChanged;
                owner.SizeChanged -= OnChanged;
                owner.StateChanged -= OnChanged;
                dialog.Activated -= OnActivate;
                owner.Activated -= OnActivate;
                try { keep.Close(); } catch { }
            };
        }
        catch
        {
            try { dim?.Close(); } catch { }
        }
    }

    /// <summary>把遮罩对准 Owner 的真实窗口矩形（物理像素，无需 DPI 换算），且不改动 z-order。</summary>
    private static void Sync(Window dim, Window owner)
    {
        try
        {
            var dimH = new WindowInteropHelper(dim).Handle;
            var ownH = new WindowInteropHelper(owner).Handle;
            if (dimH == IntPtr.Zero || ownH == IntPtr.Zero) return;
            if (!GetWindowRect(ownH, out var r)) return;
            SetWindowPos(dimH, IntPtr.Zero, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
                SWP_NOZORDER | SWP_NOACTIVATE);
        }
        catch { }
    }
}
