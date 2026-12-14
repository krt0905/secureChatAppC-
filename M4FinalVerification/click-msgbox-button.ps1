# M4-T4 verification helper: click a native MessageBox button (Yes/No)
# inside a dialog window identified by HWND, using Win32 BM_CLICK.
# Native MessageBox buttons are UIA Panes without InvokePattern, so we
# must find the button HWNDs via EnumChildWindows and send BM_CLICK.
param(
    [Parameter(Mandatory=$true)][long]$Hwnd,
    [Parameter(Mandatory=$true)][string]$ButtonName
)

Add-Type @"
using System;
using System.Collections;
using System.Runtime.InteropServices;
public static class Win32MsgBox {
    [DllImport("user32.dll")]
    public static extern bool EnumChildWindows(IntPtr hwnd, EnumProc proc, IntPtr lParam);
    public delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder sb, int max);
    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    public const uint BM_CLICK = 0x00F5;
}
"@

$buttons = New-Object System.Collections.ArrayList
$cb = [Win32MsgBox+EnumProc]{
    param($child, $lParam)
    $sb = New-Object System.Text.StringBuilder 256
    [Win32MsgBox]::GetWindowText($child, $sb, 256) | Out-Null
    $cls = New-Object System.Text.StringBuilder 256
    [Win32MsgBox]::GetClassName($child, $cls, 256) | Out-Null
    [void]$buttons.Add([PSCustomObject]@{ Hwnd = $child; Text = $sb.ToString(); Class = $cls.ToString() })
    return $true
}
[Win32MsgBox]::EnumChildWindows([IntPtr]$Hwnd, $cb, [IntPtr]::Zero) | Out-Null

$target = $buttons | Where-Object { $_.Text -eq $ButtonName } | Select-Object -First 1
if (-not $target) {
    Write-Output "BUTTON_NOT_FOUND: $ButtonName"
    Write-Output ("FOUND: " + (($buttons | ForEach-Object { "$($_.Class)='$($_.Text)'" }) -join ", "))
    exit 1
}

[Win32MsgBox]::SendMessage($target.Hwnd, [Win32MsgBox]::BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
Start-Sleep -Seconds 2
Write-Output "CLICKED: $ButtonName (hwnd=$($target.Hwnd))"
