function Test-LinkedSubreport([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Linked placements.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    $model = Read-Report $file
    $childHeading = $model.Subreports[0].Layout.Sections.Objects | Where-Object Name -ceq 'Text1'

    function Select-ReportObject($object) {
        (Editor-Control ('RptStudioObject' + $object.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    function Open-LinkedChild([string]$placementName) {
        Select-ReportObject ($model.Sections.Objects | Where-Object Name -ceq $placementName)
        Invoke-EditorButton 'RptStudioOpenSubreport'
        Select-ReportObject $childHeading
    }
    Open-LinkedChild 'ByName'
    Wait-For { Find-Label 'Customers List' } 'original child heading' | Out-Null
    Set-EditorValue 'RptStudioLabelText' 'Order lines'
    Wait-For { !$ide.ActiveDocument.Saved } 'edited child heading' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved shared child' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $model = Read-Report $file
    $childHeading = $model.Subreports[0].Layout.Sections.Objects | Where-Object Name -ceq 'Text1'
    Select-ReportObject ($model.Sections.Objects | Where-Object Name -ceq 'Text1')
    Wait-For { Find-Label 'Customers List' } 'unchanged parent heading' | Out-Null
    Open-LinkedChild 'ByCity'
    Wait-For { Find-Label 'Order lines' } 'saved heading in the second placement' | Out-Null

    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of \d+$' } 'initial linked-subreport preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $pageText = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value -cmatch 'ParentB') { return $value }
    } 'linked orders on the printed page'
    $sections = $pageText -csplit 'Order lines'
    $counts = [regex]::Matches($pageText, '(?m)^[ \t]*(\d+)[ \t]*\r?$') | ForEach-Object { $_.Groups[1].Value }
    if ((Editor-Control 'RptStudioPrintPosition').Current.Name -ne 'Page 1 of 1' -or $sections.Count -ne 5 -or
        $sections[0] -cnotmatch 'ParentA' -or $sections[1] -cnotmatch '(?s)LineOne.*LineTwo' -or
        $sections[2] -cnotmatch '(?s)LineAlt.*ParentB' -or ($sections[3..4] -join ' ') -cmatch 'LineOne|LineTwo|LineAlt' -or
        $pageText -cmatch 'Orphan' -or ($counts -join ',') -ne '2,1,0,0') {
        throw "Wrong child rows or counts in the linked placements: $pageText"
    }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{ 1 = $pageText }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Verified both placements of one saved subreport, four independent counts and the exported PDF in Visual Studio.'
}
