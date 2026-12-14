param(
    [long]$Hwnd,
    [string]$AutomationId,
    [int]$Index = 0
)
# Click the Nth button with the given AutomationId inside a window
# (list rows repeat the same AutomationId per row).
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Hwnd)
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
$els = $root.FindAll(
    [System.Windows.Automation.TreeScope]::Descendants, $cond)
if ($els.Count -le $Index) { Write-Output "NOTFOUND:$AutomationId[$Index] (count=$($els.Count))"; exit 1 }
$el = $els[$Index]
$invoke = $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
$invoke.Invoke()
Write-Output ("CLICKED:" + $AutomationId + "[" + $Index + "] of " + $els.Count)
