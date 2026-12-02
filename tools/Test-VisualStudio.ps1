# Run on a disposable Windows runner with the built VSIX installed for this user.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$InstallationPath)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
public static class RptStudioTestAutomation {
    delegate bool WindowCallback(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, WindowCallback callback, IntPtr state);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder text, int count);
    public static IntPtr MainWindow(Process process) {
        IntPtr found = IntPtr.Zero;
        foreach (ProcessThread thread in process.Threads) {
            EnumThreadWindows((uint)thread.Id, (window, unused) => {
                var name = new StringBuilder(256);
                GetClassName(window, name, name.Capacity);
                if (!name.ToString().StartsWith("HwndWrapper", StringComparison.Ordinal)) return true;
                GetWindowText(window, name, name.Capacity);
                if (!name.ToString().Contains("Microsoft Visual Studio")) return true;
                found = window;
                return false;
            }, IntPtr.Zero);
            if (found != IntPtr.Zero) break;
        }
        return found;
    }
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
$anchor = Join-Path $temp 'Notes.txt'
Set-Content $anchor 'Report editor test'
$solution = Join-Path $temp 'Smoke.sln'
@'
Microsoft Visual Studio Solution File, Format Version 12.00
# Visual Studio Version 17
Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "Reports", "Reports", "{529CDAD1-FC79-43BD-8755-F00A3BCE1227}"
    ProjectSection(SolutionItems) = preProject
        Notes.txt = Notes.txt
        Smoke.rpt = Smoke.rpt
    EndProjectSection
EndProject
Global
EndGlobal
'@ | Set-Content -Encoding ASCII $solution
$engine = Join-Path $temp 'RptStudio.EditorHost.exe'
$vsix = [IO.Compression.ZipFile]::OpenRead("$root/artifacts/RptStudio.vsix")
try {
    [IO.Compression.ZipFileExtensions]::ExtractToFile($vsix.GetEntry('Engine/RptStudio.EditorHost.exe'), $engine)
} finally { $vsix.Dispose() }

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
    $setup = Start-Process $exe -ArgumentList '/NoSplash /ResetSettings General /Command File.Exit' -PassThru
    if (!$setup.WaitForExit(150000)) { $setup.Kill(); throw 'Visual Studio did not finish initializing its test profile.' }
    $process = Start-Process $exe -ArgumentList "/NoSplash /Log `"$activity`" `"$solution`"" -PassThru
    Write-Host "Started Visual Studio process $($process.Id)."
    $ide = Wait-For { [RptStudioTestAutomation]::Find($process.Id) } 'Visual Studio automation' 150
    Write-Host "Connected to Visual Studio $($ide.Version)."
    $ide.SuppressUI = $true
    $ide.MainWindow.Visible = $true
    Wait-For { $ide.Solution.FullName -eq $solution } 'test solution' | Out-Null
    [void]$ide.ItemOperations.OpenFile($anchor)
    $condition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), 'RptStudioLabelText'
    function Find-Label {
        $process.Refresh()
        $handle = [RptStudioTestAutomation]::MainWindow($process)
        if ($handle -ne [IntPtr]::Zero) {
            $window = [Windows.Automation.AutomationElement]::FromHandle($handle)
            $box = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
            if ($box) { return $box.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern) }
        }
    }
    function Open-Report([string]$path) {
        $tab = $ide.ItemOperations.OpenFile($path)
        $tab.Activate()
        Wait-For { $ide.ActiveDocument.FullName -eq $path } 'active report document' | Out-Null
    }
    function Assert-PersistedHeading([string]$path, [string]$expected) {
        $bytes = [IO.File]::ReadAllBytes($path)
        if ($bytes.Length -lt 8 -or [BitConverter]::ToString($bytes, 0, 8) -ne 'D0-CF-11-E0-A1-B1-1A-E1') {
            throw "Unexpected compound file header after saving $($bytes.Length) bytes: $([BitConverter]::ToString($bytes,0,[Math]::Min(8,$bytes.Length)))"
        }
        # Give the worker the file as its native stdin handle. Windows PowerShell's
        # text writer can emit an encoding preamble when it opens a redirected pipe.
        $start = New-Object Diagnostics.ProcessStartInfo
        $start.FileName = $env:ComSpec
        $start.Arguments = '/d /s /c ""%RPTSTUDIO_TEST_ENGINE%" inspect < "%RPTSTUDIO_TEST_FILE%""'
        $start.EnvironmentVariables['RPTSTUDIO_TEST_ENGINE'] = $engine
        $start.EnvironmentVariables['RPTSTUDIO_TEST_FILE'] = $path
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $reader = [Diagnostics.Process]::Start($start)
        $json = $reader.StandardOutput.ReadToEndAsync()
        $reader.WaitForExit()
        if ($reader.ExitCode) { throw "The engine could not reopen $path." }
        $layout = $json.Result | ConvertFrom-Json
        $heading = $layout.Sections.Objects | Where-Object Name -eq 'Text1'
        if ($heading.Text -cne $expected) { throw "Saved Text1 was '$($heading.Text)'. Expected '$expected'." }
    }

    Assert-PersistedHeading $report 'Customers List'
    Open-Report $report
    $label = Wait-For { $field = Find-Label; if ($field.Current.Value -eq 'Customers List') { $field } } 'RptStudio heading'
    $label.SetValue('Edited in Visual Studio')
    Wait-For { $ide.ActiveDocument.Saved -eq $false } 'dirty report tab' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved report tab' | Out-Null
    Assert-PersistedHeading $report 'Edited in Visual Studio'
    $ide.ActiveDocument.Close(2) # vsSaveChangesNo
    Open-Report $report
    Wait-For { (Find-Label).Current.Value -eq 'Edited in Visual Studio' } 'saved native label' | Out-Null
    $copy = Join-Path $temp 'Copy.rpt'
    (Find-Label).SetValue('Saved as a copy')
    $ide.ActiveDocument.Save($copy)
    Wait-For { Test-Path $copy } 'Save As copy' | Out-Null
    Assert-PersistedHeading $copy 'Saved as a copy'
    Assert-PersistedHeading $report 'Edited in Visual Studio'
    $ide.ActiveDocument.Close(2)
    Open-Report $copy
    Wait-For { (Find-Label).Current.Value -eq 'Saved as a copy' } 'edited label in copy' | Out-Null
    $ide.ActiveDocument.Close(2)
    Open-Report $report
    Wait-For { (Find-Label).Current.Value -eq 'Edited in Visual Studio' } 'original after Save As' | Out-Null
    Write-Host "Verified Visual Studio $($ide.Version): open, edit, dirty state, Save, Save As, close and reopen."
} catch {
    if ($process) { $process.Refresh(); Write-Host "Window title: $($process.MainWindowTitle)" }
    if ($condition) { $field = Find-Label; if ($field) { Write-Host "Visible label: $($field.Current.Value)" } }
    if ($ide) { Write-Host "Active document: $($ide.ActiveDocument.FullName). Active window: $($ide.ActiveWindow.Caption)." }
    if (Test-Path $activity) {
        ([xml](Get-Content $activity -Raw)).activity.entry | Where-Object type -eq 'Error' | Select-Object -Last 5 source,description | Format-List | Out-Host
    }
    throw
} finally {
    if ($ide) { try { $ide.Quit() } catch {} }
    if ($process -and !$process.HasExited -and !$process.WaitForExit(5000)) { $process.Kill() }
    Remove-Item $temp -Force -Recurse
}
