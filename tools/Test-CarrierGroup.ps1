function Test-CarrierGroup([string]$template, [string]$dataFile, [string]$field, [string]$interval) {
    if ($interval) {
        $name = 'Months by carrier'
        $firstCarrier = '(?s)Apex Freight.*?2026-01\s+.*?20\.00\s+2025-01\s+.*?31\.00\s+Avg.*?Claims:\s*51\.00'
        $secondCarrier = '(?s)Beacon Line\s+2025-01\s+.*?18\.00\s+Avg.*?Claims:\s*18\.00'
    } else {
        $name = 'Targets by carrier'
        $firstCarrier = '(?s)Apex Freight.*?\b94\.0+\s.*?31\.00\s+85\.0+\s.*?20\.00\s+Avg.*?Claims:\s*51\.00'
        $secondCarrier = '(?s)Beacon Line\s+85\.0+\s.*?18\.00\s+Avg.*?Claims:\s*18\.00'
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
        Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -match "Interval.*$interval" } 'stored calendar interval' | Out-Null
    }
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
    if ($all -cnotmatch $firstCarrier -or $all -cnotmatch $secondCarrier) {
        throw "$name has incorrect groups or subtotals."
    }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) $pages
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host "Installed Visual Studio created and reopened $name and exported its three subtotals."
}
