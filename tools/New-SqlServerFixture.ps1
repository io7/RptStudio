# Only GitHub's disposable Windows runner can create this fixture. There is no server argument.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'Run this only in the hosted Windows editor test.'
}
$name = 'RptStudioTest' + [Guid]::NewGuid().ToString('N')
$local = Get-Command SqlLocalDB.exe -ErrorAction SilentlyContinue
if ($local) { $local = $local.Source }
else {
    $local = Get-Item "$env:ProgramFiles\Microsoft SQL Server\*\Tools\Binn\SqlLocalDB.exe" |
        Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (!$local) { throw 'The Windows test runner needs SQL Server Express LocalDB.' }
& $local create $name
if ($LASTEXITCODE -ne 0) { throw 'Could not create an isolated LocalDB instance.' }
& $local start $name
if ($LASTEXITCODE -ne 0) { throw 'Could not start the isolated LocalDB instance.' }

# Use only the new instance's tempdb. The runner discards it along with the VM.
$server = "(localdb)\$name"
$db = [System.Data.SqlClient.SqlConnection]::new("Server=$server;Database=tempdb;Integrated Security=True;Pooling=False")
try {
    $db.Open()
    $command = $db.CreateCommand()
    $command.CommandText = @'
CREATE TABLE dbo.Entries (
    SequenceNo int NOT NULL PRIMARY KEY,
    Label nvarchar(40) NOT NULL,
    Credit money NULL,
    Details varbinary(64) NULL,
    ReferenceNo bigint NULL,
    Sent date NULL,
    Posted bit NOT NULL,
    Notes nvarchar(max) NULL
);
INSERT INTO dbo.Entries (SequenceNo, Label, Credit, ReferenceNo, Sent, Posted, Notes) VALUES
    (30, N'Birch West', -30.1250, 9007199254740993, '20261009', 1, REPLICATE(CAST(N'x' AS nvarchar(max)), 12345)),
    (10, N'North Studio', 120.2000, 9223372036854775807, '20261007', 1, N'Oslo ' + NCHAR(216)),
    (20, N'South Studio', NULL, NULL, NULL, 0, NULL);
'@
    $null = $command.ExecuteNonQuery()
    $command.CommandText = 'CREATE VIEW dbo.[Posted entries] AS SELECT SequenceNo, Label, Credit FROM dbo.Entries WHERE Posted = 1'
    $null = $command.ExecuteNonQuery()
    $command.CommandText = 'CREATE VIEW dbo.[Zero entries] AS SELECT Label FROM dbo.Entries WHERE SequenceNo < 0'
    $null = $command.ExecuteNonQuery()
    $command.CommandText = @'
CREATE VIEW dbo.[Moments] AS
SELECT SequenceNo, Sent AS [OnDate], CAST(Sent AS datetime2) AS [Midnight], CAST(Sent AS datetime) AS [Stamp], CAST(Sent AS smalldatetime) AS [Short],
    DATEADD(minute, SequenceNo, CAST(Sent AS datetime2)) AS [Later],
    CAST(DATEADD(ms, 250, CAST(Sent AS datetime2(3))) AS datetime2(3)) AS [Fraction], CAST(DATEADD(minute, SequenceNo, 0) AS time) AS [Clock],
    TODATETIMEOFFSET(CAST(Sent AS datetime2), '+02:00') AS [Zoned]
FROM dbo.Entries
'@
    $null = $command.ExecuteNonQuery()
    $command.CommandText = @'
CREATE VIEW dbo.[Too many] AS
WITH Digits(n) AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS v(n))
SELECT TOP (10001) a.n AS Digit FROM Digits a CROSS JOIN Digits b CROSS JOIN Digits c CROSS JOIN Digits d CROSS JOIN Digits e
'@
    $null = $command.ExecuteNonQuery()
    Write-Host 'Created three fictional entries and four views in a private LocalDB instance.'
} finally { $db.Dispose() }
$env:RPTSTUDIO_TEST_LOCALDB = $server
"RPTSTUDIO_TEST_LOCALDB=$server" | Out-File -FilePath $env:GITHUB_ENV -Encoding utf8 -Append
