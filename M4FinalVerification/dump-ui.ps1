# M4-T2 WPF verification helper: dump UI state of a client process.
param(
    [Parameter(Mandatory=$true)][int]$ProcessId
)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$proc = Get-Process -Id $ProcessId
$root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)

$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants,
    [System.Windows.Automation.Condition]::TrueCondition)

Write-Output "TITLE: $($proc.MainWindowTitle)"
foreach ($el in $all) {
    $id = $el.Current.AutomationId
    $name = $el.Current.Name
    $type = $el.Current.ControlType.ProgrammaticName
    if ($id -or $name) {
        Write-Output "[$type] id='$id' name='$name'"
    }
}
