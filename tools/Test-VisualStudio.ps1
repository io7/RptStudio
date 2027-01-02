# Run on a disposable Windows runner with the built VSIX installed for this user.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallationPath,
    [switch]$InvoiceHandoffOnly,
    [switch]$HandoffOnly,
    [switch]$PrintJobsOnly
)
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
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetDlgItem(IntPtr window, int id);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, WindowCallback callback, IntPtr state);
    [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll", EntryPoint="SendMessageW", CharSet=CharSet.Unicode)]
    static extern IntPtr SendText(IntPtr window, uint message, IntPtr count, string value);
    [DllImport("user32.dll", EntryPoint="SendMessageW", CharSet=CharSet.Unicode)]
    static extern IntPtr ReadText(IntPtr window, uint message, IntPtr count, StringBuilder value);
    static IntPtr FileNameField(IntPtr dialog) {
        IntPtr field = IntPtr.Zero;
        int best = 0;
        EnumChildWindows(dialog, (window, unused) => {
            var type = new StringBuilder(128);
            GetClassName(window, type, type.Capacity);
            if (!IsWindowVisible(window) || type.ToString() != "Edit") return true;
            int score = GetDlgCtrlID(window) == 1152 ? 3 : 0;
            for (var parent=GetParent(window); parent!=IntPtr.Zero && parent!=dialog; parent=GetParent(parent)) {
                if (GetDlgCtrlID(parent) == 1148) { score=4; break; } // Common-dialog filename combo.
                GetClassName(parent, type, type.Capacity);
                if (type.ToString() == "ComboBox" && GetDlgCtrlID(window) == 1001) score=Math.Max(score,2);
            }
            if (score > best) { best=score; field=window; }
            return true;
        }, IntPtr.Zero);
        return field;
    }
    public static bool SetFileName(IntPtr dialog, string path) {
        IntPtr field = FileNameField(dialog);
        if (field == IntPtr.Zero || SendText(field, 0x000C, IntPtr.Zero, path) == IntPtr.Zero) return false;
        var actual = new StringBuilder(path.Length + 2);
        ReadText(field, 0x000D, new IntPtr(actual.Capacity), actual);
        return actual.ToString() == path;
    }
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    public static bool TypeSaveName(IntPtr dialog, string name) {
        // WM_SETTEXT can change the edit box while Save still uses its suggested name.
        // Type into the filename field and let the dialog process the edits before IDOK.
        IntPtr field = FileNameField(dialog);
        if (field == IntPtr.Zero) return false;
        var actual = new StringBuilder(512);
        ReadText(field, 0x000D, new IntPtr(actual.Capacity), actual);
        if (actual.Length == 0) return false;
        if (actual.ToString() == name) return true;
        const uint EM_SETSEL = 0x00B1, WM_CHAR = 0x0102;
        if (!PostMessage(field, EM_SETSEL, IntPtr.Zero, new IntPtr(-1))) return false;
        foreach (char character in name)
            if (!PostMessage(field, WM_CHAR, new IntPtr(character), new IntPtr(1))) return false;
        return false; // Wait-For reads the result on the next poll.
    }
    public static bool AcceptFileDialog(IntPtr dialog) {
        // Activate the real Windows file picker's IDOK command, including its filename validation.
        return PostMessage(dialog, 0x0111, new IntPtr(1), GetDlgItem(dialog, 1));
    }
    public static bool CancelFileDialog(IntPtr dialog) {
        // IDCANCEL, as the picker's Cancel button sends it.
        return PostMessage(dialog, 0x0111, new IntPtr(2), GetDlgItem(dialog, 2));
    }
    public static IntPtr FindFileDialog(Process process, string title) {
        foreach (ProcessThread thread in process.Threads) {
            IntPtr dialog = IntPtr.Zero;
            EnumThreadWindows((uint)thread.Id, (window, unused) => {
                if (!IsWindowVisible(window)) return true;
                var name = new StringBuilder(64);
                GetClassName(window, name, name.Capacity);
                if (name.ToString() != "#32770") return true;
                var caption = new StringBuilder(256);
                GetWindowText(window, caption, caption.Capacity);
                if (caption.ToString() != title) return true;
                dialog = window;
                return false;
            }, IntPtr.Zero);
            if (dialog != IntPtr.Zero) return dialog;
        }
        return IntPtr.Zero;
    }
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint relation);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr window);
    public static bool HasDisabledOwner(int handle) {
        IntPtr owner = GetWindow(new IntPtr(handle), 4);
        return owner != IntPtr.Zero && !IsWindowEnabled(owner);
    }
    public static List<IntPtr> DocumentWindows(Process process) {
        var found = new List<IntPtr>();
        foreach (ProcessThread thread in process.Threads) {
            EnumThreadWindows((uint)thread.Id, (window, unused) => {
                if (!IsWindowVisible(window)) return true;
                var name = new StringBuilder(256);
                GetClassName(window, name, name.Capacity);
                if (!name.ToString().StartsWith("HwndWrapper", StringComparison.Ordinal)) return true;
                GetWindowText(window, name, name.Capacity);
                var title = name.ToString();
                // The shell gives a dirty floating document an asterisk and some WPF frames no caption.
                if (title.Contains("Microsoft Visual Studio") || title.IndexOf(".rpt", StringComparison.OrdinalIgnoreCase) >= 0)
                    found.Insert(0, window);
                else found.Add(window);
                return true;
            }, IntPtr.Zero);
        }
        return found;
    }
    public static List<string> DescribeWindows(Process process) {
        var lines = new List<string>();
        foreach (ProcessThread thread in process.Threads) {
            EnumThreadWindows((uint)thread.Id, (window, unused) => {
                var type = new StringBuilder(256);
                GetClassName(window, type, type.Capacity);
                var title = new StringBuilder(256);
                GetWindowText(window, title, title.Capacity);
                if (IsWindowVisible(window) || title.Length > 0)
                    lines.Add(type + " '" + title + "'" + (IsWindowVisible(window) ? "" : " hidden") + (IsWindowEnabled(window) ? "" : " disabled"));
                return true;
            }, IntPtr.Zero);
        }
        return lines;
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
$canvasFile = Join-Path $temp 'Canvas.rpt'
Copy-Item $report $canvasFile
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
        Canvas.rpt = Canvas.rpt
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
    # Visual Studio rejects calls while it starts.
    Wait-For { $ide.SuppressUI = $true; $ide.MainWindow.Visible = $true; return $true } 'visible Visual Studio window' | Out-Null
    if ($solution) { Wait-For { $ide.Solution.FullName -eq $solution } 'report solution' | Out-Null }
    function Open-Report([string]$path, [switch]$designer, [switch]$canvasOnly) {
        # DTE can reject OpenFile or Activate while the shell is busy.
        # Reopening the same path selects its existing document window.
        Wait-For {
            if ($designer) {
                $tab = $ide.ItemOperations.OpenFile($path, '{7651A702-06E5-11D1-8EBD-00A0C90F26EA}')
            } else {
                $tab = $ide.ItemOperations.OpenFile($path)
            }
            $tab.Activate()
            return $ide.ActiveDocument.FullName -eq $path
        } "open report $path" | Out-Null
        if (!$canvasOnly) {
            $tools = (Editor-Control 'RptStudioShowReportTools').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
            if ($tools.Current.ToggleState -eq [Windows.Automation.ToggleState]::Off) { $tools.Toggle() }
        }
    }
    Open-Report $anchor -CanvasOnly
    $condition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), 'RptStudioLabelText'
    function Find-EditorControls($query) {
        $process.Refresh()
        $handles = @([RptStudioTestAutomation]::DocumentWindows($process))
        foreach ($value in @($ide.MainWindow.HWnd, $ide.ActiveWindow.HWnd, $process.MainWindowHandle)) {
            if ($value) { $handles += [IntPtr]$value }
        }
        foreach ($handle in $handles | Where-Object { $_ -ne [IntPtr]::Zero } | Select-Object -Unique) {
            # A floating document or shell popup can disappear while UI Automation resolves its handle.
            try {
                $window = [Windows.Automation.AutomationElement]::FromHandle($handle)
                $elements = $window.FindAll([Windows.Automation.TreeScope]::Descendants, $query)
            } catch { continue }
            foreach ($box in $elements) { $box }
        }
    }
    function Find-Label([string]$expected) {
        foreach ($box in Find-EditorControls $condition) {
            $field = $box.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
            if (!$PSBoundParameters.ContainsKey('expected') -or $field.Current.Value -ceq $expected) { return $field }
        }
    }
    function Editor-Control([string]$id) {
        $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), $id
        Wait-For {
            $control = Find-EditorControls $query | Select-Object -First 1
            if ($control) { return $control }
            # VS 2026 can activate a tool window after an edit while ActiveDocument still identifies the report.
            $ide.ActiveDocument.Activate()
            return $null
        } $id
    }
    # After a dialog closes, keyboard focus is back in the outline: on the node $id, or else on the
    # selected report object. A timeout names the element that has the focus instead.
    function Wait-OutlineFocus([string]$description, [string]$id) {
        Wait-For {
            $focused = [Windows.Automation.AutomationElement]::FocusedElement
            if (!$focused) { throw 'No element has keyboard focus.' }
            $current = $focused.Current
            if ($id) {
                if ($current.AutomationId -ceq $id) { return $true }
            } elseif ($current.ControlType -eq [Windows.Automation.ControlType]::TreeItem -and $current.AutomationId -clike 'RptStudioObject*' -and
                $focused.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
                return $true
            }
            throw "Keyboard focus is on $($current.ControlType.ProgrammaticName) '$($current.Name)' ($($current.AutomationId))."
        } $description | Out-Null
    }
    function Set-EditorValue([string]$id, [string]$value) {
        (Editor-Control $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
    }
    function Get-EditorValue([string]$id) {
        (Editor-Control $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    }
    function Invoke-EditorButton([string]$id) {
        $button = Wait-For {
            $control = Editor-Control $id
            if ($control.Current.IsEnabled) { $control }
        } "enabled $id"
        $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    function Save-EditedReport([string]$path) {
        Wait-For { $ide.ActiveDocument.FullName -eq $path -and !$ide.ActiveDocument.Saved } "dirty report $path" | Out-Null
        # The shell can refuse Save after a dialog closes, even when IsAvailable
        # is true. Retry only while the same document still has unsaved changes.
        Wait-For {
            $document = $ide.ActiveDocument
            if ($document.FullName -ne $path) { return $false }
            if ($document.Saved) { return $true }
            $null = $document.Activate()
            if (!$ide.Commands.Item('File.SaveSelectedItems').IsAvailable) { return $false }
            if ($ide.ActiveDocument.FullName -ne $path -or $ide.ActiveDocument.Saved) { return $false }
            $ide.ExecuteCommand('File.SaveSelectedItems')
            return $true
        } "Save command on $path" | Out-Null
        Wait-For { $ide.ActiveDocument.FullName -eq $path -and $ide.ActiveDocument.Saved } "saved report $path" | Out-Null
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
    function Read-Report([string]$path) {
        $bytes = [IO.File]::ReadAllBytes($path)
        if ($bytes.Length -lt 8 -or [BitConverter]::ToString($bytes, 0, 8) -ne 'D0-CF-11-E0-A1-B1-1A-E1') {
            throw "Unexpected compound file header after saving $($bytes.Length) bytes: $([BitConverter]::ToString($bytes,0,[Math]::Min(8,$bytes.Length)))"
        }
        Invoke-FileReader 'inspect' $path
    }
    function Invoke-FileReader([ValidateSet('inspect','print-page','new-subreport-clock')][string]$command, [string]$path) {
        # Give the worker the file as its native stdin handle. Windows PowerShell's
        # text writer can emit an encoding preamble when it opens a redirected pipe.
        $start = New-Object Diagnostics.ProcessStartInfo
        $start.FileName = $env:ComSpec
        $start.Arguments = '/d /s /c ""%RPTSTUDIO_TEST_ENGINE%" %RPTSTUDIO_TEST_COMMAND% < "%RPTSTUDIO_TEST_FILE%""'
        $start.EnvironmentVariables['RPTSTUDIO_TEST_COMMAND'] = $command
        $start.EnvironmentVariables['RPTSTUDIO_TEST_ENGINE'] = $engine
        $start.EnvironmentVariables['RPTSTUDIO_TEST_FILE'] = $path
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $reader = [Diagnostics.Process]::Start($start)
        try {
            $json = $reader.StandardOutput.ReadToEndAsync()
            $errorText = $reader.StandardError.ReadToEndAsync()
            $reader.WaitForExit()
            if ($reader.ExitCode) { throw "The engine could not reopen $path (exit $($reader.ExitCode)). $($errorText.Result)" }
            $json.Result | ConvertFrom-Json
        } finally { $reader.Dispose() }
    }
    function Invoke-FramedFileReader([string]$command, [byte[]]$json, [byte[]]$content) {
        $request = Join-Path $temp 'reader-request.bin'
        $packet = [IO.File]::Create($request)
        try {
            $packet.Write([BitConverter]::GetBytes($json.Length),0,4)
            $packet.Write($json,0,$json.Length)
            $packet.Write($content,0,$content.Length)
        } finally { $packet.Dispose() }
        Invoke-FileReader $command $request
    }
    function Assert-PersistedHeading([string]$path, [string]$expected) {
        $layout = Read-Report $path
        if ($layout.WriteVersion -ne 1 -or $layout.Revision -cne (Get-FileHash -LiteralPath $path).Hash) {
            throw 'The inspected save protocol or revision does not match the native file.'
        }
        $heading = $layout.Sections.Objects | Where-Object Name -eq 'Text1'
        if ($heading.Text -cne $expected) { throw "Saved Text1 was '$($heading.Text)'. Expected '$expected'." }
    }
    function Invoke-DesignerHistory([ValidateSet('Edit.Undo','Edit.Redo')][string]$command, [string]$focusId) {
        # The designer owns Undo only while keyboard focus is outside a text box, so put it on an
        # outline node first. A rerendered outline has a new node with the same automation id.
        Wait-For {
            $node = Editor-Control $focusId
            $node.SetFocus()
            $node.Current.HasKeyboardFocus
        } "keyboard focus on $focusId" | Out-Null
        # DTE throws "command is not available" when the designer has no step to take.
        $ide.ExecuteCommand($command)
    }

    . "$PSScriptRoot/Test-PrintPreview.ps1"
    . "$PSScriptRoot/Test-PrintJob.ps1"
    if ($PrintJobsOnly) { Test-PrintJob; return }
    if ($InvoiceHandoffOnly -or $HandoffOnly) {
        . "$PSScriptRoot/Test-Canvas.ps1"
        . "$PSScriptRoot/Test-InvoiceHandoff.ps1"
        Test-InvoiceHandoff "$root/tests/fixtures/meridian/CustomerStatement.rpt" "$root/tests/fixtures/meridian/InvoiceHandoff.json"
        if ($HandoffOnly) {
            . "$PSScriptRoot/Test-SharedNameHandoff.ps1"
            Test-SharedNameHandoff "$root/artifacts/invoice-handoff"
            . "$PSScriptRoot/Test-SqlServer.ps1"
            . "$PSScriptRoot/Test-SqlRefresh.ps1"
            Test-SqlRefresh "$root/artifacts/invoice-handoff"
            . "$PSScriptRoot/Test-UpgradeHandoff.ps1"
            Test-UpgradeHandoff
            . "$PSScriptRoot/Test-InsertCrossTab.ps1"
            Test-CrossTabHandoff "$root/artifacts/invoice-handoff/cross-tab"
            . "$PSScriptRoot/Test-FormattedText.ps1"
            Test-FormattedTextHandoff "$root/artifacts/invoice-handoff/formatted-text"
            . "$PSScriptRoot/Test-InsertGroup.ps1"
            . "$PSScriptRoot/Test-RecordSorts.ps1"
            Test-RecordSortHandoff "$root/tests/fixtures/meridian/BasicSyntax.rpt" "$root/artifacts/invoice-handoff/detail-sorts"
        }
        return
    }
    . "$PSScriptRoot/Test-InsertPicture.ps1"
    Test-InsertPicture "$root/src/RptStudio.Core/BlankReport.rpt" "$root/tests/fixtures/PictureMark.png"
    . "$PSScriptRoot/Test-ImportSubreport.ps1"
    Test-ImportSubreport "$root/src/RptStudio.Core/BlankReport.rpt" "$root/samples/ReportCustomer.rpt"
    . "$PSScriptRoot/Test-Canvas.ps1"
    if ($env:RUNNER_ENVIRONMENT -eq 'github-hosted') {
        . "$PSScriptRoot/Test-SqlServer.ps1"
        Test-SqlServer
    }
    Test-SubreportFormat (Join-Path $temp 'Embedded customers.rpt') 'Subreport1' 'Customer list.rpt'
    . "$PSScriptRoot/Test-SectionExpert.ps1"
    Test-SectionExpert "$root/samples/ReportCustomer.rpt"
    . "$PSScriptRoot/Test-PropertyBrowser.ps1"
    Test-PropertyBrowser "$root/tests/fixtures/ComponentGallery.rpt"
    Assert-PersistedHeading $report 'Customers List'
    Open-Report $report
    $label = Wait-For { Find-Label 'Customers List' } 'RptStudio heading'
    . "$PSScriptRoot/Test-DesignerLayout.ps1"
    Test-DesignerLayout
    $headingNode = 'RptStudioObject' + ((Read-Report $report).Sections.Objects | Where-Object Name -eq 'Text1').Id
    $label.SetValue('Edited in Visual Studio')
    Wait-For { $ide.ActiveDocument.Saved -eq $false } 'dirty report tab' | Out-Null
    # A sidebar caption change is one designer Undo step. Undo of the only change makes the report clean.
    Invoke-DesignerHistory 'Edit.Undo' $headingNode
    Wait-For { $label.Current.Value -ceq 'Customers List' -and $ide.ActiveDocument.Saved } 'caption Undo to the clean report' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $headingNode
    Wait-For { $label.Current.Value -ceq 'Edited in Visual Studio' -and !$ide.ActiveDocument.Saved } 'caption Redo' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved report tab' | Out-Null
    Assert-PersistedHeading $report 'Edited in Visual Studio'
    # Save keeps the step. Undo shows the previous caption as an unsaved change, and Redo returns to the saved file.
    Invoke-DesignerHistory 'Edit.Undo' $headingNode
    Wait-For { $label.Current.Value -ceq 'Customers List' -and !$ide.ActiveDocument.Saved } 'caption Undo after Save' | Out-Null
    Assert-PersistedHeading $report 'Edited in Visual Studio'
    Invoke-DesignerHistory 'Edit.Redo' $headingNode
    Wait-For { $label.Current.Value -ceq 'Edited in Visual Studio' -and $ide.ActiveDocument.Saved } 'caption Redo to the saved file' | Out-Null
    # Save As through the same live WPF control. Closing this tab first lets the
    # shell put Solution Explorer in front of the editor on a noninteractive runner.
    if ($label.Current.Value -cne 'Edited in Visual Studio') { throw 'The active editor did not retain the saved heading.' }
    $copy = Join-Path $temp 'Copy.rpt'
    $label.SetValue('Saved as a copy')
    Wait-For { $ide.ActiveDocument.Saved -eq $false } 'dirty report before Save As' | Out-Null
    # A reader can deny atomic file replacement. VS must keep the edit available for Save As.
    $selection = Editor-Control 'RptStudioSelection'
    $beforeFailure = $selection.Current.Name
    $guard = [IO.File]::Open($report, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        try { $null = $ide.ActiveDocument.Save() } catch { Write-Host 'Visual Studio reported the rejected save.' }
        Wait-For { $selection.Current.Name -and $selection.Current.Name -cne $beforeFailure } 'save error in the inspector' | Out-Null
        if ($ide.ActiveDocument.Saved -or $label.Current.Value -cne 'Saved as a copy') {
            throw 'A failed native save cleared the pending heading.'
        }
        Assert-PersistedHeading $report 'Edited in Visual Studio'
    } finally { $guard.Dispose() }
    $ide.ActiveDocument.Save($copy)
    Wait-For { Test-Path $copy } 'Save As copy' | Out-Null
    Close-Report $copy
    Open-Report $copy -Designer
    Assert-PersistedHeading $ide.ActiveDocument.FullName 'Saved as a copy'
    Close-Report $copy
    Open-Report $report -Designer
    Assert-PersistedHeading $ide.ActiveDocument.FullName 'Edited in Visual Studio'
    Close-Report $report
    $shiftedReport = Join-Path $temp 'Caption history.rpt'
    Copy-Item "$root/samples/ReportCustomer.rpt" $shiftedReport
    Open-Report $shiftedReport -Designer
    $before = (Read-Report $shiftedReport).Sections.Objects
    $first = $before | Where-Object Name -ceq 'Text3'
    $second = $before | Where-Object Name -ceq 'Text4'
    (Editor-Control ('RptStudioObject' + $first.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    (Wait-For { Find-Label $first.Text } 'first caption').SetValue("Customer ID`r`nSecond line")
    (Editor-Control ('RptStudioObject' + $second.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    (Wait-For { Find-Label $second.Text } 'second caption').SetValue('Customer display name')
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved both captions' | Out-Null
    $saved = (Read-Report $shiftedReport).Sections.Objects | Where-Object Name -ceq 'Text4'
    if ($saved.Id -ceq $second.Id -or $saved.Text -cne 'Customer display name') { throw 'Saving the extra paragraph did not move the second caption as expected.' }
    $laterNode = 'RptStudioObject' + $saved.Id
    # Undo of a caption goes back to the report before the save, where the object has its earlier ID.
    $earlierNode = 'RptStudioObject' + $second.Id
    Wait-For { Find-Label 'Customer display name' } 'selection retained after the earlier paragraph changed' | Out-Null
    function Is-Selected([string]$name) { (Editor-Control 'RptStudioSelection').Current.Name -like ($name + ' *') }
    function Label-Lines { (Find-Label).Current.Value -replace "`r`n", "`n" }
    Invoke-DesignerHistory 'Edit.Undo' $laterNode
    Wait-For { (Is-Selected 'Text4') -and (Find-Label $second.Text) -and !$ide.ActiveDocument.Saved } 'undo on the same second object after its ID changed' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $earlierNode
    Wait-For { (Is-Selected 'Text4') -and (Find-Label 'Customer display name') -and $ide.ActiveDocument.Saved } 'redo to the saved second caption' | Out-Null
    # The multiline caption was entered with CRLF and is inspected with LF. Undo and Redo of both
    # steps after Save return to the saved file, on the same objects.
    $firstNode = 'RptStudioObject' + ((Read-Report $shiftedReport).Sections.Objects | Where-Object Name -ceq 'Text3').Id
    Invoke-DesignerHistory 'Edit.Undo' $laterNode
    Wait-For { (Is-Selected 'Text4') -and (Label-Lines) -ceq $second.Text -and !$ide.ActiveDocument.Saved } 'second caption Undo' | Out-Null
    Invoke-DesignerHistory 'Edit.Undo' $firstNode
    Wait-For { (Is-Selected 'Text3') -and (Label-Lines) -ceq $first.Text -and !$ide.ActiveDocument.Saved } 'multiline caption Undo after Save' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $firstNode
    Wait-For { (Is-Selected 'Text3') -and (Label-Lines) -ceq "Customer ID`nSecond line" -and !$ide.ActiveDocument.Saved } 'multiline caption Redo with the second still undone' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $earlierNode
    Wait-For { (Is-Selected 'Text4') -and (Label-Lines) -ceq 'Customer display name' -and $ide.ActiveDocument.Saved } 'Redo of both captions to the saved file' | Out-Null
    # Saving the undone captions removes the paragraph, so Text4 gets its earlier record ID back.
    Invoke-DesignerHistory 'Edit.Undo' $laterNode
    Invoke-DesignerHistory 'Edit.Undo' $firstNode
    Wait-For { (Is-Selected 'Text3') -and (Label-Lines) -ceq $first.Text } 'both captions undone' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved undone captions' | Out-Null
    $undone = (Read-Report $shiftedReport).Sections.Objects
    $undoneFirst = $undone | Where-Object Name -ceq 'Text3'
    $undoneSecond = $undone | Where-Object Name -ceq 'Text4'
    if ($undoneFirst.Text -cne $first.Text -or $undoneSecond.Text -cne $second.Text -or $undoneSecond.Id -cne $second.Id) {
        throw 'Saving the undone captions did not restore the original captions and record ID.'
    }
    Invoke-DesignerHistory 'Edit.Redo' ('RptStudioObject' + $undoneFirst.Id)
    Invoke-DesignerHistory 'Edit.Redo' ('RptStudioObject' + $undoneSecond.Id)
    Wait-For { (Is-Selected 'Text4') -and (Label-Lines) -ceq 'Customer display name' -and !$ide.ActiveDocument.Saved } 'Redo of both captions after saving their Undo' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved redone captions' | Out-Null
    $redone = (Read-Report $shiftedReport).Sections.Objects
    if (($redone | Where-Object Name -ceq 'Text3').Text -cne "Customer ID`nSecond line" -or ($redone | Where-Object Name -ceq 'Text4').Text -cne 'Customer display name') {
        throw 'The redone captions were not saved.'
    }
    Close-Report $shiftedReport
    $gallery = Join-Path $temp 'Gallery.rpt'
    Copy-Item "$root/tests/fixtures/ComponentGallery.rpt" $gallery
    Open-Report $gallery -Designer
    $initial = Read-Report $gallery
    foreach ($control in $initial.Sections.Objects | Where-Object { $_.Id -and !$_.GridId }) {
        $node = Editor-Control ('RptStudioObject' + $control.Id)
        $node.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if ($control.Kind -in @('Chart','Map')) {
            $title = Wait-For { Find-Label $control.Text } "stored title for $($control.Name)"
            $title.SetValue('Revised ' + $control.Name)
        }
        if ($control.Name -eq 'Text1') {
            Set-EditorValue 'RptStudioFontFamily' 'Courier New'
            Set-EditorValue 'RptStudioFontPoints' '14'
            Invoke-EditorButton 'RptStudioApplyFont'
        }
    }
    $parentTitle = $initial.Sections.Objects | Where-Object Name -ceq 'Text1'
    $childTitle = $initial.Subreports[0].Layout.Sections.Objects | Where-Object Name -ceq 'Text1'
    $placement = $initial.Sections.Objects | Where-Object Name -ceq 'Subreport1'
    (Editor-Control ('RptStudioObject' + $placement.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-EditorButton 'RptStudioOpenSubreport'
    (Editor-Control ('RptStudioObject' + $childTitle.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-For { Find-Label $childTitle.Text } 'original embedded title' | Out-Null
    Set-EditorValue 'RptStudioLabelText' 'Edited inside subreport'
    Wait-For { Find-Label 'Edited inside subreport' } 'changed embedded title' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved component gallery' | Out-Null
    Close-Report $gallery
    Open-Report $gallery -Designer
    $saved = Read-Report $gallery
    $drawings = @($saved.Sections.Objects | Where-Object { $_.Kind -in @('Chart','Map') })
    if ($drawings.Count -ne 17) { throw 'Missing drawing after saving and reopening.' }
    foreach ($drawing in $drawings) {
        if ($drawing.Text -cne ('Revised ' + $drawing.Name)) { throw "Lost title for $($drawing.Name)." }
    }
    $savedParent = $saved.Sections.Objects | Where-Object Name -ceq 'Text1'
    $savedChild = $saved.Subreports[0].Layout.Sections.Objects | Where-Object Name -ceq 'Text1'
    if ($savedParent.Font.Family -cne 'Courier New' -or $savedParent.Font.Size -ne 14 -or $savedParent.Text -cne $parentTitle.Text) {
        throw 'The parent must keep its text and use the edited font.'
    }
    if ($savedChild.Text -cne 'Edited inside subreport' -or $savedChild.Font.Family -cne $childTitle.Font.Family -or $savedChild.Font.Size -ne $childTitle.Font.Size) {
        throw 'The child must keep its font and use the edited text.'
    }
    $frame = $saved.Sections.Objects | Where-Object Name -ceq 'Frame'
    $galleryTitle = $saved.Sections.Objects | Where-Object Name -ceq 'Text1'
    (Editor-Control ('RptStudioObject' + $galleryTitle.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Set-EditorValue 'RptStudioLabelText' "Heading`r`nLine two`r`nLine three"
    Wait-For { !$ide.ActiveDocument.Saved } 'pending multiline caption before moving the frame' | Out-Null
    (Editor-Control ('RptStudioObject' + $frame.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-For { (Is-Selected 'Frame') -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('240 twips from the top') } 'selected frame before changing destination' | Out-Null
    Set-EditorValue 'RptStudioEndOffset' '200'
    Invoke-EditorButton 'RptStudioApplyDestination'
    Wait-For { (Is-Selected 'Frame') -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('200 twips from the top') } 'applied drawing destination over pending caption edit' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Is-Selected 'Frame') } 'selection after changing the drawing destination' | Out-Null
    $newFrame = (Read-Report $gallery).Sections.Objects | Where-Object Name -ceq 'Frame'
    if ($newFrame.Id -ceq $frame.Id -or $newFrame.Endpoint.Y -ne 200) { throw 'The saved frame did not move with the caption.' }
    Invoke-DesignerHistory 'Edit.Undo' ('RptStudioObject' + $newFrame.Id)
    Wait-For { (Is-Selected 'Frame') -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('240 twips from the top') -and !$ide.ActiveDocument.Saved } 'frame selection after Undo' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' ('RptStudioObject' + $frame.Id)
    Wait-For { (Is-Selected 'Frame') -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('200 twips from the top') -and $ide.ActiveDocument.Saved } 'frame selection after Redo' | Out-Null

    Close-Report $gallery
    $catalog = Join-Path $temp 'Catalog.rpt'
    Copy-Item "$root/tests/fixtures/meridian/ProductCatalog.rpt" $catalog
    Open-Report $catalog -Designer
    $catalogObjects = (Read-Report $catalog).Sections.Objects
    $item = $catalogObjects | Where-Object Name -eq 'Text9'
    $box = $catalogObjects | Where-Object Name -eq 'Box1'
    (Editor-Control 'RptStudioRowPreview').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    foreach ($entry in @(@('1','Visible in row preview'), @('0','Suppressed in row preview'))) {
        Set-EditorValue 'RptStudioRowInput' ('{"product.is_hazardous":"' + $entry[0] + '","RecordNumber":2}')
        Invoke-EditorButton 'RptStudioCalculateRow'
        Wait-For { (Editor-Control ('RptStudioObject' + $item.Id)).Current.ItemStatus -eq $entry[1] } $entry[1] | Out-Null
        if ((Editor-Control ('RptStudioObject' + $box.Id)).Current.ItemStatus -ne 'Visible in row preview') {
            throw 'A row column named RecordNumber suppressed the box without record context.'
        }
    }
    Write-Host "Verified Visual Studio $($ide.Version) saved and reopened the gallery and evaluated both product-catalog rows."
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintSave').Current.IsEnabled } 'initial catalog preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Invoke-EditorButton 'RptStudioPrintSavedRows'
    Wait-For {
        (Editor-Control 'RptStudioPrintMessage').Current.Name.Contains('saved data could not be read') -and
        (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Previous preview*'
    } 'unreadable catalog rows' | Out-Null
    if ((Editor-Control 'RptStudioPrintSave').Current.IsEnabled -or (Editor-Control 'RptStudioPrintSend').Current.IsEnabled) {
        throw 'The previous catalog pages are still available to print or export.'
    }
    Invoke-EditorButton 'RptStudioPrintApply'
    Wait-For {
        (Editor-Control 'RptStudioPrintSave').Current.IsEnabled -and (Editor-Control 'RptStudioPrintSend').Current.IsEnabled -and
        (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' -and
        !(Editor-Control 'RptStudioPrintMessage').Current.Name.Contains('saved data could not be read')
    } 'successful catalog retry' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $catalog
    . "$PSScriptRoot/Test-LegacyFields.ps1"
    Test-LegacyFields "$root/tests/fixtures/LegacyFields.rpt"
    Test-UpgradeCopy "$root/tests/fixtures/Legacy85Upgrade.rpt"
    . "$PSScriptRoot/Test-OlapGrid.ps1"
    Test-OlapGrid "$root/tests/fixtures/OlapGrid.rpt"
    . "$PSScriptRoot/Test-OleObjects.ps1"
    Test-OleObjects "$root/tests/fixtures/OleObjects.rpt"
    . "$PSScriptRoot/Test-FormulaGroup.ps1"
    Test-FormulaGroup "$root/tests/fixtures/meridian/TransitTime.rpt" "$root/tests/fixtures/meridian/TransitShipments.json"
    . "$PSScriptRoot/Test-GroupOrder.ps1"
    Test-GroupOrder "$root/tests/fixtures/meridian/TransitTime.rpt" "$root/tests/fixtures/meridian/TransitShipments.json"
    . "$PSScriptRoot/Test-InsertGroup.ps1"
    Test-InsertGroup "$root/tests/fixtures/meridian/BasicSyntax.rpt" "$root/tests/fixtures/meridian/CustomerGroups.json"
    . "$PSScriptRoot/Test-RecordSorts.ps1"
    Test-RecordSorts "$root/tests/fixtures/meridian/BasicSyntax.rpt"
    . "$PSScriptRoot/Test-InsertCrossTab.ps1"
    Test-InsertCrossTab "$root/tests/fixtures/CrossTabSales.rpt"
    . "$PSScriptRoot/Test-FormulaWorkshop.ps1"
    Test-FormulaWorkshop "$root/tests/fixtures/meridian/BasicSyntax.rpt"
    . "$PSScriptRoot/Test-CarrierGroup.ps1"
    Test-CarrierGroup "$root/tests/fixtures/meridian/CarrierScorecard.rpt" "$root/tests/fixtures/meridian/FormulaScorecards.json" '@TargetPct'
    Test-CarrierGroup "$root/tests/fixtures/meridian/CarrierScorecard.rpt" "$root/tests/fixtures/meridian/DateScorecards.json" 'carrier_scorecard.period_month' 'Monthly'
    . "$PSScriptRoot/Test-SummaryFunctions.ps1"
    Test-SummaryFunctions "$root/tests/fixtures/meridian/GroupDrawings.rpt" "$root/tests/fixtures/meridian/SummaryCustomers.json"
    . "$PSScriptRoot/Test-ObjectLooks.ps1"
    Test-ObjectLooks "$root/tests/fixtures/ObjectLooks.rpt"
    . "$PSScriptRoot/Test-WideShape.ps1"
    Test-WideShape "$root/tests/fixtures/meridian/WideShape.rpt"
    . "$PSScriptRoot/Test-DrawingStyles.ps1"
    Test-DrawingStyles "$root/tests/fixtures/meridian/GroupDrawings.rpt" "$root/tests/fixtures/meridian/CustomerGroups.json" "$root/tests/fixtures/SpanningLines.rpt"
    . "$PSScriptRoot/Test-ExtendedLines.ps1"
    Test-ExtendedLines "$root/tests/fixtures/meridian/GroupDrawings.rpt" "$root/tests/fixtures/meridian/CustomerGroups.json"
    . "$PSScriptRoot/Test-GroupDrawings.ps1"
    Test-GroupDrawings "$root/tests/fixtures/meridian/GroupDrawings.rpt" "$root/tests/fixtures/meridian/CustomerGroups.json"
    . "$PSScriptRoot/Test-EmbeddedGroupDrawings.ps1"
    Test-EmbeddedGroupDrawings "$root/tests/fixtures/meridian/EmbeddedGroupDrawings.rpt" "$root/tests/fixtures/meridian/EmbeddedGroupDrawings.json"
    . "$PSScriptRoot/Test-BoundsHistory.ps1"
    Test-BoundsHistory "$root/tests/fixtures/meridian/EmbeddedGroupDrawings.rpt"
    . "$PSScriptRoot/Test-SuppressionFormulas.ps1"
    Test-SuppressionFormulas "$root/tests/fixtures/meridian/SuppressionDialects.rpt" "$root/tests/fixtures/meridian/SuppressionDialects.json"
    . "$PSScriptRoot/Test-ConditionalFormats.ps1"
    Test-ConditionalFormats "$root/tests/fixtures/meridian/ConditionalFormatDialects.rpt" "$root/tests/fixtures/meridian/CarrierScorecard.json"
    $mixed = Join-Path $temp 'MixedTextFields.rpt'
    Copy-Item "$root/tests/fixtures/MixedTextFields.rpt" $mixed
    Open-Report $mixed -Designer
    $owner = (Read-Report $mixed).Sections.Objects | Where-Object Name -ceq 'SizeProbe'
    $ownerNode = Editor-Control ('RptStudioObject' + $owner.Id)
    $ownerNode.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $tools = (Editor-Control 'RptStudioShowReportTools').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($tools.Current.ToggleState -ne 'On') { $tools.Toggle() }
    foreach ($index in 0,3) {
        $node = Editor-Control ('RptStudioTextElement' + $owner.Id + '.' + $index)
        $node.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $caption = if ($index -eq 0) { 'Text Formatting' } else { 'Format Embedded Field' }
        Wait-For { (Editor-Control 'RptStudioFormatObject').Current.Name.StartsWith($caption) } "$caption for the selected occurrence" | Out-Null
        Invoke-EditorButton 'RptStudioFormatObject'
        $sheet = FormatControl 'RptStudioFormatEditor'
        if ($sheet.Current.Name -notlike ("Text Format*SizeProbe*" + ($index + 1) + '.*')) { throw "Wrong text occurrence: $($sheet.Current.Name)" }
        $null = FormatControl 'RptStudioFormatValue_FontSize'
        $ids = @((FormatControl 'RptStudioFormatTabs').FindAll([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.AutomationId })
        $expected = if ($index -eq 0) { 0 } else { 6 }
        if (@($ids -like 'RptStudioFormatValue_*').Count -ne 6 -or @($ids -like 'RptStudioFormatCondition_*').Count -ne $expected) {
            throw "Unexpected Font controls for $caption."
        }
        if ($index -eq 0) { InvokeFormat 'RptStudioFormatCancel' } else {
            (FormatControl 'RptStudioFormatValue_FontSize').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('11')
            InvokeFormat 'RptStudioFormatOK'
        }
        Wait-For { -not (FindFormatControl 'RptStudioFormatEditor') } 'return from Text Format' | Out-Null
    }
    Wait-For { !$ide.ActiveDocument.Saved } 'dirty second embedded field' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved second embedded field' | Out-Null
    Close-Report $mixed
    Open-Report $mixed -Designer
    $runs = ((Read-Report $mixed).Sections.Objects | Where-Object Name -ceq 'SizeProbe').TextElements
    if ($runs[1].Font.Size -ne 8 -or $runs[3].Font.Size -ne 11 -or $runs[1].Text -cne $runs[3].Text) {
        throw 'The repeated embedded database field lost its independent fonts on reopening.'
    }
    Write-Host 'Installed Visual Studio distinguished the literal and field font formulas, saved the second occurrence and reopened both independent sizes.'
    Close-Report $mixed
    . "$PSScriptRoot/Test-FormattedText.ps1"
    Test-FormattedText "$root/tests/fixtures/EmbeddedPrintCounter.rpt" "$root/samples/ReportCustomer.rpt"
    . "$PSScriptRoot/Test-DeleteControls.ps1"
    Test-DeleteControls "$root/tests/fixtures/ComponentGallery.rpt" "$root/tests/fixtures/PrintPreview.json"
    Test-PrintPreview "$root/tests/fixtures/ComponentGallery.rpt" "$root/tests/fixtures/PrintPreview.json"
    Test-PrintJob
    $aging = Join-Path $temp 'InvoiceAging.rpt'
    Copy-Item "$root/tests/fixtures/meridian/InvoiceAging.rpt" $aging
    Open-Report $aging -Designer
    $crossTab = (Read-Report $aging).Sections.Objects | Where-Object Name -eq 'CrossTab1'
    (Editor-Control ('RptStudioCanvas' + $crossTab.Id)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $formatTabs = FormatControl 'RptStudioFormatTabs'
    $tabFilter = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::TabItem)
    $tabNames = $formatTabs.FindAll([Windows.Automation.TreeScope]::Children,$tabFilter) | ForEach-Object { $_.Current.Name }
    if (($tabNames -join ',') -cne 'Common,Border,Hyperlink') { throw "Unexpected cross-tab Format Editor tabs: $tabNames" }
    InvokeFormat 'RptStudioFormatCancel'
    Wait-For { -not (FindFormatControl 'RptStudioFormatEditor') } 'close cross-tab Format Editor' | Out-Null
    (Editor-Control ('RptStudioObject' + $crossTab.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    (Editor-Control 'RptStudioGridLines').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Wait-For { !$ide.ActiveDocument.Saved } 'dirty grid' | Out-Null
    function Test-GridLines([bool]$expected) {
        $toggle = (Editor-Control 'RptStudioGridLines').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
        return ($toggle.Current.ToggleState -eq [Windows.Automation.ToggleState]::On) -eq $expected
    }
    $gridNode = 'RptStudioObject' + $crossTab.Id
    Invoke-DesignerHistory 'Edit.Undo' $gridNode
    Wait-For { $ide.ActiveDocument.Saved -and (Test-GridLines $true) } 'undo grid edit to original' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $gridNode
    Wait-For { !$ide.ActiveDocument.Saved -and (Test-GridLines $false) } 'redo grid edit' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved grid' | Out-Null
    Invoke-DesignerHistory 'Edit.Undo' $gridNode
    Wait-For { !$ide.ActiveDocument.Saved -and (Test-GridLines $true) } 'undo after saving grid' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $gridNode
    Wait-For { $ide.ActiveDocument.Saved -and (Test-GridLines $false) } 'redo back to saved grid' | Out-Null
    Close-Report $aging
    Open-Report $aging -Designer
    $crossTab = (Read-Report $aging).Sections.Objects | Where-Object Name -eq 'CrossTab1'
    if ($crossTab.CrossTab.Options.ShowGrid) { throw 'Grid change did not survive reopening' }
    (Editor-Control ('RptStudioObject' + $crossTab.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-EditorButton 'RptStudioShowGridPreview'
    Set-EditorValue 'RptStudioPreviewRows' (Get-Content "$root/tests/fixtures/meridian/AgingInvoices.json" -Raw)
    function Assert-AgingGrid([string[][]]$expected) {
        Invoke-EditorButton 'RptStudioCalculateGrid'
        Wait-For {
            $table = Editor-Control 'RptStudioPreviewTable'
            $gridPattern = $table.GetCurrentPattern([Windows.Automation.GridPattern]::Pattern)
            if ($gridPattern.Current.RowCount -ne $expected.Length -or $gridPattern.Current.ColumnCount -ne $expected[0].Length) { return $false }
            for ($r = 0; $r -lt $expected.Length; $r++) {
                for ($c = 0; $c -lt $expected[$r].Length; $c++) {
                    if ($gridPattern.GetItem($r,$c).Current.Name -cne $expected[$r][$c]) { return $false }
                }
            }
            return $true
        } 'all invoice grid cells' | Out-Null
    }
    $amounts = @(@('31-60','0.00','1,234.50','1,234.50'),@('Current','-2.25','0.00','-2.25'),@('Total','-2.25','1,234.50','1,232.25'))
    $counts = @(@('31-60','0','1','1'),@('Current','1','0','1'),@('Total','1','1','2'))
    $sum = 'Sum of invoice.amount_gross'
    $count = 'Distinct count of invoice.invoice_id'
    Assert-AgingGrid $amounts
    Select-GroupChoice 'RptStudioPreviewMeasures' $count
    Assert-AgingGrid $counts
    Select-GroupChoice 'RptStudioPreviewMeasures' 'All summaries'
    $combined = for ($i = 0; $i -lt $amounts.Length; $i++) {
        ,(@($amounts[$i][0],$sum) + $amounts[$i][1..3])
        ,(@($counts[$i][0],$count) + $counts[$i][1..3])
    }
    Assert-AgingGrid $combined
    if (!$ide.ActiveDocument.Saved) { throw 'Choosing preview summaries changed the native report' }
    $agingTitle = (Read-Report $aging).Sections.Objects | Where-Object Name -eq 'Text1'
    (Editor-Control ('RptStudioObject' + $agingTitle.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Set-EditorValue 'RptStudioLabelText' "Invoice aging`r`nNew heading`r`nPending text"
    Wait-For { !$ide.ActiveDocument.Saved } 'pending multiline title above the cross-tab' | Out-Null
    (Editor-Control ('RptStudioObject' + $crossTab.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-EditorButton 'RptStudioShowGridPreview'
    Set-EditorValue 'RptStudioPreviewRows' (Get-Content "$root/tests/fixtures/meridian/AgingInvoices.json" -Raw)
    Select-GroupChoice 'RptStudioPreviewMeasures' 'All summaries'
    Assert-AgingGrid $combined
    Invoke-DesignerHistory 'Edit.Undo' ('RptStudioObject' + $crossTab.Id)
    Wait-For { $ide.ActiveDocument.Saved } 'undo the pending title after preview' | Out-Null
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'invoice page' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content "$root/tests/fixtures/meridian/AgingInvoices.json" -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $agingPage = Wait-For {
        $text = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        $line = $text -replace '\s+', ' '
        foreach ($row in 'East West Total','31-60 0.00 1,234.50 1,234.50 0 1 1','Current -2.25 0.00 -2.25 1 0 1','Total -2.25 1,234.50 1,232.25 1 1 2') {
            if (!$line.Contains($row)) { return $false }
        }
        return $text
    } 'invoice PDF with all calculated amounts'
    Assert-ExportedPages ([IO.Path]::ChangeExtension($aging,'.pdf')) @{ 1 = $agingPage }
    Invoke-EditorButton 'RptStudioPrintClose'
    Write-Host 'Verified all six rows of amounts and distinct invoice counts in the reopened grid and exported PDF.'
    Close-Report $aging
    Test-CanvasAuthoring $canvasFile
    Test-LinkedPrint $catalog "$root/tests/fixtures/LinkedProducts.json"
    . "$PSScriptRoot/Test-LinkedSubreport.ps1"
    Test-LinkedSubreport "$root/tests/fixtures/LinkedSubreport.rpt" "$root/tests/fixtures/LinkedSubreport.json" -LinkSources "$root/tests/fixtures/LinkSources.rpt"
    Test-LinkedSubreport "$root/tests/fixtures/SubreportNames.rpt" "$root/tests/fixtures/LinkedSubreport.json" -CollidingNames
    Test-RangePrint "$root/tests/fixtures/RangeCustomers.rpt" "$root/tests/fixtures/RangeCustomers.json"
    . "$PSScriptRoot/Test-StringRange.ps1"
    Test-StringRange "$root/tests/fixtures/StringRangeCustomers.rpt" "$root/tests/fixtures/StringRangeCustomers.json"
    . "$PSScriptRoot/Test-MultiValueParameters.ps1"
    Test-MultiValueParameters "$root/tests/fixtures/PlacedPrompts.rpt" "$root/tests/fixtures/MultiValuePrompts.json"
    Test-DatabaseFieldAuthoring $catalog 'product.hs_code'
    . "$PSScriptRoot/Test-DatabaseFieldOutline.ps1"
    Test-DatabaseFieldOutline "$root/tests/fixtures/meridian/CustomerStatement.rpt" "$root/src/RptStudio.Core/BlankReport.rpt" "$root/tests/fixtures/LegacyFields.rpt"
    . "$PSScriptRoot/Test-ReportFields.ps1"
    Test-ReportFields "$root/tests/fixtures/meridian/CustomerStatement.rpt" "$root/tests/fixtures/meridian/StatementFields.json"
    . "$PSScriptRoot/Test-BlankReport.ps1"
    Test-BlankReport
    Test-NewSqliteReport "$root/tests/fixtures/meridian/PreviewCustomers.sqlite"
    Test-BlankSubreport "$root/src/RptStudio.Core/BlankReport.rpt"
    . "$PSScriptRoot/Test-SqlitePreview.ps1"
    Test-SqlitePreview "$root/tests/fixtures/meridian/GroupDrawings.rpt" "$root/tests/fixtures/meridian/PreviewCustomers.sqlite"
    Test-DatabasePictures "$root/tests/fixtures/meridian/ProductCatalog.rpt" "$root/tests/fixtures/meridian/ProductPictures.sqlite"
    . "$PSScriptRoot/Test-PlaceDatabasePicture.ps1"
    Test-PlaceDatabasePicture "$root/tests/fixtures/meridian/ProductCatalog.rpt" "$root/tests/fixtures/LinkedProducts.json"
    . "$PSScriptRoot/Test-SavedRows.ps1"
    $savedFixture = & node "$PSScriptRoot/get-saved-rows-fixture.cjs"
    if ($LASTEXITCODE -ne 0) { throw 'Could not stage the public synthetic saved-row fixture.' }
    Test-SavedRows $savedFixture
    $embeddedFixture = & node "$PSScriptRoot/get-saved-rows-fixture.cjs" --subreport
    if ($LASTEXITCODE -ne 0) { throw 'Could not stage the synthetic saved subreport.' }
    Test-SavedRows $embeddedFixture -WithSubreport
} catch {
    Write-Host "Smoke test failed at line $($_.InvocationInfo.ScriptLineNumber): $($_.Exception.Message)"
    if ($process) { $process.Refresh() }
    if ($process -and $process.HasExited) { Write-Host "Visual Studio exited with code $($process.ExitCode)." }
    elseif ($process) {
        Write-Host "Window title: $($process.MainWindowTitle). Responding: $($process.Responding)."
        # A dialog that never opened and one that UI Automation cannot read need different fixes.
        foreach ($line in [RptStudioTestAutomation]::DescribeWindows($process)) { Write-Host "Window: $line" }
        if ($condition) {
            $field = Find-Label
            if ($field) { Write-Host "Visible label: $($field.Current.Value)" }
            foreach ($id in 'RptStudioSelection','RptStudioReportTools') {
                $q = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), $id
                foreach ($e in Find-EditorControls $q) { Write-Host "$id '$($e.Current.Name)' at $($e.Current.BoundingRectangle)" }
            }
        }
        if ($ide) { Write-Host "Active document: $($ide.ActiveDocument.FullName). Active window: $($ide.ActiveWindow.Caption)." }
    }
    if (Test-Path $activity) {
        ([xml](Get-Content $activity -Raw)).activity.entry | Where-Object type -eq 'Error' | Select-Object -Last 5 source,description | Format-List | Out-Host
    }
    throw
} finally {
    if ($ide) { try { $ide.Quit() } catch {} }
    if ($process -and !$process.HasExited -and !$process.WaitForExit(5000)) { $process.Kill() }
    Remove-Item -LiteralPath $temp.FullName -Force -Recurse -ErrorAction SilentlyContinue
}
