# M4-T2 WPF verification helper: click a button by its Name inside a dialog
# window identified by HWND.
param(
    [Parameter(Mandatory=$true)][long]$Hwnd,
    [Parameter(Mandatory=$true)][string]$ButtonName
)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$dialog = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Hwnd)
if (-not $dialog) { Write-Output "DIALOG_NOT_FOUND hwnd=$Hwnd"; exit 1 }

$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::NameProperty, $ButtonName)
$btn = $dialog.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
if (-not $btn) { Write-Output "BUTTON_NOT_FOUND: $ButtonName"; exit 1 }
($btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
Start-Sleep -Seconds 2
Write-Output "CLICKED: $ButtonName"
