function Assert-EmbeddedGroupDrawingPage($page, [int]$childDelta, [int]$narrowDelta) {
    Add-Type -AssemblyName System.Drawing
    $stream = [IO.MemoryStream]::new([Convert]::FromBase64String($page.Image))
    try {
        $bitmap = [Drawing.Bitmap]::new($stream)
        try {
            $scale = $bitmap.Height / 841.0
            function Has-Ink([double]$x, [double]$y, [int]$rgb) {
                $cx = [int][Math]::Round($x * $scale)
                $cy = [int][Math]::Round($y * $scale)
                for ($dy = -2; $dy -le 2; $dy++) {
                    for ($dx = -2; $dx -le 2; $dx++) {
                        $ink = $bitmap.GetPixel($cx + $dx, $cy + $dy)
                        if ([Math]::Abs($ink.R - ($rgb -shr 16)) -le 32 -and
                            [Math]::Abs($ink.G - (($rgb -shr 8) -band 255)) -le 32 -and
                            [Math]::Abs($ink.B - ($rgb -band 255)) -le 32) { return $true }
                    }
                }
                return $false
            }
            $placements = @((72 + ($childDelta / 20.0)), (322 + (($childDelta + $narrowDelta) / 20.0)))
            # Each placement ends below its child's blank 30 pt report footer, as Crystal prints it (SAP case
            # ChildReportFooter), so the second parent row's groups start 30 pt lower and the third row's box 60 pt lower.
            $spans = @(@(146.1, 180.1), @(188.1, 234.1), @(334.1, 368.1), @(376.1, 422.1))
            $gaps = @(184.1, 372.1, 532.0)
            foreach ($line in $placements) {
                $left = $line + 18.0
                foreach ($span in $spans) {
                    $mid = ($span[0] + $span[1]) / 2
                    if (!(Has-Ink $line $mid 0xc000a0) -or !(Has-Ink $line ($span[1] - 1) 0xc000a0) -or
                        !(Has-Ink $left $mid 0x1870b8) -or !(Has-Ink ($left + 24) $mid 0x1870b8) -or
                        !(Has-Ink ($left + 12) $span[0] 0x1870b8) -or !(Has-Ink ($left + 12) $span[1] 0x1870b8)) {
                        throw "An embedded group line or box at x=$line did not reach its printed footer ($($span[0])..$($span[1]))."
                    }
                }
                foreach ($gap in $gaps) {
                    if ((Has-Ink $line $gap 0xc000a0) -or (Has-Ink $left $gap 0x1870b8)) {
                        throw "An embedded group drawing bled into gap y=$gap at x=$line."
                    }
                }
            }
        } finally { $bitmap.Dispose() }
    } finally { $stream.Dispose() }
}

function Test-EmbeddedGroupDrawings([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Embedded group drawings.rpt'
    Copy-Item $template $file
    function Select-ReportObject($obj) {
        (Editor-Control ('RptStudioObject' + $obj.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    function Select-ChildShape($model, [string]$name, [int]$left) {
        $obj = $model.Subreports[0].Layout.Sections[2].Objects | Where-Object Name -ceq $name
        if (!$obj.CanSetBounds -or !$obj.VerticalBoundsReadOnly -or $obj.Bounds.Left -ne $left -or
            $obj.Stroke.EndSection -ne 4 -or $obj.Endpoint.Y -ne 180 -or $obj.Endpoint.X -ne ($left + $obj.Bounds.Width)) {
            throw "Wrong native embedded group drawing $name."
        }
        Select-ReportObject $obj
        Wait-For { (Editor-Control 'RptStudioSelection').Current.Name.Contains('Group footer 0 (section 5), 180 twips') } 'embedded group footer destination' | Out-Null
        if (!(Editor-Control 'RptStudioPositionHeight').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.IsReadOnly) {
            throw 'The embedded spanning group drawing exposed editable height.'
        }
    }

    Open-Report $file -Designer
    $model = Read-Report $file
    Select-ReportObject ($model.Sections.Objects | Where-Object Name -ceq 'WideGroups')
    Invoke-EditorButton 'RptStudioOpenSubreport'
    foreach ($entry in @(@('GroupGuide', 720), @('GroupFrame', 1080))) {
        Select-ChildShape $model $entry[0] $entry[1]
        $left = $entry[1] + 120
        Set-EditorValue 'RptStudioPositionLeft' ([string]$left)
        Invoke-EditorButton 'RptStudioApplyBounds'
        Wait-For { !$ide.ActiveDocument.Saved } "applied embedded $($entry[0])" | Out-Null
        $ide.ExecuteCommand('File.SaveSelectedItems')
        Wait-For { $ide.ActiveDocument.Saved } "saved embedded $($entry[0])" | Out-Null
        $model = Read-Report $file
        Select-ChildShape $model $entry[0] $left
    }
    Close-Report $file

    Open-Report $file -Designer
    $model = Read-Report $file
    $narrow = $model.Sections.Objects | Where-Object Name -ceq 'NarrowGroups'
    if ($narrow.Bounds.Left -ne 5000 -or $narrow.Bounds.Width -ne 3600) { throw 'Unexpected initial NarrowGroups bounds.' }
    Select-ReportObject $narrow
    Set-EditorValue 'RptStudioPositionLeft' '5120'
    Invoke-EditorButton 'RptStudioApplyBounds'
    Wait-For { !$ide.ActiveDocument.Saved } 'applied NarrowGroups shift' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved NarrowGroups shift' | Out-Null
    Close-Report $file

    Open-Report $file -Designer
    $model = Read-Report $file
    $narrow = $model.Sections.Objects | Where-Object Name -ceq 'NarrowGroups'
    if ($narrow.Bounds.Left -ne 5120 -or $narrow.Bounds.Width -ne 3600) { throw 'NarrowGroups placement edit did not survive reopen.' }
    Select-ReportObject $narrow
    Invoke-EditorButton 'RptStudioOpenSubreport'
    Select-ChildShape $model 'GroupGuide' 840
    Select-ChildShape $model 'GroupFrame' 1200

    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'embedded group drawing print preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('ParentOne') -and $value.Contains('ParentTwo') -and $value.Contains('ParentEmpty') -and $value.Contains('Cedar')) { $value }
    } 'parent rows and embedded child groups'
    if ((Editor-Control 'RptStudioPrintPosition').Current.Name -ne 'Page 1 of 1') { throw 'Unexpected page count for embedded group drawings.' }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{ 1 = $text } { param($page) Assert-EmbeddedGroupDrawingPage $page 120 120 }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio saved and reopened the embedded group drawings and printed 34 pt and 46 pt groups across both unequal placements.'
}
