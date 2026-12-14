# M4-T2 WPF verification helper: click a button by AutomationId inside a
# dialog window identified by HWND, then report status text and rows.
param(
    [Parameter(Mandatory=$true)][long]$Hwnd,
    [Parameter(Mandatory=$true)][string]$ButtonId
)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$dialog = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Hwnd)
if (-not $dialog) { Write-Output "DIALOG_NOT_FOUND hwnd=$Hwnd"; exit 1 }

function Find-ById($parent, $id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

$btn = Find-ById $dialog $ButtonId
if (-not $btn) { Write-Output "BUTTON_NOT_FOUND: $ButtonId"; exit 1 }
($btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
Start-Sleep -Seconds 3

$status = Find-ById $dialog "StatusText"
if ($status) { Write-Output "STATUS: $($status.Current.Name)" }
$frStatus = Find-ById $dialog "FriendRequestsStatus"
if ($frStatus) { Write-Output "FR_STATUS: $($frStatus.Current.Name)" }

$all = $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants,
    [System.Windows.Automation.Condition]::TrueCondition)
foreach ($el in $all) {
    $id = $el.Current.AutomationId
    $name = $el.Current.Name
    $type = $el.Current.ControlType.ProgrammaticName
    if ($id -or $name) { Write-Output "[$type] id='$id' name='$name'" }
}
