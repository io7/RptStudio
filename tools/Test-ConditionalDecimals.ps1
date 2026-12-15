function Test-ConditionalDecimals([string]$source) {
    $file = Join-Path $temp 'Customer decimal places.rpt'
    Copy-Item -LiteralPath $source -Destination $file
    $expression = 'If CurrentFieldValue < 0 Then 3 Else 1'
    $roundingExpression = 'If CurrentFieldValue < 0 Then 1 Else 0'
    $currencyTypeExpression = 'If CurrentFieldValue < 0 Then crFloatingCurrencySymbol Else crNoCurrencySymbol'
    $currencyPositionExpression = 'If CurrentFieldValue < 0 Then crTrailingCurrencyOutsideNegative Else crLeadingCurrencyOutsideNegative'
    $currencySymbolExpression = 'If CurrentFieldValue < 0 Then " kr" Else DefaultAttribute'
    $expectedStyles = @(
        'System Default Number Format',
        '-1,123.00',
        '-1123',
        '-1,123',
        '-1123.00',
        '-1123.0000',
        '-1,123.0000',
        '(1123)',
        '(1,123)',
        '(1123.00)',
        '(1,123.00)',
        '(1123.0000)',
        '(1,123.0000)'
    )
    $listItemCondition = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::ListItem)
    function Style-Items {
        @((FormatControl 'RptStudioFormatNumberStyle').FindAll([Windows.Automation.TreeScope]::Descendants, $listItemCondition))
    }
    function Select-Style([string]$label) {
        $item = Style-Items | Where-Object { $_.Current.Name -ceq $label } | Select-Object -First 1
        if (!$item) { throw "Number style choice not found: $label" }
        $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    function Selected-Style {
        $item = Style-Items | Where-Object { $_.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected } | Select-Object -First 1
        if ($item) { return $item.Current.Name }
    }
    function Read-Sample {
        (FormatControl 'RptStudioFormatNumberSample').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    }
    function Open-FormatDialog([string]$objectName = 'DetCreditLimit') {
        $field = (Read-Report $file).Sections.Objects | Where-Object Name -ceq $objectName
        $node = Editor-Control ('RptStudioObject' + $field.Id)
        $node.SetFocus()
        Wait-For { $node.Current.HasKeyboardFocus } "$objectName in outline" | Out-Null
        PressKey 0x5D $node
        $command = Wait-For { Find-ThreadControl 'RptStudioObjectFormat' } 'Format Object context command'
        $command.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        FormatControl 'RptStudioFormatEditor' | Out-Null
    }
    function Open-NumberStyle {
        Open-FormatDialog 'DetCreditLimit'
        if (!(FormatControl 'RptStudioFormatTabNumber').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
            throw 'Numeric Format Editor must open on the Number tab by default.'
        }
        InvokeFormat 'RptStudioFormatNumberCustomize'
        $dialog = FormatControl 'RptStudioNumberCustomStyle'
        if ($dialog.Current.Name -cne 'Custom Style' -or ![RptStudioTestAutomation]::HasDisabledOwner($dialog.Current.NativeWindowHandle)) {
            throw 'The number style must be an owned modal.'
        }
    }
    function Enter-DecimalFormula {
        $btn = FormatControl 'RptStudioFormatCondition_DecimalPlaces'
        if ($btn.Current.Name -cne 'Add Decimals formula') { throw "Unexpected Decimals formula button label: $($btn.Current.Name)" }
        InvokeFormat 'RptStudioFormatCondition_DecimalPlaces'
        (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($expression)
        InvokeFormat 'RptStudioPropertyFormulaCheck'
        Wait-For { (FormatControl 'RptStudioPropertyFormulaStatus').Current.Name -eq 'Formula checked.' } 'valid decimal formula' | Out-Null
        InvokeFormat 'RptStudioPropertyFormulaOK'
        Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'return from decimal formula' | Out-Null
        $after = FormatControl 'RptStudioFormatCondition_DecimalPlaces'
        if ($after.Current.Name -cne 'Edit Decimals formula') { throw "Unexpected active Decimals formula label: $($after.Current.Name)" }
        $rbtn = FormatControl 'RptStudioFormatCondition_Rounding'
        if ($rbtn.Current.Name -cne 'Add Rounding formula') { throw "Unexpected Rounding formula button label: $($rbtn.Current.Name)" }
        InvokeFormat 'RptStudioFormatCondition_Rounding'
        (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($roundingExpression)
        InvokeFormat 'RptStudioPropertyFormulaCheck'
        Wait-For { (FormatControl 'RptStudioPropertyFormulaStatus').Current.Name -eq 'Formula checked.' } 'valid rounding formula' | Out-Null
        InvokeFormat 'RptStudioPropertyFormulaOK'
        Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'return from rounding formula' | Out-Null
        $rafter = FormatControl 'RptStudioFormatCondition_Rounding'
        if ($rafter.Current.Name -cne 'Edit Rounding formula') { throw "Unexpected active Rounding formula label: $($rafter.Current.Name)" }
        $tbtn = FormatControl 'RptStudioFormatCondition_CurrencySymbolType'
        if ($tbtn.Current.Name -cne 'Add Currency symbol type formula') { throw "Unexpected Currency symbol type formula button label: $($tbtn.Current.Name)" }
        InvokeFormat 'RptStudioFormatCondition_CurrencySymbolType'
        (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($currencyTypeExpression)
        InvokeFormat 'RptStudioPropertyFormulaCheck'
        Wait-For { (FormatControl 'RptStudioPropertyFormulaStatus').Current.Name -eq 'Formula checked.' } 'valid currency symbol type formula' | Out-Null
        InvokeFormat 'RptStudioPropertyFormulaOK'
        Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'return from currency symbol type formula' | Out-Null
        $tafter = FormatControl 'RptStudioFormatCondition_CurrencySymbolType'
        if ($tafter.Current.Name -cne 'Edit Currency symbol type formula') { throw "Unexpected active Currency symbol type formula label: $($tafter.Current.Name)" }
        $pbtn = FormatControl 'RptStudioFormatCondition_CurrencyPosition'
        if ($pbtn.Current.Name -cne 'Add Currency symbol position formula') { throw "Unexpected Currency symbol position formula button label: $($pbtn.Current.Name)" }
        InvokeFormat 'RptStudioFormatCondition_CurrencyPosition'
        (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($currencyPositionExpression)
        InvokeFormat 'RptStudioPropertyFormulaCheck'
        Wait-For { (FormatControl 'RptStudioPropertyFormulaStatus').Current.Name -eq 'Formula checked.' } 'valid currency symbol position formula' | Out-Null
        InvokeFormat 'RptStudioPropertyFormulaOK'
        Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'return from currency symbol position formula' | Out-Null
        $pafter = FormatControl 'RptStudioFormatCondition_CurrencyPosition'
        if ($pafter.Current.Name -cne 'Edit Currency symbol position formula') { throw "Unexpected active Currency symbol position formula label: $($pafter.Current.Name)" }
        $sbtn = FormatControl 'RptStudioFormatCondition_CurrencySymbol'
        if ($sbtn.Current.Name -cne 'Add Currency symbol formula') { throw "Unexpected Currency symbol formula button label: $($sbtn.Current.Name)" }
        InvokeFormat 'RptStudioFormatCondition_CurrencySymbol'
        (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($currencySymbolExpression)
        InvokeFormat 'RptStudioPropertyFormulaCheck'
        Wait-For { (FormatControl 'RptStudioPropertyFormulaStatus').Current.Name -eq 'Formula checked.' } 'valid currency symbol formula' | Out-Null
        InvokeFormat 'RptStudioPropertyFormulaOK'
        Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'return from currency symbol formula' | Out-Null
        $safter = FormatControl 'RptStudioFormatCondition_CurrencySymbol'
        if ($safter.Current.Name -cne 'Edit Currency symbol formula') { throw "Unexpected active Currency symbol formula label: $($safter.Current.Name)" }
    }

    Open-Report $file -Designer

    # Non-numeric field opens on Common without a Number style list.
    Open-FormatDialog 'DetName'
    if (!(FormatControl 'RptStudioFormatTabCommon').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
        throw 'Non-numeric Format Editor must keep Common as the default tab.'
    }
    if (FindFormatControl 'RptStudioFormatNumberStyle') { throw 'Non-numeric field must not expose Number style picker.' }
    InvokeFormat 'RptStudioFormatCancel'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') } 'closed text field Format Editor' | Out-Null

    # Numeric field opens on Number with exact 13 native styles, live sample, and no-op Customize -> OK.
    Open-FormatDialog 'DetCreditLimit'
    if (!(FormatControl 'RptStudioFormatTabNumber').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
        throw 'Numeric Format Editor did not open on Number tab.'
    }
    $actualStyles = @(Style-Items | ForEach-Object { $_.Current.Name })
    if (($actualStyles -join '|') -cne ($expectedStyles -join '|')) {
        throw "Unexpected Number style list: $($actualStyles -join ', ')"
    }
    if ((Selected-Style) -cne 'System Default Number Format') { throw 'Expected System Default Number Format initially.' }
    if ((Read-Sample) -cne '-55,555.56') { throw "Unexpected initial sample: $(Read-Sample)" }
    InvokeFormat 'RptStudioFormatNumberCustomize'
    FormatControl 'RptStudioNumberCustomStyle' | Out-Null
    InvokeFormat 'RptStudioNumberCustomStyleOK'
    Wait-For { !(FindFormatControl 'RptStudioNumberCustomStyle') } 'accepted unchanged Custom Style' | Out-Null
    if ((Selected-Style) -cne 'System Default Number Format') { throw 'Unchanged Custom Style OK must keep System Default selected.' }
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') -and $ide.ActiveDocument.Saved } 'no-op Customize OK kept report clean' | Out-Null

    # Non-default preset updates sample live and honors Cancel cleanly.
    Open-FormatDialog 'DetCreditLimit'
    Select-Style '(1,123.0000)'
    if ((Read-Sample) -cne '(55,555.5556)') { throw "Unexpected preset sample: $(Read-Sample)" }
    InvokeFormat 'RptStudioFormatCancel'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') -and $ide.ActiveDocument.Saved } 'preset Cancel kept report clean' | Out-Null

    # Conditional Decimals formula: inner Cancel, accept -> Custom Style, save, reopen.
    Open-NumberStyle
    Enter-DecimalFormula
    InvokeFormat 'RptStudioNumberCustomStyleCancel'
    Wait-For { !(FindFormatControl 'RptStudioNumberCustomStyle') } 'cancelled Custom Style' | Out-Null
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') -and $ide.ActiveDocument.Saved } 'inner Cancel kept report clean' | Out-Null
    Open-NumberStyle
    Enter-DecimalFormula
    InvokeFormat 'RptStudioNumberCustomStyleOK'
    Wait-For { !(FindFormatControl 'RptStudioNumberCustomStyle') } 'accepted Custom Style' | Out-Null
    if ((Selected-Style) -cne 'Custom Style') { throw 'Conditional formula must select 14th Custom Style entry.' }
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') -and !$ide.ActiveDocument.Saved } 'accepted decimal formula' | Out-Null
    Wait-OutlineFocus 'keyboard focus back on the field after Format Object OK'
    SaveCanvas
    Close-Report $file
    Open-Report $file -Designer
    Open-FormatDialog 'DetCreditLimit'
    if ((Selected-Style) -cne 'Custom Style') { throw 'Saved conditional precision did not reopen as Custom Style.' }
    InvokeFormat 'RptStudioFormatNumberCustomize'
    FormatControl 'RptStudioNumberCustomStyle' | Out-Null
    InvokeFormat 'RptStudioFormatCondition_DecimalPlaces'
    $reopened = (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($reopened -cne $expression) { throw 'The saved conditional precision did not reopen in the numeric Format Editor.' }
    InvokeFormat 'RptStudioPropertyFormulaCancel'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'closed saved decimal formula' | Out-Null
    InvokeFormat 'RptStudioFormatCondition_Rounding'
    $reopenedRounding = (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($reopenedRounding -cne $roundingExpression) { throw 'The saved conditional rounding did not reopen in the numeric Format Editor.' }
    InvokeFormat 'RptStudioPropertyFormulaCancel'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'closed saved rounding formula' | Out-Null
    InvokeFormat 'RptStudioFormatCondition_CurrencySymbolType'
    $reopenedType = (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($reopenedType -cne $currencyTypeExpression) { throw 'The saved conditional currency symbol type did not reopen in the numeric Format Editor.' }
    InvokeFormat 'RptStudioPropertyFormulaCancel'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'closed saved currency symbol type formula' | Out-Null
    InvokeFormat 'RptStudioFormatCondition_CurrencyPosition'
    $reopenedPos = (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($reopenedPos -cne $currencyPositionExpression) { throw 'The saved conditional currency symbol position did not reopen in the numeric Format Editor.' }
    InvokeFormat 'RptStudioPropertyFormulaCancel'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'closed saved currency symbol position formula' | Out-Null
    InvokeFormat 'RptStudioFormatCondition_CurrencySymbol'
    $reopenedSymbol = (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($reopenedSymbol -cne $currencySymbolExpression) { throw 'The saved conditional currency symbol did not reopen in the numeric Format Editor.' }
    InvokeFormat 'RptStudioPropertyFormulaCancel'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'closed saved currency symbol formula' | Out-Null
    InvokeFormat 'RptStudioNumberCustomStyleCancel'
    Wait-For { !(FindFormatControl 'RptStudioNumberCustomStyle') } 'closed saved style' | Out-Null

    # Preset transition over conditional formula warns on outer OK; Cancel keeps dialog open, OK replaces and roundtrips.
    Select-Style '(1,123.0000)'
    if ((Read-Sample) -cne '(55,555.5556)') { throw "Unexpected preset transition sample: $(Read-Sample)" }
    InvokeFormat 'RptStudioFormatOK'
    $warn = FormatControl 'RptStudioFormatWarning'
    if ($warn.Current.Name -cne 'Warning!' -or ![RptStudioTestAutomation]::HasDisabledOwner($warn.Current.NativeWindowHandle)) {
        throw 'Formula deletion warning must be an owned modal titled Warning!.'
    }
    $warnText = (FormatControl 'RptStudioFormatWarningMessage').Current.Name
    if ($warnText -cne 'A new format without formulas was selected.  This will delete your previous formulas.') {
        throw "Unexpected warning text: $warnText"
    }
    InvokeFormat 'RptStudioFormatWarningCancel'
    Wait-For { !(FindFormatControl 'RptStudioFormatWarning') } 'cancelled formula warning' | Out-Null
    if (!(FindFormatControl 'RptStudioFormatEditor') -or (Selected-Style) -cne '(1,123.0000)') {
        throw 'Cancelling the warning must keep Format Editor open with the selected preset.'
    }
    InvokeFormat 'RptStudioFormatOK'
    FormatControl 'RptStudioFormatWarning' | Out-Null
    InvokeFormat 'RptStudioFormatWarningOK'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') -and !$ide.ActiveDocument.Saved } 'accepted preset replacement' | Out-Null
    SaveCanvas
    Close-Report $file
    Open-Report $file -Designer
    Open-FormatDialog 'DetCreditLimit'
    if ((Selected-Style) -cne '(1,123.0000)') { throw 'Reopened preset did not stay selected.' }
    if ((Read-Sample) -cne '(55,555.5556)') { throw "Unexpected reopened preset sample: $(Read-Sample)" }
    InvokeFormat 'RptStudioFormatNumberCustomize'
    FormatControl 'RptStudioNumberCustomStyle' | Out-Null
    $clearedBtn = FormatControl 'RptStudioFormatCondition_DecimalPlaces'
    if ($clearedBtn.Current.Name -cne 'Add Decimals formula') { throw 'Preset replacement did not remove the previous formula.' }
    $clearedRoundBtn = FormatControl 'RptStudioFormatCondition_Rounding'
    if ($clearedRoundBtn.Current.Name -cne 'Add Rounding formula') { throw 'Preset replacement did not remove the previous rounding formula.' }
    $clearedTypeBtn = FormatControl 'RptStudioFormatCondition_CurrencySymbolType'
    if ($clearedTypeBtn.Current.Name -cne 'Add Currency symbol type formula') { throw 'Preset replacement did not remove the previous currency symbol type formula.' }
    $clearedPosBtn = FormatControl 'RptStudioFormatCondition_CurrencyPosition'
    if ($clearedPosBtn.Current.Name -cne 'Add Currency symbol position formula') { throw 'Preset replacement did not remove the previous currency symbol position formula.' }
    $clearedSymbolBtn = FormatControl 'RptStudioFormatCondition_CurrencySymbol'
    if ($clearedSymbolBtn.Current.Name -cne 'Add Currency symbol formula') { throw 'Preset replacement did not remove the previous currency symbol formula.' }
    InvokeFormat 'RptStudioNumberCustomStyleCancel'
    Wait-For { !(FindFormatControl 'RptStudioNumberCustomStyle') } 'closed reopened style' | Out-Null
    InvokeFormat 'RptStudioFormatCancel'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') } 'closed reopened format' | Out-Null
    Close-Report $file
    Write-Host 'Verified Number default tab, 13 native styles, no-op Customize, non-default sample, conditional Decimals, Warning Cancel/OK, Save and Reopen.'
}
