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
        $values.Count -ne 1 -or $values[0].Value -cne 'N' -or $values[0].Description -cne 'North') {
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
