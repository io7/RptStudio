# Database Fields branch in the Visual Studio report outline: collapsed by default, grouped by table,
# keyboard Enter + Escape cancellation, non-first same-suffix selection, clean until placement,
# Undo/Redo, save and reopen, subreport scope without stale selections, preview mode and unsupported reports.
function Test-DatabaseFieldOutline([string]$statementTemplate, [string]$blankTemplate, [string]$legacyTemplate) {
    function Find-ControlById([string]$id) {
        $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), $id
        Find-EditorControls $query | Select-Object -First 1
    }
    function Tool-Selected([string]$id) {
        (Editor-Control $id).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
    }
    function Has-FieldPickerSource([string]$source) {
        $picker = Find-ControlById 'RptStudioFieldPicker'
        if (!$picker -or $picker.Current.IsOffscreen) { return $false }
        $chosen = @($picker.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection())
        $chosen.Count -eq 1 -and $chosen[0].Current.Name -ceq $source
    }
    function Scroll-ControlIntoView($control) {
        try {
            $control.GetCurrentPattern([Windows.Automation.ScrollItemPattern]::Pattern).ScrollIntoView()
        } catch {}
    }
    function Send-OutlineKey([int]$key, $control) {
        if (!$control -or !$control.Current.HasKeyboardFocus -or $control.Current.ProcessId -ne $process.Id) {
            throw 'The expected Visual Studio control must have keyboard focus before posting a key.'
        }
        $walker = [Windows.Automation.TreeWalker]::RawViewWalker
        while ($control -and !$control.Current.NativeWindowHandle) { $control = $walker.GetParent($control) }
        if (!$control) { throw 'No native window contains the focused Visual Studio control.' }
        [RptCanvasMouse]::Key([IntPtr]$control.Current.NativeWindowHandle, $process.Id, $key)
    }
    # The installed WPF tree exposes SelectionItem on a field. Enter activates the selected field.
    function Choose-OutlineField($field) {
        Scroll-ControlIntoView $field
        $selection = $field.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
        $selection.Select()
        $field.SetFocus()
        Wait-For { $selection.Current.IsSelected -and $field.Current.HasKeyboardFocus } 'selected database field with keyboard focus' | Out-Null
        Send-OutlineKey 0x0D $field
    }
    function Expand-OutlineBranch([string]$id) {
        $node = Editor-Control $id
        Scroll-ControlIntoView $node
        $expand = $node.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        if ($expand.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed) {
            $expand.Expand()
        }
        Wait-For {
            (Editor-Control $id).GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded
        } "expanded $id" | Out-Null
    }
    function Next-FieldName($objects) {
        $names = @($objects.Name)
        $number = 1
        while ($names -contains "Field$number") { $number++ }
        "Field$number"
    }

    $file = Join-Path $temp 'Database field outline.rpt'
    Copy-Item -LiteralPath $statementTemplate -Destination $file
    $initial = Read-Report $file
    $mainBand = [Array]::IndexOf([string[]]$initial.Sections.Name, 'Details')
    $subBand = [Array]::IndexOf([string[]]$initial.Subreports[0].Layout.Sections.Name, 'Details')
    if ($mainBand -lt 0 -or $subBand -lt 0) { throw 'Expected Details sections in CustomerStatement.rpt and OpenInvoicesSub.' }
    $mainFieldName = Next-FieldName $initial.Sections.Objects
    $subFieldName = Next-FieldName $initial.Subreports[0].Layout.Sections.Objects

    Open-Report $file -Designer
    $root = Editor-Control 'RptStudioDatabaseFields'
    if ($root.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Collapsed) {
        throw 'Database Fields must start collapsed in the report outline.'
    }
    Editor-Control 'RptStudioParameterFields' | Out-Null
    if (!$ide.ActiveDocument.Saved) { throw 'Opening the report dirtied it.' }

    # Expand Database Fields and a non-first table whose "name" column collides with four other tables.
    Expand-OutlineBranch 'RptStudioDatabaseFields'
    $customerTable = Editor-Control 'RptStudioDatabaseTable_customer'
    if ($customerTable.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Collapsed) {
        throw 'Multi-table Database Fields groups must start collapsed.'
    }
    Expand-OutlineBranch 'RptStudioDatabaseTable_customer'
    $customerName = Editor-Control 'RptStudioDatabaseField_customer.name'
    Scroll-ControlIntoView $customerName
    $customerName.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    if ((Tool-Selected 'RptStudioToolField') -or !(Tool-Selected 'RptStudioToolSelect') -or !$ide.ActiveDocument.Saved) {
        throw 'Browsing a database field in the outline must not arm the Field tool or dirty the report.'
    }

    # Keyboard Enter arms the Field tool with the exact qualified source without dirtying; Escape cancels cleanly.
    $customerName.SetFocus()
    Wait-For { $customerName.Current.HasKeyboardFocus } 'keyboard focus on customer.name' | Out-Null
    Send-OutlineKey 0x0D $customerName
    Wait-For { (Tool-Selected 'RptStudioToolField') -and (Has-FieldPickerSource 'customer.name') } 'Enter armed customer.name' | Out-Null
    if (!$ide.ActiveDocument.Saved) { throw 'Arming a database field with Enter dirtied the report.' }
    $picker = Editor-Control 'RptStudioFieldPicker'
    if (!$picker.Current.HasKeyboardFocus) { $picker.SetFocus() }
    Wait-For { $picker.Current.HasKeyboardFocus } 'keyboard focus on field picker before Escape' | Out-Null
    Send-OutlineKey 0x1B $picker
    Wait-For { (Tool-Selected 'RptStudioToolSelect') -and !(Tool-Selected 'RptStudioToolField') } 'Escape cancelled Field tool' | Out-Null
    if (!$ide.ActiveDocument.Saved) { throw 'Cancelling database field placement dirtied the report.' }

    # Single activation of a different same-suffix leaf (province.name), placement, Undo/Redo and save.
    Expand-OutlineBranch 'RptStudioDatabaseTable_province'
    $provinceName = Editor-Control 'RptStudioDatabaseField_province.name'
    Choose-OutlineField $provinceName
    Wait-For { (Tool-Selected 'RptStudioToolField') -and (Has-FieldPickerSource 'province.name') } 'armed province.name' | Out-Null
    if (!$ide.ActiveDocument.Saved) { throw 'Arming province.name dirtied the report before placement.' }
    Invoke-EditorButton ("RptStudioBand" + $mainBand)
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like "$mainFieldName *" } 'placed province.name' | Out-Null
    Invoke-DesignerHistory 'Edit.Undo' 'RptStudioToolSelect'
    Wait-For { $ide.ActiveDocument.Saved } 'undo placed province.name' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' 'RptStudioToolSelect'
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like "$mainFieldName *" } 'redo placed province.name' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved main report province.name' | Out-Null

    # Arm a main-report field, then switch to the subreport: no stale armed source or main-only tables.
    Expand-OutlineBranch 'RptStudioDatabaseFields'
    Expand-OutlineBranch 'RptStudioDatabaseTable_customer'
    $customerAgain = Editor-Control 'RptStudioDatabaseField_customer.name'
    Choose-OutlineField $customerAgain
    Wait-For { (Tool-Selected 'RptStudioToolField') -and (Has-FieldPickerSource 'customer.name') } 'armed customer.name before subreport switch' | Out-Null
    Select-GroupChoice 'RptStudioDocuments' 'OpenInvoicesSub'
    Wait-For {
        (Tool-Selected 'RptStudioToolSelect') -and !(Tool-Selected 'RptStudioToolField') -and
        (Editor-Control 'RptStudioDatabaseFields').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed
    } 'subreport switch disarmed Field tool and collapsed Database Fields' | Out-Null
    Expand-OutlineBranch 'RptStudioDatabaseFields'
    Editor-Control 'RptStudioDatabaseTable_payment_status' | Out-Null
    if (Find-ControlById 'RptStudioDatabaseTable_customer') {
        throw 'Main-report customer table leaked into the subreport Database Fields outline.'
    }
    Expand-OutlineBranch 'RptStudioDatabaseTable_payment_status'
    $statusName = Editor-Control 'RptStudioDatabaseField_payment_status.name'
    Choose-OutlineField $statusName
    Wait-For { (Tool-Selected 'RptStudioToolField') -and (Has-FieldPickerSource 'payment_status.name') } 'armed subreport payment_status.name' | Out-Null
    if (!$ide.ActiveDocument.Saved) { throw 'Arming a subreport database field dirtied the report.' }
    Invoke-EditorButton ("RptStudioBand" + $subBand)
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like "$subFieldName *" } 'placed subreport payment_status.name' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved subreport payment_status.name' | Out-Null
    Close-Report $file

    # Reopen and verify exact bindings in both scopes plus preview-mode hiding.
    Open-Report $file -Designer
    $saved = Read-Report $file
    $mainPlaced = @($saved.Sections[$mainBand].Objects | Where-Object Name -ceq $mainFieldName)
    if ($mainPlaced.Count -ne 1 -or $mainPlaced[0].Kind -cne 'Field' -or $mainPlaced[0].Binding -cne 'province.name') {
        throw "Main report field did not reopen with exact binding province.name."
    }
    $subPlaced = @($saved.Subreports[0].Layout.Sections[$subBand].Objects | Where-Object Name -ceq $subFieldName)
    if ($subPlaced.Count -ne 1 -or $subPlaced[0].Kind -cne 'Field' -or $subPlaced[0].Binding -cne 'payment_status.name') {
        throw "Subreport field did not reopen with exact binding payment_status.name."
    }
    Editor-Control 'RptStudioParameterFields' | Out-Null
    $detailsNode = Editor-Control ('RptStudioSection' + $saved.Sections[$mainBand].Id)
    Scroll-ControlIntoView $detailsNode
    $detailsNode.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -ceq 'Details' } 'section selection preserved' | Out-Null
    if (@($saved.Groups).Count -gt 0) {
        $groupNode = Editor-Control ('RptStudioGroup' + $saved.Groups[0].Id)
        Scroll-ControlIntoView $groupNode
        $groupNode.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Wait-For {
            $order = Editor-Control 'RptStudioOrderAscending'
            !$order.Current.IsOffscreen -and $order.Current.IsEnabled
        } 'group selection preserved' | Out-Null
    }
    $preview = (Editor-Control 'RptStudioRowPreview').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $preview.Expand()
    Invoke-EditorButton 'RptStudioCalculateRow'
    Wait-For { !(Find-ControlById 'RptStudioDatabaseFields') } 'Database Fields hidden in row preview' | Out-Null
    $preview.Collapse()
    Wait-For {
        $branch = Find-ControlById 'RptStudioDatabaseFields'
        $branch -and $branch.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed
    } 'Database Fields restored collapsed after leaving row preview' | Out-Null
    Close-Report $file

    # Unsupported (no database fields) and legacy reports must show no Database Fields outline branch.
    $blank = Join-Path $temp 'Unsupported outline blank.rpt'
    Copy-Item -LiteralPath $blankTemplate -Destination $blank
    Open-Report $blank -Designer
    Editor-Control 'RptStudioParameterFields' | Out-Null
    if (Find-ControlById 'RptStudioDatabaseFields') { throw 'Blank report must not show Database Fields in the outline.' }
    Close-Report $blank

    $legacy = Join-Path $temp 'Unsupported outline legacy.rpt'
    Copy-Item -LiteralPath $legacyTemplate -Destination $legacy
    Open-Report $legacy -Designer
    Editor-Control 'RptStudioLegacyLayout' | Out-Null
    if (Find-ControlById 'RptStudioDatabaseFields') { throw 'Legacy archive must not show Database Fields in the outline.' }
    Close-Report $legacy

    Write-Host 'Verified Database Fields outline in Visual Studio: collapsed tables, Enter/Escape, same-suffix disambiguation, clean-until-placement, Undo/Redo, save/reopen, subreport scope, row preview and unsupported/legacy hiding.'
}
