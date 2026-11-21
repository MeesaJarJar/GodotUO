Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class W {
    public delegate bool E(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(E f, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
}
"@
$cb = {
    param([IntPtr]$h, [IntPtr]$l)
    $sb = New-Object Text.StringBuilder 128
    [W]::GetWindowText($h, $sb, 128) | Out-Null
    $t = $sb.ToString()
    if ($t.Length -gt 0 -and [W]::IsWindowVisible($h)) {
        $p = 0
        [W]::GetWindowThreadProcessId($h, [ref]$p) | Out-Null
        Write-Host "$p : $t"
    }
    return $true
}
[W]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
