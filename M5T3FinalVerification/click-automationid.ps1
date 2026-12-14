param(
    [long]$Hwnd,
    [string]$AutomationId
)
# Click a button inside a top-level window by AutomationId using UIA,
# scoped to the window's descendant tree.
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Hwnd)
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
$el = $root.FindFirst(
    [System.Windows.Automation.TreeScope]::Descendants, $cond)
if ($null -eq $el) { Write-Output "NOTFOUND:$AutomationId"; exit 1 }
$invoke = $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
$invoke.Invoke()
Write-Output "CLICKED:$AutomationId"
