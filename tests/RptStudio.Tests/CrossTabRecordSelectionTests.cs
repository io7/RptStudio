using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class CrossTabRecordSelectionTests
{
    private const string SumLabel = "Sum of invoice.amount_gross";
    private const string CountLabel = "Distinct count of invoice.invoice_id";
    private static readonly byte[] InvoiceAging = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));

    private static LayoutObject Grid(ReportDocument doc) =>
        Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null);

    private static byte[] WithRecordSelection(byte[] template, string formula)
    {
        var doc = ReportDocument.Open(template);
        var slot = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        return doc.SetScript(new("", slot.Name, "Crystal", "Boolean", formula) { Kind = slot.Kind, Ordinal = slot.Ordinal });
    }

    private static Dictionary<string, object?>[] SampleInvoices() =>
    [
        Invoice(101, "2025-11-05", "East", -15.50m, 111m),
        Invoice(102, "2025-11-01", "East", 120.00m, 222m),
        Invoice(103, "2025-10-15", "West", 250.25m, 333m),
        Invoice(104, "2025-10-01", "East", 80.50m, 444m),
        Invoice(105, "2025-09-16", "West", 1100.00m, 555m),
        Invoice(106, "2025-09-10", "East", 340.75m, 666m),
        Invoice(107, "2025-08-20", "West", 410.00m, 777m),
        Invoice(108, "2025-07-01", "East", 600.00m, 888m),
        Invoice(109, "2025-10-31", "West", 95.00m, 999m)
    ];

    private static Dictionary<string, object?> Invoice(int id, string? dueDate, string region, decimal amountGross, decimal amountNet) => new()
    {
        ["invoice.invoice_id"] = id,
        ["invoice.due_date"] = dueDate,
        ["region.name"] = region,
        ["invoice.amount_gross"] = amountGross,
        ["invoice.amount_net"] = amountNet
    };

    private static string Payload(IEnumerable<Dictionary<string, object?>> rows, object? parameters = null) =>
        parameters == null
            ? JsonSerializer.Serialize(new { reportDate = "2025-10-31", rows })
            : JsonSerializer.Serialize(new { reportDate = "2025-10-31", rows, parameters });

    private static async Task<string> RenderPageTextAsync(byte[] report, string json, bool expectNoWarnings = true)
    {
        using var data = JsonDocument.Parse(json);
        var printed = await PrintedReport.RenderAsync(report, data.RootElement);
        if (expectNoWarnings) Assert.Empty(printed.Warnings);
        var page = PrintedReport.ReadPage(printed.Pdf, 1);
        Assert.Equal(1, page.Count);
        return Regex.Replace(page.Text, @"\s+", " ");
    }

    private static void AssertStackedRowsInPdf(CrossTabPreview preview, string pdfText)
    {
        Assert.Equal(0, preview.Rows.Count % 2);
        for (int i = 0; i < preview.Rows.Count; i += 2)
        {
            string expectedRow = preview.Rows[i][0] + " " + string.Join(" ", preview.Rows[i][2..]) + " " + string.Join(" ", preview.Rows[i + 1][2..]);
            Assert.Contains(expectedRow, pdfText);
        }
    }

    [Fact]
    public async Task UnfilteredInvoiceAgingNegativeControlMatchesPrintedPdf()
    {
        string json = Payload(SampleInvoices());
        var doc = ReportDocument.Open(InvoiceAging);
        var grid = Grid(doc);
        var preview = doc.PreviewCrossTab(grid.Id, json, null);

        string[][] expected =
        [
            ["1-30", SumLabel, "80.50", "250.25", "330.75"],
            ["1-30", CountLabel, "1", "1", "2"],
            ["31-60", SumLabel, "340.75", "1,100.00", "1,440.75"],
            ["31-60", CountLabel, "1", "1", "2"],
            ["61-90", SumLabel, "0.00", "410.00", "410.00"],
            ["61-90", CountLabel, "0", "1", "1"],
            ["90+", SumLabel, "600.00", "0.00", "600.00"],
            ["90+", CountLabel, "1", "0", "1"],
            ["Current", SumLabel, "104.50", "95.00", "199.50"],
            ["Current", CountLabel, "2", "1", "3"],
            ["Total", SumLabel, "1,125.75", "1,855.25", "2,981.00"],
            ["Total", CountLabel, "5", "4", "9"]
        ];
        Assert.Equal(new[] { "@AgingBucket", "Summary", "East", "West", "Total" }, preview.Headers);
        Assert.Equal(expected, preview.Rows.ToArray());

        string pdfText = await RenderPageTextAsync(InvoiceAging, json);
        AssertStackedRowsInPdf(preview, pdfText);
    }

    [Fact]
    public async Task FilteredNonTerminalRowsMatchPrintedTotalsAndDistinctCountsAfterNativeSaveAndReopen()
    {
        byte[] saved = WithRecordSelection(InvoiceAging, "{invoice.invoice_id} <> 101 And {invoice.invoice_id} <> 105");
        var reopened = ReportDocument.Open(saved);
        var grid = Grid(reopened);

        string[][] expected =
        [
            ["1-30", SumLabel, "80.50", "250.25", "330.75"],
            ["1-30", CountLabel, "1", "1", "2"],
            ["31-60", SumLabel, "340.75", "0.00", "340.75"],
            ["31-60", CountLabel, "1", "0", "1"],
            ["61-90", SumLabel, "0.00", "410.00", "410.00"],
            ["61-90", CountLabel, "0", "1", "1"],
            ["90+", SumLabel, "600.00", "0.00", "600.00"],
            ["90+", CountLabel, "1", "0", "1"],
            ["Current", SumLabel, "120.00", "95.00", "215.00"],
            ["Current", CountLabel, "1", "1", "2"],
            ["Total", SumLabel, "1,141.25", "755.25", "1,896.50"],
            ["Total", CountLabel, "4", "3", "7"]
        ];

        var forward = SampleInvoices();
        foreach (var rows in new[] { forward, forward.Reverse().ToArray() })
        {
            string json = Payload(rows);
            var previewAll = reopened.PreviewCrossTab(grid.Id, json, null);
            Assert.Equal(expected, previewAll.Rows.ToArray());
            Assert.Equal(new[] { "Total", "1,141.25", "755.25", "1,896.50" }, reopened.PreviewCrossTab(grid.Id, json, 0).Rows[^1]);
            Assert.Equal(new[] { "Total", "4", "3", "7" }, reopened.PreviewCrossTab(grid.Id, json, 1).Rows[^1]);

            string pdfText = await RenderPageTextAsync(saved, json);
            AssertStackedRowsInPdf(previewAll, pdfText);
            Assert.DoesNotContain("2,981.00", pdfText);
            Assert.DoesNotContain("1,440.75", pdfText);
        }
        Assert.Equal(saved, reopened.SaveDesign(new()));
    }

    [Fact]
    public async Task FilteredNonTerminalRowsMatchPrintedMinimumAfterNativeCalculationAndSelectionEdit()
    {
        var doc = ReportDocument.Open(InvoiceAging);
        var expert = new FormatTarget("", Grid(doc).FormatIndex!.Value) { CrossTabExpert = true };
        byte[] withMinimum = doc.SetObjectFormat(new(expert, [new("SummaryOperation0", "Minimum")]));
        byte[] filtered = WithRecordSelection(withMinimum, "{invoice.invoice_id} <> 101 And {invoice.invoice_id} <> 105");
        var reopened = ReportDocument.Open(filtered);
        var grid = Grid(reopened);

        string json = Payload(SampleInvoices());
        var preview = reopened.PreviewCrossTab(grid.Id, json, 0);
        Assert.Equal(new[] { "Current", "120.00", "95.00", "95.00" }, preview.Rows.Single(r => r[0] == "Current"));
        Assert.Equal(new[] { "Total", "80.50", "95.00", "80.50" }, preview.Rows[^1]);

        var previewAll = reopened.PreviewCrossTab(grid.Id, json, null);
        string pdfText = await RenderPageTextAsync(filtered, json);
        AssertStackedRowsInPdf(previewAll, pdfText);
        Assert.DoesNotContain("-15.50", pdfText);
    }

    [Fact]
    public async Task FormulaAndDateRecordSelectionMatchPrintedBuckets()
    {
        byte[] formulaFiltered = WithRecordSelection(InvoiceAging, """{@AgingBucket} <> "1-30" """);
        var reopened = ReportDocument.Open(formulaFiltered);
        var grid = Grid(reopened);
        string json = Payload(SampleInvoices());

        var previewAll = reopened.PreviewCrossTab(grid.Id, json, null);
        Assert.DoesNotContain(previewAll.Rows, r => r[0] == "1-30");
        Assert.Equal(new[] { "Total", SumLabel, "1,045.25", "1,605.00", "2,650.25" }, previewAll.Rows[^2]);
        Assert.Equal(new[] { "Total", CountLabel, "4", "3", "7" }, previewAll.Rows[^1]);

        string pdfText = await RenderPageTextAsync(formulaFiltered, json);
        Assert.DoesNotContain("1-30", pdfText);
        AssertStackedRowsInPdf(previewAll, pdfText);

        // Typed date comparison and explicit null exclusion.
        byte[] dateFiltered = WithRecordSelection(InvoiceAging, "Not IsNull({invoice.due_date}) And {invoice.due_date} >= Date(2025, 9, 1)");
        var dateDoc = ReportDocument.Open(dateFiltered);
        var withNullRow = SampleInvoices().Append(Invoice(110, null, "East", 5000.00m, 1000m)).ToArray();
        string dateJson = Payload(withNullRow);
        var datePreview = dateDoc.PreviewCrossTab(Grid(dateDoc).Id, dateJson, null);
        Assert.Equal(new[] { "1-30", "31-60", "Current", "Total" }, datePreview.Rows.Where((_, i) => i % 2 == 0).Select(r => r[0]));
        Assert.Equal(new[] { "Total", SumLabel, "525.75", "1,445.25", "1,971.00" }, datePreview.Rows[^2]);
        Assert.Equal(new[] { "Total", CountLabel, "4", "3", "7" }, datePreview.Rows[^1]);

        string datePdfText = await RenderPageTextAsync(dateFiltered, dateJson);
        AssertStackedRowsInPdf(datePreview, datePdfText);
    }

    [Fact]
    public async Task RecordSelectionRunsBeforeGroupingFormulaProjectionAndHandlesEmptySurvivingSet()
    {
        var doc = ReportDocument.Open(InvoiceAging);
        var bucket = doc.Layout.Scripts.Single(s => s.Name == "AgingBucket");
        byte[] withSubscriptHazard = doc.SetScript(new("", bucket.Name, "Crystal", "String",
            """If {invoice.invoice_id} = 101 Then "Token"[{invoice.invoice_id} - 101] Else "Current" """) { Ordinal = bucket.Ordinal });
        byte[] filtered = WithRecordSelection(withSubscriptHazard, "{invoice.invoice_id} <> 101");

        var reopened = ReportDocument.Open(filtered);
        var rows = SampleInvoices().Take(2).ToArray(); // 101 (excluded, would fail @AgingBucket) and 102 (120.00, East)
        string json = Payload(rows);
        var preview = reopened.PreviewCrossTab(Grid(reopened).Id, json, null);
        Assert.Equal(new[] { "Current", SumLabel, "120.00", "120.00" }, preview.Rows[0]);
        Assert.Equal(new[] { "Total", CountLabel, "1", "1" }, preview.Rows[^1]);

        string pdfText = await RenderPageTextAsync(filtered, json);
        AssertStackedRowsInPdf(preview, pdfText);

        // Selecting zero rows leaves the grand total blank, matching an empty dataset and PDF.
        byte[] none = WithRecordSelection(InvoiceAging, "{invoice.invoice_id} < 0");
        var noneDoc = ReportDocument.Open(none);
        var emptyPreview = noneDoc.PreviewCrossTab(Grid(noneDoc).Id, json, 0);
        Assert.Equal(new[] { "Total", "" }, Assert.Single(emptyPreview.Rows));
        string emptyPdf = await RenderPageTextAsync(none, json);
        Assert.DoesNotContain("120.00", emptyPdf);
    }

    [Fact]
    public async Task ParameterizedAndSavedRecordSelectionMatchesPrintedPdfWithoutLeaking()
    {
        // 1. Saved scalar parameter selection (tag 49) + explicit override + revert to saved.
        byte[] withCity = ReportDocument.Open(InvoiceAging).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = "City", Type = "String" }));
        int cityId = ReportDocument.Open(withCity).Layout.Inputs!.Prompts["City"].Id;
        byte[] savedScalar = WithRecordSelection(SubreportImportTests.WithSavedCity(withCity, cityId), "{region.name} = {?City}");
        var scalarDoc = ReportDocument.Open(savedScalar);
        var scalarGrid = Grid(scalarDoc);
        var cityInvoices = SampleInvoices().Select(row => new Dictionary<string, object?>(row)
        {
            ["region.name"] = (string)row["region.name"]! == "East" ? "LIMA" : "PORTO"
        }).ToArray();

        foreach (string? overrideCity in new string?[] { null, "PORTO", null })
        {
            string json = Payload(cityInvoices, overrideCity == null ? null : new { City = overrideCity });
            string expectedTotal = overrideCity == "PORTO" ? "1,855.25" : "1,125.75";
            string expectedCount = overrideCity == "PORTO" ? "4" : "5";
            var preview = scalarDoc.PreviewCrossTab(scalarGrid.Id, json, null);
            Assert.Equal(expectedTotal, preview.Rows[^2][^1]);
            Assert.Equal(expectedCount, preview.Rows[^1][^1]);
            string pdfText = await RenderPageTextAsync(savedScalar, json);
            AssertStackedRowsInPdf(preview, pdfText);
        }

        // 2. Optional scalar parameter with HasValue guard (omitted, explicit null, supplied).
        byte[] withOpt = ReportDocument.Open(InvoiceAging).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = "MinId", Type = "Number", Optional = true }));
        byte[] optFiltered = WithRecordSelection(withOpt, "Not HasValue({?MinId}) Or {invoice.invoice_id} >= {?MinId}");
        var optDoc = ReportDocument.Open(optFiltered);
        var optGrid = Grid(optDoc);
        var invoices = SampleInvoices();
        foreach (var (parms, expectedTotal, expectedCount, expectNoWarnings) in new (object?, string, string, bool)[]
        {
            (null, "2,981.00", "9", false),
            (new { MinId = (int?)null }, "2,981.00", "9", false),
            (new { MinId = 107 }, "1,105.00", "3", true)
        })
        {
            string json = Payload(invoices, parms);
            var preview = optDoc.PreviewCrossTab(optGrid.Id, json, null);
            Assert.Equal(expectedTotal, preview.Rows[^2][^1]);
            Assert.Equal(expectedCount, preview.Rows[^1][^1]);
            string pdfText = await RenderPageTextAsync(optFiltered, json, expectNoWarnings);
            AssertStackedRowsInPdf(preview, pdfText);
        }

        // 3. Multi-value optional parameter: supplied, explicit null, and missing-answer error parity.
        byte[] withList = ReportDocument.Open(InvoiceAging).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = "Regions", Type = "String", AllowMultipleValues = true, Optional = true }));
        byte[] listFiltered = WithRecordSelection(withList, "Not HasValue({?Regions}) Or {region.name} In {?Regions}");
        var listDoc = ReportDocument.Open(listFiltered);
        var listGrid = Grid(listDoc);

        string missingJson = Payload(invoices);
        using var missingDoc = JsonDocument.Parse(missingJson);
        var printMissing = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(listFiltered, missingDoc.RootElement));
        var gridMissing = Assert.Throws<ArgumentException>(() => listDoc.PreviewCrossTab(listGrid.Id, missingJson, null));
        Assert.Equal(printMissing.Message, gridMissing.Message);

        string nullListJson = Payload(invoices, new { Regions = (string[]?)null });
        Assert.Equal("2,981.00", listDoc.PreviewCrossTab(listGrid.Id, nullListJson, 0).Rows[^1][^1]);
        string westOnlyJson = Payload(invoices, new { Regions = new[] { "West" } });
        var westPreview = listDoc.PreviewCrossTab(listGrid.Id, westOnlyJson, null);
        Assert.Equal("1,855.25", westPreview.Rows[^2][^1]);
        Assert.Equal("4", westPreview.Rows[^1][^1]);
        AssertStackedRowsInPdf(westPreview, await RenderPageTextAsync(listFiltered, westOnlyJson));

        // 4. Range parameter in Record selection.
        byte[] withRange = ReportDocument.Open(InvoiceAging).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = "IdWindow", Type = "Number", ValueKind = "Range" }));
        byte[] rangeFiltered = WithRecordSelection(withRange, "{invoice.invoice_id} In {?IdWindow}");
        var rangeDoc = ReportDocument.Open(rangeFiltered);
        var rangeGrid = Grid(rangeDoc);
        string rangeJson = Payload(invoices, new { IdWindow = new { lower = 102, upper = 104, includeLower = true, includeUpper = true } });
        var rangePreview = rangeDoc.PreviewCrossTab(rangeGrid.Id, rangeJson, null);
        Assert.Equal("450.75", rangePreview.Rows[^2][^1]);
        Assert.Equal("3", rangePreview.Rows[^1][^1]);
        AssertStackedRowsInPdf(rangePreview, await RenderPageTextAsync(rangeFiltered, rangeJson));
    }

    [Fact]
    public async Task TextRangeSelectionRequiresThePrintComparison()
    {
        var template = ReportDocument.Open(InvoiceAging).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = "Area", Type = "String", ValueKind = "Range" }));
        var report = WithRecordSelection(template, "{region.name} In {?Area}");
        var doc = ReportDocument.Open(report);
        string json = Payload([Invoice(101, "2025-11-01", "West  ", 12.25m, 0m)],
            new { Area = new { lower = "West", upper = "West" } });
        // Print ignores trailing spaces, whereas the grid interpreter compares ordinal strings.
        Assert.Contains("12.25", await RenderPageTextAsync(report, json));
        var error = Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(Grid(doc).Id, json));
        Assert.Contains("Area", error.Message);
        Assert.Contains("print preview", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Number", "invoice.invoice_id", "null")]
    [InlineData("Number", "invoice.invoice_id", """[{"lower":102},{"lower":104,"upper":102}]""")]
    [InlineData("Currency", "invoice.amount_gross", """[{"lower":12.25,"upper":-2.75}]""")]
    [InlineData("Date", "invoice.due_date", """[{"lower":"2025-11-01","upper":"2025-10-31"}]""")]
    public async Task InvalidRangeSelectionsReportTheSameErrorAsPrint(string type, string field, string ranges)
    {
        var template = ReportDocument.Open(InvoiceAging).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = "Window", Type = type, ValueKind = "Range", AllowMultipleValues = true }));
        var report = WithRecordSelection(template, $"Not HasValue({{?Window}}) Or {{{field}}} In {{?Window}}");
        var doc = ReportDocument.Open(report);
        string json = Payload(SampleInvoices(), new { Window = JsonSerializer.Deserialize<JsonElement>(ranges) });
        using var data = JsonDocument.Parse(json);
        var print = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(report, data.RootElement));
        var grid = Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(Grid(doc).Id, json));
        Assert.Equal(print.Message, grid.Message);
    }

    // A row can answer a parameter for itself. A list entry without a bound would hold every value.
    [Theory]
    [InlineData("?Ids", """[{"lower":null,"upper":null}]""", "A range for 'Ids' needs a lower or upper bound.")]
    [InlineData("?ids", """{"lower":null,"upper":null}""", "A range for 'Ids' needs a lower or upper bound.")]
    [InlineData("?Ids", """[102,{"lower":null}]""", "A range for 'Ids' needs a lower or upper bound.")]
    [InlineData("?Ids", "[102,null]", "'Ids' cannot take null as an entry in its list.")]
    public void ARowCannotAnswerAListWithAnEntryThatHasNoBound(string name, string answer, string message)
    {
        var template = ReportDocument.Open(InvoiceAging).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = "Ids", Type = "Number", AllowMultipleValues = true, ValueKind = "DiscreteAndRange" }));
        var doc = ReportDocument.Open(WithRecordSelection(template, "{invoice.invoice_id} In {?Ids}"));
        var rows = SampleInvoices();
        rows[4][name] = JsonSerializer.Deserialize<JsonElement>(answer);
        var error = Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(Grid(doc).Id, Payload(rows, new { Ids = new[] { 102 } }), null));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CommentsAloneDoNotFilterTheGrid()
    {
        var doc = ReportDocument.Open(InvoiceAging);
        var grid = Grid(doc).CrossTab!;
        var layout = doc.Layout with { Selections = new("// disabled filter\r\n // {invoice.invoice_id} > 999", "") };
        var preview = CrossTabPreview.Build(grid, Payload(SampleInvoices()), 0, layout);
        Assert.Equal("2,981.00", preview.Rows[^1][^1]);
    }

    [Fact]
    public void RequiredSelectionUsesZeroAndRowAnswersButRejectsAMissingOverride()
    {
        var template = ReportDocument.Open(InvoiceAging).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = "Threshold", Type = "Number" }));
        var doc = ReportDocument.Open(WithRecordSelection(template, "{invoice.amount_gross} >= {?Threshold}"));
        var rows = SampleInvoices()[..2];
        string id = Grid(doc).Id;
        Assert.Contains("Threshold", Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(id, Payload(rows))).Message);
        Assert.Equal("120.00", doc.PreviewCrossTab(id, Payload(rows, new { Threshold = 0 })).Rows[^1][^1]);
        rows[0]["?threshold"] = -20;
        rows[1]["?Threshold"] = 200;
        Assert.Equal("-15.50", doc.PreviewCrossTab(id, Payload(rows)).Rows[^1][^1]);
        rows[0]["?threshold"] = null;
        Assert.Contains("Threshold", Assert.Throws<ArgumentException>(() =>
            doc.PreviewCrossTab(id, Payload(rows, new { Threshold = 0 }))).Message);
    }

    [Fact]
    public void OptionalRowRangeOverridesAndUnrelatedTextRangesKeepTheSelectedInvoices()
    {
        var template = ReportDocument.Open(InvoiceAging).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = "Area", Type = "String", ValueKind = "Range" }));
        template = ReportDocument.Open(template).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = "Ids", Type = "Number", ValueKind = "Range", AllowMultipleValues = true, Optional = true }));
        var doc = ReportDocument.Open(WithRecordSelection(template, "Not HasValue({?Ids}) Or {invoice.invoice_id} In {?Ids}"));
        var rows = SampleInvoices();
        var answers = new { Ids = new[] { new { lower = 103, upper = 104, includeUpper = false } }, Area = new { upper = "West" } };
        rows[0]["?Ids"] = null;
        rows[1]["?ids"] = new { lower = 102 };
        var preview = doc.PreviewCrossTab(Grid(doc).Id, Payload(rows, answers), null);
        Assert.Equal(new[] { "Total", SumLabel, "104.50", "250.25", "354.75" }, preview.Rows[^2]);
        Assert.Equal(new[] { "Total", CountLabel, "2", "1", "3" }, preview.Rows[^1]);
        rows[1]["?ids"] = new { lower = 105, upper = 104 };
        Assert.Contains("lower bound", Assert.Throws<ArgumentException>(() => doc.PreviewCrossTab(Grid(doc).Id, Payload(rows, answers))).Message);
    }

    [Fact]
    public async Task ConditionalFormatBoundaryRowUsesSurvivingRecordsAfterSelection()
    {
        // On InvoiceAging (Report Header), the boundary row for cell format evaluation is the first surviving row.
        byte[] formatted = ReportDocument.Open(InvoiceAging).SetObjectFormat(
            new(new("", 10) { FormatDialog = true }, [new("DecimalPlaces", Formula: "If {invoice.amount_net} = 222 Then 3 Else 1")]));
        byte[] filtered = WithRecordSelection(formatted, "{invoice.invoice_id} <> 101");
        var reopened = ReportDocument.Open(filtered);
        var grid = Grid(reopened);

        // Row 101 (amount_net=111) is first in input but excluded; row 102 (amount_net=222) becomes first surviving -> 3 decimals.
        string json = Payload(SampleInvoices());
        var preview = reopened.PreviewCrossTab(grid.Id, json, 0);
        Assert.Equal("600.000", preview.Rows.Single(r => r[0] == "90+")[^1]);

        string pdfText = await RenderPageTextAsync(filtered, json);
        Assert.Contains("600.000", pdfText);
    }

    [Theory]
    [InlineData("RecordNumber > 1")]
    [InlineData("PageNumber = 1")]
    [InlineData("Previous({invoice.invoice_id}) <> 101")]
    [InlineData("Sum({invoice.amount_gross}) > 0")]
    [InlineData("Global NumberVar seen := 1; seen = 1")]
    [InlineData("WhilePrintingRecords; True")]
    [InlineData("GroupNumber = 1")]
    [InlineData("{invoice.amount_gross}")]
    [InlineData("{invoice.invoice_id} <>")]
    public void UnsupportedOrInvalidRecordSelectionFiltersAreRefused(string formula)
    {
        var layout = ReportDocument.Open(InvoiceAging).Layout with { Selections = new(formula, "") };
        var grid = Assert.Single(layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null).CrossTab!;
        string json = Payload(SampleInvoices().Take(2));
        Assert.Throws<ArgumentException>(() => CrossTabPreview.Build(grid, json, 0, layout));
    }

    [Fact]
    public void RuntimeErrorAndTransitiveUnsupportedFormulaInRecordSelectionAreRefused()
    {
        var baseLayout = ReportDocument.Open(InvoiceAging).Layout;
        var grid = Assert.Single(baseLayout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null).CrossTab!;

        // Runtime failure on row 2 reports the row number instead of silently dropping or keeping it.
        var runtimeLayout = baseLayout with { Selections = new(""" "Token"[{invoice.invoice_id} - 102] = "T" """, "") };
        var runtimeError = Assert.Throws<ArgumentException>(() =>
            CrossTabPreview.Build(grid, Payload(SampleInvoices().Take(2)), 0, runtimeLayout));
        Assert.Contains("Record selection on row 2", runtimeError.Message);

        // Transitive unsupported @Formula referenced by Record selection is also refused.
        var formulas = new Dictionary<string, ReportFormula>(baseLayout.Formulas, StringComparer.OrdinalIgnoreCase)
        {
            ["HasPrintState"] = new("RecordNumber > 1")
        };
        var transitiveLayout = baseLayout with { Formulas = formulas, Selections = new("{@HasPrintState}", "") };
        Assert.Throws<ArgumentException>(() =>
            CrossTabPreview.Build(grid, Payload(SampleInvoices().Take(2)), 0, transitiveLayout));
    }

    [Fact]
    public void RecordSelectionPreservesInputRowLimitAndShrinksWideBatches()
    {
        byte[] filtered = WithRecordSelection(InvoiceAging, "{invoice.invoice_id} Mod 2 = 0");
        var reopened = ReportDocument.Open(filtered);
        var grid = Grid(reopened);

        // Input limit (> 5,000 rows) is still enforced before filtering.
        var overLimit = Enumerable.Range(1, 5001).Select(i => new { invoice_id = i, due_date = "2025-11-01", name = "East", amount_gross = 1 });
        Assert.Contains("5,000", Assert.Throws<ArgumentException>(() =>
            reopened.PreviewCrossTab(grid.Id, JsonSerializer.Serialize(overLimit), 0)).Message);

        // Wide rows exceeding 4 MiB across a 64-row batch shrink the evaluation window and still filter accurately.
        string pad = new('x', 80_000);
        var wide = Enumerable.Range(1, 70).Select(i => new Dictionary<string, object?>
        {
            ["invoice.invoice_id"] = i,
            ["invoice.due_date"] = "2025-11-01",
            ["region.name"] = "East",
            ["invoice.amount_gross"] = 1m,
            ["pad"] = pad
        });
        var preview = reopened.PreviewCrossTab(grid.Id, Payload(wide), null);
        Assert.Equal("35.00", preview.Rows[^2][^1]);
        Assert.Equal("35", preview.Rows[^1][^1]);
    }
}
