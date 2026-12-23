using System;
using System.Collections.Generic;

namespace Nova.Browser.Shell;

/// <summary>一次打开请求：描述 + 实例键 + 参数。</summary>
public sealed class ViewOpenRequest
{
    public required IViewDescriptor Descriptor { get; init; }
    public required string InstanceKey { get; init; }
    public object? Args { get; init; }
}

/// <summary>
/// 视图容器契约：教学形态的 Shell（Phase 1）实现它；Phase 0 只定契约与注册表，不接任何窗口。
/// </summary>
public interface IViewPresenter
{
    void Present(ViewOpenRequest request);
    void Dismiss(string instanceKey);
    void Focus(string instanceKey);
}

public sealed record ViewOpenedEvent(string InstanceKey, string ViewId);
public sealed record ViewClosedEvent(string InstanceKey, string ViewId);
public sealed record ViewFocusChangedEvent(string InstanceKey, string ViewId);

/// <summary>
/// 视图宿主：注册表 + 打开/关闭/焦点 + 视图状态存取。
/// Phase 0 还没有容器（Presenter 为空），Open 只做校验与登记，不会创建界面。
/// </summary>
public static class ViewHost
{
    private static readonly Dictionary<string, IViewDescriptor> Registry = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> _open = new(StringComparer.OrdinalIgnoreCase); // instanceKey → viewId
    private static IViewPresenter? _presenter;

    /// <summary>注册视图；同 id 重复注册以最后一次为准。</summary>
    public static void Register(IViewDescriptor descriptor)
    {
        if (descriptor is null || string.IsNullOrWhiteSpace(descriptor.Id)) return;
        Registry[descriptor.Id] = descriptor;
    }

    public static bool TryGet(string viewId, out IViewDescriptor descriptor)
        => Registry.TryGetValue(viewId, out descriptor!);

    /// <summary>注销视图（自检 / 试验用；正式视图不应注销）。</summary>
    public static bool Unregister(string viewId) => Registry.Remove(viewId);

    public static IReadOnlyCollection<string> RegisteredIds => Registry.Keys;

    /// <summary>全部已注册视图（导航列表按工作区从这里筛）。</summary>
    public static IReadOnlyCollection<IViewDescriptor> Descriptors => Registry.Values;

    /// <summary>由 Shell 注入容器实现。</summary>
    public static void SetPresenter(IViewPresenter presenter) => _presenter = presenter;

    /// <summary>Shell 关闭时清掉容器，避免悬空引用。</summary>
    public static void ClearPresenter() => _presenter = null;

    public static bool HasPresenter => _presenter is not null;

    public static bool IsOpen(string instanceKey) => _open.ContainsKey(instanceKey);

    /// <summary>
    /// 打开视图，返回实例键；未注册或还没有容器时返回 null。
    /// 已打开则只切焦点，不重复创建。
    /// </summary>
    public static string? Open(string viewId, object? args = null, string? instanceKey = null)
    {
        if (!Registry.TryGetValue(viewId, out var d)) return null;
        var key = instanceKey ?? (d.AllowMultiple ? viewId + "#" + Guid.NewGuid().ToString("N")[..8] : viewId);
        if (_open.ContainsKey(key))
        {
            _presenter?.Focus(key);
            EventBus.Publish(new ViewFocusChangedEvent(key, d.Id));
            return key;
        }
        if (_presenter is null) return null; // Phase 0：只有注册表，没有容器
        _open[key] = d.Id;
        try
        {
            _presenter.Present(new ViewOpenRequest { Descriptor = d, InstanceKey = key, Args = args });
        }
        catch
        {
            _open.Remove(key);
            throw;
        }
        EventBus.Publish(new ViewOpenedEvent(key, d.Id));
        return key;
    }

    /// <summary>把焦点切到某个已打开的实例（跨形态进度指示的"一键切回"用）。</summary>
    public static bool FocusInstance(string instanceKey)
    {
        if (!_open.TryGetValue(instanceKey, out var viewId)) return false;
        _presenter?.Focus(instanceKey);
        EventBus.Publish(new ViewFocusChangedEvent(instanceKey, viewId));
        return true;
    }

    /// <summary>关闭视图；返回是否确实关掉了一个。</summary>
    public static bool Close(string instanceKey)
    {
        if (!_open.TryGetValue(instanceKey, out var viewId)) return false;
        _open.Remove(instanceKey);
        try { _presenter?.Dismiss(instanceKey); } catch { /* 容器异常不阻塞登记清理 */ }
        EventBus.Publish(new ViewClosedEvent(instanceKey, viewId));
        return true;
    }

    /// <summary>保存视图内部状态（JSON 串），关闭/切换形态时不丢。</summary>
    public static void SaveState(string instanceKey, string json)
    {
        if (string.IsNullOrWhiteSpace(instanceKey)) return;
        ShellPrefs.Data.ViewStates[instanceKey] = json ?? "";
        ShellPrefs.Save();
    }

    public static string? LoadState(string instanceKey)
        => ShellPrefs.Data.ViewStates.TryGetValue(instanceKey, out var v) ? v : null;
}
