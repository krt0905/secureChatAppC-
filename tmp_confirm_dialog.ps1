Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public class Win32Find2 {
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lp);
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lp);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wp, IntPtr lp);
}
"@
$found = [IntPtr]::Zero
$cb = [Win32Find2+EnumWindowsProc]{ param($h, $l)
    if (-not [Win32Find2]::IsWindowVisible($h)) { return $true }
    $sb = New-Object System.Text.StringBuilder 256
    [Win32Find2]::GetWindowText($h, $sb, 256) | Out-Null
    if ($sb.ToString() -like "*X*a k*t b*n*") { $script:found = $h; return $false }
    return $true
}
[Win32Find2]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
if ($found -ne [IntPtr]::Zero) {
    [Win32Find2]::SendMessage($found, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
    Write-Output "dialog-confirmed"
} else {
    Write-Output "no-dialog"
}