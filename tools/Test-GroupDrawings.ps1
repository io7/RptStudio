function Assert-GroupDrawingPage($page, [int]$delta) {
    # The fictional A4 template uses a magenta line and unfilled blue box. Sampling
    # the printed geometry also detects a group accidentally joined to the next group.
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
            $line = 72 + $delta / 20.0
            $left = 90 + $delta / 20.0
            foreach ($span in @(@(84.1,118.1), @(126.1,172.1))) {
                $y = ($span[0] + $span[1]) / 2
                if (!(Has-Ink $line $y 0xc000a0) -or !(Has-Ink $line ($span[1] - 1) 0xc000a0) -or
                    !(Has-Ink $left $y 0x1870b8) -or !(Has-Ink ($left + 24) $y 0x1870b8) -or
                    !(Has-Ink ($left + 12) $span[0] 0x1870b8) -or !(Has-Ink ($left + 12) $span[1] 0x1870b8)) {
                    throw 'The printed line or box did not reach the footer of its own customer group.'
                }
            }
            if ((Has-Ink $line 122.1 0xc000a0) -or (Has-Ink $left 122.1 0x1870b8)) {
                throw 'The drawing incorrectly connected the two customer groups.'
            }
        } finally { $bitmap.Dispose() }
    } finally { $stream.Dispose() }
}

function Test-GroupDrawings([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Group drawings.rpt'
    Copy-Item $template $file
    function Select-Drawing($model, [string]$name, [int]$left) {
        $obj = $model.Sections[2].Objects | Where-Object Name -ceq $name
        if (!$obj.CanSetBounds -or !$obj.VerticalBoundsReadOnly -or $obj.Bounds.Left -ne $left -or
            $obj.Stroke.EndSection -ne 4 -or $obj.Endpoint.Y -ne 180 -or $obj.Endpoint.X -ne ($left + $obj.Bounds.Width)) {
            throw "Wrong native group drawing $name."
        }
        (Editor-Control ('RptStudioObject' + $obj.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Wait-For { (Editor-Control 'RptStudioSelection').Current.Name.Contains('Group footer 0 (section 5), 180 twips') } 'visible destination group footer' | Out-Null
        if (!(Editor-Control 'RptStudioPositionHeight').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.IsReadOnly) {
            throw 'The spanning group drawing exposed editable height.'
        }
    }
    Open-Report $file -Designer
    $model = Read-Report $file
    foreach ($entry in @(@('GroupGuide',720),@('GroupFrame',1080))) {
        Select-Drawing $model $entry[0] $entry[1]
        $previousHash = (Get-FileHash $file).Hash
        $left = $entry[1] + 120
        Set-EditorValue 'RptStudioPositionLeft' ([string]$left)
        Invoke-EditorButton 'RptStudioApplyBounds'
        # Apply is posted by UI Automation. Observe this edit's dirty notification
        # before saving or selecting a different control.
        Wait-For { !$ide.ActiveDocument.Saved } "applied $($entry[0])" | Out-Null
        if ((Get-FileHash $file).Hash -cne $previousHash) { throw 'The pending edit wrote the file before Save.' }
        $ide.ExecuteCommand('File.SaveSelectedItems')
        Wait-For { $ide.ActiveDocument.Saved } "saved $($entry[0])" | Out-Null
        $model = Read-Report $file
        Select-Drawing $model $entry[0] $left
    }
    Close-Report $file
    Open-Report $file -Designer
    $model = Read-Report $file
    Select-Drawing $model 'GroupGuide' 840
    Select-Drawing $model 'GroupFrame' 1200
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'group drawing print preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('Cedar')) { $value }
    } 'two customer groups with different row counts'
    $rows = @($text -split '\r?\n' | ForEach-Object { $_.Trim() } |
        Where-Object { $_ -cmatch '^(Key|Strategic|50\.00|75\.00)$|^(Alpha|Birch|Cedar)\s' } |
        ForEach-Object { ($_ -split '\s+')[0] })
    if (($rows -join ',') -cne 'Key,Birch,50.00,Strategic,Alpha,Cedar,75.00') { throw 'Printed group contents changed.' }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{ 1 = $text } { param($page) Assert-GroupDrawingPage $page 120 }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio printed separate 34 pt and 46 pt lines and boxes around the saved customer groups.'
}
