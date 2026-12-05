param([int]$X, [int]$Y)
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public struct POINT { public int X; public int Y; }
public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
public static class Win32 {
    public delegate bool EnumWin(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWin lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hWnd, out RECT r);
    public static IntPtr Found;
    public static uint WantPid;
    public static bool Cb(IntPtr hWnd, IntPtr l) {
        uint pid = 0; GetWindowThreadProcessId(hWnd, out pid);
        if (pid == WantPid) {
            var sb = new StringBuilder(128); GetWindowText(hWnd, sb, 128);
            if (sb.ToString().Contains("ClassicUO")) { Found = hWnd; return false; }
        }
        return true;
    }
}
"@
$godot = Get-Process -Name "Godot_v4.7.2-stable_mono_win64" -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $godot) { Write-Host "NO-GODOT-PROCESS"; exit 1 }
[Win32]::WantPid = [uint32]$godot.Id
[Win32]::Found = [IntPtr]::Zero
[Win32]::EnumWindows([Win32+EnumWin]{ param($h,$l) [Win32]::Cb($h,$l) }, [IntPtr]::Zero) | Out-Null
$hwnd = [Win32]::Found
if ($hwnd -eq [IntPtr]::Zero) { Write-Host "NO-GODOT-WINDOW"; exit 1 }
$sb = New-Object Text.StringBuilder 256
[Win32]::GetWindowText($hwnd, $sb, 256) | Out-Null
$pt = New-Object POINT
$pt.X = $X; $pt.Y = $Y
[Win32]::ClientToScreen($hwnd, [ref]$pt) | Out-Null
[Win32]::SetCursorPos($pt.X, $pt.Y) | Out-Null
Write-Host "hwnd=$hwnd title='$($sb.ToString())' warped to screen $($pt.X),$($pt.Y) (viewport $X,$Y)"
