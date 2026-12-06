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
    Invoke-DesignerHistory 'Edit.Undo' $nodeId
    Wait-For { $ide.ActiveDocument.Saved } 'undo restored original print date' | Out-Null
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
    Select-ClockMode 'RptStudioCurrentPrintDate'
    InvokeFormat 'RptStudioPrintDateOK'
    Wait-For { !(FindFormatControl 'RptStudioPrintDateAndTime') -and !$ide.ActiveDocument.Saved } 'accepted local date and time' | Out-Null
    SaveCanvas
    if (!(Read-Report $file).PrintDateAndTime.Current) { throw 'The saved report still uses a fixed date.' }
    Close-Report $file
    Write-Host 'Verified the owned Set Print Date and Time dialog, both modes, Cancel, Undo/Redo, and save and reopen.'
}
