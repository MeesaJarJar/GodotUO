param([string]$Out = "C:\Users\meesa\AppData\Local\Temp\opencode\desktop_auto01.png")
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
$b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
$bmp.Save($Out)
$g.Dispose()
$bmp.Dispose()

Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class Fg {
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
}
"@
$sb = New-Object Text.StringBuilder 256
[Fg]::GetWindowText([Fg]::GetForegroundWindow(), $sb, 256) | Out-Null
Write-Host "saved $Out size $($b.Width)x$($b.Height) fg='$($sb.ToString())'"
