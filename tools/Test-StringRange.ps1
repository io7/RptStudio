function Test-StringRange([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Customer name ranges.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' } 'initial string-range preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    function Range-Page { (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
    function Bound-Value([string]$id) { (Editor-Control $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
    $initial = Wait-For {
        $value = Range-Page
        if ($value.Contains('ALDER CYCLES') -and $value.Contains('Aster & Wheel') -and $value.Contains('Beech Sports') -and $value -notmatch 'Aardvark|Cedar Trail') { $value }
    } 'three customers in the stored name range'
    (Editor-Control 'RptStudioPrintRanges').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    if ((Bound-Value 'RptStudioRange0Lower') -cne 'Alder Cycles' -or (Bound-Value 'RptStudioRange0Upper') -cne 'Beech Sports') {
        throw 'The preview did not show the native name range.'
    }
    Set-EditorValue 'RptStudioRange0Upper' 'Aster & Wheel'
    (Editor-Control 'RptStudioRange0LowerUnbounded').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Invoke-EditorButton 'RptStudioPrintRangesApply'
    $shown = Wait-For {
        $value = Range-Page
        if ($value.Contains('Aardvark') -and $value.Contains('Aster & Wheel') -and !$value.Contains('Beech Sports')) { $value }
    } 'open lower name limit'
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{1 = $shown}
    Invoke-EditorButton 'RptStudioPrintRangesReset'
    Wait-For { (Bound-Value 'RptStudioRange0Lower') -ceq 'Alder Cycles' -and (Range-Page) -ceq $initial } 'restored name range' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    if ((Get-FileHash $template).Hash -ne (Get-FileHash $file).Hash) { throw 'The preview changed the source range.' }
    Write-Host 'Installed Visual Studio opened the stored name range, applied an unbounded lower end, exported the displayed names and reset the interval.'
}
