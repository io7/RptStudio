# Verify a native report, its embedded child and the PDF printed from the unsaved design.
function Test-PrintPreview([string]$template, [string]$dataFile) {
    $printedDesign = Join-Path $temp 'Print gallery.rpt'
    $pdf = Join-Path $temp 'Verified printout.pdf'
    Copy-Item $template $printedDesign -Force
    $before = (Get-FileHash $printedDesign).Hash
    Open-Report $printedDesign -Designer
    $heading = (Read-Report $printedDesign).Sections.Objects | Where-Object Name -ceq 'Text1' | Select-Object -First 1
    (Editor-Control ('RptStudioObject' + $heading.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Set-EditorValue 'RptStudioLabelText' 'Dispatch preview'
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of \d+$' } 'printed page' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    function Current-PageText { (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
    Wait-For { (Current-PageText) -match '1,001' } 'subreport data on the first page' | Out-Null
    $position = (Editor-Control 'RptStudioPrintPosition').Current.Name
    if ($position -notmatch '^Page 1 of (\d+)$' -or [int]$Matches[1] -lt 2) { throw "Expected a paginated subreport, found '$position'." }
    $count = [int]$Matches[1]
    if (!(Editor-Control 'RptStudioPrintedPage').Current.IsEnabled) { throw 'Missing page image.' }
    $pageText = @(Current-PageText)
    for ($n = 2; $n -le $count; $n++) {
        Invoke-EditorButton 'RptStudioPrintNext'
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -eq "Page $n of $count" } 'next printed page' | Out-Null
        $pageText += Current-PageText
    }
    $last = Current-PageText
    if ($last -notmatch '1,075' -or $last -notmatch 'Mainville') { throw 'Missing child or main values on the final page.' }
    if (($pageText -join ' ') -notmatch 'Dispatch\s+preview') { throw 'The printed report did not include the pending heading edit.' }
    Invoke-EditorButton 'RptStudioPrintSave'
    # The Windows file picker is an owned window. Its UI Automation parent varies between VS shells.
    $dialog = Wait-For {
        $handle = [RptStudioTestAutomation]::FindFileDialog($process, 'Save printed PDF')
        if ($handle -ne [IntPtr]::Zero) { return [Windows.Automation.AutomationElement]::FromHandle($handle) }
    } 'PDF save dialog'
    $edit = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::Edit)
    $name = Wait-For { $dialog.FindAll([Windows.Automation.TreeScope]::Descendants,$edit) | Where-Object { $_.Current.AutomationId -eq '1001' -or $_.Current.Name -like 'File name*' } | Select-Object -First 1 } 'PDF filename'
    $name.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($pdf)
    $ok = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), '1'
    $dialog.FindFirst([Windows.Automation.TreeScope]::Descendants,$ok).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-For { (Test-Path $pdf) -and (Get-Item $pdf).Length -gt 1000 } 'printed PDF on disk' | Out-Null
    if ([Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($pdf),0,5) -cne '%PDF-') { throw 'Export did not create a PDF.' }
    Invoke-EditorButton 'RptStudioPrintPrevious'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -eq "Page $($count-1) of $count" } 'previous printed page' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    if ((Get-FileHash $printedDesign).Hash -ne $before -or $ide.ActiveDocument.Saved) { throw 'Preview changed the native file or cleared its unsaved edit.' }
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved print gallery' | Out-Null
    Close-Report $printedDesign
    Open-Report $printedDesign -Designer
    if ((Read-Report $printedDesign).Sections.Objects.Text -notcontains 'Dispatch preview') { throw 'Native print gallery lost its edited heading.' }
    Close-Report $printedDesign
    Write-Host 'Verified native edits, paginated main and subreport rows, PDF export and reopen in installed Visual Studio.'
}
