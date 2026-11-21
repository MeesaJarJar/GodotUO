param([int]$X, [int]$Y, [int]$Notches = 3, [string]$Dir = "down")
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public struct POINT { public int X; public int Y; }
public static class W7 {
    public delegate bool E(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(E f, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, IntPtr e);
    public const uint WHEEL = 0x0800;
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
[W7]::WantPid = $godot.Id
[W7]::EnumWindows([W7+E]{ param($h,$l) [W7]::Tramp($h,$l) }, [IntPtr]::Zero) | Out-Null
$pt = New-Object POINT; $pt.X = $X; $pt.Y = $Y
[W7]::ClientToScreen([W7]::Main, [ref]$pt) | Out-Null
[W7]::SetCursorPos($pt.X, $pt.Y) | Out-Null
Start-Sleep -Milliseconds 80
$udelta = if ($Dir -eq "up") { [uint32]120 } else { [uint32]4294967176 }
for ($i = 0; $i -lt $Notches; $i++) {
    [W7]::mouse_event([W7]::WHEEL, 0, 0, $udelta, [IntPtr]::Zero)
    Start-Sleep -Milliseconds 250
}
Write-Host "wheeled $Dir x$Notches at viewport $X,$Y"
