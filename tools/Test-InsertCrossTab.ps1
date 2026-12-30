# Cross-tab levels in the Visual Studio designer, and the hand-over to VS Code and back.
# Uses the invented sales report in tests/fixtures/CrossTabSales.rpt (table Sales).
if (-not ('RptCrossTabKeys' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
public static class RptCrossTabKeys {
    delegate bool WindowCallback(IntPtr window, IntPtr state);
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct GuiThreadInfo {
        public int Size, Flags; public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret; public Rect CaretRect;
    }
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, WindowCallback callback, IntPtr state);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll", SetLastError=true)] static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll", SetLastError=true)] static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
    public static List<IntPtr> Windows(Process process) {
        var result = new List<IntPtr>();
        foreach (ProcessThread thread in process.Threads)
            EnumThreadWindows((uint)thread.Id, (window, state) => { result.Add(window); return true; }, IntPtr.Zero);
        return result;
    }
    // Press and release one key in the window that has keyboard focus on the UI thread of the given window.
    public static void Press(IntPtr window, int processId, int key) {
        int owner;
        uint thread = GetWindowThreadProcessId(window, out owner);
        if (thread == 0 || owner != processId) throw new InvalidOperationException("The focused control has no Visual Studio window.");
        var info = new GuiThreadInfo { Size = Marshal.SizeOf(typeof(GuiThreadInfo)) };
        if (GetGUIThreadInfo(thread, ref info) && info.Focus != IntPtr.Zero &&
            GetWindowThreadProcessId(info.Focus, out owner) == thread && owner == processId)
            window = info.Focus;
        int scan = (int)(MapVirtualKey((uint)key, 0) & 0xFF) << 16;
        if (!PostMessage(window, 0x0100, new IntPtr(key), new IntPtr(1 | scan))) throw new Win32Exception();
        if (!PostMessage(window, 0x0101, new IntPtr(key), new IntPtr(unchecked((int)0xC0000001) | scan))) throw new Win32Exception();
    }
}
'@
}

function Select-CrossTabChoice([Windows.Automation.AutomationElement]$control, [string]$name) {
    $drop = $control.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $drop.Expand()
    $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $name
    $selectable = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty), $true
    $item = Wait-For {
        foreach ($candidate in $control.FindAll([Windows.Automation.TreeScope]::Descendants, $selectable)) {
            if ($candidate.Current.Name -ceq $name -or $candidate.FindFirst([Windows.Automation.TreeScope]::Descendants, $query)) { return $candidate }
        }
    } "$name in $($control.Current.AutomationId)"
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    if ($drop.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded) { $drop.Collapse() }
}

function Get-CrossTabAxes([string]$path) {
    $grids = @((Read-Report $path).Sections.Objects | Where-Object Kind -eq 'Cross-tab')
    if ($grids.Count -ne 1) { throw "Expected one cross-tab in $path, found $($grids.Count)." }
    $grid = $grids[0]
    [pscustomobject]@{
        Id = $grid.Id; Name = $grid.Name
        Rows = (@($grid.CrossTab.Rows | ForEach-Object Field) -join ',')
        Columns = (@($grid.CrossTab.Columns | ForEach-Object Field) -join ',')
        Measures = (@($grid.CrossTab.Measures | ForEach-Object Label) -join ',')
    }
}

function Assert-CrossTabAxes([string]$path, [string]$rows, [string]$columns, [string]$step, [switch]$Paired) {
    $axes = Get-CrossTabAxes $path
    $expected = 'Sum of Sales.Amount'
    if ($Paired) { $expected += ',Sum of Sales.Amount as a percentage of the column total' }
    if ($axes.Rows -cne $rows -or $axes.Columns -cne $columns -or $axes.Measures -cne $expected) {
        throw "$step saved rows '$($axes.Rows)', columns '$($axes.Columns)' and summaries '$($axes.Measures)'."
    }
    $axes
}

# The outline node of the grid with this name. Its automation id is the grid's record id, which moves
# when a level change adds or removes field list entries ahead of the grid, so look it up each time.
function Find-CrossTabNode([string]$name) {
    $query = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
        (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::TreeItem)),
        (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $name)))
    Find-EditorControls $query | Where-Object { $_.Current.AutomationId -like 'RptStudioObject*' } | Select-Object -First 1
}

function Get-CrossTabNodeId([string]$name) {
    Wait-For { (Find-CrossTabNode $name).Current.AutomationId } "outline node $name"
}

# Opens the Cross-Tab Expert from the keyboard context menu of the grid's outline node.
function Open-CrossTabExpert([string]$grid) {
    # A node from the outline before a rerender disappears while it is used: find it again.
    $node = Wait-For {
        $found = Find-CrossTabNode $grid
        $found.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $found.SetFocus()
        if ($found.Current.HasKeyboardFocus) { $found }
    } 'keyboard focus on the cross-tab in the outline'
    $window = $node
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    while ($window -and !$window.Current.NativeWindowHandle) { $window = $walker.GetParent($window) }
    if (!$window) { throw 'No native window contains the cross-tab outline node.' }
    [RptCrossTabKeys]::Press([IntPtr]$window.Current.NativeWindowHandle, $process.Id, 0x5D)
    $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), 'RptStudioCrossTabExpert'
    $command = Wait-For {
        foreach ($handle in [RptCrossTabKeys]::Windows($process)) {
            try {
                $item = [Windows.Automation.AutomationElement]::FromHandle($handle).FindFirst([Windows.Automation.TreeScope]::Subtree, $query)
                if ($item -and !$item.Current.IsOffscreen) { return $item }
            } catch { continue }
        }
    } 'Cross-Tab Expert in the context menu' 15
    $command.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $expert = FormatControl 'RptStudioFormatEditor'
    if (!$expert.Current.Name.StartsWith('Cross-Tab Expert', [StringComparison]::Ordinal)) { throw "Opened '$($expert.Current.Name)' instead of the Cross-Tab Expert." }
}

function Read-CrossTabLevels([string]$grid) {
    Open-CrossTabExpert $grid
    # A choice item is named after its record. Its text child carries the label.
    $value = { param($key)
        $control = FormatControl ('RptStudioFormatValue_' + $key)
        $drop = $control.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $drop.Expand()
        try {
            $selected = Wait-For { @($control.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()) | Select-Object -First 1 } "selected $key"
            $textType = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::Text)
            $text = $selected.FindFirst([Windows.Automation.TreeScope]::Descendants, $textType)
            if ($text) { $text.Current.Name } else { $selected.Current.Name }
        } finally {
            if ($drop.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded) { $drop.Collapse() }
        }
    }
    $levels = [pscustomobject]@{
        Rows = (@('RowLevel1', 'RowLevel2') | ForEach-Object { & $value $_ }) -join ','
        Columns = (@('ColumnLevel1', 'ColumnLevel2') | ForEach-Object { & $value $_ }) -join ','
    }
    InvokeFormat 'RptStudioFormatCancel'
    Wait-For { -not (FindFormatControl 'RptStudioFormatEditor') } 'closed the Cross-Tab Expert' | Out-Null
    $levels
}

function Set-CrossTabLevels([string]$grid, [System.Collections.Specialized.OrderedDictionary]$values) {
    Open-CrossTabExpert $grid
    foreach ($key in $values.Keys) { Select-CrossTabChoice (FormatControl ('RptStudioFormatValue_' + $key)) $values[$key] }
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { -not (FindFormatControl 'RptStudioFormatEditor') } 'applied the Cross-Tab Expert' | Out-Null
}

function Test-InsertCrossTab([string]$template) {
    $file = Join-Path $temp 'Sales cross-tab.rpt'
    Copy-Item -LiteralPath $template -Destination $file
    $hash = (Get-FileHash -LiteralPath $file).Hash
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioToolCrossTab'
    Invoke-EditorButton 'RptStudioCancelCrossTab'
    if (!$ide.ActiveDocument.Saved) { throw 'Cancel made the report dirty.' }

    Invoke-EditorButton 'RptStudioToolCrossTab'
    Select-CrossTabChoice (Editor-Control 'RptStudioNewCrossTabRows') 'Sales.Region'
    Select-CrossTabChoice (Editor-Control 'RptStudioNewCrossTabColumns') 'Sales.Year'
    Select-CrossTabChoice (Editor-Control 'RptStudioNewCrossTabCalculation') 'Sum'
    Select-CrossTabChoice (Editor-Control 'RptStudioNewCrossTabValue') 'Sales.Amount'
    Select-CrossTabChoice (Editor-Control 'RptStudioNewCrossTabSection') 'Report header'
    Invoke-EditorButton 'RptStudioInsertCrossTab'
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like 'CrossTab1*' } 'inserted cross-tab selected' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved the new cross-tab' | Out-Null
    $axes = Assert-CrossTabAxes $file 'Sales.Region' 'Sales.Year' 'The new cross-tab'
    $gridName = $axes.Name

    $levels = [ordered]@{ RowLevel2 = 'Sales.City'; ColumnLevel2 = 'Sales.Quarter' }
    Set-CrossTabLevels $gridName $levels
    Wait-For { !$ide.ActiveDocument.Saved } 'pending level edit' | Out-Null
    $read = Read-CrossTabLevels $gridName
    if ($read.Rows -cne 'Sales.Region,Sales.City' -or $read.Columns -cne 'Sales.Year,Sales.Quarter') { throw "The Expert showed rows '$($read.Rows)' and columns '$($read.Columns)'." }
    # Move the row levels, then undo and redo the move.
    Set-CrossTabLevels $gridName ([ordered]@{ RowLevel1 = 'Sales.City'; RowLevel2 = 'Sales.Region' })
    if ((Read-CrossTabLevels $gridName).Rows -cne 'Sales.City,Sales.Region') { throw 'The row levels did not move.' }
    Invoke-DesignerHistory 'Edit.Undo' (Get-CrossTabNodeId $gridName)
    Wait-For { (Read-CrossTabLevels $gridName).Rows -ceq 'Sales.Region,Sales.City' } 'undo the row move' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' (Get-CrossTabNodeId $gridName)
    Wait-For { (Read-CrossTabLevels $gridName).Rows -ceq 'Sales.City,Sales.Region' } 'redo the row move' | Out-Null
    if ((Get-FileHash -LiteralPath $file).Hash -ceq $hash) { throw 'The insert was not saved.' }
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved the moved levels' | Out-Null
    Close-Report $file
    $null = Assert-CrossTabAxes $file 'Sales.City,Sales.Region' 'Sales.Year,Sales.Quarter' 'The moved levels'
    Open-Report $file -Designer
    # Remove the inner column level after reopening, then put it back by undo.
    Set-CrossTabLevels $gridName ([ordered]@{ ColumnLevel2 = '(none)' })
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved the removed level' | Out-Null
    $null = Assert-CrossTabAxes $file 'Sales.City,Sales.Region' 'Sales.Year' 'The removed level'
    Invoke-DesignerHistory 'Edit.Undo' (Get-CrossTabNodeId $gridName)
    Wait-For { !$ide.ActiveDocument.Saved -and (Read-CrossTabLevels $gridName).Columns -ceq 'Sales.Year,Sales.Quarter' } 'undo the removed level' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved the restored level' | Out-Null
    Close-Report $file
    $null = Assert-CrossTabAxes $file 'Sales.City,Sales.Region' 'Sales.Year,Sales.Quarter' 'The restored level'
    Write-Host 'Visual Studio inserted a cross-tab, added, moved and removed levels with undo and redo, and reopened them.'
}

# VS Code inserts and moves the levels; Visual Studio checks them and changes two fields;
# VS Code checks that and changes one more field; Visual Studio reopens the result.
function Test-CrossTabHandoff([string]$folder) {
    $null = New-Item -ItemType Directory -Force -Path $folder
    $fromCode = Join-Path $folder 'FromVSCode.rpt'
    $fromVs = Join-Path $folder 'FromVisualStudio.rpt'
    $final = Join-Path $folder 'Final.rpt'
    Push-Location (Join-Path $root 'src/RptStudio.VSCode')
    try {
        & node 'test/cross-tab-handoff.cjs' create $fromCode
        if ($LASTEXITCODE -ne 0) { throw "VS Code cross-tab insert failed with exit code $LASTEXITCODE." }
    } finally { Pop-Location }
    Copy-Item -LiteralPath $fromCode -Destination $fromVs
    $axes = Assert-CrossTabAxes $fromVs 'Sales.City,Sales.Region' 'Sales.Year,Sales.Quarter' 'VS Code' -Paired
    $gridName = $axes.Name
    Open-Report $fromVs -Designer
    $read = Read-CrossTabLevels $gridName
    if ($read.Rows -cne 'Sales.City,Sales.Region' -or $read.Columns -cne 'Sales.Year,Sales.Quarter') {
        throw "Visual Studio showed VS Code's levels as rows '$($read.Rows)' and columns '$($read.Columns)'."
    }
    Set-CrossTabLevels $gridName ([ordered]@{ RowLevel1 = 'Sales.Channel'; ColumnLevel1 = 'Sales.Quarter'; ColumnLevel2 = 'Sales.Year' })
    Save-EditedReport $fromVs
    Close-Report $fromVs
    $null = Assert-CrossTabAxes $fromVs 'Sales.Channel,Sales.Region' 'Sales.Quarter,Sales.Year' 'Visual Studio' -Paired
    Push-Location (Join-Path $root 'src/RptStudio.VSCode')
    try {
        & node 'test/cross-tab-handoff.cjs' edit $fromVs $final
        if ($LASTEXITCODE -ne 0) { throw "VS Code cross-tab edit failed with exit code $LASTEXITCODE." }
    } finally { Pop-Location }
    Open-Report $final -Designer
    $read = Read-CrossTabLevels $gridName
    if ($read.Rows -cne 'Sales.Channel,Sales.City' -or $read.Columns -cne 'Sales.Quarter,Sales.Year') {
        throw "Visual Studio reopened VS Code's change as rows '$($read.Rows)' and columns '$($read.Columns)'."
    }
    Close-Report $final
    Write-Host 'Visual Studio and VS Code each reopened and changed the other editor''s cross-tab levels.'
    Write-Host 'Visual Studio retained the Sum and column percentage. VS Code changed the pair back to a Sum.'
}
