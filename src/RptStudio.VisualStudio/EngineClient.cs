using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RptStudio.VisualStudio;

internal static class EngineClient
{
    public static Task CreateBlankAsync(string path) => RunAsync(Array.Empty<byte>(), "new-report", Serialize(path));

    public static async Task<SqliteSchema> InspectSqliteAsync(string path) =>
        Deserialize<SqliteSchema>(await RunAsync(Array.Empty<byte>(), "sqlite-schema", Serialize(path)).ConfigureAwait(false));

    public static Task CreateSqliteReportAsync(SqliteCreation request) =>
        RunAsync(Array.Empty<byte>(), "new-sqlite-report", Serialize(request));

    public static async Task<DatabaseTable[]> InspectSqlServerAsync(SqlServerDatabase connection, CancellationToken token) =>
        Deserialize<DatabaseTable[]>(await RunAsync(Array.Empty<byte>(), "sqlserver-schema", Serialize(connection), token).ConfigureAwait(false));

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
        TemplateParameterChange? parameter = null, TemplateNewRunningTotal? runningTotal = null)
    {
        if (edits.WriteVersion != 1 || edits.Revision is not { Length: > 0 } revision)
            throw new InvalidOperationException("The report engine and editor use different save protocols. Reopen the report with matching versions.");
        var request = new TemplateWrite
        {
            Revision = revision,
            Changes = edits.Count == 0 && (insert != null || insertGroup != null || deleteControl != null || destination != null ||
                summary != null || subreportLink != null || subreportLinks != null || pictureBinding != null || script != null || format != null || printDateAndTime != null ||
                parameter != null || runningTotal != null) ? null : edits,
            Insert = insert,
            InsertGroup = insertGroup,
            DeleteControl = deleteControl,
            SetDrawingDestination = destination,
            SetSubreportLink = subreportLink, SetSubreportLinks = subreportLinks,
            SetDatabasePictureField = pictureBinding,
            SetScript = script,
            SetObjectFormat = format,
            SetPrintDateAndTime = printDateAndTime,
            SetParameter = parameter,
            InsertRunningTotal = runningTotal,
            InsertSummary = summary
        };
        return RunAsync(report, "edit-v1", Serialize(request));
    }

    public static async Task<PreviewTable> PreviewAsync(byte[] report, string id, string json, int? measure) =>
        Deserialize<PreviewTable>(await RunAsync(report, "preview-grid", Serialize(new PreviewRequest { Id = id, Data = json, Measure = measure })).ConfigureAwait(false));
    public static async Task<TemplateRow> PreviewRowAsync(byte[] report, string scope, string json) =>
        Deserialize<TemplateRow>(await RunAsync(report, "preview-row", Serialize(new PreviewRequest { Id = scope, Data = json })).ConfigureAwait(false));
    public static async Task<string> CheckSuppressAsync(byte[] report, string id, string formula) =>
        Deserialize<string>(await RunAsync(report, "check-suppress", Serialize(new SuppressCheckRequest { Id = id, Formula = formula })).ConfigureAwait(false));
    public static async Task<TemplatePropertySheet> InspectFormatAsync(byte[] report, TemplateFormatTarget target) =>
        Deserialize<TemplatePropertySheet>(await RunAsync(report, "inspect-format", Serialize(target)).ConfigureAwait(false));
    public static async Task<string> CheckObjectFormatAsync(byte[] report, TemplateObjectFormat format) =>
        Deserialize<string>(await RunAsync(report, "check-object-format", Serialize(format)).ConfigureAwait(false));
    public static async Task<string> CheckScriptAsync(byte[] report, TemplateScript script) =>
        Deserialize<string>(await RunAsync(report, "check-script", Serialize(script)).ConfigureAwait(false));
    public static async Task<string> CheckFormatAsync(byte[] report, string id, string formula) =>
        Deserialize<string>(await RunAsync(report, "check-format", Serialize(new SuppressCheckRequest { Id = id, Formula = formula })).ConfigureAwait(false));

    public static async Task<PrintSnapshot> PrintAsync(byte[] report, string data, Dictionary<string, PrintInterval[]> ranges,
        string? sqlitePath, bool useSavedRows, SqlServerSelection? sqlServer, CancellationToken token)
    {
        byte[] json = Encoding.UTF8.GetBytes(data);
        if (json.Length > 8 * 1024 * 1024) throw new ArgumentException("Choose up to 8 MiB of preview data.");
        if (sqlServer == null && sqlitePath == null && !useSavedRows && ranges.Count == 0) return Deserialize<PrintSnapshot>(await RunAsync(report, "print-report", json, token).ConfigureAwait(false));
        using var request = new MemoryStream();
        void Write(byte[] part) => request.Write(part, 0, part.Length);
        Write(Encoding.UTF8.GetBytes("{\"ranges\":"));
        var edits = Serialize(ranges);
        if (edits.Length > 250 * 1024) throw new ArgumentException("Choose fewer range values.");
        Write(edits);
        if (sqlServer != null)
        {
            Write(Encoding.UTF8.GetBytes(",\"selection\":"));
            Write(Serialize(sqlServer));
        }
        else if (sqlitePath != null)
        {
            Write(Encoding.UTF8.GetBytes(",\"path\":"));
            Write(Serialize(sqlitePath));
        }
        Write(Encoding.UTF8.GetBytes(",\"data\":"));
        Write(json);
        request.WriteByte((byte)'}');
        string command = sqlServer != null ? "print-sqlserver" : useSavedRows ? "print-saved" : sqlitePath == null ? "print-with-ranges" : "print-sqlite";
        return Deserialize<PrintSnapshot>(await RunAsync(report, command, request.ToArray(), token).ConfigureAwait(false));
    }

    public static async Task<PrintSnapshot> PrintSubreportAsync(byte[] report, string data, PrintSubreportTarget[] path, bool saved, CancellationToken token)
    {
        var json = Encoding.UTF8.GetBytes(data);
        var route = Serialize(path);
        if (json.Length > 8 * 1024 * 1024 || route.Length > 250 * 1024) throw new ArgumentException("The subreport preview data exceeds the supported size.");
        using var request = new MemoryStream();
        void Write(byte[] part) => request.Write(part, 0, part.Length);
        Write(Encoding.UTF8.GetBytes("{\"Path\":")); Write(route);
        Write(Encoding.UTF8.GetBytes(saved ? ",\"SavedSelection\":true,\"Data\":" : ",\"Data\":")); Write(json); request.WriteByte((byte)'}');
        return Deserialize<PrintSnapshot>(await RunAsync(report, "print-subreport", request.ToArray(), token).ConfigureAwait(false));
    }

    public static async Task<PrintPage> PrintPageAsync(byte[] pdf, int page, CancellationToken token = default) =>
        Deserialize<PrintPage>(await RunAsync(pdf, "print-page", Serialize(page), token).ConfigureAwait(false));

    private static byte[] Serialize<T>(T data)
    {
        using var json = new MemoryStream();
        var settings = new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
        new DataContractJsonSerializer(typeof(T), settings).WriteObject(json, data);
        return json.ToArray();
    }

    private static T Deserialize<T>(byte[] data)
    {
        using var json = new MemoryStream(data);
        var settings = new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
        return (T)new DataContractJsonSerializer(typeof(T), settings).ReadObject(json);
    }

    private static async Task<byte[]> RunAsync(byte[] report, string command, byte[]? request, CancellationToken token = default,
        byte[]? clockOrigins = null)
    {
        token.ThrowIfCancellationRequested();
        string folder = Path.GetDirectoryName(typeof(EngineClient).Assembly.Location);
        var start = new ProcessStartInfo(Path.Combine(folder, "Engine", "RptStudio.EditorHost.exe"),
            command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(start) ?? throw new IOException("Could not start the RptStudio report engine.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var registration = timeout.Token.Register(() =>
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        });

        using var output = new MemoryStream();
        var readOutput = ReadBoundedAsync(process.StandardOutput.BaseStream, output, 64 * 1024 * 1024);
        var readError = ReadBoundedErrorAsync(process.StandardError, 64 * 1024);
        var wait = Task.Run(() => process.WaitForExit());
        try
        {
            using (var input = process.StandardInput.BaseStream)
            {
                if (request != null)
                {
                    byte[] prefix = BitConverter.GetBytes(request.Length);
                    await input.WriteAsync(prefix, 0, prefix.Length).ConfigureAwait(false);
                    await input.WriteAsync(request, 0, request.Length).ConfigureAwait(false);
                }
                if (clockOrigins != null)
                {
                    byte[] prefix = BitConverter.GetBytes(clockOrigins.Length);
                    await input.WriteAsync(prefix, 0, prefix.Length).ConfigureAwait(false);
                    await input.WriteAsync(clockOrigins, 0, clockOrigins.Length).ConfigureAwait(false);
                }
                await input.WriteAsync(report, 0, report.Length).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // An engine that rejects its input can close the pipe before the last write.
            await wait.ConfigureAwait(false);
            if (process.ExitCode == 0) throw;
        }
        await Task.WhenAll(wait, readOutput, readError).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested) throw new IOException("The report engine timed out.");
        if (await readOutput.ConfigureAwait(false)) throw new InvalidDataException("The report engine output exceeded 64 MiB.");
        if (process.ExitCode != 0)
        {
            string detail = (await readError.ConfigureAwait(false)).Trim();
            throw new InvalidDataException(detail.Length > 0 ? detail : "The report engine could not process this file. Check that the x64 .NET 10 runtime is installed.");
        }
        return output.ToArray();
    }

    private static async Task<bool> ReadBoundedAsync(Stream source, MemoryStream destination, int limit)
    {
        byte[] buffer = new byte[65536];
        int total = 0;
        bool overflow = false;
        int read;
        while ((read = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            if (overflow) continue;
            if (total + read > limit) { overflow = true; continue; }
            await destination.WriteAsync(buffer, 0, read).ConfigureAwait(false);
            total += read;
        }
        return overflow;
    }

    private static async Task<string> ReadBoundedErrorAsync(StreamReader reader, int limit)
    {
        var sb = new StringBuilder();
        char[] buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            if (sb.Length >= limit) continue;
            int keep = Math.Min(read, limit - sb.Length);
            sb.Append(buffer, 0, keep);
        }
        return sb.ToString();
    }
}

// Projection of the core layout for the .NET Framework Visual Studio host.
[DataContract]
internal sealed class TemplateLayout
{
    [DataMember] public string? Revision { get; set; }
    [DataMember] public int WriteVersion { get; set; }
    [DataMember] public TemplateArchive? LegacyArchive { get; set; }
    [DataMember] public TemplatePrintDateAndTime? PrintDateAndTime { get; set; }
    // Null when the report's parameters cannot be authored, such as in a legacy archive.
    [DataMember] public TemplateParameterInfo[]? ParameterDefinitions { get; set; }
    [DataMember] public bool CanCreateParameter { get; set; }
    [DataMember] public TemplateRunningTotalOptions? RunningTotalOptions { get; set; }
    [DataMember] public string? ParameterReadOnlyReason { get; set; }
    [DataMember] public TemplateComponentGroup[]? FormulaVocabulary { get; set; }
    [DataMember] public TemplateComponentGroup[]? FormulaReferences { get; set; }
    [DataMember] public TemplateScriptInfo[] Scripts { get; set; } = Array.Empty<TemplateScriptInfo>();
    [DataMember] public bool CanCreateScript { get; set; }
    [DataMember] public string[] DatabaseFields { get; set; } = Array.Empty<string>();
    [DataMember] public TemplateLinkField[]? SubreportLinkFields { get; set; }
    [DataMember] public TemplateLinkField[]? SubreportSelectionFields { get; set; }
    [DataMember] public TemplateFieldChoice[] ReportFields { get; set; } = Array.Empty<TemplateFieldChoice>();
    [DataMember] public TemplateBinding[] Bindings { get; set; } = Array.Empty<TemplateBinding>();
    [DataMember] public TemplateSubreport[] Subreports { get; set; } = Array.Empty<TemplateSubreport>();
    [DataMember] public int WidthTwips { get; set; }
    [DataMember] public Dictionary<string, TemplatePicture> Pictures { get; set; } = new();
    [DataMember] public string[] GroupFields { get; set; } = Array.Empty<string>();
    [DataMember] public string[] GroupDateFields { get; set; } = Array.Empty<string>();
    [DataMember] public string[] GroupDateIntervals { get; set; } = Array.Empty<string>();
    [DataMember] public string[] GroupSumFields { get; set; } = Array.Empty<string>();
    [DataMember] public TemplateSummarySource[] SummarySources { get; set; } = Array.Empty<TemplateSummarySource>();
    [DataMember] public TemplateSummaryFunction[] SummaryFunctions { get; set; } = Array.Empty<TemplateSummaryFunction>();
    [DataMember] public TemplateGroup[] Groups { get; set; } = Array.Empty<TemplateGroup>();
    // Null when the design defines no record or summary sort.
    [DataMember] public TemplateRecordSortList? RecordSorts { get; set; }
    [DataMember] public TemplateSection[] Sections { get; set; } = Array.Empty<TemplateSection>();
}

[DataContract]
internal sealed class TemplateComponentGroup
{
    [DataMember] public string Pane { get; set; } = "";
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string? Syntax { get; set; }
    [DataMember] public bool ReportOnly { get; set; }
    [DataMember] public TemplateComponent[] Items { get; set; } = Array.Empty<TemplateComponent>();
}

[DataContract]
internal sealed class TemplateComponent
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Insert { get; set; } = "";
}

[DataContract]
internal sealed class TemplateGroup
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Field { get; set; } = "";
    [DataMember] public string Order { get; set; } = "";
    [DataMember] public string? Interval { get; set; }
    [DataMember] public bool CanEditOrder { get; set; }
    [DataMember] public bool CanEditInterval { get; set; }
    [DataMember] public bool CanAddSummary { get; set; }
    [DataMember] public int HeaderSection { get; set; }
}

[DataContract]
internal sealed class TemplateGroupSummary
{
    [DataMember] public string GroupId { get; set; } = "";
    [DataMember] public string Field { get; set; } = "";
    [DataMember] public string Function { get; set; } = "";
}

[DataContract]
internal sealed class TemplateArchive
{
    [DataMember] public string[] DeclaredControls { get; set; } = Array.Empty<string>();
    [DataMember] public TemplateLegacyFields? Fields { get; set; }
    [DataMember] public TemplateLegacyLayout? Layout { get; set; }
}

[DataContract]
internal sealed class TemplateLegacyLayout
{
    [DataMember] public int Areas { get; set; }
    [DataMember] public int Sections { get; set; }
    [DataMember] public int Objects { get; set; }
    [DataMember] public string? Problem { get; set; }
    [DataMember] public TemplateLegacySection[]? SectionList { get; set; }
}

[DataContract]
internal sealed class TemplateLegacySection
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string? Label { get; set; }
    [DataMember] public int Objects { get; set; }
    [DataMember] public int? HeightTwips { get; set; }
}

[DataContract]
internal sealed class TemplateLegacyFields
{
    [DataMember] public TemplateLegacyDatabaseField[] Database { get; set; } = Array.Empty<TemplateLegacyDatabaseField>();
    [DataMember] public TemplateLegacyFormula[]? Formulas { get; set; }
}

[DataContract]
internal sealed class TemplateLegacyDatabaseField
{
    [DataMember] public string Source { get; set; } = "";
    [DataMember] public string Type { get; set; } = "";
}

[DataContract]
internal sealed class TemplateLegacyFormula
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Type { get; set; } = "";
    [DataMember] public string Text { get; set; } = "";
}

[DataContract]
internal sealed class TemplateFormatRule
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Property { get; set; } = "";
    [DataMember] public string Label { get; set; } = "";
    [DataMember] public string Formula { get; set; } = "";
    [DataMember] public string Syntax { get; set; } = "";
}

[DataContract]
internal sealed class TemplateSection
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public bool CanInsert { get; set; }
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public int HeightTwips { get; set; }
    [DataMember] public bool Suppressed { get; set; }
    [DataMember] public string? BackColor { get; set; }
    [DataMember] public string? BackColorFormula { get; set; }
    [DataMember] public TemplateFormatRule[]? FormatRules { get; set; }
    [DataMember] public TemplateObject[] Objects { get; set; } = Array.Empty<TemplateObject>();
}

[DataContract]
internal sealed class TemplateObject
{
    [DataMember] public TemplateTextElement[]? TextElements { get; set; }
    [DataMember] public bool HasChartExpert { get; set; }
    [DataMember] public int? FormatIndex { get; set; }
    [DataMember] public int? FormulaOrdinal { get; set; }
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string? GridId { get; set; }
    [DataMember] public string? BindingType { get; set; }
    [DataMember] public int? DatabasePictureIndex { get; set; }
    [DataMember] public string? Binding { get; set; }
    [DataMember] public string? Detail { get; set; }
    [DataMember] public string? SuppressFormula { get; set; }
    [DataMember] public string? SuppressSyntax { get; set; }
    [DataMember] public TemplateFormatRule[]? FormatRules { get; set; }
    [DataMember] public string? SubreportId { get; set; }
    [DataMember] public TemplateSubreportFieldLink[]? SubreportLinks { get; set; }
    [DataMember] public TemplateSubreportFieldLink[]? OtherSubreportLinks { get; set; }
    [DataMember] public TemplateSubreportFieldLink[]? SubreportLinkParameters { get; set; }
    [DataMember] public bool CanSetBounds { get; set; }
    [DataMember] public bool CanSetDestination { get; set; }
    [DataMember] public bool CanDelete { get; set; }
    [DataMember] public bool VerticalBoundsReadOnly { get; set; }
    [DataMember] public bool IsDiagonal { get; set; }
    [DataMember] public bool CanDrawDiagonal { get; set; }
    [DataMember] public TemplateGrid? CrossTab { get; set; }
    [DataMember] public TemplateDrawingStyle? DrawingStyle { get; set; }
    [DataMember] public TemplateStroke? Stroke { get; set; }
    [DataMember] public TemplateEndpoint? Endpoint { get; set; }
    [DataMember] public string? PictureId { get; set; }
    [DataMember] public TemplateFont? Font { get; set; }
    [DataMember] public bool WholePointFont { get; set; }
    [DataMember] public string? FormatCommand { get; set; }
    [DataMember] public string Kind { get; set; } = "";
    [DataMember] public string Text { get; set; } = "";
    [DataMember] public bool Editable { get; set; }
    [DataMember] public bool CanEditParagraphs { get; set; }
    [DataMember] public TemplateBounds Bounds { get; set; } = new();
    [DataMember] public string? FontName { get; set; }
    [DataMember] public double? FontSize { get; set; }
    [DataMember] public bool Bold { get; set; }
    [DataMember] public bool Italic { get; set; }
    [DataMember] public bool Underline { get; set; }
    [DataMember] public string? Color { get; set; }
    [DataMember] public string? Background { get; set; }
    [DataMember] public string? Alignment { get; set; }
}

[DataContract]
internal sealed class TemplateTextElement
{
    [DataMember] public int Index { get; set; }
    [DataMember] public int Paragraph { get; set; }
    [DataMember] public string Text { get; set; } = "";
    [DataMember] public bool IsField { get; set; }
    [DataMember] public TemplateFont Font { get; set; } = new();
    [DataMember] public string? Color { get; set; }
    internal TemplateObject? Owner { get; set; }
}

[DataContract]
internal sealed class TemplateEndpoint
{
    [DataMember] public int X { get; set; }
    [DataMember] public int Y { get; set; }
    [DataMember] public bool ReversedWidth { get; set; }
    [DataMember] public bool ReversedHeight { get; set; }

    [DataMember] public int? MaxX { get; set; }
    [DataMember] public int? MaxY { get; set; }

    public (long X, long Y, int MaxX, int MaxY) At(TemplateBounds original, TemplateBounds current) =>
        ((long)X + current.Left - original.Left + (ReversedWidth ? -1 : 1) * (current.Width - original.Width),
         (long)Y + current.Top - original.Top + (ReversedHeight ? -1 : 1) * (current.Height - original.Height),
         MaxX ?? short.MaxValue, MaxY ?? short.MaxValue);
}

[DataContract]
internal sealed class TemplateBounds
{
    [DataMember] public int Left { get; set; }
    [DataMember] public int Top { get; set; }
    [DataMember] public int Width { get; set; }
    [DataMember] public int Height { get; set; }

    public bool SameAs(TemplateBounds other) => Left == other.Left && Top == other.Top && Width == other.Width && Height == other.Height;
}

[DataContract]
internal sealed class TemplateNewGroup
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public string Field { get; set; } = "";
    [DataMember] public string Order { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public string? Interval { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? SumField { get; set; }
}

[DataContract]
internal sealed class TemplateFieldChoice
{
    [DataMember] public string? Kind { get; set; }
    [DataMember] public string Source { get; set; } = "";
    public override string ToString() => Kind == null ? Source : Kind + " · " + Source;
}

[DataContract]
internal sealed class TemplateInsertion
{
    [DataMember(EmitDefaultValue = false)] public bool AllowDiagonalLines { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool CreateSubreport { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Report { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? ReportName { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Image { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Binding { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? BindingKind { get; set; }
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public int Section { get; set; }
    [DataMember] public string Kind { get; set; } = "";
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public TemplateBounds Bounds { get; set; } = new();
}

[DataContract]
internal sealed class TemplateNewClockRequest
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public bool Created { get; set; }
}

[DataContract]
internal sealed class TemplateNewClock
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public string Design { get; set; } = "";
    [DataMember] public int Day { get; set; }
    [DataMember] public int Seconds { get; set; }
}

[DataContract]
internal sealed class TemplateSubreport
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public TemplateLayout Layout { get; set; } = new();
    public override string ToString() => Name;

    internal static IEnumerable<TemplateSubreport> All(TemplateLayout root) =>
        new TemplateSubreport { Name = "Main report", Layout = root }.WithDescendants();

    private IEnumerable<TemplateSubreport> WithDescendants()
    {
        yield return this;
        foreach (var sub in Layout.Subreports)
            foreach (var document in sub.WithDescendants()) yield return document;
    }
}

[DataContract]
internal sealed class TemplateMeasure
{
    [DataMember] public string Label { get; set; } = "";
}

[DataContract]
internal sealed class TemplateGrid
{
    [DataMember] public TemplateMeasure[] Measures { get; set; } = Array.Empty<TemplateMeasure>();
    [DataMember] public bool CanEditOptions { get; set; }
    [DataMember] public GridSettings Options { get; set; } = new();
}

[DataContract]
internal sealed class GridSettings
{
    [DataMember] public bool ShowGrid { get; set; }
    [DataMember] public bool RowGrandTotals { get; set; }
    [DataMember] public bool ColumnGrandTotals { get; set; }
}

[DataContract]
internal sealed class TemplateStroke
{
    [DataMember] public int Style { get; set; }
    [DataMember] public string? Color { get; set; }
    [DataMember] public int Twips { get; set; }
    [DataMember] public bool Rising { get; set; }
    [DataMember] public int? EndSection { get; set; }
    [DataMember] public int EndBottom { get; set; }
}

[DataContract]
internal sealed class TemplatePicture
{
    [DataMember] public string? DataUrl { get; set; }
}

[DataContract]
internal sealed class TemplateLinkField
{
    [DataMember] public string Source { get; set; } = "";
    [DataMember] public byte Type { get; set; }
    [DataMember] public byte ParameterType { get; set; }
}

[DataContract]
internal sealed class TemplateSubreportFieldLink
{
    [DataMember] public string Parameter { get; set; } = "";
    [DataMember] public string? Source { get; set; }
    [DataMember] public byte Type { get; set; }
    [DataMember] public bool CanRemove { get; set; }
    [DataMember] public bool CanSetSelection { get; set; }
    [DataMember] public bool? SelectData { get; set; }
    [DataMember] public string? SelectionField { get; set; }
    public override string ToString() => Source == null ? Parameter + " (unlinked)" : Parameter;
}

[DataContract]
internal sealed class TemplatePictureBinding
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public int PictureIndex { get; set; }
    [DataMember] public string Source { get; set; } = "";
}

[DataContract]
internal sealed class TemplateSubreportLinkChange
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Parameter { get; set; } = "";
    [DataMember] public string? Source { get; set; }
    [DataMember] public string Action { get; set; } = "Change";
    [DataMember(EmitDefaultValue = false)] public bool? SelectData { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? SelectionField { get; set; }
}

[DataContract]
internal sealed class TemplateDestination
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public int Section { get; set; }
    [DataMember] public int BottomTwips { get; set; }
}

[DataContract]
internal sealed class TemplateDrawingStyle
{
    [DataMember] public int Pattern { get; set; }
    [DataMember] public int WidthTwips { get; set; }
    [DataMember] public string Color { get; set; } = "";
    [DataMember] public string? Fill { get; set; }

    public bool SameAs(TemplateDrawingStyle other) => Pattern == other.Pattern && WidthTwips == other.WidthTwips
        && Color == other.Color && Fill == other.Fill;
}

[DataContract]
internal sealed class TemplateFont
{
    [DataMember] public string Family { get; set; } = "";
    [DataMember] public double Size { get; set; }
    [DataMember] public bool Bold { get; set; }
    [DataMember] public bool Italic { get; set; }
    [DataMember] public bool Underline { get; set; }
    [DataMember] public bool Strikeout { get; set; }

    public bool SameAs(TemplateFont other) => string.Equals(Family, other.Family, StringComparison.Ordinal)
        && Size == other.Size && Bold == other.Bold && Italic == other.Italic && Underline == other.Underline && Strikeout == other.Strikeout;
}

[DataContract]
internal sealed class TemplateChanges
{
    // The selection belongs to the root layout, even while a subreport is active.
    internal string? Revision { get; set; }
    internal int WriteVersion { get; set; }
    [DataMember] public Dictionary<string, string> Labels { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, string> Bindings { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, TemplateBounds> Bounds { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, GridSettings> Grids { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, TemplateDrawingStyle> DrawingStyles { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, TemplateFont> Fonts { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, string> GroupIntervals { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, string> GroupOrders { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, string> SuppressFormulas { get; } = new(StringComparer.Ordinal);
    [DataMember] public Dictionary<string, string> FormatFormulas { get; } = new(StringComparer.Ordinal);
    // Each edit replaces its value. Keep independent dictionaries when restoring a history entry.
    internal TemplateChanges Copy()
    {
        var copy = new TemplateChanges { Revision = Revision, WriteVersion = WriteVersion };
        foreach (var item in Labels) copy.Labels.Add(item.Key, item.Value);
        foreach (var item in Bindings) copy.Bindings.Add(item.Key, item.Value);
        foreach (var item in Bounds) copy.Bounds.Add(item.Key, item.Value);
        foreach (var item in Grids) copy.Grids.Add(item.Key, item.Value);
        foreach (var item in DrawingStyles) copy.DrawingStyles.Add(item.Key, item.Value);
        foreach (var item in Fonts) copy.Fonts.Add(item.Key, item.Value);
        foreach (var item in GroupIntervals) copy.GroupIntervals.Add(item.Key, item.Value);
        foreach (var item in GroupOrders) copy.GroupOrders.Add(item.Key, item.Value);
        foreach (var item in SuppressFormulas) copy.SuppressFormulas.Add(item.Key, item.Value);
        foreach (var item in FormatFormulas) copy.FormatFormulas.Add(item.Key, item.Value);
        return copy;
    }
    public int Count => Bindings.Count + Labels.Count + Bounds.Count + Grids.Count + DrawingStyles.Count + Fonts.Count + GroupOrders.Count + GroupIntervals.Count + SuppressFormulas.Count + FormatFormulas.Count;
}

[DataContract]
internal sealed class TemplateWrite
{
    [DataMember] public string Revision { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public TemplateChanges? Changes { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateInsertion? Insert { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateNewGroup? InsertGroup { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateGroupSummary? InsertSummary { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? DeleteControl { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateDestination? SetDrawingDestination { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateSubreportLinkChange? SetSubreportLink { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateSubreportLinkChange[]? SetSubreportLinks { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateObjectFormat? SetObjectFormat { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplatePrintDateAndTime? SetPrintDateAndTime { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateParameterChange? SetParameter { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateNewRunningTotal? InsertRunningTotal { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplateScript? SetScript { get; set; }
    [DataMember(EmitDefaultValue = false)] public TemplatePictureBinding? SetDatabasePictureField { get; set; }
}

[DataContract]
internal sealed class TemplateScript
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public int? Ordinal { get; set; }
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Syntax { get; set; } = "Crystal";
    [DataMember] public string ResultType { get; set; } = "Auto";
    [DataMember] public string Kind { get; set; } = "Formula field";
    [DataMember(EmitDefaultValue = false)] public bool? DefaultValuesForNulls { get; set; }
    [DataMember] public string Text { get; set; } = "";
}

[DataContract]
internal sealed class TemplateScriptInfo
{
    [DataMember] public bool? DefaultValuesForNulls { get; set; }
    [DataMember] public int Ordinal { get; set; }
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Kind { get; set; } = "";
    [DataMember] public string Syntax { get; set; } = "";
    [DataMember] public string ResultType { get; set; } = "";
    [DataMember] public string Text { get; set; } = "";
    public override string ToString() => Kind == "Formula field" ? "@" + Name : Kind == "Custom function" ? Name + "()" : Kind == "Formatting" ? Name + " (" + Ordinal + ")" : Kind;
}

[DataContract]
internal sealed class PreviewRequest
{
    [DataMember] public int? Measure { get; set; } = 0;
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Data { get; set; } = "";
}

[DataContract]
internal sealed class SuppressCheckRequest
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Formula { get; set; } = "";
}

[DataContract]
internal sealed class PreviewTable
{
    [DataMember] public string[] Headers { get; set; } = Array.Empty<string>();
    [DataMember] public string[][] Rows { get; set; } = Array.Empty<string[]>();
}

[DataContract]
internal sealed class TemplateRow
{
    [DataMember] public RowSection[] Sections { get; set; } = Array.Empty<RowSection>();
    [DataMember] public string[] Diagnostics { get; set; } = Array.Empty<string>();
}
[DataContract]
internal sealed class RowSection
{
    [DataMember] public bool Hidden { get; set; }
    [DataMember] public string? Background { get; set; }
    [DataMember] public RowValue[] Objects { get; set; } = Array.Empty<RowValue>();
}
[DataContract]
internal sealed class RowValue
{
    [DataMember] public Dictionary<string,string>? Styles { get; set; }
    [DataMember] public bool Hidden { get; set; }
    [DataMember] public string? Text { get; set; }
    [DataMember] public string? Color { get; set; }
    [DataMember] public string? Background { get; set; }
    [DataMember] public bool? Bold { get; set; }
    [DataMember] public bool? Italic { get; set; }
}

[DataContract]
internal sealed class TemplateBinding
{
    [DataMember] public string Source { get; set; } = "";
    [DataMember] public string Type { get; set; } = "";
}


[DataContract]
internal sealed class PrintSnapshot
{
    internal byte[] Source { get; set; } = Array.Empty<byte>();
    [DataMember] public PrintSubreportLink[] Links { get; set; } = Array.Empty<PrintSubreportLink>();
    [DataMember] public string? RefreshedData { get; set; }
    [DataMember] public string? RefreshMessage { get; set; }
    [DataMember] public string? SavedRowsMessage { get; set; }
    [DataMember] public string Pdf { get; set; } = "";
    [DataMember] public string TableGuide { get; set; } = "";
    [DataMember] public string[] Warnings { get; set; } = Array.Empty<string>();
    [DataMember] public PrintRangePrompt[] Ranges { get; set; } = Array.Empty<PrintRangePrompt>();
}

[DataContract]
internal sealed class PrintSubreportLink
{
    [DataMember] public int Page { get; set; }
    [DataMember] public double X { get; set; }
    [DataMember] public double Y { get; set; }
    [DataMember] public double Width { get; set; }
    [DataMember] public double Height { get; set; }
    [DataMember] public string Caption { get; set; } = "";
    [DataMember] public PrintSubreportTarget Target { get; set; } = new();
}

[DataContract]
internal sealed class PrintSubreportTarget
{
    [DataMember] public int Section { get; set; }
    [DataMember] public int Placement { get; set; }
    [DataMember(EmitDefaultValue = false)] public long? StartedAtUnixSeconds { get; set; }
    [DataMember] public Dictionary<string, string?> Parameters { get; set; } = new();
}

[DataContract]
internal sealed class PrintRangePrompt
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public string Prompt { get; set; } = "";
    [DataMember] public string Type { get; set; } = "";
    [DataMember] public PrintInterval[] Values { get; set; } = Array.Empty<PrintInterval>();
}

[DataContract]
internal sealed class PrintInterval
{
    [DataMember] public string? Lower { get; set; }
    [DataMember] public string? Upper { get; set; }
    [DataMember] public bool IncludeLower { get; set; }
    [DataMember] public bool IncludeUpper { get; set; }
}

[DataContract]
internal sealed class PrintPage
{
    [DataMember] public int Number { get; set; }
    [DataMember] public int Count { get; set; }
    [DataMember] public string Image { get; set; } = "";
    [DataMember] public string Text { get; set; } = "";
}
