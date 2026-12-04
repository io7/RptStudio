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
