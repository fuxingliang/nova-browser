using System;
using System.Collections.Generic;

namespace Nova.Browser.Recording;

/// <summary>
/// 录音混音：把「系统声音」与「麦克风」两路 WASAPI 采集混成一条 PCM16 立体声时间轴。
///
/// 设计要点：
/// - 以**输出帧**为唯一时间轴：每个包按自己的时间戳换算成输出帧位置后入队，
///   缺数据的位置天然是静音（系统静音时环路不产出任何包，正好靠这一点补齐）。
/// - 两路设备采样率通常相同（多为 48 kHz）；不同时对较低优先级的一路做线性重采样，
///   避免为了"可能的差异"引入第三方音频库。
/// - 暂停：<see cref="DiscardPending"/> 会丢掉缓存，并把时间戳整体平移已暂停时长，
///   恢复后不会把暂停期间的采集合成一大段静音。
/// - 由录屏线程按固定块（10 ms）拉取：先写音频再写画面，时间轴与画面严格一致。
/// </summary>
internal sealed class AudioMixer : IDisposable
{
    /// <summary>输出块长（毫秒）：AAC 一帧 1024 样本，10 ms 一块便于编码器及时取数。</summary>
    public const int BlockMs = 10;

    public const int Channels = 2;

    /// <summary>每路最多缓存 5 秒；设备时钟快于输出时间轴时丢弃最旧数据，防止无限堆积。</summary>
    private const int MaxBufferedFramesSeconds = 5;

    private readonly List<Source> _sources = [];
    private readonly int[] _mix;
    private readonly int _blockFrames;
    private MicNoiseReducer? _micReducer;

    /// <summary>输出采样率（优先取系统声音设备，其次麦克风）。</summary>
    public int SampleRate { get; }

    /// <summary>每块帧数（10 ms）。</summary>
    public int BlockFrames => _blockFrames;

    /// <summary>是否至少有一路可用；false 时调用方应退化为无声录像。</summary>
    public bool HasAudio => _sources.Count > 0;

    public bool HasSystem { get; }
    public bool HasMic { get; }
    public string? MicError { get; }

    /// <param name="withSystem">录制系统声音（环路）。</param>
    /// <param name="withMic">录制麦克风。</param>
    /// <param name="micDeviceId">指定麦克风设备 ID；空 = 系统默认。</param>
    /// <param name="micNoiseReduction">麦克风降噪（高通 + 自适应门限），只作用于麦克风这一路。</param>
    public AudioMixer(bool withSystem, bool withMic, string? micDeviceId = null, bool micNoiseReduction = true)
    {
        WasapiAudioCapture? system = null;
        IAudioCaptureSource? mic = null;
        try
        {
            if (withSystem)
            {
                var capture = new WasapiAudioCapture(loopback: true);
                if (capture.IsAvailable) system = capture;
                else capture.Dispose();
            }
            if (withMic)
            {
                // 先 WASAPI（可指定设备），失败自动退到 MME —— 与常见桌面录音程序同一条路
                mic = MicCapture.Open(micDeviceId, out var micError);
                if (mic == null) MicError = micError;
            }

            SampleRate = system?.SampleRate ?? mic?.SampleRate ?? 0;
            _blockFrames = Math.Max(1, SampleRate * BlockMs / 1000);
            _mix = new int[_blockFrames * Channels];

            if (system != null) _sources.Add(new Source(system));
            if (mic != null)
            {
                _sources.Add(new Source(mic) { IsMic = true });
                if (micNoiseReduction) _micReducer = new MicNoiseReducer(SampleRate);
            }
            HasSystem = system != null;
            HasMic = mic != null;
        }
        catch
        {
            system?.Dispose();
            mic?.Dispose();
            SampleRate = 0;
            _blockFrames = 1;
            _mix = new int[Channels];
            throw;
        }
    }

    public void Start()
    {
        foreach (var source in _sources) source.Capture.Start();
    }

    /// <summary>丢弃缓存，并把恢复后的第一包接到"已写入位置"之后（暂停期不产生音轨、也不留空档）。</summary>
    public void DiscardPending(long totalPausedMs)
    {
        _ = totalPausedMs; // 时间轴以"已写入帧数"为准，暂停时长本身无需单独记账
        foreach (var source in _sources)
        {
            source.Queue.Clear();
            source.BaseUs = -1;
            source.Anchor = source.Written;
            source.ResamplePhase = 0;
            source.LastL = 0;
            source.LastR = 0;
        }
    }

    /// <summary>
    /// 取一块（<see cref="BlockFrames"/> 帧）混音结果写入 <paramref name="dst"/>（PCM16 交错）。
    /// 没有数据的声道写 0（静音），保证音轨连续、与视频等长。
    /// </summary>
    public void Pull(byte[] dst)
    {
        var frames = _blockFrames;
        Array.Clear(_mix, 0, frames * Channels);

        foreach (var source in _sources)
        {
            Drain(source);
            MixSource(source, frames);
        }

        for (var i = 0; i < frames * Channels; i++)
        {
            var v = Math.Clamp(_mix[i], short.MinValue, short.MaxValue);
            var o = i * 2;
            dst[o] = (byte)v;
            dst[o + 1] = (byte)(v >> 8);
        }

        foreach (var source in _sources)
        {
            source.Written += frames;
            // 已经播过的整包及时丢掉（只保留跨块的那一个）
            while (source.Queue.Count > 0)
            {
                var head = source.Queue.Peek();
                if (head.Start + head.Frames <= source.Written) source.Queue.Dequeue();
                else break;
            }
        }
    }

    public void Dispose()
    {
        foreach (var source in _sources) source.Capture.Dispose();
        _sources.Clear();
    }

    // ==================== 内部 ====================

    private sealed class Source(IAudioCaptureSource capture)
    {
        public IAudioCaptureSource Capture { get; } = capture;
        /// <summary>麦克风这一路才做降噪。</summary>
        public bool IsMic { get; init; }
        public Queue<Entry> Queue { get; } = new();
        public long Written;
        /// <summary>首包时间戳（微秒）；-1 = 还没收到第一包。</summary>
        public double BaseUs = -1;
        /// <summary>本段采集合成的起点（暂停恢复后 = 已写入帧数）。</summary>
        public long Anchor;
        /// <summary>重采样相位（相对本包第 0 个源样本的位置，跨包延续，范围约 ±1）。</summary>
        public double ResamplePhase;
        /// <summary>上一包最后一个源样本：相位为负时与当前包首样本插值，保证包边界连续。</summary>
        public short LastL;
        public short LastR;
    }

    private sealed record Entry(long Start, short[] Pcm, int Frames);

    /// <summary>把一路采集里已到达的包换算成输出帧位置并入队。</summary>
    private void Drain(Source source)
    {
        var capture = source.Capture;
        while (capture.TryRead(out var packet))
        {
            if (source.BaseUs < 0) source.BaseUs = packet.StartUs;

            var srcFrames = packet.ByteCount / (Channels * 2);
            if (srcFrames <= 0) continue;

            // 用「包首/包尾的绝对时间」换算帧位置，包长取整不会逐包累积漂移；
            // 这一点对麦克风尤其重要：48000→44100 重采样时逐包四舍五入会周期性地多/少 1 帧。
            var srcRate = Math.Max(1, capture.SampleRate);
            var startFrame = FrameAt(source, packet.StartUs);
            var endFrame = FrameAt(source, packet.StartUs + srcFrames * 1_000_000.0 / srcRate);
            var frames = (int)Math.Max(0, endFrame - startFrame);
            if (frames <= 0) continue;

            var (pcm, made) = Convert(source, packet, srcRate, frames);
            if (made <= 0) continue;
            frames = made;
            if (source.IsMic && _micReducer != null) _micReducer.Process(pcm, frames);

            // 太迟（已被写成静音）就丢弃，保持与画面同步；太超前（设备时间戳异常）也丢弃
            if (startFrame + frames <= source.Written) continue;
            if (startFrame > source.Written + (long)SampleRate * MaxBufferedFramesSeconds) continue;

            var skip = 0;
            var count = frames;
            if (startFrame < source.Written)
            {
                skip = (int)(source.Written - startFrame);
                count -= skip;
                if (count <= 0) continue;
            }

            var samples = pcm;
            if (skip > 0)
            {
                samples = new short[count * Channels];
                Array.Copy(pcm, skip * Channels, samples, 0, count * Channels);
            }
            source.Queue.Enqueue(new Entry(startFrame + skip, samples, count));

            var limit = SampleRate * MaxBufferedFramesSeconds;
            while (source.Queue.Count > 600 || TotalFrames(source) > limit) source.Queue.Dequeue();
        }
    }

    /// <summary>采集时间轴上的微秒 → 输出帧位置（相对本段起点）。</summary>
    private long FrameAt(Source source, double us)
        => source.Anchor + (long)Math.Round(Math.Max(0, us - source.BaseUs) * SampleRate / 1_000_000.0);

    private static long TotalFrames(Source source)
    {
        long total = 0;
        foreach (var entry in source.Queue) total += entry.Frames;
        return total;
    }

    /// <summary>把一路已入队的样本叠加到混音缓冲（超出当前块的留在队列里等下一块）。</summary>
    private void MixSource(Source source, int frames)
    {
        while (source.Queue.Count > 0)
        {
            var entry = source.Queue.Peek();
            var srcOffset = (int)Math.Max(0, source.Written - entry.Start);
            if (srcOffset >= entry.Frames) { source.Queue.Dequeue(); continue; }

            var dstOffset = (int)Math.Max(0, entry.Start - source.Written);
            if (dstOffset >= frames) break;

            var count = Math.Min(entry.Frames - srcOffset, frames - dstOffset);
            var s = srcOffset * Channels;
            var d = dstOffset * Channels;
            for (var i = 0; i < count * Channels; i++) _mix[d + i] += entry.Pcm[s + i];

            if (srcOffset + count >= entry.Frames) { source.Queue.Dequeue(); continue; }
            break; // 跨块：剩余部分下一块继续
        }
    }

    /// <summary>
    /// 源 PCM16 包 → 输出采样率的 PCM16 立体声，输出帧数由调用方按时间戳算出。
    ///
    /// 重采样必须**跨包连续**：固定步长 = 源采样率 / 输出采样率，相位在包之间传递，
    /// 并用上一包最后一个样本补齐相位为负的部分。若像早期那样每包用 srcFrames/frames
    /// 当步长、相位每包归零，包边界会出现 0.2–0.5 个样本的相位跳变——
    /// 实测 1 kHz 单音的失真从 SNR 53 dB 掉到 29.6 dB，听感就是持续的发毛/沙沙声
    /// （系统声音与输出同采样率时不经过重采样，所以只有麦克风这一路有问题）。
    /// </summary>
    private (short[] Pcm, int Frames) Convert(Source source, WasapiAudioCapture.AudioPacket packet,
        int sourceRate, int frames)
    {
        var srcFrames = packet.ByteCount / (Channels * 2);
        if (srcFrames <= 0 || frames <= 0) return ([], 0);

        var src = new short[srcFrames * Channels];
        Buffer.BlockCopy(packet.Pcm, 0, src, 0, packet.ByteCount);
        if (sourceRate == SampleRate || sourceRate <= 0)
        {
            source.ResamplePhase = 0;
            if (srcFrames == frames) return (src, srcFrames);
            // 设备时钟与输出时间轴的微小差异：整包对齐到目标帧数（多退少补），避免块边界错位
            var fit = new short[frames * Channels];
            Array.Copy(src, fit, Math.Min(src.Length, fit.Length));
            source.LastL = src[(srcFrames - 1) * Channels];
            source.LastR = src[(srcFrames - 1) * Channels + 1];
            return (fit, frames);
        }

        var step = (double)sourceRate / SampleRate; // 每个输出样本对应的源样本数
        var phase = source.ResamplePhase;
        var lastL = source.LastL;
        var lastR = source.LastR;
        var dst = new short[frames * Channels];

        for (var i = 0; i < frames; i++)
        {
            var pos = phase + i * step;
            short l0, r0, l1, r1;
            double f;

            if (pos < 0)
            {
                // 包首之前：用上一包最后一个样本与当前包首样本插值
                f = pos + 1.0;
                l0 = lastL; r0 = lastR;
                l1 = src[0]; r1 = src[1];
            }
            else
            {
                var i0 = (int)pos;
                if (i0 >= srcFrames - 1)
                {
                    i0 = srcFrames - 1;
                    f = 0;
                    l0 = src[i0 * Channels]; r0 = src[i0 * Channels + 1];
                    l1 = l0; r1 = r0;
                }
                else
                {
                    f = pos - i0;
                    var a = i0 * Channels;
                    l0 = src[a]; r0 = src[a + 1];
                    l1 = src[a + Channels]; r1 = src[a + Channels + 1];
                }
            }

            dst[i * Channels] = (short)Math.Round(l0 + (l1 - l0) * f);
            dst[i * Channels + 1] = (short)Math.Round(r0 + (r1 - r0) * f);
        }

        source.ResamplePhase = phase + frames * step - srcFrames;
        if (Math.Abs(source.ResamplePhase) > step) source.ResamplePhase = 0; // 丢包等异常：重新对齐
        source.LastL = src[(srcFrames - 1) * Channels];
        source.LastR = src[(srcFrames - 1) * Channels + 1];
        return (dst, frames);
    }
}
