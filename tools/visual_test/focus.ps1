param([int]$TargetPid = 0, [switch]$Release)
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class W7 {
    public delegate bool E(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(E f, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int nCmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    public static int WantPid;
    public static IntPtr Main;
    public static bool Tramp(IntPtr h, IntPtr l) {
        uint p = 0; GetWindowThreadProcessId(h, out p);
        if (p == WantPid) {
            var sb = new StringBuilder(128); GetWindowText(h, sb, 128);
            if (sb.ToString().Contains("ClassicUO")) { Main = h; return false; }
        }
        return true;
    }
}
"@
if ($TargetPid -eq 0) {
    $godot = Get-Process -Name "Godot_v4.7.2-stable_mono_win64" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($godot) { $TargetPid = $godot.Id }
}
[W7]::WantPid = $TargetPid
[W7]::EnumWindows([W7+E]{ param($h,$l) [W7]::Tramp($h,$l) }, [IntPtr]::Zero) | Out-Null
$hwnd = [W7]::Main
if ($hwnd -eq [IntPtr]::Zero) { Write-Host "NO-GAME-WINDOW"; exit 1 }
[W7]::ShowWindow($hwnd, 9) | Out-Null
if ($Release) {
    # HWND_NOTOPMOST = -2
    [W7]::SetWindowPos($hwnd, [IntPtr](-2), 0, 0, 0, 0, 0x0043) | Out-Null
    Write-Host "released topmost hwnd=$hwnd"
    exit 0
}
# HWND_TOPMOST = -1, SWP_NOMOVE|SWP_NOSIZE|SWP_SHOWWINDOW = 0x0043
[W7]::SetWindowPos($hwnd, [IntPtr](-1), 0, 0, 0, 0, 0x0043) | Out-Null
$fg = [W7]::GetForegroundWindow()
$fgTid = 0
[W7]::GetWindowThreadProcessId($fg, [ref]$fgTid) | Out-Null
$myTid = [W7]::GetCurrentThreadId()
[W7]::AttachThreadInput($myTid, $fgTid, $true) | Out-Null
[W7]::SetForegroundWindow($hwnd) | Out-Null
[W7]::AttachThreadInput($myTid, $fgTid, $false) | Out-Null
Write-Host "front+topmost hwnd=$hwnd pid=$TargetPid fg=$fg"
