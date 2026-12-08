using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// 全局窗口行为（一处安装，所有窗口生效）：
/// 1) 模态子窗口打开时，把 owner 的内容整体压暗，当前窗口一眼可辨，关掉即恢复；
/// 2) 子窗口相对 owner 轻微错位，不会再严丝合缝地叠在一起（连开四五层也能看出层次）；
/// 3) 子窗口 Esc = 关闭，关闭后焦点回到 owner；
/// 4) 打开时主动激活，避免"明明点了却没聚焦"。
/// 不改变任何窗口自己的布局与配色，只做统一的行为层，风险最小。
/// </summary>
public static class DialogShell
{
    private static readonly ConditionalWeakTable<Window, object> Seen = [];

    /// <summary>在 App.OnStartup 里调用一次。</summary>
    public static void Install()
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnWindowLoaded));
    }

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window w) return;
        if (Seen.TryGetValue(w, out _)) return;
        Seen.Add(w, new object());

        var owner = w.Owner;
        if (owner is null || owner == w) return;

        // ① 压暗 owner（只在真正的模态对话框期间；工具窗口不压暗）
        var isModal = ComponentDispatcher.IsThreadModal;
        double oldOpacity = 1;
        if (isModal && owner.Content is UIElement root)
        {
            oldOpacity = root.Opacity;
            root.Opacity = Math.Min(root.Opacity, 0.55);
        }
        w.Closed += (_, _) =>
        {
            if (isModal && owner.Content is UIElement r) r.Opacity = oldOpacity;
            if (owner.IsVisible) owner.Activate();
        };

        // ② 轻微错位：每层右下方挪 28px，并保证不跑出屏幕
        try
        {
            if (w.WindowState == WindowState.Normal && owner.WindowState == WindowState.Normal)
            {
                var wa = SystemParameters.WorkArea;
                var left = w.Left + 28;
                var top = w.Top + 28;
                if (left + w.ActualWidth > wa.Right - 8) left = Math.Max(wa.Left + 8, w.Left - 28);
                if (top + w.ActualHeight > wa.Bottom - 8) top = Math.Max(wa.Top + 8, w.Top - 28);
                w.Left = left;
                w.Top = top;
            }
        }
        catch
        {
            // 个别窗口（全屏 / 特殊宿主）不允许改坐标，忽略即可
        }

        // ③ Esc 关闭当前对话框；已处理过的按键（比如编辑器自己用 Esc）不抢
        w.KeyDown += (_, ke) =>
        {
            if (ke.Key != Key.Escape || ke.Handled) return;
            if (w.OwnedWindows.Count > 0) return;   // 还有更上层的子窗口，让它先处理
            ke.Handled = true;
            w.Close();
        };

        // ④ 打开即激活（模态已经是激活的，这里兜底非模态的 Show）
        w.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (w.IsVisible && w.IsActive == false) w.Activate();
        }), System.Windows.Threading.DispatcherPriority.Input);
    }
}
