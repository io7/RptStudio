function Test-BlankReport {
    $file = Join-Path $temp 'Quarterly report.rpt'
    $caption = 'Quarterly totals'
    $command = $ide.Commands.Item('{64C181C2-0A31-4845-9EB6-410694D9C55B}', 0x0100)
    $ide.ExecuteCommand($command.Name)
    $dialog = Wait-For {
        $handle = [RptStudioTestAutomation]::FindFileDialog($process, 'Create blank report')
        if ($handle -ne [IntPtr]::Zero) { $handle }
    } 'new report file picker'
    $window = [Windows.Automation.AutomationElement]::FromHandle($dialog)
    $query = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::Edit)
    $filename = Wait-For {
        foreach ($edit in $window.FindAll([Windows.Automation.TreeScope]::Descendants, $query)) {
            $value = $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
            if ($value.Current.Value -like '*Report.rpt') { return $value }
        }
    } 'suggested report filename'
    $filename.SetValue($file)
    if (![RptStudioTestAutomation]::AcceptFileDialog($dialog)) { throw 'Could not create the new report.' }
    Wait-For { (Test-Path $file) -and $ide.ActiveDocument.FullName -eq $file } 'new report in the Visual Studio designer' | Out-Null
    $bands = (Read-Report $file).Sections
    if (($bands.Name -join ',') -cne 'Report header,Page header,Details,Report footer,Page footer' -or
        @($bands | Where-Object { !$_.CanInsert -or $_.Objects.Count -gt 0 }).Count) { throw 'New report has unexpected sections or objects.' }
    (Editor-Control 'RptStudioToolText').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-EditorButton 'RptStudioBand0'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like 'Text1 *' } 'first new object' | Out-Null
    Set-EditorValue 'RptStudioLabelText' $caption
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Sections[0].Objects[0].Text -ceq $caption } 'saved first report heading' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq 'Page 1 of 1' } 'one printed page' | Out-Null
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{1 = $caption}
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio created a blank native report, saved its first heading, reopened it and exported one page.'
}
