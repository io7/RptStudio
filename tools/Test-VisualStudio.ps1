# Run on a disposable Windows runner with the built VSIX installed for this user.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$InstallationPath)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
public static class RptStudioTestAutomation {
    [DllImport("ole32.dll", PreserveSig=false)]
    static extern void CreateBindCtx(uint reserved, out IBindCtx context);
    public static object Find(int processId) {
        IBindCtx context;
        CreateBindCtx(0, out context);
        IRunningObjectTable table;
        context.GetRunningObjectTable(out table);
        IEnumMoniker entries;
        table.EnumRunning(out entries);
        var item = new IMoniker[1];
        while (entries.Next(1, item, IntPtr.Zero) == 0) {
            string name;
            try { item[0].GetDisplayName(context, null, out name); }
            catch (UnauthorizedAccessException) { continue; }
            if (name.StartsWith("!VisualStudio.DTE.", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(":" + processId, StringComparison.Ordinal)) {
                object ide;
                table.GetObject(item[0], out ide);
                return ide;
            }
        }
        return null;
    }
}
'@
$root = Split-Path $PSScriptRoot
$temp = New-Item -Type Directory (Join-Path ([IO.Path]::GetTempPath()) ("RptStudioSmoke-" + [guid]::NewGuid()))
$report = Join-Path $temp 'Smoke.rpt'
Copy-Item "$root/samples/ReportCustomer.rpt" $report

function Wait-For($action, [string]$description, [int]$seconds = 75) {
    $limit = (Get-Date).AddSeconds($seconds)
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
$process = $null
try {
    $exe = Join-Path $InstallationPath 'Common7/IDE/devenv.exe'
    $activity = Join-Path $temp 'ActivityLog.xml'
    $process = Start-Process $exe -ArgumentList "/NoSplash /ResetSettings General /Log `"$activity`" `"$report`"" -PassThru
    Write-Host "Started Visual Studio process $($process.Id)."
    $ide = Wait-For { [RptStudioTestAutomation]::Find($process.Id) } 'Visual Studio automation' 150
    Write-Host "Connected to Visual Studio $($ide.Version)."
    $handle = Wait-For { $process.Refresh(); if ($process.MainWindowHandle -ne [IntPtr]::Zero) { $process.MainWindowHandle } } 'Visual Studio main window'
    $window = [Windows.Automation.AutomationElement]::FromHandle($handle)
    $condition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), 'RptStudioLabelText'
    function Find-Label {
        $box = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
        if ($box) { return $box.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern) }
    }

    Wait-For { $ide.ActiveDocument.FullName -eq $report } 'sample document' | Out-Null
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
} catch {
    if ($process) { $process.Refresh(); Write-Host "Window title: $($process.MainWindowTitle)" }
    if (Test-Path $activity) {
        ([xml](Get-Content $activity -Raw)).activity.entry | Where-Object type -eq 'Error' | Select-Object -Last 5 source,description | Format-List | Out-Host
    }
    throw
} finally {
    if ($ide) { try { $ide.Quit() } catch {} }
    if ($process -and !$process.HasExited -and !$process.WaitForExit(5000)) { $process.Kill() }
    Remove-Item $temp -Force -Recurse
}
