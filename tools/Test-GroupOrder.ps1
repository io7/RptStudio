function Test-GroupOrder([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'GroupOrder.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    $id = 'RptStudioGroupOrder'
    function Open-GroupOrder {
        $group = (Read-Report $file).Groups | Where-Object Field -ceq '@TransitDays'
        $node = Editor-Control ('RptStudioGroup' + $group.Id)
        $node.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $node.SetFocus()
        Invoke-EditorButton $id
        Editor-Control ($id + 'Choice') | Out-Null
    }
    function Choose([string]$control, [string]$text) {
        $box = Editor-Control $control
        $box.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        $condition = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::NameProperty, $text)
        $item = Wait-For { $box.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition) } "the choice $text"
        $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $box.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
    }
    function Wait-Status([string]$text) {
        Wait-For { (Editor-Control ($id + 'DialogStatus')).Current.Name -like $text } "the message $text" | Out-Null
    }
    function Wait-Order([string]$text) {
        Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like "*$text*" } "the group order $text" | Out-Null
    }
    function Assert-Days([string]$expected) {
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
        $days = ($text -csplit 'Transit days:' | Select-Object -Skip 1 | ForEach-Object { [regex]::Match($_, '^\s*(\d+)').Groups[1].Value }) -join ','
        if ($days -cne $expected) { throw "Expected the transit days $expected, not ${days}: $text" }
        Invoke-EditorButton 'RptStudioPrintClose'
    }
    Open-GroupOrder
    Choose ($id + 'Choice') 'In specified order'
    Set-EditorValue ($id + 'Name1') 'Quick'
    Choose ($id + 'Operator1') 'is between'
    Set-EditorValue ($id + 'Value1') '0'
    Set-EditorValue ($id + 'To1') '2'
    Invoke-EditorButton ($id + 'Add')
    Set-EditorValue ($id + 'Name2') 'Slow'
    Choose ($id + 'Operator2') 'is greater than or equal to'
    Set-EditorValue ($id + 'Value2') 'five'
    # A formula and a value each keep their own text while another condition is chosen.
    Choose ($id + 'Operator2') 'formula'
    if ((Get-EditorValue ($id + 'Value2')) -cne '') { throw 'The value of a named group became its formula.' }
    Set-EditorValue ($id + 'Value2') '{@TransitDays} > 4'
    Choose ($id + 'Operator2') 'is greater than or equal to'
    if ((Get-EditorValue ($id + 'Value2')) -cne 'five') { throw 'The formula of a named group became its value.' }
    Invoke-EditorButton ($id + 'DialogOK')
    Wait-Status 'Enter a number for the group "Slow"*'
    Set-EditorValue ($id + 'Value2') '5'
    Invoke-EditorButton ($id + 'Up2')
    if ((Get-EditorValue ($id + 'Name1')) -cne 'Slow') { throw 'The named group did not move up.' }
    Invoke-EditorButton ($id + 'DialogOK')
    Wait-Order 'Group order: Specified order, 2 named groups'
    if ($ide.ActiveDocument.Saved) { throw 'The specified order did not mark the report as changed.' }
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioOrderAscending').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected } 'undone specified order' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-Order 'Group order: Specified order, 2 named groups'
    Assert-Days '5,2'
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved specified order' | Out-Null
    Close-Report $file
    $details = (Read-Report $file).Groups[0].OrderDetails
    if (($details.Named.Name -join ',') -cne 'Slow,Quick') { throw 'The saved report lost its named groups.' }

    Open-Report $file -Designer
    Open-GroupOrder
    if ((Get-EditorValue ($id + 'To2')) -cne '2.00') { throw 'The reopened report lost the last value of a named group.' }
    Choose ($id + 'Choice') 'From a formula'
    Set-EditorValue ($id + 'Formula') '{@TransitDays}'
    Invoke-EditorButton ($id + 'DialogOK')
    Wait-Status 'The group order formula cannot use*'
    Set-EditorValue ($id + 'Formula') 'crDescendingOrder'
    Invoke-EditorButton ($id + 'DialogOK')
    Wait-Order 'Group order: Determined by formula'
    Assert-Days '5,2'
    Open-GroupOrder
    Choose ($id + 'Choice') 'In ascending order'
    Invoke-EditorButton ($id + 'DialogOK')
    Wait-For { (Editor-Control 'RptStudioOrderAscending').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected } 'ordinary group order' | Out-Null
    Assert-Days '2,5'
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved ordinary order' | Out-Null
    Close-Report $file
    $group = (Read-Report $file).Groups[0]
    if ($group.Order -cne 'Ascending' -or $group.OrderDetails) { throw 'The saved report kept part of the earlier group order.' }
    Write-Host 'Installed Visual Studio stored named groups and an order formula, printed both, and returned to the ordinary order.'
}
