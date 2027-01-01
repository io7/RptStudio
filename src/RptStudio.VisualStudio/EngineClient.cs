using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static RptStudio.VisualStudio.EngineJson;
using static RptStudio.VisualStudio.EngineTransport;

namespace RptStudio.VisualStudio;

internal static class EngineClient
{
    public static Task CreateBlankAsync(string path) => RunAsync(Array.Empty<byte>(), "new-report", Serialize(path));

    public static async Task<UpgradeReview> ReviewUpgradeAsync(string path) =>
        Deserialize<UpgradeReview>(await RunAsync(Array.Empty<byte>(), "review-upgrade", Serialize(path)).ConfigureAwait(false));

    public static Task CreateUpgradedCopyAsync(UpgradeRequest request) =>
        RunAsync(Array.Empty<byte>(), "upgrade-copy", Serialize(request));

    public static async Task<SqliteSchema> InspectSqliteAsync(string path, CancellationToken token = default) =>
        Deserialize<SqliteSchema>(await RunAsync(Array.Empty<byte>(), "sqlite-schema", Serialize(path), token).ConfigureAwait(false));

    public static Task CreateSqliteReportAsync(SqliteCreation request) =>
        RunAsync(Array.Empty<byte>(), "new-sqlite-report", Serialize(request));

    public static async Task<DatabaseTable[]> InspectSqlServerAsync(SqlServerDatabase connection, CancellationToken token) =>
        Deserialize<DatabaseTable[]>(await RunAsync(Array.Empty<byte>(), "sqlserver-schema", Serialize(connection), token).ConfigureAwait(false));

    // Fetch or Import for a parameter's list of values. The engine reads no report and changes none.
    public static async Task<TemplateParameterListResult> FillParameterListAsync(TemplateParameterListRequest request, CancellationToken token) =>
        Deserialize<TemplateParameterListResult>(await RunAsync(Array.Empty<byte>(), "parameter-list", Serialize(request), token).ConfigureAwait(false));

    public static Task CreateSqlServerReportAsync(SqlServerSelection selection, string target) =>
        RunAsync(Array.Empty<byte>(), "new-sqlserver-report", Serialize(new SqlServerCreation { Selection = selection, Target = target }));

    public static async Task<TemplateLayout> InspectAsync(byte[] report) =>
        Deserialize<TemplateLayout>(await RunAsync(report, "inspect", null).ConfigureAwait(false));

    public static Task<byte[]> ApplySaveClocksAsync(byte[] report, byte[] lastSaved, bool save, TemplateNewClock[] newClocks) =>
        RunAsync(report, save ? "save-clocks" : "preview-clocks", lastSaved,
            clockOrigins: newClocks.Length == 0 ? Array.Empty<byte>() : Serialize(newClocks));

    public static async Task<TemplateNewClock?> CaptureNewClockAsync(byte[] report, string scope, bool created) =>
        Deserialize<TemplateNewClock?>(await RunAsync(report, "new-subreport-clock",
            Serialize(new TemplateNewClockRequest { Scope = scope, Created = created })).ConfigureAwait(false));

    public static Task<byte[]> SaveAsync(byte[] report, TemplateChanges edits, TemplateInsertion? insert = null, TemplateNewGroup? insertGroup = null,
        string? deleteControl = null, TemplateDestination? destination = null, TemplateGroupSummary? summary = null,
        TemplateSubreportLinkChange? subreportLink = null, TemplatePictureBinding? pictureBinding = null, TemplateScript? script = null, TemplateObjectFormat? format = null, TemplateSubreportLinkChange[]? subreportLinks = null, TemplatePrintDateAndTime? printDateAndTime = null,
        TemplateParameterChange? parameter = null, TemplateNewRunningTotal? runningTotal = null, TemplateRunningTotalChange? runningTotalChange = null,
        TemplateNewCrossTab? crossTab = null, TemplateGroupOrderChange? groupOrder = null, TemplateTextContent? textContent = null,
        TemplateRecordSortChange? recordSort = null)
    {
        if (edits.WriteVersion != 1 || edits.Revision is not { Length: > 0 } revision)
            throw new InvalidOperationException("The report engine and editor use different save protocols. Reopen the report with matching versions.");
        var request = new TemplateWrite
        {
            Revision = revision,
            Changes = edits.Count == 0 && (insert != null || insertGroup != null || deleteControl != null || destination != null ||
                summary != null || subreportLink != null || subreportLinks != null || pictureBinding != null || script != null || format != null || printDateAndTime != null ||
                parameter != null || runningTotal != null || runningTotalChange != null || crossTab != null || groupOrder != null || textContent != null || recordSort != null) ? null : edits,
            Insert = insert,
            InsertGroup = insertGroup,
            InsertCrossTab = crossTab,
            DeleteControl = deleteControl,
            SetDrawingDestination = destination,
            SetSubreportLink = subreportLink, SetSubreportLinks = subreportLinks,
            SetDatabasePictureField = pictureBinding,
            SetScript = script,
            SetObjectFormat = format,
            SetTextContent = textContent,
            SetPrintDateAndTime = printDateAndTime,
            SetParameter = parameter,
            InsertRunningTotal = runningTotal,
            SetRunningTotal = runningTotalChange,
            SetGroupOrder = groupOrder,
            SetRecordSort = recordSort,
            InsertSummary = summary
        };
        return RunAsync(report, "edit-v1", Serialize(request));
    }

    public static async Task<PreviewTable> PreviewAsync(byte[] report, TemplateObject grid, string json, int? measure)
    {
        if (Encoding.UTF8.GetByteCount(json) > 1024 * 1024) throw new ArgumentException("Use up to 1 MiB of JSON rows.");
        return Deserialize<PreviewTable>(await RunAsync(report, "preview-grid", Serialize(new PreviewRequest
            { Id = grid.Id, FormatIndex = grid.FormatIndex, Data = json, Measure = measure })).ConfigureAwait(false));
    }

    public static async Task<TemplateRow> PreviewRowAsync(byte[] report, string scope, string json, string? reportPath = null)
    {
        if (Encoding.UTF8.GetByteCount(json) > 256 * 1024) throw new ArgumentException("Use a preview row of 256 KiB or less.");
        return Deserialize<TemplateRow>(await RunAsync(report, "preview-row", Serialize(new PreviewRequest { Id = scope, Data = json, File = reportPath })).ConfigureAwait(false));
    }
    public static async Task<string> CheckSuppressAsync(byte[] report, string id, string formula) =>
        Deserialize<string>(await RunAsync(report, "check-suppress", Serialize(new SuppressCheckRequest { Id = id, Formula = formula })).ConfigureAwait(false));
    public static async Task<TemplatePropertySheet> InspectFormatAsync(byte[] report, TemplateFormatTarget target) =>
        Deserialize<TemplatePropertySheet>(await RunAsync(report, "inspect-format", Serialize(target)).ConfigureAwait(false));
    public static async Task<TemplateTextEditor> InspectTextAsync(byte[] report, TemplateTextTarget target) =>
        Deserialize<TemplateTextEditor>(await RunAsync(report, "inspect-text", Serialize(target)).ConfigureAwait(false));
    public static async Task<string> CheckObjectFormatAsync(byte[] report, TemplateObjectFormat format) =>
        Deserialize<string>(await RunAsync(report, "check-object-format", Serialize(format)).ConfigureAwait(false));
    public static async Task<string> CheckScriptAsync(byte[] report, TemplateScript script) =>
        Deserialize<string>(await RunAsync(report, "check-script", Serialize(script)).ConfigureAwait(false));
    public static async Task<string> CheckFormatAsync(byte[] report, string id, string formula) =>
        Deserialize<string>(await RunAsync(report, "check-format", Serialize(new SuppressCheckRequest { Id = id, Formula = formula })).ConfigureAwait(false));

    public static async Task<PrintSnapshot> PrintAsync(byte[] report, string data, Dictionary<string, PrintInterval[]> ranges,
        string? sqlitePath, bool useSavedRows, SqlServerSelection? sqlServer, string? reportPath, CancellationToken token)
    {
        var request = PrintRequest.ForReport(data, ranges, sqlitePath, useSavedRows, sqlServer, reportPath);
        return Deserialize<PrintSnapshot>(await RunAsync(report, request.Command, request.Payload, token).ConfigureAwait(false));
    }

    public static async Task<PrintSnapshot> PrintSubreportAsync(byte[] report, string data, PrintSubreportTarget[] path, bool saved, CancellationToken token)
    {
        var request = PrintRequest.ForSubreport(data, path, saved);
        return Deserialize<PrintSnapshot>(await RunAsync(report, request.Command, request.Payload, token).ConfigureAwait(false));
    }

    // Cancelling takes the job out of the print queue. The outcome then says so.
    public static async Task<PrintJobOutcome> PrintJobAsync(byte[] pdf, PrintJobRequest job, CancellationToken token)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
        var outcome = Deserialize<PrintJobOutcome>(await RunAsync(pdf, PrintJob, Serialize(job), stop.Token).ConfigureAwait(false));
        // The user did not ask for this cancel, so it must not pass as one.
        if (limit.IsCancellationRequested && outcome.State == "cancelled")
            return new PrintJobOutcome { State = "problem", Message = "The print job took longer than 15 minutes. " + outcome.Message };
        return outcome;
    }

    public static async Task<PrintPage> PrintPageAsync(byte[] pdf, int page, CancellationToken token = default) =>
        Deserialize<PrintPage>(await RunAsync(pdf, "print-page", Serialize(page), token).ConfigureAwait(false));
}
