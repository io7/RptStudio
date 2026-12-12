function Test-ExtendedLines([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Extended line.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    function Read-LineInput([string]$id) {
        (Editor-Control $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    }
    Select-GroupChoice 'RptStudioCompatibilityMode' 'Extended'
    try {
        (Editor-Control 'RptStudioToolDiagonal').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Invoke-EditorButton 'RptStudioBand2'
        Wait-For { !$ide.ActiveDocument.Saved -and (Read-LineInput 'RptStudioPositionWidth') -eq '720' } 'new diagonal' | Out-Null
        Set-EditorValue 'RptStudioPositionHeight' '-200'
        Invoke-EditorButton 'RptStudioApplyBounds'
        Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like '*top left to bottom right*' } 'upward refusal' | Out-Null
        Set-EditorValue 'RptStudioPositionLeft' '1500'
        Set-EditorValue 'RptStudioPositionTop' '40'
        Set-EditorValue 'RptStudioPositionWidth' '800'
        Set-EditorValue 'RptStudioPositionHeight' '200'
        Invoke-EditorButton 'RptStudioApplyBounds'
        Wait-For { (Editor-Control 'RptStudioToolSelect').Current.IsEnabled -and (Editor-Control 'RptStudioSelection').Current.Name -like 'Line*' } 'resized line' | Out-Null
        (Editor-Control 'RptStudioToolSelect').SetFocus()
        $ide.ExecuteCommand('Edit.Undo')
        Wait-For { (Read-LineInput 'RptStudioPositionWidth') -eq '720' } 'undo diagonal resize' | Out-Null
        $ide.ExecuteCommand('Edit.Redo')
        Wait-For { (Read-LineInput 'RptStudioPositionWidth') -eq '800' } 'redo diagonal resize' | Out-Null
        Select-GroupChoice 'RptStudioLinePattern' 'Dashed'
        Wait-For { !(Editor-Control 'RptStudioLineWidth').Current.IsEnabled -and (Read-LineInput 'RptStudioLineWidth') -eq '0' } 'hairline dash' | Out-Null
        Select-GroupChoice 'RptStudioLinePattern' 'Single'
        Set-EditorValue 'RptStudioLineWidth' '60'
        Set-EditorValue 'RptStudioLineColor' '#C04000'
        Invoke-EditorButton 'RptStudioApplyDrawingStyle'
    } finally {
        Select-GroupChoice 'RptStudioCompatibilityMode' 'SAP compatible'
    }
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved in SAP compatible mode' | Out-Null
    Close-Report $file
    $lines = @((Read-Report $file).Sections[2].Objects | Where-Object IsDiagonal -eq $true)
    if ($lines.Count -ne 1) { throw 'Expected one diagonal in the group header.' }
    $line = $lines[0]
    if ($line.Bounds.Left -ne 1500 -or $line.Bounds.Top -ne 40 -or $line.Bounds.Width -ne 800 -or $line.Bounds.Height -ne 200 -or
        $line.Endpoint.X -ne 1500 -or $line.Endpoint.Y -ne 240 -or $line.DrawingStyle.WidthTwips -ne 60 -or $line.DrawingStyle.Color -cne '#C04000') {
        throw 'The saved diagonal changed its size, end, width or color.'
    }
    Open-Report $file -Designer
    (Editor-Control 'RptStudioExtendedFeatures').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Editor-Control ('RptStudioObject' + $line.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Set-EditorValue 'RptStudioPositionWidth' '810'
    Invoke-EditorButton 'RptStudioApplyBounds'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like 'Only vertical or horizontal*' } 'default mode refused a diagonal resize' | Out-Null
    if (!$ide.ActiveDocument.Saved) { throw 'Refusing a new diagonal size changed the report.' }
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'diagonal preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = Read-LineInput 'RptStudioPrintText'
        if ($value.Contains('Cedar')) { $value }
    } 'two printed groups with diagonals'
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{ 1 = $text } {
        param($page)
        Add-Type -AssemblyName System.Drawing
        $stream = [IO.MemoryStream]::new([Convert]::FromBase64String($page.Image))
        try {
            $image = [Drawing.Bitmap]::new($stream)
            try {
                $scale = $image.Height / 841.0
                foreach ($top in 84.1,126.1) {
                    foreach ($dx in 8,20,32) {
                        $ink = $image.GetPixel([int][Math]::Round((111 + $dx) * $scale), [int][Math]::Round(($top + $dx / 4) * $scale))
                        if ($ink.R -ne 192 -or $ink.G -ne 64 -or $ink.B -ne 0) { throw 'The printed diagonal missed a measured point.' }
                    }
                }
            } finally { $image.Dispose() }
        } finally { $stream.Dispose() }
    }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Visual Studio drew and resized a diagonal. SAP compatible mode kept it and printed it in both group headers.'
}
