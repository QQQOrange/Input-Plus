param([switch]$OpenQbar = $true)

Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class W {
    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern int GetWindowLongW(IntPtr h, int idx);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern short GetKeyState(int vk);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }

    public static List<string> Dump() {
        var list = new List<string>();
        EnumWindows((h, l) => {
            var cls = new StringBuilder(512); GetClassNameW(h, cls, 512);
            var txt = new StringBuilder(512); GetWindowTextW(h, txt, 512);
            RECT r; GetWindowRect(h, out r);
            int ex = GetWindowLongW(h, -20);
            list.Add(string.Format("{0}|{1}|{2}|{3},{4},{5},{6}|vis={7}|ex=0x{8:X}",
                h, cls, txt, r.L, r.T, r.R - r.L, r.B - r.T, IsWindowVisible(h), ex));
            return true;
        }, IntPtr.Zero);
        return list;
    }
}
'@

if ($OpenQbar) {
    $wasOn = ([W]::GetKeyState(0x14) -band 1) -ne 0
    [W]::keybd_event(0x14, 0, 0, [UIntPtr]::Zero)
    [W]::keybd_event(0x14, 0, 2, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 90
    [W]::keybd_event(0x14, 0, 0, [UIntPtr]::Zero)
    [W]::keybd_event(0x14, 0, 2, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 900
    $nowOn = ([W]::GetKeyState(0x14) -band 1) -ne 0
    if ($nowOn -ne $wasOn) { "CapsLock state changed: was=$wasOn now=$nowOn" }
}

$all = [W]::Dump()
"--- glass / WPF windows ---"
$all | Where-Object { $_ -match 'LiquidGlass|HwndWrapper' } | ForEach-Object { $_ }
"--- visible top-level (first 25) ---"
$all | Where-Object { $_ -match 'vis=True' } | Select-Object -First 25
