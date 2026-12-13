using System.Buffers.Binary;
using System.Text.Json;
using RptStudio;
using RptStudio.Core;
using RptStudio.Printing;

var jsonOptions = args is [_, "--web"] ? JsonSerializerOptions.Web : JsonSerializerOptions.Default;
if (args.Length == 0 || args.Length > 2 || (args.Length == 2 && args[1] != "--web") ||
    args[0] is not ("inspect" or "new-report" or "sqlite-schema" or "new-sqlite-report" or "sqlserver-schema" or "new-sqlserver-report" or "print-sqlserver" or "save" or "save-design" or "insert-control" or "edit-v1" or "save-clocks" or "preview-clocks" or "new-subreport-clock" or "inspect-format" or "check-object-format" or "check-suppress" or "check-format" or "check-script" or "preview-grid" or "preview-row" or "print-report" or "print-subreport" or "print-with-ranges" or "print-sqlite" or "print-saved" or "print-page" or "commit-file"))
{
    Console.Error.WriteLine("Unknown editor command or protocol version. Expected inspect, new-report, sqlite-schema, new-sqlite-report, sqlserver-schema, new-sqlserver-report, print-sqlserver, save, save-design, insert-control, edit-v1, save-clocks, preview-clocks, new-subreport-clock, inspect-format, check-object-format, check-suppress, check-format, check-script, preview-grid, preview-row, print-report, print-subreport, print-with-ranges, print-sqlite, print-saved, print-page or commit-file.");
    return 2;
}

try
{
    using var input = Console.OpenStandardInput();
    using var output = Console.OpenStandardOutput();
    const int editBudget = 8 * 1024 * 1024;
    bool clockRequest = args[0] is "save-clocks" or "preview-clocks";
    byte[]? json = null;
    NewSubreportClock[]? newChildren = null;
    if (args[0] != "inspect")
    {
        // Clock requests carry the previous saved file in this frame. Other requests carry UTF-8 JSON.
        int limit = clockRequest ? ReportDocument.MaxFileSize : args[0] switch
        {
            "edit-v1" or "insert-control" => editBudget + ImportTextBudget(ReportDocument.MaxFileSize),
            "print-with-ranges" or "print-sqlite" or "print-saved" or "print-subreport" => editBudget + 256 * 1024,
            "print-sqlserver" => editBudget + 512 * 1024,
            _ => editBudget
        };
        json = ReadFrame(clockRequest ? 0 : 1, limit);
        if (clockRequest && ReadFrame(0, 64 * 1024) is { Length: > 0 } origins)
            newChildren = JsonSerializer.Deserialize<NewSubreportClock[]>(origins, jsonOptions);
    }

    if (args[0] == "sqlserver-schema")
    {
        JsonSerializer.Serialize(output, SqlServerReportSource.Inspect(ReadWrite<SqlServerDatabase>()), jsonOptions);
        return 0;
    }

    if (args[0] == "sqlite-schema")
    {
        JsonSerializer.Serialize(output, SqliteReportSource.Inspect(Read<string>()), jsonOptions);
        return 0;
    }

    if (args[0] is "new-report" or "new-sqlite-report" or "new-sqlserver-report")
    {
        var request = args[0] == "new-sqlite-report" ? ReadWrite<SqliteCreation>() : null;
        var sql = args[0] == "new-sqlserver-report" ? ReadWrite<SqlServerCreation>() : null;
        string target = sql?.Target ?? request?.Target ?? (args[0] == "new-report" ? Read<string>() : "");
        if (!Path.IsPathFullyQualified(target) || !string.Equals(Path.GetExtension(target), ".rpt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a full path ending in .rpt for the new report.");
        byte[] created = sql != null ? SqlServerReportSource.Create(sql.Selection)
            : request == null ? ReportDocument.CreateBlank()
            : SqliteReportSource.Create(request.Database, request.Table, request.Columns);
        EditorFile.Write(target, created, null, createNew: true);
        JsonSerializer.Serialize(output, true);
        return 0;
    }

    if (args[0] == "commit-file")
    {
        var commit = ReadWrite<FileCommit>();
        EditorFile.Commit(commit.Destination, commit.StagingId,
            commit.ExpectedHash == null ? null : Convert.FromHexString(commit.ExpectedHash));
        JsonSerializer.Serialize(output, true);
        return 0;
    }

    using var file = new MemoryStream();
    var buffer = new byte[65536];
    bool printedPage = args[0] == "print-page";
    int maxInput = printedPage ? PrintedReport.MaxPdfSize : ReportDocument.MaxFileSize;
    int read;
    while ((read = input.Read(buffer)) != 0)
    {
        if (file.Length + read > maxInput)
            throw new InvalidDataException(printedPage ? "The printed PDF exceeds 32 MiB." : "Choose a report of 16 MiB or less.");
        file.Write(buffer, 0, read);
    }
    if (printedPage)
    {
        JsonSerializer.Serialize(output, PrintedReport.ReadPage(file.ToArray(), Read<int>()), jsonOptions);
        return 0;
    }
    // Printing opens the layout itself, without loading the parameter editor's definitions.
    switch (args[0])
    {
        case "print-subreport":
            var drill = Read<SubreportPreviewRequest>();
            JsonSerializer.Serialize(output, await SubreportPreview.RenderAsync(file.ToArray(), drill.Data, drill.Path, drill.SavedSelection), jsonOptions);
            return 0;
        case "print-sqlserver":
            var sqlPrint = ReadWrite<SqlServerPrint>();
            var refreshed = await SqlServerReportSource.PrintAsync(file.ToArray(), sqlPrint.Selection, sqlPrint.Data, sqlPrint.Ranges);
            JsonSerializer.Serialize(output, refreshed, jsonOptions);
            return 0;
        case "print-report":
        case "print-with-ranges":
        case "print-sqlite":
        case "print-saved":
            var template = file.ToArray();
            if (LegacyArchive.IsArchive(template)) throw new InvalidDataException("Print preview is unavailable for this legacy archive.");
            var data = Read<JsonElement>();
            JsonElement ranges = default;
            string? sqlitePath = null;
            if (args[0] is "print-with-ranges" or "print-sqlite" or "print-saved")
            {
                bool sqlite = args[0] == "print-sqlite";
                if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != (sqlite ? 3 : 2) ||
                    !data.TryGetProperty("ranges", out ranges) || !data.TryGetProperty("data", out var source))
                    throw new InvalidDataException("Expected preview data and edited ranges.");
                if (sqlite)
                    sqlitePath = data.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
                        ? path.GetString()! : throw new InvalidDataException("Choose a local SQLite database.");
                data = source;
            }
            var printed = await PrintedReport.RenderAsync(template, data, ranges, sqlitePath, useSavedRows: args[0] == "print-saved");
            JsonSerializer.Serialize(output, printed, jsonOptions);
            return 0;
    }
    var report = ReportDocument.Open(file.GetBuffer().AsSpan(0, (int)file.Length));
    switch (args[0])
    {
        case "save-clocks":
        case "preview-clocks":
            output.Write(report.WithModificationClocks(json, args[0] == "save-clocks" ? DateTime.Now : null, newChildren));
            break;
        case "new-subreport-clock":
            var child = Read<NewClockRequest>();
            JsonSerializer.Serialize(output, report.CaptureNewSubreportClock(child.Scope, child.Created ? DateTime.Now : null), jsonOptions);
            break;
        case "inspect": JsonSerializer.Serialize(output, report.Layout, jsonOptions); break;
        case "save": output.Write(report.SaveCopy(ReadWrite<Dictionary<string, string>>())); break;
        case "save-design": output.Write(report.SaveDesign(ReadWrite<DesignChanges>())); break;
        case "insert-control":
            var control = ReadWrite<NewControl>();
            CheckEditSize(control);
            output.Write(report.InsertControl(control));
            break;
        case "edit-v1":
            var edit = ReadWrite<NativeEdit>();
            CheckEditSize(edit.Insert);
            output.Write(edit.Apply(report));
            break;
        case "check-suppress":
            var check = Read<SuppressCheckRequest>();
            JsonSerializer.Serialize(output, report.ValidateSuppressFormula(check.Id, check.Formula), jsonOptions);
            break;
        case "inspect-format":
            JsonSerializer.Serialize(output, report.InspectFormat(Read<FormatTarget>()), jsonOptions);
            break;
        case "check-object-format":
            report.SetObjectFormat(Read<ObjectFormatChange>());
            JsonSerializer.Serialize(output, "Formula checked.", jsonOptions);
            break;
        case "check-script":
            JsonSerializer.Serialize(output, report.CheckScript(Read<ScriptChange>()), jsonOptions);
            break;
        case "check-format":
            var formatCheck = Read<SuppressCheckRequest>();
            JsonSerializer.Serialize(output, report.ValidateFormatFormula(formatCheck.Id, formatCheck.Formula), jsonOptions);
            break;
        case "preview-grid":
            var inputGrid = Read<GridRequest>();
            JsonSerializer.Serialize(output, report.PreviewCrossTab(inputGrid.Id, inputGrid.Data, inputGrid.Measure), jsonOptions);
            break;
        case "preview-row":
            var row = Read<GridRequest>();
            JsonSerializer.Serialize(output, report.PreviewRow(row.Id, row.Data), jsonOptions);
            break;
    }
    // DataContractJsonSerializer may escape a slash in base64. Only an embedded report
    // receives an allowance beyond the ordinary edit budget.
    static int ImportTextBudget(int length) => ((length + 2) / 3) * 4 * 2;
    void CheckEditSize(NewControl? insert)
    {
        int size = insert is { Kind: "Subreport", Report: { } embedded } ? embedded.Length : 0;
        if (size > ReportDocument.MaxFileSize || json!.Length > editBudget + ImportTextBudget(size))
            throw new InvalidDataException("The edit or the embedded report exceeds the supported size.");
    }
    byte[] ReadFrame(int minimum, int maximum)
    {
        Span<byte> prefix = stackalloc byte[4];
        input.ReadExactly(prefix);
        int count = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (count < minimum || count > maximum) throw new InvalidDataException("Invalid edit list size.");
        var data = new byte[count];
        input.ReadExactly(data);
        return data;
    }

    T Read<T>() => JsonSerializer.Deserialize<T>(json!, jsonOptions) ?? throw new InvalidDataException("Missing editor request.");
    T ReadWrite<T>() => JsonSerializer.Deserialize<T>(json!, NativeEdit.JsonOptions(args[0] == "edit-v1"))
        ?? throw new InvalidDataException("Missing editor request.");
    return 0;
}
catch (Exception ex) when (ex is not OutOfMemoryException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

internal sealed record SqliteCreation(string Target, string Database, string Table, SqliteReportColumn[] Columns);
internal sealed record SqlServerCreation(string Target, SqlServerSelection Selection);
internal sealed record SqlServerPrint(SqlServerSelection Selection, JsonElement Data, JsonElement Ranges);
internal sealed record GridRequest(string Id, string Data, int? Measure = 0);
internal sealed record NewClockRequest(string Scope, bool Created);
internal sealed record SuppressCheckRequest(string Id, string Formula);
internal sealed record FileCommit(string Destination, Guid StagingId, string? ExpectedHash);

internal sealed record SubreportPreviewRequest(JsonElement Data, SubreportTarget[] Path, bool SavedSelection);
