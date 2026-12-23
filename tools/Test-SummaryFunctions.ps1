function Test-SummaryFunctions([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Additional group summaries.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    $group = (Read-Report $file).Groups[0]
    (Editor-Control ('RptStudioGroup' + $group.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $choices = [ordered]@{
        'Minimum' = 'customer.credit_limit'
        'Maximum' = 'customer.credit_limit'
        'Distinct count' = 'customer.name'
        'Sample standard deviation' = 'customer.credit_limit'
        'Sample variance' = 'customer.credit_limit'
        'Population standard deviation' = 'customer.credit_limit'
        'Population variance' = 'customer.credit_limit'
        'Weighted average' = 'customer.credit_limit'
        'Sum' = 'customer.credit_limit'
    }
    $index = 0
    foreach ($choice in $choices.GetEnumerator()) {
        $index++
        Select-GroupChoice 'RptStudioSummaryFunction' $choice.Key
        Select-GroupChoice 'RptStudioSummaryField' $choice.Value
        if ($choice.Key -eq 'Weighted average') { Select-GroupChoice 'RptStudioSummaryWeight' 'customer.credit_limit' }
        if ($choice.Key -eq 'Sum') { Select-GroupChoice 'RptStudioSummaryShow' 'Percentage of the report total' }
        Invoke-EditorButton 'RptStudioAddSummary'
        Wait-For { !$ide.ActiveDocument.Saved } ("added " + $choice.Key) | Out-Null
        if ($index -eq $choices.Count) {
            $ide.ExecuteCommand('Edit.Undo')
            Wait-For { $ide.ActiveDocument.Saved } 'undo percentage' | Out-Null
            $ide.ExecuteCommand('Edit.Redo')
            Wait-For { !$ide.ActiveDocument.Saved } 'redo percentage' | Out-Null
        }
        $ide.ExecuteCommand('File.SaveSelectedItems')
        Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Sections.Objects.Name -contains "GroupSummary$index" } ("saved " + $choice.Key) | Out-Null
    }
    Close-Report $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' } 'initial statistics preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    $page = Wait-For {
        $text = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($text.Contains('North') -and $text.Contains('South')) { $text }
    } 'five customer rows and two sets of statistics'
    if ($page -cnotmatch '(?s)North.*?30\.00\s+-10\.00\s+30\.00\s+2(?:\.00)?\s+20\.00\s+400\.00\s+16\.33\s+266\.67\s+36\.67\s+65\.22%\s+South' -or
        $page -cnotmatch '(?s)South.*?16\.00\s+8\.00\s+8\.00\s+1(?:\.00)?\s+0\.00\s+0\.00\s+0\.00\s+0\.00\s+8\.00\s+34\.78%\s*$') {
        throw 'The group summaries differed from the test data.'
    }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{1 = $page}
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio saved and reopened nine group summaries and exported their results for both groups.'
}
