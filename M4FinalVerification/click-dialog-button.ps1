# M4-T2 WPF verification helper: click a button by AutomationId inside a
# dialog window of a client process (search dialog / requests dialog).
param(
    [Parameter(Mandatory=$true)][int]$ProcessId,
    [Parameter(Mandatory=$true)][string]$DialogName,
    [Parameter(Mandatory=$true)][string]$ButtonId
)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$proc = Get-Process -Id $ProcessId

# Find the dialog window by title among this process's top-level windows
$pidCond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)
$nameCond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::NameProperty, $DialogName)
$andCond = New-Object System.Windows.Automation.AndCondition($pidCond, $nameCond)
$dialog = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst(
    [System.Windows.Automation.TreeScope]::Children, $andCond)
if (-not $dialog) { Write-Output "DIALOG_NOT_FOUND: $DialogName"; exit 1 }

function Find-ById($parent, $id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

$btn = Find-ById $dialog $ButtonId
if (-not $btn) { Write-Output "BUTTON_NOT_FOUND: $ButtonId"; exit 1 }
($btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
Start-Sleep -Seconds 3

# Report dialog status text
$status = Find-ById $dialog "StatusText"
if ($status) { Write-Output "STATUS: $($status.Current.Name)" }
$frStatus = Find-ById $dialog "FriendRequestsStatus"
if ($frStatus) { Write-Output "FR_STATUS: $($frStatus.Current.Name)" }

# Dump remaining rows
$all = $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants,
    [System.Windows.Automation.Condition]::TrueCondition)
foreach ($el in $all) {
    $id = $el.Current.AutomationId
    $name = $el.Current.Name
    $type = $el.Current.ControlType.ProgrammaticName
    if ($id -or $name) { Write-Output "[$type] id='$id' name='$name'" }
}
