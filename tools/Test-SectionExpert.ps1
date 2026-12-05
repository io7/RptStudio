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
    (FormatControl 'RptStudioFormatTabPaging').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    InvokeFormat 'RptStudioFormatCondition_NewPageAfter'
    $pageRule = 'Not OnLastRecord'
    (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($pageRule)
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { !(FindFormatControl 'RptStudioPropertyFormula') } 'accepted the page break' | Out-Null
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') -and !$ide.ActiveDocument.Saved } 'accepted both sections' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Sections[0].BackColor -ceq '#395781' } 'saved section color' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Open-Expert
    if ((SectionFlag).Current.ToggleState -ne 'On') { throw 'The native blank-section setting did not reopen.' }
    (FormatControl 'RptStudioFormatTabPaging').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    InvokeFormat 'RptStudioFormatCondition_NewPageAfter'
    $actual = (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($actual -cne $pageRule) { throw 'The conditional page break did not reopen.' }
    InvokeFormat 'RptStudioPropertyFormulaCancel'
    InvokeFormat 'RptStudioFormatCancel'
    Wait-For { !(FindFormatControl 'RptStudioFormatEditor') } 'closed the Section Expert' | Out-Null
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' } 'initial section preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' '[{"CustomerName":"Alder Cycles"},{"CustomerName":"Pine Leaf"},{"CustomerName":"Cedar"}]'
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    function Read-SectionPage([string]$position, [string]$included, [string]$excluded) {
        Wait-For {
            $text = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
            if ((Editor-Control 'RptStudioPrintSave').Current.IsEnabled -and (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq $position -and
                $text.Contains($included) -and !$text.Contains($excluded) -and !$text.Contains('Alder Cycles')) { $text }
        } $position
    }
    $first = Read-SectionPage 'Page 1 of 2' 'Pine Leaf' 'Cedar'
    Invoke-EditorButton 'RptStudioPrintNext'
    $last = Read-SectionPage 'Page 2 of 2' 'Cedar' 'Pine Leaf'
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{1=$first;2=$last}
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Visual Studio reopened the Section Expert page-break formula and exported Pine Leaf and Cedar on separate pages.'
}
