function Test-SavedRows([string]$fixture) {
    $file = Join-Path $temp 'Saved customer orders.rpt'
    Copy-Item $fixture $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' } 'initial saved-orders preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Invoke-EditorButton 'RptStudioPrintSavedRows'
    Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name -like 'Loaded 30 saved rows.*' } 'complete offline report data' | Out-Null
    $data = (Editor-Control 'RptStudioPrintInput').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value | ConvertFrom-Json
    if ($data.rows.Count -ne 30 -or $data.rows[0].'orders.id' -ne 1 -or $data.rows[-1].'orders.id' -ne 30) {
        throw 'The offline reader returned the wrong saved order IDs.'
    }
    $pages = @{}
    foreach ($number in 1..3) {
        if ($number -gt 1) { Invoke-EditorButton 'RptStudioPrintNext' }
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq "Page $number of 3" } "saved page $number" | Out-Null
        $text = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if (!$text.Contains(('2024-{0:D2}' -f ($number * 2 - 1))) -or !$text.Contains(('2024-{0:D2}' -f ($number * 2)))) {
            throw "Missing month on saved-data page $number."
        }
        $pages[$number] = $text
    }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) $pages
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    if ((Get-FileHash $file).Hash -ne (Get-FileHash $fixture).Hash) { throw 'The offline preview changed the original report.' }
    Write-Host 'Installed Visual Studio opened 30 saved rows offline, inspected three pages and exported all three.'
}
