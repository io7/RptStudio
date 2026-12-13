# Designer Undo and Redo of ordinary bounds edits (Apply bounds) in the main report and in a
# subreport: an earlier edit stays undoable, a pending coordinate goes back to its baseline, the
# step finds its object across a scope switch, and Undo and Redo keep working after Save.
function Test-BoundsHistory([string]$template) {
    $file = Join-Path $temp 'Bounds history.rpt'
    Copy-Item -LiteralPath $template -Destination $file -Force
    Open-Report $file -Designer
    $model = Read-Report $file
    $wide = $model.Sections.Objects | Where-Object Name -ceq 'WideGroups'
    $narrow = $model.Sections.Objects | Where-Object Name -ceq 'NarrowGroups'
    $guide = $model.Subreports[0].Layout.Sections[2].Objects | Where-Object Name -ceq 'GroupGuide'
    if (!$wide.CanSetBounds -or $narrow.Bounds.Left -ne 5000 -or $guide.Bounds.Left -ne 720) { throw 'Unexpected bounds fixture.' }
    $wideLeft = [int]$wide.Bounds.Left
    # Move toward the left page edge, so the earlier edit stays inside the page.
    $wideMoved = if ($wideLeft -ge 120) { $wideLeft - 120 } else { $wideLeft + 120 }
    $wideNode = 'RptStudioObject' + $wide.Id
    $narrowNode = 'RptStudioObject' + $narrow.Id
    function Left { [int](Editor-Control 'RptStudioPositionLeft').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
    function Select-Node([string]$node) {
        (Editor-Control $node).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    function Apply-Left([int]$left) {
        Set-EditorValue 'RptStudioPositionLeft' ([string]$left)
        Invoke-EditorButton 'RptStudioApplyBounds'
        Wait-For { (Left) -eq $left } "applied Left $left" | Out-Null
    }
    function Step([string]$command, [string]$node, [string]$name, [int]$left, [bool]$saved) {
        Invoke-DesignerHistory $command $node
        Wait-For {
            (Editor-Control 'RptStudioSelection').Current.Name -like ($name + ' *') -and (Left) -eq $left -and $ide.ActiveDocument.Saved -eq $saved
        } "$command to $name at Left $left (saved=$saved)" | Out-Null
    }

    # 1. An earlier edit, then a nonoriginal pending coordinate that goes back to its baseline.
    Select-Node $wideNode
    Apply-Left $wideMoved
    Wait-For { !$ide.ActiveDocument.Saved } 'dirty report after the earlier edit' | Out-Null
    Select-Node $narrowNode
    Wait-For { (Left) -eq 5000 } 'NarrowGroups at its baseline' | Out-Null
    Apply-Left 5240
    Apply-Left 5000
    # A no-op Apply adds no step: the first Undo goes back to 5240.
    Invoke-EditorButton 'RptStudioApplyBounds'
    Step 'Edit.Undo' $narrowNode 'NarrowGroups' 5240 $false
    Step 'Edit.Undo' $narrowNode 'NarrowGroups' 5000 $false
    Step 'Edit.Undo' $narrowNode 'WideGroups' $wideLeft $true
    Step 'Edit.Redo' $wideNode 'WideGroups' $wideMoved $false
    Step 'Edit.Redo' $wideNode 'NarrowGroups' 5240 $false
    Step 'Edit.Redo' $narrowNode 'NarrowGroups' 5000 $false

    # 2. A target in a subreport, undone and redone from the main report.
    Invoke-EditorButton 'RptStudioOpenSubreport'
    $guideNode = 'RptStudioObject' + $guide.Id
    Select-Node $guideNode
    Wait-For { (Left) -eq 720 } 'GroupGuide at its baseline' | Out-Null
    Apply-Left 840
    $documents = Editor-Control 'RptStudioDocuments'
    $documents.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), 'Main report'
    $main = Wait-For { $documents.FindFirst([Windows.Automation.TreeScope]::Descendants, $query) } 'Main report in the report list'
    $main.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $documents.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
    Wait-For { $documents.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()[0].Current.Name -ceq 'Main report' } 'main report scope' | Out-Null
    Step 'Edit.Undo' $narrowNode 'GroupGuide' 720 $false
    Step 'Edit.Redo' $guideNode 'GroupGuide' 840 $false

    # 3. Save, then Undo makes the report dirty and Redo returns to the saved file.
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved bounds edits' | Out-Null
    $saved = Read-Report $file
    if (($saved.Subreports[0].Layout.Sections[2].Objects | Where-Object Name -ceq 'GroupGuide').Bounds.Left -ne 840 -or
        ($saved.Sections.Objects | Where-Object Name -ceq 'WideGroups').Bounds.Left -ne $wideMoved -or
        ($saved.Sections.Objects | Where-Object Name -ceq 'NarrowGroups').Bounds.Left -ne 5000) {
        throw 'The saved bounds differ from the redone edits.'
    }
    Step 'Edit.Undo' $guideNode 'GroupGuide' 720 $false
    Step 'Edit.Redo' $guideNode 'GroupGuide' 840 $true
    Close-Report $file
    Write-Host 'Verified one Undo step per bounds edit in the main report and a subreport, an earlier edit, a return to baseline and Undo/Redo across Save.'
}
