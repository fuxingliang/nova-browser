using System.Windows;

namespace Nova.Browser;

/// <summary>
/// 一键备课的独立窗口外壳：内容与教学形态里的视图是同一个 <see cref="LessonPipelineView"/>。
/// 保留窗口入口是为了兼容现有调用（备课包 → 一键备整章）；教学形态里走视图注册表（deck.pipeline）。
/// </summary>
public partial class LessonPipelineWindow : Window
{
    public LessonPipelineWindow(Window owner)
    {
        InitializeComponent();
        if (owner is not null && !ReferenceEquals(owner, this)) Owner = owner;
        View.CloseRequested += Close;
        // 显式关闭这个独立窗口 = 明确要停：取消还在跑的任务（形态切换不会走到这里）
        Closed += (_, _) => { try { View.CancelRunning(); } catch { /* 已释放 */ } };
    }

    /// <summary>窗口里的流水线视图（与教学形态视图同一实现）。</summary>
    public LessonPipelineView Pipeline => View;
}
