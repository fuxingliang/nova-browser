using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nova.Browser.Recording;

/// <summary>
/// 屏幕录像引擎：后台线程按目标帧率用 GDI 抓屏 → 直接喂给 <see cref="Mp4VideoWriter"/> 编码成 MP4；
/// 可选同时采集系统声音（WASAPI 环路）与麦克风，混入同一条时间轴。
/// - 区域以"物理像素屏幕坐标"给定（多显示器/高 DPI 下与抓屏 API 同一坐标系）
/// - 暂停：抓帧、音频与计时同时冻结（成片里没有暂停期的画面与声音，也不会产生时间空洞）
/// - 时间戳取自真实经过时间：机器跟不上目标帧率时自动掉帧，成片时长仍与现实一致
/// - 音频失败（无设备 / 系统缺 AAC 编码器）自动退化为无声录像，绝不影响画面录制
/// - 结束时在采集线程内 Finalize（写出 MP4 索引），再通过 Stopped 事件把结果投递回 UI 线程
/// </summary>
internal sealed class ScreenRecorder
{
    /// <summary>录制结果：成功与否、文件路径（临时文件，调用方负责移动到最终位置）、时长、分辨率、字节数。</summary>
    public sealed record Result(bool Ok, bool Cancelled, string Path, string? Error,
        TimeSpan Duration, int Width, int Height, long Bytes, bool HasAudio, bool HasMic,
        string? MicError);

    /// <summary>
    /// 音频落后画面的保护量（毫秒）：采集与系统调度有几十毫秒延迟，写早了会把刚说的话变成静音。
    /// 取 250 ms 是为了容纳 MME 备用通道 80 ms 的循环缓冲 + 调度抖动；结尾会把这段补齐，不影响成片时长。
    /// </summary>
    private const int AudioLatencyGuardMs = 250;

    private readonly int _x, _y, _w, _h, _fps;
    private readonly string _path;
    private readonly bool _withAudio;
    private readonly bool _withMic;
    private readonly string? _micDeviceId;
    private readonly bool _micNoiseReduction;
    private readonly SynchronizationContext? _sync;
    private readonly Stopwatch _clock = new();

    private Thread? _thread;
    private volatile bool _stopRequested;
    private volatile bool _cancelRequested;
    private volatile bool _paused;

    private long _pausedTotalMs;     // 已结束暂停的累计时长
    private long _pauseStartedAtMs = -1; // -1 = 未暂停
    private long _lastSlot = -1;

    // ---- 音频状态（仅采集线程访问）----
    private AudioMixer? _mixer;           // 系统声音 + 麦克风混音（单路时只有一个源）
    private long _audioStartMs;           // 音频起点在"录制时间轴"上的位置
    private long _audioFramesWritten;     // 已写入的音频帧数（含静音），用于无漂移地推算下一块位置
    private byte[] _audioBlock = [];

    /// <summary>状态变化（暂停/继续）；UI 可据此立即刷新，避免只靠定时器轮询。</summary>
    public event Action? StateChanged;

    /// <summary>结束回调（已投递到创建时的 UI 线程）；携带最终文件信息。</summary>
    public event Action<Result>? Stopped;

    public int Width => _w;
    public int Height => _h;
    public int Fps => _fps;

    public bool IsRunning { get; private set; }
    public bool IsPaused => _paused;

    /// <summary>已录制时长（不含暂停期）。</summary>
    public TimeSpan Elapsed => TimeSpan.FromMilliseconds(ElapsedMs());

    public ScreenRecorder(int x, int y, int width, int height, int fps, string path,
        bool withAudio = false, bool withMic = false, string? micDeviceId = null,
        bool micNoiseReduction = true)
    {
        _x = x;
        _y = y;
        _w = width;
        _h = height;
        _fps = Math.Clamp(fps, 5, 60);
        _path = path;
        _withAudio = withAudio;
        _withMic = withMic;
        _micDeviceId = micDeviceId;
        _micNoiseReduction = micNoiseReduction;
        _sync = SynchronizationContext.Current;
    }

    public void Start()
    {
        if (IsRunning) return;
        IsRunning = true;
        _stopRequested = false;
        _cancelRequested = false;
        _paused = false;
        _pausedTotalMs = 0;
        _pauseStartedAtMs = -1;
        _lastSlot = -1;
        _clock.Restart();

        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "Nova.ScreenRecorder",
            Priority = ThreadPriority.AboveNormal, // 抓屏节奏优先，避免被后台任务挤压导致大量掉帧
        };
        _thread.Start();
    }

    /// <summary>暂停/继续。返回切换后的暂停状态。</summary>
    public bool TogglePause()
    {
        if (!IsRunning) return false;
        if (_pauseStartedAtMs < 0)
        {
            _pauseStartedAtMs = _clock.ElapsedMilliseconds;
            _paused = true;
        }
        else
        {
            var started = _pauseStartedAtMs;
            _pauseStartedAtMs = -1;
            Interlocked.Add(ref _pausedTotalMs, _clock.ElapsedMilliseconds - started);
            _paused = false;
        }
        StateChanged?.Invoke();
        return _paused;
    }

    /// <summary>停止并保留录像（异步：Finalize 完成后触发 Stopped）。</summary>
    public void Stop() => _stopRequested = true;

    /// <summary>放弃本次录像（异步：临时文件被删除，Stopped 中 Cancelled = true）。</summary>
    public void Cancel()
    {
        _cancelRequested = true;
        _stopRequested = true;
    }

    /// <summary>已暂停的累计时长（含当前仍在进行中的暂停）。</summary>
    private long PausedMs()
    {
        var paused = Interlocked.Read(ref _pausedTotalMs);
        var started = Interlocked.Read(ref _pauseStartedAtMs);
        if (started >= 0) paused += _clock.ElapsedMilliseconds - started;
        return paused;
    }

    /// <summary>录制时间轴上的当前时刻（毫秒，已扣除暂停）。画面与声音都以它为基准。</summary>
    private long ElapsedMs() => Math.Max(0, _clock.ElapsedMilliseconds - PausedMs());

    private void Run()
    {
        Mp4VideoWriter? writer = null;
        var audio = OpenAudioCapture();
        string? error = null;
        try
        {
            writer = CreateWriter(audio);
            if (writer.HasAudio && audio != null)
            {
                _mixer = audio;
                _audioStartMs = ElapsedMs(); // 音频起点对齐到录制时间轴
                audio.Start();
            }
            else
            {
                audio?.Dispose(); // 写入器最终没带音轨：释放采集，避免白跑线程
                audio = null;
            }

            using var bmp = new System.Drawing.Bitmap(_w, _h,
                System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using var g = System.Drawing.Graphics.FromImage(bmp);
            var frame = new byte[_w * _h * 4];
            var interval = 1000.0 / _fps;
            var consecutiveFailures = 0;

            while (!_stopRequested)
            {
                if (_paused)
                {
                    _mixer?.DiscardPending(PausedMs()); // 暂停期不产生声音，恢复后接在已写入位置后面
                    Thread.Sleep(20);
                    continue;
                }

                var elapsed = ElapsedMs();
                var slot = (long)(elapsed / interval);
                if (slot == _lastSlot) { Thread.Sleep(1); continue; }
                _lastSlot = slot;

                PumpAudio(writer, elapsed); // 先落音频再落画面：音频时间戳略早于画面，符合容器交织习惯

                try
                {
                    // 带 CAPTUREBLT：把分层窗口（截图贴图等 AllowsTransparency 窗口）也拍进来，
                    // 老师录制中截图时，贴图/悬浮截图才能出现在成片里；不带则这类窗口是"隐形"的。
                    // 注意不能走 Graphics.CopyFromScreen：它用 Enum.IsDefined 校验参数，
                    // CopyPixelOperation 没有 [Flags]，SourceCopy|CaptureBlt 组合值会被判为非法
                    // （"The value of argument 'copyPixelOperation' … is invalid"），这里直接调 BitBlt。
                    CaptureScreen(g, _x, _y, _w, _h);
                    CopyToTopDownBgra(bmp, frame);
                }
                catch (Exception ex)
                {
                    // 偶发失败（如桌面切换/锁屏瞬间）重试；连续失败才判定为不可恢复
                    if (++consecutiveFailures > 10)
                        throw new InvalidOperationException("抓屏失败：" + ex.Message);
                    Thread.Sleep(50);
                    continue;
                }
                consecutiveFailures = 0;

                writer.WriteFrame(frame, elapsed, frame.Length);

                // 自定节奏：睡到下一个帧槽，避免忙等；落后时由 slot 跳变自然丢帧
                var wait = (int)((slot + 1) * interval - ElapsedMs());
                if (wait > 1) Thread.Sleep(Math.Min(wait, 250));
            }

            FlushAudioTail(writer, ElapsedMs()); // 补齐结尾静音，保证音轨与视频等长
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            var hasMic = _mixer?.HasMic == true;
            var micError = _mixer?.MicError;
            try { _mixer?.Dispose(); } catch { /* 采集线程收尾失败可忽略 */ }
            _mixer = null;
            try { writer?.Complete(); }
            catch (Exception ex) { error ??= ex.Message; }
            writer?.Dispose();
            _clock.Stop();

            var path = _path;
            var cancelled = _cancelRequested;
            if (cancelled && error == null)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { /* 占用中：留给系统清理临时目录 */ }
            }

            long bytes = 0;
            if (!cancelled)
            {
                try { bytes = File.Exists(path) ? new FileInfo(path).Length : 0; } catch { }
            }

            var result = new Result(
                Ok: !cancelled && error == null && bytes > 0,
                Cancelled: cancelled,
                Path: path,
                Error: error,
                Duration: TimeSpan.FromMilliseconds(ElapsedMs()),
                Width: _w,
                Height: _h,
                Bytes: bytes,
                HasAudio: writer?.HasAudio == true,
                HasMic: hasMic,
                MicError: micError);

            IsRunning = false;
            if (_sync != null) _sync.Post(_ => Stopped?.Invoke(result), null);
            else Stopped?.Invoke(result);
        }
    }

    /// <summary>
    /// 打开录音（系统声音 / 麦克风，可只开一路）。无设备/格式不支持时返回 null（本次录像无声），
    /// 不影响画面录制。
    /// </summary>
    private AudioMixer? OpenAudioCapture()
    {
        if (!_withAudio && !_withMic) return null;
        try
        {
            var mixer = new AudioMixer(_withAudio, _withMic, _micDeviceId, _micNoiseReduction);
            if (mixer.HasAudio) return mixer;
            mixer.Dispose();
        }
        catch { /* 音频子系统异常：退化为无声录像 */ }
        return null;
    }

    /// <summary>
    /// 创建 MP4 写入器：优先带音轨；若带音轨失败（如系统缺 AAC 编码器），
    /// 删掉半成品后以纯视频重建，保证"录像本身一定能出来"。
    /// </summary>
    private Mp4VideoWriter CreateWriter(AudioMixer? audio)
    {
        var bitrate = Mp4VideoWriter.SuggestBitrate(_w, _h, _fps);
        if (audio != null)
        {
            try
            {
                return new Mp4VideoWriter(_path, _w, _h, _fps, bitrate,
                    audio.SampleRate, AudioMixer.Channels);
            }
            catch
            {
                try { if (File.Exists(_path)) File.Delete(_path); } catch { /* 句柄未释放则交给覆盖写 */ }
            }
        }
        return new Mp4VideoWriter(_path, _w, _h, _fps, bitrate);
    }

    /// <summary>下一块音频应落在录制时间轴上的位置（由已写帧数推算，避免逐块取整累积漂移）。</summary>
    private long NextAudioMs() => _audioStartMs + _audioFramesWritten * 1000L / Math.Max(1, _mixer!.SampleRate);

    /// <summary>
    /// 把音频写到"画面时间 - 保护量"：固定 10 ms 一块，缺数据由混音器补静音。
    /// 之所以不追到当前时刻，是因为设备采集有几十毫秒延迟，写早了会把刚说的话变成静音。
    /// </summary>
    private void PumpAudio(Mp4VideoWriter writer, long elapsedMs)
    {
        var mixer = _mixer;
        if (mixer == null || !writer.HasAudio) return;

        var target = elapsedMs - AudioLatencyGuardMs;
        while (NextAudioMs() + AudioMixer.BlockMs <= target)
            WriteAudioBlock(writer, mixer);
    }

    /// <summary>结尾收束：先吃掉最后一块，再把音轨补到与视频等长。</summary>
    private void FlushAudioTail(Mp4VideoWriter writer, long elapsedMs)
    {
        var mixer = _mixer;
        if (mixer == null || !writer.HasAudio) return;

        PumpAudio(writer, elapsedMs);
        while (NextAudioMs() < elapsedMs)
            WriteAudioBlock(writer, mixer);
    }

    /// <summary>写一块混音结果（无数据即静音），保证音轨连续。</summary>
    private void WriteAudioBlock(Mp4VideoWriter writer, AudioMixer mixer)
    {
        var bytes = mixer.BlockFrames * AudioMixer.Channels * 2;
        if (_audioBlock.Length < bytes) _audioBlock = new byte[bytes];
        mixer.Pull(_audioBlock);
        writer.WriteAudio(_audioBlock, NextAudioMs(), bytes);
        _audioFramesWritten += mixer.BlockFrames;
    }

    /// <summary>
    /// 抓屏 SRCCOPY | CAPTUREBLT：连同分层窗口（截图贴图等）一起拍。
    /// 直接调 GDI 的 BitBlt——Graphics.CopyFromScreen 会用 Enum.IsDefined 校验参数，
    /// 而 CopyPixelOperation 不是 [Flags] 枚举，组合值会被判为非法参数。
    /// </summary>
    private static void CaptureScreen(System.Drawing.Graphics g, int x, int y, int w, int h)
    {
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "GetDC 失败");
        var destDc = g.GetHdc();
        try
        {
            if (!BitBlt(destDc, 0, 0, w, h, screenDc, x, y, SRCCOPY | CAPTUREBLT))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "BitBlt 失败");
        }
        finally
        {
            g.ReleaseHdc(destDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    /// <summary>
    /// GDI 位图 → 自上而下的 BGRA 字节流。
    /// 实测（.NET 9 / GDI+）：new Bitmap(w,h,Format32bppRgb) 的内存行序本身已是自上而下
    /// （Stride 为正，Scan0 指向屏幕最上一行），故 Stride &gt; 0 时必须按原序拷贝。
    /// 仅当 Stride &lt; 0（自下而上的 DIB）才需要翻行，否则成片会上下颠倒。
    /// </summary>
    private void CopyToTopDownBgra(System.Drawing.Bitmap bmp, byte[] dst)
    {
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, _w, _h),
            System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        try
        {
            var rowLen = _w * 4;
            var stride = data.Stride;
            for (var y = 0; y < _h; y++)
            {
                var srcRow = IntPtr.Add(data.Scan0, y * stride);
                var dstRow = (stride < 0 ? _h - 1 - y : y) * rowLen;
                System.Runtime.InteropServices.Marshal.Copy(srcRow, dst, dstRow, rowLen);
            }
        }
        finally { bmp.UnlockBits(data); }
    }
}
