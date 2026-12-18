function Test-PrintDateAndTime([string]$source) {
    $file = Join-Path $temp 'Report print date.rpt'
    Copy-Item -LiteralPath $source -Destination $file
    $label = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'Text1' | Select-Object -First 1
    $nodeId = 'RptStudioObject' + $label.Id
    function Open-ClockDialog {
        $node = Editor-Control $nodeId
        $node.SetFocus()
        Wait-For { $node.Current.HasKeyboardFocus } 'focused report object' | Out-Null
        PressKey 0x5D $node
        $menu = Wait-For { Find-ThreadControl 'RptStudioReportMenu' } 'Report context submenu'
        $menu.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        $command = Wait-For { Find-ThreadControl 'RptStudioSetPrintDateAndTime' } 'Set Print Date and Time command'
        $command.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $dialog = FormatControl 'RptStudioPrintDateAndTime'
        if ($dialog.Current.Name -cne 'Set Print Date and Time' -or
            ![RptStudioTestAutomation]::HasDisabledOwner($dialog.Current.NativeWindowHandle)) {
            throw 'Set Print Date and Time must open as an owned modal.'
        }
    }
    function Select-ClockMode([string]$id) {
        (FormatControl $id).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    Open-Report $file -Designer
    Open-ClockDialog
    Select-ClockMode 'RptStudioCurrentPrintDate'
    if ((FormatControl 'RptStudioPrintDate').Current.IsEnabled -or (FormatControl 'RptStudioPrintTime').Current.IsEnabled) {
        throw 'The date and time controls should be disabled while using today.'
    }
    Select-ClockMode 'RptStudioOtherPrintDate'
    InvokeFormat 'RptStudioPrintDateCancel'
    Wait-For { !(FindFormatControl 'RptStudioPrintDateAndTime') -and $ide.ActiveDocument.Saved } 'cancel kept original report' | Out-Null
    Open-ClockDialog
    Select-ClockMode 'RptStudioOtherPrintDate'
    $day = [datetime]::new(2000, 2, 29)
    (FormatControl 'RptStudioPrintDate').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($day.ToShortDateString())
    (FormatControl 'RptStudioPrintTime').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('23:59:58')
    InvokeFormat 'RptStudioPrintDateOK'
    Wait-For { !(FindFormatControl 'RptStudioPrintDateAndTime') -and !$ide.ActiveDocument.Saved } 'accepted the fixed print clock' | Out-Null
    Wait-OutlineFocus 'keyboard focus back on the heading after changing the print clock' $nodeId
    Invoke-DesignerHistory 'Edit.Undo' $nodeId
    Wait-For { $ide.ActiveDocument.Saved } 'undo restored original print date' | Out-Null
    Open-ClockDialog
    if (!(FormatControl 'RptStudioCurrentPrintDate').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
        throw 'Undo did not restore the original print date mode.'
    }
    InvokeFormat 'RptStudioPrintDateCancel'
    Wait-For { !(FindFormatControl 'RptStudioPrintDateAndTime') } 'closed the restored date setting' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $nodeId
    SaveCanvas
    $saved = (Read-Report $file).PrintDateAndTime
    if ($saved.Current -or $saved.Date -cne '2000-02-29' -or $saved.Time -cne '23:59:58') {
        throw 'The native saved report has the wrong print date or time.'
    }
    Close-Report $file
    Open-Report $file -Designer
    Open-ClockDialog
    if (!(FormatControl 'RptStudioOtherPrintDate').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected -or
        (FormatControl 'RptStudioPrintTime').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -cne '23:59:58') {
        throw 'The saved print clock did not reopen in the dialog.'
    }
    InvokeFormat 'RptStudioPrintDateOK'
    Wait-For { !(FindFormatControl 'RptStudioPrintDateAndTime') -and $ide.ActiveDocument.Saved } 'accepting an unchanged calendar date kept the file clean' | Out-Null
    Wait-OutlineFocus 'keyboard focus back on the heading after accepting the saved clock' $nodeId
    Open-ClockDialog
    $picker = FormatControl 'RptStudioPrintDate'
    $edits = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)
    $dateEntry = $picker.FindFirst([Windows.Automation.TreeScope]::Descendants, $edits)
    if (!$dateEntry) { throw 'The calendar date text entry is missing.' }
    $dateEntry.SetFocus()
    $dateEntry.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue(([datetime]::new(1600,12,31)).ToShortDateString())
    InvokeFormat 'RptStudioPrintDateOK'
    Wait-For { (FormatControl 'RptStudioPrintDateStatus').Current.Name -ceq 'Choose a date in 1601 or later.' } 'minimum print date validation' | Out-Null
    if (!$ide.ActiveDocument.Saved) { throw 'The rejected date changed the report.' }
    $dateEntry.SetFocus()
    $dateEntry.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue(([datetime]::new(2000,3,4)).ToShortDateString())
    PressKey 0x0D $dateEntry
    if (FindFormatControl 'RptStudioPrintDateAndTime') { InvokeFormat 'RptStudioPrintDateOK' }
    Wait-For { !(FindFormatControl 'RptStudioPrintDateAndTime') -and !$ide.ActiveDocument.Saved } 'entered an ambiguous day and month' | Out-Null
    SaveCanvas
    if ((Read-Report $file).PrintDateAndTime.Date -cne '2000-03-04') { throw 'The calendar changed 4 March into a different date.' }
    Open-ClockDialog
    Select-ClockMode 'RptStudioCurrentPrintDate'
    InvokeFormat 'RptStudioPrintDateOK'
    Wait-For { !(FindFormatControl 'RptStudioPrintDateAndTime') -and !$ide.ActiveDocument.Saved } 'accepted local date and time' | Out-Null
    SaveCanvas
    if (!(Read-Report $file).PrintDateAndTime.Current) { throw 'The saved report still uses a fixed date.' }
    Close-Report $file
    Write-Host 'Verified the owned Set Print Date and Time dialog, both modes, Cancel, Undo/Redo, and save and reopen.'
}
