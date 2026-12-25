using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;

namespace RptStudio.EditorHost;

internal static class EditorWorker
{
    // This is the complete wire vocabulary for both editors. The handler determines the
    // input framing and the response type. Unknown commands never read a request.
    private static readonly Dictionary<string, Func<EditorProtocol, Task>> Commands = new(StringComparer.Ordinal)
    {
        { "inspect", Sync(p => p.Json(p.OpenReport().Layout)) },
        { "new-report", Sync(FileCommands.NewReport) },
        { "review-upgrade", Sync(LegacyUpgrade.Review) },
        { "upgrade-copy", Sync(LegacyUpgrade.CreateCopy) },
        { "sqlite-schema", Sync(FileCommands.SqliteSchema) },
        { "new-sqlite-report", Sync(FileCommands.NewSqlite) },
        { "sqlserver-schema", Sync(FileCommands.SqlServerSchema) },
        { "new-sqlserver-report", Sync(FileCommands.NewSqlServer) },
        { "print-sqlserver", PrintCommands.SqlServer },
        { "save", Save((doc, r) => doc.SaveCopy(r.Change<Dictionary<string, string>>())) },
        { "save-design", Save((doc, r) => doc.SaveDesign(r.Change<DesignChanges>())) },
        { "insert-control", Save(InsertControl, EditorProtocol.ImportLimit) },
        { "edit-v1", Save(Edit, EditorProtocol.ImportLimit) },
        { "save-clocks", Sync(p => SetClocks(p, saving: true)) },
        { "preview-clocks", Sync(p => SetClocks(p, saving: false)) },
        { "new-subreport-clock", Query(CaptureClock) },
        { "inspect-format", Query((doc, r) => doc.InspectFormat(r.Read<FormatTarget>())) },
        { "check-object-format", Query(CheckObjectFormat) },
        { "inspect-text", Query((doc, r) => doc.InspectText(r.Read<TextContentTarget>())) },
        { "check-suppress", Query(CheckSuppress) },
        { "check-format", Query(CheckFormat) },
        { "check-script", Query((doc, r) => doc.CheckScript(r.Read<ScriptChange>())) },
        { "preview-grid", Sync(PreviewGrid) },
        { "preview-row", Query(PreviewRow) },
        { "print-report", PrintCommands.Report },
        { "print-subreport", PrintCommands.Subreport },
        { "print-with-ranges", PrintCommands.WithRanges },
        { "print-sqlite", PrintCommands.Sqlite },
        { "print-saved", PrintCommands.Saved },
        { "print-page", Sync(PrintCommands.Page) },
        { "print-queues", Sync(PrintCommands.Queues) },
        { "print-job", PrintCommands.Job },
        { "parameter-list", Sync(FileCommands.ParameterList) },
        { "commit-file", Sync(FileCommands.Commit) }
    };

    internal static async Task<int> Run(string[] args, Stream input, Stream output, TextWriter error)
    {
        if (args is not ([_] or [_, "--web"]) || !Commands.TryGetValue(args[0], out var command))
        {
            string expected = string.Join(", ", Commands.Keys.SkipLast(1)) + " or " + Commands.Keys.Last();
            error.WriteLine($"Unknown editor command or protocol version. Expected {expected}.");
            return 2;
        }

        try
        {
            var options = args.Length == 2 ? JsonSerializerOptions.Web : JsonSerializerOptions.Default;
            await command(new EditorProtocol(input, output, options));
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static Func<EditorProtocol, Task> Sync(Action<EditorProtocol> action) => protocol =>
    {
        action(protocol);
        return Task.CompletedTask;
    };

    private static Func<EditorProtocol, Task> Query<T>(Func<ReportDocument, EditorRequest, T> query) =>
        Sync(p =>
        {
            var request = p.Request();
            p.Json(query(p.OpenReport(), request));
        });

    private static Func<EditorProtocol, Task> Save(Func<ReportDocument, EditorRequest, byte[]> save,
        int limit = EditorProtocol.EditLimit) => Sync(p =>
    {
        var request = p.Request(limit);
        p.Report(save(p.OpenReport(), request));
    });

    private static byte[] InsertControl(ReportDocument doc, EditorRequest request)
    {
        var control = request.Change<NewControl>();
        request.CheckEditSize(control);
        return doc.InsertControl(control);
    }

    private static byte[] Edit(ReportDocument doc, EditorRequest request)
    {
        var edit = request.Change<NativeEdit>(versioned: true);
        request.CheckEditSize(edit.Insert);
        return edit.Apply(doc);
    }

    private static void SetClocks(EditorProtocol protocol, bool saving)
    {
        var (previous, children) = protocol.Clocks();
        var doc = protocol.OpenReport();
        protocol.Report(doc.WithModificationClocks(previous, saving ? DateTime.Now : null, children));
    }

    private static NewSubreportClock? CaptureClock(ReportDocument doc, EditorRequest request)
    {
        var child = request.Read<NewClockRequest>();
        return doc.CaptureNewSubreportClock(child.Scope, child.Created ? DateTime.Now : null);
    }

    private static string CheckObjectFormat(ReportDocument doc, EditorRequest request)
    {
        doc.SetObjectFormat(request.Read<ObjectFormatChange>());
        return "Formula checked.";
    }

    private static string CheckSuppress(ReportDocument doc, EditorRequest request)
    {
        var check = request.Read<SuppressCheckRequest>();
        return doc.ValidateSuppressFormula(check.Id, check.Formula);
    }

    private static string CheckFormat(ReportDocument doc, EditorRequest request)
    {
        var check = request.Read<SuppressCheckRequest>();
        return doc.ValidateFormatFormula(check.Id, check.Formula);
    }

    private static void PreviewGrid(EditorProtocol p)
    {
        var request = p.Request();
        byte[] template = p.Template();
        var doc = ReportDocument.Open(template);
        var grid = request.Read<GridRequest>();
        string id = GridPreviewPlacement.Resolve(doc, grid.Id, grid.FormatIndex);
        // Older requests carry only an ID. Validate its placement before opening linked tables.
        if (grid.FormatIndex == null) GridPreviewPlacement.IndexOf(doc, id);
        string data = GridPreviewTables.Normalize(template, doc.Layout, id[..id.LastIndexOf(':')], grid.Data);
        p.Json(doc.PreviewCrossTab(id, data, grid.Measure));
    }

    private static FormulaPreview PreviewRow(ReportDocument doc, EditorRequest request)
    {
        var row = request.Read<GridRequest>();
        return doc.PreviewRow(row.Id, row.Data, row.File);
    }
}
