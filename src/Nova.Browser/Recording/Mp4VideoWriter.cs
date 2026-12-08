using System;
using System.Runtime.InteropServices;

namespace Nova.Browser.Recording;

/// <summary>
/// H.264 / MP4 视频写入器（Windows Media Foundation SinkWriter，业界标准做法）：
/// - 输入：RGB32（BGRA，自上而下）原始帧——由 MF 自动插入 Color Converter + H.264 编码器，
///   无需自研编码，也无需外部 ffmpeg 依赖
/// - 可选音频轨：输出 AAC、输入 PCM16（SinkWriter 不做重采样，故输入/输出采样率必须一致）
/// - 输出：标准 MP4（H.264 Main Profile + AAC-LC），Windows 播放器 / 浏览器 / VLC / 剪辑软件均可直接打开
/// - 时间戳：调用方按"真实经过时间"（毫秒，已扣除暂停）传入 → 掉帧时播放器自动定格上次画面，
///   成片时长与现实一致（不会因为掉帧而"快放"）
/// - 线程约定：所有方法必须在同一个线程调用（采集线程）。Finalize 才写出 moov，
///   中途异常会留下不可播放的残片 → 调用方应删除该文件
/// </summary>
internal sealed class Mp4VideoWriter : IDisposable
{
    private readonly Mf.IMFSinkWriter _writer;
    private readonly Mf.IMFSample _sample;
    private readonly Mf.IMFMediaBuffer _buffer;
    private readonly int _audioStreamIndex = -1;
    private readonly int _audioSampleRate;
    private readonly int _audioBlockAlign;            // = 声道数 × 2（PCM16）
    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;         // = width * 4（自上而下，行距恒正）
    private readonly long _frameDuration; // 单帧时长（100ns）：常量，真实节奏由时间戳决定
    private long _lastTime = -1;          // 上一帧时间戳（100ns），保证严格递增
    private long _lastAudioTime = -1;     // 上一音频时间戳（100ns），同样要求严格递增
    private bool _completed;
    private bool _disposed;

    /// <summary>本次录像是否带音轨（音频流添加成功才为 true）。</summary>
    public bool HasAudio => _audioStreamIndex >= 0;

    /// <summary>true = 编码器按"自下而上"解释输入（仅当显式行距被拒时的兜底路径），写入时自动翻行。</summary>
    public bool BottomUp { get; private set; }

    /// <summary>H.264 要求宽高为偶数（yuv420 色度下采样）。调用方需先对齐尺寸。</summary>
    public static (int Width, int Height) NormalizeSize(int width, int height)
        => (Math.Max(2, width - width % 2), Math.Max(2, height - height % 2));

    /// <summary>按分辨率/帧率估算码率（H.264 屏幕内容压缩率高，0.1 bit/像素/帧足够清晰）。</summary>
    public static int SuggestBitrate(int width, int height, int fps)
    {
        var raw = (long)width * height * fps / 10; // ≈ 0.1 bit/px/frame
        return (int)Math.Clamp(raw, 1_500_000, 20_000_000);
    }

    /// <summary>音频码率：立体声 128kbps（业界常用的"透明"码率），单声道 64kbps。</summary>
    public static int SuggestAudioBitrate(int channels) => channels >= 2 ? 128_000 : 64_000;

    public Mp4VideoWriter(string path, int width, int height, int fps, int bitrate,
        int audioSampleRate = 0, int audioChannels = 0)
    {
        if (width < 2 || height < 2) throw new ArgumentException("录屏区域过小");
        if ((width & 1) != 0 || (height & 1) != 0) throw new ArgumentException("H.264 要求宽高为偶数");
        _width = width;
        _height = height;
        _stride = width * 4;
        _frameDuration = 10_000_000L / Math.Max(1, fps);
        _audioSampleRate = audioSampleRate;
        _audioBlockAlign = Math.Max(1, audioChannels) * 2;

        var hr = Mf.MFStartup(Mf.MF_VERSION, 0);
        if (hr < 0) throw new InvalidOperationException("Media Foundation 初始化失败：" + Mf.Hr(hr));
        try
        {
            hr = Mf.MFCreateSinkWriterFromURL(path, IntPtr.Zero, IntPtr.Zero, out _writer);
            if (hr < 0) throw new InvalidOperationException("无法创建 MP4 写入器：" + Mf.Hr(hr));

            // 目标（编码输出）媒体类型：H.264
            Mf.Check(Mf.MFCreateMediaType(out var outType), "创建输出媒体类型");
            try
            {
                Mf.Check(outType.SetGUID(Mf.MF_MT_MAJOR_TYPE, Mf.MFMediaType_Video), "设置主类型");
                Mf.Check(outType.SetGUID(Mf.MF_MT_SUBTYPE, Mf.MFVideoFormat_H264), "设置编码格式");
                Mf.Check(outType.SetUINT32(Mf.MF_MT_AVG_BITRATE, bitrate), "设置码率");
                Mf.Check(outType.SetUINT32(Mf.MF_MT_INTERLACE_MODE, Mf.MFVideoInterlace_Progressive), "设置逐行");
                Mf.Check(outType.SetUINT32(Mf.MF_MT_MPEG2_PROFILE, Mf.MFVideoProfile_Main), "设置档次");
                Mf.Check(outType.SetUINT64(Mf.MF_MT_FRAME_SIZE, Mf.Pack(width, height)), "设置分辨率");
                Mf.Check(outType.SetUINT64(Mf.MF_MT_FRAME_RATE, Mf.Pack(fps, 1)), "设置帧率");
                Mf.Check(outType.SetUINT64(Mf.MF_MT_PIXEL_ASPECT_RATIO, Mf.Pack(1, 1)), "设置像素比");

                var hrAdd = _writer.AddStream(outType, out var streamIndex);
                if (hrAdd < 0) throw new InvalidOperationException("系统缺少 H.264 编码器：" + Mf.Hr(hrAdd));
                _streamIndex = streamIndex;
            }
            finally { Marshal.ReleaseComObject(outType); }

            // 输入媒体类型：RGB32（BGRA 自上而下原始帧）
            Mf.Check(Mf.MFCreateMediaType(out var inType), "创建输入媒体类型");
            try
            {
                Mf.Check(inType.SetGUID(Mf.MF_MT_MAJOR_TYPE, Mf.MFMediaType_Video), "设置主类型");
                Mf.Check(inType.SetGUID(Mf.MF_MT_SUBTYPE, Mf.MFVideoFormat_RGB32), "设置输入格式");
                Mf.Check(inType.SetUINT32(Mf.MF_MT_INTERLACE_MODE, Mf.MFVideoInterlace_Progressive), "设置逐行");
                Mf.Check(inType.SetUINT64(Mf.MF_MT_FRAME_SIZE, Mf.Pack(width, height)), "设置分辨率");
                Mf.Check(inType.SetUINT64(Mf.MF_MT_FRAME_RATE, Mf.Pack(fps, 1)), "设置帧率");
                Mf.Check(inType.SetUINT64(Mf.MF_MT_PIXEL_ASPECT_RATIO, Mf.Pack(1, 1)), "设置像素比");
                // 显式声明正向行距（自上而下）：与采集侧写入顺序一致，避免成片上下颠倒
                Mf.Check(inType.SetUINT32(Mf.MF_MT_DEFAULT_STRIDE, _stride), "设置行距");

                var hrIn = _writer.SetInputMediaType(_streamIndex, inType, IntPtr.Zero);
                if (hrIn < 0)
                {
                    // 极少数环境不接受显式行距属性：MF 对省略了 stride 的 RGB 会按"自下而上"处理
                    // （MFGetStrideForBitmapInfoType 对 RGB 返回负值），故置位 BottomUp 让写入时翻行补偿
                    hrIn = inType.DeleteItem(Mf.MF_MT_DEFAULT_STRIDE);
                    if (hrIn >= 0)
                    {
                        hrIn = _writer.SetInputMediaType(_streamIndex, inType, IntPtr.Zero);
                        if (hrIn >= 0) BottomUp = true;
                    }
                }
                if (hrIn < 0) throw new InvalidOperationException("输入格式不被接受：" + Mf.Hr(hrIn));
            }
            finally { Marshal.ReleaseComObject(inType); }

            // 音频轨（可选）：失败即抛出，由调用方退化为无声录像重建（保证成片始终可播放）
            if (audioSampleRate > 0 && audioChannels > 0)
                _audioStreamIndex = TryAddAudioStream(audioSampleRate, audioChannels);

            Mf.Check(_writer.BeginWriting(), "开始写入");

            // 复用同一个 sample / buffer：每帧只做像素拷贝，避免每帧分配（15fps 下 GC 压力为零）
            Mf.Check(Mf.MFCreateMemoryBuffer(_stride * _height, out _buffer), "创建帧缓冲");
            Mf.Check(Mf.MFCreateSample(out _sample), "创建帧样本");
            Mf.Check(_sample.AddBuffer(_buffer), "挂载帧缓冲");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// 添加 AAC 音频流（AAC 输出 + PCM16 输入）。SinkWriter 不做重采样，
    /// 故输入输出采样率必须一致（采集侧已按设备混音采样率输出）。
    /// 任何一步失败都直接抛出：调用方据此退化为"无声录像"重试，
    /// 避免留下"已加流但未配输入类型"的半残写入器（那会让 Finalize 整体失败）。
    /// </summary>
    private int TryAddAudioStream(int sampleRate, int channels)
    {
        Mf.Check(Mf.MFCreateMediaType(out var aOut), "创建音频输出类型");
        int streamIndex;
        try
        {
            Mf.Check(aOut.SetGUID(Mf.MF_MT_MAJOR_TYPE, Mf.MFMediaType_Audio), "设置音频主类型");
            Mf.Check(aOut.SetGUID(Mf.MF_MT_SUBTYPE, Mf.MFVideoFormat_AAC), "设置音频编码格式");
            Mf.Check(aOut.SetUINT32(Mf.MF_MT_AUDIO_BITS_PER_SAMPLE, 16), "设置音频位深");
            Mf.Check(aOut.SetUINT32(Mf.MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate), "设置音频采样率");
            Mf.Check(aOut.SetUINT32(Mf.MF_MT_AUDIO_NUM_CHANNELS, channels), "设置音频声道数");
            Mf.Check(aOut.SetUINT32(Mf.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, SuggestAudioBitrate(channels) / 8), "设置音频码率");
            Mf.Check(aOut.SetUINT32(Mf.MF_MT_AAC_PAYLOAD_TYPE, 0), "设置 AAC 载荷类型"); // 0 = 裸 AAC（MP4 要求）
            Mf.Check(aOut.SetUINT32(Mf.MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29), "设置 AAC 档次"); // AAC-LC
            Mf.Check(_writer.AddStream(aOut, out streamIndex), "添加音频流（系统可能缺少 AAC 编码器）");
        }
        finally { Marshal.ReleaseComObject(aOut); }

        Mf.Check(Mf.MFCreateMediaType(out var aIn), "创建音频输入类型");
        try
        {
            var blockAlign = channels * 2;
            Mf.Check(aIn.SetGUID(Mf.MF_MT_MAJOR_TYPE, Mf.MFMediaType_Audio), "设置音频输入主类型");
            Mf.Check(aIn.SetGUID(Mf.MF_MT_SUBTYPE, Mf.MFVideoFormat_PCM), "设置音频输入格式");
            Mf.Check(aIn.SetUINT32(Mf.MF_MT_AUDIO_BITS_PER_SAMPLE, 16), "设置音频输入位深");
            Mf.Check(aIn.SetUINT32(Mf.MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate), "设置音频输入采样率");
            Mf.Check(aIn.SetUINT32(Mf.MF_MT_AUDIO_NUM_CHANNELS, channels), "设置音频输入声道数");
            Mf.Check(aIn.SetUINT32(Mf.MF_MT_AUDIO_BLOCK_ALIGNMENT, blockAlign), "设置音频块对齐");
            Mf.Check(aIn.SetUINT32(Mf.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, sampleRate * blockAlign), "设置音频输入码率");
            Mf.Check(aIn.SetUINT32(Mf.MF_MT_ALL_SAMPLES_INDEPENDENT, 1), "设置音频样本独立");
            Mf.Check(_writer.SetInputMediaType(streamIndex, aIn, IntPtr.Zero), "设置音频输入格式");
        }
        finally { Marshal.ReleaseComObject(aIn); }

        return streamIndex;
    }

    private readonly int _streamIndex;

    /// <summary>写入一帧。<paramref name="timeMs"/> = 真实经过时间（已扣除暂停），决定成片节奏。</summary>
    public void WriteFrame(byte[] topDownBgra, long timeMs, int byteLength)
    {
        if (byteLength < _stride * _height)
            throw new ArgumentException("帧数据长度不足");

        Mf.Check(_buffer.Lock(out var ptr, out _, out _), "锁定帧缓冲");
        try
        {
            for (var y = 0; y < _height; y++)
            {
                var dstRow = BottomUp ? _height - 1 - y : y;
                Marshal.Copy(topDownBgra, y * _stride, IntPtr.Add(ptr, dstRow * _stride), _stride);
            }
        }
        finally { _buffer.Unlock(); }

        Mf.Check(_buffer.SetCurrentLength(_stride * _height), "设置数据长度");

        var hns = Math.Max(0, timeMs) * 10_000; // 毫秒 → 100ns
        if (hns <= _lastTime) hns = _lastTime + 1; // 严格递增（编码器要求单调时间戳）
        Mf.Check(_sample.SetSampleTime(hns), "设置时间戳");
        Mf.Check(_sample.SetSampleDuration(_frameDuration), "设置帧时长");
        Mf.Check(_writer.WriteSample(_streamIndex, _sample), "写入帧");
        _lastTime = hns;
    }

    /// <summary>
    /// 写入一段音频（PCM16 交错）。<paramref name="timeMs"/> 为该段首帧时间（已扣除暂停）。
    /// 静音段由调用方生成全 0 数据传入——这样系统静音期也能保持音轨与视频等长。
    /// 每次新建 sample/buffer：AAC 编码器是异步 MFT，会持有输入样本引用；
    /// 复用同一个样本对象会让它反复看到被改写的内容（实测导致 80% 以上音频样本被丢弃）。
    /// </summary>
    public void WriteAudio(byte[] pcm16, long timeMs, int byteLength)
    {
        if (_audioStreamIndex < 0) return;
        if (byteLength <= 0) return;

        var frames = byteLength / _audioBlockAlign; // 完整帧数（不足一帧的尾巴丢弃，避免解码错位）
        if (frames <= 0) return;
        byteLength = frames * _audioBlockAlign;

        Mf.Check(Mf.MFCreateMemoryBuffer(byteLength, out var buffer), "创建音频缓冲");
        try
        {
            Mf.Check(buffer.Lock(out var ptr, out _, out _), "锁定音频缓冲");
            try { Marshal.Copy(pcm16, 0, ptr, byteLength); }
            finally { buffer.Unlock(); }

            Mf.Check(buffer.SetCurrentLength(byteLength), "设置音频数据长度");

            Mf.Check(Mf.MFCreateSample(out var sample), "创建音频样本");
            try
            {
                Mf.Check(sample.AddBuffer(buffer), "挂载音频缓冲");

                var hns = Math.Max(0, timeMs) * 10_000;
                if (hns <= _lastAudioTime) hns = _lastAudioTime + 1;
                Mf.Check(sample.SetSampleTime(hns), "设置音频时间戳");
                Mf.Check(sample.SetSampleDuration(frames * 10_000_000L / Math.Max(1, _audioSampleRate)), "设置音频时长");
                Mf.Check(_writer.WriteSample(_audioStreamIndex, sample), "写入音频");
                _lastAudioTime = hns;
            }
            finally { Marshal.ReleaseComObject(sample); }
        }
        finally { Marshal.ReleaseComObject(buffer); }
    }

    /// <summary>收尾：写出 moov（索引）——不调用则文件不可播放。幂等。</summary>
    public void Complete()
    {
        if (_completed) return;
        _completed = true;
        Mf.Check(_writer.Finalize_(), "完成写入");
    }

    public void Dispose()
    {
        if (_disposed) return;
        try { Complete(); } catch { /* 收尾失败（如磁盘满）：文件不可播，由调用方删除 */ }
        _disposed = true;
        try { Marshal.ReleaseComObject(_sample); } catch { }
        try { Marshal.ReleaseComObject(_buffer); } catch { }
        try { Marshal.ReleaseComObject(_writer); } catch { }
        try { Mf.MFShutdown(); } catch { }
    }
}

/// <summary>
/// Media Foundation / SinkWriter 原生互操作（仅本文件使用）。
/// 接口按 COM vtable 顺序声明：未用到的成员也必须占位（名字随意），否则后续方法的槽位会错位。
/// </summary>
internal static class Mf
{
    public const int MF_VERSION = 0x00020070; // MF_SDK_VERSION(2) << 16 | MF_API_VERSION(0x70)
    public const int MFVideoInterlace_Progressive = 2;
    public const int MFVideoProfile_Main = 77; // eAVEncH264VProfile_Main（H.264 Main Profile）

    // ---- 属性键 / 格式 GUID（mfapi.h / mfidl.h 原值）----
    public static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    public static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    public static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");  // 'vids'
    public static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");  // 'auds'
    public static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71"); // 'H264'
    public static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71"); // D3DFMT_X8R8G8B8
    public static readonly Guid MFVideoFormat_AAC = new("00001610-0000-0010-8000-00AA00389B71"); // WAVE_FORMAT_AAC (0x1610)
    public static readonly Guid MFVideoFormat_PCM = new("00000001-0000-0010-8000-00AA00389B71"); // WAVE_FORMAT_PCM

    // ---- 音频媒体类型属性键 ----
    public static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    public static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    public static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    public static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    public static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    public static readonly Guid MF_MT_ALL_SAMPLES_INDEPENDENT = new("c9173739-5e56-461c-b713-46fb995cb95f");
    public static readonly Guid MF_MT_AAC_PAYLOAD_TYPE = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
    public static readonly Guid MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION = new("7632f0e6-9538-4d61-acda-ea29c8c14456");

    /// <summary>把两个 32 位值打包成一个 UINT64 属性值（MFSetAttributeSize / MFSetAttributeRatio 的等价实现）。</summary>
    public static long Pack(int high, int low) => ((long)high << 32) | (uint)low;

    public static string Hr(int hr) => "0x" + ((uint)hr).ToString("X8");

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException(what + " 失败：" + Hr(hr));
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFStartup(int version, int flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, int cInitialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateMemoryBuffer(int cbMaxLength, out IMFMediaBuffer ppBuffer);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    public static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int MFCreateSinkWriterFromURL(string pwszOutputURL, IntPtr pByteStream,
        IntPtr pAttributes, out IMFSinkWriter ppSinkWriter);

    // ---- COM 接口 ----
    // 槽位规则：vtable 前 3 槽是 IUnknown，其后按「原生声明顺序」依次排列。
    // 【关键】这里刻意「扁平声明」——不使用 C# 的接口继承（如 IMFSample : IMFAttributes）：
    //   实测 CLR 对 ComImport 接口继承算出的槽位与原生 vtable 不符，AddBuffer 被派发到
    //   IMFAttributes::GetBlobSize（返回 MF_E_ATTRIBUTENOTFOUND 0xC00D36E6），
    //   SetSampleTime 被派发到 GetDouble（空指针 → 访问冲突 0xC0000005）。
    //   因此把 IMFAttributes 的 30 个方法原样复制进每个派生接口，保证槽位严格对齐原生。
    //   —— 每个接口中那段「30 个属性方法」的顺序与个数都不可改动。
    // 所有实际调用的方法都带 [PreserveSig]，返回原生 HRESULT 交给 Mf.Check 判定；
    // 未使用的成员用无参 void 占位（永不被调用，签名不影响槽位）。

    [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFAttributes
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare();
        void GetUINT32(); void GetUINT64(); void GetDouble(); void GetGUID();
        void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize();
        void GetBlob(); void GetAllocatedBlob(); void GetUnknown();
        void SetItem();
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        void DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, int unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, long unValue);
        void SetDouble();
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        void SetString(); void SetBlob(); void SetUnknown();
        void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
    }

    [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFMediaType
    {
        // ↓ IMFAttributes 的 30 个方法（槽位 3~32），勿动
        void GetItem(); void GetItemType(); void CompareItem(); void Compare();
        void GetUINT32(); void GetUINT64(); void GetDouble(); void GetGUID();
        void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize();
        void GetBlob(); void GetAllocatedBlob(); void GetUnknown();
        void SetItem();
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        void DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, int unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, long unValue);
        void SetDouble();
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        void SetString(); void SetBlob(); void SetUnknown();
        void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
        // ↓ IMFMediaType 自身 5 个方法（槽位 33~37）
        void GetMajorType(); void IsCompressedFormat(); void IsEqual();
        void GetRepresentation(); void FreeRepresentation();
    }

    [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFSample
    {
        // ↓ IMFAttributes 的 30 个方法（槽位 3~32），勿动
        void GetItem(); void GetItemType(); void CompareItem(); void Compare();
        void GetUINT32(); void GetUINT64(); void GetDouble(); void GetGUID();
        void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize();
        void GetBlob(); void GetAllocatedBlob(); void GetUnknown();
        void SetItem();
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        void DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, int unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, long unValue);
        void SetDouble();
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        void SetString(); void SetBlob(); void SetUnknown();
        void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
        // ↓ IMFSample 自身 14 个方法（槽位 33~46）
        void GetSampleFlags(); void SetSampleFlags(); void GetSampleTime();
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        void GetSampleDuration();
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        void GetBufferCount(); void GetBufferByIndex(); void ConvertToContiguousBuffer();
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        void RemoveBufferByIndex(); void RemoveAllBuffers(); void GetTotalLength(); void CopyToBuffer();
    }

    [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out int pcbMaxLength, out int pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out int pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(int cbCurrentLength);
        void GetMaxLength();
    }

    [ComImport, Guid("3137F1CD-FE5E-4805-A5D8-FB477448CB3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFSinkWriter
    {
        // 注意：IMFSinkWriter 原生直接继承 IUnknown（不是 IMFAttributes），
        // 所以自身 11 个方法从槽位 3 开始，**不能**插入那段属性方法占位。
        [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out int pdwStreamIndex);
        [PreserveSig] int SetInputMediaType(int dwStreamIndex, IMFMediaType pInputMediaType, IntPtr pEncodingParameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(int dwStreamIndex, IMFSample pSample);
        void SendStreamTick(); void PlaceMarker(); void NotifyEndOfSegment(); void Flush();
        [PreserveSig] int Finalize_(); // 对应 IMFSinkWriter::Finalize（避开 C# 保留名）
        void GetServiceForStream(); void GetStatistics();
    }
}
