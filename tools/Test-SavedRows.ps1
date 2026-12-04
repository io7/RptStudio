function Test-SavedRows([string]$fixture, [switch]$WithSubreport) {
    $name = if ($WithSubreport) { 'Saved orders and lines.rpt' } else { 'Saved customer orders.rpt' }
    $file = Join-Path $temp $name
    Copy-Item $fixture $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' } 'initial saved-orders preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Invoke-EditorButton 'RptStudioPrintSavedRows'
    $message = if ($WithSubreport) { 'Loaded 30 main rows and 3 rows from 1 subreport.' } else { 'Loaded 30 saved rows.' }
    Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name -like "$message*" } 'complete offline report data' | Out-Null
    $data = (Editor-Control 'RptStudioPrintInput').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value | ConvertFrom-Json
    if ($data.rows.Count -ne 30 -or $data.rows[0].'orders.id' -ne 1 -or $data.rows[-1].'orders.id' -ne 30) {
        throw 'The offline reader returned the wrong saved order IDs.'
    }
    $total = if ($WithSubreport) { 4 } else { 3 }
    if ($WithSubreport) {
        $lines = @($data.subreports.'/7' | ForEach-Object { $_.'underlay_probe1.row_label' })
        if (($lines -join ',') -cne 'R1,R2,R3') { throw 'The embedded report returned the wrong saved lines.' }
    }
    $pages = @{}
    foreach ($number in 1..$total) {
        if ($number -gt 1) { Invoke-EditorButton 'RptStudioPrintNext' }
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq "Page $number of $total" } "saved page $number" | Out-Null
        $text = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($number -eq 4 -and $text -cnotmatch '(?s)R1.*R2.*R3') { throw 'Missing saved lines on the last page.' }
        if ($number -le 3 -and (!$text.Contains(('2024-{0:D2}' -f ($number * 2 - 1))) -or !$text.Contains(('2024-{0:D2}' -f ($number * 2))))) {
            throw "Missing month on saved-data page $number."
        }
        $pages[$number] = $text
    }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) $pages
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    if ((Get-FileHash $file).Hash -ne (Get-FileHash $fixture).Hash) { throw 'The offline preview changed the original report.' }
    if ($WithSubreport) { Write-Host 'Installed Visual Studio reopened 30 saved orders and 3 embedded lines offline, and exported all four displayed pages.' }
    else { Write-Host 'Installed Visual Studio opened 30 saved rows offline, inspected three pages and exported all three.' }
}
