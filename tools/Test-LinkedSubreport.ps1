function Assert-SubreportNamePage([string]$text, [string]$title, [bool]$childRows) {
    $columns = 'Customer ID Customer Name Customer Email Country'
    $expected = @('Customers List', "$columns City", '1 ParentA CityA', $title, $columns)
    if ($childRows) { $expected += '11 LineOne', '12 LineTwo', '2', 'Customer ID', '13', '1' }
    else { $expected += '0', 'Customer ID', '0' }
    $expected += '2 ParentB CityB', $title, $columns, '0', 'Customer ID', '0'
    $lines = @($text -split '\r?\n' | ForEach-Object { ($_.Trim() -replace '\s+', ' ') } | Where-Object { $_ })
    if (($lines -join "`n") -cne ($expected -join "`n")) {
        throw "Unexpected rows, heading or clipping in a subreport placement: $text"
    }
}

function Test-LinkedSubreport([string]$template, [string]$dataFile, [switch]$CollidingNames, [string]$LinkSources) {
    $file = Join-Path $temp ([IO.Path]::GetFileName($template))
    $firstName, $secondName, $title = if ($CollidingNames) { 'By-Map', 'By_Map', 'VS lines' } else { 'ByName', 'ByCity', 'Order lines' }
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
    Open-LinkedChild $firstName
    Wait-For { Find-Label 'Customers List' } 'original child heading' | Out-Null
    Set-EditorValue 'RptStudioLabelText' $title
    Wait-For { !$ide.ActiveDocument.Saved } 'edited child heading' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved shared child' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $model = Read-Report $file
    $childHeading = $model.Subreports[0].Layout.Sections.Objects | Where-Object Name -ceq 'Text1'
    Select-ReportObject ($model.Sections.Objects | Where-Object Name -ceq 'Text1')
    Wait-For { Find-Label 'Customers List' } 'unchanged parent heading' | Out-Null
    Open-LinkedChild $secondName
    Wait-For { Find-Label $title } 'saved heading in the second placement' | Out-Null

    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of \d+$' } 'initial linked-subreport preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $inputJson = Get-Content $dataFile -Raw
    if ($CollidingNames) {
        $parentOnly = @{ rows = ($inputJson | ConvertFrom-Json).rows } | ConvertTo-Json -Depth 10
        Set-EditorValue 'RptStudioPrintInput' $parentOnly
        Invoke-EditorButton 'RptStudioPrintApply'
        $empty = Wait-For {
            $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
            if ($value.Contains('ParentB')) { return $value }
        } 'two empty child placements for each parent'
        Assert-SubreportNamePage $empty $title $false
    }
    Set-EditorValue 'RptStudioPrintInput' $inputJson
    Invoke-EditorButton 'RptStudioPrintApply'
    $pageText = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('LineTwo')) { return $value }
    } 'linked orders on the printed page'
    if ((Editor-Control 'RptStudioPrintPosition').Current.Name -ne 'Page 1 of 1') { throw 'Unexpected number of printed pages.' }
    if ($CollidingNames) {
        Assert-SubreportNamePage $pageText $title $true
    } else {
        $sections = $pageText -csplit 'Order lines'
        $counts = [regex]::Matches($pageText, '(?m)^[ \t]*(\d+)[ \t]*\r?$') | ForEach-Object { $_.Groups[1].Value }
        if ($sections.Count -ne 5 -or
            $sections[0] -cnotmatch 'ParentA' -or $sections[1] -cnotmatch '(?s)LineOne.*LineTwo' -or
            $sections[2] -cnotmatch '(?s)LineAlt.*ParentB' -or ($sections[3..4] -join ' ') -cmatch 'LineOne|LineTwo|LineAlt' -or
            $pageText -cmatch 'Orphan' -or ($counts -join ',') -ne '2,1,0,0') {
            throw "Wrong child rows or counts in the linked placements: $pageText"
        }
    }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{ 1 = $pageText }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Verified both placements of one saved subreport, four independent counts and the exported PDF in Visual Studio.'
    if ($CollidingNames) { return }

    $changedFile = Join-Path $temp 'Changed link.rpt'
    Copy-Item -LiteralPath $file -Destination $changedFile
    Open-Report $changedFile -Designer
    $byName = $model.Sections.Objects | Where-Object Name -ceq 'ByName'
    $byCity = $model.Sections.Objects | Where-Object Name -ceq 'ByCity'
    $name = 'CReport_Models_Customer.CustomerName'
    $city = 'CReport_Models_Customer.CustomerCity'
    function Open-LinkDialog($placement) {
        Select-ReportObject $placement
        Invoke-EditorButton 'RptStudioOpenSubreportLinks'
        $null = FormatControl 'RptStudioSubreportLinks'
    }
    function Close-LinkDialog([string]$id) {
        InvokeFormat $id
        Wait-For { !(FindFormatControl 'RptStudioSubreportLinks') } 'closed Subreport Links' | Out-Null
    }
    function Choose-LinkField([string]$source) {
        $list = FormatControl 'RptStudioLinkSource'
        $query = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$source)
        $item = Wait-For { $list.FindFirst([Windows.Automation.TreeScope]::Children,$query) } "parent field $source"
        $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        InvokeFormat 'RptStudioApplyLink'
    }
    function Assert-LinkSource($placement, $expected) {
        Open-LinkDialog $placement
        $list = FormatControl 'RptStudioLinkSource'
        $selection = $list.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
        $actual = @($selection | ForEach-Object { $_.Current.Name }) -join ', '
        if ($actual -cne $expected -or (FormatControl 'RptStudioApplyLink').Current.IsEnabled) { throw "Unexpected link '$actual' on $($placement.Name)" }
        Close-LinkDialog 'RptStudioLinksCancel'
    }
    function Set-LinkField($placement, [string]$source) {
        Open-LinkDialog $placement
        Choose-LinkField $source
        Close-LinkDialog 'RptStudioLinksOK'
    }
    Assert-LinkSource $byName $name
    Open-LinkDialog $byName
    Choose-LinkField $city
    Close-LinkDialog 'RptStudioLinksCancel'
    Assert-LinkSource $byName $name
    Set-LinkField $byName $city
    Wait-For { !$ide.ActiveDocument.Saved } 'changed native link' | Out-Null
    Wait-OutlineFocus 'keyboard focus back on the subreport after Subreport Links OK'
    Assert-LinkSource $byName $city
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    Wait-For { $ide.Commands.Item('Edit.Undo').IsAvailable } 'link undo' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Assert-LinkSource $byName $name
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    Wait-For { $ide.Commands.Item('Edit.Redo').IsAvailable } 'link redo' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Assert-LinkSource $byName $city
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved native link' | Out-Null
    Close-Report $changedFile
    Open-Report $changedFile -Designer
    Assert-LinkSource $byName $city
    Assert-LinkSource $byCity $city
    function Open-LinkPreview {
        Invoke-EditorButton 'RptStudioPrintPreview'
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq 'Page 1 of 1' } 'reopened report print preview' | Out-Null
        (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    }
    function Print-LinkRows([string]$json, [string]$expectedCounts, [string]$export) {
        Set-EditorValue 'RptStudioPrintInput' $json
        Invoke-EditorButton 'RptStudioPrintApply'
        $page = Wait-For {
            $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
            $counts = [regex]::Matches($value, '(?m)^[ \t]*(\d+)[ \t]*\r?$') | ForEach-Object { $_.Groups[1].Value }
            if (($counts -join ',') -eq $expectedCounts) { return $value }
        } "printed counts $expectedCounts"
        if ($page.Contains('Orphan')) { throw "Unexpected child row: $page" }
        $defaultPdf = [IO.Path]::ChangeExtension($changedFile, '.pdf')
        Assert-ExportedPages $defaultPdf @{ 1 = $page }
        Move-Item -LiteralPath $defaultPdf -Destination (Join-Path $temp $export)
        Invoke-EditorButton 'RptStudioPrintClose'
        return $page
    }
    function Assert-Unlinked {
        Open-LinkDialog $byName
        $list = FormatControl 'RptStudioLinkSource'
        $source = $list.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
        $apply = FormatControl 'RptStudioApplyLink'
        if ($source.Count -ne 0 -or $apply.Current.Name -cne 'Add link' -or $apply.Current.IsEnabled -or (FormatControl 'RptStudioRemoveLink').Current.IsEnabled) {
            throw 'Expected one unlinked child parameter with no source selected.'
        }
        Close-LinkDialog 'RptStudioLinksCancel'
    }
    Open-LinkPreview
    $changedPage = Print-LinkRows $inputJson '1,1,0,0' 'Rebound placement.pdf'
    if ([regex]::Matches($changedPage, 'LineAlt').Count -ne 2 -or $changedPage -cmatch 'LineOne|LineTwo') {
        throw "Unexpected rows after changing the subreport link: $changedPage"
    }
    Assert-LinkSource $byName $city
    Open-LinkDialog $byName
    InvokeFormat 'RptStudioRemoveLink'
    Close-LinkDialog 'RptStudioLinksOK'
    Assert-Unlinked
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    Wait-For { $ide.Commands.Item('Edit.Undo').IsAvailable } 'remove link undo' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Assert-LinkSource $byName $city
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    Wait-For { $ide.Commands.Item('Edit.Redo').IsAvailable } 'remove link redo' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Assert-Unlinked
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved removed link' | Out-Null
    Close-Report $changedFile
    Open-Report $changedFile -Designer
    Assert-Unlinked
    Open-LinkPreview
    Set-EditorValue 'RptStudioPrintInput' $inputJson
    Invoke-EditorButton 'RptStudioPrintApply'
    Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name.Contains("needs 'Child key'") } 'missing child parameter diagnostic' | Out-Null
    $explicit = $inputJson | ConvertFrom-Json
    $explicit | Add-Member -NotePropertyName 'subreportParameters' -NotePropertyValue @{ ByName = @{ 'Child key' = 'ParentA' } }
    Print-LinkRows ($explicit | ConvertTo-Json -Depth 10) '2,1,2,0' 'Explicit child parameter.pdf' | Out-Null
    Assert-Unlinked
    Set-LinkField $byName $name
    Assert-LinkSource $byName $name
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved added link' | Out-Null
    Close-Report $changedFile
    Open-Report $changedFile -Designer
    Assert-LinkSource $byName $name
    Assert-LinkSource $byCity $city
    Open-LinkPreview
    $restored = Print-LinkRows $inputJson '2,1,0,0' 'Restored placement.pdf'
    if ($restored -cne $pageText) { throw 'Restoring the link changed the original printed page.' }
    Close-Report $changedFile
    Write-Host 'Installed Visual Studio changed, removed and added a placement link, reopened each state and verified four exported PDFs including a scoped child parameter.'
    if (!$LinkSources) { return }

    $changedFile = Join-Path $temp 'Formula and parameter links.rpt'
    Copy-Item -LiteralPath $LinkSources -Destination $changedFile
    Open-Report $changedFile -Designer
    $model = Read-Report $changedFile
    $byName = $model.Sections.Objects | Where-Object Name -ceq 'ByName'
    $byCity = $model.Sections.Objects | Where-Object Name -ceq 'ByCity'
    $values = $inputJson | ConvertFrom-Json
    $values | Add-Member -NotePropertyName 'parameters' -NotePropertyValue @{ 'Report key' = 'ParentA' }
    $sourceData = $values | ConvertTo-Json -Depth 10
    $previous = $name
    foreach ($case in @(
        @{ Source = '@Placement city'; Counts = '1,1,0,0'; Pdf = 'Formula link.pdf' }
        @{ Source = '?Report key'; Counts = '2,1,2,0'; Pdf = 'Parameter link.pdf' }
    )) {
        Assert-LinkSource $byName $previous
        Set-LinkField $byName $case.Source
        Assert-LinkSource $byName $case.Source
        (Editor-Control 'RptStudioToolSelect').SetFocus()
        Wait-For { $ide.Commands.Item('Edit.Undo').IsAvailable } 'source change undo' | Out-Null
        $ide.ExecuteCommand('Edit.Undo')
        Assert-LinkSource $byName $previous
        (Editor-Control 'RptStudioToolSelect').SetFocus()
        Wait-For { $ide.Commands.Item('Edit.Redo').IsAvailable } 'source change redo' | Out-Null
        $ide.ExecuteCommand('Edit.Redo')
        Assert-LinkSource $byName $case.Source
        $ide.ExecuteCommand('File.SaveSelectedItems')
        Wait-For { $ide.ActiveDocument.Saved } 'saved source change' | Out-Null
        Close-Report $changedFile
        Open-Report $changedFile -Designer
        Assert-LinkSource $byName $case.Source
        Assert-LinkSource $byCity $city
        Open-LinkPreview
        if ($case.Source -ceq '?Report key') {
            Set-EditorValue 'RptStudioPrintInput' $inputJson
            Invoke-EditorButton 'RptStudioPrintApply'
            Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name.Contains("Supply the parent parameter 'Report key'") } 'missing parent parameter diagnostic' | Out-Null
        }
        Print-LinkRows $sourceData $case.Counts $case.Pdf | Out-Null
        $previous = $case.Source
    }
    Close-Report $changedFile
    Write-Host 'Installed Visual Studio saved, undid and reopened native formula and parameter subreport links and verified both exported PDFs.'

    $changedFile = Join-Path $temp 'Child selection fields.rpt'
    Copy-Item -LiteralPath $template -Destination $changedFile
    Open-Report $changedFile -Designer
    $inputModel = Read-Report $changedFile
    $byName = $inputModel.Sections.Objects | Where-Object Name -ceq 'ByName'
    $byCity = $inputModel.Sections.Objects | Where-Object Name -ceq 'ByCity'
    $country = 'CReport_Models_Customer.CustomerCountry'
    function Toggle-ChildSelection {
        (FormatControl 'RptStudioLinkFilter').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    }
    function Choose-ChildSelection([string]$source, [string]$controlId = 'RptStudioLinkSelectionField') {
        $control = FormatControl $controlId
        $drop = $control.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $drop.Expand()
        $query = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $source)
        $entry = Wait-For { $control.FindFirst([Windows.Automation.TreeScope]::Descendants, $query) } "child field $source"
        $entry.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if ($drop.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded) { $drop.Collapse() }
    }
    function Assert-ChildSelection($placement, [string]$source) {
        Open-LinkDialog $placement
        $enabled = (FormatControl 'RptStudioLinkFilter').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState
        if (($enabled -eq [Windows.Automation.ToggleState]::On) -ne [bool]$source) { throw 'Unexpected child selection state.' }
        if ($source) {
            $list = (FormatControl 'RptStudioLinkSelectionField').GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern)
            if ($list.Current.GetSelection()[0].Current.Name -cne $source) { throw 'Unexpected child selection field.' }
        }
        Close-LinkDialog 'RptStudioLinksCancel'
    }
    Open-LinkDialog $byName
    Toggle-ChildSelection
    Choose-ChildSelection $country
    InvokeFormat 'RptStudioRemoveLink'
    Choose-ChildSelection ('OrderLines.rpt ' + [char]0x2014 + ' ByCity') 'RptStudioLinkPlacement'
    InvokeFormat 'RptStudioRemoveLink'
    Choose-LinkField $city
    $filter = (FormatControl 'RptStudioLinkFilter').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($filter.Current.ToggleState -ne [Windows.Automation.ToggleState]::Off) { throw 'A removed filter was restored on re-adding a link.' }
    Close-LinkDialog 'RptStudioLinksCancel'
    Assert-ChildSelection $byName ''
    Open-LinkDialog $byName
    Toggle-ChildSelection
    Choose-ChildSelection $country
    Close-LinkDialog 'RptStudioLinksOK'
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    $ide.ExecuteCommand('Edit.Undo')
    Assert-ChildSelection $byCity ''
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    $ide.ExecuteCommand('Edit.Redo')
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved child selection' | Out-Null
    Close-Report $changedFile
    Open-Report $changedFile -Designer
    Assert-ChildSelection $byCity $country
    $values = $inputJson | ConvertFrom-Json
    $countries = 'ParentA','Elsewhere','CityA','Absent'
    for ($i = 0; $i -lt $countries.Count; $i++) {
        $values.subreports.OrderLines[$i] | Add-Member -NotePropertyName CustomerCountry -NotePropertyValue $countries[$i]
    }
    $withCountry = $values | ConvertTo-Json -Depth 10
    Open-LinkPreview
    $filtered = Print-LinkRows $withCountry '1,1,0,0' 'Child selection.pdf'
    if (!$filtered.Contains('LineOne') -or $filtered.Contains('LineTwo')) { throw 'The linked subreport printed the wrong rows.' }
    Open-LinkDialog $byCity
    Toggle-ChildSelection
    Close-LinkDialog 'RptStudioLinksOK'
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved cleared child selection' | Out-Null
    Close-Report $changedFile
    Open-Report $changedFile -Designer
    Assert-ChildSelection $byName ''
    Open-LinkPreview
    Print-LinkRows $withCountry '2,1,0,0' 'Cleared selection.pdf' | Out-Null
    Close-Report $changedFile
    Write-Host 'Installed Visual Studio canceled, saved, undid, redid, reopened and printed shared child selection fields.'
}
