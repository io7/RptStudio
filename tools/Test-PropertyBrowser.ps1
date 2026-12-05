# The shell owns these rows. Leave the in-document Report tools closed throughout the check.
function Test-PropertyBrowser([string]$fixture) {
    $file = Join-Path $temp 'Native properties.rpt'
    Copy-Item $fixture $file
    Open-Report $file -Designer -CanvasOnly
    $tools = (Editor-Control 'RptStudioShowReportTools').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($tools.Current.ToggleState -ne [Windows.Automation.ToggleState]::Off) { throw 'Report selection opened an in-document inspector.' }
    $layout = Read-Report $file
    function Select-ForProperties([string]$name) {
        $ide.ActiveDocument.Activate()
        $control = $layout.Sections.Objects | Where-Object Name -ceq $name
        (Editor-Control ('RptStudioObject' + $control.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $ide.ExecuteCommand('View.PropertiesWindow')
    }
    function ShellRow([string]$caption, [string]$expected) {
        $matchValue = $PSBoundParameters.ContainsKey('expected')
        $name = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $caption
        Wait-For {
            foreach ($row in Find-EditorControls $name) {
                $value = $null
                if ($row.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$value) -and
                    (!$matchValue -or $value.Current.Value -ceq $expected)) { return $value }
            }
        } "Visual Studio Properties row $caption" 35
    }
    Select-ForProperties 'CustomerPhoto'
    if ((ShellRow 'Picture field').Current.Value -cne 'Customer.Photo') { throw 'The Properties window shows the wrong picture binding.' }
    $name = ShellRow 'Object name'
    $name.SetValue('Customer portrait')
    Wait-For { !$ide.ActiveDocument.Saved } 'renamed picture in shell Properties' | Out-Null
    Select-ForProperties 'Chart0'
    $title = ShellRow 'Title'
    $title.SetValue('Edited in Visual Studio Properties')
    # The shell can replace a UI Automation row while publishing the edited chart.
    # Use the current grid provider and verify the two values together after a save.
    Wait-For {
        $subtitle = ShellRow 'Subtitle'
        if ($subtitle.Current.Value -ceq 'Quarterly sales') { return $true }
        if (!$subtitle.Current.IsReadOnly) { $subtitle.SetValue('Quarterly sales') }
        return $false
    } 'updated chart subtitle' | Out-Null
    $ide.ActiveDocument.Activate()
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved property grid edit' | Out-Null
    $saved = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'Chart0'
    if ($saved.Text -cne 'Edited in Visual Studio Properties') { throw 'The shell property edit did not reach the selected native chart.' }
    Close-Report $file
    Open-Report $file -Designer -CanvasOnly
    $layout = Read-Report $file
    Select-ForProperties 'Chart0'
    $null = ShellRow 'Title' 'Edited in Visual Studio Properties'
    $null = ShellRow 'Subtitle' 'Quarterly sales'
    Select-ForProperties 'Customer portrait'
    $picture = @($layout.Sections.Objects | Where-Object Name -ceq 'Customer portrait')
    if ($picture.Count -ne 1 -or $picture[0].Binding -cne 'Customer.Photo') { throw 'The saved report lost its picture name or field.' }
    # Selection publishes to the docked window asynchronously. Its Object name row
    # can still belong to the chart while the shell switches back to the picture.
    $null = ShellRow 'Object name' 'Customer portrait'
    $null = ShellRow 'Picture field' 'Customer.Photo'
    Close-Report $file
    Write-Host 'The dockable Visual Studio Properties window tracked a picture and a chart and reopened both chart text edits.'
}
