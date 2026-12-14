# M4-T2 WPF verification helper: search for a user and send a friend request.
param(
    [Parameter(Mandatory=$true)][int]$ProcessId,
    [Parameter(Mandatory=$true)][string]$Query
)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$proc = Get-Process -Id $ProcessId
$root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)

function Find-ById($parent, $id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

# Open the search dialog
$searchUsersBtn = Find-ById $root "SearchUsersButton"
($searchUsersBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
Start-Sleep -Seconds 2

# The dialog is a separate window owned by the same process
$dialog = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst(
    [System.Windows.Automation.TreeScope]::Children,
    (New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)))
if (-not $dialog) { Write-Output "DIALOG_NOT_FOUND"; exit 1 }
Write-Output "DIALOG: $($dialog.Current.Name)"

$queryBox = Find-ById $dialog "SearchQueryBox"
$searchBtn = Find-ById $dialog "SearchButton"
if (-not $queryBox -or -not $searchBtn) { Write-Output "SEARCH_CONTROLS_MISSING"; exit 1 }

($queryBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).SetValue($Query)
($searchBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
Start-Sleep -Seconds 3

# Dump dialog contents
$all = $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants,
    [System.Windows.Automation.Condition]::TrueCondition)
foreach ($el in $all) {
    $id = $el.Current.AutomationId
    $name = $el.Current.Name
    $type = $el.Current.ControlType.ProgrammaticName
    if ($id -or $name) { Write-Output "[$type] id='$id' name='$name'" }
}
