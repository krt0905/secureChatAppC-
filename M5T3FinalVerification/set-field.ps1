param(
    [long]$Hwnd,
    [string]$AutomationId,
    [string]$Text
)
# Clear an edit field by AutomationId, then type text via SendKeys.
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Hwnd)
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
$el = $root.FindFirst(
    [System.Windows.Automation.TreeScope]::Descendants, $cond)
if ($null -eq $el) { Write-Output "NOTFOUND:$AutomationId"; exit 1 }

$el.SetFocus()
Start-Sleep -Milliseconds 120
# Select all + delete, then type.
[System.Windows.Forms.SendKeys]::SendWait("^a")
Start-Sleep -Milliseconds 80
[System.Windows.Forms.SendKeys]::SendWait("{DEL}")
Start-Sleep -Milliseconds 80
[System.Windows.Forms.SendKeys]::SendWait($Text)
Start-Sleep -Milliseconds 120

try {
    $vp = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    Write-Output ("NOW:" + $vp.Current.Value)
} catch {
    Write-Output "NOW:<password-hidden>"
}
