# Refreshes one report from SQL Server with no rows, one row and several pages of rows. A refresh is
# cancelled, times out behind another transaction and is retried. Export must never offer rows from
# an earlier refresh as the new ones, and the report file must stay as it was saved.
function Test-SqlRefresh([string]$folder) {
    . "$PSScriptRoot/SqlRefreshRows.ps1"
    $null = New-Item -ItemType Directory -Path $folder -Force
    & "$PSScriptRoot/New-SqlServerFixture.ps1"
    $server = $env:RPTSTUDIO_TEST_LOCALDB
    foreach ($number in 18, 17) {
        $driver = Get-Item "$env:SystemRoot/System32/msodbcsql$number.dll" -ErrorAction SilentlyContinue
        if ($driver) { Write-Host "ODBC Driver $number for SQL Server, version $($driver.VersionInfo.ProductVersion)." }
    }
    $file = Join-Path $temp 'Refresh lines.rpt'
    $pdf = [IO.Path]::ChangeExtension($file, '.pdf')

    function Start-Refresh([int]$column) {
        Invoke-EditorButton 'RptStudioPrintSqlServer'
        Connect-SqlFixture $server
        Confirm-Order $column
    }
    function Confirm-Order([int]$column) {
        $order = FormatControl 'RptStudioSqlServerOrderField'
        $drop = $order.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $drop.Expand()
        $selectable = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)
        $choice = Wait-For {
            $fields = $order.FindAll([Windows.Automation.TreeScope]::Descendants, $selectable)
            if ($fields.Count -eq 4) { $fields[$column] }
        } 'four fields to order by'
        $choice.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if ($drop.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded) { $drop.Collapse() }
        Wait-For { (FormatControl 'RptStudioSqlServerOrderOK').Current.IsEnabled } 'chosen row order' | Out-Null
        # The query starts after this moment, so its own timeout cannot come sooner than 20 seconds from here.
        $script:refreshStarted = [Diagnostics.Stopwatch]::StartNew()
        InvokeFormat 'RptStudioSqlServerOrderOK'
    }
    # The preview still shows $page, and the export is byte for byte the PDF from before.
    function Assert-SamePreview([int]$total, [string]$page, [byte[]]$complete) {
        if ((Editor-Control 'RptStudioPrintPosition').Current.Name -cne "Page $total of $total" -or (Get-EditorValue 'RptStudioPrintText') -cne $page) {
            throw 'The displayed page changed without a refresh.'
        }
        Remove-Item -LiteralPath $pdf -Force
        Assert-ExportedPages $pdf @{ $total = $page }
        if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($pdf)) -cne [Convert]::ToBase64String($complete)) { throw 'The exported PDF changed without a refresh.' }
    }
    function Open-MissingDatabase {
        Invoke-EditorButton 'RptStudioPrintSqlServer'
        $value = [Windows.Automation.ValuePattern]::Pattern
        (FormatControl 'RptStudioSqlServerServer').GetCurrentPattern($value).SetValue($server)
        (FormatControl 'RptStudioSqlServerDatabase').GetCurrentPattern($value).SetValue('RptStudioMissing')
        InvokeFormat 'RptStudioSqlServerOK'
        Wait-For { (FormatControl 'RptStudioSqlServerStatus').Current.Name -cmatch '^Cannot connect to SQL Server\..* ODBC [A-Z0-9]{5} \(' } 'refused connection' 45 | Out-Null
    }
    # Checks every value of the refreshed data, the labels on every page and the exported PDF.
    function Assert-Refreshed([int]$count, [string]$label, [switch]$byLabel) {
        $noun = if ($count -eq 1) { 'row' } else { 'rows' }
        Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name -ceq "Loaded $count $noun from SQL Server." -and
            (Editor-Control 'RptStudioPrintSave').Current.IsEnabled } "$count refreshed $noun" | Out-Null
        $rows = @((Get-EditorValue 'RptStudioPrintInput' | ConvertFrom-Json).tables.'Refresh lines')
        if ($rows.Count -ne $count) { throw "Expected $count rows in the preview data, found $($rows.Count)." }
        $expected = @(for ($index = 0; $index -lt $count; $index++) {
            $n = if ($byLabel) { $count - $index } else { $index + 1 }
            $row = $rows[$index]
            $amount = if ($n % 5) { $n + 0.25 }
            $sent = if ($n % 7) { ([DateTime]'2026-12-20').AddDays($n).ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture) }
            if ($row.RowNo -ne $n -or $row.Label -cne "$label $(1000 - $n)" -or $row.Amount -ne $amount -or $row.Sent -cne $sent) {
                throw "Row $n was refreshed as $($row | ConvertTo-Json -Compress)."
            }
            $row.Label
        })
        $position = (Editor-Control 'RptStudioPrintPosition').Current.Name
        if ($position -cnotmatch '^Page 1 of (\d+)$') { throw "The refreshed preview shows '$position'." }
        $total = [int]$Matches[1]
        if (($total -gt 1) -ne ($count -gt 100)) { throw "$count rows printed on $total pages." }
        $pages = Read-PrintedPages $total
        $printed = @(foreach ($number in 1..$total) { [regex]::Matches($pages[$number], '(?:First|Later) \d{3}') | ForEach-Object Value })
        if (($printed -join ',') -cne ($expected -join ',')) { throw "The printed labels differ from the $count refreshed rows." }
        if (Test-Path -LiteralPath $pdf) { Remove-Item -LiteralPath $pdf -Force }
        Assert-ExportedPages $pdf $pages { param($page) if ($page.Count -ne $total) { throw "The exported PDF has $($page.Count) pages instead of $total." } }
        return $total
    }

    $db = Open-RefreshDatabase
    try {
        Write-Host "SQL Server version $(Invoke-RefreshSql $db $null "SELECT CONVERT(nvarchar(64), SERVERPROPERTY('ProductVersion'))")."
        Set-RefreshRows $db $null 0 'First'
        Push-Location (Join-Path $root 'src/RptStudio.VSCode')
        try {
            & node 'test/sql-refresh.cjs' 'create' $file
            if ($LASTEXITCODE -ne 0) { throw "Creating the refresh report failed with exit code $LASTEXITCODE." }
        } finally { Pop-Location }
        $hash = (Get-FileHash -LiteralPath $file).Hash
        Open-Report $file -Designer
        Invoke-EditorButton 'RptStudioPrintPreview'
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq 'Page 1 of 1' } 'preview without rows' | Out-Null
        Show-PrintPanels

        Set-RefreshRows $db $null 120 'First'
        Start-Refresh 0
        $total = Assert-Refreshed 120 'First'

        # The server has one new row, but the first connection fails. Cancel must not present the
        # earlier rows as refreshed. The next dialog accepts the corrected database.
        Set-RefreshRows $db $null 1 'Later'
        $earlier = Get-EditorValue 'RptStudioPrintInput'
        $lastPage = Get-EditorValue 'RptStudioPrintText'
        $complete = [IO.File]::ReadAllBytes($pdf)
        Open-MissingDatabase
        InvokeFormat 'RptStudioSqlServerCancel'
        Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name -ceq 'Refresh cancelled.' } 'dismissed connection' | Out-Null
        if ((Get-EditorValue 'RptStudioPrintInput') -cne $earlier) { throw 'A refused connection changed the preview data.' }
        Assert-SamePreview $total $lastPage $complete
        Open-MissingDatabase
        Wait-For {
            (FormatControl 'RptStudioSqlServerDatabase').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('tempdb')
            return $true
        } 'corrected database' | Out-Null
        InvokeFormat 'RptStudioSqlServerOK'
        # The click is queued. Do not read the first error as the answer to the second attempt.
        Wait-For {
            $status = FindFormatControl 'RptStudioSqlServerStatus'
            return !$status -or $status.Current.Name -cnotlike 'Cannot connect to SQL Server.*'
        } 'second connection attempt' | Out-Null
        Wait-SqlCatalog
        Confirm-Order 0

        # Fewer rows, and then none, replace the 120 rows on every page.
        $null = Assert-Refreshed 1 'Later'
        Set-RefreshRows $db $null 0 'First'
        Start-Refresh 0
        $null = Assert-Refreshed 0 'First'
        Set-RefreshRows $db $null 120 'First'
        Start-Refresh 1
        if ((Assert-Refreshed 120 'First' -ByLabel) -ne $total) { throw 'Another row order changed the number of pages.' }
        $lastPage = Get-EditorValue 'RptStudioPrintText'
        $complete = [IO.File]::ReadAllBytes($pdf)

        # Another program holds new rows that it has not committed. Cancel keeps the complete preview.
        $transaction = $db.BeginTransaction()
        Set-RefreshRows $db $transaction 119 'Later'
        Start-Refresh 0
        Wait-For { (Get-WaitingRefreshes $db $transaction) -eq 1 } 'refresh that waits for the other transaction' 15 | Out-Null
        if ((Editor-Control 'RptStudioPrintSave').Current.IsEnabled) { throw 'Export was available during a refresh.' }
        Invoke-EditorButton 'RptStudioPrintCancel'
        Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name -ceq 'Refresh cancelled.' } 'cancelled refresh' | Out-Null
        Wait-For { (Get-WaitingRefreshes $db $transaction) -eq 0 } 'end of the cancelled query on the server' 10 | Out-Null
        if ($script:refreshStarted.Elapsed.TotalSeconds -gt 18) { throw 'The query ended too late to show that Cancel stopped it.' }
        Assert-SamePreview $total $lastPage $complete

        # The next refresh times out. The earlier pages stay readable, but they cannot be exported.
        Start-Refresh 0
        Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name -clike 'Refresh failed.*SQL Server took too long.*HYT00*' } 'refresh that timed out' 45 | Out-Null
        foreach ($step in @(@('', $total), @('RptStudioPrintPrevious', ($total - 1)), @('RptStudioPrintNext', $total))) {
            if ($step[0]) { Invoke-EditorButton $step[0] }
            Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -clike "Previous preview * Page $($step[1]) of $total" } "earlier page $($step[1])" | Out-Null
            if ((Editor-Control 'RptStudioPrintSave').Current.IsEnabled) { throw 'Export offered earlier rows after a failed refresh.' }
        }
        if ((Get-EditorValue 'RptStudioPrintText') -cne $lastPage) { throw 'The failed refresh changed the earlier page.' }

        $transaction.Commit()
        Start-Refresh 0
        $null = Assert-Refreshed 119 'Later'
        Copy-Item -LiteralPath $pdf -Destination (Join-Path $folder 'Visual Studio refresh.pdf') -Force
        Invoke-EditorButton 'RptStudioPrintClose'
        Close-Report $file
        if ((Get-FileHash -LiteralPath $file).Hash -cne $hash) { throw 'Refreshing changed the report file.' }
    } finally { $db.Dispose() }

    Push-Location (Join-Path $root 'src/RptStudio.VSCode')
    try {
        & node 'test/sql-refresh.cjs' 'refresh' $file (Join-Path $folder 'VS Code refresh.pdf')
        if ($LASTEXITCODE -ne 0) { throw "The VS Code refresh check failed with exit code $LASTEXITCODE." }
    } finally { Pop-Location }
    if ((Get-FileHash -LiteralPath $file).Hash -cne $hash) { throw 'VS Code changed the report file.' }
    Copy-Item -LiteralPath $file -Destination $folder -Force
    Write-Host "Both editors refreshed 0, 1, 119 and 120 SQL Server rows, kept a cancelled preview and blocked export after a failed refresh."
}
