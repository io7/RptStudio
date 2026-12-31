using System.Data;
using System.Globalization;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

public sealed class DataTableReportTests
{
    private sealed class ExplodingFormatter : IFormattable
    {
        public int Calls { get; private set; }

        public override string ToString()
        {
            Calls++;
            throw new InvalidOperationException("User formatting code must never be called.");
        }

        public string ToString(string? format, IFormatProvider? formatProvider)
        {
            Calls++;
            throw new InvalidOperationException("User formatting code must never be called.");
        }
    }

    private static byte[] CreateOrdinaryRowReport()
    {
        byte[] bytes = ReportDocument.CreateFromTable("Entry", [
            new("Code", TableColumnType.Text),
            new("Label", TableColumnType.Text),
            new("Amount", TableColumnType.Decimal),
            new("Sequence", TableColumnType.Integer)
        ]);
        var doc = ReportDocument.Open(bytes);
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "CodeField", new(0, 0, 1800, 240)) { Binding = "Entry.Code" }));
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "LabelField", new(1900, 0, 3600, 240)) { Binding = "Entry.Label" }));
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "AmountField", new(5600, 0, 1800, 240)) { Binding = "Entry.Amount" }));
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "SeqField", new(7500, 0, 2800, 240)) { Binding = "Entry.Sequence" }));
        return doc.SaveDesign(new());
    }

    private static byte[] CreateGroupedRunningBalanceReport()
    {
        byte[] bytes = ReportDocument.CreateFromTable("Ledger", [
            new("Region", TableColumnType.Text),
            new("Code", TableColumnType.Text),
            new("Credit", TableColumnType.Decimal)
        ]);
        var doc = ReportDocument.Open(bytes);
        doc = ReportDocument.Open(doc.InsertGroup(new("", "Ledger.Region", "Ascending", "Ledger.Credit")));
        doc = ReportDocument.Open(doc.InsertRunningTotal(new("", "RunningBalance", "Ledger.Credit", "Sum")));
        doc = ReportDocument.Open(doc.InsertRunningTotal(new("", "RegionRunning", "Ledger.Credit", "Sum", Reset: new(Group: 1))));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        foreach (var (binding, left, kind) in new (string, int, string?)[]
        {
            ("Ledger.Code", 0, null),
            ("Ledger.Credit", 1800, null),
            ("#RegionRunning", 3800, "Running total"),
            ("#RunningBalance", 5800, "Running total")
        })
        {
            doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "F" + left, new(left, 0, 1700, 240))
            {
                Binding = binding,
                BindingKind = kind
            }));
        }
        return doc.SaveDesign(new());
    }

    private static byte[] CreateBooleanPlacementReport()
    {
        byte[] bytes = ReportDocument.CreateFromTable("Item", [
            new("Code", TableColumnType.Text),
            new("Active", TableColumnType.Text)
        ]);
        var doc = ReportDocument.Open(bytes);
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "CodeField", new(0, 0, 1800, 240)) { Binding = "Item.Code" }));
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "ActiveField", new(2000, 0, 1800, 240)) { Binding = "Item.Active" }));
        return doc.SaveDesign(new());
    }

    private static byte[] CreateReportWithOnDemandSubreportLink()
    {
        byte[] child = ReportDocument.CreateBlank();
        byte[] bytes = ReportDocument.CreateFromTable("Entry", [
            new("Code", TableColumnType.Text),
            new("Amount", TableColumnType.Decimal)
        ]);
        var doc = ReportDocument.Open(bytes);
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "CodeField", new(0, 0, 1800, 240)) { Binding = "Entry.Code" }));
        doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "AmountField", new(2000, 0, 1800, 240)) { Binding = "Entry.Amount" }));
        doc = ReportDocument.Open(doc.InsertControl(new("", footer, "Subreport", "ChildNotes", new(0, 0, 2600, 240)) { Report = child }));
        var placement = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Kind == "Subreport");
        return doc.SetObjectFormat(new(new("", placement.FormatIndex!.Value), [new("OnDemand", "true")]));
    }

    private static string[] PdfLines(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        var lines = new List<string>();
        foreach (var page in document.GetPages())
        {
            foreach (var line in page.Letters
                .GroupBy(l => Math.Round(l.StartBaseLine.Y, 1))
                .OrderByDescending(g => g.Key))
            {
                string text = string.Concat(line.OrderBy(l => l.StartBaseLine.X).Select(l => l.Value)).Trim();
                if (text.Length > 0) lines.Add($"{page.Number}: {text}");
            }
        }
        return [.. lines];
    }

    private static void AssertSamePrint(PrintedReport expected, PrintedReport actual)
    {
        Assert.Equal(expected.Warnings, actual.Warnings);
        Assert.Equal(expected.TableGuide, actual.TableGuide);
        Assert.Equal(expected.Ranges.Count, actual.Ranges.Count);
        Assert.Equal(expected.Links.Count, actual.Links.Count);
        for (int i = 0; i < expected.Links.Count; i++)
        {
            Assert.Equal(expected.Links[i].Page, actual.Links[i].Page);
            Assert.Equal(expected.Links[i].Caption, actual.Links[i].Caption);
            Assert.Equal(expected.Links[i].Target.Section, actual.Links[i].Target.Section);
            Assert.Equal(expected.Links[i].Target.Placement, actual.Links[i].Target.Placement);
            Assert.Equal(expected.Links[i].Target.Parameters, actual.Links[i].Target.Parameters);
        }

        using var expectedPdf = PdfDocument.Open(expected.Pdf);
        using var actualPdf = PdfDocument.Open(actual.Pdf);
        Assert.Equal(expectedPdf.NumberOfPages, actualPdf.NumberOfPages);
        Assert.Equal(PdfLines(expected.Pdf), PdfLines(actual.Pdf));
        for (int page = 1; page <= expectedPdf.NumberOfPages; page++)
        {
            var ePage = PrintedReport.ReadPage(expected.Pdf, page);
            var aPage = PrintedReport.ReadPage(actual.Pdf, page);
            Assert.Equal(ePage.Text, aPage.Text);
            Assert.Equal(ePage.Image, aPage.Image);
        }
    }

    [Fact, InvariantCulture]
    public async Task OrdinaryRowReportPrintsSpecialValuesAndMatchesFlatJson()
    {
        byte[] template = CreateOrdinaryRowReport();
        using var rows = new DataTable("CustomTableName");
        rows.Columns.Add("Entry.Code", typeof(string));
        rows.Columns.Add("Entry.Label", typeof(string));
        rows.Columns.Add("Entry.Amount", typeof(decimal));
        rows.Columns.Add("Entry.Sequence", typeof(long));

        rows.Rows.Add("00042", "Sør-Øst \"Ålesund\" 'ÆØÅ'", 313.90m, 1L);
        rows.Rows.Add("00007", "", -715.97m, long.MinValue);
        rows.Rows.Add("00999", DBNull.Value, 0.05m, long.MaxValue);
        rows.Rows.Add("00000", "Null amount", DBNull.Value, 0L);

        const string jsonText = """
            [
              {"Entry.Code":"00042","Entry.Label":"Sør-Øst \"Ålesund\" 'ÆØÅ'","Entry.Amount":313.90,"Entry.Sequence":1},
              {"Entry.Code":"00007","Entry.Label":"","Entry.Amount":-715.97,"Entry.Sequence":-9223372036854775808},
              {"Entry.Code":"00999","Entry.Label":null,"Entry.Amount":0.05,"Entry.Sequence":9223372036854775807},
              {"Entry.Code":"00000","Entry.Label":"Null amount","Entry.Amount":null,"Entry.Sequence":0}
            ]
            """;

        using var json = JsonDocument.Parse(jsonText);
        var fromJson = await PrintedReport.RenderAsync(template, json.RootElement);
        var fromTable = await DataTableReport.RenderAsync(template, rows);

        Assert.Empty(fromTable.Warnings);
        AssertSamePrint(fromJson, fromTable);

        var lines = PdfLines(fromTable.Pdf);
        Assert.Equal(4, lines.Length);
        Assert.Contains("00042", lines[0]);
        Assert.Contains("Sør-Øst \"Ålesund\" 'ÆØÅ'", lines[0]);
        Assert.Contains("313.90", lines[0]);
        Assert.Contains("1.00", lines[0]);
        Assert.Contains("00007", lines[1]);
        Assert.Contains("-715.97", lines[1]);
        Assert.Contains("-9,223,372,036,854,775,808.00", lines[1]);
        Assert.Contains("00999", lines[2]);
        Assert.Contains("0.05", lines[2]);
        Assert.Contains("9,223,372,036,854,775,807.00", lines[2]);
        Assert.Contains("00000", lines[3]);
        Assert.Contains("Null amount", lines[3]);
        Assert.Contains("0.00", lines[3]);
    }

    [Fact, InvariantCulture]
    public async Task GroupedTotalsAndRunningBalancesMatchFlatJsonWithBareColumnNames()
    {
        byte[] template = CreateGroupedRunningBalanceReport();
        using var rows = new DataTable();
        rows.Columns.Add("Region", typeof(string));
        rows.Columns.Add("Code", typeof(string));
        rows.Columns.Add("Credit", typeof(decimal));

        rows.Rows.Add("Nord", "K0001", 313.90m);
        rows.Rows.Add("Sør", "K0002", -715.97m);
        rows.Rows.Add("Nord", "K0003", 194.42m);
        rows.Rows.Add("Sør", "K0004", 100.00m);

        const string jsonText = """
            [
              {"Region":"Nord","Code":"K0001","Credit":313.90},
              {"Region":"Sør","Code":"K0002","Credit":-715.97},
              {"Region":"Nord","Code":"K0003","Credit":194.42},
              {"Region":"Sør","Code":"K0004","Credit":100.00}
            ]
            """;

        using var json = JsonDocument.Parse(jsonText);
        var fromJson = await PrintedReport.RenderAsync(template, json.RootElement);
        var fromTable = await DataTableReport.RenderAsync(template, rows);

        Assert.Empty(fromTable.Warnings);
        AssertSamePrint(fromJson, fromTable);

        string pageText = PrintedReport.ReadPage(fromTable.Pdf, 1).Text;
        Assert.Contains("Nord", pageText);
        Assert.Contains("K0001", pageText);
        Assert.Contains("313.90", pageText);
        Assert.Contains("508.32", pageText);
        Assert.Contains("Sør", pageText);
        Assert.Contains("-715.97", pageText);
        Assert.Contains("-615.97", pageText);
        Assert.Contains("-107.65", pageText);
    }

    [Fact, InvariantCulture]
    public async Task DateTimeAndAmountReportMatchesFlatJsonAcrossTemporalTypes()
    {
        byte[] transitTemplate = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TransitTime.rpt"));
        using var transitRows = new DataTable();
        transitRows.Columns.Add("shipment.shipment_id", typeof(int));
        transitRows.Columns.Add("shipment.actual_pickup", typeof(DateTime));
        transitRows.Columns.Add("shipment.actual_delivery", typeof(DateTime));
        transitRows.Columns.Add("shipment.weight_kg", typeof(decimal));
        transitRows.Columns.Add("shipment.freight_cost", typeof(decimal));
        transitRows.Columns.Add("shipment.volume_m3", typeof(double));

        transitRows.Rows.Add(1, new DateTime(2025, 10, 1, 6, 0, 0, DateTimeKind.Unspecified), new DateTime(2025, 10, 3, 12, 0, 0, DateTimeKind.Utc), 5m, 7.25m, 3.0);
        transitRows.Rows.Add(2, new DateTime(2025, 10, 1, 6, 0, 0, DateTimeKind.Local), new DateTime(2025, 10, 6, 6, 0, 0, DateTimeKind.Unspecified), 11m, -13.50m, 7.0);
        transitRows.Rows.Add(3, new DateTime(2025, 10, 3, 12, 0, 0, DateTimeKind.Unspecified), new DateTime(2025, 10, 1, 6, 0, 0, DateTimeKind.Unspecified), 6m, -8.00m, 4.0);

        const string transitJsonText = """
            [
              {"shipment.shipment_id":1,"shipment.actual_pickup":"2025-10-01T06:00:00","shipment.actual_delivery":"2025-10-03T12:00:00","shipment.weight_kg":5,"shipment.freight_cost":7.25,"shipment.volume_m3":3},
              {"shipment.shipment_id":2,"shipment.actual_pickup":"2025-10-01T06:00:00","shipment.actual_delivery":"2025-10-06T06:00:00","shipment.weight_kg":11,"shipment.freight_cost":-13.50,"shipment.volume_m3":7},
              {"shipment.shipment_id":3,"shipment.actual_pickup":"2025-10-03T12:00:00","shipment.actual_delivery":"2025-10-01T06:00:00","shipment.weight_kg":6,"shipment.freight_cost":-8.00,"shipment.volume_m3":4}
            ]
            """;

        using var transitJson = JsonDocument.Parse(transitJsonText);
        var transitFromJson = await PrintedReport.RenderAsync(transitTemplate, transitJson.RootElement);
        var transitFromTable = await DataTableReport.RenderAsync(transitTemplate, transitRows);
        Assert.Equal(ChartWarningTests.TransitWarnings, transitFromTable.Warnings);
        AssertSamePrint(transitFromJson, transitFromTable);

        // DateTime (with sub-second ticks and differing Kinds) against TemporalStamps.rpt.
        byte[] stampTemplate = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalStamps.rpt"));
        using var stampRows = new DataTable();
        stampRows.Columns.Add("customer.customer_id", typeof(int));
        stampRows.Columns.Add("customer.since_date", typeof(DateTime));
        stampRows.Rows.Add(1, new DateTime(2019, 3, 4, 0, 5, 7, DateTimeKind.Unspecified));
        stampRows.Rows.Add(2, new DateTime(2021, 11, 23, 9, 41, 30, 125, DateTimeKind.Utc));
        using var stampJson = JsonDocument.Parse("""[{"customer.customer_id":1,"customer.since_date":"2019-03-04T00:05:07"},{"customer.customer_id":2,"customer.since_date":"2021-11-23T09:41:30.125"}]""");
        using var producedStampJson = TablePrintInput.FromTable(stampRows);
        Assert.Equal("2021-11-23T09:41:30.125", producedStampJson.RootElement[1].GetProperty("customer.since_date").GetString());
        var stampFromJson = await PrintedReport.RenderAsync(stampTemplate, stampJson.RootElement);
        var stampFromTable = await DataTableReport.RenderAsync(stampTemplate, stampRows);
        Assert.Empty(stampFromTable.Warnings);
        AssertSamePrint(stampFromJson, stampFromTable);
        Assert.Contains("3/4/2019  12:05:07AM", PrintedReport.ReadPage(stampFromTable.Pdf, 1).Text);

        // DateOnly against native Crystal Date report (TemporalDates.rpt).
        byte[] dateTemplate = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalDates.rpt"));
        using var dateRows = new DataTable();
        dateRows.Columns.Add("customer.customer_id", typeof(int));
        dateRows.Columns.Add("customer.since_date", typeof(DateOnly));
        dateRows.Rows.Add(1, new DateOnly(2019, 3, 4));
        dateRows.Rows.Add(2, new DateOnly(2024, 2, 29));
        using var dateJson = JsonDocument.Parse("""[{"customer.customer_id":1,"customer.since_date":"2019-03-04"},{"customer.customer_id":2,"customer.since_date":"2024-02-29"}]""");
        var dateFromJson = await PrintedReport.RenderAsync(dateTemplate, dateJson.RootElement);
        var dateFromTable = await DataTableReport.RenderAsync(dateTemplate, dateRows);
        Assert.Empty(dateFromTable.Warnings);
        AssertSamePrint(dateFromJson, dateFromTable);
        Assert.Contains("3/4/2019", PrintedReport.ReadPage(dateFromTable.Pdf, 1).Text);

        // TimeOnly against native Crystal Time report (TemporalTimes.rpt).
        byte[] timeTemplate = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalTimes.rpt"));
        using var timeRows = new DataTable();
        timeRows.Columns.Add("customer.customer_id", typeof(int));
        timeRows.Columns.Add("customer.since_date", typeof(TimeOnly));
        timeRows.Rows.Add(1, new TimeOnly(0, 5, 7));
        timeRows.Rows.Add(2, new TimeOnly(9, 41, 30));
        using var timeJson = JsonDocument.Parse("""[{"customer.customer_id":1,"customer.since_date":"1899-12-30T00:05:07"},{"customer.customer_id":2,"customer.since_date":"1899-12-30T09:41:30"}]""");
        var timeFromJson = await PrintedReport.RenderAsync(timeTemplate, timeJson.RootElement);
        var timeFromTable = await DataTableReport.RenderAsync(timeTemplate, timeRows);
        Assert.Empty(timeFromTable.Warnings);
        AssertSamePrint(timeFromJson, timeFromTable);
        Assert.Contains("12:05:07AM", PrintedReport.ReadPage(timeFromTable.Pdf, 1).Text);
    }

    [Fact, InvariantCulture]
    public async Task BooleanColumnsAndOnDemandSubreportLinksPrintLikeFlatJson()
    {
        byte[] template = CreateBooleanPlacementReport();
        using var rows = new DataTable();
        rows.Columns.Add("Item.Code", typeof(string));
        rows.Columns.Add("Item.Active", typeof(bool));
        rows.Rows.Add("A1", true);
        rows.Rows.Add("A2", false);
        rows.Rows.Add("A3", DBNull.Value);

        const string jsonText = """
            [
              {"Item.Code":"A1","Item.Active":true},
              {"Item.Code":"A2","Item.Active":false},
              {"Item.Code":"A3","Item.Active":null}
            ]
            """;
        using var json = JsonDocument.Parse(jsonText);
        var fromJson = await PrintedReport.RenderAsync(template, json.RootElement);
        var fromTable = await DataTableReport.RenderAsync(template, rows);

        Assert.Empty(fromTable.Warnings);
        AssertSamePrint(fromJson, fromTable);
        var lines = PdfLines(fromTable.Pdf);
        Assert.Equal(3, lines.Length);
        Assert.Equal("1:A1True", lines[0].Replace(" ", "", StringComparison.Ordinal));
        Assert.Equal("1:A2False", lines[1].Replace(" ", "", StringComparison.Ordinal));
        Assert.Equal("1:A3", lines[2].Replace(" ", "", StringComparison.Ordinal));

        // On-demand subreport links match equivalent flat JSON preview.
        byte[] linkedTemplate = CreateReportWithOnDemandSubreportLink();
        using var linkRows = new DataTable();
        linkRows.Columns.Add("Entry.Code", typeof(string));
        linkRows.Columns.Add("Entry.Amount", typeof(decimal));
        linkRows.Rows.Add("K01", 42.50m);
        using var linkJson = JsonDocument.Parse("""[{"Entry.Code":"K01","Entry.Amount":42.50}]""");
        var linkedFromJson = await PrintedReport.RenderAsync(linkedTemplate, linkJson.RootElement);
        var linkedFromTable = await DataTableReport.RenderAsync(linkedTemplate, linkRows);
        Assert.Empty(linkedFromTable.Warnings);
        Assert.Single(linkedFromTable.Links);
        AssertSamePrint(linkedFromJson, linkedFromTable);
    }

    [Fact, InvariantCulture]
    public async Task RowStatesRespectDeletedAddedModifiedWithoutMutatingTableOrTemplate()
    {
        byte[] template = CreateOrdinaryRowReport();
        byte[] templateSnapshot = (byte[])template.Clone();

        using var owner = new DataSet("OwnerSet");
        var table = new DataTable("Entries") { Locale = CultureInfo.GetCultureInfo("nb-NO"), CaseSensitive = false };
        table.Columns.Add("Entry.Code", typeof(string));
        table.Columns.Add("Entry.Label", typeof(string));
        table.Columns.Add("Entry.Amount", typeof(decimal));
        table.Columns.Add("Entry.Sequence", typeof(int));
        owner.Tables.Add(table);

        var unchanged = table.Rows.Add("01", "Unchanged", 10.00m, 1);
        var deleted = table.Rows.Add("02", "Deleted", 20.00m, 2);
        var modified = table.Rows.Add("03", "BeforeEdit", 30.00m, 3);
        table.AcceptChanges();

        deleted.Delete();
        modified["Entry.Label"] = "AfterEdit";
        modified["Entry.Amount"] = 35.50m;
        modified.RowError = "keep-error";
        var added = table.Rows.Add("04", "Added", -4.25m, 4);

        const string expectedJsonText = """
            [
              {"Entry.Code":"01","Entry.Label":"Unchanged","Entry.Amount":10.00,"Entry.Sequence":1},
              {"Entry.Code":"03","Entry.Label":"AfterEdit","Entry.Amount":35.50,"Entry.Sequence":3},
              {"Entry.Code":"04","Entry.Label":"Added","Entry.Amount":-4.25,"Entry.Sequence":4}
            ]
            """;
        using var expectedJson = JsonDocument.Parse(expectedJsonText);
        var fromJson = await PrintedReport.RenderAsync(template, expectedJson.RootElement);
        var fromTable = await DataTableReport.RenderAsync(template, table);

        Assert.Empty(fromTable.Warnings);
        AssertSamePrint(fromJson, fromTable);
        var lines = PdfLines(fromTable.Pdf);
        Assert.Equal(3, lines.Length);
        Assert.DoesNotContain(lines, l => l.Contains("Deleted", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("BeforeEdit", StringComparison.Ordinal));
        Assert.Contains("AfterEdit", lines[1]);
        Assert.Contains("35.50", lines[1]);
        Assert.Contains("Added", lines[2]);
        Assert.Contains("-4.25", lines[2]);

        // Verify zero mutation of table, columns, row states, versions, ownership and template bytes.
        Assert.Equal(templateSnapshot, template);
        Assert.Same(owner, table.DataSet);
        Assert.Equal("Entries", table.TableName);
        Assert.Equal("nb-NO", table.Locale.Name);
        Assert.Equal(["Entry.Code", "Entry.Label", "Entry.Amount", "Entry.Sequence"],
            table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToArray());
        Assert.Equal(4, table.Rows.Count);
        Assert.Equal(DataRowState.Unchanged, unchanged.RowState);
        Assert.Equal(DataRowState.Deleted, deleted.RowState);
        Assert.Equal("Deleted", deleted["Entry.Label", DataRowVersion.Original]);
        Assert.Equal(DataRowState.Modified, modified.RowState);
        Assert.Equal("BeforeEdit", modified["Entry.Label", DataRowVersion.Original]);
        Assert.Equal("AfterEdit", modified["Entry.Label", DataRowVersion.Current]);
        Assert.Equal("keep-error", modified.RowError);
        Assert.Equal(DataRowState.Added, added.RowState);

        // Open BeginEdit reads the proposed value without calling EndEdit or changing RowState.
        unchanged.BeginEdit();
        unchanged["Entry.Label"] = "ProposedOnly";
        using var proposedJson = TablePrintInput.FromTable(table);
        Assert.Equal("ProposedOnly", proposedJson.RootElement[0].GetProperty("Entry.Label").GetString());
        Assert.True(unchanged.HasVersion(DataRowVersion.Proposed));
        Assert.Equal(DataRowState.Unchanged, unchanged.RowState);
        unchanged.CancelEdit();
    }

    [Fact, InvariantCulture]
    public async Task ZeroRowTablesPrintLikeEmptyFlatJson()
    {
        byte[] template = CreateGroupedRunningBalanceReport();
        using var emptyJson = JsonDocument.Parse("[]");
        var fromJson = await PrintedReport.RenderAsync(template, emptyJson.RootElement);

        // Typed columns with zero rows.
        using var emptyTyped = new DataTable();
        emptyTyped.Columns.Add("Region", typeof(string));
        emptyTyped.Columns.Add("Code", typeof(string));
        emptyTyped.Columns.Add("Credit", typeof(decimal));
        var typedResult = await DataTableReport.RenderAsync(template, emptyTyped);
        Assert.Empty(typedResult.Warnings);
        AssertSamePrint(fromJson, typedResult);

        // Zero columns and zero rows.
        using var bareEmpty = new DataTable();
        var bareResult = await DataTableReport.RenderAsync(template, bareEmpty);
        Assert.Empty(bareResult.Warnings);
        AssertSamePrint(fromJson, bareResult);

        // All rows deleted.
        using var allDeleted = emptyTyped.Clone();
        var row = allDeleted.Rows.Add("Nord", "K1", 10m);
        allDeleted.AcceptChanges();
        row.Delete();
        var deletedResult = await DataTableReport.RenderAsync(template, allDeleted);
        Assert.Empty(deletedResult.Warnings);
        AssertSamePrint(fromJson, deletedResult);
        Assert.Equal(DataRowState.Deleted, row.RowState);
    }

    [Fact, Culture("nb-NO")]
    public async Task SerializationAndPrintingAreCultureIndependentUnderNorwegianLocale()
    {
        byte[] template = CreateOrdinaryRowReport();
        using var rows = new DataTable { Locale = CultureInfo.GetCultureInfo("nb-NO") };
        rows.Columns.Add("Entry.Code", typeof(string));
        rows.Columns.Add("Entry.Label", typeof(string));
        rows.Columns.Add("Entry.Amount", typeof(double));
        rows.Columns.Add("Entry.Sequence", typeof(float));
        rows.Rows.Add("001", "ÆØÅ", -1234.56, 12.5f);

        using var json = JsonDocument.Parse("""[{"Entry.Code":"001","Entry.Label":"ÆØÅ","Entry.Amount":-1234.56,"Entry.Sequence":12.5}]""");
        var fromJson = await PrintedReport.RenderAsync(template, json.RootElement);
        var fromTable = await DataTableReport.RenderAsync(template, rows);
        Assert.Empty(fromTable.Warnings);
        AssertSamePrint(fromJson, fromTable);
    }

    [Fact]
    public async Task SupportedIntegralAndFloatingTypesConvertWithoutLoss()
    {
        using var rows = new DataTable();
        rows.Columns.Add("B", typeof(byte));
        rows.Columns.Add("SB", typeof(sbyte));
        rows.Columns.Add("S", typeof(short));
        rows.Columns.Add("US", typeof(ushort));
        rows.Columns.Add("I", typeof(int));
        rows.Columns.Add("UI", typeof(uint));
        rows.Columns.Add("L", typeof(long));
        rows.Columns.Add("UL", typeof(ulong));
        rows.Columns.Add("M", typeof(decimal));
        rows.Columns.Add("D", typeof(double));
        rows.Columns.Add("F", typeof(float));
        rows.Rows.Add(byte.MaxValue, sbyte.MinValue, short.MinValue, ushort.MaxValue,
            int.MinValue, uint.MaxValue, long.MaxValue, ulong.MaxValue, -12.30m, -0.0, 12.34f);
        rows.Rows.Add(byte.MinValue, sbyte.MaxValue, short.MaxValue, ushort.MinValue,
            int.MaxValue, uint.MinValue, long.MinValue, ulong.MinValue, 0.05m, 313.9, -0.25f);

        using var doc = TablePrintInput.FromTable(rows);
        var first = doc.RootElement[0];
        var second = doc.RootElement[1];
        Assert.Equal(255m, first.GetProperty("B").GetDecimal());
        Assert.Equal(-128m, first.GetProperty("SB").GetDecimal());
        Assert.Equal(long.MaxValue, first.GetProperty("L").GetInt64());
        Assert.Equal(long.MinValue, second.GetProperty("L").GetInt64());
        Assert.Equal(ulong.MaxValue, first.GetProperty("UL").GetUInt64());
        Assert.Equal(-12.30m, first.GetProperty("M").GetDecimal());
        Assert.Equal("0", first.GetProperty("D").GetRawText());
        Assert.Equal(12.34m, first.GetProperty("F").GetDecimal());
        Assert.Equal(313.9m, second.GetProperty("D").GetDecimal());
        Assert.Equal(-0.25m, second.GetProperty("F").GetDecimal());

        // Confirm round-trip through RenderAsync with an ordinary report does not throw.
        byte[] template = CreateOrdinaryRowReport();
        var result = await DataTableReport.RenderAsync(template, rows);
        Assert.Contains("no column for Entry.Amount, Entry.Code, Entry.Label, Entry.Sequence.", Assert.Single(result.Warnings));
    }

    [Fact]
    public async Task NullArgumentsAndInvalidTemplatesFailSafelyWithoutMutation()
    {
        byte[] template = CreateOrdinaryRowReport();
        using var empty = new DataTable();

        await Assert.ThrowsAsync<ArgumentNullException>(() => DataTableReport.RenderAsync(null!, empty));
        await Assert.ThrowsAsync<ArgumentNullException>(() => DataTableReport.RenderAsync(template, null!));

        byte[] invalidTemplate = [1, 2, 3, 4];
        byte[] invalidCopy = (byte[])invalidTemplate.Clone();
        using var rows = new DataTable();
        rows.Columns.Add("Entry.Code", typeof(string));
        var row = rows.Rows.Add("01");
        await Assert.ThrowsAsync<InvalidDataException>(() => DataTableReport.RenderAsync(invalidTemplate, rows));
        Assert.Equal(invalidCopy, invalidTemplate);
        Assert.Equal(DataRowState.Added, row.RowState);
    }

    [Fact]
    public async Task RejectsUnsupportedColumnTypesWithoutCallingUserFormattingCode()
    {
        byte[] template = CreateOrdinaryRowReport();
        byte[] templateCopy = (byte[])template.Clone();

        var toxic = new ExplodingFormatter();
        using var customTable = new DataTable();
        customTable.Columns.Add("Custom", typeof(ExplodingFormatter));
        var row = customTable.Rows.Add(toxic);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => DataTableReport.RenderAsync(template, customTable));
        Assert.Contains("Custom", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, toxic.Calls);
        Assert.Equal(templateCopy, template);
        Assert.Equal(DataRowState.Added, row.RowState);

        foreach (var badType in new[] { typeof(object), typeof(Guid), typeof(DateTimeOffset), typeof(TimeSpan), typeof(byte[]), typeof(char) })
        {
            using var bad = new DataTable();
            bad.Columns.Add("BadCol", badType);
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataTableReport.RenderAsync(template, bad));
            Assert.Contains("BadCol", err.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RejectsAmbiguousAndBlankColumnNamesEvenOnZeroRowTables()
    {
        byte[] template = CreateOrdinaryRowReport();

        using var blank = new DataTable();
        blank.Columns.Add("   ", typeof(string));
        await Assert.ThrowsAsync<ArgumentException>(() => DataTableReport.RenderAsync(template, blank));

        using var duplicate = new DataTable { CaseSensitive = true };
        duplicate.Columns.Add("Entry.Amount", typeof(decimal));
        duplicate.Columns.Add("entry.amount", typeof(decimal));
        var err = await Assert.ThrowsAsync<ArgumentException>(() => DataTableReport.RenderAsync(template, duplicate));
        Assert.Contains("entry.amount", err.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1e30)]
    [InlineData(double.MaxValue)]
    [InlineData(1e-30)]
    [InlineData(1.5e-28)]
    public async Task RejectsNonFiniteAndLossyDoubleValues(double bad)
    {
        byte[] template = CreateOrdinaryRowReport();
        using var rows = new DataTable();
        rows.Columns.Add("Entry.Amount", typeof(double));
        var row = rows.Rows.Add(bad);

        var err = await Assert.ThrowsAsync<ArgumentException>(() => DataTableReport.RenderAsync(template, rows));
        Assert.Contains("Entry.Amount", err.Message, StringComparison.Ordinal);
        Assert.Equal(DataRowState.Added, row.RowState);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    [InlineData(float.MaxValue)]
    [InlineData(1e-30f)]
    public async Task RejectsNonFiniteAndLossyFloatValues(float bad)
    {
        byte[] template = CreateOrdinaryRowReport();
        using var rows = new DataTable();
        rows.Columns.Add("Entry.Amount", typeof(float));
        rows.Rows.Add(bad);

        var err = await Assert.ThrowsAsync<ArgumentException>(() => DataTableReport.RenderAsync(template, rows));
        Assert.Contains("Entry.Amount", err.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidColumnNamesCannotBindToAFieldWithAReplacementCharacter()
    {
        // A JSON writer can replace a lone surrogate with U+FFFD. That would
        // bind a malformed name to a different, valid field without warning.
        const string field = "Amount\uFFFD";
        var report = ReportDocument.Open(ReportDocument.CreateFromTable("Entry", [new(field, TableColumnType.Text)]));
        int details = report.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        byte[] template = report.InsertControl(new("", details, "Field", "Amount", new(0, 0, 3800, 240))
            { Binding = "Entry." + field });

        using var valid = new DataTable();
        valid.Columns.Add("Entry." + field, typeof(string));
        valid.Columns.Add("Entry.\U0001F389", typeof(string));
        valid.Rows.Add("Valid field", "Unbound");
        using var json = TablePrintInput.FromTable(valid);
        Assert.Equal("Unbound", json.RootElement[0].GetProperty("Entry.\U0001F389").GetString());
        var result = await DataTableReport.RenderAsync(template, valid);
        Assert.Contains("Valid field", PrintedReport.ReadPage(result.Pdf, 1).Text);

        foreach (string name in new[] { "Entry.Amount\uD800", "Entry.Amount\uDC00", "\uD800A" })
        {
            using var rows = new DataTable();
            rows.Columns.Add(name, typeof(string));
            rows.Rows.Add("Wrong field");
            var error = await Assert.ThrowsAsync<ArgumentException>(() => DataTableReport.RenderAsync(template, rows));
            Assert.Contains("UTF-16", error.Message);
            Assert.Equal(name, rows.Columns[0].ColumnName);
            Assert.Equal(DataRowState.Added, rows.Rows[0].RowState);
            rows.Clear();
            Assert.Throws<ArgumentException>(() => TablePrintInput.FromTable(rows));
        }
    }

    [Fact]
    public async Task RejectsInvalidUtf16SurrogateAndOversizedPayloads()
    {
        byte[] template = CreateOrdinaryRowReport();

        using var badSurrogate = new DataTable();
        badSurrogate.Columns.Add("Entry.Label", typeof(string));
        badSurrogate.Rows.Add("\uD800");
        var surrogateErr = await Assert.ThrowsAsync<ArgumentException>(() => DataTableReport.RenderAsync(template, badSurrogate));
        Assert.Contains("Entry.Label", surrogateErr.Message, StringComparison.Ordinal);

        using var badLowSurrogate = new DataTable();
        badLowSurrogate.Columns.Add("Entry.Label", typeof(string));
        badLowSurrogate.Rows.Add("\uDC00");
        var lowErr = await Assert.ThrowsAsync<ArgumentException>(() => DataTableReport.RenderAsync(template, badLowSurrogate));
        Assert.Contains("Entry.Label", lowErr.Message, StringComparison.Ordinal);

        // Valid supplementary Unicode surrogate pair is accepted.
        using var validPair = new DataTable();
        validPair.Columns.Add("Entry.Label", typeof(string));
        validPair.Rows.Add("A\U0001F389B");
        using var pairJson = TablePrintInput.FromTable(validPair);
        Assert.Equal("A\U0001F389B", pairJson.RootElement[0].GetProperty("Entry.Label").GetString());

        // Exceed 2,000,000 cell limit (1,000 columns x 2,001 rows = 2,001,000 cells).
        using var tooManyCells = new DataTable();
        for (int i = 0; i < 1000; i++) tooManyCells.Columns.Add("C" + i, typeof(bool));
        for (int r = 0; r < 2001; r++) tooManyCells.Rows.Add();
        var cellErr = await Assert.ThrowsAsync<ArgumentException>(() => DataTableReport.RenderAsync(template, tooManyCells));
        Assert.Contains("two million cells", cellErr.Message, StringComparison.OrdinalIgnoreCase);

        // Exceed 8 MiB serialized payload limit with 9 rows of 1 MiB strings.
        using var tooLargeBytes = new DataTable();
        tooLargeBytes.Columns.Add("Entry.Label", typeof(string));
        string oneMeg = new('A', 1024 * 1024);
        for (int r = 0; r < 9; r++) tooLargeBytes.Rows.Add(oneMeg);
        var sizeErr = await Assert.ThrowsAsync<ArgumentException>(() => DataTableReport.RenderAsync(template, tooLargeBytes));
        Assert.Contains("8 MiB", sizeErr.Message, StringComparison.Ordinal);
    }
}
