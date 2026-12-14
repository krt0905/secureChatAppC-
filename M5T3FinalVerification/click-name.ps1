param(
    [long]$Hwnd,
    [string]$Name
)
# Click a button inside a top-level window by Name using UIA.
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Hwnd)
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::NameProperty, $Name)
$el = $root.FindFirst(
    [System.Windows.Automation.TreeScope]::Descendants, $cond)
if ($null -eq $el) { Write-Output "NOTFOUND:$Name"; exit 1 }
$invoke = $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
$invoke.Invoke()
Write-Output "CLICKED:$Name"
