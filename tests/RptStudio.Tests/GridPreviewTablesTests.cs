using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.EditorHost;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class GridPreviewTablesTests
{
    private static readonly byte[] InvoiceAging = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
    private static readonly string FlatAgingInvoices = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AgingInvoices.json"));

    private const string SparseSixTableInvoices = """
        {"reportDate":"2025-10-31","tables":{
          "invoice":[{"invoice_id":1,"customer_id":1,"due_date":"2025-11-01T00:00:00","amount_gross":-2.25},
                     {"invoice_id":2,"customer_id":2,"due_date":"2025-09-16","amount_gross":1234.50}],
          "customer":[{"customer_id":1,"city_id":10},{"customer_id":2,"city_id":20}],
          "city":[{"city_id":20,"province_id":200},{"city_id":10,"province_id":100}],
          "province":[{"province_id":100,"country_id":11},{"province_id":200,"country_id":12}],
          "country":[{"country_id":12,"region_id":22},{"country_id":11,"region_id":21}],
          "region":[{"region_id":22,"name":"West"},{"region_id":21,"name":"East"}]}}
        """;

    private static string GridId(byte[] template, string scope = "")
    {
        var doc = ReportDocument.Open(template);
        var layout = scope.Length == 0 ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout;
        return layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null).Id;
    }

    private static async Task<(int Exit, byte[] Output, string Error)> RunWorker(byte[] report, string json, params string[] args)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, payload.Length);
        byte[] framed = [.. prefix, .. payload, .. report];
        using var input = new MemoryStream(framed);
        using var output = new MemoryStream();
        using var error = new StringWriter();
        int exit = await EditorWorker.Run(args, input, output, error);
        return (exit, output.ToArray(), error.ToString().TrimEnd());
    }

    private static async Task<(int Exit, CrossTabPreview? Preview, string Error)> RunPreviewGrid(
        byte[] report, string id, string data, int? measure = 0, bool web = false, int? formatIndex = null)
    {
        var options = web ? JsonSerializerOptions.Web : JsonSerializerOptions.Default;
        string request = JsonSerializer.Serialize(new GridRequest(id, data, measure, formatIndex), options);
        string[] args = web ? ["preview-grid", "--web"] : ["preview-grid"];
        var (exit, output, error) = await RunWorker(report, request, args);
        if (exit != 0) return (exit, null, error);
        var preview = JsonSerializer.Deserialize<CrossTabPreview>(output, options);
        return (exit, preview, error);
    }

    private static string NormalizePdf(byte[] pdf) =>
        Regex.Replace(PrintedReport.ReadPage(pdf, 1).Text, @"\s+", " ");

    private static string BuildFullSixTablesJson(string? reportDate, bool includeCollidingNames = true)
    {
        // Fictional invoices covering all 5 aging buckets (Current, 1-30, 31-60, 61-90, 90+),
        // credit memo, empty region intersections, and colliding 'name' columns on 5 of the 6 tables.
        object[] invoices =
        [
            new { invoice_id = 101, customer_id = 1, due_date = "2025-11-01", amount_gross = -2.25m, currency_code = "USD" },   // -1d -> Current, East
            new { invoice_id = 102, customer_id = 2, due_date = "2025-10-31", amount_gross = 10.00m, currency_code = "USD" },   //  0d -> Current, West
            new { invoice_id = 103, customer_id = 1, due_date = "2025-10-30", amount_gross = 25.50m, currency_code = "USD" },   //  1d -> 1-30, East
            new { invoice_id = 104, customer_id = 3, due_date = "2025-10-01", amount_gross = 74.50m, currency_code = "USD" },   // 30d -> 1-30, North
            new { invoice_id = 105, customer_id = 2, due_date = "2025-09-30", amount_gross = 300.00m, currency_code = "USD" },  // 31d -> 31-60, West
            new { invoice_id = 106, customer_id = 2, due_date = "2025-09-01", amount_gross = 934.50m, currency_code = "USD" },  // 60d -> 31-60, West
            new { invoice_id = 107, customer_id = 3, due_date = "2025-08-31", amount_gross = 50.00m, currency_code = "USD" },   // 61d -> 61-90, North
            new { invoice_id = 108, customer_id = 1, due_date = "2025-08-01", amount_gross = 400.00m, currency_code = "USD" }   // 91d -> 90+, East
        ];
        object[] customers = includeCollidingNames
            ? [new { customer_id = 1, city_id = 10, name = "Alpha Co" }, new { customer_id = 2, city_id = 20, name = "Beta Co" }, new { customer_id = 3, city_id = 30, name = "Gamma Co" }]
            : [new { customer_id = 1, city_id = 10 }, new { customer_id = 2, city_id = 20 }, new { customer_id = 3, city_id = 30 }];
        object[] cities = includeCollidingNames
            ? [new { city_id = 10, province_id = 100, name = "Oslo" }, new { city_id = 20, province_id = 200, name = "Bergen" }, new { city_id = 30, province_id = 300, name = "Tromso" }]
            : [new { city_id = 10, province_id = 100 }, new { city_id = 20, province_id = 200 }, new { city_id = 30, province_id = 300 }];
        object[] provinces = includeCollidingNames
            ? [new { province_id = 100, country_id = 11, name = "Viken" }, new { province_id = 200, country_id = 12, name = "Vestland" }, new { province_id = 300, country_id = 13, name = "Troms" }]
            : [new { province_id = 100, country_id = 11 }, new { province_id = 200, country_id = 12 }, new { province_id = 300, country_id = 13 }];
        object[] countries = includeCollidingNames
            ? [new { country_id = 11, region_id = 21, name = "CountryA" }, new { country_id = 12, region_id = 22, name = "CountryB" }, new { country_id = 13, region_id = 23, name = "CountryC" }]
            : [new { country_id = 11, region_id = 21 }, new { country_id = 12, region_id = 22 }, new { country_id = 13, region_id = 23 }];
        object[] regions =
        [
            new { region_id = 22, name = "West" },
            new { region_id = 21, name = "East" },
            new { region_id = 23, name = "North" }
        ];

        var payload = new Dictionary<string, object>
        {
            ["tables"] = new Dictionary<string, object>
            {
                ["invoice"] = invoices,
                ["customer"] = customers,
                ["city"] = cities,
                ["province"] = provinces,
                ["country"] = countries,
                ["region"] = regions
            }
        };
        if (reportDate != null) payload["reportDate"] = reportDate;
        return JsonSerializer.Serialize(payload);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SixLinkedTablesMatchFlatPreviewAndRenderedPdfAcrossAllBucketsAndMeasures(bool web)
    {
        string six = BuildFullSixTablesJson("2025-10-31", includeCollidingNames: true);
        string id = GridId(InvoiceAging);

        // Render actual PDF from the exact same six-table JSON.
        using var jsonDoc = JsonDocument.Parse(six);
        var printed = await PrintedReport.RenderAsync(InvoiceAging, jsonDoc.RootElement);
        Assert.Empty(printed.Warnings);
        string pdfText = NormalizePdf(printed.Pdf);

        // preview-grid on the exact same six-table JSON (all measures).
        var (exit, preview, error) = await RunPreviewGrid(InvoiceAging, id, six, measure: null, web: web);
        Assert.True(exit == 0, $"preview-grid failed: {error}");
        Assert.NotNull(preview);
        Assert.Equal(["@AgingBucket", "Summary", "East", "North", "West", "Total"], preview!.Headers);

        // Verify exact row membership and arithmetic against independent calculation and PDF text:
        // East:  Current=-2.25(1), 1-30=25.50(1), 90+=400.00(1)  -> Total 423.25 (3)
        // North: 1-30=74.50(1), 61-90=50.00(1)                   -> Total 124.50 (2)
        // West:  Current=10.00(1), 31-60=1,234.50(2)             -> Total 1,244.50 (3)
        // Grand: 423.25 + 124.50 + 1,244.50 = 1,792.25 (8)
        string[][] expectedRows =
        [
            ["1-30", "Sum of invoice.amount_gross", "25.50", "74.50", "0.00", "100.00"],
            ["1-30", "Distinct count of invoice.invoice_id", "1", "1", "0", "2"],
            ["31-60", "Sum of invoice.amount_gross", "0.00", "0.00", "1,234.50", "1,234.50"],
            ["31-60", "Distinct count of invoice.invoice_id", "0", "0", "2", "2"],
            ["61-90", "Sum of invoice.amount_gross", "0.00", "50.00", "0.00", "50.00"],
            ["61-90", "Distinct count of invoice.invoice_id", "0", "1", "0", "1"],
            ["90+", "Sum of invoice.amount_gross", "400.00", "0.00", "0.00", "400.00"],
            ["90+", "Distinct count of invoice.invoice_id", "1", "0", "0", "1"],
            ["Current", "Sum of invoice.amount_gross", "-2.25", "0.00", "10.00", "7.75"],
            ["Current", "Distinct count of invoice.invoice_id", "1", "0", "1", "2"],
            ["Total", "Sum of invoice.amount_gross", "423.25", "124.50", "1,244.50", "1,792.25"],
            ["Total", "Distinct count of invoice.invoice_id", "3", "2", "3", "8"]
        ];
        Assert.Equal(expectedRows, preview.Rows);

        // Verify PDF contains the exact same bucket rows and grand totals.
        Assert.Contains("East North West Total", pdfText);
        Assert.Contains("1-30 25.50 74.50 0.00 100.00 1 1 0 2", pdfText);
        Assert.Contains("31-60 0.00 0.00 1,234.50 1,234.50 0 0 2 2", pdfText);
        Assert.Contains("61-90 0.00 50.00 0.00 50.00 0 1 0 1", pdfText);
        Assert.Contains("90+ 400.00 0.00 0.00 400.00 1 0 0 1", pdfText);
        Assert.Contains("Current -2.25 0.00 10.00 7.75 1 0 1 2", pdfText);
        Assert.Contains("Total 423.25 124.50 1,244.50 1,792.25 3 2 3 8", pdfText);

        // Single-measure previews (measure 0 = Sum, measure 1 = Distinct count) also match.
        var (exit0, sumOnly, err0) = await RunPreviewGrid(InvoiceAging, id, six, measure: 0, web: web);
        Assert.True(exit0 == 0, err0);
        Assert.Equal(["Total", "423.25", "124.50", "1,244.50", "1,792.25"], sumOnly!.Rows[^1]);

        var (exit1, countOnly, err1) = await RunPreviewGrid(InvoiceAging, id, six, measure: 1, web: web);
        Assert.True(exit1 == 0, err1);
        Assert.Equal(["Total", "3", "2", "3", "8"], countOnly!.Rows[^1]);
    }

    [Fact]
    public async Task SparseSixTableInvoicesMatchFlatAgingInvoicesIdentically()
    {
        string id = GridId(InvoiceAging);
        var (flatExit, flat, flatErr) = await RunPreviewGrid(InvoiceAging, id, FlatAgingInvoices, measure: null);
        Assert.True(flatExit == 0, flatErr);

        var (tableExit, tables, tableErr) = await RunPreviewGrid(InvoiceAging, id, SparseSixTableInvoices, measure: null);
        Assert.True(tableExit == 0, tableErr);

        Assert.Equal(flat!.Headers, tables!.Headers);
        Assert.Equal(flat.Rows, tables.Rows);

        using var parsed = JsonDocument.Parse(SparseSixTableInvoices);
        var printed = await PrintedReport.RenderAsync(InvoiceAging, parsed.RootElement);
        string pdfText = NormalizePdf(printed.Pdf);
        Assert.Contains("31-60 0.00 1,234.50 1,234.50 0 1 1", pdfText);
        Assert.Contains("Current -2.25 0.00 -2.25 1 0 1", pdfText);
        Assert.Contains("Total -2.25 1,234.50 1,232.25 1 1 2", pdfText);
    }

    [Fact]
    public async Task SixTablesRespectSavedPrintClockAndExplicitReportDateOverride()
    {
        var doc = ReportDocument.Open(InvoiceAging);
        byte[] withFixedClock = doc.SetPrintDateAndTime(new PrintDateAndTime(false, "2025-10-31", "09:30:00"));
        string id = GridId(withFixedClock);

        // No reportDate in JSON -> uses saved fixed clock (2025-10-31).
        string noDate = BuildFullSixTablesJson(reportDate: null);
        var (exitSaved, savedPreview, errSaved) = await RunPreviewGrid(withFixedClock, id, noDate, measure: 0);
        Assert.True(exitSaved == 0, errSaved);
        Assert.Equal(["1-30", "31-60", "61-90", "90+", "Current", "Total"], savedPreview!.Rows.Select(r => r[0]));

        // Explicit reportDate in JSON -> overrides saved clock (2025-12-31 pushes every invoice older).
        string overrideDate = BuildFullSixTablesJson(reportDate: "2025-12-31");
        var (exitOverride, overridePreview, errOverride) = await RunPreviewGrid(withFixedClock, id, overrideDate, measure: 0);
        Assert.True(exitOverride == 0, errOverride);
        Assert.Equal(["31-60", "61-90", "90+", "Total"], overridePreview!.Rows.Select(r => r[0]));
        Assert.Equal("1,792.25", overridePreview.Rows[^1][^1]);
    }

    [Fact]
    public async Task SixTablesPreserveParametersAndMatchPrintedPdf()
    {
        var doc = ReportDocument.Open(InvoiceAging);
        byte[] withParam = doc.SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "FocusRegion", Type = "String" }));
        doc = ReportDocument.Open(withParam);
        var bucket = doc.Layout.Scripts.Single(s => s.Name == "AgingBucket");
        byte[] edited = doc.SetScript(new("", bucket.Name, "Crystal", "String",
            """If {region.name} = {?FocusRegion} Then "Focus" Else "Other" """) { Ordinal = bucket.Ordinal });

        string payload = SparseSixTableInvoices.Replace("\"reportDate\":\"2025-10-31\",", "\"reportDate\":\"2025-10-31\",\"parameters\":{\"FocusRegion\":\"West\"},");
        using var jsonDoc = JsonDocument.Parse(payload);
        var printed = await PrintedReport.RenderAsync(edited, jsonDoc.RootElement);
        Assert.Empty(printed.Warnings);
        string pdfText = NormalizePdf(printed.Pdf);
        Assert.Contains("Focus 0.00 1,234.50 1,234.50", pdfText);
        Assert.Contains("Other -2.25 0.00 -2.25", pdfText);

        var (exit, preview, err) = await RunPreviewGrid(edited, GridId(edited), payload, measure: 0);
        Assert.True(exit == 0, err);
        Assert.Equal(["Focus", "0.00", "1,234.50", "1,234.50"], preview!.Rows[0]);
        Assert.Equal(["Other", "-2.25", "0.00", "-2.25"], preview.Rows[1]);
        Assert.Equal(["Total", "-2.25", "1,234.50", "1,232.25"], preview.Rows[2]);
    }

    [Fact]
    public async Task SubreportCrossTabUsesItsOwnScopeTables()
    {
        byte[] parentWithChild = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "AgingChild", new(0, 0, 9000, 1500)) { ReportName = "AgingChild", Report = InvoiceAging });
        var childScope = Assert.Single(ReportDocument.Open(parentWithChild).Layout.Subreports).Id;
        string childGridId = GridId(parentWithChild, childScope);

        var (exit, preview, err) = await RunPreviewGrid(parentWithChild, childGridId, SparseSixTableInvoices, measure: 0);
        Assert.True(exit == 0, err);
        Assert.Equal(["@AgingBucket", "East", "West", "Total"], preview!.Headers);
        Assert.Equal(["Total", "-2.25", "1,234.50", "1,232.25"], preview.Rows[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChildGridRequiresParentSelectionValueBeforeComputingTotals(bool guarded)
    {
        const string key = "Pm-customer.customer_id";
        var child = ReportDocument.Open(ReportDocument.Open(InvoiceAging).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = key, Type = "Number", Optional = guarded })));
        var selection = child.Layout.Scripts.Single(s => s.Kind == "Record selection");
        string comparison = "{invoice.customer_id} = {?" + key + "}";
        var filtered = child.SetScript(new("", selection.Name, "Crystal", "Boolean", guarded ? "Not HasValue({?" + key + "}) Or " + comparison : comparison)
            { Kind = selection.Kind, Ordinal = selection.Ordinal });
        if (guarded)
        {
            // The same optional name at the top level does not imply a parent link.
            var (root, all, message) = await RunPreviewGrid(filtered, GridId(filtered), SparseSixTableInvoices);
            Assert.True(root == 0, message);
            Assert.Equal("1,232.25", all!.Rows[^1][^1]);
        }
        byte[] report = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "AgingChild", new(0, 0, 9000, 1500)) { ReportName = "AgingChild", Report = filtered });
        string id = GridId(report, Assert.Single(ReportDocument.Open(report).Layout.Subreports).Id);

        string WithAnswer(string answer) => SparseSixTableInvoices.Insert(1, "\"parameters\":{\"" + key + "\":" + answer + "},");
        foreach (string input in new[] { SparseSixTableInvoices, WithAnswer("null") })
        {
            var (exit, preview, error) = await RunPreviewGrid(report, id, input);
            Assert.NotEqual(0, exit);
            Assert.Null(preview);
            Assert.Contains(key, error);
        }

        var (ok, grid, detail) = await RunPreviewGrid(report, id, WithAnswer("2"));
        Assert.True(ok == 0, detail);
        Assert.Equal(["Total", "1,234.50", "1,234.50"], grid!.Rows[^1]);
    }

    [Fact]
    public async Task StoredAnswerCannotStandInForTheCurrentParentKey()
    {
        const string name = "Pm-region.name";
        var child = ReportDocument.Open(ReportDocument.Open(InvoiceAging).SetParameter(new("", "Create",
            Definition: new ParameterDefinition { Name = name, Type = "String" })));
        var selection = child.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var filtered = child.SetScript(new("", selection.Name, "Crystal", "Boolean", "{region.name} = {?Pm-region.name}")
            { Kind = selection.Kind, Ordinal = selection.Ordinal });
        byte[] file = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Subreport", "Aging", new(0, 0, 9000, 1500)) { ReportName = "Aging", Report = filtered });
        var embedded = Assert.Single(ReportDocument.Open(file).Layout.Subreports);
        var report = SubreportImportTests.WithSavedCity(file, embedded.Layout.Inputs!.Prompts[name].Id);
        string id = GridId(report, embedded.Id);
        string payload = SparseSixTableInvoices.Replace("East", "LIMA");
        var (exit, preview, error) = await RunPreviewGrid(report, id, payload);
        Assert.True(exit != 0, JsonSerializer.Serialize(preview?.Rows));
        Assert.Contains(name, error);
        string supplied = payload.Insert(1, "\"parameters\":{\"Pm-region.name\":\"West\"},");
        var (ok, grid, detail) = await RunPreviewGrid(report, id, supplied);
        Assert.True(ok == 0, detail);
        Assert.Equal(["Total", "1,234.50", "1,234.50"], grid!.Rows[^1]);
    }

    [Fact]
    public async Task EmptyJoinResultProducesEmptyGridCleanly()
    {
        const string noMatches = """
            {"reportDate":"2025-10-31","tables":{
              "invoice":[{"invoice_id":1,"customer_id":1,"due_date":"2025-11-01","amount_gross":10.00}],
              "customer":[{"customer_id":999,"city_id":10}],
              "city":[{"city_id":10,"province_id":100}],
              "province":[{"province_id":100,"country_id":11}],
              "country":[{"country_id":11,"region_id":21}],
              "region":[{"region_id":21,"name":"East"}]}}
            """;
        var (exit, preview, err) = await RunPreviewGrid(InvoiceAging, GridId(InvoiceAging), noMatches, measure: 0);
        Assert.True(exit == 0, err);
        Assert.Equal(["@AgingBucket", "Total"], preview!.Headers);
        Assert.Single(preview.Rows);
        Assert.Equal("Total", preview.Rows[0][0]);
    }

    [Fact]
    public async Task NormalArrayAndRowsPayloadsKeepExactExistingBehavior()
    {
        string id = GridId(InvoiceAging);
        const string bareArray = """[{"@AgingBucket":"Current","region.name":"East","invoice.amount_gross":12.5,"invoice.invoice_id":1}]""";
        var (arrExit, arrPreview, arrErr) = await RunPreviewGrid(InvoiceAging, id, bareArray, measure: 0);
        Assert.True(arrExit == 0, arrErr);
        Assert.Equal(["Current", "12.50", "12.50"], arrPreview!.Rows[0]);

        var (rowsExit, rowsPreview, rowsErr) = await RunPreviewGrid(InvoiceAging, id, FlatAgingInvoices, measure: 0);
        Assert.True(rowsExit == 0, rowsErr);
        Assert.Equal(["Total", "-2.25", "1,234.50", "1,232.25"], rowsPreview!.Rows[^1]);

        var (wrappedExit, wrapped, wrappedErr) = await RunPreviewGrid(InvoiceAging, id, $$"""{"input":{{FlatAgingInvoices}}}""");
        Assert.True(wrappedExit == 0, wrappedErr);
        Assert.Equal(rowsPreview.Rows, wrapped!.Rows);
    }

    [Theory]
    [InlineData("""{"rows":[],"tables":{}}""", "either rows or tables")]
    [InlineData("""{"input":{"tables":{}}}""", "top level")]
    [InlineData("""{"input":[],"tables":{}}""", "input")]
    [InlineData("""{"tables":{},"subreports":{}}""", "subreports")]
    [InlineData("""{"tables":{},"subreportParameters":{}}""", "subreportParameters")]
    [InlineData("""{"tables":{},"extra":1}""", "extra")]
    [InlineData("""{"tables":{},"tables":{}}""", "Duplicate preview property")]
    [InlineData("""{"tables":[]}""", "object keyed by saved table alias")]
    [InlineData("""{"tables":{"unknown":[]}}""", "No saved table has the alias")]
    [InlineData("""{"tables":{"invoice":[],"Invoice":[]}}""", "Duplicate data for table")]
    [InlineData("""{"tables":{"invoice":[]}}""", "Supply rows for table")]
    [InlineData("""{"reportDate":"2025-02-29","tables":{}}""", "reportDate")]
    [InlineData("""{"parameters":[],"tables":{}}""", "JSON object")]
    public async Task AmbiguousOrUnsupportedTableCombinationsAreExplicitlyRejected(string data, string expectedError)
    {
        var (exit, preview, error) = await RunPreviewGrid(InvoiceAging, GridId(InvoiceAging), data, measure: 0);
        Assert.Equal(1, exit);
        Assert.Null(preview);
        Assert.Contains(expectedError, error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PreJoinOneMiBJsonLimitIsEnforcedBeforeParsing()
    {
        string padding = new(' ', 1024 * 1024);
        string oversized = """{"reportDate":"2025-10-31","tables":{}}""" + padding;
        var (exit, preview, error) = await RunPreviewGrid(InvoiceAging, GridId(InvoiceAging), oversized, measure: 0);
        Assert.Equal(1, exit);
        Assert.Null(preview);
        Assert.Contains("1 MiB", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PreJoinFiveThousandRowLimitPerTableIsEnforced()
    {
        var sb = new StringBuilder();
        sb.Append("""{"reportDate":"2025-10-31","tables":{"invoice":[""");
        for (int i = 0; i < 5001; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{}");
        }
        sb.Append("""],"customer":[],"city":[],"province":[],"country":[],"region":[]}}""");
        Assert.True(Encoding.UTF8.GetByteCount(sb.ToString()) < 1024 * 1024);

        var (exit, preview, error) = await RunPreviewGrid(InvoiceAging, GridId(InvoiceAging), sb.ToString(), measure: 0);
        Assert.Equal(1, exit);
        Assert.Null(preview);
        Assert.Contains("5,000", error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JoinRowLimitAppliesEvenWhenTheNextLinkFiltersMostMatches(bool filterByCity)
    {
        // 100 invoices × 100 customers must stop at the first join even when only
        // one customer matches the city, which would leave 100 final rows.
        var invoices = Enumerable.Range(1, 100).Select(i => new { invoice_id = i, customer_id = 1, due_date = "2025-11-01", amount_gross = 1m });
        var customers = Enumerable.Range(0, 100).Select(i => new { customer_id = 1, city_id = filterByCity ? 10 + i : 10 });
        string exploding = JsonSerializer.Serialize(new
        {
            reportDate = "2025-10-31",
            tables = new
            {
                invoice = invoices,
                customer = customers,
                city = new[] { new { city_id = 10, province_id = 100 } },
                province = new[] { new { province_id = 100, country_id = 11 } },
                country = new[] { new { country_id = 11, region_id = 21 } },
                region = new[] { new { region_id = 21, name = "East" } }
            }
        });
        Assert.True(Encoding.UTF8.GetByteCount(exploding) < 16 * 1024);

        // Printing shares the cell budget, but has no grid row limit.
        using var data = JsonDocument.Parse(exploding);
        using var template = new MemoryStream(InvoiceAging, writable: false);
        var report = RptParser.Parse(template).Report!;
        Assert.Equal(filterByCity ? 100 : 10_000, PrintData.Read(data.RootElement, report).Data!.Rows.Count);

        var (exit, preview, error) = await RunPreviewGrid(InvoiceAging, GridId(InvoiceAging), exploding, measure: 0);
        Assert.Equal(1, exit);
        Assert.Null(preview);
        Assert.Contains("5,000", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PostJoinJsonExpansionExceedingOneMiBIsRejectedBoundedly()
    {
        // 150 copies of the same 2 KiB string exceed 1 MiB once JSON escapes the plus signs.
        string wideText = new('+', 2 * 1024);
        var invoices = Enumerable.Range(1, 150).Select(i => new { invoice_id = i, customer_id = 1, due_date = "2025-11-01", amount_gross = 1m });
        string expanding = JsonSerializer.Serialize(new
        {
            reportDate = "2025-10-31",
            tables = new
            {
                invoice = invoices,
                customer = new[] { new { customer_id = 1, city_id = 10, name = wideText } },
                city = new[] { new { city_id = 10, province_id = 100 } },
                province = new[] { new { province_id = 100, country_id = 11 } },
                country = new[] { new { country_id = 11, region_id = 21 } },
                region = new[] { new { region_id = 21, name = "East" } }
            }
        });
        Assert.True(Encoding.UTF8.GetByteCount(expanding) < 64 * 1024);

        var (exit, preview, error) = await RunPreviewGrid(InvoiceAging, GridId(InvoiceAging), expanding, measure: 0);
        Assert.Equal(1, exit);
        Assert.Null(preview);
        Assert.Contains("1 MiB", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MeasureCellLimitOf4096IsPreservedForJoinedTables()
    {
        // 5 aging buckets x 410 distinct regions x 2 measures = 4,100 cells (> 4,096).
        // Keep payload well under 1 MiB and 5,000 rows: 410 regions, 5 buckets -> 2,050 invoices.
        string[] dueDates = ["2025-11-01", "2025-10-15", "2025-09-15", "2025-08-15", "2025-07-01"];
        var invoices = new List<object>(2050);
        var customers = new List<object>(410);
        var cities = new List<object>(410);
        var provinces = new List<object>(410);
        var countries = new List<object>(410);
        var regions = new List<object>(410);
        int inv = 1;
        for (int r = 1; r <= 410; r++)
        {
            customers.Add(new { customer_id = r, city_id = r });
            cities.Add(new { city_id = r, province_id = r });
            provinces.Add(new { province_id = r, country_id = r });
            countries.Add(new { country_id = r, region_id = r });
            regions.Add(new { region_id = r, name = "R" + r.ToString(CultureInfo.InvariantCulture) });
            foreach (string due in dueDates)
                invoices.Add(new { invoice_id = inv++, customer_id = r, due_date = due, amount_gross = 1m });
        }
        string payload = JsonSerializer.Serialize(new
        {
            reportDate = "2025-10-31",
            tables = new { invoice = invoices, customer = customers, city = cities, province = provinces, country = countries, region = regions }
        });
        Assert.True(Encoding.UTF8.GetByteCount(payload) < 1024 * 1024);

        var (exit, preview, error) = await RunPreviewGrid(InvoiceAging, GridId(InvoiceAging), payload, measure: null);
        Assert.Equal(1, exit);
        Assert.Null(preview);
        Assert.Contains("4,096", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InvalidCrossTabIdIsRejectedBeforeJoiningTables()
    {
        var (exit, preview, error) = await RunPreviewGrid(InvoiceAging, ":9999", SparseSixTableInvoices, measure: 0);
        Assert.Equal(1, exit);
        Assert.Null(preview);
        Assert.Contains("cross-tab", error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("InvoiceAging.rpt")]
    [InlineData("InvoiceAgingGroupFooter.rpt")]
    [InlineData("InvoiceAgingReportFooter.rpt")]
    [InlineData("InvoiceAgingRecordSort.rpt")]
    public async Task AllInvoiceAgingVariantsAcceptSixLinkedTablesAndMatchRenderedPdf(string fixture)
    {
        byte[] report = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, fixture));
        string six = BuildFullSixTablesJson("2025-10-31", includeCollidingNames: true);
        using var jsonDoc = JsonDocument.Parse(six);
        var printed = await PrintedReport.RenderAsync(report, jsonDoc.RootElement);
        Assert.Empty(printed.Warnings);
        string pdfText = NormalizePdf(printed.Pdf);

        var (exit, preview, err) = await RunPreviewGrid(report, GridId(report), six, measure: 0);
        Assert.True(exit == 0, err);
        Assert.Equal(["Total", "423.25", "124.50", "1,244.50", "1,792.25"], preview!.Rows[^1]);
        Assert.Contains("1,792.25", pdfText);
    }

    [Fact]
    public async Task MissingLinkColumnAndMixedColumnTypesInTablesAreRejected()
    {
        const string missingLink = """
            {"reportDate":"2025-10-31","tables":{
              "invoice":[{"invoice_id":1,"due_date":"2025-11-01","amount_gross":10}],
              "customer":[{"customer_id":1,"city_id":10}],
              "city":[{"city_id":10,"province_id":100}],
              "province":[{"province_id":100,"country_id":11}],
              "country":[{"country_id":11,"region_id":21}],
              "region":[{"region_id":21,"name":"East"}]}}
            """;
        var (exit1, preview1, err1) = await RunPreviewGrid(InvoiceAging, GridId(InvoiceAging), missingLink, measure: 0);
        Assert.Equal(1, exit1);
        Assert.Null(preview1);
        Assert.Contains("customer_id", err1, StringComparison.OrdinalIgnoreCase);

        const string mixedType = """
            {"reportDate":"2025-10-31","tables":{
              "invoice":[{"invoice_id":1,"customer_id":1,"due_date":"2025-11-01","amount_gross":10},
                         {"invoice_id":2,"customer_id":1,"due_date":"2025-11-01","amount_gross":"bad"}],
              "customer":[{"customer_id":1,"city_id":10}],
              "city":[{"city_id":10,"province_id":100}],
              "province":[{"province_id":100,"country_id":11}],
              "country":[{"country_id":11,"region_id":21}],
              "region":[{"region_id":21,"name":"East"}]}}
            """;
        var (exit2, preview2, err2) = await RunPreviewGrid(InvoiceAging, GridId(InvoiceAging), mixedType, measure: 0);
        Assert.Equal(1, exit2);
        Assert.Null(preview2);
        Assert.Contains("one value type", err2, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SparseInputTableExceedingSharedTwoMillionCellBudgetIsRejectedBeforeJoin()
    {
        // 1 wide row (500 columns) + 4,999 empty rows in one table -> 2,500,000 cells (> 2,000,000) in ~22 KiB JSON.
        var wide = Enumerable.Range(0, 500).ToDictionary(i => "c" + i.ToString(CultureInfo.InvariantCulture), _ => (object)1);
        var sb = new StringBuilder();
        sb.Append("""{"reportDate":"2025-10-31","tables":{"invoice":[""");
        sb.Append(JsonSerializer.Serialize(wide));
        for (int i = 1; i < 5000; i++) sb.Append(",{}");
        sb.Append("""],"customer":[],"city":[],"province":[],"country":[],"region":[]}}""");
        Assert.True(Encoding.UTF8.GetByteCount(sb.ToString()) < 64 * 1024);

        var (exit, preview, error) = await RunPreviewGrid(InvoiceAging, GridId(InvoiceAging), sb.ToString(), measure: 0);
        Assert.Equal(1, exit);
        Assert.Null(preview);
        Assert.Contains("two million cells", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LargerSixTableDatasetWithinAllBudgetsSucceedsAndMatchesPdf()
    {
        // 400 invoices across 4 regions and 5 buckets -> well under 5,000 rows, 1 MiB JSON, and 4,096 cells.
        string[] dueDates = ["2025-11-01", "2025-10-15", "2025-09-15", "2025-08-15", "2025-07-01"];
        string[] regionNames = ["East", "North", "South", "West"];
        var invoices = Enumerable.Range(1, 400).Select(i => new
        {
            invoice_id = i,
            customer_id = ((i - 1) % 4) + 1,
            due_date = dueDates[(i - 1) % 5],
            amount_gross = 2.50m
        }).ToArray();
        var payload = JsonSerializer.Serialize(new
        {
            reportDate = "2025-10-31",
            tables = new
            {
                invoice = invoices,
                customer = Enumerable.Range(1, 4).Select(i => new { customer_id = i, city_id = i * 10, name = "Cust" + i }),
                city = Enumerable.Range(1, 4).Select(i => new { city_id = i * 10, province_id = i * 100, name = "City" + i }),
                province = Enumerable.Range(1, 4).Select(i => new { province_id = i * 100, country_id = i, name = "Prov" + i }),
                country = Enumerable.Range(1, 4).Select(i => new { country_id = i, region_id = i, name = "Ctry" + i }),
                region = Enumerable.Range(1, 4).Select(i => new { region_id = i, name = regionNames[i - 1] })
            }
        });
        Assert.True(Encoding.UTF8.GetByteCount(payload) < 64 * 1024);

        var (exit, preview, err) = await RunPreviewGrid(InvoiceAging, GridId(InvoiceAging), payload, measure: null);
        Assert.True(exit == 0, err);
        Assert.Equal(["Total", "Sum of invoice.amount_gross", "250.00", "250.00", "250.00", "250.00", "1,000.00"], preview!.Rows[^2]);
        Assert.Equal(["Total", "Distinct count of invoice.invoice_id", "100", "100", "100", "100", "400"], preview.Rows[^1]);

        using var jsonDoc = JsonDocument.Parse(payload);
        var printed = await PrintedReport.RenderAsync(InvoiceAging, jsonDoc.RootElement);
        Assert.Empty(printed.Warnings);
        string pdfText = NormalizePdf(printed.Pdf);
        Assert.Contains("Total 250.00 250.00 250.00 250.00 1,000.00 100 100 100 100 400", pdfText);
    }

    [Fact]
    public async Task TypedValuesDatesNullsAndStringKeysSurviveTableNormalization()
    {
        // Numeric-looking string region names ("2" and "10") stay strings (lexical order: "10" before "2"),
        // DateTime with time component and date-only ISO strings both group accurately,
        // exact decimals and null amounts are preserved without coercion.
        const string payload = """
            {"reportDate":"2025-10-31","tables":{
              "invoice":[
                {"invoice_id":1,"customer_id":1,"due_date":"2025-11-01T14:30:45","amount_gross":100.05},
                {"invoice_id":2,"customer_id":2,"due_date":"2025-09-16","amount_gross":null},
                {"invoice_id":3,"customer_id":2,"due_date":"2025-09-16","amount_gross":-0.05}
              ],
              "customer":[{"customer_id":1,"city_id":10},{"customer_id":2,"city_id":20}],
              "city":[{"city_id":10,"province_id":100},{"city_id":20,"province_id":200}],
              "province":[{"province_id":100,"country_id":11},{"province_id":200,"country_id":12}],
              "country":[{"country_id":11,"region_id":21},{"country_id":12,"region_id":22}],
              "REGION":[{"region_id":21,"name":"2"},{"region_id":22,"name":"10"}]
            }}
            """;

        var (exit, preview, err) = await RunPreviewGrid(InvoiceAging, GridId(InvoiceAging), payload, measure: null);
        Assert.True(exit == 0, err);
        Assert.Equal(["@AgingBucket", "Summary", "10", "2", "Total"], preview!.Headers);
        Assert.Equal(["Total", "Sum of invoice.amount_gross", "-0.05", "100.05", "100.00"], preview.Rows[^2]);
        Assert.Equal(["Total", "Distinct count of invoice.invoice_id", "2", "1", "3"], preview.Rows[^1]);

        using var jsonDoc = JsonDocument.Parse(payload);
        var printed = await PrintedReport.RenderAsync(InvoiceAging, jsonDoc.RootElement);
        Assert.Empty(printed.Warnings);
        string pdfText = NormalizePdf(printed.Pdf);
        Assert.Contains("10 2 Total", pdfText);
        Assert.Contains("Total -0.05 100.05 100.00 2 1 3", pdfText);
    }
}
