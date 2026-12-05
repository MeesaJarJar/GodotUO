param([int]$TargetPid = 0)
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class W3 {
    public delegate bool E(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(E f, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int nCmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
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
[W3]::WantPid = $TargetPid
[W3]::EnumWindows([W3+E]{ param($h,$l) [W3]::Tramp($h,$l) }, [IntPtr]::Zero) | Out-Null
$hwnd = [W3]::Main
if ($hwnd -eq [IntPtr]::Zero) { Write-Host "NO-GAME-WINDOW"; exit 1 }
[W3]::ShowWindow($hwnd, 9) | Out-Null
[W3]::SetForegroundWindow($hwnd) | Out-Null
Write-Host "shown hwnd=$hwnd"
