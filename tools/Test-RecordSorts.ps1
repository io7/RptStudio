function Test-RecordSorts([string]$template) {
    $file = Join-Path $temp 'Detail order.rpt'
    Copy-Item $template $file
    function Wait-SortField([int]$index, [string]$field) {
        Wait-For {
            (Editor-Control "RptStudioRecordSort$index").Current.Name.Contains($field)
        } "sort $index on $field" | Out-Null
    }
    function Select-SortField([int]$index) {
        $node = Editor-Control "RptStudioRecordSort$index"
        $node.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $node.SetFocus()
    }
    Open-Report $file -Designer
    Select-GroupChoice 'RptStudioNewSortField' 'customer.account_code'
    Invoke-EditorButton 'RptStudioAddSort'
    Wait-SortField 0 'customer.account_code'
    Select-GroupChoice 'RptStudioNewSortField' 'customer.name'
    Invoke-EditorButton 'RptStudioAddSort'
    Wait-SortField 1 'customer.name'
    Select-SortField 1
    (Editor-Control 'RptStudioRecordSortDescending').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-SortField 1 'Descending'
    Invoke-EditorButton 'RptStudioRecordSortUp'
    Wait-SortField 0 'customer.name'
    $ide.ExecuteCommand('Edit.Undo')
    Wait-SortField 0 'customer.account_code'
    $ide.ExecuteCommand('Edit.Redo')
    Wait-SortField 0 'customer.name'
    Save-EditedReport $file
    Close-Report $file
    $keys = (Read-Report $file).RecordSorts.Keys
    if (($keys.Field -join ',') -cne 'customer.name,customer.account_code' -or ($keys.Direction -join ',') -cne 'Descending,Ascending') {
        throw 'A sorted field lost its position or direction.'
    }
    Open-Report $file -Designer
    Wait-SortField 0 'customer.name'
    Select-SortField 0
    Invoke-EditorButton 'RptStudioRecordSortRemove'
    Wait-SortField 0 'customer.account_code'
    Save-EditedReport $file
    Close-Report $file
    $remaining = (Read-Report $file).RecordSorts.Keys
    if ($remaining.Count -ne 1 -or $remaining[0].Field -cne 'customer.account_code') {
        throw 'Removing the first sort changed the wrong field.'
    }
    Write-Host 'Added, reordered, undid, reopened and removed database sorts in Visual Studio.'
}
