# Print from the installed editor through the Windows print dialog, to the queues of New-PrintQueues.ps1.
# They write to a file, so this test cannot reach a printer.
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
public static class RptStudioPrintTest {
    delegate bool WindowCallback(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, WindowCallback callback, IntPtr state);
    [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll", EntryPoint="SendMessageW", CharSet=CharSet.Unicode)] static extern IntPtr GetText(IntPtr window, uint message, IntPtr count, StringBuilder value);
    [DllImport("user32.dll", EntryPoint="SendMessageW", CharSet=CharSet.Unicode)] static extern IntPtr SetText(IntPtr window, uint message, IntPtr count, string value);
    [DllImport("user32.dll", EntryPoint="SendMessageW")] static extern IntPtr Send(IntPtr window, uint message, IntPtr count, IntPtr value);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint relation);
    public static IntPtr Owner(IntPtr window) { return GetWindow(window, 4); }
    static IntPtr Child(IntPtr dialog, int id) {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(dialog, (window, unused) => {
            if (GetDlgCtrlID(window) != id || !IsWindowVisible(window)) return true;
            found = window;
            return false;
        }, IntPtr.Zero);
        return found;
    }
    public static bool Click(IntPtr dialog, int id) {
        IntPtr button = Child(dialog, id);
        if (button != IntPtr.Zero) Send(button, 0x00F5, IntPtr.Zero, IntPtr.Zero); // BM_CLICK
        return button != IntPtr.Zero;
    }
    public static bool Type(IntPtr dialog, int id, string text) {
        IntPtr field = Child(dialog, id);
        if (field != IntPtr.Zero) SetText(field, 0x000C, IntPtr.Zero, text); // WM_SETTEXT
        return field != IntPtr.Zero;
    }
    public static string[] Describe(IntPtr dialog) {
        var lines = new List<string>();
        EnumChildWindows(dialog, (window, unused) => {
            var type = new StringBuilder(128); GetClassName(window, type, type.Capacity);
            var text = new StringBuilder(256); GetText(window, 0x000D, new IntPtr(text.Capacity), text);
            lines.Add(GetDlgCtrlID(window) + " " + type + " '" + text + "'" + (IsWindowVisible(window) ? "" : " hidden"));
            return true;
        }, IntPtr.Zero);
        return lines.ToArray();
    }
    // The distance in points from each edge of a page image to its first mark. The preview draws 1.75 dots to a point.
    public static double[] Margins(string image) {
        using (var bytes = new MemoryStream(Convert.FromBase64String(image)))
        using (var page = new Bitmap(bytes)) {
            int left = page.Width, top = page.Height, right = 0, bottom = 0;
            for (int y = 0; y < page.Height; y++)
                for (int x = 0; x < page.Width; x++) {
                    if (page.GetPixel(x, y).G > 200) continue;
                    left = Math.Min(left, x); right = Math.Max(right, x + 1); top = Math.Min(top, y); bottom = y + 1;
                }
            return new[] { left / 1.75, top / 1.75, (page.Width - right) / 1.75, (page.Height - bottom) / 1.75, page.Width > page.Height ? 1 : 0 };
        }
    }
}
'@

function Test-PrintJob {
    if (!$env:RPTSTUDIO_TEST_QUEUE -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { Write-Host 'Skipped print jobs: this computer has no test queue.'; return }
    $rows = '[{"Number":1},{"Number":2},{"Number":3}]'
    function Print-Message { (Editor-Control 'RptStudioPrintMessage').Current.Name }
    function Print-Dialog {
        # The dialog starts on the default printer, which must be one that writes to a file.
        $standard = (Get-CimInstance Win32_Printer -Filter 'Default=TRUE').Name
        if ($standard -cnotin $env:RPTSTUDIO_TEST_QUEUE, $env:RPTSTUDIO_TEST_QUEUE_PAUSED, 'Microsoft Print to PDF') { throw "The default printer is $standard." }
        Invoke-EditorButton 'RptStudioPrintSend'
        Wait-For {
            $handle = [RptStudioTestAutomation]::FindFileDialog($process, 'Print')
            if ($handle -ne [IntPtr]::Zero) { return $handle }
        } 'the Windows print dialog'
    }
    function Wait-PrintMessage([string]$pattern) {
        try { Wait-For { (Print-Message) -match $pattern } "print result '$pattern'" 120 | Out-Null }
        catch { throw "$($_.Exception.Message) The preview says: $(Print-Message)" }
        Write-Host "  $(Print-Message)"
    }
    function Page-Of([byte[]]$bytes, [int]$number) {
        Invoke-FramedFileReader 'print-page' ([Text.Encoding]::ASCII.GetBytes("$number")) $bytes
    }
    foreach ($orientation in 'Portrait', 'Landscape') {
        $file = Join-Path $temp "PaperEdge$orientation.rpt"
        $pdf = [IO.Path]::ChangeExtension($file, '.pdf')
        Copy-Item "$root/tests/fixtures/PaperEdge$orientation.rpt" $file
        Open-Report $file -Designer
        Invoke-EditorButton 'RptStudioPrintPreview'
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'acceptance report' | Out-Null
        (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        Set-EditorValue 'RptStudioPrintInput' $rows
        Invoke-EditorButton 'RptStudioPrintApply'
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq 'Page 1 of 4' } 'four pages' | Out-Null
        (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        Assert-ExportedPages $pdf @{ 1 = (Get-EditorValue 'RptStudioPrintText') }
        $exported = [IO.File]::ReadAllBytes($pdf)

        # Cancel in the Windows dialog sends nothing.
        [IO.File]::WriteAllBytes($env:RPTSTUDIO_TEST_QUEUE_FILE, [byte[]]@())
        $dialog = Print-Dialog
        if ($orientation -eq 'Portrait') { [RptStudioPrintTest]::Describe($dialog) | ForEach-Object { Write-Host "    $_" } }
        if (![RptStudioTestAutomation]::CancelFileDialog($dialog)) { throw 'Could not cancel the print dialog.' }
        Wait-PrintMessage '^Printing was cancelled\. Nothing was sent to the printer\.$'
        if ((Get-Item $env:RPTSTUDIO_TEST_QUEUE_FILE).Length) { throw 'A cancelled dialog sent a job.' }

        # The dialog opens with the default printer, every page and one copy.
        $dialog = Print-Dialog
        if (![RptStudioTestAutomation]::AcceptFileDialog($dialog)) { throw 'Could not accept the print dialog.' }
        Wait-PrintMessage "^Printed on $env:RPTSTUDIO_TEST_QUEUE`: 4 pages, A4 $($orientation.ToLowerInvariant()) at actual size"
        $printed = [IO.File]::ReadAllBytes($env:RPTSTUDIO_TEST_QUEUE_FILE)
        for ($number = 1; $number -le 4; $number++) {
            $sheet = Page-Of $printed $number
            if ($sheet.Count -ne 4) { throw "The queue wrote $($sheet.Count) sheets for 4 pages." }
            $found = [RptStudioPrintTest]::Margins($sheet.Image)
            $wanted = [RptStudioPrintTest]::Margins((Page-Of $exported $number).Image)
            for ($i = 0; $i -lt 5; $i++) {
                if ([Math]::Abs($found[$i] - $wanted[$i]) -gt 1.5) {
                    throw "Sheet $number has its marks at $($found -join ', ') pt. The exported PDF has them at $($wanted -join ', ') pt."
                }
            }
            if ($number -eq 1) { Write-Host ("  Marks at {0:0.0}, {1:0.0}, {2:0.0}, {3:0.0} pt from the edges; exported PDF {4:0.0}, {5:0.0}, {6:0.0}, {7:0.0} pt." -f ($found[0..3] + $wanted[0..3])) }
        }
        if ($orientation -eq 'Portrait') {
            # A page range and copies from the dialog. This driver makes one copy, so the job holds both, in page order.
            $dialog = Print-Dialog
            if (![RptStudioPrintTest]::Click($dialog, 1059) -or ![RptStudioPrintTest]::Type($dialog, 1152, '2-3') -or ![RptStudioPrintTest]::Type($dialog, 1153, '2')) {
                throw 'Could not choose pages and copies in the print dialog.'
            }
            if (![RptStudioTestAutomation]::AcceptFileDialog($dialog)) { throw 'Could not accept the pages and copies.' }
            Wait-PrintMessage "^Printed on $env:RPTSTUDIO_TEST_QUEUE`: 2 pages, 2 copies, A4 portrait at actual size"
            $printed = [IO.File]::ReadAllBytes($env:RPTSTUDIO_TEST_QUEUE_FILE)
            $sheets = 1..4 | ForEach-Object { Page-Of $printed $_ }
            if ($sheets[0].Count -ne 4 -or $sheets[0].Image -cne $sheets[2].Image -or $sheets[1].Image -cne $sheets[3].Image -or $sheets[0].Image -ceq $sheets[1].Image) {
                throw 'Two copies of pages 2 and 3 did not come out as 2, 3, 2, 3.'
            }

            $choice = Editor-Control 'RptStudioPrintSize'
            $choice.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
            $fit = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), 'Fit to page'
            (Wait-For { $choice.FindFirst([Windows.Automation.TreeScope]::Descendants, $fit) } 'Fit to page').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
            $choice.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
            if (![RptStudioTestAutomation]::AcceptFileDialog((Print-Dialog))) { throw 'Could not accept the fitted print.' }
            Wait-PrintMessage "^Printed on $env:RPTSTUDIO_TEST_QUEUE`: 4 pages, fitted to the printer's paper"

            # A long job is cancelled while it is drawn.
            $dialog = Print-Dialog
            if (![RptStudioPrintTest]::Type($dialog, 1153, '99') -or ![RptStudioTestAutomation]::AcceptFileDialog($dialog)) { throw 'Could not start the long print job.' }
            Wait-PrintMessage '^Printing on '
            if ((Editor-Control 'RptStudioPrintClose').Current.IsEnabled) { throw 'The preview could be closed while it printed.' }
            Invoke-EditorButton 'RptStudioPrintStop'
            Wait-PrintMessage '^Printing was cancelled\. The job was removed from the print queue\.'

            # The dialog starts on the default printer. A paused one keeps the job, and the preview says that it did not print.
            function Use-Printer([string]$name) {
                $printer = Get-CimInstance Win32_Printer -Filter "Name='$name'"
                if (($printer | Invoke-CimMethod -MethodName SetDefaultPrinter).ReturnValue) { throw "$name could not be made the default printer." }
            }
            Use-Printer $env:RPTSTUDIO_TEST_QUEUE_PAUSED
            try {
                if (![RptStudioTestAutomation]::AcceptFileDialog((Print-Dialog))) { throw 'Could not accept the paused printer.' }
                Wait-PrintMessage "^Not printed: $env:RPTSTUDIO_TEST_QUEUE_PAUSED is paused\. "
                Wait-For { [Windows.Automation.AutomationElement]::FocusedElement.Current.AutomationId -ceq 'RptStudioPrintSave' } 'keyboard focus on Save PDF' | Out-Null

                # This one asks for a file name in a window of the engine, which must be in front of Visual Studio.
                Use-Printer 'Microsoft Print to PDF'
                foreach ($end in 'save', 'cancel', 'stop') {
                    if (![RptStudioTestAutomation]::AcceptFileDialog((Print-Dialog))) { throw 'Could not accept Microsoft Print to PDF.' }
                    $prompt = Wait-For {
                        $worker = Get-Process RptStudio.EditorHost -ErrorAction SilentlyContinue | Select-Object -First 1
                        if (!$worker) { throw "No engine is running. The preview says: $(Print-Message)" }
                        $handle = [RptStudioTestAutomation]::FindFileDialog($worker, 'Save Print Output As')
                        if ($handle -ne [IntPtr]::Zero) { return $handle }
                    } 'the file name window of Microsoft Print to PDF'
                    Start-Sleep -Milliseconds 700 # The window is found before it is in front.
                    if ([RptStudioPrintTest]::GetForegroundWindow() -ne $prompt) { throw 'The file name window opened behind another window.' }
                    # Windows disables the owner, which is Visual Studio, while the file name window is open.
                    $owner = [RptStudioPrintTest]::Owner($prompt)
                    if ($owner -eq [IntPtr]::Zero -or [RptStudioPrintTest]::IsWindowEnabled($owner)) { throw 'The file name window has no disabled owner. This test expects Visual Studio there.' }
                    if ($end -eq 'save') {
                        $target = Join-Path $temp 'printed.pdf'
                        Wait-For { [RptStudioTestAutomation]::SetFileName($prompt, $target) } "name of the printed file" | Out-Null
                        if (![RptStudioTestAutomation]::AcceptFileDialog($prompt)) { throw "Could not save the printed file." }
                        Wait-PrintMessage '^(Printed on|Sent to) Microsoft Print to PDF: 4 pages'
                        if ((Page-Of ([IO.File]::ReadAllBytes($target)) 4).Count -ne 4) { throw 'Microsoft Print to PDF did not write four pages.' }
                    } else {
                        if ($end -eq 'stop') { Invoke-EditorButton 'RptStudioPrintStop' }
                        elseif (![RptStudioTestAutomation]::CancelFileDialog($prompt)) { throw 'Could not cancel the file name.' }
                        Wait-PrintMessage '^Printing was cancelled\. Nothing was sent to the printer\.$'
                    }
                    Wait-For { [RptStudioPrintTest]::IsWindowEnabled($owner) } "enabled Visual Studio window after $end" 10 | Out-Null
                }
            } finally { Use-Printer $env:RPTSTUDIO_TEST_QUEUE }
        }
        Invoke-EditorButton 'RptStudioPrintClose'
        Close-Report $file
    }
    Write-Host 'Installed Visual Studio printed both paper formats through the Windows print dialog at actual size, kept the pages, copies and size of the dialog, cancelled a job and reported a paused printer.'
}
