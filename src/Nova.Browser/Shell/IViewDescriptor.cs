using System;

namespace Nova.Browser.Shell;

/// <summary>
/// 视图描述：所有业务界面只能通过它注册与打开（Phase 1 起逐步替换 <c>new XxxWindow().Show()</c>）。
/// </summary>
public interface IViewDescriptor
{
    /// <summary>稳定 id，如 "deck.whole" / "exam.small"。</summary>
    string Id { get; }

    /// <summary>标签标题。</summary>
    string Title { get; }

    /// <summary>图标键（走主题字形或资源），可为空。</summary>
    string Icon { get; }

    /// <summary>是否允许同时开多个实例（多标签）。</summary>
    bool AllowMultiple { get; }

    /// <summary>是否允许进分屏。</summary>
    bool AllowSplit { get; }

    /// <summary>是否属于课堂层（上课时只有这一层可置顶）。</summary>
    bool IsClassroomLayer { get; }

    /// <summary>所属工作区：prep / class / mark / roster。</summary>
    string Workspace { get; }

    /// <summary>创建视图内容（UserControl / FrameworkElement）。</summary>
    Func<object?> Factory { get; }
}

/// <summary>视图描述的默认实现。</summary>
public sealed class ViewDescriptor : IViewDescriptor
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string Icon { get; init; } = "";
    public bool AllowMultiple { get; init; }
    public bool AllowSplit { get; init; } = true;
    public bool IsClassroomLayer { get; init; }
    public string Workspace { get; init; } = "prep";
    public required Func<object?> Factory { get; init; }
}

/// <summary>
/// 视图可选实现：能把自己的内部状态（页码 / 滚动 / 筛选 / 未存草稿）存成 JSON 串并恢复。
/// 实现它的视图在关闭、切换形态、重启后不丢状态。
/// </summary>
public interface IViewStateful
{
    string SaveState();
    void RestoreState(string state);
}

/// <summary>
/// 视图可选实现：有长任务在跑（生成课件 / AI 轮次）。
/// 关键约定：**形态切换只是隐藏视图，绝不能取消任务**（老师要能切去上网等生成）；
/// 只有显式关闭视图、点「停止」、退出程序才取消。
/// </summary>
public interface IViewCancellable
{
    bool IsRunning { get; }
    void CancelRunning();
}

/// <summary>
/// 视图可选实现：它发起的跨形态任务要挂在自己的实例键上，
/// 这样"一键切回"能定位到它，显式关闭它时也能只取消它自己的任务。
/// 由 <see cref="TeachShellPresenter"/> 在打开视图时赋值。
/// </summary>
public interface IViewTaskOwner
{
    string TaskOwnerKey { get; set; }
}
