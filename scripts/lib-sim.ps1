# 共享：SendInput 鼠标模拟 + DPI 感知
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
