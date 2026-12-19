function Test-ReportFields([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Statement fields.rpt'
    Copy-Item $template $file
    $layout = Read-Report $file
    $band = [Array]::IndexOf([string[]]$layout.Sections.Name, 'Details')
    $sources = @(@('Formula','@Balance'), @('Parameter','?ReportingCurrency'), @('Group name','Group #1 Name'),
        @('Running total','#RTBalance'), @('Special','Page N of M'))
    $names = @($layout.Sections.Objects.Name)
    Open-Report $file -Designer
    # Creation should leave the new source ready to place. Check before any command resets focus.
    Invoke-EditorButton 'RptStudioNewRunningTotal'
    (FormatControl 'RptStudioRunningTotalName').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('Credit sum')
    InvokeFormat 'RptStudioRunningTotalOK'
    Wait-For { !(FindFormatControl 'RptStudioRunningTotal') -and !$ide.ActiveDocument.Saved } 'created the credit sum' | Out-Null
    Wait-For {
        $picker = Editor-Control 'RptStudioFieldPicker'
        $chosen = @($picker.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection())
        $picker.Current.HasKeyboardFocus -and $chosen.Count -eq 1 -and
            $chosen[0].Current.Name -ceq ('Running total ' + [char]0x00b7 + ' #Credit sum')
    } 'keyboard focus on the new running total in the field picker' | Out-Null
    Invoke-DesignerHistory 'Edit.Undo' 'RptStudioRunningTotalCredit sum'
    Wait-For { $ide.ActiveDocument.Saved } 'undo removed the new running total' | Out-Null
    for ($index = 0; $index -lt $sources.Count; $index++) {
        $kind, $source = $sources[$index]
        $number = 1
        while ($names -contains "Field$number") { $number++ }
        $name = "Field$number"
        $names += $name
        Select-FieldSource ($kind + ' ' + [char]0x00b7 + ' ' + $source)
        Invoke-EditorButton ("RptStudioBand" + $band)
        Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like "$name *" } "placed $source" | Out-Null
        if ($index -eq $sources.Count - 1) {
            (Editor-Control 'RptStudioToolSelect').SetFocus()
            $ide.ExecuteCommand('Edit.Undo')
            Wait-For { $ide.ActiveDocument.Saved } 'undo the page field' | Out-Null
            $ide.ExecuteCommand('Edit.Redo')
            Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like "$name *" } 'redo the page field' | Out-Null
        }
        $ide.ExecuteCommand('File.SaveSelectedItems')
        Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Sections[$band].Objects.Name -contains $name } "saved $source" | Out-Null
        Set-EditorValue 'RptStudioPositionLeft' ([string]($index * 1950))
        Set-EditorValue 'RptStudioPositionTop' '480'
        Set-EditorValue 'RptStudioPositionWidth' '1800'
        Invoke-EditorButton 'RptStudioApplyBounds'
        Wait-For { !$ide.ActiveDocument.Saved } "positioned $source" | Out-Null
        $ide.ExecuteCommand('File.SaveSelectedItems')
        Wait-For {
            if (!$ide.ActiveDocument.Saved) { return $false }
            $placed = (Read-Report $file).Sections[$band].Objects | Where-Object Name -ceq $name
            $placed.Binding -ceq $source -and $placed.Bounds.Top -eq 480 -and $placed.Bounds.Left -eq $index * 1950
        } "reopened $source at its chosen position" | Out-Null
    }
    Close-Report $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name -like "Missing parameter values*'Customer'*" } 'unanswered Customer prompt' | Out-Null
    $panel = (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    if ($panel.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Expanded) { throw 'Preview data did not open for the unanswered Customer prompt.' }
    $initial = (Editor-Control 'RptStudioPrintInput').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value | ConvertFrom-Json
    if ($null -eq $initial.parameters -or $initial.rows.Count -ne 0) { throw 'The prompt entry needs empty rows and a parameters object.' }
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $page = Wait-For {
        $text = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($text.Contains('93.50 12.34 417 174.75 Page 1 of 3')) { $text }
    } 'statement row values and running total'
    if (!$page.Contains('81.25 12.34 417 81.25 Page 1 of 3')) { throw 'The first statement row has incorrect field values.' }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{ 1 = $page }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio placed five native field families, reopened and printed both rows with independent balances and running totals.'
}
