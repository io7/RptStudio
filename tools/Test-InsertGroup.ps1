function Test-InsertGroup([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Customer groups.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer

    function Order-Selected([string]$order) {
        (Editor-Control ('RptStudioOrder' + $order)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
    }
    function Select-Choice([string]$id, [string]$name) {
        $control = Editor-Control $id
        $drop = $control.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $drop.Expand()
        $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $name
        $item = Wait-For {
            $control.FindFirst([Windows.Automation.TreeScope]::Descendants, $query)
        } "$name in $id"
        $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if ($drop.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded) { $drop.Collapse() }
    }
    function Export-GroupPage([string]$text, [string]$name) {
        $defaultPdf = [IO.Path]::ChangeExtension($file, '.pdf')
        Assert-ExportedPages $defaultPdf @{ 1 = $text }
        # The next export uses the same real picker default. Keep each verified file separately.
        Move-Item -LiteralPath $defaultPdf -Destination (Join-Path $temp $name)
    }
    # This fixture starts with formula column headings. Add a native text label to exercise pending edits.
    (Editor-Control 'RptStudioToolText').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-EditorButton 'RptStudioBand0'
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like 'Text1 *' } 'inserted initial label' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Sections.Objects.Name -contains 'Text1' } 'saved initial label' | Out-Null
    $hash = (Get-FileHash $file).Hash
    $initial = Read-Report $file
    if ($initial.GroupFields -cnotcontains 'customer.tier' -or $initial.GroupSumFields -cnotcontains 'customer.credit_limit') {
        throw 'Expected group fields in the initial report.'
    }
    Invoke-EditorButton 'RptStudioToolGroup'
    Invoke-EditorButton 'RptStudioCancelGroup'
    if (!$ide.ActiveDocument.Saved) { throw 'Cancel made the original report dirty.' }
    $heading = $initial.Sections.Objects | Where-Object Name -ceq 'Text1'
    (Editor-Control ('RptStudioObject' + $heading.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Set-EditorValue 'RptStudioLabelText' 'Customers by tier'
    Invoke-EditorButton 'RptStudioToolGroup'
    Invoke-EditorButton 'RptStudioCancelGroup'
    if ($ide.ActiveDocument.Saved -or !(Find-Label 'Customers by tier')) { throw 'Cancel lost the pending label.' }

    Invoke-EditorButton 'RptStudioToolGroup'
    Select-Choice 'RptStudioNewGroupField' 'customer.tier'
    Select-Choice 'RptStudioNewGroupOrder' 'Ascending'
    Select-Choice 'RptStudioNewGroupSum' 'customer.credit_limit'
    Invoke-EditorButton 'RptStudioInsertGroup'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -ceq 'Group by customer.tier' -and (Order-Selected 'Ascending') } 'inserted group selected' | Out-Null
    if (!(Editor-Control 'RptStudioToolGroup').Current.IsEnabled) { throw 'The report should allow a nested group.' }
    (Editor-Control 'RptStudioOrderDescending').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { (Order-Selected 'Ascending') } 'undo order before insertion' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { (Editor-Control 'RptStudioToolGroup').Current.IsEnabled -and (Find-Label 'Customers by tier') } 'undo group with pending label' | Out-Null
    if ($ide.ActiveDocument.Saved -or (Get-FileHash $file).Hash -cne $hash) { throw 'Undo insertion wrote the file or cleared the pending label.' }
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'save earlier label edit' | Out-Null
    $labelOnly = Read-Report $file
    if ($labelOnly.Groups.Count -ne 0 -or $labelOnly.Sections.Objects.Text -cnotcontains 'Customers by tier') { throw 'Undo failed to isolate the earlier label.' }
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved -and (Order-Selected 'Ascending') } 'redo insertion after save' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved -and (Find-Label 'Customers by tier') } 'undo back to the saved label' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved -and (Order-Selected 'Ascending') } 'restore the group again' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved new group' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $layout = Read-Report $file
    if ($layout.Sections.Objects.Text -cnotcontains 'Customers by tier' -or $layout.Groups.Count -ne 1 -or
        $layout.Groups[0].Field -cne 'customer.tier' -or $layout.Groups[0].Order -cne 'Ascending' -or
        $layout.Sections[$layout.Groups[0].HeaderSection].Objects.Count -lt 1) { throw 'The saved native group or its header was lost.' }
    $group = Editor-Control ('RptStudioGroup' + $layout.Groups[0].Id)
    $group.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    if (!(Order-Selected 'Ascending')) { throw 'The reopened group inspector lost its order.' }
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'customer print preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $page = Wait-For {
        $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($value.Contains('Cedar')) { $value }
    } 'grouped customer names'
    $customerRows = @($page -split '\r?\n' | ForEach-Object { $_.Trim() } |
        Where-Object { $_ -cmatch '^(Key|Strategic|50\.00|75\.00)$|^(Alpha|Birch|Cedar)\s' } |
        ForEach-Object { ($_ -split '\s+')[0] })
    if ((Editor-Control 'RptStudioPrintPosition').Current.Name -cne 'Page 1 of 1' -or
        ($customerRows -join ',') -cne 'Key,Birch,50.00,Strategic,Alpha,Cedar,75.00') {
        throw "The new group printed incorrect headings, records or subtotals: $page"
    }
    Export-GroupPage $page 'Single customer group.pdf'
    Invoke-EditorButton 'RptStudioPrintClose'
    Invoke-EditorButton 'RptStudioToolGroup'
    Select-Choice 'RptStudioNewGroupField' 'customer.account_code'
    Select-Choice 'RptStudioNewGroupOrder' 'Descending'
    Select-Choice 'RptStudioNewGroupSum' 'customer.credit_limit'
    Invoke-EditorButton 'RptStudioInsertGroup'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -ceq 'Group by customer.account_code' } 'selected inner account group' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved } 'undo only the new inner group' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -ceq 'Group by customer.account_code' } 'restore inner account group' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved nested groups' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $nested = Read-Report $file
    if (($nested.Groups.Field -join ',') -cne 'customer.tier,customer.account_code' -or ($nested.Groups.Order -join ',') -cne 'Ascending,Descending') {
        throw 'The native groups reopened with incorrect levels or orders.'
    }
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'nested group preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $nestedText = Wait-For {
        $text = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($text.Contains('Birch')) { $text }
    } 'printed nested group members'
    if ($nestedText -cnotmatch '(?s)Key\s+B02\s+Birch.*?50\.00\s+50\.00\s+Strategic\s+C03\s+Cedar.*?-25\.00\s+A01\s+Alpha.*?100\.00\s+75\.00\s*$') {
        throw 'The inner and outer group subtotals did not match their customer records.'
    }
    Export-GroupPage $nestedText 'Nested customer groups.pdf'
    Invoke-EditorButton 'RptStudioPrintClose'
    (Editor-Control ('RptStudioGroup' + $nested.Groups[0].Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Select-Choice 'RptStudioSummaryFunction' 'Count'
    Select-Choice 'RptStudioSummaryField' 'customer.name'
    Invoke-EditorButton 'RptStudioAddSummary'
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -ceq 'Group by customer.tier' } 'added count to the outer group' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved } 'undo new count' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -ceq 'Group by customer.tier' } 'redo the count' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Sections.Objects.Name -contains 'GroupSummary1' } 'saved native count' | Out-Null
    Select-Choice 'RptStudioSummaryFunction' 'Average'
    Select-Choice 'RptStudioSummaryField' 'customer.credit_limit'
    Invoke-EditorButton 'RptStudioAddSummary'
    Wait-For { !$ide.ActiveDocument.Saved } 'added average to outer group' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Sections.Objects.Name -contains 'GroupSummary2' } 'saved native average' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'group summary preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
    Invoke-EditorButton 'RptStudioPrintApply'
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $summaryText = Wait-For {
        $text = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if ($text.Contains('Birch')) { $text }
    } 'printed rows with added summaries'
    if ($summaryText -cnotmatch '(?s)Key\s+B02\s+Birch.*?50\.00\s+50\.00\s+1(?:\.00)?\s+50\.00\s+Strategic\s+C03\s+Cedar.*?-25\.00\s+A01\s+Alpha.*?100\.00\s+75\.00\s+2(?:\.00)?\s+37\.50\s*$') {
        throw 'The exported outer group counts or averages do not match the three customers.'
    }
    Assert-ExportedPages (Join-Path $temp 'Customer group summaries.pdf') @{ 1 = $summaryText }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio reopened native groups and printed their sorted members, subtotals, counts and averages.'
}
