function Test-ImportSubreport([string]$blank, [string]$customers) {
    $file = Join-Path $temp 'Embedded customers.rpt'
    $source = Join-Path $temp 'Customer list.rpt'
    $relocated = Join-Path $temp 'Relocated customer source.rpt'
    Copy-Item -LiteralPath $blank -Destination $file
    Copy-Item -LiteralPath $customers -Destination $source
    Open-Report $file -Designer
    (Editor-Control 'RptStudioToolSubreport').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-EditorButton 'RptStudioBand0'
    $dialog = Wait-For {
        $handle = [RptStudioTestAutomation]::FindFileDialog($process, 'Insert subreport')
        if ($handle -ne [IntPtr]::Zero) { $handle }
    } 'subreport file picker'
    Wait-For { [RptStudioTestAutomation]::SetFileName($dialog, $source) } 'subreport source path' | Out-Null
    if (![RptStudioTestAutomation]::AcceptFileDialog($dialog)) { throw 'Could not select the child report.' }
    Wait-For { [RptStudioTestAutomation]::FindFileDialog($process, 'Insert subreport') -eq [IntPtr]::Zero } 'subreport file picker to close' | Out-Null
    Wait-For { $ide.ActiveDocument.FullName -eq $file -and !$ide.ActiveDocument.Saved -and
        (Editor-Control 'RptStudioSelection').Current.Name -like 'Subreport1 *' } 'inserted subreport placement' | Out-Null
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    Wait-For { $ide.Commands.Item('Edit.Undo').IsAvailable } 'subreport undo' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved } 'undone import' | Out-Null
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    Wait-For { $ide.Commands.Item('Edit.Redo').IsAvailable } 'subreport redo' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like 'Subreport1 *' } 'restored import' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Subreports[0].Name -ceq 'Customer list.rpt' } 'saved child report' | Out-Null
    Close-Report $file
    Move-Item -LiteralPath $source -Destination $relocated
    Open-Report $file -Designer
    $model = Read-Report $file
    $placement = $model.Sections[0].Objects[0]
    if ($placement.Kind -cne 'Subreport' -or $placement.SubreportId -cne '/1') { throw 'The embedded placement is missing after reopen.' }
    (Editor-Control ('RptStudioObject' + $placement.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-EditorButton 'RptStudioOpenSubreport'
    Wait-For { !(Editor-Control 'RptStudioToolSubreport').Current.IsEnabled } 'nesting disabled in child design' | Out-Null
    $heading = $model.Subreports[0].Layout.Sections.Objects | Where-Object Name -ceq 'Text1'
    (Editor-Control ('RptStudioObject' + $heading.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Set-EditorValue 'RptStudioLabelText' 'Imported customer list'
    Wait-For { !$ide.ActiveDocument.Saved } 'edited embedded heading' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved embedded heading' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' } 'import preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' '{"rows":[{}],"subreports":{"Customer list.rpt":[{"CustomerID":3,"CustomerName":"Alder Cycles","CustomerCity":"Northport"},{"CustomerID":5,"CustomerName":"Beech Sports","CustomerCity":"Southport"}]}}'
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('Imported customer list') -and $value.Contains('Alder Cycles') -and $value.Contains('Beech Sports')) { $value }
    } 'imported heading and two child rows on the displayed page'
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{1 = $text}
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    if ((Get-FileHash $relocated).Hash -cne (Get-FileHash $customers).Hash) { throw 'Editing the embedded copy changed the source report.' }
    Write-Host 'Installed Visual Studio imported, undid and reopened the subreport after its source moved, then exported its edited heading and two child rows.'
}

function Test-SubreportFormat([string]$template, [string]$placementName, [string]$initialName) {
    $file = Join-Path $temp 'Formatted subreport.rpt'
    Copy-Item -LiteralPath $template -Destination $file
    function Open-SubreportOptions {
        # A newly added formula can move the native placement to a later record.
        $placement = (Read-Report $file).Sections.Objects | Where-Object Name -ceq $placementName
        (Editor-Control ('RptStudioCanvas' + $placement.Id)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        (FormatControl 'RptStudioFormatTabSubreport').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    Open-Report $file -Designer
    Open-SubreportOptions
    $name = (FormatControl 'RptStudioFormatValue_ReportName').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    if ($name.Current.Value -cne $initialName) { throw 'The Subreport tab did not show the embedded name.' }
    $name.SetValue('Customer detail')
    (FormatControl 'RptStudioFormatTabFont').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    (FormatControl 'RptStudioFormatValue_FontSize').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('14')
    (FormatControl 'RptStudioFormatTabSubreport').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    foreach ($key in 'OnDemand','SuppressBlankSubreport') {
        $switch = (FormatControl ('RptStudioFormatValue_' + $key)).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
        if ($switch.Current.ToggleState -ne [Windows.Automation.ToggleState]::Off) { throw "Unexpected initial $key setting." }
        $switch.Toggle()
    }
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') -and !$ide.ActiveDocument.Saved } 'accepted subreport changes' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Subreports[0].Name -ceq 'Customer detail' } 'saved subreport name' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $savedPlacement = (Read-Report $file).Sections.Objects | Where-Object Name -ceq $placementName
    if ($savedPlacement.Font.Size -ne 14) { throw 'The subreport caption font size did not reopen.' }
    Open-SubreportOptions
    foreach ($key in 'OnDemand','SuppressBlankSubreport') {
        $switch = (FormatControl ('RptStudioFormatValue_' + $key)).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
        if ($switch.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { throw "The saved $key setting did not reopen." }
    }
    $source = '"Dispatch " & ToText(3, 0)'
    InvokeFormat 'RptStudioFormatCondition_OnDemandCaption'
    (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($source)
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'accepted the on-demand caption' | Out-Null
    InvokeFormat 'RptStudioFormatCondition_PreviewTabCaption'
    (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('"Customer orders"')
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'accepted the tab caption' | Out-Null
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') -and !$ide.ActiveDocument.Saved } 'changed subreport caption' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved caption formula' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Open-SubreportOptions
    InvokeFormat 'RptStudioFormatCondition_OnDemandCaption'
    $actual = (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($actual -cne $source) { throw 'The saved caption formula did not reopen.' }
    InvokeFormat 'RptStudioPropertyFormulaCancel'
    InvokeFormat 'RptStudioFormatCancel'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') } 'closed subreport options' | Out-Null
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' } 'subreport preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $inputRows = @{rows=@(@{});subreports=@{$placementName=@(@{CustomerID=5;CustomerName='Beech Sports'})}}
    Set-EditorValue 'RptStudioPrintInput' ($inputRows | ConvertTo-Json -Depth 5 -Compress)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        # The caption can match the preceding preview while the new rows are still rendering.
        if ((Editor-Control 'RptStudioPrintSave').Current.IsEnabled -and
            $value.Contains('Dispatch 3') -and !$value.Contains('Beech Sports')) { $value }
    } 'on-demand caption in the main report'
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{1=$text}
    $link = Editor-Control 'RptStudioPrintLink0'
    if ($link.Current.Name -cne 'Open subreport Customer orders') { throw 'The subreport link has the wrong tab caption.' }
    $link.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $childText = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ((Editor-Control 'RptStudioPrintSave').Current.IsEnabled -and $value.Contains('Beech Sports')) { $value }
    } 'linked child rows in the selected subreport tab'
    $childPdf = Join-Path $temp ([IO.Path]::GetFileNameWithoutExtension($file) + '-subreport.pdf')
    Assert-ExportedPages $childPdf @{1=$childText}
    Invoke-EditorButton 'RptStudioPrintCloseTab'
    Wait-For { (Editor-Control 'RptStudioPrintSave').Current.IsEnabled -and
        (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -ceq $text } 'main report restored' | Out-Null
    Invoke-EditorButton 'RptStudioPrintSavedRows'
    function Assert-PreviousPreview([string]$expected, [string]$button) {
        Wait-For {
            (Editor-Control $button).Current.IsEnabled -and
                (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -ceq $expected -and
                (Editor-Control 'RptStudioPrintMessage').Current.Name.Contains('no saved rows')
        } 'previous page and saved-row failure' | Out-Null
        if ((Editor-Control 'RptStudioPrintSave').Current.IsEnabled -or
            (Editor-Control 'RptStudioPrintPosition').Current.Name -notlike 'Previous preview*') {
            throw 'The previous preview must be marked and unavailable for export.'
        }
    }
    Assert-PreviousPreview $text 'RptStudioPrintLink0'
    Invoke-EditorButton 'RptStudioPrintLink0'
    Assert-PreviousPreview $childText 'RptStudioPrintCloseTab'
    Invoke-EditorButton 'RptStudioPrintCloseTab'
    Assert-PreviousPreview $text 'RptStudioPrintLink0'
    Invoke-EditorButton 'RptStudioPrintApply'
    # Edit the next draft as soon as Apply has started. Do not apply the new rows.
    Wait-For {
        !(Editor-Control 'RptStudioPrintApply').Current.IsEnabled -or (Editor-Control 'RptStudioPrintSave').Current.IsEnabled
    } 'retry started' | Out-Null
    $draft = ($inputRows | ConvertTo-Json -Depth 5 -Compress).Replace('Beech Sports', 'Next draft')
    Set-EditorValue 'RptStudioPrintInput' $draft
    Wait-For { (Editor-Control 'RptStudioPrintSave').Current.IsEnabled -and
        (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' -and
        !(Editor-Control 'RptStudioPrintMessage').Current.Name.Contains('no saved rows') } 'successful retry' | Out-Null
    if ((Get-EditorValue 'RptStudioPrintInput') -cne $draft) { throw 'Refreshing overwrote the new draft.' }
    Invoke-EditorButton 'RptStudioPrintLink0'
    Wait-For {
        (Editor-Control 'RptStudioPrintSave').Current.IsEnabled -and (Get-EditorValue 'RptStudioPrintText') -ceq $childText
    } 'child rows from the applied preview' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Visual Studio reopened both subreport formulas, exported the main caption and linked child PDF, and returned to the main report.'
}
