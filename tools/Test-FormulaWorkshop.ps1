function Test-FormulaWorkshop([string]$template) {
    $file = Join-Path $temp 'Workshop report.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    function Select-WorkshopItem([string]$id, [string]$item) {
        $control = Editor-Control $id
        $drop = $control.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $drop.Expand()
        $name = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $item)
        $selectable = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)
        $choice = Wait-For {
            foreach ($candidate in $control.FindAll([Windows.Automation.TreeScope]::Descendants, $selectable)) {
                if ($candidate.Current.Name -ceq $item -or $candidate.FindFirst([Windows.Automation.TreeScope]::Descendants, $name)) { return $candidate }
            }
        } $item
        $choice.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if ($drop.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded) { $drop.Collapse() }
    }

    Invoke-EditorButton 'RptStudioFormulaWorkshop'
    Select-WorkshopItem 'RptStudioScriptList' 'New custom function'
    Set-EditorValue 'RptStudioScriptName' 'ReviewLabel'
    Set-EditorValue 'RptStudioScriptText' ('Function (StringVar value)' + [Environment]::NewLine + '"Workshop " & value')
    Invoke-EditorButton 'RptStudioScriptApply'
    Editor-Control 'RptStudioFormulaWorkshop' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { (Read-Report $file).Scripts | Where-Object { $_.Name -ceq 'ReviewLabel' -and $_.Kind -ceq 'Custom function' } } 'saved custom function' | Out-Null
    Invoke-EditorButton 'RptStudioFormulaWorkshop'
    Set-EditorValue 'RptStudioScriptName' 'WorkshopCredit'
    Select-WorkshopItem 'RptStudioScriptSyntax' 'Basic'
    Set-EditorValue 'RptStudioScriptText' 'Formula = ('
    Invoke-EditorButton 'RptStudioScriptCheck'
    Wait-For { (Editor-Control 'RptStudioScriptStatus').Current.Name -match 'Line 1' } 'invalid draft diagnostic' | Out-Null
    Set-EditorValue 'RptStudioScriptText' 'Formula = ReviewLabel("approved")'
    Invoke-EditorButton 'RptStudioScriptApply'
    Editor-Control 'RptStudioFormulaWorkshop' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved } 'undo formula creation' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved } 'redo formula creation' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { (Read-Report $file).Scripts | Where-Object { $_.Name -ceq 'WorkshopCredit' -and $_.Syntax -ceq 'Basic' } } 'saved Basic formula' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioFormulaWorkshop'
    Select-WorkshopItem 'RptStudioScriptList' '@BasicHello'
    Select-WorkshopItem 'RptStudioScriptSyntax' 'Crystal'
    Set-EditorValue 'RptStudioScriptText' '{@WorkshopCredit}'
    Invoke-EditorButton 'RptStudioScriptApply'
    Editor-Control 'RptStudioFormulaWorkshop' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { (Read-Report $file).Scripts | Where-Object { $_.Name -ceq 'BasicHello' -and $_.Syntax -ceq 'Crystal' } } 'saved Crystal caller' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'workshop print preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' '{"rows":[{"customer.name":"Example","customer.tier":"Strategic","customer.credit_limit":90000}]}'
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Wait-For { (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value.Contains('Workshop approved') } 'printed Basic script through its Crystal caller' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio checked, applied, undid, redid, reopened and printed cross-dialect scripts.'
}
