param(
    [long]$Hwnd,
    [string]$Name,
    [string]$Text
)
# Type text into an element found by Name (TextBox or PasswordBox via
# ValuePattern / SendKeys fallback).
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Hwnd)
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::NameProperty, $Name)
$el = $root.FindFirst(
    [System.Windows.Automation.TreeScope]::Descendants, $cond)
if ($null -eq $el) { Write-Output "NOTFOUND:$Name"; exit 1 }

# PasswordBox exposes no ValuePattern; use SendKeys fallback via focus.
try {
    $vp = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $vp.SetValue($Text)
    Write-Output "SET:$Name"
} catch {
    $el.SetFocus()
    [System.Windows.Forms.SendKeys]::SendWait($Text)
    Write-Output "SET-KEYS:$Name"
}
