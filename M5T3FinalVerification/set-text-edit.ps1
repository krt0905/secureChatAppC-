param(
    [long]$Hwnd,
    [string]$Name,
    [string]$Text
)
# Type text into an element found by Name. Finds the edit (TextBox/
# PasswordBox) by ControlType.Edit within the window, matching by
# automation name OR by proximity to a label. Uses SendKeys after
# focusing the edit directly.
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Hwnd)

# Find ALL edit controls in the window, in tree order.
$editCond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
    [System.Windows.Automation.ControlType]::Edit)
$edits = $root.FindAll(
    [System.Windows.Automation.TreeScope]::Descendants, $editCond)

if ($edits.Count -eq 0) { Write-Output "NO-EDITS"; exit 1 }

# Name match first (WPF TextBox exposes its label via LabeledBy/Name
# sometimes); otherwise fall back to positional: 0 = username,
# 1 = password.
$target = $null
foreach ($e in $edits) {
    if ($e.Current.Name -eq $Name) { $target = $e; break }
}
if ($null -eq $target) {
    if ($Name -eq "Mật khẩu" -and $edits.Count -ge 2) { $target = $edits[1] }
    else { $target = $edits[0] }
}

$target.SetFocus()
Start-Sleep -Milliseconds 150
[System.Windows.Forms.SendKeys]::SendWait($Text)
Write-Output ("SET:" + $Name + " -> edit[" + $edits.Count + "]")
