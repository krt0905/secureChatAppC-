# M4-T5.1 WPF verification helper: type text into an Edit control by
# AutomationId inside a dialog window identified by HWND, using the
# ValuePattern (no clipboard, no keystroke timing issues).
param(
    [Parameter(Mandatory=$true)][long]$Hwnd,
    [Parameter(Mandatory=$true)][string]$ControlId,
    [Parameter(Mandatory=$true)][string]$Text
)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$dialog = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Hwnd)
if (-not $dialog) { Write-Output "DIALOG_NOT_FOUND hwnd=$Hwnd"; exit 1 }

$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $ControlId)
$edit = $dialog.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
if (-not $edit) { Write-Output "CONTROL_NOT_FOUND: $ControlId"; exit 1 }

$valuePattern = $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
$valuePattern.SetValue($Text)
Start-Sleep -Milliseconds 300

$after = $edit.Current.Name
Write-Output "SET: '$Text' -> value now '$after'"
