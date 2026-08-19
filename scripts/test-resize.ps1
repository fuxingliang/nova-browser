# 自测：模拟鼠标在 Nova 四条边缘按住拖动，验证缩放链路（需窗口还原状态）
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class SimInput {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] public struct InputUnion {
        [FieldOffset(0)] public MOUSEINPUT mi;
    }
    [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public InputUnion u; }

    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint f);
    [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUT[] p, int cb);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern void keybd_event(byte k, byte s, uint f, IntPtr e);
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] public struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public POINT pt; }
    [DllImport("user32.dll")] public static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll")] public static extern IntPtr LoadCursor(IntPtr hInst, IntPtr name);

    public static void Mouse(uint flags, int x, int y) {
        var inp = new INPUT[1];
        inp[0].type = 0; // INPUT_MOUSE
        if ((flags & 0x8000) != 0) { // ABSOLUTE：归一化坐标
            inp[0].u.mi.dx = x * 65535 / (GetSystemMetrics(0) - 1);
            inp[0].u.mi.dy = y * 65535 / (GetSystemMetrics(1) - 1);
        } else { inp[0].u.mi.dx = x; inp[0].u.mi.dy = y; }
        inp[0].u.mi.dwFlags = flags;
        SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
    }
}
"@
[SimInput]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null

$proc = Get-Process Nova | Select-Object -First 1
$hwnd = $proc.MainWindowHandle
[SimInput]::ShowWindow($hwnd, 1) | Out-Null  # 还原
# Alt 键技巧解除前台锁后激活 Nova，避免其他窗口遮挡边缘导致测试失真
[SimInput]::keybd_event(0x12, 0, 0, [IntPtr]::Zero)
[SimInput]::keybd_event(0x12, 0, 2, [IntPtr]::Zero)
[SimInput]::SetForegroundWindow($hwnd) | Out-Null
Start-Sleep -Milliseconds 500
Write-Host "fg=$([SimInput]::GetForegroundWindow()) nova=$hwnd"
[SimInput]::SetWindowPos($hwnd, [IntPtr]::Zero, 100, 60, 1600, 900, 0x40) | Out-Null  # 摆到屏内
Start-Sleep -Milliseconds 500

function Rect() {
    $rr = New-Object SimInput+RECT
    [SimInput]::GetWindowRect($hwnd, [ref]$rr) | Out-Null
    return $rr
}
function Drag($x0, $y0, $x1, $y1) {
    [SimInput]::Mouse(0x8001, $x0, $y0)
    Start-Sleep -Milliseconds 150
    [SimInput]::Mouse(0x0002, 0, 0)
    Start-Sleep -Milliseconds 150
    for ($i = 1; $i -le 8; $i++) {
        [SimInput]::Mouse(0x8001, ($x0 + [int](($x1 - $x0) * $i / 8)), ($y0 + [int](($y1 - $y0) * $i / 8)))
        Start-Sleep -Milliseconds 40
    }
    [SimInput]::Mouse(0x0004, 0, 0)
    Start-Sleep -Milliseconds 400
}

function Say($label, $expect) {
    $rr = Rect
    Write-Host ("{0} W={1} H={2} L={3} T={4} R={5} B={6}  ({7})" -f $label, ($rr.R-$rr.L), ($rr.B-$rr.T), $rr.L, $rr.T, $rr.R, $rr.B, $expect)
}

Say "start " "1600x900 @100,60"

# 光标反馈：悬停边缘带应变缩放箭头（顶部是原生路径，不验）
function CursorId() {
    $ci = New-Object SimInput+CURSORINFO
    $ci.cbSize = [System.Runtime.InteropServices.Marshal]::SizeOf($ci)
    [SimInput]::GetCursorInfo([ref]$ci) | Out-Null
    return $ci.hCursor
}
function CursorIs($target, $label) {
    $cur = CursorId
    if ($cur -eq $target) { Write-Host "$label cursor OK" }
    else { Write-Host ("$label cursor FAIL (got {0}, want {1})" -f $cur, $target) }
}
function CursorStable($target, $label) {
    $ok = $true
    for ($i = 0; $i -lt 5; $i++) { Start-Sleep -Milliseconds 100; if ((CursorId) -ne $target) { $ok = $false } }
    if ($ok) { Write-Host "$label stable OK" } else { Write-Host "$label stable FAIL" }
}
$r = Rect
[SimInput]::Mouse(0x8001, ($r.R-3), (($r.T+$r.B)/2)); Start-Sleep -Milliseconds 300
# 首次进带后的连续保持由下方 right-edge-hold 断言（单次采样会碰网页动画重置的瞬间，不靠谱）
[SimInput]::Mouse(0x8001, (($r.L+$r.R)/2), ($r.B-3)); Start-Sleep -Milliseconds 200
CursorStable ([SimInput]::LoadCursor([IntPtr]::Zero, [IntPtr]32645)) "bottom-edge-hold"
[SimInput]::Mouse(0x8001, (($r.L+$r.R)/2), (($r.T+$r.B)/2)); Start-Sleep -Milliseconds 300

# 光标稳定性：静止 500ms 后仍应是缩放箭头（定时器保持）；边界微抖后回到带内也应是
$r = Rect
$we = [SimInput]::LoadCursor([IntPtr]::Zero, [IntPtr]32644)
[SimInput]::Mouse(0x8001, ($r.R-3), (($r.T+$r.B)/2)); Start-Sleep -Milliseconds 200
CursorStable $we "right-edge-hold"
CursorIs $we "right-edge"
# 模拟鼠标微抖跨越边界（带内↔窗外 2px），最后停在带内
for ($i = 0; $i -lt 6; $i++) {
    [SimInput]::Mouse(0x8001, ($r.R - 5 + 7 * ($i % 2)), (($r.T+$r.B)/2))
    Start-Sleep -Milliseconds 60
}
[SimInput]::Mouse(0x8001, ($r.R-3), (($r.T+$r.B)/2)); Start-Sleep -Milliseconds 200
CursorIs $we "right-edge-after-jitter"
[SimInput]::Mouse(0x8001, (($r.L+$r.R)/2), (($r.T+$r.B)/2)); Start-Sleep -Milliseconds 300

# 右边缘：向右 +120
$r = Rect; Drag ($r.R-3) ((($r.T+$r.B)/2)) ($r.R-3+120) ((($r.T+$r.B)/2))
Say "right " "expect W+120"

# 下边缘：向下 +80
$r = Rect; Drag ((($r.L+$r.R)/2)) ($r.B-3) ((($r.L+$r.R)/2)) ($r.B-3+80)
Say "bottom" "expect H+80"

# 左边缘：向左 -100
$r = Rect; Drag ($r.L+3) ((($r.T+$r.B)/2)) ($r.L+3-100) ((($r.T+$r.B)/2))
Say "left  " "expect W+100"

# 上边缘：向上 -40（不贴屏幕顶，避免触发 Win11 顶边吸附）
$r = Rect; Drag ((($r.L+$r.R)/2)) ($r.T+3) ((($r.L+$r.R)/2)) ($r.T+3-40)
Say "top   " "expect H+40"

# 右下角：斜向 +60/+60
$r = Rect; Drag ($r.R-3) ($r.B-3) ($r.R-3+60) ($r.B-3+60)
Say "corner" "expect W+60 H+60"

# 大角区：(R-12, B-12) 也应触发对角缩放（旧 6px 角区够不着这里）
$r = Rect; Drag ($r.R-12) ($r.B-12) ($r.R-12+50) ($r.B-12+50)
Say "corner2" "expect W+50 H+50"

# 按下容错：悬停右边缘显示缩放光标后，移到窗外 1px 再按下拖动，仍应缩放而不是选网页内容
$r = Rect
[SimInput]::Mouse(0x8001, ($r.R-2), (($r.T+$r.B)/2)); Start-Sleep -Milliseconds 200
[SimInput]::Mouse(0x8001, ($r.R+1), (($r.T+$r.B)/2)); Start-Sleep -Milliseconds 200
[SimInput]::Mouse(0x0002, 0, 0); Start-Sleep -Milliseconds 150
for ($i = 1; $i -le 6; $i++) {
    [SimInput]::Mouse(0x8001, ($r.R + 1 + 15 * $i), (($r.T+$r.B)/2))
    Start-Sleep -Milliseconds 50
}
[SimInput]::Mouse(0x0004, 0, 0); Start-Sleep -Milliseconds 400
Say "toler " "expect W+90"

# 左上角（原生路径）：先把窗口摆回屏内（前面用例可能已贴屏边，贴边时无法向左上扩张），
# 再从 (L+8, T+8)（16px 角区内）向左上斜拖 -40/-30
[SimInput]::SetWindowPos($hwnd, [IntPtr]::Zero, 200, 120, 1400, 800, 0x40) | Out-Null
Start-Sleep -Milliseconds 400
$r = Rect; Drag ($r.L+8) ($r.T+8) ($r.L+8-40) ($r.T+8-30)
Say "topleft" "expect W+40 H+30"

# 最小尺寸保护：右边缘向左狂拖 3000px，宽度应被限制在最小值（不被拖成一个点/翻转）
$r = Rect; Drag ($r.R-3) ((($r.T+$r.B)/2)) ($r.R-3-3000) ((($r.T+$r.B)/2))
$rm = Rect; $wm = $rm.R - $rm.L
if ($wm -ge 400 -and $wm -lt 1000) { Write-Host "minsize OK (W=$wm)" } else { Write-Host "minsize FAIL (W=$wm)" }

# 越界保护：远离窗口的点不应显示缩放光标（落点可能在别的窗口/桌面，只断言不是缩放光标），点击也不应触发缩放
$r = Rect
[SimInput]::Mouse(0x8001, ($r.R + 300), (($r.T+$r.B)/2)); Start-Sleep -Milliseconds 300
$fc = CursorId
$resizeSet = @(
    ([SimInput]::LoadCursor([IntPtr]::Zero, [IntPtr]32642)),
    ([SimInput]::LoadCursor([IntPtr]::Zero, [IntPtr]32643)),
    ([SimInput]::LoadCursor([IntPtr]::Zero, [IntPtr]32644)),
    ([SimInput]::LoadCursor([IntPtr]::Zero, [IntPtr]32645))
)
if ($resizeSet -contains $fc) { Write-Host "far-point-cursor FAIL (got resize $fc)" }
else { Write-Host "far-point-cursor OK" }
$rf = Rect
[SimInput]::Mouse(0x0002, 0, 0); Start-Sleep -Milliseconds 150
[SimInput]::Mouse(0x0004, 0, 0); Start-Sleep -Milliseconds 300
$rf2 = Rect
if (($rf2.R-$rf2.L) -eq ($rf.R-$rf.L) -and ($rf2.B-$rf2.T) -eq ($rf.B-$rf.T)) { Write-Host "far-point-click no-resize OK" }
else { Write-Host "far-point-click no-resize FAIL" }

# 收尾：把窗口恢复到正常尺寸，避免测试后留下最小窗
[SimInput]::SetWindowPos($hwnd, [IntPtr]::Zero, 100, 60, 1600, 900, 0x40) | Out-Null

Write-Host "---- log ----"
$log = Join-Path $env:TEMP 'nova-resize.log'
if (Test-Path $log) { Get-Content $log -Tail 20 } else { Write-Host '(no log file)' }
