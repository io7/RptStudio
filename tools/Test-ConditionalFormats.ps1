function Assert-ConditionalColorPage($page, [double]$bandY, [int[]]$backRgb, [int[]]$textRgb) {
    Add-Type -AssemblyName System.Drawing
    $stream = [IO.MemoryStream]::new([Convert]::FromBase64String($page.Image))
    try {
        $bitmap = [Drawing.Bitmap]::new($stream)
        try {
            $scale = $bitmap.Height / 841.0
            function Close-Rgb($px, [int[]]$rgb, [int]$tol) {
                [Math]::Abs($px.R - $rgb[0]) -le $tol -and [Math]::Abs($px.G - $rgb[1]) -le $tol -and [Math]::Abs($px.B - $rgb[2]) -le $tol
            }
            $by = [int][Math]::Round($bandY * $scale)
            $bandHits = 0
            for ($x = 0; $x -lt $bitmap.Width; $x += 4) {
                if (Close-Rgb ($bitmap.GetPixel($x, $by)) $backRgb 12) { $bandHits++ }
            }
            if ($bandHits -lt 100) {
                throw "Band fill at y=$bandY matched only $bandHits sampled pixels for ($($backRgb -join ','))."
            }
            $x0 = [int][Math]::Round(34.0 * $scale); $x1 = [int][Math]::Round(115.0 * $scale)
            $y0 = [int][Math]::Round(($bandY - 8.0) * $scale); $y1 = [int][Math]::Round(($bandY + 8.0) * $scale)
            $foundText = $false
            for ($y = $y0; $y -le $y1 -and !$foundText; $y++) {
                for ($x = $x0; $x -le $x1; $x++) {
                    if (Close-Rgb ($bitmap.GetPixel($x, $y)) $textRgb 36) { $foundText = $true; break }
                }
            }
            if (!$foundText) {
                throw "Carrier name ink matching ($($textRgb -join ',')) was not found near y=$bandY."
            }
        } finally { $bitmap.Dispose() }
    } finally { $stream.Dispose() }
}

function Test-ConditionalFormats([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Conditional formats.rpt'
    Copy-Item $template $file
    function Select-Node([string]$automationId) {
        (Editor-Control $automationId).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }

    Open-Report $file -Designer
    $model = Read-Report $file
    $carrier = $model.Sections.Objects | Where-Object Name -ceq 'GroupCarrierName'
    $group = $model.Groups | Select-Object -First 1

    # Crystal FontColor rule on GroupCarrierName.
    Select-Node ('RptStudioObject' + $carrier.Id)
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name.Contains('Font color (Crystal): if {@IsUnderperformer} then crRed else crBlack') } 'initial Crystal font color rule' | Out-Null
    Set-EditorValue 'RptStudioFormatFormula_FontColor' 'if {@IsUnderperformer} then'
    Invoke-EditorButton 'RptStudioApplyFormat_FontColor'
    Wait-For { (Editor-Control 'RptStudioFormatError_FontColor').Current.Name -match 'Crystal formula is not valid' } 'Crystal font-color error' | Out-Null
    if (!(Editor-Control 'RptStudioSelection').Current.Name.Contains('crRed else crBlack')) {
        throw 'Invalid Crystal font-color edit altered the active rule.'
    }
    Set-EditorValue 'RptStudioFormatFormula_FontColor' 'if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)'
    Invoke-EditorButton 'RptStudioApplyFormat_FontColor'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name.Contains('Font color (Crystal): if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)') } 'applied Crystal font-color rule' | Out-Null
    Wait-For { !$ide.ActiveDocument.Saved } 'dirty after Crystal font-color edit' | Out-Null
    Invoke-EditorButton 'RptStudioRevertFormat_FontColor'
    Wait-For { $ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('crRed else crBlack') } 'revert to saved font color' | Out-Null
    $carrierNode = 'RptStudioObject' + $carrier.Id
    Invoke-DesignerHistory 'Edit.Undo' $carrierNode
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('crBlue else RGB(0, 128, 0)') } 'undo font color revert' | Out-Null
    Invoke-DesignerHistory 'Edit.Undo' $carrierNode
    Wait-For { $ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('crRed else crBlack') } 'undo font color change' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $carrierNode
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('crBlue else RGB(0, 128, 0)') } 'redo font color change' | Out-Null

    # Basic SectionBackColor rule on Group header 0.
    Select-Node ('RptStudioGroup' + $group.Id)
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name.Contains('Section background color (Basic): formula = IIf({@IsUnderperformer}, RGB(255, 220, 220), crWhite)') } 'initial Basic section color rule' | Out-Null
    Set-EditorValue 'RptStudioFormatFormula_SectionBackColor' 'formula = ('
    Invoke-EditorButton 'RptStudioApplyFormat_SectionBackColor'
    Wait-For { (Editor-Control 'RptStudioFormatError_SectionBackColor').Current.Name -match 'Basic formula is not valid' } 'Basic section-color error' | Out-Null
    if (!(Editor-Control 'RptStudioSelection').Current.Name.Contains('RGB(255, 220, 220), crWhite')) {
        throw 'Invalid Basic section-color edit altered the active rule.'
    }
    Set-EditorValue 'RptStudioFormatFormula_SectionBackColor' 'formula = IIf({@IsUnderperformer}, RGB(220, 235, 255), RGB(255, 250, 200))'
    Invoke-EditorButton 'RptStudioApplyFormat_SectionBackColor'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name.Contains('Section background color (Basic): formula = IIf({@IsUnderperformer}, RGB(220, 235, 255), RGB(255, 250, 200))') } 'applied Basic section-color rule' | Out-Null

    # Verify both branches in row preview before saving.
    (Editor-Control 'RptStudioRowPreview').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    foreach ($case in @(
        @('{"carrier.carrier_id":1,"carrier.name":"Sample"}', 'Color #0000FF', 'Background #DCEBFF'),
        @('{"carrier.carrier_id":2,"carrier.name":"Sample"}', 'Color #008000', 'Background #FFFAC8')
    )) {
        Set-EditorValue 'RptStudioRowInput' $case[0]
        Invoke-EditorButton 'RptStudioCalculateRow'
        Wait-For { (Editor-Control ('RptStudioObject' + $carrier.Id)).Current.ItemStatus.Contains($case[1]) -and
                   (Editor-Control 'RptStudioBand3').Current.ItemStatus -eq $case[2] } ('row preview colors ' + $case[0]) | Out-Null
    }

    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved conditional format rules' | Out-Null
    $groupNode = 'RptStudioGroup' + $group.Id
    Invoke-DesignerHistory 'Edit.Undo' $groupNode
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('RGB(255, 220, 220), crWhite') } 'undo saved section background' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $groupNode
    Wait-For { $ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name.Contains('RGB(220, 235, 255), RGB(255, 250, 200)') } 'redo saved section background' | Out-Null
    Close-Report $file

    Open-Report $file -Designer
    $reopened = Read-Report $file
    $allRules = @($reopened.Sections | ForEach-Object { $_.FormatRules }) + @($reopened.Sections.Objects | ForEach-Object { $_.FormatRules })
    $savedFont = $allRules | Where-Object { $_ -and $_.Id -ceq ':385#FontColor' }
    $savedSec = $allRules | Where-Object { $_ -and $_.Id -ceq 's:5#SectionBackColor' }
    if ($savedFont.Formula -cne 'if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)' -or $savedFont.Syntax -cne 'Crystal') {
        throw 'Crystal font-color rule did not survive reopen.'
    }
    if ($savedSec.Formula -cne 'formula = IIf({@IsUnderperformer}, RGB(220, 235, 255), RGB(255, 250, 200))' -or $savedSec.Syntax -cne 'Basic') {
        throw 'Basic section-color rule did not survive reopen.'
    }

    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'conditional format print preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $p1Text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('Apex Freight')) { $value }
    } 'Apex Freight page 1'
    if ((Editor-Control 'RptStudioPrintPosition').Current.Name -ne 'Page 1 of 2') { throw 'Unexpected page count for conditional format preview.' }
    Invoke-EditorButton 'RptStudioPrintNext'
    $p2Text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('Beacon Line')) { $value }
    } 'Beacon Line page 2'
    $pdfPath = [IO.Path]::ChangeExtension($file, '.pdf')
    Assert-ExportedPages $pdfPath @{ 1 = $p1Text; 2 = $p2Text } {
        param($page)
        if ($page.Number -eq 1) { Assert-ConditionalColorPage $page 813 @(220, 235, 255) @(0, 0, 255) }
        else {
            # One matching scorecard per carrier puts the Beacon header after one Apex detail row.
            if ($page.Text -cnotmatch '(?s)Claims:\s*40\.00\s+Beacon Line.*?Claims:\s*5\.00\b') {
                throw 'Expected separate Apex and Beacon claim totals.'
            }
            Assert-ConditionalColorPage $page 88 @(255, 250, 200) @(0, 128, 0)
        }
    }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio edited Crystal font-color and Basic section-color rules, preserved valid rules on error, and verified both branches in row preview and exported PDF.'
}
