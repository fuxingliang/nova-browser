using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace Nova.Browser;

/// <summary>
/// 大屏底部起伏频谱：读取音乐 SVG 里的真实频段数据（28 段），插值成 64 条柱子；
/// 音乐暂停或尚未就绪时自动切换成柔和的律动，避免底部死板。
/// </summary>
public sealed class ShowcaseSpectrumView : FrameworkElement
{
    private const int Bars = 64;
    private readonly double[] _target = new double[Bars];
    private readonly double[] _cur = new double[Bars];
    private readonly double[] _peak = new double[Bars];
    private readonly LinearGradientBrush _bg;
    private readonly LinearGradientBrush _barBrush;
    private readonly SolidColorBrush _peakBrush;
    private readonly Pen _topLine;
    private double _clock, _lastLive = -10;
    private bool _live;

    public ShowcaseSpectrumView()
    {
        IsHitTestVisible = false;
        _bg = new LinearGradientBrush(
            Color.FromArgb(0, 6, 10, 20),
            Color.FromArgb(238, 5, 9, 18), 90);
        _bg.Freeze();

        var bar = new LinearGradientBrush
        {
            StartPoint = new Point(0, 1),
            EndPoint = new Point(0, 0),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(255, 255, 138, 60), 0),
                new GradientStop(Color.FromArgb(255, 255, 213, 79), 0.55),
                new GradientStop(Color.FromArgb(255, 255, 245, 200), 1),
            },
        };
        bar.Freeze();
        _barBrush = bar;

        _peakBrush = new SolidColorBrush(Color.FromArgb(210, 255, 245, 210));
        _peakBrush.Freeze();

        var line = new LinearGradientBrush(
            Color.FromArgb(0, 255, 213, 79),
            Color.FromArgb(130, 255, 213, 79), 0);
        line.Freeze();
        _topLine = new Pen(line, 1.5);
        _topLine.Freeze();
    }

    /// <summary>喂入 SVG 里 analyser 算出的频段值（0..1）。</summary>
    public void SetTargets(IReadOnlyList<double> src)
    {
        if (src.Count == 0) return;
        var max = 0.0;
        for (var i = 0; i < src.Count; i++) if (src[i] > max) max = src[i];
        if (max <= 0.02)
        {
            // 静音 / 尚未开播：让空闲律动接管
            _live = false;
            return;
        }
        for (var i = 0; i < Bars; i++)
        {
            var f = i / (double)(Bars - 1) * (src.Count - 1);
            var i0 = (int)Math.Floor(f);
            var i1 = Math.Min(src.Count - 1, i0 + 1);
            var t = f - i0;
            _target[i] = Math.Clamp(src[i0] * (1 - t) + src[i1] * t, 0, 1);
        }
        _live = true;
        _lastLive = _clock;
    }

    public void Update(double dt)
    {
        if (dt <= 0 || dt > 0.2) dt = 0.016;
        _clock += dt;
        if (_live && _clock - _lastLive > 0.9) _live = false;
        for (var i = 0; i < Bars; i++)
        {
            double tgt;
            if (_live)
            {
                tgt = Math.Pow(_target[i], 0.85);
            }
            else
            {
                var wave = 0.5 + 0.5 * Math.Sin(_clock * 2.1 + i * 0.42);
                var wave2 = 0.5 + 0.5 * Math.Sin(_clock * 3.4 - i * 0.27);
                tgt = (0.10 + 0.20 * wave + 0.08 * wave2) * (1 - i / (Bars * 1.7));
            }
            var k = _live ? 14 : 4;
            _cur[i] += (tgt - _cur[i]) * Math.Min(1, dt * k);
            if (_cur[i] >= _peak[i]) _peak[i] = _cur[i];
            else _peak[i] = Math.Max(_cur[i], _peak[i] - dt * 0.55);
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        dc.DrawRectangle(_bg, null, new Rect(0, 0, w, h));
        dc.DrawLine(_topLine, new Point(0, 0.75), new Point(w, 0.75));

        const double side = 120;
        var areaW = w - side * 2;
        var gap = 7.0;
        var barW = Math.Max(6, (areaW - gap * (Bars - 1)) / Bars);
        var maxH = h - 24;
        var baseY = h - 9;
        var x = side + Math.Max(0, (areaW - (barW * Bars + gap * (Bars - 1))) / 2);
        for (var i = 0; i < Bars; i++)
        {
            var bh = Math.Max(3, _cur[i] * maxH);
            dc.DrawRoundedRectangle(_barBrush, null, new Rect(x, baseY - bh, barW, bh), 3, 3);
            if (_peak[i] > 0.04)
            {
                var pk = Math.Max(bh, _peak[i] * maxH);
                dc.DrawRoundedRectangle(_peakBrush, null, new Rect(x, baseY - pk - 5, barW, 2.4), 1.2, 1.2);
            }
            var reflH = Math.Max(1.5, bh * 0.16);
            dc.DrawRectangle(_barBrush, null, new Rect(x, baseY + 2, barW, reflH));
            x += barW + gap;
        }
    }
}
