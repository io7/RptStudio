function Test-SqlitePreview([string]$template, [string]$fixture) {
    $file = Join-Path $temp 'SQLite group preview.rpt'
    $database = Join-Path $temp 'Local customers.sqlite'
    Copy-Item $template $file
    Copy-Item $fixture $database
    # The Windows SQLite library changes only the disposable fixture and holds a real writer lock.
    if (-not ('RptStudioSqliteTest' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class RptStudioSqliteTest {
    [DllImport("winsqlite3.dll", CallingConvention=CallingConvention.Cdecl, CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int sqlite3_open16(string file, out IntPtr db);
    [DllImport("winsqlite3.dll", CallingConvention=CallingConvention.Cdecl, CharSet=CharSet.Ansi, ExactSpelling=true)]
    static extern int sqlite3_exec(IntPtr db, string sql, IntPtr callback, IntPtr arg, IntPtr error);
    [DllImport("winsqlite3.dll", CallingConvention=CallingConvention.Cdecl)]
    public static extern int sqlite3_close(IntPtr db);
    public static IntPtr Open(string file) {
        IntPtr db;
        if(sqlite3_open16(file, out db) != 0) { sqlite3_close(db); throw new InvalidOperationException("Could not open the test database."); }
        return db;
    }
    public static void Change(IntPtr db,string sql) {
        if(sqlite3_exec(db,sql,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero) != 0) throw new InvalidOperationException("Could not update the local test database.");
    }
}
'@
    }
    function Refresh-FromFile {
        Invoke-EditorButton 'RptStudioPrintSqlite'
        $dialog = Wait-For {
            $handle = [RptStudioTestAutomation]::FindFileDialog($process, 'Refresh from SQLite')
            if ($handle -ne [IntPtr]::Zero) { $handle }
        } 'SQLite file picker'
        Wait-For { [RptStudioTestAutomation]::SetFileName($dialog, $database) } 'SQLite filename in the Windows picker' | Out-Null
        if (![RptStudioTestAutomation]::AcceptFileDialog($dialog)) { throw 'Could not select the SQLite test database.' }
    }
    function Page-Text { (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }

    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -like 'Page 1 of *' } 'initial preview' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Refresh-FromFile
    Wait-For { (Page-Text).TrimEnd().EndsWith('75.00') } 'SQLite group subtotal of 75' | Out-Null
    if ((Get-FileHash $database).Hash -ne (Get-FileHash $fixture).Hash) { throw 'The refresh changed the selected database.' }
    $writer = [RptStudioSqliteTest]::Open($database)
    try {
        [RptStudioSqliteTest]::Change($writer, "UPDATE customer SET name='Cedar East', credit_limit=20 WHERE customer_id=3")
        Refresh-FromFile
        $complete = Wait-For {
            $text = Page-Text
            if ($text.Contains('Cedar East') -and $text.TrimEnd().EndsWith('120.00')) { $text }
        } 'changed SQLite row and subtotal of 120'
        $pdf = [IO.Path]::ChangeExtension($file, '.pdf')
        Assert-ExportedPages $pdf @{1 = $complete}
        $hash = (Get-FileHash $pdf).Hash
        Move-Item $pdf (Join-Path $temp 'Before refresh cancellation.pdf')
        [RptStudioSqliteTest]::Change($writer, 'BEGIN EXCLUSIVE')
        Refresh-FromFile
        Invoke-EditorButton 'RptStudioPrintCancel'
        Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name -ceq 'Refresh cancelled.' } 'cancelled locked SQLite refresh' | Out-Null
        Assert-ExportedPages $pdf @{1 = $complete}
        if ((Get-FileHash $pdf).Hash -ne $hash) { throw 'Cancelling a SQLite refresh changed the export.' }
    } finally { [void][RptStudioSqliteTest]::sqlite3_close($writer) }
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    if ((Get-FileHash $file).Hash -ne (Get-FileHash $template).Hash) { throw 'Refreshing changed the native report.' }
    Write-Host 'Installed Visual Studio refreshed a SQLite group total from 75 to 120 and retained the complete PDF when a locked refresh was cancelled.'
}
