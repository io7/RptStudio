function Insert-FormulaComponent($tree, [string]$category, [string]$name, $button) {
    $scope = [Windows.Automation.TreeScope]::Descendants
    function FindItem($parent, [string]$caption) {
        $type = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::TreeItem)
        $label = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $caption)
        $parent.FindFirst($scope, [Windows.Automation.AndCondition]::new($type, $label))
    }
    $group = Wait-For { FindItem $tree $category } "formula category $category"
    $group.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $leaf = Wait-For { FindItem $group $name } "formula component $name"
    $leaf.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-For { $button.Current.IsEnabled } 'selected component' | Out-Null
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Select-FormulaPlaceholder($source) {
    $range = $source.GetCurrentPattern([Windows.Automation.TextPattern]::Pattern).DocumentRange.FindText('placeholder', $false, $false)
    if (!$range) { throw 'Formula insertion placeholder was missing.' }
    $range.Select()
}

function Test-FormulaWorkshop([string]$template) {
    $file = Join-Path $temp 'Workshop report.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    function Set-WorkshopValue([string]$id, [string]$text) {
        (FormatControl $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($text)
    }
    function Wait-WorkshopClosed {
        Wait-For { !(FindFormatControl 'RptStudioWorkshopDialog') } 'closed Formula Workshop' | Out-Null
    }
    function Select-WorkshopItem([string]$id, [string]$item, $control = $null) {
        if (!$control) { $control = FormatControl $id }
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
    $window = FormatControl 'RptStudioWorkshopDialog'
    if (![RptStudioTestAutomation]::HasDisabledOwner($window.Current.NativeWindowHandle)) { throw 'Formula Workshop must disable its owner while open.' }
    Select-WorkshopItem 'RptStudioScriptList' 'New custom function'
    Set-WorkshopValue 'RptStudioScriptName' '  ReviewLabel  '
    Set-WorkshopValue 'RptStudioScriptText' ('Function (StringVar value)' + [Environment]::NewLine + '"First " & value')
    InvokeFormat 'RptStudioScriptSave'
    Wait-For { (FormatControl 'RptStudioScriptStatus').Current.Name.Contains('Saved') } 'saved function without closing' | Out-Null
    $savedName = (FormatControl 'RptStudioScriptName').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current
    if (!$savedName.IsReadOnly -or $savedName.Value -cne 'ReviewLabel') { throw 'Save did not select the new custom function.' }
    if ((FormatControl 'RptStudioWorkshopDialog').Current.NativeWindowHandle -ne $window.Current.NativeWindowHandle) { throw 'Save replaced the Workshop window.' }
    if ((Read-Report $file).Scripts | Where-Object Name -ceq 'ReviewLabel') { throw 'Saving a formula wrote the document before File Save.' }
    Set-WorkshopValue 'RptStudioScriptText' ('Function (StringVar value)' + [Environment]::NewLine + '"Workshop " & value')
    InvokeFormat 'RptStudioScriptSave'
    Wait-For { (FormatControl 'RptStudioScriptStatus').Current.Name.Contains('Saved') } 'saved a second edit in the same Workshop' | Out-Null
    InvokeFormat 'RptStudioScriptClose'
    Wait-WorkshopClosed
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { (Read-Report $file).Scripts | Where-Object { $_.Name -ceq 'ReviewLabel' -and $_.Kind -ceq 'Custom function' } } 'saved custom function' | Out-Null
    Invoke-EditorButton 'RptStudioFormulaWorkshop'
    Set-WorkshopValue 'RptStudioScriptName' 'WorkshopCredit'
    Select-WorkshopItem 'RptStudioScriptSyntax' 'Basic'
    Select-WorkshopItem 'RptStudioScriptNulls' 'Default Values for Nulls'
    Set-WorkshopValue 'RptStudioScriptText' 'Formula = ('
    InvokeFormat 'RptStudioScriptCheck'
    Wait-For { (FormatControl 'RptStudioScriptStatus').Current.Name -match 'Line 1' } 'invalid draft diagnostic' | Out-Null
    Set-WorkshopValue 'RptStudioScriptText' 'Formula = placeholder'
    $sourceBox = FormatControl 'RptStudioScriptText'
    Select-FormulaPlaceholder $sourceBox
    Insert-FormulaComponent (FormatControl 'RptStudioFormulaFunctions') 'Custom functions' 'ReviewLabel' (FormatControl 'RptStudioFormulaInsert')
    Wait-For { $sourceBox.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -ceq 'Formula = ReviewLabel()' } 'custom function inserted at the selection' | Out-Null
    Set-WorkshopValue 'RptStudioScriptText' 'Formula = ReviewLabel("approved") & Left({customer.name},0)'
    InvokeFormat 'RptStudioScriptApply'
    Wait-WorkshopClosed
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved } 'undo formula creation' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved } 'redo formula creation' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { (Read-Report $file).Scripts | Where-Object { $_.Name -ceq 'WorkshopCredit' -and $_.Syntax -ceq 'Basic' -and $_.DefaultValuesForNulls } } 'saved Basic formula' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioFormulaWorkshop'
    Select-WorkshopItem 'RptStudioScriptList' '@BasicHello'
    Select-WorkshopItem 'RptStudioScriptSyntax' 'Crystal'
    Set-WorkshopValue 'RptStudioScriptText' 'placeholder & " " & ToText(Date(2024, 2, 29) + Time(13,45,7), "HH:mm:ss")'
    Select-FormulaPlaceholder (FormatControl 'RptStudioScriptText')
    Insert-FormulaComponent (FormatControl 'RptStudioFormulaReportFields') 'Formula fields' '@WorkshopCredit' (FormatControl 'RptStudioFormulaInsert')
    InvokeFormat 'RptStudioScriptApply'
    Wait-WorkshopClosed
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { (Read-Report $file).Scripts | Where-Object { $_.Name -ceq 'BasicHello' -and $_.Syntax -ceq 'Crystal' } } 'saved Crystal caller' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $field = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'DetName'
    (Editor-Control ('RptStudioCanvas' + $field.Id)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    InvokeFormat 'RptStudioFormatCondition_SuppressDuplicate'
    Set-WorkshopValue 'RptStudioPropertyFormulaText' '{customer.tier} = "A"'
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'return from duplicate suppression formula' | Out-Null
    Set-WorkshopValue 'RptStudioFormatValue_ToolTip' 'Customer information'
    InvokeFormat 'RptStudioFormatCondition_CanGrow'
    Select-WorkshopItem 'RptStudioPropertyFormulaSyntax' 'Basic'
    Set-WorkshopValue 'RptStudioPropertyFormulaText' 'Formula = {customer.tier} = "A"'
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'return from Can Grow formula' | Out-Null
    InvokeFormat 'RptStudioFormatCondition_KeepTogether'
    Select-WorkshopItem 'RptStudioPropertyFormulaSyntax' 'Crystal'
    Set-WorkshopValue 'RptStudioPropertyFormulaText' 'OnFirstRecord'
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'return from Keep Object Together formula' | Out-Null
    InvokeFormat 'RptStudioFormatCondition_ToolTip'
    Set-WorkshopValue 'RptStudioPropertyFormulaText' '"Customer " & CurrentFieldValue'
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'return from tooltip formula' | Out-Null
    (FormatControl 'RptStudioFormatTabHyperlink').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Select-WorkshopItem 'RptStudioFormatValue_HyperlinkType' 'A Website on the Internet'
    Set-WorkshopValue 'RptStudioFormatValue_Hyperlink' 'https://example.invalid/all'
    InvokeFormat 'RptStudioFormatCondition_Hyperlink'
    Select-WorkshopItem 'RptStudioPropertyFormulaSyntax' 'Basic'
    Set-WorkshopValue 'RptStudioPropertyFormulaText' 'Formula = "https://example.invalid/" & {customer.account_code}'
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'return from hyperlink formula' | Out-Null
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') } 'applied tooltip and link' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Close-Report $file
    Open-Report $file -Designer
    $field = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'DetName'
    if (($field.FormatRules | Where-Object Property -eq 'SuppressDuplicate').Formula -cne '{customer.tier} = "A"') { throw 'The duplicate condition did not reopen.' }
    if (($field.FormatRules | Where-Object Property -eq 'CanGrow').Syntax -cne 'Basic' -or
        ($field.FormatRules | Where-Object Property -eq 'KeepTogether').Formula -cne 'OnFirstRecord') { throw 'The conditional object layout did not reopen.' }
    if (($field.FormatRules | Where-Object Property -eq 'Hyperlink').Syntax -cne 'Basic') { throw 'The hyperlink formula did not reopen in Basic syntax.' }
    (Editor-Control ('RptStudioCanvas' + $field.Id)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    if ((FormatControl 'RptStudioFormatValue_ToolTip').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -cne 'Customer information') { throw 'Lost the saved tooltip.' }
    InvokeFormat 'RptStudioFormatCancel'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') } 'closed saved customer field format' | Out-Null
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'workshop print preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' '{"rows":[{"customer.name":null,"customer.tier":"Strategic","customer.credit_limit":90000}]}'
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Wait-For { (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value.Contains('Workshop approved 13:45:07') } 'printed Basic script through its Crystal caller' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio checked, applied, undid, redid, reopened and printed cross-dialect scripts.'

    function Set-WorkshopClock([string]$marker) {
        Invoke-EditorButton 'RptStudioFormulaWorkshop'
        Select-WorkshopItem 'RptStudioScriptList' '@BasicHello'
        Set-WorkshopValue 'RptStudioScriptText' ('Formula = "' + $marker + '" & ToText(ModificationDate + ModificationTime, "yyyyMMddHHmmss")')
        InvokeFormat 'RptStudioScriptApply'
        Wait-WorkshopClosed
    }
    function Read-WorkshopClock([string]$marker) {
        Invoke-EditorButton 'RptStudioPrintPreview'
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'saved clock preview' | Out-Null
        (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        Set-EditorValue 'RptStudioPrintInput' '{"rows":[{"customer.name":"Clock sample","customer.account_code":"Sample","customer.tier":"Retail","customer.credit_limit":90000}]}'
        Invoke-EditorButton 'RptStudioPrintApply'
        (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        $clock = Wait-For {
            $text = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
            if ($text.Contains('Sample') -and $text -cmatch ($marker + '(\d{14})')) { $Matches[1] }
        } 'clock in the printed formula'
        Invoke-EditorButton 'RptStudioPrintClose'
        [DateTime]::ParseExact($clock, 'yyyyMMddHHmmss', [Globalization.CultureInfo]::InvariantCulture)
    }
    $clockSource = Join-Path $temp 'Saved clock.rpt'
    $clockCopy = Join-Path $temp 'Saved clock copy.rpt'
    Copy-Item $template $clockSource
    Open-Report $clockSource -Designer
    Set-WorkshopClock 'K'
    if ((Read-WorkshopClock 'K').ToString('yyyyMMddHHmmss') -cne '20260724065921') { throw 'A dirty formula lost the native timestamp of BasicSyntax.rpt.' }
    $beforeSave = Get-Date
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved clock formula' | Out-Null
    $afterSave = Get-Date
    $firstClock = Read-WorkshopClock 'K'
    if ($firstClock -lt $beforeSave.AddSeconds(-1) -or $firstClock -gt $afterSave) { throw "File Save produced $firstClock." }
    $sourceHash = (Get-FileHash $clockSource).Hash
    Set-WorkshopClock 'C'
    if ((Read-WorkshopClock 'C') -ne $firstClock) { throw 'The second dirty edit changed the committed clock.' }
    $beforeCopy = Get-Date
    $ide.ActiveDocument.Save($clockCopy)
    Wait-For { Test-Path $clockCopy } 'saved clock copy' | Out-Null
    $afterCopy = Get-Date
    Close-Report $clockCopy
    Open-Report $clockCopy -Designer
    $copyClock = Read-WorkshopClock 'C'
    if ($copyClock -lt $beforeCopy.AddSeconds(-1) -or $copyClock -gt $afterCopy -or (Get-FileHash $clockSource).Hash -cne $sourceHash) { throw 'Save As did not preserve the source and date the copy.' }
    Close-Report $clockCopy
    Write-Host 'Installed Visual Studio printed the original and dirty clocks, then reopened the dated Save As copy.'

    $repeated = Join-Path $temp 'Repeated print formula.rpt'
    Copy-Item $template $repeated
    Open-Report $repeated -Designer
    $model = Read-Report $repeated
    $details = [array]::IndexOf($model.Sections.Name, 'Details')
    if ($details -lt 0) { throw 'Expected a detail section in the formula report.' }
    Select-FieldSource ('Formula ' + [char]0xB7 + ' @BasicHello')
    (Editor-Control ('RptStudioBand' + $details)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-For { !$ide.ActiveDocument.Saved } 'second placement of BasicHello' | Out-Null
    Invoke-EditorButton 'RptStudioFormulaWorkshop'
    Select-WorkshopItem 'RptStudioScriptList' '@BasicHello'
    Select-WorkshopItem 'RptStudioScriptSyntax' 'Basic'
    Set-WorkshopValue 'RptStudioScriptText' (('WhilePrintingRecords','Shared visits As Number','visits = visits + 1','Formula = "Tick" & ToText(visits,0)') -join [Environment]::NewLine)
    InvokeFormat 'RptStudioScriptApply'
    Wait-WorkshopClosed
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { @((Read-Report $repeated).Sections.Objects | Where-Object Binding -ceq '@BasicHello').Count -eq 2 } 'two saved formula placements' | Out-Null
    Close-Report $repeated
    Open-Report $repeated -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'repeated field preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' '{"rows":[{"customer.account_code":"AA01"},{"customer.account_code":"AA02"}]}'
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $text = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('AA02')) { $value }
    } 'two customer rows'
    if (([regex]::Matches($text, 'Tick\d+').Value -join ',') -cne 'Tick1,Tick1,Tick2,Tick2') { throw "Unexpected repeated formula output: $text" }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $repeated
    Write-Host 'Installed Visual Studio placed the same formula twice and printed one increment per record.'

    $shared = Join-Path $temp 'Shared invoices.rpt'
    $source = Split-Path $template
    Copy-Item (Join-Path $source 'SharedInvoices.rpt') $shared
    Open-Report $shared -Designer
    Invoke-EditorButton 'RptStudioFormulaWorkshop'
    Select-WorkshopItem 'RptStudioScriptList' '@SharedRead'
    Select-WorkshopItem 'RptStudioScriptSyntax' 'Basic'
    Set-WorkshopValue 'RptStudioScriptText' (('WhileReadingRecords','Shared acc As Number','Formula = acc') -join [Environment]::NewLine)
    InvokeFormat 'RptStudioScriptCheck'
    Wait-For { (FormatControl 'RptStudioScriptStatus').Current.Name -match 'shared variable can only be used while printing' } 'shared-variable evaluation time' | Out-Null
    Set-WorkshopValue 'RptStudioScriptText' (('WhilePrintingRecords','Shared acc As Number','Formula = acc + IIf(OnLastRecord, RecordNumber, 0)') -join [Environment]::NewLine)
    InvokeFormat 'RptStudioScriptApply'
    Wait-WorkshopClosed
    $label = (Read-Report $shared).Sections.Objects | Where-Object Name -ceq 'SharedReadLbl'
    (Editor-Control ('RptStudioCanvas' + $label.Id)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    InvokeFormat 'RptStudioFormatCondition_Suppress'
    Select-WorkshopItem 'RptStudioPropertyFormulaNulls' 'Default Values for Nulls' (FormatControl 'RptStudioPropertyFormulaNulls')
    $condition = FormatControl 'RptStudioPropertyFormulaText'
    $condition.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('WhilePrintingRecords; Shared NumberVar acc; acc >= 85 And Not PreviousIsNull(placeholder)')
    Select-FormulaPlaceholder $condition
    Insert-FormulaComponent (FormatControl 'RptStudioFormulaReportFields') 'customer' 'customer_id' (FormatControl 'RptStudioFormulaInsert')
    Wait-For { $condition.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value.Contains('PreviousIsNull({customer.customer_id})') } 'inserted conditional field' | Out-Null
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { -not (FindFormatControl 'RptStudioPropertyFormula') } 'close the shared Suppress formula' | Out-Null
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { -not (FindFormatControl 'RptStudioFormatEditor') } 'save the shared formatting condition' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { (Read-Report $shared).Scripts | Where-Object { $_.Name -ceq 'SharedRead' -and $_.Syntax -ceq 'Basic' -and $_.Text.Contains('IIf(OnLastRecord, RecordNumber, 0)') } } 'saved shared formula' | Out-Null
    Close-Report $shared
    Open-Report $shared -Designer
    # A new formatting formula can shift the following native placement records.
    $label = (Read-Report $shared).Sections.Objects | Where-Object Name -ceq 'SharedReadLbl'
    (Editor-Control ('RptStudioCanvas' + $label.Id)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    InvokeFormat 'RptStudioFormatCondition_Suppress'
    $choice = (FormatControl 'RptStudioPropertyFormulaNulls').GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
    if ($choice.Count -ne 1 -or $choice[0].Current.Name -cne 'Default Values for Nulls') { throw 'Reopened condition lost its null treatment.' }
    InvokeFormat 'RptStudioPropertyFormulaCancel'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'close conditional draft' | Out-Null
    InvokeFormat 'RptStudioFormatCancel'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') } 'close Format Editor' | Out-Null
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
