using System;
using System.Collections.Generic;

namespace Nova.Browser.Shell;

/// <summary>教学形态的工作区 id（与 ShellPrefs.LastWorkspace 对应）。</summary>
public static class WorkspaceIds
{
    public const string Prep = "prep";     // 备课
    public const string Class = "class";   // 上课
    public const string Mark = "mark";     // 阅卷
    public const string Roster = "roster"; // 班级
}

/// <summary>
/// 视图注册表：启动时把已迁入的视图登记进 <see cref="ViewHost"/>。
/// P1 期间每迁入一个窗口，就在这里加一条 <c>ViewHost.Register(...)</c>。
/// </summary>
public static class ViewRegistry
{
    /// <summary>
    /// 登记已迁入的视图。每迁入一个窗口就在这里加一条；没迁的不登记，
    /// 免得出现"能点但没内容"的假界面（Shell 会显示空态提示）。
    /// </summary>
    public static void RegisterDefaults()
    {
        // P1.2：第一个迁入的视图——一键备课。内容与独立窗口是同一份实现（LessonPipelineView），
        // 标签里不显示它自带的标题栏（标签自带标题与关闭）。
        ViewHost.Register(new ViewDescriptor
        {
            Id = "deck.pipeline",
            Title = "一键备课",
            Workspace = WorkspaceIds.Prep,
            Factory = () => new LessonPipelineView { ShowTitleBar = false },
        });
    }

    /// <summary>某工作区下已注册的视图（导航列表用）。</summary>
    public static IReadOnlyList<IViewDescriptor> ForWorkspace(string workspace)
    {
        var list = new List<IViewDescriptor>();
        foreach (var d in ViewHost.Descriptors)
            if (string.Equals(d.Workspace, workspace, StringComparison.OrdinalIgnoreCase)) list.Add(d);
        return list;
    }

    public static string TitleOf(string workspace) => workspace switch
    {
        WorkspaceIds.Class => "上课",
        WorkspaceIds.Mark => "阅卷",
        WorkspaceIds.Roster => "班级",
        _ => "备课",
    };
}
