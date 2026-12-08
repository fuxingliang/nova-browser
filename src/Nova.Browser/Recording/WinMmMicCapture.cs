using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Nova.Browser.Recording;

/// <summary>
/// WinMM（MME）麦克风采集：WASAPI 打不开设备时的备用通道。
///
/// 为什么需要它：不少桌面录音程序（含 Python 的 sounddevice / PortAudio 默认路径）走的就是 MME，
/// 在「驱动只支持特定采样率」「设备被别的程序以独占方式打开」「WASAPI 共享初始化失败」
/// 这类情况下仍能录到声音；而 WASAPI 的 <c>IAudioClient::Initialize</c> 会直接失败。
///
/// 设计要点：
/// - 双缓冲不够、延迟要低：<see cref="BufferCount"/> × <see cref="BufferMs"/> 的循环缓冲；
/// - 时间戳按已收帧数换算（MME 不提供设备时钟），与 WASAPI 路一样是「首包为 0」的相对微秒；
/// - 单声道自动复制成立体声，交给 <see cref="AudioMixer"/> 的输入统一为 PCM16 立体声交错。
/// </summary>
internal sealed class WinMmMicCapture : IAudioCaptureSource
{
    private const int WAVE_MAPPER = -1;
    private const int WAVE_FORMAT_PCM = 1;
    private const int CALLBACK_FUNCTION = 0x00030000;
    private const int WIM_DATA = 0x3C0;
    private const int BufferCount = 6;
    private const int BufferMs = 80;

    private const int MMSYSERR_NOERROR = 0;

    private readonly object _gate = new();
    private readonly object _callbackLock = new(); // 释放缓冲区与原生回调互斥，避免 use-after-free
    private readonly Queue<WasapiAudioCapture.AudioPacket> _queue = new();
    private readonly List<WaveBuffer> _buffers = [];
    private readonly WaveInProc _callback;   // 必须保活：委托被 GC 后原生回调会踩空
    private readonly int _channels;

    private IntPtr _handle;
    private long _frames;                    // 已收到的帧数（采集时间轴）
    private volatile bool _closed;

    public bool IsAvailable { get; private set; }
    public string? Error { get; private set; }
    public int SampleRate { get; }

    /// <summary>打开麦克风；失败返回 null 并给出原因。</summary>
    /// <param name="deviceName">WASAPI 设备名（用于在 MME 设备里挑同一支麦克风）；空 = 系统默认。</param>
    public static WinMmMicCapture? TryOpen(string? deviceName, out string? error)
    {
        var deviceIndex = FindDevice(deviceName);

        // 常见麦克风格式，从高到低尝试；MME 不支持时 waveInOpen 返回 WAVERR_BADFORMAT
        (int Rate, int Channels)[] formats =
        [
            (48000, 1), (44100, 1), (16000, 1),
            (48000, 2), (44100, 2), (16000, 2),
        ];

        var lastError = "";
        foreach (var (rate, channels) in formats)
        {
            var capture = TryOpenExact(deviceIndex, rate, channels, out var reason);
            if (capture != null)
            {
                error = null;
                return capture;
            }
            lastError = reason ?? "";
        }

        error = lastError.Length > 0 ? lastError : "MME 无法打开麦克风";
        return null;
    }

    private static WinMmMicCapture? TryOpenExact(int deviceIndex, int rate, int channels, out string? error)
    {
        var fmt = new WAVEFORMATEX
        {
            wFormatTag = WAVE_FORMAT_PCM,
            nChannels = (ushort)channels,
            nSamplesPerSec = (uint)rate,
            wBitsPerSample = 16,
            nBlockAlign = (ushort)(channels * 2),
            nAvgBytesPerSec = (uint)(rate * channels * 2),
            cbSize = 0,
        };

        WinMmMicCapture? result;
        error = null;
        try
        {
            result = new WinMmMicCapture(deviceIndex, in fmt);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }

        if (!result.IsAvailable)
        {
            error = result.Error;
            result.Dispose();
            return null;
        }
        return result;
    }

    private sealed class WaveBuffer
    {
        public IntPtr Data;
        public IntPtr Header;
        public int Bytes;
    }

    private WinMmMicCapture(int deviceIndex, in WAVEFORMATEX format)
    {
        _channels = format.nChannels;
        SampleRate = (int)format.nSamplesPerSec;
        _callback = OnWaveIn;

        var fmt = format;
        var rc = waveInOpen(out _handle, deviceIndex, ref fmt, _callback, IntPtr.Zero, CALLBACK_FUNCTION);
        if (rc != MMSYSERR_NOERROR)
        {
            Error = Describe(rc);
            return;
        }

        var bytesPerBuffer = Math.Max(1024, SampleRate * BufferMs / 1000 * _channels * 2);
        try
        {
            for (var i = 0; i < BufferCount; i++)
            {
                var buf = new WaveBuffer { Bytes = bytesPerBuffer, Data = Marshal.AllocHGlobal(bytesPerBuffer) };
                buf.Header = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEHDR>());
                var header = new WAVEHDR { lpData = buf.Data, dwBufferLength = (uint)bytesPerBuffer };
                Marshal.StructureToPtr(header, buf.Header, false);

                if (waveInPrepareHeader(_handle, buf.Header, (uint)Marshal.SizeOf<WAVEHDR>()) != MMSYSERR_NOERROR)
                {
                    Marshal.FreeHGlobal(buf.Header);
                    Marshal.FreeHGlobal(buf.Data);
                    Error = "MME 无法准备录音缓冲区";
                    CloseDevice();
                    return;
                }
                _buffers.Add(buf);
                if (waveInAddBuffer(_handle, buf.Header, (uint)Marshal.SizeOf<WAVEHDR>()) != MMSYSERR_NOERROR)
                {
                    Error = "MME 无法提交录音缓冲区";
                    CloseDevice();
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Error = ex.GetBaseException().Message;
            CloseDevice();
            return;
        }

        IsAvailable = true;
    }

    public void Start()
    {
        if (!IsAvailable || _handle == IntPtr.Zero) return;
        try { waveInStart(_handle); } catch { /* 设备被拔掉 */ }
    }

    public bool TryRead(out WasapiAudioCapture.AudioPacket packet)
    {
        lock (_gate)
        {
            if (_queue.Count > 0) { packet = _queue.Dequeue(); return true; }
        }
        packet = default;
        return false;
    }

    public void DiscardPending()
    {
        lock (_gate) _queue.Clear();
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        CloseDevice();
    }

    private void CloseDevice()
    {
        var handle = _handle;
        _handle = IntPtr.Zero;
        if (handle != IntPtr.Zero)
        {
            try { waveInReset(handle); } catch { }
            lock (_callbackLock)
            {
                foreach (var buf in _buffers)
                {
                    try { waveInUnprepareHeader(handle, buf.Header, (uint)Marshal.SizeOf<WAVEHDR>()); } catch { }
                    Marshal.FreeHGlobal(buf.Header);
                    Marshal.FreeHGlobal(buf.Data);
                }
            }
            try { waveInClose(handle); } catch { }
        }
        else
        {
            foreach (var buf in _buffers)
            {
                Marshal.FreeHGlobal(buf.Header);
                Marshal.FreeHGlobal(buf.Data);
            }
        }
        _buffers.Clear();
        IsAvailable = false;
    }

    private void OnWaveIn(IntPtr hwi, uint msg, IntPtr instance, IntPtr param1, IntPtr param2)
    {
        _ = hwi; _ = instance; _ = param2;
        if (msg != WIM_DATA || _closed) return;
        try
        {
            lock (_callbackLock)
            {
                if (_closed) return;
                var header = Marshal.PtrToStructure<WAVEHDR>(param1);
                var recorded = (int)header.dwBytesRecorded;
                if (recorded > 0 && header.lpData != IntPtr.Zero)
                {
                    var src = new byte[recorded];
                    Marshal.Copy(header.lpData, src, 0, recorded);
                    var frames = Math.Max(1, recorded / (_channels * 2));

                    // 单声道 → 立体声；立体声原样
                    var pcm = new byte[frames * 2 * 2];
                    if (_channels == 1)
                    {
                        for (var i = 0; i < frames; i++)
                        {
                            var lo = src[i * 2];
                            var hi = src[i * 2 + 1];
                            var o = i * 4;
                            pcm[o] = lo; pcm[o + 1] = hi;
                            pcm[o + 2] = lo; pcm[o + 3] = hi;
                        }
                    }
                    else
                    {
                        System.Buffer.BlockCopy(src, 0, pcm, 0, Math.Min(src.Length, pcm.Length));
                    }

                    lock (_gate)
                    {
                        var startUs = _frames * 1_000_000L / Math.Max(1, SampleRate);
                        _queue.Enqueue(new WasapiAudioCapture.AudioPacket(pcm, pcm.Length, startUs));
                        _frames += frames;
                        while (_queue.Count > 400) _queue.Dequeue(); // ≈ 4 秒上限
                    }
                }

                // 重新挂回循环缓冲
                if (!_closed && _handle != IntPtr.Zero)
                    waveInAddBuffer(_handle, param1, (uint)Marshal.SizeOf<WAVEHDR>());
            }
        }
        catch
        {
            // 回调里绝不抛出：异常会让录音线程直接死掉
        }
    }

    /// <summary>在 MME 设备里找名字匹配的麦克风；找不到就用系统默认（WAVE_MAPPER）。</summary>
    private static int FindDevice(string? wasapiName)
    {
        if (string.IsNullOrWhiteSpace(wasapiName)) return WAVE_MAPPER;
        try
        {
            var count = waveInGetNumDevs();
            var want = Normalize(wasapiName);
            var fallback = WAVE_MAPPER;
            for (var i = 0; i < count; i++)
            {
                if (waveInGetDevCapsW((uint)i, out var caps, (uint)Marshal.SizeOf<WAVEINCAPS>()) != MMSYSERR_NOERROR)
                    continue;
                var name = Normalize(caps.szPname ?? "");
                if (name.Length == 0) continue;
                if (name == want) return i;
                // MME 名称在旧驱动上会被截断到 31 字符，退一步用前缀匹配
                if (name.Length >= 12 && want.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return i;
                if (want.Length >= 12 && name.StartsWith(want, StringComparison.OrdinalIgnoreCase)) return i;
            }
            return fallback;
        }
        catch
        {
            return WAVE_MAPPER;
        }
    }

    private static string Normalize(string name)
    {
        var arr = name.Where(c => !char.IsWhiteSpace(c)).ToArray();
        return new string(arr);
    }

    private static string Describe(int code) => code switch
    {
        4 => "MME 麦克风已被其他程序独占",
        2 => "MME 找不到指定麦克风",
        3 => "MME 麦克风被禁用",
        6 => "MME 没有可用的录音驱动",
        7 => "MME 内存不足",
        32 => "MME 不支持该录音格式",
        _ => $"MME 打开麦克风失败（错误码 {code}）",
    };

    // ==================== WinMM 互操作 ====================

    private delegate void WaveInProc(IntPtr hwi, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WAVEINCAPS
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int waveInGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int waveInGetDevCapsW(uint uDeviceID, out WAVEINCAPS caps, uint cbCaps);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int waveInOpen(out IntPtr hwi, int uDeviceID, ref WAVEFORMATEX pwfx,
        WaveInProc dwCallback, IntPtr dwInstance, int dwFlags);

    [DllImport("winmm.dll")]
    private static extern int waveInPrepareHeader(IntPtr hwi, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern int waveInAddBuffer(IntPtr hwi, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern int waveInStart(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInReset(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInClose(IntPtr hwi);
}
