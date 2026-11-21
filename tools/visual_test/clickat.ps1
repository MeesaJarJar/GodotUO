param([int]$X, [int]$Y)
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public struct POINT { public int X; public int Y; }
public static class W6 {
    public delegate bool E(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(E f, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, IntPtr e);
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
if (-not $godot) { Write-Host "NO-GODOT-PROCESS"; exit 1 }
[W6]::WantPid = $godot.Id
[W6]::EnumWindows([W6+E]{ param($h,$l) [W6]::Tramp($h,$l) }, [IntPtr]::Zero) | Out-Null
$hwnd = [W6]::Main
if ($hwnd -eq [IntPtr]::Zero) { Write-Host "NO-GAME-WINDOW"; exit 1 }
$pt = New-Object POINT
$pt.X = $X; $pt.Y = $Y
[W6]::ClientToScreen($hwnd, [ref]$pt) | Out-Null
[W6]::SetCursorPos($pt.X, $pt.Y) | Out-Null
Start-Sleep -Milliseconds 80
[W6]::mouse_event(0x0002, 0, 0, 0, [IntPtr]::Zero)
Start-Sleep -Milliseconds 120
[W6]::mouse_event(0x0004, 0, 0, 0, [IntPtr]::Zero)
Write-Host "clicked viewport $X,$Y at screen $($pt.X),$($pt.Y)"
