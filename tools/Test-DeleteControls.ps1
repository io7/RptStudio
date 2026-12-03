function Test-DeleteControls([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Delete controls.rpt'
    Copy-Item $template $file
    function Select-Node([string]$automationId) {
        (Editor-Control $automationId).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }

    Open-Report $file -Designer
    $model = Read-Report $file
    $title = $model.Sections.Objects | Where-Object Name -ceq 'Text1'
    $heading = $model.Sections.Objects | Where-Object Name -ceq 'HoursHeading'

    # Deletion moves the next native record into the old ordinal. Follow the heading in the outline by its visible name.
    $treeItem = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::TreeItem)
    $caption = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $heading.Text)
    $headingQuery = [Windows.Automation.AndCondition]::new($treeItem, $caption)
    Wait-For { @(Find-EditorControls $headingQuery).Count -gt 0 } 'Hours heading in the outline before deletion' | Out-Null
    Select-Node ('RptStudioObject' + $title.Id)
    Set-EditorValue 'RptStudioLabelText' 'Kept heading'
    Select-Node ('RptStudioObject' + $heading.Id)
    Invoke-EditorButton 'RptStudioDeleteControl'
    Wait-For { @(Find-EditorControls $headingQuery).Count -eq 0 } 'deleted HoursHeading' | Out-Null
    Wait-For { !$ide.ActiveDocument.Saved } 'dirty after delete' | Out-Null

    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { @(Find-EditorControls $headingQuery).Count -gt 0 } 'undo restored HoursHeading' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { @(Find-EditorControls $headingQuery).Count -eq 0 } 'redo deleted HoursHeading' | Out-Null

    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved after delete' | Out-Null
    Close-Report $file

    Open-Report $file -Designer
    $reopened = Read-Report $file
    $objects = $reopened.Sections.Objects
    if ($objects | Where-Object Name -ceq 'HoursHeading') { throw 'Deleted HoursHeading returned after reopen.' }
    if (($objects | Where-Object Name -ceq 'Text1').Text -cne 'Kept heading') { throw 'Pending Text1 label was lost on delete.' }

    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'delete print preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('Kept heading')) { $value }
    } 'Kept heading in print preview'
    if ($text.Contains('Hours')) { throw 'Deleted HoursHeading still appeared in printed output.' }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio deleted a native control while preserving pending edits, supported undo/redo, saved, reopened, and printed without the deleted control.'
}
