# ObjectLooks.rpt has a turned field and text, and a field at the bottom of its box. The canvas shows them as the print does.
function Test-ObjectLooks([string]$fixture) {
    $file = Join-Path $temp 'Object looks.rpt'
    Copy-Item -LiteralPath $fixture $file
    Open-Report $file -Designer
    $objects = (Read-Report $file).Sections.Objects
    $textQuery = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::Text)
    # Where the text stands in its box, as parts of the box. A turned text is taller than it is wide.
    function Text-Place([string]$name) {
        $id = @($objects | Where-Object Name -ceq $name)[0].Id
        $frame = Editor-Control ('RptStudioCanvas' + $id)
        $text = $frame.FindFirst([Windows.Automation.TreeScope]::Descendants, $textQuery)
        if (!$text) { throw "No text on the canvas for $name." }
        $box = $frame.Current.BoundingRectangle
        $words = $text.Current.BoundingRectangle
        [pscustomobject]@{
            Turned = $words.Height -gt $words.Width
            Left = ($words.Left - $box.Left) / $box.Width
            Right = ($box.Right - $words.Right) / $box.Width
            Bottom = ($box.Bottom - $words.Bottom) / $box.Height
            Height = $words.Height / $box.Height
        }
    }
    foreach ($name in 'LookTurned','LookText') {
        if (!(Text-Place $name).Turned) { throw "$name is upright on the canvas." }
    }
    $field = Text-Place 'LookField'
    if ($field.Turned -or $field.Height -gt .7 -or [Math]::Abs($field.Bottom) -gt .05) { throw "The field is not at the bottom of its box: $field" }
    (Editor-Control 'RptStudioRowPreview').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    # Downwards, the top of the text is at the right of its box: the middle stays, and the bottom is at the left.
    Set-EditorValue 'RptStudioRowInput' '{"CReport_Models_Customer.CustomerName":"North"}'
    Invoke-EditorButton 'RptStudioCalculateRow'
    Wait-For { $place = Text-Place 'LookText'; $place.Left -gt .2 -and [Math]::Abs($place.Left - $place.Right) -lt .05 } 'North in the middle of its box' | Out-Null
    Set-EditorValue 'RptStudioRowInput' '{"CReport_Models_Customer.CustomerName":"South"}'
    Invoke-EditorButton 'RptStudioCalculateRow'
    Wait-For { $place = Text-Place 'LookText'; [Math]::Abs($place.Left) -lt .05 -and $place.Right -gt .5 } 'South at the bottom of its box' | Out-Null
    if (!$ide.ActiveDocument.Saved) { throw 'The row preview changed the report.' }
    Close-Report $file
    Write-Host 'Verified turned text and vertical alignment on the canvas, with a formula on two rows.'
}
