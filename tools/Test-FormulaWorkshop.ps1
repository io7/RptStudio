function Test-FormulaWorkshop([string]$template) {
    $file = Join-Path $temp 'Workshop report.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    function Workshop-Window {
        $name = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'Formula Workshop')
        $pidCondition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
        $both = [Windows.Automation.AndCondition]::new($name, $pidCondition)
        [Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Children, $both)
    }
    function Workshop-Control([string]$id) {
        $query = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
        Wait-For { $window = Workshop-Window; if ($window) { $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $query) } } $id
    }
    function Set-WorkshopText([string]$id, [string]$value) {
        (Workshop-Control $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)
    }
    function Workshop-Button([string]$id) {
        (Workshop-Control $id).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    function Select-WorkshopItem([string]$id, [string]$item) {
        $control = Workshop-Control $id
        $drop = $control.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $drop.Expand()
        $name = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $item)
        $choice = Wait-For { $control.FindFirst([Windows.Automation.TreeScope]::Descendants, $name) } $item
        $choice.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if ($drop.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded) { $drop.Collapse() }
    }

    Invoke-EditorButton 'RptStudioFormulaWorkshop'
    Set-WorkshopText 'RptStudioScriptName' 'WorkshopCredit'
    Select-WorkshopItem 'RptStudioScriptSyntax' 'Basic'
    Set-WorkshopText 'RptStudioScriptText' 'Formula = ('
    Workshop-Button 'RptStudioScriptCheck'
    Wait-For { (Workshop-Control 'RptStudioScriptStatus').Current.Name -match 'Line 1' } 'invalid draft diagnostic' | Out-Null
    Set-WorkshopText 'RptStudioScriptText' 'Formula = "Workshop approved"'
    Workshop-Button 'RptStudioScriptApply'
    Wait-For { !(Workshop-Window) } 'formula applied' | Out-Null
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
    Set-WorkshopText 'RptStudioScriptText' '{@WorkshopCredit}'
    Workshop-Button 'RptStudioScriptApply'
    Wait-For { !(Workshop-Window) } 'Crystal caller applied' | Out-Null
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
