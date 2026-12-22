function Connect-SqlFixture([string]$server) {
    $inputPattern = [Windows.Automation.ValuePattern]::Pattern
    $hostBox = (FormatControl 'RptStudioSqlServerServer').GetCurrentPattern($inputPattern)
    $dbBox = (FormatControl 'RptStudioSqlServerDatabase').GetCurrentPattern($inputPattern)
    if ($hostBox.Current.Value -or $dbBox.Current.Value) { throw 'A connection was preselected.' }
    $hostBox.SetValue($server)
    $dbBox.SetValue('tempdb')
    InvokeFormat 'RptStudioSqlServerOK'
    Wait-SqlCatalog
}
# The dialog closes when the catalog has loaded. Otherwise report the ODBC code that it shows.
function Wait-SqlCatalog {
    $result = Wait-For {
        if (!(FindFormatControl 'RptStudioSqlServerServer')) { return 'Loaded' }
        $status = FindFormatControl 'RptStudioSqlServerStatus'
        if ($status -and $status.Current.Name -cmatch 'ODBC [A-Z0-9]{5} \(-?[0-9]+\)') { return $Matches[0] }
    } 'SQL Server catalog to load' 45
    if ($result -ne 'Loaded') { throw "SQL Server catalog failed. $result" }
}

# Use the installed editor with a fresh per-run local database. No caller-supplied connection.
function Test-SqlServer {
    & "$PSScriptRoot/New-SqlServerFixture.ps1"
    $server = $env:RPTSTUDIO_TEST_LOCALDB
    if ($server -cnotmatch '^\(localdb\)\\RptStudioTest[a-f0-9]{32}$') { throw 'Unexpected test instance.' }

    $folder = New-Item -Type Directory -Path (Join-Path $temp 'SQL preview')
    $start = Join-Path $folder 'Source.rpt'
    $file = Join-Path $folder 'Report.rpt'
    Copy-Item $anchor $start
    Open-Report $start -Designer
    $command = $ide.Commands.Item('{64C181C2-0A31-4845-9EB6-410694D9C55B}', 0x0102)
    $ide.ExecuteCommand($command.Name)
    InvokeFormat 'RptStudioSqlServerCancel'
    Wait-For { !(FindFormatControl 'RptStudioSqlServerServer') } 'dismissed SQL Server connection' | Out-Null
    if (Test-Path $file) { throw 'Cancel created a file.' }

    $ide.ExecuteCommand($command.Name)
    Connect-SqlFixture $server
    InvokeFormat 'RptStudioSqlServerFieldsNone'
    Wait-For { !(FormatControl 'RptStudioSqlServerFieldsOK').Current.IsEnabled } 'empty selection' | Out-Null
    (FormatControl 'RptStudioSqlServerFieldsField1').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Wait-For { (FormatControl 'RptStudioSqlServerFieldsStatus').Current.Name -like '1 of 7 selected*' } 'one supported column' | Out-Null
    InvokeFormat 'RptStudioSqlServerFieldsOK'
    $dialog = Wait-For {
        $handle = [RptStudioTestAutomation]::FindFileDialog($process, 'Create report from SQL Server')
        if ($handle -ne [IntPtr]::Zero) { $handle }
    } 'SQL Server report file picker'
    if (![RptStudioTestAutomation]::AcceptFileDialog($dialog)) { throw 'Could not save the SQL Server report.' }
    Wait-For { Test-Path $file } 'native SQL Server report on disk' | Out-Null
    Wait-For { $ide.ActiveDocument.FullName -eq $file } 'new SQL Server report in the designer' | Out-Null
    if (((Read-Report $file).DatabaseFields -join ',') -cne 'Entries.Label') { throw 'Unexpected SQL Server fields.' }
    # A newly created document starts with Report tools collapsed. Show its selection inspector.
    Open-Report $file -Designer
    Select-FieldSource 'Entries.Label'
    Invoke-EditorButton 'RptStudioBand2'
    Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like 'Field1 *' } 'new detail field' | Out-Null
    Wait-For { $ide.ActiveDocument.FullName -eq $file -and !$ide.ActiveDocument.Saved } 'unsaved SQL Server detail field' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved -and (Read-Report $file).Sections[2].Objects[0].Binding -ceq 'Entries.Label' } 'saved label field' | Out-Null
    Close-Report $file
    $hash = (Get-FileHash $file).Hash
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' } 'first preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Invoke-EditorButton 'RptStudioPrintSqlServer'
    Connect-SqlFixture $server
    InvokeFormat 'RptStudioSqlServerOrderOK'
    Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name -like 'Loaded 3 rows from SQL Server.*' } 'three SQL Server rows' | Out-Null
    $words = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    if ($words -cnotmatch 'Birch West\s+North Studio\s+South Studio') { throw 'Unexpected preview order.' }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{1 = $words}
    if ((Get-FileHash $file).Hash -ne $hash) { throw 'Refreshing changed the native report.' }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Close-Report $start
    Write-Host 'Installed Visual Studio created a SQL Server report, saved a field, reopened and exported three ordered rows.'
}
