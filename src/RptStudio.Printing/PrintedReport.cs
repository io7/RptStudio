using System.Text.Json;
using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Rendering.Skia;

namespace RptStudio.Printing;

public sealed record PrintedReport(byte[] Pdf, IReadOnlyList<string> Warnings)
{
    public IReadOnlyList<SubreportLink> Links { get; init; } = [];
    public string TableGuide { get; init; } = "";
    public IReadOnlyList<RangePrompt> Ranges { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RefreshedData { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RefreshMessage { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? SavedRowCount { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SavedSubreportCounts? SavedSubreports { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SavedRowsMessage
    {
        get
        {
            if (SavedRowCount is not int main) return null;
            string rows = main == 1 ? "row" : "rows";
            if (SavedSubreports is not { } children) return $"Loaded {main} saved {rows}.";
            return $"Loaded {main} main {rows} and {children.Rows} {(children.Rows == 1 ? "row" : "rows")} from " +
                $"{children.Reports} {(children.Reports == 1 ? "subreport" : "subreports")}.";
        }
    }
    public const int MaxPdfSize = 32 * 1024 * 1024;

    /// <param name="reportPath">The path of the file that the template came from, for the File Path and Name field.</param>
    public static async Task<PrintedReport> RenderAsync(byte[] template, JsonElement data, JsonElement rangeEdits = default, string? sqlitePath = null,
        bool useSavedRows = false, bool applySavedSelection = false, string? reportPath = null)
    {
        PrintData.CheckInputSize(data);
        return await RenderCoreAsync(template, data, null, rangeEdits, sqlitePath, useSavedRows, applySavedSelection, reportPath: reportPath);
    }

    internal static async Task<PrintedReport> RenderCoreAsync(byte[] template, JsonElement data, PrintClock? parentClock,
        JsonElement rangeEdits = default, string? sqlitePath = null, bool useSavedRows = false, bool applySavedSelection = false,
        TablePrintInput.PreparedDataSet? preparedDataSet = null, bool declaredColumns = false, bool mainReport = true,
        DataClock? dataRead = null, string? reportPath = null)
    {
        var started = DateTime.Now;
        var read = useSavedRows ? default : sqlitePath != null ? DataClock.At(started) : dataRead ?? DataClock.Read(data, started);
        using var input = new MemoryStream(template, writable: false);
        ReportDocument.CheckFileSize(input.Length);
        // Opening the design checks the stored pictures against their limits. The parser loads them as they are.
        var opened = ReportDocument.OpenForPrint(template);
        var parsed = RptParser.Parse(input);
        if (!parsed.Success || parsed.Report == null) throw new InvalidDataException("This template cannot be printed.");
        // A subreport printed on its own keeps the page its storage gives it.
        if (mainReport) DefaultPageMargins.Apply(parsed);
        PrintStoredReferences.Restore(parsed.Report, opened, template);
        var values = new SpecialFieldValues(read, opened.Summary, reportPath);
        var layout = PlacedSpecialFields.ForPrinting(opened, parsed.Report, mainReport ? values : values.ForSubreport());
        PrintTopN.Restore(parsed.Report, layout);
        // Determine the scope of each variable while the model and the layout still
        // have the same formula text. The print pass needs totals for non-local state.
        layout = PrintOwnVariables.Localize(parsed.Report, layout);
        var totalWarnings = new List<string>();
        layout = PrintedTotals.Separate(parsed.Report, layout, totalWarnings);
        PrintGroupStatistics.NormalizeSources(parsed.Report, layout);
        PrintSubreportParameters.ResolveLinkedFieldTables(parsed.Report);
        if (PrintOlapGrids.Refusal(layout) is { } refusal) throw new InvalidDataException(refusal);
        if (useSavedRows && sqlitePath != null) throw new ArgumentException("Choose one preview data source.");
        var linkedRecords = new Dictionary<ReportDefinition, HashSet<string>>();
        var scripts = PrintScripts.Configure(parsed.Report, layout, useSavedRows || applySavedSelection, linkedRecords);
        PrintSummaryGroups.Check(parsed.Report, layout);
        PrintTemporalShapes.Apply(parsed.Report, layout);
        var pictures = DatabasePictures.Sources(parsed.Report, layout);
        SavedSubreportCounts? childCounts = null;
        if (useSavedRows || sqlitePath != null) PrintData.CheckRefreshDesigns(parsed.Report, layout);
        using var refreshed = useSavedRows ? SavedPreviewData.Read(template, parsed.Report, data, out childCounts)
            : sqlitePath == null ? null : SqlitePreviewData.Read(sqlitePath, parsed.Report, data, pictures, read);
        if (refreshed != null) data = refreshed.RootElement;
        using var dataSetPayload = preparedDataSet?.EncodeFor(parsed.Report);
        if (dataSetPayload != null) data = dataSetPayload.RootElement;
        NativeShapeModel.ApplyForPrint(parsed, template);
        bool hasFormatRules = PrintConditionalFormats.HasRules(layout, parsed.Report);
        bool calculate = scripts.Count != 0 || PrintRecordFormulas.HasFormulas(parsed.Report) || PrintGroupOrders.HasNamedGroups(layout) || PrintTopN.RanksByFormula(layout);
        bool hasReadTime = linkedRecords.Count > 0 || ReadTimeFormulas.Present(layout);
        // The opening of a subreport with a parameter asks which formula values a record gives.
        var originals = calculate || hasFormatRules || hasReadTime || PrintData.Descendants(parsed.Report).Any(s => s.Report!.Fields.OfType<ParameterField>().Any()) ? new Dictionary<DataRow, JsonElement>() : null;
        var overrides = PrintData.Read(data, parsed.Report, originals, pictures);
        PrintSubreportParameters.RespectRemovedLinks(parsed.Report, layout);
        // A database or the saved rows supply every column they have. Only a caller can leave one out.
        string[] missing = refreshed == null ? PrintMissingColumns.Warnings(parsed.Report, layout, overrides, declaredColumns, applySavedSelection).ToArray() : [];
        missing = [.. missing, .. PrintMissingColumns.WithoutTable(parsed.Report, layout, overrides, applySavedSelection)];
        string guide = PrintData.Describe(parsed.Report);
        // An on-demand subreport is given only this start, and must find the same moment for its rows.
        var printClock = parentClock ?? PrintClock.Read(data, layout.FixedPrintClock, started);
        if (PlacedFieldBindings.HasSharedColumns(parsed.Report)) PlacedFieldBindings.Apply(parsed.Report, layout);
        var prompts = layout.Inputs?.Prompts;
        var stored = SavedParameterRanges.Read(template, parsed.Report, prompts, overrides.Parameters);
        var ranges = PrintParameters.Apply(parsed.Report, overrides, stored, data, rangeEdits, scripts.GetValueOrDefault(parsed.Report), layout.Functions, prompts, layout);
        NativeParameterPrompt.RequireAnswers(layout, overrides.Parameters.Keys.Select(n => "?" + n), PrintParameters.Uses(parsed.Report, layout));
        string[] unlisted = [.. PrintListAnswers.Warnings(template, data, rangeEdits, prompts), .. PrintListAnswers.SubreportWarnings(parsed.Report, layout, data)];
        // The RDL engine coerces parameters as scalars. The Crystal evaluator consumes the
        // native range and array values when it calculates record and print-time formulas.
        var rangeNames = stored.Keys.Concat(prompts?.Values.Where(p => p.Multiple).Select(p => p.Name) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var answerWarnings = PrintParameters.Settle(parsed.Report, overrides, rangeNames);
        PrintParameters.SettleTimes(parsed.Report, layout, overrides);
        foreach (var sub in PrintData.Descendants(parsed.Report).Select(placement => placement.Report).Distinct())
            if (sub?.RecordSelectionFormula is { } selection) sub.RecordSelectionFormula = PrintTimeFunctions.WithClock(selection, printClock);
        IReadOnlyList<string> orderWarnings = [.. PrintGroupOrders.ApplyFormulas(parsed.Report, layout, overrides, printClock), .. PrintTopN.KeepOriginalOrder(parsed.Report, layout, overrides)];
        Dictionary<ReportLayout, ReadTimeFormulas>? reading = null;
        if (hasReadTime) (layout, reading) = await ReadTimeFormulas.PrepareAsync(parsed.Report, layout, overrides, originals!, printClock, rangeNames,
            linkedRecords, useSavedRows || applySavedSelection);
        // A formula that was calculated while the records were read is a column by now.
        string[] late = [.. PrintLateSelections.Warnings(parsed.Report, layout, useSavedRows || applySavedSelection)];
        var civilText = new Dictionary<Majorsilence.Crystal.Model.Objects.FieldObject, string>();
        var namedGroups = PrintGroupOrders.Begin(parsed.Report, layout, overrides, scripts, reading);
        PrintTopN.Compute(parsed.Report, layout, overrides, scripts, reading);
        var openings = new Dictionary<ReportDefinition, PrintRecordFormulas.Opening>();
        var errors = calculate ? PrintRecordFormulas.Apply(parsed.Report, layout, overrides, originals!, printClock, scripts, civilText, reading, openings) : [];
        orderWarnings = [.. orderWarnings, .. PrintGroupOrders.Finish(namedGroups)];
        if (pictures.Values.Any(fields => fields.Count > 0)) DatabasePictures.Apply(parsed.Report, layout, overrides);
        foreach (var (definition, scope) in PrintData.Scopes(parsed.Report, layout, overrides))
            PrintPlainCaptions.MeasureUniformParagraphRuns(definition, scope.Layout);
        // A formula that the formula engine evaluated is a column by now.
        string[] unread = [.. PrintData.Scopes(parsed.Report, layout, overrides).SelectMany(s => BasicFormulas.Warnings(s.Key, s.Value.Layout)).Distinct()];
        var pictureWarnings = PrintStoredPictures.Apply(parsed.Report, layout);
        var designs = PrintData.Scopes(parsed.Report, layout, overrides).Select(s => KeyValuePair.Create(s.Key, s.Value.Layout)).ToArray();
        PrintObjectLooks.Prepare(designs);
        PrintOpeningErrors.Add(parsed.Report, layout, overrides, printClock, reading, useSavedRows || applySavedSelection, originals, openings);
        var formatPlan = hasFormatRules ? PrintConditionalFormats.Apply(parsed.Report, layout, overrides, originals, printClock, reading, openings) : null;
        foreach (var (site, text) in civilText) (formatPlan ??= new()).Target(site).LiteralText = text;
        foreach (var (site, expression) in errors) (formatPlan ??= new()).MarkRecordErrorExpression(site, expression);
        PrintParameters.MarkPlaced(parsed.Report, layout, overrides.Parameters, ref formatPlan);
        PrintLineLimits.Mark(parsed.Report, ref formatPlan);
        PrintObjectLooks.Mark(designs, ref formatPlan);
        var result = await ModelPrinter.RenderAsync(parsed.Report, overrides, rangeNames, formatPlan, printClock, layout, reading, openings);
        return result with { Warnings = [.. unlisted, .. answerWarnings, .. orderWarnings, .. result.Warnings, .. pictureWarnings,
            .. missing, .. PlacedSpecialFields.Warnings(layout), .. unread, .. late, .. totalWarnings],
            TableGuide = guide, Ranges = ranges, RefreshedData = refreshed?.RootElement.GetRawText(),
            SavedRowCount = useSavedRows ? data.GetProperty("rows").GetArrayLength() : null, SavedSubreports = childCounts };
    }

    public static PrintedPage ReadPage(byte[] pdf, int number)
    {
        using var document = PdfDocument.Open(pdf, SkiaRenderingParsingOptions.Instance);
        if (number < 1 || number > document.NumberOfPages) throw new ArgumentException("Choose a page in the printed report.");
        document.AddSkiaPageFactory();
        var page = document.GetPage(number);
        double longest = Math.Max(page.Width, page.Height);
        if (!double.IsFinite(longest) || Math.Min(page.Width, page.Height) < 1)
            throw new InvalidDataException("The printed page has invalid dimensions.");
        float scale = (float)Math.Min(1.75, 1800 / longest);
        using var bitmap = document.GetPageAsSKBitmap(number, scale, SKColors.White);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return new(number, document.NumberOfPages, png.ToArray(), ContentOrderTextExtractor.GetText(page));
    }
}

public sealed record SavedSubreportCounts(int Reports, int Rows);

public sealed record PrintedPage(int Number, int Count, byte[] Image, string Text);
