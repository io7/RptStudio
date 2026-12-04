function Test-BlankReport {
    Open-Report $anchor -Designer
    $file = Join-Path $temp 'Report.rpt'
    if (Test-Path $file) { throw 'The blank report test needs an unused filename.' }
    $caption = 'Quarterly totals'
    $command = $ide.Commands.Item('{64C181C2-0A31-4845-9EB6-410694D9C55B}', 0x0100)
    $ide.ExecuteCommand($command.Name)
    $dialog = Wait-For {
        $handle = [RptStudioTestAutomation]::FindFileDialog($process, 'Create blank report')
        if ($handle -ne [IntPtr]::Zero) { $handle }
    } 'new report file picker'
    if (![RptStudioTestAutomation]::AcceptFileDialog($dialog)) { throw 'Could not create the new report.' }
    Wait-For { (Test-Path $file) -and $ide.ActiveDocument.FullName -eq $file } 'new report in the Visual Studio designer' | Out-Null
    Open-Report $file -Designer
    $bands = (Read-Report $file).Sections
    if (($bands.Name -join ',') -cne 'Report header,Page header,Details,Report footer,Page footer' -or
        @($bands | Where-Object { !$_.CanInsert -or $_.Objects.Count -gt 0 }).Count) { throw 'New report has unexpected sections or objects.' }
    (Editor-Control 'RptStudioToolText').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-EditorButton 'RptStudioBand0'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like 'Text1 *' } 'first new object' | Out-Null
    Set-EditorValue 'RptStudioLabelText' $caption
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Sections[0].Objects[0].Text -ceq $caption } 'saved first report heading' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq 'Page 1 of 1' } 'one printed page' | Out-Null
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{1 = $caption}
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio created a blank native report, saved its first heading, reopened it and exported one page.'
}

function Test-BlankSubreport([string]$blank) {
    $file = Join-Path $temp 'Packing sheet.rpt'
    Copy-Item -LiteralPath $blank -Destination $file
    Open-Report $file -Designer
    (Editor-Control 'RptStudioToolSubreport').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Select-GroupChoice 'RptStudioSubreportSource' 'New blank subreport'
    Set-EditorValue 'RptStudioSubreportName' 'Shipping notes'
    Invoke-EditorButton 'RptStudioBand0'
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like 'Subreport1 *' } 'new subreport placement' | Out-Null
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    Wait-For { $ide.Commands.Item('Edit.Undo').IsAvailable } 'new subreport undo' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved } 'undo of blank subreport' | Out-Null
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    Wait-For { $ide.Commands.Item('Edit.Redo').IsAvailable } 'new subreport redo' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like 'Subreport1 *' } 'restored blank subreport' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved blank subreport' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $layout = Read-Report $file
    $child = $layout.Subreports[0]
    if ($child.Name -cne 'Shipping notes' -or ($child.Layout.Sections.Name -join ',') -cne 'Report header,Details,Report footer' -or
        @($child.Layout.Sections | Where-Object { !$_.CanInsert -or $_.Objects.Count -gt 0 }).Count) { throw 'The new child has unexpected sections or objects.' }
    (Editor-Control ('RptStudioObject' + $layout.Sections[0].Objects[0].Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-EditorButton 'RptStudioOpenSubreport'
    Wait-For { !(Editor-Control 'RptStudioToolSubreport').Current.IsEnabled } 'empty child design' | Out-Null
    (Editor-Control 'RptStudioToolText').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-EditorButton 'RptStudioBand0'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like 'Text1 *' } 'first child heading' | Out-Null
    Set-EditorValue 'RptStudioLabelText' 'Keep upright'
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Subreports[0].Layout.Sections[0].Objects[0].Text -ceq 'Keep upright' } 'saved child heading' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq 'Page 1 of 1' } 'one printed parent page' | Out-Null
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{1 = 'Keep upright'}
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio created, undid and reopened a named blank subreport, added its first heading and exported it without supplying data.'
}
