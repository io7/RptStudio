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

function Test-NewSqliteReport([string]$fixture) {
    function Choose-ReportFile([string]$title, [string]$path) {
        $handle = Wait-For {
            $dialog = [RptStudioTestAutomation]::FindFileDialog($process, $title)
            if ($dialog -ne [IntPtr]::Zero) { $dialog }
        } $title
        Wait-For { [RptStudioTestAutomation]::SetFileName($handle, $path) } "Name in $title" | Out-Null
        if (![RptStudioTestAutomation]::AcceptFileDialog($handle)) { throw "Could not choose a file in $title." }
    }

    Open-Report $anchor -Designer
    $file = Join-Path $temp 'New credit.rpt'
    $database = Join-Path $temp 'Sample credit.sqlite'
    Copy-Item -LiteralPath $fixture -Destination $database
    $command = $ide.Commands.Item('{64C181C2-0A31-4845-9EB6-410694D9C55B}', 0x0101)
    $ide.ExecuteCommand($command.Name)
    Choose-ReportFile 'Choose a SQLite database' $database
    $null = FormatControl 'RptStudioSqliteFieldsTable'
    InvokeFormat 'RptStudioSqliteFieldsNone'
    Wait-For { !(FormatControl 'RptStudioSqliteFieldsOK').Current.IsEnabled } 'no fields selected' | Out-Null
    foreach ($index in 3,5,9) {
        (FormatControl "RptStudioSqliteFieldsField$index").GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    }
    Wait-For { (FormatControl 'RptStudioSqliteFieldsStatus').Current.Name -like '3 of 11 selected*' } 'selected SQLite fields' | Out-Null
    InvokeFormat 'RptStudioSqliteFieldsOK'
    Choose-ReportFile 'Create report from SQLite' $file
    Wait-For { (Test-Path $file) -and $ide.ActiveDocument.FullName -eq $file } 'new SQLite report in the designer' | Out-Null
    $model = Read-Report $file
    if ((($model.DatabaseFields | Sort-Object) -join ',') -cne 'customer.credit_limit,customer.name,customer.tier') {
        throw 'New SQLite report did not retain exactly the selected fields.'
    }
    if ($model.Sections.Count -ne 5 -or @($model.Sections | Where-Object { $_.Objects.Count -gt 0 }).Count) {
        throw 'New SQLite report has unexpected sections or objects.'
    }
    Close-Report $file
    Write-Host 'Installed Visual Studio created an empty report with the three selected SQLite fields.'
}

function Test-BlankSubreport([string]$blank) {
    function Add-ShippingSubreport {
        (Editor-Control 'RptStudioToolSubreport').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Select-GroupChoice 'RptStudioSubreportSource' 'New blank subreport'
        Set-EditorValue 'RptStudioSubreportName' 'Shipping notes'
        Invoke-EditorButton 'RptStudioBand0'
        Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like 'Subreport1 *' } 'new subreport placement' | Out-Null
    }
    function Add-ShippingHeading {
        Invoke-EditorButton 'RptStudioOpenSubreport'
        Wait-For { !(Editor-Control 'RptStudioToolSubreport').Current.IsEnabled } 'empty child design' | Out-Null
        (Editor-Control 'RptStudioToolText').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Invoke-EditorButton 'RptStudioBand0'
        Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like 'Text1 *' } 'first child heading' | Out-Null
    }
    function Assert-ChildClock([string]$path, [datetime]$start, [datetime]$end) {
        $json = [Text.Encoding]::UTF8.GetBytes('{"Scope":"/1","Created":false}')
        $raw = Invoke-FramedFileReader 'new-subreport-clock' $json ([IO.File]::ReadAllBytes($path))
        $clock = [datetime]::MinValue.AddDays($raw.Day - 1721425).AddSeconds($raw.Seconds)
        if ($clock -lt $start.AddSeconds(-1) -or $clock -gt $end) { throw "Child clock $clock falls outside $start to $end for $path." }
    }
    $firstEdit = Join-Path $temp 'First edited child.rpt'
    Copy-Item -LiteralPath $blank -Destination $firstEdit
    Open-Report $firstEdit -Designer
    Add-ShippingSubreport
    Add-ShippingHeading
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.Commands.Item('Edit.Redo').IsAvailable } 'redo the first child edit' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like 'Text1 *' } 'restored unsaved child heading' | Out-Null
    $beforeFirstSave = Get-Date
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $firstEdit).Subreports[0].Layout.Sections[0].Objects[0].Name -ceq 'Text1' } 'first save of the edited child' | Out-Null
    Assert-ChildClock $firstEdit $beforeFirstSave (Get-Date)
    Close-Report $firstEdit

    $file = Join-Path $temp 'Packing sheet.rpt'
    Copy-Item -LiteralPath $blank -Destination $file
    Open-Report $file -Designer
    $beforeCreate = Get-Date
    Add-ShippingSubreport
    $afterCreate = Get-Date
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
    Assert-ChildClock $file $beforeCreate $afterCreate
    Close-Report $file
    Open-Report $file -Designer
    $layout = Read-Report $file
    $child = $layout.Subreports[0]
    if ($child.Name -cne 'Shipping notes' -or ($child.Layout.Sections.Name -join ',') -cne 'Report header,Details,Report footer' -or
        @($child.Layout.Sections | Where-Object { !$_.CanInsert -or $_.Objects.Count -gt 0 }).Count) { throw 'The new child has unexpected sections or objects.' }
    (Editor-Control ('RptStudioObject' + $layout.Sections[0].Objects[0].Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Add-ShippingHeading
    Set-EditorValue 'RptStudioLabelText' 'Keep upright'
    $beforeEditSave = Get-Date
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Subreports[0].Layout.Sections[0].Objects[0].Text -ceq 'Keep upright' } 'saved child heading' | Out-Null
    Assert-ChildClock $file $beforeEditSave (Get-Date)
    Close-Report $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq 'Page 1 of 1' } 'one printed parent page' | Out-Null
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{1 = 'Keep upright'}
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio created, undid and reopened a named blank subreport, added its first heading and exported it without supplying data.'
}
