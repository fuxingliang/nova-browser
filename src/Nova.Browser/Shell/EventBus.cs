using System;
using System.Collections.Generic;
using System.Linq;

namespace Nova.Browser.Shell;

/// <summary>
/// 极简事件总线：视图之间只通过事件通信，逐步替换 <c>MainWindow.Primary?.Xxx()</c> 这类静态调用。
/// 订阅带 owner 弱引用：视图关掉后自动失效，不必逐个记得退订（返回的 token 仍可主动 Dispose）。
/// </summary>
public static class EventBus
{
    private sealed class Sub
    {
        public Type Type = typeof(object);
        public Action<object> Handler = _ => { };
        public WeakReference? Owner;
        public bool Dead;
    }

    private static readonly object Gate = new();
    private static readonly List<Sub> Subs = new();

    /// <summary>订阅某类事件；owner 被回收后订阅自动失效。</summary>
    public static IDisposable Subscribe<T>(object? owner, Action<T> handler)
    {
        var sub = new Sub
        {
            Type = typeof(T),
            Handler = o => handler((T)o),
            Owner = owner is null ? null : new WeakReference(owner),
        };
        lock (Gate) Subs.Add(sub);
        return new Token(sub);
    }

    /// <summary>无 owner 的订阅（进程级常驻监听用）。</summary>
    public static IDisposable Subscribe<T>(Action<T> handler) => Subscribe(null, handler);

    /// <summary>发布事件：按类型分发，单个订阅者抛异常不影响其他订阅者。</summary>
    public static void Publish<T>(T message)
    {
        Sub[] snapshot;
        lock (Gate) snapshot = Subs.ToArray();
        var anyDead = false;
        foreach (var s in snapshot)
        {
            if (s.Dead) { anyDead = true; continue; }
            if (s.Type != typeof(T)) continue;
            if (s.Owner is { IsAlive: false }) { s.Dead = true; anyDead = true; continue; }
            try { s.Handler(message!); } catch { /* 订阅方异常不影响其他订阅者 */ }
        }
        if (anyDead) { lock (Gate) Subs.RemoveAll(s => s.Dead); }
    }

    private sealed class Token : IDisposable
    {
        private readonly Sub _sub;
        public Token(Sub sub) => _sub = sub;
        public void Dispose() { lock (Gate) { _sub.Dead = true; Subs.Remove(_sub); } }
    }
}
