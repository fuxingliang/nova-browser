using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nova.Browser.Recording;

/// <summary>
/// 一路 WASAPI 采集：
/// - <c>loopback=true</c>：采集默认**播放设备**的环路流（系统声音 / 网页视频 / 音乐），
///   取样点在系统音量之后，故读取端点音量做补偿，把电平还原成内容原始电平。
/// - <c>loopback=false</c>：采集默认**录音设备**（麦克风），用于录课时录入老师讲课声音。
///
/// 设计要点：
/// - 以设备**原生混音格式**初始化（共享模式唯一必然被接受的格式，不依赖任何引擎格式转换），
///   读到的数据自行归一化 → 下混立体声 → PCM16。支持 float32 / PCM16 / PCM24 / PCM32。
/// - 时间戳取自 <c>IAudioCaptureClient::GetBuffer</c> 的 pu64QPCPosition（文档明确为 100ns 单位），
///   与录屏的 Stopwatch 同一时钟源 → 音画天然同步，不靠采样数累加（后者会随设备时钟漂移）。
/// - **音量补偿（仅环路）**：环路取样点在系统音量之后（实测：设备音量 0 时环路立即完全静音，
///   且采集电平严格正比于系统音量），故录到的电平 = 内容 × 系统音量线性增益；
///   而回放时同一设备会**再乘一次**系统音量，导致成片听感比现场低一个系统音量的量级
///   （实测系统音量 −13.9 dB 时，录到的内容电平只剩 20.2%）。
///   这里读取端点音量（dB）并换算成线性增益取倒数，把信号还原成"内容原始电平"——
///   成片响度与现场听感一致，也不再随录制时的音量设置而变。原内容 ≤ 满幅，故补偿不会引入削波。
///   麦克风不做补偿：录音电平由系统输入增益决定，回放不再乘一次，补偿反而会放大底噪。
/// - 系统静音/无声时环路**不产出任何数据包**，因此本类只负责"报出真实时间戳的数据包"，
///   由调用方（ScreenRecorder / AudioMixer）按时间戳补静音，保证音轨与视频等长。
/// - COM 对象在某一线程创建就必须在该线程使用（单元封送要求），故整个"打开设备 + 读包"
///   都跑在自建线程上；跨线程只通过加锁队列传递已转换好的 PCM。
/// </summary>
internal sealed class WasapiAudioCapture : IAudioCaptureSource
{
    /// <summary>一个已转换好的音频包：PCM16 立体声交错数据 + 该包首帧在"采集时间轴"上的偏移（微秒）。</summary>
    public readonly record struct AudioPacket(byte[] Pcm, int ByteCount, long StartUs);

    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    private const uint AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR = 0x4;
    private const uint CLSCTX_ALL = 0x17;
    private const int eRender = 0, eCapture = 1, eConsole = 0;
    private const int AUDCLNT_SHAREMODE_SHARED = 0;

    private const int MaxQueuedPackets = 400; // ≈4 秒；消费端卡住时丢弃最旧数据，避免内存无界增长

    /// <summary>补偿增益刷新间隔：录制过程中用户可能调整音量，需持续跟随。</summary>
    private const int GainRefreshMs = 250;

    /// <summary>补偿增益上限（+40 dB）：音量极低时不无限放大，避免把底噪提成噪声。</summary>
    private const float MaxGain = 100f;

    private readonly object _gate = new();
    private readonly Queue<AudioPacket> _queue = new();
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly ManualResetEventSlim _startGate = new(false);
    private readonly bool _loopback;
    private readonly string? _deviceId;

    private Thread? _thread;
    private volatile bool _stop;
    private IAudioClient? _client;          // 仅采集线程访问
    private IAudioCaptureClient? _capture;  // 仅采集线程访问
    private IAudioEndpointVolume? _endpointVolume; // 端点音量（用于还原被系统音量压低的电平）
    private float _gain = 1f;               // 音量补偿增益 = 1 / 端点音量（见类注释）
    private long _gainCheckedAt;            // 上次刷新增益的时刻（TickCount64）
    private float[] _srcBuf = [];           // 解码用临时缓冲（仅采集线程访问）
    private float[] _gainL = [];            // 每源声道 → 左声道增益（下混矩阵，仅采集线程访问）
    private float[] _gainR = [];

    private long _qpcBase100ns = -1;        // 首包 QPC（100ns），作为采集时间轴原点
    private long _framesRead;               // 采样数累加（时间戳不可用时的兜底时钟）
    private int _srcKind;                   // 0=float32 1=pcm16 2=pcm24 3=pcm32
    private int _srcChannels;
    private int _blockAlign;

    /// <summary>采集是否可用（设备打开且格式受支持）。false 时调用方应退化为"无声录像"。</summary>
    public bool IsAvailable { get; private set; }

    /// <summary>初始化失败原因（用于日志/提示），可用时为 null。</summary>
    public string? Error { get; private set; }

    /// <summary>PCM16 输出采样率（= 设备混音采样率）。</summary>
    public int SampleRate { get; private set; }

    /// <summary>PCM16 输出声道数（恒定 2：单声道复制、多声道下混）。</summary>
    public const int Channels = 2;

    /// <summary>构造即同步完成设备打开与格式探测（阻塞至多 2 秒），失败不抛异常而是 IsAvailable=false。</summary>
    /// <param name="loopback">true = 系统声音环路；false = 麦克风。</param>
    /// <param name="deviceId">指定录音设备（WASAPI 端点 ID）；空 = 系统默认设备。</param>
    public WasapiAudioCapture(bool loopback = true, string? deviceId = null)
    {
        _loopback = loopback;
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = loopback ? "Nova.WasapiLoopback" : "Nova.WasapiMic",
            Priority = ThreadPriority.AboveNormal, // 环路缓冲仅 22ms，读包要及时，否则丢数据
        };
        _thread.Start();
        _ready.Wait(2000);
    }

    /// <summary>开始采集（初始化完成后由外部显式调用，保证调用方已把写入器准备好）。</summary>
    public void Start()
    {
        if (IsAvailable) _startGate.Set();
    }

    /// <summary>取一个已转换的音频包；无数据返回 false。</summary>
    public bool TryRead(out AudioPacket packet)
    {
        lock (_gate)
        {
            if (_queue.Count > 0) { packet = _queue.Dequeue(); return true; }
        }
        packet = default;
        return false;
    }

    /// <summary>丢弃已缓存数据（暂停录制期间调用：暂停期不应产生音频）。</summary>
    public void DiscardPending()
    {
        lock (_gate) _queue.Clear();
    }

    public void Dispose()
    {
        _stop = true;
        _startGate.Set();
        try { _thread?.Join(1500); } catch { /* 线程已退出 */ }
        _thread = null;
        _ready.Dispose();
        _startGate.Dispose();
    }

    // ==================== 采集线程 ====================

    private void ThreadMain()
    {
        var comInitialized = false;
        try
        {
            Com.Ole32.CoInitializeEx(IntPtr.Zero, 0); // MTA：WASAPI 回调无跨单元封送需求
            comInitialized = true;

            if (!OpenDevice()) return;

            _ready.Set();          // 先让调用方拿到格式信息
            _startGate.Wait();     // 等调用方准备好写入器
            if (_stop || _client == null) return;

            if (_client.Start() < 0) { Error = "启动音频采集失败"; IsAvailable = false; return; }

            ReadLoop();

            try { _client.Stop(); } catch { /* 设备已失效 */ }
        }
        catch (Exception ex)
        {
            Error ??= ex.Message;
            IsAvailable = false;
        }
        finally
        {
            _ready.Set(); // 异常路径也要放行构造方，避免构造阻塞 2 秒
            try { if (_endpointVolume != null) Marshal.ReleaseComObject(_endpointVolume); } catch { }
            _endpointVolume = null;
            try { if (_client != null) Marshal.ReleaseComObject(_client); } catch { }
            _client = null;
            if (comInitialized) { try { Com.Ole32.CoUninitialize(); } catch { } }
        }
    }

    /// <summary>打开指定/默认的播放或录音设备 → 取混音格式 → 建采集流。成功返回 true。</summary>
    private bool OpenDevice()
    {
        var flow = _loopback ? eRender : eCapture;
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

        IMMDevice? device;
        if (_deviceId != null)
        {
            // 老师可在设置里固定某支麦克风；设备被拔出时明确报错，而不是悄悄换设备
            if (enumerator.GetDevice(_deviceId, out device) < 0 || device is null)
            {
                Error = "找不到所选麦克风（可能已拔出或被禁用），请到设置里重新选择";
                return false;
            }
        }
        else if (enumerator.GetDefaultAudioEndpoint(flow, eConsole, out device) < 0 || device is null)
        {
            Error = _loopback ? "未找到默认播放设备" : "未找到默认麦克风";
            return false;
        }

        var iid = typeof(IAudioClient).GUID;
        if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) < 0 || obj is not IAudioClient client)
        {
            Error = _loopback ? "无法访问音频设备" : "无法访问麦克风";
            return false;
        }
        _client = client;

        if (client.GetMixFormat(out var fmtPtr) < 0 || fmtPtr == IntPtr.Zero)
        {
            Error = "无法读取音频设备格式";
            return false;
        }

        if (!ParseFormat(fmtPtr, out var reason))
        {
            Error = reason;
            return false;
        }

        // 共享模式下用设备混音格式初始化：唯一必然被接受的格式（无需引擎格式转换/重采样）
        var flags = _loopback ? AUDCLNT_STREAMFLAGS_LOOPBACK : 0u;
        var hr = client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 0, 0, fmtPtr, IntPtr.Zero);
        if (hr < 0)
        {
            Error = _loopback
                ? $"音频设备不支持环路采集（0x{hr:X8}）"
                : hr switch
                {
                    unchecked((int)0x80070005) =>
                        "麦克风无法访问：请确认「设置 → 隐私和安全性 → 麦克风」允许桌面应用使用，并关闭正在独占麦克风的程序",
                    unchecked((int)0x88890008) => "麦克风的音频格式不受支持",
                    _ => $"麦克风不支持共享模式采集（0x{hr:X8}）",
                };
            return false;
        }

        var iidCapture = typeof(IAudioCaptureClient).GUID;
        if (client.GetService(ref iidCapture, out var capObj) < 0 || capObj is not IAudioCaptureClient capture)
        {
            Error = "无法创建音频采集对象";
            return false;
        }
        _capture = capture;

        // 端点音量：环路在音量之后取样，需读真实音量以便把电平还原成内容原始电平。
        // 麦克风不做补偿（输入电平就是最终电平，回放不会再次乘以系统音量）。
        // 读取失败只是不补偿（成片会偏小但完全正常），不影响录音可用性。
        if (_loopback)
        {
            var iidVolume = typeof(IAudioEndpointVolume).GUID;
            if (device.Activate(ref iidVolume, CLSCTX_ALL, IntPtr.Zero, out var volObj) >= 0
                && volObj is IAudioEndpointVolume endpointVolume)
            {
                _endpointVolume = endpointVolume;
                RefreshGain(force: true);
            }
        }

        IsAvailable = true;
        return true;
    }

    /// <summary>
    /// 刷新音量补偿增益（= 端点音量的线性增益之倒数）。
    /// 注意：<c>GetMasterVolumeLevelScalar</c> 返回的是"滑块位置"而非线性增益（Windows 音量曲线非线性，
    /// 实测 scalar=0.4 对应 −13.89 dB → 线性 0.202），故必须用 dB 值换算，否则会漏补约 8 dB。
    /// 环路取样点在系统音量之后，录到的电平已被该增益压低；除回去后成片存的是"内容原始电平"，
    /// 回放时只乘一次系统音量 → 与现场听感一致。读数不可用时增益取 1（宁可忠实偏小，也不放大噪声）。
    /// </summary>
    private void RefreshGain(bool force = false)
    {
        var volume = _endpointVolume;
        if (volume == null) return;

        var now = Environment.TickCount64;
        if (!force && now - _gainCheckedAt < GainRefreshMs) return;
        _gainCheckedAt = now;

        if (volume.GetMasterVolumeLevel(out var db) < 0)
        {
            _gain = 1f;
            return;
        }
        // 线性增益 = 10^(dB/20)；取倒数还原。下限 1 = 只补不削。
        _gain = Math.Clamp(MathF.Pow(10f, -db / 20f), 1f, MaxGain);
    }

    /// <summary>解析混音格式：确定采样类型/声道/采样率，并预计算下混增益矩阵。</summary>
    private bool ParseFormat(IntPtr fmtPtr, out string reason)
    {
        reason = "";
        var wf = Marshal.PtrToStructure<WAVEFORMATEX>(fmtPtr);
        var tag = wf.wFormatTag;
        var subFormat = Guid.Empty;
        uint mask = 0;
        if (tag == 0xFFFE && wf.cbSize >= 22) // WAVE_FORMAT_EXTENSIBLE
        {
            var ext = Marshal.PtrToStructure<WAVEFORMATEXTENSIBLE>(fmtPtr);
            subFormat = ext.SubFormat;
            mask = ext.dwChannelMask;
        }

        var isFloat = tag == 3 || (tag == 0xFFFE && subFormat == Com.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT);
        var isPcm = tag == 1 || (tag == 0xFFFE && subFormat == Com.KSDATAFORMAT_SUBTYPE_PCM);
        if (isFloat && wf.wBitsPerSample == 32) _srcKind = 0;
        else if (isPcm && wf.wBitsPerSample == 16) _srcKind = 1;
        else if (isPcm && wf.wBitsPerSample == 24) _srcKind = 2;
        else if (isPcm && wf.wBitsPerSample == 32) _srcKind = 3;
        else
        {
            reason = $"不支持的音频格式（tag=0x{tag:X4} bits={wf.wBitsPerSample}）";
            return false;
        }

        _srcChannels = wf.nChannels;
        _blockAlign = wf.nBlockAlign;
        SampleRate = (int)wf.nSamplesPerSec;
        if (_srcChannels < 1 || SampleRate <= 0 || _blockAlign <= 0)
        {
            reason = "音频设备格式异常";
            return false;
        }

        BuildDownmixMatrix(mask);
        return true;
    }

    /// <summary>
    /// 预计算"源声道 → 立体声"增益矩阵（标准 5.1→2.0 下混：中置/环绕各 ×0.707，LFE 丢弃）。
    /// 声道位置由 WAVEFORMATEXTENSIBLE 的声道掩码按位升序对应，掩码缺失时退化为取前两声道。
    /// </summary>
    private void BuildDownmixMatrix(uint mask)
    {
        var n = _srcChannels;
        _gainL = new float[n];
        _gainR = new float[n];

        if (n == 1) { _gainL[0] = 1f; _gainR[0] = 1f; return; }
        if (n == 2 || mask == 0)
        {
            // 立体声直接通过；多声道但无掩码时只取前两声道（保守，不做猜测性混音）
            for (var i = 0; i < n; i++)
            {
                _gainL[i] = i == 0 ? 1f : 0f;
                _gainR[i] = i == 1 ? 1f : 0f;
            }
            return;
        }

        const float k = 0.70710678f; // -3dB
        var idx = 0;
        for (var bit = 0; bit < 32 && idx < n; bit++)
        {
            var flag = 1u << bit;
            if ((mask & flag) == 0) continue;
            switch (flag)
            {
                case 0x1: case 0x40: _gainL[idx] = 1f; break;                 // FL / FLC
                case 0x2: case 0x80: _gainR[idx] = 1f; break;                 // FR / FRC
                case 0x4: _gainL[idx] = k; _gainR[idx] = k; break;            // FC 中置
                case 0x10: case 0x200: _gainL[idx] = k; break;                // BL / SL
                case 0x20: case 0x400: _gainR[idx] = k; break;                // BR / SR
                case 0x100: _gainL[idx] = 0.5f; _gainR[idx] = 0.5f; break;    // BC 后中
                default: break;                                              // 0x8 LFE 丢弃
            }
            idx++;
        }
    }

    /// <summary>读包循环：把每个数据包转换成立体声 PCM16 并带时间戳入队。</summary>
    private void ReadLoop()
    {
        var capture = _capture;
        if (capture == null) return;

        while (!_stop)
        {
            RefreshGain(); // 跟随音量变化（内部限流），使整段录音电平保持一致

            if (capture.GetNextPacketSize(out var pending) < 0) break;
            if (pending == 0) { Thread.Sleep(3); continue; } // 静音期拿不到包，稍后再试

            var hr = capture.GetBuffer(out var data, out var frames, out var flags, out _, out var qpc);
            if (hr < 0) break;

            try
            {
                if (frames > 0)
                {
                    var startUs = NextStartUs((long)qpc, flags);
                    var pcm = Convert(data, (int)frames, (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0);
                    Enqueue(new AudioPacket(pcm, pcm.Length, startUs));
                    _framesRead += frames;
                }
            }
            finally { capture.ReleaseBuffer(frames); }
        }
    }

    /// <summary>
    /// 本包首帧的时间戳（微秒，相对采集起点）。
    /// 必须用微秒而不是毫秒：设备包长常是 1024 帧（44100 下 23.2 ms、48000 下 21.3 ms），
    /// 换算成整数毫秒会把每包对齐误差放大到 1 ms（≈48 个样本），在混音时形成周期性的
    /// 空缺/重叠，听起来就是持续的"吱吱"杂音。
    /// QPC 不可用时退回采样数累加。
    /// </summary>
    private long NextStartUs(long qpc100ns, uint flags)
    {
        var bad = (flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) != 0 || qpc100ns <= 0;
        if (bad) return _framesRead * 1_000_000L / Math.Max(1, SampleRate);
        if (_qpcBase100ns < 0) _qpcBase100ns = qpc100ns;
        var rel = qpc100ns - _qpcBase100ns;
        return rel < 0 ? 0 : rel / 10; // 100ns → 微秒
    }

    private void Enqueue(AudioPacket packet)
    {
        lock (_gate)
        {
            while (_queue.Count >= MaxQueuedPackets) _queue.Dequeue(); // 消费端落后：丢最旧，保时序连续
            _queue.Enqueue(packet);
        }
    }

    /// <summary>源格式 → PCM16 立体声（归一化 → 下混 → 量化，不产生削波外的额外增益）。</summary>
    private byte[] Convert(IntPtr src, int frames, bool silent)
    {
        var samples = frames * Channels;
        var dst = new byte[samples * 2]; // 每个包独立分配：入队后由消费端持有，不能复用缓冲

        if (silent || src == IntPtr.Zero) return dst; // 全 0 即静音

        if (_srcBuf.Length < frames * _srcChannels) _srcBuf = new float[frames * _srcChannels];
        ReadSource(src, frames * _srcChannels);

        var n = _srcChannels;
        var gain = _gain; // 音量补偿：还原被系统音量压低的电平（在浮点域做，不损失量化精度）
        for (var i = 0; i < frames; i++)
        {
            var o = i * n;
            float l, r;
            if (n == 1) { l = r = _srcBuf[o]; }
            else
            {
                l = 0f; r = 0f;
                for (var c = 0; c < n; c++)
                {
                    var v = _srcBuf[o + c];
                    l += v * _gainL[c];
                    r += v * _gainR[c];
                }
            }
            var d = i * 4;
            var li = (int)Math.Clamp(l * gain * 32767f, -32768f, 32767f);
            var ri = (int)Math.Clamp(r * gain * 32767f, -32768f, 32767f);
            dst[d] = (byte)li; dst[d + 1] = (byte)(li >> 8);
            dst[d + 2] = (byte)ri; dst[d + 3] = (byte)(ri >> 8);
        }
        return dst;
    }

    /// <summary>按源采样类型把原始数据归一化为 [-1,1] 的 float（就地写入 _srcBuf）。</summary>
    private void ReadSource(IntPtr src, int count)
    {
        switch (_srcKind)
        {
            case 0: // IEEE float32
                Marshal.Copy(src, _srcBuf, 0, count);
                break;
            case 1: // PCM16
                {
                    var tmp = new short[count];
                    Marshal.Copy(src, tmp, 0, count);
                    for (var i = 0; i < count; i++) _srcBuf[i] = tmp[i] / 32768f;
                    break;
                }
            case 2: // PCM24（小端 3 字节）
                {
                    var bytes = new byte[count * 3];
                    Marshal.Copy(src, bytes, 0, bytes.Length);
                    for (var i = 0; i < count; i++)
                    {
                        var v = bytes[i * 3] | (bytes[i * 3 + 1] << 8) | (bytes[i * 3 + 2] << 16);
                        if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                        _srcBuf[i] = v / 8388608f;
                    }
                    break;
                }
            default: // PCM32
                {
                    var tmp = new int[count];
                    Marshal.Copy(src, tmp, 0, count);
                    for (var i = 0; i < count; i++) _srcBuf[i] = tmp[i] / 2147483648f;
                    break;
                }
        }
    }

    // ==================== WASAPI / COM 互操作 ====================

    /// <summary>WASAPI 与 ole32 的原生声明（仅本文件使用）。</summary>
    private static class Com
    {
        public static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00AA00389B71");
        public static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");

        public static class Ole32
        {
            [DllImport("ole32.dll", ExactSpelling = true)]
            public static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

            [DllImport("ole32.dll", ExactSpelling = true)]
            public static extern void CoUninitialize();
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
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

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WAVEFORMATEXTENSIBLE
    {
        public WAVEFORMATEX Format;
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints();
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice ppDevice);
        void RegisterEndpointNotificationCallback();
        void UnregisterEndpointNotificationCallback();
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        void OpenPropertyStore();
        void GetId();
        void GetState();
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity,
            IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags,
            out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    /// <summary>端点音量（endpointvolume.h 的 IAudioEndpointVolume，槽位顺序不可改动）。仅用 GetMasterVolumeLevel。</summary>
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify();
        void UnregisterControlChangeNotify();
        void GetChannelCount();
        void SetMasterVolumeLevel();
        void SetMasterVolumeLevelScalar();
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        void GetMasterVolumeLevelScalar();
        void SetChannelVolumeLevel(); void SetChannelVolumeLevelScalar();
        void GetChannelVolumeLevel(); void GetChannelVolumeLevelScalar();
        void SetMute(); void GetMute();
        void GetVolumeStepInfo(); void VolumeStepUp(); void VolumeStepDown();
        void QueryHardwareSupport(); void GetVolumeRange();
    }
}
