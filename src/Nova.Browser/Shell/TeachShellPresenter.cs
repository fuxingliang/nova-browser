using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace Nova.Browser.Shell;

/// <summary>
/// 教学形态的视图容器实现：每个视图一个标签页（TabControl 承载）。
/// 打开 / 关闭 / 切焦点都经 <see cref="ViewHost"/>，视图状态在关闭或退出形态时落盘。
/// </summary>
public sealed class TeachShellPresenter : IViewPresenter
{
    private readonly TabControl _tabs;
    private readonly Dictionary<string, TabItem> _items = new(StringComparer.OrdinalIgnoreCase);

    public TeachShellPresenter(TabControl tabs) => _tabs = tabs;

    public void Present(ViewOpenRequest request)
    {
        var content = request.Descriptor.Factory();
        if (content is IViewTaskOwner owner) owner.TaskOwnerKey = request.InstanceKey;
        var tab = new TabItem
        {
            Header = BuildHeader(request.Descriptor.Title, request.InstanceKey),
            Content = content,
            Tag = request.InstanceKey,
        };
        _tabs.Items.Add(tab);
        _items[request.InstanceKey] = tab;
        _tabs.SelectedItem = tab;

        if (content is IViewStateful stateful)
        {
            var state = ViewHost.LoadState(request.InstanceKey);
            if (!string.IsNullOrEmpty(state))
            {
                try { stateful.RestoreState(state); } catch { /* 状态坏了就按默认打开 */ }
            }
        }
    }

    public void Dismiss(string instanceKey)
    {
        if (!_items.TryGetValue(instanceKey, out var tab)) return;
        _items.Remove(instanceKey);
        SaveState(tab);
        // 显式关闭标签 = 明确要停：取消该视图还在跑的任务。
        // （形态切换走 Hide，不会走到这里，所以切换不打断任务。）
        try { TaskRunner.CancelOwnedBy(instanceKey); } catch { /* 取消异常不影响关闭 */ }
        if (tab.Content is IViewCancellable c) { try { c.CancelRunning(); } catch { /* 已释放 */ } }
        _tabs.Items.Remove(tab);
    }

    /// <summary>是否有视图的任务还在跑（关闭窗口前确认用）。</summary>
    public bool HasRunningWork()
    {
        foreach (var tab in _items.Values)
            if (tab.Content is IViewCancellable { IsRunning: true }) return true;
        return false;
    }

    /// <summary>窗口关闭 / 退出程序时收尾：取消所有还在跑的任务。</summary>
    public void CancelAllRunning()
    {
        foreach (var tab in _items.Values)
            if (tab.Content is IViewCancellable c) { try { c.CancelRunning(); } catch { /* 已释放 */ } }
    }

    public void Focus(string instanceKey)
    {
        if (_items.TryGetValue(instanceKey, out var tab)) _tabs.SelectedItem = tab;
    }

    /// <summary>退出教学形态前把所有开着的视图状态存下来（切换形态不丢状态）。</summary>
    public void SaveAllStates()
    {
        foreach (var tab in _items.Values) SaveState(tab);
    }

    private static void SaveState(TabItem tab)
    {
        if (tab.Tag is not string key || tab.Content is not IViewStateful stateful) return;
        try { ViewHost.SaveState(key, stateful.SaveState() ?? ""); } catch { /* 存不进去不影响关闭 */ }
    }

    private object BuildHeader(string title, string instanceKey)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
        var close = new Button
        {
            Content = "×",
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(6, 0, 6, 0),
            Tag = instanceKey,
        };
        close.Click += (_, _) => ViewHost.Close(instanceKey);
        panel.Children.Add(close);
        return panel;
    }
}
