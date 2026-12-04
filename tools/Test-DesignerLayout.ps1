# Check the positions and accessible names reported by the installed Visual Studio editor.
function Test-DesignerLayout {
    $field = (Editor-Control 'RptStudioLabelText').Current
    $caption = $field.LabeledBy.Current.BoundingRectangle
    $input = $field.BoundingRectangle
    $selection = (Editor-Control 'RptStudioSelection').Current.BoundingRectangle
    $properties = (Editor-Control 'RptStudioReportTools').Current.BoundingRectangle
    if ($input.IsEmpty -or $caption.IsEmpty -or [Math]::Abs($input.Left - $caption.Left) -gt 3 -or
        [Math]::Abs($input.Left - $selection.Left) -gt 3 -or $input.Top -lt $caption.Bottom - 1 -or
        $input.Right -gt $properties.Right + 1) {
        throw "The Properties field and its caption are misaligned. Caption $caption, input $input, selection $selection, Properties $properties."
    }
    foreach ($property in 'FontFamily','FontPoints','PositionLeft','PositionTop','PositionWidth','PositionHeight') {
        $current = (Editor-Control "RptStudio$property").Current
        $bounds = $current.BoundingRectangle
        $title = $current.LabeledBy.Current.BoundingRectangle
        if ($bounds.IsEmpty -or $title.IsEmpty -or $title.Right -gt $bounds.Left + 1 -or
            $title.Bottom -le $bounds.Top -or $title.Top -ge $bounds.Bottom) {
            throw "The $property caption wrapped away from its value. Caption $title, input $bounds."
        }
    }
    $bar = (Editor-Control 'RptStudioControlsToolbar').Current
    if ($bar.ControlType -ne [Windows.Automation.ControlType]::ToolBar) { throw 'The placement tools lost their toolbar role.' }
    $previous = $null
    foreach ($name in 'Select','Text','Line','Box','Field','Picture','Subreport','Group') {
        $tool = (Editor-Control "RptStudioTool$name").Current
        $expected = if ($name -eq 'Group') { 'Insert group' + [char]0x2026 } else { $name }
        $rect = $tool.BoundingRectangle
        if ($tool.Name -cne $expected -or $rect.IsEmpty -or $rect.Right -gt $bar.BoundingRectangle.Right + 1 -or
            ($previous -and $rect.Top -lt $previous.Bottom - 1 -and $rect.Left -lt $previous.Right + 2)) {
            throw "Placement tool $name has the wrong name, is clipped, or overlaps its neighbour. Name '$($tool.Name)', bounds $rect."
        }
        $previous = $rect
    }
    Write-Host "Verified Properties caption and input at x=$($input.Left), input width $($input.Width), toolbar width $($bar.BoundingRectangle.Width)."
}
