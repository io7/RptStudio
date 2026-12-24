using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;

namespace RptStudio.EditorHost;

internal static class PrintCommands
{
    internal static void Page(EditorProtocol p)
    {
        var request = p.Request();
        p.Json(PrintedReport.ReadPage(p.Pdf(), request.Read<int>()));
    }

    internal static void Queues(EditorProtocol p) => p.Json(Queue().List());

    internal static async Task Job(EditorProtocol p)
    {
        PrintJob job;
        byte[] pdf;
        try { (job, pdf) = (p.Request().Change<PrintJob>(), p.PdfFrame()); }
        catch (EndOfStreamException)
        {
            // The user cancelled while the editor still sent the pages.
            p.Json(PrintOutcome.NothingSent);
            return;
        }
        p.Json(await Queue().PrintAsync(job, pdf, p.StopWhenInputCloses().Token));
    }

    private static IPrintQueue Queue() => OperatingSystem.IsWindows() ? new WindowsQueue() : new CupsQueue();

    internal static async Task Subreport(EditorProtocol p)
    {
        var request = p.Request(EditorProtocol.PreviewLimit);
        var template = p.Template();
        var drill = request.Read<SubreportPreviewRequest>();
        p.Json(await SubreportPreview.RenderAsync(template, drill.Data, drill.Path, drill.SavedSelection));
    }

    internal static async Task SqlServer(EditorProtocol p)
    {
        var request = p.Request(EditorProtocol.ServerLimit);
        var template = p.Template();
        var sql = request.Change<SqlServerPrint>();
        p.Json(await SqlServerReportSource.PrintAsync(template, sql.Selection, sql.Data, sql.Ranges, sql.File));
    }

    internal static Task Report(EditorProtocol p) => Print(p, Source.Rows);
    internal static Task WithRanges(EditorProtocol p) => Print(p, Source.Ranges);
    internal static Task Sqlite(EditorProtocol p) => Print(p, Source.Sqlite);
    internal static Task Saved(EditorProtocol p) => Print(p, Source.Saved);

    private enum Source { Rows, Ranges, Sqlite, Saved }

    private static async Task Print(EditorProtocol p, Source source)
    {
        var request = p.Request(source == Source.Rows ? EditorProtocol.EditLimit : EditorProtocol.PreviewLimit);
        var template = p.Template();
        if (LegacyArchive.IsArchive(template)) throw new InvalidDataException("Print preview is unavailable for this legacy archive.");
        var data = request.Read<JsonElement>();
        JsonElement ranges = default;
        string? sqlitePath = null, reportPath = null;
        if (source != Source.Rows)
        {
            bool sqlite = source == Source.Sqlite;
            // The editor can name the report's own file beside the data.
            JsonElement file = default;
            bool named = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("file", out file);
            if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != (sqlite ? 3 : 2) + (named ? 1 : 0) ||
                !data.TryGetProperty("ranges", out ranges) || !data.TryGetProperty("data", out var rows) ||
                named && file.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Expected preview data and edited ranges.");
            if (named) reportPath = file.GetString();
            if (sqlite)
                sqlitePath = data.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
                    ? path.GetString()! : throw new InvalidDataException("Choose a local SQLite database.");
            data = rows;
        }
        p.Json(await PrintedReport.RenderAsync(template, data, ranges, sqlitePath, useSavedRows: source == Source.Saved, reportPath: reportPath));
    }
}
