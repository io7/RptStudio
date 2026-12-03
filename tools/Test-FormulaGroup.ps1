function Test-FormulaGroup([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'TransitTime.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    function Select-GroupHeading {
        $heading = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'GroupDayVal'
        (Editor-Control ('RptStudioObject' + $heading.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        return $heading
    }
    $heading = Select-GroupHeading
    $size = if ($heading.Font.Size -eq 12) { 13 } else { 12 }
    Set-EditorValue 'RptStudioFontPoints' ([string]$size)
    Invoke-EditorButton 'RptStudioApplyFont'
    Wait-For { !$ide.ActiveDocument.Saved } 'edited transit-day font' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved transit-day font' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $saved = Select-GroupHeading
    if ($saved.Font.Size -ne $size) { throw 'The native group label lost its font size.' }
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of \d+$' } 'initial freight preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('15.00')) { return $value }
    } 'two-day freight subtotal'
    $groups = $text -csplit 'Transit days:'
    if ((Editor-Control 'RptStudioPrintPosition').Current.Name -ne 'Page 1 of 1' -or $groups.Count -ne 3 -or
        $groups[1] -cnotmatch '(?s)^\s*2(?:\.0+)?\b.*Shipments: 2 Weight \(kg\): 11\.00 Cost: 15\.00' -or
        $groups[2] -cnotmatch '(?s)^\s*5(?:\.0+)?\b.*Shipments: 1 Weight \(kg\): 11\.00 Cost: 13\.00') {
        throw "Wrong transit days or group subtotals: $text"
    }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{ 1 = $text }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio saved the transit-day heading and exported two correctly subtotaled shipment groups.'
}
