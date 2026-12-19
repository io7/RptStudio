function Test-CarrierGroup([string]$template, [string]$dataFile, [string]$field, [string]$interval) {
    if ($interval) {
        $name = 'Months by carrier'
        if ([Globalization.CultureInfo]::CurrentCulture.DateTimeFormat.ShortDatePattern -ceq 'M/d/yyyy') {
            $firstCarrier = '(?s)Apex Freight.*?\b1/2026\s+.*?20\.00\s+1/2025\s+.*?31\.00\s+Avg.*?Claims:\s*51\.00'
            $secondCarrier = '(?s)Beacon Line\s+1/2025\s+.*?18\.00\s+Avg.*?Claims:\s*18\.00'
        } else {
            $firstCarrier = '(?s)Apex Freight.*?2026-01\s+.*?20\.00\s+2025-01\s+.*?31\.00\s+Avg.*?Claims:\s*51\.00'
            $secondCarrier = '(?s)Beacon Line\s+2025-01\s+.*?18\.00\s+Avg.*?Claims:\s*18\.00'
        }
    } else {
        $name = 'Targets by carrier'
        $decimal = [regex]::Escape([Globalization.CultureInfo]::CurrentCulture.NumberFormat.NumberDecimalSeparator)
        $firstCarrier = '(?s)Apex Freight.*?\b94{0}0+\s.*?31\.00\s+85{0}0+\s.*?20\.00\s+Avg.*?Claims:\s*51\.00' -f $decimal
        $secondCarrier = '(?s)Beacon Line\s+85{0}0+\s.*?18\.00\s+Avg.*?Claims:\s*18\.00' -f $decimal
    }
    $file = Join-Path $temp ($name + '.rpt')
    Copy-Item $template $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioToolGroup'
    Select-GroupChoice 'RptStudioNewGroupField' $field
    if ($interval) { Select-GroupChoice 'RptStudioNewGroupInterval' $interval }
    Select-GroupChoice 'RptStudioNewGroupOrder' 'Descending'
    Select-GroupChoice 'RptStudioNewGroupSum' 'carrier_scorecard.claims_count'
    Invoke-EditorButton 'RptStudioInsertGroup'
    Wait-For { !$ide.ActiveDocument.Saved } "new $name" | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved } "undo $name" | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved } "redo $name" | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Groups.Field -contains $field } "saved $name" | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $current = (Read-Report $file).Groups | Where-Object Field -ceq $field
    if ($current.Order -cne 'Descending') { throw "$name lost its sort direction." }
    if ($interval) {
        if ($current.Interval -cne $interval) { throw "$name lost its calendar interval." }
        (Editor-Control ('RptStudioGroup' + $current.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        function Assert-Interval([string]$expected) {
            Wait-For {
                $choice = (Editor-Control 'RptStudioGroupInterval').GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
                $choice.Count -eq 1 -and $choice[0].Current.Name -ceq $expected
            } "selected calendar interval $expected" | Out-Null
        }
        Assert-Interval $interval
    }
    function Assert-CarrierPages([string]$firstPattern, [string]$secondPattern, [string]$destination) {
        Invoke-EditorButton 'RptStudioPrintPreview'
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' } 'initial carrier preview' | Out-Null
        (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
        Invoke-EditorButton 'RptStudioPrintApply'
        $first = Wait-For {
            $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
            if ($value.Contains('Apex Freight')) { $value }
        } 'first carrier in preview'
        $pages = @{1 = $first}
        $count = [int]((Editor-Control 'RptStudioPrintPosition').Current.Name -replace '^Page 1 of ','')
        for ($n = 2; $n -le $count; $n++) {
            Invoke-EditorButton 'RptStudioPrintNext'
            Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -eq "Page $n of $count" } "carrier page $n" | Out-Null
            $pages[$n] = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        }
        $all = (1..$count | ForEach-Object { $pages[$_] }) -join "`n"
        if ($all -cnotmatch $firstPattern -or $all -cnotmatch $secondPattern) {
            throw "$name has incorrect groups or subtotals."
        }
        $defaultPdf = [IO.Path]::ChangeExtension($file, '.pdf')
        Assert-ExportedPages $defaultPdf $pages
        Move-Item -LiteralPath $defaultPdf -Destination $destination
        Invoke-EditorButton 'RptStudioPrintClose'
    }
    Assert-CarrierPages $firstCarrier $secondCarrier (Join-Path $temp ($name + ' original.pdf'))
    if ($interval) {
        Select-GroupChoice 'RptStudioGroupInterval' 'Daily'
        Wait-For { !$ide.ActiveDocument.Saved } 'pending daily interval' | Out-Null
        (Editor-Control 'RptStudioToolSelect').SetFocus()
        Wait-For { $ide.Commands.Item('Edit.Undo').IsAvailable } 'calendar interval undo' | Out-Null
        $ide.ExecuteCommand('Edit.Undo')
        Assert-Interval 'Monthly'
        (Editor-Control 'RptStudioToolSelect').SetFocus()
        Wait-For { $ide.Commands.Item('Edit.Redo').IsAvailable } 'calendar interval redo' | Out-Null
        $ide.ExecuteCommand('Edit.Redo')
        Assert-Interval 'Daily'
        $ide.ExecuteCommand('File.SaveSelectedItems')
        Wait-For { $ide.ActiveDocument.Saved -and ((Read-Report $file).Groups | Where-Object Field -ceq $field).Interval -ceq 'Daily' } 'saved daily interval' | Out-Null
        Close-Report $file
        Open-Report $file -Designer
        $current = (Read-Report $file).Groups | Where-Object Field -ceq $field
        if ($current.Order -cne 'Descending') { throw 'The interval edit changed the group order.' }
        (Editor-Control ('RptStudioGroup' + $current.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Assert-Interval 'Daily'
        Assert-CarrierPages '(?s)Apex Freight.*?\s20\.00\s.*?\s19\.00\s.*?\s12\.00\s.*?Claims:\s*51\.00' '(?s)Beacon Line.*?\s18\.00\s.*?Claims:\s*18\.00' (Join-Path $temp 'Daily carrier subtotals.pdf')
        Write-Host 'Installed Visual Studio changed the monthly group to daily, verified undo and redo, reopened the native report and exported its four daily subtotals.'
    }
    Close-Report $file
    Write-Host "Installed Visual Studio created and reopened $name and exported its three subtotals."
}
