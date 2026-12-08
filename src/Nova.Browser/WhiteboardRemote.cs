namespace Nova.Browser;

/// <summary>白板给手机端看的实时状态。</summary>
public sealed record WhiteboardSnapshot(
    bool Open, int PageIndex, int PageCount, string Tool, double Zoom,
    bool Fullscreen, bool Maximized, string Background);

/// <summary>
/// 白板遥控：手机页把命令投进队列，白板窗口 350 ms 取走执行。
/// 只允许白板打开期间接收命令；关闭后旧链接立即失效。
/// </summary>
public static class WhiteboardRemoteHub
{
    private static readonly object Gate = new();
    private static readonly Queue<string> Commands = new();
    private static bool _open;
    private static WhiteboardSnapshot _state = new(false, 0, 0, "", 1, false, false, "");

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        // 窗口
        "max", "full", "center", "left", "right", "up", "down",
        // 板书
        "newpage", "prevpage", "nextpage",
        // 编辑
        "undo", "redo", "clear", "save",
        // 工具
        "pen", "highlighter", "eraser", "palmeraser", "hand",
        // 视图 / 背景
        "fit", "zoom100", "bgwhite", "bgcream", "bggreen", "bgblack", "bggrid",
        // 关闭
        "close",
    };

    public static bool IsOpen
    {
        get { lock (Gate) return _open; }
    }

    public static void Begin()
    {
        lock (Gate)
        {
            _open = true;
            Commands.Clear();
        }
    }

    public static void End()
    {
        lock (Gate)
        {
            _open = false;
            Commands.Clear();
            _state = new WhiteboardSnapshot(false, 0, 0, "", 1, false, false, "");
        }
    }

    /// <summary>手机端提交命令；false 表示白板未打开或命令未知。</summary>
    public static bool Accept(string command)
    {
        if (!Allowed.Contains(command)) return false;
        lock (Gate)
        {
            if (!_open) return false;
            if (Commands.Count < 16) Commands.Enqueue(command);
            return true;
        }
    }

    public static string? Take()
    {
        lock (Gate) return Commands.Count > 0 ? Commands.Dequeue() : null;
    }

    public static WhiteboardSnapshot State
    {
        get { lock (Gate) return _state with { Open = _open }; }
    }

    public static void Update(WhiteboardSnapshot state)
    {
        lock (Gate) _state = state;
    }
}
