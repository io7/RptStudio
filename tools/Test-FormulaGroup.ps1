function Test-FormulaGroup([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'TransitTime.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    function Select-GroupHeading {
        $heading = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'GroupDayVal'
        (Editor-Control ('RptStudioObject' + $heading.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        return $heading
    }
    $heading = Select-GroupHeading
    $size = if ($heading.Font.Size -eq 12) { 13 } else { 12 }
    Set-EditorValue 'RptStudioFontPoints' ([string]$size)
    Invoke-EditorButton 'RptStudioApplyFont'
    Wait-For { !$ide.ActiveDocument.Saved } 'edited transit-day font' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved transit-day font' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $saved = Select-GroupHeading
    if ($saved.Font.Size -ne $size) { throw 'The native group label lost its font size.' }
    function Select-OutlineGroup($group) {
        $node = Editor-Control ('RptStudioGroup' + $group.Id)
        $node.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $node.SetFocus()
    }
    function Select-TransitGroup {
        $group = (Read-Report $file).Groups | Where-Object Field -ceq '@TransitDays'
        if (!$group.CanEditOrder) { throw 'The transit-day group should have an editable sort order.' }
        Select-OutlineGroup $group
        return $group
    }
    $group = Select-TransitGroup
    if ($group.Order -cne 'Ascending') { throw 'Unexpected original transit-day group order.' }
    function Order-Option([string]$order) {
        (Editor-Control ('RptStudioOrder' + $order)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
    }
    (Order-Option 'Descending').Select()
    Wait-For { !$ide.ActiveDocument.Saved } 'dirty group order' | Out-Null
    $ordinaryNode = Editor-Control ('RptStudioObject' + $saved.Id)
    $ordinaryNode.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $ordinaryNode.SetFocus()
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved -and (Order-Option 'Ascending').Current.IsSelected } 'undone group order' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved -and (Order-Option 'Descending').Current.IsSelected } 'redone group order' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved group order' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $group = Select-TransitGroup
    if ($group.Order -cne 'Descending' -or !(Order-Option 'Descending').Current.IsSelected) { throw 'The reopened transit group lost its descending order.' }
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of \d+$' } 'initial freight preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('15.00')) { return $value }
    } 'two-day freight subtotal'
    $groups = $text -csplit 'Transit days:'
    if ((Editor-Control 'RptStudioPrintPosition').Current.Name -ne 'Page 1 of 1' -or $groups.Count -ne 3 -or
        $groups[2] -cnotmatch '(?s)^\s*2(?:\.0+)?\b.*Shipments: 2 Weight \(kg\): 11\.00 Cost: 15\.00' -or
        $groups[1] -cnotmatch '(?s)^\s*5(?:\.0+)?\b.*Shipments: 1 Weight \(kg\): 11\.00 Cost: 13\.00') {
        throw "Wrong transit days or group subtotals: $text"
    }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{ 1 = $text }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio saved the group heading font, reversed the transit-day order and exported both native subtotals.'
    $catalog = Join-Path $temp 'GroupHistoryCatalog.rpt'
    Copy-Item (Join-Path (Split-Path $template) 'ProductCatalog.rpt') $catalog
    Open-Report $catalog -Designer
    $catalogGroups = @((Read-Report $catalog).Groups)
    if ($catalogGroups.Count -ne 3 -or @($catalogGroups | Where-Object { !$_.CanEditOrder -or $_.Order -cne 'Ascending' }).Count) {
        throw 'Expected three ascending catalog groups.'
    }
    foreach ($group in $catalogGroups[0..1]) {
        Select-OutlineGroup $group
        (Order-Option 'Descending').Select()
    }
    function Selected-OutlineGroup($group) {
        (Editor-Control ('RptStudioGroup' + $group.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
    }
    Select-OutlineGroup $catalogGroups[0]
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { (Selected-OutlineGroup $catalogGroups[1]) -and (Order-Option 'Ascending').Current.IsSelected -and !$ide.ActiveDocument.Saved } 'undo last edited catalog group' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { (Selected-OutlineGroup $catalogGroups[0]) -and $ide.ActiveDocument.Saved } 'undo first catalog group' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { (Selected-OutlineGroup $catalogGroups[0]) -and (Order-Option 'Descending').Current.IsSelected } 'redo first catalog group' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { (Selected-OutlineGroup $catalogGroups[1]) -and (Order-Option 'Descending').Current.IsSelected } 'redo second catalog group' | Out-Null
    $label = (Read-Report $catalog).Sections.Objects | Where-Object { $_.Kind -ceq 'Text' -and $_.Editable } | Select-Object -First 1
    (Editor-Control ('RptStudioObject' + $label.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Set-EditorValue 'RptStudioLabelText' 'Revised catalog'
    Select-OutlineGroup $catalogGroups[1]
    Invoke-DesignerHistory 'Edit.Undo' ('RptStudioGroup' + $catalogGroups[1].Id)
    Wait-For { (Find-Label $label.Text) -and !$ide.ActiveDocument.Saved } 'undo the caption while both group order edits remain' | Out-Null
    foreach ($group in $catalogGroups[0..1]) {
        Select-OutlineGroup $group
        if (!(Order-Option 'Descending').Current.IsSelected) { throw 'Undo of the caption changed a group order.' }
    }
    Invoke-DesignerHistory 'Edit.Redo' ('RptStudioGroup' + $catalogGroups[1].Id)
    Wait-For { Find-Label 'Revised catalog' } 'redo the caption after both group order edits' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved catalog group orders' | Out-Null
    Close-Report $catalog
    Open-Report $catalog -Designer
    $reopenedCatalog = Read-Report $catalog
    if (($reopenedCatalog.Groups.Order -join ',') -cne 'Descending,Descending,Ascending') { throw 'Lost catalog group order after chronological undo and redo.' }
    if (($reopenedCatalog.Sections.Objects | Where-Object Id -ceq $label.Id).Text -cne 'Revised catalog') { throw 'Lost the intervening catalog label edit.' }
    Close-Report $catalog
    Write-Host 'Installed Visual Studio undid and redid edits across two group headers in document order.'
}
