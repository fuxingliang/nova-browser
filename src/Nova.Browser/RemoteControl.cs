namespace Nova.Browser;

/// <summary>
/// 课堂遥控：手机页把命令投进队列，播放器定时取走执行。
/// 同一时间只允许一个播放器持有有效口令，避免多个窗口抢控制。
/// </summary>
public static class RemoteControlHub
{
    private static readonly object Gate = new();
    private static readonly Queue<string> Commands = new();
    private static string _token = "";

    /// <summary>当前正在被遥控的是不是「讲评」层（手机端据此只显示讲评控制）。</summary>
    public static bool ReviewOnTop { get; set; }

    public static void Begin(string token)
    {
        lock (Gate)
        {
            _token = token;
            Commands.Clear();
            ReviewOnTop = false;
        }
    }

    public static void End(string token)
    {
        lock (Gate)
        {
            if (_token != token) return;
            _token = "";
            Commands.Clear();
            ReviewOnTop = false;
        }
    }

    /// <summary>当前有效的遥控口令（空 = 没有播放器在用遥控）。</summary>
    public static string ActiveToken
    {
        get { lock (Gate) return _token; }
    }

    public static bool IsActive(string token)
    {
        lock (Gate) return _token.Length > 0 && _token == token;
    }

    /// <summary>手机端提交命令；返回 false 表示口令失效。</summary>
    public static bool Accept(string token, string command)
    {
        if (command is not ("next" or "prev" or "fileprev" or "filenext" or "playpause" or "board" or "exit")) return false;
        lock (Gate)
        {
            if (_token.Length == 0 || _token != token) return false;
            if (Commands.Count < 16) Commands.Enqueue(command);
            return true;
        }
    }

    public static string? Take()
    {
        lock (Gate) return Commands.Count > 0 ? Commands.Dequeue() : null;
    }
}
