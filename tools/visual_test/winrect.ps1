Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
public static class W4 {
    public delegate bool E(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(E f, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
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
$godot = Get-Process -Name "Godot_v4.7.2-stable_mono_win64" -ErrorAction SilentlyContinue | Select-Object -First 1
[W4]::WantPid = $godot.Id
[W4]::EnumWindows([W4+E]{ param($h,$l) [W4]::Tramp($h,$l) }, [IntPtr]::Zero) | Out-Null
$hwnd = [W4]::Main
$wr = New-Object RECT; [W4]::GetWindowRect($hwnd, [ref]$wr) | Out-Null
$cr = New-Object RECT; [W4]::GetClientRect($hwnd, [ref]$cr) | Out-Null
Write-Host "window: $($wr.Left),$($wr.Top) - $($wr.Right),$($wr.Bottom) (w=$($wr.Right-$wr.Left) h=$($wr.Bottom-$wr.Top))"
Write-Host "client: w=$($cr.Right) h=$($cr.Bottom)"
