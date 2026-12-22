# Invented rows for the SQL Server refresh tests, in the private LocalDB instance that
# New-SqlServerFixture.ps1 starts. Test-SqlRefresh.ps1 loads the functions. The VS Code test runs the
# file with -Count. With -Hold it keeps the new rows uncommitted, so a refresh has to wait for them.
param([int]$Count = -1, [string]$Label = 'First', [switch]$Hold)
$ErrorActionPreference = 'Stop'

function Open-RefreshDatabase {
    $server = $env:RPTSTUDIO_TEST_LOCALDB
    if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $server -cnotmatch '^\(localdb\)\\RptStudioTest[a-f0-9]{32}$') {
        throw 'This test needs its own temporary LocalDB instance.'
    }
    $db = [System.Data.SqlClient.SqlConnection]::new("Server=$server;Database=tempdb;Integrated Security=True;Pooling=False")
    $db.Open()
    return $db
}
function Invoke-RefreshSql($db, $transaction, [string]$text, [hashtable]$values = @{}) {
    $command = $db.CreateCommand()
    $command.Transaction = $transaction
    $command.CommandText = $text
    foreach ($name in $values.Keys) { $null = $command.Parameters.AddWithValue($name, $values[$name]) }
    $command.ExecuteScalar()
}
# Labels run backwards, so sorting by Label reverses the row numbers. Every fifth amount and every
# seventh date is null. The dates cross a year end.
function Set-RefreshRows($db, $transaction, [int]$count, [string]$label) {
    $null = Invoke-RefreshSql $db $transaction @'
IF OBJECT_ID(N'dbo.[Refresh lines]') IS NULL
    CREATE TABLE dbo.[Refresh lines] (RowNo int NOT NULL PRIMARY KEY, Label nvarchar(40) NOT NULL, Amount money NULL, Sent date NULL);
'@
    $null = Invoke-RefreshSql $db $transaction @'
DELETE FROM dbo.[Refresh lines];
WITH d(n) AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS v(n)),
     l(n) AS (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM d a CROSS JOIN d b CROSS JOIN d c)
INSERT INTO dbo.[Refresh lines] (RowNo, Label, Amount, Sent)
SELECT n, @label + N' ' + CONVERT(nvarchar(10), 1000 - n), CASE WHEN n % 5 = 0 THEN NULL ELSE n + 0.25 END,
    CASE WHEN n % 7 = 0 THEN NULL ELSE DATEADD(day, n, CONVERT(date, '20261220')) END
FROM l;
'@ @{ '@count' = $count; '@label' = $label }
}
# RptStudio queries that wait for the uncommitted rows of this connection.
function Get-WaitingRefreshes($db, $transaction) {
    Invoke-RefreshSql $db $transaction @'
SELECT COUNT(*) FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
WHERE r.blocking_session_id = @@SPID AND s.program_name = N'RptStudio'
'@
}

if ($Count -lt 0) { return }
$db = Open-RefreshDatabase
try {
    if (!$Hold) { Set-RefreshRows $db $null $Count $Label; return }
    $transaction = $db.BeginTransaction()
    Set-RefreshRows $db $transaction $Count $Label
    [Console]::Out.WriteLine('held')
    while ($request = [Console]::In.ReadLine()) {
        if ($request -eq 'waiting') { [Console]::Out.WriteLine((Get-WaitingRefreshes $db $transaction)); continue }
        if ($request -eq 'commit') { $transaction.Commit(); [Console]::Out.WriteLine('committed') }
        break
    }
} finally { $db.Dispose() }
