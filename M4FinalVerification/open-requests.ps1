# M4-T2 WPF verification helper: open the Friend Requests dialog on a client
# process and dump its contents (rows, buttons, status).
param(
    [Parameter(Mandatory=$true)][int]$ProcessId
)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$proc = Get-Process -Id $ProcessId
$root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)

function Find-ById($parent, $id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

$btn = Find-ById $root "FriendRequestsButton"
if (-not $btn) { Write-Output "FRIEND_REQUESTS_BUTTON_NOT_FOUND"; exit 1 }
($btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
Start-Sleep -Seconds 3

# Find the new dialog window via Win32 (owned windows are not UIA root children)
Add-Type @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class WinList2 {
    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    public static List<long> GetWindows(int processId, string title) {
        var result = new List<long>();
        EnumWindows((hWnd, lParam) => {
            uint pid;
            GetWindowThreadProcessId(hWnd, out pid);
            if (pid == (uint)processId && IsWindowVisible(hWnd)) {
                var sb = new StringBuilder(256);
                GetWindowText(hWnd, sb, 256);
                if (sb.ToString() == title) { result.Add(hWnd.ToInt64()); }
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }
}
"@

$hwnds = [WinList2]::GetWindows($ProcessId, "Lời mời kết bạn")
if ($hwnds.Count -eq 0) { Write-Output "REQUESTS_DIALOG_NOT_FOUND"; exit 1 }
$hwnd = $hwnds[$hwnds.Count - 1]
Write-Output "REQUESTS_DIALOG_HWND: $hwnd"

$dialog = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$hwnd)
$all = $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants,
    [System.Windows.Automation.Condition]::TrueCondition)
foreach ($el in $all) {
    $id = $el.Current.AutomationId
    $name = $el.Current.Name
    $type = $el.Current.ControlType.ProgrammaticName
    if ($id -or $name) { Write-Output "[$type] id='$id' name='$name'" }
}
