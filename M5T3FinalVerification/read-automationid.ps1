param(
    [long]$Hwnd,
    [string]$AutomationId
)
# Read the current value/text of an element by AutomationId.
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Hwnd)
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
$el = $root.FindFirst(
    [System.Windows.Automation.TreeScope]::Descendants, $cond)
if ($null -eq $el) { Write-Output "NOTFOUND:$AutomationId"; exit 1 }
$value = ""
try { $vp = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern); $value = $vp.Current.Value } catch {}
if (-not $value) {
    try { $value = $el.Current.Name } catch {}
}
Write-Output "VALUE:$value"
