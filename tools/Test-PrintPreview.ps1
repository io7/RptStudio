function Open-PreviewJson([string]$path) {
    Invoke-EditorButton 'RptStudioPrintLoad'
    $dialog = Wait-For {
        $handle = [RptStudioTestAutomation]::FindFileDialog($process, 'Open print preview data')
        if ($handle -ne [IntPtr]::Zero) { $handle }
    } 'JSON file picker'
    Wait-For { [RptStudioTestAutomation]::SetFileName($dialog, $path) } 'JSON file name' | Out-Null
    if (![RptStudioTestAutomation]::AcceptFileDialog($dialog)) { throw 'Could not choose the JSON file.' }
}

# Verify a native report, its embedded child and the PDF printed from the unsaved design.
function Test-PrintPreview([string]$template, [string]$dataFile) {
    $printedDesign = Join-Path $temp 'Print gallery.rpt'
    $pdf = [IO.Path]::ChangeExtension($printedDesign, '.pdf')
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
    if ($pageText[0] -notmatch '\(\$84\)' -or $last -notmatch 'kr\s*-42') { throw 'The main or subreport credit amount uses the wrong sign position.' }
    Assert-ExportedPages $pdf @{ 1 = $pageText[0]; $count = $last }
    Invoke-EditorButton 'RptStudioPrintPrevious'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -eq "Page $($count-1) of $count" } 'previous printed page' | Out-Null
    $invalid = Join-Path $temp 'Invalid UTF8.json'
    [IO.File]::WriteAllBytes($invalid, [byte[]]@(255))
    Open-PreviewJson $invalid
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Previous preview*' } 'previous preview after file error' | Out-Null
    $failure = (Editor-Control 'RptStudioPrintMessage').Current.Name
    Invoke-EditorButton 'RptStudioPrintNext'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like "Previous preview*Page $count of $count" } 'previous preview on last page' | Out-Null
    if ((Editor-Control 'RptStudioPrintSave').Current.IsEnabled -or !$failure -or (Editor-Control 'RptStudioPrintMessage').Current.Name -cne $failure) {
        throw 'Changing pages lost the invalid UTF-8 warning or enabled export.'
    }
    Invoke-EditorButton 'RptStudioPrintApply'
    Wait-For { (Editor-Control 'RptStudioPrintSave').Current.IsEnabled -and (Current-PageText) -eq $pageText[0] } 'recovered preview' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    if ((Get-FileHash $printedDesign).Hash -ne $before -or $ide.ActiveDocument.Saved) { throw 'Preview changed the native file or cleared its unsaved edit.' }
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved print gallery' | Out-Null
    Close-Report $printedDesign
    Open-Report $printedDesign -Designer
    if ((Read-Report $printedDesign).Sections.Objects.Text -notcontains 'Dispatch preview') { throw 'Native print gallery lost its edited heading.' }
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'reopened preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Wait-For { (Current-PageText) -match '\(\$84\)' } 'reopened subreport credit amount' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $printedDesign
    Write-Host 'Verified native edits, main and subreport credit signs, exported PDF page text and reopen in installed Visual Studio.'
}

function Test-LinkedPrint([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Linked catalog.rpt'
    Copy-Item $template $file
    $before = (Get-FileHash $file).Hash
    Open-Report $file -Designer
    $heading = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'Text3'
    (Editor-Control ('RptStudioObject' + $heading.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Set-EditorValue 'RptStudioLabelText' 'Linked catalog'
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'catalog initial page' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Editor-Control 'RptStudioPrintTablesPanel').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $guide = (Editor-Control 'RptStudioPrintTables').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    if (!$guide.Contains('product.supplier_id = supplier.supplier_id (Inner)')) { throw 'The saved supplier link was absent.' }
    (Editor-Control 'RptStudioPrintTablesPanel').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Wait-For {
        $text = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        $text -match 'Birch\s+Works' -and $text -match 'Cedar\s+Supply' -and $text -match 'Linked\s+catalog' -and $text -notmatch 'Unmatched'
    } 'joined catalog page with the edited heading and both suppliers' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    if ((Get-FileHash $file).Hash -ne $before) { throw 'Printing changed the saved report.' }
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved linked catalog' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    if ((Read-Report $file).Sections.Objects.Text -notcontains 'Linked catalog') { throw 'Lost the saved catalog edit.' }
    Close-Report $file
    Write-Host 'Verified five stored joins, distinct supplier and product names, and native save/reopen in Visual Studio.'
}

function Test-RangePrint([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Edited range.rpt'
    Copy-Item $template $file -Force
    $before = (Get-FileHash $file).Hash
    function Show-RangePreview {
        Invoke-EditorButton 'RptStudioPrintPreview'
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'initial range preview' | Out-Null
        (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
        Invoke-EditorButton 'RptStudioPrintApply'
        (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        Wait-For {
            $page = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
            $page -match 'AtLower' -and $page -match 'InRange' -and $page -notmatch 'AtUpper|OutsideBefore|OutsideAfter'
        } 'saved exclusive upper bound' | Out-Null
        (Editor-Control 'RptStudioPrintRanges').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    }
    Open-Report $file -Designer
    $heading = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'Text1' | Select-Object -First 1
    (Editor-Control ('RptStudioObject' + $heading.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Set-EditorValue 'RptStudioLabelText' 'Range review'
    Show-RangePreview
    Set-EditorValue 'RptStudioRange0Lower' '18'
    (Editor-Control 'RptStudioRange0UpperInclusive').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Invoke-EditorButton 'RptStudioPrintRangesApply'
    Wait-For {
        $page = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        $page -match 'InRange' -and $page -match 'AtUpper' -and $page -notmatch 'AtLower|OutsideBefore|OutsideAfter'
    } 'edited inclusive upper bound' | Out-Null
    # A failed replacement must keep the visible bounds active for Apply data.
    foreach ($attempt in 'Reset', 'Load') {
        $previous = Get-EditorValue 'RptStudioPrintText'
        if ($attempt -eq 'Reset') {
            Set-EditorValue 'RptStudioPrintInput' '['
            Invoke-EditorButton 'RptStudioPrintRangesReset'
        } else {
            $invalid = Join-Path $temp 'Incomplete rows.json'
            [IO.File]::WriteAllText($invalid, '[')
            Open-PreviewJson $invalid
        }
        Wait-For {
            (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Previous preview*' -and (Editor-Control 'RptStudioPrintApply').Current.IsEnabled
        } "failed $attempt" | Out-Null
        if ((Get-EditorValue 'RptStudioPrintInput') -ne '[' -or (Get-EditorValue 'RptStudioPrintText') -cne $previous -or
            (Get-EditorValue 'RptStudioRange0Lower') -ne '18' -or (Editor-Control 'RptStudioPrintSave').Current.IsEnabled -or
            (Editor-Control 'RptStudioPrintSend').Current.IsEnabled) {
            throw "$attempt changed the displayed bounds or allowed printing after a failed refresh."
        }
        $marker = "Retry$attempt"
        Set-EditorValue 'RptStudioPrintInput' ((Get-Content $dataFile -Raw).Replace('InRange', $marker))
        Invoke-EditorButton 'RptStudioPrintApply'
        Wait-For { (Editor-Control 'RptStudioPrintSave').Current.IsEnabled -and (Get-EditorValue 'RptStudioPrintText') -match $marker } "retry after $attempt" | Out-Null
        $retried = Get-EditorValue 'RptStudioPrintText'
        if ($retried -notmatch 'AtUpper' -or $retried -match 'AtLower|OutsideBefore|OutsideAfter') {
            throw "Retry after $attempt ignored the edited interval."
        }
    }
    Invoke-EditorButton 'RptStudioPrintRangesReset'
    Wait-For {
        $page = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        $page -match 'AtLower' -and $page -notmatch 'AtUpper'
    } 'restored saved parameter bounds' | Out-Null
    # A successful reset releases the override so the next JSON interval takes effect.
    $rows = Get-Content $dataFile -Raw
    Set-EditorValue 'RptStudioPrintInput' ('{"rows":' + $rows + ',"parameters":{"Customer interval":{"lower":9,"upper":10}}}')
    Invoke-EditorButton 'RptStudioPrintApply'
    Wait-For {
        (Editor-Control 'RptStudioPrintSave').Current.IsEnabled -and (Get-EditorValue 'RptStudioPrintText') -match 'OutsideBefore'
    } 'JSON bounds after successful reset' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    if ((Get-FileHash $file).Hash -ne $before) { throw 'Setting a preview parameter changed the native file.' }
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved range design' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    if ((Read-Report $file).Sections.Objects.Text -notcontains 'Range review') { throw 'Lost the native heading edit.' }
    Show-RangePreview
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Verified saved and edited parameter bounds, reset and native save/reopen in Visual Studio.'
}

function Show-PrintPanels {
    foreach ($id in 'RptStudioPrintData', 'RptStudioPrintTextSection') {
        $panel = (Editor-Control $id).GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        if ($panel.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Expanded) { $panel.Expand() }
    }
}
# Pages forward from page 1 of the open preview and returns the text of every page by number.
function Read-PrintedPages([int]$count) {
    $pages = @{ 1 = (Get-EditorValue 'RptStudioPrintText') }
    for ($number = 2; $number -le $count; $number++) {
        Invoke-EditorButton 'RptStudioPrintNext'
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq "Page $number of $count" } "printed page $number of $count" | Out-Null
        $pages[$number] = Get-EditorValue 'RptStudioPrintText'
    }
    return $pages
}
function Assert-ExportedPages([string]$pdf, [hashtable]$pages, [scriptblock]$checkPage) {
    Invoke-EditorButton 'RptStudioPrintSave'
    # The Windows file picker is an owned window. Its UI Automation parent varies between VS shells.
    $dialog = Wait-For {
        $handle = [RptStudioTestAutomation]::FindFileDialog($process, 'Save printed PDF')
        if ($handle -ne [IntPtr]::Zero) { return $handle }
    } 'PDF save dialog'
    if (![RptStudioTestAutomation]::AcceptFileDialog($dialog)) { throw 'Could not confirm the default PDF destination.' }
    # A page without text makes a PDF below 1,000 bytes, so look for the end marker instead of a size.
    Wait-For {
        if (!(Test-Path $pdf)) { return $false }
        $written = [IO.File]::ReadAllBytes($pdf)
        return $written.Length -gt 32 -and [Text.Encoding]::ASCII.GetString($written, $written.Length - 32, 32).Contains('%%EOF')
    } 'printed PDF on disk' | Out-Null
    $pdfBytes = [IO.File]::ReadAllBytes($pdf)
    if ([Text.Encoding]::ASCII.GetString($pdfBytes,0,5) -cne '%PDF-') { throw 'Export did not create a PDF.' }
    foreach ($number in @($pages.Keys)) {
        $json = [Text.Encoding]::UTF8.GetBytes($number.ToString([Globalization.CultureInfo]::InvariantCulture))
        $exported = Invoke-FramedFileReader 'print-page' $json $pdfBytes
        if ($checkPage) { & $checkPage $exported }
        if (($exported.Text -replace '\r\n', "`n") -cne ($pages[$number] -replace '\r\n', "`n")) {
            throw "The exported PDF differs from preview on page $number."
        }
    }
}
