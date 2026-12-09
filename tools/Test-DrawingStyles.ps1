function Test-DrawingStyles([string]$template, [string]$dataFile, [string]$spanningLines) {
    $file = Join-Path $temp 'Drawing styles.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    $box = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'GroupFrame'
    function Select-Frame {
        (Editor-Control ('RptStudioObject' + $box.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    # GroupGuide is a vertical line that ends in the group footer. Like SP40, the editor refuses to give
    # it a width, which would make it a diagonal, and keeps the report unchanged.
    $guide = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'GroupGuide'
    (Editor-Control ('RptStudioObject' + $guide.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Set-EditorValue 'RptStudioPositionWidth' '300'
    Invoke-EditorButton 'RptStudioApplyBounds'
    $refusal = 'Only vertical or horizontal lines are supported. A line that ends in another section must have a width of 0.'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -ceq $refusal } 'refused width for the spanning line' | Out-Null
    if (!$ide.ActiveDocument.Saved) { throw 'The refused line width changed the report.' }
    # The refusal leaves no pending edit behind, also a moment later.
    Start-Sleep -Milliseconds 500
    if (!$ide.ActiveDocument.Saved) { throw 'The refused line width changed the report after a moment.' }
    # A move keeps the line straight, so the editor takes it. Moving it back leaves the report unchanged.
    Set-EditorValue 'RptStudioPositionWidth' '0'
    Set-EditorValue 'RptStudioPositionLeft' '780'
    Invoke-EditorButton 'RptStudioApplyBounds'
    Wait-For { !$ide.ActiveDocument.Saved } 'moved the spanning line' | Out-Null
    Set-EditorValue 'RptStudioPositionLeft' '720'
    Invoke-EditorButton 'RptStudioApplyBounds'
    Wait-For { $ide.ActiveDocument.Saved } 'moved the spanning line back' | Out-Null
    function Set-Destination([int]$target, [string]$bottom) {
        $combo = Editor-Control 'RptStudioEndSection'
        $drop = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $drop.Expand()
        $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), ('RptStudioEndSection' + $target)
        $item = Wait-For { $combo.FindFirst([Windows.Automation.TreeScope]::Descendants, $query) } "drawing destination $target"
        $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if ($drop.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded) { $drop.Collapse() }
        Set-EditorValue 'RptStudioEndOffset' $bottom
        Invoke-EditorButton 'RptStudioApplyDestination'
    }
    function End-Offset { (Editor-Control 'RptStudioEndOffset').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
    function Fixed-Height { (Editor-Control 'RptStudioPositionHeight').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.IsReadOnly }
    # Ended in its own section, the guide is refused a width with the message for such a line.
    Set-Destination 2 '160'
    Wait-For { (End-Offset) -eq '160' -and !(Fixed-Height) } 'guide ended in the group header' | Out-Null
    Set-EditorValue 'RptStudioPositionWidth' '300'
    Invoke-EditorButton 'RptStudioApplyBounds'
    $refusal = 'Only vertical or horizontal lines are supported. Give the line a width of 0 or a height of 0.'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -ceq $refusal } 'refused width for the vertical line' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { (End-Offset) -eq '180' -and (Fixed-Height) } 'guide returned to the group footer' | Out-Null
    Select-Frame
    Set-Destination 2 '160'
    Wait-For { (End-Offset) -eq '160' -and !(Fixed-Height) } 'frame returned to group header' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { (End-Offset) -eq '180' -and (Fixed-Height) } 'restored group footer' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { (End-Offset) -eq '160' -and !(Fixed-Height) } 'restored local frame' | Out-Null
    Set-Destination 4 '280'
    Wait-For { (End-Offset) -eq '280' -and (Fixed-Height) } 'frame returned to edited footer offset' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For {
        if (!$ide.ActiveDocument.Saved) { return $false }
        $frame = (Read-Report $file).Sections[2].Objects | Where-Object Name -ceq 'GroupFrame'
        $frame.Stroke.EndSection -eq 4 -and $frame.Endpoint.Y -eq 280
    } 'saved drawing destination before styling the frame' | Out-Null
    Set-EditorValue 'RptStudioLineWidth' '40'
    Set-EditorValue 'RptStudioLineColor' '#112233'
    Set-EditorValue 'RptStudioFillColor' '#445566'
    Invoke-EditorButton 'RptStudioApplyDrawingStyle'
    Wait-For { !$ide.ActiveDocument.Saved } 'dirty after changing the box style' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For {
        if (!$ide.ActiveDocument.Saved) { return $false }
        $frame = (Read-Report $file).Sections[2].Objects | Where-Object Name -ceq 'GroupFrame'
        $frame.DrawingStyle.WidthTwips -eq 40 -and $frame.DrawingStyle.Color -ceq '#112233' -and $frame.DrawingStyle.Fill -ceq '#445566'
    } 'saved box line width, color and fill' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Select-Frame
    $saved = (Read-Report $file).Sections[2].Objects | Where-Object Name -ceq 'GroupFrame'
    if ($saved.Stroke.EndSection -ne 4 -or $saved.Endpoint.Y -ne 280) { throw 'The new group footer offset did not reopen.' }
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
                foreach ($y in @(100, 120, 150, 174)) {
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

    # HSpan has a width and ends in the Details section, as main stored a horizontal line whose end moved
    # into a later section (SpanningLines.rpt; its generator is in SpanningDrawingRecordTests). The
    # inspector refuses a new width, since the line's end moves back level with its start first, and a
    # width of 0, which would leave it with no size. Each refusal keeps the report unchanged.
    $spanFile = Join-Path $temp 'Spanning lines.rpt'
    Copy-Item $spanningLines $spanFile
    Open-Report $spanFile -Designer
    $span = (Read-Report $spanFile).Sections.Objects | Where-Object Name -ceq 'HSpan'
    (Editor-Control ('RptStudioObject' + $span.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $cases = @(
        @('3000', 'Only vertical or horizontal lines are supported. A horizontal line ends in its own section, level with its start.'),
        @('0', 'Give the drawing a nonzero width or height.'))
    foreach ($case in $cases) {
        Set-EditorValue 'RptStudioPositionWidth' $case[0]
        Invoke-EditorButton 'RptStudioApplyBounds'
        Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -ceq $case[1] } "refused width $($case[0]) for the line that ends in another section" | Out-Null
        if (!$ide.ActiveDocument.Saved) { throw "The refused width $($case[0]) changed the report." }
    }
    Close-Report $spanFile
    Write-Host 'Verified the refusals for a line with a width that ends in another section.'
}
