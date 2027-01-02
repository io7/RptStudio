function Select-GroupChoice([string]$id, [string]$name) {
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

# The group names, customers and subtotals of a printed page in print order. Every amount on a line of
# its own counts, so that a wrong or extra total shows up in the result.
function Get-CustomerRows([string]$page) {
    @($page -split '\r?\n' | ForEach-Object { $_.Trim() } |
        Where-Object { $_ -cmatch '^(Key|Strategic|-?\d+\.\d\d)$|^(Alpha|Birch|Cedar)\s' } |
        ForEach-Object { ($_ -split '\s+')[0] }) -join ','
}

# Ranks the open report's only group by its only sum, edits the ranking and removes it again.
# The report must be saved. It stays open, saved and in ascending order.
function Test-GroupRanking([string]$file, [string]$dataFile) {
    $id = 'RptStudioGroupRanking'
    $group = (Read-Report $file).Groups[0]
    if ($group.RankField -cne 'customer.credit_limit' -or $group.CanRemoveRank -or $group.EditableRankCount) {
        throw "The inserted group cannot get a ranking by its sum. Its rank field is '$($group.RankField)'."
    }
    $node = 'RptStudioGroup' + $group.Id

    function Find-RankingControl([string]$suffix) {
        $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), ($id + $suffix)
        Find-EditorControls $query | Select-Object -First 1
    }
    function Open-Ranking([string]$count) {
        $item = Editor-Control $node
        $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $item.SetFocus()
        Invoke-EditorButton $id
        Wait-For { (Get-EditorValue ($id + 'Count')) -ceq $count } "ranking dialog with the count $count" | Out-Null
        # The dialog focuses the count after its first render. An earlier choice would lose its open list.
        Wait-OutlineFocus 'keyboard focus on the number of groups' ($id + 'Count')
    }
    function Close-Ranking([string]$button) {
        Invoke-EditorButton ($id + 'Dialog' + $button)
        # The shell refuses Undo and Save while the modal dialog is open.
        Wait-For {
            if (!(Find-RankingControl 'DialogOK')) { return $true }
            $status = Find-RankingControl 'DialogStatus'
            if ($status) { throw "The dialog is still open with the message '$($status.Current.Name)'." }
        } "ranking dialog closed by $button" | Out-Null
        # A plain group and a ranked one both keep the button that opened the dialog.
        Wait-OutlineFocus "keyboard focus back on the ranking button after $button" $id
    }
    function Wait-Ranked([string]$ranking, [bool]$saved) {
        Wait-For {
            $shown = (Editor-Control 'RptStudioSelection').Current.Name
            if ($shown -notmatch ('Group order: ' + $ranking + '(\s|$)')) { throw "The inspector shows '$shown'." }
            $ide.ActiveDocument.Saved -eq $saved
        } "the group order $ranking with Saved = $saved" | Out-Null
    }
    function Wait-Unranked([bool]$saved) {
        Wait-For { (Order-Selected 'Ascending') -and $ide.ActiveDocument.Saved -eq $saved } "ascending order with Saved = $saved" | Out-Null
    }
    function Assert-PrintedGroups([string]$expected) {
        Invoke-EditorButton 'RptStudioPrintPreview'
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'ranked group preview' | Out-Null
        Show-PrintPanels
        Set-EditorValue 'RptStudioPrintInput' (Get-Content $dataFile -Raw)
        Invoke-EditorButton 'RptStudioPrintApply'
        Wait-For {
            $printed = Get-CustomerRows (Get-EditorValue 'RptStudioPrintText')
            if ($printed -cne $expected) { throw "The preview has '$printed'." }
            return $true
        } "the printed groups $expected" | Out-Null
        # A group that the ranking leaves out must not continue on another page.
        $position = (Editor-Control 'RptStudioPrintPosition').Current.Name
        $message = (Editor-Control 'RptStudioPrintMessage').Current.Name
        if ($position -cne 'Page 1 of 1' -or $message) { throw "The groups printed '$position' with the message '$message'." }
        Invoke-EditorButton 'RptStudioPrintClose'
    }

    # A plain group keeps its order buttons beside the button that creates a ranking.
    (Editor-Control $node).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-Unranked $true
    Wait-For { (Editor-Control $id).Current.Name -clike 'Rank groups*' } 'button that creates a ranking' | Out-Null
    Open-Ranking '5'
    # The note names the sum and warns about the other groups. Both inputs give it to a screen reader.
    $note = (Editor-Control ($id + 'Note')).Current.Name
    if ($note -cnotlike 'Sum of customer.credit_limit ranks the groups.*left out.') { throw "The ranking dialog explains '$note'." }
    foreach ($suffix in 'Direction', 'Count') {
        $help = (Editor-Control ($id + $suffix)).Current.HelpText
        if ($help -cne $note) { throw "The ranking input $suffix has the help text '$help'." }
    }
    Close-Ranking 'Cancel'
    Wait-Unranked $true

    # Accept the defaults, so the stored order proves both of them.
    Open-Ranking '5'
    Close-Ranking 'OK'
    Wait-Ranked 'Top 5' $false
    Invoke-DesignerHistory 'Edit.Undo' $node
    Wait-Unranked $true
    Invoke-DesignerHistory 'Edit.Redo' $node
    Wait-Ranked 'Top 5' $false
    Save-EditedReport $file
    Close-Report $file
    $created = (Read-Report $file).Groups[0]
    if ($created.Order -cne 'Top 5' -or $created.EditableRankCount -ne 5 -or !$created.CanRemoveRank -or $created.CanEditOrder -or $created.RankField) {
        throw "The saved ranking reopened as '$($created.Order)' with the count '$($created.EditableRankCount)'."
    }
    Open-Report $file -Designer
    # Both groups fit in the top 5. The larger sum now comes first.
    Assert-PrintedGroups 'Strategic,Alpha,Cedar,75.00,Key,Birch,50.00'

    Open-Ranking '5'
    Select-GroupChoice ($id + 'Direction') 'Bottom N'
    # A refused count keeps the dialog open for a correction.
    Set-EditorValue ($id + 'Count') '0'
    Invoke-EditorButton ($id + 'DialogOK')
    Wait-For { (Editor-Control ($id + 'DialogStatus')).Current.Name -ceq 'Enter a whole number from 1 to 32767.' } 'refused count of 0' | Out-Null
    Set-EditorValue ($id + 'Count') '1'
    Close-Ranking 'OK'
    Wait-Ranked 'Bottom 1' $false
    Save-EditedReport $file
    $edited = (Read-Report $file).Groups[0]
    if ($edited.Order -cne 'Bottom 1' -or $edited.EditableRankCount -ne 1 -or !$edited.CanRemoveRank) {
        throw "The edited ranking was saved as '$($edited.Order)'."
    }
    Assert-PrintedGroups 'Key,Birch,50.00'

    Open-Ranking '1'
    # Removal must ignore an unfinished edit to the count.
    Set-EditorValue ($id + 'Count') ''
    Select-GroupChoice ($id + 'Direction') 'Remove ranking'
    Wait-For {
        $count = Find-RankingControl 'Count'
        (Find-RankingControl 'DialogOK') -and (!$count -or !$count.Current.IsEnabled)
    } 'no count for a removed ranking' | Out-Null
    Close-Ranking 'OK'
    Wait-Unranked $false
    Invoke-DesignerHistory 'Edit.Undo' $node
    Wait-Ranked 'Bottom 1' $true
    Invoke-DesignerHistory 'Edit.Redo' $node
    Wait-Unranked $false
    Save-EditedReport $file
    Close-Report $file
    $layout = Read-Report $file
    $plain = $layout.Groups[0]
    if ($plain.Order -cne 'Ascending' -or !$plain.CanEditOrder -or $plain.CanRemoveRank -or $plain.EditableRankCount -or
        $plain.RankField -cne 'customer.credit_limit' -or $layout.RecordSorts.Keys.Kind -contains 'Summary' -or
        $layout.Sections.Objects.Name -cnotcontains 'GroupSum1') {
        throw 'Removing the ranking did not restore the ordinary group with its sum.'
    }
    Open-Report $file -Designer
    Assert-PrintedGroups 'Key,Birch,50.00,Strategic,Alpha,Cedar,75.00'
    Write-Host 'Installed Visual Studio ranked a group by its sum, printed the top and bottom groups, and removed the ranking.'
}

function Test-InsertGroup([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Customer groups.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer

    function Order-Selected([string]$order) {
        (Editor-Control ('RptStudioOrder' + $order)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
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
    Select-GroupChoice 'RptStudioNewGroupField' 'customer.tier'
    Select-GroupChoice 'RptStudioNewGroupOrder' 'Ascending'
    Select-GroupChoice 'RptStudioNewGroupSum' 'customer.credit_limit'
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
    if ((Editor-Control 'RptStudioPrintPosition').Current.Name -cne 'Page 1 of 1' -or
        (Get-CustomerRows $page) -cne 'Key,Birch,50.00,Strategic,Alpha,Cedar,75.00') {
        throw "The new group printed incorrect headings, records or subtotals: $page"
    }
    Export-GroupPage $page 'Single customer group.pdf'
    Invoke-EditorButton 'RptStudioPrintClose'
    Test-GroupRanking $file $dataFile
    Invoke-EditorButton 'RptStudioToolGroup'
    Select-GroupChoice 'RptStudioNewGroupField' 'customer.account_code'
    Select-GroupChoice 'RptStudioNewGroupOrder' 'Descending'
    Select-GroupChoice 'RptStudioNewGroupSum' 'customer.credit_limit'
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
    Select-GroupChoice 'RptStudioSummaryFunction' 'Count'
    Select-GroupChoice 'RptStudioSummaryField' 'customer.name'
    Invoke-EditorButton 'RptStudioAddSummary'
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -ceq 'Group by customer.tier' } 'added count to the outer group' | Out-Null
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved } 'undo new count' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -ceq 'Group by customer.tier' } 'redo the count' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Sections.Objects.Name -contains 'GroupSummary1' } 'saved native count' | Out-Null
    Select-GroupChoice 'RptStudioSummaryFunction' 'Average'
    Select-GroupChoice 'RptStudioSummaryField' 'customer.credit_limit'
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
    Export-GroupPage $summaryText 'Customer group summaries.pdf'
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio reopened native groups and printed their sorted members, subtotals, counts and averages.'
}
