param(
    [long]$Hwnd,
    [string]$AutomationId,
    [string]$Text
)
# Set an edit field by AutomationId using the UIA ValuePattern
# directly (works for TextBox; PasswordBox denies ValuePattern —
# falls back to focus+SendKeys with clipboard-free typing).
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Hwnd)
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
$el = $root.FindFirst(
    [System.Windows.Automation.TreeScope]::Descendants, $cond)
if ($null -eq $el) { Write-Output "NOTFOUND:$AutomationId"; exit 1 }

try {
    $vp = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $vp.SetValue($Text)
    Write-Output ("NOW:" + $vp.Current.Value)
    exit 0
} catch {
    # ValuePattern refused (PasswordBox) — focus + SendKeys.
    $el.SetFocus()
    Start-Sleep -Milliseconds 150
    [System.Windows.Forms.SendKeys]::SendWait($Text)
    Start-Sleep -Milliseconds 150
    Write-Output "NOW:<sent-keys>"
}
