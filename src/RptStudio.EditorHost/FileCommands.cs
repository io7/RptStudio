using RptStudio.Core;
using RptStudio.Printing;

namespace RptStudio.EditorHost;

// File and schema commands only consume a request frame. Validate a new destination before
// asking a data source for a report. Creation must never replace an existing file.
internal static class FileCommands
{
    internal static void SqliteSchema(EditorProtocol p) =>
        p.Json(SqliteReportSource.Inspect(p.Request().Read<string>()));

    internal static void SqlServerSchema(EditorProtocol p) =>
        p.Json(SqlServerReportSource.Inspect(p.Request().Change<SqlServerDatabase>()));

    // Fill a parameter's list of values. The answer goes back to the dialog; the report is not read or changed.
    internal static void ParameterList(EditorProtocol p) =>
        p.Json(ParameterListSources.Fill(p.Request().Change<ParameterListRequest>()));

    internal static void NewReport(EditorProtocol p) =>
        Create(p, p.Request().Read<string>(), ReportDocument.CreateBlank);

    internal static void NewSqlite(EditorProtocol p)
    {
        var request = p.Request().Change<SqliteCreation>();
        Create(p, request.Target, () => SqliteReportSource.Create(request.Database, request.Table, request.Columns));
    }

    internal static void NewSqlServer(EditorProtocol p)
    {
        var request = p.Request().Change<SqlServerCreation>();
        Create(p, request.Target, () => SqlServerReportSource.Create(request.Selection));
    }

    internal static void Create(EditorProtocol p, string? target, Func<byte[]> build)
    {
        if (target == null || !Path.IsPathFullyQualified(target) || !string.Equals(Path.GetExtension(target), ".rpt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a full path ending in .rpt for the new report.");
        EditorFile.Write(target, build(), null, createNew: true);
        p.Json(true);
    }

    internal static void Commit(EditorProtocol p)
    {
        var commit = p.Request().Change<FileCommit>();
        EditorFile.Commit(commit.Destination, commit.StagingId,
            commit.ExpectedHash == null ? null : Convert.FromHexString(commit.ExpectedHash));
        p.Json(true);
    }
}
