function Test-DrawingStyles([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Drawing styles.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    $box = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'GroupFrame'
    function Select-Frame {
        (Editor-Control ('RptStudioObject' + $box.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    Select-Frame
    Set-EditorValue 'RptStudioLineWidth' '40'
    Set-EditorValue 'RptStudioLineColor' '#112233'
    Set-EditorValue 'RptStudioFillColor' '#445566'
    Invoke-EditorButton 'RptStudioApplyDrawingStyle'
    Wait-For { !$ide.ActiveDocument.Saved } 'dirty after changing the box style' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved box style' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Select-Frame
    foreach ($pair in @(@('RptStudioLineWidth', '40'), @('RptStudioLineColor', '#112233'), @('RptStudioFillColor', '#445566'))) {
        $value = (Editor-Control $pair[0]).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value -cne $pair[1]) { throw "Unexpected reopened value for $($pair[0]): $value" }
    }

    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'drawing style preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('Cedar')) { $value }
    } 'printed group rows with edited drawing'
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{ 1 = $text } {
        param($page)
        Add-Type -AssemblyName System.Drawing
        $stream = [IO.MemoryStream]::new([Convert]::FromBase64String($page.Image))
        try {
            $image = [Drawing.Bitmap]::new($stream)
            try {
                # The two group frames enclose x = 90..114 points on this A4 fixture.
                foreach ($y in @(100, 150)) {
                    $scale = $image.Height / 841.0
                    $ink = $image.GetPixel([int][Math]::Round(102 * $scale), [int][Math]::Round($y * $scale))
                    if ($ink.R -ne 68 -or $ink.G -ne 85 -or $ink.B -ne 102) { throw 'Exported frame fill differs from the edited color.' }
                }
            } finally { $image.Dispose() }
        } finally { $stream.Dispose() }
    }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Verified native border color, width and fill after reopen and in the two printed group frames.'
}
