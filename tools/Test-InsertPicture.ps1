function Test-InsertPicture([string]$template, [string]$mark) {
    $file = Join-Path $temp 'Picture placement.rpt'
    Copy-Item $template $file
    $image = Join-Path $temp 'Four colors.png'
    Copy-Item -LiteralPath $mark -Destination $image
    Open-Report $file -Designer
    (Editor-Control 'RptStudioToolPicture').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-EditorButton 'RptStudioBand0'
    $dialog = Wait-For {
        $handle = [RptStudioTestAutomation]::FindFileDialog($process, 'Insert picture')
        if ($handle -ne [IntPtr]::Zero) { $handle }
    } 'picture file picker'
    Wait-For { [RptStudioTestAutomation]::SetFileName($dialog, $image) } 'picture filename in the Windows picker' | Out-Null
    if (![RptStudioTestAutomation]::AcceptFileDialog($dialog)) { throw 'Could not select the test picture.' }
    Wait-For { [RptStudioTestAutomation]::FindFileDialog($process, 'Insert picture') -eq [IntPtr]::Zero } 'Windows picker to accept the picture path' | Out-Null
    Wait-For { $ide.ActiveDocument.FullName -eq $file -and $ide.ActiveDocument.Saved -eq $false -and
        (Editor-Control 'RptStudioSelection').Current.Name -like 'Picture1 *' } 'selected picture in the active report' | Out-Null
    # Closing the file picker can leave the report disabled for one more UI dispatch.
    # Resolve the active control again after activation instead of holding the old UIA element.
    function Invoke-PictureHistory([string]$command, [bool]$savedBefore) {
        $selector = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'RptStudioToolSelect')
        Wait-For {
            if ($ide.ActiveDocument.FullName -ne $file -or $ide.ActiveDocument.Saved -ne $savedBefore) { return $false }
            $ide.ActiveDocument.Activate()
            foreach ($tool in Find-EditorControls $selector) {
                if ($tool.Current.IsOffscreen -or !$tool.Current.IsEnabled -or !$tool.Current.IsKeyboardFocusable) { continue }
                $tool.SetFocus()
                if (!$tool.Current.HasKeyboardFocus -or !$ide.Commands.Item($command).IsAvailable) { continue }
                # The shell can still refuse the command after IsAvailable. Wait-For may retry
                # only while the same report is in its original state.
                if ($ide.ActiveDocument.FullName -ne $file -or $ide.ActiveDocument.Saved -ne $savedBefore) { return $false }
                $ide.ExecuteCommand($command)
                return $true
            }
            return $false
        } "$command in the active picture designer" | Out-Null
    }

    # The size box has its own edit history. Focus the designer toolbar to undo the placement.
    Invoke-PictureHistory 'Edit.Undo' $false
    Wait-For { $ide.ActiveDocument.FullName -eq $file -and $ide.ActiveDocument.Saved } 'undo picture' | Out-Null
    Invoke-PictureHistory 'Edit.Redo' $true
    Wait-For { $ide.ActiveDocument.FullName -eq $file -and $ide.ActiveDocument.Saved -eq $false -and
        (Editor-Control 'RptStudioSelection').Current.Name -like 'Picture1 *' } 'redo picture' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Sections[0].Objects[0].Name -ceq 'Picture1' } 'saved picture' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    $logo = (Read-Report $file).Sections[0].Objects[0]
    if ($logo.Kind -cne 'Picture' -or $logo.Bounds.Width -ne 1440 -or $logo.Bounds.Height -ne 720) { throw 'Reopened picture has incorrect bounds.' }
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq 'Page 1 of 1' } 'picture page' | Out-Null
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{1 = ''} {
        param($page)
        Add-Type -AssemblyName System.Drawing
        $stream = [IO.MemoryStream]::new([Convert]::FromBase64String($page.Image))
        try {
            $bitmap = [Drawing.Bitmap]::new($stream)
            try {
                $scale = $bitmap.Width / 612.0
                foreach ($sample in @(@(18,9,216,31,40),@(54,9,24,151,64),@(18,27,26,83,197),@(54,27,255,228,142))) {
                    $pixel = $bitmap.GetPixel([int]((12+$sample[0])*$scale),[int]((12+$sample[1])*$scale))
                    if ($pixel.R -ne $sample[2] -or $pixel.G -ne $sample[3] -or $pixel.B -ne $sample[4]) {
                        throw 'An exported picture quadrant has the wrong color or position.'
                    }
                }
            } finally { $bitmap.Dispose() }
        } finally { $stream.Dispose() }
    }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio inserted, undid and reopened the native picture and exported all four colors in position.'
}
