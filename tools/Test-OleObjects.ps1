# The objects are invented and inert. Neither linked file exists.
function Test-OleObjects([string]$fixture) {
    $file = Join-Path $temp 'Move objects.rpt'
    Copy-Item -LiteralPath $fixture -Destination $file -Force
    $original = Read-Report $file
    $objects = $original.Sections.Objects
    $budget = $objects | Where-Object Name -ceq 'Budget'
    $contract = $objects | Where-Object Name -ceq 'Contract'
    $node = 'RptStudioObject' + $budget.Id
    function Select-OleObject([string]$id) {
        (Editor-Control $id).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    function Bounds { (@('Left', 'Top', 'Width', 'Height') | ForEach-Object { Get-EditorValue ('RptStudioPosition' + $_) }) -join ',' }
    Open-Report $file -Designer
    Select-OleObject ('RptStudioObject' + $contract.Id)
    Wait-For {
        $text = (Editor-Control 'RptStudioSelection').Current.Name
        $text.Contains('Linked object: Invented document') -and $text.Contains('rptstudio.invalid') -and
            $text.Contains('never opens it') -and $text.Contains('no stored picture')
    } 'broken link description' | Out-Null
    Select-OleObject $node
    $before = @($budget.Bounds.Left, $budget.Bounds.Top, $budget.Bounds.Width, $budget.Bounds.Height) -join ','
    Wait-For { (Bounds) -ceq $before } 'stored object bounds' | Out-Null
    foreach ($side in @(@('Left', '600'), @('Top', '300'), @('Width', '2000'), @('Height', '1000'))) {
        Set-EditorValue ('RptStudioPosition' + $side[0]) $side[1]
    }
    Invoke-EditorButton 'RptStudioApplyBounds'
    Wait-For { !$ide.ActiveDocument.Saved -and (Bounds) -ceq '600,300,2000,1000' } 'resized OLE object' | Out-Null
    Invoke-DesignerHistory 'Edit.Undo' $node
    Wait-For { $ide.ActiveDocument.Saved -and (Bounds) -ceq $before } 'undo of the OLE object bounds' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $node
    Wait-For { !$ide.ActiveDocument.Saved -and (Bounds) -ceq '600,300,2000,1000' } 'redo of the OLE object bounds' | Out-Null
    Save-EditedReport $file
    Close-Report $file

    $saved = Read-Report $file
    $moved = $saved.Sections.Objects | Where-Object Name -ceq 'Budget'
    if ((@($moved.Bounds.Left, $moved.Bounds.Top, $moved.Bounds.Width, $moved.Bounds.Height) -join ',') -cne '600,300,2000,1000') { throw 'The saved OLE object has the wrong bounds.' }
    foreach ($item in $objects) {
        $copy = $saved.Sections.Objects | Where-Object Name -ceq $item.Name
        if ($copy.Kind -cne 'OLE object' -or $copy.Detail -cne $item.Detail) { throw "Saving changed the OLE object $($item.Name)." }
    }
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq 'Page 1 of 1' } 'OLE object page' | Out-Null
    Wait-For {
        $text = (Editor-Control 'RptStudioPrintMessage').Current.Name
        $text.Contains('"Plan" prints the picture that the report stores') -and $text.Contains('"Contract" has no stored picture') -and
            $text.Contains('"Worksheet" has no stored picture')
    } 'OLE object print warnings' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio moved, resized, undid and reopened an embedded object and named the pictures that are missing.'
}
