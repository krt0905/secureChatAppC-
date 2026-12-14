param(
    [long]$Hwnd
)
# Dump the visible texts of a window (names of all elements) for
# diagnosis.
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Hwnd)
$all = $root.FindAll(
    [System.Windows.Automation.TreeScope]::Descendants,
    [System.Windows.Automation.Condition]::TrueCondition)
foreach ($e in $all) {
    $c = $e.Current.ControlType.ProgrammaticName
    $n = $e.Current.Name
    $aid = $e.Current.AutomationId
    if ($n -or $aid) { Write-Output ("$c | aid=$aid | name=$n") }
}
