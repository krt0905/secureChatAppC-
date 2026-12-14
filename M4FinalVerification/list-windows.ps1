# M4-T2 WPF verification helper: list top-level windows of a process.
param(
    [Parameter(Mandatory=$true)][int]$ProcessId
)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$children = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
    [System.Windows.Automation.TreeScope]::Children,
    [System.Windows.Automation.Condition]::TrueCondition)

foreach ($e in $children) {
    if ($e.Current.ProcessId -eq $ProcessId) {
        Write-Output "WINDOW: '$($e.Current.Name)'"
    }
}
