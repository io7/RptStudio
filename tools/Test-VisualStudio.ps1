# Run on a disposable Windows runner with the built VSIX installed for this user.
[CmdletBinding()]
param([Parameter(Mandatory)][int]$VisualStudioMajor)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$root = Split-Path $PSScriptRoot
$temp = New-Item -Type Directory (Join-Path ([IO.Path]::GetTempPath()) ("RptStudioSmoke-" + [guid]::NewGuid()))
$report = Join-Path $temp 'Smoke.rpt'
Copy-Item "$root/samples/ReportCustomer.rpt" $report

function Wait-For($action, [string]$description) {
    $limit = (Get-Date).AddSeconds(75)
    $reason = ''
    do {
        try {
            $result = & $action
            if ($result) { return $result }
        } catch { $reason = $_.Exception.Message }
        Start-Sleep -Milliseconds 600
    } while ((Get-Date) -lt $limit)
    throw "Timed out waiting for $description. $reason"
}

$ide = $null
try {
    $ide = New-Object -ComObject "VisualStudio.DTE.$VisualStudioMajor.0"
    Wait-For { $ide.SuppressUI = $true; $ide.MainWindow.Visible = $true; $ide.MainWindow.HWnd } 'Visual Studio' | Out-Null
    $window = [Windows.Automation.AutomationElement]::FromHandle([intptr]$ide.MainWindow.HWnd)
    $condition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), 'RptStudioLabelText'
    function Find-Label {
        $box = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
        if ($box) { return $box.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern) }
    }

    Wait-For { [void]$ide.ItemOperations.OpenFile($report); $ide.ActiveDocument.FullName -eq $report } 'sample document' | Out-Null
    $label = Wait-For { $field = Find-Label; if ($field.Current.Value -eq 'Customers List') { $field } } 'RptStudio heading'
    $label.SetValue('Edited in Visual Studio')
    Wait-For { $ide.ActiveDocument.Saved -eq $false } 'dirty report tab' | Out-Null
    $ide.ActiveDocument.Save()
    Wait-For { $ide.ActiveDocument.Saved } 'saved report tab' | Out-Null
    $ide.ActiveDocument.Close(2) # vsSaveChangesNo
    Wait-For { [void]$ide.ItemOperations.OpenFile($report); $ide.ActiveDocument.FullName -eq $report } 'reopened report' | Out-Null
    Wait-For { (Find-Label).Current.Value -eq 'Edited in Visual Studio' } 'saved native label' | Out-Null
    $copy = Join-Path $temp 'Copy.rpt'
    (Find-Label).SetValue('Saved as a copy')
    $ide.ActiveDocument.Save($copy)
    Wait-For { Test-Path $copy } 'Save As copy' | Out-Null
    $ide.ActiveDocument.Close(2)
    [void]$ide.ItemOperations.OpenFile($copy)
    Wait-For { (Find-Label).Current.Value -eq 'Saved as a copy' } 'edited label in copy' | Out-Null
    $ide.ActiveDocument.Close(2)
    [void]$ide.ItemOperations.OpenFile($report)
    Wait-For { (Find-Label).Current.Value -eq 'Edited in Visual Studio' } 'original after Save As' | Out-Null
    Write-Host "Verified Visual Studio $($ide.Version): open, edit, dirty state, Save, Save As, close and reopen."
} finally {
    if ($ide) { $ide.Quit() }
    Remove-Item $temp -Force -Recurse
}
