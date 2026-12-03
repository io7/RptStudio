function Assert-WideShapeModel($layout, [int]$left) {
    $boxes = @($layout.Sections[1].Objects | Where-Object Name -ceq 'ColHeadBar')
    if ($boxes.Count -ne 1) { throw 'Missing wide page-header box.' }
    $box = $boxes[0]
    if (!$box.CanSetBounds -or !$box.VerticalBoundsReadOnly -or $layout.Sections[1].Name -cne 'Page header' -or
        $layout.Sections[2].Name -cne 'Page header' -or $box.Stroke.EndSection -ne 2 -or $box.Stroke.EndBottom -ne 300 -or
        $box.Endpoint.X -ne (50000 + $left) -or $box.Endpoint.Y -ne 300 -or $box.Bounds.Left -ne $left -or
        $box.Bounds.Width -ne 50000 -or $box.Bounds.Height -ne 300 -or $box.Bounds.Top -ne 0) {
        throw 'The wide box has incorrect native bounds, endpoint or destination section.'
    }
    return $box
}

function Assert-WideShapeImage($page) {
    # The two header parts are 17 pt and 15 pt on this A4 page. The old, truncated box
    # paints only the first 17 pt. Sample the brown fill away from the left margin.
    Add-Type -AssemblyName System.Drawing
    $memory = [IO.MemoryStream]::new([Convert]::FromBase64String($page.Image))
    try {
        $image = [Drawing.Bitmap]::new($memory)
        try {
            $x = [int]($image.Width * .9)
            $rows = @(for ($y = 0; $y -lt [int]($image.Height / 3); $y++) {
                if (($image.GetPixel($x, $y).ToArgb() -band 0xffffff) -eq 0x5f3a1f) { $y }
            })
            # Allow up to 8 pt of heading text and border interruptions.
            if ($rows.Count -lt ($image.Width * 24 / 595) -or ($rows[-1] - $rows[0]) -lt ($image.Width * 29 / 595)) {
                throw 'The exported PDF lost the brown box in the second page header.'
            }
        } finally { $image.Dispose() }
    } finally { $memory.Dispose() }
}

function Test-WideShape([string]$template) {
    $file = Join-Path $temp 'Wide box.rpt'
    Copy-Item $template $file
    $originalHash = (Get-FileHash $file).Hash
    function Select-WideBox([int]$left) {
        $box = Assert-WideShapeModel (Read-Report $file) $left
        (Editor-Control ('RptStudioObject' + $box.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Wait-For { (Editor-Control 'RptStudioSelection').Current.Name.Contains('Ends in Page header (section 3), 300 twips') } 'wide box destination in the inspector' | Out-Null
        foreach ($axis in 'Top','Height') {
            if (!(Editor-Control ('RptStudioPosition' + $axis)).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.IsReadOnly) {
                throw "The spanning box exposed editable $axis."
            }
        }
        return $box
    }
    Open-Report $file -Designer
    $box = Select-WideBox 0
    $frame = Editor-Control ('RptStudioCanvas' + $box.Id)
    $rect = $frame.Current.BoundingRectangle
    $transform = $frame.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern)
    if (!$transform.Current.CanMove) { throw 'The wide drawing cannot be dragged.' }
    $transform.Move($rect.Left + 20, $rect.Top + 10)
    Wait-For {
        [int](Editor-Control 'RptStudioPositionLeft').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -gt 0
    } 'wide drawing moved horizontally' | Out-Null
    if ((Editor-Control 'RptStudioPositionTop').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -ne '0') {
        throw 'Dragging across sections changed the fixed vertical origin.'
    }
    $dragLeft = [int](Editor-Control 'RptStudioPositionLeft').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    Wait-For { !$ide.ActiveDocument.Saved } 'unsaved canvas drag' | Out-Null
    if ((Get-FileHash $file).Hash -cne $originalHash) { throw 'An unsaved move changed the native file.' }
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved canvas drag' | Out-Null
    $null = Select-WideBox $dragLeft

    # UI Automation posts the Apply click. Start each edit from a clean document so
    # its dirty notification confirms that the click reached the editor before Save.
    $positions = if ($dragLeft -eq 240) { 480,240 } else { 240 }
    foreach ($left in $positions) {
        Set-EditorValue 'RptStudioPositionLeft' ([string]$left)
        Invoke-EditorButton 'RptStudioApplyBounds'
        Wait-For { !$ide.ActiveDocument.Saved } "applied Left $left" | Out-Null
        $ide.ExecuteCommand('File.SaveSelectedItems')
        Wait-For { $ide.ActiveDocument.Saved } "saved Left $left" | Out-Null
        $null = Select-WideBox $left
    }
    Close-Report $file
    Open-Report $file -Designer
    $null = Select-WideBox 240
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -eq 'Page 1 of 1' } 'reopened wide box in print preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' '[{"customer.name":"Magpie","customer.account_code":"M01","customer.tier":"Key","customer.credit_limit":80}]'
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $page = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('Magpie')) { $value }
    } 'customer under the two header sections'
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{ 1 = $page } { param($exported) Assert-WideShapeImage $exported }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio moved and reopened a 50,000-twip box and printed both page-header portions.'
}
