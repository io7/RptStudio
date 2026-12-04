function Test-PlaceDatabasePicture([string]$template, [string]$rows) {
    $file = Join-Path $temp 'Catalog with supplier logos.rpt'
    Copy-Item $template $file
    $band = [Array]::IndexOf([string[]](Read-Report $file).Sections.Name, 'Details')
    Open-Report $file -Designer
    Select-FieldSource ('Database picture ' + [char]0x00b7 + ' supplier.logo')
    Invoke-EditorButton ("RptStudioBand" + $band)
    function Selected-Picture { (Editor-Control 'RptStudioSelection').Current.Name -like 'DatabasePicture1 *' }
    Wait-For { !$ide.ActiveDocument.Saved -and (Selected-Picture) } 'new database picture' | Out-Null
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved } 'undo database picture' | Out-Null
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved -and (Selected-Picture) } 'redo database picture' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'save the field placement' | Out-Null
    Set-EditorValue 'RptStudioPositionLeft' '9250'
    Set-EditorValue 'RptStudioPositionTop' '0'
    Set-EditorValue 'RptStudioPositionWidth' '495'
    Set-EditorValue 'RptStudioPositionHeight' '300'
    Invoke-EditorButton 'RptStudioApplyBounds'
    Wait-For { !$ide.ActiveDocument.Saved } 'position the picture' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'save the image bounds' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $added = (Read-Report $file).Sections[$band].Objects | Where-Object Name -ceq 'DatabasePicture1'
    if ($added.Binding -cne 'supplier.logo' -or $added.Kind -cne 'BLOB field' -or $added.Bounds.Left -ne 9250 -or
        $added.Bounds.Width -ne 495 -or $added.Bounds.Height -ne 300) { throw 'The supplier picture did not reopen at its chosen position.' }
    Test-CatalogPictureExport $file $rows 'red,green' 'green,red'
    Close-Report $file
    Write-Host 'Installed Visual Studio placed, undid, reopened and exported the supplier logo beside each product photo.'

    $rebound = Join-Path $temp 'Catalog with rebound picture.rpt'
    Copy-Item $template $rebound
    $original = (Read-Report $template).Sections[$band].Objects | Where-Object Name -ceq 'image1'
    Open-Report $rebound -Designer
    (Editor-Control ('RptStudioObject' + $original.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Select-GroupChoice 'RptStudioBinding' 'supplier.logo'
    function Has-PictureSource([string]$source) {
        $chosen = (Editor-Control 'RptStudioBinding').GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
        $chosen.Count -eq 1 -and $chosen[0].Current.Name -ceq $source
    }
    Wait-For { !$ide.ActiveDocument.Saved -and (Has-PictureSource 'supplier.logo') } 'rebind the existing picture' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'save the picture field' | Out-Null
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { !$ide.ActiveDocument.Saved -and (Has-PictureSource 'product.image') } 'undo the saved field change' | Out-Null
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { $ide.ActiveDocument.Saved -and (Has-PictureSource 'supplier.logo') } 'redo the saved field change' | Out-Null
    Close-Report $rebound
    Open-Report $rebound -Designer
    $pictures = @((Read-Report $rebound).Sections[$band].Objects | Where-Object Kind -ceq 'BLOB field')
    if ($pictures.Count -ne 1 -or $pictures[0].Name -cne 'image1' -or $pictures[0].Binding -cne 'supplier.logo' -or
        (ConvertTo-Json $pictures[0].Bounds -Compress) -cne (ConvertTo-Json $original.Bounds -Compress)) {
        throw 'The original picture did not reopen with the supplier field at its original bounds.'
    }
    (Editor-Control ('RptStudioObject' + $pictures[0].Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-For { Has-PictureSource 'supplier.logo' } 'reopen the supplier field in Properties' | Out-Null
    Test-CatalogPictureExport $rebound $rows 'green,red' ''
    # Keep the first export separately so the second save must produce a new PDF.
    [IO.File]::Move([IO.Path]::ChangeExtension($rebound,'.pdf'), (Join-Path $temp 'Catalog before conditional formatting.pdf'))
    (Editor-Control ('RptStudioCanvas' + $pictures[0].Id)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    InvokeFormat 'RptStudioFormatCondition_Suppress'
    (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('{product.name} = "Fir Desk"')
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { -not (FindFormatControl 'RptStudioPropertyFormula') } 'picture visibility formula' | Out-Null
    (FormatControl 'RptStudioFormatTabPicture').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $scale = (FormatControl 'RptStudioFormatValue_ScaleWidth').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $width = (FormatControl 'RptStudioFormatValue_Width').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $scale.SetValue('1100.1')
    if ($width.Current.Value -cne '660') { throw 'Picture scale did not update the displayed width.' }
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { !$ide.ActiveDocument.Saved } 'picture scale and visibility edit' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved graphic format' | Out-Null
    Close-Report $rebound
    Open-Report $rebound -Designer
    $picture = (Read-Report $rebound).Sections[$band].Objects | Where-Object Name -ceq 'image1'
    if ($picture.Bounds.Width -ne 660 -or $picture.Binding -cne 'supplier.logo') { throw 'Saved graphic size or source differs.' }
    Test-CatalogPictureExport $rebound $rows 'red' ''
    Write-Host 'The native Format Graphic dialog scaled a database picture and suppressed only the first row in the exported PDF.'
    Close-Report $rebound
    Write-Host 'Installed Visual Studio rebound the original picture, undid and redid it, reopened it and exported both supplier logos.'
}

function Test-CatalogPictureExport([string]$file, [string]$rows, [string]$leftColors, [string]$rightColors) {
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' } 'catalog preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $rows -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('Fir Desk') -and $value.Contains('Linen Chair')) { $value }
    } 'the two products with supplier logos'
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file,'.pdf')) @{1 = $text} {
        param($page)
        Add-Type -AssemblyName System.Drawing
        $stream = [IO.MemoryStream]::new([Convert]::FromBase64String($page.Image))
        try {
            $bitmap = [Drawing.Bitmap]::new($stream)
            try {
                foreach ($column in @(@(.089,$leftColors),@(.855,$rightColors))) {
                    $x = [int]($bitmap.Width * $column[0])
                    $colors = @()
                    $previous = -1
                    for ($y = 0; $y -lt $bitmap.Height; $y++) {
                        $pixel = $bitmap.GetPixel($x,$y).ToArgb() -band 0xffffff
                        if ($pixel -ne $previous) {
                            if ($pixel -eq 0xd51f45) { $colors += 'red' }
                            if ($pixel -eq 0x079a73) { $colors += 'green' }
                        }
                        $previous = $pixel
                    }
                    if (($colors -join ',') -cne $column[1]) { throw "Expected $($column[1]) at x=$x in $file, found $($colors -join ',')." }
                }
            } finally { $bitmap.Dispose() }
        } finally { $stream.Dispose() }
    }
    Invoke-EditorButton 'RptStudioPrintClose'
}
