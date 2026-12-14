# M4-T2 WPF verification helper: UIA login helper for two client processes.
param(
    [Parameter(Mandatory=$true)][int]$ProcessId,
    [Parameter(Mandatory=$true)][string]$Username,
    [Parameter(Mandatory=$true)][string]$Password
)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$proc = Get-Process -Id $ProcessId
$root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)

function Find-ById($parent, $id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

$userBox = Find-ById $root "UsernameTextBox"
$passBox = Find-ById $root "PasswordInput"
$loginBtn = Find-ById $root "LoginButton"

if (-not $userBox -or -not $passBox -or -not $loginBtn) {
    Write-Output "MISSING_CONTROLS user=$([bool]$userBox) pass=$([bool]$passBox) login=$([bool]$loginBtn)"
    exit 1
}

($userBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).SetValue($Username)
($passBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).SetValue($Password)
($loginBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()

Start-Sleep -Seconds 4

$root2 = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
$status = Find-ById $root2 "StatusTextBlock"
$statusText = ""
if ($status) { $statusText = $status.Current.Name }
Write-Output "STATUS: $statusText"
Write-Output "TITLE: $($proc.MainWindowTitle)"
