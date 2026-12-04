# A WPF modal owns its own window. DTE.ActiveWindow can be busy while the dialog is open.
function FindFormatControl([string]$id) {
    $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), $id
    foreach ($handle in [RptStudioTestAutomation]::DocumentWindows($process)) {
        try {
            $window = [Windows.Automation.AutomationElement]::FromHandle($handle)
            $found = $window.FindFirst([Windows.Automation.TreeScope]::Subtree, $query)
            if ($found) { return $found }
        } catch { continue }
    }
}
function FormatControl([string]$id) {
    Wait-For { FindFormatControl $id } "Format Editor control $id" 20
}
function InvokeFormat([string]$id) {
    (FormatControl $id).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

# The hosted Windows runner has a service desktop. Use UI Automation there and real mouse input
# with -Mouse on a dedicated interactive desktop. Both paths operate on the installed VSIX.
function Test-CanvasAuthoring([string]$path, [switch]$Mouse) {
    if ($Mouse) {
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
public static class RptCanvasMouse {
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X,Y; }
    delegate bool WindowCallback(IntPtr h, IntPtr state);
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, WindowCallback fn, IntPtr state);
    [DllImport("user32.dll",SetLastError=true)] static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out int pid);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags,int dx,int dy,int data,UIntPtr extra);
    public static List<IntPtr> Windows(Process process) {
        var result = new List<IntPtr>();
        foreach (ProcessThread t in process.Threads)
            EnumThreadWindows((uint)t.Id, (h,s) => { result.Add(h); return true; }, IntPtr.Zero);
        return result;
    }
    public static void Position(int x,int y,int pid) {
        var hwnd = WindowFromPoint(new Point { X=x, Y=y });
        int owner; GetWindowThreadProcessId(hwnd,out owner);
        if(hwnd==IntPtr.Zero || owner!=pid) throw new InvalidOperationException("The report window is not visible at the test point.");
        if(!SetCursorPos(x,y)) throw new Win32Exception();
    }
    public static void Button(uint flag) { mouse_event(flag,0,0,0,UIntPtr.Zero); }
}
'@
    }
    function ClickCanvas($x, $y, [switch]$right) {
        [RptCanvasMouse]::Position($x, $y, $process.Id)
        Start-Sleep -Milliseconds 100
        if ($right) { [RptCanvasMouse]::Button(8); [RptCanvasMouse]::Button(16) }
        else { [RptCanvasMouse]::Button(2); [RptCanvasMouse]::Button(4) }
    }
    function Coordinate([string]$axis) {
        [int](Editor-Control ("RptStudioPosition" + $axis)).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    }
    function SaveCanvas {
        Wait-For { !$ide.ActiveDocument.Saved } 'unsaved canvas edit' | Out-Null
        $ide.ExecuteCommand('File.SaveSelectedItems')
        Wait-For { $ide.ActiveDocument.Saved } 'saved canvas edit' | Out-Null
    }
    Open-Report $path -Designer
    $initial = Read-Report $path
    $names = @{}
    $bandIndex = 0
    foreach ($kind in 'Text','Line','Box') {
        Write-Host "Placing a $kind control."
        $i = 1
        while (@($initial.Sections.Objects.Name) -contains ($kind + $i)) { $i++ }
        $names[$kind] = $kind + $i
        $tool = Editor-Control ("RptStudioTool" + $kind)
        $tool.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $band = Editor-Control ("RptStudioBand" + $bandIndex)
        if ($Mouse) {
            $r = $band.Current.BoundingRectangle
            if ($r.IsEmpty -or $r.Height -lt 2) { throw 'First report section is outside the viewport.' }
            ClickCanvas ([int]$r.Left + 25) ([int]$r.Top + [int][Math]::Min(8, $r.Height / 2))
        } else {
            $band.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        }
        Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like ($names[$kind] + ' *') } "inserted $kind" | Out-Null
        if ($kind -eq 'Text') {
            Set-EditorValue 'RptStudioLabelText' 'Inserted text survived reopening'
        }
        SaveCanvas
        $layout = Read-Report $path
        $added = @($layout.Sections[$bandIndex].Objects | Where-Object Name -ceq $names[$kind])
        if ($added.Count -ne 1 -or $added[0].Kind -ne $kind) { throw "Missing native $kind in the selected section." }
        if ($kind -ne 'Text') { continue }

        $frameId = 'RptStudioCanvas' + $added[0].Id
        $frame = Editor-Control $frameId
        $rect = $frame.Current.BoundingRectangle
        $before = Coordinate 'Left'
        $top = Coordinate 'Top'
        if ($Mouse) {
            $px = [int]$rect.Left + 8
            $py = [int]$rect.Top + 6
            [RptCanvasMouse]::Position($px, $py, $process.Id)
            [RptCanvasMouse]::Button(2)
            try {
                Start-Sleep -Milliseconds 120
                [RptCanvasMouse]::Position(($px+20), $py, $process.Id)
                Start-Sleep -Milliseconds 120
            } finally { [RptCanvasMouse]::Button(4) }
        } else {
            $frame.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern).Move($rect.Left+20, $rect.Top)
        }
        Wait-For { (Coordinate 'Left') -gt $before } 'canvas move changed Left' | Out-Null
        $movedLeft = Coordinate 'Left'
        if ((Coordinate 'Top') -ne $top) { throw 'Horizontal move changed Top.' }
        SaveCanvas
        $other = $layout.Sections.Objects | Where-Object { $_.Id -and $_.Name -ne $names.Text } | Select-Object -First 1
        (Editor-Control ('RptStudioObject' + $other.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $frame = Editor-Control $frameId
        if ($Mouse) {
            $rect = $frame.Current.BoundingRectangle
            ClickCanvas ([int]$rect.Left + 8) ([int]$rect.Top + 6) -right
            $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), 'RptStudioObjectFormat'
            $menu = Wait-For {
                foreach ($handle in [RptCanvasMouse]::Windows($process)) {
                    try {
                        $window = [Windows.Automation.AutomationElement]::FromHandle($handle)
                        $item = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $query)
                    } catch { continue }
                    if ($item) { return $item }
                }
            } 'canvas Properties menu' 15
            $menu.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        } else {
            $frame.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        }
        $null = FormatControl 'RptStudioFormatEditor'
        $grow = (FormatControl 'RptStudioFormatValue_CanGrow').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
        $lineLimitControl = FormatControl 'RptStudioFormatValue_MaxLines'
        if ($grow.Current.ToggleState -eq 'On') { $grow.Toggle() }
        Wait-For { !$lineLimitControl.Current.IsEnabled } 'disabled line limit for fixed text' | Out-Null
        $grow.Toggle()
        Wait-For { $lineLimitControl.Current.IsEnabled } 'enabled line limit for growing text' | Out-Null
        $lineLimitControl.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('2')
        InvokeFormat 'RptStudioFormatCondition_Suppress'
        (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('False')
        InvokeFormat 'RptStudioPropertyFormulaOK'
        Wait-For { -not (FindFormatControl 'RptStudioPropertyFormula') } 'return from Suppress formula' | Out-Null
        (FormatControl 'RptStudioFormatTabFont').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        InvokeFormat 'RptStudioFormatCondition_FontSize'
        (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('18')
        InvokeFormat 'RptStudioPropertyFormulaCheck'
        Wait-For { (FormatControl 'RptStudioPropertyFormulaStatus').Current.Name -eq 'Formula checked.' } 'valid font size formula' | Out-Null
        InvokeFormat 'RptStudioPropertyFormulaOK'
        Wait-For { -not (FindFormatControl 'RptStudioPropertyFormula') } 'return from size formula' | Out-Null
        InvokeFormat 'RptStudioFormatOK'
        Wait-For { -not (FindFormatControl 'RptStudioFormatEditor') } 'apply the object format' | Out-Null
        SaveCanvas
        $changed = (Read-Report $path).Sections.Objects | Where-Object Name -ceq $names.Text
        if ($changed.SuppressFormula -cne 'False' -or ($changed.FormatRules | Where-Object Property -eq 'FontSize').Formula -cne '18') {
            throw 'The native format dialog did not persist both conditions.'
        }
        (Editor-Control ('RptStudioCanvas' + $changed.Id)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $savedLimit = FormatControl 'RptStudioFormatValue_MaxLines'
        if (!$savedLimit.Current.IsEnabled -or $savedLimit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -cne '2') {
            throw 'The saved text did not reopen with its two-line limit enabled.'
        }
        InvokeFormat 'RptStudioFormatCancel'
        Wait-For { -not (FindFormatControl 'RptStudioFormatEditor') } 'return from the saved text format' | Out-Null
        Write-Host 'Installed Visual Studio saved both modal property formulas and reopened the two-line limit.'
    }
    Close-Report $path
    Open-Report $path -Designer
    $section = (Read-Report $path).Sections[$bandIndex]
    $text = $section.Objects | Where-Object Name -ceq $names.Text
    if ($text.Bounds.Left -ne $movedLeft -or $text.Text -cne 'Inserted text survived reopening') { throw 'Lost the moved text or its caption.' }
    if (@($section.Objects).Count -ne $initial.Sections[$bandIndex].Objects.Count + 3) { throw 'Unexpected object count after reopening.' }
    Close-Report $path
    Write-Host "Inserted text, line and box, opened properties and reopened the moved text at $movedLeft twips."
}

function Select-FieldSource([string]$source) {
    (Editor-Control 'RptStudioToolField').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $picker = Editor-Control 'RptStudioFieldPicker'
    $dropdown = $picker.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $dropdown.Expand()
    $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $source
    $option = Wait-For {
        $picker.FindFirst([Windows.Automation.TreeScope]::Descendants, $query)
    } 'field in the picker'
    $option.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    if ($dropdown.Current.ExpandCollapseState -eq 'Expanded') { $dropdown.Collapse() }
}

function Test-DatabaseFieldAuthoring([string]$path, [string]$source) {
    $initial = Read-Report $path
    if ($initial.DatabaseFields -cnotcontains $source) { throw 'Expected database column is missing from the picker model.' }
    Open-Report $path -Designer
    $i = 1
    while (@($initial.Sections.Objects.Name) -contains ('Field' + $i)) { $i++ }
    $name = 'Field' + $i
    Select-FieldSource $source
    (Editor-Control 'RptStudioBand0').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like ($name + ' *') } 'new database field selection' | Out-Null
    Wait-For { !$ide.ActiveDocument.Saved } 'unsaved database field' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved database field' | Out-Null
    Close-Report $path
    Open-Report $path -Designer
    $saved = Read-Report $path
    $added = @($saved.Sections[0].Objects | Where-Object Name -ceq $name)
    if ($added.Count -ne 1 -or $added[0].Kind -ne 'Field' -or $added[0].Binding -cne $source) {
        throw 'Reopened native database field has the wrong source or section.'
    }
    (Editor-Control ('RptStudioObject' + $added[0].Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like ($name + ' *') } 'reopened field in the designer' | Out-Null
    Close-Report $path
    Write-Host 'Selected, placed, saved and reopened a qualified database field in Visual Studio.'
}
