# Run on a disposable Windows runner with the built VSIX installed for this user.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$InstallationPath)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
public static class RptStudioTestAutomation {
    delegate bool WindowCallback(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, WindowCallback callback, IntPtr state);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder text, int count);
    public static List<IntPtr> DocumentWindows(Process process) {
        var found = new List<IntPtr>();
        foreach (ProcessThread thread in process.Threads) {
            EnumThreadWindows((uint)thread.Id, (window, unused) => {
                var name = new StringBuilder(256);
                GetClassName(window, name, name.Capacity);
                if (!name.ToString().StartsWith("HwndWrapper", StringComparison.Ordinal)) return true;
                GetWindowText(window, name, name.Capacity);
                var title = name.ToString();
                if (title.Contains("Microsoft Visual Studio") || title.EndsWith(".rpt", StringComparison.OrdinalIgnoreCase)) found.Add(window);
                return true;
            }, IntPtr.Zero);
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
$anchor = Join-Path $temp 'Start.rpt'
Copy-Item $report $anchor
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
    $launch = "/NoSplash /ResetSettings General /Log `"$activity`" `"$anchor`""
    if ((Get-Item $exe).VersionInfo.FileMajorPart -ge 18) {
        # The 2026 first-launch What's New page takes focus from loose documents.
        # Initialize the disposable profile before opening its report solution.
        $setup = Start-Process $exe -ArgumentList '/NoSplash /ResetSettings General /Command File.Exit' -PassThru
        if (!$setup.WaitForExit(150000)) { $setup.Kill(); throw 'Visual Studio did not finish initializing its test profile.' }
        $solution = Join-Path $temp 'Reports.sln'
        @'
Microsoft Visual Studio Solution File, Format Version 12.00
# Visual Studio Version 17
Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "Reports", "Reports", "{529CDAD1-FC79-43BD-8755-F00A3BCE1227}"
    ProjectSection(SolutionItems) = preProject
        Start.rpt = Start.rpt
        Smoke.rpt = Smoke.rpt
        Copy.rpt = Copy.rpt
    EndProjectSection
EndProject
Global
EndGlobal
'@ | Set-Content -Encoding ASCII $solution
        $launch = "/NoSplash /Log `"$activity`" `"$solution`""
    }
    $process = Start-Process $exe -ArgumentList $launch -PassThru
    Write-Host "Started Visual Studio process $($process.Id)."
    $ide = Wait-For { [RptStudioTestAutomation]::Find($process.Id) } 'Visual Studio automation' 150
    Write-Host "Connected to Visual Studio $($ide.Version)."
    $ide.SuppressUI = $true
    $ide.MainWindow.Visible = $true
    if ($solution) { Wait-For { $ide.Solution.FullName -eq $solution } 'report solution' | Out-Null }
    $startTab = $ide.ItemOperations.OpenFile($anchor)
    $startTab.Activate()
    Wait-For { $ide.ActiveDocument.FullName -eq $anchor } 'initial document' | Out-Null
    $condition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), 'RptStudioLabelText'
    function Find-Label([string]$expected) {
        $process.Refresh()
        $handles = @([RptStudioTestAutomation]::DocumentWindows($process))
        foreach ($value in @($ide.MainWindow.HWnd, $ide.ActiveWindow.HWnd, $process.MainWindowHandle)) {
            if ($value) { $handles += [IntPtr]$value }
        }
        foreach ($handle in $handles | Where-Object { $_ -ne [IntPtr]::Zero } | Select-Object -Unique) {
            $window = [Windows.Automation.AutomationElement]::FromHandle($handle)
            foreach ($box in $window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)) {
                $field = $box.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
                if (!$PSBoundParameters.ContainsKey('expected') -or $field.Current.Value -ceq $expected) { return $field }
            }
        }
    }
    function Open-Report([string]$path, [switch]$designer) {
        if ($designer) {
            $tab = $ide.ItemOperations.OpenFile($path, '{7651A702-06E5-11D1-8EBD-00A0C90F26EA}')
        } else {
            $tab = $ide.ItemOperations.OpenFile($path)
        }
        $tab.Activate()
        Wait-For { $ide.ActiveDocument.FullName -eq $path } 'active report document' | Out-Null
    }
    function Close-Report([string]$path) {
        Wait-For { $ide.ActiveDocument.FullName -eq $path } "active document $path" | Out-Null
        # Save As can leave DTE busy after the new file appears on disk. Retry
        # the named tab and verify that the shell actually removed it.
        Wait-For {
            foreach ($document in $ide.Documents) {
                if ($document.FullName -eq $path) {
                    $null = $document.Close(2)
                    return $false
                }
            }
            return $true
        } "close document $path" | Out-Null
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
    $label = Wait-For { Find-Label 'Customers List' } 'RptStudio heading'
    $label.SetValue('Edited in Visual Studio')
    Wait-For { $ide.ActiveDocument.Saved -eq $false } 'dirty report tab' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved report tab' | Out-Null
    Assert-PersistedHeading $report 'Edited in Visual Studio'
    # Save As through the same live WPF control. Closing this tab first lets the
    # shell put Solution Explorer in front of the editor on a noninteractive runner.
    if ($label.Current.Value -cne 'Edited in Visual Studio') { throw 'The active editor did not retain the saved heading.' }
    $copy = Join-Path $temp 'Copy.rpt'
    $label.SetValue('Saved as a copy')
    Wait-For { $ide.ActiveDocument.Saved -eq $false } 'dirty report before Save As' | Out-Null
    $ide.ActiveDocument.Save($copy)
    Wait-For { Test-Path $copy } 'Save As copy' | Out-Null
    Close-Report $copy
    Open-Report $copy -Designer
    Assert-PersistedHeading $ide.ActiveDocument.FullName 'Saved as a copy'
    Close-Report $copy
    Open-Report $report -Designer
    Assert-PersistedHeading $ide.ActiveDocument.FullName 'Edited in Visual Studio'
    Write-Host "Verified Visual Studio $($ide.Version): open, edit, dirty state, Save, Save As, close and reopen."
} catch {
    Write-Host "Smoke test failed at line $($_.InvocationInfo.ScriptLineNumber): $($_.Exception.Message)"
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
    Remove-Item -LiteralPath $temp.FullName -Force -Recurse -ErrorAction SilentlyContinue
}
