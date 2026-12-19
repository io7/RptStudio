function Assert-SuppressionFormulaPage($page) {
    Add-Type -AssemblyName System.Drawing
    $stream = [IO.MemoryStream]::new([Convert]::FromBase64String($page.Image))
    try {
        $bitmap = [Drawing.Bitmap]::new($stream)
        try {
            $scale = $bitmap.Height / 842.0
            $x = [int][Math]::Round(44.0 * $scale)
            $expected = @($false, $false, $true, $true)
            $rows = @(151.0, 166.0, 181.0, 196.0)
            for ($i = 0; $i -lt $rows.Count; $i++) {
                $y = [int][Math]::Round($rows[$i] * $scale)
                $px = $bitmap.GetPixel($x, $y)
                $shaded = ($px.R -le 247 -and $px.G -le 250 -and $px.B -ge 242 -and $px.B -gt $px.R)
                if ($shaded -ne $expected[$i]) {
                    throw "Row $i band shading was $shaded (RGB $($px.R),$($px.G),$($px.B)); expected $($expected[$i])."
                }
            }
        } finally { $bitmap.Dispose() }
    } finally { $stream.Dispose() }
}

function Test-SuppressionFormulas([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Suppression formulas.rpt'
    Copy-Item $template $file
    function Select-ReportObject($obj) {
        (Editor-Control ('RptStudioObject' + $obj.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }

    Open-Report $file -Designer
    $objects = (Read-Report $file).Sections.Objects
    $hazard = $objects | Where-Object Name -ceq 'Text9'
    $band = $objects | Where-Object Name -ceq 'Box1'
    if ($hazard.SuppressSyntax -cne 'Crystal' -or $band.SuppressSyntax -cne 'Basic') {
        throw "Unexpected initial suppression dialects: $($hazard.SuppressSyntax), $($band.SuppressSyntax)."
    }

    # Crystal dialect: reject invalid edit, apply valid edit, then reject another invalid edit.
    Select-ReportObject $hazard
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name.Contains('Suppress when (Crystal): {product.is_hazardous} <> "1"') } 'initial Crystal suppress formula' | Out-Null
    Set-EditorValue 'RptStudioSuppressFormula' '{product.is_hazardous} ='
    Invoke-EditorButton 'RptStudioApplySuppress'
    Wait-For { (Editor-Control 'RptStudioSuppressError').Current.Name -match 'Crystal formula is not valid' } 'Crystal syntax error' | Out-Null
    if (!(Editor-Control 'RptStudioSelection').Current.Name.Contains('{product.is_hazardous} <> "1"')) {
        throw 'Invalid Crystal edit altered the active suppression formula.'
    }
    Set-EditorValue 'RptStudioSuppressFormula' '{product.is_hazardous} = "1"'
    Invoke-EditorButton 'RptStudioApplySuppress'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name.Contains('Suppress when (Crystal): {product.is_hazardous} = "1"') } 'applied Crystal suppress formula' | Out-Null
    Wait-For { !$ide.ActiveDocument.Saved } 'dirty after Crystal suppress edit' | Out-Null
    Invoke-EditorButton 'RptStudioRevertSuppress'
    Wait-For { $ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('{product.is_hazardous} <> "1"') } 'revert suppression to saved formula' | Out-Null
    $hazardNode = 'RptStudioObject' + $hazard.Id
    Invoke-DesignerHistory 'Edit.Undo' $hazardNode
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('{product.is_hazardous} = "1"') } 'undo suppression revert' | Out-Null
    Invoke-DesignerHistory 'Edit.Undo' $hazardNode
    Wait-For { $ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('{product.is_hazardous} <> "1"') } 'undo suppression change' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $hazardNode
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('{product.is_hazardous} = "1"') } 'redo suppression change' | Out-Null
    Set-EditorValue 'RptStudioSuppressFormula' 'PageNumber > 1'
    Invoke-EditorButton 'RptStudioApplySuppress'
    Wait-For { (Editor-Control 'RptStudioSuppressError').Current.Name -match 'special field pagenumber' } 'Crystal special-field rejection' | Out-Null
    if (!(Editor-Control 'RptStudioSelection').Current.Name.Contains('{product.is_hazardous} = "1"')) {
        throw 'Second invalid Crystal edit lost the last valid suppression formula.'
    }

    # Basic dialect: reject invalid edit, apply valid edit, then reject empty/comment edit.
    Select-ReportObject $band
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name.Contains('Suppress when (Basic): formula = Remainder(RecordNumber, 2) = 0') } 'initial Basic suppress formula' | Out-Null
    Set-EditorValue 'RptStudioSuppressFormula' 'formula = ('
    Invoke-EditorButton 'RptStudioApplySuppress'
    Wait-For { (Editor-Control 'RptStudioSuppressError').Current.Name -match 'Basic formula is not valid' } 'Basic syntax error' | Out-Null
    if (!(Editor-Control 'RptStudioSelection').Current.Name.Contains('formula = Remainder(RecordNumber, 2) = 0')) {
        throw 'Invalid Basic edit altered the active suppression formula.'
    }
    Set-EditorValue 'RptStudioSuppressFormula' 'formula = {product.unit_price} > 100'
    Invoke-EditorButton 'RptStudioApplySuppress'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name.Contains('Suppress when (Basic): formula = {product.unit_price} > 100') } 'applied Basic suppress formula' | Out-Null
    Set-EditorValue 'RptStudioSuppressFormula' "' commented out"
    Invoke-EditorButton 'RptStudioApplySuppress'
    Wait-For { (Editor-Control 'RptStudioSuppressError').Current.Name -match 'cannot remove a stored condition' } 'Basic comment-only rejection' | Out-Null
    if (!(Editor-Control 'RptStudioSelection').Current.Name.Contains('formula = {product.unit_price} > 100')) {
        throw 'Second invalid Basic edit lost the last valid suppression formula.'
    }

    # Verify both branches in row preview before saving.
    (Editor-Control 'RptStudioRowPreview').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    foreach ($case in @(
        @('{"product.unit_price":150,"product.is_hazardous":"0"}', 'Visible in row preview', 'Suppressed in row preview'),
        @('{"product.unit_price":50,"product.is_hazardous":"1"}', 'Suppressed in row preview', 'Visible in row preview')
    )) {
        Set-EditorValue 'RptStudioRowInput' $case[0]
        Invoke-EditorButton 'RptStudioCalculateRow'
        Wait-For { (Editor-Control ('RptStudioObject' + $hazard.Id)).Current.ItemStatus -eq $case[1] -and
                   (Editor-Control ('RptStudioObject' + $band.Id)).Current.ItemStatus -eq $case[2] } ('row preview ' + $case[0]) | Out-Null
    }

    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved suppression formulas' | Out-Null
    Close-Report $file

    Open-Report $file -Designer
    $reopened = (Read-Report $file).Sections.Objects
    $savedHazard = $reopened | Where-Object Name -ceq 'Text9'
    $savedBand = $reopened | Where-Object Name -ceq 'Box1'
    if ($savedHazard.SuppressFormula -cne '{product.is_hazardous} = "1"' -or $savedHazard.SuppressSyntax -cne 'Crystal') {
        throw 'Crystal suppression formula or dialect did not survive reopen.'
    }
    if ($savedBand.SuppressFormula -cne 'formula = {product.unit_price} > 100' -or $savedBand.SuppressSyntax -cne 'Basic') {
        throw 'Basic suppression formula or dialect did not survive reopen.'
    }

    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'suppression print preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('SAFE-D') -and $value.Contains('DESK-A') -and $value.Contains('LAMP-C') -and $value.Contains('CHAIR-B')) { $value }
    } 'suppression print preview rows'
    if ((Editor-Control 'RptStudioPrintPosition').Current.Name -ne 'Page 1 of 1') { throw 'Unexpected page count for suppression preview.' }
    $lines = $text -split "`r?`n"
    function Has-Hazard([string]$sku) { [bool]($lines | Where-Object { $_.Contains($sku) -and $_.Contains('HAZ') }) }
    if ((Has-Hazard 'SAFE-D') -or !(Has-Hazard 'DESK-A') -or !(Has-Hazard 'LAMP-C') -or (Has-Hazard 'CHAIR-B')) {
        throw "Printed HAZ markers did not follow the edited Crystal suppression formula: $text"
    }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{ 1 = $text } { param($page) Assert-SuppressionFormulaPage $page }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio edited both Crystal and Basic suppression formulas, preserved the last valid formula on invalid edits, and verified both branches in row preview and exported PDF.'
}
