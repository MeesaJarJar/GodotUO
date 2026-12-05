param([int]$TargetPid = 0)
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class W2 {
    public delegate bool E(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(E f, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    public static int WantPid;
    public static void Cb(IntPtr h) {
        uint p = 0; GetWindowThreadProcessId(h, out p);
        if (p == WantPid) {
            var sb = new StringBuilder(128); GetWindowText(h, sb, 128);
            Console.WriteLine("hwnd=" + h + " visible=" + IsWindowVisible(h) + " iconic=" + IsIconic(h) + " title='" + sb.ToString() + "'");
        }
    }
    public static bool Tramp(IntPtr h, IntPtr l) { Cb(h); return true; }
}
"@
[W2]::WantPid = $TargetPid
[W2]::EnumWindows([W2+E]{ param($h,$l) [W2]::Tramp($h,$l) }, [IntPtr]::Zero) | Out-Null
Write-Host "done scanning pid $TargetPid"
