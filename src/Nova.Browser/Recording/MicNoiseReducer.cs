using System;

namespace Nova.Browser.Recording;

/// <summary>
/// 麦克风降噪：二阶高通（滤掉低频轰鸣/桌面震动）+ 自适应向下扩展器（安静时把底噪压下去）。
///
/// 只处理麦克风这一路，系统声音原样保留；所有状态跨包延续，因此必须按顺序逐包喂入。
///
/// 参数取向（按实测录音调）：
/// - 高通 100 Hz：教室里常见的空调/电流/桌面轰鸣集中在 100 Hz 以下，切掉不影响讲课清晰度；
/// - 扩展器阈值 = 追踪到的噪声底 × 3.16（+10 dB），最多压 18 dB：说话时基本不动，
///   句子之间把底噪收下去，避免"背景一直有嗡嗡声"的感觉；
/// - 起始 300 ms 先取最小能量作为噪声底，之后只允许缓慢上浮（1.0002/块），
///   防止把一句长话当成噪声底；阈值再夹到 [-60, -35] dBFS，避免极端设置把正常音量也压掉。
/// </summary>
internal sealed class MicNoiseReducer
{
    private const double HighPassHz = 100.0;
    private const double Q = 0.70710678;
    private const double ThresholdRatio = 3.16;  // +10 dB
    private const double MaxAttenuation = 0.126; // -18 dB
    private const double MinThreshold = 0.005;   // -46 dBFS：房间再安静也至少按这个门限收底噪
    private const double MaxThreshold = 0.0178;  // -35 dBFS
    private const double EnvelopeAttackMs = 5.0;
    private const double EnvelopeReleaseMs = 120.0;
    private const double GainAttackMs = 10.0;
    private const double GainReleaseMs = 300.0;

    private readonly int _sampleRate;
    private readonly int _blockFrames;
    private readonly double _b0, _b1, _b2, _a1, _a2;
    private readonly double[] _x1 = new double[2], _x2 = new double[2], _y1 = new double[2], _y2 = new double[2];
    private readonly double _envAttack, _envRelease, _gainAttack, _gainRelease;
    /// <summary>检测器的低频截止：用 300 Hz 以上能量判断"有没有人在说话"，避免低频轰鸣把门一直顶开。</summary>
    private readonly double _detCoef;
    private double _detPrevIn;
    private double _detPrevOut;

    private double _env;
    private double _gain = 1.0;
    private double _noiseFloor = -1.0;
    private double _blockSum;
    private int _blockCount;
    private int _blocksSeen;

    public MicNoiseReducer(int sampleRate)
    {
        _sampleRate = Math.Max(8000, sampleRate);
        _blockFrames = Math.Max(1, _sampleRate / 100); // 10 ms

        var w0 = 2 * Math.PI * HighPassHz / _sampleRate;
        var alpha = Math.Sin(w0) / (2 * Q);
        var cos = Math.Cos(w0);
        var a0 = 1 + alpha;
        _b0 = ((1 + cos) / 2) / a0;
        _b1 = (-(1 + cos)) / a0;
        _b2 = ((1 + cos) / 2) / a0;
        _a1 = (-2 * cos) / a0;
        _a2 = (1 - alpha) / a0;

        _envAttack = Coef(EnvelopeAttackMs);
        _envRelease = Coef(EnvelopeReleaseMs);
        _gainAttack = Coef(GainAttackMs);
        _gainRelease = Coef(GainReleaseMs);

        // 一阶高通（检测用）：RC = 1/(2π·300)，离散化后 y = a*(y[-1] + x - x[-1])
        var rc = 1.0 / (2 * Math.PI * 300.0);
        var dt = 1.0 / _sampleRate;
        _detCoef = rc / (rc + dt);
    }

    private double Coef(double ms) => Math.Exp(-1.0 / (_sampleRate * ms / 1000.0));

    /// <summary>就地处理一包 PCM16 立体声（交错），frames = pcm.Length / 2。</summary>
    public void Process(short[] pcm, int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            var o = i * 2;
            var l = HighPass(o, pcm[o] / 32768.0, 0);
            var r = HighPass(o + 1, pcm[o + 1] / 32768.0, 1);

            // 包络：只看 300 Hz 以上（语音主要能量），快速跟随、缓慢回落
            var mono = (l + r) * 0.5;
            var det = _detCoef * (_detPrevOut + mono - _detPrevIn);
            _detPrevIn = mono;
            _detPrevOut = det;
            var level = Math.Abs(det);
            var coef = level > _env ? _envAttack : _envRelease;
            _env = level + (_env - level) * coef;

            // 噪声底：起始 300 ms 取最小，之后极慢上浮
            _blockSum += level * level;
            if (++_blockCount >= _blockFrames)
            {
                var rms = Math.Sqrt(_blockSum / _blockCount);
                _blockSum = 0;
                _blockCount = 0;
                if (_noiseFloor < 0) _noiseFloor = rms;
                else if (_blocksSeen < 30) _noiseFloor = Math.Min(_noiseFloor, rms);
                else _noiseFloor = Math.Min(rms, _noiseFloor * 1.0002);
                _blocksSeen++;
            }

            var threshold = Math.Clamp(_noiseFloor * ThresholdRatio, MinThreshold, MaxThreshold);
            var target = _env >= threshold
                ? 1.0
                : Math.Max(MaxAttenuation, (_env / threshold) * (_env / threshold)); // 向下扩展约 2:1
            var gcoef = target > _gain ? _gainAttack : _gainRelease;
            _gain = target + (_gain - target) * gcoef;

            var gl = (int)Math.Clamp(l * _gain * 32767.0, -32768, 32767);
            var gr = (int)Math.Clamp(r * _gain * 32767.0, -32768, 32767);
            pcm[o] = (short)gl;
            pcm[o + 1] = (short)gr;
        }
    }

    private double HighPass(int channel, double x, int state)
    {
        var y = _b0 * x + _b1 * _x1[state] + _b2 * _x2[state] - _a1 * _y1[state] - _a2 * _y2[state];
        _x2[state] = _x1[state];
        _x1[state] = x;
        _y2[state] = _y1[state];
        _y1[state] = y;
        return y;
    }
}
