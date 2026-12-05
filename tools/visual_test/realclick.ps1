Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class W5 {
    [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, IntPtr dwExtraInfo);
    public const uint LEFTDOWN = 0x0002;
    public const uint LEFTUP = 0x0004;
}
"@
[W5]::mouse_event([W5]::LEFTDOWN, 0, 0, 0, [IntPtr]::Zero)
Start-Sleep -Milliseconds 120
[W5]::mouse_event([W5]::LEFTUP, 0, 0, 0, [IntPtr]::Zero)
Write-Host "real click done at current cursor pos"
