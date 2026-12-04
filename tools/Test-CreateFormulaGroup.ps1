function Test-CreateFormulaGroup([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Targets by carrier.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioToolGroup'
    Select-GroupChoice 'RptStudioNewGroupField' '@TargetPct'
    Select-GroupChoice 'RptStudioNewGroupOrder' 'Descending'
    Select-GroupChoice 'RptStudioNewGroupSum' 'carrier_scorecard.claims_count'
    Invoke-EditorButton 'RptStudioInsertGroup'
    Wait-For { !$ide.ActiveDocument.Saved } 'new formula group' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved } 'undo formula group' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved } 'redo formula group' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Groups.Field -contains '@TargetPct' } 'saved formula group' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $current = (Read-Report $file).Groups | Where-Object Field -ceq '@TargetPct'
    if ($current.Order -cne 'Descending') { throw 'The nested formula group lost its sort direction.' }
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
    if ($all -cnotmatch '(?s)Apex Freight.*?\b94\.0+\s.*?31\.00\s+85\.0+\s.*?20\.00\s+Avg.*?Claims:\s*51\.00' -or
        $all -cnotmatch '(?s)Beacon Line\s+85\.0+\s.*?18\.00\s+Avg.*?Claims:\s*18\.00') {
        throw 'The formula targets or their three carrier subtotals were incorrect.'
    }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) $pages
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio created and reopened a numeric formula group and exported its three carrier subtotals.'
}
