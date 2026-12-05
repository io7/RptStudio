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
    Set-EditorValue 'RptStudioScriptText' '{@WorkshopCredit} & " " & ToText(Date(2024, 2, 29), "yyyy-MM-dd")'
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
    Wait-For { (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value.Contains('Workshop approved 2024-02-29') } 'printed Basic script through its Crystal caller' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio checked, applied, undid, redid, reopened and printed cross-dialect scripts.'
    $shared = Join-Path $temp 'Shared invoices.rpt'
    $source = Split-Path $template
    Copy-Item (Join-Path $source 'SharedInvoices.rpt') $shared
    Open-Report $shared -Designer
    Invoke-EditorButton 'RptStudioFormulaWorkshop'
    Select-WorkshopItem 'RptStudioScriptList' '@SharedRead'
    Select-WorkshopItem 'RptStudioScriptSyntax' 'Basic'
    Set-EditorValue 'RptStudioScriptText' (('WhilePrintingRecords','Shared acc As Number','Formula = acc + IIf(OnLastRecord, RecordNumber, 0)') -join [Environment]::NewLine)
    Invoke-EditorButton 'RptStudioScriptApply'
    Editor-Control 'RptStudioFormulaWorkshop' | Out-Null
    $label = (Read-Report $shared).Sections.Objects | Where-Object Name -ceq 'SharedReadLbl'
    (Editor-Control ('RptStudioCanvas' + $label.Id)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    InvokeFormat 'RptStudioFormatCondition_Suppress'
    (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('WhilePrintingRecords; Shared NumberVar acc; acc >= 85 And Not PreviousIsNull({customer.customer_id})')
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { -not (FindFormatControl 'RptStudioPropertyFormula') } 'close the shared Suppress formula' | Out-Null
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { -not (FindFormatControl 'RptStudioFormatEditor') } 'save the shared formatting condition' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { (Read-Report $shared).Scripts | Where-Object { $_.Name -ceq 'SharedRead' -and $_.Syntax -ceq 'Basic' -and $_.Text.Contains('IIf(OnLastRecord, RecordNumber, 0)') } } 'saved shared formula' | Out-Null
    Close-Report $shared
    Open-Report $shared -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'shared invoice preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content (Join-Path $source 'SharedInvoices.json') -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('89.00')) { $value }
    } 'the updated parent total'
    foreach ($expected in '11 17.00 17.00','12 29.00 46.00','21 41.00 87.00') {
        if (!$text.Contains($expected)) { throw "Missing linked invoice $expected in the printed report." }
    }
    if ($text.Contains('Grand total')) { throw 'The final shared value did not suppress the footer label.' }
    if ($text -match 'Filtered Workshop|900\.00|520\.00') { throw 'An excluded invoice contributed to the shared report.' }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($shared,'.pdf')) @{1=$text}
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $shared
    Write-Host 'Installed Visual Studio reopened a Basic parent formula and exported 17, 46 and 87 from its Crystal subreport, with record 2 adding 2 in the edited footer.'

}
