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
# Visual Studio can still be placing a report that it has just opened. The editor ignores the button at
# that moment. A second press only activates a window that is already open.
function Open-FormulaWorkshop {
    for ($press = 1; $press -le 3; $press++) {
        Invoke-EditorButton 'RptStudioFormulaWorkshop'
        try { $null = FormatControl 'RptStudioWorkshopDialog'; return } catch { if ($press -eq 3) { throw } }
    }
}

function Find-ReportCloseButton([string]$fileName, [string]$buttonName) {
    $type = [Windows.Automation.AutomationElement]::ControlTypeProperty
    $files = New-Object Windows.Automation.PropertyCondition $type, ([Windows.Automation.ControlType]::ListItem)
    $buttons = New-Object Windows.Automation.PropertyCondition $type, ([Windows.Automation.ControlType]::Button)
    $scope = [Windows.Automation.TreeScope]::Descendants
    foreach ($handle in [RptStudioTestAutomation]::DocumentWindows($process)) {
        try {
            if (![RptStudioTestAutomation]::HasDisabledOwner($handle.ToInt32())) { continue }
            $window = [Windows.Automation.AutomationElement]::FromHandle($handle)
            $listed = $window.FindAll($scope, $files)
            if ($listed.Count -ne 1 -or $listed[0].Current.Name.TrimEnd('*') -ine $fileName) { continue }
            foreach ($button in $window.FindAll($scope, $buttons)) {
                if ($button.Current.Name -ceq $buttonName -and $button.Current.IsEnabled) { return $button }
            }
        } catch { continue } # A popup can disappear during UI Automation enumeration.
    }
}

function Close-EditedReport([string]$path, [ValidateSet('Save',"Don't Save",'Cancel')][string]$choice) {
    if ($ide.ActiveDocument.FullName -ine $path -or $ide.ActiveDocument.Saved) { throw 'Expected the active dirty report.' }
    $fileName = [IO.Path]::GetFileName($path)
    $suppress = $ide.SuppressUI
    $ide.SuppressUI = $false
    # Document.Close(1) can discard a dirty file. Exercise the user's tab-close command and dialog.
    $command = [PowerShell]::Create()
    $null = $command.AddScript({
        param($id, $file)
        $shell = [RptStudioTestAutomation]::Find($id)
        if ($shell.ActiveDocument.FullName -ine $file) { throw 'The report tab lost activation.' }
        $shell.ExecuteCommand('Window.CloseDocumentWindow')
    }).AddArgument($process.Id).AddArgument($path)
    $finished = $false
    $task = $null
    try {
        $task = $command.BeginInvoke()
        # Some shell versions return from ExecuteCommand before displaying the queued dialog.
        $button = Wait-For { Find-ReportCloseButton $fileName $choice } "the $choice button for $fileName" 40
        $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Wait-For { $task.IsCompleted } 'the tab-close command to finish' 20 | Out-Null
        $null = $command.EndInvoke($task)
        if ($command.HadErrors) { throw ($command.Streams.Error -join ' ') }
        Wait-For {
            $open = @($ide.Documents | Where-Object { $_.FullName -ieq $path }).Count
            if ($choice -eq 'Cancel') { return $open -eq 1 -and !$ide.ActiveDocument.Saved }
            return $open -eq 0
        } "the report tab after $choice" | Out-Null
        $finished = $true
    } finally {
        try {
            if (!$finished) {
                $cancel = Find-ReportCloseButton $fileName 'Cancel'
                if ($cancel) { $cancel.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
            }
            Wait-For { $ide.SuppressUI = $suppress; return $true } 'the shell after the close dialog' 20 | Out-Null
        } catch {
            if ($finished) { throw }
            Write-Warning $_.Exception.Message
        } finally {
            if (!$task -or $task.IsCompleted) { $command.Dispose() }
        }
    }
}

# The hosted Windows runner has a service desktop. Use UI Automation there and real mouse input
# with -Mouse on a dedicated interactive desktop. Both paths operate on the installed VSIX.
function Test-CanvasAuthoring([string]$path, [switch]$Mouse) {
    # Mouse input needs an interactive desktop. Posted keys reach the focused window on the
    # service desktop too: the menu key opens the keyboard context menu and Escape cancels.
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
public static class RptCanvasMouse {
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X,Y; }
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left,Top,Right,Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct GuiThreadInfo {
        public int Size; public uint Flags; public IntPtr Active,Focus,Capture,MenuOwner,MoveSize,Caret; public Rect CaretRect;
    }
    delegate bool WindowCallback(IntPtr h, IntPtr state);
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint thread, WindowCallback fn, IntPtr state);
    [DllImport("user32.dll",SetLastError=true)] static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out int pid);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags,int dx,int dy,int data,UIntPtr extra);
    [DllImport("user32.dll",SetLastError=true)] static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll",SetLastError=true)] static extern bool PostMessage(IntPtr h, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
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
    // Press and release one key in the window that has keyboard focus on the UI thread of the given window.
    public static void Key(IntPtr window, int processId, int key) {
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
    function ClickCanvas($x, $y, [switch]$right) {
        [RptCanvasMouse]::Position($x, $y, $process.Id)
        Start-Sleep -Milliseconds 100
        if ($right) { [RptCanvasMouse]::Button(8); [RptCanvasMouse]::Button(16) }
        else { [RptCanvasMouse]::Button(2); [RptCanvasMouse]::Button(4) }
    }
    function PressKey([int]$key, $control) {
        if (!$control -or !$control.Current.HasKeyboardFocus -or $control.Current.ProcessId -ne $process.Id) {
            throw 'The expected Visual Studio control must have keyboard focus before posting a key.'
        }
        # A floating report can own the focused native window while DTE.MainWindow.HWnd is zero.
        $walker = [Windows.Automation.TreeWalker]::RawViewWalker
        while ($control -and !$control.Current.NativeWindowHandle) { $control = $walker.GetParent($control) }
        if (!$control) { throw 'No native window contains the focused Visual Studio control.' }
        [RptCanvasMouse]::Key([IntPtr]$control.Current.NativeWindowHandle, $process.Id, $key)
    }
    # A context menu is a popup window of its own.
    function Find-ThreadControl([string]$id) {
        $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), $id
        foreach ($handle in [RptCanvasMouse]::Windows($process)) {
            try {
                $window = [Windows.Automation.AutomationElement]::FromHandle($handle)
                $item = $window.FindFirst([Windows.Automation.TreeScope]::Subtree, $query)
                if ($item -and !$item.Current.IsOffscreen) { return $item }
            } catch { continue }
        }
    }
    $inlineQuery = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), 'RptStudioInlineText'
    function Find-InlineText { Find-EditorControls $inlineQuery | Select-Object -First 1 }
    # Right-click (or the menu key on the outline node) and choose Edit Text Object.
    function Edit-TextObject([string]$frameId, [string]$nodeId) {
        if ($Mouse) {
            $rect = (Editor-Control $frameId).Current.BoundingRectangle
            # A later drawing can cover part of the caption. Right-click a visible part of the text frame.
            $point = $null
            foreach ($x in @(($rect.Left + 8), ($rect.Right - 5), ($rect.Left + $rect.Width / 2))) {
                $candidate = New-Object Windows.Point ([int]$x), ([int]$rect.Top + 6)
                $hit = [Windows.Automation.AutomationElement]::FromPoint($candidate)
                while ($hit -and $hit.Current.AutomationId -ne $frameId) {
                    $hit = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($hit)
                }
                if ($hit) { $point = $candidate; break }
            }
            if (!$point) { throw "No exposed point on caption $frameId." }
            ClickCanvas $point.X $point.Y -right
        } else {
            $node = Editor-Control $nodeId
            $node.SetFocus()
            Wait-For { $node.Current.HasKeyboardFocus } 'keyboard focus on the text in the outline' | Out-Null
            PressKey 0x5D $node
        }
        $item = Wait-For { Find-ThreadControl 'RptStudioEditTextObject' } 'Edit Text Object in the context menu' 15
        $item.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Wait-For {
            $box = Find-InlineText
            if ($box -and $box.Current.HasKeyboardFocus) { $box }
        } 'focused caption box on the canvas'
    }
    function LabelText {
        (Editor-Control 'RptStudioLabelText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -replace "`r`n", "`n"
    }
    function Coordinate([string]$axis) {
        [int](Editor-Control ("RptStudioPosition" + $axis)).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    }
    function SaveCanvas {
        Wait-For { !$ide.ActiveDocument.Saved } 'unsaved canvas edit' | Out-Null
        $ide.ExecuteCommand('File.SaveSelectedItems')
        Wait-For { $ide.ActiveDocument.Saved } 'saved canvas edit' | Out-Null
    }
    # Designer Undo and Redo across Save: a caption on a staged insertion, a new paragraph that moves
    # the record ID of a later drawing with a pending style, typed keystrokes in the focused sidebar
    # label, Escape with redo steps and (with -Mouse) a canvas click that ends the label change.
    function Test-CaptionHistory([string]$file) {
        Copy-Item -LiteralPath $path -Destination $file
        Open-Report $file -Designer
        $document = $ide.ActiveDocument
        $sectionNode = 'RptStudioSection' + (Read-Report $file).Sections[$bandIndex].Id
        function Persisted([string]$name) { (Read-Report $file).Sections.Objects | Where-Object Name -ceq $name }
        function Is-Selected([string]$name) { (Editor-Control 'RptStudioSelection').Current.Name -like ($name + ' *') }
        function Has-Control([string]$id) {
            $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), $id
            [bool](Find-EditorControls $query | Select-Object -First 1)
        }
        function Select-Named([string]$name) {
            $id = (Persisted $name).Id
            (Editor-Control ('RptStudioObject' + $id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Wait-For { Is-Selected $name } "selected $name" | Out-Null
        }
        function Insert-Control([string]$kind) {
            $n = 1
            while (@((Read-Report $file).Sections.Objects.Name) -contains ($kind + $n)) { $n++ }
            $name = $kind + $n
            # Start from the report again if the shell moved focus into a tool window after Redo.
            $tool = Wait-For {
                $candidate = Editor-Control ('RptStudioTool' + $kind)
                if ($ide.ActiveDocument.FullName -ine $file -or !$candidate.Current.HasKeyboardFocus) { $document.Activate() }
                $section = Editor-Control $sectionNode
                $sectionChoice = $section.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
                if (!$sectionChoice.Current.IsSelected) { $sectionChoice.Select() }
                $candidate = Editor-Control ('RptStudioTool' + $kind)
                if (!$candidate.Current.HasKeyboardFocus) { $candidate.SetFocus() }
                $choice = $candidate.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
                if (!$choice.Current.IsSelected) { $choice.Select() }
                $focus = $candidate.Current.HasKeyboardFocus
                $enabled = $candidate.Current.IsEnabled
                $active = $ide.ActiveDocument.FullName
                if ($sectionChoice.Current.IsSelected -and $choice.Current.IsSelected -and $focus -and $enabled -and $active -ieq $file) {
                    return $candidate
                }
                throw "Section selected=$($sectionChoice.Current.IsSelected), $kind selected=$($choice.Current.IsSelected), focused=$focus, enabled=$enabled, active='$active'."
            } "ready to place $kind in $file"
            if ($kind -eq 'Text') {
                PressKey 0x0D $tool
            } else {
                # Use the original canvas-band command after Redo. Scope it to the same document as the focused tool.
                $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), ('RptStudioBand' + $bandIndex)
                $parent = $tool
                $band = $null
                while ($parent -and !$band) {
                    $band = $parent.FindFirst([Windows.Automation.TreeScope]::Descendants, $query)
                    if ($parent.Current.NativeWindowHandle) { break }
                    $parent = [Windows.Automation.TreeWalker]::RawViewWalker.GetParent($parent)
                }
                if (!$band) { throw "No report band $bandIndex belongs to the focused $kind tool in '$file'." }
                if ($Mouse) {
                    $rect = $band.Current.BoundingRectangle
                    # Place the second box directly over the first, as the band's automation command does.
                    ClickCanvas ([int]$rect.Left + 25) ([int]$rect.Top + [int][Math]::Min(8, $rect.Height / 2))
                } else {
                    $band.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                }
            }
            Wait-For {
                $selection = (Editor-Control 'RptStudioSelection').Current.Name
                if ($selection -like ($name + ' *')) { return $true }
                $checked = $tool.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
                throw "Selected '$selection' in '$($ide.ActiveDocument.Name)' after placing $name, $kind tool selected=$checked."
            } "inserted $name" | Out-Null
            $name
        }
        function Line-Width { (Editor-Control 'RptStudioLineWidth').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }

        # 1. A caption typed on an unsaved insertion, then saved. Undo both and Redo both: the staged
        # insertion plus the redone caption is the saved file, so the report must be clean again.
        $text = Insert-Control 'Text'
        $default = LabelText
        Set-EditorValue 'RptStudioLabelText' 'Staged title'
        SaveCanvas
        if ((Persisted $text).Text -cne 'Staged title') { throw 'The caption of the staged insertion was not saved.' }
        $textId = (Persisted $text).Id
        Invoke-DesignerHistory 'Edit.Undo' $sectionNode
        Wait-For { (Is-Selected $text) -and (LabelText) -ceq $default -and !$ide.ActiveDocument.Saved } 'caption Undo on the saved insertion' | Out-Null
        Invoke-DesignerHistory 'Edit.Undo' $sectionNode
        Wait-For { !(Has-Control ('RptStudioObject' + $textId)) -and !$ide.ActiveDocument.Saved } 'insertion Undo after Save' | Out-Null
        Invoke-DesignerHistory 'Edit.Redo' $sectionNode
        Wait-For { (Is-Selected $text) -and (LabelText) -ceq $default -and !$ide.ActiveDocument.Saved } 'insertion Redo with its default caption' | Out-Null
        Invoke-DesignerHistory 'Edit.Redo' $sectionNode
        Wait-For { (Is-Selected $text) -and (LabelText) -ceq 'Staged title' -and $ide.ActiveDocument.Saved } 'caption Redo on the staged insertion to the saved file' | Out-Null
        if ((Persisted $text).Text -cne 'Staged title') { throw 'Undo and Redo changed the saved caption.' }

        # 2. A box after the text in the record stream. Its style and a second paragraph of the earlier
        # caption are saved together, which moves the box record. Enter in the sidebar stores CRLF.
        $box = Insert-Control 'Box'
        SaveCanvas
        $boxBefore = Persisted $box
        if (!$boxBefore.DrawingStyle) { throw 'The inserted box has no editable drawing style.' }
        $width = [string]$boxBefore.DrawingStyle.WidthTwips
        $styled = if ($width -eq '40') { '60' } else { '40' }
        Select-Named $text
        Set-EditorValue 'RptStudioLabelText' "Staged title`r`nSecond line"
        Wait-For { !$ide.ActiveDocument.Saved } 'pending second paragraph' | Out-Null
        Select-Named $box
        Set-EditorValue 'RptStudioLineWidth' $styled
        $frameId = 'RptStudioCanvas' + $boxBefore.Id
        $beforeApply = Editor-Control $frameId
        Invoke-EditorButton 'RptStudioApplyDrawingStyle'
        # WPF queues Invoke. The rebuilt frame confirms that Apply ran before the shell saves.
        Wait-For { ![Windows.Automation.Automation]::Compare($beforeApply, (Editor-Control $frameId)) } 'applied box style' | Out-Null
        SaveCanvas
        $boxAfter = Persisted $box
        if ($boxAfter.Id -ceq $boxBefore.Id) { throw 'The added paragraph did not move the later box record; the check cannot reproduce a shifted drawing.' }
        if ([string]$boxAfter.DrawingStyle.WidthTwips -cne $styled -or (Persisted $text).Text -cne "Staged title`nSecond line") {
            throw 'The saved style or paragraphs differ.'
        }
        $boxNode = 'RptStudioObject' + $boxAfter.Id
        $textNode = 'RptStudioObject' + (Persisted $text).Id
        # The style step was recorded with the earlier record ID of the box.
        Invoke-DesignerHistory 'Edit.Undo' $boxNode
        Wait-For { (Is-Selected $box) -and (Line-Width) -ceq $width -and !$ide.ActiveDocument.Saved } 'style Undo on the moved box' | Out-Null
        Invoke-DesignerHistory 'Edit.Undo' $textNode
        Wait-For { (Is-Selected $text) -and (LabelText) -ceq 'Staged title' -and !$ide.ActiveDocument.Saved } 'paragraph Undo after Save' | Out-Null
        Invoke-DesignerHistory 'Edit.Redo' $textNode
        Wait-For { (Is-Selected $text) -and (LabelText) -ceq "Staged title`nSecond line" -and !$ide.ActiveDocument.Saved } 'paragraph Redo with the style still undone' | Out-Null
        # The caption steps show the report before the save, where the box has its earlier record ID.
        Invoke-DesignerHistory 'Edit.Redo' ('RptStudioObject' + $boxBefore.Id)
        Wait-For { (Is-Selected $box) -and (Line-Width) -ceq $styled -and $ide.ActiveDocument.Saved } 'style Redo to the saved file' | Out-Null
        # Save the undone state: the box gets its earlier record ID back. Redo then applies both to it again.
        Invoke-DesignerHistory 'Edit.Undo' $boxNode
        Invoke-DesignerHistory 'Edit.Undo' $textNode
        Wait-For { (Is-Selected $text) -and (LabelText) -ceq 'Staged title' } 'both steps undone' | Out-Null
        SaveCanvas
        $boxUndone = Persisted $box
        if ($boxUndone.Id -cne $boxBefore.Id -or [string]$boxUndone.DrawingStyle.WidthTwips -cne $width -or (Persisted $text).Text -cne 'Staged title') {
            throw 'Saving the undone steps did not write the earlier caption and style.'
        }
        Invoke-DesignerHistory 'Edit.Redo' ('RptStudioObject' + (Persisted $text).Id)
        Invoke-DesignerHistory 'Edit.Redo' ('RptStudioObject' + $boxUndone.Id)
        Wait-For { (Is-Selected $box) -and (Line-Width) -ceq $styled -and !$ide.ActiveDocument.Saved } 'both steps redone after saving their Undo' | Out-Null
        SaveCanvas
        if ([string](Persisted $box).DrawingStyle.WidthTwips -cne $styled -or (Persisted $text).Text -cne "Staged title`nSecond line") {
            throw 'Redo after saving the undone steps did not write them again.'
        }

        # 3. Keystrokes in the focused sidebar label are its own Undo while typing and one designer
        # step after the focus leaves it.
        Select-Named $text
        $start = LabelText
        $field = Editor-Control 'RptStudioLabelText'
        $field.SetFocus()
        Wait-For { $field.Current.HasKeyboardFocus } 'keyboard focus in the sidebar label' | Out-Null
        PressKey 0x58 $field # X
        PressKey 0x59 $field # Y
        Wait-For { ((LabelText) -replace 'XY', '') -ceq $start -and !$ide.ActiveDocument.Saved } 'two typed characters in the sidebar label' | Out-Null
        $typed = LabelText
        $textNode = 'RptStudioObject' + (Persisted $text).Id
        Invoke-DesignerHistory 'Edit.Undo' $textNode
        Wait-For { (Is-Selected $text) -and (LabelText) -ceq $start -and $ide.ActiveDocument.Saved } 'one Undo step for both keystrokes' | Out-Null
        # Escape of Edit Text Object restores its starting caption, adds no step and keeps Redo.
        $inline = Edit-TextObject ('RptStudioCanvas' + (Persisted $text).Id) $textNode
        $inline.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('Discarded')
        Wait-For { !$ide.ActiveDocument.Saved } 'dirty inline edit before Escape' | Out-Null
        PressKey 0x1B $inline
        Wait-For { -not (Find-InlineText) -and (LabelText) -ceq $start -and $ide.ActiveDocument.Saved } 'Escape with a pending Redo step' | Out-Null
        Invoke-DesignerHistory 'Edit.Redo' $textNode
        Wait-For { (LabelText) -ceq $typed -and !$ide.ActiveDocument.Saved } 'Redo kept after Escape' | Out-Null
        Invoke-DesignerHistory 'Edit.Undo' $textNode
        Wait-For { (LabelText) -ceq $start -and $ide.ActiveDocument.Saved } 'Undo back to the saved caption' | Out-Null

        if ($Mouse) {
            # A click on the canvas outside every frame takes the focus from the sidebar label. Then
            # designer Undo is available where the click left the focus and undoes the typed text.
            Select-Named $text
            $field = Editor-Control 'RptStudioLabelText'
            $field.SetFocus()
            Wait-For { $field.Current.HasKeyboardFocus } 'keyboard focus in the sidebar label before the canvas click' | Out-Null
            PressKey 0x5A $field # Z
            Wait-For { (LabelText) -cne $start -and !$ide.ActiveDocument.Saved } 'typed character before the canvas click' | Out-Null
            $band = (Editor-Control ('RptStudioBand' + $bandIndex)).Current.BoundingRectangle
            $frames = @((Read-Report $file).Sections[$bandIndex].Objects | Where-Object Id | ForEach-Object {
                $q = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), ('RptStudioCanvas' + $_.Id)
                Find-EditorControls $q | Select-Object -First 1 | ForEach-Object { $_.Current.BoundingRectangle }
            })
            $spot = $null
            foreach ($x in @(($band.Right - 4), ($band.Left + $band.Width / 2), ($band.Left + 4))) {
                $candidate = New-Object Windows.Point ([int]$x), ([int]($band.Bottom - 3))
                if (!($frames | Where-Object { $_.Contains($candidate) })) { $spot = $candidate; break }
            }
            if (!$spot) { throw 'No empty canvas point in the band for the focus check.' }
            ClickCanvas $spot.X $spot.Y
            Wait-For { !$field.Current.HasKeyboardFocus } 'canvas click to take the focus from the sidebar label' | Out-Null
            $ide.ExecuteCommand('Edit.Undo')
            Wait-For { (LabelText) -ceq $start -and $ide.ActiveDocument.Saved } 'designer Undo after the canvas click' | Out-Null
        }
        Close-Report $file
        Write-Host 'Verified caption, insertion and drawing-style Undo and Redo across Save, with moved record IDs, line endings and focused label keystrokes.'
    }
    # Align with Object by keyboard, as in VS Code: Escape, Apply as one Undo step, Redo, a half
    # twip, a no-op, Same width or its refusal, save and reopen; row preview hides the command.
    # The statement's first column heading lines up with the customer total in the group footer.
    function Test-AlignWithObject([string]$file) {
        Copy-Item -LiteralPath "$root/tests/fixtures/meridian/CustomerStatement.rpt" -Destination $file
        $initial = Read-Report $file
        function Find-Placed([string]$name) {
            foreach ($section in $initial.Sections) {
                $found = @($section.Objects | Where-Object Name -ceq $name)
                if ($found.Count -eq 1) { return @{ Section = $section.Name; Object = $found[0] } }
            }
            throw "The statement has no single object named $name."
        }
        $target = Find-Placed 'ColHead0'
        $reference = Find-Placed 'TotalDueAmt'
        $t = $target.Object.Bounds
        $r = $reference.Object.Bounds
        $page = [long]$initial.WidthTwips
        $twice = 2 * [long]$r.Left + $r.Width - $t.Width
        if ($twice -lt 0 -or $twice % 2 -ne 1) { throw 'The fixture no longer needs a half twip.' }
        $centered = [long](($twice + 1) / 2)
        if ($centered + $t.Width -gt $page) { throw 'The centered heading no longer fits on the page.' }
        $sameWidthFits = $centered -le 32767 -and $centered + $r.Width -le $page
        # Reference labels are "<section> <middle dot> <object>". Keep this file ASCII for Windows PowerShell.
        $dot = ' ' + [char]0x00B7 + ' '
        $referenceLabel = $reference.Section + $dot + $reference.Object.Name
        $nodeId = 'RptStudioObject' + $target.Object.Id
        function Open-AlignDialog {
            $node = Editor-Control $nodeId
            $node.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
            $node.SetFocus()
            Wait-For { $node.Current.HasKeyboardFocus } 'keyboard focus on the heading in the outline' | Out-Null
            PressKey 0x5D $node
            $command = Wait-For { Find-ThreadControl 'RptStudioAlignWithObject' } 'Align with Object in the context menu' 15
            $command.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
            $dialog = FormatControl 'RptStudioAlignObject'
            if ($dialog.Current.Name -cne 'Align with Object' -or ![RptStudioTestAutomation]::HasDisabledOwner($dialog.Current.NativeWindowHandle)) {
                throw 'Align with Object must open as an owned modal.'
            }
            Wait-For { (FormatControl 'RptStudioAlignReference').Current.HasKeyboardFocus } 'keyboard focus on the reference list' | Out-Null
        }
        function Select-AlignChoice([string]$id, [string]$text) {
            $box = FormatControl $id
            $dropdown = $box.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
            $dropdown.Expand()
            $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $text
            $option = Wait-For { $box.FindFirst([Windows.Automation.TreeScope]::Descendants, $query) } "$text in $id"
            $option.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
            if ($dropdown.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded) { $dropdown.Collapse() }
        }
        function Apply-Alignment([string]$edge) {
            Select-AlignChoice 'RptStudioAlignReference' $referenceLabel
            Select-AlignChoice 'RptStudioAlignEdge' $edge
            InvokeFormat 'RptStudioAlignApply'
        }
        function Align-Status { (FormatControl 'RptStudioAlignStatus').Current.Name }
        function Wait-Closed([string]$what) {
            Wait-For { !(FindFormatControl 'RptStudioAlignObject') } $what | Out-Null
            Wait-For {
                if ((Editor-Control $nodeId).Current.HasKeyboardFocus) { return $true }
                # Name the element that has the focus instead, for the failure message.
                $focused = [Windows.Automation.AutomationElement]::FocusedElement
                if (!$focused) { throw 'No element has keyboard focus.' }
                throw "Keyboard focus is on $($focused.Current.ControlType.ProgrammaticName) '$($focused.Current.Name)' ($($focused.Current.AutomationId))."
            } "keyboard focus back on the heading after $what" | Out-Null
        }

        Open-Report $file -Designer
        # Escape leaves no edit. The heading is not its own reference; the total is offered.
        Open-AlignDialog
        $listItem = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::ListItem)
        $referenceBox = FormatControl 'RptStudioAlignReference'
        $referenceList = $referenceBox.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $referenceList.Expand()
        # The list creates its items when it opens.
        $offered = @(Wait-For {
            $names = @($referenceBox.FindAll([Windows.Automation.TreeScope]::Descendants, $listItem) | ForEach-Object { $_.Current.Name })
            if ($names.Count) { ,$names }
        } 'the offered references')
        $referenceList.Collapse()
        if ($offered -cnotcontains $referenceLabel) { throw "The total is not offered: $($offered -join ', ')" }
        if ($offered | Where-Object { $_ -ceq ($target.Section + $dot + 'ColHead0') -or $_ -clike ($target.Section + $dot + '*(ColHead0)*') }) {
            throw 'The heading is offered as its own reference.'
        }
        $referenceBox = Wait-For {
            $box = FormatControl 'RptStudioAlignReference'
            if (!$box.Current.HasKeyboardFocus) { $box.SetFocus() }
            if ($box.Current.HasKeyboardFocus) { $box }
        } 'keyboard focus on the reference list before Escape'
        PressKey 0x1B $referenceBox
        Wait-Closed 'Escape'
        if (!$ide.ActiveDocument.Saved -or (Coordinate 'Left') -ne $t.Left) { throw 'Escape left an edit.' }

        # Apply is one pending bounds edit and one designer Undo step. The half twip rounds up.
        Open-AlignDialog
        Apply-Alignment 'Horizontal centers'
        Wait-Closed 'Apply'
        if ((Coordinate 'Left') -ne $centered -or (Coordinate 'Top') -ne $t.Top -or (Coordinate 'Width') -ne $t.Width -or $ide.ActiveDocument.Saved) {
            throw "Horizontal centers did not move the heading to $centered twips alone."
        }
        Invoke-DesignerHistory 'Edit.Undo' $nodeId
        Wait-For { (Coordinate 'Left') -eq $t.Left -and $ide.ActiveDocument.Saved } 'one Undo step for the alignment' | Out-Null
        Invoke-DesignerHistory 'Edit.Redo' $nodeId
        Wait-For { (Coordinate 'Left') -eq $centered -and !$ide.ActiveDocument.Saved } 'Redo of the alignment' | Out-Null

        # The same alignment again changes nothing and says so. Same width follows it, or is refused.
        Open-AlignDialog
        Apply-Alignment 'Horizontal centers'
        Wait-For { (Align-Status) -like 'Already aligned*' } 'a no-op that says so' | Out-Null
        InvokeFormat 'RptStudioAlignCancel'
        Wait-Closed 'Cancel'
        Open-AlignDialog
        Apply-Alignment 'Same width'
        $width = $t.Width
        if ($sameWidthFits) {
            Wait-Closed 'Same width'
            $width = $r.Width
        } else {
            Wait-For { (Align-Status) -like '*right edge of the page*' } 'a refused overflow' | Out-Null
            InvokeFormat 'RptStudioAlignCancel'
            Wait-Closed 'Cancel after a refusal'
        }
        if ((Coordinate 'Width') -ne $width -or (Coordinate 'Left') -ne $centered) { throw 'Same width changed the wrong bounds.' }
        SaveCanvas
        $saved = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'ColHead0'
        if ($saved.Bounds.Left -ne $centered -or $saved.Bounds.Top -ne $t.Top -or $saved.Bounds.Width -ne $width -or $saved.Bounds.Height -ne $t.Height) {
            throw 'The saved heading has other bounds than the alignment.'
        }
        Close-Report $file
        Open-Report $file -Designer
        $nodeId = 'RptStudioObject' + $saved.Id
        (Editor-Control $nodeId).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Wait-For { (Coordinate 'Left') -eq $centered } 'the reopened aligned heading' | Out-Null

        # Row preview offers no alignment or position edits.
        $boundsControls = @('RptStudioPositionLeft', 'RptStudioPositionTop', 'RptStudioPositionWidth',
            'RptStudioPositionHeight', 'RptStudioApplyBounds')
        $preview = (Editor-Control 'RptStudioRowPreview').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $preview.Expand()
        Invoke-EditorButton 'RptStudioCalculateRow'
        Wait-For { (Editor-Control $nodeId).Current.ItemStatus -like '*row preview*' } 'the heading in row preview' | Out-Null
        foreach ($controlId in $boundsControls) {
            Wait-For { !(Editor-Control $controlId).Current.IsEnabled } "disabled $controlId in row preview" | Out-Null
        }
        $node = Editor-Control $nodeId
        $node.SetFocus()
        Wait-For { $node.Current.HasKeyboardFocus } 'keyboard focus on the heading in row preview' | Out-Null
        PressKey 0x5D $node
        Wait-For { Find-ThreadControl 'RptStudioObjectFormat' } 'the context menu in row preview' 15 | Out-Null
        if (Find-ThreadControl 'RptStudioAlignWithObject') { throw 'Row preview offers Align with Object.' }
        PressKey 0x1B ([Windows.Automation.AutomationElement]::FocusedElement)
        Wait-For { !(Find-ThreadControl 'RptStudioObjectFormat') } 'the closed context menu' | Out-Null
        Set-EditorValue 'RptStudioRowInput' '{"RecordNumber":2}'
        Wait-For {
            (Editor-Control $nodeId).Current.ItemStatus -notlike '*row preview*' -and
                (Editor-Control 'RptStudioApplyBounds').Current.IsEnabled
        } 'changing the input cleared the earlier row and restored design controls' | Out-Null
        Invoke-EditorButton 'RptStudioCalculateRow'
        Wait-For { (Editor-Control $nodeId).Current.ItemStatus -like '*row preview*' } 'recalculated the edited row' | Out-Null
        $preview.Collapse()
        foreach ($controlId in $boundsControls) {
            Wait-For { (Editor-Control $controlId).Current.IsEnabled } "enabled $controlId back in design" | Out-Null
        }
        if ((Coordinate 'Left') -ne $centered -or !$ide.ActiveDocument.Saved) { throw 'Row preview changed the saved heading.' }
        Close-Report $file
        Write-Host "Aligned ColHead0 with TotalDueAmt at $centered twips by keyboard: Escape, apply, one Undo step, Redo, no-op, same width, save and reopen; row preview hides the command."
    }
    . "$PSScriptRoot/Test-PrintDateAndTime.ps1"
    Test-PrintDateAndTime $path
    . "$PSScriptRoot/Test-ParameterFields.ps1"
    Test-ParameterFields $path
    . "$PSScriptRoot/Test-ConditionalDecimals.ps1"
    Test-ConditionalDecimals "$root/tests/fixtures/meridian/BasicSyntax.rpt"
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
        $nodeId = 'RptStudioObject' + $added[0].Id
        # The Edit Text Object workflow starts from the clean report that SaveCanvas just wrote.
        if (!$ide.ActiveDocument.Saved) { throw 'The report is not clean before Edit Text Object.' }
        $start = 'Inserted text survived reopening'
        # Edit Text Object edits the caption on the canvas. It opens no Format Editor.
        $inline = Edit-TextObject $frameId $nodeId
        if (FindFormatControl 'RptStudioFormatEditor') { throw 'Edit Text Object opened the Format Editor.' }
        if ($inline.Current.Name -cne ('Text of ' + $names.Text)) { throw 'The caption box has the wrong accessible name.' }
        $box = $inline.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        if ($box.Current.Value -cne $start) { throw 'The caption box did not start with the caption.' }
        # The first change marks the clean report dirty at once: Save is available and Close asks to save.
        $box.SetValue('Cancel this edit')
        Wait-For { !$ide.ActiveDocument.Saved } 'dirty report after the first change in the caption box' | Out-Null
        if (!(Find-InlineText)) { throw 'The first change closed the caption box.' }
        if ((LabelText) -cne 'Cancel this edit') { throw 'The first change in the caption box did not reach the pending edits.' }
        # Escape as the only change puts back the caption and leaves the report clean.
        PressKey 0x1B $inline
        Wait-For { -not (Find-InlineText) } 'Escape to close the caption box' | Out-Null
        Wait-For { (Editor-Control $nodeId).Current.HasKeyboardFocus } 'keyboard focus back on the text after Escape' | Out-Null
        if ((LabelText) -cne $start) { throw 'Escape did not put back the caption.' }
        Wait-For { $ide.ActiveDocument.Saved } 'clean report after Escape as the only change' | Out-Null
        # Text edited back to the original caption is no change either.
        $box = (Edit-TextObject $frameId $nodeId).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        $box.SetValue($start + ' and more')
        Wait-For { !$ide.ActiveDocument.Saved } 'dirty report while the caption differs' | Out-Null
        $box.SetValue($start)
        Wait-For { $ide.ActiveDocument.Saved } 'clean report after editing back to the original caption' | Out-Null
        (Editor-Control $nodeId).SetFocus()
        Wait-For { -not (Find-InlineText) } 'focus change to end the unchanged caption box' | Out-Null
        if (!$ide.ActiveDocument.Saved -or (LabelText) -cne $start) { throw 'Ending an unchanged caption edit changed the report.' }
        # A plain caption can grow from one line to multiple native paragraphs.
        $box = (Edit-TextObject $frameId $nodeId).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        $box.SetValue('Edited on the canvas')
        $inline = Find-InlineText
        PressKey 0x23 $inline # End
        PressKey 0x0D $inline # Enter
        Wait-For { ($box.Current.Value -replace "`r`n", "`n") -ceq "Edited on the canvas`n" } 'Enter inserts a new paragraph in the caption' | Out-Null
        $multiline = "Edited on the canvas`r`n`r`nLast`tline " + [char]0x03A9 + [char]::ConvertFromUtf32(0x1F600)
        $box.SetValue($multiline)
        (Editor-Control $nodeId).SetFocus()
        Wait-For { -not (Find-InlineText) } 'focus change to apply the caption box' | Out-Null
        Wait-For {
            $value = LabelText
            ($value -replace "`r`n", "`n") -ceq ($multiline -replace "`r`n", "`n")
        } 'applied multiline caption' | Out-Null
        SaveCanvas
        $written = (Read-Report $path).Sections[$bandIndex].Objects | Where-Object Name -ceq $names.Text
        if (($written.Text -replace "`r`n", "`n") -cne ($multiline -replace "`r`n", "`n")) { throw 'The saved multiline caption differs.' }
        # On a clean report, Save with the box still open writes its first change.
        $box = (Edit-TextObject $frameId $nodeId).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        $box.SetValue('Saved while editing')
        SaveCanvas
        Wait-For { -not (Find-InlineText) } 'save to close the open caption box' | Out-Null
        $written = (Read-Report $path).Sections[$bandIndex].Objects | Where-Object Name -ceq $names.Text
        if ($written.Text -cne 'Saved while editing') { throw 'Saving while editing did not write the typed caption.' }
        Invoke-DesignerHistory 'Edit.Undo' $nodeId
        Wait-For { ((LabelText) -replace "`r`n", "`n") -ceq ($multiline -replace "`r`n", "`n") -and !$ide.ActiveDocument.Saved } 'undo of the complete saved inline session' | Out-Null
        Invoke-DesignerHistory 'Edit.Redo' $nodeId
        Wait-For { (LabelText) -ceq 'Saved while editing' -and $ide.ActiveDocument.Saved } 'redo of the saved inline caption' | Out-Null
        # Close a dirty caption through the same dialog that the user sees when closing the tab.
        $savedHash = (Get-FileHash -LiteralPath $path).Hash
        $box = (Edit-TextObject $frameId $nodeId).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        $box.SetValue('Closed while editing')
        Wait-For { !$ide.ActiveDocument.Saved } 'dirty report that Close asks to save' | Out-Null
        if (!(Find-InlineText)) { throw 'The caption box closed before the report.' }
        Close-EditedReport $path 'Cancel'
        if ((LabelText) -cne 'Closed while editing' -or (Get-FileHash -LiteralPath $path).Hash -cne $savedHash) {
            throw 'Cancel did not preserve the pending caption and the saved file.'
        }
        Close-EditedReport $path 'Save'
        Open-Report $path -Designer
        $layout = Read-Report $path
        $reopened = @($layout.Sections[$bandIndex].Objects | Where-Object Name -ceq $names.Text)
        if ($reopened.Count -ne 1 -or $reopened[0].Text -cne 'Closed while editing') { throw 'Close with Save did not write the caption typed in the open box.' }
        if (!$ide.ActiveDocument.Saved) { throw 'The reopened report is dirty.' }
        $frameId = 'RptStudioCanvas' + $reopened[0].Id
        $nodeId = 'RptStudioObject' + $reopened[0].Id
        (Editor-Control $nodeId).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Wait-For { (LabelText) -ceq 'Closed while editing' } 'reopened caption in the designer' | Out-Null
        $savedHash = (Get-FileHash -LiteralPath $path).Hash
        $box = (Edit-TextObject $frameId $nodeId).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        $box.SetValue('Discard this caption')
        Wait-For { !$ide.ActiveDocument.Saved } 'dirty report before discarding the caption' | Out-Null
        Close-EditedReport $path "Don't Save"
        if ((Get-FileHash -LiteralPath $path).Hash -cne $savedHash) { throw "Don't Save changed the saved file." }
        Open-Report $path -Designer
        (Editor-Control $nodeId).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Wait-For { $ide.ActiveDocument.Saved -and (LabelText) -ceq 'Closed while editing' } 'last saved caption after discarding' | Out-Null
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
        # A static text object has six literal font controls and no font conditions.
        (FormatControl 'RptStudioFormatTabFont').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $null = FormatControl 'RptStudioFormatValue_FontSize'
        $fontControls = @((FormatControl 'RptStudioFormatTabs').FindAll([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.AutomationId })
        $values = @($fontControls | Where-Object { $_ -like 'RptStudioFormatValue_*' })
        $conditions = @($fontControls | Where-Object { $_ -like 'RptStudioFormatCondition_*' })
        if ($values.Count -ne 6 -or $conditions.Count -ne 0) {
            throw "The text Font tab must offer six literal controls and no formula buttons: $($values -join ', ') / $($conditions -join ', ')"
        }
        (FormatControl 'RptStudioFormatValue_FontSize').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('14')
        InvokeFormat 'RptStudioFormatOK'
        Wait-For { -not (FindFormatControl 'RptStudioFormatEditor') } 'apply the object format' | Out-Null
        SaveCanvas
        $changed = (Read-Report $path).Sections.Objects | Where-Object Name -ceq $names.Text
        if ($changed.SuppressFormula -cne 'False' -or $changed.Font.Size -ne 14 -or ($changed.FormatRules | Where-Object { $_.Property -eq 'FontSize' -and $_.Formula })) {
            throw 'The native format dialog did not persist the conditional Suppress and the literal font size.'
        }
        (Editor-Control ('RptStudioCanvas' + $changed.Id)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $savedLimit = FormatControl 'RptStudioFormatValue_MaxLines'
        if (!$savedLimit.Current.IsEnabled -or $savedLimit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -cne '2') {
            throw 'The saved text did not reopen with its two-line limit enabled.'
        }
        InvokeFormat 'RptStudioFormatCancel'
        Wait-For { -not (FindFormatControl 'RptStudioFormatEditor') } 'return from the saved text format' | Out-Null
        Write-Host 'Installed Visual Studio edited the text in place from a clean report (dirty at once, Escape and edit-back clean, save and close while editing), saved its Suppress condition and literal size, and reopened the two-line limit.'
    }
    # Shared keyboard and history acceptance flow: insert a Box, verify outline focus, move with
    # arrow keys to the section bounds (checking no-op clamping and canvas focus), delete with the
    # keyboard, then step through Undo and Redo without manually refocusing between steps, save
    # and reopen.
    function Test-KeyboardAndHistory([string]$file) {
        Copy-Item -LiteralPath $path -Destination $file
        Open-Report $file -Designer
        $initial = Read-Report $file
        $section = $initial.Sections[0]
        $n = 1
        while (@($initial.Sections.Objects.Name) -contains ('Box' + $n)) { $n++ }
        $boxName = 'Box' + $n
        function Selected-Text { (Editor-Control 'RptStudioSelection').Current.Name }
        function Focused-Summary {
            $focused = [Windows.Automation.AutomationElement]::FocusedElement
            if (!$focused) { return 'none' }
            "$($focused.Current.ControlType.ProgrammaticName) '$($focused.Current.Name)' ($($focused.Current.AutomationId))"
        }
        function Wait-OutlineFocus([string]$expectedId, [string]$what) {
            Wait-For {
                $focused = [Windows.Automation.AutomationElement]::FocusedElement
                if (!$focused) { throw 'No element has keyboard focus.' }
                if ($expectedId) {
                    if ($focused.Current.AutomationId -ceq $expectedId) { return $true }
                } elseif ($focused.Current.ControlType -eq [Windows.Automation.ControlType]::TreeItem -and
                    $focused.Current.AutomationId -like 'RptStudio*') {
                    return $true
                }
                throw "Keyboard focus is on $(Focused-Summary)."
            } "outline keyboard focus after $what" | Out-Null
        }

        # 1. Insert a Box and confirm keyboard focus lands on its new outline node.
        (Editor-Control 'RptStudioToolBox').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        (Editor-Control 'RptStudioBand0').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Wait-For { (Selected-Text) -like ($boxName + ' *') -and !$ide.ActiveDocument.Saved } "inserted $boxName" | Out-Null
        $boxStartLeft = Coordinate 'Left'
        $boxStartTop = Coordinate 'Top'
        $boxWidth = Coordinate 'Width'
        $boxHeight = Coordinate 'Height'
        Wait-OutlineFocus '' "inserting $boxName"
        $insertedNodeId = [Windows.Automation.AutomationElement]::FocusedElement.Current.AutomationId
        if ($insertedNodeId -notlike 'RptStudioObject*') {
            throw "Expected outline object focus after insert, got '$insertedNodeId'."
        }

        # 2. Focus the canvas paper and nudge with ArrowRight (15 twips) and ArrowDown (15 twips),
        # then position near the right edge and clamp with ArrowRight.
        $paper = Editor-Control 'RptStudioCanvasPaper'
        $paper.SetFocus()
        Wait-For { $paper.Current.HasKeyboardFocus } 'keyboard focus on the report canvas' | Out-Null
        PressKey 0x27 $paper # ArrowRight
        Wait-For { (Coordinate 'Left') -eq ($boxStartLeft + 15) -and (Coordinate 'Top') -eq $boxStartTop } 'ArrowRight moved 15 twips' | Out-Null
        Wait-For { (Editor-Control 'RptStudioCanvasPaper').Current.HasKeyboardFocus } 'canvas kept focus after ArrowRight' | Out-Null
        PressKey 0x28 (Editor-Control 'RptStudioCanvasPaper') # ArrowDown
        Wait-For { (Coordinate 'Top') -eq ($boxStartTop + 15) } 'ArrowDown moved 15 twips' | Out-Null
        $afterStepLeft = Coordinate 'Left'
        $afterStepTop = Coordinate 'Top'
        # Jump close to the right edge through Apply bounds, then nudge to the exact page edge with ArrowRight.
        $pageLimit = [int][Math]::Min([double]32767, [Math]::Floor([Math]::Min(4800.0, [Math]::Max(240.0, $initial.WidthTwips / 15.0)) * 15.0) - $boxWidth)
        $nearEdge = [Math]::Max($afterStepLeft, $pageLimit - 10)
        Set-EditorValue 'RptStudioPositionLeft' ([string]$nearEdge)
        Invoke-EditorButton 'RptStudioApplyBounds'
        Wait-For { (Coordinate 'Left') -eq $nearEdge } 'positioned Box near the right edge' | Out-Null
        $paper = Editor-Control 'RptStudioCanvasPaper'
        $paper.SetFocus()
        Wait-For { $paper.Current.HasKeyboardFocus } 'canvas focus before edge nudge' | Out-Null
        PressKey 0x27 $paper # ArrowRight clamps at pageLimit
        Wait-For { (Coordinate 'Left') -eq $pageLimit } "ArrowRight clamped at $pageLimit" | Out-Null
        # One more ArrowRight at the page edge is a no-op and adds no Undo step.
        PressKey 0x27 (Editor-Control 'RptStudioCanvasPaper')
        Start-Sleep -Milliseconds 150
        if ((Coordinate 'Left') -ne $pageLimit) { throw 'ArrowRight past the page edge changed Left.' }

        # 3. Delete with keyboard while canvas has focus and verify outline focus after Delete.
        PressKey 0x2E (Editor-Control 'RptStudioCanvasPaper') # Delete
        Wait-For { (Selected-Text) -notlike ($boxName + ' *') -and !$ide.ActiveDocument.Saved } "keyboard Delete removed $boxName" | Out-Null
        Wait-OutlineFocus '' "deleting $boxName"

        # 4. Undo Delete, Undo edge nudge, Redo edge nudge, Redo Delete without manual refocus.
        $ide.ExecuteCommand('Edit.Undo')
        Wait-For { (Selected-Text) -like ($boxName + ' *') -and (Coordinate 'Left') -eq $pageLimit -and (Coordinate 'Top') -eq $afterStepTop } 'Undo restored Box at page edge' | Out-Null
        Wait-OutlineFocus '' 'structural Undo of Delete'
        $restoredNodeId = [Windows.Automation.AutomationElement]::FocusedElement.Current.AutomationId
        $ide.ExecuteCommand('Edit.Undo')
        Wait-For { (Selected-Text) -like ($boxName + ' *') -and (Coordinate 'Left') -eq $nearEdge } 'Undo stepped back the edge nudge' | Out-Null
        Wait-OutlineFocus $restoredNodeId 'non-structural Undo of arrow nudge'
        $ide.ExecuteCommand('Edit.Redo')
        Wait-For { (Selected-Text) -like ($boxName + ' *') -and (Coordinate 'Left') -eq $pageLimit } 'Redo restored the edge nudge' | Out-Null
        Wait-OutlineFocus $restoredNodeId 'non-structural Redo of arrow nudge'
        $ide.ExecuteCommand('Edit.Redo')
        Wait-For { (Selected-Text) -notlike ($boxName + ' *') } 'Redo deleted Box again' | Out-Null
        Wait-OutlineFocus '' 'structural Redo of Delete'

        # 5. Undo Delete once, save, close and reopen at the clamped bounds.
        $ide.ExecuteCommand('Edit.Undo')
        Wait-For { (Selected-Text) -like ($boxName + ' *') -and (Coordinate 'Left') -eq $pageLimit } 'Undo restored Box for save' | Out-Null
        Wait-OutlineFocus '' 'Undo before save'
        SaveCanvas
        Close-Report $file
        Open-Report $file -Designer
        $reopened = (Read-Report $file).Sections[0].Objects | Where-Object Name -ceq $boxName
        if (!$reopened -or $reopened.Bounds.Left -ne $pageLimit -or $reopened.Bounds.Top -ne $afterStepTop -or
            $reopened.Bounds.Width -ne $boxWidth -or $reopened.Bounds.Height -ne $boxHeight) {
            throw "Reopened $boxName bounds did not match ($pageLimit, $afterStepTop, $boxWidth, $boxHeight)."
        }
        if (!$ide.ActiveDocument.Saved) { throw 'Reopened report is dirty.' }
        Close-Report $file
        Write-Host "Verified keyboard and history flow on ${boxName}: insert focus, ArrowRight/ArrowDown nudges, edge clamp, Delete focus, structural and bounds Undo/Redo focus, save and reopen at Left=$pageLimit Top=$afterStepTop."
    }
    Close-Report $path
    Open-Report $path -Designer
    $section = (Read-Report $path).Sections[$bandIndex]
    $text = $section.Objects | Where-Object Name -ceq $names.Text
    if ($text.Bounds.Left -ne $movedLeft -or $text.Text -cne 'Closed while editing') { throw 'Lost the moved text or its caption.' }
    if (@($section.Objects).Count -ne $initial.Sections[$bandIndex].Objects.Count + 3) { throw 'Unexpected object count after reopening.' }
    Close-Report $path
    Write-Host "Inserted text, line and box, edited the caption in place and reopened the moved text at $movedLeft twips."
    Test-CaptionHistory (Join-Path (Split-Path $path) 'Caption staging.rpt')
    Test-AlignWithObject (Join-Path (Split-Path $path) 'Align staging.rpt')
    Test-KeyboardAndHistory (Join-Path (Split-Path $path) 'Keyboard history staging.rpt')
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
    # A database field keeps its conditional font size, unlike a static text object.
    (Editor-Control ('RptStudioCanvas' + $added[0].Id)).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = FormatControl 'RptStudioFormatEditor'
    (FormatControl 'RptStudioFormatTabFont').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    InvokeFormat 'RptStudioFormatCondition_FontSize'
    (FormatControl 'RptStudioPropertyFormulaText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('18')
    InvokeFormat 'RptStudioPropertyFormulaCheck'
    Wait-For { (FormatControl 'RptStudioPropertyFormulaStatus').Current.Name -eq 'Formula checked.' } 'valid field font size formula' | Out-Null
    InvokeFormat 'RptStudioPropertyFormulaOK'
    Wait-For { -not (FindFormatControl 'RptStudioPropertyFormula') } 'return from the field size formula' | Out-Null
    InvokeFormat 'RptStudioFormatOK'
    Wait-For { -not (FindFormatControl 'RptStudioFormatEditor') } 'apply the field format' | Out-Null
    Wait-For { !$ide.ActiveDocument.Saved } 'unsaved field format' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved field format' | Out-Null
    Close-Report $path
    Open-Report $path -Designer
    $formatted = (Read-Report $path).Sections[0].Objects | Where-Object Name -ceq $name
    if (($formatted.FormatRules | Where-Object Property -eq 'FontSize').Formula -cne '18') { throw 'The database field did not reopen with its font size formula.' }
    Close-Report $path
    Write-Host 'Selected, placed, saved and reopened a qualified database field, and saved its font size formula in Visual Studio.'
}
