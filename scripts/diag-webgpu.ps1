# 验证 HWND 托管后网页渲染仍走 GPU：滚动/刷新网页期间采样 GPU Engine 计数器，
# msedgewebview2（网页渲染进程）应有 3D 活动，Nova.exe（外壳，软件渲染）应保持零。
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class GpuSim {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] public struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; }
    [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public InputUnion u; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUT[] p, int cb);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern void keybd_event(byte k, byte s, uint f, IntPtr e);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
    public static void Move(int x, int y) {
        var inp = new INPUT[1]; inp[0].type = 0;
        inp[0].u.mi.dx = x * 65535 / (GetSystemMetrics(0) - 1);
        inp[0].u.mi.dy = y * 65535 / (GetSystemMetrics(1) - 1);
        inp[0].u.mi.dwFlags = 0x8001; // ABSOLUTE+MOVE
        SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
    }
    public static void Wheel(int delta) {
        var inp = new INPUT[1]; inp[0].type = 0;
        inp[0].u.mi.mouseData = (uint)delta;
        inp[0].u.mi.dwFlags = 0x0800; // WHEEL
        SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
    }
}
"@
[GpuSim]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null

$nova = Get-Process Nova | Select-Object -First 1
$hwnd = $nova.MainWindowHandle
$wv2 = @(Get-Process msedgewebview2 -ErrorAction SilentlyContinue | ForEach-Object Id)

# Alt 技巧抢前台，鼠标移到内容区中央
[GpuSim]::keybd_event(0x12, 0, 0, [IntPtr]::Zero); [GpuSim]::keybd_event(0x12, 0, 2, [IntPtr]::Zero)
[GpuSim]::SetForegroundWindow($hwnd) | Out-Null
Start-Sleep -Milliseconds 400
$rr = New-Object GpuSim+RECT
[GpuSim]::GetWindowRect($hwnd, [ref]$rr) | Out-Null
$cx = [int](($rr.L + $rr.R) / 2); $cy = [int](($rr.T + $rr.B) / 2) + 100
[GpuSim]::Move($cx, $cy)
Start-Sleep -Milliseconds 300

$novaMax = 0; $webMax = 0
function Sample {
    $c = Get-Counter '\GPU Engine(*)\Utilization Percentage' -ErrorAction SilentlyContinue
    foreach ($s in $c.CounterSamples) {
        if ($s.CookedValue -le 0) { continue }
        if ($s.Path -match 'pid_(\d+)') {
            $pid_ = [int]$Matches[1]
            if ($pid_ -eq $nova.Id) { $script:novaMax = [Math]::Max($script:novaMax, $s.CookedValue) }
            elseif ($wv2 -contains $pid_) { $script:webMax = [Math]::Max($script:webMax, $s.CookedValue) }
        }
    }
}

# 阶段1：滚轮上下滚动 3s
for ($i = 0; $i -lt 10; $i++) {
    [GpuSim]::Wheel(-120 * 3); Start-Sleep -Milliseconds 150
    [GpuSim]::Wheel(120 * 3);  Start-Sleep -Milliseconds 150
    Sample
}
# 阶段2：F5 刷新（整页重绘）再采样 4s
[GpuSim]::keybd_event(0x74, 0, 0, [IntPtr]::Zero); [GpuSim]::keybd_event(0x74, 0, 2, [IntPtr]::Zero)
for ($i = 0; $i -lt 8; $i++) { Start-Sleep -Milliseconds 500; Sample }

Write-Host ("webview2 GPU max = {0:N1}%   (网页渲染走 GPU)" -f $webMax)
Write-Host ("nova.exe GPU max = {0:N1}%   (外壳软件渲染)" -f $novaMax)
if ($webMax -gt 0) { Write-Host 'web rendering GPU-accelerated OK' } else { Write-Host 'web GPU not observed (page may be idle/static)' }
