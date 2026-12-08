using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace Nova.Browser.Recording;

/// <summary>一路可读取的录音源（WASAPI 或 WinMM/MME），供 <see cref="AudioMixer"/> 统一消费。</summary>
internal interface IAudioCaptureSource : IDisposable
{
    /// <summary>采集是否可用（设备已打开）。false 时调用方应退化为无声或另一后端。</summary>
    bool IsAvailable { get; }

    /// <summary>打开失败的原因（可用时为 null）。</summary>
    string? Error { get; }

    /// <summary>PCM16 输出采样率。</summary>
    int SampleRate { get; }

    /// <summary>开始采集。</summary>
    void Start();

    /// <summary>取一个已转换的 PCM16 立体声包；无数据返回 false。</summary>
    bool TryRead(out WasapiAudioCapture.AudioPacket packet);

    /// <summary>丢弃已缓存数据（暂停录制时调用）。</summary>
    void DiscardPending();
}

/// <summary>
/// 麦克风采集入口：先走 WASAPI（共享模式，可精确指定设备、拿到真实时间戳），
/// 失败时退回 WinMM（MME）——和很多能正常录音的桌面程序走的是同一条老路径，
/// 在驱动 / 独占 / 格式奇怪导致 WASAPI 打不开时仍能录到声音。
/// </summary>
internal static class MicCapture
{
    /// <summary>打开麦克风；两种后端都失败时返回 null，并通过 <paramref name="error"/> 给出 WASAPI 的原因。</summary>
    /// <param name="deviceId">WASAPI 端点 ID；空 = 系统默认。</param>
    public static IAudioCaptureSource? Open(string? deviceId, out string? error)
    {
        var wasapi = new WasapiAudioCapture(loopback: false, deviceId);
        if (wasapi.IsAvailable)
        {
            error = null;
            return wasapi;
        }

        var wasapiError = wasapi.Error;
        wasapi.Dispose();

        // MME 用设备名匹配（waveIn 拿不到 WASAPI 端点 ID）
        var name = WasapiDevices.NameOf(deviceId);
        var mme = WinMmMicCapture.TryOpen(name, out var mmeError);
        if (mme != null)
        {
            error = null;
            return mme;
        }

        error = string.IsNullOrWhiteSpace(mmeError) || string.IsNullOrWhiteSpace(wasapiError)
            ? wasapiError ?? mmeError
            : wasapiError + "（MME 备用通道： " + mmeError + "）";
        return null;
    }
}

/// <summary>
/// Windows「麦克风」隐私开关（设置 → 隐私和安全性 → 麦克风 → 让桌面应用访问你的麦克风）。
/// 关闭时所有桌面程序（Nova、Python 录音工具、OBS…）都会在打开设备时被拒绝（E_ACCESSDENIED）。
/// </summary>
internal static class MicPermission
{
    private const string KeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone\NonPackaged";

    /// <summary>桌面应用是否被系统禁止使用麦克风。</summary>
    public static bool DesktopBlocked()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return string.Equals(key?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false; // 读不到就不下结论，交给实际打开设备的错误提示
        }
    }

    /// <summary>打开系统麦克风隐私设置页。</summary>
    public static void OpenSettings()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:privacy-microphone") { UseShellExecute = true }); }
        catch { /* 系统设置打不开不影响其它功能 */ }
    }
}
