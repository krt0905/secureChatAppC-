# UIA helper for WPF E2E automation (M4 final verification).
# Usage: . .\uia-helper.ps1  then call functions.
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

function Get-AppWindow {
    param([int]$ProcessId)
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)
    return $root.FindFirst(
        [System.Windows.Automation.TreeScope]::Children, $cond)
}

function Find-Element {
    param($Window, [string]$AutomationId, [int]$Scope = 5)
    if (-not $Window) { return $null }
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
    return $Window.FindFirst([System.Windows.Automation.TreeScope]$Scope, $cond)
}

function Find-AllByType {
    param($Window, [System.Windows.Automation.ControlType]$Type, [int]$Scope = 5)
    if (-not $Window) { return @() }
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $Type)
    return $Window.FindAll([System.Windows.Automation.TreeScope]$Scope, $cond)
}

function Invoke-Button {
    param($Button)
    if (-not $Button) { throw "Button not found" }
    $invoke = $Button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $invoke.Invoke()
}

function Set-Value {
    param($Element, [string]$Text)
    if (-not $Element) { throw "Element not found" }
    try {
        $vp = $Element.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        $vp.SetValue($Text)
    } catch {
        $Element.SetFocus()
        [System.Windows.Forms.SendKeys]::SendWait("^a")
        [System.Windows.Forms.SendKeys]::SendWait($Text)
    }
}

function Get-ValueText {
    param($Element)
    if (-not $Element) { return "" }
    try {
        $vp = $Element.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        return $vp.Current.Value
    } catch { return $Element.Current.Name }
}

function Click-MenuItem {
    param($Window, [string]$AutomationId)
    $item = Find-Element $Window $AutomationId
    if ($item) { Invoke-Button $item } else { throw "MenuItem $AutomationId not found" }
}
