# Field Explorer > Parameter Fields in the Visual Studio designer: New… and Rename… from the outline,
# Delete from Report > Parameter Fields…, the engine's message in the dialog, Undo and Redo, and save.
function Test-ParameterFields([string]$source) {
    $file = Join-Path $temp 'Report parameters.rpt'
    Copy-Item -LiteralPath $source -Destination $file
    function Open-ContextMenu([string]$nodeId) {
        $node = Editor-Control $nodeId
        $node.SetFocus()
        Wait-For { $node.Current.HasKeyboardFocus } "keyboard focus on $nodeId" | Out-Null
        PressKey 0x5D $node
    }
    function Invoke-MenuCommand([string]$commandId) {
        $command = Wait-For { Find-ThreadControl $commandId } "$commandId in the context menu" 15
        $command.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    function Set-DialogValue([string]$id, [string]$value) {
        (FormatControl $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
    }
    function Wait-Closed([string]$id, [string]$description) {
        Wait-For { !(FindFormatControl $id) } $description | Out-Null
    }
    function Saved-Parameters { @((Read-Report $file).ParameterDefinitions | Where-Object { $_ }) }
    Open-Report $file -Designer
    Open-ContextMenu 'RptStudioParameterFields'
    Invoke-MenuCommand 'RptStudioNewParameter'
    $dialog = FormatControl 'RptStudioParameterDialog'
    if ($dialog.Current.Name -cne 'Create New Parameter' -or ![RptStudioTestAutomation]::HasDisabledOwner($dialog.Current.NativeWindowHandle)) {
        throw 'Create New Parameter must open as an owned modal.'
    }
    # The engine checks the name, and its SAP message stays in the open dialog.
    InvokeFormat 'RptStudioParameterDialogOK'
    Wait-For { (FormatControl 'RptStudioParameterDialogStatus').Current.Name -ceq 'There is no field name defined for parameter field.' } 'the empty name message' | Out-Null
    if (!$ide.ActiveDocument.Saved) { throw 'The rejected parameter changed the report.' }
    Set-DialogValue 'RptStudioParameterName' 'Region'
    Set-DialogValue 'RptStudioParameterPrompt' 'Choose a region'
    InvokeFormat 'RptStudioParameterAddValue'
    Set-DialogValue 'RptStudioParameterValue1' 'N'
    Set-DialogValue 'RptStudioParameterDescription1' 'North'

    # Import CSV file… adds the new keys once and keeps the rows. A refused file and a cancelled picker leave them.
    function Dialog-Status { (FormatControl 'RptStudioParameterDialogStatus').Current.Name }
    function Listed-Values {
        @(1..4 | ForEach-Object { FindFormatControl "RptStudioParameterValue$_" } | Where-Object { $_ } |
            ForEach-Object { $_.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }) -join ','
    }
    function Import-List([string]$path) {
        InvokeFormat 'RptStudioParameterImport'
        $picker = Wait-For {
            $handle = [RptStudioTestAutomation]::FindFileDialog($process, 'Import a list of values')
            if ($handle -ne [IntPtr]::Zero) { $handle }
        } 'CSV file picker'
        if (!$path) {
            if (![RptStudioTestAutomation]::CancelFileDialog($picker)) { throw 'Could not cancel the CSV file picker.' }
            return
        }
        Wait-For { [RptStudioTestAutomation]::SetFileName($picker, $path) } 'CSV filename in the Windows picker' | Out-Null
        if (![RptStudioTestAutomation]::AcceptFileDialog($picker)) { throw 'Could not select the CSV file.' }
    }
    $regions = Join-Path $temp 'regions.csv'
    [IO.File]::WriteAllText($regions, "Value,Description`r`nN,North`r`nS,South`r`nS,South`r`n", [Text.UTF8Encoding]::new($false))
    Import-List $regions
    $added = 'Added 1 value from regions.csv. 1 value was in the list already. 1 repeated row with the same value and label was added once.'
    Wait-For { (Dialog-Status) -ceq $added } 'the import message' | Out-Null
    if ((Listed-Values) -cne 'N,S') { throw "The import listed $(Listed-Values). Expected N,S." }
    $conflict = Join-Path $temp 'conflict.csv'
    [IO.File]::WriteAllText($conflict, "W,West`r`nW,Western`r`n", [Text.UTF8Encoding]::new($false))
    Import-List $conflict
    Wait-For { (Dialog-Status) -clike 'The value "W" has two labels: *The list is unchanged.' } 'the refused file message' | Out-Null
    if ((Listed-Values) -cne 'N,S') { throw "The refused file changed the list to $(Listed-Values)." }
    # A UTF-16 file is refused, as in VS Code, even with a byte order mark.
    $wide = Join-Path $temp 'wide.csv'
    [IO.File]::WriteAllText($wide, "U,Unicode`r`n", [Text.UnicodeEncoding]::new($false, $true))
    Import-List $wide
    Wait-For { (Dialog-Status) -ceq 'Save the file as UTF-8 text. The list is unchanged.' } 'the UTF-16 file message' | Out-Null
    if ((Listed-Values) -cne 'N,S') { throw "The UTF-16 file changed the list to $(Listed-Values)." }
    # Replace names the default value that leaves the list. Importing the regions again restores it.
    Set-DialogValue 'RptStudioParameterDefault' 'N'
    $replace = (FormatControl 'RptStudioParameterReplace').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    $replace.Toggle()
    $south = Join-Path $temp 'south.csv'
    [IO.File]::WriteAllText($south, "S,South`r`n", [Text.UTF8Encoding]::new($false))
    Import-List $south
    Wait-For { (Dialog-Status) -ceq 'Replaced the list with 1 value from south.csv. Removed: "N". The default value "N" is not in the list.' } 'the missing default message' | Out-Null
    Import-List $regions
    Wait-For { (Dialog-Status) -ceq 'Replaced the list with 2 values from regions.csv. 1 repeated row with the same value and label was added once.' } 'the restored list' | Out-Null
    if ((Listed-Values) -cne 'N,S') { throw "Replace listed $(Listed-Values). Expected N,S." }
    $replace.Toggle()
    Set-DialogValue 'RptStudioParameterDefault' ''
    Import-List $null
    Wait-For { (Dialog-Status) -ceq 'Nothing was added. The list is unchanged.' } 'the cancelled import message' | Out-Null
    if ((Listed-Values) -cne 'N,S') { throw "The cancelled import changed the list to $(Listed-Values)." }
    if (!$ide.ActiveDocument.Saved) { throw 'An import changed the report before OK.' }
    (FormatControl 'RptStudioParameterMultiple').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    InvokeFormat 'RptStudioParameterDialogOK'
    Wait-For { !(FindFormatControl 'RptStudioParameterDialog') -and !$ide.ActiveDocument.Saved } 'the created parameter' | Out-Null
    Editor-Control 'RptStudioParameterRegion' | Out-Null
    Wait-OutlineFocus 'keyboard focus on the created parameter' 'RptStudioParameterRegion'

    Open-ContextMenu 'RptStudioParameterRegion'
    Invoke-MenuCommand 'RptStudioRenameParameter'
    Set-DialogValue 'RptStudioRenameParameterName' 'Sales region'
    InvokeFormat 'RptStudioRenameParameterDialogOK'
    Wait-Closed 'RptStudioRenameParameterDialog' 'the renamed parameter'
    Editor-Control 'RptStudioParameterSales region' | Out-Null
    Wait-OutlineFocus 'keyboard focus on the renamed parameter' 'RptStudioParameterSales region'
    Invoke-DesignerHistory 'Edit.Undo' 'RptStudioParameterFields'
    Editor-Control 'RptStudioParameterRegion' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' 'RptStudioParameterFields'
    Editor-Control 'RptStudioParameterSales region' | Out-Null
    SaveCanvas
    $saved = @(Saved-Parameters)
    if ($saved.Count -ne 1) { throw "The saved report has $($saved.Count) parameters. Expected 1." }
    $definition = $saved[0].Definition
    $values = @($definition.Values)
    if ($definition.Name -cne 'Sales region' -or $definition.PromptText -cne 'Choose a region' -or !$definition.AllowMultipleValues -or
        $values.Count -ne 2 -or $values[0].Value -cne 'N' -or $values[0].Description -cne 'North' -or
        $values[1].Value -cne 'S' -or $values[1].Description -cne 'South') {
        throw "The saved parameter is wrong: $($definition | ConvertTo-Json -Compress -Depth 4)"
    }

    # Report > Parameter Fields… on a report object lists the same parameters. An object ID is its record
    # position, and the new parameter record comes before the objects, so read Text1's ID from the saved file.
    $label = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'Text1' | Select-Object -First 1
    Open-ContextMenu ('RptStudioObject' + $label.Id)
    $menu = Wait-For { Find-ThreadControl 'RptStudioReportMenu' } 'Report context submenu'
    $menu.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Invoke-MenuCommand 'RptStudioParameterFieldsMenu'
    $fields = FormatControl 'RptStudioParameterFieldsWindow'
    if ($fields.Current.Name -cne 'Parameter Fields') { throw "Report > Parameter Fields opened '$($fields.Current.Name)'." }
    InvokeFormat 'RptStudioParameterFieldsDelete'
    FormatControl 'RptStudioDeleteParameterDialog' | Out-Null
    InvokeFormat 'RptStudioDeleteParameterDialogOK'
    Wait-Closed 'RptStudioDeleteParameterDialog' 'the deleted parameter'
    Wait-For { (FormatControl 'RptStudioParameterDetail').Current.Name -ceq 'The report has no parameter fields.' } 'the empty parameter list' | Out-Null
    InvokeFormat 'RptStudioParameterFieldsClose'
    Wait-Closed 'RptStudioParameterFieldsWindow' 'closed Parameter Fields'
    SaveCanvas
    if (@(Saved-Parameters).Count -ne 0) { throw 'The deleted parameter is still in the saved report.' }
    Close-Report $file
    Write-Host 'Verified Field Explorer > Parameter Fields: New, Rename and Delete, the engine message, Undo and Redo, and save.'
}
