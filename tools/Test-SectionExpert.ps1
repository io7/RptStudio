function Test-SectionExpert([string]$source, [switch]$Mouse) {
    $file = Join-Path $temp 'Section settings.rpt'
    Copy-Item -LiteralPath $source -Destination $file
    function Select-ExpertSection([string]$name) {
        $list = FormatControl 'RptStudioSectionList'
        $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $name
        $item = Wait-For { $list.FindFirst([Windows.Automation.TreeScope]::Children, $query) } "section list item $name"
        $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    function Open-Expert {
        $band = Editor-Control 'RptStudioBand2'
        if ($Mouse) {
            $rect = $band.Current.BoundingRectangle
            [RptCanvasMouse]::Position(([int]$rect.Left + 2), ([int]$rect.Top + 2), $process.Id)
            [RptCanvasMouse]::Button(8)
            [RptCanvasMouse]::Button(16)
            $menu = FormatControl 'RptStudioObjectFormat'
            if ($menu.Current.Name -notmatch 'Section Expert') { throw "Wrong section command: $($menu.Current.Name)" }
            $menu.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        } else {
            $band.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        }
        $expert = FormatControl 'RptStudioFormatEditor'
        if ($expert.Current.Name -cne 'Section Expert') { throw 'The section did not open in the Section Expert.' }
    }
    function SectionFlag {
        (FormatControl 'RptStudioFormatValue_SuppressBlankSection').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    }
    Open-Report $file -Designer
    Open-Expert
    (SectionFlag).Toggle()
    Select-ExpertSection 'Report header'
    (FormatControl 'RptStudioFormatTabColor').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    (FormatControl 'RptStudioFormatValue_SectionBackColor').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('#395781')
    Select-ExpertSection 'Details'
    (FormatControl 'RptStudioFormatTabCommon').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    if ((SectionFlag).Current.ToggleState -ne 'On') { throw 'Switching sections lost the Details draft.' }
    InvokeFormat 'RptStudioFormatCondition_SectionSuppress'
    (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('{CReport_Models_Customer.CustomerName} = "Alder Cycles"')
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'accepted the section condition' | Out-Null
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') -and !$ide.ActiveDocument.Saved } 'accepted both sections' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Sections[0].BackColor -ceq '#395781' } 'saved section color' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Open-Expert
    if ((SectionFlag).Current.ToggleState -ne 'On') { throw 'The native blank-section setting did not reopen.' }
    InvokeFormat 'RptStudioFormatCancel'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') } 'closed the Section Expert' | Out-Null
    Close-Report $file
    Write-Host 'Visual Studio reopened the saved Section Expert changes and the native section color.'
}
