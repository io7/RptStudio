function Test-LegacyFields([string]$fixture) {
    $grouped = Join-Path $temp 'Legacy grouped orders.rpt'
    Copy-Item (Join-Path (Split-Path $fixture) 'Legacy85Layout.rpt') $grouped
    Open-Report $grouped -Designer
    $summary = (Editor-Control 'RptStudioLegacyLayout').Current.Name
    $separator = ' ' + [char]0x00b7 + ' '
    if ($summary -cne ('7 areas' + $separator + '7 sections' + $separator + '8 objects')) {
        throw 'The legacy order layout counts differ from the generated design.'
    }
    $expectedSections = @(
        (('PH', 'Page header', '2 objects', '300 twips') -join $separator)
        (('PF', 'Page footer', 'Empty (0 objects)', '300 twips') -join $separator)
        (('RH', 'Report header', '1 object', '420 twips') -join $separator)
        (('RF', 'Report footer', '1 object', '300 twips') -join $separator)
        (('GH1', 'Group header 1', '1 object', '300 twips') -join $separator)
        (('GF1', 'Group footer 1', '1 object', '300 twips') -join $separator)
        (('D', 'Details', '2 objects', '300 twips') -join $separator)
    )
    for ($i = 0; $i -lt $expectedSections.Count; $i++) {
        $actualSection = (Editor-Control ('RptStudioLegacySection' + $i)).Current.Name
        if ($actualSection -cne $expectedSections[$i]) {
            throw ("Legacy section $i mismatch: expected '$($expectedSections[$i])', got '$actualSection'.")
        }
    }
    Close-Report $grouped
    $file = Join-Path $temp 'Legacy field inspection.rpt'
    $copy = Join-Path $temp 'Legacy inspection copy.rpt'
    Copy-Item $fixture $file
    $original = (Get-FileHash $file -Algorithm SHA256).Hash
    $cafe = 'Caf' + [char]0x00e9
    $expected = '// ' + $cafe + ' ' + [char]0x20ac + [char]10 + '{orders.total} * 1.25'
    function Inspect-LegacyFields {
        if ((Editor-Control 'RptStudioLegacyLayout').Current.Name -notmatch 'cannot count') {
            throw 'The partial archive must not show layout counts.'
        }
        $missingSectionQuery = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), 'RptStudioLegacySection0'
        if (@(Find-EditorControls $missingSectionQuery).Count -ne 0) {
            throw 'The partial archive must not invent a section list.'
        }
        $group = Editor-Control 'RptStudioLegacyFormula0'
        $group.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        $source = (Editor-Control 'RptStudioLegacySource0').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        if (!$source.Current.IsReadOnly -or $source.Current.Value.Replace("`r`n","`n") -cne $expected) {
            throw 'The original ANSI formula text did not reopen read-only.'
        }
        $long = Editor-Control 'RptStudioLegacyFormula1'
        $long.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        $text = (Editor-Control 'RptStudioLegacySource1').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($text.Replace("`r`n","`n") -cne ('// ' + ('x' * 250) + [char]10 + '"' + $cafe + '"')) {
            throw 'The long legacy title formula was truncated or changed.'
        }
        foreach ($field in @('orders.total','orders.day')) {
            $type = if ($field -eq 'orders.total') { 'Number' } else { 'Date' }
            $name = $field + ' ' + [char]0x00b7 + ' ' + $type
            $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $name
            Wait-For { Find-EditorControls $query | Select-Object -First 1 } $field | Out-Null
        }
    }
    Open-Report $file -Designer
    Inspect-LegacyFields
    $ide.ActiveDocument.Save($copy)
    Wait-For { (Test-Path $copy) -and (Get-FileHash $copy -Algorithm SHA256).Hash -ceq $original } 'byte-identical legacy Save As' | Out-Null
    if ((Get-FileHash $file -Algorithm SHA256).Hash -cne $original) { throw 'Legacy Save As changed the source file.' }
    Close-Report $copy
    Open-Report $copy -Designer
    Inspect-LegacyFields
    Close-Report $copy
    Write-Host 'Installed Visual Studio inspected the legacy database fields and formula source and reopened a byte-identical 8.5 copy.'
}
